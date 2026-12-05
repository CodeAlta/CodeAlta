using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
    private readonly Dictionary<string, string> _views = new(StringComparer.Ordinal);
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
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_gate)
        {
            StartLocked();
            _views[token] = Path.GetFullPath(folder);
            _order.Enqueue(token);
            while (_views.Count > MaximumViews && _order.TryDequeue(out var oldest)) _views.Remove(oldest);
            return new($"http://127.0.0.1:{_port}/a/{token}/");
        }
    }

    /// <summary>Stops showing an artifact: its address answers nothing more.</summary>
    /// <param name="address">The address <see cref="Show"/> gave.</param>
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

            _ = Task.Run(() => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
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

            // A page of a site that asks says where it asks from: it is refused. The page of an artifact has no origin.
            if (request.Headers["Origin"] is { } asking && asking != "null")
            {
                response.StatusCode = 403;
                return;
            }

            string? folder;
            lock (_gate) folder = _views.GetValueOrDefault(match.Groups[1].Value);
            if (folder is null)
            {
                response.StatusCode = 404;
                return;
            }

            var origin = $"http://127.0.0.1:{port}";
            var rest = match.Groups[2].Value;
            if (rest.Length == 0)
            {
                Wrapper(response, folder, $"{origin}/a/{match.Groups[1].Value}/{PagePrefix}", head);
                return;
            }

            if (!rest.StartsWith(PagePrefix, StringComparison.Ordinal))
            {
                response.StatusCode = 404;
                return;
            }

            string path;
            try
            {
                path = Uri.UnescapeDataString(rest[PagePrefix.Length..]);
            }
            catch (UriFormatException)
            {
                response.StatusCode = 404;
                return;
            }

            var file = path.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal)
                ? ArtifactContent.ResolveHostLibrary(path[ArtifactContent.HostLibraryPrefix.Length..], _hostLibraries)
                : path.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal)
                    ? ArtifactContent.ResolveLibrary(folder, path[ArtifactContent.LibraryPrefix.Length..], _hostLibraries)
                    : ArtifactContent.Resolve(folder, path);
            if (file is null)
            {
                response.StatusCode = 404;
                return;
            }

            // A browser that goes to a Markdown file is shown a page; a script that reads one gets its text, and so
            // does whoever asks for a text too large to be a page.
            var size = new FileInfo(file.FullPath).Length;
            var shown = ArtifactMarkdownPage.IsShown(file.Path, request.Headers["Accept"]) && size <= ArtifactMarkdownPage.MaximumBytes;
            var contentType = shown ? ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument) : file.ContentType;
            // A question about a file reads none of it.
            byte[]? bytes = null;
            if (!head)
            {
                bytes = ArtifactContent.Read(folder, file);
                if (bytes is null || (shown && bytes.Length > ArtifactMarkdownPage.MaximumBytes))
                {
                    response.StatusCode = 404;
                    return;
                }

                if (shown) bytes = ArtifactMarkdownPage.Build(bytes, Path.GetFileName(file.Path), $"/a/{match.Groups[1].Value}/{PagePrefix}{ArtifactContent.HostLibraryPrefix}");
            }

            foreach (var (name, value) in ArtifactResponsePolicy.Build([], origin))
            {
                // The page has no origin: a rule that keeps a file to the origin of the server would keep the page from
                // its own files.
                if (name.Equals("Cross-Origin-Resource-Policy", StringComparison.OrdinalIgnoreCase)) continue;
                // Sandboxed by its own headers, and not only by the frame it is shown in: opened by its address, a
                // document has no origin either, and shares nothing with another artifact of this server.
                response.Headers[name] = name.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase) ? value + "; sandbox allow-scripts allow-forms" : value;
            }

            // A script of the page reads the files of its artifact: the page has no origin, and says so (`null`). A page
            // of a site says its own, and is not answered that it may read.
            response.Headers["Vary"] = "Origin";
            if (request.Headers["Origin"] == "null") response.Headers["Access-Control-Allow-Origin"] = "null";
            response.ContentType = contentType;
            // The length of a page that is made for the answer is known once it is made.
            if (bytes is not null) response.ContentLength64 = bytes.Length;
            else if (!shown) response.ContentLength64 = size;
            if (bytes is not null) response.OutputStream.Write(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpListenerException or InvalidOperationException or ArgumentException)
        {
            try { response.StatusCode = 500; }
            catch (InvalidOperationException) { /* the answer had started */ }
        }
        finally
        {
            try { response.Close(); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { /* the browser went away */ }
        }
    }

    // The page of CodeAlta around an artifact: nothing but a frame on its entry, which may run scripts and submit forms
    // and has no origin of the server. The page itself loads nothing else and runs no script.
    private static void Wrapper(HttpListenerResponse response, string folder, string pages, bool head)
    {
        // The entry is a document a page may load, as the manifest of an artifact that reads names it: nothing else is framed.
        var path = Path.Combine(folder, ArtifactManifest.FileName);
        var read = File.Exists(path) && new FileInfo(path).Length <= ArtifactManifest.MaximumBytes ? ArtifactManifestFile.Read(File.ReadAllBytes(path)) : null;
        if (read is not { State: not ArtifactManifestState.Invalid, Manifest: { } manifest }
            || ArtifactContent.Resolve(folder, manifest.Entry ?? ArtifactContent.IndexDocument) is not { } document)
        {
            response.StatusCode = 404;
            return;
        }

        var title = WebUtility.HtmlEncode(manifest.Card?.Title is { Length: > 0 } named ? named : Path.GetFileName(folder));
        var entry = string.Join('/', document.Path.Split('/').Select(Uri.EscapeDataString));
        var html = Encoding.UTF8.GetBytes($$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><title>{{title}}</title>
            <style>html, body { height: 100%; margin: 0; } iframe { display: block; width: 100%; height: 100%; border: 0; }</style></head>
            <body><iframe src="{{PagePrefix}}{{entry}}" title="{{title}}" sandbox="allow-scripts allow-forms" allow="" referrerpolicy="no-referrer"></iframe></body></html>
            """);
        response.ContentType = "text/html; charset=utf-8";
        // The frame shows the documents of this artifact and goes nowhere else, this page included.
        response.Headers["Content-Security-Policy"] = $"default-src 'none'; frame-src {pages}; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        response.ContentLength64 = html.Length;
        if (!head) response.OutputStream.Write(html);
    }

    private static bool OpenInBrowser(Uri address)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = address.AbsoluteUri, UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }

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

    // Under the address of a view, the files of its artifact are below `page/`: the frame shows them, the wrapper is above.
    private const string PagePrefix = "page/";

    [GeneratedRegex("^/a/([0-9a-f]{32})/(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ViewPath();
}
