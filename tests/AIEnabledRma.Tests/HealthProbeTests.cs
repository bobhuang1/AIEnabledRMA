using System.Net;
using System.Net.Sockets;
using System.Text;
using AIEnabledRma.Rag;

namespace AIEnabledRma.Tests;

/// <summary>
/// The RAG container's readiness probe, which the compose healthcheck runs as its own process.
/// </summary>
/// <remarks>
/// The host asks itself over loopback, with the runtime it already carries, because its image has no
/// shell for the probe the other two services use. That leaves the exit code as the whole contract
/// Docker reads: 0 for a 200, 1 for anything else - a status that is not 200, a refused connection, or
/// an answer slower than the probe's own timeout. A probe that returned 0 on a 503 would mark a corpus
/// that cannot answer as ready, which is the state the probe exists to find.
///
/// The fixture is a bare <see cref="TcpListener"/> rather than a second web host: the subject is the
/// probe's reading of a status line, and a host would put its own routing in the way of that.
/// </remarks>
public sealed class HealthProbeTests
{
    [Fact]
    public async Task A_200_is_ready()
    {
        using var listener = Answering.Respond(200);

        Assert.Equal(0, await HealthProbe.RunAsync(listener.Url));
    }

    [Fact]
    public async Task A_status_that_is_not_200_is_not_ready()
    {
        using var listener = Answering.Respond(503);

        Assert.Equal(1, await HealthProbe.RunAsync(listener.Url));
    }

    [Fact]
    public async Task A_refused_connection_is_not_ready()
    {
        Assert.Equal(1, await HealthProbe.RunAsync($"http://127.0.0.1:{ClosedPort()}/health"));
    }

    /// <summary>A port nothing is listening on: bound once to learn a free number, then released.</summary>
    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        return port;
    }

    /// <summary>
    /// A loopback listener that answers one HTTP request with a fixed status and closes the
    /// connection, which is all the probe reads.
    /// </summary>
    private sealed class Answering : IDisposable
    {
        private readonly TcpListener _listener;

        private Answering(TcpListener listener, string url)
        {
            _listener = listener;
            Url = url;
        }

        public string Url { get; }

        public static Answering Respond(int status)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            _ = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();

                    // The request is read only so the response is not written into a socket whose
                    // peer is still sending; its content plays no part in the answer. The count is
                    // kept rather than discarded: an inexact read here is the fixture's design, and
                    // CA2022 - an error under the gate's -warnaserror - is about ignoring it.
                    var request = new byte[2048];
                    var received = await stream.ReadAsync(request);

                    // A client that sent nothing is answered by closing: there is no request to
                    // reply to, and writing into a connection it has already given up on is noise.
                    if (received == 0)
                    {
                        return;
                    }

                    var body = "{\"status\":\"ok\"}";
                    var response =
                        $"HTTP/1.1 {status} Synthetic\r\n" +
                        "Content-Type: application/json\r\n" +
                        $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                        "Connection: close\r\n\r\n" +
                        body;

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
                }
                catch (Exception)
                {
                    // The listener is the fixture, not the subject: a probe that refused the status
                    // may close before reading the whole answer, and that is the test passing.
                }
            });

            return new Answering(listener, $"http://127.0.0.1:{port}/health");
        }

        public void Dispose() => _listener.Stop();
    }
}
