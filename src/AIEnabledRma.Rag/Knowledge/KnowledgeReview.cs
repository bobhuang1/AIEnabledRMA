namespace AIEnabledRma.Rag.Knowledge;

/// <summary>
/// When a knowledge article is due for review. An article with no review date is due at once: it
/// has never been checked by a person, so there is no interval to count from.
/// </summary>
public static class KnowledgeReview
{
    public static bool IsDue(KnowledgeArticle article, DateTimeOffset now, int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(article);

        return article.ReviewedAt is not { } reviewedAt || now >= reviewedAt.AddDays(intervalDays);
    }

    public static IReadOnlyList<KnowledgeArticle> Due(
        IEnumerable<KnowledgeArticle> articles,
        DateTimeOffset now,
        int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        return articles
            .Where(article => IsDue(article, now, intervalDays))
            .OrderBy(article => article.ReviewedAt ?? DateTimeOffset.MinValue)
            .ThenBy(article => article.Id, StringComparer.Ordinal)
            .ToList();
    }
}
