using AIEnabledRma.Data;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AIEnabledRma.Web;

/// <summary>
/// Publishes the number of open human-review items as a gauge, so a growing queue can alert
/// someone before the dashboard is opened.
/// </summary>
public sealed class ReviewQueueGaugeProbe(
    IServiceScopeFactory scopes,
    ILogger<ReviewQueueGaugeProbe> logger) : BackgroundService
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
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var operations = scope.ServiceProvider.GetRequiredService<IOperationsRepository>();
            var open = await operations.CountOpenReviewItemsAsync(budget.Token);

            RmaMetrics.RecordReviewQueueOpen(open);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogDebug("The review queue gauge poll ran out of time.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception failure)
        {
            // A liveness probe must not be the thing that crashes the host; the next minute tries again.
            logger.LogDebug(failure, "Could not read the open review queue count.");
        }
    }
}
