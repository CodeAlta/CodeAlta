using CodeAlta.Agent;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>The scripts of Code Mode that run for sessions, as the runtime sees them: background work, as jobs are.</summary>
public interface ISessionScriptRuns
{
    /// <summary>Lists the sessions that have a script running.</summary>
    /// <returns>Their ids.</returns>
    IReadOnlyCollection<string> ListSessionsWithRunningScripts();

    /// <summary>Reads the background scripts still running or delivering results, without building the task history.</summary>
    /// <returns>The running count and whether a result is pending, keyed by session id, ignoring case.</returns>
    IReadOnlyDictionary<string, (int Running, bool Delivering)> GetBackgroundActivityBySession();

    /// <summary>Lists the scripts of a session as its background tasks (kind <c>workflow</c>): those that run, then those that ended a short while ago.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The tasks.</returns>
    IReadOnlyList<SessionRuntimeBackgroundTask> ListTasks(string sessionId);

    /// <summary>Stops the scripts of a session.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>A task that completes when they ended.</returns>
    Task StopAsync(string sessionId);

    /// <summary>Stops one script of a session that runs, saying who stops it; its result still comes back to the session.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="runId">The run.</param>
    /// <param name="by">Who stops it, such as <c>the user</c>; null to say nothing.</param>
    /// <returns>Whether a run of that session was running and is stopped.</returns>
    bool StopRun(string sessionId, string runId, string? by);

    /// <summary>
    /// Tells that a turn of a session ended: the results of the scripts that ended during the turn that started them, and
    /// that no wait took, come back to the session as prompts.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>A task that completes when the results are given.</returns>
    Task TurnEndedAsync(string sessionId);

    /// <summary>
    /// Gets the mode of Code Mode a session has now, on a provider and a model: <c>off</c>, <c>on</c> (it has <c>exec</c>)
    /// or <c>only</c> (<c>exec</c> takes over its tools).
    /// </summary>
    /// <param name="sessionId">The session, or null.</param>
    /// <param name="providerKey">The key of its provider, or null.</param>
    /// <param name="modelId">Its model, or null.</param>
    /// <returns>The mode.</returns>
    string CodeModeOf(string? sessionId, string? providerKey, string? modelId);
}

public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Gets or sets the scripts of Code Mode of the host: an abort of a tree stops those of its sessions, and the sessions
    /// running one are at work when CodeAlta asks before exiting. Null for a host without them.
    /// </summary>
    public ISessionScriptRuns? ScriptRuns { get; set; }

    // Ownership spans the gaps between turns (including a kept session and a Fleet seat). The driver can still
    // be aborting a prompt after the script has stopped waiting for it, so each holds the child independently.
    private readonly Dictionary<string, int> _scriptChildren = new(StringComparer.OrdinalIgnoreCase);

    internal IDisposable HoldScriptChildSession(string sessionId) => new LeaseList([HoldSession(sessionId), HoldScriptChild(sessionId)]);

    /// <summary>Reserves a child for a script until the driver releases it.</summary>
    /// <param name="sessionId">The child session.</param>
    /// <returns>The reservation, released on disposal.</returns>
    public IDisposable HoldScriptChild(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_scriptChildren) _scriptChildren[sessionId] = _scriptChildren.GetValueOrDefault(sessionId) + 1;
        return new ScriptChildHold(this, sessionId);
    }

    /// <summary>Whether a script still owns the child, even between turns or while stopping it.</summary>
    /// <param name="sessionId">The child session.</param>
    /// <returns>True while direct prompts would interfere with the script's result or its cancellation.</returns>
    public bool IsScriptChildBusy(string sessionId)
    {
        lock (_scriptChildren) return _scriptChildren.ContainsKey(sessionId);
    }

    private sealed class ScriptChildHold(SessionRuntimeService runtime, string sessionId) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (runtime._scriptChildren)
            {
                if (_released) return;
                _released = true;
                if (--runtime._scriptChildren[sessionId] == 0) runtime._scriptChildren.Remove(sessionId);
            }
        }
    }

    /// <summary>The refusal of a prompt that would interfere with a script or its cancellation.</summary>
    public const string ScriptChildBusyMessage = "A script still owns this session. Continue it directly after the script closes it or finishes stopping it.";

    /// <summary>
    /// Whether an actor provenance represents a user-driven action (for example a fork opened as a child in the UI),
    /// rather than an agent, workflow, automation, or external tool.
    /// </summary>
    internal static bool IsUserCreatedActor(AltaActorProvenance? createdBy)
        => createdBy is not null
            && string.IsNullOrWhiteSpace(createdBy.SourceSessionId)
            && string.IsNullOrWhiteSpace(createdBy.AutomationId)
            && (createdBy.OnBehalfOfUser || string.Equals(createdBy.Kind, AltaActorProvenance.UserKind, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a direct prompt can report back to this session's parent. A review critic or user-created child never does.</summary>
    /// <param name="session">The session taking the prompt.</param>
    /// <returns>True for an ordinary sub-agent child or a script child continued directly.</returns>
    public static bool CanNotifyParent(SessionViewDescriptor session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return CanNotifyParent(session.ParentSessionId, session.CreatedBy);
    }

    private static bool CanNotifyParent(string? parentSessionId, AltaActorProvenance? createdBy)
        => !string.IsNullOrWhiteSpace(parentSessionId)
            && createdBy is not { Kind: AltaActorProvenance.WorkflowKind, PromptProvenance: AgentPromptProvenance.AdaptiveReview }
            && !IsUserCreatedActor(createdBy);

    // The host queues the answers of grandchildren under AgentSession too. Unlike a direct message, those
    // prompts, jobs, reminders and model fallbacks inherit the recipient; they never change it.
    private static bool IsDirectPrompt(string sessionId, string? sourceSessionId, string? provenance, string? queueKind)
        => !string.Equals(sessionId, sourceSessionId, StringComparison.OrdinalIgnoreCase)
            && provenance is null or AgentPromptProvenance.AgentSession
            && queueKind is null or "queue" or "send" or "message" or "request" or "steer";

    // A steer joins a run; it cannot change who that run answers. Once the driver is gone, a send can
    // queue behind a last private turn, but must not be steered into it.
    internal bool IsScriptTurn(string sessionId)
        => IsScriptChildBusy(sessionId) || (_entries.TryGetValue(sessionId, out var entry) && entry.AwaitingDirectPrompt);

    /// <summary>Writes a record of a run of a script in the journal of its session; a session that is not known gets nothing.</summary>
    /// <param name="sessionId">The session that runs the script.</param>
    /// <param name="record">The record; its provider is the session's.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the record is written.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is null.</exception>
    public async Task AppendScriptRecordAsync(string sessionId, AgentWorkflowEvent record, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(record);
        if (await TryGetResumableSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not { } session)
        {
            return;
        }

        await AppendSessionEventAsync(session, record with { ProviderId = new ModelProviderId(session.ResolvedProviderKey) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the turn a session runs now, for the scripts of Code Mode: the id of its run in progress, or null when it runs
    /// none (<see cref="Scripts.CodeModeRunRegistry.ActiveTurnOf"/>).
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The id of the run, or null.</returns>
    public Task<string?> ReadActiveTurnAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadActiveRunIdAsync(sessionId);
    }

    /// <summary>
    /// Holds a session for a script that runs for it: until the hold is released, the session is not settled
    /// (<see cref="WhenSettledAsync"/> waits, so a headless run waits for its scripts) and is not retired.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The hold, or null when the session is retired or being retired.</returns>
    public IDisposable? TryHoldForScript(string sessionId)
        => TryHoldForSessionWork(sessionId);
}
