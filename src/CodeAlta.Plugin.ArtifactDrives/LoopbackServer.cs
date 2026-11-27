using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>A request the browser of the user made to the loopback of this computer.</summary>
/// <param name="Method">The method, in upper case.</param>
/// <param name="Path">The path, without its query.</param>
/// <param name="Query">The values of the query, each name once.</param>
/// <param name="Body">The body, as text; empty for none.</param>
internal sealed record LoopbackRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, string Body);

/// <summary>What is answered to a request on the loopback.</summary>
/// <param name="Status">The status.</param>
/// <param name="ContentType">The type of the body.</param>
/// <param name="Body">The body.</param>
internal sealed record LoopbackResponse(int Status, string ContentType, string Body)
{
    /// <summary>Makes a page.</summary>
    public static LoopbackResponse Page(string html, int status = 200) => new(status, "text/html; charset=utf-8", html);

    /// <summary>Makes the answer to what is not asked for here.</summary>
    public static LoopbackResponse NotFound { get; } = new(404, "text/plain; charset=utf-8", "Not found.");
}

/// <summary>
/// A server on the loopback of this computer, for as long as a sign-in or a choice in a drive lasts: the browser of the
/// user comes back to it with the answer of the identity provider, or loads from it the page in which the user chooses
/// a file. It listens on 127.0.0.1 alone, on a port the system gives, answers a request made to that address and to no
/// other name (a page of the web that names this computer by a name of its own reaches nothing), and reads a request no
/// larger than such an answer is.
/// </summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    // The most bytes of a request: its line, its headers and its body.
    private const int MaximumRequestBytes = 64 * 1024;

    // More connections at once than a browser opens for one page are not answered.
    private const int MaximumClients = 16;

    // How long a connection has to send its request and take its answer.
    private static readonly TimeSpan ClientTime = TimeSpan.FromSeconds(15);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _answering = [];
    private readonly Func<LoopbackRequest, LoopbackResponse> _handle;
    private readonly string _host;
    private readonly Task _serving;

    /// <summary>Starts the server.</summary>
    /// <param name="handle">What answers a request. It is called for one request at a time.</param>
    public LoopbackServer(Func<LoopbackRequest, LoopbackResponse> handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        _handle = handle;
        _listener.Start();
        _host = $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        Address = new Uri($"http://{_host}/");
        _serving = ServeAsync();
    }

    /// <summary>Gets the address of the server, which ends with <c>/</c>.</summary>
    public Uri Address { get; }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_answering.Count >= MaximumClients)
                    {
                        client.Dispose();
                        continue;
                    }

                    // The answer starts under the gate, so that it is among the answers before it can end.
                    var answer = Task.Run(() => AnswerAsync(client), CancellationToken.None);
                    _answering.Add(answer);
                    _ = answer.ContinueWith(Answered, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The server ended.
        }
    }

    private void Answered(Task answer)
    {
        lock (_gate) _answering.Remove(answer);
    }

    private async Task AnswerAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var time = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                time.CancelAfter(ClientTime);
                var stream = client.GetStream();
                var response = await ReadAsync(stream, time.Token).ConfigureAwait(false) is { } request ? Handle(request) : new(400, "text/plain; charset=utf-8", "Bad request.");
                var body = Encoding.UTF8.GetBytes(response.Body);
                // Nothing of an answer is kept by the browser, shown in a frame of another page, or read as another type.
                var head = $"HTTP/1.1 {response.Status} {(response.Status == 200 ? "OK" : "Error")}\r\nContent-Type: {response.ContentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n"
                    + "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), time.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, time.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A browser that went away, or that took too long, asks for nothing more.
        }
    }

    private LoopbackResponse Handle(LoopbackRequest request)
    {
        // One request at a time: what answers keeps the state of one sign-in.
        lock (_handle) return _handle(request);
    }

    // Reads one request; null for what is none, is too large, or is not made to this address.
    private async Task<LoopbackRequest?> ReadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaximumRequestBytes];
        var read = 0;
        int headEnd;
        while ((headEnd = buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (read == buffer.Length) return null;
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (count == 0) return null;
            read += count;
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, headEnd).Split("\r\n");
        var line = lines[0].Split(' ');
        if (line.Length != 3 || !line[1].StartsWith('/')) return null;
        var length = 0;
        var host = string.Empty;
        foreach (var header in lines.Skip(1))
        {
            var colon = header.IndexOf(':');
            if (colon <= 0) continue;
            var name = header[..colon].Trim();
            var value = header[(colon + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) host = value;
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !int.TryParse(value, out length)) return null;
        }

        // A request that names this computer by another name was sent by a page that should not reach it.
        if (!string.Equals(host, _host, StringComparison.OrdinalIgnoreCase)) return null;
        var bodyStart = headEnd + 4;
        if (length < 0 || bodyStart + length > buffer.Length) return null;
        while (read < bodyStart + length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, bodyStart + length - read), cancellationToken).ConfigureAwait(false);
            if (count == 0) return null;
            read += count;
        }

        var target = line[1];
        var mark = target.IndexOf('?');
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mark >= 0)
        {
            foreach (var pair in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var name = Decode(equals < 0 ? pair : pair[..equals]);
                if (name is not null && Decode(equals < 0 ? string.Empty : pair[(equals + 1)..]) is { } value) query.TryAdd(name, value);
            }
        }

        return new(line[0].ToUpperInvariant(), mark < 0 ? target : target[..mark], query, Encoding.UTF8.GetString(buffer, bodyStart, length));
    }

    private static string? Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _serving.ConfigureAwait(false);
        Task[] answering;
        lock (_gate) answering = [.. _answering];
        // An answer ends with the server: it is waited for, so that nothing of it runs after.
        await Task.WhenAll(answering).ConfigureAwait(false);
        _stop.Dispose();
    }
}
