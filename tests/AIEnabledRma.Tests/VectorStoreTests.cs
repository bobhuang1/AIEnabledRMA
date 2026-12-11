using System.Text.Json;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Knowledge;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Rag.Store;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AIEnabledRma.Tests;

/// <summary>P5: structure-aware chunking.</summary>
public sealed class MarkdownChunkerTests
{
    [Fact]
    public void Headings_become_the_chunk_path_with_the_title_first()
    {
        var chunks = MarkdownChunker.Chunk(
            "Unit will not power on",
            "# Unit will not power on\n\n## Check the battery\n\n" + Words(80) + "\n\n## Hard reset\n\n" + Words(80),
            new ChunkingOptions());

        Assert.Equal(2, chunks.Count);
        Assert.Equal("Unit will not power on > Check the battery", chunks[0].HeadingPath);
        Assert.Equal("Unit will not power on > Hard reset", chunks[1].HeadingPath);
        Assert.StartsWith("Unit will not power on > Hard reset\n\n", chunks[1].IndexText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_numbered_list_of_steps_is_never_split()
    {
        var steps = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"{i}. Step {i}: " + Words(25)));
        var options = new ChunkingOptions { TargetTokens = 100, MaxTokens = 260, MinTokens = 10 };

        var chunks = MarkdownChunker.Chunk("Steps", Words(60) + "\n\n" + steps + "\n\n" + Words(60), options);

        var holding = Assert.Single(chunks, c => c.Text.Contains("1. Step 1:", StringComparison.Ordinal));
        Assert.Contains("12. Step 12:", holding.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_section_is_split_under_the_maximum_with_overlap()
    {
        var paragraphs = string.Join("\n\n", Enumerable.Range(0, 12).Select(i => $"Paragraph {i}. " + Words(45)));
        var options = new ChunkingOptions { TargetTokens = 200, MaxTokens = 250, MinTokens = 10, OverlapFraction = 0.3 };

        var chunks = MarkdownChunker.Chunk("Long", paragraphs, options);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c => Assert.True(c.TokenCount <= options.MaxTokens + 70, $"chunk of {c.TokenCount} tokens"));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ordinal));
    }

    [Fact]
    public void A_tiny_section_is_merged_into_the_next_one()
    {
        var chunks = MarkdownChunker.Chunk("T", "## Intro\n\nShort.\n\n## Detail\n\n" + Words(90), new ChunkingOptions());

        var chunk = Assert.Single(chunks);
        Assert.Contains("Short.", chunk.Text, StringComparison.Ordinal);
        Assert.Contains("Detail:", chunk.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_shipped_article_chunks_within_bounds()
    {
        var loaded = new KnowledgeBaseLoader(NullLogger<KnowledgeBaseLoader>.Instance)
            .Load(RagServiceCollectionExtensions.ResolveKnowledgeBaseRoot("knowledge-base"));
        var options = new ChunkingOptions();

        foreach (var article in loaded.Articles)
        {
            var chunks = MarkdownChunker.Chunk(article.Title, article.Body, options);
            Assert.NotEmpty(chunks);
            Assert.All(chunks, c => Assert.True(c.TokenCount <= options.MaxTokens * 2, $"{article.Id} chunk {c.Ordinal} is {c.TokenCount} tokens"));
        }
    }

    internal static string Words(int count) =>
        string.Join(' ', Enumerable.Range(0, count).Select(i => "word" + (i % 17)));
}

public sealed class HashingEmbeddingModelTests
{
    [Fact]
    public async Task Vectors_are_deterministic_normalised_and_closer_for_related_text()
    {
        var model = new HashingEmbeddingModel(256);
        var vectors = await model.EmbedAsync(
            ["the cradle is not charging the unit", "unit not charging in the cradle", "bluetooth pairing drops"],
            CancellationToken.None);
        var again = await model.EmbedAsync(["the cradle is not charging the unit"], CancellationToken.None);

        Assert.Equal(vectors[0], again[0]);
        Assert.Equal(1d, Math.Sqrt(vectors[0].Sum(v => (double)v * v)), 3);
        Assert.True(Cosine(vectors[0], vectors[1]) > Cosine(vectors[0], vectors[2]));
    }

    private static double Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();
}

/// <summary>
/// P5 against a real PostgreSQL with pgvector (the CI service image, or the throwaway local
/// container). Each test gets its own database.
/// </summary>
public sealed class VectorStoreLiveTests : IAsyncLifetime
{
    private readonly LiveDatabase _db = new("rma_kb_test");
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync()
    {
        await _db.InitializeAsync();
        _dataSource = NpgsqlDataSource.Create(_db.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        await _db.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] EnabledFamilies = ["Vertex Widget", "Nimbus Beacon"];

    private static KnowledgeBaseLoadResult ShippedArticles() =>
        new KnowledgeBaseLoader(NullLogger<KnowledgeBaseLoader>.Instance)
            .Load(RagServiceCollectionExtensions.ResolveKnowledgeBaseRoot("knowledge-base"));

    private async Task<PgVectorKnowledgeStore> StoreAsync(IEmbeddingModel? embedder = null)
    {
        var store = new PgVectorKnowledgeStore(_dataSource!, embedder ?? new HashingEmbeddingModel());
        await store.EnsureSchemaAsync(rebuild: false, Ct);
        return store;
    }

    [Fact]
    public async Task Ingest_is_idempotent_and_reuses_vectors_for_unchanged_chunks()
    {
        var store = await StoreAsync();
        var documents = ArticleDocuments.From(ShippedArticles());

        var first = await store.IngestAsync(KbKinds.Article, documents, Ct);
        var second = await store.IngestAsync(KbKinds.Article, documents, Ct);

        Assert.True(first.Activated);
        Assert.Equal(first.Chunks, first.Embedded);
        Assert.True(second.Unchanged);

        // One article edited: only its chunks are embedded again.
        var edited = documents
            .Select(d => d.SourceId == "kb-0001"
                ? d with
                {
                    ContentHash = "changed",
                    Chunks = [.. d.Chunks.Take(d.Chunks.Count - 1), d.Chunks[^1] with { Text = d.Chunks[^1].Text + " Also check the fuse." }],
                }
                : d)
            .ToList();
        var third = await store.IngestAsync(KbKinds.Article, edited, Ct);

        Assert.True(third.Activated);
        Assert.Equal(1, third.Embedded);
        Assert.Equal(third.Chunks - 1, third.Reused);
        Assert.Equal(1, await ScalarAsync("SELECT count(DISTINCT generation) FROM kb_documents"));
    }

    /// <summary>
    /// Plan E4: ingesting the shipped corpus costs a fixed number of statements plus one per
    /// embedding batch, not one per document and chunk. Counted from Npgsql's own command log, so
    /// a batch counts once and a command inside it is not counted again.
    /// </summary>
    [Fact]
    public async Task Ingest_issues_a_statement_per_batch_not_per_chunk()
    {
        var log = new CommandLog();
        var builder = new NpgsqlDataSourceBuilder(_db.ConnectionString);
        builder.UseLoggerFactory(LoggerFactory.Create(b => b.AddProvider(log).SetMinimumLevel(LogLevel.Debug)));
        await using var counted = builder.Build();

        var store = new PgVectorKnowledgeStore(counted, new HashingEmbeddingModel());
        await store.EnsureSchemaAsync(rebuild: false, Ct);
        var documents = ArticleDocuments.From(ShippedArticles());

        log.Reset();
        var report = await store.IngestAsync(KbKinds.Article, documents, Ct);

        Assert.True(report.Activated);
        Assert.True(report.Chunks > documents.Count, "the shipped corpus should have more chunks than documents");

        var batches = (report.Chunks + 31) / 32;

        // Model check, active-generation read, next generation, the document batch, the chunk insert,
        // reuse, the missing-chunk read, then one update per embedding batch, then the activation
        // transaction (meta upsert and prune) and the BEGIN/COMMITs around them. A generous ceiling
        // on the fixed part, so the assertion is about the shape and not an exact count.
        Assert.True(
            log.Count <= 20 + batches,
            $"ingesting {documents.Count} documents and {report.Chunks} chunks ran {log.Count} commands");
        Assert.True(log.Count > 0, "the Npgsql command log recorded nothing, so the count proves nothing");
        Assert.True(log.Count < report.Chunks, $"{log.Count} commands for {report.Chunks} chunks");
    }

    private sealed class CommandLog : ILoggerProvider
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CommandLog owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => category.StartsWith("Npgsql.Command", StringComparison.Ordinal);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (category.StartsWith("Npgsql.Command", StringComparison.Ordinal)
                    && message.Contains("execution completed", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref owner._count);
                }
            }
        }
    }

    [Fact]
    public async Task A_failed_embedding_keeps_the_previous_generation_and_is_retried()
    {
        var good = new HashingEmbeddingModel();
        var documents = ArticleDocuments.From(ShippedArticles());
        var first = await (await StoreAsync(good)).IngestAsync(KbKinds.Article, documents, Ct);

        var changed = documents.Select(d => d.SourceId == "kb-0004"
            ? d with { ContentHash = "v2", Chunks = [.. d.Chunks.Select(c => c with { Text = c.Text + " FAILME" })] }
            : d).ToList();

        var failing = new FailingEmbeddingModel(good, "FAILME");
        var attempt = await new PgVectorKnowledgeStore(_dataSource!, failing).IngestAsync(KbKinds.Article, changed, Ct);

        Assert.False(attempt.Activated);
        Assert.True(attempt.Failed > 0);
        Assert.Equal(first.Generation, await ScalarAsync("SELECT value::int FROM kb_meta WHERE key = 'active_generation:article'"));
        Assert.True(await ScalarAsync("SELECT count(*) FROM kb_chunks WHERE embedding_status = 'failed'") > 0);

        var retry = await new PgVectorKnowledgeStore(_dataSource!, good).IngestAsync(KbKinds.Article, changed, Ct);

        Assert.True(retry.Activated);
        Assert.Equal(0, retry.Failed);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM kb_chunks WHERE embedding_status <> 'ok'"));
    }

    [Fact]
    public async Task Scoped_documents_are_filtered_in_sql_before_ranking()
    {
        var store = await StoreAsync();
        await store.IngestAsync(KbKinds.Article, ArticleDocuments.From(ShippedArticles()), Ct);
        const string question = "the multi-slot cradle charges one unit but the second unit does not charge";

        var universalOnly = await store.SearchAsync(question, [], 30, Ct);
        var scoped = await store.SearchAsync(question, ["Vertex Widget"], 30, Ct);

        Assert.DoesNotContain(universalOnly, h => h.SourceId == "kb-0018");
        Assert.Contains(scoped, h => h.SourceId == "kb-0018");
        Assert.DoesNotContain(scoped, h => h.SourceId == "kb-0019");
    }

    [Fact]
    public async Task Hybrid_recall_at_3_is_not_worse_than_the_lexical_index_on_the_golden_set()
    {
        var store = await StoreAsync();
        var loaded = ShippedArticles();
        await store.IngestAsync(KbKinds.Article, ArticleDocuments.From(loaded), Ct);

        var ragOptions = Options.Create(new RagOptions { EnabledProductFamilies = [.. EnabledFamilies] });
        // The owner's default lexical retriever (synonym-expanding) is both the baseline and the
        // hybrid retriever's fallback list.
        IKnowledgeRetriever lexical = new SynonymExpandingRetriever(new KnowledgeIndexHolder
        {
            Current = new KnowledgeIndex(loaded, Options.Create(new RagRetrievalOptions()), ragOptions),
        });
        var hybrid = new HybridKnowledgeRetriever(
            store,
            lexical,
            Options.Create(new VectorStoreOptions()),
            ragOptions,
            NullLogger<HybridKnowledgeRetriever>.Instance);

        var golden = AIEnabledRma.Rag.Evaluation.RetrievalGoldenSet.Load(Path.Combine(RepositoryPaths.Root(), "eval", "retrieval-golden.json"));
        var lexicalRecall = (await AIEnabledRma.Rag.Evaluation.RetrievalGoldenSet.ScoreAsync(golden, lexical, Ct)).RecallAt3;
        var hybridRecall = (await AIEnabledRma.Rag.Evaluation.RetrievalGoldenSet.ScoreAsync(golden, hybrid, Ct)).RecallAt3;

        TestContext.Current.TestOutputHelper?.WriteLine($"recall@3 lexical={lexicalRecall:0.000} hybrid={hybridRecall:0.000}");
        Assert.True(hybridRecall >= lexicalRecall, $"hybrid recall@3 {hybridRecall:0.000} < lexical {lexicalRecall:0.000}");
        Assert.True(hybridRecall >= 0.8, $"hybrid recall@3 {hybridRecall:0.000}");
    }

    [Fact]
    public async Task The_lexical_list_is_asked_for_the_caller_s_top_k_and_not_a_wider_one()
    {
        // The regression this pins, measured on 2026-12-10: asking for ten and keeping three drops
        // the related article a short question reaches through, because the lexical index puts those
        // at the end of a wide list. Hybrid recall@3 fell to 0.925 against the lexical 0.950.
        var store = await StoreAsync();
        await store.IngestAsync(KbKinds.Article, ArticleDocuments.From(ShippedArticles()), Ct);

        var ragOptions = Options.Create(new RagOptions());
        var loaded = ShippedArticles();
        var lexical = new KnowledgeIndexRetriever(new KnowledgeIndexHolder
        {
            Current = new KnowledgeIndex(loaded, Options.Create(new RagRetrievalOptions()), ragOptions),
        });
        var asked = new RecordingRetriever(lexical);
        var hybrid = new HybridKnowledgeRetriever(
            store,
            asked,
            Options.Create(new VectorStoreOptions()),
            ragOptions,
            NullLogger<HybridKnowledgeRetriever>.Instance);

        await hybrid.RetrieveAsync(
            new KnowledgeRetrievalQuery { Query = "screen stays black", ScopeTokens = new HashSet<string>(), TopK = 3 },
            Ct);

        var query = Assert.Single(asked.Queries);
        Assert.Equal(3, query.TopK);
    }

    /// <summary>Records what the hybrid retriever asked the lexical list for.</summary>
    private sealed class RecordingRetriever(IKnowledgeRetriever inner) : IKnowledgeRetriever
    {
        public List<KnowledgeRetrievalQuery> Queries { get; } = [];

        public Task<KnowledgeRetrievalResult> RetrieveAsync(KnowledgeRetrievalQuery query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return inner.RetrieveAsync(query, cancellationToken);
        }
    }

    [Fact]
    public async Task An_unreachable_store_falls_back_to_the_in_memory_index()
    {
        var loaded = ShippedArticles();
        var ragOptions = Options.Create(new RagOptions());
        var lexical = new KnowledgeIndexRetriever(new KnowledgeIndexHolder
        {
            Current = new KnowledgeIndex(loaded, Options.Create(new RagRetrievalOptions()), ragOptions),
        });
        await using var nowhere = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=placeholder;Timeout=2");
        var hybrid = new HybridKnowledgeRetriever(
            new PgVectorKnowledgeStore(nowhere, new HashingEmbeddingModel()),
            lexical,
            Options.Create(new VectorStoreOptions()),
            ragOptions,
            NullLogger<HybridKnowledgeRetriever>.Instance);

        var result = await hybrid.RetrieveAsync(
            new KnowledgeRetrievalQuery { Query = "screen stays black", ScopeTokens = new HashSet<string>(), TopK = 3 },
            Ct);

        Assert.Contains(result.Articles, a => a.Id == "kb-0004");
    }

    [Fact]
    public async Task An_unreachable_embedding_model_is_named_when_retrieval_falls_back()
    {
        // The store is built and filled by the same model the retriever is given, so the only failure
        // this test can produce is the embedding call itself: the one an operator gets when the server
        // is down or the model was never pulled.
        var model = new HashingEmbeddingModel();
        await (await StoreAsync(model)).IngestAsync(
            KbKinds.Article, ArticleDocuments.From(ShippedArticles()), Ct);

        var offline = new PgVectorKnowledgeStore(_dataSource!, new OfflineEmbeddingModel(model));
        var ragOptions = Options.Create(new RagOptions());
        var loaded = ShippedArticles();
        var lexical = new KnowledgeIndexRetriever(new KnowledgeIndexHolder
        {
            Current = new KnowledgeIndex(loaded, Options.Create(new RagRetrievalOptions()), ragOptions),
        });
        var logs = new RecordingLogger<HybridKnowledgeRetriever>();
        var hybrid = new HybridKnowledgeRetriever(
            offline,
            lexical,
            Options.Create(new VectorStoreOptions()),
            ragOptions,
            logs);

        var result = await hybrid.RetrieveAsync(
            new KnowledgeRetrievalQuery { Query = "screen stays black", ScopeTokens = new HashSet<string>(), TopK = 3 },
            Ct);

        // The fallback still answers, and it says which model was missing and what it did.
        Assert.Contains(result.Articles, a => a.Id == "kb-0004");
        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("fell back to the lexical index", warning, StringComparison.Ordinal);
        Assert.Contains(model.Name, warning, StringComparison.Ordinal);
        Assert.Contains("docker compose --profile ollama", warning, StringComparison.Ordinal);
    }

    /// <summary>Answers like the real model (same name and dimensions) but is never reachable.</summary>
    private sealed class OfflineEmbeddingModel(IEmbeddingModel inner) : IEmbeddingModel
    {
        public string Name => inner.Name;

        public int Dimensions => inner.Dimensions;

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused (localhost:11434)");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private async Task<int> ScalarAsync(string sql)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync(Ct);
        await using var cmd = new NpgsqlCommand(sql, connection);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class FailingEmbeddingModel(IEmbeddingModel inner, string marker) : IEmbeddingModel
    {
        public string Name => inner.Name;

        public int Dimensions => inner.Dimensions;

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
            texts.Any(t => t.Contains(marker, StringComparison.Ordinal))
                ? throw new HttpRequestException("synthetic embedding outage")
                : inner.EmbedAsync(texts, cancellationToken);
    }
}

internal static class RepositoryPaths
{
    public static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
