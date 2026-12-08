using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Core.Processes;

/// <summary>How a command run by <see cref="ProcessRunner"/> ended.</summary>
public enum ProcessRunStatus
{
    /// <summary>The command ran to its end: its exit code says how.</summary>
    Exited,

    /// <summary>The command did not end in its time: it was ended with the processes it started.</summary>
    TimedOut,

    /// <summary>The command did not start: its program is missing or cannot be run.</summary>
    NotStarted,
}

/// <summary>The end of a command and the text it wrote.</summary>
/// <param name="Status">How the command ended.</param>
/// <param name="ExitCode">The exit code of a command that ran to its end; <c>-1</c> otherwise.</param>
/// <param name="StandardOutput">What the command wrote on its output; empty for a command that did not start, or that was ended while a process it left behind held its output.</param>
/// <param name="StandardError">What the command wrote on its error output; empty in the same cases.</param>
/// <param name="StartFailure">Why the command did not start, as the system says it; null for a command that started.</param>
public sealed record ProcessRunResult(ProcessRunStatus Status, int ExitCode, string StandardOutput, string StandardError, string? StartFailure)
{
    /// <summary>Gets whether the command ran to its end and exited with 0.</summary>
    public bool Succeeded => Status == ProcessRunStatus.Exited && ExitCode == 0;
}

/// <summary>The end of a command and what was read of its outputs.</summary>
/// <typeparam name="T">What the reader of the outputs gives.</typeparam>
/// <param name="Status">How the command ended.</param>
/// <param name="ExitCode">The exit code of a command that ran to its end; <c>-1</c> otherwise.</param>
/// <param name="Output">What was read; the default of <typeparamref name="T"/> for a command that did not start, or that was ended while a process it left behind held its output.</param>
/// <param name="StartFailure">Why the command did not start, as the system says it; null for a command that started.</param>
public sealed record ProcessRunResult<T>(ProcessRunStatus Status, int ExitCode, T? Output, string? StartFailure)
{
    /// <summary>Gets whether the command ran to its end and exited with 0.</summary>
    public bool Succeeded => Status == ProcessRunStatus.Exited && ExitCode == 0;
}

/// <summary>
/// Runs a command to its end and reads what it writes: the one way a command whose result is waited for is started.
/// </summary>
/// <remarks>
/// A command gets nothing on its input unless it is given one, inherits no handle of this process but its standard
/// ones, and ends with this process where the system can do that (Windows, Linux). Its two outputs are read together,
/// so that it never waits on a full pipe. Its time limit covers its outputs too: a command that exited but left a
/// process holding them is not waited for beyond it. When its time runs out or the caller cancels, it is ended with the
/// processes it started.
/// </remarks>
public static class ProcessRunner
{
    // How long the outputs of a command that was ended are still read: a process it left behind may hold them open.
    private static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(2);

    /// <summary>Runs a command with nothing on its input and returns the text of its two outputs.</summary>
    /// <param name="startInfo">The program, its arguments, folder, environment and encodings; the overload that takes a reader of the outputs says what is set on it.</param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="cancellationToken">Ends the command and the processes it started.</param>
    /// <returns>How the command ended and what it wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the command was ended.</exception>
    public static Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken)
        => RunAsync(startInfo, timeout, input: null, cancellationToken);

    /// <summary>Runs a command and returns the text of its two outputs.</summary>
    /// <param name="startInfo">The program, its arguments, folder, environment and encodings; the overload that takes a reader of the outputs says what is set on it.</param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="input">What the command reads on its input, which is closed after it; null for nothing.</param>
    /// <param name="cancellationToken">Ends the command and the processes it started.</param>
    /// <returns>How the command ended and what it wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the command was ended.</exception>
    public static async Task<ProcessRunResult> RunAsync(ProcessStartInfo startInfo, TimeSpan timeout, string? input, CancellationToken cancellationToken)
    {
        var result = await RunAsync(startInfo, timeout, input, static (process, token) => process.ReadAllTextAsync(token), cancellationToken).ConfigureAwait(false);
        return new(result.Status, result.ExitCode, result.Output.StandardOutput ?? string.Empty, result.Output.StandardError ?? string.Empty, result.StartFailure);
    }

    /// <summary>Runs a command with nothing on its input, for a caller that cannot wait asynchronously: it blocks its thread until the command ended.</summary>
    /// <param name="startInfo">The program, its arguments, folder, environment and encodings; the overload that takes a reader of the outputs says what is set on it.</param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <returns>How the command ended and what it wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    public static ProcessRunResult Run(ProcessStartInfo startInfo, TimeSpan timeout) => Run(startInfo, timeout, input: null);

    /// <summary>Runs a command, for a caller that cannot wait asynchronously: it blocks its thread until the command ended.</summary>
    /// <param name="startInfo">The program, its arguments, folder, environment and encodings; the overload that takes a reader of the outputs says what is set on it.</param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="input">What the command reads on its input, which is closed after it; null for nothing.</param>
    /// <returns>How the command ended and what it wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    public static ProcessRunResult Run(ProcessStartInfo startInfo, TimeSpan timeout, string? input)
        // Nothing in the run goes back to the context of the caller: waiting here cannot block it.
        => RunAsync(startInfo, timeout, input, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Runs a command and returns what <paramref name="read"/> makes of its two outputs.</summary>
    /// <typeparam name="T">What the reader of the outputs gives.</typeparam>
    /// <param name="startInfo">
    /// The program, its arguments, folder, environment and encodings. Set on it here: no shell and no window, both
    /// outputs redirected, the input redirected when there is one and the null device otherwise, no inherited handle
    /// unless it lists some, and the end with this process.
    /// </param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="input">What the command reads on its input, which is closed after it; null for nothing.</param>
    /// <param name="read">
    /// Reads both outputs of the started process to their end, together, and stops when its token is canceled. It may
    /// end the process to read no further. The outputs are closed after it.
    /// </param>
    /// <param name="cancellationToken">Ends the command and the processes it started.</param>
    /// <returns>How the command ended and what was read.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> or <paramref name="read"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the command was ended.</exception>
    public static Task<ProcessRunResult<T>> RunAsync<T>(ProcessStartInfo startInfo, TimeSpan timeout, string? input, Func<Process, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
        => RunAsync(startInfo, timeout, input is null ? null : (standardInput, token) => standardInput.WriteAsync(input.AsMemory(), token), read, cancellationToken);

    /// <summary>Runs a command whose input is written by <paramref name="writeInput"/> and returns what <paramref name="read"/> makes of its two outputs.</summary>
    /// <typeparam name="T">What the reader of the outputs gives.</typeparam>
    /// <param name="startInfo">The program, its arguments, folder, environment and encodings; the overload that takes the input as text says what is set on it.</param>
    /// <param name="timeout">How long the command and its outputs may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="writeInput">
    /// Writes what the command reads on its input, which is closed after it; null for nothing. A command that closes
    /// its input first ends the writing: what it throws then (<see cref="IOException"/>) is not thrown further.
    /// </param>
    /// <param name="read">
    /// Reads both outputs of the started process to their end, together, and stops when its token is canceled. It may
    /// end the process to read no further. The outputs are closed after it.
    /// </param>
    /// <param name="cancellationToken">Ends the command and the processes it started.</param>
    /// <returns>How the command ended and what was read.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> or <paramref name="read"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the command was ended.</exception>
    public static async Task<ProcessRunResult<T>> RunAsync<T>(ProcessStartInfo startInfo, TimeSpan timeout, Func<StreamWriter, CancellationToken, Task>? writeInput,
        Func<Process, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(read);
        cancellationToken.ThrowIfCancellationRequested();
        if (Start(startInfo, writeInput is not null, out var failure) is not { } process) return new(ProcessRunStatus.NotStarted, -1, default, failure);
        using (process)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout != Timeout.InfiniteTimeSpan) stop.CancelAfter(timeout);
            using var reading = new CancellationTokenSource();
            Task<T>? output = null;
            // Known to have ended: asking the process again costs a call to the system for each command.
            var ended = false;
            try
            {
                // Whatever stops the command ends it at once: a write to an input it does not read, like the wait for
                // an output it holds, ends only with it.
                using var kill = stop.Token.UnsafeRegister(static state => Kill((Process)state!), process);
                output = read(process, reading.Token);
                if (writeInput is not null) await WriteInputAsync(process, writeInput, stop.Token).ConfigureAwait(false);
                var exit = await process.SafeHandle.WaitForExitAsync(stop.Token).ConfigureAwait(false);
                ended = true;
                return new(ProcessRunStatus.Exited, exit.ExitCode, await output.WaitAsync(stop.Token).ConfigureAwait(false), null);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && output is not null)
            {
                Kill(process);
                // What a command wrote before its time ran out still says why; a canceled caller wants nothing of it.
                var written = await EndReadingAsync(output, reading, cancellationToken.IsCancellationRequested ? TimeSpan.Zero : OutputGrace).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return new(ProcessRunStatus.TimedOut, -1, written, null);
            }
            finally
            {
                if (!ended) Kill(process);
                if (output is { IsCompleted: false }) _ = EndReadingAsync(output, reading, TimeSpan.Zero);
                CloseOutputs(process);
            }
        }
    }

    private static Process? Start(ProcessStartInfo startInfo, bool hasInput, out string? failure)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = hasInput;
        startInfo.InheritedHandles ??= Array.Empty<SafeHandle>();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) startInfo.KillOnParentExit = true;
        // Without an input of its own a command would read the one of this process: the keys of a terminal.
        SafeFileHandle? nothing = hasInput ? null : File.OpenNullHandle();
        startInfo.StandardInputHandle = nothing;
        try
        {
            failure = null;
            if (Process.Start(startInfo) is { } process) return process;
            failure = $"{startInfo.FileName} did not start.";
            return null;
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        {
            failure = exception.Message;
            return null;
        }
        finally
        {
            // The command has its own copy.
            startInfo.StandardInputHandle = null;
            nothing?.Dispose();
        }
    }

    private static async Task WriteInputAsync(Process process, Func<StreamWriter, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await write(process.StandardInput, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                process.StandardInput.Close();
            }
        }
        catch (IOException)
        {
            // The command closed its input before everything was written: its exit code and what it wrote say why.
        }
    }

    // What the reader gives within a while; then it is stopped, and what it gives or throws is dropped.
    private static async Task<T?> EndReadingAsync<T>(Task<T> output, CancellationTokenSource reading, TimeSpan patience)
    {
        try
        {
            if (patience > TimeSpan.Zero) return await output.WaitAsync(patience).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            return default;
        }

        try
        {
            reading.Cancel();
            await output.WaitAsync(OutputGrace).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
        }

        return default;
    }

    /// <summary>Ends a process with the processes it started. One that ended is left alone.</summary>
    /// <param name="process">The process.</param>
    /// <exception cref="ArgumentNullException"><paramref name="process"/> is null.</exception>
    public static void Kill(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // It ended in between, or a part of what it started could not be ended.
        }
    }

    // Disposing a process leaves open an output its owner read, and .NET 11.0 never releases the pipe of an output read
    // asynchronously, garbage collection included (Process.RunAndCaptureTextAsync leaves it open too): one handle for
    // each output of each command, for as long as this process runs. Closed here until the runtime does.
    private static void CloseOutputs(Process process)
    {
        try { process.StandardOutput.Dispose(); }
        catch (InvalidOperationException) { }

        try { process.StandardError.Dispose(); }
        catch (InvalidOperationException) { }
    }
}
