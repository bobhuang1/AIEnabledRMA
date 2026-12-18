namespace AIEnabledRma.Domain.Operations;

/// <summary>
/// Limits on the money an operator can move without a second person or a configuration change.
/// </summary>
/// <remarks>
/// A single operator can capture an authorised repair fee. The shipped limit is deliberately low
/// enough that a misread fee or a compromised operator session cannot take an unusual sum in one
/// action; a deployment that needs a larger one raises the setting, which is a reviewable change.
/// </remarks>
public sealed class OperatorMoneyOptions
{
    public const string SectionName = "Operations:Money";

    /// <summary>The largest single repair fee an operator may capture. Voiding is not limited.</summary>
    public decimal MaxCaptureAmount { get; set; } = 500m;
}
