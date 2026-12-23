using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Web.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The review reminder turns a next review date into one message to the article owner. The tests pin
/// the window, the dedupe key and the owner lookup, because a reminder that repeats every poll or
/// silently goes nowhere is the failure that leaves a corpus to go overdue unnoticed.
/// </summary>
public sealed class KnowledgeReviewReminderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_article_inside_the_lead_window_queues_one_message_to_its_owner()
    {
        var article = Article("kb-0001", owner: "docs-team", nextReview: new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var outbox = new RecordingNotificationOutbox();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com"))).RunOnceAsync(
            [article],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(1, queued);
        var (key, notification) = Assert.Single(outbox.Enqueued);

        Assert.Equal("kb-review-reminder:kb-0001:2026-12-30", key);
        Assert.Equal("docs@example.com", notification.RecipientEmail);
        Assert.Equal("docs-team", notification.RecipientName);
        Assert.Contains("kb-0001", notification.Subject, StringComparison.Ordinal);
        Assert.Contains("2026-12-30", notification.Subject, StringComparison.Ordinal);
        Assert.Contains("docs-team", notification.Body, StringComparison.Ordinal);
        Assert.Contains("2026-12-30", notification.Body, StringComparison.Ordinal);

        // The article body never leaves the corpus page: the mail names the article and its dates.
        Assert.DoesNotContain("some body text", notification.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_fallback_review_interval_is_respected_when_next_review_is_missing()
    {
        var article = TestData.Article("kb-0002") with
        {
            Owner = "docs-team",
            ReviewedAt = Now.AddDays(-360),
            NextReviewAt = null,
        };
        var outbox = new RecordingNotificationOutbox();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com")), intervalDays: 365).RunOnceAsync(
            [article],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(1, queued);
        var (key, _) = Assert.Single(outbox.Enqueued);
        Assert.Equal($"kb-review-reminder:kb-0002:{Now.AddDays(5):yyyy-MM-dd}", key);
    }

    [Fact]
    public async Task An_article_outside_the_window_is_not_reminded()
    {
        var far = Article("kb-0003", owner: "docs-team", nextReview: Now.AddDays(15));
        var never = Article("kb-0004", owner: "docs-team", nextReview: null);
        var outbox = new RecordingNotificationOutbox();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com"))).RunOnceAsync(
            [far, never],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(0, queued);
        Assert.Empty(outbox.Enqueued);
    }

    [Fact]
    public async Task An_overdue_article_is_left_to_the_dashboard_and_alert()
    {
        var overdue = Article("kb-0005", owner: "docs-team", nextReview: Now.AddDays(-1));
        var outbox = new RecordingNotificationOutbox();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com"))).RunOnceAsync(
            [overdue],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(0, queued);
        Assert.Empty(outbox.Enqueued);
    }

    [Fact]
    public async Task An_owner_with_no_email_is_skipped_with_a_warning()
    {
        var article = Article("kb-0006", owner: "unlisted-owner", nextReview: Now.AddDays(3));
        var outbox = new RecordingNotificationOutbox();
        var log = new ListLogger();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com")), log: log).RunOnceAsync(
            [article],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(0, queued);
        Assert.Empty(outbox.Enqueued);
        Assert.Contains(log.Warnings, line => line.Contains("kb-0006", StringComparison.Ordinal)
            && line.Contains("unlisted-owner", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_article_and_review_date_are_queued_only_once()
    {
        var article = Article("kb-0007", owner: "docs-team", nextReview: Now.AddDays(5));
        var outbox = new RecordingNotificationOutbox();
        var reminder = Reminder(Enabled(("docs-team", "docs@example.com")));

        Assert.Equal(1, await reminder.RunOnceAsync([article], Now, outbox, CancellationToken.None));
        Assert.Equal(0, await reminder.RunOnceAsync([article], Now.AddHours(6), outbox, CancellationToken.None));

        Assert.Single(outbox.Enqueued);
        Assert.Equal("kb-review-reminder:kb-0007:2026-12-24", outbox.Enqueued[0].Key);
    }

    [Fact]
    public async Task Owner_email_lookup_ignores_letter_case()
    {
        var article = Article("kb-0008", owner: "Docs-Team", nextReview: Now.AddDays(2));
        var outbox = new RecordingNotificationOutbox();

        var queued = await Reminder(Enabled(("docs-team", "docs@example.com"))).RunOnceAsync(
            [article],
            Now,
            outbox,
            CancellationToken.None);

        Assert.Equal(1, queued);
        Assert.Equal("docs@example.com", Assert.Single(outbox.Enqueued).Notification.RecipientEmail);
    }

    [Fact]
    public async Task Disabled_reminders_do_nothing()
    {
        var article = Article("kb-0009", owner: "docs-team", nextReview: Now.AddDays(2));
        var outbox = new RecordingNotificationOutbox();
        var options = Enabled(("docs-team", "docs@example.com"));
        options.Enabled = false;

        var queued = await Reminder(options).RunOnceAsync([article], Now, outbox, CancellationToken.None);

        Assert.Equal(0, queued);
        Assert.Empty(outbox.Enqueued);
    }

    [Fact]
    public void Options_are_usable_only_with_positive_bounds()
    {
        var defaults = new KnowledgeReviewReminderOptions();

        Assert.True(defaults.IsUsable());
        Assert.False(defaults.Enabled);
        Assert.Equal(14, defaults.LeadDays);
        Assert.False(new KnowledgeReviewReminderOptions { LeadDays = 0 }.IsUsable());
        Assert.False(new KnowledgeReviewReminderOptions { PollHours = 0 }.IsUsable());
        Assert.False(new KnowledgeReviewReminderOptions { BatchLimit = 0 }.IsUsable());
    }

    [Fact]
    public async Task The_batch_bound_caps_one_pass()
    {
        var articles = Enumerable.Range(1, 5)
            .Select(i => Article($"kb-01{i:00}", owner: "docs-team", nextReview: Now.AddDays(i)))
            .ToList();
        var outbox = new RecordingNotificationOutbox();
        var options = Enabled(("docs-team", "docs@example.com"));
        options.BatchLimit = 2;

        var queued = await Reminder(options).RunOnceAsync(articles, Now, outbox, CancellationToken.None);

        Assert.Equal(2, queued);
        Assert.Equal(
            ["kb-review-reminder:kb-0101:2026-12-20", "kb-review-reminder:kb-0102:2026-12-21"],
            outbox.Enqueued.Select(entry => entry.Key));
    }

    private static KnowledgeArticle Article(string id, string? owner, DateTimeOffset? nextReview) =>
        TestData.Article(id, title: $"Article {id}", body: "some body text about a fault") with
        {
            Owner = owner,
            ReviewedAt = Now.AddDays(-30),
            NextReviewAt = nextReview,
        };

    private static KnowledgeReviewReminderOptions Enabled(params (string Owner, string Email)[] owners)
    {
        var options = new KnowledgeReviewReminderOptions { Enabled = true };

        foreach (var (owner, email) in owners)
        {
            options.OwnerEmails[owner] = email;
        }

        return options;
    }

    private static KnowledgeReviewReminder Reminder(
        KnowledgeReviewReminderOptions options,
        int intervalDays = 365,
        ILogger<KnowledgeReviewReminder>? log = null) =>
        new(
            Options.Create(options),
            Options.Create(new KnowledgeBaseOptions { ReviewIntervalDays = intervalDays }),
            log ?? new ListLogger());

    private sealed class ListLogger : ILogger<KnowledgeReviewReminder>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
