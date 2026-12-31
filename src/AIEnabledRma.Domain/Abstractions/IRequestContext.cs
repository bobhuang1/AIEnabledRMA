namespace AIEnabledRma.Domain.Abstractions;

/// <summary>
/// The request id for the work being done on behalf of one caller.
/// </summary>
/// <remarks>
/// Null when there is no HTTP request, or when the code runs outside a host that assigns ids
/// (the MCP stdio transport, for example). Triage falls back to its own correlation value in
/// that case, so a direct caller still gets a useful label in its logs.
/// </remarks>
public interface IRequestContext
{
    string? RequestId { get; }
}
