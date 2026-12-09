using System.Text.Json;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Harness;

/// <summary>
/// A tool call an agent harness made in an answer it gave the session: one of its own tools, whose result it gives,
/// or a tool of CodeAlta, which it asks the session to run through the MCP server of the session.
/// </summary>
public sealed class HarnessToolCall
{
    private readonly Lock _gate;
    private string _name;
    private JsonElement _arguments;
    private bool _isCodeAltaTool;

    internal HarnessToolCall(Lock gate, string id, string name, JsonElement arguments, bool isCodeAltaTool, long generation)
    {
        _gate = gate;
        Id = id;
        _name = name;
        _arguments = arguments;
        _isCodeAltaTool = isCodeAltaTool;
        Generation = generation;
    }

    internal long Generation { get; }

    /// <summary>Gets the identifier of the call, the one of its tool call part.</summary>
    public string Id { get; }

    /// <summary>Gets the name the session knows the tool by.</summary>
    public string Name
    {
        get
        {
            lock (_gate)
            {
                return _name;
            }
        }
    }

    /// <summary>Gets the arguments of the call.</summary>
    public JsonElement Arguments
    {
        get
        {
            lock (_gate)
            {
                return _arguments;
            }
        }
    }

    /// <summary>Gets whether the tool is one of CodeAlta, which the session runs.</summary>
    public bool IsCodeAltaTool
    {
        get
        {
            lock (_gate)
            {
                return _isCodeAltaTool;
            }
        }
    }

    internal string UnsafeName { get => _name; set => _name = value; }

    internal JsonElement UnsafeArguments { get => _arguments; set => _arguments = value; }

    internal bool UnsafeIsCodeAltaTool { get => _isCodeAltaTool; set => _isCodeAltaTool = value; }

    internal TaskCompletionSource<AgentToolResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<HarnessPendingMcpCall> McpCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool McpMatched { get; set; }

    internal AgentToolProgressHandler? Progress { get; set; }

    internal List<string> BufferedProgress { get; } = [];

    internal Action<AgentMessagePart.ToolCall>? OnUpdated { get; set; }

    internal Lock NotifyGate { get; } = new();

    internal long Revision { get; set; }

    internal long LastDeliveredRevision { get; set; }

    /// <summary>Gets whether an actual invocation from CodeAlta's MCP server has been matched to this call.</summary>
    public bool IsMcpMatched => McpCall.Task.IsCompletedSuccessfully;

    /// <summary>Gets whether the call has its result.</summary>
    public bool IsCompleted => Result.Task.IsCompleted;
}

/// <summary>A call of a tool of CodeAlta by the harness, waiting for the session to run it.</summary>
internal sealed class HarnessPendingMcpCall(HarnessMcpToolCall call)
{
    public HarnessMcpToolCall Call { get; } = call;

    public TaskCompletionSource<AgentToolResult> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Presents the tool calls of an agent harness that runs its own loop to the session as calls it runs itself, so that
/// the session shows, records and replays them as it does for any provider (see <see cref="IAgentProviderToolHost" />).
/// </summary>
/// <remarks>
/// <para>
/// The executor registers each tool call it returns in an answer (<see cref="Register" />). The session then resolves
/// it (<see cref="Resolve" />): a call of the harness's own tool waits for the result the harness gives
/// (<see cref="Complete" />); a call of a tool of CodeAlta waits for the harness to call it through the MCP server of
/// the session (<see cref="CallFromMcpAsync" />), runs it, and gives the result back to the harness.
/// </para>
/// <para>
/// An MCP call names no tool call: it is matched to the oldest call of the same tool and arguments that waits for one,
/// else to the oldest of the same tool. The call of the harness and its MCP call come by two channels, so an MCP call may
/// come first: it waits <see cref="MatchGrace"/> for its call. A call that matches none then (a sub-agent of the harness)
/// is run by itself.
/// </para>
/// </remarks>
public sealed class HarnessToolCallBridge
{
    /// <summary>
    /// How long an MCP call that matches no call yet waits for one to be registered: the harness tells its call and makes
    /// its MCP call by two channels, and under load the MCP call comes first. Run by itself, a call has not the run of the
    /// session, and a script of <c>exec</c> has no <c>tools</c>.
    /// </summary>
    public static readonly TimeSpan MatchGrace = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, HarnessToolCall> _calls = new(StringComparer.Ordinal);
    private readonly List<HarnessToolCall> _order = [];

    // Completed, and replaced, at each registration or generation advance: a waiting MCP call wakes immediately.
    private TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _generation;

    /// <summary>Gets the current run generation.</summary>
    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// Advances the run generation and wakes waiting MCP calls so calls from an earlier run cannot match or fall back
    /// into a newer run.
    /// </summary>
    /// <returns>The new generation identifier.</returns>
    public long AdvanceGeneration()
    {
        lock (_gate)
        {
            var generation = ++_generation;
            SignalRegisteredLocked();
            return generation;
        }
    }

    /// <summary>
    /// Registers a tool call of an answer of the harness.
    /// </summary>
    /// <param name="callId">The identifier of the tool call part.</param>
    /// <param name="name">The name the session knows the tool by.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="isCodeAltaTool">Whether the tool is one of CodeAlta.</param>
    /// <returns>The call.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="callId" /> or <paramref name="name" /> is empty.</exception>
    public HarnessToolCall Register(string callId, string name, JsonElement arguments, bool isCodeAltaTool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            if (_calls.TryGetValue(callId, out var existing))
            {
                return existing;
            }

            var call = new HarnessToolCall(_gate, callId, name, arguments.Clone(), isCodeAltaTool, _generation);
            _calls[callId] = call;
            _order.Add(call);
            SignalRegisteredLocked();
            return call;
        }
    }

    /// <summary>
    /// Updates the name, arguments or CodeAlta-tool classification of a registered call when the harness sends refined
    /// metadata after announcing it (for example an ACP <c>tool_call_update</c> supplying <c>rawInput</c>, <c>name</c>
    /// or <c>locations</c>). Once an MCP invocation has been matched to the call, its MCP name and arguments stay authoritative.
    /// </summary>
    /// <param name="callId">The identifier of the call.</param>
    /// <param name="name">The updated tool name.</param>
    /// <param name="arguments">The updated arguments.</param>
    /// <param name="isCodeAltaTool">Whether the call is now recognized as a tool of CodeAlta.</param>
    /// <returns><see langword="true" /> when the call was updated; otherwise <see langword="false" />.</returns>
    public bool Update(string callId, string name, JsonElement arguments, bool isCodeAltaTool)
    {
        if (string.IsNullOrWhiteSpace(callId) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        HarnessToolCall? updatedCall = null;
        AgentMessagePart.ToolCall? snapshot = null;
        long revision = 0;
        var changed = false;
        var promoted = false;
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call) || call.Result.Task.IsCompleted || call.McpMatched)
            {
                return false;
            }

            var nextArguments = IsEmptyObject(arguments) && !IsEmptyObject(call.UnsafeArguments)
                ? call.UnsafeArguments
                : arguments.Clone();
            var nextIsCodeAlta = call.UnsafeIsCodeAltaTool || isCodeAltaTool;
            promoted = !call.UnsafeIsCodeAltaTool && nextIsCodeAlta;
            changed = !string.Equals(call.UnsafeName, name, StringComparison.Ordinal) ||
                      !JsonElement.DeepEquals(call.UnsafeArguments, nextArguments);
            if (!changed && !promoted)
            {
                return false;
            }

            call.UnsafeName = name;
            call.UnsafeArguments = nextArguments;
            call.UnsafeIsCodeAltaTool = nextIsCodeAlta;
            if (promoted || (nextIsCodeAlta && changed))
            {
                SignalRegisteredLocked();
            }

            if (changed)
            {
                revision = ++call.Revision;
                updatedCall = call;
                snapshot = new AgentMessagePart.ToolCall(call.Id, name, nextArguments);
            }
        }

        if (updatedCall is not null && snapshot is not null)
        {
            NotifyUpdated(updatedCall, revision, snapshot);
        }

        return true;
    }

    /// <summary>
    /// Returns the latest known form of <paramref name="toolCall" /> when its name or arguments changed since it was
    /// registered, or <see langword="null" /> when unchanged or unknown.
    /// </summary>
    /// <param name="toolCall">The tool call part.</param>
    public AgentMessagePart.ToolCall? GetCurrent(AgentMessagePart.ToolCall toolCall)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        lock (_gate)
        {
            if (!_calls.TryGetValue(toolCall.CallId, out var call))
            {
                return null;
            }

            return SnapshotIfChangedLocked(call, toolCall);
        }
    }

    /// <summary>
    /// Subscribes to updates of a registered call's name or arguments while it runs, or returns <see langword="null" />
    /// when the call is not registered or already completed.
    /// </summary>
    /// <param name="callId">The identifier of the call.</param>
    /// <param name="onUpdated">Called in order with the updated tool call whenever its name or arguments change.</param>
    public IDisposable? SubscribeUpdates(string callId, Action<AgentMessagePart.ToolCall> onUpdated)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentNullException.ThrowIfNull(onUpdated);
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call) || call.Result.Task.IsCompleted)
            {
                return null;
            }

            call.OnUpdated += onUpdated;
            return new UpdateSubscription(_gate, call, onUpdated);
        }
    }

    /// <summary>
    /// Atomically reads the latest known form of <paramref name="toolCall" /> and subscribes to subsequent updates of
    /// its name or arguments while it runs.
    /// </summary>
    /// <param name="toolCall">The tool call part.</param>
    /// <param name="onUpdated">Called in order with the updated tool call whenever its name or arguments change.</param>
    /// <param name="current">Receives the latest known form if it already differs from <paramref name="toolCall" />, else <see langword="null" />.</param>
    public IDisposable? SubscribeUpdates(
        AgentMessagePart.ToolCall toolCall,
        Action<AgentMessagePart.ToolCall> onUpdated,
        out AgentMessagePart.ToolCall? current)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(onUpdated);
        lock (_gate)
        {
            if (!_calls.TryGetValue(toolCall.CallId, out var call))
            {
                current = null;
                return null;
            }

            current = SnapshotIfChangedLocked(call, toolCall);
            if (call.Result.Task.IsCompleted)
            {
                return null;
            }

            call.OnUpdated += onUpdated;
            return new UpdateSubscription(_gate, call, onUpdated);
        }
    }

    private static AgentMessagePart.ToolCall? SnapshotIfChangedLocked(HarnessToolCall call, AgentMessagePart.ToolCall baseline)
        => string.Equals(call.UnsafeName, baseline.Name, StringComparison.Ordinal) &&
           JsonElement.DeepEquals(call.UnsafeArguments, baseline.Arguments)
            ? null
            : new AgentMessagePart.ToolCall(baseline.CallId, call.UnsafeName, call.UnsafeArguments);

    // Delivers updates strictly in revision order per call without holding _gate across subscriber callbacks.
    private void NotifyUpdated(HarnessToolCall call, long revision, AgentMessagePart.ToolCall snapshot)
    {
        lock (call.NotifyGate)
        {
            if (revision <= call.LastDeliveredRevision)
            {
                return;
            }

            Action<AgentMessagePart.ToolCall>? handler;
            lock (_gate)
            {
                handler = call.OnUpdated;
            }

            call.LastDeliveredRevision = revision;
            handler?.Invoke(snapshot);
        }
    }

    private void SignalRegisteredLocked()
    {
        var registered = _registered;
        _registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registered.TrySetResult();
    }

    private static bool IsEmptyObject(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using var enumerator = element.EnumerateObject();
        return !enumerator.MoveNext();
    }

    private sealed class UpdateSubscription(Lock gate, HarnessToolCall call, Action<AgentMessagePart.ToolCall> handler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (gate)
            {
                call.OnUpdated -= handler;
            }
        }
    }

    /// <summary>Returns a registered call, or <see langword="null" />.</summary>
    /// <param name="callId">The identifier of the call.</param>
    public HarnessToolCall? Find(string callId)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(callId);
        }
    }

    /// <summary>Notes that the harness started to run a call.</summary>
    /// <param name="callId">The identifier of the call.</param>
    public void MarkStarted(string callId) => Find(callId)?.Started.TrySetResult();

    /// <summary>Gives the result the harness gave for a call of its own tool, or for a call it answered itself.</summary>
    /// <param name="callId">The identifier of the call.</param>
    /// <param name="result">The result.</param>
    /// <returns>Whether the call was waiting for it.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="result" /> is <see langword="null" />.</exception>
    public bool Complete(string callId, AgentToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call))
            {
                return false;
            }

            call.Started.TrySetResult();
            var settled = call.Result.TrySetResult(result);
            call.McpCall.TrySetCanceled();
            return settled;
        }
    }

    /// <summary>Shows output of a call while it runs (what a command writes).</summary>
    /// <param name="callId">The identifier of the call.</param>
    /// <param name="delta">The output.</param>
    /// <param name="cancellationToken">A token to cancel the report.</param>
    public async ValueTask ReportProgressAsync(string callId, string delta, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(delta) || Find(callId) is not { } call)
        {
            return;
        }

        AgentToolProgressHandler? progress;
        lock (_gate)
        {
            progress = call.Progress;
            if (progress is null)
            {
                call.BufferedProgress.Add(delta);
                return;
            }
        }

        await progress(new AgentToolProgressUpdate(delta), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends every call that waits for its result with a failure: the harness stopped, or the turn was given up.</summary>
    /// <param name="message">What the failures say.</param>
    public void FailOutstanding(string message)
    {
        var failure = Failure(message);
        // Settle Result and McpCall under _gate atomically with MatchAndHandoff and Complete; all TaskCompletionSources
        // use RunContinuationsAsynchronously so no continuation runs under _gate.
        lock (_gate)
        {
            foreach (var call in _order)
            {
                call.Started.TrySetResult();
                call.Result.TrySetResult(failure);
                call.McpCall.TrySetCanceled();
            }
        }
    }

    /// <summary>
    /// Gives a result to every call of the harness's own tools that waits for one: the harness went on without
    /// reporting their end. A result it reports later for one of them is ignored.
    /// </summary>
    /// <param name="result">The result of those calls.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="result" /> is <see langword="null" />.</exception>
    public void CompleteOwnOutstanding(AgentToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            foreach (var call in _order)
            {
                if (!call.UnsafeIsCodeAltaTool && !call.Result.Task.IsCompleted)
                {
                    call.Started.TrySetResult();
                    call.Result.TrySetResult(result);
                    call.McpCall.TrySetCanceled();
                }
            }
        }
    }

    /// <summary>Forgets the calls that have their result.</summary>
    public void ForgetCompleted()
    {
        lock (_gate)
        {
            _order.RemoveAll(call =>
            {
                if (!call.Result.Task.IsCompleted)
                {
                    return false;
                }

                _calls.Remove(call.Id);
                return true;
            });
        }
    }

    /// <summary>Gets whether a call waits for its result.</summary>
    public bool HasOutstandingCalls
    {
        get
        {
            lock (_gate)
            {
                return _order.Exists(static call => !call.Result.Task.IsCompleted);
            }
        }
    }

    /// <summary>
    /// Returns the definition that runs a tool call of an answer of the harness, or <see langword="null" /> for a call
    /// that was not registered: see <see cref="IAgentProviderToolHost.ResolveTool" />.
    /// </summary>
    /// <param name="toolCall">The tool call part.</param>
    /// <param name="registered">The tool of the session with that name, when there is one.</param>
    /// <param name="externalDescription">The description of a tool of the harness, such as "A tool run by Copilot.".</param>
    /// <param name="interruptAsync">Stops the turn of the harness when the session gives up a call.</param>
    /// <returns>The definition, or <see langword="null" />.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="toolCall" /> or <paramref name="interruptAsync" /> is <see langword="null" />.</exception>
    public AgentToolDefinition? Resolve(
        AgentMessagePart.ToolCall toolCall,
        AgentToolDefinition? registered,
        string externalDescription,
        Func<Task> interruptAsync)
        => Resolve(toolCall, registered, externalDescription, interruptAsync, findTool: null);

    /// <summary>
    /// Returns the definition that runs a tool call of an answer of the harness, or <see langword="null" /> for a call
    /// that was not registered: see <see cref="IAgentProviderToolHost.ResolveTool" />. When <paramref name="findTool"/>
    /// is provided, a call initially announced as an external tool can still run as a CodeAlta tool if a subsequent
    /// update identifies it before it completes.
    /// </summary>
    /// <param name="toolCall">The tool call part.</param>
    /// <param name="registered">The tool of the session with that name, when there is one.</param>
    /// <param name="externalDescription">The description of a tool of the harness, such as "A tool run by Copilot.".</param>
    /// <param name="interruptAsync">Stops the turn of the harness when the session gives up a call.</param>
    /// <param name="findTool">Resolves a CodeAlta tool by name when a call is promoted after registration, or <see langword="null" />.</param>
    /// <returns>The definition, or <see langword="null" />.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="toolCall" /> or <paramref name="interruptAsync" /> is <see langword="null" />.</exception>
    public AgentToolDefinition? Resolve(
        AgentMessagePart.ToolCall toolCall,
        AgentToolDefinition? registered,
        string externalDescription,
        Func<Task> interruptAsync,
        Func<string, AgentToolDefinition?>? findTool)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(interruptAsync);
        if (Find(toolCall.CallId) is not { } call)
        {
            return null;
        }

        if (call.IsCodeAltaTool)
        {
            var currentName = call.Name;
            // When an endpoint tool resolver is provided, resolve exclusively from it so hidden/unexposed handlers
            // from the broader run map cannot be dispatched over MCP.
            var initialDefinition = findTool is not null
                ? findTool(currentName)
                : (registered is not null && string.Equals(registered.Spec.Name, currentName, StringComparison.Ordinal) ? registered : registered);
            if (initialDefinition is not null)
            {
                return new AgentToolDefinition(
                    initialDefinition.Spec,
                    (invocation, cancellationToken) => RunCodeAltaToolAsync(call, initialDefinition, findTool, invocation, interruptAsync, cancellationToken));
            }

            if (findTool is not null)
            {
                var missingSpec = new AgentToolSpec(SanitizeName(currentName), externalDescription, EmptyObject);
                return new AgentToolDefinition(
                    missingSpec,
                    (invocation, cancellationToken) => RunCodeAltaToolAsync(call, registered: null, findTool, invocation, interruptAsync, cancellationToken));
            }
        }

        var spec = new AgentToolSpec(SanitizeName(toolCall.Name), externalDescription, EmptyObject);
        return new AgentToolDefinition(spec, (invocation, cancellationToken) => AwaitResultAsync(call, invocation, findTool, interruptAsync, cancellationToken));
    }

    /// <summary>Returns the task that ends when the harness starts to run a call, or <see langword="null" />.</summary>
    /// <param name="callId">The identifier of the call.</param>
    public Task? WhenStarted(string callId) => Find(callId)?.Started.Task;

    // Atomically matches an MCP call, marks the owner started, hands off the pending waiter under _gate (synchronized
    // with Complete and FailOutstanding), and delivers any argument update notification after releasing _gate.
    private (HarnessToolCall? Owner, HarnessPendingMcpCall? Pending, Task Registered, bool GenerationChanged) MatchAndHandoff(
        HarnessMcpToolCall call,
        long? expectedGeneration)
    {
        AgentMessagePart.ToolCall? snapshot = null;
        long revision = 0;
        HarnessToolCall? owner = null;
        HarnessPendingMcpCall? pending = null;
        Task registered;
        lock (_gate)
        {
            if (expectedGeneration is { } expected && _generation != expected)
            {
                return (null, null, Task.CompletedTask, GenerationChanged: true);
            }

            HarnessToolCall? byName = null;
            foreach (var candidate in _order)
            {
                if (!candidate.UnsafeIsCodeAltaTool || candidate.McpMatched || candidate.Result.Task.IsCompleted ||
                    (expectedGeneration is { } gen && candidate.Generation != gen) ||
                    !string.Equals(candidate.UnsafeName, call.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (JsonElement.DeepEquals(candidate.UnsafeArguments, call.Arguments))
                {
                    owner = candidate;
                    break;
                }

                byName ??= candidate;
            }

            owner ??= byName;
            if (owner is not null)
            {
                pending = new HarnessPendingMcpCall(call);
                if (owner.McpCall.TrySetResult(pending))
                {
                    owner.McpMatched = true;
                    owner.Started.TrySetResult();
                    var mcpArguments = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.Clone() : EmptyObject;
                    if (!JsonElement.DeepEquals(owner.UnsafeArguments, mcpArguments))
                    {
                        owner.UnsafeArguments = mcpArguments;
                        revision = ++owner.Revision;
                        snapshot = new AgentMessagePart.ToolCall(owner.Id, owner.UnsafeName, mcpArguments);
                    }
                }
                else
                {
                    owner = null;
                    pending = null;
                }
            }

            registered = _registered.Task;
        }

        if (owner is not null && snapshot is not null)
        {
            NotifyUpdated(owner, revision, snapshot);
        }

        return (owner, pending, registered, GenerationChanged: false);
    }

    /// <summary>
    /// Runs a call of a tool of CodeAlta the harness made through the MCP server of the session: the call the session
    /// runs, when it matches one, possibly told a moment after (<see cref="MatchGrace"/>), else the tool by itself.
    /// </summary>
    /// <param name="call">The MCP call.</param>
    /// <param name="findTool">Returns the tool of the session with a name, or <see langword="null" />.</param>
    /// <param name="providerId">The provider of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">A token to cancel the call.</param>
    /// <returns>The result to give the harness.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="call" /> or <paramref name="findTool" /> is <see langword="null" />.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled while it waited for its call.</exception>
    public Task<AgentToolResult> CallFromMcpAsync(
        HarnessMcpToolCall call,
        Func<string, AgentToolDefinition?> findTool,
        ModelProviderId providerId,
        string sessionId,
        CancellationToken cancellationToken)
        => CallFromMcpAsync(call, findTool, providerId, sessionId, runUnmatchedTool: null, cancellationToken);

    /// <summary>
    /// Runs a call of a tool of CodeAlta the harness made through the MCP server of the session: the call the session
    /// runs, when it matches one, possibly told a moment after (<see cref="MatchGrace"/>), else through
    /// <paramref name="runUnmatchedTool" /> when provided and active (always gated by <paramref name="findTool" />),
    /// else the tool by itself.
    /// </summary>
    /// <param name="call">The MCP call.</param>
    /// <param name="findTool">Returns the tool of the session exposed to this provider with a name, or <see langword="null" />.</param>
    /// <param name="providerId">The provider of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="runUnmatchedTool">Optional fallback that runs an exposed unmatched MCP tool inside the active session run, or returns <see langword="null" /> when no run is active.</param>
    /// <param name="cancellationToken">A token to cancel the call.</param>
    /// <returns>The result to give the harness.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="call" /> or <paramref name="findTool" /> is <see langword="null" />.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled while it waited for its call.</exception>
    public Task<AgentToolResult> CallFromMcpAsync(
        HarnessMcpToolCall call,
        Func<string, AgentToolDefinition?> findTool,
        ModelProviderId providerId,
        string sessionId,
        Func<AgentToolDefinition, JsonElement, CancellationToken, Task<AgentToolResult?>>? runUnmatchedTool,
        CancellationToken cancellationToken)
        => CallFromMcpAsync(call, findTool, providerId, sessionId, runUnmatchedTool, expectedGeneration: null, cancellationToken);

    /// <summary>
    /// Runs a call of a tool of CodeAlta the harness made through the MCP server of the session, scoped to
    /// <paramref name="expectedGeneration" /> when supplied so a call cannot match or fall back across a run boundary.
    /// </summary>
    /// <param name="call">The MCP call.</param>
    /// <param name="findTool">Returns the tool of the session exposed to this provider with a name, or <see langword="null" />.</param>
    /// <param name="providerId">The provider of the session.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="runUnmatchedTool">Optional fallback that runs an exposed unmatched MCP tool inside the active session run, or returns <see langword="null" /> when no run is active.</param>
    /// <param name="expectedGeneration">Optional run generation captured on arrival; if the bridge advances past it, handoff and fallback are refused.</param>
    /// <param name="cancellationToken">A token to cancel the call.</param>
    /// <returns>The result to give the harness.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="call" /> or <paramref name="findTool" /> is <see langword="null" />.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled while it waited for its call.</exception>
    public async Task<AgentToolResult> CallFromMcpAsync(
        HarnessMcpToolCall call,
        Func<string, AgentToolDefinition?> findTool,
        ModelProviderId providerId,
        string sessionId,
        Func<AgentToolDefinition, JsonElement, CancellationToken, Task<AgentToolResult?>>? runUnmatchedTool,
        long? expectedGeneration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(findTool);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        HarnessToolCall? owner;
        HarnessPendingMcpCall? pending;
        while (true)
        {
            (owner, pending, var registered, var generationChanged) = MatchAndHandoff(call, expectedGeneration);
            if (generationChanged)
            {
                return Failure($"Tool '{call.Name}' could not run because the turn ended.");
            }

            var left = MatchGrace - waited.Elapsed;
            if (owner is not null || left <= TimeSpan.Zero) break;
            // Its call may not be told yet: look again when one is registered, until the grace has passed.
            await Task.WhenAny(registered, Task.Delay(left, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (owner is not null && pending is not null)
        {
            return await pending.Response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (expectedGeneration is { } expected && Generation != expected)
        {
            return Failure($"Tool '{call.Name}' could not run because the turn ended.");
        }

        // Only tools explicitly exposed to this provider on its MCP endpoint may run through the unmatched fallback.
        if (findTool(call.Name) is not { } definition)
        {
            return Failure($"Tool '{call.Name}' is not available in this session.");
        }

        if (runUnmatchedTool is not null &&
            await runUnmatchedTool(definition, call.Arguments, cancellationToken).ConfigureAwait(false) is { } runResult)
        {
            return runResult;
        }

        if (expectedGeneration is { } finalExpected && Generation != finalExpected)
        {
            return Failure($"Tool '{call.Name}' could not run because the turn ended.");
        }

        try
        {
            return await definition.Handler(
                    new AgentToolInvocation(providerId, sessionId, $"harness-mcp-{Guid.NewGuid():N}", definition.Spec.Name, call.Arguments),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure($"Tool '{call.Name}' failed: {ex.Message}");
        }
    }

    /// <summary>Creates the result of a failed call.</summary>
    /// <param name="message">What the failure says.</param>
    /// <returns>The result.</returns>
    public static AgentToolResult Failure(string message)
        => new(false, [new AgentToolResultItem.Text(message)], message);

    /// <summary>
    /// Makes a name the session can record a tool under: letters, digits, <c>_</c> and <c>-</c>, at most 64 characters.
    /// </summary>
    /// <param name="name">The name the harness gave.</param>
    /// <returns>The name, or <c>tool</c> when nothing is left of it.</returns>
    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "tool";
        }

        Span<char> buffer = stackalloc char[Math.Min(name.Length, 64)];
        var length = 0;
        foreach (var character in name)
        {
            if (length == buffer.Length)
            {
                break;
            }

            buffer[length++] = char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character : '_';
        }

        var sanitized = new string(buffer[..length]).Trim('_');
        return sanitized.Length == 0 ? "tool" : sanitized;
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private async Task<AgentToolResult> AwaitResultAsync(
        HarnessToolCall call,
        AgentToolInvocation invocation,
        Func<string, AgentToolDefinition?>? findTool,
        Func<Task> interruptAsync,
        CancellationToken cancellationToken)
    {
        string[] buffered;
        lock (_gate)
        {
            call.Progress = invocation.Progress;
            buffered = [.. call.BufferedProgress];
            call.BufferedProgress.Clear();
        }

        HarnessPendingMcpCall? pending = null;
        try
        {
            if (invocation.Progress is { } progress)
            {
                foreach (var delta in buffered)
                {
                    await progress(new AgentToolProgressUpdate(delta), cancellationToken).ConfigureAwait(false);
                }
            }

            if (findTool is null)
            {
                return await call.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!call.McpCall.Task.IsCompletedSuccessfully)
            {
                if (call.Result.Task.IsCompleted)
                {
                    return await call.Result.Task.ConfigureAwait(false);
                }

                await Task.WhenAny(call.Result.Task, call.McpCall.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!call.McpCall.Task.IsCompletedSuccessfully)
                {
                    return await call.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            pending = await call.McpCall.Task.ConfigureAwait(false);
            return await ExecuteMatchedMcpCallAsync(call, pending, registered: null, findTool, invocation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            pending?.Response.TrySetResult(Failure("The tool call was interrupted."));
            await interruptAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            pending?.Response.TrySetResult(Failure("The tool call was interrupted."));
            lock (_gate)
            {
                call.Progress = null;
            }
        }
    }

    private static async Task<AgentToolResult> RunCodeAltaToolAsync(
        HarnessToolCall call,
        AgentToolDefinition? registered,
        Func<string, AgentToolDefinition?>? findTool,
        AgentToolInvocation invocation,
        Func<Task> interruptAsync,
        CancellationToken cancellationToken)
    {
        HarnessPendingMcpCall? pending = null;
        try
        {
            if (!call.McpCall.Task.IsCompletedSuccessfully)
            {
                if (call.Result.Task.IsCompleted)
                {
                    // The harness answered the call itself: it refused it, or it stopped.
                    return await call.Result.Task.ConfigureAwait(false);
                }

                await Task.WhenAny(call.Result.Task, call.McpCall.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!call.McpCall.Task.IsCompletedSuccessfully)
                {
                    // The harness answered the call itself: it refused it, or it stopped.
                    return await call.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            pending = await call.McpCall.Task.ConfigureAwait(false);
            return await ExecuteMatchedMcpCallAsync(call, pending, registered, findTool, invocation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            pending?.Response.TrySetResult(Failure("The tool call was interrupted."));
            await interruptAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            pending?.Response.TrySetResult(Failure("The tool call was interrupted."));
        }
    }

    // Dispatches a matched MCP call against the authoritative handler for pending.Call.Name and settles both waiters.
    // When an endpoint tool map (findTool) is supplied, dispatch resolves exclusively through it so unexposed handlers
    // from the broader run map can never run over MCP.
    private static async Task<AgentToolResult> ExecuteMatchedMcpCallAsync(
        HarnessToolCall call,
        HarnessPendingMcpCall pending,
        AgentToolDefinition? registered,
        Func<string, AgentToolDefinition?>? findTool,
        AgentToolInvocation invocation,
        CancellationToken cancellationToken)
    {
        var toolName = pending.Call.Name;
        var target = findTool is not null
            ? findTool(toolName)
            : (registered is not null && string.Equals(registered.Spec.Name, toolName, StringComparison.Ordinal) ? registered : null);
        AgentToolResult result;
        if (target is null)
        {
            result = Failure($"Tool '{toolName}' is not available in this session.");
        }
        else
        {
            try
            {
                // The arguments and name of the MCP call are the ones the harness asked for and receives the result of.
                result = await target.Handler(
                        invocation with { ToolName = target.Spec.Name, Arguments = pending.Call.Arguments },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                result = Failure($"Tool '{toolName}' failed: {ex.Message}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = Failure($"Tool '{toolName}' failed: {ex.Message}");
            }
        }

        pending.Response.TrySetResult(result);
        call.Result.TrySetResult(result);
        return result;
    }
}
