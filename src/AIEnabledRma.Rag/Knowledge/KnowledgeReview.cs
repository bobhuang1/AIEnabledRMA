namespace AIEnabledRma.Rag.Knowledge;

/// <summary>
/// When a knowledge article is due for review. An article with no review date is due at once: it
/// has never been checked by a person, so there is no interval to count from.
/// </summary>
public static class KnowledgeReview
{
    /// <summary>
    /// The date the article is next due for review: its explicit next review date, or one interval
    /// after the last review for an article written before that field existed.
    /// </summary>
    public static DateTimeOffset? NextReviewOn(KnowledgeArticle article, int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(article);

        return article.NextReviewAt ?? article.ReviewedAt?.AddDays(intervalDays);
    }

    public static bool IsDue(KnowledgeArticle article, DateTimeOffset now, int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(article);

        return NextReviewOn(article, intervalDays) is not { } next || now >= next;
    }

    public static IReadOnlyList<KnowledgeArticle> Due(
        IEnumerable<KnowledgeArticle> articles,
        DateTimeOffset now,
        int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        return articles
            .Where(article => IsDue(article, now, intervalDays))
            .OrderBy(article => NextReviewOn(article, intervalDays) ?? DateTimeOffset.MinValue)
            .ThenBy(article => article.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>An article is overdue once its next review date has passed.</summary>
    public static bool IsOverdue(KnowledgeArticle article, DateTimeOffset now, int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(article);

        return NextReviewOn(article, intervalDays) is not { } next || now >= next;
    }

    public static IReadOnlyList<KnowledgeArticle> Overdue(
        IEnumerable<KnowledgeArticle> articles,
        DateTimeOffset now,
        int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        return articles
            .Where(article => IsOverdue(article, now, intervalDays))
            .OrderBy(article => NextReviewOn(article, intervalDays) ?? DateTimeOffset.MinValue)
            .ThenBy(article => article.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>An overdue article past the configured grace period.</summary>
    public static bool IsPastGrace(
        KnowledgeArticle article,
        DateTimeOffset now,
        int intervalDays,
        int graceDays)
    {
        ArgumentNullException.ThrowIfNull(article);

        return NextReviewOn(article, intervalDays) is not { } next
            || now >= next.AddDays(graceDays);
    }

    public static IReadOnlyList<KnowledgeArticle> PastGrace(
        IEnumerable<KnowledgeArticle> articles,
        DateTimeOffset now,
        int intervalDays,
        int graceDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        return articles
            .Where(article => IsPastGrace(article, now, intervalDays, graceDays))
            .OrderBy(article => NextReviewOn(article, intervalDays) ?? DateTimeOffset.MinValue)
            .ThenBy(article => article.Id, StringComparer.Ordinal)
            .ToList();
    }
}
