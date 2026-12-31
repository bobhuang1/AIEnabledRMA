using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Observability;
using AIEnabledRma.Domain.Triage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Rag.Store;

/// <summary>Turns the vector store on (<c>Rag:VectorStore</c>).</summary>
public sealed class VectorStoreOptions
{
    public const string SectionName = "Rag:VectorStore";

    /// <summary>
    /// When true, retrieval runs hybrid (full-text + vector) over the pgvector store filled by
    /// <c>DbAdmin kb-ingest</c>. When false (default) the in-memory lexical index serves, which is
    /// what the offline demo and most unit tests use.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Chunks fetched before grouping into documents.</summary>
    public int ChunkCandidates { get; set; } = 20;

    /// <summary>Most chunks of one document joined into its snippet.</summary>
    public int ChunksPerDocument { get; set; } = 2;

    /// <summary>
    /// Weight of a lexical rank against one store list when a redacted case competes with articles
    /// (a case at the top of both store lists scores 2/61; the top article scores LexicalWeight/61).
    /// </summary>
    public double LexicalWeight { get; set; } = 1;

    /// <summary>
    /// The cosine similarity a document needs before the store may add it on its own. A document
    /// that only the store found is dropped when its best chunk is below this value, and 0 disables
    /// the check. Lexical hits are never subject to it: the lexical index is the reviewed, measured
    /// baseline, and a document it chose is an answer even when the store ranks its chunk poorly.
    /// </summary>
    /// <remarks>
    /// Reciprocal-rank fusion always returns its nearest candidates, so a question about shipping
    /// costs gets the three chunks that are nearest to it, however far away those are. Without a
    /// floor the store therefore cites something for every question, which is the false-citation
    /// rate <c>HybridScaleTests</c> measures.
    /// <para>
    /// The default is measured, not chosen: on 2026-12-09, over 1,200 synthetic articles with the
    /// hashing embedding model, the best chunk of a question the corpus answers scored 0.359 at its
    /// lowest (p50 0.617, max 0.760), and the best chunk of a question it cannot answer scored
    /// 0.186 at its highest (p50 0.035). 0.30 sits in that gap, nearer the middle (0.27) than the
    /// edge, so a corpus whose answered questions score a little lower than this one still keeps its
    /// store-only documents. With it, both retrievers rank every answerable question the same and no
    /// unanswerable one is cited; with 0, all twelve were. Re-run <c>HybridScaleTests</c> before
    /// changing it, and measure on the deployment's own embedding model before turning the store on.
    /// </para>
    /// </remarks>
    public double SimilarityFloor { get; set; } = 0.30;
}

/// <summary>
/// Hybrid retrieval over <see cref="PgVectorKnowledgeStore"/>, returning documents (articles and
/// redacted cases) with their best chunks as the snippet. The product-scope rule is the lexical
/// index's rule, resolved here to the list of scope entries a session may see and applied in SQL
/// before ranking. If the store cannot be reached, retrieval falls back to the in-memory index of
/// reviewed articles rather than answering with nothing.
/// </summary>
public sealed class HybridKnowledgeRetriever(
    PgVectorKnowledgeStore store,
    IKnowledgeRetriever fallback,
    IOptions<VectorStoreOptions> options,
    IOptions<RagOptions> ragOptions,
    ILogger<HybridKnowledgeRetriever> logger) : IKnowledgeRetriever
{
    /// <summary>Scales an article only the store found, so it ranks below every lexical article.</summary>
    private const double StoreOnlyArticleWeight = 0.25;

    public async Task<KnowledgeRetrievalResult> RetrieveAsync(KnowledgeRetrievalQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The same ambient scope the triage uses, so a fallback warning names the request even
        // when it comes from the embedding store rather than from the pipeline.
        using var scope = query.CorrelationId is { Length: > 0 } correlationId
            ? logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = correlationId })
            : null;

        var allowed = AllowedScopes(query.ScopeTokens, ragOptions.Value.EnabledProductFamilies);

        IReadOnlyList<KbChunkHit> hits;
        try
        {
            hits = await store.SearchAsync(query.Query, allowed, options.Value.ChunkCandidates, cancellationToken);
        }
        catch (EmbeddingUnavailableException ex)
        {
            // An outage with a name and a next step. An operator who enabled hybrid retrieval and
            // never started the embedding server otherwise sees answers that look hybrid and are
            // lexical, with nothing to explain the difference.
            logger.LogWarning(
                ex,
                "The embedding model {Model} is unreachable, so retrieval fell back to the lexical index; answers are lexical-only until it answers. Start it with `docker compose --profile ollama up -d ollama` and pull the model with `docker compose exec ollama ollama pull nomic-embed-text`, or set Embeddings:Provider=hashing for an offline run.",
                ex.ModelName);
            RmaMetrics.RecordRetrievalFallback("embedding");
            return await fallback.RetrieveAsync(query, cancellationToken);
        }
        catch (EmbeddingModelMismatchException ex)
        {
            // Configuration error, not an outage: the store was built with another model.
            logger.LogError(ex, "Embedding model mismatch; serving from the in-memory article index until the store is re-embedded.");
            RmaMetrics.RecordRetrievalFallback("model-mismatch");
            return await fallback.RetrieveAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Vector store retrieval failed; serving from the in-memory article index.");
            RmaMetrics.RecordRetrievalFallback("store");
            return await fallback.RetrieveAsync(query, cancellationToken);
        }

        // The in-memory lexical retriever (synonym expansion, category boost, curated related
        // articles) is the third ranked list. Its ranking of reviewed articles is the measured
        // baseline, so fusing it in means the store adds recall (redacted cases, chunk-level
        // matches) without demoting what the lexical index already gets right.
        //
        // Asked for the caller's own TopK, not a wider one. A wider list looks like more room for
        // fusion and is not: the lexical index reserves part of the list for the related articles a
        // short question reaches through, and with TopK 10 those land at positions nine and ten, so
        // a fusion that keeps the first three keeps the direct matches and drops the expansion the
        // question needed. Measured on 2026-12-10: asking for ten made hybrid recall@3 0.925 against
        // the lexical index's 0.950, and asking for three puts rq-033 back at rank 1.
        var lexical = await fallback.RetrieveAsync(query, cancellationToken);

        if (hits.Count == 0 && lexical.Articles.Count == 0)
        {
            return new KnowledgeRetrievalResult
            {
                Articles = [],
                CorpusOutOfScope = lexical.CorpusOutOfScope && await store.CountInScopeAsync(allowed, cancellationToken) == 0,
                // The lexical index is the ranked authority for articles, so its reason for abstaining
                // travels with the empty list: a store that found nothing either still owes the caller
                // the distinction between a gap and a corpus with nothing in scope.
                Abstained = lexical.Abstained,
                BestCoverage = lexical.BestCoverage,
            };
        }

        var hints = query.CategoryHints.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fused = new Dictionary<(string Kind, string Id), (RetrievedArticle Article, double Score)>();
        var storeDocuments = new Dictionary<(string Kind, string Id), (RetrievedArticle Article, double Score, double Similarity)>();
        var floor = options.Value.SimilarityFloor;

        foreach (var group in hits.GroupBy(h => (h.Kind, h.SourceId)))
        {
            var best = group.OrderByDescending(h => h.Score).Take(Math.Max(1, options.Value.ChunksPerDocument)).ToList();

            // A small nudge for the device's own category, the same idea as the lexical index's
            // category boost: enough to break ties, not to outrank a better match.
            var boost = hints.Contains(best[0].Category) ? 0.25d / (PgVectorKnowledgeStore.RrfK + 1) : 0d;
            storeDocuments[group.Key] = (new RetrievedArticle
            {
                Id = best[0].SourceId,
                Title = best[0].Title,
                Category = best[0].Category,
                Score = 0,
                Snippet = string.Join("\n\n", best.OrderBy(h => h.Ordinal).Select(h => h.HeadingPath + "\n" + h.Text)),
                SourceKind = best[0].Kind,
                ChunkRef = string.Join(",", best.OrderBy(h => h.Ordinal).Select(h => $"{h.SourceId}#{h.Ordinal}")),
                CitationLabel = best[0].CitationLabel,
            }, best[0].Score + boost, group.Max(h => h.Similarity));
        }

        // Articles keep the lexical ranking: it is reviewed, tuned and measured on the golden set,
        // and the store must not demote what it gets right. Where the store matched the same
        // article, its best chunks replace the whole-article snippet.
        for (var rank = 0; rank < lexical.Articles.Count; rank++)
        {
            var article = lexical.Articles[rank];
            var key = (article.SourceKind, article.Id);
            var score = options.Value.LexicalWeight / (PgVectorKnowledgeStore.RrfK + rank + 1);
            fused[key] = storeDocuments.TryGetValue(key, out var chunked)
                ? (article with { Snippet = chunked.Article.Snippet, ChunkRef = chunked.Article.ChunkRef }, score)
                : (article, score);
        }

        // The store adds what the lexical index cannot see. Redacted CRM cases compete on their own
        // fused score; an article only the store found is appended after the lexical ones. Both are
        // dropped below the floor: a fused rank says "nearest", not "related", so without the check
        // every question is answered by something, including the ones the corpus cannot answer.
        foreach (var (key, document) in storeDocuments)
        {
            if (fused.ContainsKey(key))
            {
                // The lexical index chose it, so it is an answer whatever the store thinks of it.
                continue;
            }

            if (document.Similarity < floor)
            {
                continue;
            }

            fused[key] = key.Kind == KbKinds.Article
                ? (document.Article, document.Score * StoreOnlyArticleWeight)
                : (document.Article, document.Score);
        }

        return new KnowledgeRetrievalResult
        {
            Articles = fused.Values
                .OrderByDescending(d => d.Score)
                .ThenBy(d => d.Article.Id, StringComparer.Ordinal)
                .Take(query.TopK)
                .Select(d => d.Article with { Score = Math.Round(d.Score, 6) })
                .ToList(),
            // An article the store added above the similarity floor is an answer, so the lexical
            // abstention only stands when the fused list is empty too.
            Abstained = lexical.Abstained && fused.Count == 0,
            BestCoverage = lexical.BestCoverage,
        };
    }

    /// <summary>
    /// The scope entries a session may see beyond universal ("*") documents: families the
    /// deployment has enabled that also match one of the session's scope tokens. Same rule as
    /// <see cref="KnowledgeIndex"/>; empty means universal documents only (fail closed).
    /// </summary>
    public static IReadOnlyCollection<string> AllowedScopes(IReadOnlySet<string> scopeTokens, IEnumerable<string> enabledFamilies) =>
        scopeTokens.Count == 0
            ? []
            : enabledFamilies
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Trim())
                .Where(entry => scopeTokens.Contains(entry)
                    || scopeTokens.Any(token =>
                        token.Contains(entry, StringComparison.OrdinalIgnoreCase)
                        || entry.Contains(token, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
}
