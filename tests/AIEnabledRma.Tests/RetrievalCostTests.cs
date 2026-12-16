using System.Collections;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan E1: a search costs articles x query terms, not articles x terms x articles. The bound is on
/// token lookups rather than on wall-clock time, so a slow or shared machine cannot change the
/// verdict and a failing timing assertion cannot be counted as a mutation kill.
/// </summary>
public sealed class RetrievalCostTests
{
    [Fact]
    public void The_work_a_search_does_scales_with_the_corpus_not_with_its_square()
    {
        var small = LookupsFor(articleCount: 200);
        var large = LookupsFor(articleCount: 2000);

        Assert.True(small > 0, "the search made no token lookup, so the counter is not wired to the index");

        // Ten times the articles must cost about ten times the lookups. A corpus scan inside scoring
        // would make each article cost another full pass over the corpus, so the large run would be
        // about a hundred times the small one.
        Assert.True(
            large <= small * 20,
            $"2000 articles made {large} token lookups and 200 articles made {small}: the work is not linear in the corpus.");

        // And one search still looks up each article's tokens only a bounded number of times: once for
        // each distinct query term in scoring, and up to twice for each question word in coverage.
        Assert.True(
            large <= 2000L * (300 + 600) + 100_000,
            $"2000 articles made {large} token lookups for a 300-word query, above the linear bound.");
    }

    private static long LookupsFor(int articleCount)
    {
        var words = Enumerable.Range(0, 3000).Select(i => $"w{i}").ToArray();
        var random = new Random(42);
        var lookups = new long[1];

        var articles = Enumerable.Range(0, articleCount).Select(i =>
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
                Tokens = new CountingSet(tokens, lookups),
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

        var result = index.Search(query);
        Assert.NotEmpty(result.Articles);

        return lookups[0];
    }

    /// <summary>An article's token set that counts every membership test the search asks of it.</summary>
    private sealed class CountingSet(HashSet<string> inner, long[] lookups) : IReadOnlySet<string>
    {
        public int Count => inner.Count;

        public bool Contains(string item)
        {
            lookups[0]++;
            return inner.Contains(item);
        }

        public IEnumerator<string> GetEnumerator() => inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();

        public bool IsProperSubsetOf(IEnumerable<string> other) => inner.IsProperSubsetOf(other);

        public bool IsProperSupersetOf(IEnumerable<string> other) => inner.IsProperSupersetOf(other);

        public bool IsSubsetOf(IEnumerable<string> other) => inner.IsSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<string> other) => inner.IsSupersetOf(other);

        public bool Overlaps(IEnumerable<string> other) => inner.Overlaps(other);

        public bool SetEquals(IEnumerable<string> other) => inner.SetEquals(other);
    }
}
