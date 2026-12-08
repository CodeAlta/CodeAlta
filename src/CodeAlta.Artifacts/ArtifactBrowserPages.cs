using System.Net;
using System.Text;

namespace CodeAlta.Artifacts;

/// <summary>What a web browser asks of the view of an artifact, whatever brought the request.</summary>
/// <param name="Head">Whether it asks about the file without reading it (<c>HEAD</c>); else it reads it (<c>GET</c>).</param>
/// <param name="Path">
/// What follows the address of the view, still encoded: empty for the page of CodeAlta around the artifact, else
/// <see cref="ArtifactBrowserPages.PagePrefix"/> and a file.
/// </param>
/// <param name="Accept">The <c>Accept</c> header of the request, or null.</param>
/// <param name="Origin">The <c>Origin</c> header of the request, or null.</param>
public sealed record ArtifactPageRequest(bool Head, string Path, string? Accept, string? Origin);

/// <summary>The answer to a request of a view.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="ContentType">The type of the body; null for an answer without one.</param>
/// <param name="Headers">The headers of the answer, beside its type and its length.</param>
/// <param name="Body">The body; null for a question about a file, and for an answer without one.</param>
/// <param name="Length">The length a body has, when it is known; null otherwise.</param>
public sealed record ArtifactPageAnswer(int Status, string? ContentType, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[]? Body, long? Length)
{
    /// <summary>An answer that is only a status.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <returns>The answer.</returns>
    public static ArtifactPageAnswer Of(int status) => new(status, null, [], null, null);
}

/// <summary>A file a page asked for, before the headers of who serves it.</summary>
/// <param name="Status">200 with the file, else why there is none (404, 500).</param>
/// <param name="ContentType">The type of the file; null without one.</param>
/// <param name="Body">Its bytes; null for a question about the file, and without one.</param>
/// <param name="Length">Its length when it is known; null otherwise.</param>
public sealed record ArtifactPageFile(int Status, string? ContentType, byte[]? Body, long? Length)
{
    /// <summary>No file: only a status.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <returns>The answer.</returns>
    public static ArtifactPageFile Of(int status) => new(status, null, null, null);
}

/// <summary>The document a view starts at, and what the view is called.</summary>
/// <param name="Path">The path of the document below the view, with forward slashes, not encoded.</param>
/// <param name="Title">What the artifact, or the plain document, is called.</param>
public sealed record ArtifactPageEntry(string Path, string Title);

/// <summary>
/// Gives a view of <see cref="ArtifactBrowserServer"/> the files of its page from elsewhere than a folder of this
/// computer: another machine. Only the file is taken from it; the page around it and every header are this computer's.
/// </summary>
/// <param name="head">Whether the browser asks about the file without reading it.</param>
/// <param name="path">The path of the file below <see cref="ArtifactBrowserPages.PagePrefix"/>, still encoded.</param>
/// <param name="accept">The <c>Accept</c> header of the request, or null.</param>
/// <param name="viewPath">The path of the view on this computer, such as <c>/a/&lt;token&gt;/</c>.</param>
/// <param name="cancellationToken">Ends the wait for the file.</param>
/// <returns>The file, or a status for what went wrong; it throws only when it is cancelled.</returns>
public delegate Task<ArtifactPageFile> ArtifactPageSource(bool head, string path, string? accept, string viewPath, CancellationToken cancellationToken);

/// <summary>
/// Answers what a web browser asks of an artifact, or of a plain document of a project, that is shown to it: the page of
/// CodeAlta whose only content is a frame on the artifact, then the files a page may load (<see cref="ArtifactContent"/>)
/// under the headers of <see cref="ArtifactResponsePolicy"/>. It listens on nothing: the server of this computer
/// (<see cref="ArtifactBrowserServer"/>) gives it its requests, and a machine that shows a page to the browser of another
/// computer gives that computer the files only (<see cref="FileOf"/>).
/// </summary>
/// <remarks>
/// The frame is sandboxed without <c>allow-same-origin</c>, and every document is told to be sandboxed by its own headers
/// too: the page of an artifact has no origin, shares nothing with another artifact and keeps nothing from one visit to
/// the next. Since the page has no origin, the files it reads with a script are told to be readable by a page without an
/// origin, and by no site.
/// </remarks>
public static class ArtifactBrowserPages
{
    /// <summary>Under the address of a view, the files of its artifact are below this: the frame shows them, the page of CodeAlta is above.</summary>
    public const string PagePrefix = "page/";

    /// <summary>Tells whether a request comes from a page of a site, which says where it asks from: it is refused. The page of an artifact has no origin (<c>null</c>).</summary>
    /// <param name="origin">The <c>Origin</c> header of the request, or null.</param>
    /// <returns><see langword="true"/> when a site asks.</returns>
    public static bool IsFromASite(string? origin) => origin is { } asking && asking != "null";

    /// <summary>Answers a request of a view of a folder of this computer.</summary>
    /// <param name="folder">The folder of the artifact, or the one of the plain document.</param>
    /// <param name="document">The name of the plain document the view is of; null for the view of an artifact.</param>
    /// <param name="hostLibraries">The folder of the libraries the host gives the pages; null when it has none.</param>
    /// <param name="origin">The origin the browser asks at, such as <c>http://127.0.0.1:5173</c>.</param>
    /// <param name="viewPath">The path of the view at that origin, with its slashes, such as <c>/a/&lt;token&gt;/</c>.</param>
    /// <param name="request">The request.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="ArgumentException">A value is empty, or <paramref name="origin"/> is not an origin.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    public static ArtifactPageAnswer Answer(string folder, string? document, string? hostLibraries, string origin, string viewPath, ArtifactPageRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(origin);
        ArgumentException.ThrowIfNullOrEmpty(viewPath);
        ArgumentNullException.ThrowIfNull(request);
        if (IsFromASite(request.Origin)) return ArtifactPageAnswer.Of(403);
        if (request.Path.Length == 0) return Entry(folder, document) is { } entry ? Frame(entry, $"{origin}{viewPath}{PagePrefix}", request.Head) : ArtifactPageAnswer.Of(404);
        if (!request.Path.StartsWith(PagePrefix, StringComparison.Ordinal)) return ArtifactPageAnswer.Of(404);
        var file = FileOf(folder, document, hostLibraries, viewPath, request.Head, request.Path[PagePrefix.Length..], request.Accept);
        return file.Status == 200 ? new(200, file.ContentType, PageHeaders(origin, request.Origin), file.Body, file.Length) : ArtifactPageAnswer.Of(file.Status);
    }

    /// <summary>Finds the document a view starts at: the entry the manifest of an artifact names, or the plain document itself.</summary>
    /// <param name="folder">The folder of the artifact, or the one of the plain document.</param>
    /// <param name="document">The name of the plain document; null for an artifact.</param>
    /// <returns>The document and the name of the view; null when there is no document a page may load to start at.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    public static ArtifactPageEntry? Entry(string folder, string? document)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        try
        {
            // A plain document is the entry itself: nothing else is framed.
            if (document is not null) return ArtifactContent.Resolve(folder, document, plain: true) is { IsDocument: true } plain ? new(plain.Path, document) : null;
            // The entry is a document a page may load, as the manifest of an artifact that reads names it: nothing else is framed.
            var path = Path.Combine(folder, ArtifactManifest.FileName);
            var read = File.Exists(path) && new FileInfo(path).Length <= ArtifactManifest.MaximumBytes ? ArtifactManifestFile.Read(File.ReadAllBytes(path)) : null;
            if (read is not { State: not ArtifactManifestState.Invalid, Manifest: { } manifest }
                || ArtifactContent.Resolve(folder, manifest.Entry ?? ArtifactContent.IndexDocument) is not { } framed)
            {
                return null;
            }

            return new(framed.Path, manifest.Card?.Title is { Length: > 0 } title ? title : Path.GetFileName(folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the page of CodeAlta around an artifact: nothing but a frame on its entry, which may run scripts and
    /// submit forms and has no origin of the server. The page itself loads nothing else and runs no script, and its
    /// frame goes nowhere but to the documents of the view.
    /// </summary>
    /// <param name="entry">The document the frame starts at, and the name of the page.</param>
    /// <param name="pages">The address the documents of the view are below, such as <c>http://127.0.0.1:5173/a/&lt;token&gt;/page/</c>.</param>
    /// <param name="head">Whether the browser asks about the page without reading it.</param>
    /// <returns>The page.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is null.</exception>
    public static ArtifactPageAnswer Frame(ArtifactPageEntry entry, string pages, bool head)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var shown = WebUtility.HtmlEncode(entry.Title);
        var start = string.Join('/', entry.Path.Split('/').Select(Uri.EscapeDataString));
        var html = Encoding.UTF8.GetBytes($$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><title>{{shown}}</title>
            <style>html, body { height: 100%; margin: 0; } iframe { display: block; width: 100%; height: 100%; border: 0; }</style></head>
            <body><iframe src="{{PagePrefix}}{{start}}" title="{{shown}}" sandbox="allow-scripts allow-forms" allow="" referrerpolicy="no-referrer"></iframe></body></html>
            """);
        // The frame shows the documents of this artifact and goes nowhere else, this page included.
        return new(200, "text/html; charset=utf-8",
            [new("Content-Security-Policy", $"default-src 'none'; frame-src {pages}; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")],
            head ? null : html, html.Length);
    }

    /// <summary>Reads a file a page asks for, of an artifact or of the folder of a plain document.</summary>
    /// <param name="folder">The folder of the artifact, or the one of the plain document.</param>
    /// <param name="document">The name of the plain document the view is of; null for the view of an artifact.</param>
    /// <param name="hostLibraries">The folder of the libraries the host gives the pages; null when it has none.</param>
    /// <param name="viewPath">The path of the view where the browser asks, with its slashes: a page made for the answer loads the libraries of the host below it.</param>
    /// <param name="head">Whether the browser asks about the file without reading it.</param>
    /// <param name="path">The path of the file below <see cref="PagePrefix"/>, still encoded.</param>
    /// <param name="accept">The <c>Accept</c> header of the request, or null.</param>
    /// <param name="physicalFolder">The physical folder pinned by a remote preview; null for a local view.</param>
    /// <returns>The file, or why there is none.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> or <paramref name="viewPath"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactPageFile FileOf(string folder, string? document, string? hostLibraries, string viewPath, bool head, string path, string? accept, string? physicalFolder = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(viewPath);
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            string asked;
            try
            {
                asked = Uri.UnescapeDataString(path);
            }
            catch (UriFormatException)
            {
                return ArtifactPageFile.Of(404);
            }

            // A plain document carries no library: the set of the host is what there is.
            var file = asked.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal)
                ? ArtifactContent.ResolveHostLibrary(asked[ArtifactContent.HostLibraryPrefix.Length..], hostLibraries)
                : asked.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal)
                    ? document is null
                        ? ArtifactContent.ResolveLibrary(folder, asked[ArtifactContent.LibraryPrefix.Length..], hostLibraries)
                        : ArtifactContent.ResolveHostLibrary(asked[ArtifactContent.LibraryPrefix.Length..], hostLibraries)
                    : ArtifactContent.Resolve(folder, asked, plain: document is not null);
            if (file is null) return ArtifactPageFile.Of(404);

            // A browser that goes to a Markdown file is shown a page; a script that reads one gets its text, and so
            // does whoever asks for a text too large to be a page.
            var size = new FileInfo(file.FullPath).Length;
            var shown = ArtifactMarkdownPage.IsShown(file.Path, accept) && size <= ArtifactMarkdownPage.MaximumBytes;
            var contentType = shown ? ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument) : file.ContentType;
            // A question about a file reads none of it.
            byte[]? bytes = null;
            if (!head)
            {
                bytes = ArtifactContent.Read(folder, file, physicalFolder);
                if (bytes is null || (shown && bytes.Length > ArtifactMarkdownPage.MaximumBytes)) return ArtifactPageFile.Of(404);
                if (shown) bytes = ArtifactMarkdownPage.Build(bytes, Path.GetFileName(file.Path), $"{viewPath}{PagePrefix}{ArtifactContent.HostLibraryPrefix}");
            }

            // The length of a page that is made for the answer is known once it is made.
            return new(200, contentType, bytes, bytes is not null ? bytes.Length : shown ? null : size);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return ArtifactPageFile.Of(500);
        }
    }

    /// <summary>
    /// Reads a file of a library of the set of the host: what the computer that shows a page gives it, whatever the
    /// machine the page comes from has.
    /// </summary>
    /// <param name="hostLibraries">The folder of the set of the host; null when it has none.</param>
    /// <param name="path">What follows the prefix of the libraries in the request: <c>&lt;name&gt;@&lt;major&gt;/&lt;file&gt;</c>.</param>
    /// <param name="head">Whether the browser asks about the file without reading it.</param>
    /// <returns>The file, or 404 when the host has no such file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactPageFile HostLibraryFile(string? hostLibraries, string path, bool head)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if (hostLibraries is null || ArtifactContent.ResolveHostLibrary(path, hostLibraries) is not { } file) return ArtifactPageFile.Of(404);
            if (head) return new(200, file.ContentType, null, new FileInfo(file.FullPath).Length);
            return ArtifactContent.Read(hostLibraries, file) is { } bytes ? new(200, file.ContentType, bytes, bytes.Length) : ArtifactPageFile.Of(404);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ArtifactPageFile.Of(404);
        }
    }

    /// <summary>Builds the headers a file of a page is served with by the server of this computer.</summary>
    /// <param name="origin">The origin the browser asks at: the only one that may show the page in a frame.</param>
    /// <param name="requestOrigin">The <c>Origin</c> header of the request, or null.</param>
    /// <returns>The headers.</returns>
    /// <exception cref="ArgumentException"><paramref name="origin"/> is not an origin.</exception>
    public static IReadOnlyList<KeyValuePair<string, string>> PageHeaders(string origin, string? requestOrigin)
    {
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in ArtifactResponsePolicy.Build([], origin))
        {
            // The page has no origin: a rule that keeps a file to the origin of the server would keep the page from
            // its own files.
            if (name.Equals("Cross-Origin-Resource-Policy", StringComparison.OrdinalIgnoreCase)) continue;
            // Sandboxed by its own headers, and not only by the frame it is shown in: opened by its address, a
            // document has no origin either, and shares nothing with another artifact of this server.
            headers.Add(new(name, name.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase) ? value + "; sandbox allow-scripts allow-forms" : value));
        }

        // A script of the page reads the files of its artifact: the page has no origin, and says so (`null`). A page
        // of a site says its own, and is not answered that it may read.
        headers.Add(new("Vary", "Origin"));
        if (requestOrigin == "null") headers.Add(new("Access-Control-Allow-Origin", "null"));
        return headers;
    }
}
