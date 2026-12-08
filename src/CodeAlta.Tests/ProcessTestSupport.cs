using System.Diagnostics;

namespace CodeAlta.Tests;

/// <summary>What the tests of the processes share: a command of the system shell, and the count of what this process holds open.</summary>
internal static class ProcessTestSupport
{
    /// <summary>A command of the system shell: <c>cmd</c> on Windows, <c>sh</c> elsewhere.</summary>
    /// <param name="windows">The command for <c>cmd /c</c>.</param>
    /// <param name="unix">The command for <c>sh -c</c>.</param>
    /// <returns>How the shell starts, without a window.</returns>
    public static ProcessStartInfo Shell(string windows, string unix)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { CreateNoWindow = true };
        foreach (var argument in OperatingSystem.IsWindows() ? (ReadOnlySpan<string>)["/d", "/c", windows] : ["-c", unix]) start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>Counts the handles (Windows) or the file descriptors (elsewhere) this process holds.</summary>
    /// <returns>The count.</returns>
    public static int OpenHandles()
    {
        if (!OperatingSystem.IsWindows()) return Directory.GetFileSystemEntries(OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd").Length;
        using var process = Process.GetCurrentProcess();
        return process.HandleCount;
    }
}
