using System.Threading.RateLimiting;
using AIEnabledRma.Ai;
using AIEnabledRma.Data;
using AIEnabledRma.Domain;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Configuration;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Http;
using AIEnabledRma.Privacy;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Web;
using AIEnabledRma.Web.Notifications;
using AIEnabledRma.Web.Security;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRmaDbContext(builder.Configuration);
builder.Services.AddRmaData(builder.Configuration);
builder.Services.AddRmaDataProtection(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IRequestContext, HttpContextRequestContext>();
builder.Services.AddHostedService<ReviewQueueGaugeProbe>();
builder.Services.AddHostedService<AIEnabledRma.Web.Security.RateLimitWindowSweep>();
builder.Services.AddOptions<OperatorMoneyOptions>()
    .Bind(builder.Configuration.GetSection(OperatorMoneyOptions.SectionName))
    .Validate(
        o => o.IsUsable(),
        $"{OperatorMoneyOptions.SectionName} limits must all be greater than zero.")
    .ValidateOnStart();

// The same in-process corpus the RAG service and the MCP tools use, so all three hosts answer
// a troubleshooting question identically. AddRag also registers the IKnowledgeRetriever that
// TriagePipeline depends on.
// Embedding model first (D4: Ollama by default), so the hybrid retriever AddRag registers when
// Rag:VectorStore:Enabled embeds queries with the same model ingestion used.
builder.Services.AddEmbeddingModel(builder.Configuration);
builder.Services.AddRag(builder.Configuration);

builder.Services.AddAiProvider(builder.Configuration);

builder.Services.AddScoped<IRmaWorkflow, RmaWorkflow>();
builder.Services.AddScoped<ITriageService, TriagePipeline>();

// Where a refused question goes. Scoped with the context it writes through; the pipeline treats a
// failed write as a log line, because the refusal itself has already been decided and the
// customer's answer does not depend on the record being written.
builder.Services.AddScoped<ITriageRefusalLog, EfTriageRefusalLog>();

// The redactor holds no state across requests: each triage call starts its own session, so the
// placeholders it hands the model cannot link two conversations by number.
builder.Services.AddSingleton<IPiiRedactor, PiiRedactor>();

// The model half of the name pass (P3): a chat model that proposes the names the deterministic
// cues cannot see. Off unless switched on, because it spends one more completion per triage and
// needs a chat model that is actually installed. It reads text the redactor has already been
// through, and its candidates are masked by the same session that masks a titled or supplied name.
if (string.Equals(
    builder.Configuration["Privacy:NamePass:Enabled"],
    "true",
    StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<INameRecognizer, ModelNameRecognizer>();
}

// Warranty windows and return windows are date-sensitive, so every date in the flow is read
// through IClock. Singleton, because it holds no state and must not vary between requests.
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton(TimeProvider.System);

// The bundled gateway keeps its authorisations in memory, because the wizard authorises on the
// payment step and captures or voids on a later request. Scoping it to the request would throw
// those authorisations away in between, so it is a singleton. It accepts every positive amount,
// so AddFakePaymentGateway refuses to register it outside Development; replace this call with a
// real provider to charge anything.
//
// Payments:Provider=stripe selects the Stripe gateway (P9, D5) instead.
builder.Services.AddPaymentGateway(
    builder.Configuration,
    builder.Environment.IsDevelopment(),
    builder.Environment.IsProduction());

// Only the thresholds are configuration. The topic vocabulary itself is not: it is read from
// the corpus on first use, because every article already declares the words it is about, and a
// hand-maintained word list is a second description of the domain that drifts from the corpus
// silently — the guard simply starts refusing ordinary phrasings. The guard holds the words it
// was built with, so this runs once per process and is shared.
builder.Services.AddOptions<ScopeGuardOptions>()
    .Bind(builder.Configuration.GetSection(ScopeGuardOptions.SectionName))
    .Validate(
        o => o.MinimumTopicTokenRatio is > 0 and <= 1,
        $"{ScopeGuardOptions.SectionName}:MinimumTopicTokenRatio must be greater than zero and "
        + "at most 1.")
    .ValidateOnStart();
builder.Services.AddSingleton<IScopeGuard>(sp => new ScopeGuard(
    sp.GetRequiredService<IOptions<ScopeGuardOptions>>().Value,
    ScopeGuardVocabulary.Derive(
        sp.GetRequiredService<KnowledgeIndexHolder>().Current.Articles
            .Select(article => new ScopeVocabularyArticle
            {
                Category = article.Category,
                Keywords = article.Keywords,
            }))));

builder.Services.AddOptions<TriagePipelineOptions>()
    .Bind(builder.Configuration.GetSection(TriagePipelineOptions.SectionName))
    .ValidateOnStart();

// Antiforgery is on because every wizard step is a POST that changes the return's state. The
// [ValidateAntiForgeryToken] attributes on the POST actions enforce it.
builder.Services.AddControllersWithViews();

// Operator back office (P10): cookie session, OpenID Connect sign-in when configured.
AIEnabledRma.Web.Security.OperatorAuthSetup.AddOperatorAuth(builder.Services, builder.Configuration, builder.Environment);
builder.Services.AddScoped<AIEnabledRma.Domain.Operations.OperatorService>();

builder.Services.AddOptions<SmtpNotificationOptions>()
    .Bind(builder.Configuration.GetSection(SmtpNotificationOptions.SectionName))
    .Validate(
        o => !o.Enabled
            || (!string.IsNullOrWhiteSpace(o.Host)
                && !string.IsNullOrWhiteSpace(o.FromAddress)
                && o.Port is > 0 and <= 65535),
        $"{SmtpNotificationOptions.SectionName} needs Host, Port and FromAddress when Enabled is true.")
    .ValidateOnStart();

builder.Services.AddSingleton<ICustomerNotifier, SmtpCustomerNotifier>();

builder.Services.AddOptions<NotificationOutboxOptions>()
    .Bind(builder.Configuration.GetSection(NotificationOutboxOptions.SectionName))
    .Validate(
        o => o.IsUsable(),
        $"{NotificationOutboxOptions.SectionName} needs positive attempts, delays, lease, batch and poll values, with MaxRetryDelaySeconds at least RetryBaseDelaySeconds.")
    .ValidateOnStart();
builder.Services.AddScoped<NotificationOutboxProcessor>();
builder.Services.AddHostedService<NotificationOutboxWorker>();

builder.Services.AddOptions<KnowledgeReviewReminderOptions>()
    .Bind(builder.Configuration.GetSection(KnowledgeReviewReminderOptions.SectionName))
    .Validate(
        o => !o.Enabled || o.IsUsable(),
        $"{KnowledgeReviewReminderOptions.SectionName} needs LeadDays, PollHours and BatchLimit greater than zero when Enabled is true.")
    .ValidateOnStart();
builder.Services.AddScoped<KnowledgeReviewReminder>();
builder.Services.AddHostedService<KnowledgeReviewReminderWorker>();

// Abuse control for the POSTs an anonymous visitor can drive over and over: Start writes a
// request and consumes a reference from the sequence, Triage spends a model call, and
// ChooseCustomer runs the device lookups and can create the request. Without a limit, one script
// turns an anonymous form into a free triage API and a way to fill the database. A partition per
// client address with a small fixed window is the cheapest thing that stops that, and the
// allowance is far above anything a person filling in a form produces.
//
// All three share this policy deliberately. A bucket per endpoint would multiply the writes a
// caller gets by the number of steps, and ChooseCustomer is not a cheaper operation to abuse
// than Start: it resolves the same identifiers and can write the same request, so its own
// allowance would only widen the hole.
//
// 30 writes a minute is one every two seconds. A customer needs a page load and a read between
// steps; a script does not. Requests are not queued, so a refused caller finds out immediately
// rather than being parked, and callers behind one NAT address share a partition. That shared
// partition is the known trade-off: the alternative is a global limit, which one caller could
// use to shut the wizard down for everyone.
builder.Services.Configure<WizardOptions>(builder.Configuration.GetSection(WizardOptions.SectionName));

// The chooser's offer list and the rate-limit counters live in the database, so a visitor whose
// next request lands on another web instance still sees the accounts they were offered and is
// counted against the same allowance. Both stores are registered by AddRmaData.
static RateLimitPartition<string> PerAddressFixedWindow(HttpContext context, string policy, int permitLimit)
{
    var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var key = $"{policy}:{address}";

    return RateLimitPartition.Get<string>(
        key,
        partitionKey => new SharedFixedWindowRateLimiter(
            context.RequestServices.GetRequiredService<IRateLimitStore>(),
            partitionKey,
            permitLimit,
            TimeSpan.FromMinutes(1)));
}

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // QueueLimit keeps its default of zero, which is why a refused caller is turned away rather
    // than parked.
    options.AddPolicy(RateLimitPolicies.WizardWrites, context => PerAddressFixedWindow(context, RateLimitPolicies.WizardWrites, 30));

    // The webhook is anonymous and does real work before it can refuse a bad signature. Stripe
    // retries a failed delivery a few times, so 120 a minute per address leaves room for retries
    // and still stops a script from turning the endpoint into a signature-check loop.
    options.AddPolicy(RateLimitPolicies.StripeWebhook, context => PerAddressFixedWindow(context, RateLimitPolicies.StripeWebhook, 120));

    // The proxy probes readiness every 15 seconds (4 a minute). 120 a minute per address is far
    // above that and still bounds a caller that repeatedly makes this host open a database
    // connection.
    options.AddPolicy(RateLimitPolicies.HealthReady, context => PerAddressFixedWindow(context, RateLimitPolicies.HealthReady, 120));
});

// Development only: run the demo on a fixed date (Demo:Today=yyyy-MM-dd), for showing the seeded
// scenarios on a day other than the one they were anchored to.
if (builder.Environment.IsDevelopment()
    && DateOnly.TryParseExact(builder.Configuration["Demo:Today"], "yyyy-MM-dd", out var demoToday))
{
    var demoNow = new DateTimeOffset(demoToday.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    builder.Services.AddSingleton<TimeProvider>(new AIEnabledRma.Web.Security.FixedTimeProvider(demoNow));
    builder.Services.AddSingleton<IClock>(new AIEnabledRma.Web.Security.FixedClock(demoNow));
}

// Production refuses a development database password and plain-http model or embedding
// endpoints, and it refuses to start without the operator identity provider (P11). The last one is
// required rather than optional: the dev sign-in cannot run outside Development, so a deployment
// without OperatorAuth:Authority and ClientId serves an /Operator area whose sign-in can never
// complete — a security surface that looks deployed and answers nobody. The fake gateway and the
// operator key keep the owner's own startup rules.
if (builder.Environment.IsProduction())
{
    ProductionConfiguration.EnsureSafe(builder.Configuration, checkOperatorSignIn: true, checkAllowedHosts: true);
}

var app = builder.Build();

if (app.Environment.IsProduction()
    && string.IsNullOrWhiteSpace(app.Configuration[DataProtectionSetup.KeyPathConfigurationKey]))
{
    app.Logger.LogWarning(
        "{Key} is not set. Data-protection keys stay in the container, so operator sessions and "
        + "antiforgery tokens do not survive a restart and cannot be read by a second web instance.",
        DataProtectionSetup.KeyPathConfigurationKey);
}

// The listener behind /metrics. Created with the host rather than on the first scrape: a listener
// that started later would report every measurement before it as zero, for the life of the process.
var metrics = new MetricsSnapshot();

// Which commit this process is, before any guard below can refuse to start: the same line, from the
// same build argument, as the image label and the RAG host's first line. A container is what an
// operator can ask, and `docker inspect` should not be the only way to get an answer.
app.Logger.LogInformation("AIEnabledRma.Web revision {Revision}", BuildRevision.Value);

// First in the pipeline: every response, including the error page and a static file, carries one
// request id, and every log line written while the request runs has it in its scope.
app.UseMiddleware<RequestIdMiddleware>();

// Response headers for every request, including the static files and the error page. The
// wizard renders no inline script or style, so a strict policy costs nothing: a page that
// cannot load anything but its own CSS and JS cannot be made to exfiltrate the request id
// sitting in the address bar. The payment page's Stripe Elements form is the one third-party
// frame: its script, iframe and API origins are allowed, and everything else stays 'self'.
// frame-ancestors and X-Frame-Options both say no framing, because a clickjacked confirm
// button is a confirmed return.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Frame-Options"] = "DENY";
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self' https://js.stripe.com; style-src 'self'; "
        + "img-src 'self' data:; connect-src 'self' https://api.stripe.com; "
        + "frame-src https://js.stripe.com https://hooks.stripe.com; "
        + "form-action 'self'; frame-ancestors 'none'; base-uri 'self'; object-src 'none'";

    await next();
});

// First in the pipeline, because everything that cares about the caller's address reads
// Connection.RemoteIpAddress and the write limiter partitions on it. Behind a reverse proxy that
// address is the proxy, so without this every customer shares one partition and 30 writes a
// minute throttle the whole site. Only a peer named in ReverseProxy:TrustedProxies may set the
// client address: a caller that sends X-Forwarded-For itself is ignored and limited on its own
// address, which is what stops the header becoming a way to evade the limit.
var trustedProxies = new TrustedProxyOptions();
builder.Configuration.GetSection(TrustedProxyOptions.SectionName).Bind(trustedProxies);
trustedProxies.EnsureStartupAllowed(app.Environment.IsProduction());

if (trustedProxies.IsConfigured)
{
    app.UseForwardedHeaders(trustedProxies.ToForwardedHeadersOptions());
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();

// After routing, because the route values are what identify a capability page. A step addressed by
// the request id is one: the id in the address bar is the whole secret. A shared browser or an
// intermediary that keeps a copy hands the next person on that machine a working link, and expiry
// only bounds drafts — a page for a confirmed return would never expire. no-store is the directive
// that also forbids writing it to disk; no-cache alone would let it be stored and revalidated.
// The antiforgery middleware already marks the pages that render a token, but it leaves the 302 a
// step POSTs unmarked and sends no max-age, so this is not a duplicate of it.
app.Use(async (context, next) =>
{
    if (AnswersWithACapability(context))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
            context.Response.Headers.Pragma = "no-cache";
            return Task.CompletedTask;
        });
    }

    await next();
});

// After routing, because the limiter reads the endpoint's policy metadata, and before
// antiforgery, so a refused request stops before any of the work it was trying to make us do.
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");

// Stripe webhook (P9): signature-verified; a failed or cancelled intent is filed for human review.
if (PaymentGatewayServiceCollectionExtensions.UsesStripe(app.Configuration))
{
    app.MapPost("/payments/stripe/webhook", async (
        HttpContext context,
        IOptions<StripeOptions> stripe,
        AIEnabledRma.Domain.Operations.IWebhookEventLedger webhookEvents,
        TimeProvider time,
        ILogger<StripeOptions> log) =>
    {
        // Bounded before it is read: the endpoint is anonymous, and reading first and measuring
        // after let any client make this host buffer whatever Kestrel's 30 MB limit allowed.
        var payload = await ReadBoundedAsync(context, StripeWebhookMaxBytes);
        if (payload is null)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!StripeWebhookSignature.IsValid(
                payload,
                context.Request.Headers["Stripe-Signature"],
                [stripe.Value.WebhookSecret, stripe.Value.WebhookPreviousSecret],
                time.GetUtcNow(),
                stripe.Value.WebhookToleranceSeconds))
        {
            RmaMetrics.RecordPaymentFailure("webhook");
            return Results.BadRequest();
        }

        // A signed payload this host cannot read must not be answered with a 500: Stripe retries a
        // 500 until it gives up, and the event is then lost twice over — once here and once from the
        // retry queue. The reader turns the document into the delivery and the item it files.
        if (!StripeWebhookReader.TryRead(
                payload,
                time.GetUtcNow(),
                out var delivery,
                out var effect))
        {
            RmaMetrics.RecordPaymentFailure("webhook");
            return Results.BadRequest();
        }

        if (!await webhookEvents.TryAcceptAsync(delivery, effect, context.RequestAborted))
        {
            log.LogInformation("Stripe webhook {Type} {EventId} was already accepted; ignored.", delivery.Type, delivery.EventId);
            return Results.Ok();
        }

        log.LogInformation("Stripe webhook {Type} {EventId} accepted.", delivery.Type, delivery.EventId);
        return Results.Ok();
    }).RequireRateLimiting(RateLimitPolicies.StripeWebhook);
}

// Startup diagnostics, mirroring the RAG service. The wizard depends on two things that can
// each fail independently and both of which look like "the assistant is useless" from the
// customer's side: the corpus and the AI provider.
//
// This endpoint is public, and the counts and the provider name describe the deployment: how big
// the corpus is, how many of its files failed to parse, which model is answering. A caller who is
// nobody gets the same one word the RAG host's /health gives.
//
// The detail sits behind the operator key the RAG host already uses, rather than a second secret
// for one endpoint: the header is compared in fixed time, and when no key is configured only
// loopback is admitted. There is no account system on this host to authenticate against, and
// inventing one for a status page would be a bigger surface than the thing it protects.
var operatorKey = app.Configuration[RagAdminGate.ApiKeyConfigurationKey];

// The same rule, the same key and the same reason as the RAG host's operator endpoints. When no
// key is configured the gate admits loopback, and behind a reverse proxy on the same machine every
// caller is loopback — so a keyless host outside Development would publish how large the corpus is,
// which files failed to parse and which model is answering, to whoever can reach the proxy. That is
// a configuration nobody notices, so it stops the host instead.
RagAdminGate.EnsureStartupAllowed(operatorKey, app.Environment.IsDevelopment());

// The edge's uptime depends on this one path: deploy/Caddyfile probes it on a timer and takes this
// host out of the upstream pool when the answer is not a 200, which is a 503 for every request
// through the proxy. It therefore asks only what readiness means — can this host reach its database
// — and says one word either way, because the path is reachable from the internet through the proxy
// and a readiness answer is not the place to describe which dependency failed.
//
// The container probe asks /health instead, and the two questions are deliberately different: a host
// that lost its database is still running, so liveness stays 200 while readiness turns 503.
// How long readiness may spend reaching the database. The proxy above probes this path every 15 s and
// the context is registered with EnableRetryOnFailure, which turns one failed connect into about a
// minute of retries: measured 57.5 s against a port with nothing listening on it. An answer that
// arrives after the next probe has started is not an answer - the probe that replaced it waits just as
// long - so the check runs against a budget of its own and says "unavailable" when it runs out, which
// is the answer it was going to give anyway.
const int ReadinessBudgetSeconds = 5;

app.MapGet("/health/ready", async (RmaDbContext db, CancellationToken cancellationToken) =>
{
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    budget.CancelAfter(TimeSpan.FromSeconds(ReadinessBudgetSeconds));

    bool ready;

    try
    {
        ready = await db.Database.CanConnectAsync(budget.Token);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        // The budget expired rather than the caller leaving. A client that hung up is the caller's
        // cancellation and is left to unwind as one.
        ready = false;
    }

    return ready
        ? Results.Ok(new { status = "ready" })
        : Results.Json(new { status = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
}).RequireRateLimiting(RateLimitPolicies.HealthReady);

app.MapGet("/health", (
    HttpContext context,
    KnowledgeIndexHolder holder,
    IChatModel chatModel,
    IOperationsRepository operations,
    IClock clock,
    IOptions<KnowledgeBaseOptions> knowledgeOptions,
    CancellationToken cancellationToken) =>
    HealthDetailsAsync(context, operatorKey, holder, chatModel, operations, clock, knowledgeOptions, cancellationToken));

// What triage decided, how retrieval answered and which payments did not complete, without an
// operator reading the log. The same key, gate and refusal as /health's detail: these numbers
// describe the deployment, and a caller who is nobody gets the 404 the other operator endpoints
// give rather than a body that confirms the path exists.
app.MapGet("/metrics", (HttpContext context) =>
    RagAdminGate.IsAllowed(context, operatorKey)
        ? Results.Text(metrics.Render(), "text/plain; version=0.0.4; charset=utf-8")
        : Results.NotFound());

// The nightly reconciliation is a one-shot process on a timer, so a timer that stopped leaves an
// empty review queue behind and nothing else: the same screen a healthy sweep leaves. Its own run
// row is the difference, and the detail carries it beside the corpus and the model rather than
// behind a second endpoint nobody would watch.
static async Task<IResult> HealthDetailsAsync(
    HttpContext context,
    string? operatorKey,
    KnowledgeIndexHolder holder,
    IChatModel chatModel,
    IOperationsRepository operations,
    IClock clock,
    IOptions<KnowledgeBaseOptions> knowledgeOptions,
    CancellationToken cancellationToken)
{
    if (!RagAdminGate.IsAllowed(context, operatorKey))
    {
        return Results.Ok(new { status = "ok" });
    }

    var index = holder.Current;

    return Results.Ok(new
    {
        status = "ok",
        knowledgeBase = new
        {
            articleCount = index.Articles.Count,
            loadErrorCount = index.LoadErrors.Count,
            reviewDueCount = index.Articles.Count(article =>
                KnowledgeReview.IsDue(article, clock.UtcNow, knowledgeOptions.Value.ReviewIntervalDays)),
        },
        ai = new { provider = chatModel.ProviderName },
        reconciliation = await ReconciliationHealthAsync(operations, clock, cancellationToken),
    });
}

static async Task<SweepHealthDetails> ReconciliationHealthAsync(
    IOperationsRepository operations,
    IClock clock,
    CancellationToken cancellationToken)
{
    try
    {
        var last = await operations.LastSweepAsync(SweepSources.PaymentReconciliation, cancellationToken);

        return SweepStatus
            .For(SweepSources.PaymentReconciliation, last, clock.UtcNow, SweepStatus.NightlyStaleAfter)
            .Health();
    }
    catch (Exception failure) when (failure is not OperationCanceledException)
    {
        // Still a liveness answer: the container probe reads this endpoint, so a database it cannot
        // reach reports the sweep as unknown instead of turning /health into an error.
        return SweepHealthDetails.Unknown(SweepSources.PaymentReconciliation, "the database did not answer");
    }
}

// Reads a request body of at most maxBytes, or returns null when it is larger. The buffer grows with
// what arrives instead of being allocated at the cap, so a small delivery costs a small buffer.
static async Task<string?> ReadBoundedAsync(HttpContext context, int maxBytes)
{
    if (context.Request.ContentLength > maxBytes)
    {
        return null;
    }

    using var body = new MemoryStream(
        (int)Math.Min(context.Request.ContentLength ?? 4096, maxBytes + 1L));
    var chunk = new byte[8192];
    int read;
    while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
    {
        if (body.Length + read > maxBytes)
        {
            return null;
        }

        body.Write(chunk, 0, read);
    }

    return System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
}

// Whether the response answers an address that carries a capability. The wizard has no accounts, so
// what identifies one customer's progress is a value they hold: a return id in the route, or the
// chooser's offer key. The offer key is the same kind of secret — it resolves server-side to the
// accounts the visitor was shown, and the chooser hands back the account id to pick — so a cached
// chooser lets the next person on that machine start a return as the previous customer without ever
// knowing their address.
static bool AnswersWithACapability(HttpContext context)
{
    if (!context.Request.Path.StartsWithSegments("/RmaWizard", StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    // The address carries one: a return id, or the chooser's identifiers and offer key.
    if (context.Request.RouteValues.ContainsKey("id")
        || context.Request.Query.ContainsKey("offer")
        || context.Request.Query.ContainsKey("identifiers"))
    {
        return true;
    }

    // Everything else that is not a GET is a step being submitted, and every one of them answers
    // with a 302 whose Location is the next address in that visit: a return id for Problems,
    // Shipping, Payment and Confirm, the chooser's offer key for Start. A stored copy would send a
    // later visitor into a step belonging to whoever came before. The rule is the verb rather than a
    // list of action names, because a list means the next step added to the wizard is quietly
    // storable until someone remembers to extend it — which is how this predicate already missed the
    // chooser once. A GET renders a form and has nothing pending yet, so it is left alone unless the
    // address itself carries a capability.
    return !HttpMethods.IsGet(context.Request.Method);
}

app.Run();

/// <summary>Exposed so the test project can boot the host with WebApplicationFactory.</summary>
public partial class Program
{
    /// <summary>The largest Stripe webhook delivery this host reads (Stripe's events are a few KB).</summary>
    internal const int StripeWebhookMaxBytes = 512 * 1024;

    protected Program() { }
}

/// <summary>
/// Anchor type for <c>WebApplicationFactory&lt;WebAppAnchor&gt;</c>.
/// </summary>
/// <remarks>
/// The factory only needs a public type from the assembly under test to locate its content root
/// and entry point, and it does not have to be the entry point itself. This project cannot be
/// identified by its generated <c>Program</c>, because the RAG and MCP projects each declare a
/// top-level-statement <c>Program</c> too, so the test project's reference to all three makes
/// that name ambiguous. A distinct name keeps the reference unambiguous.
/// </remarks>
public sealed class WebAppAnchor
{
}
