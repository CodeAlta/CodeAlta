using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using CodeAlta.Core.Processes;

namespace CodeAlta.Sandbox.Worker;

/// <summary>A worker with no session protocol after its first message. Only the host trusts the launch request.</summary>
public static class BrowserRelay
{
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
        try
        {
            using var abort = cancellationToken.Register(process.Kill);
            var channel = new SandboxWorkerChannel(process.StandardOutput, process.StandardInput);
            await channel.WriteAsync(new SandboxWorkerMessage
            {
                Type = SandboxWorkerMessageTypes.BrowserRelay, Command = launch.Executable, BrowserArguments = [.. launch.Arguments], Firefox = launch.Firefox,
            }, cancellationToken).ConfigureAwait(false);
            return new BrowserRelayProcess(process.StandardInput, process.StandardOutput, process.Kill, process);
        }
        catch
        {
            await process.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task RunAsync(SandboxWorkerMessage start, Stream input, Stream output, CancellationToken cancellationToken)
    {
        var program = start.Command ?? throw new InvalidDataException();
        var arguments = start.BrowserArguments ?? throw new InvalidDataException();
        if (start.Firefox == true)
        {
            var info = new ProcessStartInfo(program, arguments) { CreateNoWindow = true };
            using var firefox = ChildProcess.Start(info, ChildProcessStreams.Error, ChildProcessStreams.Input | ChildProcessStreams.Output);
            try
            {
                // Firefox chooses its port. Never connect to a host or path supplied by its diagnostics.
                while (await firefox.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    const string marker = "WebDriver BiDi listening on ";
                    var index = line.IndexOf(marker, StringComparison.Ordinal);
                    if (index < 0 || !Uri.TryCreate(line[(index + marker.Length)..], UriKind.Absolute, out var address) ||
                        address.Scheme != "ws" || !address.IsLoopback || address.Port <= 0) continue;
                    _ = firefox.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
                    using var socket = new ClientWebSocket();
                    socket.Options.Proxy = null;
                    await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{address.Port}/session"), cancellationToken).ConfigureAwait(false);
                    await BridgeAsync(socket, input, output, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            finally { await firefox.StopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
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
            using var browser = ChildProcess.Start(info, ChildProcessStreams.None, ChildProcessStreams.All);
            toBrowser.DisposeLocalCopyOfClientHandle();
            fromBrowser.DisposeLocalCopyOfClientHandle();
            await PumpAsync(browser, input, output, toBrowser, fromBrowser, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Only descriptor plumbing is shell syntax. The executable and flags are positional arguments.
            var info = new ProcessStartInfo("/bin/sh", ["-c", "exec \"$@\" 3<&0 4>&1 </dev/null >/dev/null", "relay", program, .. arguments]);
            using var browser = ChildProcess.Start(info, ChildProcessStreams.Input | ChildProcessStreams.Output, ChildProcessStreams.Error);
            await PumpAsync(browser, input, output, browser.StandardInput.BaseStream, browser.StandardOutput.BaseStream, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(ChildProcess browser, Stream input, Stream output, Stream toBrowser, Stream fromBrowser, CancellationToken token)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var ended = await Task.WhenAny(
                CopyFlushingAsync(input, toBrowser, stopping.Token),
                CopyFlushingAsync(fromBrowser, output, stopping.Token)).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await browser.StopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    internal static async Task CopyFlushingAsync(Stream source, Stream destination, CancellationToken token)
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

    internal static async Task BridgeAsync(WebSocket socket, Stream input, Stream output, CancellationToken token)
    {
        async Task SendAsync()
        {
            var reader = new BrowserPipeReader(input);
            while (true)
                await socket.SendAsync(await reader.ReadAsync(token).ConfigureAwait(false), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }

        async Task ReceiveAsync()
        {
            var buffer = new byte[32 * 1024];
            var length = 0;
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                length += result.Count;
                if (result.MessageType != WebSocketMessageType.Text || length > BrowserPipeReader.MaximumBytes || buffer.AsSpan(0, result.Count).Contains((byte)0))
                    throw new InvalidDataException("Invalid BiDi message.");
                await output.WriteAsync(buffer.AsMemory(0, result.Count), token).ConfigureAwait(false);
                if (!result.EndOfMessage) continue;
                await output.WriteAsync(new byte[1], token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                length = 0;
            }
        }

        try { await await Task.WhenAny(SendAsync(), ReceiveAsync()).ConfigureAwait(false); }
        finally { socket.Abort(); }
    }
}
