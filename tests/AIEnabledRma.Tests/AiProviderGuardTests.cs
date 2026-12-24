using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Privacy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The guard in front of the AI provider: a shared daily cap and a circuit breaker over consecutive
/// provider failures. The cap bounds what a busy day or a loop of client addresses can spend; the
/// breaker stops hammering a provider that is already refusing. Both refuse before the provider is
/// called, record a refusal metric, and leave the pipeline to return its fail-closed fallback.
/// </summary>
public sealed class AiProviderGuardTests
{
    private const string ArticleId = "kb-0001";

    [Fact]
    public async Task Calls_pass_through_and_keep_the_provider_name()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(new ProviderGuardOptions(), time);
        var inner = new StubChatModel();
        var model = new GuardedChatModel(inner, guard);

        var completion = await model.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("stub-provider", model.ProviderName);
        Assert.Equal("ok", completion.Text);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task The_daily_cap_refuses_without_calling_the_provider_and_resets_on_the_next_utc_day()
    {
        using var listener = new RefusalListener();
        var before = listener.Count(RmaMetrics.RefusalDailyCap);

        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 23, 59, 30, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 2, FailureThreshold = 10, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel();
        var model = new GuardedChatModel(inner, guard);

        await model.CompleteAsync(Request(), CancellationToken.None);
        await model.CompleteAsync(Request(), CancellationToken.None);

        var error = await Assert.ThrowsAsync<ProviderCallRefusedException>(
            () => model.CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(RmaMetrics.RefusalDailyCap, error.Reason);
        Assert.Equal("stub-provider", error.ProviderName);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(before + 1, listener.Count(RmaMetrics.RefusalDailyCap));

        // 31 seconds later it is the next UTC day: the counter resets without a restart.
        time.Advance(TimeSpan.FromSeconds(31));
        await model.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(3, inner.Calls);
        Assert.Equal(before + 1, listener.Count(RmaMetrics.RefusalDailyCap));
    }

    [Fact]
    public async Task Consecutive_failures_open_the_circuit_until_a_successful_probe_closes_it()
    {
        using var listener = new RefusalListener();
        var before = listener.Count(RmaMetrics.RefusalCircuitOpen);

        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 100, FailureThreshold = 2, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel { Failure = new InvalidOperationException("provider down") };
        var model = new GuardedChatModel(inner, guard);

        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));

        var refused = await Assert.ThrowsAsync<ProviderCallRefusedException>(
            () => model.CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(RmaMetrics.RefusalCircuitOpen, refused.Reason);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(before + 1, listener.Count(RmaMetrics.RefusalCircuitOpen));

        // After the cooldown one probe is allowed; a success closes the breaker.
        inner.Failure = null;
        time.Advance(TimeSpan.FromSeconds(60));
        await model.CompleteAsync(Request(), CancellationToken.None);
        await model.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(4, inner.Calls);
        Assert.Equal(before + 1, listener.Count(RmaMetrics.RefusalCircuitOpen));
    }

    [Fact]
    public async Task A_failed_probe_reopens_the_circuit_for_another_cooldown()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 100, FailureThreshold = 1, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel { Failure = new InvalidOperationException("provider down") };
        var model = new GuardedChatModel(inner, guard);

        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<ProviderCallRefusedException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(1, inner.Calls);

        time.Advance(TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(2, inner.Calls);

        // The failed probe opened the breaker again for a full cooldown.
        await Assert.ThrowsAsync<ProviderCallRefusedException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.ThrowsAsync<ProviderCallRefusedException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(2, inner.Calls);

        inner.Failure = null;
        time.Advance(TimeSpan.FromSeconds(1));
        await model.CompleteAsync(Request(), CancellationToken.None);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task A_success_resets_the_failure_count()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 100, FailureThreshold = 2, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel { Failure = new InvalidOperationException("provider down") };
        var model = new GuardedChatModel(inner, guard);

        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        inner.Failure = null;
        await model.CompleteAsync(Request(), CancellationToken.None);

        // The success cleared the failure count, so one more failure is not a threshold yet.
        inner.Failure = new InvalidOperationException("provider down");
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        inner.Failure = null;
        await model.CompleteAsync(Request(), CancellationToken.None);

        inner.Failure = new InvalidOperationException("provider down");
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<ProviderCallRefusedException>(() => model.CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(6, inner.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_does_not_count_as_a_provider_failure()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 100, FailureThreshold = 1, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel
        {
            Behavior = token =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new ChatCompletion { Text = "ok" });
            },
        };
        var model = new GuardedChatModel(inner, guard);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => model.CompleteAsync(Request(), cancellation.Token));

        // A failure would have opened the breaker at threshold one; the next call still reaches the
        // provider because the cancellation was the caller leaving, not the provider failing.
        await model.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_successful_call_that_started_before_the_breaker_opened_does_not_close_it()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 100, FailureThreshold = 2, CooldownSeconds = 60 },
            time);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<ChatCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var inner = new StubChatModel
        {
            Behavior = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstStarted.TrySetResult();
                    return releaseFirst.Task;
                }

                return Task.FromException<ChatCompletion>(new InvalidOperationException("provider down"));
            },
        };
        var model = new GuardedChatModel(inner, guard);

        var inFlight = model.CompleteAsync(Request(), CancellationToken.None);
        await firstStarted.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.CompleteAsync(Request(), CancellationToken.None));

        // The two failures opened the breaker while the first call was still in flight. Its late
        // success belongs to the earlier generation and must not close the breaker.
        releaseFirst.SetResult(new ChatCompletion { Text = "ok" });
        await inFlight;

        var refused = await Assert.ThrowsAsync<ProviderCallRefusedException>(
            () => model.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(RmaMetrics.RefusalCircuitOpen, refused.Reason);

        inner.Behavior = null;
        time.Advance(TimeSpan.FromSeconds(60));
        await model.CompleteAsync(Request(), CancellationToken.None);
        await model.CompleteAsync(Request(), CancellationToken.None);
        Assert.Equal(5, inner.Calls);
    }

    [Fact]
    public async Task A_refused_call_makes_triage_use_the_fail_closed_fallback()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var guard = new ProviderCallGuard(
            new ProviderGuardOptions { MaxCallsPerDay = 1, FailureThreshold = 5, CooldownSeconds = 60 },
            time);
        var inner = new StubChatModel { Text = Verdict() };
        var pipeline = new TriagePipeline(
            new GuardedChatModel(inner, guard),
            new FakeRetriever
            {
                Articles =
                [
                    new RetrievedArticle
                    {
                        Id = ArticleId,
                        Title = "Unit will not power on",
                        Category = "power",
                        Score = 0.9,
                        Snippet = "Check the indicator and the supply.",
                    },
                ],
            },
            new ScopeGuard(
                new ScopeGuardOptions(),
                [["indicator", "power", "turn", "won't", "wont", "dark", "unit", "light"]]),
            new PiiRedactor(),
            Options.Create(new RmaPolicyOptions { HumanReviewConfidenceThreshold = 0.45 }),
            Options.Create(new TriagePipelineOptions()),
            new FakeClock(time.GetUtcNow()),
            NullLogger<TriagePipeline>.Instance);

        var first = await pipeline.TriageAsync(TriageRequest(), CancellationToken.None);
        var second = await pipeline.TriageAsync(TriageRequest(), CancellationToken.None);

        Assert.False(first.UsedFallback);
        Assert.True(second.UsedFallback);
        Assert.Equal("model-call-failed", second.FailureReason);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public void The_document_reports_both_refusal_reasons_before_the_first_call()
    {
        using var snapshot = new MetricsSnapshot();
        var text = snapshot.Render();

        Assert.Contains("rma_chat_refusals_total{reason=\"daily-cap\"} 0", text, StringComparison.Ordinal);
        Assert.Contains("rma_chat_refusals_total{reason=\"circuit-open\"} 0", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MaxCallsPerDay", "-1")]
    [InlineData("FailureThreshold", "0")]
    [InlineData("CooldownSeconds", "0")]
    public void Invalid_guard_settings_fail_at_startup(string key, string value)
    {
        using var services = BuildProvider(($"Ai:ProviderGuard:{key}", value));

        var error = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<ProviderGuardOptions>>().Value);

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_guard_defaults_protect_a_deployment_with_no_configuration()
    {
        using var services = BuildProvider();
        var options = services.GetRequiredService<IOptions<ProviderGuardOptions>>().Value;

        Assert.Equal(2000, options.MaxCallsPerDay);
        Assert.Equal(5, options.FailureThreshold);
        Assert.Equal(60, options.CooldownSeconds);

        Assert.Equal(
            AiServiceCollectionExtensions.ExampleLocalProviderName,
            services.GetRequiredService<IChatModel>().ProviderName);
    }

    private static ServiceProvider BuildProvider(params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => setting.Value))
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiProvider(configuration);
        return services.BuildServiceProvider();
    }

    private static ChatRequest Request() => new()
    {
        Messages = [new ChatMessage { Role = "user", Content = "the light is dark" }],
    };

    private static TriageRequest TriageRequest() => new()
    {
        Devices =
        [
            new TriageDeviceContext
            {
                SerialNumber = "SN-1",
                ProductName = "Vertex Widget",
                Model = "VW-100",
                Sku = "VW-100-BLK",
                ProductCategory = "power",
                IsInWarranty = true,
                ScopeTokens = new HashSet<string>(["Vertex Widget"], StringComparer.OrdinalIgnoreCase),
            },
        ],
        Conversation = [],
        CustomerStatement = "the indicator light is dark and it will not turn on",
        CorrelationId = "guard-test",
    };

    private static string Verdict() => $$"""
        {
          "resolved": false,
          "confidence": 0.8,
          "summary": "The supply is not reaching the unit.",
          "problem_category_code": "power.supply",
          "steps": [
            { "instruction": "Reseat the supply connector.", "article_id": "{{ArticleId}}" }
          ],
          "article_ids": ["{{ArticleId}}"]
        }
        """;

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubChatModel : IChatModel
    {
        public string ProviderName => "stub-provider";

        public int Calls { get; private set; }

        public Exception? Failure { get; set; }

        public string Text { get; set; } = "ok";

        public Func<CancellationToken, Task<ChatCompletion>>? Behavior { get; set; }

        public Task<ChatCompletion> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
        {
            Calls++;

            if (Behavior is not null)
            {
                return Behavior(cancellationToken);
            }

            return Failure is not null
                ? Task.FromException<ChatCompletion>(Failure)
                : Task.FromResult(new ChatCompletion { Text = Text });
        }
    }

    /// <summary>Reads the refusal counter's series so each test asserts the change it caused.</summary>
    private sealed class RefusalListener : IDisposable
    {
        private readonly ConcurrentDictionary<string, long> _totals = new(StringComparer.Ordinal);
        private readonly MeterListener _listener;

        public RefusalListener()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == RmaMetrics.MeterName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };

            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (instrument.Name != RmaMetrics.ChatRefusals.Name)
                {
                    return;
                }

                var reason = string.Empty;
                foreach (var tag in tags)
                {
                    if (tag.Key == "reason")
                    {
                        reason = tag.Value?.ToString() ?? string.Empty;
                    }
                }

                _totals.AddOrUpdate(reason, value, (_, current) => current + value);
            });

            _listener.Start();
        }

        public long Count(string reason) => _totals.TryGetValue(reason, out var total) ? total : 0;

        public void Dispose() => _listener.Dispose();
    }
}
