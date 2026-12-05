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

    /// <summary>The most frozen audience snapshots open at once.</summary>
    internal const int MaximumAudienceSnapshots = 16;

    /// <summary>Maximum retained in-memory bytes for one frozen audience snapshot (32 MiB).</summary>
    internal const long MaximumAudienceShowBytes = 32L * 1024 * 1024;

    /// <summary>Maximum retained in-memory bytes across all active frozen audience snapshots (128 MiB).</summary>
    internal const long MaximumAudienceTotalBytes = 128L * 1024 * 1024;

    private const string HelperPath = ArtifactPath.HostPrefix + "/helper.js";
    private const string HelperResource = "CodeAlta.Desktop.Artifacts.artifactHelper.js";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DesktopArtifactView> _views = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, DesktopAudienceSnapshot> _audienceSnapshots = new(StringComparer.Ordinal);
    private readonly Queue<string> _audienceOrder = new();
    private long _audienceTotalBytes;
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
    internal DesktopArtifactView Open(string folder, IReadOnlyList<string> trustedOrigins) => Open(folder, trustedOrigins, ofProject: false, shownHash: null);

    /// <summary>Opens a view of an artifact, and keeps with it what it was opened on.</summary>
    /// <param name="folder">The folder of the copy of the artifact.</param>
    /// <param name="trustedOrigins">The network origins the page may reach in this view.</param>
    /// <param name="ofProject">Whether the copy was found to be a folder of a project.</param>
    /// <param name="shownHash">The hash of what a trust of the copy covers, as the view shows it to the person; null when nothing of it needs trust.</param>
    /// <returns>The open view.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty, or a value of <paramref name="trustedOrigins"/> is not an origin.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="trustedOrigins"/> is null.</exception>
    internal DesktopArtifactView Open(string folder, IReadOnlyList<string> trustedOrigins, bool ofProject, string? shownHash)
        => Open(folder, trustedOrigins, ofProject, shownHash, fromOutside: false, revision: null);

    /// <summary>Opens a view of an artifact, and keeps with it what it was opened on and where its copy came from.</summary>
    /// <param name="folder">The folder of the copy of the artifact.</param>
    /// <param name="trustedOrigins">The network origins the page may reach in this view.</param>
    /// <param name="ofProject">Whether the copy was found to be a folder of a project.</param>
    /// <param name="shownHash">The hash of what a trust of the copy covers, as the view shows it to the person; null when nothing of it needs trust.</param>
    /// <param name="fromOutside">Whether the copy came from outside the projects (<see cref="ArtifactPlace.FromOutside"/>).</param>
    /// <param name="revision">The revision of the artifact when the view opened; null when not known.</param>
    /// <returns>The open view.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty, or a value of <paramref name="trustedOrigins"/> is not an origin.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="trustedOrigins"/> is null.</exception>
    internal DesktopArtifactView Open(string folder, IReadOnlyList<string> trustedOrigins, bool ofProject, string? shownHash, bool fromOutside, string? revision)
        => Open(folder, trustedOrigins, ofProject, shownHash, fromOutside, revision, space: null);

    /// <summary>Opens a view of an artifact for the window of a space.</summary>
    /// <param name="folder">The folder of the copy of the artifact.</param>
    /// <param name="trustedOrigins">The network origins the page may reach in this view.</param>
    /// <param name="ofProject">Whether the copy was found to be a folder of a project.</param>
    /// <param name="shownHash">The hash of what a trust of the copy covers, as the view shows it to the person; null when nothing of it needs trust.</param>
    /// <param name="fromOutside">Whether the copy came from outside the projects (<see cref="ArtifactPlace.FromOutside"/>).</param>
    /// <param name="revision">The revision of the artifact when the view opened; null when not known.</param>
    /// <param name="space">The space the window that asks shows; null when it says none.</param>
    /// <returns>The open view.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty, or a value of <paramref name="trustedOrigins"/> is not an origin.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="trustedOrigins"/> is null.</exception>
    internal DesktopArtifactView Open(string folder, IReadOnlyList<string> trustedOrigins, bool ofProject, string? shownHash, bool fromOutside, string? revision, string? space)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(trustedOrigins);
        var full = Path.GetFullPath(folder);
        var opened = new DesktopArtifactView(NewToken(), ArtifactOrigin.Compute(_profileSecret().Span, full), full,
            ArtifactResponsePolicy.Build(trustedOrigins, FrameAncestor), ofProject, shownHash) { FromOutside = fromOutside, Revision = revision, Space = space };
        lock (_gate) Add(opened);
        return opened;
    }

    /// <summary>
    /// Opens a view of a plain document of a project, which is no artifact: the files of its folder are served as those
    /// of an artifact are, its page reaches no network, and its origin is the one of that document alone.
    /// </summary>
    /// <param name="folder">The folder of the document.</param>
    /// <param name="document">The name of the document in that folder.</param>
    /// <returns>The open view.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> or <paramref name="document"/> is empty.</exception>
    internal DesktopArtifactView OpenDocument(string folder, string document)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(document);
        var full = Path.GetFullPath(folder);
        var opened = new DesktopArtifactView(NewToken(), ArtifactOrigin.Compute(_profileSecret().Span, Path.Combine(full, document)), full,
            ArtifactResponsePolicy.Build([], FrameAncestor), OfProject: true) { Document = document, PhysicalFolder = CodeAlta.Core.IO.PhysicalPath.Resolve(full) };
        lock (_gate) Add(opened);
        return opened;
    }

    /// <summary>
    /// Closes every view of a folder: what the artifact is trusted with changed, and no document that was opened on
    /// what it was before is served anything more.
    /// </summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <returns>How many views were closed.</returns>
    internal int CloseFolder(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        // The copy, by whichever path a view was opened on it: one folder is named many ways (through a link, in
        // another case of its letters where the volume does not tell them apart), and what it is trusted with is kept
        // for the folder, not for a way of naming it.
        var copy = CopyOf(folder);
        lock (_gate)
        {
            var tokens = _views.Values.Where(view => CopyNames.Equals(CopyOf(view.Folder), copy)).Select(static view => view.Token).ToArray();
            foreach (var token in tokens)
            {
                _views.Remove(token);
                RevokeAudienceSnapshotsForOwnerLocked(token);
            }
            RevokeAudienceSnapshotsForFolderLocked(copy);
            return tokens.Length;
        }
    }

    /// <summary>Gives what names a copy whatever path it is reached by: its folder through its links, as it is stored.</summary>
    /// <param name="folder">A path of the copy.</param>
    /// <returns>The name, compared with <see cref="CopyNames"/>.</returns>
    internal static string CopyOf(string folder) => CodeAlta.Core.IO.PhysicalPath.Canonical(folder);

    /// <summary>Gets how two names of copies are compared: without the case of letters where most volumes do not tell them apart.</summary>
    internal static StringComparer CopyNames { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Gets an open view by its token, or null.</summary>
    internal DesktopArtifactView? Find(string? token)
    {
        if (token is null) return null;
        lock (_gate) return _views.GetValueOrDefault(token);
    }

    /// <summary>
    /// Atomically publishes a frozen, allowlisted audience-only presentation snapshot on
    /// <c>artifact://&lt;origin&gt;/p/&lt;token&gt;/</c> only while <paramref name="ownerViewToken"/> is still live.
    /// Transfers ownership of <paramref name="allowlistedFiles"/> byte arrays without duplicating them, enforces
    /// per-show and total retained-byte budgets, injects ZERO Desktop helper script, and never reads from disk.
    /// </summary>
    internal DesktopAudienceSnapshot? TryOpenAudienceSnapshot(
        string ownerViewToken,
        string folder,
        string revision,
        Dictionary<string, (byte[] Bytes, string ContentType)> allowlistedFiles)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerViewToken);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(allowlistedFiles);
        var full = Path.GetFullPath(folder);
        var folderCopy = CopyOf(full);
        var frozen = new Dictionary<string, (byte[] Bytes, string ContentType)>(allowlistedFiles.Count, StringComparer.Ordinal);
        long totalBytes = 0;
        foreach (var (rel, entry) in allowlistedFiles)
        {
            if (!ArtifactPath.IsSafe(rel)) continue;
            totalBytes += entry.Bytes.LongLength;
            if (totalBytes > MaximumAudienceShowBytes)
                throw new InvalidDataException($"Presentation snapshot exceeds the {MaximumAudienceShowBytes / (1024 * 1024)} MiB in-memory budget.");
            frozen[rel] = entry;
        }

        var token = NewToken();
        var origin = ArtifactOrigin.Compute(_profileSecret().Span, full);
        var headers = BuildAudienceHeaders(origin, token);
        var snapshot = new DesktopAudienceSnapshot(
            Token: token,
            OwnerViewToken: ownerViewToken,
            FolderCopy: folderCopy,
            Origin: origin,
            Revision: revision,
            TotalBytes: totalBytes,
            Headers: headers,
            Files: frozen);

        lock (_gate)
        {
            // Refuse to publish if the owning artifact view was closed or evicted while compiling.
            if (!_views.ContainsKey(ownerViewToken))
                return null;

            _audienceSnapshots[snapshot.Token] = snapshot;
            _audienceOrder.Enqueue(snapshot.Token);
            _audienceTotalBytes += totalBytes;

            while ((_audienceSnapshots.Count > MaximumAudienceSnapshots || _audienceTotalBytes > MaximumAudienceTotalBytes)
                   && _audienceOrder.TryDequeue(out var oldest))
            {
                if (oldest == snapshot.Token)
                {
                    _audienceOrder.Enqueue(oldest);
                    break;
                }

                if (_audienceSnapshots.Remove(oldest, out var evicted))
                    _audienceTotalBytes = Math.Max(0, _audienceTotalBytes - evicted.TotalBytes);
            }

            PruneAudienceOrderLocked();
        }

        return snapshot;
    }

    /// <summary>Closes a frozen audience snapshot so its URL immediately returns 404.</summary>
    internal bool CloseAudienceSnapshot(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        lock (_gate)
        {
            if (!_audienceSnapshots.Remove(token, out var removed)) return false;
            _audienceTotalBytes = Math.Max(0, _audienceTotalBytes - removed.TotalBytes);
            PruneAudienceOrderLocked();
            return true;
        }
    }

    /// <summary>Gets the number of active frozen audience snapshots.</summary>
    internal int AudienceSnapshotCount { get { lock (_gate) return _audienceSnapshots.Count; } }

    /// <summary>Gets total retained in-memory bytes across active frozen audience snapshots.</summary>
    internal long AudienceSnapshotTotalBytes { get { lock (_gate) return _audienceTotalBytes; } }

    private void RevokeAudienceSnapshotsForOwnerLocked(string ownerViewToken)
    {
        var doomed = _audienceSnapshots.Values
            .Where(s => string.Equals(s.OwnerViewToken, ownerViewToken, StringComparison.Ordinal))
            .Select(static s => s.Token)
            .ToArray();
        foreach (var id in doomed)
        {
            if (_audienceSnapshots.Remove(id, out var removed))
                _audienceTotalBytes = Math.Max(0, _audienceTotalBytes - removed.TotalBytes);
        }

        if (doomed.Length > 0) PruneAudienceOrderLocked();
    }

    private void RevokeAudienceSnapshotsForFolderLocked(string folderCopy)
    {
        var doomed = _audienceSnapshots.Values
            .Where(s => CopyNames.Equals(s.FolderCopy, folderCopy))
            .Select(static s => s.Token)
            .ToArray();
        foreach (var id in doomed)
        {
            if (_audienceSnapshots.Remove(id, out var removed))
                _audienceTotalBytes = Math.Max(0, _audienceTotalBytes - removed.TotalBytes);
        }

        if (doomed.Length > 0) PruneAudienceOrderLocked();
    }

    private void PruneAudienceOrderLocked()
    {
        if (_audienceOrder.Count <= 2 * _audienceSnapshots.Count + 8) return;
        var live = _audienceOrder.Where(_audienceSnapshots.ContainsKey).ToArray();
        _audienceOrder.Clear();
        foreach (var kept in live) _audienceOrder.Enqueue(kept);
    }

    /// <summary>
    /// Builds response headers specifically for the frozen opaque-origin <c>/p/&lt;token&gt;/</c> audience route:
    /// scopes CSP strictly to this show's prefix (never other views on the same artifact origin) and sets
    /// opaque-origin-compatible CORP/CORS so images, fonts, video, and WebGL textures load inside
    /// <c>sandbox="allow-scripts"</c> without <c>allow-same-origin</c>.
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildAudienceHeaders(string origin, string token)
    {
        var showPrefix = $"{Scheme}://{origin}/p/{token}/";
        var csp = string.Join("; ",
            "default-src 'none'",
            $"script-src 'unsafe-inline' {showPrefix}{ArtifactContent.HostLibraryPrefix}",
            $"style-src 'unsafe-inline' {showPrefix}",
            $"img-src {showPrefix} data: blob:",
            $"font-src {showPrefix} data:",
            $"media-src {showPrefix} data: blob:",
            "connect-src 'none'",
            "worker-src 'none'",
            "child-src 'none'",
            "frame-src 'none'",
            "object-src 'none'",
            $"base-uri {showPrefix}",
            "form-action 'none'",
            $"frame-ancestors {FrameAncestor}",
            "sandbox allow-scripts");

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Security-Policy"] = csp,
            ["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), display-capture=(), usb=(), hid=(), serial=(), bluetooth=(), midi=(), payment=(), clipboard-read=(), clipboard-write=()",
            ["X-Content-Type-Options"] = "nosniff",
            ["Referrer-Policy"] = "no-referrer",
            ["Cross-Origin-Opener-Policy"] = "same-origin",
            ["Cross-Origin-Resource-Policy"] = "cross-origin",
            ["Access-Control-Allow-Origin"] = "*",
            ["Vary"] = "Origin",
            ["X-DNS-Prefetch-Control"] = "off",
            ["Cache-Control"] = "no-store",
        };
    }

    /// <summary>Gets an open frozen audience snapshot by its token, or null.</summary>
    internal DesktopAudienceSnapshot? FindAudienceSnapshot(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        lock (_gate) return _audienceSnapshots.GetValueOrDefault(token);
    }

    /// <summary>Tells whether an address is one of a document under the token of an open view or frozen audience snapshot.</summary>
    /// <param name="uri">The address a frame goes to.</param>
    /// <returns>Whether a frame that shows an artifact may go there: it stays in the view it shows, or in another open one.</returns>
    internal bool IsOfOpenView(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return AudienceOf(uri, out _) is not null || ViewOf(uri, out _) is not null;
    }

    private DesktopAudienceSnapshot? AudienceOf(Uri uri, out string rest)
    {
        rest = string.Empty;
        if (!uri.IsAbsoluteUri || uri.Scheme != Scheme || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort
            || AudiencePath().Match(uri.AbsolutePath) is not { Success: true } match
            || FindAudienceSnapshot(match.Groups[1].Value) is not { } snapshot
            || !string.Equals(uri.Host, snapshot.Origin, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        rest = match.Groups[2].Value;
        return snapshot;
    }

    // The open view an address is of, and what follows its token: the scheme of the views, the origin of that view
    // exactly (its host, no port, nobody's name), and its token. One rule for where a frame goes and for what is served.
    private DesktopArtifactView? ViewOf(Uri uri, out string rest)
    {
        rest = string.Empty;
        if (!uri.IsAbsoluteUri || uri.Scheme != Scheme || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort
            || ViewPath().Match(uri.AbsolutePath) is not { Success: true } match
            || Find(match.Groups[1].Value) is not { } view || !string.Equals(uri.Host, view.Origin, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        rest = match.Groups[2].Value;
        return view;
    }

    /// <summary>Closes a view: its files are no longer served.</summary>
    /// <returns>Whether the view was open.</returns>
    internal bool Close(string? token)
    {
        if (token is null) return false;
        lock (_gate)
        {
            if (!_views.Remove(token)) return false;
            RevokeAudienceSnapshotsForOwnerLocked(token);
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
        if (!head && !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)) return NotFound();

        // Frozen audience-only route (`/p/<showToken>/...`): serves ONLY allowlisted in-memory files, ZERO helper injection, ZERO disk reads.
        if (AudienceOf(request.Uri, out var audienceRest) is { } audience)
        {
            string audiencePath;
            try { audiencePath = Uri.UnescapeDataString(audienceRest); }
            catch (UriFormatException) { return NotFound(); }
            if (string.IsNullOrEmpty(audiencePath)) audiencePath = ArtifactContent.IndexDocument;
            if (audiencePath.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal))
            {
                if (ArtifactContent.ResolveHostLibrary(audiencePath[ArtifactContent.HostLibraryPrefix.Length..], _vendorRoot) is not { } libFile)
                    return NotFound();
                if (head) return NeoResourceResponse.FromBytes(default, libFile.ContentType, audience.Headers);
                if (ArtifactContent.Read(_vendorRoot!, libFile) is not { } libBytes) return NotFound();
                return NeoResourceResponse.FromBytes(libBytes, libFile.ContentType, audience.Headers);
            }
            if (!ArtifactPath.IsSafe(audiencePath) || !audience.Files.TryGetValue(audiencePath, out var frozenFile))
                return NotFound();
            return NeoResourceResponse.FromBytes(head ? default : frozenFile.Bytes, frozenFile.ContentType, audience.Headers);
        }

        if (ViewOf(request.Uri, out var rest) is not { } view) return NotFound();
        // The folder of a plain document was found to be one of a project when the view opened: one that leads
        // elsewhere since (it, or a folder above it, became a link) is not the folder that was opened.
        if (view.PhysicalFolder is { } opened && !StillAt(view.Folder, opened)) return NotFound();
        string path;
        try
        {
            path = Uri.UnescapeDataString(rest);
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

        if (path.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal))
        {
            return ArtifactContent.ResolveHostLibrary(path[ArtifactContent.HostLibraryPrefix.Length..], _vendorRoot) is { } own ? File(view, own, head) : NotFound();
        }

        if (path.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal))
        {
            // A plain document carries no library: the set of the host is what there is.
            var asked = path[ArtifactContent.LibraryPrefix.Length..];
            return (view.Document is null ? ArtifactContent.ResolveLibrary(view.Folder, asked, _vendorRoot) : ArtifactContent.ResolveHostLibrary(asked, _vendorRoot)) is { } library
                ? File(view, library, head) : NotFound();
        }

        // A frame that goes to a Markdown file shows it as a page; a script that reads one gets its text.
        var shown = ArtifactMarkdownPage.IsShown(path, request.Kind == NeoResourceKind.Document ? "text/html" : request.Headers.GetValueOrDefault("Accept"));
        if (ArtifactContent.Resolve(view.Folder, path, plain: view.Document is not null) is not { } file) return NotFound();
        // A text too large to be a page is given as the text it is.
        return File(view, file, head, shown && new FileInfo(file.FullPath) is { Exists: true, Length: <= ArtifactMarkdownPage.MaximumBytes });
    }

    private NeoResourceResponse File(DesktopArtifactView view, ArtifactServedFile file, bool head, bool shown = false)
    {
        try
        {
            if (shown) file = file with { ContentType = ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument), IsDocument = true };
            if (head) return Answer(view, default, file.ContentType);
            if (ArtifactContent.Read(view.Folder, file) is not { } bytes) return NotFound();
            if (shown)
            {
                // The file grew since it was measured: it is the text it is.
                if (bytes.Length > ArtifactMarkdownPage.MaximumBytes) return NotFound();
                bytes = ArtifactMarkdownPage.Build(bytes, Path.GetFileName(file.Path), $"/v/{view.Token}/{ArtifactContent.HostLibraryPrefix}");
            }

            // The helper of the host is added to a document as it is served, never to its file: by its address from
            // the root of the view, so that a document in a folder of the artifact finds it too.
            if (file.IsDocument && !_helper.IsEmpty) bytes = WithHelper(bytes, $"<script src=\"/v/{view.Token}/{HelperPath}\"></script>");
            return Answer(view, bytes, file.ContentType);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A file that cannot be read, or a document too large for an answer of the window once the host added to it.
            return NotFound();
        }
    }

    /// <summary>
    /// Puts the script of the host in a document, before every script of the page: what goes wrong while the page
    /// starts is then heard. It goes after the opening of <c>head</c>, else after the one of <c>html</c>, else after
    /// the doctype (nothing comes before a doctype, or the page is drawn as an old one), else first; and before
    /// anything else a document starts with, such as a script written before its <c>head</c>.
    /// </summary>
    /// <param name="document">The bytes of the document.</param>
    /// <param name="tag">The tag of the script.</param>
    /// <returns>The document with the tag in it.</returns>
    internal static byte[] WithHelper(byte[] document, string tag)
    {
        // The start of the document, one character for each byte: the tags that are looked for are ASCII in every
        // encoding a page is written in, and a place found in this text is the same place in the bytes.
        var start = Encoding.Latin1.GetString(document, 0, Math.Min(document.Length, 16 * 1024)).AsSpan();
        // The mark of UTF-8 stays first: after it, a document starts as one without it does.
        var first = document.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var at = first;
        for (var position = first; position < start.Length;)
        {
            if (start[position] is ' ' or '\t' or '\n' or '\r' or '\f')
            {
                position++;
                continue;
            }

            var rest = start[position..];
            // A comment is no markup: a tag written in one opens nothing, and a script put there would not run.
            if (rest.StartsWith("<!--", StringComparison.Ordinal))
            {
                var closed = rest.IndexOf("-->", StringComparison.Ordinal);
                if (closed < 0) break;
                position += closed + 3;
                continue;
            }

            // The doctype, `html` and `head` are what a document may open with; the script goes after the last of them
            // that this one has, and anything else is where the page starts.
            var doctype = Opens(rest, "<!doctype");
            var head = !doctype && Opens(rest, "<head");
            if (!doctype && !head && !Opens(rest, "<html")) break;
            var end = doctype ? rest.IndexOf('>') : TagEnd(rest);
            if (end < 0) break;
            at = position += end + 1;
            if (head) break;
        }

        var insert = Encoding.ASCII.GetBytes(at == first ? tag + "\n" : "\n" + tag);
        return [.. document.AsSpan(0, at), .. insert, .. document.AsSpan(at)];
    }

    // Whether a text starts with the opening of a tag of this name, whatever the case of its letters.
    private static bool Opens(ReadOnlySpan<char> text, string opening)
        => text.Length > opening.Length && text.StartsWith(opening, StringComparison.OrdinalIgnoreCase) && text[opening.Length] is ' ' or '\t' or '\n' or '\r' or '\f' or '/' or '>';

    // The place of the `>` that ends a tag: one written in the quoted value of an attribute ends nothing.
    private static int TagEnd(ReadOnlySpan<char> tag)
    {
        var value = false;
        for (var index = 1; index < tag.Length; index++)
        {
            var character = tag[index];
            if (character == '>') return index;
            if (value && character is '"' or '\'')
            {
                var closing = tag[(index + 1)..].IndexOf(character);
                if (closing < 0) return -1;
                index += closing + 1;
                value = false;
            }
            else if (character == '=')
            {
                value = true;
            }
            else if (character is not (' ' or '\t' or '\n' or '\r' or '\f'))
            {
                value = false;
            }
        }

        return -1;
    }

    private static bool StillAt(string folder, string physical)
    {
        try
        {
            return string.Equals(CodeAlta.Core.IO.PhysicalPath.Resolve(folder), physical, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static NeoResourceResponse Answer(DesktopArtifactView view, ReadOnlyMemory<byte> bytes, string contentType)
        => NeoResourceResponse.FromBytes(bytes, contentType, view.Headers);

    private static NeoResourceResponse NotFound() => NeoResourceResponse.Empty(404, "Not Found");

    private void Add(DesktopArtifactView view)
    {
        _views[view.Token] = view;
        _order.Enqueue(view.Token);
        while (_views.Count > MaximumViews && _order.TryDequeue(out var oldest))
        {
            if (_views.Remove(oldest))
                RevokeAudienceSnapshotsForOwnerLocked(oldest);
        }
    }

    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    [GeneratedRegex("^/v/([0-9a-f]{32})/(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ViewPath();

    [GeneratedRegex("^/p/([0-9a-f]{32})/(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex AudiencePath();
}

/// <summary>A frozen, allowlisted audience-only presentation snapshot served without Desktop helper injection or disk access.</summary>
internal sealed record DesktopAudienceSnapshot(
    string Token,
    string OwnerViewToken,
    string FolderCopy,
    string Origin,
    string Revision,
    long TotalBytes,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, (byte[] Bytes, string ContentType)> Files)
{
    /// <summary>Gets the root prefix of this frozen audience snapshot.</summary>
    internal string Prefix => $"{DesktopArtifactViews.Scheme}://{Origin}/p/{Token}/";

    /// <summary>Gets the URL of <c>index.html</c> inside this frozen audience snapshot.</summary>
    internal string IndexUrl => Prefix + ArtifactContent.IndexDocument;
}

/// <summary>An open view of an artifact.</summary>
/// <param name="Token">The token that names it, in the address of its documents.</param>
/// <param name="Origin">The host of its origin: one per copy of an artifact, in this profile.</param>
/// <param name="Folder">The folder of the copy.</param>
/// <param name="Headers">The headers every answer to it carries.</param>
/// <param name="OfProject">Whether the copy was found to be a folder of a project when the view opened.</param>
/// <param name="ShownHash">The hash of what a trust of the copy covers, as the view showed it to the person; null when nothing of it needs trust.</param>
internal sealed record DesktopArtifactView(string Token, string Origin, string Folder, IReadOnlyDictionary<string, string> Headers, bool OfProject = false, string? ShownHash = null)
{
    /// <summary>Gets a value indicating whether the copy came from outside the projects when the view opened: nothing its content says is passed on.</summary>
    internal bool FromOutside { get; init; }

    /// <summary>Gets the revision of the artifact when the view opened; null when not known.</summary>
    internal string? Revision { get; init; }

    /// <summary>
    /// Gets the space the window showed when it opened the view; null when it said none. What the plugins bring for
    /// the artifact (its type, the stores, the formats) is what they bring to that space.
    /// </summary>
    internal string? Space { get; init; }

    /// <summary>
    /// Gets the name of the document the view is of, when it shows a plain document of a project and no artifact: its
    /// folder has no manifest, no review and nothing to trust, export or save. Null for the view of an artifact.
    /// </summary>
    internal string? Document { get; init; }

    /// <summary>Gets where the folder of a plain document really was when the view opened, every link followed; null for the view of an artifact.</summary>
    internal string? PhysicalFolder { get; init; }

    /// <summary>Gets the address its documents are under: a navigation of its frame that leaves it leaves the artifact.</summary>
    internal string Prefix => $"{DesktopArtifactViews.Scheme}://{Origin}/v/{Token}/";

    /// <summary>Gets the address of a document of the artifact.</summary>
    /// <param name="path">The path of the document inside the artifact, with forward slashes; empty for its index document.</param>
    /// <returns>The address.</returns>
    internal string UrlOf(string path) => Prefix + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
