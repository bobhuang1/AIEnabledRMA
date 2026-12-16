using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AIEnabledRma.Tests;

/// <summary>
/// A tiny loopback HTTP server for tests that need to stand in for an external service. It speaks
/// HTTP/1.1 with Connection: close, handles one request at a time, and records every request so a
/// test can assert what the code under test sent.
/// </summary>
internal sealed class TestHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<TestHttpRequest, TestHttpResponse> _handler;
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<TestHttpRequest> _requests = [];
    private readonly Task _loop;

    public TestHttpServer(Func<TestHttpRequest, TestHttpResponse> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _loop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUri { get; }

    public string Url => BaseUri.ToString().TrimEnd('/');

    public IReadOnlyList<TestHttpRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cancel.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(_cancel.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            using (client)
            {
                try
                {
                    await HandleAsync(client, _cancel.Token);
                }
                catch (IOException)
                {
                    // The client closed before reading the answer; nothing to report.
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return;
            }

            for (var i = 0; i < read; i++)
            {
                buffer.Add(chunk[i]);

                // Keep the bytes that follow the header terminator in the same read. They are the
                // start of the body, and stopping here would drop them and wait for bytes the
                // client already sent.
                if (headerEnd < 0
                    && buffer.Count >= 4
                    && buffer[^4] == (byte)'\r'
                    && buffer[^3] == (byte)'\n'
                    && buffer[^2] == (byte)'\r'
                    && buffer[^1] == (byte)'\n')
                {
                    headerEnd = buffer.Count;
                }
            }
        }

        var headerText = Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd - 4);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ');

        if (requestLine.Length < 2)
        {
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            contentLength = int.Parse(lengthText, System.Globalization.CultureInfo.InvariantCulture);
        }

        var bodyBytes = new List<byte>(buffer.GetRange(headerEnd, buffer.Count - headerEnd));

        while (bodyBytes.Count < contentLength)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                bodyBytes.Add(chunk[i]);
            }
        }

        var body = Encoding.UTF8.GetString(
            bodyBytes.GetRange(0, Math.Min(contentLength, bodyBytes.Count)).ToArray());

        var request = new TestHttpRequest(requestLine[0], requestLine[1], headers, body);

        lock (_requests)
        {
            _requests.Add(request);
        }

        TestHttpResponse response;

        try
        {
            response = _handler(request);
        }
        catch (Exception ex)
        {
            response = TestHttpResponse.Text(ex.ToString(), 500);
        }

        var responseBody = Encoding.UTF8.GetBytes(response.Body);
        var header = $"HTTP/1.1 {response.StatusCode} {Reason(response.StatusCode)}\r\n"
            + $"Content-Type: {response.ContentType}\r\n"
            + $"Content-Length: {responseBody.Length}\r\n"
            + "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
        await stream.WriteAsync(responseBody, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        500 => "Internal Server Error",
        _ => "OK",
    };

    public async ValueTask DisposeAsync()
    {
        _cancel.Cancel();
        _listener.Stop();

        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        _cancel.Dispose();
    }
}

internal sealed record TestHttpRequest(
    string Method,
    string Target,
    IReadOnlyDictionary<string, string> Headers,
    string Body)
{
    public string Path => Target.Split('?', 2)[0];

    public string Query => Target.Contains('?', StringComparison.Ordinal)
        ? Target[(Target.IndexOf('?', StringComparison.Ordinal) + 1)..]
        : string.Empty;

    public string? Header(string name) =>
        Headers.TryGetValue(name, out var value) ? value : null;
}

internal sealed record TestHttpResponse(int StatusCode, string Body, string ContentType = "application/json")
{
    public static TestHttpResponse Json(string body, int statusCode = 200) =>
        new(statusCode, body, "application/json");

    public static TestHttpResponse Text(string body, int statusCode = 200, string contentType = "text/plain") =>
        new(statusCode, body, contentType);
}
