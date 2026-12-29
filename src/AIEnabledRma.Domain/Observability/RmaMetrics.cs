using System.Diagnostics;
using System.Diagnostics.Metrics;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Domain.Observability;

/// <summary>
/// The questions an operator asks about this deployment, as counters and a histogram: what triage
/// decided, whether retrieval answered from the vector store or fell back to the lexical index, which
/// payments did not complete, what the model call cost and how long it took. Each is recorded where the decision is made rather than parsed from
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

    /// <summary>The shared rate-limit counter could not reach the database and counted locally.</summary>
    public static readonly Counter<long> RateLimitFallbacks = Meter.CreateCounter<long>(
        "rma.rate_limit.fallbacks",
        "{request}",
        "Requests counted in-process because the shared rate-limit store could not answer.");

    /// <summary>Customer notifications that could not be sent, by where they failed.</summary>
    public static readonly Counter<long> NotificationFailures = Meter.CreateCounter<long>(
        "rma.notifications.failures",
        "{message}",
        "Customer notifications that could not be sent, by the stage that failed.");

    /// <summary>The number of open items waiting for an operator, set by the hosted probe.</summary>
    public static readonly Gauge<long> ReviewQueueOpen = Meter.CreateGauge<long>(
        "rma.review.queue.open",
        "{item}",
        "Open human-review items waiting for an operator.");

    /// <summary>The number of knowledge articles past their next review date, set by the hosted probe.</summary>
    public static readonly Gauge<long> KnowledgeReviewOverdue = Meter.CreateGauge<long>(
        "rma.knowledge.review.overdue",
        "{article}",
        "Knowledge articles whose next review date has passed.");

    /// <summary>Customer messages that reached the attempt limit and will not be retried, set by the hosted probe.</summary>
    public static readonly Gauge<long> NotificationOutboxFailed = Meter.CreateGauge<long>(
        "rma.notifications.outbox.failed",
        "{message}",
        "Customer messages that reached the attempt limit and will not be retried.");

    /// <summary>The age of the oldest customer message still waiting to send, set by the hosted probe.</summary>
    public static readonly Gauge<long> NotificationOutboxOldestPending = Meter.CreateGauge<long>(
        "rma.notifications.outbox.oldest_pending_seconds",
        "s",
        "Age in seconds of the oldest customer message still waiting to send; zero when none.");

    /// <summary>The model call succeeded; the duration histogram's label.</summary>
    public const string ChatOk = "ok";

    /// <summary>The model call threw; the duration histogram's label.</summary>
    public const string ChatFailed = "failed";

    /// <summary>The daily call cap refused the model call; no provider call was made.</summary>
    public const string RefusalDailyCap = "daily-cap";

    /// <summary>The provider failed repeatedly and the breaker paused calls for its cooldown.</summary>
    public const string RefusalCircuitOpen = "circuit-open";

    /// <summary>Every reason the provider guard can refuse a model call.</summary>
    public static readonly string[] ChatRefusalReasons = [RefusalDailyCap, RefusalCircuitOpen];

    /// <summary>Every result a model call can end with.</summary>
    public static readonly string[] ChatResults = [ChatOk, ChatFailed];

    /// <summary>
    /// Model calls the guard refused before reaching the provider, by reason. A refusal still ends
    /// in the fail-closed fallback, so the alert on this counter is what tells an operator that the
    /// provider is not being asked rather than answering badly.
    /// </summary>
    public static readonly Counter<long> ChatRefusals = Meter.CreateCounter<long>(
        "rma.chat.refusals",
        "{call}",
        "Model calls refused before reaching the provider, by reason.");

    /// <summary>The two halves of a provider's reported usage.</summary>
    public static readonly string[] ChatDirections = ["prompt", "completion"];

    /// <summary>The answer to "what does a triage cost, and how long did the provider take".</summary>
    /// <remarks>
    /// A counter for tokens and a histogram for the wait, both labelled by the provider the host is
    /// configured with: one value per deployment, so the label is nothing like a customer's word. The
    /// bucket boundaries are stated rather than left to the default, which stops at ten seconds: a
    /// provider that takes twenty-five seconds lands in the top default bucket, and a 95th-percentile
    /// rule over that reports the boundary rather than the wait. The boundaries here reach past the
    /// default thirty-second timeout, so the rule can see a call that is about to time out.
    /// </remarks>
    public static readonly Counter<long> ChatTokens = Meter.CreateCounter<long>(
        "rma.chat.tokens",
        "{token}",
        "Tokens the provider reported, by direction and provider.");

    /// <summary>
    /// The bucket boundaries for the model-wait histogram. Kept here so the scraper renders the same
    /// boundaries the instrument records, including the buckets past the thirty-second timeout.
    /// </summary>
    public static readonly double[] ChatDurationBucketBoundaries = [0.5, 1, 2, 5, 10, 15, 20, 30, 45, 60];

    public static readonly Histogram<double> ChatDuration = Meter.CreateHistogram<double>(
        "rma.chat.duration",
        "s",
        "Time the model call took, by provider and result.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = ChatDurationBucketBoundaries,
        });

    /// <summary>The boundaries a histogram instrument was declared with, so a scraper can render it.</summary>
    public static IReadOnlyList<double> BucketBoundariesFor(string instrumentName) =>
        string.Equals(instrumentName, ChatDuration.Name, StringComparison.Ordinal)
            ? ChatDurationBucketBoundaries
            : [];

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

    /// <summary>Sets the open human-review queue depth read by the backlog alert.</summary>
    public static void RecordReviewQueueOpen(int count) =>
        ReviewQueueOpen.Record(Math.Max(0, count));

    /// <summary>Sets the overdue knowledge-review article count read by the review alert.</summary>
    public static void RecordKnowledgeReviewOverdue(int count) =>
        KnowledgeReviewOverdue.Record(Math.Max(0, count));

    /// <summary>Sets the failed outbox message count read by the outbox alert.</summary>
    public static void RecordNotificationOutboxFailed(long count) =>
        NotificationOutboxFailed.Record(Math.Max(0, count));

    /// <summary>Sets the oldest pending outbox message's age in whole seconds read by the stuck-outbox alert.</summary>
    public static void RecordNotificationOutboxOldestPending(TimeSpan age) =>
        NotificationOutboxOldestPending.Record((long)Math.Max(0, age.TotalSeconds));

    /// <summary>Counts one request that fell back to the in-process rate-limit counter.</summary>
    public static void RecordRateLimitFallback() => RateLimitFallbacks.Add(1);

    /// <summary>Counts one model call the guard refused before it reached the provider.</summary>
    public static void RecordChatRefusal(string reason) =>
        ChatRefusals.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Counts one customer notification that failed, by the stage that failed.</summary>
    public static void RecordNotificationFailure(string stage) =>
        NotificationFailures.Add(1, new KeyValuePair<string, object?>("stage", stage));

    /// <summary>Records one model call: how long it took, and what the provider said it used.</summary>
    /// <remarks>
    /// <paramref name="completion"/> is null when the call threw, which is the case the wait is most
    /// worth having: a provider that is refusing slowly shows here before the failing counter fills.
    /// A refused or failed call reports no usage, so nothing is counted for it rather than a zero,
    /// which would read as a request that cost nothing.
    /// </remarks>
    public static void RecordChat(string provider, TimeSpan elapsed, ChatCompletion? completion)
    {
        ChatDuration.Record(elapsed.TotalSeconds, new TagList
        {
            { "provider", provider },
            { "result", completion is null ? ChatFailed : ChatOk },
        });

        if (completion is null)
        {
            return;
        }

        ChatTokens.Add(completion.PromptTokens, new TagList { { "direction", "prompt" }, { "provider", provider } });
        ChatTokens.Add(completion.CompletionTokens, new TagList { { "direction", "completion" }, { "provider", provider } });
    }

    /// <summary>Every class a triage result can be counted in.</summary>
    public static readonly string[] Outcomes = [Refused, Failed, Review, Guided, Resolved];

    /// <summary>Every stage that can refuse a payment.</summary>
    public static readonly string[] PaymentStages = ["authorize", "declined", "capture", "void", "lookup", "webhook"];

    /// <summary>Every reason the vector store can leave retrieval to the lexical index.</summary>
    public static readonly string[] RetrievalFallbackReasons = ["embedding", "model-mismatch", "store"];

    /// <summary>Every stage that can fail a customer notification.</summary>
    public static readonly string[] NotificationStages = ["outbox", "smtp"];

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

        RateLimitFallbacks.Add(0);

        foreach (var reason in ChatRefusalReasons)
        {
            ChatRefusals.Add(0, new KeyValuePair<string, object?>("reason", reason));
        }

        foreach (var stage in NotificationStages)
        {
            NotificationFailures.Add(0, new KeyValuePair<string, object?>("stage", stage));
        }
    }
}
