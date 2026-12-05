using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace CodeAlta.Tests;

/// <summary>
/// A file made unreachable for the time of a test: its text cannot be read and the system does not tell whether it is
/// there (<see cref="File.Exists(string)"/> answers false), as the access rights of its folder can do. Disposing gives the
/// access back.
/// </summary>
internal sealed class UnreachableFile : IDisposable
{
    // Linked into each test project that needs such a file.
    private readonly string _path;
    private readonly UnixFileMode _folderMode;

    private UnreachableFile(string path, UnixFileMode folderMode)
    {
        _path = path;
        _folderMode = folderMode;
    }

    /// <summary>Takes the access to a file away.</summary>
    /// <param name="path">The path of the file, which exists.</param>
    /// <returns>What gives the access back; null where this user keeps it whatever the rights say (root).</returns>
    public static UnreachableFile? TryMake(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var file = new UnreachableFile(path, OperatingSystem.IsWindows() ? UnixFileMode.None : File.GetUnixFileMode(folder));
        if (OperatingSystem.IsWindows()) Deny(path, folder, add: true);
        else File.SetUnixFileMode(folder, UnixFileMode.None);
        if (!File.Exists(path)) return file;
        file.Dispose();
        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        if (OperatingSystem.IsWindows()) Deny(_path, folder, add: false);
        else File.SetUnixFileMode(folder, _folderMode);
    }

    // The file refuses to give its text and its attributes, and its folder its list: the system can then neither open
    // the file nor tell that it is there. The owner keeps the right to change these rights back.
    [SupportedOSPlatform("windows")]
    private static void Deny(string path, string folder, bool add)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var onFile = new FileSystemAccessRule(user, FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes, AccessControlType.Deny);
        var onFolder = new FileSystemAccessRule(user, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var folderInfo = new DirectoryInfo(folder);
        var fileInfo = new FileInfo(path);
        var folderRights = folderInfo.GetAccessControl();
        var fileRights = fileInfo.GetAccessControl();
        if (add)
        {
            fileRights.AddAccessRule(onFile);
            folderRights.AddAccessRule(onFolder);
        }
        else
        {
            fileRights.RemoveAccessRuleSpecific(onFile);
            folderRights.RemoveAccessRuleSpecific(onFolder);
        }

        // The folder last when taking away and first when giving back: the file is reached through it.
        if (add)
        {
            fileInfo.SetAccessControl(fileRights);
            folderInfo.SetAccessControl(folderRights);
        }
        else
        {
            folderInfo.SetAccessControl(folderRights);
            fileInfo.SetAccessControl(fileRights);
        }
    }
}
