using System.Collections.Frozen;
using System.Text.RegularExpressions;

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
/// key, a file a build or an agent reads); and anything a link reaches outside the folder.
/// </remarks>
public static partial class ArtifactContent
{
    /// <summary>The document a folder is served as.</summary>
    public const string IndexDocument = "index.html";

    /// <summary>The path a page loads a library of its host from, under the root of its view: <c>_codealta/lib/&lt;name&gt;@&lt;major&gt;/&lt;file&gt;</c>.</summary>
    public const string LibraryPrefix = ArtifactPath.HostPrefix + "/lib/";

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
    public static ArtifactServedFile? Resolve(string folder, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(path);
        var relative = path.Length == 0 ? IndexDocument : path[^1] == '/' ? path + IndexDocument : path;
        try
        {
            // The review is where the manifest says it is.
            var review = ArtifactArchive.ReviewFolderOf(System.IO.Path.GetFullPath(folder));
            if (!IsServed(relative, review)) return null;
            var full = ArtifactPath.Combine(folder, relative);
            if (Directory.Exists(full))
            {
                relative += "/" + IndexDocument;
                if (!IsServed(relative, review)) return null;
                full = ArtifactPath.Combine(folder, relative);
            }

            if (!File.Exists(full)) return null;
            var type = ContentTypeOf(relative);
            return new(relative, full, type, type.StartsWith("text/html", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A link that leaves the folder, or a file that cannot be reached: there is no such file for a page.
            return null;
        }
    }

    // Whether a path inside an artifact is one a page may load, when there is a file there.
    private static bool IsServed(string path, string reviewFolder)
        => ArtifactPath.IsSafe(path)
            && !path.Equals(ArtifactPath.SourceFileName, StringComparison.OrdinalIgnoreCase)
            && !IsUnderOrIs(path, ArtifactTrust.PluginFolder)
            && !IsUnderOrIs(path, reviewFolder)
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
        if (Resolve(folder, "vendor/" + path) is { } carried) return carried;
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
