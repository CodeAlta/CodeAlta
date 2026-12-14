using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using System.Runtime.ExceptionServices;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// In-process CodeAlta agent runtime facade for active session and run coordination.
/// </summary>
/// <remarks>
/// <see cref="AgentHub"/> owns active in-memory session attachments, per-session run/control coordination,
/// subscriptions, and lifecycle events. Persisted session discovery/listing and model-provider probing are owned by
/// the session catalog and provider initialization services, not by this facade.
/// When composed with retention admission, preparation claims precede provider construction and remain owned by
/// the original attachment until its references, provider callbacks and dependency disposal have completed.
/// Canceling a waiter cannot release these claims. Resume also requires a currently existing owned journal.
/// Raw model-provider registrations transfer executor lifetime to <see cref="AgentRuntime"/>; their provider
/// wrapper must not own independent session work. The executor is disposed by that runtime, not twice through
/// both runtime and wrapper. Direct session-provider runtimes retain their own disposal ownership.
/// </remarks>
public sealed partial class AgentHub : IAsyncDisposable
{
    private readonly ModelProviderRegistry _modelProviderRegistry;
    private readonly string? _stateRootPath;
    private readonly IAgentSessionProjectionCache? _sessionProjectionCache;
    private readonly Dictionary<AgentSessionHandleId, SessionEntry> _sessions = new();
    private readonly BoundedRuntimeEventStream<OrchestrationEvent> _events = new();
    private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);
    private volatile bool _disposed;
    private readonly object _disposalGate = new();
    private Task? _disposeTask;
    private SessionEntry[]? _disposalEntries;

    internal IReadOnlyList<string> DescribePendingSessions()
    {
        var entries = Volatile.Read(ref _disposalEntries);
        if (entries is not null)
        {
            return entries
                .Where(static entry => !entry.Lifetime.DependenciesReleased)
                .Select(static entry => $"{entry.Coordinator.ProviderKey}:{entry.Coordinator.SessionId}")
                .ToArray();
        }

        var acquired = false;
        try
        {
            acquired = _gate.Wait(0);
            if (!acquired)
            {
                return [];
            }

            return _sessions.Values
                .Where(static entry => !entry.Lifetime.DependenciesReleased)
                .Select(static entry => $"{entry.Coordinator.ProviderKey}:{entry.Coordinator.SessionId}")
                .ToArray();
        }
        catch (ObjectDisposedException)
        {
            return [];
        }
        finally
        {
            if (acquired)
            {
                try { _gate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    internal IReadOnlyList<ModelProviderDescriptor> SelectionProviders => _modelProviderRegistry.ListProviders();

    internal async Task<IReadOnlyList<AgentModelInfo>> ListProviderModelsAsync(ModelProviderId providerId, CancellationToken cancellationToken)
    {
        if (!_modelProviderRegistry.TryGetProvider(providerId, out _))
        {
            return [];
        }

        try
        {
            var runtime = await _modelProviderRegistry.GetOrCreateRuntimeAsync(providerId, cancellationToken).ConfigureAwait(false);
            if (runtime is IAgentModelProviderRuntime agent)
            {
                if (agent.ModelCatalog is { } catalog)
                {
                    return await catalog.ListModelsAsync(agent.RuntimeDescriptor, cancellationToken).ConfigureAwait(false);
                }

                var registration = agent.CreateProviderRegistration();
                if ((registration.ModelCatalog ?? registration.TurnExecutor as IModelProviderModelCatalog) is { } turnCatalog)
                {
                    return await turnCatalog.ListModelsAsync(registration.Provider, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !OwnedProviderEventForwarding.HasRetention(exception))
        {
            // Model catalog probing is best-effort for skill override resolution, while retention failures propagate.
        }

        return [];
    }

    // The locks of the journals, shared with the other writers of the process (the list of sessions appends state records
    // to the same journals). FileShare keeps two writers apart on Windows only: on Linux and macOS, two writers with
    // locks of their own append at the same offset, and the second record overwrites the first.
    internal AgentSessionJournalFile JournalFile { get; init; } = new();

    /// <summary>
    /// Gets or initializes what masks the secrets of the machine in the tool results and events of the sessions of the
    /// hub, before they are journaled, published or traced; null masks nothing.
    /// </summary>
    public AgentSecretMasker? SecretMasker { get; init; }

    /// <summary>The version of the registration of a provider (<see cref="ModelProviderRegistry.GetRegistrationVersion"/>); 0 when it is not registered.</summary>
    internal long GetProviderRegistrationVersion(string? providerKey)
        => string.IsNullOrWhiteSpace(providerKey) ? 0 : _modelProviderRegistry.GetRegistrationVersion(new ModelProviderId(providerKey.Trim()));

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentHub"/> class.
    /// </summary>
    /// <param name="modelProviderRegistry">Model provider registry used to create provider runtimes.</param>
    /// <param name="stateRootPath">The agent runtime storage root path.</param>
    /// <param name="sessionProjectionCache">Optional session projection cache shared with the session journal store.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="modelProviderRegistry"/> is <see langword="null"/>.</exception>
    public AgentHub(
        ModelProviderRegistry modelProviderRegistry,
        string? stateRootPath = null,
        IAgentSessionProjectionCache? sessionProjectionCache = null)
        : this(modelProviderRegistry, stateRootPath, sessionProjectionCache, null)
    {
    }

    /// <summary>Creates a hub whose preparation and original attachment lifetimes exclude automatic retention.</summary>
    /// <param name="modelProviderRegistry">Registry used to construct providers, after retention admission.</param>
    /// <param name="stateRootPath">The owning instance's journal root.</param>
    /// <param name="sessionProjectionCache">Optional shared journal projection cache.</param>
    /// <param name="retentionAdmission">The same admission registry used by the host's retirement owner; null disables integration.</param>
    /// <exception cref="ArgumentNullException">The provider registry is null.</exception>
    /// <exception cref="ArgumentException">Retention is configured without an explicit journal root.</exception>
    public AgentHub(ModelProviderRegistry modelProviderRegistry, string? stateRootPath,
        IAgentSessionProjectionCache? sessionProjectionCache, ISessionRetentionAdmission? retentionAdmission)
    {
        ArgumentNullException.ThrowIfNull(modelProviderRegistry);
        if (retentionAdmission is not null) ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);

        _modelProviderRegistry = modelProviderRegistry;
        _stateRootPath = stateRootPath;
        _sessionProjectionCache = sessionProjectionCache;
        _retentionAdmission = retentionAdmission;
    }

    /// <summary>
    /// Streams orchestration events.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Orchestration events.</returns>
    public IAsyncEnumerable<OrchestrationEvent> StreamEventsAsync(CancellationToken cancellationToken = default)
    {
        return _events.ReadAllAsync(cancellationToken);
    }

    /// <summary>
    /// Starts a session using the provider selected by <see cref="AgentSessionCreateOptions.ProviderKey"/>.
    /// </summary>
    /// <param name="options">Session creation options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The active session handle.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">No provider key was provided, the provider changed the requested identity, or retirement owns a requested identity.</exception>
    public async Task<AgentSessionHandle> StartSessionAsync(
        AgentSessionCreateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        return await PrepareSessionAsync(options, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resumes a session using the provider selected by <see cref="AgentSessionCreateOptions.ProviderKey"/>.
    /// </summary>
    /// <param name="sessionId">The durable session identifier to resume.</param>
    /// <param name="options">Session resume options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The active session handle.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="sessionId"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">No provider key was provided, the provider changed the requested identity, or retirement owns a requested identity.</exception>
    /// <exception cref="KeyNotFoundException">Retention admission is configured and the session no longer has an owned journal.</exception>
    public async Task<AgentSessionHandle> ResumeSessionAsync(
        string sessionId,
        AgentSessionResumeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(options);

        return await PrepareSessionAsync(options, sessionId.Trim(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends input through an active session attachment.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="options">Send options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The provider run id.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task<AgentRunId> RunAsync(
        AgentSessionHandleId sessionHandleId,
        AgentSendOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        return await RunWhenReadyAsync(sessionHandleId, () => ValueTask.FromResult<AgentSendOptions?>(options), cancellationToken).ConfigureAwait(false);
    }

    internal async Task<AgentRunId> RunWhenReadyAsync(
        AgentSessionHandleId sessionHandleId,
        Func<ValueTask<AgentSendOptions?>> takeOptions,
        CancellationToken cancellationToken)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await RunAsync(entry, sessionHandleId, takeOptions, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentRunId> RunAsync(SessionEntry entry, AgentSessionHandleId sessionHandleId,
        Func<ValueTask<AgentSendOptions?>> takeOptions, CancellationToken cancellationToken)
    {
        var original = entry.Lifetime.RecordRun(() => entry.Coordinator.RunAsync(sessionHandleId, takeOptions, _events, cancellationToken));
        try
        {
            original.Launch();
            if (await original.Outcome.ConfigureAwait(false) is not null)
                ExceptionDispatchInfo.Capture(original.Failure!).Throw();
            return ((Task<AgentRunId>)original.Original!).GetAwaiter().GetResult();
        }
        finally
        {
            entry.Lifetime.CompleteReference(original.Failure, original);
        }
    }

    // The provider of the session started a turn by itself (a background command of an agent CLI ended): a run is
    // started for it, in its turn among the runs of the session, so that it is shown and recorded as any other.
    private async Task RunProviderInitiatedAsync(SessionEntry entry, AgentSessionHandleId sessionHandleId, IAgentProviderInitiatedRuns session)
    {
        try
        {
            await RunAsync(entry, sessionHandleId, () => ValueTask.FromResult(session.TakeProviderInitiatedRun()), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nobody waits for this run. A session that is gone has nothing to show, and the failure of a run is
            // reported by the session itself, as for a run that was sent.
        }
    }

    /// <summary>
    /// Steers an active run without starting a new one.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="options">Steering options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The provider run id that accepted the steering input.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task<AgentRunId> SteerAsync(
        AgentSessionHandleId sessionHandleId,
        AgentSteerOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry,
            () => entry.Coordinator.SteerAsync(sessionHandleId, options, _events, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes back a steering input that the active run has not given to the model yet.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="withdrawalId">The identifier given with the input.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the input was taken back.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task<bool> TryWithdrawSteerAsync(
        AgentSessionHandleId sessionHandleId,
        string withdrawalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(withdrawalId);

        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry,
            () => entry.Coordinator.TryWithdrawSteerAsync(withdrawalId, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Subscribes to normalized agent events from the active session attachment.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="handler">Event handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="IDisposable"/> that unsubscribes when disposed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task<IDisposable> SubscribeSessionEventsAsync(
        AgentSessionHandleId sessionHandleId,
        Action<AgentEvent> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.SubscribeAsync(entry, value =>
            {
                if (!entry.TryAddReference()) return;
                Exception? failure = null;
                try { handler(value); }
                catch (Exception ex) { failure = ex; throw; }
                finally { entry.Lifetime.CompleteReference(failure, handler); }
            }, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieves the stored history for the active session attachment (best effort).
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The session event history.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task<IReadOnlyList<AgentEvent>> GetSessionHistoryAsync(
        AgentSessionHandleId sessionHandleId,
        CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.GetHistoryAsync(cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Aborts/cancels the currently running work in the active session attachment (best effort).
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public async Task AbortAsync(AgentSessionHandleId sessionHandleId, CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        try
        {
            await entry.Coordinator.AbortAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            entry.ReleaseReference();
        }
    }

    /// <summary>Asks the provider of an existing attachment to stop one of its background tasks.</summary>
    /// <param name="sessionHandleId">Existing attachment identity; never acquired from a catalog or replaced.</param>
    /// <param name="taskId">The identity of the task for its provider.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Whether the provider took the request; false for a session whose provider has no background tasks.</returns>
    /// <exception cref="ArgumentException">The task identity is blank.</exception>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or provider is disposed.</exception>
    public async Task<bool> StopBackgroundTaskAsync(AgentSessionHandleId sessionHandleId, string taskId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.StopBackgroundTaskAsync(taskId, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns the remote control of an attached session on or off (Claude Code's Remote Control). It does not wait
    /// for a run: it acts on the provider at once.
    /// </summary>
    /// <param name="sessionHandleId">The attached session.</param>
    /// <param name="enabled">Whether the session is to be controlled remotely.</param>
    /// <param name="name">The name the session is shown under remotely, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The remote control of the session after the request; null for a session whose provider has none.</returns>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or provider is disposed.</exception>
    public async Task<AgentRemoteControl?> SetRemoteControlAsync(AgentSessionHandleId sessionHandleId, bool enabled, string? name, CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.SetRemoteControlAsync(enabled, name, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Sets the permission mode the next runs of an attached session request, without attaching it again.</summary>
    /// <param name="sessionHandleId">Existing attachment identity.</param>
    /// <param name="permissionMode">One of the permission modes of the provider, or null for the one it is configured with.</param>
    /// <param name="cancellationToken">Cancels admission.</param>
    /// <returns>Whether the session took the mode; false for a session that does not take one.</returns>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">Admission was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or provider is disposed.</exception>
    public async Task<bool> SetPermissionModeAsync(AgentSessionHandleId sessionHandleId, string? permissionMode, CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => Task.FromResult(entry.Coordinator.SetPermissionMode(permissionMode))).ConfigureAwait(false);
    }

    /// <summary>Renames an attached session in its state-write order, without interrupting its run.</summary>
    /// <param name="sessionHandleId">Existing attachment identity.</param>
    /// <param name="title">The nonblank title chosen by the user.</param>
    /// <param name="cancellationToken">Cancels admission and persistence.</param>
    /// <returns>False when the session does not support live renaming.</returns>
    /// <exception cref="ArgumentException">The title is blank.</exception>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or session is disposed.</exception>
    public async Task<bool> RenameSessionAsync(AgentSessionHandleId sessionHandleId, string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.RenameAsync(title, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells an attached session how to title itself from now on, without attaching it again nor interrupting its run.
    /// </summary>
    /// <param name="sessionHandleId">Existing attachment identity.</param>
    /// <param name="mode">The mode.</param>
    /// <param name="releaseTitle">Whether the title is handed back to CodeAlta: a title somebody chose follows the mode again.</param>
    /// <param name="cancellationToken">Cancels admission and persistence.</param>
    /// <returns>False when the session does not title itself.</returns>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or session is disposed.</exception>
    public async Task<bool> SetTitleModeAsync(AgentSessionHandleId sessionHandleId, AgentSessionTitleMode mode, bool releaseTitle, CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.SetTitleModeAsync(mode, releaseTitle, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the permission mode set last on a session to it now, during a run or between runs, so that what its
    /// provider does next follows it (<see cref="IAgentPermissionModeProvider.ApplyPermissionModeNowAsync"/>).
    /// </summary>
    /// <param name="sessionHandleId">Existing attachment identity.</param>
    /// <param name="cancellationToken">Cancels admission and the wait for the provider.</param>
    /// <returns>Whether the provider took the mode now.</returns>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="OperationCanceledException">Admission was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or provider is disposed.</exception>
    public async Task<bool> ApplyPermissionModeNowAsync(AgentSessionHandleId sessionHandleId, CancellationToken cancellationToken = default)
    {
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.ApplyPermissionModeNowAsync(cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Signals only the expected run on an existing attachment and joins original cancellation work.</summary>
    /// <param name="sessionHandleId">Existing attachment identity; never acquired from a catalog or replaced.</param>
    /// <param name="expectedRunId">Immutable original provider run identity.</param>
    /// <param name="cancellationToken">Cancels admission, not cancellation work already admitted by the provider.</param>
    /// <returns>Exact provider cancellation outcome, not confirmation that the run stopped.</returns>
    /// <exception cref="ArgumentException">The run identity is blank.</exception>
    /// <exception cref="InvalidOperationException">The handle no longer admits references.</exception>
    /// <exception cref="NotSupportedException">The session lacks exact cancellation; no fallback is invoked.</exception>
    /// <exception cref="OperationCanceledException">Admission was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The hub or provider is disposed.</exception>
    /// <exception cref="Exception">Provider cancellation failed, possibly after signalling.</exception>
    public async Task<AgentTargetedAbortOutcome> AbortRunAsync(AgentSessionHandleId sessionHandleId,
        AgentRunId expectedRunId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRunId.Value);
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry, () => entry.Coordinator.AbortRunAsync(expectedRunId, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Triggers a manual compaction in the active session attachment.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The compaction outcome when the session supplies one; otherwise <see langword="null"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    public Task<AgentCompactionOutcome?> CompactAsync(AgentSessionHandleId sessionHandleId, CancellationToken cancellationToken = default)
        => CompactAsync(sessionHandleId, AgentCompactionOptions.Default, cancellationToken);

    /// <summary>
    /// Triggers a manual compaction in the active session attachment, with options.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="options">What the compaction is given besides the conversation, such as instructions for its summary.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The compaction outcome when the session supplies one; otherwise <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the handle does not reference an active session.</exception>
    /// <exception cref="NotSupportedException">The session cannot follow the instructions of <paramref name="options"/>.</exception>
    public async Task<AgentCompactionOutcome?> CompactAsync(AgentSessionHandleId sessionHandleId, AgentCompactionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry,
            () => entry.Coordinator.CompactAsync(options, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Attempts settled idle compaction on this exact attachment without waiting for run admission.</summary>
    /// <param name="sessionHandleId">The existing session attachment; never replaced or acquired from a catalog.</param>
    /// <param name="cancellationToken">Cancels admission or actual compaction.</param>
    /// <returns>Null only for busy refusal without starting compaction; otherwise the actual settled outcome.</returns>
    /// <exception cref="InvalidOperationException">The handle is not active.</exception>
    /// <exception cref="NotSupportedException">The session does not support idle compaction; unconditional compaction is never used.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="ObjectDisposedException">The hub or session is disposed.</exception>
    /// <exception cref="Exception">The actual provider compaction failed.</exception>
    public Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(AgentSessionHandleId sessionHandleId, CancellationToken cancellationToken = default)
        => TryCompactWhenIdleAsync(sessionHandleId, AgentCompactionOptions.Default, cancellationToken);

    /// <summary>Attempts settled idle compaction on this exact attachment without waiting for run admission, with options.</summary>
    /// <param name="sessionHandleId">The existing session attachment; never replaced or acquired from a catalog.</param>
    /// <param name="options">What the compaction is given besides the conversation, such as instructions for its summary.</param>
    /// <param name="cancellationToken">Cancels admission or actual compaction.</param>
    /// <returns>Null only for busy refusal without starting compaction; otherwise the actual settled outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The handle is not active.</exception>
    /// <exception cref="NotSupportedException">The session does not support idle compaction, or the instructions; unconditional compaction is never used.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="ObjectDisposedException">The hub or session is disposed.</exception>
    /// <exception cref="Exception">The actual provider compaction failed.</exception>
    public async Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(AgentSessionHandleId sessionHandleId, AgentCompactionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var entry = await AcquireSessionEntryAsync(sessionHandleId, cancellationToken).ConfigureAwait(false);
        return await ExecuteReferencedAsync(entry,
            () => entry.Coordinator.TryCompactWhenIdleAsync(options, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops and disposes the active session attachment for a handle, if present.
    /// </summary>
    /// <param name="sessionHandleId">The active session handle.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task StopSessionAsync(AgentSessionHandleId sessionHandleId, CancellationToken cancellationToken = default)
    {
        SessionEntry? entry = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _sessions.TryGetValue(sessionHandleId, out entry);
        }
        finally
        {
            _gate.Release();
        }

        if (entry is not null)
        {
            entry.Lifetime.BeginShutdown();
            try { await entry.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (entry.Lifetime.DependenciesReleased)
                {
                    await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try { _sessions.Remove(sessionHandleId); }
                    finally { _gate.Release(); }
                }
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource launch;
        Task original;
        lock (_disposalGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            original = _disposeTask = DisposeCoreAsync(launch.Task);
        }
        launch.TrySetResult();
        return new(original);
    }

    private async Task DisposeCoreAsync(Task launch)
    {
        await launch.ConfigureAwait(false);
        Task preparations;
        lock (_disposalGate) preparations = _preparationsIdle?.Task ?? Task.CompletedTask;
        await preparations.ConfigureAwait(false);
        lock (_disposalGate)
            if (_retainedPreparations.Count != 0)
                throw new AgentDependencyRetentionException("hub", "session preparation", _retainedPreparations.ToArray(), this);
        _events.Complete();

        SessionEntry[] sessions;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            sessions = _sessions.Values.ToArray();
            Volatile.Write(ref _disposalEntries, sessions);
        }
        finally
        {
            _gate.Release();
        }

        // Start every independent abort before any session disposal joins an active reference.
        foreach (var session in sessions) session.Lifetime.BeginShutdown();
        var disposals = sessions.Select(session => new SessionPermissionService.DeliveryStage(() => session.DisposeAsync().AsTask())).ToArray();
        foreach (var disposal in disposals) disposal.Launch();
        var failures = new List<Exception>();
        foreach (var disposal in disposals)
            if (await disposal.Outcome.ConfigureAwait(false) is not null) failures.Add(disposal.Failure!);
        if (failures.Any(OwnedProviderEventForwarding.HasRetention))
            throw new AgentDependencyRetentionException("hub", "session disposal", failures, new { Owner = this, Entries = _disposalEntries, Disposals = disposals });
        _sessions.Clear();
        _gate.Dispose();
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    private async Task<AgentSessionHandle> AttachSessionAsync(
        ModelProviderId providerId,
        SessionEntry entry,
        IAgentSession session,
        string? parentSessionId,
        CancellationToken cancellationToken)
    {
        var handleId = AgentSessionHandleId.NewVersion7();
        var normalizedParentSessionId = string.IsNullOrWhiteSpace(parentSessionId) ? null : parentSessionId.Trim();
        var handle = new AgentSessionHandle
        {
            HandleId = handleId,
            SessionId = session.SessionId,
            ProviderId = new ModelProviderId(providerId.Value),
            ParentSessionId = normalizedParentSessionId,
        };
        if (session is IAgentProviderInitiatedRuns providerRuns)
        {
            entry.Coordinator.ObserveProviderRuns(providerRuns.OnProviderInitiatedRun(() =>
            {
                // Capture the reference before handing the callback to the scheduler. Stopping the entry
                // closes admission, but cannot release its protection while this original callback runs.
                if (entry.TryAddReference())
                    _ = Task.Run(() => RunProviderInitiatedAsync(entry, handleId, providerRuns));
            }));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sessions[handleId] = entry;
        }
        finally
        {
            _gate.Release();
        }

        _events.TryPublish(new AgentSessionAttachedEvent(DateTimeOffset.UtcNow, handleId, session.SessionId, new ModelProviderId(providerId.Value), normalizedParentSessionId));
        return handle;
    }

    /// <summary>
    /// Moves what the provider of a session keeps of it from the place of one folder to the place of another, when
    /// the provider keeps such a copy. Nothing of the provider is started.
    /// </summary>
    /// <returns><see langword="null"/> when there was nothing to do or the move succeeded; otherwise what went wrong.</returns>
    internal async Task<string?> RelocateProviderSessionAsync(AgentSessionState state, string fromDirectory, string toDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.CreateRuntimeAsync(new ModelProviderId(state.ProviderKey), cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return null; }
        await using (runtime.ConfigureAwait(false))
        {
            return runtime is IAgentSessionRelocationProvider relocation
                ? await relocation.RelocateSessionAsync(state, fromDirectory, toDirectory, cancellationToken).ConfigureAwait(false)
                : null;
        }
    }

    /// <summary>
    /// Copies what the provider of a session keeps of it into a folder of a session bundle, when the provider keeps such
    /// a copy. Nothing of the provider is started.
    /// </summary>
    /// <returns>Whether something was copied, and what went wrong in words.</returns>
    internal async Task<(bool Copied, string? Warning)> ExportProviderSessionAsync(AgentSessionState state, string workingDirectory, string destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.CreateRuntimeAsync(new ModelProviderId(state.ProviderKey), cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return (false, null); }
        await using (runtime.ConfigureAwait(false))
        {
            return runtime is IAgentSessionTransferProvider transfer
                ? await transfer.ExportSessionAsync(state, workingDirectory, destination, cancellationToken).ConfigureAwait(false)
                : (false, null);
        }
    }

    /// <summary>
    /// Places what a session bundle carries of a session's provider where that provider looks for it on this machine.
    /// Nothing of the provider is started.
    /// </summary>
    /// <returns><see langword="null"/> when there was nothing to do or it was placed; otherwise what went wrong.</returns>
    internal async Task<string?> ImportProviderSessionAsync(AgentSessionState state, string source, string workingDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.CreateRuntimeAsync(new ModelProviderId(state.ProviderKey), cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return $"The provider {state.ProviderKey} is not configured on this machine: its own copy of the conversation was not placed."; }
        await using (runtime.ConfigureAwait(false))
        {
            return runtime is IAgentSessionTransferProvider transfer
                ? await transfer.ImportSessionAsync(state, source, workingDirectory, cancellationToken).ConfigureAwait(false)
                : null;
        }
    }

    /// <summary>
    /// Reads the protocol family of the runtime of a provider. Nothing of the provider is started.
    /// </summary>
    /// <returns>The family; <see langword="null"/> when the provider is not registered or owns its sessions itself.</returns>
    internal async Task<string?> GetProviderProtocolFamilyAsync(string providerKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerKey)) return null;
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.CreateRuntimeAsync(new ModelProviderId(providerKey), cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return null; }
        await using (runtime.ConfigureAwait(false))
        {
            return runtime is IAgentModelProviderRuntime agent ? agent.RuntimeDescriptor.ProtocolFamily : null;
        }
    }

    /// <summary>
    /// Gets the cloud sessions of a provider that can run sessions in the cloud, with the descriptor of its runtime.
    /// Nothing of the provider is started: the runtime the registry keeps is asked.
    /// </summary>
    /// <returns>Null when the provider cannot run cloud sessions or is not registered.</returns>
    internal async Task<(IAgentProviderCloudSessions Cloud, ModelProviderRuntimeDescriptor Runtime)?> GetCloudSessionsAsync(ModelProviderId providerId,
        CancellationToken cancellationToken)
    {
        if (!_modelProviderRegistry.TryGetProvider(providerId, out var descriptor) || !descriptor.SupportsCloudSessions) return null;
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.GetOrCreateRuntimeAsync(providerId, cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return null; }
        return runtime is IAgentModelProviderRuntime agent && agent.CreateProviderRegistration() is { TurnExecutor: IAgentProviderCloudSessions cloud } registration
            ? (cloud, registration.Provider)
            : null;
    }

    /// <summary>
    /// Reads the turns made outside CodeAlta on the conversation the provider of a session keeps of it, when the provider
    /// keeps such a copy that other programs continue. Nothing of the provider is started: the runtime the registry
    /// keeps is asked, and only reads.
    /// </summary>
    /// <returns><see cref="AgentExternalTurns.None"/> when the provider keeps no such copy or is not registered.</returns>
    /// <remarks>A provider whose descriptor does not say it shares its conversations is not asked: no runtime of it is created.</remarks>
    internal async Task<AgentExternalTurns> ReadExternalTurnsAsync(AgentSessionState state, string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var providerId = new ModelProviderId(state.ProviderKey);
        if (!_modelProviderRegistry.TryGetProvider(providerId, out var descriptor) || !descriptor.SharesConversations) return AgentExternalTurns.None;
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.GetOrCreateRuntimeAsync(providerId, cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return AgentExternalTurns.None; }
        return runtime is IAgentModelProviderRuntime agent && agent.CreateProviderRegistration().TurnExecutor is IAgentProviderExternalTurns external
            ? await external.ReadExternalTurnsAsync(state, workingDirectory, cancellationToken).ConfigureAwait(false)
            : AgentExternalTurns.None;
    }

    /// <summary>
    /// Describes the conversation the provider of a session keeps of it where other programs continue it (Claude Code:
    /// the conversation of the CLI, which VS Code and a terminal resume). Nothing of the provider is started.
    /// </summary>
    /// <returns>
    /// Whether the provider keeps such conversations at all, and the conversation of the session, or null when its state
    /// names none (no turn yet, a fork or a rewind its next turn takes up).
    /// </returns>
    /// <remarks>A provider whose descriptor does not say it shares its conversations is not asked: no runtime of it is created.</remarks>
    internal async Task<(bool Shares, AgentSharedConversation? Conversation)> DescribeSharedConversationAsync(AgentSessionState state,
        string workingDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var providerId = new ModelProviderId(state.ProviderKey);
        if (!_modelProviderRegistry.TryGetProvider(providerId, out var descriptor) || !descriptor.SharesConversations) return (false, null);
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.GetOrCreateRuntimeAsync(providerId, cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return (false, null); }
        return runtime is IAgentModelProviderRuntime agent && agent.CreateProviderRegistration().TurnExecutor is IAgentProviderSharedConversation shared
            ? (true, await shared.DescribeSharedConversationAsync(state, workingDirectory, cancellationToken).ConfigureAwait(false))
            : (false, null);
    }

    /// <summary>
    /// Lists the conversations a provider keeps that other programs started, in every folder (Claude Code: in VS Code or a
    /// terminal), and that no session of CodeAlta continues, with the folders they started and ended in. Nothing of the
    /// provider is started: the runtime the registry keeps is asked, and only reads.
    /// </summary>
    /// <returns>An empty list when the provider keeps no such conversations or is not registered.</returns>
    /// <remarks>A provider whose descriptor does not say it shares its conversations is not asked: no runtime of it is created.</remarks>
    internal async Task<IReadOnlyList<AgentExternalConversation>> ListExternalConversationsAsync(ModelProviderId providerId, Func<string, bool> isKnown,
        CancellationToken cancellationToken)
        => await GetExternalConversationsAsync(providerId, cancellationToken).ConfigureAwait(false) is { } external
            ? await external.Reader.ListExternalConversationsAsync(isKnown, cancellationToken).ConfigureAwait(false)
            : [];

    /// <summary>Tells which conversations of a listing another live program holds now. Nothing of the provider is started.</summary>
    /// <returns>The conversations with what holds them; as given when the provider shares no conversations.</returns>
    internal async Task<IReadOnlyList<AgentExternalConversation>> FindExternalConversationHoldersAsync(ModelProviderId providerId,
        IReadOnlyList<AgentExternalConversation> conversations, CancellationToken cancellationToken)
        => conversations.Count > 0 && await GetExternalConversationsAsync(providerId, cancellationToken).ConfigureAwait(false) is { } external
            ? await external.Reader.FindExternalConversationHoldersAsync(conversations, cancellationToken).ConfigureAwait(false)
            : conversations;

    /// <summary>
    /// Describes a conversation another program started, to open it in that program or a terminal run in a folder. Nothing
    /// of the provider is started.
    /// </summary>
    /// <returns>The conversation, or null when the provider keeps none of that identifier the listing gives.</returns>
    internal async Task<AgentSharedConversation?> DescribeExternalConversationAsync(ModelProviderId providerId, string conversationId,
        string workingDirectory, CancellationToken cancellationToken)
        => await GetExternalConversationsAsync(providerId, cancellationToken).ConfigureAwait(false) is { } external
            ? await external.Reader.DescribeExternalConversationAsync(conversationId, workingDirectory, cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>Reads a whole conversation another program started, to import it as a session. Nothing of the provider is started.</summary>
    /// <returns>
    /// The conversation and the provider its session is written for (the protocol family and the key its records name),
    /// or null when the provider keeps none of that identifier the listing gives.
    /// </returns>
    internal async Task<(AgentExternalConversationImport Conversation, ModelProviderRuntimeDescriptor Provider)?> ReadExternalConversationAsync(
        ModelProviderId providerId, string conversationId, CancellationToken cancellationToken)
        => await GetExternalConversationsAsync(providerId, cancellationToken).ConfigureAwait(false) is { } external
           && await external.Reader.ReadExternalConversationAsync(conversationId, cancellationToken).ConfigureAwait(false) is { } read
            ? (read, external.Provider)
            : null;

    /// <summary>Reads a whole conversation another program started, to show it without importing it. Nothing of the provider is started.</summary>
    /// <returns>
    /// The conversation and the provider its records are written for, or why there is none to show; null when the
    /// provider shares no conversations.
    /// </returns>
    internal async Task<(AgentExternalConversationPreview Preview, ModelProviderRuntimeDescriptor Provider)?> PreviewExternalConversationAsync(
        ModelProviderId providerId, string conversationId, long maxBytes, CancellationToken cancellationToken)
        => await GetExternalConversationsAsync(providerId, cancellationToken).ConfigureAwait(false) is { } external
            ? (await external.Reader.PreviewExternalConversationAsync(conversationId, maxBytes, cancellationToken).ConfigureAwait(false),
                external.Provider)
            : null;

    private async Task<(IAgentProviderExternalConversations Reader, ModelProviderRuntimeDescriptor Provider)?> GetExternalConversationsAsync(
        ModelProviderId providerId, CancellationToken cancellationToken)
    {
        if (!_modelProviderRegistry.TryGetProvider(providerId, out var descriptor) || !descriptor.SharesConversations) return null;
        IModelProviderRuntime runtime;
        try { runtime = await _modelProviderRegistry.GetOrCreateRuntimeAsync(providerId, cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { return null; }
        if (runtime is not IAgentModelProviderRuntime agent) return null;
        var registration = agent.CreateProviderRegistration();
        return registration.TurnExecutor is IAgentProviderExternalConversations reader ? (reader, registration.Provider) : null;
    }

    // The sessions of the provider take its request gate, which the registry keeps across its registrations.
    private static AgentRuntimeProviderRegistration WithRequestGate(AgentRuntimeProviderRegistration registration, ProviderRequestGate? gate)
        => gate is null || registration.RequestGate is not null
            ? registration
            : new AgentRuntimeProviderRegistration
            {
                Provider = registration.Provider,
                TurnExecutor = registration.TurnExecutor,
                ModelCatalog = registration.ModelCatalog,
                RequestGate = gate,
            };

    private async Task<ProviderSessionRuntimeLease> CreateStartedProviderRuntimeAsync(
        ModelProviderId providerId,
        CancellationToken cancellationToken)
    {
        var providerRuntime = await InvokeOriginalAsync(() => _modelProviderRegistry.CreateRuntimeAsync(providerId, cancellationToken).AsTask()).ConfigureAwait(false);
        if (providerRuntime is IModelProviderSessionRuntime sessionRuntime)
        {
            var sessionLease = new ProviderSessionRuntimeLease(sessionRuntime);
            try
            {
                await InvokeOriginalAsync(() => sessionLease.StartAsync(cancellationToken)).ConfigureAwait(false);
                return sessionLease;
            }
            catch (Exception failure)
            {
                if (OwnedProviderEventForwarding.HasRetention(failure))
                    throw new AgentDependencyRetentionException("hub", "provider start", [failure], sessionLease);
                try { await InvokeOriginalAsync(() => sessionLease.DisposeAsync().AsTask()).ConfigureAwait(false); }
                catch (Exception cleanupFailure)
                {
                    throw new AgentDependencyRetentionException("hub", "provider start cleanup", [failure, cleanupFailure], sessionLease);
                }
                throw;
            }
        }

        if (providerRuntime is not IAgentModelProviderRuntime agentProviderRuntime)
        {
            try { await InvokeOriginalAsync(() => providerRuntime.DisposeAsync().AsTask()).ConfigureAwait(false); }
            catch (Exception cleanupFailure)
            {
                throw new AgentDependencyRetentionException("hub", "unsupported provider cleanup", [cleanupFailure], providerRuntime);
            }
            throw new InvalidOperationException($"Model provider '{providerId.Value}' does not expose an agent session runtime.");
        }

        AgentRuntime? runtime = null;
        try
        {
            runtime = new AgentRuntime(
                providerId,
                providerRuntime.Descriptor.DisplayName,
                new AgentRuntimeOptions
                {
                    StateRootPath = _stateRootPath,
                    SessionProjectionCache = _sessionProjectionCache,
                    JournalFile = JournalFile,
                    SecretMasker = SecretMasker,
                    Providers = [WithRequestGate(agentProviderRuntime.CreateProviderRegistration(), _modelProviderRegistry.GetRequestGate(providerId))],
                });
            await InvokeOriginalAsync(() => providerRuntime.StartAsync(cancellationToken)).ConfigureAwait(false);
            await InvokeOriginalAsync(() => runtime.StartAsync(cancellationToken)).ConfigureAwait(false);
            return new ProviderSessionRuntimeLease(runtime);
        }
        catch (Exception failure)
        {
            if (OwnedProviderEventForwarding.HasRetention(failure))
                throw new AgentDependencyRetentionException("hub", "provider preparation", [failure], new { runtime, providerRuntime });
            try
            {
                if (runtime is not null) await InvokeOriginalAsync(() => runtime.DisposeAsync().AsTask()).ConfigureAwait(false);
                await InvokeOriginalAsync(() => providerRuntime.DisposeAsync().AsTask()).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AgentDependencyRetentionException("hub", "provider start cleanup", [failure, cleanupFailure], new { runtime, providerRuntime });
            }
            throw;
        }
    }

    private async Task<SessionEntry> AcquireSessionEntryAsync(
        AgentSessionHandleId sessionHandleId,
        CancellationToken cancellationToken)
    {
        SessionEntry entry;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sessions.TryGetValue(sessionHandleId, out entry!))
            {
                throw new InvalidOperationException($"Agent session handle '{sessionHandleId}' does not have an active session.");
            }

            if (!entry.TryAddReference())
            {
                throw new InvalidOperationException($"Agent session handle '{sessionHandleId}' does not have an active session.");
            }
        }
        finally
        {
            _gate.Release();
        }

        return entry;
    }

    private static ModelProviderId ResolveProviderId(AgentSessionCreateOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ProviderKey))
        {
            throw new InvalidOperationException("Agent session provider key is required to start or resume a session.");
        }

        return new ModelProviderId(options.ProviderKey.Trim());
    }

    private static void EnsureRuntimePreservedRequestedSessionId(string? requestedSessionId, string actualSessionId)
    {
        if (string.IsNullOrWhiteSpace(requestedSessionId))
        {
            return;
        }

        var requested = requestedSessionId.Trim();
        if (string.Equals(requested, actualSessionId, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Agent runtime returned session id '{actualSessionId}' for requested CodeAlta session id '{requested}'. " +
            "Providers must preserve CodeAlta-owned session identifiers.");
    }

    private static async ValueTask DisposeProviderRuntimeAsync(ProviderSessionRuntimeLease runtime)
    {
        runtime.StopOriginal = new SessionPermissionService.DeliveryStage(() => runtime.StopAsync());
        runtime.StopOriginal.Launch();
        var stopFailure = await runtime.StopOriginal.Outcome.ConfigureAwait(false);
        if (stopFailure is not null && OwnedProviderEventForwarding.HasRetention(runtime.StopOriginal.Failure!))
            throw new AgentDependencyRetentionException("provider runtime", "stop", [runtime.StopOriginal.Failure!], runtime);
        runtime.DisposalOriginal = new SessionPermissionService.DeliveryStage(() => runtime.DisposeAsync().AsTask());
        runtime.DisposalOriginal.Launch();
        if (await runtime.DisposalOriginal.Outcome.ConfigureAwait(false) is not null)
            throw new AgentDependencyRetentionException("provider runtime", "disposal",
                stopFailure is null ? [runtime.DisposalOriginal.Failure!] : [runtime.StopOriginal.Failure!, runtime.DisposalOriginal.Failure!], runtime);
        if (stopFailure is not null) ExceptionDispatchInfo.Capture(runtime.StopOriginal.Failure!).Throw();
    }

    private sealed class ProviderSessionRuntimeLease : IAsyncDisposable
    {
        private readonly AgentRuntime? _runtime;
        private readonly IModelProviderSessionRuntime? _sessionRuntime;
        internal SessionPermissionService.DeliveryStage? StopOriginal { get; set; }
        internal SessionPermissionService.DeliveryStage? DisposalOriginal { get; set; }

        public ProviderSessionRuntimeLease(AgentRuntime runtime)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        }

        public ProviderSessionRuntimeLease(IModelProviderSessionRuntime sessionRuntime)
        {
            _sessionRuntime = sessionRuntime ?? throw new ArgumentNullException(nameof(sessionRuntime));
        }

        public Task StartAsync(CancellationToken cancellationToken)
            => _runtime?.StartAsync(cancellationToken) ?? _sessionRuntime!.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken = default)
            => _runtime?.StopAsync(cancellationToken) ?? _sessionRuntime!.StopAsync(cancellationToken);

        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken)
            => _runtime?.CreateSessionAsync(options, cancellationToken) ?? _sessionRuntime!.CreateSessionAsync(options, cancellationToken);

        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken)
            => _runtime?.ResumeSessionAsync(sessionId, options, cancellationToken) ?? _sessionRuntime!.ResumeSessionAsync(sessionId, options, cancellationToken);

        public ValueTask DisposeAsync()
            => _runtime?.DisposeAsync() ?? _sessionRuntime!.DisposeAsync();
    }

    private sealed class AgentSessionCoordinator : IAsyncDisposable
    {
        private readonly IAgentSession _session;
        private readonly SemaphoreSlim _runGate = new(initialCount: 1, maxCount: 1);
        private readonly SemaphoreSlim _controlGate = new(initialCount: 1, maxCount: 1);
        private readonly CoordinatorFailureOwner _failureOwner;
        private readonly List<EntrySubscription> _subscriptions = [];
        private readonly object _subscriptionsGate = new();
        private IDisposable? _providerRuns;

        private readonly string _sessionId;
        private readonly string _providerKey;

        public AgentSessionCoordinator(IAgentSession session)
        {
            ArgumentNullException.ThrowIfNull(session);

            _session = session;
            _sessionId = session.SessionId;
            _providerKey = session.ProviderId.Value;
            _failureOwner = new CoordinatorFailureOwner(this);
        }

        public string SessionId => _sessionId;

        public string ProviderKey => _providerKey;

        /// <summary>Keeps the registration of the runs the provider of the session asks for, until the session is released.</summary>
        public void ObserveProviderRuns(IDisposable registration) => _providerRuns = registration;

        // The options are taken once the run has its turn: a run the provider asked for has nothing left to show
        // when a run that was waiting before it read the turn of the provider, and then does not start.
        public async Task<AgentRunId> RunAsync(
            AgentSessionHandleId sessionHandleId,
            Func<ValueTask<AgentSendOptions?>> takeOptions,
            BoundedRuntimeEventStream<OrchestrationEvent> events,
            CancellationToken cancellationToken)
        {
            await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var invocation = new OwnedSessionCommandService.OriginalInvocation();
            try
            {
                if (await takeOptions().ConfigureAwait(false) is not { } options) return default;
                var runId = await _failureOwner.RunAsync(invocation, () => _session.SendAsync(options, cancellationToken)).ConfigureAwait(false);
                events.TryPublish(new RunStartedEvent(DateTimeOffset.UtcNow, sessionHandleId, runId));
                events.TryPublish(new RunCompletedEvent(DateTimeOffset.UtcNow, sessionHandleId, runId));
                return runId;
            }
            catch (Exception ex)
            {
                events.TryPublish(new RunFailedEvent(DateTimeOffset.UtcNow, sessionHandleId, (invocation.AwaitedFailure ?? ex).Message));
                throw;
            }
            finally
            {
                _runGate.Release();
            }
        }

        public async Task<AgentRunId> SteerAsync(
            AgentSessionHandleId sessionHandleId,
            AgentSteerOptions options,
            BoundedRuntimeEventStream<OrchestrationEvent> events,
            CancellationToken cancellationToken)
        {
            await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var runId = await InvokeOriginalAsync(() => _session.SteerAsync(options, cancellationToken)).ConfigureAwait(false);
                events.TryPublish(new RunStartedEvent(DateTimeOffset.UtcNow, sessionHandleId, runId));
                events.TryPublish(new RunCompletedEvent(DateTimeOffset.UtcNow, sessionHandleId, runId));
                return runId;
            }
            catch (Exception ex)
            {
                events.TryPublish(new RunFailedEvent(DateTimeOffset.UtcNow, sessionHandleId, ex.Message));
                throw;
            }
            finally
            {
                _controlGate.Release();
            }
        }

        public async Task<bool> TryWithdrawSteerAsync(string withdrawalId, CancellationToken cancellationToken)
        {
            await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await InvokeOriginalAsync(() => _session.TryWithdrawSteerAsync(withdrawalId, cancellationToken)).ConfigureAwait(false);
            }
            finally
            {
                _controlGate.Release();
            }
        }

        public async Task<IDisposable> SubscribeAsync(SessionEntry entry, Action<AgentEvent> handler, CancellationToken cancellationToken)
        {
            await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var subscription = new EntrySubscription(entry, _session.Subscribe(handler), RemoveSubscription);
                lock (_subscriptionsGate) _subscriptions.Add(subscription);
                return subscription;
            }
            finally
            {
                _controlGate.Release();
            }
        }

        public async Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken)
        {
            await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await InvokeOriginalAsync(() => _session.GetHistoryAsync(cancellationToken)).ConfigureAwait(false);
            }
            finally
            {
                _controlGate.Release();
            }
        }

        public async Task AbortAsync(CancellationToken cancellationToken)
        {
            var invocation = new OwnedSessionCommandService.OriginalInvocation();
            // This capability explicitly promises concurrent cancellation/control-read safety.
            // In particular retirement must not hold the control gate while joining a traversal
            // whose callback needs that gate. Legacy providers retain their serialization contract.
            if (_session is IAgentTargetedAbortProvider)
            {
                await _failureOwner.AbortAsync(invocation, () => _session.AbortAsync(cancellationToken)).ConfigureAwait(false);
                return;
            }
            await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _failureOwner.AbortAsync(invocation, () => _session.AbortAsync(cancellationToken)).ConfigureAwait(false);
            }
            finally
            {
                _controlGate.Release();
            }
        }

        public Task<bool> StopBackgroundTaskAsync(string taskId, CancellationToken cancellationToken)
            => _session is IAgentBackgroundTaskProvider provider ? provider.StopBackgroundTaskAsync(taskId, cancellationToken) : Task.FromResult(false);

        public async Task<AgentRemoteControl?> SetRemoteControlAsync(bool enabled, string? name, CancellationToken cancellationToken)
            => _session is IAgentRemoteControlProvider { SupportsRemoteControl: true } provider
                ? await InvokeOriginalAsync(() => provider.SetRemoteControlAsync(enabled, name, cancellationToken)).ConfigureAwait(false)
                : null;

        public bool SetPermissionMode(string? permissionMode)
        {
            if (_session is not IAgentPermissionModeProvider provider) return false;
            provider.SetPermissionMode(permissionMode);
            return true;
        }

        public async Task<bool> RenameAsync(string title, CancellationToken cancellationToken)
        {
            if (_session is not IAgentSessionTitleProvider provider) return false;
            await provider.RenameAsync(title, cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> SetTitleModeAsync(AgentSessionTitleMode mode, bool releaseTitle, CancellationToken cancellationToken)
        {
            if (_session is not IAgentSessionTitleProvider provider) return false;
            provider.SetTitleMode(mode);
            if (releaseTitle) await provider.ReleaseTitleAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> ApplyPermissionModeNowAsync(CancellationToken cancellationToken)
            => _session is IAgentPermissionModeProvider provider
                && await InvokeOriginalAsync(() => provider.ApplyPermissionModeNowAsync(cancellationToken)).ConfigureAwait(false);

        public Task<AgentTargetedAbortOutcome> AbortRunAsync(AgentRunId expectedRunId, CancellationToken cancellationToken)
            => _session is IAgentTargetedAbortProvider provider
                ? provider.AbortRunAsync(expectedRunId, cancellationToken)
                : throw new NotSupportedException("The session does not support exact-run cancellation.");

        public async Task<AgentCompactionOutcome?> CompactAsync(AgentCompactionOptions options, CancellationToken cancellationToken)
        {
            await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var hasInstructions = !string.IsNullOrWhiteSpace(options.Instructions);
                if (_session is IAgentCompactionOutcomeProvider compactionOutcomeProvider)
                {
                    // A compaction given nothing more goes through the original member, which every implementation has.
                    return await InvokeOriginalAsync(() => hasInstructions
                        ? compactionOutcomeProvider.CompactWithOutcomeAsync(options, cancellationToken)
                        : compactionOutcomeProvider.CompactWithOutcomeAsync(cancellationToken)).ConfigureAwait(false);
                }

                if (hasInstructions)
                    throw new NotSupportedException("The session cannot follow instructions for a compaction.");

                await InvokeOriginalAsync(() => _session.CompactAsync(cancellationToken)).ConfigureAwait(false);
                return null;
            }
            finally
            {
                _runGate.Release();
            }
        }

        public async Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(AgentCompactionOptions options, CancellationToken cancellationToken)
        {
            if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return null;
            try
            {
                if (_session is not IAgentIdleCompactionProvider provider)
                    throw new NotSupportedException("The session does not support idle compaction.");
                // A compaction given nothing more goes through the original member, which every implementation has.
                return await InvokeOriginalAsync(() => string.IsNullOrWhiteSpace(options.Instructions)
                    ? provider.TryCompactWhenIdleAsync(cancellationToken)
                    : provider.TryCompactWhenIdleAsync(options, cancellationToken)).ConfigureAwait(false);
            }
            finally { _runGate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                Interlocked.Exchange(ref _providerRuns, null)?.Dispose();
                EntrySubscription[] subscriptions;
                lock (_subscriptionsGate) subscriptions = _subscriptions.ToArray();
                foreach (var subscription in subscriptions) subscription.DisposeOriginal();
            }
            catch (Exception failure)
            {
                throw new AgentDependencyRetentionException("hub coordinator", "subscription cleanup", [failure], this);
            }
            await _failureOwner.DisposeAsync(_session.DisposeAsync, () =>
            {
                _runGate.Dispose();
                _controlGate.Dispose();
            }).ConfigureAwait(false);
        }

        private void RemoveSubscription(EntrySubscription subscription)
        {
            lock (_subscriptionsGate) _subscriptions.Remove(subscription);
        }
    }

    private sealed class EntrySubscription(SessionEntry entry, IDisposable registration, Action<EntrySubscription> onDisposed) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            // Once shutdown closes reference admission, the coordinator owns the registration's
            // disposal. An already admitted unsubscribe remains part of the original entry lifetime.
            if (!entry.TryAddReference()) return;
            Exception? failure = null;
            try { DisposeOriginal(); }
            catch (Exception ex)
            {
                failure = new AgentDependencyRetentionException("hub", "subscription disposal", [ex], this);
                throw failure;
            }
            finally { entry.Lifetime.CompleteReference(failure, this); }
        }

        internal void DisposeOriginal()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            registration.Dispose();
            onDisposed(this);
        }
    }

    // Coordinator-specific evidence ownership, shared with inert fixtures. It does not schedule
    // provider work: the existing run/control gates and entry reference owner retain that authority.
    internal sealed class CoordinatorFailureOwner(object dependencies)
    {
        private readonly object _gate = new();
        private readonly List<(Exception Failure, OwnedSessionCommandService.OriginalInvocation Invocation)> _retained = [];
        private Task? _disposal;
        internal bool Retained { get { lock (_gate) return _retained.Count != 0; } }
        internal OwnedSessionCommandService.OriginalInvocation SessionDisposal { get; } = new();

        internal async Task<T> RunAsync<T>(OwnedSessionCommandService.OriginalInvocation invocation, Func<Task<T>> send)
        {
            ThrowIfRetained();
            try { return await invocation.RunAsync(send).ConfigureAwait(false); }
            catch (Exception failure) { ExceptionDispatchInfo.Throw(Capture(invocation, failure, false)); throw; }
        }

        internal async Task AbortAsync(OwnedSessionCommandService.OriginalInvocation invocation, Func<Task> abort)
        {
            // Abort remains independently eligible, including after a retained send result.
            invocation.Launch(abort);
            if (await invocation.Outcome.ConfigureAwait(false) is { } failure)
                ExceptionDispatchInfo.Throw(Capture(invocation, failure, true));
        }

        internal Task DisposeAsync(Func<ValueTask> disposeSession, Action releaseGates)
        {
            ArgumentNullException.ThrowIfNull(disposeSession);
            ArgumentNullException.ThrowIfNull(releaseGates);
            TaskCompletionSource launch;
            Task disposal;
            lock (_gate)
            {
                if (_disposal is not null) return _disposal;
                launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                disposal = _disposal = DisposeCoreAsync(launch.Task, disposeSession, releaseGates);
            }
            launch.TrySetResult();
            return disposal;
        }

        private async Task DisposeCoreAsync(Task launch, Func<ValueTask> disposeSession, Action releaseGates)
        {
            await launch.ConfigureAwait(false);
            ThrowIfRetained();
            SessionDisposal.Launch(() => disposeSession().AsTask());
            var failure = await SessionDisposal.Outcome.ConfigureAwait(false);
            if (failure is not null) failure = Capture(SessionDisposal, failure, true);
            ThrowIfRetained();
            try { releaseGates(); }
            catch (Exception releaseFailure)
            {
                throw new AgentDependencyRetentionException("hub coordinator", "gate release",
                    failure is null ? [releaseFailure] : [failure, releaseFailure], this);
            }
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        }

        private Exception Capture(OwnedSessionCommandService.OriginalInvocation invocation, Exception failure, bool requiresOriginal)
        {
            var evidence = invocation.OriginalFaults is { InnerExceptions.Count: > 1 } faults ? faults : failure;
            if (requiresOriginal && invocation.Original is null)
                evidence = new AgentDependencyRetentionException("hub coordinator", "missing cleanup original", [evidence], invocation);
            if (OwnedProviderEventForwarding.HasRetention(evidence))
            {
                lock (_gate) _retained.Add((evidence, invocation));
            }
            return evidence;
        }

        private void ThrowIfRetained()
        {
            Exception[] failures;
            lock (_gate) failures = _retained.Select(static item => item.Failure).ToArray();
            if (failures.Length != 0)
                throw new AgentDependencyRetentionException("hub coordinator", "retained prerequisite", failures,
                    new { Owner = dependencies, Lifetime = this });
        }
    }

    private sealed class SessionEntry : IAsyncDisposable
    {
        public SessionEntry(AgentSessionCoordinator coordinator, ProviderSessionRuntimeLease providerRuntime, IDisposable protection)
        {
            Coordinator = coordinator;
            Lifetime = new SessionEntryLifetime(this, () => coordinator.AbortAsync(CancellationToken.None),
                coordinator.DisposeAsync, () => DisposeProviderRuntimeAsync(providerRuntime), protection);
        }
        public AgentSessionCoordinator Coordinator { get; }
        internal SessionEntryLifetime Lifetime { get; }
        public bool TryAddReference() => Lifetime.TryAddReference();
        public void ReleaseReference() => Lifetime.CompleteReference(null, null);
        public ValueTask DisposeAsync() => Lifetime.DisposeAsync();
    }

    internal sealed class SessionEntryLifetime(object dependencies, Func<Task> abort,
        Func<ValueTask> disposeSession, Func<ValueTask> disposeProvider, IDisposable? retentionProtection = null)
    {
        private readonly object _gate = new();
        private readonly List<(Exception Failure, object? Original)> _retained = [];
        private readonly List<SessionPermissionService.DeliveryStage> _runs = [];
        private TaskCompletionSource? _idle;
        private bool _stopping;
        private Task? _disposal;
        internal int ActiveReferences { get; private set; }
        internal int ReleasedReferences { get; private set; }
        internal int RetainedReferences { get { lock (_gate) return _retained.Count; } }
        internal bool DependenciesReleased { get; private set; }
        internal SessionPermissionService.DeliveryStage? Abort { get; private set; }
        internal SessionPermissionService.DeliveryStage? SessionDisposal { get; private set; }
        internal SessionPermissionService.DeliveryStage? ProviderDisposal { get; private set; }

        internal bool TryAddReference()
        {
            lock (_gate)
            {
                if (_stopping || _retained.Count != 0) return false;
                ActiveReferences++;
                return true;
            }
        }
        internal SessionPermissionService.DeliveryStage RecordRun(Func<Task> invoke)
        {
            var run = new SessionPermissionService.DeliveryStage(invoke);
            lock (_gate) _runs.Add(run);
            return run;
        }
        internal void CompleteReference(Exception? failure, object? original)
        {
            lock (_gate)
            {
                if (ActiveReferences == 0) throw new InvalidOperationException("Session reference count is already zero.");
                if (failure is not null && OwnedProviderEventForwarding.HasRetention(failure)) _retained.Add((failure, original));
                else
                {
                    ReleasedReferences++;
                    if (original is SessionPermissionService.DeliveryStage run) _runs.Remove(run);
                }
                if (--ActiveReferences == 0) _idle?.TrySetResult();
            }
        }
        internal void BeginShutdown()
        {
            SessionPermissionService.DeliveryStage control;
            lock (_gate)
            {
                if (_stopping) return;
                _stopping = true;
                if (ActiveReferences != 0) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                control = Abort = new SessionPermissionService.DeliveryStage(
                    ActiveReferences != 0 || _retained.Count != 0 ? abort : static () => Task.CompletedTask);
            }
            control.Launch();
        }
        internal ValueTask DisposeAsync()
        {
            BeginShutdown();
            TaskCompletionSource launch;
            Task original;
            lock (_gate)
            {
                if (_disposal is not null) return new(_disposal);
                launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                original = _disposal = DisposeCoreAsync(launch.Task, _idle?.Task ?? Task.CompletedTask);
            }
            launch.TrySetResult();
            return new(original);
        }
        private async Task DisposeCoreAsync(Task launch, Task activeReferences)
        {
            await launch.ConfigureAwait(false);
            var failures = new List<Exception>();
            // Abort was initiated before either wait. The idle receipt counts active, not retained uses.
            await activeReferences.ConfigureAwait(false);
            if (await Abort!.Outcome.ConfigureAwait(false) is not null) failures.Add(Abort.Failure!);
            lock (_gate) failures.AddRange(_retained.Select(static use => use.Failure));
            if (Abort.Original is null || failures.Any(OwnedProviderEventForwarding.HasRetention))
                throw new AgentDependencyRetentionException("hub entry", "retained run", failures, new { Owner = dependencies, Lifetime = this });
            SessionDisposal = new SessionPermissionService.DeliveryStage(() => disposeSession().AsTask());
            SessionDisposal.Launch();
            if (await SessionDisposal.Outcome.ConfigureAwait(false) is not null) failures.Add(SessionDisposal.Failure!);
            if (SessionDisposal.Original is null || failures.Any(OwnedProviderEventForwarding.HasRetention))
                throw new AgentDependencyRetentionException("hub entry", "session release", failures, new { Owner = dependencies, Lifetime = this });
            ProviderDisposal = new SessionPermissionService.DeliveryStage(() => disposeProvider().AsTask());
            ProviderDisposal.Launch();
            if (await ProviderDisposal.Outcome.ConfigureAwait(false) is not null)
            {
                failures.Add(ProviderDisposal.Failure!);
                if (ProviderDisposal.Original is null || OwnedProviderEventForwarding.HasRetention(ProviderDisposal.Failure!))
                    throw new AgentDependencyRetentionException("hub entry", "provider release", failures, new { Owner = dependencies, Lifetime = this });
            }
            DependenciesReleased = true;
            retentionProtection?.Dispose();
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException(failures);
        }
    }
}
