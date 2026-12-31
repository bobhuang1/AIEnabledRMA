using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Web.Notifications;

/// <summary>
/// Sends due customer messages from the outbox. A row is claimed with a conditional update before
/// the send, so two web instances cannot deliver the same row at the same time. A failure is
/// stored on the row and retried after the backoff delay until the attempt limit makes it Failed.
/// </summary>
public sealed class NotificationOutboxProcessor(
    RmaDbContext db,
    ICustomerNotifier notifier,
    IClock clock,
    IOptions<NotificationOutboxOptions> options,
    ILogger<NotificationOutboxProcessor> logger)
{
    public async Task<int> DeliverDueAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = clock.UtcNow;

        var due = await db.NotificationOutbox
            .AsNoTracking()
            .Where(message => message.Status == NotificationStatuses.Pending
                && message.NextAttemptAtUtc <= now)
            .OrderBy(message => message.NextAttemptAtUtc)
            .Take(settings.BatchSize)
            .ToListAsync(cancellationToken);

        var sent = 0;

        foreach (var message in due)
        {
            var claimedUntil = now + TimeSpan.FromSeconds(settings.LeaseSeconds);

            var claimed = await db.NotificationOutbox
                .Where(row => row.Id == message.Id
                    && row.Status == NotificationStatuses.Pending
                    && row.NextAttemptAtUtc <= now)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.NextAttemptAtUtc, claimedUntil),
                    cancellationToken);

            if (claimed != 1)
            {
                continue;
            }

            try
            {
                await notifier.NotifyAsync(
                    new CustomerNotification(
                        message.RecipientEmail,
                        message.RecipientName,
                        message.Subject,
                        message.Body),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                var attempts = message.Attempts + 1;
                var exhausted = attempts >= settings.MaxAttempts;
                var error = Truncate($"{failure.GetType().Name}: {failure.Message}", 1000);
                var nextAttempt = exhausted ? now : now + settings.RetryDelay(attempts);

                await db.NotificationOutbox
                    .Where(row => row.Id == message.Id && row.Status == NotificationStatuses.Pending)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(row => row.Status, exhausted ? NotificationStatuses.Failed : NotificationStatuses.Pending)
                            .SetProperty(row => row.Attempts, attempts)
                            .SetProperty(row => row.LastAttemptAtUtc, now)
                            .SetProperty(row => row.LastError, error)
                            .SetProperty(row => row.NextAttemptAtUtc, nextAttempt),
                        cancellationToken);

                RmaMetrics.RecordNotificationFailure("smtp");

                if (exhausted)
                {
                    logger.LogWarning(
                        failure,
                        "Customer message {Key} failed after {Attempts} attempt(s) and will not be retried.",
                        message.DedupeKey,
                        attempts);
                }
                else
                {
                    logger.LogWarning(
                        failure,
                        "Customer message {Key} failed on attempt {Attempt}; retrying at {NextAttempt}.",
                        message.DedupeKey,
                        attempts,
                        nextAttempt);
                }

                continue;
            }

            // The lease value is the optimistic lock: if the send outlived the lease and another pass
            // claimed the row again (extending NextAttemptAtUtc), this stale worker must not mark the
            // newer delivery Sent and count it twice.
            var markedSent = await db.NotificationOutbox
                .Where(row => row.Id == message.Id
                    && row.Status == NotificationStatuses.Pending
                    && row.NextAttemptAtUtc == claimedUntil)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.Status, NotificationStatuses.Sent)
                        .SetProperty(row => row.Attempts, message.Attempts + 1)
                        .SetProperty(row => row.LastAttemptAtUtc, now)
                        .SetProperty(row => row.LastError, (string?)null)
                        .SetProperty(row => row.SentAtUtc, now),
                    cancellationToken);

            if (markedSent == 1)
            {
                sent++;
            }
        }

        return sent;
    }

    private static string Truncate(string value, int max) => value[..Math.Min(value.Length, max)];
}

/// <summary>Runs the outbox sender on a timer; a failed pass is logged and the next tick tries again.</summary>
public sealed class NotificationOutboxWorker(
    IServiceScopeFactory scopes,
    IOptions<NotificationOutboxOptions> options,
    ILogger<NotificationOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.PollSeconds);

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
                var processor = scope.ServiceProvider.GetRequiredService<NotificationOutboxProcessor>();
                await processor.DeliverDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception failure)
            {
                logger.LogWarning(failure, "The notification outbox pass did not complete.");
            }
        }
    }
}
