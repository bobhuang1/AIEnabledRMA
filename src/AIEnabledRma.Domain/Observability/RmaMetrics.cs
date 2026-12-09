using System.Diagnostics;
using System.Diagnostics.Metrics;
using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Domain.Observability;

/// <summary>
/// The three questions an operator asks about this deployment, as counters: what triage decided,
/// whether retrieval answered from the vector store or fell back to the lexical index, and which
/// payments did not complete. Each is recorded where the decision is made rather than parsed from
/// a log line afterwards, so the numbers cannot disagree with what the host did.
/// </summary>
/// <remarks>
/// The meter is static and the counters are created once, which is what <see cref="Meter"/> is for:
/// the pipeline, the retriever and the payment gateway have no common lifetime, and threading a
/// metrics dependency through three constructors would put a counting concern in the way of each
/// of their tests. A listener (see <see cref="MetricsSnapshot"/>) subscribes to the meter, so
/// nothing here holds a reference to a host.
///
/// The labels are fixed strings from this file, never a customer's word, an article id or a
/// payment code: a counter label comes from a small set, and a value taken from input would grow
/// one series per request.
/// </remarks>
public static class RmaMetrics
{
    public const string MeterName = "AIEnabledRma";

    /// <summary>The scope guard refused the question; no model was called.</summary>
    public const string Refused = "refused";

    /// <summary>The model call, the schema check or the output scan failed; the fail-closed result was used.</summary>
    public const string Failed = "failed";

    /// <summary>A person must look at the case: the verdict came in under the review threshold.</summary>
    public const string Review = "review";

    /// <summary>The customer was given steps and has not said the fault is fixed.</summary>
    public const string Guided = "guided";

    /// <summary>The customer said the fault is fixed.</summary>
    public const string Resolved = "resolved";

    public static readonly Meter Meter = new(MeterName, "1.0");

    public static readonly Counter<long> TriageOutcomes = Meter.CreateCounter<long>(
        "rma.triage.outcomes",
        "{request}",
        "Triage results by outcome: refused, failed, review, guided or resolved.");

    public static readonly Counter<long> RetrievalFallbacks = Meter.CreateCounter<long>(
        "rma.retrieval.fallbacks",
        "{query}",
        "Retrievals answered from the lexical index because the vector store could not answer.");

    public static readonly Counter<long> PaymentFailures = Meter.CreateCounter<long>(
        "rma.payments.failures",
        "{attempt}",
        "Payment attempts that did not complete, by the stage that refused them.");

    /// <summary>
    /// Counts one triage result by the class the workflow acts on. <paramref name="reviewThreshold"/>
    /// is the same value <c>RmaWorkflow</c> reads, so the counter and the queue cannot disagree
    /// about what "needs a person" means.
    /// </summary>
    public static void RecordTriage(TriageResult result, double reviewThreshold)
    {
        ArgumentNullException.ThrowIfNull(result);

        var outcome = Classify(result, reviewThreshold);

        // Both labels on every series, the reason empty for the outcomes that are not a failure:
        // Prometheus refuses a metric whose series carry different label names, so one failure
        // would otherwise turn the next scrape of this counter into an error.
        var tags = new TagList
        {
            { "outcome", outcome },
            { "reason", outcome == Failed && !string.IsNullOrWhiteSpace(result.FailureReason)
                ? result.FailureReason!
                : string.Empty },
        };

        TriageOutcomes.Add(1, tags);
    }

    /// <summary>
    /// The class a triage result falls in, by the three questions <c>RmaWorkflow</c> asks: was it
    /// refused, did the fallback answer, did the customer say it is fixed, and is the confidence
    /// below the threshold that sends a case to a person.
    /// </summary>
    public static string Classify(TriageResult result, double reviewThreshold)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.RefusedByScopeGuard)
        {
            return Refused;
        }

        if (result.UsedFallback)
        {
            return Failed;
        }

        if (result.Verdict.Resolved)
        {
            return Resolved;
        }

        return result.Verdict.Confidence < reviewThreshold ? Review : Guided;
    }

    /// <summary>Counts one retrieval the vector store could not answer, by the reason it could not.</summary>
    public static void RecordRetrievalFallback(string reason) =>
        RetrievalFallbacks.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Counts one payment attempt that did not complete, by the stage that refused it.</summary>
    public static void RecordPaymentFailure(string stage) =>
        PaymentFailures.Add(1, new KeyValuePair<string, object?>("stage", stage));

    /// <summary>Every class a triage result can be counted in.</summary>
    public static readonly string[] Outcomes = [Refused, Failed, Review, Guided, Resolved];

    /// <summary>Every stage that can refuse a payment.</summary>
    public static readonly string[] PaymentStages = ["authorize", "declined", "capture", "void", "lookup", "webhook"];

    /// <summary>Every reason the vector store can leave retrieval to the lexical index.</summary>
    public static readonly string[] RetrievalFallbackReasons = ["embedding", "model-mismatch", "store"];

    /// <summary>
    /// Emits one zero for every series this meter has, so the first scrape of a new host reports
    /// the counters as 0 rather than leaving them out: a missing series and a series at zero are
    /// different answers to "is anything being counted", and only one of them is the truth.
    /// Called by <see cref="MetricsSnapshot"/> after its listener starts.
    /// </summary>
    public static void Seed()
    {
        foreach (var outcome in Outcomes)
        {
            TriageOutcomes.Add(0, new TagList { { "outcome", outcome }, { "reason", string.Empty } });
        }

        foreach (var reason in RetrievalFallbackReasons)
        {
            RetrievalFallbacks.Add(0, new KeyValuePair<string, object?>("reason", reason));
        }

        foreach (var stage in PaymentStages)
        {
            PaymentFailures.Add(0, new KeyValuePair<string, object?>("stage", stage));
        }
    }
}
