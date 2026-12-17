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
    private readonly Dictionary<string, (string? RunId, DateTimeOffset Started)> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<string>> _endedRuns = new(StringComparer.Ordinal);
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
                        MarkRunning(sessionId, runId, agentEvent.Timestamp);
                        return;
                    }
                    if (turn.Phase is not (AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled)) return;
                    End(sessionId, runId, turn.Phase switch
                    {
                        AgentActivityPhase.Completed => "completed",
                        AgentActivityPhase.Failed => "failed",
                        _ => null,
                    }, turn.ActivityId);
                    return;
                // A session that tells no turn activity (every runtime now) starts its turn with the prompt, and ends it idle
                // or on an error; a stopped run is no alert.
                case AgentContentCompletedEvent { Kind: AgentContentKind.User }:
                    MarkRunning(sessionId, runId, agentEvent.Timestamp);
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

    private void MarkRunning(string sessionId, string? runId, DateTimeOffset started)
    {
        // The session runs one prompt at a time, but their callbacks can arrive in reverse order.
        // Keep only the newest so a missed end cannot block asks in later turns.
        if (runId is not null && _endedRuns.GetValueOrDefault(sessionId)?.Contains(runId) == true) return;
        if (_running.TryGetValue(sessionId, out var active) && active.Started > started) return;
        _running[sessionId] = (runId, started);
    }

    private void End(string sessionId, string? runId, string? kind, string? activityId = null)
    {
        // A send can report a second, nameless runtime error after the next run has started.
        // Only a matching end can release a prompt's pending asks.
        var wasRunning = _running.TryGetValue(sessionId, out var active) && active.RunId == runId;
        if (wasRunning) _running.Remove(sessionId);

        if (runId is not null)
        {
            // A named run can fail before its prompt, or its prompt can arrive several turns late.
            // Remember recent ends, not the whole session history.
            if (!_endedRuns.TryGetValue(sessionId, out var ended)) _endedRuns[sessionId] = ended = new();
            if (ended.Contains(runId)) return;
            if (ended.Count == 8) ended.Dequeue();
            ended.Enqueue(runId);
        }
        else if (activityId is not null)
        {
            if (_turns.GetValueOrDefault(sessionId) == activityId) return;
            _turns[sessionId] = activityId;
        }
        else if (!wasRunning) return;

        if (kind is not null) _notices.Writer.TryWrite(new(sessionId, kind, Generation: _generation));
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
