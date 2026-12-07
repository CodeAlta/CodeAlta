using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Core.IO;

public static partial class PhysicalPath
{
    // macOS PROC_PIDFDVNODEPATHINFO layout: proc_fileinfo (24 bytes) + vnode_info (152 bytes) + path (MAXPATHLEN bytes).
    private const int MacVnodePathInfo = 2;
    private const int MacVnodePathInfoSize = 1200;
    private const int MacPathOffset = 176;

    /// <summary>
    /// Returns the full physical path of an already-opened file handle as resolved by the OS kernel, or
    /// <see langword="null"/> when the platform cannot determine it.
    /// </summary>
    /// <param name="handle">An open file handle.</param>
    public static string? PathOf(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.IsInvalid || handle.IsClosed) return null;
        if (OperatingSystem.IsWindows()) return WindowsPathOf(handle);
        if (OperatingSystem.IsLinux())
        {
            var descriptor = (int)handle.DangerousGetHandle();
            try
            {
                return new FileInfo($"/proc/self/fd/{descriptor}").LinkTarget;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return OperatingSystem.IsMacOS() ? MacPathOf(handle) : null;
    }

    private static string? MacPathOf(SafeFileHandle handle)
    {
        var buffer = new byte[MacVnodePathInfoSize];
        int written;
        try
        {
            written = proc_pidfdinfo(Environment.ProcessId, (int)handle.DangerousGetHandle(), MacVnodePathInfo, buffer, buffer.Length);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        if (written != buffer.Length) return null;
        var path = buffer.AsSpan(MacPathOffset);
        var end = path.IndexOf((byte)0);
        if (end <= 0) return null;
        var text = Encoding.UTF8.GetString(path[..end]);
        return text.StartsWith('/') ? text : null;
    }

    private static string? WindowsPathOf(SafeFileHandle handle)
    {
        var buffer = new ushort[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length) return null;
        var path = new string(MemoryMarshal.Cast<ushort, char>(buffer.AsSpan(0, (int)length)));
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [LibraryImport("libproc")]
    private static partial int proc_pidfdinfo(int pid, int fd, int flavor, [Out] byte[] buffer, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] ushort[] path, uint length, uint flags);
}
