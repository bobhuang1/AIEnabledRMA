using System.Threading.RateLimiting;
using AIEnabledRma.Domain.Operations;

namespace AIEnabledRma.Web.Security;

/// <summary>
/// A fixed-window limiter whose count lives in the shared store, so a limit holds across all web
/// instances instead of giving each one its own allowance.
/// </summary>
public sealed class SharedFixedWindowRateLimiter(
    IRateLimitStore store,
    string key,
    int permitLimit,
    TimeSpan window,
    TimeProvider? timeProvider = null) : RateLimiter
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public override TimeSpan? IdleDuration => window;

    protected override RateLimitLease AttemptAcquireCore(int permitCount) =>
        AcquireAsyncCore(permitCount, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        if (permitCount <= 0)
        {
            return new Lease(true);
        }

        if (permitCount > permitLimit)
        {
            return new Lease(false);
        }

        try
        {
            var count = await store.CountAndIncrementAsync(
                key,
                _time.GetUtcNow(),
                window,
                cancellationToken);

            return new Lease(count <= permitLimit);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // The store already counts in this process when the database cannot answer. If it
            // still fails, admit the request: a broken abuse counter must not take the site down.
            return new Lease(true);
        }
    }

    public override RateLimiterStatistics? GetStatistics() => null;

    private sealed class Lease(bool acquired) : RateLimitLease
    {
        public override bool IsAcquired => acquired;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }
}
