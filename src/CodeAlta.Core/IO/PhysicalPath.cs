namespace CodeAlta.Core.IO;

/// <summary>
/// The path the system reaches through a path: every link along it (a symbolic link, a junction) replaced by what it
/// points to, as far as the path exists. Two paths that name the same folder through links have the same physical path.
/// </summary>
public static class PhysicalPath
{
    // The most links one path is followed through.
    private const int MaximumLinks = 40;

    /// <summary>
    /// Resolves the links along a full path, as far as it exists: what follows is kept as it is written. The target of a
    /// link is resolved again, for the links above it.
    /// </summary>
    /// <param name="fullPath">A full path.</param>
    /// <returns>The path with its links resolved.</returns>
    /// <exception cref="IOException">The path goes through too many links, or a folder could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A folder could not be read.</exception>
    public static string Resolve(string fullPath) => Resolve(fullPath, 0);

    /// <summary>
    /// Gives the one spelling of a path: full, through its links (<see cref="Resolve(string)"/>) and with each name as its
    /// folder stores it (<see cref="AsStored"/>). One folder has one such path, by whichever path it is named, and two
    /// folders of a volume that tells the case of letters apart have two. A path that cannot be followed is kept as it
    /// is written.
    /// </summary>
    /// <param name="path">A path.</param>
    /// <returns>The path, without a separator at its end.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or empty.</exception>
    public static string Canonical(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            full = Path.TrimEndingDirectorySeparator(Resolve(full));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A path that cannot be followed is kept as it is written.
        }

        return AsStored(full);
    }

    private static string Resolve(string fullPath, int links)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return fullPath;
        var current = root;
        var segments = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            var next = Path.Combine(current, segments[index]);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!info.Exists && info.LinkTarget is null)
            {
                // Nothing further exists: the rest is created as written.
                return Path.Combine([next, .. segments[(index + 1)..]]);
            }

            // The short name Windows may give a folder (`ALTA~1` for `.alta`) is the folder under its own name.
            if (OperatingSystem.IsWindows() && segments[index].Contains('~')
                && new DirectoryInfo(current).EnumerateFileSystemInfos(segments[index]).FirstOrDefault() is { } named)
            {
                next = named.FullName;
                info = named;
            }

            if (info.LinkTarget is not null)
            {
                if (links >= MaximumLinks)
                {
                    throw new IOException("Too many links.");
                }

                // The target as the link names it, from the folder of the link, then resolved as a path of its own.
                var target = Path.GetFullPath(info.LinkTarget, current);
                return Resolve(Path.Combine([target, .. segments[(index + 1)..]]), links + 1);
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// Gets a path as the disk spells it, name by name: one folder has one spelling there, whatever the case or the
    /// composition of the letters it is asked by, and two folders a volume keeps apart stay two. A part of the path
    /// that does not exist, or whose folder cannot be listed, is kept as it is written. A short name of Windows
    /// (<c>ALTA~1</c>) becomes the name it stands for. No link is resolved.
    /// </summary>
    /// <param name="fullPath">A full path.</param>
    /// <returns>The path with each name as its folder stores it, and the letter of a Windows drive in upper case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="fullPath"/> is null.</exception>
    public static string AsStored(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return fullPath;
        var current = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        foreach (var name in fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, Stored(current, name));
        }

        return current;
    }

    private static string Stored(string parent, string name)
    {
        try
        {
            // The short name Windows may give a folder (`ALTA~1` for `.alta`) is the folder under its own name.
            if (OperatingSystem.IsWindows() && name.Contains('~') && new DirectoryInfo(parent).EnumerateFileSystemInfos(name).FirstOrDefault() is { } named) return named.Name;
            string? folded = null;
            var key = Fold(name);
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                var stored = Path.GetFileName(entry);
                if (string.Equals(stored, name, StringComparison.Ordinal)) return stored;
                // Another spelling of the name is the entry only when a single one answers to it, and the system agrees.
                if (Fold(stored) != key) continue;
                if (folded is not null) return name;
                folded = stored;
            }

            return folded is not null && Path.Exists(Path.Combine(parent, name)) ? folded : name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return name;
        }
    }

    private static string Fold(string name) => name.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
}
