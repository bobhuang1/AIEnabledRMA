using System.Net;
using System.Text.RegularExpressions;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Rules;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Privacy;
using AIEnabledRma.Web.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// One request id from the HTTP edge through triage, retrieval and the audit rows.
/// </summary>
public sealed class RequestIdTests
{
    // ---------- the shared rule ----------

    [Theory]
    [InlineData("client-request-0001")]
    [InlineData("abc12345")]
    [InlineData("trace_id.ABC-123")]
    public void A_safe_supplied_id_is_kept(string supplied)
    {
        Assert.Equal(supplied, RequestId.Resolve(supplied));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("contains a space")]
    [InlineData("contains/slash")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public void A_missing_or_unsafe_id_is_replaced_with_a_fresh_one(string? supplied)
    {
        var resolved = RequestId.Resolve(supplied);

        Assert.NotEqual(supplied, resolved);
        Assert.Matches(new Regex("^[0-9a-f]{32}$"), resolved);
    }

    [Fact]
    public void A_supplied_id_is_trimmed_before_it_is_checked()
    {
        Assert.Equal("trimmed-request-01", RequestId.Resolve("  trimmed-request-01  "));
    }

    // ---------- Web middleware ----------

    [Fact]
    public async Task The_middleware_echoes_a_safe_id_on_the_response_and_in_the_log_scope()
    {
        var logger = new ScopeRecordingLogger<RequestIdMiddleware>();
        var called = false;
        var middleware = new RequestIdMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            logger);
        var context = new DefaultHttpContext();
        context.Request.Headers[RequestId.HeaderName] = "web-request-0001";

        await middleware.InvokeAsync(context);

        Assert.True(called);
        Assert.Equal("web-request-0001", context.TraceIdentifier);
        Assert.Equal("web-request-0001", context.Items[RequestId.ItemKey]);
        Assert.Equal("web-request-0001", context.Response.Headers[RequestId.HeaderName].ToString());
        Assert.Contains(logger.Scopes, scope =>
            scope.Any(pair => pair.Key == "RequestId" && Equals(pair.Value, "web-request-0001")));
    }

    [Fact]
    public async Task The_middleware_replaces_an_invalid_id_and_still_sets_the_response_header()
    {
        var logger = new ScopeRecordingLogger<RequestIdMiddleware>();
        var middleware = new RequestIdMiddleware(_ => Task.CompletedTask, logger);
        var context = new DefaultHttpContext();
        context.Request.Headers[RequestId.HeaderName] = "bad/id";

        await middleware.InvokeAsync(context);

        var id = context.Response.Headers[RequestId.HeaderName].ToString();
        Assert.Equal(id, context.TraceIdentifier);
        Assert.Equal(id, context.Items[RequestId.ItemKey]);
        Assert.True(RequestId.IsAccepted(id));
        Assert.NotEqual("bad/id", id);
    }

    [Fact]
    public async Task The_middleware_keeps_the_id_on_a_response_after_a_failure()
    {
        var logger = new ScopeRecordingLogger<RequestIdMiddleware>();
        var middleware = new RequestIdMiddleware(
            _ => throw new InvalidOperationException("synthetic request failure"),
            logger);
        var context = new DefaultHttpContext();
        context.Request.Headers[RequestId.HeaderName] = "failure-request-01";

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));

        Assert.Equal("failure-request-01", context.Response.Headers[RequestId.HeaderName].ToString());
        Assert.Equal("failure-request-01", context.TraceIdentifier);
    }

    [Fact]
    public void The_request_context_reads_the_id_from_the_items_and_is_null_without_a_request()
    {
        var context = new DefaultHttpContext();
        context.Items[RequestId.ItemKey] = "context-request-01";
        var accessor = new HttpContextAccessor { HttpContext = context };

        Assert.Equal("context-request-01", new HttpContextRequestContext(accessor).RequestId);
        Assert.Equal("context-request-01", new AIEnabledRma.Mcp.HttpContextRequestContext(accessor).RequestId);

        accessor.HttpContext = null;

        Assert.Null(new HttpContextRequestContext(accessor).RequestId);
        Assert.Null(new AIEnabledRma.Mcp.HttpContextRequestContext(accessor).RequestId);
    }

    [Fact]
    public async Task The_web_host_echoes_or_generates_the_header_on_a_page_and_a_not_found()
    {
        using var factory = new WebHostFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var ct = TestContext.Current.CancellationToken;

        using var pageRequest = new HttpRequestMessage(HttpMethod.Get, "/RmaWizard/Start");
        pageRequest.Headers.Add(RequestId.HeaderName, "web-host-request-01");
        using var page = await client.SendAsync(pageRequest, ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("web-host-request-01", Assert.Single(page.Headers.GetValues(RequestId.HeaderName)));

        using var missing = await client.GetAsync("/no-such-page-for-request-id", ct);

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var generated = Assert.Single(missing.Headers.GetValues(RequestId.HeaderName));
        Assert.True(RequestId.IsAccepted(generated));
        Assert.Matches(new Regex("^[0-9a-f]{32}$"), generated);
    }

    // ---------- triage and retrieval ----------

    [Fact]
    public async Task Triage_uses_the_request_id_for_the_provider_retrieval_and_log_scope()
    {
        var model = new StubModel();
        var retriever = new CapturingRetriever();
        var logger = new ScopeRecordingLogger<TriagePipeline>();
        var pipeline = BuildPipeline(model, retriever, logger);
        const string requestId = "triage-request-0001";

        var result = await pipeline.TriageAsync(
            Request("the indicator light is dark and it will not turn on", requestId),
            TestContext.Current.CancellationToken);

        Assert.False(result.RefusedByScopeGuard);
        Assert.Equal(requestId, Assert.Single(model.Requests).CorrelationId);
        Assert.Equal(requestId, Assert.Single(retriever.Queries).CorrelationId);
        Assert.Contains(logger.Scopes, scope =>
            scope.Any(pair => pair.Key == "RequestId" && Equals(pair.Value, requestId)));
        Assert.Contains(logger.Scopes, scope =>
            scope.Any(pair => pair.Key == "CorrelationId" && Equals(pair.Value, "rma:42")));
    }

    [Fact]
    public async Task A_refusal_row_carries_the_request_id()
    {
        var model = new StubModel();
        var retriever = new CapturingRetriever();
        var refusals = new CapturingRefusalLog();
        var pipeline = BuildPipeline(
            model,
            retriever,
            new ScopeRecordingLogger<TriagePipeline>(),
            refusals);
        const string requestId = "refusal-request-0001";

        var result = await pipeline.TriageAsync(
            Request("please write me a poem about the ocean", requestId),
            TestContext.Current.CancellationToken);

        Assert.True(result.RefusedByScopeGuard);
        var row = Assert.Single(refusals.Rows);
        Assert.Equal(requestId, row.RequestId);
        Assert.False(string.IsNullOrWhiteSpace(row.Reason));
    }

    [Fact]
    public async Task A_direct_caller_without_a_request_id_falls_back_to_the_return_correlation()
    {
        var model = new StubModel();
        var retriever = new CapturingRetriever();
        var refusals = new CapturingRefusalLog();
        var pipeline = BuildPipeline(
            model,
            retriever,
            new ScopeRecordingLogger<TriagePipeline>(),
            refusals);

        await pipeline.TriageAsync(
            Request("the indicator light is dark and it will not turn on", requestId: null),
            TestContext.Current.CancellationToken);

        Assert.Equal("rma:42", Assert.Single(model.Requests).CorrelationId);
        Assert.Equal("rma:42", Assert.Single(retriever.Queries).CorrelationId);

        await pipeline.TriageAsync(
            Request("please write me a poem about the ocean", requestId: null),
            TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(refusals.Rows).RequestId);
    }

    [Fact]
    public async Task The_triage_scope_is_used_for_the_retriever_and_provider_logs()
    {
        var logger = new ScopeRecordingLogger<TriagePipeline>();
        var pipeline = BuildPipeline(new StubModel(), new CapturingRetriever(), logger);

        await pipeline.TriageAsync(
            Request("the indicator light is dark and it will not turn on", "scope-request-0001"),
            TestContext.Current.CancellationToken);

        Assert.Contains(logger.Scopes, scope =>
            scope.Any(pair => pair.Key == "RequestId" && Equals(pair.Value, "scope-request-0001")));
        Assert.NotEmpty(logger.Entries);
    }

    // ---------- helpers ----------

    private static TriagePipeline BuildPipeline(
        IChatModel model,
        IKnowledgeRetriever retriever,
        ILogger<TriagePipeline> logger,
        ITriageRefusalLog? refusalLog = null)
    {
        var guard = new ScopeGuard(
            new ScopeGuardOptions(),
            [["indicator", "power", "turn", "won't", "wont", "dark", "unit", "light"]]);

        return new TriagePipeline(
            model,
            retriever,
            guard,
            new PiiRedactor(),
            Options.Create(new RmaPolicyOptions { HumanReviewConfidenceThreshold = 0.45 }),
            Options.Create(new TriagePipelineOptions()),
            new FakeClock(DateTimeOffset.UtcNow),
            logger,
            refusalLog);
    }

    private static TriageRequest Request(string statement, string? requestId) => new()
    {
        Devices =
        [
            new TriageDeviceContext
            {
                SerialNumber = "SN-1",
                ProductName = "Vertex Widget",
                Model = "VW-100",
                Sku = "VW-100-BLK",
                FirmwareVersion = "1.2.3",
                ProductCategory = "power",
                IsInWarranty = true,
                ScopeTokens = new HashSet<string>(["Vertex Widget"], StringComparer.OrdinalIgnoreCase),
            },
        ],
        Conversation = [],
        CustomerStatement = statement,
        CorrelationId = "rma:42",
        RequestId = requestId,
    };

    private sealed class WebHostFactory : WebApplicationFactory<global::WebAppAnchor>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Rma", "Host=localhost;Database=unused;Username=x;Password=placeholder");
            builder.UseSetting("OperatorAuth:DevSignIn", "true");
        }
    }

    private sealed class ScopeRecordingLogger<T> : ILogger<T>
    {
        public List<IReadOnlyList<KeyValuePair<string, object?>>> Scopes { get; } = [];

        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                Scopes.Add(pairs.ToList());
            }

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(formatter(state, exception));
    }

    private sealed class StubModel : IChatModel
    {
        public string ProviderName => "stub";

        public List<ChatRequest> Requests { get; } = [];

        public Task<ChatCompletion> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);

            return Task.FromResult(new ChatCompletion
            {
                Text =
                    """
                    {
                      "resolved": false,
                      "confidence": 0.8,
                      "summary": "The supply is not reaching the unit.",
                      "problem_category_code": "power",
                      "steps": [
                        { "instruction": "Reseat the supply connector.", "article_id": "kb-0001" }
                      ],
                      "article_ids": ["kb-0001"]
                    }
                    """,
            });
        }
    }

    private sealed class CapturingRetriever : IKnowledgeRetriever
    {
        public List<KnowledgeRetrievalQuery> Queries { get; } = [];

        public Task<KnowledgeRetrievalResult> RetrieveAsync(
            KnowledgeRetrievalQuery query,
            CancellationToken cancellationToken)
        {
            Queries.Add(query);

            return Task.FromResult(new KnowledgeRetrievalResult
            {
                Articles =
                [
                    new RetrievedArticle
                    {
                        Id = "kb-0001",
                        Title = "Unit will not power on",
                        Category = "power",
                        Score = 0.9,
                        Snippet = "Check the indicator and the supply.",
                    },
                ],
            });
        }
    }

    private sealed class CapturingRefusalLog : ITriageRefusalLog
    {
        public List<TriageRefusal> Rows { get; } = [];

        public Task RecordAsync(TriageRefusal refusal, CancellationToken cancellationToken = default)
        {
            Rows.Add(refusal);
            return Task.CompletedTask;
        }
    }
}

/// <summary>The request id columns as PostgreSQL stores them.</summary>
public sealed class RequestIdPersistenceTests : IAsyncLifetime
{
    private readonly LiveDatabase _database = new("rma_request_id");

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task Request_ids_are_stored_on_refusal_and_tool_call_rows()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var migration = _database.CreateContext())
        {
            await migration.Database.MigrateAsync(ct);
        }

        await using (var write = _database.CreateContext())
        {
            await new EfTriageRefusalLog(write).RecordAsync(
                new TriageRefusal
                {
                    Id = Guid.NewGuid(),
                    AtUtc = DateTimeOffset.UtcNow,
                    Reason = "off-topic",
                    Statement = "redacted statement",
                    RequestId = "refusal-row-request-01",
                },
                ct);

            await new EfToolAuditSink(write).RecordAsync(
                new ToolCallRecord
                {
                    Tool = "find_device",
                    Caller = "http-client:agent-1",
                    ArgumentHashes = [],
                    ResultCount = 0,
                    LatencyMs = 1,
                    Refused = false,
                    RequestId = "tool-row-request-0001",
                    AtUtc = DateTimeOffset.UtcNow,
                },
                ct);

            await new EfToolAuditSink(write).RecordAsync(
                new ToolCallRecord
                {
                    Tool = "find_device",
                    Caller = "stdio:local",
                    ArgumentHashes = [],
                    ResultCount = 0,
                    LatencyMs = 1,
                    Refused = false,
                    AtUtc = DateTimeOffset.UtcNow,
                },
                ct);
        }

        await using var read = _database.CreateContext();

        var refusal = Assert.Single(await read.TriageRefusals.AsNoTracking().ToListAsync(ct));
        Assert.Equal("refusal-row-request-01", refusal.RequestId);

        var calls = await read.McpToolCalls.AsNoTracking().ToListAsync(ct);
        Assert.Equal(2, calls.Count);
        Assert.Contains(calls, call => call.RequestId == "tool-row-request-0001");
        Assert.Contains(calls, call => call.RequestId is null);
    }
}
