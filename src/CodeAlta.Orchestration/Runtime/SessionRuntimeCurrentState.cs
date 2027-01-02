using CodeAlta.Agent;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>What one session of the runtime is doing, for a summary of every session at once.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProjectId">The project of the session; <see langword="null"/> for a chat.</param>
/// <param name="Title">The title of the session, as the runtime knows it.</param>
/// <param name="Running">Whether a run is in flight or queued prompts are being sent.</param>
/// <param name="BackgroundTasks">How many tasks go on in the background for it: those of its provider, jobs and scripts.</param>
/// <param name="Failed">Whether its last run ended with an error and no run started since.</param>
public sealed record SessionRuntimeOverview(string SessionId, string? ProjectId, string Title, bool Running, int BackgroundTasks, bool Failed)
{
    /// <summary>Gets whether the runtime is forwarding a result or preparing to send a queued prompt.</summary>
    public bool PendingTurn { get; init; }

    /// <summary>Gets whether this session itself has work, including in the background.</summary>
    public bool Busy => Running || PendingTurn || BackgroundTasks > 0;

    /// <summary>Gets the session that created this one, when one did; <see langword="null"/> otherwise.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Gets the space the session records; <see langword="null"/> for a session that records none.</summary>
    public string? SpaceId { get; init; }

    /// <summary>Gets when a prompt about to run took the session out of the archive, the last time; <see langword="null"/> otherwise.</summary>
    public DateTimeOffset? RestoredForRunAt { get; init; }

    /// <summary>Gets the key of the provider the session runs with now; <see langword="null"/> when it is not known.</summary>
    public string? ProviderKey { get; init; }
}

/// <summary>What a session records of where it belongs.</summary>
/// <param name="SpaceId">The space its journal names; <see langword="null"/> for a session created before sessions had a space.</param>
/// <param name="ProjectId">Its project; <see langword="null"/> for a chat.</param>
public sealed record SessionSpaceRecord(string? SpaceId, string? ProjectId)
{
    /// <summary>The kind this session selects its prompts for.</summary>
    public string? SessionKind { get; init; }

    /// <summary>Gets the session that created this one, when one did; <see langword="null"/> otherwise.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Gets the creator session link (when created by a session without <c>NoParent</c>); <see langword="null"/> otherwise.</summary>
    public string? CreatedBySessionId { get; init; }
}

/// <summary>A session that is at work, and the folder it works in.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="Folder">The folder its tools run in.</param>
/// <param name="Worktree">Whether that folder is a git worktree of its project, not the folder of the project.</param>
public sealed record SessionWorkFolder(string SessionId, string Folder, bool Worktree);

/// <summary>Immutable point-in-time facts known to this runtime, not provider quiescence or recoverable history.</summary>
/// <param name="RuntimeInstanceId">Identity of this runtime instance, independent of Display epochs.</param>
/// <param name="SessionId">The queried durable session identifier.</param>
/// <param name="CoordinatorTransitionInProgress">Whether coordinator creation/replacement/detachment has a retained transition.</param>
/// <param name="Entry">The observed runtime entry, or null when none is retained. Absence does not mean idle, completed, or no durable session.</param>
public sealed record SessionRuntimeCurrentState(Guid RuntimeInstanceId, string SessionId,
    bool CoordinatorTransitionInProgress, SessionRuntimeCurrentEntry? Entry)
{
    /// <summary>
    /// What the model of a session without <see cref="Entry"/> suggested as the next prompt once its last run ended, as
    /// its journal keeps it (<see cref="CodeAlta.Agent.Runtime.AgentSessionSummary.PromptSuggestion"/>); null otherwise,
    /// and always for a session with an entry, whose <see cref="SessionRuntimeCurrentEntry.PromptSuggestion"/> says it.
    /// Only the observation of a session the frontend shows reads it (<see cref="SessionRuntimeService.ObserveOwnedStateAsync"/>).
    /// </summary>
    public string? PromptSuggestion { get; init; }

    /// <summary>The run whose answer made <see cref="PromptSuggestion"/>, when it is known.</summary>
    public string? PromptSuggestionRunId { get; init; }

    /// <summary>
    /// What goes on in the background for a session without <see cref="Entry"/>: its background jobs and scripts, which
    /// are the host's and need no attachment. Empty for a session with an entry, whose
    /// <see cref="SessionRuntimeCurrentEntry.BackgroundTasks"/> lists them.
    /// </summary>
    public IReadOnlyList<SessionRuntimeBackgroundTask> BackgroundTasks { get; init; } = [];
}

/// <summary>
/// Immutable captured entry facts. No active run recorded does not prove provider inactivity.
/// Queue depth is unknown: only the in-memory drain flag is captured. Configuration is runtime-captured,
/// not verified provider-effective settings. This value carries no effect acknowledgement or state revision.
/// </summary>
/// <param name="AttachmentGeneration">Existing attachment ordinal, scoped by runtime instance. Identifies replacement, not state ordering.</param>
/// <param name="IsTerminated">Whether the runtime entry observed a Shutdown event, not successful run completion.</param>
/// <param name="IsRetiring">Whether attachment handle admission was closed at capture.</param>
/// <param name="ActiveRunId">Recorded active run identifier, or null when none is recorded.</param>
/// <param name="QueueDrainInProgress">Whether the entry has a queue submission drain in progress.</param>
/// <param name="ProviderId">Captured provider identifier.</param>
/// <param name="ProviderKey">Captured provider configuration key, not credentials.</param>
/// <param name="ModelId">Captured model setting, when supplied.</param>
/// <param name="ReasoningEffort">Captured reasoning setting, when supplied.</param>
/// <param name="AgentPromptId">Captured coordinator prompt identifier.</param>
/// <param name="PendingAgentPromptId">Separately pending prompt selection, not yet the captured coordinator setting.</param>
public sealed record SessionRuntimeCurrentEntry(long AttachmentGeneration, bool IsTerminated, bool IsRetiring,
    string? ActiveRunId, bool QueueDrainInProgress, string ProviderId, string ProviderKey, string? ModelId,
    AgentReasoningEffort? ReasoningEffort, string? AgentPromptId, string? PendingAgentPromptId)
{
    /// <summary>Last valid timestamp admitted from this attachment's session/provider-correlated agent events, not historical latest activity.</summary>
    public SessionRuntimeActivity? Activity { get; init; }

    /// <summary>
    /// What goes on in the background for the session outside its runs: the tasks of the provider of this
    /// attachment, as its last event listed them, and the background jobs of the session. The ones that go on come
    /// first, then the last ones that ended. Bounded; empty when there is none.
    /// </summary>
    public IReadOnlyList<SessionRuntimeBackgroundTask> BackgroundTasks { get; init; } = [];

    /// <summary>
    /// Whether the session can be followed and driven from elsewhere (Claude Code's Remote Control), as the last
    /// event of its provider told it; off for a provider that has none.
    /// </summary>
    public AgentRemoteControl RemoteControl { get; init; } = AgentRemoteControl.Off;

    /// <summary>
    /// What the model of the session suggested as the next prompt of the user once its last turn ended (the
    /// <see cref="CodeAlta.Agent.AgentNextPromptTag"/> of its answer); null when it suggested nothing, and once a run
    /// started since.
    /// </summary>
    public string? PromptSuggestion { get; init; }

    /// <summary>
    /// The run whose answer made <see cref="PromptSuggestion"/>, when it is known: a later run that suggests the same
    /// text is told apart from it by this run.
    /// </summary>
    public string? PromptSuggestionRunId { get; init; }

    /// <summary>
    /// Whether the provider reported that the last request of the attachment ran in fast mode
    /// (<see cref="CodeAlta.Agent.AgentOperationUsageSnapshot.FastMode"/>); null until a response of the attachment says it.
    /// </summary>
    public bool? ReportedFastMode { get; init; }
}

/// <summary>A background task of a session, as the runtime last heard of it.</summary>
/// <param name="TaskId">The identity of the task for its provider.</param>
/// <param name="Kind">What the task is: <c>command</c>, <c>agent</c>, <c>workflow</c>, or the name the provider gives it.</param>
/// <param name="Description">What the task does, when the provider says it.</param>
/// <param name="ToolCallId">The tool call that started the task, when the provider says it.</param>
/// <param name="StartedAt">When the task was first known; null for a task that ended.</param>
/// <param name="Outcome">Null while the task goes on; how it ended otherwise.</param>
public sealed record SessionRuntimeBackgroundTask(string TaskId, string Kind, string? Description, string? ToolCallId,
    DateTimeOffset? StartedAt, AgentBackgroundTaskOutcome? Outcome)
{
    /// <summary>
    /// Gets a value indicating whether the task is a background job of the host (<see cref="Jobs.SessionJobService"/>),
    /// whose output can be read, rather than a task of the provider.
    /// </summary>
    public bool IsJob { get; init; }

    /// <summary>Gets the exit code of the command of a job that ended by itself.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Gets when a job ended; null while it runs, and for a task of the provider.</summary>
    public DateTimeOffset? EndedAt { get; init; }
}

/// <summary>Actor-owned attachment-local activity. Arrival order, not maximum timestamp; never a journal total.</summary>
/// <param name="Timestamp">Timestamp of the last valid matching admitted agent event, otherwise unknown.</param>
/// <param name="AdmittedEvents">Matching valid callback count, saturating at Int64 maximum.</param>
/// <param name="OmittedEvents">Foreign-identity or invalid-time callbacks rejected on the current nonretiring attachment.</param>
public sealed record SessionRuntimeActivity(DateTimeOffset? Timestamp, long AdmittedEvents, long OmittedEvents);
