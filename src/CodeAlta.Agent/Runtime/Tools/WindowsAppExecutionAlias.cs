using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// The app execution aliases of Windows: the empty files of <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c> that start a
/// packaged app, such as the <c>pwsh.exe</c> of PowerShell from the Microsoft Store. .NET does not see them as links.
/// </summary>
internal static class WindowsAppExecutionAlias
{
    private const uint AppExecutionLinkTag = 0x8000001B; // IO_REPARSE_TAG_APPEXECLINK
    private const uint ReparsePointAttribute = 0x400; // FILE_ATTRIBUTE_REPARSE_POINT
    private const uint ReadAttributes = 0x80; // FILE_READ_ATTRIBUTES
    private const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000; // FILE_FLAG_OPEN_REPARSE_POINT
    private const int FileAttributeTagInfo = 9;

    /// <summary>Gets whether a file is an app execution alias.</summary>
    /// <param name="path">The file.</param>
    /// <returns>True for an alias; false for any other file, or one that cannot be opened.</returns>
    public static bool Is(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = CreateFileW(path, ReadAttributes, ShareAll, 0, OpenExisting, OpenReparsePoint, 0);
        return !handle.IsInvalid
               && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, (uint)Marshal.SizeOf<AttributeTagInfo>())
               && (info.Attributes & ReparsePointAttribute) != 0
               && info.ReparseTag == AppExecutionLinkTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out AttributeTagInfo information, uint size);
}
