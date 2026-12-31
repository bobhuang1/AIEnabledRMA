using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Observability;

namespace AIEnabledRma.Ai;

/// <summary>
/// Settings for the guard in front of the configured AI provider: a daily call cap and a circuit
/// breaker. The default deployment starts with both on, because a provider that is refusing slowly
/// or a loop across client addresses can otherwise spend every call the account has.
/// </summary>
public sealed class ProviderGuardOptions
{
    public const string SectionName = "Ai:ProviderGuard";

    /// <summary>
    /// The most model calls one UTC day may make. Zero disables the daily cap. The counter resets
    /// at 00:00 UTC, so a cap hit near midnight recovers without a restart.
    /// </summary>
    public int MaxCallsPerDay { get; set; } = 2000;

    /// <summary>
    /// Consecutive provider failures that open the breaker. A success resets the count.
    /// </summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>
    /// How long calls are refused after the breaker opens, in seconds. After this time one probe
    /// call is allowed; a success closes the breaker and a failure opens it again.
    /// </summary>
    public int CooldownSeconds { get; set; } = 60;
}

/// <summary>
/// Thrown when <see cref="GuardedChatModel"/> refuses a call before it reaches the provider. The
/// triage pipeline catches it like any other provider failure and returns the fail-closed fallback,
/// so a refused call never becomes an unverified verdict.
/// </summary>
public sealed class ProviderCallRefusedException(string reason, string providerName)
    : Exception($"AI provider '{providerName}' call refused: {reason}.")
{
    /// <summary>Why the guard refused the call: <c>daily-cap</c> or <c>circuit-open</c>.</summary>
    public string Reason { get; } = reason;

    public string ProviderName { get; } = providerName;
}

/// <summary>
/// The shared state for one deployment's provider calls: a per-UTC-day counter and a circuit
/// breaker over consecutive failures. Registered once, so every request and every guard instance
/// spends the same allowance and sees the same breaker.
/// </summary>
/// <remarks>
/// The breaker state is: closed while <see cref="_openUntil"/> is null; open while the clock is
/// before <see cref="_openUntil"/>; and half-open after that, where one probe call is allowed. A
/// successful probe closes it, a failed probe opens it for another cooldown. A call refused by the
/// guard never reaches the provider and does not count towards the day's calls.
/// </remarks>
public sealed class ProviderCallGuard(ProviderGuardOptions options, TimeProvider time)
{
    private readonly Lock _gate = new();
    private DateOnly _day;
    private bool _daySet;
    private int _callsToday;
    private int _consecutiveFailures;
    private DateTimeOffset? _openUntil;
    private bool _probeInFlight;
    private long _generation;

    /// <summary>
    /// Checks whether a call may run and, if so, spends one call for the current UTC day and returns
    /// a token that ties the result to the breaker state the call started in.
    /// </summary>
    public bool TryBeginCall(out string? refusedReason, out ProviderCallToken token)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);

            if (!_daySet || _day != today)
            {
                _day = today;
                _callsToday = 0;
                _daySet = true;
            }

            if (options.MaxCallsPerDay > 0 && _callsToday >= options.MaxCallsPerDay)
            {
                refusedReason = RmaMetrics.RefusalDailyCap;
                token = default;
                return false;
            }

            if (_openUntil is { } openUntil)
            {
                if (now < openUntil || _probeInFlight)
                {
                    refusedReason = RmaMetrics.RefusalCircuitOpen;
                    token = default;
                    return false;
                }

                // The cooldown has passed: this call is the one probe allowed before the breaker
                // decides to close or open again.
                _probeInFlight = true;
                _callsToday++;
                refusedReason = null;
                token = new ProviderCallToken(_generation, IsProbe: true);
                return true;
            }

            _callsToday++;
            refusedReason = null;
            token = new ProviderCallToken(_generation, IsProbe: false);
            return true;
        }
    }

    /// <summary>
    /// The call succeeded: close the breaker and reset the failure count, unless the call started
    /// in an older breaker generation (an in-flight call from before the breaker opened).
    /// </summary>
    public void RecordSuccess(ProviderCallToken token)
    {
        lock (_gate)
        {
            if (token.Generation != _generation)
            {
                return;
            }

            _consecutiveFailures = 0;
            _openUntil = null;
            _probeInFlight = false;
            if (token.IsProbe)
            {
                _generation++;
            }
        }
    }

    /// <summary>
    /// The call failed: count it and open the breaker for a cooldown when the threshold is reached.
    /// A failed probe opens it again for another full cooldown. A result from an older breaker
    /// generation is ignored.
    /// </summary>
    public void RecordFailure(ProviderCallToken token)
    {
        lock (_gate)
        {
            if (token.Generation != _generation)
            {
                return;
            }

            _probeInFlight = false;
            _consecutiveFailures++;

            if (token.IsProbe || _consecutiveFailures >= options.FailureThreshold)
            {
                _openUntil = time.GetUtcNow().AddSeconds(options.CooldownSeconds);
                _generation++;
            }
        }
    }

    /// <summary>The caller cancelled the request; release a probe slot without counting a failure.</summary>
    public void RecordCancelled(ProviderCallToken token)
    {
        lock (_gate)
        {
            if (token.Generation == _generation && token.IsProbe)
            {
                _probeInFlight = false;
            }
        }
    }
}

/// <summary>
/// Identifies the breaker state a call started in. A result with an older generation cannot open,
/// close or extend the breaker after another call has already changed it.
/// </summary>
public readonly record struct ProviderCallToken(long Generation, bool IsProbe);

/// <summary>
/// Wraps the selected provider with the shared <see cref="ProviderCallGuard"/>. Refused calls record
/// a refusal metric and throw <see cref="ProviderCallRefusedException"/>; the inner provider is not
/// called.
/// </summary>
public sealed class GuardedChatModel(IChatModel inner, ProviderCallGuard guard) : IChatModel
{
    public string ProviderName => inner.ProviderName;

    public async Task<ChatCompletion> CompleteAsync(
        ChatRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!guard.TryBeginCall(out var reason, out var token))
        {
            var refused = reason ?? RmaMetrics.RefusalCircuitOpen;
            RmaMetrics.RecordChatRefusal(refused);
            throw new ProviderCallRefusedException(refused, inner.ProviderName);
        }

        try
        {
            var completion = await inner.CompleteAsync(request, cancellationToken);
            guard.RecordSuccess(token);
            return completion;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The customer left; that is not the provider failing, so it must not count towards the
            // breaker. A provider timeout arrives as an OperationCanceledException whose caller
            // token is not cancelled, so it does count below.
            guard.RecordCancelled(token);
            throw;
        }
        catch
        {
            guard.RecordFailure(token);
            throw;
        }
    }
}
