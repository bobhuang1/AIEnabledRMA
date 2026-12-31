using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Web.Security;

/// <summary>
/// Removes expired rate-limit windows on a timer, instead of on every counted request.
/// </summary>
/// <remarks>
/// The limiter used to delete old rows on each request, which put a write on the hot path for every
/// visitor. The sweep keeps the table bounded without adding work to the request that is being
/// limited. A failed sweep is logged and retried on the next tick; the limiter still counts.
/// </remarks>
public sealed class RateLimitWindowSweep(
    IServiceScopeFactory scopes,
    ILogger<RateLimitWindowSweep> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private static readonly TimeSpan WindowAge = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        do
        {
            await SweepOnceAsync(stoppingToken);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RmaDbContext>();
            var cutoff = DateTimeOffset.UtcNow - WindowAge;

            var removed = await db.RateLimitWindows
                .Where(window => window.WindowStartUtc < cutoff)
                .ExecuteDeleteAsync(cancellationToken);

            if (removed > 0)
            {
                logger.LogInformation("Removed {Count} expired rate-limit window(s).", removed);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The rate-limit window sweep did not complete.");
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
