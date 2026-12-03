using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

/// <summary>
/// What the phone shows of a session while it runs: a state for the dot and one short line, the latest thing the
/// session said or did. It is fed by the agent events the plugin observes and pushed to the phones that listen.
/// </summary>
internal sealed class MobileLive
{
    // States of the dot: idle (gray), running (green), tools (yellow), thinking (blue).
    internal const string Idle = "idle", Running = "running", Tools = "tools", Thinking = "thinking";

    private const int LineLength = 160;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Channel<string>, byte> _listeners = new();
    // The sessions that wait for the user to answer a question or a review request, with their ask, as the last flush read them.
    private volatile FrozenDictionary<string, PluginAskSummary> _asking = FrozenDictionary<string, PluginAskSummary>.Empty;
    // The sessions whose permission requests wait for the user, as the last flush read them.
    private volatile FrozenDictionary<string, PluginPermissionSummary> _approving = FrozenDictionary<string, PluginPermissionSummary>.Empty;

    internal int ListenerCount => _listeners.Count;

    /// <summary>Gets the asks the sessions wait on, as the last flush read them.</summary>
    internal IReadOnlyDictionary<string, PluginAskSummary> Asking => _asking;

    /// <summary>Gets the permission requests the sessions wait on, as the last flush read them.</summary>
    internal IReadOnlyDictionary<string, PluginPermissionSummary> Approving => _approving;

    /// <summary>
    /// Whether a session can be steered now. alta steers a session when its runtime entry has an active run
    /// (SessionRuntimeService.GetActiveRuntimeSessionForSteeringAsync: entry not terminated, HasActiveRun), the same
    /// HasActiveRunAsync that <c>alta session status</c> reports as <c>isRunning</c>; the plugin asks it.
    /// </summary>
    internal Func<string, Task<bool>>? SteerProbe { get; init; }

    /// <summary>The live state of a session, when one was seen since the plugin started.</summary>
    internal JsonObject? Describe(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return null;
        lock (session) return session.ToJson(sessionId);
    }

    /// <summary>The live state of a session the plugin has not seen run: what alta says of it, without a line.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="projectId">Its project.</param>
    /// <param name="running">Whether a turn of it runs.</param>
    internal JsonObject Quiet(string sessionId, string? projectId, bool running) => new()
    {
        ["id"] = sessionId, ["projectId"] = projectId, ["live"] = running ? Running : Idle, ["kind"] = null, ["line"] = null,
        // alta steers a session whose turn runs, as `isRunning` says it.
        ["at"] = null, ["activity"] = null, ["canSteer"] = running, ["asking"] = _asking.TryGetValue(sessionId, out var ask) ? MobileAsks.Mark(ask) : null,
        ["approving"] = _approving.TryGetValue(sessionId, out var approval) ? MobilePermissions.Mark(approval) : null,
        // A suggestion is only an event: one made before the plugin saw the session comes with its status (see Adopt).
        ["suggestion"] = null,
    };

    /// <summary>
    /// Takes what <c>alta session status</c> says a session suggests. For a session whose events the plugin does not
    /// follow (one it never saw, or one the host detached), the status is all there is: the suggestion is the one it says,
    /// or none, as when another process ran the session meanwhile. A session the plugin follows keeps what its events
    /// said; the status only gives it the suggestion restored when the host attached it again, while it is idle and told none.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="projectId">Its project.</param>
    /// <param name="suggestion">What its status says; null when it says none.</param>
    internal void Adopt(string sessionId, string? projectId, string? suggestion)
    {
        var text = AgentPromptSuggestionEvent.Normalize(suggestion);
        // A session the plugin never saw and that suggests nothing has no state to keep.
        if (text is null && !_sessions.ContainsKey(sessionId)) return;
        var session = _sessions.GetOrAdd(sessionId, static _ => new Session());
        lock (session)
        {
            if (session.Followed ? text is null || session.State != Idle || session.Suggestion is not null : session.Suggestion == text) return;
            session.ProjectId ??= projectId;
            session.Suggestion = text;
            session.Dirty = true;
        }
    }


    /// <summary>Follows one event of a session.</summary>
    /// <param name="agentEvent">The event.</param>
    /// <param name="projectId">The project of the session, when the host says it: the phone reloads its list only for a session its filter shows.</param>
    internal void Observe(AgentEvent agentEvent, string? projectId = null)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        if (string.IsNullOrEmpty(agentEvent.SessionId)) return;
        var session = _sessions.GetOrAdd(agentEvent.SessionId, static _ => new Session());
        lock (session)
        {
            if (projectId is not null) session.ProjectId = projectId;
            // An event says the host has the session attached; its shutdown, that it no longer tells what happens to it.
            session.Followed = agentEvent is not AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Shutdown };
            switch (agentEvent)
            {
                case AgentActivityEvent { Kind: AgentActivityKind.Turn } turn:
                    if (turn.Phase is AgentActivityPhase.Started or AgentActivityPhase.Progressed)
                    {
                        // What was suggested answered the turn before the one that starts.
                        session.Suggestion = null;
                        session.Set(Running, session.Kind, session.Line);
                    }
                    else if (turn.Phase is AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled)
                    {
                        session.Tools.Clear();
                        session.Activity.Ended();
                        session.Set(Idle, turn.Phase == AgentActivityPhase.Failed ? "error" : session.Kind, session.Line);
                    }

                    break;
                case AgentActivityEvent activity:
                    // A tool call is a step of the activity, whose line the card shows as the desktop folds it.
                    if (activity.Phase is AgentActivityPhase.Requested or AgentActivityPhase.Started or AgentActivityPhase.Progressed)
                    {
                        session.Tools.Add(activity.ActivityId);
                        session.Activity.ToolStarted(activity.ActivityId, activity.Name ?? activity.Kind.ToString(), activity.Message ?? Detail(activity.Details), agentEvent.Timestamp);
                    }
                    else
                    {
                        session.Tools.Remove(activity.ActivityId);
                        session.Activity.ToolEnded(activity.ActivityId, activity.Phase == AgentActivityPhase.Failed, agentEvent.Timestamp);
                    }

                    session.SetActivity(session.Tools.Count > 0 ? Tools : Running);
                    break;
                case AgentContentDeltaEvent delta:
                    // Deltas can reach plugins out of order, so streamed text is not shown: a thought streams under the
                    // activity line (its headline comes when it is complete), an answer says "Writing…" until it is.
                    if (delta.Kind is AgentContentKind.Reasoning or AgentContentKind.ReasoningSummary) session.SetActivity(Thinking);
                    else if (delta.Kind == AgentContentKind.Assistant && session.Kind != "writing") session.Set(session.Tools.Count > 0 ? Tools : Running, "writing", "Writing…");
                    break;
                case AgentContentCompletedEvent completed:
                    switch (completed.Kind)
                    {
                        case AgentContentKind.Assistant:
                            session.Activity.Reset();
                            session.Set(session.State == Idle ? Idle : Running, "assistant", Concise(completed.Content));
                            break;
                        case AgentContentKind.Reasoning or AgentContentKind.ReasoningSummary:
                            session.Activity.Thought(completed.Content, agentEvent.Timestamp);
                            session.SetActivity(session.State == Idle ? Idle : session.Tools.Count > 0 ? Tools : Running);
                            break;
                        case AgentContentKind.User:
                            session.Suggestion = null;
                            session.Activity.Reset();
                            session.Set(Running, "user", Concise(completed.Content));
                            break;
                    }

                    break;
                case AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle }:
                    session.Tools.Clear();
                    session.Activity.Ended();
                    if (session.Kind == "activity") session.SetActivity(Idle);
                    else session.Set(Idle, session.Kind, session.Line);
                    break;
                case AgentErrorEvent:
                    session.Suggestion = null;
                    session.Set(session.State, "error", "Error");
                    break;
                // The session tells a suggestion once its run said it is idle, as the runtime keeps it: one that comes
                // while a turn is seen running answers nothing any more. A session that shuts down keeps it, as its journal
                // does (the host detaches an idle session): another turn, a prompt or an error of the session ends it, or a
                // status that says otherwise once the plugin no longer follows the session (see Adopt).
                case AgentPromptSuggestionEvent suggested:
                    var suggestion = session.State == Idle ? AgentPromptSuggestionEvent.Normalize(suggested.Suggestion) : null;
                    if (suggestion is null || suggestion == session.Suggestion) return;
                    session.Suggestion = suggestion;
                    session.Dirty = true;
                    break;
                default:
                    return;
            }
        }
    }

    /// <summary>Pushes the sessions that changed since the last flush; called a few times a second.</summary>
    /// <param name="asking">
    /// The asks the sessions wait on, now; null keeps those of the last flush. A session is pushed when its ask comes, goes,
    /// or changes its revision or state. A session the plugin has not seen run is not told of: the list says it of each
    /// session the phone sees.
    /// </param>
    /// <param name="approving">
    /// The permission requests the sessions wait on, now; null keeps those of the last flush. A session is pushed when its
    /// first request or their number changes, under the same conditions as <paramref name="asking"/>.
    /// </param>
    internal void Flush(IReadOnlyCollection<PluginAskSummary>? asking = null, IReadOnlyCollection<PluginPermissionSummary>? approving = null)
    {
        if (asking is not null && !Same(_asking, asking)) _asking = asking.DistinctBy(static ask => ask.SessionId, StringComparer.Ordinal).ToFrozenDictionary(static ask => ask.SessionId, StringComparer.Ordinal);
        if (approving is not null && !Same(_approving, approving)) _approving = approving.DistinctBy(static summary => summary.SessionId, StringComparer.Ordinal).ToFrozenDictionary(static summary => summary.SessionId, StringComparer.Ordinal);
        var waiting = _asking;
        var approvals = _approving;
        foreach (var (id, session) in _sessions)
        {
            Probe(id, session);
            string? payload = null;
            lock (session)
            {
                var ask = waiting.GetValueOrDefault(id);
                if (session.Asking != ask) { session.Asking = ask; session.Dirty = true; }
                var approval = approvals.GetValueOrDefault(id);
                if (session.Approving != approval) { session.Approving = approval; session.Dirty = true; }
                if (!session.Dirty) continue;
                session.Dirty = false;
                payload = session.ToJson(id).ToJsonString();
            }

            Broadcast("session", payload);
        }
    }

    // Most flushes read the asks of the last one: they are kept, not built again.
    private static bool Same(FrozenDictionary<string, PluginAskSummary> known, IReadOnlyCollection<PluginAskSummary> asking)
    {
        if (known.Count != asking.Count) return false;
        foreach (var ask in asking)
        {
            if (!known.TryGetValue(ask.SessionId, out var same) || same != ask) return false;
        }

        return true;
    }

    private static bool Same(FrozenDictionary<string, PluginPermissionSummary> known, IReadOnlyCollection<PluginPermissionSummary> approving)
    {
        if (known.Count != approving.Count) return false;
        foreach (var summary in approving)
        {
            if (!known.TryGetValue(summary.SessionId, out var same) || same != summary) return false;
        }

        return true;
    }

    // While a session is busy its steerability is asked again every 3 s, and once when it stops.
    private void Probe(string id, Session session)
    {
        bool busy;
        lock (session)
        {
            busy = session.State != Idle;
            if (!busy) { if (session.CanSteer) { session.CanSteer = false; session.Dirty = true; } return; }
            if (SteerProbe is null || session.Probing || DateTimeOffset.UtcNow - session.ProbedAt < TimeSpan.FromSeconds(3)) return;
            session.Probing = true;
        }

        _ = Task.Run(async () =>
        {
            bool can;
            // A probe that fails says nothing of the session: it is not offered to steer until the next one.
            try { can = await SteerProbe(id).ConfigureAwait(false); }
            catch (Exception) { can = false; }
            lock (session)
            {
                session.Probing = false;
                session.ProbedAt = DateTimeOffset.UtcNow;
                if (session.State == Idle) can = false;
                if (session.CanSteer != can) { session.CanSteer = can; session.Dirty = true; }
                // alta has no run for a session still shown busy (a stopped turn whose tool never reported its end):
                // after two such answers in a row the session is shown idle, as alta has it.
                session.NotRunning = can || session.State == Idle ? 0 : session.NotRunning + 1;
                if (session.NotRunning >= 2)
                {
                    session.NotRunning = 0;
                    session.Tools.Clear();
                    if (session.Kind == "activity") session.SetActivity(Idle); else session.Set(Idle, session.Kind, session.Line);
                }
            }
        });
    }

    /// <summary>The state of a session that a frame of the listeners carries; null for another event (a ping).</summary>
    internal static JsonObject? SessionState(string frame)
    {
        const string Prefix = "event: session\ndata: ";
        return frame.StartsWith(Prefix, StringComparison.Ordinal) ? JsonNode.Parse(frame[Prefix.Length..].Trim()) as JsonObject : null;
    }

    internal void Broadcast(string eventName, string json)
    {
        var frame = $"event: {eventName}\ndata: {json}\n\n";
        foreach (var listener in _listeners.Keys) listener.Writer.TryWrite(frame);
    }

    /// <summary>A listener gets the state of every session seen so far, then each change.</summary>
    internal Channel<string> Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        foreach (var (id, session) in _sessions)
            lock (session) channel.Writer.TryWrite($"event: session\ndata: {session.ToJson(id).ToJsonString()}\n\n");
        _listeners[channel] = 0;
        return channel;
    }

    internal void Unsubscribe(Channel<string> channel)
    {
        _listeners.TryRemove(channel, out _);
        channel.Writer.TryComplete();
    }

    /// <summary>Ends every stream: the phones connect again, and sign in again.</summary>
    internal void CloseListeners()
    {
        foreach (var listener in _listeners.Keys) Unsubscribe(listener);
    }

    /// <summary>The first line of a text, without markup noise, cut to the length of a line on a phone.</summary>
    internal static string Concise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(MobileActivity.PlainLine).FirstOrDefault(static l => l.Length > 0) ?? "";
        return line.Length <= LineLength ? line : line[..(LineLength - 1)] + "…";
    }

    // What a tool works on, when its details say: the command it runs, the file or the query.
    private static string? Detail(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } value) return null;
        foreach (var name in (string[])["command", "path", "file", "filePath", "query", "url", "pattern"])
        {
            if (value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.String) return found.GetString();
            if (value.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object
                && arguments.TryGetProperty(name, out found) && found.ValueKind == JsonValueKind.String) return found.GetString();
        }

        return null;
    }

    private sealed class Session
    {
        internal string State = Idle;
        internal string? ProjectId;
        internal string? Kind;
        internal string? Line;
        internal DateTimeOffset At;
        internal bool Dirty;
        internal readonly HashSet<string> Tools = new(StringComparer.Ordinal);
        internal readonly MobileActivity Activity = new();
        internal bool CanSteer, Probing;
        internal PluginAskSummary? Asking;
        internal PluginPermissionSummary? Approving;
        // What the model suggested as the next prompt once the last turn ended; null once another one started.
        internal string? Suggestion;
        // Whether the plugin sees the events of the session: since one of them, until its shutdown.
        internal bool Followed;
        internal int NotRunning;
        internal DateTimeOffset ProbedAt;

        internal void SetActivity(string state)
        {
            var summary = Activity.ToJson(state != Idle);
            Set(state, "activity", (string?)summary["headline"]);
        }

        internal void Set(string state, string? kind, string? line)
        {
            State = state;
            Kind = kind;
            Line = line;
            At = DateTimeOffset.UtcNow;
            Dirty = true;
        }

        internal JsonObject ToJson(string id) => new()
        {
            ["id"] = id, ["projectId"] = ProjectId, ["live"] = State, ["kind"] = Kind, ["line"] = Line, ["at"] = At == default ? null : At.ToString("O"),
            ["activity"] = Kind == "activity" ? Activity.ToJson(State != Idle) : null,
            ["canSteer"] = CanSteer, ["asking"] = Asking is { } ask ? MobileAsks.Mark(ask) : null,
            ["approving"] = Approving is { } approval ? MobilePermissions.Mark(approval) : null,
            ["suggestion"] = Suggestion,
        };
    }
}
