using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Core.Processes;

/// <summary>
/// The process that started another one, as the system tells it now: on Linux the fourth field of
/// <c>/proc/&lt;pid&gt;/stat</c>, on macOS <c>proc_pidinfo</c>, on Windows the basic information of the process.
/// </summary>
/// <remarks>
/// A process whose parent ended has, on macOS and Linux, the process that adopted it; on Windows it still names the id
/// of the one that ended, which another process may have taken since. Who walks up the parents of a process therefore
/// stops at a parent that started after its child (<see cref="Ancestors(int, int)"/>).
/// </remarks>
public static partial class ProcessParents
{
    // PROC_PIDTBSDINFO, and the size of the proc_bsdinfo it fills, whose pbi_ppid is the fifth 32-bit value.
    private const int BsdInformation = 3;
    private const int BsdInformationSize = 136;
    private const int ParentOffset = 16;

    private const uint QueryLimitedInformation = 0x1000;

    /// <summary>Gets the process that started a process.</summary>
    /// <param name="processId">The process.</param>
    /// <returns>Its parent, or null when the process is gone, is of another user, or has none.</returns>
    public static int? Of(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            var parent = OperatingSystem.IsWindows() ? OfWindows(processId) : OperatingSystem.IsMacOS() ? OfMacOS(processId) : OfLinux(processId);
            return parent is > 0 && parent != processId ? parent : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists the parents of a process, the nearest first, as far as the system tells them: up to
    /// <paramref name="maximum"/>, and never past a parent that started after its child, which is another process
    /// that took the id of a parent that ended.
    /// </summary>
    /// <param name="processId">The process.</param>
    /// <param name="maximum">The most parents to list.</param>
    /// <returns>The ids of the parents.</returns>
    public static IReadOnlyList<int> Ancestors(int processId, int maximum = 32) => Ancestors(processId, maximum, Of, StartOf);

    // The same with the system given, for tests.
    internal static IReadOnlyList<int> Ancestors(int processId, int maximum, Func<int, int?> parentOf, Func<int, DateTime?> startOf)
    {
        var parents = new List<int>();
        var child = processId;
        var childStart = startOf(child);
        while (parents.Count < maximum && parentOf(child) is { } parent && !parents.Contains(parent) && parent != processId)
        {
            var parentStart = startOf(parent);
            if (parentStart is null || childStart is null || parentStart > childStart) break;
            parents.Add(parent);
            (child, childStart) = (parent, parentStart);
        }

        return parents;
    }

    // When a process started, or null when the system does not tell (a process that ended, or of the system).
    private static DateTime? StartOf(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    // "pid (name) state ppid ...": the name may hold spaces and parentheses, so the fields are read after its last ')'.
    internal static int? ParseStat(string stat)
    {
        var end = stat.LastIndexOf(')');
        if (end < 0) return null;
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 2 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) ? parent : null;
    }

    private static int? OfLinux(int processId)
    {
        var path = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat";
        return File.Exists(path) ? ParseStat(File.ReadAllText(path)) : null;
    }

    [SupportedOSPlatform("macos")]
    private static int? OfMacOS(int processId)
    {
        var information = new byte[BsdInformationSize];
        return ProcPidInfo(processId, BsdInformation, 0, information, information.Length) == information.Length ? BitConverter.ToInt32(information, ParentOffset) : null;
    }

    [SupportedOSPlatform("windows")]
    private static int? OfWindows(int processId)
    {
        using var process = OpenProcess(QueryLimitedInformation, 0, processId);
        if (process.IsInvalid) return null;
        return NtQueryInformationProcess(process, 0, out var information, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0 ? (int)information.InheritedFromUniqueProcessId : null;
    }

    // PROCESS_BASIC_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [LibraryImport("libc", EntryPoint = "proc_pidinfo")]
    private static partial int ProcPidInfo(int processId, int flavor, ulong argument, [Out] byte[] buffer, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, int inheritHandle, int processId);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, out ProcessBasicInformation information, int length, out int returnLength);
}
