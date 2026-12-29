using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Tests;

internal sealed class TinyHttpMcpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _acceptLoop;
    private readonly object _syncRoot = new();
    private readonly List<IReadOnlyDictionary<string, string>> _requests = [];
    private readonly List<string> _requestLines = [];
    private readonly List<string> _errors = [];
    private readonly string? _requiredHeaderName;
    private readonly string? _requiredHeaderValue;

    private TinyHttpMcpServer(string? requiredHeaderName, string? requiredHeaderValue)
    {
        _requiredHeaderName = requiredHeaderName;
        _requiredHeaderValue = requiredHeaderValue;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Endpoint = $"http://127.0.0.1:{port}/mcp";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string Endpoint { get; }

    public static TinyHttpMcpServer Start(string? requiredHeaderName = null, string? requiredHeaderValue = null)
        => new(requiredHeaderName, requiredHeaderValue);

    public bool SawHeader(string name, string value)
    {
        lock (_syncRoot)
        {
            return _requests.Any(headers => headers.TryGetValue(name, out var actual) && string.Equals(actual, value, StringComparison.Ordinal));
        }
    }

    public bool SawRequestLine(string expectedSubstring)
    {
        lock (_syncRoot)
        {
            return _requestLines.Any(line => line.Contains(expectedSubstring, StringComparison.Ordinal));
        }
    }

    public string ErrorSummary
    {
        get
        {
            lock (_syncRoot)
            {
                return string.Join(Environment.NewLine, _errors);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        _shutdown.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
            await HandleClientAsync(client, _shutdown.Token).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var acceptedClient = client;
            using var stream = acceptedClient.GetStream();
            var requestLine = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(requestLine))
            {
                return;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var line = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
                if (line.Length == 0)
                {
                    break;
                }

                var separator = line.IndexOf(':', StringComparison.Ordinal);
                if (separator > 0)
                {
                    headers[line[..separator]] = line[(separator + 1)..].Trim();
                }
            }

            lock (_syncRoot)
            {
                _requestLines.Add(requestLine);
                _requests.Add(new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(_requiredHeaderName) &&
                (!headers.TryGetValue(_requiredHeaderName, out var actualHeader) || !string.Equals(actualHeader, _requiredHeaderValue, StringComparison.Ordinal)))
            {
                await WriteResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}", cancellationToken).ConfigureAwait(false);
                return;
            }

            var requestParts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestParts.Length < 2 || !requestParts[1].StartsWith("/mcp", StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "{}", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(requestParts[0], "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 200, "OK", "{}", cancellationToken).ConfigureAwait(false);
                return;
            }

            var body = headers.TryGetValue("Transfer-Encoding", out var transferEncoding) && transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase)
                ? await ReadChunkedBodyAsync(stream, cancellationToken).ConfigureAwait(false)
                : await ReadContentLengthBodyAsync(stream, headers, cancellationToken).ConfigureAwait(false);
            var response = CreateJsonRpcResponse(body, out var isNotification);
            if (isNotification)
            {
                await WriteResponseAsync(stream, 202, "Accepted", string.Empty, cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 200, "OK", response, cancellationToken, includeSessionId: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
        {
            lock (_syncRoot)
            {
                _errors.Add(ex.ToString());
            }
        }
    }

    internal static string CreateJsonRpcResponse(string body, out bool isNotification)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        isNotification = !root.TryGetProperty("id", out var id);
        if (isNotification)
        {
            return string.Empty;
        }

        var method = root.GetProperty("method").GetString();
        return method switch
        {
            "initialize" => "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"result\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{\"tools\":{\"listChanged\":false}},\"serverInfo\":{\"name\":\"codealta-http-mcp\",\"version\":\"1.0.0\"}}}",
            "tools/list" => "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"result\":{\"tools\":[{\"name\":\"echo\",\"title\":\"Echo\",\"description\":\"Echo input text over HTTP.\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}}]}}",
            "tools/call" => CreateToolCallResponse(id, root),
            _ => "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"error\":{\"code\":-32601,\"message\":\"Unknown method\"}}",
        };
    }

    private static string CreateToolCallResponse(JsonElement id, JsonElement root)
    {
        var text = root.GetProperty("params").GetProperty("arguments").GetProperty("text").GetString() ?? string.Empty;
        var payload = JsonSerializer.Serialize("http:" + text);
        return "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + payload + "}],\"structuredContent\":{\"echoed\":" + JsonSerializer.Serialize(text) + "}}}";
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer[0] == (byte)'\n')
            {
                break;
            }

            if (buffer[0] != (byte)'\r')
            {
                bytes.Add(buffer[0]);
            }
        }

        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static async Task<string> ReadContentLengthBodyAsync(NetworkStream stream, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        headers.TryGetValue("Content-Length", out var lengthText);
        _ = int.TryParse(lengthText, CultureInfo.InvariantCulture, out var contentLength);
        return await ReadBodyAsync(stream, contentLength, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        while (true)
        {
            var sizeLine = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
            var extensionIndex = sizeLine.IndexOf(';', StringComparison.Ordinal);
            var sizeText = extensionIndex < 0 ? sizeLine : sizeLine[..extensionIndex];
            var size = int.Parse(sizeText, System.Globalization.NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (size == 0)
            {
                _ = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
                break;
            }

            var chunk = new byte[size];
            var offset = 0;
            while (offset < size)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(offset, size - offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, offset), cancellationToken).ConfigureAwait(false);
            _ = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<string> ReadBodyAsync(NetworkStream stream, int contentLength, CancellationToken cancellationToken)
    {
        var buffer = new byte[contentLength];
        var offset = 0;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, offset);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string reasonPhrase, string body, CancellationToken cancellationToken, bool includeSessionId = false)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reasonPhrase).Append("\r\n");
        builder.Append("Content-Type: application/json\r\n");
        builder.Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        builder.Append("Connection: close\r\n");
        if (includeSessionId)
        {
            builder.Append("mcp-session-id: codealta-test-session\r\n");
        }

        builder.Append("\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        }
    }
}
