using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Tools.DbAdmin;

namespace AIEnabledRma.Tests;

/// <summary>
/// `DbAdmin weekly-digest` prints the open review queue and the customer messages that failed in
/// the window, and can queue one email per ISO week. The lines, the window and the duplicate guard
/// are pinned here against fakes, without a database.
/// </summary>
public sealed class WeeklyDigestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_window_keeps_recent_failed_messages_and_all_open_items()
    {
        var recentFailed = Message("recent@example.com", "Return RMA-2026-00001 confirmed", Now.AddDays(-1));
        var oldFailed = Message("old@example.com", "Return RMA-2026-00002 confirmed", Now.AddDays(-8));
        var open = Item("payment-mismatch", "PaymentMismatch:Captured", Now.AddDays(-2));
        var repository = new FakeOperationsRepository([open], [recentFailed, oldFailed]);

        var digest = await WeeklyDigestReport.ReadAsync(
            repository, Now, WeeklyDigestReport.DefaultDays, WeeklyDigestReport.DefaultTake, CancellationToken.None);

        Assert.Equal(Now.AddDays(-7), digest.Since);
        Assert.Equal(Now, digest.Now);
        Assert.Equal(7, digest.WindowDays);
        Assert.Equal(1, digest.OpenCount);
        Assert.Equal(1, digest.FailedCount);
        Assert.Same(open, Assert.Single(digest.OpenItems));
        Assert.Same(recentFailed, Assert.Single(digest.FailedNotifications));
        Assert.Equal(new[] { WeeklyDigestReport.DefaultTake }, repository.OpenTakes);
        Assert.Equal(new[] { WeeklyDigestReport.DefaultTake }, repository.FailedTakes);
    }

    [Fact]
    public async Task An_empty_window_says_so_instead_of_printing_a_heading()
    {
        var digest = await WeeklyDigestReport.ReadAsync(
            new FakeOperationsRepository([], []),
            Now,
            WeeklyDigestReport.DefaultDays,
            WeeklyDigestReport.DefaultTake,
            CancellationToken.None);

        var lines = WeeklyDigestReport.Format(digest);

        Assert.Contains("  open review items:     0", lines);
        Assert.Contains("  failed notifications:  0", lines);
        Assert.Equal(2, lines.Count(line => line.Contains("(none)", StringComparison.Ordinal)));
        Assert.Equal(
            "Weekly digest: no open review items and no failed customer messages in the last 7 day(s).",
            WeeklyDigestReport.Summary(digest));
    }

    [Fact]
    public void The_report_names_each_open_item_and_failed_message_with_its_facts()
    {
        var digest = new WeeklyDigest(
            [Item("payment-mismatch", "PaymentMismatch:Captured", Now.AddHours(-3))],
            [Message("jane@example.com", "Return RMA-2026-00007 confirmed", Now.AddDays(-1), attempts: 3, lastError: "SmtpException: host unreachable")],
            Now.AddDays(-7),
            Now,
            7);

        var lines = WeeklyDigestReport.Format(digest);

        Assert.Contains("Weekly digest at 2026-12-19 10:00 UTC, since 2026-12-12 (7 day(s)):", lines);
        Assert.Contains(lines, line => line.Contains("payment-mismatch  PaymentMismatch:Captured", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("jane@example.com", StringComparison.Ordinal)
            && line.Contains("Return RMA-2026-00007 confirmed", StringComparison.Ordinal)
            && line.Contains("3 attempt(s)", StringComparison.Ordinal)
            && line.Contains("SmtpException: host unreachable", StringComparison.Ordinal));
        Assert.Equal(
            "Weekly digest: 1 open review item(s) and 1 failed customer message(s) in the last 7 day(s).",
            WeeklyDigestReport.Summary(digest));
    }

    [Fact]
    public void The_email_key_is_stable_within_one_iso_week_and_differs_after_it()
    {
        var monday = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
        var sunday = new DateTimeOffset(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);
        var nextMonday = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        var key = WeeklyDigestReport.DedupeKey(monday, "Ops@Example.com");
        var sameWeek = WeeklyDigestReport.DedupeKey(sunday, " ops@example.com ");
        var nextWeek = WeeklyDigestReport.DedupeKey(nextMonday, "ops@example.com");

        Assert.Equal(key, sameWeek);
        Assert.NotEqual(key, nextWeek);
        Assert.Matches(@"^weekly-digest:\d{4}-W\d{2}:ops@example\.com$", key);
    }

    [Fact]
    public async Task Enqueueing_the_email_stores_one_message_per_week_with_the_digest_body()
    {
        var digest = new WeeklyDigest(
            [Item("triage-low-confidence", "The model was not sure", Now.AddHours(-3))],
            [Message("jane@example.com", "Return RMA-2026-00007 confirmed", Now.AddDays(-1))],
            Now.AddDays(-7),
            Now,
            7);
        var outbox = new RecordingNotificationOutbox();

        var first = await WeeklyDigestReport.EnqueueEmailAsync(outbox, "ops@example.com", digest, CancellationToken.None);
        var second = await WeeklyDigestReport.EnqueueEmailAsync(outbox, "ops@example.com", digest, CancellationToken.None);

        Assert.True(first);
        Assert.False(second);
        var sent = Assert.Single(outbox.Enqueued);
        Assert.Equal(WeeklyDigestReport.DedupeKey(Now, "ops@example.com"), sent.Key);
        Assert.Equal("ops@example.com", sent.Notification.RecipientEmail);
        Assert.Equal("Operator", sent.Notification.RecipientName);
        Assert.Equal("RMA weekly digest 2026-12-19", sent.Notification.Subject);
        Assert.Contains("triage-low-confidence  The model was not sure", sent.Notification.Body, StringComparison.Ordinal);
        Assert.Contains("Weekly digest: 1 open review item(s) and 1 failed customer message(s)", sent.Notification.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_days_or_take_are_rejected()
    {
        var repository = new FakeOperationsRepository([], []);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            WeeklyDigestReport.ReadAsync(repository, Now, 0, 10, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            WeeklyDigestReport.ReadAsync(repository, Now, 7, 0, CancellationToken.None));
    }

    [Fact]
    public void The_program_names_the_command_and_its_flags()
    {
        var program = File.ReadAllText(
                Path.Combine(RepositoryRoot(), "tools", "DbAdmin", "Program.cs"))
            .ReplaceLineEndings("\n");

        Assert.Contains("case \"weekly-digest\":", program, StringComparison.Ordinal);
        Assert.Contains("weekly-digest [--days <n>] [--email <address>]", program, StringComparison.Ordinal);
        Assert.Contains("flag == \"--email\"", program, StringComparison.Ordinal);
        Assert.Contains("flag == \"--days\"", program, StringComparison.Ordinal);
    }

    private static ReviewItem Item(string source, string reason, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        CreatedAtUtc = createdAt,
        Source = source,
        Reason = reason,
    };

    private static NotificationOutboxMessage Message(
        string recipient,
        string subject,
        DateTimeOffset createdAt,
        int attempts = 1,
        string? lastError = "SmtpException: host unreachable") => new()
    {
        Id = Guid.NewGuid(),
        DedupeKey = "key:" + recipient + ":" + createdAt.UtcTicks,
        RecipientEmail = recipient,
        RecipientName = "Customer",
        Subject = subject,
        Body = "Body",
        CreatedAtUtc = createdAt,
        Attempts = attempts,
        LastError = lastError,
    };

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }

    private sealed class FakeOperationsRepository(
        IEnumerable<ReviewItem> openItems,
        IEnumerable<NotificationOutboxMessage> failed) : IOperationsRepository
    {
        private List<ReviewItem> OpenItems { get; } = [.. openItems];

        private List<NotificationOutboxMessage> Failed { get; } = [.. failed];

        public List<int> OpenTakes { get; } = [];

        public List<int> FailedTakes { get; } = [];

        public Task<IReadOnlyList<ReviewItem>> OpenReviewItemsAsync(int take, CancellationToken cancellationToken)
        {
            OpenTakes.Add(take);
            return Task.FromResult<IReadOnlyList<ReviewItem>>(OpenItems.Take(take).ToList());
        }

        public Task<ReviewItem?> GetReviewItemAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(OpenItems.FirstOrDefault(item => item.Id == id));

        public Task<int> CountOpenReviewItemsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(OpenItems.Count);

        public Task<NotificationOutboxHealth> NotificationOutboxHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationOutboxHealth(Failed.Count, null));

        public Task<SweepRun?> LastSweepAsync(string source, CancellationToken cancellationToken) =>
            Task.FromResult<SweepRun?>(null);

        public Task<IReadOnlyList<RmaRequest>> RequestsInStatusAsync(
            IReadOnlyCollection<RmaRequestStatus> statuses,
            int take,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RmaRequest>>([]);

        public Task<IReadOnlyList<OperatorAction>> RecentActionsAsync(int take, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OperatorAction>>([]);

        public Task<IReadOnlyList<NotificationOutboxMessage>> FailedNotificationsAsync(
            int take,
            CancellationToken cancellationToken)
        {
            FailedTakes.Add(take);
            return Task.FromResult<IReadOnlyList<NotificationOutboxMessage>>(Failed.Take(take).ToList());
        }

        public Task<decimal> CapturedTodayAsync(
            string operatorName,
            string currencyCode,
            DateTimeOffset sinceUtc,
            CancellationToken cancellationToken) => Task.FromResult(0m);

        public void AddAction(OperatorAction action)
        {
        }
    }
}
