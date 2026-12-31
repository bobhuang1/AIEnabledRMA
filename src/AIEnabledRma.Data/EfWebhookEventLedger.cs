using AIEnabledRma.Domain.Operations;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Data;

/// <summary>
/// The PostgreSQL implementation of <see cref="IWebhookEventLedger"/>. The primary key on
/// <c>event_id</c> is the lock: one statement inserts the delivery and reports whether it inserted
/// anything, so two retries racing each other cannot both answer "first". The same transaction then
/// files whatever the delivery asks for, so a delivery cannot be recorded as handled with its effect
/// missing.
/// </summary>
/// <remarks>
/// Written as SQL rather than through <c>Add</c> and a caught unique violation because a tracked
/// entity survives a successful save: the second delivery of the same event would then conflict in
/// the identity map before it ever reached the database, which is an exception the ledger is
/// supposed to answer with <c>false</c>. <c>ON CONFLICT DO NOTHING</c> is one round trip and leaves
/// no state behind.
/// </remarks>
public sealed class EfWebhookEventLedger(RmaDbContext db) : IWebhookEventLedger
{
    private const string InsertOnce =
        "INSERT INTO webhook_events (event_id, type, received_at_utc) VALUES ({0}, {1}, {2}) "
        + "ON CONFLICT (event_id) DO NOTHING";

    public async Task<bool> TryAcceptAsync(
        ProcessedWebhookEvent delivery,
        WebhookEffect? effect,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        // The context enables retries, and EF refuses a user transaction outside the strategy: a
        // retried attempt has to take the whole thing again, insert included.
        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var inserted = await db.Database.ExecuteSqlRawAsync(
                InsertOnce,
                [delivery.EventId, delivery.Type, delivery.ReceivedAtUtc],
                cancellationToken);

            // Zero rows: an earlier delivery of this event already holds the row, and the effect it
            // filed is the only one that should exist.
            if (inserted != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            if (effect is not null)
            {
                await FileEffectAsync(effect, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        });
    }

    private const string LockProvider = "SELECT pg_advisory_xact_lock(hashtext({0})::bigint)";

    /// <summary>
    /// Files the effect, or merges it into the item already filed for the same provider refund or
    /// dispute id. The lock and the unique index hold the dedupe when two different event ids for one
    /// provider object arrive at the same time.
    /// </summary>
    private async Task FileEffectAsync(WebhookEffect effect, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(effect.Item.ProviderId))
        {
            await LinkAsync(effect, cancellationToken);
            db.ReviewItems.Add(effect.Item);
            return;
        }

        var providerId = effect.Item.ProviderId;
        await db.Database.ExecuteSqlRawAsync(LockProvider, [providerId], cancellationToken);

        var existing = await db.ReviewItems.FirstOrDefaultAsync(
            item => item.ProviderId == providerId,
            cancellationToken);

        if (existing is null)
        {
            await LinkAsync(effect, cancellationToken);
            db.ReviewItems.Add(effect.Item);
            return;
        }

        // A later delivery can carry the return link the first one lacked. Resolve it into the
        // incoming item, then copy only the facts that changed so the original item keeps its id,
        // creation time, resolution and any link it already has.
        if (existing.RmaRequestId is null)
        {
            await LinkAsync(effect, cancellationToken);
            if (effect.Item.RmaRequestId is not null)
            {
                existing.RmaRequestId = effect.Item.RmaRequestId;
                existing.CustomerId = effect.Item.CustomerId;
            }
        }

        Merge(existing, effect);
    }

    private static void Merge(ReviewItem existing, WebhookEffect effect)
    {
        var incoming = effect.Item;

        if (!string.IsNullOrWhiteSpace(incoming.ProviderState))
        {
            existing.ProviderState = incoming.ProviderState;
        }

        if (incoming.ProviderAmount is not null && !string.IsNullOrWhiteSpace(incoming.ProviderCurrencyCode))
        {
            existing.ProviderAmount = incoming.ProviderAmount;
            existing.ProviderCurrencyCode = incoming.ProviderCurrencyCode;
        }

        if (!string.IsNullOrWhiteSpace(incoming.Reason))
        {
            existing.Reason = incoming.Reason;
        }

        if (!string.IsNullOrWhiteSpace(incoming.Explanation)
            && (existing.RmaRequestId is null || !string.IsNullOrWhiteSpace(effect.RmaNumber)))
        {
            existing.Explanation = incoming.Explanation;
        }
    }

    /// <summary>
    /// Points the item at the return the delivery names, inside the transaction that files it.
    /// </summary>
    /// <remarks>
    /// A number that matches nothing leaves the item unlinked rather than unmade: a payment that
    /// failed is still a person's problem even when the return it mentions is gone or was never
    /// created, and refusing the delivery over the link would trade a visible payment for a tidy
    /// foreign key.
    /// </remarks>
    private async Task LinkAsync(WebhookEffect effect, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(effect.RmaNumber))
        {
            return;
        }

        var named = await db.RmaRequests
            .AsNoTracking()
            .Where(request => request.RmaNumber == effect.RmaNumber)
            .Select(request => new { request.Id, request.CustomerId })
            .FirstOrDefaultAsync(cancellationToken);

        if (named is null)
        {
            return;
        }

        effect.Item.RmaRequestId = named.Id;
        effect.Item.CustomerId = named.CustomerId;
    }
}
