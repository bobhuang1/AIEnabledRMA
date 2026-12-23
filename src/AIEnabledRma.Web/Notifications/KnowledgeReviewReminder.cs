using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Web.Notifications;

/// <summary>
/// Settings for the knowledge review reminder job. Bound from <c>Rag:KnowledgeBase:Reminders</c>.
/// </summary>
public sealed class KnowledgeReviewReminderOptions
{
    public const string SectionName = "Rag:KnowledgeBase:Reminders";

    /// <summary>Off by default, so a deployment sends no mail until the owner chooses to.</summary>
    public bool Enabled { get; set; }

    /// <summary>How many days before <c>next_review</c> the owner is reminded. Defaults to 14.</summary>
    public int LeadDays { get; set; } = 14;

    /// <summary>How often the worker scans the loaded corpus. Defaults to six hours.</summary>
    public int PollHours { get; set; } = 6;

    /// <summary>Most articles one pass examines, so a large corpus cannot flood the outbox.</summary>
    public int BatchLimit { get; set; } = 100;

    /// <summary>
    /// Article owner name to email address. An owner with no entry is logged and skipped, never
    /// guessed. Lookup ignores case so a front-matter owner and a configuration key can differ in case.
    /// </summary>
    public Dictionary<string, string> OwnerEmails { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsUsable() => LeadDays > 0 && PollHours > 0 && BatchLimit > 0;

    /// <summary>The email configured for <paramref name="owner"/>, or null when none is set.</summary>
    public string? EmailFor(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            return null;
        }

        foreach (var pair in OwnerEmails)
        {
            if (string.Equals(pair.Key, owner, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(pair.Value) ? null : pair.Value.Trim();
            }
        }

        return null;
    }
}

/// <summary>
/// Plans review reminders for articles whose next review date is inside the lead window. One message
/// per article and review date is stored in the notification outbox, so repeated passes and multiple
/// web instances cannot send the same reminder twice.
/// </summary>
public sealed class KnowledgeReviewReminder(
    IOptions<KnowledgeReviewReminderOptions> options,
    IOptions<KnowledgeBaseOptions> knowledgeOptions,
    ILogger<KnowledgeReviewReminder> logger)
{
    public const string DedupeKeyPrefix = "kb-review-reminder";

    /// <summary>
    /// Enqueues reminders for articles due after <paramref name="now"/> and within
    /// <see cref="KnowledgeReviewReminderOptions.LeadDays"/>. Overdue articles are skipped: the
    /// startup warning, the dashboard and the overdue alert already cover them.
    /// </summary>
    /// <returns>How many new messages were stored.</returns>
    public async Task<int> RunOnceAsync(
        IReadOnlyList<KnowledgeArticle> articles,
        DateTimeOffset now,
        INotificationOutbox outbox,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(articles);
        ArgumentNullException.ThrowIfNull(outbox);

        var settings = options.Value;

        if (!settings.Enabled || !settings.IsUsable())
        {
            return 0;
        }

        var intervalDays = knowledgeOptions.Value.ReviewIntervalDays;
        var horizon = now.AddDays(settings.LeadDays);

        var candidates = articles
            .Select(article => (Article: article, Next: KnowledgeReview.NextReviewOn(article, intervalDays)))
            .Where(entry => entry.Next is { } next && next > now && next <= horizon)
            .Select(entry => (entry.Article, Next: entry.Next!.Value))
            .OrderBy(entry => entry.Next)
            .ThenBy(entry => entry.Article.Id, StringComparer.Ordinal)
            .Take(settings.BatchLimit)
            .ToList();

        var queued = 0;

        foreach (var (article, next) in candidates)
        {
            var owner = string.IsNullOrWhiteSpace(article.Owner) ? null : article.Owner.Trim();
            var email = settings.EmailFor(owner);

            if (email is null)
            {
                logger.LogWarning(
                    "Knowledge article {Id} is due for review on {NextReview:yyyy-MM-dd}, but owner {Owner} has no reminder email configured.",
                    article.Id,
                    next,
                    owner ?? "(none)");
                continue;
            }

            // The body and the keywords are not reminded: the message names the article and its dates
            // so the owner knows what to open. Quoting the article into mail would take corpus text
            // out of the reviewed page and into a mailbox.
            var notification = new CustomerNotification(
                email,
                owner ?? email,
                $"Knowledge article {article.Id} is due for review on {next:yyyy-MM-dd}",
                $"""
                Hello {owner ?? email},

                Knowledge article {article.Id} ("{article.Title}") is due for review on {next:yyyy-MM-dd}.

                Owner: {owner ?? "(none)"}
                Next review: {next:yyyy-MM-dd}

                Please review the article and update its reviewed_by, reviewed_at and next_review fields.
                """);

            if (await outbox.EnqueueAsync(notification, DedupeKey(article.Id, next), cancellationToken))
            {
                queued++;
            }
        }

        return queued;
    }

    /// <summary>The key that limits an article to one reminder for each review date.</summary>
    public static string DedupeKey(string articleId, DateTimeOffset nextReviewAt) =>
        $"{DedupeKeyPrefix}:{articleId}:{nextReviewAt:yyyy-MM-dd}";
}

/// <summary>
/// Runs the reminder pass on a timer. A failed pass is logged and the next tick tries again, the same
/// way the notification outbox worker behaves.
/// </summary>
public sealed class KnowledgeReviewReminderWorker(
    IServiceScopeFactory scopes,
    KnowledgeIndexHolder knowledge,
    IOptions<KnowledgeReviewReminderOptions> options,
    IClock clock,
    ILogger<KnowledgeReviewReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        if (!settings.Enabled)
        {
            logger.LogInformation("Knowledge review reminders are disabled.");
            return;
        }

        var interval = TimeSpan.FromHours(settings.PollHours);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var reminder = scope.ServiceProvider.GetRequiredService<KnowledgeReviewReminder>();
                var outbox = scope.ServiceProvider.GetRequiredService<INotificationOutbox>();
                var queued = await reminder.RunOnceAsync(
                    knowledge.Current.Articles,
                    clock.UtcNow,
                    outbox,
                    stoppingToken);

                if (queued > 0)
                {
                    logger.LogInformation("Queued {Count} knowledge review reminder(s).", queued);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception failure)
            {
                logger.LogWarning(failure, "The knowledge review reminder pass did not complete.");
            }
        }
    }
}
