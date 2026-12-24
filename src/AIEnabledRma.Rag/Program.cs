using AIEnabledRma.Domain;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Configuration;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;

// The container readiness probe, answered before the builder exists: a probe must not open the
// database, read the corpus or bind a port to report that the host is ready. The image has no shell
// for the shared bash probe the other services use, so this host asks itself the same question with
// its own runtime - HealthProbe.cs says why that is better than shipping a busybox to ask it.
if (args is ["--health-check"])
{
    // Set through ExitCode rather than `return n`: a top-level `return 0` here would oblige every
    // other path in this file, up to the host's own blocking Run, to return an int as well.
    Environment.ExitCode = await HealthProbe.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);

// The same rule the web and tool-server hosts apply, from the same place: a Production deployment
// left on a development password, a placeholder or an unreadable connection string starts cleanly
// and fails at the first query, so it refuses to start instead. Checked only when a database is
// configured - a lexical-only RAG host never opens the store, which is how the production compose
// file runs it, and demanding a credential it does not use would turn a valid deployment into a
// crash loop. The rule is applied here rather than by calling EnsureSafe, because a RAG host has no
// model provider and no operator sign-in to check.
if (builder.Environment.IsProduction())
{
    var databaseProblems = ProductionConfiguration.DatabaseProblems(builder.Configuration, requireDatabase: false);

    if (databaseProblems.Count > 0)
    {
        throw ProductionConfigurationGuard.Refusal(databaseProblems.ToArray());
    }
}

builder.Services.AddRag(builder.Configuration);

var app = builder.Build();

// Which commit this process is, before any guard can refuse to start: the container that dies on a
// drifted corpus is the one whose log is read afterwards, and it should name itself in the first
// lines. The value is the build's - the one the image label also carries - not a guess from a
// working tree that, inside the image, has no history in it.
app.Logger.LogInformation("AIEnabledRma.Rag revision {Revision}", BuildRevision.Value);

// One id per request, on the response and in the log scope, matching the Web host's rule.
app.Use(async (context, next) =>
{
    var id = RequestId.Resolve(context.Request.Headers[RequestId.HeaderName]);
    context.TraceIdentifier = id;
    context.Items[RequestId.ItemKey] = id;
    context.Response.Headers[RequestId.HeaderName] = id;
    context.Response.OnStarting(() =>
    {
        context.Response.Headers[RequestId.HeaderName] = id;
        return Task.CompletedTask;
    });

    using (app.Logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = id }))
    {
        await next();
    }
});

// Stays open: a liveness probe that says nothing about the corpus. Everything else below is
// operational, and sits behind RagAdminGate.
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// The key is read once at startup. Rotating it means restarting the host, which is the same
// operation that already applies a knowledge-base change, so it adds no new procedure.
var adminKey = app.Configuration[RagAdminGate.ApiKeyConfigurationKey];

// A keyless host outside Development is a misconfiguration that looks like a working one, so it
// fails here rather than serving the operational endpoints to a proxy on the same machine.
RagAdminGate.EnsureStartupAllowed(adminKey, app.Environment.IsDevelopment());

// The corpus is a second startup precondition, checked before anything is mapped. Resolving the
// load result here is also what makes the initial load eager: a host that only reads its corpus
// when the first request arrives can report healthy indefinitely while serving nothing, and the
// guard would never run.
var loadedAtStartup = app.Services.GetRequiredService<KnowledgeBaseLoadResult>();
KnowledgeBaseGate.EnsureStartupAllowed(loadedAtStartup, app.Environment.IsDevelopment());

var operations = app.MapGroup(string.Empty)
    .AddEndpointFilter(async (context, next) =>
        RagAdminGate.IsAllowed(context.HttpContext, adminKey)
            ? await next(context)
            : Results.NotFound());

// Reports what the retriever would actually load, and any per-file load errors. This is the
// first thing to check when retrieval looks wrong, because a silently empty corpus produces
// a confidently unhelpful assistant rather than an error. It names the directory it read and
// every file that failed to parse, which is why it is gated.
// Injects the holder rather than KnowledgeIndex itself. A KnowledgeIndex registered in DI
// would be captured once and never refreshed, so after a reload these endpoints would keep
// reporting the old corpus while the reload endpoint claimed success.
operations.MapGet("/diagnostics", (KnowledgeIndexHolder holder) =>
{
    var index = holder.Current;

    return Results.Ok(new
    {
        knowledgeBasePath = index.RootPath,
        loadedAtUtc = index.LoadedAtUtc,
        articleCount = index.Articles.Count,
        errors = index.LoadErrors,
        articles = index.Articles
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .Select(a => new
            {
                a.Id,
                a.Title,
                a.Category,
                productScope = a.ProductScope,
                keywordCount = a.Keywords.Count,
            }),
    });
});

// Performs a real retrieval and returns the ranked, scoped result. Deterministic, so it is
// usable as a test surface as well as an operational check.
operations.MapPost("/retrieve", (RetrieveRequest request, KnowledgeIndexHolder holder, HttpContext context) =>
{
    // Bounded like TopK below: the query and the scope list are tokenized and matched against
    // every article, so their size is what a single request makes the host spend (plan S11).
    if ((request.Query?.Length ?? 0) > RetrieveRequest.MaxQueryLength
        || (request.ProductTokens?.Length ?? 0) > RetrieveRequest.MaxProductTokens)
    {
        return Results.BadRequest(new
        {
            error = $"Query is limited to {RetrieveRequest.MaxQueryLength} characters and ProductTokens to {RetrieveRequest.MaxProductTokens} entries.",
        });
    }

    var result = holder.Current.Search(new KnowledgeRetrievalQuery
    {
        Query = request.Query ?? string.Empty,
        ScopeTokens = PreTriageRules.BuildScopeTokens(request.ProductFamily, request.ProductTokens),
        CategoryHints = request.ProductFamily is null
            ? []
            : [request.ProductFamily],

        // Clamped rather than trusted. This is a diagnostic surface, but an unbounded TopK
        // lets one request ask for the entire corpus, which turns a health check into a
        // memory-amplification vector.
        TopK = Math.Clamp(request.TopK ?? 3, 1, 25),
        CorrelationId = context.Items[RequestId.ItemKey] as string,
    });

    return Results.Ok(new
    {
        result.CorpusOutOfScope,
        count = result.Articles.Count,
        articles = result.Articles,
    });
});

// Rebuilds the index from disk. Refuses to publish a corpus that produced load errors, so a
// broken article can never replace a working one. Intended for development and for an
// operator applying a reviewed knowledge-base change; it is not a file watcher.
operations.MapPost("/rag/reload", async (
    IServiceProvider services,
    KnowledgeIndexHolder holder,
    IRagReloadAudit audit,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    // Recorded whether the swap succeeds or is refused. A refusal is an attempt too, and after a
    // bad deploy the question is who asked and what the corpus looked like at the time; a
    // success-only record answers neither.
    var before = holder.Current.Articles.Count;
    var started = System.Diagnostics.Stopwatch.GetTimestamp();

    var reloaded = await services.ReloadAsync(cancellationToken);

    audit.Record(new RagReloadAttempt
    {
        AtUtc = DateTimeOffset.UtcNow,
        Caller = RagAdminGate.DescribeCaller(adminKey),
        RemoteAddress = context.Connection.RemoteIpAddress?.ToString(),
        Succeeded = reloaded,
        ArticleCountBefore = before,
        ArticleCountAfter = holder.Current.Articles.Count,
        DurationMilliseconds = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
    });

    return reloaded
        ? Results.Ok(new { status = "reloaded" })
        : Results.Problem(
            title: "Reload refused",
            detail: "The knowledge base produced load errors. The previous index is still "
                + "in service. See GET /diagnostics for the per-file errors.",
            statusCode: StatusCodes.Status422UnprocessableEntity);
});

app.Run();

internal sealed record RetrieveRequest
{
    public const int MaxQueryLength = 4000;

    public const int MaxProductTokens = 32;

    public string Query { get; init; } = string.Empty;

    public string? ProductFamily { get; init; }

    public string[]? ProductTokens { get; init; }

    public int? TopK { get; init; }
}

/// <summary>Exposed so the test project can reference this assembly's entry point types.</summary>
public partial class Program
{
    protected Program() { }
}

/// <summary>
/// Anchor type for <c>WebApplicationFactory&lt;RagAppAnchor&gt;</c>.
/// </summary>
/// <remarks>
/// The factory only needs a public type from the assembly under test to locate its content root
/// and entry point. This project cannot be identified by its generated <c>Program</c>, because
/// the RAG, MCP and Web projects each declare one and the test project references all three.
/// </remarks>
public sealed class RagAppAnchor
{
}
