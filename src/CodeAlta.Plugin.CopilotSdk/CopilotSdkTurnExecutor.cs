using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Plugin.CopilotSdk;

/// <summary>
/// Executes the turns of CodeAlta sessions through the Copilot runtime: one runtime process and one Copilot thread
/// per CodeAlta session, and one of each for a turn that belongs to no session.
/// </summary>
internal sealed class CopilotSdkTurnExecutor :
    IModelProviderTurnExecutor,
    IAgentProviderToolHost,
    IAgentProviderKeptConversation,
    IAgentProviderSessionCleanup,
    IAgentProviderPermissionMode,
    IAgentProviderInstructionsChannel,
    IAgentProviderStandaloneTurns,
    IAsyncDisposable
{
    private readonly CopilotSdkRuntimeOptions _options;
    private readonly ConcurrentDictionary<string, CopilotSdkSession> _sessions = new(StringComparer.Ordinal);
    // Stops the standalone turns that run when the executor is disposed.
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;

    public CopilotSdkTurnExecutor(CopilotSdkRuntimeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        CancellationToken cancellationToken = default)
        => ExecuteTurnAsync(request, onUpdate, static (_, _) => ValueTask.CompletedTask, cancellationToken);

    public Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ArgumentNullException.ThrowIfNull(onSessionUpdate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Copilot keeps and compacts the context of a thread: a request to summarize a conversation for a local
        // compaction is not a turn of that session.
        if (request.RunId.Value.StartsWith("compaction-summary:", StringComparison.Ordinal))
        {
            throw new NotSupportedException($"{_options.ProviderName} compacts its own context: CodeAlta does not summarize its sessions.");
        }

        return GetSession(request.SessionId).ExecuteTurnAsync(request, onUpdate, onSessionUpdate, cancellationToken);
    }

    public async Task<AgentTurnResponse> ExecuteStandaloneTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await using var session = new CopilotSdkSession(request.SessionId, _options, standalone: true);
        return await session.ExecuteTurnAsync(request, onUpdate, static (_, _) => ValueTask.CompletedTask, stop.Token).ConfigureAwait(false);
    }

    public void AttachRun(AgentProviderRunContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        GetSession(context.SessionId).AttachRun(context);
    }

    public AgentToolDefinition? ResolveTool(string sessionId, AgentMessagePart.ToolCall toolCall, AgentToolDefinition? registered)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        return _sessions.TryGetValue(sessionId, out var session) ? session.ResolveTool(toolCall, registered) : null;
    }

    public Task? WhenToolStarts(string sessionId, AgentMessagePart.ToolCall toolCall)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        return _sessions.TryGetValue(sessionId, out var session) ? session.WhenToolStarts(toolCall) : null;
    }

    public AgentMessagePart.ToolCall? GetCurrentToolCall(string sessionId, AgentMessagePart.ToolCall toolCall)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        return _sessions.TryGetValue(sessionId, out var session) ? session.GetCurrentToolCall(toolCall) : null;
    }

    public IDisposable? SubscribeToolCallUpdates(string sessionId, AgentMessagePart.ToolCall toolCall, Action<AgentMessagePart.ToolCall> onUpdated)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(onUpdated);
        return _sessions.TryGetValue(sessionId, out var session) ? session.SubscribeToolCallUpdates(toolCall, onUpdated) : null;
    }

    public IDisposable? SubscribeToolCallUpdates(
        string sessionId,
        AgentMessagePart.ToolCall toolCall,
        Action<AgentMessagePart.ToolCall> onUpdated,
        out AgentMessagePart.ToolCall? current)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(onUpdated);
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            return session.SubscribeToolCallUpdates(toolCall, onUpdated, out current);
        }

        current = null;
        return null;
    }

    public Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GetSession(request.SessionId).CompactAsync(request, cancellationToken);
    }

    public Task<bool> SetRunningPermissionModeAsync(string sessionId, string? permissionMode, CancellationToken cancellationToken)
        => GetSession(sessionId).SetPermissionModeAsync(permissionMode, cancellationToken);

    public string? GetInstructionsChannel(string sessionId) => CopilotSdkSession.InstructionsChannel;

    public async ValueTask DisposeProviderSessionAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var sessionId in _sessions.Keys)
        {
            await DisposeProviderSessionAsync(sessionId).ConfigureAwait(false);
        }
    }

    private CopilotSdkSession GetSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sessions.GetOrAdd(sessionId, static (id, options) => new CopilotSdkSession(id, options), _options);
    }
}
