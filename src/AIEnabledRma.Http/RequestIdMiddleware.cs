using AIEnabledRma.Domain.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AIEnabledRma.Http;

/// <summary>
/// Gives every HTTP request across Web, MCP and RAG one id and puts it on the response, in the
/// log scope and in <see cref="HttpContext.Items"/> for the controllers and services below.
/// </summary>
/// <remarks>
/// In Web it is registered before the security-header middleware so the error page, a static file
/// and a capability page all carry the header. In MCP it runs before every refusal path, and in
/// RAG it runs before the operational endpoints. The log scope is ambient, so every log line
/// written while the request runs (triage, retrieval, the model provider and the audit writes)
/// names the same id without each of them having to pass it along.
/// </remarks>
public sealed class RequestIdMiddleware(RequestDelegate next, ILogger<RequestIdMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var id = RequestId.Resolve(context.Request.Headers[RequestId.HeaderName]);

        context.TraceIdentifier = id;
        context.Items[RequestId.ItemKey] = id;

        // Set now for the common path, and again when the response starts so a later middleware
        // or the exception handler cannot leave the response without it.
        context.Response.Headers[RequestId.HeaderName] = id;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[RequestId.HeaderName] = id;
            return Task.CompletedTask;
        });

        using (logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = id }))
        {
            await next(context);
        }
    }
}
