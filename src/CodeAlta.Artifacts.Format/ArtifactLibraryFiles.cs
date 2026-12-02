using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The files of a library a page loads from <see cref="ArtifactContent.LibraryPrefix"/>: a folder
/// <c>&lt;name&gt;@&lt;major&gt;</c>, in the set of the host or in the <c>vendor/</c> of an artifact that carries it.
/// </summary>
public static partial class ArtifactLibraryFiles
{
    /// <summary>The folder of an artifact that holds the libraries it carries.</summary>
    public const string CarriedFolder = "vendor";

    /// <summary>Tells whether a text names a library with its major version, as <c>echarts@6</c>.</summary>
    /// <param name="id">The text.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public static bool IsId(string? id) => id is not null && Id().IsMatch(id);

    /// <summary>Gets the folder of a library an artifact carries.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="id">The library, as <c>echarts@6</c>.</param>
    /// <returns>The folder, which may not exist.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty, or <paramref name="id"/> names no library.</exception>
    public static string CarriedBy(string folder, string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!IsId(id)) throw new ArgumentException("A library is named with its major version, such as `echarts@6`.", nameof(id));
        return Path.Combine(folder, CarriedFolder, id);
    }

    /// <summary>The most files a library holds: a folder with more is not read as one.</summary>
    public const int MaximumFiles = 4096;

    /// <summary>
    /// Tells whether an artifact carries a library: its <c>vendor/&lt;name&gt;@&lt;major&gt;</c> is a folder of the
    /// artifact that holds something. A link is not followed: neither <c>vendor</c> nor the folder of the library.
    /// A library the artifact carries is the artifact's whole: its page loads none of its files from the host.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="id">The library, as <c>echarts@6</c>.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    public static bool IsCarried(string folder, string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!IsId(id) || new DirectoryInfo(Path.Combine(folder, CarriedFolder)) is not { Exists: true, LinkTarget: null }) return false;
        try
        {
            return new DirectoryInfo(CarriedBy(folder, id)) is { Exists: true, LinkTarget: null } library && library.EnumerateFileSystemInfos().Any(static entry => !IsLeftOut(entry));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads the files of a library an artifact carries, with the SHA-256 of each.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="id">The library, as <c>echarts@6</c>.</param>
    /// <returns>The files by their path in the library; null when the artifact does not carry it (<see cref="IsCarried"/>), or carries only links.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="IOException">A file cannot be read.</exception>
    /// <exception cref="InvalidDataException">The folder holds more than <see cref="MaximumFiles"/> files.</exception>
    public static IReadOnlyDictionary<string, string>? ReadCarried(string folder, string id) => IsCarried(folder, id) ? Read(CarriedBy(folder, id)) : null;

    /// <summary>Reads the files of a library folder, with the SHA-256 of each.</summary>
    /// <param name="folder">The folder of the library.</param>
    /// <returns>The files by their path in the folder, with forward slashes; null when the folder is not there or holds no file. A link is no file of a library.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="IOException">A file cannot be read.</exception>
    /// <exception cref="InvalidDataException">The folder holds more than <see cref="MaximumFiles"/> files.</exception>
    public static IReadOnlyDictionary<string, string>? Read(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var root = new DirectoryInfo(folder);
        if (!root.Exists || root.LinkTarget is not null) return null;
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(root, string.Empty);
        return files.Count == 0 ? null : files;

        void Walk(DirectoryInfo directory, string prefix)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (IsLeftOut(entry)) continue;
                if (entry is DirectoryInfo inner) Walk(inner, prefix + entry.Name + "/");
                else
                {
                    if (files.Count >= MaximumFiles) throw new InvalidDataException($"A library holds at most {MaximumFiles} files: '{folder}' is not read as one.");
                    using var file = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    files[prefix + entry.Name] = Convert.ToHexStringLower(SHA256.HashData(file));
                }
            }
        }
    }

    /// <summary>
    /// Computes the SHA-256 of a library: of the path and of the hash of each of its files. Two folders with the same
    /// files have the same one, and a change of a file, of its name or of its place changes it.
    /// </summary>
    /// <param name="files">The files by their path, with the SHA-256 of each in hexadecimal.</param>
    /// <returns>The hash, in lowercase hexadecimal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="files"/> is null.</exception>
    /// <exception cref="FormatException">A hash is not hexadecimal.</exception>
    public static string Digest(IReadOnlyDictionary<string, string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, sha256) in files.OrderBy(static file => file.Key, StringComparer.Ordinal))
        {
            // The length of the path before it: no two lists of files give the same bytes.
            var name = Encoding.UTF8.GetBytes(path);
            hash.AppendData(Encoding.UTF8.GetBytes(name.Length + ":"));
            hash.AppendData(name);
            hash.AppendData(Convert.FromHexString(sha256));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // What is no file of a library: a link, and what a system or a tool leaves in a folder (a name that starts with a
    // dot, `Thumbs.db`, `desktop.ini`), which an artifact does not carry either.
    private static bool IsLeftOut(FileSystemInfo entry)
        => entry.LinkTarget is not null || entry.Name.StartsWith('.') || entry.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}@[0-9]{1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex Id();
}
