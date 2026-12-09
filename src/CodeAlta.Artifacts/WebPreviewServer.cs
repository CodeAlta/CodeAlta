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
/// and <c>Referer</c> of a request, <c>Location</c> and <c>Access-Control-Allow-Origin</c> of an answer), by any name of
/// the loopback.
/// </para>
/// <para>
/// Only this computer asks the app: a request is answered when it comes from the loopback, names this server as its host
/// (a page of a site that reaches the port under a name of its own is refused), and is not of a page of a site
/// (<c>Sec-Fetch-Site: cross-site</c>, or an <c>Origin</c> that is not of the loopback). A WebSocket is refused too:
/// nothing forwards one yet. The servers are bounded (<see cref="Maximum"/>): the one opened longest ago stops for a new one.
/// </para>
/// <para>
/// A body streams to the browser as it comes. The headers of an answer go with the first part of its body, which is when
/// the listener of .NET writes them: an answer that starts with nothing (a stream of events before its first event) is
/// seen to start then. The listener does not tell that a browser went away while nothing is written to it, so an answer
/// that stays quiet for <see cref="QuietTime"/> is ended: a browser that still listens asks again, as it does after any
/// connection it loses. An answer that ends early is cut short for the browser, which sees it when the answer told its
/// length; without one, the listener of macOS and Linux ends it as its last part, and the browser takes what came for
/// the whole.
/// </para>
/// </remarks>
public sealed class WebPreviewServer : IAsyncDisposable
{
    /// <summary>The most web apps shown at once.</summary>
    public const int Maximum = 8;

    // Connection headers, and credentials that must never cross between a localhost browser profile and a remote app.
    private static readonly FrozenSet<string> NotForwarded = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host", "Expect",
        "Cookie", "Cookie2", "Set-Cookie", "Set-Cookie2", "Authorization", "WWW-Authenticate", "Clear-Site-Data",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    // Oldest first.
    private readonly List<Shown> _shown = [];
    private bool _disposed;

    /// <summary>Gets or sets how long an app may say nothing, before its answer starts or between two parts of it, until the request is ended.</summary>
    public TimeSpan QuietTime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Shows a web app, or the one already shown under the same key again.</summary>
    /// <param name="key">What tells the app from the others: its machine and the preview it showed.</param>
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
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") || !origin.IsLoopback || origin.Port is <= 0 or > 65535
            || origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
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
                // The new one listens before the oldest stops: one that cannot start takes the place of none.
                shown = Listen(key, origin, source);
                if (_shown.Count >= Maximum)
                {
                    stopped = _shown[0];
                    _shown.RemoveAt(0);
                }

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
    private Shown Listen(string key, Uri remote, WebPreviewSource source)
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = attempt == 0 ? remote.Port : FreePort();
            var listener = new HttpListener();
            // Both names of the loopback, so that the address a browser has is the one it asks at.
            listener.Prefixes.Add($"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}/");
            listener.Prefixes.Add($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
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

            var shown = new Shown(key, remote, port, listener, source, this);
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
        var sent = false;
        // Ends the request when its app stays quiet too long: armed while the app is waited for, never while the browser is written to.
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(shown.Stopped);
        try
        {
            quiet.CancelAfter(shown.Server.QuietTime);
            using var answer = await AskAsync(shown, request, () => quiet.CancelAfter(shown.Server.QuietTime), quiet.Token).ConfigureAwait(false);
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
                if (name.Equals("Location", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Location", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase))
                {
                    value = shown.ToHere(given);
                }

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
                while (true)
                {
                    quiet.CancelAfter(shown.Server.QuietTime);
                    var read = await answer.Body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false);
                    quiet.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), shown.Stopped).ConfigureAwait(false);
                    await response.OutputStream.FlushAsync(shown.Stopped).ConfigureAwait(false);
                }
            }

            response.Close();
            sent = true;
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException
                                              or ProtocolViolationException or ArgumentException or FormatException)
        {
            // The browser went away, the app ended its answer early or stayed quiet, or this server stopped: what was sent stays as it is.
        }
        finally
        {
            // Whatever went wrong, the browser is not left waiting on a connection nothing writes to.
            if (!sent)
            {
                try { response.Abort(); }
                catch (Exception abort) when (abort is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
            }
        }
    }

    // The answer of the app to a request of the browser, or the one of this computer that refuses it.
    private static async Task<WebPreviewAnswer> AskAsync(Shown shown, HttpListenerRequest request, Action heard, CancellationToken cancellationToken)
    {
        // Only this computer asks the app, at the address of this server: not a page of a site that reaches for the port, under
        // its own name (which the listener of Windows takes for an address) or from where it is.
        if (!request.IsLocal || !shown.IsHost(request.Headers["Host"])) return WebPreviewAnswer.Of(403, "The web app of a preview is asked at its address on this computer.");
        if (string.Equals(request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase) || IsFromASite(request.Headers["Origin"]))
            return WebPreviewAnswer.Of(403, "A page of a site may not ask the web app of a preview.");
        if (request.IsWebSocketRequest) return WebPreviewAnswer.Of(501, "The preview of a web app does not forward WebSockets yet.");
        // What the Connection header of the browser names is of its connection too.
        var ofConnection = (request.Headers["Connection"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        var headers = new List<KeyValuePair<string, string>>(request.Headers.Count);
        for (var index = 0; index < request.Headers.Count; index++)
        {
            if (request.Headers.GetKey(index) is not { Length: > 0 } name || request.Headers.Get(index) is not { } value || NotForwarded.Contains(name) || ofConnection.Contains(name)) continue;
            // The app is told the origin it has where it runs: its own checks of where a request comes from hold.
            headers.Add(new(name, name.Equals("Origin", StringComparison.OrdinalIgnoreCase) || name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ? shown.ToThere(value) : value));
        }

        // A body that is still being sent is not quiet: each part of it read starts the wait for the app again.
        return await shown.Source(new WebPreviewRequest(request.HttpMethod, request.RawUrl ?? "/", headers, request.HasEntityBody ? new HeardStream(request.InputStream, heard) : null),
            cancellationToken).ConfigureAwait(false);
    }

    // An absent header is usual for a navigation; an opaque Origin ("null") does not identify a loopback page.
    internal static bool IsFromASite(string? origin)
        => origin is not null && !(Uri.TryCreate(origin, UriKind.Absolute, out var from) && from.Scheme is "http" or "https" && from.IsLoopback
            && from.UserInfo.Length == 0 && from.PathAndQuery == "/" && from.Fragment.Length == 0);

    /// <summary>
    /// Gives an address its origin at another place: when the address is absolute (or begins at its host, <c>//host/path</c>),
    /// of the loopback under any of its names, and of the scheme and the port given, its origin becomes the other one. Any
    /// other value is given back as it is: a path, an address of elsewhere, what is no address.
    /// </summary>
    internal static string Move(string value, string fromScheme, int fromPort, string toOrigin)
    {
        var absolute = value.StartsWith("//", StringComparison.Ordinal) ? fromScheme + ":" + value : value;
        if (!Uri.TryCreate(absolute, UriKind.Absolute, out var address) || address.Scheme != fromScheme || address.Port != fromPort || !address.IsLoopback || address.UserInfo.Length > 0)
            return value;
        // What follows the authority, as it was written.
        var rest = absolute.IndexOfAny(['/', '?', '#'], fromScheme.Length + 3);
        return rest < 0 ? toOrigin : toOrigin + (absolute[rest] == '/' ? "" : "/") + absolute[rest..];
    }

    // The body of a request, which says when a part of it is read.
    private sealed class HeardStream(Stream inner, Action heard) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) heard();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0) heard();
            return read;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // A web app shown: where it runs, where it is shown here, and what asks it.
    private sealed class Shown(string key, Uri remote, int port, HttpListener listener, WebPreviewSource source, WebPreviewServer server)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _remote = remote.GetLeftPart(UriPartial.Authority);

        public string Key { get; } = key;

        public string Origin { get; } = new UriBuilder("http", remote.Host == "127.0.0.1" ? "127.0.0.1" : "localhost", port).Uri.GetLeftPart(UriPartial.Authority);

        public HttpListener Listener { get; } = listener;

        public WebPreviewServer Server { get; } = server;

        public WebPreviewSource Source { get; set; } = source;

        public Task Loop { get; set; } = Task.CompletedTask;

        public CancellationToken Stopped => _stop.Token;

        // Whether a Host header names this server: a name of the loopback and its port.
        public bool IsHost(string? named)
            => named is not null && (named.Equals($"localhost:{port.ToString(CultureInfo.InvariantCulture)}", StringComparison.OrdinalIgnoreCase)
                                     || named == $"127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"
                                     || (port == 80 && (named.Equals("localhost", StringComparison.OrdinalIgnoreCase) || named == "127.0.0.1")));

        // An address of the app where it runs, as it is here; and one of here, as the app knows it.
        public string ToHere(string value) => Move(value, remote.Scheme, remote.Port, Origin);

        public string ToThere(string value) => Move(value, "http", port, _remote);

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
