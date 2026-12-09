using System.Collections.Frozen;
using System.Text.RegularExpressions;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>A file of an artifact as a view of it is served.</summary>
/// <param name="Path">Its path inside the artifact, with forward slashes.</param>
/// <param name="FullPath">The file on the disk.</param>
/// <param name="ContentType">The type it is served with.</param>
/// <param name="IsDocument">Whether it is an HTML document, which a host may add its helper to.</param>
public sealed record ArtifactServedFile(string Path, string FullPath, string ContentType, bool IsDocument);

/// <summary>
/// What the page of an artifact may load of its own folder. Every host that shows an artifact (the window, the local
/// server of "Open in browser") resolves the files it serves here, so that all of them refuse the same ones.
/// </summary>
/// <remarks>
/// A page gets the files an artifact carries, and none of what the host keeps beside them or what is not for a page:
/// the code under <c>plugin/</c>, which a page must not read before a person trusted it and never needs after; the
/// review; the note of where a copy came from; whatever an artifact may not carry (a name that starts with a dot, a
/// key, a file a build or an agent reads); and anything reached through a link, inside the folder as outside: a link
/// would name the code, or the review, under another name. An artifact whose manifest cannot be read serves nothing:
/// the manifest says where its review is.
/// </remarks>
public static partial class ArtifactContent
{
    /// <summary>The document a folder is served as.</summary>
    public const string IndexDocument = "index.html";

    /// <summary>The path a page loads a library of its host from, under the root of its view: <c>_codealta/lib/&lt;name&gt;@&lt;major&gt;/&lt;file&gt;</c>.</summary>
    public const string LibraryPrefix = ArtifactPath.HostPrefix + "/lib/";

    /// <summary>
    /// The path the pages of the host itself (the page of a Markdown file) load a library from: from the set of the
    /// host only, never from the artifact, so that an artifact does not replace what renders or sanitizes its text.
    /// </summary>
    public const string HostLibraryPrefix = ArtifactPath.HostPrefix + "/host/";

    private static readonly FrozenDictionary<string, string> ContentTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".wasm"] = "application/wasm",
        [".pdf"] = "application/pdf",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Finds the file of an artifact a page asks for.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="path">
    /// The path the page asks for, relative to the artifact, with forward slashes and already decoded. Empty, or the
    /// path of a folder, asks for its <see cref="IndexDocument"/>.
    /// </param>
    /// <returns>The file, or <see langword="null"/> when there is none a page may load at that path.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactServedFile? Resolve(string folder, string path) => Resolve(folder, path, plain: false);

    /// <summary>
    /// Finds the file a page may load, in the folder of an artifact or, when <paramref name="plain"/> is set, in a
    /// folder that holds a plain document and no artifact: such a folder has no manifest, no review and no code of an
    /// artifact, and what a page may load of it is every file with a safe name that is not one kept from pages.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="path">The path the page asks for, inside the folder, with forward slashes.</param>
    /// <param name="plain">Whether the folder is the one of a plain document, not of an artifact.</param>
    /// <returns>The file, or <see langword="null"/> when a page may not load it or it is not there.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactServedFile? Resolve(string folder, string path, bool plain)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(path);
        var relative = path.Length == 0 ? IndexDocument : path[^1] == '/' ? path + IndexDocument : path;
        try
        {
            var root = System.IO.Path.GetFullPath(folder);
            // The review is where the manifest says it is: without a manifest that reads, nothing says where, and nothing is served.
            var review = plain ? null : ReviewOf(root);
            if ((!plain && review is null) || !IsServed(relative, review)) return null;
            var full = ArtifactPath.Combine(root, relative);
            if (Directory.Exists(full))
            {
                relative += "/" + IndexDocument;
                if (!IsServed(relative, review)) return null;
                full = ArtifactPath.Combine(root, relative);
            }

            if (!File.Exists(full) || IsThroughLink(root, relative) || (plain && IsOfAnArtifact(full))) return null;
            // A short name Windows gives a file (`SOURCE~1.JSO` for `.source.json`) is that file: what a page may
            // load is decided on the name the file has.
            if (OperatingSystem.IsWindows() && relative.Contains('~'))
            {
                var stored = System.IO.Path.GetRelativePath(PhysicalPath.AsStored(root), PhysicalPath.AsStored(full)).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                if (!IsServed(stored, review)) return null;
            }

            var type = ContentTypeOf(relative);
            return new(relative, full, type, type.StartsWith("text/html", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A link that leaves the folder, or a file that cannot be reached: there is no such file for a page.
            return null;
        }
    }

    /// <summary>
    /// Reads a file <see cref="Resolve(string, string, bool)"/> or <see cref="ResolveLibrary"/> found, for the answer to a page. The file is
    /// looked at again once it is open: one that became a link, or went under one, since it was found is not read.
    /// </summary>
    /// <param name="folder">The folder of the artifact the file was found for.</param>
    /// <param name="file">The file.</param>
    /// <returns>Its bytes; <see langword="null"/> when it is no longer a file a page may load, or cannot be read.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> is null.</exception>
    public static byte[]? Read(string folder, ArtifactServedFile file) => Read(folder, file, physicalFolder: null);

    // A Fleet preview pins its folder at publication. Verify the handle before reading any bytes,
    // even if the directory entry changed between resolving the path and opening the file.
    internal static byte[]? Read(string folder, ArtifactServedFile file, string? physicalFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumServedBytes) return null;
            var root = System.IO.Path.GetFullPath(folder);
            // A file of the artifact is under its folder and through no link; one of the set of the host is a file of the application.
            if (file.FullPath.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                var relative = System.IO.Path.GetRelativePath(root, file.FullPath);
                if (IsThroughLink(root, relative.Replace(System.IO.Path.DirectorySeparatorChar, '/'))) return null;
                if (physicalFolder is not null)
                {
                    var expected = System.IO.Path.Combine(physicalFolder, relative);
                    var opened = PhysicalPath.PathOf(stream.SafeFileHandle);
                    if (opened is null || (!string.Equals(opened, expected, StringComparison.Ordinal)
                        && !string.Equals(PhysicalPath.AsStored(opened), PhysicalPath.AsStored(expected), StringComparison.Ordinal))) return null;
                }
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The largest file a page is served, in bytes: twice the largest file an artifact carries.</summary>
    public const long MaximumServedBytes = 64L * 1024 * 1024;

    // The folder of the review of an artifact, as its manifest says; null when the manifest cannot be read.
    private static string? ReviewOf(string root)
    {
        var path = System.IO.Path.Combine(root, ArtifactManifest.FileName);
        if (!File.Exists(path) || new FileInfo(path).Length > ArtifactManifest.MaximumBytes) return null;
        if (ArtifactManifestFile.Read(File.ReadAllBytes(path)).Manifest is not { } manifest) return null;
        return manifest.Review?.Path is { } named && ArtifactPath.IsSafe(named) && !named.Contains('/') ? named : "review";
    }

    // Whether a file under the folder of a plain document is in the folder of an artifact, that folder included: an
    // artifact says what a page may load of it, and only its own view serves it.
    private static bool IsOfAnArtifact(string file)
    {
        for (var folder = System.IO.Path.GetDirectoryName(file); folder is not null; folder = System.IO.Path.GetDirectoryName(folder))
        {
            if (File.Exists(System.IO.Path.Combine(folder, ArtifactManifest.FileName))) return true;
        }

        return false;
    }

    // Whether a file of an artifact is reached through a link: a folder on the way, or the file itself.
    private static bool IsThroughLink(string root, string relative)
    {
        var current = root;
        foreach (var name in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = System.IO.Path.Combine(current, name);
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.LinkTarget is not null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint))) return true;
        }

        return false;
    }

    // Whether a path inside an artifact is one a page may load, when there is a file there.
    // Without a review folder, the folder is the one of a plain document: nothing in it is the review or the code of an artifact.
    private static bool IsServed(string path, string? reviewFolder)
        => ArtifactPath.IsSafe(path)
            && (reviewFolder is null
                || (!path.Equals(ArtifactPath.SourceFileName, StringComparison.OrdinalIgnoreCase) && !IsUnderOrIs(path, ArtifactTrust.PluginFolder) && !IsUnderOrIs(path, reviewFolder)))
            && ArtifactPath.ForbiddenReason(path) is null;

    /// <summary>
    /// Finds a library a page asks its host for: the one its artifact carries under <c>vendor/</c>, which a zip brings
    /// with it, else the one of the set of the host.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="path">What follows <see cref="LibraryPrefix"/> in the request: <c>&lt;name&gt;@&lt;major&gt;/&lt;file&gt;</c>.</param>
    /// <param name="hostLibraries">The folder of the set of the host (<c>&lt;name&gt;@&lt;major&gt;/</c> each); null when the host has none.</param>
    /// <returns>The file, or <see langword="null"/> when no such library is there.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactServedFile? ResolveLibrary(string folder, string path, string? hostLibraries)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(path);
        if (!LibraryPath().IsMatch(path) || !ArtifactPath.IsSafe(path)) return null;
        // A library the artifact carries is the artifact's whole: a file it lacks is not taken from the host, so that
        // what shows here is what shows once the artifact is packed and opened elsewhere.
        if (ArtifactLibraryFiles.IsCarried(folder, path[..path.IndexOf('/')])) return Resolve(folder, ArtifactLibraryFiles.CarriedFolder + "/" + path);
        return ResolveHostLibrary(path, hostLibraries);
    }

    /// <summary>
    /// Finds a file of a library in the set of the host, whatever the artifact carries: what the pages of the host
    /// itself load (<see cref="HostLibraryPrefix"/>).
    /// </summary>
    /// <param name="path">What follows the prefix in the request: <c>&lt;name&gt;@&lt;major&gt;/&lt;file&gt;</c>.</param>
    /// <param name="hostLibraries">The folder of the set of the host; null when the host has none.</param>
    /// <returns>The file, or <see langword="null"/> when the host has no such file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ArtifactServedFile? ResolveHostLibrary(string path, string? hostLibraries)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!LibraryPath().IsMatch(path) || !ArtifactPath.IsSafe(path)) return null;
        if (hostLibraries is null) return null;
        // The set of the host is a folder of the application: a safe path stays under it.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostLibraries));
        var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(full) ? new(path, full, ContentTypeOf(path), IsDocument: false) : null;
    }

    // `<name>@<major>/<file>`: a library by its name and its major version, then a file of it.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}@[0-9]{1,4}/.+$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex LibraryPath();

    /// <summary>Gets the type a file is served with, from its extension.</summary>
    /// <param name="path">The path or the name of the file.</param>
    /// <returns>The content type; <c>application/octet-stream</c> for an extension a page does not load as anything else.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static string ContentTypeOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return ContentTypes.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");
    }

    private static bool IsUnderOrIs(string path, string folder)
        => path.Equals(folder, StringComparison.OrdinalIgnoreCase) || ArtifactPath.IsUnder(path, folder);
}
