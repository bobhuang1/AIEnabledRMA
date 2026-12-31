using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Common;
using AIEnabledRma.Domain.Knowledge;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Privacy;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Store;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AIEnabledRma.Tests;

/// <summary>
/// The three counters an operator reads instead of the log, pinned where they are recorded: a
/// triage by the class the workflow acts on, a retrieval the vector store could not answer, and a
/// payment the provider refused. Each test reads the meter through its own
/// <see cref="MeterListener"/> and asserts the change it caused, so a counter that stops being
/// written fails here rather than being noticed when a dashboard goes flat.
/// </summary>
public sealed class MetricsTests
{
    private const string ArticleId = "kb-0001";

    [Fact]
    public async Task A_triage_is_counted_by_the_class_the_workflow_acts_on()
    {
        using var listener = new CounterListener();

        await AssertCounts(listener, RmaMetrics.Guided, () =>
            Pipeline(Verdict()).Pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken));

        await AssertCounts(listener, RmaMetrics.Resolved, () =>
            Pipeline(Verdict(resolved: true)).Pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken));

        // The threshold is the workflow's own 0.45, so a verdict below it is the queue's case.
        await AssertCounts(listener, RmaMetrics.Review, () =>
            Pipeline(Verdict(confidence: 0.2)).Pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_refused_question_and_a_failed_model_call_are_counted_apart()
    {
        using var listener = new CounterListener();

        var refused = await Pipeline(Verdict())
            .Pipeline.TriageAsync(Request("what is the weather in paris"), TestContext.Current.CancellationToken);

        Assert.True(refused.RefusedByScopeGuard);
        Assert.Equal(1, listener.Count(
            "rma.triage.outcomes",
            [("outcome", RmaMetrics.Refused), ("reason", "")]));

        var failed = await Pipeline(fails: new HttpRequestException("provider down"))
            .Pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(failed.UsedFallback);
        Assert.Equal(1, listener.Count(
            "rma.triage.outcomes",
            [("outcome", RmaMetrics.Failed), ("reason", "model-call-failed")]));
    }

    [Fact]
    public async Task A_retrieval_the_store_could_not_answer_is_counted_with_its_reason()
    {
        using var listener = new CounterListener();

        var before = listener.Count("rma.retrieval.fallbacks", [("reason", "store")]);

        // A port nothing listens on is the outage the counter exists for: the hybrid retriever
        // catches it, answers from the lexical list and says why.
        await using var nowhere = NpgsqlDataSource.Create(
            "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=placeholder;Timeout=2");

        var hybrid = new HybridKnowledgeRetriever(
            new PgVectorKnowledgeStore(nowhere, new HashingEmbeddingModel()),
            new CannedRetriever(),
            Options.Create(new VectorStoreOptions()),
            Options.Create(new RagOptions()),
            NullLogger<HybridKnowledgeRetriever>.Instance);

        var result = await hybrid.RetrieveAsync(
            new KnowledgeRetrievalQuery
            {
                Query = "screen stays black",
                ScopeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                TopK = 3,
            },
            TestContext.Current.CancellationToken);

        Assert.Contains(result.Articles, article => article.Id == "kb-0004");
        Assert.Equal(before + 1, listener.Count("rma.retrieval.fallbacks", [("reason", "store")]));
    }

    [Fact]
    public async Task A_payment_the_provider_refused_is_counted_with_its_stage()
    {
        using var listener = new CounterListener();

        var before = listener.Count("rma.payments.failures", [("stage", "authorize")]);

        var gateway = new StripePaymentGateway(
            new HttpClient(new RefusingStripe()) { BaseAddress = new Uri("https://api.stripe.test/") },
            Options.Create(new StripeOptions
            {
                SecretKey = "sk_test_synthetic_placeholder",
                WebhookSecret = "whsec_synthetic_placeholder",
            }),
            NullLogger<StripePaymentGateway>.Instance);

        var result = await gateway.AuthorizeAsync(
            new PaymentAuthorizationRequest
            {
                RmaNumber = "RMA-2026-00042",
                Amount = new Money(69m, "USD"),
                Purpose = PaymentPurpose.Deposit,
                CaptureMode = PaymentCaptureMode.ManualLater,
                CustomerEmail = "test@example.com",
                PaymentMethodToken = "pm_card_visa",
            },
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(before + 1, listener.Count("rma.payments.failures", [("stage", "authorize")]));
    }

    /// <summary>
    /// A model call is counted twice: what the provider said it used, and how long the customer
    /// waited. Both are recorded where the call is made, so a real provider's cost is a number on the
    /// scrape rather than a reading of the provider's dashboard.
    /// </summary>
    [Fact]
    public async Task A_model_call_records_its_tokens_and_its_wait()
    {
        using var listener = new CounterListener();

        var (pipeline, model) = Pipeline();
        var provider = model.ProviderName;

        var result = await pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken);

        Assert.False(result.UsedFallback);

        // Measured by count, not by value: the stub reports no usage, so the two token series exist
        // with a zero and the assertion is that both halves were recorded at all.
        Assert.Equal(1, listener.Measurements("rma.chat.tokens", [("direction", "prompt"), ("provider", provider)]));
        Assert.Equal(1, listener.Measurements("rma.chat.tokens", [("direction", "completion"), ("provider", provider)]));

        Assert.Equal(1, listener.Measurements("rma.chat.duration", [("provider", provider), ("result", RmaMetrics.ChatOk)]));
        Assert.Equal(0, listener.Measurements("rma.chat.duration", [("provider", provider), ("result", RmaMetrics.ChatFailed)]));
    }

    /// <summary>
    /// A provider that refuses is a duration labelled failed and no tokens: the wait is the number
    /// that says a provider is refusing slowly, and a zero token count would read as a free request.
    /// </summary>
    [Fact]
    public async Task A_failed_model_call_records_its_wait_and_no_tokens()
    {
        using var listener = new CounterListener();

        var (pipeline, model) = Pipeline(fails: new HttpRequestException("provider down"));
        var provider = model.ProviderName;

        var result = await pipeline.TriageAsync(Request(), TestContext.Current.CancellationToken);

        Assert.True(result.UsedFallback);

        Assert.Equal(1, listener.Measurements("rma.chat.duration", [("provider", provider), ("result", RmaMetrics.ChatFailed)]));
        Assert.Equal(0, listener.Measurements("rma.chat.tokens", [("direction", "prompt"), ("provider", provider)]));
        Assert.Equal(0, listener.Measurements("rma.chat.tokens", [("direction", "completion"), ("provider", provider)]));
    }

    [Fact]
    public void The_document_reports_the_model_wait_histogram_in_prometheus_format()
    {
        using var snapshot = new MetricsSnapshot();

        RmaMetrics.RecordChat("stub", TimeSpan.FromSeconds(25), new ChatCompletion { Text = "ok" });
        RmaMetrics.RecordChat("stub", TimeSpan.FromMilliseconds(250), new ChatCompletion { Text = "ok" });

        var text = snapshot.Render();

        Assert.Contains("# TYPE rma_chat_duration_seconds histogram", text, StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_bucket{provider=\"stub\",result=\"ok\",le=\"0.5\"} 1",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_bucket{provider=\"stub\",result=\"ok\",le=\"20\"} 1",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_bucket{provider=\"stub\",result=\"ok\",le=\"30\"} 2",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_bucket{provider=\"stub\",result=\"ok\",le=\"+Inf\"} 2",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_sum{provider=\"stub\",result=\"ok\"} 25.25",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "rma_chat_duration_seconds_count{provider=\"stub\",result=\"ok\"} 2",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_document_reports_the_review_queue_gauge_without_a_counter_suffix()
    {
        using var snapshot = new MetricsSnapshot();

        RmaMetrics.RecordReviewQueueOpen(12);
        var text = snapshot.Render();

        Assert.Contains("# TYPE rma_review_queue_open gauge", text, StringComparison.Ordinal);
        Assert.Contains("rma_review_queue_open 12", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rma_review_queue_open_total", text, StringComparison.Ordinal);

        RmaMetrics.RecordReviewQueueOpen(3);
        Assert.Contains("rma_review_queue_open 3", snapshot.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_document_reports_the_overdue_knowledge_review_gauge()
    {
        using var snapshot = new MetricsSnapshot();

        RmaMetrics.RecordKnowledgeReviewOverdue(2);
        var text = snapshot.Render();

        Assert.Contains("# TYPE rma_knowledge_review_overdue gauge", text, StringComparison.Ordinal);
        Assert.Contains("rma_knowledge_review_overdue 2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rma_knowledge_review_overdue_total", text, StringComparison.Ordinal);

        RmaMetrics.RecordKnowledgeReviewOverdue(0);
        Assert.Contains("rma_knowledge_review_overdue 0", snapshot.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_document_reports_the_outbox_gauges()
    {
        using var snapshot = new MetricsSnapshot();

        RmaMetrics.RecordNotificationOutboxFailed(2);
        RmaMetrics.RecordNotificationOutboxOldestPending(TimeSpan.FromMinutes(5));
        var text = snapshot.Render();

        Assert.Contains("# TYPE rma_notifications_outbox_failed gauge", text, StringComparison.Ordinal);
        Assert.Contains("rma_notifications_outbox_failed 2", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE rma_notifications_outbox_oldest_pending_seconds gauge", text, StringComparison.Ordinal);
        Assert.Contains("rma_notifications_outbox_oldest_pending_seconds 300", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rma_notifications_outbox_failed_total", text, StringComparison.Ordinal);

        RmaMetrics.RecordNotificationOutboxFailed(0);
        RmaMetrics.RecordNotificationOutboxOldestPending(TimeSpan.Zero);
        Assert.Contains("rma_notifications_outbox_failed 0", snapshot.Render(), StringComparison.Ordinal);
        Assert.Contains("rma_notifications_outbox_oldest_pending_seconds 0", snapshot.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_document_reports_every_counter_before_the_first_request()
    {
        using var snapshot = new MetricsSnapshot();
        var text = snapshot.Render();

        // A series at zero and a series that is missing are different answers to "is anything
        // being counted", and a fresh host has to give the first one.
        Assert.Contains("# TYPE rma_triage_outcomes_total counter", text, StringComparison.Ordinal);
        Assert.Contains("rma_triage_outcomes_total{outcome=\"guided\",reason=\"\"} 0", text, StringComparison.Ordinal);
        Assert.Contains("rma_retrieval_fallbacks_total{reason=\"store\"} 0", text, StringComparison.Ordinal);
        Assert.Contains("rma_payments_failures_total{stage=\"webhook\"} 0", text, StringComparison.Ordinal);

        RmaMetrics.RecordTriage(
            new TriageResult { Verdict = new TriageVerdict { Confidence = 0.9 }, Sources = [] },
            0.45);

        Assert.Contains(
            "rma_triage_outcomes_total{outcome=\"guided\",reason=\"\"} 1",
            snapshot.Render(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_web_host_serves_the_counters_behind_the_operator_gate()
    {
        var program = File
            .ReadAllText(Path.Combine(RepositoryRoot(), "src", "AIEnabledRma.Web", "Program.cs"))
            .ReplaceLineEndings("\n");

        // The same gate, key and refusal as /health's detail. A public /metrics would publish how
        // the deployment is behaving to anyone who can reach the proxy.
        Assert.Contains("app.MapGet(\"/metrics\"", program, StringComparison.Ordinal);
        Assert.Contains("RagAdminGate.IsAllowed(context, operatorKey)", program, StringComparison.Ordinal);
        Assert.Contains("Results.NotFound()", program, StringComparison.Ordinal);
        Assert.Contains("text/plain; version=0.0.4", program, StringComparison.Ordinal);

        // Started with the host, not with the first scrape: a listener that began later would
        // report the measurements before it as zero for the life of the process.
        Assert.Contains("var metrics = new MetricsSnapshot();", program, StringComparison.Ordinal);
    }

    private static async Task AssertCounts(
        CounterListener listener, string outcome, Func<Task<TriageResult>> triage)
    {
        var before = listener.Count("rma.triage.outcomes", [("outcome", outcome), ("reason", "")]);

        await triage();

        Assert.Equal(before + 1, listener.Count("rma.triage.outcomes", [("outcome", outcome), ("reason", "")]));
    }

    private static (TriagePipeline Pipeline, StubChatModel Model) Pipeline(
        string? output = null,
        Exception? fails = null)
    {
        var model = fails is null
            ? new StubChatModel(new ChatCompletion { Text = output ?? Verdict() })
            : new StubChatModel(fails);

        // The words this fixture treats as on-topic, spelled out so the refusal case does not
        // depend on what the shipped corpus happens to contain.
        var guard = new ScopeGuard(
            new ScopeGuardOptions(),
            [["indicator", "power", "turn", "won't", "wont", "dark", "unit", "light"]]);

        var pipeline = new TriagePipeline(
            model,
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
            guard,
            new PiiRedactor(),
            Options.Create(new RmaPolicyOptions { HumanReviewConfidenceThreshold = 0.45 }),
            Options.Create(new TriagePipelineOptions()),
            new FakeClock(DateTimeOffset.UtcNow),
            NullLogger<TriagePipeline>.Instance);

        return (pipeline, model);
    }

    private static TriageRequest Request(string statement = "the indicator light is dark and it will not turn on") => new()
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
        CustomerStatement = statement,
        CorrelationId = "metrics-test",
    };

    private static string Verdict(bool resolved = false, double confidence = 0.8) => $$"""
        {
          "resolved": {{(resolved ? "true" : "false")}},
          "confidence": {{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
          "summary": "The supply is not reaching the unit.",
          "problem_category_code": "power.supply",
          "steps": [
            { "instruction": "Reseat the supply connector.", "article_id": "{{ArticleId}}" }
          ],
          "article_ids": ["{{ArticleId}}"]
        }
        """;

    /// <summary>Reads the meter the way a host's listener does, and keeps totals per series.</summary>
    /// <remarks>
    /// Two callbacks, because a counter is a <c>long</c> and the duration histogram is a <c>double</c>:
    /// a listener that only subscribed to <c>long</c> would read every counter here and silently miss
    /// the histogram, which is the instrument a model-wait rule reads. <see cref="Measurements"/> is
    /// how many times a series was recorded, which is what a token count of zero cannot show.
    /// </remarks>
    private sealed class CounterListener : IDisposable
    {
        private readonly ConcurrentDictionary<string, long> _totals = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, double> _sums = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> _measurements = new(StringComparer.Ordinal);
        private readonly MeterListener _listener;

        public CounterListener()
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
                var key = Key(instrument.Name, Tags(tags));
                _totals.AddOrUpdate(key, value, (_, existing) => existing + value);
                _measurements.AddOrUpdate(key, 1, (_, existing) => existing + 1);
            });

            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                var key = Key(instrument.Name, Tags(tags));
                _sums.AddOrUpdate(key, value, (_, existing) => existing + value);
                _measurements.AddOrUpdate(key, 1, (_, existing) => existing + 1);
            });

            _listener.Start();
        }

        public long Count(string instrument, (string Key, string Value)[] tags) =>
            _totals.TryGetValue(Key(instrument, tags), out var value) ? value : 0;

        /// <summary>How many times a series was recorded, which a total of zero cannot show.</summary>
        public long Measurements(string instrument, (string Key, string Value)[] tags) =>
            _measurements.TryGetValue(Key(instrument, tags), out var value) ? value : 0;

        /// <summary>The sum of a histogram's observations, in its own unit.</summary>
        public double Sum(string instrument, (string Key, string Value)[] tags) =>
            _sums.TryGetValue(Key(instrument, tags), out var value) ? value : 0;

        private static string Key(string instrument, (string Key, string Value)[] tags) =>
            $"{instrument}|{string.Join(",", tags
                .OrderBy(tag => tag.Key, StringComparer.Ordinal)
                .Select(tag => $"{tag.Key}={tag.Value}"))}";

        private static (string Key, string Value)[] Tags(
            ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            [.. tags.ToArray().Select(tag => (tag.Key, tag.Value?.ToString() ?? string.Empty))];

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>The lexical list the hybrid retriever falls back to, with one article in it.</summary>
    private sealed class CannedRetriever : IKnowledgeRetriever
    {
        public Task<KnowledgeRetrievalResult> RetrieveAsync(
            KnowledgeRetrievalQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult(new KnowledgeRetrievalResult
            {
                Articles =
                [
                    new RetrievedArticle
                    {
                        Id = "kb-0004",
                        Title = "Screen stays black",
                        Category = "display",
                        Score = 1,
                        Snippet = "Check the backlight.",
                    },
                ],
            });
    }

    /// <summary>A Stripe endpoint that refuses every request the way a declined card does.</summary>
    private sealed class RefusingStripe : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent(
                    """{"error":{"message":"Your card was declined."}}""",
                    Encoding.UTF8,
                    "application/json"),
            });
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }
}
