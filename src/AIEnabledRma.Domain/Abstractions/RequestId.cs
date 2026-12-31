using System.Text.RegularExpressions;

namespace AIEnabledRma.Domain.Abstractions;

/// <summary>
/// The per-request identifier carried through the hosts, the logs and the audit rows.
/// </summary>
/// <remarks>
/// A caller may send <c>X-Request-ID</c>, which is useful when a proxy or an agent already
/// assigned one. It is accepted only when it matches a short, safe pattern: the value is written
/// to logs and columns, so it is a label and never a capability. Anything missing or malformed is
/// replaced with a fresh 32-hex identifier rather than refused, because a request that cannot be
/// traced is worse than a request with a new id.
/// </remarks>
public static partial class RequestId
{
    public const string HeaderName = "X-Request-ID";

    /// <summary>The key under which a host stores the resolved id in <c>HttpContext.Items</c>.</summary>
    public const string ItemKey = "AIEnabledRma.RequestId";

    public const int MaxLength = 64;

    private const int MinimumLength = 8;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{8,64}\z")]
    private static partial Regex Allowed();

    public static bool IsAccepted(string? value) =>
        value is { Length: >= MinimumLength and <= MaxLength } && Allowed().IsMatch(value);

    /// <summary>The supplied value when it is accepted, otherwise a new 32-hex identifier.</summary>
    public static string Resolve(string? supplied)
    {
        var candidate = supplied?.Trim();

        return IsAccepted(candidate) ? candidate! : Guid.NewGuid().ToString("N");
    }
}
