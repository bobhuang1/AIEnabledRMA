using AIEnabledRma.Rag.Knowledge;

namespace AIEnabledRma.Web.Operator;

/// <summary>One owner's article count, and how many of them are overdue for review.</summary>
public sealed record OwnerReviewCount(string Key, string Label, int Total, int Overdue);

/// <summary>
/// The knowledge-review filter on the operator dashboard: owner and overdue state, applied in one
/// place so the counts shown in the filter and the rows under it cannot disagree.
/// </summary>
public static class KnowledgeReviewFilter
{
    public const string All = "all";

    public const string Overdue = "overdue";

    public const string Current = "current";

    /// <summary>The filter key for articles with no owner.</summary>
    public const string Unowned = "unowned";

    /// <summary>The selected owner key, or an empty string for all owners.</summary>
    public static string NormaliseOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            return string.Empty;
        }

        var trimmed = owner.Trim();

        return trimmed.Equals(Unowned, StringComparison.OrdinalIgnoreCase) ? Unowned : trimmed;
    }

    /// <summary>The selected review state; anything unrecognised means all articles.</summary>
    public static string NormaliseReview(string? review) =>
        review?.Trim().ToLowerInvariant() switch
        {
            Overdue => Overdue,
            Current => Current,
            _ => All,
        };

    /// <summary>The owner key an article belongs under, for the filter and the counts.</summary>
    public static string KeyFor(string? owner) =>
        string.IsNullOrWhiteSpace(owner) ? Unowned : owner.Trim();

    /// <summary>
    /// One row per owner with the total and overdue counts, so the overdue count and its owner sit in
    /// the same place. Unowned articles are a row too: an article with nobody to remind is the one
    /// most likely to stay overdue.
    /// </summary>
    public static IReadOnlyList<OwnerReviewCount> OwnerCounts(
        IEnumerable<KnowledgeArticle> articles,
        DateTimeOffset now,
        int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        return articles
            .GroupBy(article => KeyFor(article.Owner), StringComparer.OrdinalIgnoreCase)
            .Select(group => new OwnerReviewCount(
                group.Key,
                group.Key.Equals(Unowned, StringComparison.OrdinalIgnoreCase)
                    ? "(unowned)"
                    : group.First().Owner!.Trim(),
                group.Count(),
                group.Count(article => KnowledgeReview.IsDue(article, now, intervalDays))))
            .OrderBy(count => count.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(count => count.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The articles matching an owner and review state, soonest next review first.</summary>
    public static IReadOnlyList<KnowledgeArticle> Apply(
        IEnumerable<KnowledgeArticle> articles,
        string? owner,
        string? review,
        DateTimeOffset now,
        int intervalDays)
    {
        ArgumentNullException.ThrowIfNull(articles);

        var selectedOwner = NormaliseOwner(owner);
        var selectedReview = NormaliseReview(review);

        return articles
            .Where(article => MatchesOwner(article, selectedOwner))
            .Where(article => selectedReview switch
            {
                Overdue => KnowledgeReview.IsDue(article, now, intervalDays),
                Current => !KnowledgeReview.IsDue(article, now, intervalDays),
                _ => true,
            })
            .OrderBy(article => KnowledgeReview.NextReviewOn(article, intervalDays) ?? DateTimeOffset.MinValue)
            .ThenBy(article => article.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static bool MatchesOwner(KnowledgeArticle article, string selectedOwner) =>
        selectedOwner.Length == 0
        || (selectedOwner.Equals(Unowned, StringComparison.OrdinalIgnoreCase)
            ? string.IsNullOrWhiteSpace(article.Owner)
            : string.Equals(article.Owner?.Trim(), selectedOwner, StringComparison.OrdinalIgnoreCase));
}
