using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>A run of an owned session that failed on its provider, as a fallback reads it.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ParentSessionId">The session that delegated it, or <see langword="null"/>.</param>
/// <param name="ProviderKey">The provider the run failed on.</param>
/// <param name="ModelId">The model of the run, when the session names one.</param>
/// <param name="ReasoningEffort">The reasoning effort of the run, when the session names one.</param>
/// <param name="PermissionMode">The permission mode of the session, or <see langword="null"/> for the one of its provider.</param>
/// <param name="AgentPromptId">The agent prompt of the session.</param>
/// <param name="Tier">The tier the session runs on, or <see langword="null"/> for a model chosen by hand.</param>
/// <param name="Error">The error that ended the run.</param>
/// <param name="HasQueuedPrompts">Whether prompts wait in the queue of the session.</param>
/// <param name="Scope">The tiers of the space of the session, and the providers available there.</param>
/// <param name="Sandboxed">Whether the session runs in a sandbox: it falls back only on a provider whose tools a sandbox holds.</param>
internal sealed record RunFailureNotice(
    string SessionId,
    string? ParentSessionId,
    string ProviderKey,
    string? ModelId,
    CodeAlta.Agent.AgentReasoningEffort? ReasoningEffort,
    string? PermissionMode,
    string? AgentPromptId,
    ModelTier? Tier,
    CodeAlta.Agent.AgentErrorEvent Error,
    bool HasQueuedPrompts,
    ModelTierScope Scope,
    bool Sandboxed = false);

/// <summary>A session as CodeAlta reads it to choose the model of its next turn on Adaptive.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProviderKey">The provider it runs on.</param>
/// <param name="ModelId">The model it runs, when it names one.</param>
/// <param name="ReasoningEffort">The reasoning effort it runs with, when it names one.</param>
/// <param name="PermissionMode">Its permission mode, or <see langword="null"/> for the one of its provider.</param>
/// <param name="AgentPromptId">Its agent prompt.</param>
/// <param name="Tier">The tier it runs on, or <see langword="null"/> for a model chosen by hand.</param>
/// <param name="Adaptive">Whether CodeAlta chooses the models of each of its turns.</param>
/// <param name="Level">The level of Adaptive it chose, or <see langword="null"/> for the default level.</param>
/// <param name="HasQueuedPrompts">Whether prompts wait in its queue.</param>
/// <param name="Scope">The tiers of its space, the providers available there, and Adaptive.</param>
internal sealed record AdaptiveSessionNotice(
    string SessionId,
    string ProviderKey,
    string? ModelId,
    CodeAlta.Agent.AgentReasoningEffort? ReasoningEffort,
    string? PermissionMode,
    string? AgentPromptId,
    ModelTier? Tier,
    bool Adaptive,
    AdaptiveLevel? Level,
    bool HasQueuedPrompts,
    ModelTierScope Scope);

public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Decides on the actor of a session whether a run that failed on its provider goes on with another model. It
    /// returns what starts the fallback, which then owns what was held back of the failure, or <see langword="null"/>
    /// to let the failure through. It must not wait.
    /// </summary>
    internal Func<RunFailureNotice, Action<HeldRunFailure>?>? RunFailureFallback { get; set; }

    /// <summary>
    /// Told the provider of a run that failed because the provider no longer has its model, on the actor of the
    /// session: the models of that provider are read again. It must not wait.
    /// </summary>
    internal Action<string>? ModelUnavailable { get; set; }

    /// <summary>
    /// Reads the model tiers and the fallback of the settings. A file that cannot be read, or whose tiers are not
    /// valid, gives no tier and no fallback: the settings say what is wrong when they are opened.
    /// </summary>
    /// <returns>The settings.</returns>
    public ModelSettings LoadModelSettings()
    {
        try { return _configStore.LoadGlobalModelSettings(); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ModelSettings.Default;
        }
    }

    /// <summary>
    /// Reads the tiers of models and the fallback of a space: its own when its file sets tiers, the global ones
    /// otherwise, with the providers available there.
    /// </summary>
    /// <param name="spaceId">The space the session records, or <see langword="null"/>.</param>
    /// <param name="projectId">The project of the session, or <see langword="null"/> for a chat.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The tiers of the space.</returns>
    public async Task<ModelTierScope> LoadModelTierScopeAsync(string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        // The space and the providers it has are those the sends and the provider switches of the session check.
        var (id, space) = await ResolveSpaceAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);
        var models = LoadModelSettings();
        var providers = (space?.Settings.NewSessions?.Adaptive ?? models.Adaptive) is null ? null : ProviderStates?.Invoke();
        return ModelTierScope.Of(models, space ?? new SpaceDescriptor { Id = id }, LoadSpaceAssignments(), providers);
    }

    // Runs on the actor of the session, with the error of a run.
    private async ValueTask<Action<HeldRunFailure>?> TryClaimRunFailureAsync(string sessionId, RuntimeSessionEntry entry, CodeAlta.Agent.AgentErrorEvent error)
    {
        if (error.Failure is { Kind: CodeAlta.Agent.AgentFailureKind.ModelUnavailable } && !string.IsNullOrWhiteSpace(entry.ProviderKey))
            ModelUnavailable?.Invoke(entry.ProviderKey);
        // A run executing with a temporary per-run override (such as a skill's model or effort) must never trigger
        // permanent session fallback or attribute the failure to the session's healthy base model.
        if (entry.IsTemporaryRun(error.RunId))
            return null;
        if (_abortHolds.ContainsKey(sessionId) || RunFailureFallback is not { } fallback || entry.IsTerminated || error.RunId is null
            || error.Failure is not { Kind: CodeAlta.Agent.AgentFailureKind.QuotaExhausted or CodeAlta.Agent.AgentFailureKind.RateLimited or CodeAlta.Agent.AgentFailureKind.Unavailable or CodeAlta.Agent.AgentFailureKind.ModelUnavailable })
            return null;
        try
        {
            var local = await ReadLatestLocalStateAsync(sessionId, entry.CreatedAt, CancellationToken.None).ConfigureAwait(false);
            var scope = await LoadModelTierScopeAsync(entry.SpaceId, entry.ProjectId, CancellationToken.None).ConfigureAwait(false);
            var tier = ParseStoredTier(local?.Tier);
            if (tier is { } recorded && !scope.Tiers.Contains(recorded)) return null;
            var sandboxed = (await GetSessionSandboxAsync(sessionId, CancellationToken.None).ConfigureAwait(false)).IsSandboxed;
            return fallback(new RunFailureNotice(
                sessionId,
                entry.ParentSessionId,
                entry.ProviderKey,
                entry.Model ?? local?.ModelId,
                entry.ReasoningEffort ?? local?.ReasoningEffort,
                entry.PermissionMode,
                entry.PendingAgentPromptId ?? entry.AgentPromptId,
                tier,
                error,
                local?.HasPendingQueuedPrompts() ?? false,
                scope,
                sandboxed));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // What cannot be read is a failure that goes through as it is.
            return null;
        }
    }

    /// <summary>
    /// Reads what a session that stopped on a limit resumes with, as the fallback reads a failed run: the provider,
    /// model, tier and permission mode it has now, its queue, its space and its sandbox. A session attached to its
    /// provider gives what it runs; one that is not gives what it saved.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="error">The error that stopped the run the resume continues.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The notice, or <see langword="null"/> for a session that is not known or is archived.</returns>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    internal async Task<RunFailureNotice?> ReadResumeNoticeAsync(string sessionId, CodeAlta.Agent.AgentErrorEvent error, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(error);
        return await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    var session = await ResolveOwnedSessionBodyAsync(sessionId, token).ConfigureAwait(false);
                    if (session is null) return null;
                    var local = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
                    if (local?.Archived == true) return null;
                    _entries.TryGetValue(sessionId, out var entry);
                    if (entry is { IsTerminated: true }) entry = null;
                    var spaceId = entry is null ? session.SpaceId : entry.SpaceId;
                    var projectId = entry is null ? session.ProjectRef : entry.ProjectId;
                    var scope = await LoadModelTierScopeAsync(spaceId, projectId, token).ConfigureAwait(false);
                    var tier = ParseStoredTier(local?.Tier);
                    if (tier is { } recorded && !scope.Tiers.Contains(recorded)) return null;
                    var sandboxed = (await GetSessionSandboxAsync(sessionId, token).ConfigureAwait(false)).IsSandboxed;
                    return new RunFailureNotice(
                        sessionId,
                        entry?.ParentSessionId ?? session.ParentSessionId,
                        entry?.ProviderKey ?? local?.ProviderKey ?? session.ProviderKey ?? session.ProviderId,
                        entry?.Model ?? local?.ModelId ?? session.ModelId,
                        entry?.ReasoningEffort ?? local?.ReasoningEffort ?? session.ReasoningEffort,
                        entry is null ? local?.PermissionMode ?? session.PermissionMode : entry.PermissionMode,
                        entry?.PendingAgentPromptId ?? entry?.AgentPromptId ?? local?.AgentPromptId ?? session.AgentPromptId,
                        tier,
                        error,
                        local?.HasPendingQueuedPrompts() ?? false,
                        scope,
                        sandboxed);
                }, CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads what CodeAlta needs to choose the next model of a session on Adaptive: the provider, model and permission
    /// mode it has now, its tier, whether it is on Adaptive, its queue and its scope.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The notice, or <see langword="null"/> for a session that is not known or is archived.</returns>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    internal async Task<AdaptiveSessionNotice?> ReadAdaptiveNoticeAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    var session = await ResolveOwnedSessionBodyAsync(sessionId, token).ConfigureAwait(false);
                    if (session is null) return null;
                    var local = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
                    if (local?.Archived == true) return null;
                    _entries.TryGetValue(sessionId, out var entry);
                    if (entry is { IsTerminated: true }) entry = null;
                    var scope = await LoadModelTierScopeAsync(entry?.SpaceId ?? session.SpaceId, entry?.ProjectId ?? session.ProjectRef, token).ConfigureAwait(false);
                    return new AdaptiveSessionNotice(
                        sessionId,
                        entry?.ProviderKey ?? local?.ProviderKey ?? session.ProviderKey ?? session.ProviderId,
                        entry?.Model ?? local?.ModelId ?? session.ModelId,
                        entry?.ReasoningEffort ?? local?.ReasoningEffort ?? session.ReasoningEffort,
                        entry is null ? local?.PermissionMode ?? session.PermissionMode : entry.PermissionMode,
                        entry?.PendingAgentPromptId ?? entry?.AgentPromptId ?? local?.AgentPromptId ?? session.AgentPromptId,
                        TierInScope(local?.Tier, scope),
                        local?.Adaptive == true,
                        AdaptiveLevels.Parse(local?.AdaptiveLevel),
                        local?.HasPendingQueuedPrompts() ?? false,
                        scope);
                }, CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What a fallback held back of a failed run: the notification of its parent and the drain of its queue. Either
    /// the session went on with another model (<see cref="Replace"/>), or they go out as they would have
    /// (<see cref="ReleaseAsync"/>).
    /// </summary>
    internal sealed class HeldRunFailure
    {
        private readonly SessionRuntimeService _runtime;
        private readonly IReadOnlyList<ParentNotificationWork> _notifications;
        private readonly long _admitted;
        private int _settled;

        internal HeldRunFailure(SessionRuntimeService runtime, string sessionId, IReadOnlyList<ParentNotificationWork> notifications)
        {
            _runtime = runtime;
            SessionId = sessionId;
            _notifications = notifications;
            _admitted = runtime.CaptureAbortSequence();
        }

        /// <summary>Gets the session.</summary>
        public string SessionId { get; }

        /// <summary>Gets whether the failure has a parent to tell.</summary>
        public bool NotifiesParent => _notifications.Count > 0;

        /// <summary>The session went on: its parent is not told of the failure that was replaced.</summary>
        public void Replace() => Interlocked.Exchange(ref _settled, 1);

        /// <summary>The fallback did not happen: the parent is told of the failure and the queue drains.</summary>
        public async Task ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0 || _runtime.IsStoppedDelivery(SessionId, _admitted)) return;
            foreach (var notification in _notifications)
            {
                await _runtime.DeliverParentNotificationAsync(notification).ConfigureAwait(false);
            }

            await _runtime.TryDrainNextQueuedPromptAsync(SessionId).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the tier of models a session runs on, as it was last chosen.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The tier, or <see langword="null"/> for a session whose model was chosen by hand or that is not known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public async Task<ModelTier?> GetSessionTierAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(token => ReadSessionTierAsync(sessionId, token), CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the tier of models a session runs on, or that its model was chosen by hand. It changes what the
    /// session falls back on, not the model it runs: the model is chosen with the selection of its next prompt.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="tier">The tier, or <see langword="null"/> for a model chosen by hand.</param>
    /// <param name="cancellationToken">Stops waiting; what was started is completed.</param>
    /// <returns>Whether the session is known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public Task<bool> SetSessionTierAsync(string sessionId, ModelTier? tier, CancellationToken cancellationToken = default)
        => SetSessionModelChoiceAsync(sessionId, tier, adaptive: null, level: null, cancellationToken);

    /// <summary>
    /// Records the tier of models a session runs on and whether CodeAlta chooses the model of each of its turns (Adaptive),
    /// as <see cref="SetSessionTierAsync"/> records the tier alone.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="tier">The tier, or <see langword="null"/> for a model chosen by hand.</param>
    /// <param name="adaptive">Whether the session is on Adaptive; <see langword="null"/> keeps what it records.</param>
    /// <param name="cancellationToken">Stops waiting; what was started is completed.</param>
    /// <returns>Whether the session is known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public Task<bool> SetSessionModelChoiceAsync(string sessionId, ModelTier? tier, bool? adaptive, CancellationToken cancellationToken = default)
        => SetSessionModelChoiceAsync(sessionId, tier, adaptive, level: null, cancellationToken);

    /// <summary>
    /// Records the tier of models a session runs on, whether it is on Adaptive and the level of Adaptive it chose, as
    /// <see cref="SetSessionModelChoiceAsync(string, ModelTier?, bool?, CancellationToken)"/> records the first two.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="tier">The tier, or <see langword="null"/> for a model chosen by hand.</param>
    /// <param name="adaptive">Whether the session is on Adaptive; <see langword="null"/> keeps what it records.</param>
    /// <param name="level">
    /// The level of Adaptive of a session put on it; <see langword="null"/> keeps the level it records. A session taken
    /// off Adaptive forgets its level.
    /// </param>
    /// <param name="cancellationToken">Stops waiting; what was started is completed.</param>
    /// <returns>Whether the session is known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public async Task<bool> SetSessionModelChoiceAsync(string sessionId, ModelTier? tier, bool? adaptive, AdaptiveLevel? level, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await AdmitAsync(async () =>
        {
            using var lease = HoldForWrite(sessionId);
            while (true)
            {
                ObjectDisposedException.ThrowIf(_forwarding.IsClosed, this);
                var (transition, known) = await GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    // An attachment that is being made reads what is saved: it is waited for first.
                    if (_transitions.TryGetValue(sessionId, out var pending)) return ((Task?)pending, false);
                    return (null, await WriteSessionTierAsync(sessionId, tier, adaptive, level, token).ConfigureAwait(false));
                }, CancellationToken.None).ConfigureAwait(false);
                if (transition is null) return known;
                // Its failure belongs to the one that attaches.
                await transition.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
            }
        }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the tier of models a session runs on and whether it is on Adaptive, as they were last chosen.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The tier (<see langword="null"/> for a model chosen by hand) and whether CodeAlta chooses the model of each turn.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public async Task<(ModelTier? Tier, bool Adaptive)> GetSessionModelChoiceAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    var session = await ResolveOwnedSessionBodyAsync(sessionId, token, resolveAgentPrompt: false).ConfigureAwait(false);
                    if (session is null) return ((ModelTier?)null, false);
                    var local = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
                    var tier = await ResolveRecordedTierAsync(session, local?.Tier, token).ConfigureAwait(false);
                    return (tier, local?.Adaptive == true);
                }, CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the level of Adaptive a session chose, as it was last chosen.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The level, or <see langword="null"/> for a session that is not on Adaptive, takes the default level, or is not known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    public async Task<AdaptiveLevel?> GetSessionAdaptiveLevelAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    var session = await ResolveOwnedSessionBodyAsync(sessionId, token, resolveAgentPrompt: false).ConfigureAwait(false);
                    if (session is null) return (AdaptiveLevel?)null;
                    var local = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
                    return local?.Adaptive == true ? AdaptiveLevels.Parse(local.AdaptiveLevel) : null;
                }, CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ModelTier? ParseStoredTier(string? name)
        => ModelTier.TryParse(name, out var tier) ? tier : null;

    private static ModelTier? TierInScope(string? name, ModelTierScope scope)
        => ParseStoredTier(name) is { } tier && scope.Tiers.Contains(tier) ? tier : null;

    // Runs on the actor of the session.
    private async ValueTask<ModelTier?> ReadSessionTierAsync(string sessionId, CancellationToken token)
    {
        var session = await ResolveOwnedSessionBodyAsync(sessionId, token, resolveAgentPrompt: false).ConfigureAwait(false);
        if (session is null) return null;
        var local = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
        return await ResolveRecordedTierAsync(session, local?.Tier, token).ConfigureAwait(false);
    }

    private async ValueTask<ModelTier?> ResolveRecordedTierAsync(SessionViewDescriptor session, string? name, CancellationToken token)
    {
        if (ParseStoredTier(name) is not { } tier) return null;
        if (tier.IsBuiltIn) return tier;
        _entries.TryGetValue(session.SessionId, out var entry);
        var scope = await LoadModelTierScopeAsync(entry is null ? session.SpaceId : entry.SpaceId,
            entry is null ? session.ProjectRef : entry.ProjectId, token).ConfigureAwait(false);
        return scope.Tiers.Contains(tier) ? tier : null;
    }

    /// <summary>Clears a persisted custom tier that no longer exists in the session's scope.</summary>
    internal async Task ClearRemovedSessionTierAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await AdmitAsync(
                () => GetActorForWork(sessionId).QueryAsync(async token =>
                {
                    var session = await ResolveOwnedSessionBodyAsync(sessionId, token).ConfigureAwait(false);
                    if (session is not null) await ClearRemovedSessionTierOnActorAsync(session, token).ConfigureAwait(false);
                    return true;
                }, CancellationToken.None).AsTask(),
                cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Runs on the actor of the session.
    private async ValueTask ClearRemovedSessionTierOnActorAsync(SessionViewDescriptor session, CancellationToken token)
    {
        var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, token).ConfigureAwait(false);
        if (ParseStoredTier(localState?.Tier) is not { IsBuiltIn: false } tier) return;
        _entries.TryGetValue(session.SessionId, out var entry);
        var scope = await LoadModelTierScopeAsync(entry is null ? session.SpaceId : entry.SpaceId,
            entry is null ? session.ProjectRef : entry.ProjectId, token).ConfigureAwait(false);
        if (scope.Tiers.Contains(tier)) return;
        localState!.Tier = null;
        await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, token).ConfigureAwait(false);
    }

    // Runs on the actor of the session. A null adaptive keeps what the session records, and a null level the level it records.
    private async ValueTask<bool> WriteSessionTierAsync(string sessionId, ModelTier? tier, bool? adaptive, AdaptiveLevel? level, CancellationToken token)
    {
        var session = await ResolveOwnedSessionBodyAsync(sessionId, token).ConfigureAwait(false);
        if (session is null) return false;
        var name = tier is { } chosen ? chosen.Name : null;
        var localState = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, token).ConfigureAwait(false);
        var recorded = adaptive is false ? null : adaptive ?? localState?.Adaptive;
        var levelName = recorded is not true ? null : level is { } asked ? AdaptiveLevels.NameOf(asked) : localState?.AdaptiveLevel;
        if (localState is not null && string.Equals(localState.Tier, name, StringComparison.Ordinal) && localState.Adaptive == recorded
            && string.Equals(localState.AdaptiveLevel, levelName, StringComparison.Ordinal)) return true;
        if (localState is null)
        {
            localState = new SessionViewLocalState();
            CopySessionMetadata(session, localState);
        }

        localState.Tier = name;
        localState.Adaptive = recorded;
        localState.AdaptiveLevel = levelName;
        await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, token).ConfigureAwait(false);
        return true;
    }
}
