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
    /// <exception cref="ArgumentException">The path contains a null character.</exception>
    /// <exception cref="IOException">The path goes through too many links, or a folder could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A folder could not be read.</exception>
    public static string Resolve(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        // Win32 would otherwise inspect only the prefix before the first null.
        if (fullPath.Contains('\0')) throw new ArgumentException("The path contains a null character.", nameof(fullPath));
        return Resolve(fullPath, 0, out _);
    }

    /// <summary>
    /// Resolves a single direct child segment beneath an already-resolved physical parent directory.
    /// </summary>
    internal static string ResolveChild(string resolvedParent, string segment, out bool isDirectory)
    {
        if (segment.Contains('\0')) throw new ArgumentException("The name contains a null character.", nameof(segment));
        var next = Path.Combine(resolvedParent, segment);
        if (OperatingSystem.IsWindows())
        {
            var attrs = GetFileAttributesW(ToWindowsPath(next));
            if (attrs == InvalidFileAttributes)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is ErrorFileNotFound or ErrorPathNotFound)
                {
                    isDirectory = false;
                    return next;
                }

                return Resolve(next, 0, out isDirectory);
            }

            if (segment.Contains('~') && TryGetWindowsStoredName(resolvedParent, segment, out var expanded))
            {
                next = Path.Combine(resolvedParent, expanded);
            }

            if ((attrs & FileAttributeReparsePoint) != 0)
            {
                FileSystemInfo info = (attrs & FileAttributeDirectory) != 0 ? new DirectoryInfo(next) : new FileInfo(next);
                if (info.LinkTarget is { } linkTarget)
                {
                    return Resolve(Path.GetFullPath(linkTarget, resolvedParent), 1, out isDirectory);
                }
            }

            isDirectory = (attrs & FileAttributeDirectory) != 0;
            return next;
        }

        var dirExists = Directory.Exists(next);
        FileSystemInfo entry = dirExists ? new DirectoryInfo(next) : new FileInfo(next);
        if (entry.LinkTarget is { } unixLinkTarget)
        {
            return Resolve(Path.GetFullPath(unixLinkTarget, resolvedParent), 1, out isDirectory);
        }

        isDirectory = dirExists;
        return next;
    }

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

    private static string Resolve(string fullPath, int links, out bool isDirectory)
    {
        isDirectory = false;
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return fullPath;
        var current = root;
        var segments = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            isDirectory = Directory.Exists(current);
            return current;
        }

        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            var next = Path.Combine(current, segment);
            if (OperatingSystem.IsWindows())
            {
                var attrs = GetFileAttributesW(ToWindowsPath(next));
                if (attrs == InvalidFileAttributes)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error is ErrorFileNotFound or ErrorPathNotFound)
                    {
                        // Nothing further exists: the rest is created as written.
                        isDirectory = false;
                        return CombineRemainder(next, segments, index + 1);
                    }

                    if (TryResolveSegmentFallback(current, ref next, segment, segments, index, links, out var resolved, out isDirectory))
                    {
                        return resolved;
                    }

                    current = next;
                    continue;
                }

                // The short name Windows may give a folder (`ALTA~1` for `.alta`) is the folder under its own name.
                if (segment.Contains('~') && TryGetWindowsStoredName(current, segment, out var expanded))
                {
                    next = Path.Combine(current, expanded);
                }

                if ((attrs & FileAttributeReparsePoint) != 0)
                {
                    FileSystemInfo info = (attrs & FileAttributeDirectory) != 0 ? new DirectoryInfo(next) : new FileInfo(next);
                    if (info.LinkTarget is { } linkTarget)
                    {
                        if (links >= MaximumLinks)
                        {
                            throw new IOException("Too many links.");
                        }

                        // The target as the link names it, from the folder of the link, then resolved as a path of its own.
                        var target = Path.GetFullPath(linkTarget, current);
                        return Resolve(CombineRemainder(target, segments, index + 1), links + 1, out isDirectory);
                    }
                }

                isDirectory = (attrs & FileAttributeDirectory) != 0;
                current = next;
                continue;
            }

            if (TryResolveSegmentFallback(current, ref next, segment, segments, index, links, out var fallbackResolved, out isDirectory))
            {
                return fallbackResolved;
            }

            current = next;
        }

        return current;
    }

    private static bool TryResolveSegmentFallback(string current, ref string next, string segment, string[] segments, int index, int links,
        out string resolved, out bool isDirectory)
    {
        var dirExists = Directory.Exists(next);
        FileSystemInfo info = dirExists ? new DirectoryInfo(next) : new FileInfo(next);
        var linkTarget = info.LinkTarget;
        if (!info.Exists && linkTarget is null)
        {
            // Nothing further exists: the rest is created as written.
            isDirectory = false;
            resolved = CombineRemainder(next, segments, index + 1);
            return true;
        }

        // The short name Windows may give a folder (`ALTA~1` for `.alta`) is the folder under its own name.
        if (OperatingSystem.IsWindows() && segment.Contains('~')
            && TryGetWindowsStoredName(current, segment, out var expanded))
        {
            next = Path.Combine(current, expanded);
            dirExists = Directory.Exists(next);
            info = dirExists ? new DirectoryInfo(next) : new FileInfo(next);
            linkTarget = info.LinkTarget;
        }

        if (linkTarget is not null)
        {
            if (links >= MaximumLinks)
            {
                throw new IOException("Too many links.");
            }

            // The target as the link names it, from the folder of the link, then resolved as a path of its own.
            var target = Path.GetFullPath(linkTarget, current);
            resolved = Resolve(CombineRemainder(target, segments, index + 1), links + 1, out isDirectory);
            return true;
        }

        isDirectory = dirExists;
        resolved = string.Empty;
        return false;
    }

    private static string CombineRemainder(string prefix, string[] segments, int startIndex)
        => startIndex >= segments.Length ? prefix : Path.Combine([prefix, .. segments[startIndex..]]);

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
        if (fullPath.Contains('\0')) return fullPath;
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
            // On Windows, FindFirstFileW queries the directory entry directly in O(1) without enumerating siblings
            // (critical for large directories like %TEMP%), returning the stored case and expanding 8.3 short names.
            if (OperatingSystem.IsWindows())
            {
                return TryGetWindowsStoredName(parent, name, out var expanded) ? expanded : name;
            }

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

    [SupportedOSPlatform("windows")]
    private static string ToWindowsPath(string path)
        => path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path
            : path;

    // .NET's DirectoryInfo.EnumerateFileSystemInfos matches against long names only and misses Windows 8.3 short names
    // (`SOURCE~1.JSO` for `.source.json`, `ALTA~1` for `.alta`). Win32 FindFirstFileW queries the directory entry
    // directly without following symlinks and returns the stored long name.
    [SupportedOSPlatform("windows")]
    private static unsafe bool TryGetWindowsStoredName(string parent, string name, out string stored)
    {
        stored = name;
        if (name.IndexOfAny(['*', '?']) >= 0) return false;
        var path = ToWindowsPath(Path.Combine(parent, name));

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

    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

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

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string fileName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileW(string fileName, out Win32FindData findFileData);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);
}
