using System.Diagnostics.Metrics;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The shared rate-limit counter falls back to local counting when the database cannot answer, and
/// that fallback is now counted. The periodic sweep, not each request, removes old windows.
/// </summary>
public sealed class RateLimitHardeningTests
{
    [Fact]
    public async Task A_store_that_cannot_reach_the_database_counts_locally_and_records_the_fallback()
    {
        using var listener = new FallbackCounter();
        var before = listener.Count();
        var store = new SharedRateLimitStore(
            new FailingScopeFactory(),
            NullLogger<SharedRateLimitStore>.Instance);
        var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

        var first = await store.CountAndIncrementAsync("wizard:1.2.3.4", now, TimeSpan.FromMinutes(1), CancellationToken.None);
        var second = await store.CountAndIncrementAsync("wizard:1.2.3.4", now, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.Equal(before + 2, listener.Count());
    }

    [Fact]
    public void The_request_path_no_longer_deletes_expired_windows()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "AIEnabledRma.Data", "SharedStateStores.cs"));
        var sweep = File.ReadAllText(Path.Combine(Root(), "src", "AIEnabledRma.Web", "Security", "RateLimitWindowSweep.cs"));

        Assert.DoesNotContain("DELETE FROM rate_limit_windows", source, StringComparison.Ordinal);
        Assert.Contains("ExecuteDeleteAsync", sweep, StringComparison.Ordinal);
        Assert.Contains("RateLimitWindows", sweep, StringComparison.Ordinal);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }

    private sealed class FailingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("database unavailable");
    }

    private sealed class FallbackCounter : IDisposable
    {
        private long _count;
        private readonly MeterListener _listener;

        public FallbackCounter()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == RmaMetrics.MeterName
                        && instrument.Name == "rma.rate_limit.fallbacks")
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _count, value));
            _listener.Start();
        }

        public long Count() => Interlocked.Read(ref _count);

        public void Dispose() => _listener.Dispose();
    }
}
