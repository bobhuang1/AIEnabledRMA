using AIEnabledRma.Data;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Web;

/// <summary>
/// Publishes the numbers an operator reads without opening the dashboard: the open human-review
/// queue, overdue knowledge articles, failed customer messages and the age of the oldest message
/// still waiting to send. Each is a gauge, so a growing queue or a stuck outbox can alert someone
/// before the dashboard is opened.
/// </summary>
public sealed class OperationsGaugeProbe(
    IServiceScopeFactory scopes,
    KnowledgeIndexHolder knowledge,
    IClock clock,
    IOptions<KnowledgeBaseOptions> knowledgeOptions,
    ILogger<OperationsGaugeProbe> logger) : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            await PollAsync(stoppingToken);

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        try
        {
            var options = knowledgeOptions.Value;
            var overdue = KnowledgeReview.Due(knowledge.Current.Articles, clock.UtcNow, options.ReviewIntervalDays);
            RmaMetrics.RecordKnowledgeReviewOverdue(overdue.Count);
        }
        catch (Exception failure)
        {
            // The gauge is one more reading; the database gauges below must still be polled.
            logger.LogDebug(failure, "Could not count overdue knowledge articles.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var operations = scope.ServiceProvider.GetRequiredService<IOperationsRepository>();
            var open = await operations.CountOpenReviewItemsAsync(budget.Token);

            RmaMetrics.RecordReviewQueueOpen(open);

            // A message that stopped retrying and a message that has waited too long are different
            // faults: the first says delivery failed, the second says the sender is not draining.
            var outbox = await operations.NotificationOutboxHealthAsync(budget.Token);

            RmaMetrics.RecordNotificationOutboxFailed(outbox.Failed);
            RmaMetrics.RecordNotificationOutboxOldestPending(
                outbox.OldestPendingCreatedAtUtc is { } oldest && clock.UtcNow > oldest
                    ? clock.UtcNow - oldest
                    : TimeSpan.Zero);
        }
        catch (OperationCanceledException)
        {
            if (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("The operations gauge poll ran out of time.");
            }
        }
        catch (Exception failure)
        {
            // A liveness probe must not be the thing that crashes the host; the next minute tries again.
            logger.LogDebug(failure, "Could not read the review queue or outbox counts.");
        }
    }
}
