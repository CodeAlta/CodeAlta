using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Sandbox.Worker;

/// <summary>
/// Takes the standard streams of the worker process for its protocol, and leaves the null device in their place: the
/// commands the worker starts inherit its standard streams when they are not redirected, and would otherwise read and
/// write the protocol. Git for Windows also blocks at its start on a pipe another thread of the worker reads.
/// </summary>
internal static partial class SandboxWorkerStandardStreams
{
    private const int StdInput = -10;
    private const int StdOutput = -11;
    private const int StdError = -12;
    private const uint HandleFlagInherit = 1;

    /// <summary>
    /// Takes the standard input, output and error streams of the process; afterwards, its standard streams are the null device
    /// so child processes never inherit the protocol or container error pipes.
    /// </summary>
    /// <returns>The streams of the protocol and the preserved container error stream.</returns>
    public static (Stream Input, Stream Output, Stream Error) Take()
        => OperatingSystem.IsWindows() ? TakeOnWindows() : TakeOnUnix();

    private static (Stream Input, Stream Output, Stream Error) TakeOnWindows()
    {
        var input = GetStdHandle(StdInput);
        var output = GetStdHandle(StdOutput);
        var error = GetStdHandle(StdError);
        // Not inherited by what the worker starts, which gets the null device instead.
        var hasError = error is not (0 or -1) && error != output && error != input;
        if (!SetHandleInformation(input, HandleFlagInherit, 0) || !SetHandleInformation(output, HandleFlagInherit, 0)
            || (hasError && !SetHandleInformation(error, HandleFlagInherit, 0)))
            throw new IOException("The worker could not isolate its standard handles.");
        var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var nulHandle = nul.DangerousGetHandle();
        // The null device stays open as the standard handles of the process for its whole life: nothing closes it.
        nul.SetHandleAsInvalid();
        if (!SetHandleInformation(nulHandle, HandleFlagInherit, HandleFlagInherit) ||
            !SetStdHandle(StdInput, nulHandle) || !SetStdHandle(StdOutput, nulHandle) || !SetStdHandle(StdError, nulHandle))
            throw new IOException("The worker could not replace its standard handles.");
        Stream errorStream = hasError
            ? new FileStream(new SafeFileHandle(error, ownsHandle: true), FileAccess.Write, 1)
            : Stream.Null;
        return (new FileStream(new SafeFileHandle(input, ownsHandle: true), FileAccess.Read, 1),
            new FileStream(new SafeFileHandle(output, ownsHandle: true), FileAccess.Write, 1),
            errorStream);
    }

    private static (Stream Input, Stream Output, Stream Error) TakeOnUnix()
    {
        // Open first: if stderr was closed, fill descriptor 2 before dup can reuse it for the protocol.
        var nul = Open("/dev/null", 2);
        if (nul < 2) throw new IOException("The worker could not take its standard streams.");
        try
        {
            var input = Copy(0);
            var output = Copy(1);
            var error = Copy(2);
            if (Dup2(nul, 0) < 0 || Dup2(nul, 1) < 0 || Dup2(nul, 2) < 0)
                throw new IOException("The worker could not replace its standard streams.");
            return (new FileStream(input, FileAccess.Read, 1), new FileStream(output, FileAccess.Write, 1),
                new FileStream(error, FileAccess.Write, 1));
        }
        finally
        {
            if (nul > 2) _ = Close(nul);
        }

        static SafeFileHandle Copy(int descriptor)
        {
            // FIOCLEX needs no variadic argument (unlike fcntl(F_SETFD) on Apple arm64).
            var copy = Dup(descriptor);
            if (copy < 0) throw new IOException("The worker could not duplicate a standard stream.");
            var handle = new SafeFileHandle(copy, ownsHandle: true);
            if (Ioctl(copy, OperatingSystem.IsMacOS() ? 0x20006601u : 0x5451u) == 0) return handle;
            handle.Dispose();
            throw new IOException("The worker could not isolate a standard stream.");
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int standardHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int standardHandle, nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static partial int Dup(int descriptor);

    [LibraryImport("libc", EntryPoint = "dup2", SetLastError = true)]
    private static partial int Dup2(int descriptor, int target);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int descriptor, nuint request);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}
