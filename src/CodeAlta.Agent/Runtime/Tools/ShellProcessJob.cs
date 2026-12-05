using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// The processes of a shell command on Windows: a job object the shell joins as soon as it starts, so that what it starts,
/// and what those start, join it too, also when a process between them exited (the <c>npm</c> shim that leaves
/// <c>node</c> without a parent). <see cref="Process.Kill(bool)"/> finds the tree by the parents that still run, and misses
/// those; terminating the job ends them all.
/// </summary>
/// <remarks>
/// A process of the job that crashes (an unhandled exception, an access violation) ends at once with the code of its
/// exception: Windows shows no crash dialog for it and starts no debugger, which would wait for an answer on the desktop
/// of the user while the command of an agent never ends. The limit of the job says so for every process in it, also
/// behind a shell that resets the error mode its programs inherit, as Windows PowerShell does. The first program of a
/// sandbox joins such a job for that alone (<c>MxcSandboxBackend</c>). As for the tree of a command, a process that
/// started, or crashed, before its parent joined the job is not covered.
/// Closing the job leaves its processes running: a command may start a program meant to outlive it. A process that
/// started before the shell joined the job is not in it; the shell starts in a fraction of a second, long before it runs
/// the command. macOS and Linux have none: the shell shares the process group of the application, and
/// <see cref="Process"/> cannot start it in a group of its own.
/// </remarks>
internal sealed class ShellProcessJob : IDisposable
{
    private nint _handle;

    private ShellProcessJob(nint handle)
    {
        _handle = handle;
    }

    /// <summary>Puts a shell that just started in a new job.</summary>
    /// <param name="process">The shell.</param>
    /// <returns>The job; null when the system has none, or the shell could not join it (it then runs as before).</returns>
    public static ShellProcessJob? TryJoin(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // Taken first: a process that already exited, or whose handle is refused, leaves no job behind.
            var processHandle = process.Handle;
            var handle = CreateJobObject(0, 0);
            if (handle == 0) return null;
            // A job that cannot take the limit still holds the tree of the command, as before.
            var limits = new ExtendedLimitInformation { LimitFlags = DieOnUnhandledException };
            _ = SetInformationJobObject(handle, ExtendedLimitInformationClass, ref limits, (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<ExtendedLimitInformation>());
            if (AssignProcessToJobObject(handle, processHandle) == 0)
            {
                CloseHandle(handle);
                return null;
            }

            return new ShellProcessJob(handle);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            // The process already exited or refuses its handle, or the system does not have the calls.
            return null;
        }
    }

    /// <summary>Ends every process of the job, the shell included.</summary>
    public void Terminate()
    {
        var handle = Volatile.Read(ref _handle);
        if (handle != 0) _ = TerminateJobObject(handle, 1);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) CloseHandle(handle);
    }

    // JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION, set with JobObjectExtendedLimitInformation.
    private const uint DieOnUnhandledException = 0x400;
    private const int ExtendedLimitInformationClass = 9;

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, of which only the limit flags are set.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "CreateJobObjectW")]
    private static extern nint CreateJobObject(nint attributes, nint name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int SetInformationJobObject(nint job, int informationClass, ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int TerminateJobObject(nint job, uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CloseHandle(nint handle);
}
