using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CodeAlta.Core.IO;

/// <summary>
/// The path the system reaches through a path: every link along it (a symbolic link, a junction) replaced by what it
/// points to, as far as the path exists. Two paths that name the same folder through links have the same physical path.
/// </summary>
public static partial class PhysicalPath
{
    // The most links one path is followed through.
    private const int MaximumLinks = 40;

    /// <summary>
    /// Maps a macOS system root alias (<c>/var</c>, <c>/tmp</c>, <c>/etc</c>) to its physical location under
    /// <c>/private</c>. Leaves every other path unchanged so user-created links are never hidden.
    /// </summary>
    /// <param name="fullPath">A full path.</param>
    /// <returns>The path with any macOS system root alias expanded under <c>/private</c>.</returns>
    public static string NormalizeSystemRoot(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        if (!OperatingSystem.IsMacOS()) return fullPath;
        if (fullPath is "/var" or "/tmp" or "/etc" ||
            fullPath.StartsWith("/var/", StringComparison.Ordinal) ||
            fullPath.StartsWith("/tmp/", StringComparison.Ordinal) ||
            fullPath.StartsWith("/etc/", StringComparison.Ordinal))
            return "/private" + fullPath;
        return fullPath;
    }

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
                && TryGetWindowsStoredName(current, segments[index], out var expanded))
            {
                next = Path.Combine(current, expanded);
                info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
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
            if (OperatingSystem.IsWindows() && name.Contains('~') && TryGetWindowsStoredName(parent, name, out var expanded)) return expanded;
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

    // .NET's DirectoryInfo.EnumerateFileSystemInfos matches against long names only and misses Windows 8.3 short names
    // (`SOURCE~1.JSO` for `.source.json`, `ALTA~1` for `.alta`). Win32 FindFirstFileW queries the directory entry
    // directly without following symlinks and returns the stored long name.
    [SupportedOSPlatform("windows")]
    private static unsafe bool TryGetWindowsStoredName(string parent, string name, out string stored)
    {
        stored = name;
        if (name.IndexOfAny(['*', '?']) >= 0) return false;
        var path = Path.Combine(parent, name);
        if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        }

        var handle = FindFirstFileW(path, out var data);
        if (handle == -1) return false;
        _ = FindClose(handle);
        var span = new ReadOnlySpan<char>(data.FileName, 260);
        var length = span.IndexOf('\0');
        var found = new string(length < 0 ? span : span[..length]);
        if (found is "" or "." or "..") return false;
        stored = found;
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct Win32FindData
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileW(string fileName, out Win32FindData findFileData);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);
}
