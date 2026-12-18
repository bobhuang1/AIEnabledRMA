namespace AIEnabledRma.Domain.Operations;

/// <summary>
/// The chooser offers a web host has shown a visitor, shared by every web instance through the
/// database.
/// </summary>
/// <remarks>
/// The offer used to live in each process's memory cache, so a visitor whose next request landed on
/// another instance was sent back to Start. The row is short-lived (fifteen minutes) and holds the
/// same masked accounts the page showed; the key is the opaque offer value in the form.
/// </remarks>
public interface IWizardOfferStore
{
    Task SaveAsync(
        string key,
        string payloadJson,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>The stored payload for <paramref name="key"/>, or null when it is missing or expired.</summary>
    Task<string?> GetAsync(string key, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// A shared fixed-window counter, so a rate limit holds across web instances rather than giving
/// each instance its own allowance.
/// </summary>
public interface IRateLimitStore
{
    /// <summary>
    /// Counts one request against <paramref name="key"/> in the window that starts at the first
    /// request and lasts <paramref name="window"/>, and returns the count after this request.
    /// </summary>
    Task<int> CountAndIncrementAsync(
        string key,
        DateTimeOffset now,
        TimeSpan window,
        CancellationToken cancellationToken);
}
