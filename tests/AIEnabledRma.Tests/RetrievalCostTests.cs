using System.Diagnostics;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan E1: a search costs articles x query terms, not articles x terms x articles. The bound is
/// generous on purpose; it exists to catch the quadratic corpus scan coming back, not to benchmark.
/// </summary>
public sealed class RetrievalCostTests
{
    [Fact]
    public void A_two_thousand_article_index_answers_a_long_query_quickly()
    {
        var words = Enumerable.Range(0, 3000).Select(i => $"w{i}").ToArray();
        var random = new Random(42);
        var articles = Enumerable.Range(0, 2000).Select(i =>
        {
            var tokens = Enumerable.Range(0, 120)
                .Select(_ => words[random.Next(words.Length)])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new KnowledgeArticle
            {
                Id = $"kb-synthetic-{i:D4}",
                Title = $"Synthetic article {i}",
                Category = "power",
                Body = string.Join(' ', tokens),
                SourcePath = $"synthetic/{i}.md",
                ProductScope = ["*"],
                Keywords = [],
                Related = [],
                ContentHash = new string('0', 64),
                Tokens = tokens,
            };
        }).ToList();

        var index = new KnowledgeIndex(
            new KnowledgeBaseLoadResult { Articles = articles },
            // Cost, not abstention: 300 random words out of 3000 share little with any one article,
            // so the coverage floor is off here and only the search work is measured.
            Options.Create(new RagRetrievalOptions { MinimumCoverage = 0 }),
            Options.Create(new RagOptions()));

        var query = new KnowledgeRetrievalQuery
        {
            Query = string.Join(' ', Enumerable.Range(0, 300).Select(i => words[(i * 7) % words.Length])),
            ScopeTokens = new HashSet<string>(),
            TopK = 6,
        };

        // Warm-up, so JIT and the first allocation are not what is measured.
        Assert.NotEmpty(index.Search(query).Articles);

        // The fastest of five, so a run that shares the machine with the rest of the suite measures
        // the search and not the scheduler. The quadratic scan this guards against took seconds.
        var fastest = long.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var watch = Stopwatch.StartNew();
            var result = index.Search(query);
            watch.Stop();

            Assert.NotEmpty(result.Articles);
            fastest = Math.Min(fastest, watch.ElapsedMilliseconds);
        }

        Assert.True(
            fastest < 200,
            $"A 300-term query over 2000 articles took {fastest} ms at best of five.");
    }
}
