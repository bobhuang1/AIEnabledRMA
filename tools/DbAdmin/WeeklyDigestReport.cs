using System.Globalization;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>
/// One weekly digest read: the open human-review items and the customer messages that failed
/// delivery in the window.
/// </summary>
public sealed record WeeklyDigest(
    IReadOnlyList<ReviewItem> OpenItems,
    IReadOnlyList<NotificationOutboxMessage> FailedNotifications,
    DateTimeOffset Since,
    DateTimeOffset Now,
    int WindowDays)
{
    public int OpenCount => OpenItems.Count;

    public int FailedCount => FailedNotifications.Count;
}

/// <summary>
/// What `DbAdmin weekly-digest` prints, and the email it can enqueue for an operator. Kept out of
/// the top-level program so a test can pin the wording, the window and the once-per-week key.
/// </summary>
public static class WeeklyDigestReport
{
    public const int DefaultDays = 7;

    public const int DefaultTake = 100;

    /// <summary>Reads the open queue and the failed messages created inside the window.</summary>
    public static async Task<WeeklyDigest> ReadAsync(
        IOperationsRepository operations,
        DateTimeOffset now,
        int days,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        var since = now.AddDays(-days);
        var open = await operations.OpenReviewItemsAsync(take, cancellationToken);
        var failed = await operations.FailedNotificationsAsync(take, cancellationToken);
        var inWindow = failed
            .Where(message => message.CreatedAtUtc >= since)
            .ToList();

        return new WeeklyDigest(open, inWindow, since, now, days);
    }

    public static IReadOnlyList<string> Format(WeeklyDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);

        var lines = new List<string>
        {
            $"Weekly digest at {digest.Now.UtcDateTime:yyyy-MM-dd HH:mm} UTC, since {digest.Since.UtcDateTime:yyyy-MM-dd} ({digest.WindowDays} day(s)):",
            string.Empty,
            $"  open review items:     {digest.OpenCount}",
        };

        if (digest.OpenCount == 0)
        {
            lines.Add("    (none)");
        }
        else
        {
            foreach (var item in digest.OpenItems)
            {
                lines.Add(
                    $"    {item.CreatedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm}  {item.Source}  {item.Reason}");
            }
        }

        lines.Add($"  failed notifications:  {digest.FailedCount}");

        if (digest.FailedCount == 0)
        {
            lines.Add("    (none)");
        }
        else
        {
            foreach (var message in digest.FailedNotifications)
            {
                lines.Add(
                    $"    {message.CreatedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm}  {message.RecipientEmail}  "
                    + $"{message.Subject}  {message.Attempts} attempt(s)  "
                    + $"{message.LastError ?? "no error recorded"}");
            }
        }

        return lines;
    }

    public static string Summary(WeeklyDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);

        if (digest.OpenCount == 0 && digest.FailedCount == 0)
        {
            return $"Weekly digest: no open review items and no failed customer messages in the last {digest.WindowDays} day(s).";
        }

        return $"Weekly digest: {digest.OpenCount} open review item(s) and {digest.FailedCount} failed customer message(s) in the last {digest.WindowDays} day(s).";
    }

    /// <summary>
    /// The digest email's duplicate guard: one message per recipient per ISO week, so a scheduler
    /// that retries the command in the same week does not send the digest twice.
    /// </summary>
    public static string DedupeKey(DateTimeOffset now, string recipient)
    {
        var week = ISOWeek.GetWeekOfYear(now.UtcDateTime);
        var year = ISOWeek.GetYear(now.UtcDateTime);

        return $"weekly-digest:{year:0000}-W{week:00}:{recipient.Trim().ToLowerInvariant()}";
    }

    public static CustomerNotification CreateEmail(string recipient, WeeklyDigest digest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentNullException.ThrowIfNull(digest);

        var lines = Format(digest);
        var body = string.Join("\n", lines) + "\n\n" + Summary(digest);

        return new CustomerNotification(
            recipient.Trim(),
            "Operator",
            $"RMA weekly digest {digest.Now.UtcDateTime:yyyy-MM-dd}",
            body);
    }

    /// <summary>
    /// Stores the digest email in the notification outbox; true when this call stored it, false
    /// when a message with the same weekly key already exists.
    /// </summary>
    public static Task<bool> EnqueueEmailAsync(
        INotificationOutbox outbox,
        string recipient,
        WeeklyDigest digest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(digest);

        return outbox.EnqueueAsync(
            CreateEmail(recipient, digest),
            DedupeKey(digest.Now, recipient),
            cancellationToken);
    }
}
