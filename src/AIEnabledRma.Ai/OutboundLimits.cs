namespace AIEnabledRma.Ai;

/// <summary>
/// The most a provider may send back in one response (plan S10). <see cref="HttpClient"/>
/// buffers a response before it is read, and its default ceiling is 2 GB, so without these a
/// broken or hostile endpoint decides how much memory this process spends.
/// </summary>
public static class OutboundLimits
{
    /// <summary>A triage verdict is a few kilobytes of JSON.</summary>
    public const long ChatResponseBytes = 1024 * 1024;

    /// <summary>A batch of 32 vectors of 1024 floats as JSON text is under 1 MB; generous headroom.</summary>
    public const long EmbeddingResponseBytes = 32L * 1024 * 1024;

    /// <summary>A PaymentIntent is a few kilobytes.</summary>
    public const long PaymentResponseBytes = 1024 * 1024;
}
