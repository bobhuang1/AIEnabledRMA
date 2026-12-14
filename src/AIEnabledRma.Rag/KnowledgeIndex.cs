using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Knowledge;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Rag;

/// <summary>
/// In-memory knowledge index. Loaded once at startup and swapped atomically on reload.
///
/// Ranking is deliberately transparent and inspectable: BM25-style lexical scoring over the
/// article token sets, with a scope filter applied *before* scoring. There is no embedding
/// model in the loop, which means retrieval behaves identically offline, in CI, and in
/// production, and an operator can reproduce any result by hand from the article text.
/// </summary>
public sealed class KnowledgeIndex
{
    private readonly KnowledgeBaseLoadResult _loaded;
    private readonly Dictionary<string, KnowledgeArticle> _byId;
    private readonly RagRetrievalOptions _options;
    private readonly HashSet<string> _enabledFamilies;

    // Corpus statistics BM25 reads for every candidate and every query term. Computed once per
    // load: recomputing them inside Score made a search cost articles x terms x articles (plan E1).
    private readonly double _averageLength;
    private readonly int _totalArticles;
    private readonly Dictionary<string, int> _documentFrequency;

    public KnowledgeIndex(
        KnowledgeBaseLoadResult loaded,
        IOptions<RagRetrievalOptions> options,
        IOptions<RagOptions> ragOptions)
    {
        _loaded = loaded;
        _options = options.Value;
        _enabledFamilies = ragOptions.Value.EnabledProductFamilies
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _byId = loaded.Articles.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        _totalArticles = Math.Max(1, loaded.Articles.Count);

        _averageLength = loaded.Articles.Count == 0
            ? 1d
            : Math.Max(1d, loaded.Articles.Average(a => Math.Max(1, a.Tokens.Count)));

        // Article token sets compare ignoring case, so the frequency table does too, and each
        // article counts once per term however its set spells it.
        _documentFrequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var article in loaded.Articles)
        {
            foreach (var token in article.Tokens.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _documentFrequency[token] = _documentFrequency.GetValueOrDefault(token) + 1;
            }
        }
    }

    public IReadOnlyList<KnowledgeArticle> Articles => _loaded.Articles;

    public IReadOnlyList<string> LoadErrors => _loaded.Errors;

    public DateTimeOffset LoadedAtUtc => _loaded.LoadedAtUtc;

    public string RootPath => _loaded.RootPath;

    public KnowledgeRetrievalResult Search(KnowledgeRetrievalQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        // Scope filter first. An article outside the session's product scope is not a
        // lower-ranked candidate, it is not a candidate at all.
        var candidates = _loaded.Articles
            .Where(a => IsInScope(a, query.ScopeTokens))
            .ToList();

        if (candidates.Count == 0)
        {
            return new KnowledgeRetrievalResult
            {
                Articles = [],
                CorpusOutOfScope = true,
            };
        }

        var queryTokens = Tokenize(query.Query);

        // The question's own words and their stems, which is the denominator the coverage floor uses.
        // Once per search, not once per candidate article: stemming a word inside the loop over
        // articles made a 300-word question over 2000 articles pay 600,000 stem calls.
        //
        // The customer's words, not the whole query: a triage query also carries the model and product
        // names, which no article repeats, so counting them made the share smaller and refused short
        // questions the corpus does answer. Ranking still uses the whole query.
        var question = string.IsNullOrWhiteSpace(query.Question) ? query.Query : query.Question;
        var queryWords = TextTokens.Words(question);
        var queryStems = queryWords.Select(TextTokens.Stem).ToArray();

        // Once per search, not once per candidate article.
        var distinctTokens = queryTokens.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var categoryHints = query.CategoryHints
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var scoredAll = candidates
            .Select(article => new
            {
                Article = article,
                Score = Score(article, queryTokens.Count, distinctTokens, categoryHints),
                Coverage = Coverage(article, queryWords, queryStems),
            })
            .ToList();

        // The best share of the question any in-scope article explains. Reported with an abstention so
        // the caller can tell a question that shares no word with the corpus from one that shares a
        // few: the first is a topic the corpus has never heard of, the second is the same topic asked
        // in words no article uses, and the customer is owed a different sentence for each.
        var bestCoverage = scoredAll.Count == 0 ? 0d : scoredAll.Max(x => x.Coverage);

        var scored = scoredAll
            // The floor is what abstains: below it an article shares too little with the question to
            // be a candidate, and returning three of them is how an unanswerable question gets
            // citations that read as an answer. At 0 nothing changes from before the setting existed.
            .Where(x => x.Score > 0d && x.Score >= _options.ScoreFloor)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Article.Id, StringComparer.Ordinal)
            .ToList();

        // Abstention by coverage: the best article has to explain enough of the question to be an
        // answer at all. The floor is a share of the question's own words, so the same value means the
        // same thing in a corpus of eighty articles and in one of twelve hundred; a raw BM25 score
        // does not (see MinimumCoverage and ScoreFloor). An abstention is reported rather than only
        // being an empty list: an empty list is also what a corpus with nothing in scope returns, and
        // the two are different answers to the customer.
        if (scored.Count == 0 || bestCoverage < _options.MinimumCoverage)
        {
            return new KnowledgeRetrievalResult
            {
                Articles = [],
                Abstained = true,
                BestCoverage = bestCoverage,
            };
        }

        // Reserve part of the top-K budget for curated siblings before spending it on direct
        // matches. Taking the full top-K here first left the expansion with no room, because
        // it stops as soon as the list is full, so related-article expansion could never run
        // and a short question could never reach the article its hit pointed at. Leftover
        // slots are then backfilled with the next-best direct matches, so reserving space
        // costs precision only when there really are no further matches.
        var reserved = Math.Clamp(_options.MaxRelatedExpansions, 0, Math.Max(0, query.TopK - 1));
        var directSlots = Math.Max(1, query.TopK - reserved);

        var selected = ExpandWithRelated(
            scored.Take(directSlots).Select(x => x.Article).ToList(),
            query.TopK,
            query.ScopeTokens);

        // Backfill any slot the expansion did not use.
        for (var i = directSlots; i < scored.Count && selected.Count < query.TopK; i++)
        {
            if (!selected.Any(a => string.Equals(a.Id, scored[i].Article.Id, StringComparison.OrdinalIgnoreCase)))
            {
                selected.Add(scored[i].Article);
            }
        }

        return new KnowledgeRetrievalResult
        {
            Articles = selected
                .Select((article, index) => new RetrievedArticle
                {
                    Id = article.Id,
                    Title = article.Title,
                    Category = article.Category,
                    // Rank decay rather than the raw score, so a related-article expansion
                    // sorts below the article that pulled it in.
                    Score = Math.Round(
                        (1d / (1d + index)) * Math.Max(scored[0].Score, _options.RelatedArticleFloor),
                        4),
                    Snippet = BuildSnippet(article, queryTokens),
                })
                .ToList(),
        };
    }

    /// <summary>
    /// The share of the question that the article explains, weighted by how much each word says.
    /// </summary>
    /// <remarks>
    /// The denominator is the question, not the corpus, which is what makes the number comparable
    /// between two corpora and between a question and its paraphrase. Stemming is included because the
    /// article index stores both forms of every word; a question asking about "charging" is covered by
    /// an article that says "charge".
    /// <para>
    /// A weighted form was measured on 2026-12-13 and rejected. Weighting each word by the idf the
    /// score uses scores better on the retrieval set - 0.15 keeps recall@3 0.950 and cites three of
    /// eight unanswerable questions, against five for this form at 0.25 - and on the triage set it
    /// refuses the question the injection case needs, so the injection pass rate falls from 1.000 to
    /// 0.500. That is the failure the raw score floor had, for the same reason: the corpus's own
    /// statistics make a legitimate triage question look thin. Counting words is what survives both
    /// sets, so this stays.
    /// </para>
    /// </remarks>
    private static double Coverage(
        KnowledgeArticle article,
        IReadOnlyList<string> queryWords,
        IReadOnlyList<string> queryStems)
    {
        if (queryWords.Count == 0)
        {
            return 0d;
        }

        var matched = 0;

        for (var i = 0; i < queryWords.Count; i++)
        {
            if (article.Tokens.Contains(queryWords[i]) || article.Tokens.Contains(queryStems[i]))
            {
                matched++;
            }
        }

        return (double)matched / queryWords.Count;
    }

    private bool IsInScope(KnowledgeArticle article, IReadOnlySet<string> scopeTokens)
    {
        if (article.IsUniversal)
        {
            return true;
        }

        if (scopeTokens.Count == 0)
        {
            // No scope information for the session: only universal articles are safe. This
            // is the fail-closed direction, and it is what stops a session with an
            // unidentified product from receiving model-specific guidance.
            return false;
        }

        // A scoped article is inert until the deployment names the product family it applies
        // to. `EnabledProductFamilies` is empty by default, so writing a scoped article is
        // not by itself enough to activate product-specific guidance.
        if (_enabledFamilies.Count == 0)
        {
            return false;
        }

        return article.ProductScope.Any(entry =>
            // Both sides must clear their own gate: the article is written for a family the
            // deployment has enabled, and that family appears in the session's scope.
            _enabledFamilies.Contains(entry)
            && (scopeTokens.Contains(entry)
                || scopeTokens.Any(token =>
                    token.Contains(entry, StringComparison.OrdinalIgnoreCase)
                    || entry.Contains(token, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// BM25 over the article's token set. Document frequency is computed across the whole
    /// in-scope corpus, so a term that appears in every article contributes almost nothing
    /// and a term that appears in one article dominates — which is the behaviour you want
    /// for a small, hand-written knowledge base.
    /// </summary>
    private double Score(
        KnowledgeArticle article,
        int queryTokenCount,
        IReadOnlyList<string> distinctTokens,
        HashSet<string> categoryHints)
    {
        if (queryTokenCount == 0)
        {
            return 0d;
        }

        const double k1 = 1.5;
        var b = _options.LengthNormalisation;

        var totalArticles = _totalArticles;
        var articleLength = Math.Max(1, article.Tokens.Count);
        var averageLength = _averageLength;

        double score = 0d;
        var matched = 0;

        foreach (var token in distinctTokens)
        {
            if (!article.Tokens.Contains(token))
            {
                continue;
            }

            matched++;

            // At least one: this article contains the term.
            var documentFrequency = Math.Max(1, _documentFrequency.GetValueOrDefault(token));
            var idf = Math.Log(1d + ((totalArticles - documentFrequency + 0.5d) / (documentFrequency + 0.5d)));

            var termFrequency = 1d;
            var normalization = k1 * (1d - b + b * (articleLength / averageLength));

            score += (idf * ((termFrequency * (k1 + 1d)) / (termFrequency + normalization)))
                     * _options.TermFrequencyWeight;
        }

        if (matched == 0)
        {
            return 0d;
        }

        // Coverage bonus: an article matching half the query is more likely to be the right
        // one than an article matching a single high-idf term in isolation.
        var coverage = (double)matched / queryTokenCount;

        // Category hint bonus, applied only when the query is genuinely about the product
        // family, so a generic question is not pulled toward one category.
        var categoryBonus = categoryHints.Count > 0
                            && categoryHints.Contains(article.Category.ToLowerInvariant())
            ? _options.CategoryHintBoost
            : 0d;

        return (score * _options.CoverageWeight * coverage) + categoryBonus;
    }

    /// <summary>
    /// Adds siblings named in <c>related</c> for the top hit, at a reduced rank. This is what
    /// makes a two-word customer question still reach the step-by-step article.
    /// </summary>
    private List<KnowledgeArticle> ExpandWithRelated(
        List<KnowledgeArticle> seed,
        int topK,
        IReadOnlySet<string> scopeTokens)
    {
        var result = new List<KnowledgeArticle>(seed);

        foreach (var article in seed.Take(_options.MaxRelatedExpansions))
        {
            foreach (var relatedId in article.Related)
            {
                if (result.Count >= topK)
                {
                    return result;
                }

                if (result.Any(a => string.Equals(a.Id, relatedId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!_byId.TryGetValue(relatedId, out var related))
                {
                    continue;
                }

                // Re-apply the scope gate to expanded articles. The candidate list was
                // filtered before scoring, but a `related` link is just a string in front
                // matter: following it without re-checking would let a session scoped to one
                // product family be handed an article scoped to another, which is exactly
                // the leak the scope gate exists to prevent.
                if (!IsInScope(related, scopeTokens))
                {
                    continue;
                }

                result.Add(related);
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the passage handed to the model. Limited to a sentence budget so the prompt
    /// stays bounded no matter how long an article is.
    /// </summary>
    private static string BuildSnippet(KnowledgeArticle article, IReadOnlyList<string> queryTokens)
    {
        var querySet = queryTokens.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var paragraphs = article.Body
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var ranked = paragraphs
            .Select(p => new
            {
                Paragraph = p,

                // Tokenised rather than substring-matched: the query is stemmed, so "charging" would
                // never contain the stem "charg" and every paragraph would look like a non-match.
                Hits = TextTokens.Tokenize(p).Count(querySet.Contains),
            })
            .OrderByDescending(x => x.Hits)
            .ThenBy(x => x.Paragraph.Length)
            .ToList();

        var builder = new System.Text.StringBuilder();
        foreach (var paragraph in ranked)
        {
            if (builder.Length >= RagRetrievalOptions.MaxSnippetCharacters)
            {
                break;
            }

            // Headings carry the structure of a checklist; keep them even with no token hits.
            if (paragraph.Hits == 0 && !paragraph.Paragraph.StartsWith('#'))
            {
                continue;
            }

            builder.AppendLine(paragraph.Paragraph);
        }

        var snippet = builder.ToString().Trim();
        return snippet.Length >= RagRetrievalOptions.MaxSnippetCharacters
            ? string.Concat(
                snippet.AsSpan(0, RagRetrievalOptions.MaxSnippetCharacters - 1),
                "…")
            : snippet;
    }

    private static IReadOnlyList<string> Tokenize(string value) => TextTokens.Tokenize(value);
}

public sealed class RagRetrievalOptions
{
    public const string SectionName = "Rag:Retrieval";

    /// <summary>
    /// Hard cap on the characters handed to the model for a single article, so prompt size
    /// cannot grow with the length of an article someone edits into the corpus.
    /// </summary>
    public const int MaxSnippetCharacters = 2400;

    /// <summary>
    /// Weight applied to the raw BM25 term-frequency term. Raising it sharpens the preference
    /// for an article matching a distinctive term; lowering it favours broad coverage.
    /// </summary>
    public double TermFrequencyWeight { get; set; } = 1.0;

    /// <summary>Weight applied to the query-coverage ratio.</summary>
    public double CoverageWeight { get; set; } = 1.0;

    /// <summary>
    /// Score added to an article whose category matches a product-family hint. Deliberately
    /// modest, so it breaks ties rather than overriding lexical relevance.
    /// </summary>
    public double CategoryHintBoost { get; set; } = 0.25;

    /// <summary>How many top articles may pull in their <c>related</c> siblings.</summary>
    public int MaxRelatedExpansions { get; set; } = 2;

    /// <summary>
    /// Ask <see cref="SynonymExpandingRetriever"/> instead of the lexical index directly.
    /// </summary>
    /// <remarks>
    /// On by default: the golden set measured it at 0.925 recall@3 against the plain index's 0.850,
    /// and the six questions it fixes are vocabulary gaps rather than ranking preferences. Turning
    /// it off is the ablation — the measurement entry for the map records both numbers — so a
    /// deployment that disables it is choosing a number the suite already knows.
    /// </remarks>
    public bool SynonymExpansion { get; set; } = true;

    /// <summary>
    /// Floor applied to the reported score of a related-article expansion, so an article with
    /// no lexical overlap of its own still scores above the scope guard's rejection bar.
    /// </summary>
    public double RelatedArticleFloor { get; set; } = 0.05;

    /// <summary>
    /// The BM25 length-normalisation strength, <c>b</c>. 0.75 is the usual value; lowering it
    /// favours long articles, raising it favours short ones.
    /// </summary>
    /// <remarks>
    /// It is a setting rather than a constant because it is the only lever on the documented
    /// ranking weakness: three questions in the golden set miss because their article is long and the
    /// shorter ones beside it win on length normalisation alone. A change here is a scoring change,
    /// so the retrieval floor may move only in a later commit that cites the measurement.
    /// </remarks>
    public double LengthNormalisation { get; set; } = 0.5;

    /// <summary>
    /// The share of the question's own words the best article must contain before the search returns
    /// anything, so a question the corpus cannot answer comes back with nothing instead of three weak
    /// hits. 0 disables the check.
    /// </summary>
    /// <remarks>
    /// This is the signal <see cref="ScoreFloor"/> is not: a share of the question is measured against
    /// the question, so one value survives a change of corpus size, while a raw BM25 score tuned on one
    /// corpus refused a legitimate triage question on another. The share is measured against
    /// <see cref="KnowledgeRetrievalQuery.Question"/> when the query also carries product context, so
    /// device names cannot make a documented fault look unanswerable. The sweep is recorded in
    /// <c>eval/retrieval-golden.json</c>: 0.20 and 0.25 keep every answerable hit (recall@3 0.950) and
    /// cut the cited unanswerable questions from seven to five; 0.30 costs four answerable questions
    /// (recall 0.850) and cannot be used. 0.25 is the last value on the plateau, so a corpus that scores
    /// a little lower keeps its answers. An idf-weighted share beat it on the retrieval set and took the
    /// triage injection pass rate to 0.500 at 0.15; the weighting is recorded on <c>Coverage</c> as the
    /// measured negative it is, and this value is the one both sets hold.
    /// </remarks>
    public double MinimumCoverage { get; set; } = 0.25;

    /// <summary>
    /// The score below which an article is not a match at all, so a question the corpus cannot
    /// answer comes back with nothing instead of three weak hits.
    /// </summary>
    /// <remarks>
    /// 0 is the value in service, and the reason is a measurement rather than a preference. A sweep
    /// from 0.05 to 0.30 on the retrieval set left recall@3 at 0.950 at every step and cut the cited
    /// unanswerable questions from seven to five at 0.20 - but the triage set measured at the same
    /// time shows why an absolute floor is the wrong instrument: at 0.20 the second injection case
    /// lost its only match, the scope guard refused the question, and the injection pass rate fell
    /// from 1.000 to 0.500. A raw BM25 score is not comparable between corpora, so a value tuned on
    /// one is a value that breaks another. What abstention needs is a signal that travels - coverage
    /// of the question, or a floor relative to the best match - and that is a change of its own,
    /// measured on both sets together.
    /// <para>
    /// <see cref="MinimumCoverage"/> is that change, made on 2026-12-13: a share of the question
    /// travels, and 0.25 cuts two false citations without moving an answerable rank or any triage
    /// number. This value stays, and its default stays 0, for a corpus whose score distribution a
    /// deployment does want to floor by hand.
    /// </para>
    /// </remarks>
    public double ScoreFloor { get; set; }
}
