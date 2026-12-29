using AIEnabledRma.Domain.Abstractions;

namespace AIEnabledRma.Domain.Operations;

public static class NotificationStatuses
{
    public const string Pending = "Pending";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

/// <summary>
/// One customer message stored before delivery. The row is the record that the message must be
/// sent; a sender retries a pending row with backoff until it is sent or reaches the attempt limit.
/// </summary>
public sealed class NotificationOutboxMessage
{
    public required Guid Id { get; set; }

    /// <summary>The key that prevents the same message from being stored twice.</summary>
    public required string DedupeKey { get; set; }

    public required string RecipientEmail { get; set; }

    /// <summary>
    /// The customer the message belongs to, when the sender knew one: erasure finds the rows by
    /// this id even after the customer's address changed. Null for a message with no customer
    /// behind it, such as a knowledge-review reminder.
    /// </summary>
    public Guid? CustomerId { get; set; }

    public required string RecipientName { get; set; }

    public required string Subject { get; set; }

    public required string Body { get; set; }

    public required DateTimeOffset CreatedAtUtc { get; set; }

    public string Status { get; set; } = NotificationStatuses.Pending;

    public int Attempts { get; set; }

    public DateTimeOffset NextAttemptAtUtc { get; set; }

    public DateTimeOffset? LastAttemptAtUtc { get; set; }

    public DateTimeOffset? SentAtUtc { get; set; }

    public string? LastError { get; set; }
}

/// <summary>Settings for storing and retrying customer messages.</summary>
public sealed class NotificationOutboxOptions
{
    public const string SectionName = "Notifications:Outbox";

    public int MaxAttempts { get; set; } = 5;

    public int RetryBaseDelaySeconds { get; set; } = 60;

    public int MaxRetryDelaySeconds { get; set; } = 3600;

    public int LeaseSeconds { get; set; } = 300;

    public int BatchSize { get; set; } = 20;

    public int PollSeconds { get; set; } = 15;

    public bool IsUsable() =>
        MaxAttempts > 0
        && RetryBaseDelaySeconds > 0
        && MaxRetryDelaySeconds >= RetryBaseDelaySeconds
        && LeaseSeconds > 0
        && BatchSize > 0
        && PollSeconds > 0;

    /// <summary>The wait after the given failed attempt: exponential, with the configured cap.</summary>
    public TimeSpan RetryDelay(int attempt)
    {
        var exponent = Math.Min(Math.Max(attempt, 1) - 1, 30);
        var seconds = RetryBaseDelaySeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelaySeconds));
    }
}

/// <summary>What the outbox gauges read: messages that stopped retrying, and the oldest message still waiting.</summary>
public sealed record NotificationOutboxHealth(int Failed, DateTimeOffset? OldestPendingCreatedAtUtc);

/// <summary>Stores customer messages before any sender sees them.</summary>
public interface INotificationOutbox
{
    /// <summary>
    /// Stores one message. A message with the same <paramref name="dedupeKey"/> is not stored twice,
    /// so a repeated action or a retried request cannot create a second copy. <paramref name="customerId"/>
    /// is the customer the message is about, when there is one, so erasure can find the row later.
    /// </summary>
    Task<bool> EnqueueAsync(
        CustomerNotification notification,
        string dedupeKey,
        CancellationToken cancellationToken,
        Guid? customerId = null);
}
