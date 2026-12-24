using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Cases;
using AIEnabledRma.Domain.Catalog;
using AIEnabledRma.Domain.Customers;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Ai;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Cases;
using AIEnabledRma.Tools.DbAdmin;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Rag.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// Small operational CLI for the database. Deliberately not part of any web host: schema
// application and seeding are operator actions, and putting them behind an HTTP endpoint
// would mean a running site could be a way to mutate production data.
//
// Usage:
//   DbAdmin migrate              apply pending migrations; exits 1 if any are still pending
//   DbAdmin migrations          list discovered, applied and pending migrations
//   DbAdmin seed                 apply migrations, then insert demo data if the catalog is empty
//   DbAdmin reset --force        drop every table, then migrate and seed
//   DbAdmin stats [--json]       row counts per table, including the four audit tables; --json
//                                writes the same counts as one object, for a monitor
//   DbAdmin prune [--apply] [--mcp-calls] [--operator-actions] [--review-items] [--webhook-events]
//                 [--triage-refusals] [--business-records]
//                                delete rows past their retention window; dry run by default
//   DbAdmin erase-customer --email <email> [--apply] [--customer-id <guid>]
//                                anonymise a customer and remove address rows; dry run by default
//   DbAdmin kb-review-due [--days <n>] [--path <dir>]
//                                list knowledge articles due for review; exits 1 when any are due
//   DbAdmin kb-mark-reviewed --id <article-id> --by <name> [--date yyyy-MM-dd]
//                 [--next-review yyyy-MM-dd] [--path <dir>] [--apply]
//                                update one article's reviewed_by, reviewed_at and next_review, and
//                                its REVIEWED.sha256 line, in one step; dry run by default
//   DbAdmin kb-ingest [--rebuild] [--path <dir>]
//                                chunk, embed and publish the knowledge base to the pgvector store
//   DbAdmin kb-cases (--file <cases.json> | --dataverse) [--report <path>] [--publish --approve <keys> --reviewed-by <name>]
//                                redact resolved CRM cases; dry run by default (report only). --dataverse
//                                reads through the Dataverse Web API with the DATAVERSE_* settings. Publishing
//                                needs --approve with comma-separated opaque case keys from the dry-run
//                                report; unapproved prepared cases are not indexed.
//   DbAdmin validate-dataverse  check the DATAVERSE_* settings offline; no network request
//   DbAdmin reconcile-payments [--older-than <hours>] [--take <n>]
//                                ask the provider about stale authorisations and file a review item
//                                where its answer disagrees with the stored return
//   DbAdmin audit-payments [--take <n>]
//                                ask the provider about every return carrying a transaction and
//                                list the captures and voids only one side has; reads, never writes
//   DbAdmin review-queue [--take <n>]
//                                list the open review items with the return, transaction and the two
//                                sums a reconciliation run stored; reads, never resolves
//   DbAdmin request-timeline <request-id> [--json]
//                                show every stored audit row that carries one request id, oldest
//                                first: triage refusals and MCP tool calls. Model calls are not
//                                stored separately; a refusal row is the model-side trail. --json
//                                writes the same rows as one object, for a script or a dashboard.
//   DbAdmin weekly-digest [--days <n>] [--email <address>]
//                                print open review items and failed customer messages from the last
//                                days (default 7); --email queues one digest per ISO week in the
//                                notification outbox

// The content root defaults to the current working directory, which would make the tool
// fail with a bare "ConnectionStrings:Rma is not configured" when it is run as
// `dotnet run --project tools/DbAdmin` from the repository root. Pinning it to the binary
// location makes the command behave the same from any directory.
var options = new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
};

var builder = Host.CreateApplicationBuilder(options);

// The generic host reads DOTNET_ENVIRONMENT; the hosts in this repository and every script that
// drives this tool set ASPNETCORE_ENVIRONMENT. Left alone, a run that says Development is
// Production here, which refuses `reset --force` and the bundled payment gateway for a reason that
// has nothing to do with what was asked for. DOTNET_ENVIRONMENT still wins, because it is the
// variable this builder actually documents.
builder.Environment.EnvironmentName =
    Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
    ?? builder.Environment.EnvironmentName;
builder.Services.AddRmaDbContext(builder.Configuration);
builder.Services.AddEmbeddingModel(builder.Configuration);
builder.Services.AddSingleton(_ => Npgsql.NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Rma")
    ?? throw new InvalidOperationException("ConnectionStrings:Rma is not configured.")));
builder.Services.AddSingleton<PgVectorKnowledgeStore>();

// What reconciliation needs: the read boundary, the unit of work, the review queue and the
// provider. The gateway comes from the same registration the hosts use, so a deployment runs this
// against Stripe and a developer runs it against the bundled fake.
builder.Services.AddScoped<AIEnabledRma.Domain.Abstractions.IRmaRepository, RmaRepository>();
builder.Services.AddScoped<AIEnabledRma.Domain.Abstractions.IUnitOfWork, EfUnitOfWork>();
builder.Services.AddScoped<IOperationsRepository, EfOperationsRepository>();
builder.Services.AddScoped<INotificationOutbox, EfNotificationOutbox>();
builder.Services.AddSingleton<IReviewQueue, EfReviewQueue>();
builder.Services.AddSingleton<ISweepLedger, EfSweepLedger>();
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddScoped<PaymentReconciler>();
builder.Services.AddScoped<PaymentAuditor>();
builder.Services.AddPaymentGateway(
    builder.Configuration, builder.Environment.IsDevelopment(), builder.Environment.IsProduction());
builder.Services.AddOptions<ChunkingOptions>().Bind(builder.Configuration.GetSection(ChunkingOptions.SectionName));
builder.Services.AddOptions<KnowledgeBaseOptions>().Bind(builder.Configuration.GetSection(KnowledgeBaseOptions.SectionName));

using var host = builder.Build();

var hostEnvironment = host.Services.GetRequiredService<IHostEnvironment>();
var isDevelopment = hostEnvironment.IsDevelopment();

using var scope = host.Services.CreateScope();
var db = scope.ServiceProvider.GetRequiredService<RmaDbContext>();
var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";

DataverseOptions ReadDataverseOptions()
{
    string? Setting(string key, string envName)
    {
        var configured = builder.Configuration[$"Dataverse:{key}"];
        return string.IsNullOrWhiteSpace(configured) ? Environment.GetEnvironmentVariable(envName) : configured;
    }

    return new DataverseOptions
    {
        BaseUrl = Setting("BaseUrl", "DATAVERSE_BASE_URL") ?? string.Empty,
        TenantId = Setting("TenantId", "DATAVERSE_TENANT_ID") ?? string.Empty,
        ClientId = Setting("ClientId", "DATAVERSE_CLIENT_ID") ?? string.Empty,
        ClientSecret = Setting("ClientSecret", "DATAVERSE_CLIENT_SECRET") ?? string.Empty,
        AuthorityBaseUrl = Setting("AuthorityBaseUrl", "DATAVERSE_AUTHORITY_BASE_URL") ?? string.Empty,
        AuthorityHostAllowlist = Setting("AuthorityHostAllowlist", "DATAVERSE_AUTHORITY_HOST_ALLOWLIST") ?? string.Empty,
        AllowLocalEndpoint = string.Equals(
            Setting("AllowLocalEndpoint", "DATAVERSE_ALLOW_LOCAL"),
            "true",
            StringComparison.OrdinalIgnoreCase),
    };
}

switch (command)
{
    case "migrate":
        await db.Database.MigrateAsync();
        var stillPending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (stillPending.Count > 0)
        {
            Console.Error.WriteLine(
                $"Migrations are still pending after migrate: {string.Join(", ", stillPending)}");
            return 1;
        }

        Console.WriteLine("Migrations applied.");
        break;

    case "migrations":
        var knownMigrations = db.Database.GetMigrations().ToList();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();

        Console.WriteLine($"Discovered ({knownMigrations.Count}):");
        foreach (var id in knownMigrations)
        {
            Console.WriteLine($"  {id}");
        }

        Console.WriteLine("Applied:");
        foreach (var id in applied)
        {
            Console.WriteLine($"  {id}");
        }

        Console.WriteLine("Pending:");
        if (pending.Count == 0)
        {
            Console.WriteLine("  (none)");
        }

        foreach (var id in pending)
        {
            Console.WriteLine($"  {id}");
        }

        break;

    case "seed":
        await SchemaBootstrapper.InitializeAsync(
            db, (context, token) => DemoDataSeeder.SeedAsync(context, token));
        await PrintStatsAsync(db);
        break;

    case "reset":
        if (!args.Contains("--force", StringComparer.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                "reset drops every table. Re-run with --force if that is what you want.");
            return 1;
        }

        // Dropping the schema rather than reversing migrations keeps this predictable:
        // there is exactly one migration, and a partially reversed schema is worse than
        // none. Refuses to run outside development.
        if (!isDevelopment)
        {
            Console.Error.WriteLine("Refusing to reset a non-development database.");
            return 1;
        }

        await db.Database.ExecuteSqlRawAsync("DROP SCHEMA public CASCADE; CREATE SCHEMA public;");
        await db.Database.MigrateAsync();
        await DemoDataSeeder.SeedAsync(db, CancellationToken.None);

        // A dropped schema takes the sequence with it, and seeding writes RMA-2026-00001, so
        // the counter has to be put back in step or the first new return collides.
        await RmaNumberSequence.AlignAsync(db);
        Console.WriteLine("Database reset and reseeded.");
        await PrintStatsAsync(db);
        break;

    case "stats":
    {
        var asJson = false;

        foreach (var arg in args.Skip(1))
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                asJson = true;
                continue;
            }

            // A mistyped flag must not fall back to the text report: a monitor that asked for JSON and
            // got padded lines parses nothing, or parses a number out of the padding.
            Console.Error.WriteLine(
                $"stats does not understand '{arg}'. Use --json for the counts as one object, or nothing for the table.");
            return 1;
        }

        var counts = await StatsReport.ReadAsync(db, CancellationToken.None);

        if (asJson)
        {
            Console.WriteLine(StatsReport.ToJson(counts));
        }
        else
        {
            foreach (var line in StatsReport.Format(counts))
            {
                Console.WriteLine(line);
            }
        }

        break;
    }

    case "prune":
    {
        var tables = new Dictionary<string, RetentionTargets>(StringComparer.OrdinalIgnoreCase)
        {
            ["--mcp-calls"] = RetentionTargets.McpToolCalls,
            ["--operator-actions"] = RetentionTargets.OperatorActions,
            ["--review-items"] = RetentionTargets.ReviewItems,
            ["--webhook-events"] = RetentionTargets.WebhookEvents,
            ["--triage-refusals"] = RetentionTargets.TriageRefusals,
            ["--business-records"] = RetentionTargets.BusinessRecords,
        };

        var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
        var targets = RetentionTargets.None;
        foreach (var arg in args.Skip(1))
        {
            if (arg.Equals("--apply", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (tables.TryGetValue(arg, out var target))
            {
                targets |= target;
                continue;
            }

            // A mistyped flag must not fall through to "no table named, so all four": with
            // --apply that turns one table into the whole audit trail. Refuse it instead.
            Console.Error.WriteLine(
                $"prune does not understand '{arg}'. Use --apply and, optionally, "
                + $"{string.Join(", ", tables.Keys)}; naming none prunes all six.");
            return 1;
        }

        var sweeps = scope.ServiceProvider.GetRequiredService<ISweepLedger>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        PruneReport report;

        try
        {
            report = await RetentionPruner.PruneAsync(
                db,
                RetentionPolicy.Default,
                clock.UtcNow,
                targets == RetentionTargets.None ? RetentionTargets.All : targets,
                apply,
                CancellationToken.None);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await RecordAsync(sweeps, new SweepRun
            {
                Id = Guid.NewGuid(),
                Source = SweepSources.RetentionPrune,
                AtUtc = clock.UtcNow,
                Succeeded = false,
                Detail = Truncate(failure.Message, 1000),
            });
            throw;
        }

        await RecordAsync(sweeps, new SweepRun
        {
            Id = Guid.NewGuid(),
            Source = SweepSources.RetentionPrune,
            AtUtc = clock.UtcNow,
            Succeeded = true,
            Checked = report.Tables.Count,
            Filed = report.TotalRows,
            Detail = apply ? "applied" : "dry run",
        });

        PrintPrune(report);
        return 0;
    }

    case "erase-customer":
    {
        string? email = null;
        Guid? onlyCustomer = null;
        var apply = false;
        var erasedBy = Environment.UserName;
        if (string.IsNullOrWhiteSpace(erasedBy))
        {
            erasedBy = "dbadmin";
        }

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--apply")
            {
                apply = true;
                continue;
            }

            if (flag == "--email" && value is not null)
            {
                email = value;
                i++;
                continue;
            }

            if (flag == "--customer-id" && value is not null && Guid.TryParse(value, out var parsedId))
            {
                onlyCustomer = parsedId;
                i++;
                continue;
            }

            if (flag == "--by" && !string.IsNullOrWhiteSpace(value))
            {
                erasedBy = value;
                i++;
                continue;
            }

            Console.Error.WriteLine(
                $"erase-customer does not understand '{args[i]}'. Use --email <email>, optional --customer-id <guid>, --by <name>, and --apply.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            Console.Error.WriteLine("erase-customer needs --email <email>.");
            return 1;
        }

        var plans = (await CustomerEraser.PlanAsync(db, email, CancellationToken.None))
            .Where(plan => onlyCustomer is null || plan.Id == onlyCustomer.Value)
            .ToList();

        if (plans.Count == 0)
        {
            Console.Error.WriteLine($"No customer matched {email.Trim()}.");
            return 1;
        }

        if (!apply)
        {
            Console.WriteLine("Erasure (dry run): nothing is changed until you re-run with --apply.");
        }
        else
        {
            Console.WriteLine("Erasure applied:");
        }

        foreach (var plan in plans)
        {
            Console.WriteLine(
                $"  {plan.Id}  {plan.MaskedName} <{plan.MaskedEmail}>  "
                + $"{plan.AddressCount} address(es), {plan.ReturnCount} return(s) kept");

            if (apply)
            {
                var result = await CustomerEraser.EraseAsync(db, plan.Id, erasedBy, CancellationToken.None);
                Console.WriteLine(
                    $"    erased by {erasedBy}: {result.AddressesRemoved} address(es) removed, "
                    + $"{result.ReturnsKept} return(s) kept, {result.ReturnsRedacted} return(s) and "
                    + $"{result.LinesRedacted} line(s) redacted, {result.ReviewItemsRedacted} review item(s) redacted, "
                    + $"email now {result.NewEmail}");
            }
        }

        return 0;
    }

    case "kb-review-due":
    {
        var corpusOptions = host.Services.GetRequiredService<IOptions<KnowledgeBaseOptions>>().Value;
        var intervalDays = corpusOptions.ReviewIntervalDays;
        string? pathArg = null;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--days" && value is not null
                && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var days)
                && days > 0)
            {
                intervalDays = days;
                i++;
                continue;
            }

            if (flag == "--path" && value is not null)
            {
                pathArg = value;
                i++;
                continue;
            }

            Console.Error.WriteLine(
                $"kb-review-due does not understand '{args[i]}'. Use --days <count> and --path <dir>.");
            return 1;
        }

        var root = RagServiceCollectionExtensions.ResolveKnowledgeBaseRoot(pathArg ?? "knowledge-base");
        var corpus = new KnowledgeBaseLoader(NullLogger<KnowledgeBaseLoader>.Instance, Options.Create(corpusOptions))
            .Load(root);

        foreach (var error in corpus.Errors)
        {
            Console.Error.WriteLine($"Load error: {error}");
        }

        var due = KnowledgeReview.Due(corpus.Articles, DateTimeOffset.UtcNow, intervalDays);

        Console.WriteLine($"Knowledge base: {root}");
        foreach (var article in due)
        {
            Console.WriteLine(
                $"  overdue  {article.Id}  {article.Title}  "
                + $"(owner: {article.Owner ?? "none"}, next review: "
                + $"{(KnowledgeReview.NextReviewOn(article, intervalDays) is { } next ? next.ToString("yyyy-MM-dd") : "none")}, "
                + $"reviewed: {(article.ReviewedAt is { } at ? at.ToString("yyyy-MM-dd") : "never")})");
        }

        Console.WriteLine(
            due.Count == 0
                ? $"No article is due (interval {intervalDays} day(s), {corpus.Articles.Count} loaded)."
                : $"{due.Count} of {corpus.Articles.Count} article(s) due for review (interval {intervalDays} day(s)).");

        return due.Count > 0 || corpus.Errors.Count > 0 ? 1 : 0;
    }

    case "kb-mark-reviewed":
    {
        var corpusOptions = host.Services.GetRequiredService<IOptions<KnowledgeBaseOptions>>().Value;
        string? articleId = null;
        string? reviewedBy = null;
        string? pathArg = null;
        DateOnly? reviewedAtArg = null;
        DateOnly? nextReviewArg = null;
        var apply = false;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--apply")
            {
                apply = true;
                continue;
            }

            if (flag == "--id" && value is not null)
            {
                articleId = value;
                i++;
                continue;
            }

            if (flag == "--by" && value is not null)
            {
                reviewedBy = value;
                i++;
                continue;
            }

            if (flag == "--path" && value is not null)
            {
                pathArg = value;
                i++;
                continue;
            }

            if (flag == "--date" && value is not null)
            {
                if (!DateOnly.TryParseExact(
                        value,
                        KbMarkReviewed.DateFormat,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var parsedDate))
                {
                    Console.Error.WriteLine($"kb-mark-reviewed needs --date as yyyy-MM-dd; '{value}' is not a date.");
                    return 1;
                }

                reviewedAtArg = parsedDate;
                i++;
                continue;
            }

            if (flag == "--next-review" && value is not null)
            {
                if (!DateOnly.TryParseExact(
                        value,
                        KbMarkReviewed.DateFormat,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var parsedNext))
                {
                    Console.Error.WriteLine($"kb-mark-reviewed needs --next-review as yyyy-MM-dd; '{value}' is not a date.");
                    return 1;
                }

                nextReviewArg = parsedNext;
                i++;
                continue;
            }

            Console.Error.WriteLine(
                $"kb-mark-reviewed does not understand '{args[i]}'. Use --id <article-id>, --by <name>, "
                + "optional --date yyyy-MM-dd, --next-review yyyy-MM-dd, --path <dir> and --apply.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(articleId) || string.IsNullOrWhiteSpace(reviewedBy))
        {
            Console.Error.WriteLine("kb-mark-reviewed needs --id <article-id> and --by <name>.");
            return 1;
        }

        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var reviewedAt = reviewedAtArg ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var nextReview = nextReviewArg ?? reviewedAt.AddDays(corpusOptions.ReviewIntervalDays);
        var root = RagServiceCollectionExtensions.ResolveKnowledgeBaseRoot(pathArg ?? "knowledge-base");
        var plan = KbMarkReviewed.Plan(root, articleId, reviewedBy, reviewedAt, nextReview);

        if (!plan.Succeeded)
        {
            Console.Error.WriteLine(plan.Error);
            return 1;
        }

        var change = plan.Change!;
        Console.WriteLine(apply
            ? "Mark reviewed applied:"
            : "Mark reviewed (dry run): nothing is changed until you re-run with --apply.");
        Console.WriteLine($"  article: {change.ArticleId} ({change.RelativePath})");

        foreach (var field in change.FieldChanges)
        {
            Console.WriteLine($"  {field}");
        }

        Console.WriteLine($"  hash: {change.OldHash} -> {change.NewHash}");
        Console.WriteLine("  manifest: " + KnowledgeBaseLoader.ReviewedHashesFileName + " "
            + (change.ManifestExists
                ? (change.ManifestEntryAdded ? "adds this article's line" : "updates this article's line")
                : "is created for this article"));

        if (apply)
        {
            KbMarkReviewed.Apply(change);
            Console.WriteLine("Updated the article front matter and the reviewed-hash manifest.");
        }

        return 0;
    }

    case "kb-ingest":
    {
        var pathIndex = Array.FindIndex(args, a => a.Equals("--path", StringComparison.OrdinalIgnoreCase));
        var root = RagServiceCollectionExtensions.ResolveKnowledgeBaseRoot(
            pathIndex >= 0 && pathIndex + 1 < args.Length ? args[pathIndex + 1] : "knowledge-base");

        // Review (and the REVIEWED.sha256 manifest) is required everywhere except Development,
        // exactly as the hosts require it.
        var corpusOptions = host.Services.GetRequiredService<IOptions<KnowledgeBaseOptions>>().Value;
        corpusOptions.RequireReview |= !isDevelopment;

        var loaded = new KnowledgeBaseLoader(NullLogger<KnowledgeBaseLoader>.Instance, Options.Create(corpusOptions)).Load(root);
        var documents = ArticleDocuments.From(loaded, host.Services.GetRequiredService<IOptions<ChunkingOptions>>().Value);

        var store = host.Services.GetRequiredService<PgVectorKnowledgeStore>();
        await store.EnsureSchemaAsync(args.Contains("--rebuild", StringComparer.OrdinalIgnoreCase), CancellationToken.None);
        var report = await store.IngestAsync(KbKinds.Article, documents, CancellationToken.None);

        Console.WriteLine($"Knowledge base: {root}");
        Console.WriteLine($"  embedding model: {store.Embedder.Name}");
        Console.WriteLine(report.Unchanged
            ? $"  unchanged: generation {report.Generation} already holds these {report.Documents} article(s)."
            : $"  generation {report.Generation}: {report.Documents} article(s), {report.Chunks} chunk(s), "
              + $"{report.Embedded} embedded, {report.Reused} reused, {report.Failed} failed, "
              + (report.Activated ? "activated." : "NOT activated (the previous generation stays in service; re-run to retry)."));
        return report.Activated ? 0 : 2;
    }

    case "validate-dataverse":
    {
        var dataverseOptions = ReadDataverseOptions();
        if (dataverseOptions.AllowLocalEndpoint && hostEnvironment.IsProduction())
        {
            Console.Error.WriteLine(
                "validate-dataverse: DATAVERSE_ALLOW_LOCAL is for local drills only and is refused in Production.");
            return 1;
        }

        var problems = dataverseOptions.Validate();
        if (problems.Count > 0)
        {
            Console.Error.WriteLine("Dataverse settings are not valid:");
            foreach (var problem in problems)
            {
                Console.Error.WriteLine($"  {problem}");
            }

            return 1;
        }

        Console.WriteLine("Dataverse settings are valid.");
        return 0;
    }

    case "kb-cases":
    {
        string? Arg(string name)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        var file = Arg("--file");
        var dataverse = args.Contains("--dataverse", StringComparer.OrdinalIgnoreCase);
        if (file is null && !dataverse)
        {
            Console.Error.WriteLine(
                "kb-cases needs --file <cases.json> or --dataverse. The Dataverse source also needs "
                + "DATAVERSE_BASE_URL, DATAVERSE_TENANT_ID, DATAVERSE_CLIENT_ID and DATAVERSE_CLIENT_SECRET.");
            return 1;
        }

        if (file is not null && dataverse)
        {
            Console.Error.WriteLine("kb-cases takes either --file <cases.json> or --dataverse, not both.");
            return 1;
        }

        var publish = args.Contains("--publish", StringComparer.OrdinalIgnoreCase);
        var reviewer = Arg("--reviewed-by") ?? string.Empty;
        if (publish && string.IsNullOrWhiteSpace(reviewer))
        {
            Console.Error.WriteLine("--publish needs --reviewed-by <name>: a person must review the dry-run sample first.");
            return 1;
        }

        var hasApproveFlag = args.Any(a => a.Equals("--approve", StringComparison.OrdinalIgnoreCase));
        var approveValue = Arg("--approve");
        var approvedKeys = (approveValue ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (hasApproveFlag && !publish)
        {
            Console.Error.WriteLine("--approve is used only with --publish.");
            return 1;
        }

        if (publish && approvedKeys.Length == 0)
        {
            Console.Error.WriteLine(
                "--publish needs --approve <key1,key2>: copy the opaque case keys a person approved from the dry-run report.");
            return 1;
        }

        using var dataverseHttp = dataverse
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(100) }
            : (HttpClient?)null;
        ICaseSource source;
        if (dataverse)
        {
            var dataverseOptions = ReadDataverseOptions();
            if (dataverseOptions.AllowLocalEndpoint && hostEnvironment.IsProduction())
            {
                Console.Error.WriteLine(
                    "kb-cases --dataverse: DATAVERSE_ALLOW_LOCAL is for local drills only and is refused in Production.");
                return 1;
            }

            var problems = dataverseOptions.Validate();
            if (problems.Count > 0)
            {
                Console.Error.WriteLine("kb-cases --dataverse cannot connect:");
                foreach (var problem in problems)
                {
                    Console.Error.WriteLine($"  {problem}");
                }

                return 1;
            }

            dataverseHttp!.BaseAddress = new Uri(dataverseOptions.ApiBaseUrl);
            source = new DataverseCaseSource(
                dataverseHttp,
                new ClientCredentialsDataverseTokenProvider(dataverseHttp, dataverseOptions));
        }
        else
        {
            source = new FileCaseSource(file!);
        }

        var store = host.Services.GetRequiredService<PgVectorKnowledgeStore>();
        await store.EnsureSchemaAsync(rebuild: false, CancellationToken.None);
        var pipeline = new CaseIngestionPipeline(store, host.Services.GetRequiredService<IOptions<ChunkingOptions>>().Value);
        var report = await pipeline.RunAsync(
            source,
            publish,
            reviewer,
            DateOnly.FromDateTime(DateTime.UtcNow),
            CancellationToken.None,
            publish ? approvedKeys : null);

        // The report holds counts and opaque case keys only, never values.
        var json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        if (Arg("--report") is { } reportPath)
        {
            await File.WriteAllTextAsync(reportPath, json);
        }

        Console.WriteLine($"Cases: {report.Read} read, {report.Prepared} prepared, {report.AwaitingApproval} awaiting approval, {report.NotEligible} not eligible, {report.Quarantined} quarantined.");
        if (report.UnknownApprovalKeys > 0)
        {
            Console.WriteLine($"Approval keys that matched no prepared case (ignored): {report.UnknownApprovalKeys}.");
        }

        Console.WriteLine(report.Published is null
            ? "Dry run: nothing was indexed. Review the report, approve the case keys, then re-run with --publish --approve <keys> --reviewed-by <name>."
            : report.Published.Unchanged
                ? "Published: unchanged."
                : $"Published generation {report.Published.Generation}: {report.Published.Documents} case(s), "
                  + (report.Published.Activated ? "activated." : "NOT activated (embedding failures; re-run)."));
        if (report.AwaitingApproval > 0)
        {
            Console.WriteLine(
                $"{report.AwaitingApproval} prepared case(s) were not approved and were not indexed; "
                + "approve their keys and re-run to publish them.");
        }

        return report.Published is { Activated: false } ? 2 : 0;
    }

    case "reconcile-payments":
    {
        var olderThanHours = PaymentReconciler.DefaultStaleAfter.TotalHours;
        var take = PaymentReconciler.DefaultTake;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--older-than" && value is not null
                && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours)
                && hours > 0)
            {
                olderThanHours = hours;
                i++;
                continue;
            }

            if (flag == "--take" && value is not null
                && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                take = count;
                i++;
                continue;
            }

            // A mistyped flag must not fall back to the default window: reconciling the wrong set of
            // returns looks exactly like reconciling the right one, and reports nothing wrong.
            Console.Error.WriteLine(
                $"reconcile-payments does not understand '{args[i]}'. Use --older-than <hours> and/or --take <count>.");
            return 1;
        }

        var sweeps = scope.ServiceProvider.GetRequiredService<ISweepLedger>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        PaymentReconciliationReport report;

        try
        {
            report = await scope.ServiceProvider.GetRequiredService<PaymentReconciler>()
                .RunAsync(TimeSpan.FromHours(olderThanHours), take, CancellationToken.None);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // A sweep that crashed did not run as far as anybody watching is concerned, and the
            // row has to say so: without it the health detail keeps pointing at last night, which
            // reads as a timer that stopped rather than a run that broke.
            await RecordAsync(sweeps, new SweepRun
            {
                Id = Guid.NewGuid(),
                Source = SweepSources.PaymentReconciliation,
                AtUtc = clock.UtcNow,
                Succeeded = false,
                Detail = Truncate(failure.Message, 1000),
            });

            throw;
        }

        // Recorded before the report is printed, because the row is what the next reader of /health
        // and the dashboard sees: a night whose row is missing is a night they call late.
        await RecordAsync(sweeps, new SweepRun
        {
            Id = Guid.NewGuid(),
            Source = SweepSources.PaymentReconciliation,
            AtUtc = clock.UtcNow,
            // "Could not ask" is not agreement: the command already exits 2 for it, and a sweep the
            // provider left half-answered must not read as a quiet night.
            Succeeded = report.Unanswered.Count == 0,
            Checked = report.Checked,
            Filed = report.Disagreements.Count,
            Unanswered = report.Unanswered.Count,
        });

        foreach (var line in ReconcilePaymentsReport.Format(report))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(ReconcilePaymentsReport.Summary(report));

        // 2, not 1: nothing crashed, the provider simply could not answer everything, and a
        // scheduler should treat that as "ask again" rather than "the command is broken".
        return report.Unanswered.Count > 0 ? 2 : 0;
    }

    case "audit-payments":
    {
        int? take = null;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--take" && value is not null
                && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                take = count;
                i++;
                continue;
            }

            // A mistyped flag must not fall back to "compare everything": a run over a different set
            // from the one asked for looks exactly like a complete one, and reports nothing wrong.
            Console.Error.WriteLine(
                $"audit-payments does not understand '{args[i]}'. Use --take <count> to bound the run, or nothing to compare every return.");
            return 1;
        }

        var audit = await scope.ServiceProvider.GetRequiredService<PaymentAuditor>()
            .RunAsync(take, CancellationToken.None);

        foreach (var line in AuditPaymentsReport.Format(audit))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(AuditPaymentsReport.Summary(audit));

        return AuditPaymentsReport.ExitCode(audit);
    }

    case "refusals":
    {
        var days = TriageRefusalReport.DefaultDays;
        var take = TriageRefusalReport.DefaultTake;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag is "--days" or "--take" && value is not null
                && int.TryParse(
                    value,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed)
                && parsed > 0)
            {
                if (flag == "--days")
                {
                    days = parsed;
                }
                else
                {
                    take = parsed;
                }

                i++;
                continue;
            }

            // A mistyped flag must not silently fall back to the default window: a report over thirty
            // days looks exactly like a corpus that stopped producing gaps.
            Console.Error.WriteLine(
                $"refusals does not understand '{args[i]}'. Use --days <count> and --take <count>.");
            return 1;
        }

        var digest = await TriageRefusalReport.ReadAsync(
            db,
            DateTimeOffset.UtcNow.AddDays(-days),
            take,
            CancellationToken.None);

        foreach (var line in TriageRefusalReport.Format(digest))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(TriageRefusalReport.Summary(digest));

        // 0 even when questions were refused: this is a listing, and a refusal is a corpus gap to
        // review, not a failure of the command that printed it.
        return 0;
    }

    case "gaps":
    {
        var days = KnowledgeGapReport.DefaultDays;
        var take = KnowledgeGapReport.DefaultTake;
        var summaryOnly = false;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--summary")
            {
                summaryOnly = true;
                continue;
            }

            if (flag is "--days" or "--take" && value is not null
                && int.TryParse(
                    value,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed)
                && parsed > 0)
            {
                if (flag == "--days")
                {
                    days = parsed;
                }
                else
                {
                    take = parsed;
                }

                i++;
                continue;
            }

            Console.Error.WriteLine($"gaps does not understand '{args[i]}'. Use --days <count>, --take <count> and --summary.");
            return 1;
        }

        var digest = await KnowledgeGapReport.ReadAsync(
            db,
            DateTimeOffset.UtcNow.AddDays(-days),
            take,
            CancellationToken.None);

        foreach (var line in KnowledgeGapReport.Format(digest, summaryOnly))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(KnowledgeGapReport.Summary(digest));

        // 0 even when the window holds refusals: this is a listing of what to write next, and a gap
        // in the corpus is not a failure of the command that names it.
        return 0;
    }

    case "request-timeline":
    {
        var asJson = false;
        var positional = new List<string>();

        foreach (var arg in args.Skip(1))
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                asJson = true;
                continue;
            }

            // A mistyped flag must not fall back to the text report: a script that asked for JSON
            // and got padded lines parses nothing.
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine(
                    $"request-timeline does not understand '{arg}'. Use --json for the rows as one object, or nothing for the text view.");
                return 2;
            }

            positional.Add(arg);
        }

        if (positional.Count != 1)
        {
            Console.Error.WriteLine(
                "request-timeline needs exactly one request id, for example "
                + "`DbAdmin request-timeline 8f3c2a91 [--json]`. It prints triage refusals and MCP audit rows for that id.");
            return 2;
        }

        var requestId = positional[0].Trim();
        if (!RequestTimelineReport.IsAccepted(requestId))
        {
            Console.Error.WriteLine(
                $"request-timeline: '{positional[0]}' is not an accepted request id "
                + "(8 to 64 characters from letters, digits, '.', '_' or '-').");
            return 2;
        }

        var timeline = await RequestTimelineReport.ReadAsync(db, requestId, CancellationToken.None);

        if (asJson)
        {
            Console.WriteLine(RequestTimelineReport.ToJson(timeline));
            return 0;
        }

        foreach (var line in RequestTimelineReport.Format(timeline))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(RequestTimelineReport.Summary(timeline));

        // 0 whether rows exist or not: this is a listing, and an id with no stored rows is an answer,
        // not a failure of the command that looked it up.
        return 0;
    }

    case "review-queue":
    {
        var take = ReviewQueueReport.DefaultTake;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--take" && value is not null
                && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                take = count;
                i++;
                continue;
            }

            // A mistyped flag must not fall back to the default bound: a queue printed short looks
            // exactly like a queue with nothing else in it.
            Console.Error.WriteLine(
                $"review-queue does not understand '{args[i]}'. Use --take <count> to bound the list.");
            return 1;
        }

        // The dashboard shows this queue behind a sign-in. A headless operator has none, so the
        // same open items are read here, with the return and transaction the item only points at
        // resolved the way the dashboard resolves them.
        var queue = await ReviewQueueReport.ReadAsync(
            scope.ServiceProvider.GetRequiredService<IOperationsRepository>(),
            scope.ServiceProvider.GetRequiredService<IRmaRepository>(),
            take,
            CancellationToken.None);

        foreach (var line in ReviewQueueReport.Format(queue))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(ReviewQueueReport.Summary(queue));

        // 0 even when items are waiting: this is a listing, and an item on the queue is not a
        // failure of the command that printed it.
        return 0;
    }

    case "weekly-digest":
    {
        var days = WeeklyDigestReport.DefaultDays;
        string? email = null;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            var value = i + 1 < args.Length ? args[i + 1] : null;

            if (flag == "--days" && value is not null
                && int.TryParse(
                    value,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed)
                && parsed > 0)
            {
                days = parsed;
                i++;
                continue;
            }

            if (flag == "--email" && value is not null)
            {
                email = value.Trim();
                i++;
                continue;
            }

            Console.Error.WriteLine(
                $"weekly-digest does not understand '{args[i]}'. Use --days <count> and/or --email <address>.");
            return 1;
        }

        if (email is not null && (email.Length == 0 || !email.Contains('@') || email.Any(char.IsWhiteSpace)))
        {
            Console.Error.WriteLine($"weekly-digest needs a plain email address after --email; '{email}' is not one.");
            return 1;
        }

        var now = scope.ServiceProvider.GetRequiredService<IClock>().UtcNow;
        var digest = await WeeklyDigestReport.ReadAsync(
            scope.ServiceProvider.GetRequiredService<IOperationsRepository>(),
            now,
            days,
            WeeklyDigestReport.DefaultTake,
            CancellationToken.None);

        foreach (var line in WeeklyDigestReport.Format(digest))
        {
            Console.WriteLine(line);
        }

        Console.WriteLine(WeeklyDigestReport.Summary(digest));

        if (email is not null)
        {
            var queued = await WeeklyDigestReport.EnqueueEmailAsync(
                scope.ServiceProvider.GetRequiredService<INotificationOutbox>(),
                email,
                digest,
                CancellationToken.None);

            Console.WriteLine(queued
                ? $"Digest queued for {email} in the notification outbox."
                : $"A digest for {email} was already queued this week; no second message was stored.");
        }

        return 0;
    }

    default:
        Console.WriteLine("Usage: DbAdmin <migrate|migrations|seed|reset --force|stats [--json]|reconcile-payments [--older-than <hours>] [--take <n>]|audit-payments [--take <n>]|review-queue [--take <n>]|request-timeline <request-id> [--json]|weekly-digest [--days <n>] [--email <address>]|refusals [--days <n>] [--take <n>]|gaps [--days <n>] [--take <n>] [--summary]|prune [--apply] [--mcp-calls] [--operator-actions] [--review-items] [--webhook-events] [--triage-refusals] [--business-records]|erase-customer --email <email> [--apply] [--customer-id <guid>] [--by <name>]|kb-review-due [--days <n>] [--path <dir>]|kb-mark-reviewed --id <article-id> --by <name> [--date yyyy-MM-dd] [--next-review yyyy-MM-dd] [--path <dir>] [--apply]|kb-ingest [--rebuild] [--path <dir>]|kb-cases (--file <json> | --dataverse) [--report <path>] [--publish --approve <keys> --reviewed-by <name>]|validate-dataverse>");
        return 1;
}

return 0;

static async Task RecordAsync(ISweepLedger sweeps, SweepRun run)
{
    try
    {
        await sweeps.RecordAsync(run, CancellationToken.None);
    }
    catch (Exception failure) when (failure is not OperationCanceledException)
    {
        // The run's own answer is what the exit code carries. Failing here would report a sweep
        // that completed as one that crashed, so the cost of a ledger that cannot be written is a
        // health reading that calls the sweep late - which is the honest reading of it.
        Console.Error.WriteLine($"The run could not be recorded: {failure.Message}");
    }
}

static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

static async Task PrintStatsAsync(RmaDbContext db)
{
    foreach (var line in StatsReport.Format(await StatsReport.ReadAsync(db, CancellationToken.None)))
    {
        Console.WriteLine(line);
    }
}

static void PrintPrune(PruneReport report)
{
    Console.WriteLine(report.Applied
        ? "Retention applied:"
        : "Retention (dry run): nothing is deleted until you re-run with --apply.");

    foreach (var table in report.Tables)
    {
        // The review queue has a second rule the cutoff alone cannot say, and the operator reading
        // the report is the person who has to trust it.
        var scope = table.Target switch
        {
            RetentionTargets.ReviewItems => $"resolved at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z (open items are never pruned)",
            RetentionTargets.BusinessRecords => $"updated at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z (open returns are never pruned)",
            _ => $"at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z",
        };

        Console.WriteLine($"  {table.Table,-16} {scope}");
        Console.WriteLine($"  {string.Empty,-16} {table.Rows} row(s) {(report.Applied ? "deleted" : "would be deleted")}");
    }

    Console.WriteLine($"  total: {report.TotalRows} row(s) {(report.Applied ? "deleted" : "would be deleted")}.");
}


