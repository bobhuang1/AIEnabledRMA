using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Data;

/// <summary>
/// The PostgreSQL notification outbox. The unique key on <c>dedupe_key</c> is the duplicate guard:
/// one insert statement stores the message or reports that the key already exists, so a repeated
/// action cannot add a second copy.
/// </summary>
public sealed class EfNotificationOutbox(RmaDbContext db, IClock clock) : INotificationOutbox
{
    // {3} is the customer id. A message with no customer carries Guid.Empty, and NULLIF stores it
    // as SQL NULL: raw SQL parameters here cannot carry DBNull or a null object, and a real
    // customer id is always created by Guid.NewGuid so it is never empty.
    private const string InsertOnce = """
        INSERT INTO notification_outbox
            (id, dedupe_key, recipient_email, customer_id, recipient_name, subject, body, status,
             attempts, created_at_utc, next_attempt_at_utc)
        VALUES ({0}, {1}, {2}, NULLIF({3}, '00000000-0000-0000-0000-000000000000'::uuid), {4}, {5}, {6}, {7}, {8}, {9}, {10})
        ON CONFLICT (dedupe_key) DO NOTHING
        """;

    public async Task<bool> EnqueueAsync(
        CustomerNotification notification,
        string dedupeKey,
        CancellationToken cancellationToken,
        Guid? customerId = null)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentException.ThrowIfNullOrWhiteSpace(dedupeKey);

        var now = clock.UtcNow;

        var inserted = await db.Database.ExecuteSqlRawAsync(
            InsertOnce,
            [
                Guid.NewGuid(),
                Truncate(dedupeKey.Trim(), 200),
                Truncate(notification.RecipientEmail, 320),
                customerId ?? Guid.Empty,
                Truncate(notification.RecipientName, 256),
                Truncate(notification.Subject, 512),
                notification.Body,
                NotificationStatuses.Pending,
                0,
                now,
                now,
            ],
            cancellationToken);

        return inserted == 1;
    }

    private static string Truncate(string value, int max) => value[..Math.Min(value.Length, max)];
}
