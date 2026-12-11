using System.Diagnostics;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Knowledge;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Rag.Store;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AIEnabledRma.Tests;

/// <summary>
/// The hybrid retriever has only ever been measured on the nineteen shipped articles, where its
/// fusion has no room to show what it does. This builds a corpus of 1,200 synthetic articles and
/// 240 questions over a real pgvector database, then measures both retrievers on the same cases.
/// </summary>
/// <remarks>
/// What it asserts is the property the production pack's switch depends on, not a preference:
/// <list type="bullet">
///   <item>For articles, the hybrid ranker puts the same articles in the same order as the lexical
///   index, because a store-only article is fused below every lexical one. So switching the store on
///   changes no answer about an article — at nineteen articles or at 1,200.</item>
///   <item>The store does answer questions the lexical index refuses. Its search always returns
///   nearest chunks, so a question with no word the corpus uses still gets three citations, where
///   the lexical index returned none. That is a cost of switching it on, and it is measured here
///   rather than discovered in production.</item>
/// </list>
/// The corpus is synthetic and generated from a seed, so the numbers are reproducible without
/// carrying 1,200 markdown files: what is measured is the fusion and the store's plumbing, not the
/// wording of a real article.
/// </remarks>
public sealed class HybridScaleTests : IAsyncLifetime
{
    private const int Topics = 60;
    private const int Models = 20;
    private const int ArticleCount = Topics * Models;
    private const int AnswerableQuestions = 240;

    private readonly LiveDatabase _db = new("rma_kb_scale");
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

    /// <summary>The published facts, in one run over one database: parity, the false citations, and the cost.</summary>
    [Fact]
    public async Task The_hybrid_store_changes_no_article_rank_and_answers_questions_the_lexical_index_refuses()
    {
        var corpus = Corpus();

        var store = new PgVectorKnowledgeStore(_dataSource!, new HashingEmbeddingModel());
        await store.EnsureSchemaAsync(rebuild: false, Ct);

        var ingest = Stopwatch.StartNew();
        var report = await store.IngestAsync(KbKinds.Article, ArticleDocuments.From(corpus), Ct);
        ingest.Stop();

        Assert.True(report.Activated, "the store did not activate the generation, so nothing below measured fusion.");
        Assert.Equal(0, report.Failed);
        Assert.Equal(ArticleCount, report.Documents);
        Assert.True(report.Chunks >= ArticleCount, $"only {report.Chunks} chunks for {ArticleCount} articles");

        var ragOptions = Options.Create(new RagOptions());
        var lexical = new SynonymExpandingRetriever(new KnowledgeIndexHolder
        {
            Current = new KnowledgeIndex(corpus, Options.Create(new RagRetrievalOptions()), ragOptions),
        });

        // Two hybrids over the same store: the floor off, which is the behaviour the retriever had
        // before it existed, and the floor at its measured default. Everything the pack would serve
        // is the second one.
        var unfenced = new HybridKnowledgeRetriever(
            store,
            lexical,
            Options.Create(new VectorStoreOptions { SimilarityFloor = 0 }),
            ragOptions,
            NullLogger<HybridKnowledgeRetriever>.Instance);

        var hybrid = new HybridKnowledgeRetriever(
            store,
            lexical,
            Options.Create(new VectorStoreOptions()),
            ragOptions,
            NullLogger<HybridKnowledgeRetriever>.Instance);

        var answerable = Questions(corpus, AnswerableQuestions);
        var unanswerable = RefusedQuestions();

        var lexicalRun = await ScoreAsync(lexical, answerable, unanswerable);
        var unfencedRun = await ScoreAsync(unfenced, answerable, unanswerable);
        var hybridRun = await ScoreAsync(hybrid, answerable, unanswerable);

        // Both retrievers ran on the same cases; print all of it, because the numbers are the result.
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine(
            $"corpus: {ArticleCount} articles, {report.Chunks} chunks, ingest {ingest.ElapsedMilliseconds} ms");
        output?.WriteLine(
            $"lexical: recall@3 {lexicalRun.RecallAt3:0.000}  MRR {lexicalRun.Mrr:0.000}  "
            + $"p50 {lexicalRun.P50Milliseconds:0.00} ms  p95 {lexicalRun.P95Milliseconds:0.00} ms  "
            + $"cites on {lexicalRun.FalseCitations}/{unanswerable.Count} unanswerable");
        output?.WriteLine(
            $"no floor: recall@3 {unfencedRun.RecallAt3:0.000}  MRR {unfencedRun.Mrr:0.000}  "
            + $"cites on {unfencedRun.FalseCitations}/{unanswerable.Count} unanswerable");
        output?.WriteLine(
            $"floor {new VectorStoreOptions().SimilarityFloor:0.00}: recall@3 {hybridRun.RecallAt3:0.000}  "
            + $"MRR {hybridRun.Mrr:0.000}  p50 {hybridRun.P50Milliseconds:0.00} ms  "
            + $"cites on {hybridRun.FalseCitations}/{unanswerable.Count} unanswerable");

        // The store contributed: a fused article carries the chunk reference only the store can set,
        // so the equality below is fusion with a live store, not the lexical fallback.
        var probe = await hybrid.RetrieveAsync(
            new KnowledgeRetrievalQuery { Query = answerable[0].Question, ScopeTokens = Tokens(), TopK = 3 },
            Ct);
        Assert.Contains(probe.Articles, article => !string.IsNullOrEmpty(article.ChunkRef));

        // Parity, per question: the same article at the same rank, not merely the same aggregate.
        Assert.Equal(lexicalRun.Ranks, hybridRun.Ranks);
        Assert.Equal(lexicalRun.RecallAt3, hybridRun.RecallAt3);
        Assert.Equal(lexicalRun.Mrr, hybridRun.Mrr);
        Assert.Equal(1.000, hybridRun.RecallAt3);

        // The cost without a floor: every unanswerable question is answered by something, which is
        // the measured reason the store stayed off.
        Assert.Equal(0, lexicalRun.FalseCitations);
        Assert.Equal(unanswerable.Count, unfencedRun.FalseCitations);

        // With the floor, nothing is cited that the corpus cannot answer -- and no answerable
        // question lost a citation, because the lexical hits are not subject to the floor.
        Assert.Equal(0, hybridRun.FalseCitations);
        Assert.Equal(lexicalRun.RecallAt3, hybridRun.RecallAt3);
    }

    /// <summary>
    /// The floor is a number read off these two distributions, not a guess: the best chunk of a
    /// question the corpus answers is far closer than the best chunk of one it does not, and the
    /// default sits between the lowest answerable score and the highest refused one.
    /// </summary>
    [Fact]
    public async Task The_similarity_floor_separates_answerable_questions_from_refused_ones()
    {
        var corpus = Corpus();
        var store = new PgVectorKnowledgeStore(_dataSource!, new HashingEmbeddingModel());
        await store.EnsureSchemaAsync(rebuild: false, Ct);
        await store.IngestAsync(KbKinds.Article, ArticleDocuments.From(corpus), Ct);

        var answerable = await BestSimilaritiesAsync(store, Questions(corpus, AnswerableQuestions).Select(q => q.Question));
        var refused = await BestSimilaritiesAsync(store, RefusedQuestions());
        var floor = new VectorStoreOptions().SimilarityFloor;

        var lowest = answerable.Min();
        var highest = refused.Max();

        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"answerable: min {lowest:0.000}  p50 {Median(answerable):0.000}  max {answerable.Max():0.000}");
        output?.WriteLine($"refused:    min {refused.Min():0.000}  p50 {Median(refused):0.000}  max {highest:0.000}");
        output?.WriteLine($"floor:      {floor:0.000}");

        // A floor above every refused question and below every answerable one, with room on both
        // sides: the separation is the property, the midpoint is the choice.
        Assert.True(
            lowest > highest + 0.1,
            $"the two distributions overlap: answerable min {lowest:0.000}, refused max {highest:0.000}");
        Assert.True(floor > highest && floor < lowest, $"the floor {floor:0.000} is not between the distributions");
        Assert.True(Math.Abs(floor - (highest + lowest) / 2) < 0.1, $"the floor {floor:0.000} is not the midpoint");
    }

    /// <summary>The best chunk similarity the store returns for each question, or 0 when it returns none.</summary>
    private static async Task<IReadOnlyList<double>> BestSimilaritiesAsync(
        PgVectorKnowledgeStore store,
        IEnumerable<string> questions)
    {
        var scores = new List<double>();

        foreach (var question in questions)
        {
            var hits = await store.SearchAsync(question, [], 20, Ct);
            scores.Add(hits.Count == 0 ? 0 : hits.Max(h => h.Similarity));
        }

        return scores;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[sorted.Length / 2];
    }

    /// <summary>
    /// 1,200 articles: sixty symptom topics on twenty models. Deterministic from the arrays below, so
    /// two runs measure the same corpus and a change in the number is a change in the retriever.
    /// </summary>
    private static KnowledgeBaseLoadResult Corpus()
    {
        var symptoms = new[]
        {
            "a dead display", "a blank screen", "no power", "a short battery life",
            "a flashing light", "a grinding noise", "a stuck button", "a worn cable",
            "an overheating case", "a slow response", "a dropped signal", "a leaking seal",
        };

        var parts = new[]
        {
            "power connector", "ribbon cable", "battery latch", "antenna", "seal",
        };

        var causes = new[]
        {
            "a loose connector", "a worn cable", "a failing battery", "a damaged antenna", "a dried seal",
        };

        var families = new[] { "Vertex Widget", "Nimbus Beacon", "Orbit Sensor", "Delta Hub" };
        var modelNames = new[] { "Atlas", "Borealis", "Cinder", "Dune", "Ember" };

        var models = families
            .SelectMany(family => modelNames.Select(name => $"{family} {name}"))
            .ToArray();

        var articles = new List<KnowledgeArticle>(ArticleCount);

        for (var topic = 0; topic < Topics; topic++)
        {
            var symptom = symptoms[topic % symptoms.Length];
            var part = parts[topic % parts.Length];
            var cause = causes[topic % causes.Length];
            var category = parts[topic % parts.Length].Split(' ')[0];

            foreach (var model in models)
            {
                var title = $"Fixing {symptom} on the {model}";
                var body = string.Join(
                    "\n\n",
                    $"## Symptom\n\nThe {model} shows {symptom}, and the fault usually comes from {cause}.",
                    $"## What to check\n\n1. Inspect the {part} for damage.\n"
                    + $"2. Reconnect the {part} and try the unit again.\n"
                    + $"3. Write down the error code if {symptom} comes back.",
                    "## When to stop\n\nIf the part is damaged, do not open the case. Continue the return.");

                var id = $"kb-{articles.Count + 1:0000}";

                articles.Add(new KnowledgeArticle
                {
                    Id = id,
                    Title = title,
                    Category = category,
                    Body = body,
                    SourcePath = $"synthetic/{id}.md",
                    ProductScope = ["*"],
                    Keywords = [symptom, part, model],
                    Related = [],
                    ReviewedBy = "synthetic-corpus",
                    ReviewedAt = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero),
                    ContentHash = id,
                    Tokens = TextTokens.Tokenize($"{title}\n{body}\n{symptom} {part} {model}")
                        .ToHashSet(StringComparer.Ordinal),
                });
            }
        }

        return new KnowledgeBaseLoadResult
        {
            Articles = articles,
            Errors = [],
            LoadedAtUtc = DateTimeOffset.UtcNow,
            RootPath = "synthetic",
        };
    }

    /// <summary>
    /// One question per article for the first 240, in a customer's wording: the model, the symptom
    /// and the part, with the verb changed for every third case so the wording is not the article's.
    /// </summary>
    private static IReadOnlyList<(string Question, string Expected)> Questions(
        KnowledgeBaseLoadResult corpus, int count)
    {
        var asked = new List<(string, string)>(count);
        var step = corpus.Articles.Count / count;

        for (var i = 0; i < count; i++)
        {
            var article = corpus.Articles[i * step];
            var model = article.Keywords[^1];
            var symptom = article.Keywords[0];
            var part = article.Keywords[1];

            asked.Add(i % 3 == 0
                ? ($"my {model} will not come on, the {part} looks fine and I see {symptom}", article.Id)
                : ($"the {model} shows {symptom} and the {part} is what I checked", article.Id));
        }

        return asked;
    }

    private static IReadOnlyList<string> RefusedQuestions() =>
    [
        "what does shipping to Ireland cost",
        "can I pay with a bank transfer",
        "is there an app for Android",
        "when will the courier collect the parcel",
        "do you sell the tablet version",
        "can I change the account email",
        "how long does a refund take",
        "can I combine two orders",
        "is there a student discount",
        "can I collect from a shop",
        "what is the invoice currency",
        "do you deliver on Saturday",
    ];

    private static async Task<Run> ScoreAsync(
        IKnowledgeRetriever retriever,
        IReadOnlyList<(string Question, string Expected)> answerable,
        IReadOnlyList<string> unanswerable)
    {
        // One warm-up call, so the first question does not carry the connection and plan cost.
        await retriever.RetrieveAsync(Query(answerable[0].Question), Ct);

        var ranks = new List<int>(answerable.Count);
        var latencies = new List<double>(answerable.Count + unanswerable.Count);

        foreach (var (question, expected) in answerable)
        {
            var watch = Stopwatch.StartNew();
            var result = await retriever.RetrieveAsync(Query(question), Ct);
            watch.Stop();
            latencies.Add(watch.Elapsed.TotalMilliseconds);

            var rank = result.Articles
                .Select((article, index) => (article.Id, Rank: index + 1))
                .Where(hit => string.Equals(hit.Id, expected, StringComparison.OrdinalIgnoreCase))
                .Select(hit => hit.Rank)
                .DefaultIfEmpty(0)
                .First();

            ranks.Add(rank);
        }

        var falseCitations = 0;

        foreach (var question in unanswerable)
        {
            var watch = Stopwatch.StartNew();
            var result = await retriever.RetrieveAsync(Query(question), Ct);
            watch.Stop();
            latencies.Add(watch.Elapsed.TotalMilliseconds);

            if (result.Articles.Count > 0)
            {
                falseCitations++;
            }
        }

        latencies.Sort();

        return new Run(
            RecallAt3: Math.Round(ranks.Count(rank => rank is >= 1 and <= 3) / (double)answerable.Count, 3),
            Mrr: Math.Round(ranks.Sum(rank => rank == 0 ? 0d : 1d / rank) / answerable.Count, 3),
            Ranks: ranks,
            FalseCitations: falseCitations,
            P50Milliseconds: latencies[latencies.Count / 2],
            P95Milliseconds: latencies[(int)(latencies.Count * 0.95)]);
    }

    private static KnowledgeRetrievalQuery Query(string question) => new()
    {
        Query = question,
        ScopeTokens = Tokens(),
        TopK = 3,
    };

    /// <summary>No scope tokens: every synthetic article is universal, so the filter admits them all.</summary>
    private static HashSet<string> Tokens() => new(StringComparer.OrdinalIgnoreCase);

    private sealed record Run(
        double RecallAt3,
        double Mrr,
        IReadOnlyList<int> Ranks,
        int FalseCitations,
        double P50Milliseconds,
        double P95Milliseconds);
}
