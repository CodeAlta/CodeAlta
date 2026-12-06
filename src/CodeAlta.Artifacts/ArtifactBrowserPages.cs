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

/// <summary>Answers a request of a view of <see cref="ArtifactBrowserServer"/> from elsewhere than a folder of this computer.</summary>
/// <param name="request">The request.</param>
/// <param name="origin">The origin the browser asks at.</param>
/// <param name="viewPath">The path of the view at that origin.</param>
/// <param name="cancellationToken">Ends the wait for the answer.</param>
/// <returns>The answer.</returns>
public delegate Task<ArtifactPageAnswer> ArtifactPageSource(ArtifactPageRequest request, string origin, string viewPath, CancellationToken cancellationToken);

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

/// <summary>
/// Answers what a web browser asks of an artifact, or of a plain document of a project, that is shown to it: the page of
/// CodeAlta whose only content is a frame on the artifact, then the files a page may load (<see cref="ArtifactContent"/>)
/// under the headers of <see cref="ArtifactResponsePolicy"/>. It listens on nothing: the server of this computer
/// (<see cref="ArtifactBrowserServer"/>) and a machine that answers for the browser of another computer give it their requests.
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

    /// <summary>Answers a request of a view.</summary>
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
        // A page of a site that asks says where it asks from: it is refused. The page of an artifact has no origin.
        if (request.Origin is { } asking && asking != "null") return ArtifactPageAnswer.Of(403);
        try
        {
            var rest = request.Path;
            if (rest.Length == 0) return Wrapper(folder, document, $"{origin}{viewPath}{PagePrefix}", request.Head);
            if (!rest.StartsWith(PagePrefix, StringComparison.Ordinal)) return ArtifactPageAnswer.Of(404);
            string path;
            try
            {
                path = Uri.UnescapeDataString(rest[PagePrefix.Length..]);
            }
            catch (UriFormatException)
            {
                return ArtifactPageAnswer.Of(404);
            }

            // A plain document carries no library: the set of the host is what there is.
            var file = path.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal)
                ? ArtifactContent.ResolveHostLibrary(path[ArtifactContent.HostLibraryPrefix.Length..], hostLibraries)
                : path.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal)
                    ? document is null
                        ? ArtifactContent.ResolveLibrary(folder, path[ArtifactContent.LibraryPrefix.Length..], hostLibraries)
                        : ArtifactContent.ResolveHostLibrary(path[ArtifactContent.LibraryPrefix.Length..], hostLibraries)
                    : ArtifactContent.Resolve(folder, path, plain: document is not null);
            if (file is null) return ArtifactPageAnswer.Of(404);

            // A browser that goes to a Markdown file is shown a page; a script that reads one gets its text, and so
            // does whoever asks for a text too large to be a page.
            var size = new FileInfo(file.FullPath).Length;
            var shown = ArtifactMarkdownPage.IsShown(file.Path, request.Accept) && size <= ArtifactMarkdownPage.MaximumBytes;
            var contentType = shown ? ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument) : file.ContentType;
            // A question about a file reads none of it.
            byte[]? bytes = null;
            if (!request.Head)
            {
                bytes = ArtifactContent.Read(folder, file);
                if (bytes is null || (shown && bytes.Length > ArtifactMarkdownPage.MaximumBytes)) return ArtifactPageAnswer.Of(404);
                if (shown) bytes = ArtifactMarkdownPage.Build(bytes, Path.GetFileName(file.Path), $"{viewPath}{PagePrefix}{ArtifactContent.HostLibraryPrefix}");
            }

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
            if (request.Origin == "null") headers.Add(new("Access-Control-Allow-Origin", "null"));
            // The length of a page that is made for the answer is known once it is made.
            return new(200, contentType, headers, bytes, bytes is not null ? bytes.Length : shown ? null : size);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return ArtifactPageAnswer.Of(500);
        }
    }

    // The page of CodeAlta around an artifact: nothing but a frame on its entry, which may run scripts and submit forms
    // and has no origin of the server. The page itself loads nothing else and runs no script.
    private static ArtifactPageAnswer Wrapper(string folder, string? document, string pages, bool head)
    {
        ArtifactServedFile? framed;
        string? named = null;
        if (document is not null)
        {
            // A plain document is the entry itself: nothing else is framed.
            framed = ArtifactContent.Resolve(folder, document, plain: true) is { IsDocument: true } plain ? plain : null;
        }
        else
        {
            // The entry is a document a page may load, as the manifest of an artifact that reads names it: nothing else is framed.
            var path = Path.Combine(folder, ArtifactManifest.FileName);
            var read = File.Exists(path) && new FileInfo(path).Length <= ArtifactManifest.MaximumBytes ? ArtifactManifestFile.Read(File.ReadAllBytes(path)) : null;
            if (read is not { State: not ArtifactManifestState.Invalid, Manifest: { } manifest }) return ArtifactPageAnswer.Of(404);
            framed = ArtifactContent.Resolve(folder, manifest.Entry ?? ArtifactContent.IndexDocument);
            named = manifest.Card?.Title is { Length: > 0 } title ? title : null;
        }

        if (framed is null) return ArtifactPageAnswer.Of(404);
        var shown = WebUtility.HtmlEncode(named ?? document ?? Path.GetFileName(folder));
        var entry = string.Join('/', framed.Path.Split('/').Select(Uri.EscapeDataString));
        var html = Encoding.UTF8.GetBytes($$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><title>{{shown}}</title>
            <style>html, body { height: 100%; margin: 0; } iframe { display: block; width: 100%; height: 100%; border: 0; }</style></head>
            <body><iframe src="{{PagePrefix}}{{entry}}" title="{{shown}}" sandbox="allow-scripts allow-forms" allow="" referrerpolicy="no-referrer"></iframe></body></html>
            """);
        // The frame shows the documents of this artifact and goes nowhere else, this page included.
        return new(200, "text/html; charset=utf-8",
            [new("Content-Security-Policy", $"default-src 'none'; frame-src {pages}; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")],
            head ? null : html, html.Length);
    }
}
