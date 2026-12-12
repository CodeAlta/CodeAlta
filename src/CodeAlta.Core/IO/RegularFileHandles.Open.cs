using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Core.IO;

internal static partial class RegularFileHandles
{
    internal static bool IsWithin(string path, string root)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.TrimEndingDirectorySeparator(path);
        return string.Equals(full, folder, comparison) || full.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
    }

    // Resolve each single name against the directory handle, never against a path checked earlier.
    // No operation follows a link, truncates on open, or unlinks a name on failure (it could already
    // belong to someone else). Only create within a write root, never its missing ancestors.
    internal static FileStream OpenRegular(string full, string? root, bool write)
        => OpenRegular(full, root, write, fromGrant: false);

    // In a worker, mxc can deny handles to the ancestors of a grant (e.g. C:\Users). Start
    // with the grant itself, verifying its opened path before using it as a parent.
    internal static FileStream OpenGranted(string full, string root, bool write)
        => OpenRegular(full, Path.TrimEndingDirectorySeparator(root), write, fromGrant: true);

    private static FileStream OpenRegular(string full, string? root, bool write, bool fromGrant)
    {
        if (OperatingSystem.IsMacOS())
        {
            full = MacSystemPath(full);
            if (root is not null) root = MacSystemPath(Path.GetFullPath(root));
        }

        var current = Path.GetPathRoot(full)!;
        var parts = full[current.Length..].Split(Path.DirectorySeparatorChar);
        if (parts.Any(static name => name is "" or "." or ".." || name.Contains('\0')) ||
            (OperatingSystem.IsWindows() && (current.Length != 3 || parts.Any(static name => name.Contains(':')))))
            throw new UnauthorizedAccessException();

        if (fromGrant)
        {
            if (root is null || !IsWithin(full, root) || root.Length <= current.Length) throw new UnauthorizedAccessException();
            parts = [root, .. full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)];
        }

        SafeFileHandle? parent = null;
        try
        {
            for (var index = 0; index < parts.Length; index++)
            {
                var directory = index < parts.Length - 1;
                var name = parts[index];
                current = Path.Combine(current, name);
                var create = write && root is not null && (!fromGrant || index > 0) && IsWithin(current, root);
                if (!directory && write && !create) throw new UnauthorizedAccessException();

                var next = OperatingSystem.IsWindows()
                    ? OpenWindows(parent, parent is null ? @"\??\" + current : name, directory, create)
                    : OpenUnix(parent, parent is null ? current : name, directory, create);
                parent?.Dispose();
                parent = next;
                // Refuse aliases (including short names), renamed parents and unknown paths.
                if (!string.Equals(PathOf(parent), current, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
            }

            var stream = new FileStream(parent!, write ? FileAccess.Write : FileAccess.Read);
            parent = null;
            return stream;
        }
        finally { parent?.Dispose(); }
    }

    // macOS keeps /var (including the temporary folder), /etc and /tmp under /private.
    private static string MacSystemPath(string path)
        => path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal) ||
           path.StartsWith("/etc/", StringComparison.Ordinal) ? "/private" + path : path;

    private static SafeFileHandle OpenUnix(SafeFileHandle? parent, string name, bool directory, bool create)
    {
        var mac = OperatingSystem.IsMacOS();
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if ((!mac && !OperatingSystem.IsLinux()) || (!arm && RuntimeInformation.ProcessArchitecture != Architecture.X64))
            throw new UnauthorizedAccessException();

        using var cwd = new SafeFileHandle(mac ? -2 : -100, ownsHandle: false);
        var at = parent ?? cwd;
        // O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. A FIFO must not wait for a writer before fstat.
        var flags = mac ? 0x100 | 4 | 0x1000000 : (arm ? 0x8000 : 0x20000) | 0x800 | 0x80000;
        if (directory)
        {
            flags |= mac ? 0x100000 : arm ? 0x4000 : 0x10000;
            if (create && mkdirat(at, name, 0x1C0 /* 0700 */) != 0 && Marshal.GetLastPInvokeError() != 17 /* EEXIST */)
                throw new IOException("Cannot create the output directory.");
        }

        int fd;
        if (!directory && create)
        {
            flags |= 1; // O_WRONLY
            var exclusive = flags | (mac ? 0xA00 : 0xC0); // O_CREAT | O_EXCL
            // openat is variadic; on Apple arm64 the mode goes on the stack, after x3-x7.
            fd = mac && arm ? OpenAppleArm(at, name, exclusive, 0, 0, 0, 0, 0, 0x180) : openat(at, name, exclusive, 0x180);
            if (fd < 0 && Marshal.GetLastPInvokeError() == 17) fd = openat(at, name, flags, 0);
        }
        else fd = openat(at, name, flags, 0);

        if (fd < 0) throw new UnauthorizedAccessException();
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (!directory)
            {
                // Darwin stat64 and Linux statx: require S_IFREG and a single link.
                Span<byte> stat = stackalloc byte[256];
                var status = mac ? (arm ? fstat(handle, ref stat[0]) : FStatX64(handle, ref stat[0]))
                    : statx(handle, "", 0x1000 /* AT_EMPTY_PATH */, 5 /* TYPE | NLINK */, ref stat[0]);
                if (status != 0 || (MemoryMarshal.Read<ushort>(stat[(mac ? 4 : 28)..]) & 0xF000) != 0x8000 ||
                    (mac ? MemoryMarshal.Read<ushort>(stat[6..]) : MemoryMarshal.Read<uint>(stat[16..])) != 1)
                    throw new UnauthorizedAccessException();
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static unsafe SafeFileHandle OpenWindows(SafeFileHandle? parent, string name, bool directory, bool create)
    {
        // NtCreateFile is the Windows equivalent of openat. FILE_OPEN_REPARSE_POINT opens the
        // link itself. Reject every reparse tag, even on a directory, before using that handle.
        fixed (char* buffer = name)
        {
            var bytes = checked((ushort)(name.Length * sizeof(char)));
            var text = new UnicodeString { Length = bytes, MaximumLength = bytes, Buffer = buffer };
            var attributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), Root = parent?.DangerousGetHandle() ?? 0,
                Name = &text, Flags = 0x40 /* OBJ_CASE_INSENSITIVE */,
            };
            const uint open = 1, createNew = 2, openIf = 3;
            var disposition = !create ? open : directory ? openIf : createNew;
            var access = directory ? 0x1000A0u /* SYNCHRONIZE | READ_ATTRIBUTES | TRAVERSE */
                : create ? 0x40100080u : 0x80100080u;
            var options = 0x200020u /* OPEN_REPARSE_POINT | SYNCHRONOUS_IO_NONALERT */ |
                (directory ? 1u : 0x40u);
            var share = directory ? 3u : create ? 0u : 7u;
            var status = NtCreateFile(out var file, access, ref attributes, out _, 0, 0, share, disposition, options, 0, 0);
            if (status == unchecked((int)0xC0000035) && disposition == createNew) // STATUS_OBJECT_NAME_COLLISION
                status = NtCreateFile(out file, access, ref attributes, out _, 0, 0, share, open, options, 0, 0);
            GC.KeepAlive(parent);
            if (status < 0) throw new UnauthorizedAccessException();
            var handle = new SafeFileHandle(file, ownsHandle: true);
            if (GetFileType(handle) == 1 /* FILE_TYPE_DISK */ && GetFileInformationByHandle(handle, out var info)
                && (info.Attributes & FileAttributes.ReparsePoint) == 0 && (directory || info.Links == 1))
                return handle;
            handle.Dispose();
            throw new UnauthorizedAccessException();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeString { internal ushort Length, MaximumLength; internal char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        internal int Length;
        internal nint Root;
        internal UnicodeString* Name;
        internal uint Flags;
        internal nint SecurityDescriptor, SecurityQuality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { internal nint Status, Information; }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(40)] internal uint Links;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out nint file, uint access, ref ObjectAttributes attributes,
        out IoStatus status, nint size, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaLength);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdirat(SafeFileHandle directory, string name, int mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(SafeFileHandle directory, string name, int flags, int mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAppleArm(SafeFileHandle directory, string name, int flags, nint x3, nint x4, nint x5, nint x6, nint x7, nint mode);

    [DllImport("libc")]
    private static extern int statx(SafeFileHandle file, string path, int flags, int mask, ref byte buffer);

    [DllImport("libc")]
    private static extern int fstat(SafeFileHandle file, ref byte buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int FStatX64(SafeFileHandle file, ref byte buffer);
}
