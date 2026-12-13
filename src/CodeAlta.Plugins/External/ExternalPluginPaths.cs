using System.Runtime.InteropServices;
using CodeAlta.Core.IO;

namespace CodeAlta.Plugins;

internal static class ExternalPluginPaths
{
    internal static string PhysicalDirectory(string path)
    {
        var full = PhysicalPath.NormalizeSystemRoot(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        Check(full);
        if (!Directory.Exists(full)) throw new ExternalPluginException(ExternalPluginProblem.Storage);
        return PhysicalPath.AsStored(full);
    }

    // Check existing ancestors as well as a dangling link at a destination that looks absent.
    internal static void Check(string path)
    {
        var full = PhysicalPath.NormalizeSystemRoot(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (PhysicalPath.Resolve(full) != full) throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        for (string? item = full; item is not null; item = Path.GetDirectoryName(item))
        {
            try { RequirePlain(File.GetAttributes(item)); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    internal static void RequirePlain(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
    }

    // A named NTFS stream is not returned by a directory enumeration. A plain file
    // has just the default data stream, and a directory has none.
    internal static void RejectStreams(string path, bool directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int endOfStreams = 38;
        var handle = FindFirstStreamW(path, 0, out _, 0);
        if (handle == -1)
        {
            if (Marshal.GetLastPInvokeError() == endOfStreams && directory) return;
            throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        }
        try
        {
            if (directory || FindNextStreamW(handle, out _) || Marshal.GetLastPInvokeError() != endOfStreams)
                throw new ExternalPluginException(ExternalPluginProblem.UnsafePath);
        }
        finally { FindClose(handle); }
    }

    [StructLayout(LayoutKind.Sequential, Size = 8 + 2 * (260 + 36))]
    private struct FindStreamData;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstStreamW(string path, int level, out FindStreamData data, int flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool FindNextStreamW(nint handle, out FindStreamData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FindClose(nint handle);

    internal static void CreateDirectory(string path)
    {
        Check(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Check(path);
    }
}
