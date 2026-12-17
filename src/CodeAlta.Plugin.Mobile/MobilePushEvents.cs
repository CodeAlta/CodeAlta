using System.Threading.Channels;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

internal sealed record MobilePushNotice(string SessionId, string Kind, string? MachineId = null, int Generation = 0);

/// <summary>Transitions that need the person, queued separately so push services never hold up agent events or live updates.</summary>
internal sealed class MobilePushEvents
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _endedRuns = new(StringComparer.Ordinal);
    private Dictionary<string, PluginAskSummary> _asks = new(StringComparer.Ordinal);
    private Dictionary<string, PluginPermissionSummary> _permissions = new(StringComparer.Ordinal);
    private int _generation;
    private readonly Channel<MobilePushNotice> _notices = Channel.CreateBounded<MobilePushNotice>(new BoundedChannelOptions(256)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest,
    });

    internal ChannelReader<MobilePushNotice> Reader => _notices.Reader;
    internal int Generation => Volatile.Read(ref _generation);

    internal void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _turns.Clear();
            _running.Clear();
            _endedRuns.Clear();
            _asks.Clear();
            _permissions.Clear();
        }
    }

    internal void Remote(string machineId, string sessionId, string kind)
        => _notices.Writer.TryWrite(new(sessionId, kind, machineId, Generation));

    internal void Observe(AgentEvent agentEvent)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        var sessionId = agentEvent.SessionId;
        if (string.IsNullOrEmpty(sessionId)) return;
        var runId = agentEvent.RunId?.Value is { Length: > 0 } id ? id : null;
        lock (_gate)
        {
            switch (agentEvent)
            {
                case AgentActivityEvent { Kind: AgentActivityKind.Turn } turn:
                    if (turn.Phase is AgentActivityPhase.Started or AgentActivityPhase.Progressed)
                    {
                        MarkRunning(sessionId, runId);
                        return;
                    }
                    if (turn.Phase is not (AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled)) return;
                    ClearRunning(sessionId, runId, out var turnActiveRunId);
                    if ((runId ?? turnActiveRunId) is { } endedTurnRunId) _endedRuns[sessionId] = endedTurnRunId;
                    if (turn.Phase == AgentActivityPhase.Canceled) return;
                    if (_turns.GetValueOrDefault(sessionId) == turn.ActivityId) return;
                    _turns[sessionId] = turn.ActivityId;
                    _notices.Writer.TryWrite(new(sessionId, turn.Phase == AgentActivityPhase.Failed ? "failed" : "completed", Generation: _generation));
                    return;
                // A session that tells no turn activity (every runtime now) starts its turn with the prompt, and ends it idle
                // or on an error; a stopped run is no alert.
                case AgentContentCompletedEvent { Kind: AgentContentKind.User }:
                    MarkRunning(sessionId, runId);
                    return;
                case AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle }:
                    End(sessionId, runId, "completed");
                    return;
                case AgentErrorEvent error:
                    End(sessionId, runId, error.IsCancellation ? null : "failed");
                    return;
                case AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Shutdown }:
                    _running.Remove(sessionId);
                    _turns.Remove(sessionId);
                    _endedRuns.Remove(sessionId);
                    return;
            }
        }
    }

    private void MarkRunning(string sessionId, string? runId)
    {
        // Events can reach plugins out of order: a prompt arriving after its own run already ended must not stick running.
        if (runId is not null && _endedRuns.GetValueOrDefault(sessionId) == runId) return;
        _running[sessionId] = runId;
    }

    // Once per turn: a named run ends once even when its prompt arrived out of order or failed before it was recorded;
    // a nameless event ends only a turn seen running so an idle session or follow-up runtime error ends nothing more.
    private void End(string sessionId, string? runId, string? kind)
    {
        var wasRunning = ClearRunning(sessionId, runId, out var activeRunId);
        if (runId is not null)
        {
            if (_endedRuns.GetValueOrDefault(sessionId) == runId) return;
            _endedRuns[sessionId] = runId;
        }
        else if (!wasRunning)
        {
            return;
        }
        else if (activeRunId is not null)
        {
            _endedRuns[sessionId] = activeRunId;
        }

        if (kind is not null) _notices.Writer.TryWrite(new(sessionId, kind, Generation: _generation));
    }

    private bool ClearRunning(string sessionId, string? runId, out string? activeRunId)
    {
        if (!_running.TryGetValue(sessionId, out activeRunId)) return false;
        // A late end of a previous run must not clear the next run that already started.
        if (runId is not null && activeRunId is not null && activeRunId != runId) return false;
        _running.Remove(sessionId);
        return true;
    }

    internal void Pending(IReadOnlyCollection<PluginAskSummary>? asks, IReadOnlyCollection<PluginPermissionSummary>? permissions)
    {
        lock (_gate)
        {
            if (asks is not null)
            {
                var ready = asks.Where(ask => ask.State == "pending" && (ask.Immediate || !_running.ContainsKey(ask.SessionId)))
                    .DistinctBy(static ask => ask.SessionId).ToDictionary(static ask => ask.SessionId, StringComparer.Ordinal);
                foreach (var ask in ready.Values)
                    if (_asks.GetValueOrDefault(ask.SessionId) != ask)
                        _notices.Writer.TryWrite(new(ask.SessionId, "answer", Generation: _generation));
                _asks = ready;
            }

            if (permissions is not null)
            {
                foreach (var permission in permissions)
                    if (permission.Count > 0 && _permissions.GetValueOrDefault(permission.SessionId)?.RequestId != permission.RequestId)
                        _notices.Writer.TryWrite(new(permission.SessionId, "approval", Generation: _generation));
                _permissions = permissions.DistinctBy(static permission => permission.SessionId).ToDictionary(static permission => permission.SessionId, StringComparer.Ordinal);
            }
        }
    }
}
