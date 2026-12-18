namespace AIEnabledRma.Data;

/// <summary>
/// One chooser offer a visitor was shown: the masked accounts and the identifiers they typed, as
/// JSON, under the opaque offer value that travels in the page's hidden field.
/// </summary>
public sealed class WizardOffer
{
    public required string Key { get; set; }

    public required string Payload { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }
}

/// <summary>
/// One client's fixed-window counter for a rate-limit policy. The key carries the policy and the
/// client address; the window starts at the first request and lasts the policy's window.
/// </summary>
public sealed class RateLimitWindow
{
    public required string Key { get; set; }

    public DateTimeOffset WindowStartUtc { get; set; }

    public int Count { get; set; }
}
