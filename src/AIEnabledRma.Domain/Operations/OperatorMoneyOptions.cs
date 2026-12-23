namespace AIEnabledRma.Domain.Operations;

/// <summary>
/// Limits on the money an operator can move without a second person or a configuration change.
/// </summary>
/// <remarks>
/// A single operator can capture an authorised repair fee. Limits are per currency because one
/// number is too loose for some currencies and too tight for others; a currency with no entry uses
/// the fallback amount. A capture above its operator limit needs a different second person to
/// approve it and stays under the approved limit. Every operator also has a daily total per
/// currency, summed from the successful captures already in the audit trail.
/// </remarks>
public sealed class OperatorMoneyOptions
{
    public const string SectionName = "Operations:Money";

    /// <summary>The fallback largest single repair fee an operator may capture, for currencies with no entry.</summary>
    public decimal MaxCaptureAmount { get; set; } = 500m;

    /// <summary>Per-currency operator capture limits, keyed by three-letter code (for example <c>EUR</c>).</summary>
    public Dictionary<string, decimal> MaxCaptureAmounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fallback largest capture a second-person approval may allow.</summary>
    public decimal MaxApprovedCaptureAmount { get; set; } = 5000m;

    /// <summary>Per-currency limits for a capture approved by a second person.</summary>
    public Dictionary<string, decimal> MaxApprovedCaptureAmounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fallback daily total one operator may capture per currency.</summary>
    public decimal MaxDailyCaptureAmount { get; set; } = 2000m;

    /// <summary>Per-currency daily capture totals for one operator.</summary>
    public Dictionary<string, decimal> MaxDailyCaptureAmounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public decimal CaptureLimitFor(string? currencyCode) =>
        Lookup(MaxCaptureAmounts, MaxCaptureAmount, currencyCode);

    public decimal ApprovedCaptureLimitFor(string? currencyCode) =>
        Lookup(MaxApprovedCaptureAmounts, MaxApprovedCaptureAmount, currencyCode);

    public decimal DailyCaptureLimitFor(string? currencyCode) =>
        Lookup(MaxDailyCaptureAmounts, MaxDailyCaptureAmount, currencyCode);

    public bool IsUsable() =>
        MaxCaptureAmount > 0
        && MaxApprovedCaptureAmount > 0
        && MaxDailyCaptureAmount > 0
        && MaxCaptureAmounts.Values.All(value => value > 0)
        && MaxApprovedCaptureAmounts.Values.All(value => value > 0)
        && MaxDailyCaptureAmounts.Values.All(value => value > 0);

    private static decimal Lookup(Dictionary<string, decimal>? limits, decimal fallback, string? currencyCode) =>
        !string.IsNullOrWhiteSpace(currencyCode)
        && limits is not null
        && limits.TryGetValue(currencyCode.Trim(), out var value)
            ? value
            : fallback;
}
