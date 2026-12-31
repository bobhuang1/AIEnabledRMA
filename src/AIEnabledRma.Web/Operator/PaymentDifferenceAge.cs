namespace AIEnabledRma.Web.Operator;

/// <summary>
/// How long an open payment difference has waited, for the read-only reconciliation report on the
/// operator dashboard. Age is clamped at zero so a clock that moved backwards cannot show a negative
/// wait.
/// </summary>
public static class PaymentDifferenceAge
{
    public static TimeSpan Age(DateTimeOffset createdAtUtc, DateTimeOffset now)
    {
        var age = now - createdAtUtc;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    /// <summary>The age in the shortest unit that still shows the waiting: days and hours, hours and
    /// minutes, or minutes.</summary>
    public static string Format(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        if (age.TotalDays >= 1)
        {
            return $"{(long)age.TotalDays}d {age.Hours}h";
        }

        if (age.TotalHours >= 1)
        {
            return $"{(long)age.TotalHours}h {age.Minutes}m";
        }

        return $"{age.Minutes}m";
    }
}
