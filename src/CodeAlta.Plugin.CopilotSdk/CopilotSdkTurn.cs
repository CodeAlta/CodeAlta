using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using Microsoft.Copilot;

namespace CodeAlta.Plugin.CopilotSdk;

// One SDK turn spans several CodeAlta segments. Its event pump keeps completing harness tools even while
// the CodeAlta loop is outside the executor, waiting for the result of a tool it is displaying.
internal sealed class CopilotSdkTurn : IAsyncDisposable
{
    private readonly ICopilotSdkSession _session;
    private readonly HarnessToolCallBridge _bridge;
    private readonly Func<string, bool> _hostTool;
    private readonly bool _standalone;
    private readonly Channel<object> _incoming = Channel.CreateUnbounded<object>();
    private readonly Channel<object> _segments = Channel.CreateUnbounded<object>();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentToolResult>> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _streamed = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop;
    private readonly IDisposable _subscription;
    private readonly Task _pump;
    private Task? _send;
    private AgentWindowUsageSnapshot? _window;
    private AgentOperationUsageSnapshot? _operation;
    private sealed record End(Exception? Error);
    public bool Finished { get; private set; }
    public CancellationToken Token => _stop.Token;

    // A pending SDK tool callback holds the remote turn open. After a native tool reports its result,
    // it may already be idle: an immediate send then starts an uncorrelated second turn.
    public bool CanInterject => !_pending.IsEmpty;

    public CopilotSdkTurn(ICopilotSdkSession session, HarnessToolCallBridge bridge, Func<string, bool> hostTool, bool standalone, CancellationToken lifetime)
    {
        _session = session;
        _bridge = bridge;
        _hostTool = hostTool;
        _standalone = standalone;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _subscription = session.Subscribe(e => { if (string.IsNullOrEmpty(e.AgentId)) _incoming.Writer.TryWrite(e); });
        _pump = PumpAsync();
    }

    public void Start(MessageOptions message) => _send = SendAsync(message);

    private async Task SendAsync(MessageOptions message)
    {
        // SDK sendAndWait correlates idle/error to this specific request, drains all preceding events and
        // detects transport loss. An unsolicited/late idle alone must never finish the current turn.
        Exception? error = null;
        try { await _session.SendAndWaitAsync(message, Token).ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }
        _incoming.Writer.TryWrite(new End(error));
    }

    public async Task<AgentToolResult> InvokeAsync(ToolInvocation invocation, CancellationToken ct)
    {
        if (_standalone || !_hostTool(invocation.ToolName)) return HarnessToolCallBridge.Failure("Tool unavailable in this session.");
        var completion = new TaskCompletionSource<AgentToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(invocation.ToolCallId, completion)) return HarnessToolCallBridge.Failure("Duplicate Copilot tool invocation.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Token);
        try
        {
            var call = new AgentMessagePart.ToolCall(invocation.ToolCallId, invocation.ToolName, invocation.Arguments ?? CopilotSdkSession.EmptyObject);
            if (!_incoming.Writer.TryWrite(call)) return HarnessToolCallBridge.Failure("The turn ended.");
            return await completion.Task.WaitAsync(stop.Token).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(invocation.ToolCallId, out _); }
    }

    public void SupplyResults(IReadOnlyList<AgentConversationMessage> conversation)
    {
        if (_pending.IsEmpty) return;
        foreach (var message in conversation.Reverse().TakeWhile(m => m.Role != AgentConversationRole.Assistant))
            foreach (var result in message.Parts.OfType<AgentMessagePart.ToolResult>())
                if (_pending.TryGetValue(result.CallId, out var completion)) completion.TrySetResult(result.Result);
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var item in _incoming.Reader.ReadAllAsync(Token).ConfigureAwait(false))
            {
                switch (item)
                {
                    case ToolExecutionStartEvent { Data: var start }:
                        if (_standalone || _hostTool(start.ToolName)) break; // The SDK function itself publishes the host call, with its authoritative id/arguments.
                        var call = _bridge.Register(start.ToolCallId, CopilotSdkSession.NormalizeName(start.ToolName), CopilotSdkToolBridge.Arguments(start.ToolName, start.Arguments), false);
                        _bridge.MarkStarted(call.Id);
                        _segments.Writer.TryWrite(new AgentMessagePart.ToolCall(call.Id, call.Name, call.Arguments));
                        break;
                    case ToolShellOutputEvent { Data: var output }:
                        await _bridge.ReportProgressAsync(output.ToolCallId, output.Text, Token).ConfigureAwait(false);
                        break;
                    case ToolExecutionProgressEvent { Data: var progress }:
                        await _bridge.ReportProgressAsync(progress.ToolCallId, progress.ProgressMessage, Token).ConfigureAwait(false);
                        break;
                    case ToolExecutionCompleteEvent { Data: var complete }:
                        var items = new List<AgentToolResultItem> { new AgentToolResultItem.Text(complete.Result?.Content ?? complete.Error?.Message ?? "") };
                        foreach (var binary in complete.Result?.BinaryResultsForLlm ?? [])
                            if (binary.PersistedBinaryImage is { } image) items.Add(new AgentToolResultItem.Image(image.Data, image.MimeType, image.Description));
                        _bridge.Complete(complete.ToolCallId, new(complete.Success, items, complete.Error?.Message));
                        break;
                    case End or SessionErrorEvent or SessionShutdownEvent:
                        _segments.Writer.TryWrite(item);
                        return;
                    default: _segments.Writer.TryWrite(item); break;
                }
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception ex) { _segments.Writer.TryComplete(ex); }
        finally
        {
            _incoming.Writer.TryComplete();
            _bridge.FailOutstanding("Copilot ended the turn before the tool completed.");
            _segments.Writer.TryComplete();
        }
    }

    public async Task<AgentTurnResponse> ReadAsync(Func<AgentTurnDelta, CancellationToken, ValueTask> update, Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> status, CancellationToken ct)
    {
        List<AgentMessagePart> parts = [];
        List<string?> ids = [];
        var text = new StringBuilder();
        while (true)
        {
            switch (await _segments.Reader.ReadAsync(ct).ConfigureAwait(false))
            {
                case AssistantMessageDeltaEvent { Data: var d }: await Append(d.MessageId, d.DeltaContent, false, false); break;
                case AssistantReasoningDeltaEvent { Data: var d }: await Append(d.ReasoningId, d.DeltaContent, true, false); break;
                case AssistantMessageEvent { Data: var d }: await Append(d.MessageId, d.Content, false, true); break;
                case AssistantReasoningEvent { Data: var d }: await Append(d.ReasoningId, d.Content, true, true); break;
                case AgentMessagePart.ToolCall call: parts.Add(call); ids.Add(null); return Response();
                case PermissionCompletedEvent { Data: var completed } when completed.DecisionSource == PermissionDecisionSource.AssistedApproval:
                    await Notify($"Copilot Assisted Permissions: {completed.Result.Kind} ({completed.ToolCallId ?? completed.RequestId}).", AgentSessionUpdateKind.Info); break;
                case SessionManagedSettingsEnforcedEvent { Data: var enforced }:
                    await Notify($"Copilot organization policy: {enforced.Message}", AgentSessionUpdateKind.Warning); break;
                case SessionFusionResolvedEvent { Data: var route }:
                    var critics = route.Critics is { Length: > 0 } team ? $"; critics: {string.Join(", ", team.Select(c => c.Model))}" : "";
                    await Notify($"Copilot Fusion primary: {route.PrimaryModel}{critics}.", AgentSessionUpdateKind.Info); break;
                case AssistantFusionPhaseStartedEvent { Data: var phase }:
                    await Notify($"Fusion {phase.PhaseKind} started ({phase.Model}).", AgentSessionUpdateKind.Info); break;
                case AssistantFusionPhaseCompletedEvent { Data: var phase }:
                    await Notify($"Fusion {phase.PhaseKind} completed ({phase.Model}).", AgentSessionUpdateKind.Info); break;
                case AssistantFusionPhaseFailedEvent { Data: var phase }:
                    await Notify($"Fusion {phase.PhaseKind} failed ({phase.Model}): {phase.Reason}.", AgentSessionUpdateKind.Warning); break;
                case SessionFusionCompletedEvent { Data.DegradedReason: { } reason } when !string.IsNullOrWhiteSpace(reason):
                    await Notify($"Copilot Fusion degraded: {reason}.", AgentSessionUpdateKind.Warning); break;
                case SessionModelChangeEvent { Data: var change } when change.NewModel != change.PreviousModel || change.AutoTier != change.PreviousAutoTier:
                    var routing = change.AutoTier is { } tier ? $" (routing: {tier})" : "";
                    await Notify($"Copilot model: {change.NewModel}{routing}.", AgentSessionUpdateKind.Info); break;
                case SessionAutoTierSwitchFailedEvent { Data: var failed }:
                    await Notify($"Copilot could not switch routing to {failed.RequestedAutoTier?.Value ?? "default"}: {failed.Reason}.", AgentSessionUpdateKind.Warning); break;
                case AssistantUsageEvent { Data: var u }:
                    _operation = new(u.Model, u.InputTokens, u.OutputTokens, u.CacheReadTokens, u.CacheWriteTokens, u.CacheReadTokens, u.ReasoningTokens,
                        u.CopilotUsage?.TotalNanoAiu / 1_000_000_000 ?? u.Cost, u.Duration?.TotalMilliseconds, u.Initiator, ReasoningEffort: u.ReasoningEffort, CostUnit: u.CopilotUsage is null ? "premium requests" : "AI credits");
                    await NotifyUsage(); break;
                case SessionUsageInfoEvent { Data: var u }:
                    _window = new(u.CurrentTokens, u.TokenLimit, (int)Math.Min(u.MessagesLength, int.MaxValue));
                    await NotifyUsage(); break;
                case SessionCompactionStartEvent: await Notify("Compacting Copilot context.", AgentSessionUpdateKind.CompactionStarted); break;
                case SessionCompactionCompleteEvent { Data: var c }: await Notify(c.Success ? "Compacted Copilot context." : "Copilot context compaction failed.", c.Success ? AgentSessionUpdateKind.CompactionCompleted : AgentSessionUpdateKind.Warning); break;
                case SessionErrorEvent { Data: var error }:
                    throw new AgentProviderFailureException(error.Message, AgentFailureClassifier.FromHttpStatus(error.StatusCode ?? 0, error.Message, null) ?? new(AgentFailureKind.Other));
                case SessionShutdownEvent: throw new IOException("The Copilot session closed during the turn.");
                case End { Error: { } ex }: System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex); break;
                case End: Finished = true; return Response();
            }
        }

        async ValueTask Append(string id, string delta, bool reasoning, bool final)
        {
            id = (reasoning ? "copilot:reasoning:" : "copilot:text:") + id;
            if (delta.Length == 0 || (final && _streamed.Contains(id))) return;
            _streamed.Add(id);
            if (ids.Count == 0 || ids[^1] != id) { text.Clear(); ids.Add(id); parts.Add(new AgentMessagePart.Text("")); }
            text.Append(delta);
            parts[^1] = reasoning ? new AgentMessagePart.Reasoning(text.ToString()) : new AgentMessagePart.Text(text.ToString());
            await update(new() { ContentId = id, Kind = reasoning ? AgentContentKind.Reasoning : AgentContentKind.Assistant, Text = delta }, ct).ConfigureAwait(false);
        }
        AgentSessionUsage? Usage() => _window is null && _operation is null ? null : new(_window, _operation, Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage, UpdatedAt: DateTimeOffset.UtcNow);
        ValueTask NotifyUsage() => status(new() { Kind = AgentSessionUpdateKind.UsageUpdated, Message = "Copilot usage updated.", Usage = Usage() }, ct);
        ValueTask Notify(string msg, AgentSessionUpdateKind kind) => status(new() { Kind = kind, Message = msg }, ct);
        AgentTurnResponse Response()
        {
            var response = new AgentTurnResponse { AssistantMessage = new(AgentConversationRole.Assistant, parts), AssistantPartContentIds = ids, Usage = Usage() };
            _operation = null; // A billed operation belongs to one segment, never charge it again on follow-up.
            return response;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _subscription.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        _incoming.Writer.TryComplete();
        await _pump.ConfigureAwait(false);
        if (_send is not null) await _send.ConfigureAwait(false);
        _stop.Dispose();
    }
}
