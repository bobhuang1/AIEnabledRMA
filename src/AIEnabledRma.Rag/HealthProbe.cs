using System.Net;

namespace AIEnabledRma.Rag;

/// <summary>
/// The container's readiness probe: <c>dotnet AIEnabledRma.Rag.dll --health-check</c> exits 0 when
/// this host answers <c>GET /health</c> with a 200, and 1 when it does not.
/// </summary>
/// <remarks>
/// <para>
/// The production compose file probes its application services through bash's <c>/dev/tcp</c>. This
/// host runs on a chiseled runtime, which has no shell at all, so that probe never started: every
/// attempt failed with <c>exec: "bash": executable file not found</c> and the container reported
/// <c>unhealthy</c> for eleven hours while <c>/health</c> answered in half a millisecond. A probe
/// that cannot start is worse than no probe, because it reads as a dead service for as long as the
/// process lives.
/// </para>
/// <para>
/// The other way to fix it is to put a shell back — a static busybox is a megabyte and its
/// <c>wget</c> asks the same question. That gives back the thing the chiseled base was chosen to
/// remove, so the question is asked by the runtime already in the image instead. Nothing is added:
/// the cost is a process start per probe rather than a bash fork.
/// </para>
/// <para>
/// Runs at the top of <c>Program.cs</c>, before the builder exists, so a probe never opens the
/// database, never reads the corpus and never binds a port to report that the host is up.
/// </para>
/// </remarks>
public static class HealthProbe
{
    /// <summary>
    /// How long the probe waits for an answer. Under the healthcheck's own five-second timeout, so a
    /// hung host fails the probe before Docker kills it and the log says which of the two happened.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    /// <summary>The container's probe: this host, on the port it was told to listen on.</summary>
    public static Task<int> RunAsync() => RunAsync(UrlFromEnvironment());

    /// <summary>
    /// The same probe against an explicit URL. The compose file uses the parameterless form; the
    /// suite uses this one, so a test can point the probe at a listener that answers with a chosen
    /// status rather than change an environment variable other tests in the process share.
    /// </summary>
    public static async Task<int> RunAsync(string url)
    {
        using var client = new HttpClient { Timeout = Timeout };

        try
        {
            using var response = await client.GetAsync(url);
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // A refused connection and a host too slow to answer are one verdict for Docker: not
            // ready. The reason is written out because Docker keeps the output in the health log -
            // and "unhealthy with nothing said" is what made the original failure take a day to read.
            Console.Error.WriteLine($"health-check {url} failed: {exception.Message}");
            return 1;
        }
    }

    /// <summary>
    /// The URL the container's healthcheck asks. The port is read from the environment instead of
    /// repeating 8080 in the compose file; the variable is a semicolon-separated list in ASP.NET, and
    /// its first entry is the one a loopback probe can reach, since the others are additional
    /// addresses rather than additional ports.
    /// </summary>
    public static string UrlFromEnvironment()
    {
        var ports = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS");
        var port = ports?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        return $"http://127.0.0.1:{(string.IsNullOrEmpty(port) ? "8080" : port)}/health";
    }
}
