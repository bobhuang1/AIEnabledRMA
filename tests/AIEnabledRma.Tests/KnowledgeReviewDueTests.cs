using AIEnabledRma.Rag.Knowledge;

namespace AIEnabledRma.Tests;

/// <summary>
/// When an article is due for review: an unreviewed one at once, and a reviewed one at the exact
/// boundary of the interval, not one second before it.
/// </summary>
public sealed class KnowledgeReviewDueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_article_that_was_never_reviewed_is_due()
    {
        Assert.True(KnowledgeReview.IsDue(Article("kb-0001", reviewedAt: null), Now, 365));
    }

    [Fact]
    public void An_article_reviewed_exactly_one_interval_ago_is_due()
    {
        Assert.True(KnowledgeReview.IsDue(Article("kb-0001", Now.AddDays(-365)), Now, 365));
    }

    [Fact]
    public void An_article_one_second_inside_the_interval_is_not_due()
    {
        Assert.False(KnowledgeReview.IsDue(Article("kb-0001", Now.AddDays(-365).AddSeconds(1)), Now, 365));
    }

    [Fact]
    public void Due_lists_never_reviewed_and_oldest_first()
    {
        var articles = new[]
        {
            Article("fresh", Now.AddDays(-100)),
            Article("old", Now.AddDays(-400)),
            Article("never", null),
        };

        Assert.Equal(
            ["never", "old"],
            KnowledgeReview.Due(articles, Now, 365).Select(article => article.Id).ToArray());
    }

    private static KnowledgeArticle Article(string id, DateTimeOffset? reviewedAt) => new()
    {
        Id = id,
        Title = "An article",
        Category = "Troubleshooting",
        Body = "Body",
        SourcePath = $"{id}.md",
        ProductScope = ["*"],
        Keywords = ["screen"],
        Related = [],
        ReviewedBy = reviewedAt is null ? null : "reviewer",
        ReviewedAt = reviewedAt,
        ContentHash = "hash",
        Tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "screen" },
    };
}
