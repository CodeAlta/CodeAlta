using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodeAlta.Core.Processes;

/// <summary>A set of the standard streams of a <see cref="ChildProcess"/>: those its owner reads or writes, or those that are nothing.</summary>
[Flags]
public enum ChildProcessStreams
{
    /// <summary>No stream.</summary>
    None = 0,

    /// <summary>The input of the process.</summary>
    Input = 1,

    /// <summary>The output of the process.</summary>
    Output = 2,

    /// <summary>The error output of the process.</summary>
    Error = 4,

    /// <summary>The input and both outputs.</summary>
    All = Input | Output | Error,
}

/// <summary>
/// A process this one started and keeps for a while (an agent, a worker, a server): the one way such a process is
/// started. A command whose result is waited for is run by <see cref="ProcessRunner"/> instead.
/// </summary>
/// <remarks>
/// The process inherits no handle of this one but its standard ones. Each of its streams is read or written by its
/// owner, is nothing (an input that ends at once, an output that is dropped), or is the one of this process. Disposing
/// it closes the streams its owner read or wrote, which disposing a <see cref="System.Diagnostics.Process"/> does not,
/// and releases the process; it does not end it: <see cref="StopAsync(TimeSpan, TimeSpan)"/> does. One thread may ask
/// whether the process ended and how while another one disposes it.
/// </remarks>
public sealed class ChildProcess : IDisposable
{
    private readonly ChildProcessStreams _streams;
    // A Process asked while another thread disposes it fails in ways it does not document (COMException,
    // NullReferenceException): it is asked and disposed one at a time.
    private readonly Lock _gate = new();
    private int _disposed;

    private ChildProcess(Process process, ChildProcessStreams streams)
    {
        Process = process;
        _streams = streams;
    }

    /// <summary>Gets the process.</summary>
    public Process Process { get; }

    /// <summary>Gets the id of the process.</summary>
    public int Id => Process.Id;

    /// <summary>Gets the input of the process, when its owner writes it.</summary>
    /// <exception cref="InvalidOperationException">The owner does not write the input.</exception>
    public StreamWriter StandardInput => Process.StandardInput;

    /// <summary>Gets the output of the process, when its owner reads it.</summary>
    /// <exception cref="InvalidOperationException">The owner does not read the output, or its lines are raised as events.</exception>
    public StreamReader StandardOutput => Process.StandardOutput;

    /// <summary>Gets the error output of the process, when its owner reads it.</summary>
    /// <exception cref="InvalidOperationException">The owner does not read the error output, or its lines are raised as events.</exception>
    public StreamReader StandardError => Process.StandardError;

    /// <summary>Gets whether the process ended; a process that cannot be asked any more has.</summary>
    public bool HasExited
    {
        get
        {
            try
            {
                lock (_gate) return Process.HasExited;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Gets the exit code of the process; null while it runs, for a process that can no longer be asked (it was
    /// disposed), and on Unix for a process this one did not start, whose exit status cannot be read.
    /// </summary>
    public int? ExitCode
    {
        get
        {
            try
            {
                lock (_gate) return Process.TryWaitForExitStatus(TimeSpan.Zero, out var status) ? status?.ExitCode : null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or PlatformNotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>Starts a process.</summary>
    /// <param name="startInfo">
    /// The program, its arguments, folder, environment, encodings and whether it gets a window. Set on it here: the
    /// streams of <paramref name="streams"/> redirected and the others not, no shell, and no inherited handle unless it
    /// lists some. A process that shares the streams of this one may ask for the shell
    /// (<see cref="ProcessStartInfo.UseShellExecute"/>), which starts it as the system does and gives it none of them.
    /// </param>
    /// <param name="streams">The streams the owner reads or writes; the others are those of this process.</param>
    /// <returns>The process, which its owner disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="Win32Exception">The program is missing or cannot be run.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program, or the process did not start.</exception>
    public static ChildProcess Start(ProcessStartInfo startInfo, ChildProcessStreams streams) => Start(startInfo, streams, ChildProcessStreams.None);

    /// <summary>Starts a process, some of whose streams are nothing.</summary>
    /// <param name="startInfo">The program, its arguments, folder, environment, encodings and whether it gets a window; the other overload says what is set on it.</param>
    /// <param name="streams">The streams the owner reads or writes.</param>
    /// <param name="nothing">
    /// The streams that are the null device: an input that ends at once, an output that is dropped without a pipe to
    /// drain. The streams in neither set are those of this process.
    /// </param>
    /// <returns>The process, which its owner disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startInfo"/> is null.</exception>
    /// <exception cref="ArgumentException">A stream is in both sets.</exception>
    /// <exception cref="Win32Exception">The program is missing or cannot be run.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="startInfo"/> names no program, or the process did not start.</exception>
    public static ChildProcess Start(ProcessStartInfo startInfo, ChildProcessStreams streams, ChildProcessStreams nothing)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if ((streams & nothing) != ChildProcessStreams.None) throw new ArgumentException("A stream is either read or written by the owner, or nothing.", nameof(nothing));
        if ((streams | nothing) != ChildProcessStreams.None) startInfo.UseShellExecute = false;
        startInfo.RedirectStandardInput = streams.HasFlag(ChildProcessStreams.Input);
        startInfo.RedirectStandardOutput = streams.HasFlag(ChildProcessStreams.Output);
        startInfo.RedirectStandardError = streams.HasFlag(ChildProcessStreams.Error);
        // Process.Start refuses an encoding on a stream that is not redirected.
        if (!startInfo.RedirectStandardInput) startInfo.StandardInputEncoding = null;
        if (!startInfo.RedirectStandardOutput) startInfo.StandardOutputEncoding = null;
        if (!startInfo.RedirectStandardError) startInfo.StandardErrorEncoding = null;
        // The shell starts a process its own way: the list of handles is for the ones this process starts itself.
        if (!startInfo.UseShellExecute) startInfo.InheritedHandles ??= Array.Empty<SafeHandle>();
        // One handle of the null device serves the three streams; the process gets its own copies.
        using var nullDevice = nothing == ChildProcessStreams.None ? null : File.OpenNullHandle();
        if (nothing.HasFlag(ChildProcessStreams.Input)) startInfo.StandardInputHandle = nullDevice;
        if (nothing.HasFlag(ChildProcessStreams.Output)) startInfo.StandardOutputHandle = nullDevice;
        if (nothing.HasFlag(ChildProcessStreams.Error)) startInfo.StandardErrorHandle = nullDevice;
        try
        {
            var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{startInfo.FileName} did not start.");
            return new ChildProcess(process, streams);
        }
        finally
        {
            if (nothing.HasFlag(ChildProcessStreams.Input)) startInfo.StandardInputHandle = null;
            if (nothing.HasFlag(ChildProcessStreams.Output)) startInfo.StandardOutputHandle = null;
            if (nothing.HasFlag(ChildProcessStreams.Error)) startInfo.StandardErrorHandle = null;
        }
    }

    /// <summary>Takes a process that already runs, which this one did not start: none of its streams is read or written here.</summary>
    /// <param name="process">The process, which is released with the result.</param>
    /// <returns>The process, which its owner disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="process"/> is null.</exception>
    public static ChildProcess Attach(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        return new ChildProcess(process, ChildProcessStreams.None);
    }

    /// <summary>
    /// Reads the lines of both outputs as they come, in the order they are read, to their end. The owner reads both
    /// outputs, and reads them this way once.
    /// </summary>
    /// <param name="cancellationToken">Ends the reading; it cannot be started again.</param>
    /// <returns>The lines, each with the output it came from.</returns>
    /// <exception cref="InvalidOperationException">The owner does not read both outputs, or they are read already.</exception>
    public IAsyncEnumerable<ProcessOutputLine> ReadAllLinesAsync(CancellationToken cancellationToken) => Process.ReadAllLinesAsync(cancellationToken);

    /// <summary>Closes the input the owner writes: a process that reads it to its end sees that end. An input that is closed, or whose process ended, is left alone.</summary>
    public void CloseInput()
    {
        try
        {
            Process.StandardInput.Close();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // What was left to write has nowhere to go, or there is no input to close.
        }
    }

    /// <summary>
    /// Ends the process: waits for it to end by itself, then ends it with the processes it started and waits for it to
    /// be gone. It is not disposed.
    /// </summary>
    /// <param name="grace">How long the process may take to end by itself.</param>
    /// <param name="patience">How long to wait for it to be gone once it was ended.</param>
    /// <returns>Whether the process ended; false when it is still there after <paramref name="patience"/>.</returns>
    public Task<bool> StopAsync(TimeSpan grace, TimeSpan patience) => StopAsync(grace, patience, CancellationToken.None);

    /// <summary>
    /// Ends the process: waits for it to end by itself, then ends it with the processes it started and waits for it to
    /// be gone. It is not disposed.
    /// </summary>
    /// <param name="grace">How long the process may take to end by itself.</param>
    /// <param name="patience">How long to wait for it to be gone once it was ended.</param>
    /// <param name="cancellationToken">Ends the wait, not the process.</param>
    /// <returns>Whether the process ended; false when it is still there after <paramref name="patience"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<bool> StopAsync(TimeSpan grace, TimeSpan patience, CancellationToken cancellationToken)
        => await EndsWithinAsync(grace, cancellationToken).ConfigureAwait(false) || await KillAsync(patience, cancellationToken).ConfigureAwait(false);

    /// <summary>Ends the process at once with the processes it started, and waits for it to be gone. It is not disposed.</summary>
    /// <param name="patience">How long to wait for it to be gone.</param>
    /// <returns>Whether the process ended; false when it is still there after <paramref name="patience"/>.</returns>
    public Task<bool> KillAsync(TimeSpan patience) => KillAsync(patience, CancellationToken.None);

    /// <summary>Ends the process at once with the processes it started, and waits for it to be gone. It is not disposed.</summary>
    /// <param name="patience">How long to wait for it to be gone.</param>
    /// <param name="cancellationToken">Ends the wait, not the process.</param>
    /// <returns>Whether the process ended; false when it is still there after <paramref name="patience"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<bool> KillAsync(TimeSpan patience, CancellationToken cancellationToken)
    {
        Kill();
        return EndsWithinAsync(patience, cancellationToken);
    }

    /// <summary>Waits for the end of the process.</summary>
    /// <param name="cancellationToken">Ends the wait, not the process.</param>
    /// <returns>The exit code of the process.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        => (await Process.SafeHandle.WaitForExitAsync(cancellationToken).ConfigureAwait(false)).ExitCode;

    /// <summary>Waits for the end of the process, blocking the thread.</summary>
    /// <param name="timeout">How long to wait at most.</param>
    /// <returns>Whether the process ended; a process that can no longer be asked has.</returns>
    public bool WaitForExit(TimeSpan timeout)
    {
        try
        {
            return Process.WaitForExit(timeout);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            return true;
        }
    }

    /// <summary>Ends the process with the processes it started. One that ended is left alone.</summary>
    public void Kill()
    {
        try
        {
            Process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // It ended in between, or a part of what it started could not be ended.
        }
    }

    private async Task<bool> EndsWithinAsync(TimeSpan time, CancellationToken cancellationToken)
    {
        if (HasExited) return true;
        cancellationToken.ThrowIfCancellationRequested();
        if (time <= TimeSpan.Zero) return false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(time);
            await Process.SafeHandle.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            // It can no longer be asked: it is gone.
            return true;
        }
    }

    /// <summary>Closes the streams the owner read or wrote and releases the process, which is not ended.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Disposing a process leaves open a stream its owner read, and .NET 11.0 never releases the pipe of an output
        // read asynchronously, garbage collection included. An output whose lines are raised as events is closed by
        // the process itself.
        if (_streams.HasFlag(ChildProcessStreams.Input)) Close(static process => process.StandardInput, Process);
        if (_streams.HasFlag(ChildProcessStreams.Output)) Close(static process => process.StandardOutput, Process);
        if (_streams.HasFlag(ChildProcessStreams.Error)) Close(static process => process.StandardError, Process);
        lock (_gate) Process.Dispose();
    }

    private static void Close(Func<Process, IDisposable> stream, Process process)
    {
        try
        {
            stream(process).Dispose();
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ObjectDisposedException)
        {
            // Its lines are raised as events, or what was left to write has nowhere to go: the process ended.
        }
    }
}
