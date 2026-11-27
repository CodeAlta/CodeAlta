using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using NeoAstra;

namespace CodeAlta.Desktop.Artifacts;

/// <summary>
/// The views of artifacts the window shows: the files of an artifact, served on the <c>artifact</c> scheme under a
/// token that names an open view, on an origin of that copy of the artifact that is not the application's.
/// </summary>
/// <remarks>
/// <para>
/// A view is never on <c>app://codealta</c>, the origin the bridge of the window trusts: its frame reaches the page
/// only through <c>postMessage</c>. Its origin is made from the secret of the profile and the folder of the copy
/// (<see cref="ArtifactOrigin"/>): an artifact does not choose it, and two copies never share what a page stores.
/// </para>
/// <para>
/// Only <c>GET</c> and <c>HEAD</c> are answered, only under the token of an open view, and only for what a page may
/// load of its artifact (<see cref="ArtifactContent"/>): never its code, its review, or a file a link reaches outside
/// its folder. Every answer carries the headers of <see cref="ArtifactResponsePolicy"/>.
/// </para>
/// </remarks>
internal sealed partial class DesktopArtifactViews : INeoResourceProvider
{
    /// <summary>The scheme of the views.</summary>
    internal const string Scheme = "artifact";

    /// <summary>The origin that shows the views in a frame: the window.</summary>
    internal const string FrameAncestor = "app://codealta";

    /// <summary>The most views open at once; opening one more closes the oldest, whose frame then gets nothing.</summary>
    internal const int MaximumViews = 64;

    private const string HelperPath = ArtifactPath.HostPrefix + "/helper.js";
    private const string LibraryPrefix = ArtifactPath.HostPrefix + "/lib/";
    private const string HelperResource = "CodeAlta.Desktop.Artifacts.artifactHelper.js";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DesktopArtifactView> _views = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Func<ReadOnlyMemory<byte>> _profileSecret;
    private readonly ReadOnlyMemory<byte> _helper;
    private readonly string? _vendorRoot;

    /// <summary>Creates the views.</summary>
    /// <param name="profileSecret">Gives the secret of the profile the origins are made from (<see cref="ArtifactOriginSecret"/>), asked when a view opens.</param>
    /// <param name="helper">The script the host adds to every document it serves; empty to add none.</param>
    /// <param name="vendorRoot">The folder of the libraries the host gives the pages (<c>&lt;name&gt;@&lt;major&gt;/</c> each); null when it has none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="profileSecret"/> is null.</exception>
    internal DesktopArtifactViews(Func<ReadOnlyMemory<byte>> profileSecret, ReadOnlyMemory<byte> helper = default, string? vendorRoot = null)
    {
        ArgumentNullException.ThrowIfNull(profileSecret);
        _profileSecret = profileSecret;
        _helper = helper;
        _vendorRoot = vendorRoot is null ? null : Path.GetFullPath(vendorRoot);
    }

    /// <summary>Reads the helper script that ships with the application (<c>artifactHelper.js</c>).</summary>
    /// <returns>The script, in UTF-8.</returns>
    /// <exception cref="InvalidOperationException">The application was built without it.</exception>
    internal static byte[] ShippedHelper()
    {
        using var stream = typeof(DesktopArtifactViews).Assembly.GetManifestResourceStream(HelperResource)
            ?? throw new InvalidOperationException($"The resource '{HelperResource}' is missing from the application.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Gets the number of open views.</summary>
    internal int Count { get { lock (_gate) return _views.Count; } }

    /// <summary>Opens a view of an artifact: its files are served under a new token from now on.</summary>
    /// <param name="folder">The folder of the copy of the artifact.</param>
    /// <param name="trustedOrigins">
    /// The network origins the page may reach: those its manifest asks for, when a person trusted them, and none
    /// otherwise. Whoever opens the view has decided.
    /// </param>
    /// <returns>The open view, with the address of its documents.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty, or a value of <paramref name="trustedOrigins"/> is not an origin.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="trustedOrigins"/> is null.</exception>
    internal DesktopArtifactView Open(string folder, IReadOnlyList<string> trustedOrigins)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(trustedOrigins);
        var full = Path.GetFullPath(folder);
        var opened = new DesktopArtifactView(NewToken(), ArtifactOrigin.Compute(_profileSecret().Span, full), full,
            ArtifactResponsePolicy.Build(trustedOrigins, FrameAncestor));
        lock (_gate) Add(opened);
        return opened;
    }

    /// <summary>Gets an open view by its token, or null.</summary>
    internal DesktopArtifactView? Find(string? token)
    {
        if (token is null) return null;
        lock (_gate) return _views.GetValueOrDefault(token);
    }

    /// <summary>Tells whether an address is one of a document under the token of an open view, on the origin of that view.</summary>
    /// <param name="uri">The address a frame goes to.</param>
    /// <returns>Whether a frame that shows an artifact may go there: it stays in the view it shows, or in another open one.</returns>
    internal bool IsOfOpenView(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri && uri.Scheme == Scheme && string.IsNullOrEmpty(uri.UserInfo) && uri.IsDefaultPort
            && ViewPath().Match(uri.AbsolutePath) is { Success: true } match
            && Find(match.Groups[1].Value) is { } view && string.Equals(uri.Host, view.Origin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Closes a view: its files are no longer served.</summary>
    /// <returns>Whether the view was open.</returns>
    internal bool Close(string? token)
    {
        if (token is null) return false;
        lock (_gate)
        {
            if (!_views.Remove(token)) return false;
            // The order keeps the tokens of the open views only, so that it does not grow with each view opened and closed.
            if (_order.Count > 2 * _views.Count + 8)
            {
                var open = _order.Where(_views.ContainsKey).ToArray();
                _order.Clear();
                foreach (var kept in open) _order.Enqueue(kept);
            }

            return true;
        }
    }

    /// <inheritdoc />
    public NeoResourceResponse? GetResponse(NeoResourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var head = request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        var match = ViewPath().Match(request.Uri.AbsolutePath);
        if ((!head && !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)) || !match.Success
            || Find(match.Groups[1].Value) is not { } view || !string.Equals(request.Uri.Host, view.Origin, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        string path;
        try
        {
            path = Uri.UnescapeDataString(match.Groups[2].Value);
        }
        catch (UriFormatException)
        {
            return NotFound();
        }

        // What the host serves itself: its helper, and the libraries it gives the pages.
        if (path.Equals(HelperPath, StringComparison.Ordinal))
        {
            return _helper.IsEmpty ? NotFound() : Answer(view, head ? default : _helper, "text/javascript; charset=utf-8");
        }

        if (path.StartsWith(LibraryPrefix, StringComparison.Ordinal))
        {
            return Library(view, path[LibraryPrefix.Length..]) is { } library ? File(view, library, head) : NotFound();
        }

        return ArtifactContent.Resolve(view.Folder, path) is { } file ? File(view, file, head) : NotFound();
    }

    // A library of a page: the one its artifact carries under `vendor/`, which a zip brings with it, else the host's.
    private ArtifactServedFile? Library(DesktopArtifactView view, string path)
    {
        if (!LibraryPath().IsMatch(path)) return null;
        if (ArtifactContent.Resolve(view.Folder, "vendor/" + path) is { } carried) return carried;
        if (_vendorRoot is null) return null;
        // The set of the host is a folder of the application: a path is safe, and stays under it.
        var full = Path.GetFullPath(Path.Combine(_vendorRoot, path.Replace('/', Path.DirectorySeparatorChar)));
        return ArtifactPath.IsSafe(path) && full.StartsWith(_vendorRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) && System.IO.File.Exists(full)
            ? new(path, full, ArtifactContent.ContentTypeOf(path), IsDocument: false)
            : null;
    }

    private NeoResourceResponse File(DesktopArtifactView view, ArtifactServedFile file, bool head)
    {
        try
        {
            if (head) return Answer(view, default, file.ContentType);
            var bytes = System.IO.File.ReadAllBytes(file.FullPath);
            // The helper of the host is added to a document as it is served, never to its file: by its address from
            // the root of the view, so that a document in a folder of the artifact finds it too.
            if (file.IsDocument && !_helper.IsEmpty) bytes = WithHelper(bytes, $"<script src=\"/v/{view.Token}/{HelperPath}\"></script>");
            return Answer(view, bytes, file.ContentType);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Puts the script of the host in a document, before every script of the page: what goes wrong while the page
    /// starts is then heard. It goes after the opening of <c>head</c>, else after the one of <c>html</c>, else after
    /// the doctype (nothing comes before a doctype, or the page is drawn as an old one), else first.
    /// </summary>
    /// <param name="document">The bytes of the document.</param>
    /// <param name="tag">The tag of the script.</param>
    /// <returns>The document with the tag in it.</returns>
    internal static byte[] WithHelper(byte[] document, string tag)
    {
        // The start of the document, one character for each byte: the tags that are looked for are ASCII in every
        // encoding a page is written in, and a place found in this text is the same place in the bytes.
        var start = Encoding.Latin1.GetString(document, 0, Math.Min(document.Length, 16 * 1024));
        var at = (DocumentOpening().Match(start) is { Success: true } head ? head : DocumentType().Match(start)) is { Success: true } found ? found.Index + found.Length : 0;
        var insert = Encoding.ASCII.GetBytes(at == 0 ? tag + "\n" : "\n" + tag);
        return [.. document.AsSpan(0, at), .. insert, .. document.AsSpan(at)];
    }

    private static NeoResourceResponse Answer(DesktopArtifactView view, ReadOnlyMemory<byte> bytes, string contentType)
        => NeoResourceResponse.FromBytes(bytes, contentType, view.Headers);

    private static NeoResourceResponse NotFound() => NeoResourceResponse.Empty(404, "Not Found");

    private void Add(DesktopArtifactView view)
    {
        _views[view.Token] = view;
        _order.Enqueue(view.Token);
        while (_views.Count > MaximumViews && _order.TryDequeue(out var oldest)) _views.Remove(oldest);
    }

    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    [GeneratedRegex("^/v/([0-9a-f]{32})/(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ViewPath();

    // The opening of `head`, or of `html` when there is no `head` after it: the first of the two that a document has
    // where its first script can be. And its doctype.
    [GeneratedRegex(@"<head(\s[^>]*)?>|<html(\s[^>]*)?>(?![\s\S]*<head[\s>])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DocumentOpening();

    [GeneratedRegex(@"^\s*<!doctype[^>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DocumentType();

    // `<name>@<major>/<file>`: a library by its name and its major version, then a file of it.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}@[0-9]{1,4}/.+$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex LibraryPath();
}

/// <summary>An open view of an artifact.</summary>
/// <param name="Token">The token that names it, in the address of its documents.</param>
/// <param name="Origin">The host of its origin: one per copy of an artifact, in this profile.</param>
/// <param name="Folder">The folder of the copy.</param>
/// <param name="Headers">The headers every answer to it carries.</param>
internal sealed record DesktopArtifactView(string Token, string Origin, string Folder, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>Gets the address its documents are under: a navigation of its frame that leaves it leaves the artifact.</summary>
    internal string Prefix => $"{DesktopArtifactViews.Scheme}://{Origin}/v/{Token}/";

    /// <summary>Gets the address of a document of the artifact.</summary>
    /// <param name="path">The path of the document inside the artifact, with forward slashes; empty for its index document.</param>
    /// <returns>The address.</returns>
    internal string UrlOf(string path) => Prefix + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
