using AIEnabledRma.Domain.Abstractions;
using Microsoft.AspNetCore.Http;

namespace AIEnabledRma.Mcp;

/// <summary>
/// The request id the MCP HTTP host stored for this call. Null on stdio, where no HTTP request
/// exists and the tool audit row records no request id.
/// </summary>
public sealed class HttpContextRequestContext(IHttpContextAccessor accessor) : IRequestContext
{
    public string? RequestId =>
        accessor.HttpContext?.Items[AIEnabledRma.Domain.Abstractions.RequestId.ItemKey] as string;
}
