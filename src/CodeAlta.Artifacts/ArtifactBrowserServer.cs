using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// Shows artifacts in a web browser of this computer, for a host without a window of its own to show them in, and for
/// "Open in browser": a server on the loopback that gives the browser, for each artifact it is asked to show, a page
/// of CodeAlta whose only content is a frame on the artifact.
/// </summary>
/// <remarks>
/// <para>
/// The frame is sandboxed without <c>allow-same-origin</c>: the page of the artifact gets an origin of its own that
/// nothing else has, so it shares no cookie and no storage with another artifact or with another server of this
/// computer, and keeps none from one visit to the next. Its files are the ones a page may load
/// (<see cref="ArtifactContent"/>), under the headers of <see cref="ArtifactResponsePolicy"/>, with no network origin:
/// nothing here asks a person to trust anything. There is no bridge to a window: the page works as it does alone.
/// </para>
/// <para>
/// A view is named by a token in its address, which only who was given the address knows. Every document of an
/// artifact is told to be sandboxed by its own headers too, so that one opened by its address, without the page of
/// CodeAlta around it, has no origin either. Since the page has no origin, the files it reads with a script are told
/// to be readable by a page without an origin, and by no site: a page of a site that learned an address is refused
/// by the browser. What is left is a sandboxed frame, on any site, that was given the address of a view: the token of
/// 128 bits in the address is what keeps that from happening.
/// </para>
/// </remarks>
public sealed partial class ArtifactBrowserServer : IAsyncDisposable
{
    /// <summary>The most artifacts shown at once; showing one more forgets the oldest.</summary>
    public const int MaximumViews = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, View> _views = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly string? _hostLibraries;
    private HttpListener? _listener;
    private int _port;
    private Task? _loop;

    /// <summary>Creates the server. It listens from the first artifact it is asked to show.</summary>
    /// <param name="hostLibraries">The folder of the libraries the host gives the pages; null when it has none.</param>
    public ArtifactBrowserServer(string? hostLibraries = null) => _hostLibraries = hostLibraries;

    /// <summary>
    /// Gets what opens an address in the web browser of the user: the system does, as it opens any address. A host
    /// that opens addresses another way, and a test, give their own.
    /// </summary>
    public Func<Uri, bool> Launcher { get; set; } = OpenInBrowser;

    /// <summary>
    /// Tells whether a copy of an artifact is one this server shows: a folder of a project, or what a session keeps
    /// apart. A copy that came from outside is shown in the window of CodeAlta, which keeps its page apart by itself;
    /// the web browser of the user is not known to hold the same rules, so such a copy is not given to it.
    /// </summary>
    /// <param name="place">Where the copy is (<see cref="ArtifactPlaces.LocateAsync"/>).</param>
    /// <returns><see langword="true"/> when it is shown.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="place"/> is null.</exception>
    public static bool Shows(ArtifactPlace place)
    {
        ArgumentNullException.ThrowIfNull(place);
        return !place.FromOutside;
    }

    /// <summary>Tells the same of a copy by what is known of it.</summary>
    /// <param name="ofProject">Whether it is a folder of a project.</param>
    /// <param name="scratch">Whether a session keeps it apart.</param>
    /// <returns><see langword="true"/> when it is shown.</returns>
    public static bool Shows(bool ofProject, bool scratch) => ofProject || scratch;

    /// <summary>What a person is told of a copy that is not shown in a web browser.</summary>
    public const string FromOutside = "This copy of the artifact came from outside your projects: it is not given to a web browser, which is not known to keep its page apart as the window of CodeAlta does. Show it in the window, or copy it into a project first (`alta artifact remix`).";

    /// <summary>Gets the number of artifacts shown.</summary>
    public int Count { get { lock (_gate) return _views.Count; } }

    /// <summary>Shows an artifact: its page is served at the address this returns, from now on and until it is closed.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The address to open in a browser of this computer.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The server is stopped.</exception>
    /// <exception cref="HttpListenerException">The server could not start.</exception>
    public Uri Show(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return Show(new View(Path.GetFullPath(folder), null));
    }

    /// <summary>
    /// Shows what another machine shows: the requests of the browser are given to <paramref name="source"/>, which asks
    /// that machine. What it answers is not trusted to keep the page apart: this server sandboxes every document itself,
    /// and keeps of its headers only those a page of an artifact has.
    /// </summary>
    /// <param name="source">Answers a request of the view; it gives a status for what goes wrong, and throws only when it is cancelled.</param>
    /// <returns>The address to open in a browser of this computer.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The server is stopped.</exception>
    /// <exception cref="HttpListenerException">The server could not start.</exception>
    public Uri Show(ArtifactPageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Show(new View(null, source));
    }

    private Uri Show(View view)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_gate)
        {
            StartLocked();
            _views[token] = view;
            _order.Enqueue(token);
            while (_views.Count > MaximumViews && _order.TryDequeue(out var oldest)) _views.Remove(oldest);
            return new($"http://127.0.0.1:{_port}/a/{token}/");
        }
    }

    /// <summary>Stops showing an artifact: its address answers nothing more.</summary>
    /// <param name="address">The address <see cref="Show(string)"/> gave.</param>
    /// <returns>Whether it was shown.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is null.</exception>
    public bool Close(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        lock (_gate)
        {
            if (ViewPath().Match(address.AbsolutePath) is not { Success: true } match || !_views.Remove(match.Groups[1].Value)) return false;
            // The order keeps the tokens of what is shown only, so that it does not grow with each artifact shown and closed.
            if (_order.Count > 2 * _views.Count + 8)
            {
                var shown = _order.Where(_views.ContainsKey).ToArray();
                _order.Clear();
                foreach (var kept in shown) _order.Enqueue(kept);
            }

            return true;
        }
    }

    /// <summary>Stops the server.</summary>
    /// <returns>A task that ends when it no longer listens.</returns>
    public async ValueTask DisposeAsync()
    {
        HttpListener? listener;
        Task? loop;
        lock (_gate)
        {
            (listener, loop, _listener, _loop) = (_listener, _loop, null, null);
            _views.Clear();
            _port = -1;
        }

        if (listener is null) return;
        try { listener.Close(); }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException) { /* stopped */ }
        if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void StartLocked()
    {
        ObjectDisposedException.ThrowIf(_port < 0, this);
        if (_listener is not null) return;
        for (var attempt = 0; ; attempt++)
        {
            var port = FreePort();
            var listener = new HttpListener();
            // The loopback by its number only: a name would let another computer's page reach the server by naming it.
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException)
            {
                // Another program took the port meanwhile: another one is tried, a few times.
                listener.Close();
                if (attempt < 3) continue;
                throw;
            }

            (_listener, _port) = (listener, port);
            _loop = Task.Run(() => ServeAsync(listener));
            return;
        }
    }

    private async Task ServeAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (listener.IsListening)
            {
                // A browser that went away before its request was accepted: the next ones are still answered.
                continue;
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            var request = context.Request;
            var head = request.HttpMethod == "HEAD";
            int port;
            lock (_gate) port = _port;
            // Asked by its number, as the address says: a page elsewhere that names this server by another name is not answered.
            if ((!head && request.HttpMethod != "GET") || request.Url is not { } url || port < 0 || request.UserHostName != $"127.0.0.1:{port}"
                || ViewPath().Match(url.AbsolutePath) is not { Success: true } match)
            {
                response.StatusCode = head || request.HttpMethod == "GET" ? 404 : 405;
                return;
            }

            View view;
            lock (_gate) view = _views.GetValueOrDefault(match.Groups[1].Value);
            if (view is { Folder: null, Source: null })
            {
                response.StatusCode = 404;
                return;
            }

            var (origin, viewPath) = ($"http://127.0.0.1:{port}", $"/a/{match.Groups[1].Value}/");
            var asked = new ArtifactPageRequest(head, match.Groups[2].Value, request.Headers["Accept"], request.Headers["Origin"]);
            ArtifactPageAnswer answer;
            if (view.Folder is { } folder) answer = ArtifactBrowserPages.Answer(folder, null, _hostLibraries, origin, viewPath, asked);
            else
            {
                using var limit = new CancellationTokenSource(RemoteAnswerLimit);
                answer = Apart(await view.Source!(asked, origin, viewPath, limit.Token).ConfigureAwait(false));
            }

            response.StatusCode = answer.Status;
            foreach (var (name, value) in answer.Headers) response.Headers[name] = value;
            if (answer.ContentType is { } contentType) response.ContentType = contentType;
            if (answer.Length is { } length) response.ContentLength64 = length;
            if (answer.Body is { } body) response.OutputStream.Write(body);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpListenerException or InvalidOperationException or ArgumentException
            or OperationCanceledException)
        {
            try { response.StatusCode = exception is OperationCanceledException ? 504 : 500; }
            catch (InvalidOperationException) { /* the answer had started */ }
        }
        finally
        {
            try { response.Close(); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { /* the browser went away */ }
        }
    }

    // What another machine answered, kept apart by this server whatever that machine says: of its headers, those a page
    // of an artifact has and no other, and a policy of this server beside the machine's own (a browser applies each
    // policy of the list): every document is sandboxed, so that a page has no origin here and reaches no other view, and
    // loads and calls nothing but this server, so that it reaches no other program or site from this computer.
    private static ArtifactPageAnswer Apart(ArtifactPageAnswer answer)
    {
        var headers = new List<KeyValuePair<string, string>>();
        string? policy = null;
        foreach (var (name, value) in answer.Headers)
        {
            if (name.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase)) policy = policy is null ? value : policy + ", " + value;
            else if (RemoteHeaders.Contains(name)) headers.Add(new(name, value));
        }

        headers.Add(new("Content-Security-Policy", policy is null ? RemoteSandbox : policy + ", " + RemoteSandbox));
        return answer with { Headers = headers };
    }

    private const string RemoteSandbox = "default-src 'self' 'unsafe-inline' data: blob:; form-action 'none'; sandbox allow-scripts allow-forms";
    private static readonly TimeSpan RemoteAnswerLimit = TimeSpan.FromMinutes(2);
    private static readonly FrozenSet<string> RemoteHeaders = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "Permissions-Policy", "Cross-Origin-Opener-Policy", "X-DNS-Prefetch-Control", "Vary", "Access-Control-Allow-Origin");

    // What a view answers from: the folder of an artifact of this computer, or what asks another machine.
    private readonly record struct View(string? Folder, ArtifactPageSource? Source);

    private static bool OpenInBrowser(Uri address) => CodeAlta.Core.Processes.ProcessLauncher.TryOpen(address.AbsoluteUri);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    [GeneratedRegex("^/a/([0-9a-f]{32})/(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ViewPath();
}
