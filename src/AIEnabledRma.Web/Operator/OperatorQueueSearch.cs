namespace AIEnabledRma.Web.Operator;

/// <summary>
/// The simple search on the operator queue: an RMA number or a customer's email, matched
/// case-insensitively as a substring of what the operator can already see on the dashboard.
/// </summary>
public static class OperatorQueueSearch
{
    /// <summary>The longest query kept; a search box is not a place to paste a document.</summary>
    public const int MaxQueryLength = 128;

    /// <summary>The trimmed, bounded query, or null when the box was empty.</summary>
    public static string? Normalise(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var trimmed = query.Trim();

        return trimmed.Length <= MaxQueryLength ? trimmed : trimmed[..MaxQueryLength];
    }

    /// <summary>Whether a queue row's RMA number or customer email contains the query.</summary>
    public static bool Matches(string? rmaNumber, string? customerEmail, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        return (!string.IsNullOrWhiteSpace(rmaNumber)
                && rmaNumber.Contains(query, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(customerEmail)
                && customerEmail.Contains(query, StringComparison.OrdinalIgnoreCase));
    }
}
