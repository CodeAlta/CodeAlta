using System.Collections.Concurrent;
using System.Text.Json;
using CodeAlta.Agent;

namespace CodeAlta.Sandbox.Worker;

/// <summary>What the worker asks CodeAlta while a tool runs, answered as for a tool that runs in CodeAlta.</summary>
/// <param name="Permission">Answers a permission request of the tool.</param>
/// <param name="CommandGuard">Says why a command is refused before any permission, or null; null when no guard applies.</param>
public sealed record SandboxToolHost(AgentPermissionRequestHandler Permission, Func<string, string, CancellationToken, ValueTask<string?>>? CommandGuard);

/// <summary>A background command run by a sandbox worker.</summary>
public sealed class SandboxedProcess
{
    private readonly Action _kill;

    internal SandboxedProcess(Action kill, Action<string> onOutput)
    {
        _kill = kill;
        OnOutput = onOutput;
    }

    /// <summary>Gets the id of the shell of the command, once it started; null before, or when it could not start.</summary>
    public int? ProcessId { get; internal set; }

    /// <summary>Gets the task that ends with the exit code of the command, <c>-1</c> when it could not run; it never faults.</summary>
    public Task<int> Completion => Exit.Task;

    internal TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Action<string> OnOutput { get; }

    /// <summary>Ends the command and the processes it started.</summary>
    public void Kill() => _kill();
}

/// <summary>The worker of a sandboxed session, as CodeAlta talks to it: tool calls, and background commands.</summary>
public sealed class SandboxWorkerClient : IAsyncDisposable
{
    private static readonly TimeSpan DiagnosticsWait = TimeSpan.FromSeconds(1);

    private readonly SandboxWorkerChannel _channel;
    private readonly ISandboxProcess? _process;
    private readonly BrowserRelay.StderrTail? _stderr;
    private readonly Task? _draining;
    private readonly Task<int?>? _exit;
    private readonly ConcurrentDictionary<long, Call> _calls = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<SandboxWorkerMessage>> _files = new();
    private readonly ConcurrentDictionary<long, SandboxedProcess> _processes = new();
    private readonly TaskCompletionSource<string?> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationToken _closingToken;
    private readonly CancellationTokenSource _closing = new();
    private int _disposed;
    private int _ending;
    private readonly Task _reading;
    private long _nextId;
    private string? _ended;

    private SandboxWorkerClient(SandboxWorkerChannel channel, ISandboxProcess? process)
    {
        _closingToken = _closing.Token;
        _channel = channel;
        _process = process;
        if (process is not null)
        {
            _stderr = new BrowserRelay.StderrTail(BrowserRelay.MaxStderrTailBytes);
            _draining = _stderr.DrainAsync(process.StandardError, _closingToken);
            _exit = BrowserRelay.ObserveExitAsync(process, _closingToken);
        }

        _reading = Task.Run(ReadAsync);
    }

    /// <summary>Gets or sets how long the worker has to stop a call it is told to cancel; past it, the worker is ended.</summary>
    internal TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets whether the worker is gone: its process ended, or it broke the protocol.</summary>
    public bool HasEnded => Volatile.Read(ref _ending) != 0 || Volatile.Read(ref _ended) is not null;

    /// <summary>Gets the process id of the worker as it reported it, once it is ready.</summary>
    public int? WorkerProcessId { get; private set; }

    /// <summary>Starts the worker of a session in a sandbox and waits until it is ready.</summary>
    /// <param name="backend">The sandbox.</param>
    /// <param name="policy">The policy of the session.</param>
    /// <param name="commandLine">The command line of the worker: an executable of CodeAlta and <see cref="SandboxWorker.Option"/>.</param>
    /// <param name="proxyEndpoint">The proxy of <see cref="SandboxNetwork.Hosts"/>, or null.</param>
    /// <param name="init">What the worker runs the tools of: the session, its provider and its folders.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The worker.</returns>
    /// <exception cref="SandboxUnavailableException">The sandbox or the worker did not start.</exception>
    public static async Task<SandboxWorkerClient> StartAsync(ISandboxBackend backend, SandboxPolicy policy, string commandLine, string? proxyEndpoint,
        SandboxWorkerInit init, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(init);
        var process = await backend.StartAsync(policy, commandLine, proxyEndpoint, cancellationToken).ConfigureAwait(false);
        var client = new SandboxWorkerClient(new SandboxWorkerChannel(process.StandardOutput, process.StandardInput), process);
        try
        {
            await client.InitializeAsync(init, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Connects to a worker that runs on two streams (the worker of tests, which runs without a sandbox).</summary>
    /// <param name="fromWorker">What the worker writes.</param>
    /// <param name="toWorker">What is written to the worker.</param>
    /// <param name="init">What the worker runs the tools of.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The worker.</returns>
    internal static async Task<SandboxWorkerClient> ConnectAsync(Stream fromWorker, Stream toWorker, SandboxWorkerInit init, CancellationToken cancellationToken)
    {
        var client = new SandboxWorkerClient(new SandboxWorkerChannel(fromWorker, toWorker), null);
        await client.InitializeAsync(init, cancellationToken).ConfigureAwait(false);
        return client;
    }

    /// <summary>Reads or writes a browser file as bytes, never as a path the host would open.</summary>
    /// <exception cref="IOException">The worker ended or refused the file.</exception>
    public async Task<byte[]> BrowserFileAsync(string path, string root, byte[]? bytes, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        if (bytes is { Length: > CodeAlta.Core.Processes.BrowserContainer.MaximumFileBytes }) throw new IOException("The browser file exceeds 64 MiB.");
        var reply = new TaskCompletionSource<SandboxWorkerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _files[id] = reply;
        try
        {
            if (Volatile.Read(ref _ended) is { } ended) throw new IOException(ended);
            try
            {
                await _channel.WriteAsync(new SandboxWorkerMessage
                {
                    Type = SandboxWorkerMessageTypes.BrowserFile, Id = id, Text = path, Folder = root, Bytes = bytes,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
            {
                throw new IOException(await WriteFailedAsync(exception).ConfigureAwait(false), exception);
            }
            var result = await reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.Error is { } error) throw new IOException(error);
            return result.Bytes ?? [];
        }
        finally { _files.TryRemove(id, out _); }
    }

    /// <summary>Runs a tool in the worker.</summary>
    /// <param name="invocation">The call, as the session gives it.</param>
    /// <param name="host">What answers the questions of the tool.</param>
    /// <param name="cancellationToken">Cancels the call: the worker stops the tool, and its result says so.</param>
    /// <returns>The result of the tool; a failure when the worker is gone.</returns>
    public async Task<AgentToolResult> InvokeAsync(AgentToolInvocation invocation, SandboxToolHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(host);
        if (Volatile.Read(ref _ended) is { } ended) return Failure(invocation.ToolName, ended);
        var id = Interlocked.Increment(ref _nextId);
        var call = new Call(invocation, host);
        _calls[id] = call;
        try
        {
            // End may have run between the first check and registration. Don't write to a dead worker.
            if (Volatile.Read(ref _ended) is { } late) return Failure(invocation.ToolName, late);
            await _channel.WriteAsync(new SandboxWorkerMessage
            {
                Type = SandboxWorkerMessageTypes.Invoke, Id = id, Tool = invocation.ToolName, ToolCallId = invocation.ToolCallId, Arguments = invocation.Arguments,
            }, _closingToken).ConfigureAwait(false);
            await using var cancel = cancellationToken.Register(() => _ = WriteQuietlyAsync(new SandboxWorkerMessage { Type = SandboxWorkerMessageTypes.Cancel, Id = id }));
            try
            {
                return await call.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Told to stop, the worker has a while to say so; one that does not answer is ended, with what it runs.
                try
                {
                    return await call.Result.Task.WaitAsync(CancelGrace, _closingToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    End("The worker of the sandbox did not stop a canceled call.");
                    return Failure(invocation.ToolName, "it was canceled, and the worker of the sandbox did not stop it.");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException or OperationCanceledException)
        {
            return Failure(invocation.ToolName, await WriteFailedAsync(exception).ConfigureAwait(false));
        }
        finally
        {
            _calls.TryRemove(id, out _);
        }
    }

    /// <summary>Starts a background command in the worker.</summary>
    /// <param name="command">The command line, for the shell of the tools.</param>
    /// <param name="folder">The folder it runs in.</param>
    /// <param name="onOutput">Receives what it writes, as it comes.</param>
    /// <returns>The command.</returns>
    public SandboxedProcess StartProcess(string command, string folder, Action<string> onOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(onOutput);
        var id = Interlocked.Increment(ref _nextId);
        var process = new SandboxedProcess(() => _ = WriteQuietlyAsync(new SandboxWorkerMessage { Type = SandboxWorkerMessageTypes.Kill, Id = id }), onOutput);
        if (Volatile.Read(ref _ended) is { } ended)
        {
            onOutput($"The sandbox of the session ended: {ended}{Environment.NewLine}");
            process.Exit.TrySetResult(-1);
            return process;
        }

        _processes[id] = process;
        // The worker may have ended between the check and the registration, after End completed the commands it had.
        if (Volatile.Read(ref _ended) is { } late && _processes.TryRemove(id, out _))
        {
            onOutput($"The sandbox of the session ended: {late}{Environment.NewLine}");
            process.Exit.TrySetResult(-1);
            return process;
        }

        _ = WriteQuietlyAsync(new SandboxWorkerMessage { Type = SandboxWorkerMessageTypes.Start, Id = id, Command = command, Folder = folder });
        return process;
    }

    /// <summary>Ends the worker and everything it runs.</summary>
    /// <returns>A task that completes once the worker is gone.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        End("The sandbox of the session was closed.");
        await _closing.CancelAsync().ConfigureAwait(false);
        if (_process is not null) await _process.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _reading.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException or InvalidDataException)
        {
            // The reader stops with its stream.
        }

        if (_draining is not null)
        {
            try
            {
                await _draining.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        _closing.Dispose();
    }

    private async Task InitializeAsync(SandboxWorkerInit init, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await SendInitAsync(init, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            var failure = await _ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (failure is not null) throw new SandboxUnavailableException(failure);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SandboxUnavailableException("The worker of the sandbox did not answer.", exception);
        }
    }

    private async Task SendInitAsync(SandboxWorkerInit init, CancellationToken cancellationToken)
    {
        try
        {
            // Once the first frame starts, a synchronous pipe write cannot be cancelled. Ending the
            // worker closes its read end even when it never starts reading the initialization message.
            using var abort = _process is null ? default : cancellationToken.Register(_process.Kill);
            await _channel.WriteAsync(new SandboxWorkerMessage
            {
                Type = SandboxWorkerMessageTypes.Init,
                SessionId = init.SessionId,
                ProviderId = init.ProviderId,
                WorkingDirectory = init.WorkingDirectory,
                WritableRoots = [.. init.WritableRoots],
                ProtectedRoots = init.ProtectedRoots.Count > 0 ? [.. init.ProtectedRoots] : null,
                Scratchpad = init.Scratchpad,
                TemporaryFolders = [.. init.TemporaryFolders],
                Home = init.Home,
                CommandGuard = init.CommandGuard,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reason = await WriteFailedAsync(exception).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new SandboxUnavailableException(reason, exception);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _channel.ReadAsync().ConfigureAwait(false) is { } message)
            {
                Dispatch(message);
            }

            Volatile.Write(ref _ending, 1);
            End(await FormatEndedReasonAsync("The worker of the sandbox ended.").ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidDataException or JsonException)
        {
            Volatile.Write(ref _ending, 1);
            End(await FormatEndedReasonAsync($"The worker of the sandbox stopped: {exception.Message}").ConfigureAwait(false));
        }
    }

    private void Dispatch(SandboxWorkerMessage message)
    {
        switch (message.Type)
        {
            case SandboxWorkerMessageTypes.BrowserFile when _files.TryGetValue(message.Id, out var transfer):
                transfer.TrySetResult(message);
                break;
            case SandboxWorkerMessageTypes.Ready:
                WorkerProcessId = message.ProcessId;
                _ready.TrySetResult(null);
                break;
            case SandboxWorkerMessageTypes.Result when _calls.TryGetValue(message.Id, out var call):
                var result = message.Payload?.Deserialize(AgentJsonSerializerContext.Default.AgentToolResult)
                    ?? new AgentToolResult(false, [], "The sandbox gave no result.");
                call.Result.TrySetResult(FromSandbox(result));
                break;
            case SandboxWorkerMessageTypes.Progress when _calls.TryGetValue(message.Id, out var running) && running.Invocation.Progress is { } progress:
                // What the tool writes while it runs: the session shows it, as for a tool that runs in CodeAlta.
                _ = progress(new AgentToolProgressUpdate(message.Text ?? string.Empty, message.Details), CancellationToken.None).AsTask();
                break;
            case SandboxWorkerMessageTypes.Permission:
                _ = AnswerPermissionAsync(message);
                break;
            case SandboxWorkerMessageTypes.Guard:
                _ = AnswerGuardAsync(message);
                break;
            case SandboxWorkerMessageTypes.Started when _processes.TryGetValue(message.Id, out var started):
                started.ProcessId = message.ProcessId;
                break;
            case SandboxWorkerMessageTypes.Output when _processes.TryGetValue(message.Id, out var writing):
                writing.OnOutput(message.Text ?? string.Empty);
                break;
            case SandboxWorkerMessageTypes.Exited when _processes.TryRemove(message.Id, out var exited):
                if (message.Error is { } error) exited.OnOutput(error + Environment.NewLine);
                exited.Exit.TrySetResult(message.ExitCode ?? -1);
                break;
        }
    }

    // A question of the worker belongs to the call that runs: with several calls at once, the first that has a host
    // answers; the decision is bound by the permission service to the request it names.
    private async Task AnswerPermissionAsync(SandboxWorkerMessage message)
    {
        AgentPermissionDecision decision;
        try
        {
            var request = message.Payload?.Deserialize(AgentJsonSerializerContext.Default.AgentPermissionRequest)
                ?? throw new InvalidDataException("The sandbox asked a permission without a request.");
            var call = FindCall(request.InteractionId);
            decision = call is null
                ? AgentPermissionDecision.DeniedUnattended("no call of the sandbox of this session waits for this request")
                : await call.Host.Permission(request with { ProviderId = call.Invocation.ProviderId, SessionId = call.Invocation.SessionId }, _closingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or OperationCanceledException)
        {
            decision = AgentPermissionDecision.DeniedUnattended("the sandbox of this session could not put the request to the user");
        }

        await WriteQuietlyAsync(new SandboxWorkerMessage
        {
            Type = SandboxWorkerMessageTypes.Decision,
            Id = message.Id,
            Payload = JsonSerializer.SerializeToElement(decision, AgentJsonSerializerContext.Default.AgentPermissionDecision),
        }).ConfigureAwait(false);
    }

    private async Task AnswerGuardAsync(SandboxWorkerMessage message)
    {
        string? refusal = null;
        try
        {
            if (_calls.Values.FirstOrDefault(static call => call.Host.CommandGuard is not null) is { Host.CommandGuard: { } guard })
                refusal = await guard(message.Command ?? string.Empty, message.Folder ?? string.Empty, _closingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            refusal = "The session is closing.";
        }

        await WriteQuietlyAsync(new SandboxWorkerMessage { Type = SandboxWorkerMessageTypes.GuardAnswer, Id = message.Id, Refusal = refusal }).ConfigureAwait(false);
    }

    private Call? FindCall(string interactionId)
        => _calls.Values.FirstOrDefault(call => string.Equals(call.Invocation.ToolCallId, interactionId, StringComparison.Ordinal))
           ?? _calls.Values.FirstOrDefault();

    private void End(string reason)
    {
        Volatile.Write(ref _ending, 1);
        if (Interlocked.CompareExchange(ref _ended, reason, null) is not null) return;
        _ready.TrySetResult(reason);
        foreach (var file in _files.Values) file.TrySetResult(new SandboxWorkerMessage { Type = SandboxWorkerMessageTypes.BrowserFile, Error = reason });
        foreach (var call in _calls.Values) call.Result.TrySetResult(Failure(call.Invocation.ToolName, reason));
        foreach (var process in _processes.Values)
        {
            process.OnOutput(reason + Environment.NewLine);
            process.Exit.TrySetResult(-1);
        }

        _processes.Clear();
    }

    private async Task WriteQuietlyAsync(SandboxWorkerMessage message)
    {
        try
        {
            await _channel.WriteAsync(message, _closingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException or OperationCanceledException)
        {
            await WriteFailedAsync(exception).ConfigureAwait(false);
        }
    }

    private async Task<string> WriteFailedAsync(Exception exception)
    {
        Volatile.Write(ref _ending, 1);
        if (Volatile.Read(ref _ended) is { } ended) return ended;
        var reason = await FormatEndedReasonAsync($"The worker of the sandbox stopped: {exception.Message}").ConfigureAwait(false);
        End(reason);
        return Volatile.Read(ref _ended) ?? reason;
    }

    private async Task<string> FormatEndedReasonAsync(string summary)
    {
        if (_process is null || Volatile.Read(ref _disposed) != 0 || _closingToken.IsCancellationRequested) return summary;
        try
        {
            await Task.WhenAll(_draining!, _exit!).WaitAsync(DiagnosticsWait, _closingToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException)
        {
        }

        if (Volatile.Read(ref _disposed) != 0) return summary;
        var stderr = _stderr!.Snapshot();
        var exitCode = _exit!.IsCompletedSuccessfully ? _exit.Result : null;
        var status = exitCode is int code and not (0 or -1)
            ? CodeAlta.Core.Processes.BrowserRelayDiagnostics.FormatExitStatus("Worker", code)
            : null;
        if (status is not null && !string.IsNullOrEmpty(stderr)) return $"{summary} {status}\n{stderr}";
        if (status is not null) return $"{summary} {status}";
        if (!string.IsNullOrEmpty(stderr)) return $"{summary}\n{stderr}";
        return summary;
    }

    private static AgentToolResult Failure(string tool, string reason) => new(false, [], $"{tool} did not run: {reason}");

    // What the worker answers comes from the sandbox, where any process may speak for it: its text and the bytes of its
    // images pass, never a path or a link that CodeAlta would read or follow with the rights of the user.
    internal static AgentToolResult FromSandbox(AgentToolResult result)
    {
        var items = result.Items.Select(static item => item switch
        {
            AgentToolResultItem.Text or AgentToolResultItem.Image => item,
            AgentToolResultItem.ImageUrl { Url: var url } when url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) => item,
            _ => new AgentToolResultItem.Text("[An item of the result that names a file or a link was left out: the sandbox gives text and images only.]"),
        }).ToArray();
        return result with { Items = items };
    }

    private sealed class Call(AgentToolInvocation invocation, SandboxToolHost host)
    {
        public AgentToolInvocation Invocation { get; } = invocation;

        public SandboxToolHost Host { get; } = host;

        public TaskCompletionSource<AgentToolResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>What the worker of a session runs its tools for.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProviderId">The provider of the session.</param>
/// <param name="WorkingDirectory">Its working directory.</param>
/// <param name="WritableRoots">The folders its file tools write in.</param>
/// <param name="Scratchpad">Its scratchpad folder, or null.</param>
/// <param name="Home">The home folder of the user, whose settings the file tools do not write; null for none.</param>
/// <param name="CommandGuard">Whether commands go through the guard of the host before any permission.</param>
public sealed record SandboxWorkerInit(string SessionId, string ProviderId, string WorkingDirectory, IReadOnlyList<string> WritableRoots, string? Scratchpad, string? Home, bool CommandGuard)
{
    /// <summary>
    /// Gets the temporary folders of the sandbox its file tools write in, as its commands do: the one of the session
    /// (<see cref="SandboxPolicy.Temp"/>).
    /// </summary>
    public IReadOnlyList<string> TemporaryFolders { get; init; } = [];

    /// <summary>
    /// Gets the files and folders its file tools never write inside the folders they write in: what the project of the
    /// session keeps from it (<see cref="SandboxSessionFolders.Protected"/>), as its commands do not write them either.
    /// </summary>
    public IReadOnlyList<string> ProtectedRoots { get; init; } = [];
}
