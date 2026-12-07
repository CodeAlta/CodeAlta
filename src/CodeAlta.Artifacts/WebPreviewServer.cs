using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace CodeAlta.Artifacts;

/// <summary>A request of a browser of this computer to a web app shown from elsewhere.</summary>
/// <param name="Method">The method.</param>
/// <param name="Target">The path and the query, from <c>/</c>, still encoded as the browser sent them.</param>
/// <param name="Headers">The headers to give the app: those of the browser, without those of its connection.</param>
/// <param name="Body">The body, read to its end; null for none.</param>
public sealed record WebPreviewRequest(string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, Stream? Body);

/// <summary>What a web app answered: disposing it before its body is read to the end stops the request.</summary>
/// <param name="Status">The status.</param>
/// <param name="Headers">The headers, without those of a connection.</param>
/// <param name="Body">The body, which streams as the app writes it.</param>
public sealed record WebPreviewAnswer(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, Stream Body) : IDisposable
{
    /// <summary>Makes an answer of this computer itself: a status and a line of text that says why.</summary>
    /// <param name="status">The status.</param>
    /// <param name="text">The text.</param>
    /// <returns>The answer.</returns>
    public static WebPreviewAnswer Of(int status, string text)
        => new(status, [new("Content-Type", "text/plain; charset=utf-8"), new("Cache-Control", "no-store")], new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));

    /// <inheritdoc />
    public void Dispose() => Body.Dispose();
}

/// <summary>Asks a web app shown from elsewhere what a browser of this computer asks it.</summary>
/// <param name="request">The request.</param>
/// <param name="cancellationToken">Stops the request.</param>
/// <returns>The answer of the app, or one that says why there is none.</returns>
public delegate Task<WebPreviewAnswer> WebPreviewSource(WebPreviewRequest request, CancellationToken cancellationToken);

/// <summary>
/// Shows web apps that run elsewhere to the browsers of this computer: each one on a port of the loopback of its own,
/// where every request of the browser is given to what asks the app (<see cref="WebPreviewSource"/>). A port of another
/// machine forwarded to this computer, for that app alone.
/// </summary>
/// <remarks>
/// <para>
/// The port is the one of the app when it is free here, so that the address, the origin and the links of the app are
/// the same as where it runs; else a free one, and the origin is rewritten in the headers that name it (<c>Origin</c>
/// and <c>Referer</c> of a request, <c>Location</c> and <c>Access-Control-Allow-Origin</c> of an answer).
/// </para>
/// <para>
/// A page of a site of the internet is refused (<c>Sec-Fetch-Site: cross-site</c>, or an <c>Origin</c> that is not of
/// the loopback): only this computer asks the app. A WebSocket is refused too: nothing forwards one yet. The servers are
/// bounded (<see cref="Maximum"/>): the one opened longest ago stops for a new one.
/// </para>
/// <para>
/// A body streams to the browser as it comes. The headers of an answer go with the first part of its body, which is when
/// the listener of .NET writes them: an answer that starts with nothing (a stream of events before its first event) is
/// seen to start then.
/// </para>
/// </remarks>
public sealed class WebPreviewServer : IAsyncDisposable
{
    /// <summary>The most web apps shown at once.</summary>
    public const int Maximum = 8;

    // The headers of one connection, which each side writes itself.
    private static readonly FrozenSet<string> NotForwarded = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host", "Expect",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    // Oldest first.
    private readonly List<Shown> _shown = [];
    private bool _disposed;

    /// <summary>Shows a web app, or the one already shown under the same key again.</summary>
    /// <param name="key">What tells the app from the others: its machine and its preview.</param>
    /// <param name="origin">The origin of the app where it runs, such as <c>http://localhost:5173</c>.</param>
    /// <param name="entry">The path and the query the app starts at, from <c>/</c>.</param>
    /// <param name="source">What asks the app.</param>
    /// <returns>The address a browser of this computer opens the app at.</returns>
    /// <exception cref="ArgumentException">A value is empty, the origin is not one of the loopback, or the entry is no path.</exception>
    /// <exception cref="HttpListenerException">No port could be listened on.</exception>
    /// <exception cref="ObjectDisposedException">The server was disposed.</exception>
    public Uri Show(string key, Uri origin, string entry, WebPreviewSource source)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(source);
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") || !origin.IsLoopback || origin.Port is <= 0 or > 65535)
            throw new ArgumentException("The origin of a web app is an address of the loopback.", nameof(origin));
        if (entry is not { Length: > 0 } || entry[0] != '/' || entry.AsSpan().ContainsAnyInRange('\0', ' ')) throw new ArgumentException("The entry of a web app is a path.", nameof(entry));
        Shown? stopped = null;
        Shown shown;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var known = _shown.FindIndex(item => item.Key == key);
            if (known >= 0)
            {
                shown = _shown[known];
                shown.Source = source;
            }
            else
            {
                if (_shown.Count >= Maximum)
                {
                    stopped = _shown[0];
                    _shown.RemoveAt(0);
                }

                var remote = origin.GetLeftPart(UriPartial.Authority);
                shown = Listen(key, remote, origin.Host is "127.0.0.1" ? "127.0.0.1" : "localhost", origin.Port, source);
                _shown.Add(shown);
            }
        }

        stopped?.Stop();
        return new Uri(shown.Origin + entry);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Shown[] shown;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            shown = [.. _shown];
            _shown.Clear();
        }

        foreach (var item in shown) item.Stop();
        foreach (var item in shown) await item.Loop.ConfigureAwait(false);
    }

    // Listens for one app: on its own port when it is free here, else on a free one.
    private Shown Listen(string key, string remote, string host, int port, WebPreviewSource source)
    {
        for (var attempt = 0; ; attempt++)
        {
            var chosen = attempt == 0 ? port : FreePort();
            var listener = new HttpListener();
            // Both names of the loopback, so that the address a browser has is the one it asks at.
            listener.Prefixes.Add($"http://localhost:{chosen.ToString(CultureInfo.InvariantCulture)}/");
            listener.Prefixes.Add($"http://127.0.0.1:{chosen.ToString(CultureInfo.InvariantCulture)}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException)
            {
                listener.Close();
                if (attempt < 5) continue;
                throw;
            }

            var shown = new Shown(key, remote, $"http://{host}:{chosen.ToString(CultureInfo.InvariantCulture)}", listener, source);
            shown.Loop = Task.Run(() => ServeAsync(shown));
            return shown;
        }
    }

    private static int FreePort()
    {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        return ((IPEndPoint)free.LocalEndpoint).Port;
    }

    private static async Task ServeAsync(Shown shown)
    {
        while (shown.Listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await shown.Listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (shown.Listener.IsListening)
            {
                continue;
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => AnswerAsync(shown, context));
        }
    }

    private static async Task AnswerAsync(Shown shown, HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            using var answer = await AskAsync(shown, request).ConfigureAwait(false);
            response.StatusCode = answer.Status;
            long? length = null;
            foreach (var (name, given) in answer.Headers)
            {
                if (NotForwarded.Contains(name)) continue;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) length = parsed;
                    continue;
                }

                var value = given;
                if (name.Equals("Location", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Location", StringComparison.OrdinalIgnoreCase)) value = Replace(given, shown.Remote, shown.Origin);
                else if (name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase) && given == shown.Remote) value = shown.Origin;
                try
                {
                    response.Headers.Add(name, value);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                    // A header the listener writes itself, or one that is none: the answer goes without it.
                }
            }

            var bodiless = request.HttpMethod == "HEAD" || answer.Status is 204 or 304 || answer.Status < 200;
            if (length is { } known) response.ContentLength64 = known;
            else if (!bodiless) response.SendChunked = true;
            if (!bodiless)
            {
                // Each part goes to the browser as it comes: an answer that streams does here too.
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await answer.Body.ReadAsync(buffer, shown.Stopped).ConfigureAwait(false)) > 0)
                {
                    await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), shown.Stopped).ConfigureAwait(false);
                    await response.OutputStream.FlushAsync(shown.Stopped).ConfigureAwait(false);
                }
            }

            response.Close();
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException
                                              or ProtocolViolationException)
        {
            // The browser went away, the app ended its answer early, or this server stopped: what was sent stays as it is.
            try { response.Abort(); }
            catch (Exception abort) when (abort is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    // The answer of the app to a request of the browser, or the one of this computer that refuses it.
    private static async Task<WebPreviewAnswer> AskAsync(Shown shown, HttpListenerRequest request)
    {
        // Only this computer asks the app: a page of a site that reaches for the port is refused.
        if (string.Equals(request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase) || IsFromASite(request.Headers["Origin"]))
            return WebPreviewAnswer.Of(403, "A page of a site may not ask the web app of a preview.");
        if (request.IsWebSocketRequest) return WebPreviewAnswer.Of(501, "The preview of a web app does not forward WebSockets yet.");
        var headers = new List<KeyValuePair<string, string>>(request.Headers.Count);
        for (var index = 0; index < request.Headers.Count; index++)
        {
            if (request.Headers.GetKey(index) is not { Length: > 0 } name || request.Headers.Get(index) is not { } value || NotForwarded.Contains(name)
                || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The app is told the origin it has where it runs: its own checks of where a request comes from hold.
            headers.Add(new(name, name.Equals("Origin", StringComparison.OrdinalIgnoreCase) || name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ? Replace(value, shown.Origin, shown.Remote) : value));
        }

        return await shown.Source(new WebPreviewRequest(request.HttpMethod, request.RawUrl ?? "/", headers, request.HasEntityBody ? request.InputStream : null), shown.Stopped)
            .ConfigureAwait(false);
    }

    // Whether an Origin header names a site: anything but an origin of the loopback, or none (`null`, a file or a frame without one).
    internal static bool IsFromASite(string? origin)
        => origin is { Length: > 0 } asking && asking != "null" && !(Uri.TryCreate(asking, UriKind.Absolute, out var from) && from.IsLoopback);

    // Replaces an origin at the start of a value by another one, when it is that origin and not a longer one that starts like it.
    internal static string Replace(string value, string from, string to)
        => from != to && value.StartsWith(from, StringComparison.OrdinalIgnoreCase) && (value.Length == from.Length || value[from.Length] is '/' or '?' or '#') ? to + value[from.Length..] : value;

    // A web app shown: where it runs, where it is shown here, and what asks it.
    private sealed class Shown(string key, string remote, string origin, HttpListener listener, WebPreviewSource source)
    {
        private readonly CancellationTokenSource _stop = new();

        public string Key { get; } = key;

        public string Remote { get; } = remote;

        public string Origin { get; } = origin;

        public HttpListener Listener { get; } = listener;

        public WebPreviewSource Source { get; set; } = source;

        public Task Loop { get; set; } = Task.CompletedTask;

        public CancellationToken Stopped => _stop.Token;

        public void Stop()
        {
            try
            {
                _stop.Cancel();
                Listener.Stop();
                Listener.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped already.
            }
        }
    }
}
