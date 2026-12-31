using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Domain.Abstractions;

/// <summary>
/// The seam every AI vendor plugs into. The rest of the system depends on this interface and
/// never on a vendor SDK, so swapping providers is a DI registration, not a rewrite.
/// </summary>
public interface IChatModel
{
    /// <summary>Stable identifier for the active provider, e.g. "example-local" or "openai".</summary>
    string ProviderName { get; }

    /// <summary>
    /// Produces a raw completion. Implementations are expected to return text, not to parse it;
    /// schema validation happens in the triage pipeline so that a misbehaving or hostile
    /// provider cannot bypass validation by returning a pre-built object.
    /// </summary>
    Task<ChatCompletion> CompleteAsync(ChatRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Minimal chat request. Deliberately not modelled on any vendor's message type.
/// </summary>
public sealed record ChatRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    /// <summary>
    /// Instructs the provider to return JSON matching the triage schema. Providers that
    /// support native structured output map this to their equivalent; providers that do not
    /// are still safe because the pipeline validates and fails closed.
    /// </summary>
    public string? ResponseSchemaJson { get; init; }

    public decimal Temperature { get; init; } = 0.1m;

    public int MaxOutputTokens { get; init; } = 900;

    /// <summary>Correlation id, passed through to provider logs for support investigations.</summary>
    public string? CorrelationId { get; init; }
}

public sealed record ChatMessage
{
    public required string Role { get; init; }

    public required string Content { get; init; }
}

public sealed record ChatCompletion
{
    public required string Text { get; init; }

    public string? FinishReason { get; init; }

    public int PromptTokens { get; init; }

    public int CompletionTokens { get; init; }
}

/// <summary>
/// Retrieval over the knowledge base. Implemented by the RAG service client so the web and
/// MCP processes can consume the same corpus without re-implementing ranking.
/// </summary>
public interface IKnowledgeRetriever
{
    Task<KnowledgeRetrievalResult> RetrieveAsync(
        KnowledgeRetrievalQuery query,
        CancellationToken cancellationToken);
}

public sealed record KnowledgeRetrievalQuery
{
    public required string Query { get; init; }

    /// <summary>
    /// The words the customer wrote, when <see cref="Query"/> also carries product context.
    /// </summary>
    /// <remarks>
    /// The coverage floor asks how much of the question an article explains. A query that also holds a
    /// model name and a product name - words no article repeats - shrank that share for no reason, and
    /// a short statement about a fault the corpus documents was refused as unanswerable. Coverage is
    /// measured against this text when it is set, and against the whole query when it is not.
    /// </remarks>
    public string? Question { get; init; }

    public required IReadOnlySet<string> ScopeTokens { get; init; }

    public int TopK { get; init; } = 6;

    /// <summary>Problem categories to boost, derived from the device's product category.</summary>
    public IReadOnlyList<string> CategoryHints { get; init; } = [];

    /// <summary>The request id, so a retrieval log line joins the same trace as the triage.</summary>
    public string? CorrelationId { get; init; }
}

public sealed record KnowledgeRetrievalResult
{
    public IReadOnlyList<RetrievedArticle> Articles { get; init; } = [];

    /// <summary>True when the corpus itself has no articles matching any scope token.</summary>
    public bool CorpusOutOfScope { get; init; }

    /// <summary>
    /// True when the corpus has articles in the session's scope and none of them explains enough of
    /// the question. This is a gap in the corpus, not an out-of-scope question, and the two need
    /// different answers: one is a person and an article to write, the other is a refusal.
    /// </summary>
    public bool Abstained { get; init; }

    /// <summary>
    /// The largest share of the question's own words that any in-scope article contained, 0 to 1. It
    /// separates a question that shares nothing with the corpus from one that shares a few words and
    /// still falls below the floor.
    /// </summary>
    public double BestCoverage { get; init; }
}

/// <summary>
/// The single entry point for AI-assisted triage. One implementation, enforced by tests:
/// it is the only component permitted to call <see cref="IChatModel"/>.
/// </summary>
public interface ITriageService
{
    Task<TriageResult> TriageAsync(TriageRequest request, CancellationToken cancellationToken);
}

public sealed record TriageRequest
{
    public required IReadOnlyList<TriageDeviceContext> Devices { get; init; }

    public required IReadOnlyList<TriageTurn> Conversation { get; init; }

    public string? CustomerStatement { get; init; }

    /// <summary>
    /// The name of the customer on this return, when the caller knows it. Passed so the redactor
    /// can recognise it: a pattern cannot tell a person's name from any other pair of
    /// capitalised words.
    /// </summary>
    public IReadOnlyList<string> CustomerNames { get; init; } = [];

    public string? RegionCode { get; init; }

    public string? CorrelationId { get; init; }

    /// <summary>
    /// The id of the request that started this triage, when there is one. It reaches the logs,
    /// the model provider's correlation header and the refusal audit row.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// Names already known for this return (the matched customer). They are redacted from the
    /// customer's text before any model call, alongside the pattern-recognised personal data.
    /// </summary>
    public IReadOnlyList<string> KnownPersonalNames { get; init; } = [];
}
