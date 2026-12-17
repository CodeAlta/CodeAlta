using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using CodeAlta.Core.Processes;

namespace CodeAlta.Sandbox.Worker;

/// <summary>A worker with no session protocol after its first message. Only the host trusts the launch request.</summary>
public static class BrowserRelay
{
    internal const int MaxStderrTailBytes = 8 * 1024;
    private static readonly TimeSpan BrowserExitGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PipeDrainWait = TimeSpan.FromSeconds(1);

    /// <summary>Starts a relay in a fresh container, transferring ownership to the caller.</summary>
    /// <exception cref="SandboxUnavailableException">The container could not start.</exception>
    public static async Task<BrowserRelayProcess> StartAsync(ISandboxBackend backend, SandboxPolicy policy, string commandLine,
        BrowserContainerLaunch launch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(launch);
        if (!policy.ExactGrants || !policy.ThroughProxy) throw new SandboxUnavailableException("A browser needs a dedicated sandbox and the session proxy.");
        var process = await backend.StartAsync(policy, commandLine, "http://" + launch.Proxy, cancellationToken).ConfigureAwait(false);
        var stderrTail = new StderrTail(MaxStderrTailBytes);
        var drainStderr = stderrTail.DrainAsync(process.StandardError, CancellationToken.None);
        var waitExit = ObserveExitAsync(process);
        var killed = 0;
        void Kill()
        {
            // BrowserPipe also aborts on protocol errors. A code caused by our own abort is not a crash.
            if (!waitExit.IsCompleted) Volatile.Write(ref killed, 1);
            process.Kill();
        }

        async Task<BrowserRelayDiagnostics> ReadDiagnosticsAsync(TimeSpan wait, CancellationToken token)
        {
            if (wait > TimeSpan.Zero)
            {
                // Both observations share one deadline, including on a broken launch write.
                var done = Volatile.Read(ref killed) == 0 ? Task.WhenAll(drainStderr, waitExit) : drainStderr;
                try { await done.WaitAsync(wait, token).ConfigureAwait(false); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }

            var stderr = stderrTail.Snapshot();
            var exitCode = waitExit.IsCompletedSuccessfully && Volatile.Read(ref killed) == 0 ? waitExit.Result : null;
            return new BrowserRelayDiagnostics(string.IsNullOrEmpty(stderr) ? null : stderr, exitCode);
        }

        try
        {
            using var abort = cancellationToken.Register(Kill);
            var channel = new SandboxWorkerChannel(process.StandardOutput, process.StandardInput);
            await channel.WriteAsync(new SandboxWorkerMessage
            {
                Type = SandboxWorkerMessageTypes.BrowserRelay, Command = launch.Executable, BrowserArguments = [.. launch.Arguments], Firefox = launch.Firefox,
            }, cancellationToken).ConfigureAwait(false);
            return new BrowserRelayProcess(process.StandardInput, process.StandardOutput, Kill, new RelayOwner(process, drainStderr))
            {
                ReadDiagnostics = ReadDiagnosticsAsync,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    var diagnostics = await ReadDiagnosticsAsync(PipeDrainWait, CancellationToken.None).ConfigureAwait(false);
                    var detail = diagnostics.StandardError;
                    if (detail is null && diagnostics.ContainerExitCode is int code and not (0 or -1))
                        detail = BrowserRelayDiagnostics.FormatExitStatus("Container", code);
                    if (detail is not null) throw new SandboxUnavailableException($"{exception.Message}\n{detail}", exception);
                }
            }
            finally
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static Task RunAsync(SandboxWorkerMessage start, Stream input, Stream output, CancellationToken cancellationToken)
        => RunAsync(start, input, output, Stream.Null, cancellationToken);

    internal static async Task RunAsync(SandboxWorkerMessage start, Stream input, Stream output, Stream error, CancellationToken cancellationToken)
    {
        var program = start.Command ?? throw new InvalidDataException();
        var arguments = start.BrowserArguments ?? throw new InvalidDataException();
        if (start.Firefox == true)
        {
            await RunFirefoxAsync(program, arguments, input, output, error, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            using var toBrowser = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var fromBrowser = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var info = new ProcessStartInfo(program, arguments)
            {
                CreateNoWindow = true,
                InheritedHandles = [toBrowser.ClientSafePipeHandle, fromBrowser.ClientSafePipeHandle],
            };
            info.ArgumentList.Add($"--remote-debugging-io-pipes={toBrowser.GetClientHandleAsString()},{fromBrowser.GetClientHandleAsString()}");
            ChildProcess browser;
            try
            {
                browser = ChildProcess.Start(info, ChildProcessStreams.Error, ChildProcessStreams.Input | ChildProcessStreams.Output);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                await TryWriteErrorAsync(error, $"Failed to start browser: {exception.Message}").ConfigureAwait(false);
                return;
            }

            using (browser)
            {
                toBrowser.DisposeLocalCopyOfClientHandle();
                fromBrowser.DisposeLocalCopyOfClientHandle();
                await PumpAsync(browser, input, output, toBrowser, fromBrowser, error, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            // Only descriptor plumbing is shell syntax. The executable and flags are positional arguments.
            var info = new ProcessStartInfo("/bin/sh", ["-c", "exec \"$@\" 3<&0 4>&1 </dev/null >/dev/null", "relay", program, .. arguments]);
            ChildProcess browser;
            try
            {
                browser = ChildProcess.Start(info, ChildProcessStreams.Input | ChildProcessStreams.Output | ChildProcessStreams.Error);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                await TryWriteErrorAsync(error, $"Failed to start browser: {exception.Message}").ConfigureAwait(false);
                return;
            }

            using (browser)
            {
                await PumpAsync(browser, input, output, browser.StandardInput.BaseStream, browser.StandardOutput.BaseStream, error, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunFirefoxAsync(string program, IReadOnlyList<string> arguments, Stream input, Stream output, Stream error, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(program, arguments) { CreateNoWindow = true };
        ChildProcess firefox;
        try
        {
            firefox = ChildProcess.Start(info, ChildProcessStreams.Error, ChildProcessStreams.Input | ChildProcessStreams.Output);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            await TryWriteErrorAsync(error, $"Failed to start browser: {exception.Message}").ConfigureAwait(false);
            return;
        }

        using (firefox)
        {
            var stderrTail = new StderrTail(MaxStderrTailBytes);
            var port = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var drainStderr = stderrTail.DrainAsync(firefox.StandardError.BaseStream, CancellationToken.None, port);
            var exit = firefox.WaitForExitAsync(CancellationToken.None);
            ObserveFault(exit);
            var hostEnded = false;
            string? connectError = null;
            try
            {
                if (await Task.WhenAny(port.Task, exit).WaitAsync(cancellationToken).ConfigureAwait(false) == exit) return;
                var number = await port.Task.ConfigureAwait(false);
                if (number == 0) return;

                // Only use the port. Never connect to a host or path supplied by diagnostics.
                using var socket = new ClientWebSocket();
                socket.Options.Proxy = null;
                var connect = socket.ConnectAsync(new Uri($"ws://127.0.0.1:{number}/session"), cancellationToken);
                ObserveFault(connect);
                if (await Task.WhenAny(connect, exit).ConfigureAwait(false) == exit) return;
                await connect.ConfigureAwait(false);
                hostEnded = await BridgeCoreAsync(socket, input, output, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is WebSocketException or IOException or ObjectDisposedException or InvalidDataException)
            {
                connectError = exception.Message;
            }
            finally
            {
                await FinishAsync(firefox, exit, hostEnded || cancellationToken.IsCancellationRequested, drainStderr, stderrTail, error, connectError).ConfigureAwait(false);
            }
        }
    }

    private static async Task PumpAsync(ChildProcess browser, Stream input, Stream output, Stream toBrowser, Stream fromBrowser, Stream error, CancellationToken token)
    {
        var stderrTail = new StderrTail(MaxStderrTailBytes);
        var drainStderr = stderrTail.DrainAsync(browser.StandardError.BaseStream, CancellationToken.None);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var exit = browser.WaitForExitAsync(CancellationToken.None);
        ObserveFault(exit);
        var toBrowserTask = CopyFlushingAsync(input, toBrowser, stopping.Token);
        var fromBrowserTask = CopyFlushingAsync(fromBrowser, output, stopping.Token);
        ObserveFault(toBrowserTask);
        ObserveFault(fromBrowserTask);
        var hostEnded = false;
        try
        {
            // Helpers can keep the inherited browser pipe open after the main process dies.
            var ended = await Task.WhenAny(toBrowserTask, fromBrowserTask, exit).WaitAsync(token).ConfigureAwait(false);
            hostEnded = ReferenceEquals(ended, toBrowserTask) && toBrowserTask.IsCompletedSuccessfully;
            await ended.ConfigureAwait(false);
            if (ended == exit)
            {
                // A short-lived process may have left its final reply in the pipe.
                try { await fromBrowserTask.WaitAsync(PipeDrainWait, token).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Browser closed its pipe or crashed while a write was in flight; report exit diagnostics below.
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await FinishAsync(browser, exit, hostEnded || token.IsCancellationRequested, drainStderr, stderrTail, error).ConfigureAwait(false);
        }
    }

    private static async Task FinishAsync(ChildProcess browser, Task<int> exit, bool hostEnded, Task drainStderr,
        StderrTail stderrTail, Stream error, string? connectError = null)
    {
        if (hostEnded)
        {
            await browser.KillAsync(BrowserExitGrace).ConfigureAwait(false);
            return;
        }

        // Give a crashing browser time to finish. Never attribute a forced cleanup kill to the browser.
        int? exitCode = null;
        try { exitCode = await exit.WaitAsync(BrowserExitGrace).ConfigureAwait(false); }
        catch (TimeoutException) { await browser.KillAsync(BrowserExitGrace).ConfigureAwait(false); }
        try { await drainStderr.WaitAsync(PipeDrainWait).ConfigureAwait(false); }
        catch (TimeoutException) { }
        await WriteExitDiagnosticsAsync(error, exitCode, stderrTail.Snapshot(), connectError).ConfigureAwait(false);
    }

    private static bool IsSynchronousBlockingStream(Stream stream)
        => stream is FileStream { IsAsync: false } or PipeStream { IsAsync: false };

    internal static Task CopyFlushingAsync(Stream source, Stream destination, CancellationToken token)
    {
        if (IsSynchronousBlockingStream(source))
        {
            return Task.Factory.StartNew(() =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var read = source.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        token.ThrowIfCancellationRequested();
                        destination.Write(buffer, 0, read);
                        destination.Flush();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        return CopyFlushingCoreAsync(source, destination, token);
    }

    private static async Task CopyFlushingCoreAsync(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                await destination.FlushAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static Task BridgeAsync(WebSocket socket, Stream input, Stream output, CancellationToken token)
        => BridgeCoreAsync(socket, input, output, token);

    private static async Task<bool> BridgeCoreAsync(WebSocket socket, Stream input, Stream output, CancellationToken token)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var hostEnded = false;

        async Task SendAsync()
        {
            var reader = new BrowserPipeReader(input);
            try
            {
                while (true)
                {
                    var frame = await reader.ReadAsync(stopping.Token).ConfigureAwait(false);
                    await socket.SendAsync(frame, WebSocketMessageType.Text, true, stopping.Token).ConfigureAwait(false);
                }
            }
            catch (EndOfStreamException)
            {
                hostEnded = true;
            }
        }

        async Task ReceiveAsync()
        {
            var buffer = new byte[32 * 1024];
            var length = 0;
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), stopping.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                length += result.Count;
                if (result.MessageType != WebSocketMessageType.Text || length > BrowserPipeReader.MaximumBytes || buffer.AsSpan(0, result.Count).Contains((byte)0))
                    throw new InvalidDataException("Invalid BiDi message.");
                await output.WriteAsync(buffer.AsMemory(0, result.Count), stopping.Token).ConfigureAwait(false);
                if (!result.EndOfMessage) continue;
                await output.WriteAsync(new byte[1], stopping.Token).ConfigureAwait(false);
                await output.FlushAsync(stopping.Token).ConfigureAwait(false);
                length = 0;
            }
        }

        var sendTask = SendAsync();
        var receiveTask = ReceiveAsync();
        ObserveFault(sendTask);
        ObserveFault(receiveTask);
        try
        {
            var ended = await Task.WhenAny(sendTask, receiveTask).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
            return hostEnded;
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            socket.Abort();
        }
    }

    private static Task WriteExitDiagnosticsAsync(Stream error, int? exitCode, string stderrTail, string? extra = null)
    {
        // The host also retains only the last 8 KiB: keep the exit status even with a full browser tail.
        var builder = new StringBuilder();
        if (!string.IsNullOrEmpty(stderrTail)) builder.Append(stderrTail).Append('\n');
        if (!string.IsNullOrWhiteSpace(extra)) builder.Append(extra.Trim()).Append('\n');
        builder.Append(exitCode is null ? "The browser connection ended unexpectedly." : BrowserRelayDiagnostics.FormatExitStatus("Browser", exitCode));
        return TryWriteErrorAsync(error, builder.ToString());
    }

    internal static async Task TryWriteErrorAsync(Stream error, string message)
    {
        if (ReferenceEquals(error, Stream.Null) || string.IsNullOrEmpty(message)) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(message.EndsWith('\n') ? message : message + "\n");
            await error.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            await error.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
        {
            // The host already closed the error pipe.
        }
    }

    internal static async Task<int?> ObserveExitAsync(ISandboxProcess process, CancellationToken cancellationToken = default)
    {
        try
        {
            return await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static void ObserveFault(Task task)
        => _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private sealed class RelayOwner(ISandboxProcess process, Task drainStderr) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await process.DisposeAsync().ConfigureAwait(false);
            try { await drainStderr.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    /// <summary>Bounded circular byte buffer that drains a stream to EOF without blocking the writer.</summary>
    internal sealed class StderrTail(int capacity)
    {
        private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        private readonly byte[] _buffer = new byte[capacity];
        private readonly Lock _gate = new();
        private int _head;
        private int _count;
        private bool _truncated;

        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            lock (_gate)
            {
                var capacity = _buffer.Length;
                if (data.Length >= capacity)
                {
                    data[^capacity..].CopyTo(_buffer);
                    _head = 0;
                    _count = capacity;
                    _truncated = true;
                    return;
                }

                var overflow = _count + data.Length - capacity;
                if (overflow > 0)
                {
                    _head = (_head + overflow) % capacity;
                    _count -= overflow;
                    _truncated = true;
                }

                var writeIndex = (_head + _count) % capacity;
                var first = Math.Min(data.Length, capacity - writeIndex);
                data[..first].CopyTo(_buffer.AsSpan(writeIndex, first));
                if (first < data.Length) data[first..].CopyTo(_buffer.AsSpan(0, data.Length - first));
                _count += data.Length;
            }
        }

        public Task DrainAsync(Stream stream, CancellationToken cancellationToken, TaskCompletionSource<int>? firefoxPort = null)
        {
            // Synchronous OS pipes (Process.StandardError, AnonymousPipe*Stream) queue a ThreadPool work item
            // per read chunk in Stream.ReadAsync, starving small pools and dropping trailing stderr on exit.
            if (IsSynchronousBlockingStream(stream))
            {
                return Task.Factory.StartNew(() => DrainSynchronous(stream, cancellationToken, firefoxPort),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            return DrainAsynchronousAsync(stream, cancellationToken, firefoxPort);
        }

        private void DrainSynchronous(Stream stream, CancellationToken cancellationToken, TaskCompletionSource<int>? firefoxPort)
        {
            var line = firefoxPort is null ? null : new byte[MaxStderrTailBytes];
            var length = 0;
            var rented = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var read = stream.Read(rented, 0, rented.Length);
                    if (read <= 0) break;
                    ProcessRead(rented.AsSpan(0, read), ref line, ref length, firefoxPort);
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or NotSupportedException)
            {
                // The process exited or its error handle was closed.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
                CompleteFirefoxPort(line, length, firefoxPort);
            }
        }

        private async Task DrainAsynchronousAsync(Stream stream, CancellationToken cancellationToken, TaskCompletionSource<int>? firefoxPort)
        {
            // A single byte reader both finds Firefox's announcement and records all following bytes,
            // including any read ahead. Never buffer an unbounded line while waiting for the endpoint.
            var line = firefoxPort is null ? null : new byte[MaxStderrTailBytes];
            var length = 0;
            var rented = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                int read;
                while ((read = await stream.ReadAsync(rented, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    ProcessRead(rented.AsSpan(0, read), ref line, ref length, firefoxPort);
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or NotSupportedException)
            {
                // The process exited or its error handle was closed.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
                CompleteFirefoxPort(line, length, firefoxPort);
            }
        }

        private void ProcessRead(ReadOnlySpan<byte> chunk, ref byte[]? line, ref int length, TaskCompletionSource<int>? firefoxPort)
        {
            Append(chunk);
            if (line is null) return;
            for (var index = 0; index < chunk.Length; index++)
            {
                var value = chunk[index];
                if (value is (byte)'\n' or (byte)'\r')
                {
                    if (length <= line.Length && FirefoxPort(line.AsSpan(0, length)) is { } port)
                    {
                        firefoxPort!.TrySetResult(port);
                        line = null;
                        break;
                    }
                    length = 0;
                }
                else if (length < line.Length) line[length++] = value;
                else length = line.Length + 1; // Never parse a truncated port number.
            }
        }

        private static void CompleteFirefoxPort(byte[]? line, int length, TaskCompletionSource<int>? firefoxPort)
        {
            if (line is not null) firefoxPort!.TrySetResult(length > line.Length ? 0 : FirefoxPort(line.AsSpan(0, length)) ?? 0);
        }

        private static int? FirefoxPort(ReadOnlySpan<byte> line)
        {
            var marker = "WebDriver BiDi listening on "u8;
            var index = line.IndexOf(marker);
            return index >= 0 && Uri.TryCreate(Utf8.GetString(line[(index + marker.Length)..]), UriKind.Absolute, out var address) &&
                address.Scheme == "ws" && address.IsLoopback && address.Port > 0 ? address.Port : null;
        }

        public string Snapshot()
        {
            byte[] copy;
            bool truncated;
            lock (_gate)
            {
                if (_count == 0) return string.Empty;
                copy = new byte[_count];
                var first = Math.Min(_count, _buffer.Length - _head);
                _buffer.AsSpan(_head, first).CopyTo(copy.AsSpan(0, first));
                if (first < _count) _buffer.AsSpan(0, _count - first).CopyTo(copy.AsSpan(first));
                truncated = _truncated;
            }

            var start = 0;
            if (truncated)
            {
                // Skip leading UTF-8 continuation bytes if truncation split a multi-byte character.
                while (start < copy.Length && start < 3 && (copy[start] & 0xC0) == 0x80) start++;
            }

            var raw = Utf8.GetString(copy, start, copy.Length - start);
            var sanitized = new StringBuilder(raw.Length);
            for (var index = 0; index < raw.Length; index++)
            {
                var ch = raw[index];
                if (ch == '\r')
                {
                    if (index + 1 < raw.Length && raw[index + 1] == '\n') index++;
                    sanitized.Append('\n');
                }
                else if (ch == '\u009b' || (ch == '\u001b' && index + 1 < raw.Length && raw[index + 1] == '['))
                {
                    // Strip CSI sequences, not just ESC (including the single-character C1 form).
                    if (ch == '\u001b') index++;
                    while (index + 1 < raw.Length && raw[index + 1] is >= ' ' and <= '?') index++;
                    if (index + 1 < raw.Length && raw[index + 1] is >= '@' and <= '~') index++;
                }
                else if (ch is '\n' or '\t' || (!char.IsControl(ch) && ch is not (>= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')))
                {
                    sanitized.Append(ch);
                }
            }

            // Invalid input may expand to three-byte replacement characters on decoding.
            var text = sanitized.ToString().Trim();
            var bytes = Utf8.GetByteCount(text);
            var offset = 0;
            while (bytes > _buffer.Length)
            {
                var rune = Rune.GetRuneAt(text, offset);
                bytes -= rune.Utf8SequenceLength;
                offset += rune.Utf16SequenceLength;
            }

            return text[offset..];
        }
    }
}
