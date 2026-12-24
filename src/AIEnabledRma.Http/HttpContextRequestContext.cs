using AIEnabledRma.Domain.Abstractions;
using Microsoft.AspNetCore.Http;

namespace AIEnabledRma.Http;

/// <summary>
/// Reads the id the request middleware stored for this HTTP request. Null without an HTTP request,
/// such as the MCP stdio host, where the audit row records no request id.
/// </summary>
public sealed class HttpContextRequestContext(IHttpContextAccessor accessor) : IRequestContext
{
    public string? RequestId =>
        accessor.HttpContext?.Items[AIEnabledRma.Domain.Abstractions.RequestId.ItemKey] as string;
}
