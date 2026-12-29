using System.Runtime.ExceptionServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Orchestration.Runtime.Prompts;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// Host-owned, bounded send/abort/steer/idle-compaction/exact-cancellation admission. Owns tasks, not runtime dependencies.
/// One send and independently one steer, compact and abort-run operation per session are reserved.
/// No durable queue or event reader is created.
/// </summary>
/// <remarks>
/// The owner keeps a bounded number of receipts: those of the commands that are pending, and, while there is
/// room, those of commands that have settled, so that an exact retry is answered with the original receipt.
/// When it is full, the oldest settled receipt makes room for a new command, and a new command is refused
/// (<see cref="OwnedSessionCommandAdmissionKind.Capacity"/>) only when every kept receipt is pending. The key of
/// a receipt that made room is remembered, so that a retry with it is answered
/// <see cref="OwnedSessionCommandAdmissionKind.Expired"/> and never runs its command a second time.
/// Requests name the exact identities they act on (session, runtime instance, attachment, run) and are refused, never
/// retargeted, when those changed: the page that sends them may show a stale attachment or run, and a steer, an abort
/// or a decision made about one run must not apply to another.
/// </remarks>
public sealed partial class OwnedSessionCommandService : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SessionRuntimeService _runtime;
    private readonly ProjectCatalog _projects;
    private readonly CatalogOptions _catalog;
    private readonly int _capacity;
    // Read once per send, into SendOperation.ReviewPermissions: the setup and the cleanup of one operation must
    // agree even when the user turns review on or off while it runs.
    private readonly Func<bool> _reviewPermissions;

    // Whether any operation ever ran under review: shutdown closes the permission admission it opened.
    private volatile bool _permissionsUsed;
    private readonly bool _enableUserInput;
    /// <summary>How many image-bearing sends the owner keeps the receipt, and so the images, of.</summary>
    internal const int MaximumImageReceipts = 8;

    /// <summary>How many keys of receipts that made room the owner remembers.</summary>
    internal const int MaximumExpiredKeys = 65536;

    /// <summary>
    /// The keys of the receipts that made room, so that none of them is admitted as a new command. It keeps the
    /// most recent ones: a key older than those is no longer known, which only a retry that comes after that
    /// many other commands could meet.
    /// </summary>
    internal sealed class ExpiredKeys
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        private readonly int _capacity;

        internal ExpiredKeys(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            _capacity = capacity;
        }

        internal int Count => _keys.Count;

        internal bool Contains(string key) => _keys.Contains(key);

        internal void Add(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!_keys.Add(key)) return;
            _order.Enqueue(key);
            if (_order.Count > _capacity) _keys.Remove(_order.Dequeue());
        }
    }

    private readonly Dictionary<string, LinkedListNode<ReceiptEntry>> _receipts = new(StringComparer.Ordinal);
    // The kept receipts in the order of their admission: the oldest settled one makes room.
    private readonly LinkedList<ReceiptEntry> _kept = new();
    private readonly ExpiredKeys _expired = new(MaximumExpiredKeys);
    private int _imageReceipts;
    private readonly Dictionary<Guid, SendOperation> _operations = [];
    private readonly Dictionary<string, SendOperation> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SteerOperation> _steers = [];
    private readonly HashSet<string> _steering = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CompactOperation> _compacts = [];
    private readonly HashSet<string> _compacting = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AbortRunOperation> _abortRuns = [];
    private readonly HashSet<string> _abortingRuns = new(StringComparer.OrdinalIgnoreCase);
    // The requests of remote control under way, by session: they may attach it.
    private readonly Dictionary<string, int> _remoteControlling = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Exception> _cleanupFailures = [];
    private bool _closed;
    private bool _retained;
    private Task? _disposeTask;
    private Task<string>? _deleteWork;
    // The session the exclusive work retires, or null when that work holds every session.
    private string? _retiringSessionId;
    private readonly OriginalInvocation _permissionShutdown = new();
    private readonly OriginalInvocation _askDrain = new();
    private readonly BoundedPromptReferences _references = new();
    private IndexedPromptReferences? _indexedReferences;

    /// <summary>The shared indexed project file search used by the reference picker; without it a bounded folder scan is used.</summary>
    public IProjectFileSearchService? ProjectFileSearch
    {
        init => _indexedReferences = value is null ? null : new IndexedPromptReferences(value);
    }

    /// <summary>Searches a verified nonarchived project without creating a session or provider.</summary>
    /// <param name="scope">Expected project identity.</param><param name="sessionId">Optional exact session identity.</param>
    /// <param name="query">Bounded literal substring query.</param><param name="cancellationToken">Cancels the read.</param>
    /// <returns>Bounded metadata matches, never permission to read an arbitrary renderer root.</returns>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public async Task<OwnedReferenceSearchResult> SearchReferencesAsync(OwnedProjectReferenceScope scope, string? sessionId, string query, CancellationToken cancellationToken)
    {
        lock (_gate) { if (_closed || _retained) return new("closed", [], false); }
        if (scope is null || query is null || query.Length > 256 || query.Any(char.IsControl)) return new("invalid_request", [], false);
        var project = await ResolveReferenceProjectAsync(scope, cancellationToken).ConfigureAwait(false);
        if (!ReferenceScopeMatches(scope, project)) return new("scope_missing", [], false);
        var root = project!.ProjectPath;
        if (sessionId is not null)
        {
            var session = await _runtime.ResolveOwnedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is null || session.SessionId != sessionId || session.ProjectRef != project.Id || session.WorkingDirectory != project.ProjectPath)
                return new("scope_missing", [], false);
            root = WorkFolder(session, project);
        }
        lock (_gate) { if (_closed || _retained) return new("closed", [], false); }
        if (_indexedReferences is null) return _references.Search(root, query, cancellationToken);
        try { return await _indexedReferences.SearchAsync(root, query, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // The index is a convenience: an unreadable folder still gets the bounded scan's answer.
        catch (Exception) { return _references.Search(root, query, cancellationToken); }
    }

    // The folder a session of a project works in: its worktree while that folder exists, the folder of the
    // project otherwise. It is where its files are read from, its references resolved and its tools run.
    private static string WorkFolder(SessionViewDescriptor session, ProjectDescriptor project)
        => SessionRuntimeService.ExistingWorktree(session.WorktreeDirectory) ?? project.ProjectPath;

    // The folder a session works in: its worktree, else the folder of its project; null for a chat or a session that is not known.
    internal async Task<string?> WorkFolderOfAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = await _runtime.ResolveOwnedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || string.IsNullOrWhiteSpace(session.ProjectRef)) return null;
        return await _projects.GetByIdAsync(session.ProjectRef, cancellationToken).ConfigureAwait(false) is { } project ? WorkFolder(session, project) : null;
    }

    private static bool ReferenceScopeMatches(OwnedProjectReferenceScope scope, ProjectDescriptor? project)
        => project is { Archived: false } && project.Id == scope.ProjectId && project.ProjectPath == scope.ProjectPath;

    /// <summary>Observes raw prompt reference spans using the dispatch parser/path policy without provider work or recency changes.</summary>
    /// <param name="scope">Expected catalog identity, never an authoritative renderer root.</param>
    /// <param name="sessionId">Optional exact session identity.</param><param name="text">Bounded original prompt.</param>
    /// <param name="cancellationToken">Cancels the metadata read.</param>
    /// <returns>Bounded observed spans; resolution remains the original Send worker's responsibility.</returns>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public async Task<OwnedReferenceObservation> ObserveReferencesAsync(OwnedProjectReferenceScope scope, string? sessionId, string text, CancellationToken cancellationToken)
    {
        lock (_gate) { if (_closed || _retained) return new("closed", [], false); }
        if (scope is null || text is null || text.Length > 32768) return new("invalid_request", [], false);
        var project = await ResolveReferenceProjectAsync(scope, cancellationToken).ConfigureAwait(false);
        if (!ReferenceScopeMatches(scope, project)) return new("scope_missing", [], false);
        var root = project!.ProjectPath;
        if (sessionId is not null)
        {
            var session = await _runtime.ResolveOwnedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is null || session.SessionId != sessionId || session.ProjectRef != project.Id || session.WorkingDirectory != project.ProjectPath)
                return new("scope_missing", [], false);
            root = WorkFolder(session, project);
        }
        lock (_gate) { if (_closed || _retained) return new("closed", [], false); }
        return _references.Observe(text, root, cancellationToken);
    }

    private async Task<ProjectDescriptor?> ResolveReferenceProjectAsync(OwnedProjectReferenceScope scope, CancellationToken token)
    {
        var projects = await _projects.LoadAsync(token).ConfigureAwait(false);
        var matches = projects.Where(project => string.Equals(project.Id, scope.ProjectId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && ReferenceScopeMatches(scope, matches[0]) ? matches[0] : null;
    }

    internal OwnedSessionCommandService(
        SessionRuntimeService runtime, ProjectCatalog projects, CatalogOptions catalog, int capacity, Func<bool> reviewPermissions, bool enableAsks = false, bool enableUserInput = false,
        bool runsQueuesOfDetachedSessions = true)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(reviewPermissions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _runtime = runtime;
        _projects = projects;
        _catalog = catalog;
        _capacity = capacity;
        _reviewPermissions = reviewPermissions;
        _enableUserInput = enableUserInput;
        Asks = new OwnedSessionAskService(enableAsks, (request, context) => AdmitSendCore(request, context, CancellationToken.None), TryQueueAskAnswerAsync);
        if (enableAsks) runtime.RunAsks = Asks;
        Fallback = new SessionFallbackCoordinator(this, runtime);
        runtime.RunFailureFallback = Fallback.TryClaim;
        Adaptive = new AdaptiveTurnCoordinator(this, runtime);
        runtime.RunEventObserver = envelope =>
        {
            Adaptive.Observe(envelope);
            if (envelope.Event is AgentContentDeltaEvent { Kind: AgentContentKind.Assistant } delta
                && _sideAnswers.TryGetValue(envelope.SessionId, out var answer))
                answer.TryWrite(delta.Delta);
        };
        runtime.OwnedWork = HasWork;
        runtime.OwnedSendActive = IsSendActive;
        runtime.CancelOwnedSend = CancelSend;
        runtime.CancelFallbackResume = Fallback.CancelResumeForAbortAsync;
        if (runsQueuesOfDetachedSessions) runtime.AttachForQueue = AttachAsync;
    }

    // Cancels the send of a session for an abort of its tree (SessionRuntimeService.AbortTreeAsync), as an abort of the
    // send does: a send that has not started its run does not start it, and the run of one that has is aborted. The task
    // completes when the send has ended; null when the session has no send.
    private Task? CancelSend(string sessionId)
    {
        SendOperation? operation;
        lock (_gate)
        {
            if (_closed || !_active.TryGetValue(sessionId, out operation)) return null;
            EnsureControl(operation);
        }

        StartControl(operation);
        return operation.Receipt.Completion;
    }

    /// <summary>
    /// Stops all active sub-agents (and optionally the parent session itself), clearing their queued prompts
    /// and suppressing automatic parent notifications from stopped descendants.
    /// </summary>
    /// <param name="rootSessionId">The parent session.</param>
    /// <param name="includeRoot">Whether to stop the parent session's active turn as well.</param>
    /// <param name="cancellationToken">Cancels waiting for the stop to complete.</param>
    /// <returns>What was stopped.</returns>
    public Task<StopSubAgentsResult> StopSubAgentsAsync(string rootSessionId, bool includeRoot = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(OwnedSessionCommandService));
        }

        return _runtime.StopSubAgentsAsync(rootSessionId, includeRoot, "stopped by user", cancellationToken);
    }

    // Awaited by a send once it is prepared, just before it reaches the runtime, with the token that cancels it: what a
    // test orders itself by. Null in the application.
    internal Func<string, CancellationToken, Task>? SendStarting { get; set; }

    private bool IsSendActive(string sessionId)
    {
        lock (_gate) return !_closed && _active.ContainsKey(sessionId);
    }

    // Whether a command of this owner for a session is under way (a send, a steer, a compaction, an
    // abort), or a fallback that continues its failed run: the settlement of the session waits for it.
    private bool HasWork(string sessionId)
    {
        lock (_gate)
        {
            if (!_closed && (_active.ContainsKey(sessionId) || _steering.Contains(sessionId) || _compacting.Contains(sessionId)
                || _abortingRuns.Contains(sessionId) || _attachingForQueue.Contains(sessionId) || HasScheduledSwitch(sessionId)
                || _operations.Values.Any(operation => !operation.Released && operation.SessionId == sessionId)))
                return true;
        }

        return Fallback.IsRunning(sessionId) || Adaptive.IsRunning(sessionId);
    }

    /// <summary>Gets what goes on with the next model of a session's tier when a run fails on its provider.</summary>
    internal SessionFallbackCoordinator Fallback { get; }

    /// <summary>Gets what chooses the model of the turns of the sessions on Adaptive.</summary>
    internal AdaptiveTurnCoordinator Adaptive { get; }

    /// <summary>Gets the command-owned restricted ask service, disabled unless explicitly configured.</summary>
    public OwnedSessionAskService Asks { get; }

    /// <summary>
    /// Supplies the session-level tools of the sessions this owner creates and sends to (the host's <c>alta</c>
    /// tool). Null, the default, gives them none.
    /// </summary>
    /// <remarks>
    /// The runtime compares a session's tools by name, description and schema: the supplier must return tools
    /// with the same three for every call, or each send would replace the session's attachment. Set it once,
    /// before the first send.
    /// </remarks>
    public Func<OwnedSessionToolRequest, IReadOnlyList<AgentToolDefinition>>? SessionTools { get; set; }

    /// <summary>
    /// The host's plugins. Every send asks them for the tools, instructions and input they add to the run
    /// (the tools of the MCP servers a session activated, for example); with no active plugin nothing changes.
    /// </summary>
    /// <remarks>
    /// What plugins add may change between two sends of a session, as when a run activates an MCP server:
    /// the next send then replaces the session's attachment, which is how its tools reach the provider.
    /// </remarks>
    public PluginOrchestrationBridge? Plugins { get; init; }

    private IReadOnlyList<AgentToolDefinition> ToolsFor(string? sessionId, ProjectDescriptor? project, string workingDirectory, string providerKey, string? modelId,
        AgentSessionOptions? sessionOptions, SpaceFilter? spaces = null)
        => SessionTools?.Invoke(new(sessionId, project?.Id, workingDirectory, providerKey)
        {
            ModelId = modelId, ProjectDirectory = project?.ProjectPath, Spaces = spaces, Options = AgentSessionOptions.Of(sessionOptions),
        }) ?? [];

    /// <summary>
    /// Gets whether one more command can be admitted: the owner keeps fewer receipts than it can, or one of them
    /// belongs to a command that has settled. A caller that creates something for a command, such as a session for
    /// a prompt, asks first, so that nothing is left behind when the command is then refused.
    /// </summary>
    public bool HasCapacity
    {
        get { lock (_gate) return HasRoom(); }
    }

    /// <summary>Gets how many receipts the owner keeps.</summary>
    public int ReceiptCapacity => _capacity;

    // Called under _gate: the answer for a key the owner already knows, or null for a new key.
    private OwnedSessionCommandAdmission? Known(string clientRequestId, Func<ReceiptEntry, bool> same)
    {
        if (_receipts.TryGetValue(clientRequestId, out var kept)) return Replay(kept.Value, same(kept.Value));
        return _expired.Contains(clientRequestId) ? new(OwnedSessionCommandAdmissionKind.Expired) : null;
    }

    // Called under _gate. A full owner has room when the command of one of its receipts has settled.
    private bool HasRoom() => _receipts.Count < _capacity || OldestSettled(images: false) is not null;

    // The images stay with the receipt of the send or the steer that carried them.
    private static bool HoldsImages(ReceiptEntry entry) => (entry.Send?.Images ?? entry.Steer?.Images) is { Count: > 0 };

    private LinkedListNode<ReceiptEntry>? OldestSettled(bool images)
    {
        for (var node = _kept.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (images && !HoldsImages(entry)) continue;
            // The receipt of a command that retains a dependency stays: that command is never released.
            if (entry.Receipt.Completion.IsCompleted && entry.Release is not { Released: false }) return node;
        }

        return null;
    }

    // Called under _gate, by an admission that found room there.
    private void Keep(ReceiptEntry entry)
    {
        var images = HoldsImages(entry);
        if (images && _imageReceipts == MaximumImageReceipts) Forget(OldestSettled(images: true)!);
        if (_receipts.Count == _capacity) Forget(OldestSettled(images: false)!);
        _receipts.Add(entry.Receipt.ClientRequestId, _kept.AddLast(entry));
        if (images) _imageReceipts++;
    }

    // Called under _gate. The command has settled: nothing of it is left to cancel or to join, and its source,
    // which nothing uses any more, is left to the collector. Its key stays known, so it is not run again.
    private void Forget(LinkedListNode<ReceiptEntry> node)
    {
        var entry = node.Value;
        var receipt = entry.Receipt;
        _kept.Remove(node);
        _receipts.Remove(receipt.ClientRequestId);
        if (HoldsImages(entry)) _imageReceipts--;
        switch (receipt.Kind)
        {
            case OwnedSessionCommandKind.Send: _operations.Remove(receipt.OperationId); break;
            case OwnedSessionCommandKind.Steer: _steers.RemoveAll(operation => ReferenceEquals(operation.Receipt, receipt)); break;
            case OwnedSessionCommandKind.Compact: _compacts.RemoveAll(operation => ReferenceEquals(operation.Receipt, receipt)); break;
            case OwnedSessionCommandKind.AbortRun: _abortRuns.RemoveAll(operation => ReferenceEquals(operation.Receipt, receipt)); break;
        }

        _expired.Add(receipt.ClientRequestId);
    }

    /// <summary>Creates a draft through the host runtime using the same restricted permission and input policy as owned sends.</summary>
    /// <remarks>The caller owns admission and must drain the returned task before disposing the host.</remarks>
    /// <param name="project">An already resolved, trusted catalog project; null creates a global session.</param>
    /// <param name="provider">An enabled provider selected from the host registry.</param>
    /// <param name="title">An optional validated title.</param>
    /// <param name="createdBy">Who creates the session when it is not the user, such as an automation; recorded with the session.</param>
    /// <param name="worktreeDirectory">
    /// The git worktree a project session works in, an existing folder; null for a session that works in the
    /// folder of its project.
    /// </param>
    /// <param name="spaceId">
    /// The space the session belongs to for its whole life, already validated by the caller; null records none
    /// (the session is then read as in the space of its project when it is in exactly one, else the default one).
    /// </param>
    /// <returns>The persisted session descriptor.</returns>
    /// <exception cref="ArgumentNullException">The provider is null.</exception>
    /// <exception cref="ArgumentException">The provider is disabled, the project is invalid, a worktree is named without a project, or the space is not a valid identifier.</exception>
    /// <exception cref="ObjectDisposedException">The host command owner is closing.</exception>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy = null, string? worktreeDirectory = null, string? spaceId = null)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode: null);

    /// <summary>
    /// Creates a draft as <see cref="CreateDraftSessionAsync(ProjectDescriptor?, ModelProviderDescriptor, string?, AltaActorProvenance?, string?, string?)"/>
    /// does, in a permission mode chosen before it exists: the session is saved with it, as
    /// <see cref="SetPermissionModeAsync"/> saves it, and its first turn already runs in it.
    /// </summary>
    /// <param name="project">An already resolved, trusted catalog project; null creates a global session.</param>
    /// <param name="provider">An enabled provider selected from the host registry.</param>
    /// <param name="title">An optional validated title.</param>
    /// <param name="createdBy">Who creates the session when it is not the user; recorded with the session.</param>
    /// <param name="worktreeDirectory">The git worktree a project session works in; null for the folder of its project.</param>
    /// <param name="spaceId">The space the session belongs to, already validated by the caller; null records none.</param>
    /// <param name="permissionMode">
    /// One of the modes the provider offers a session (<see cref="GetNewSessionPermissionModes"/>), or null for the
    /// one its provider is configured with.
    /// </param>
    /// <returns>The persisted session descriptor.</returns>
    /// <exception cref="ArgumentNullException">The provider is null.</exception>
    /// <exception cref="ArgumentException">
    /// The provider is disabled or does not offer the permission mode, the project is invalid, a worktree is named
    /// without a project, or the space is not a valid identifier.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The host command owner is closing.</exception>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode, sessionId: null);

    /// <summary>
    /// Creates a draft as <see cref="CreateDraftSessionAsync(ProjectDescriptor?, ModelProviderDescriptor, string?, AltaActorProvenance?, string?, string?, string?)"/>
    /// does, with an identifier the caller chooses.
    /// </summary>
    /// <param name="project">An already resolved, trusted catalog project; null creates a global session.</param>
    /// <param name="provider">An enabled provider selected from the host registry.</param>
    /// <param name="title">An optional validated title.</param>
    /// <param name="createdBy">Who creates the session when it is not the user; recorded with the session.</param>
    /// <param name="worktreeDirectory">The git worktree a project session works in; null for the folder of its project.</param>
    /// <param name="spaceId">The space the session belongs to, already validated by the caller; null records none.</param>
    /// <param name="permissionMode">One of the modes the provider offers a session, or null for the one its provider is configured with.</param>
    /// <param name="sessionId">
    /// The identifier of the new session (<see cref="SessionRuntimeService.TryNormalizeSessionId"/>); null for one CodeAlta generates.
    /// </param>
    /// <returns>The persisted session descriptor.</returns>
    /// <exception cref="ArgumentNullException">The provider is null.</exception>
    /// <exception cref="ArgumentException">
    /// The provider is disabled or does not offer the permission mode, the project is invalid, a worktree is named
    /// without a project, the space is not a valid identifier, or the session identifier is not valid.
    /// </exception>
    /// <exception cref="SessionIdConflictException">A session with that identifier exists or is being created.</exception>
    /// <exception cref="ObjectDisposedException">The host command owner is closing.</exception>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode, string? sessionId)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode, sessionId, parentSessionId: null);

    /// <summary>
    /// Creates a draft as <see cref="CreateDraftSessionAsync(ProjectDescriptor?, ModelProviderDescriptor, string?, AltaActorProvenance?, string?, string?, string?, string?)"/>
    /// does, as the child of another session: it is in the tree of that session (aborts, retention, the list of its
    /// sub-agents).
    /// </summary>
    /// <param name="project">The project, or null for a chat.</param>
    /// <param name="provider">The enabled provider.</param>
    /// <param name="title">The title, or null.</param>
    /// <param name="createdBy">Who creates it.</param>
    /// <param name="worktreeDirectory">The worktree of a project session, or null.</param>
    /// <param name="spaceId">The space, or null for the one of the project.</param>
    /// <param name="permissionMode">The permission mode, or null for the default.</param>
    /// <param name="sessionId">The identifier, or null for a new one.</param>
    /// <param name="parentSessionId">The parent, or null.</param>
    /// <returns>The session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is null.</exception>
    /// <exception cref="ArgumentException">The provider is disabled, the worktree is not one of a project, or the mode is not offered.</exception>
    /// <exception cref="SessionIdConflictException">A session with that identifier exists or is being created.</exception>
    /// <exception cref="ObjectDisposedException">The host command owner is closing.</exception>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode, string? sessionId, string? parentSessionId)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode, sessionId, parentSessionId, sessionOptions: null);

    /// <summary>
    /// Creates a draft as <see cref="CreateDraftSessionAsync(ProjectDescriptor?, ModelProviderDescriptor, string?, AltaActorProvenance?, string?, string?, string?, string?, string?)"/>
    /// does, with options (<see cref="AgentSessionOptions"/>): a session created by another session never has an option
    /// its creator does not have, and a creator without sub-sessions creates none.
    /// </summary>
    /// <param name="project">The project, or null for a chat.</param>
    /// <param name="provider">The enabled provider.</param>
    /// <param name="title">The title, or null.</param>
    /// <param name="createdBy">Who creates it.</param>
    /// <param name="worktreeDirectory">The worktree of a project session, or null.</param>
    /// <param name="spaceId">The space, or null for the one of the project.</param>
    /// <param name="permissionMode">The permission mode, or null for the default.</param>
    /// <param name="sessionId">The identifier, or null for a new one.</param>
    /// <param name="parentSessionId">The parent, or null.</param>
    /// <param name="sessionOptions">The options of the session, or null for the defaults.</param>
    /// <returns>The session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is null.</exception>
    /// <exception cref="ArgumentException">The provider is disabled, the worktree is not one of a project, or the mode is not offered.</exception>
    /// <exception cref="SessionIdConflictException">A session with that identifier exists or is being created.</exception>
    /// <exception cref="SubSessionsOffException">The session that creates it cannot start sessions of its own.</exception>
    /// <exception cref="ObjectDisposedException">The host command owner is closing.</exception>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode, string? sessionId, string? parentSessionId,
        AgentSessionOptions? sessionOptions)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode, sessionId, parentSessionId, sessionOptions, agentPromptId: null);

    /// <summary>
    /// Creates a draft session with an optional dedicated agent prompt (such as an artifact type's prompt).
    /// </summary>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode, string? sessionId, string? parentSessionId,
        AgentSessionOptions? sessionOptions, string? agentPromptId, string? sessionKind = null)
        => CreateDraftSessionAsync(project, provider, title, createdBy, worktreeDirectory, spaceId, permissionMode, sessionId, parentSessionId, sessionOptions, agentPromptId, sessionKind, memoryMode: null);

    /// <summary>
    /// Creates a draft session with an optional dedicated agent prompt, session kind, and initial memory mode.
    /// </summary>
    public Task<SessionViewDescriptor> CreateDraftSessionAsync(ProjectDescriptor? project, ModelProviderDescriptor provider, string? title,
        AltaActorProvenance? createdBy, string? worktreeDirectory, string? spaceId, string? permissionMode, string? sessionId, string? parentSessionId,
        AgentSessionOptions? sessionOptions, string? agentPromptId, string? sessionKind, string? memoryMode)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!provider.IsEnabled) throw new ArgumentException("An enabled provider is required.", nameof(provider));
        if (worktreeDirectory is not null && (project is null || !Path.IsPathFullyQualified(worktreeDirectory)))
            throw new ArgumentException("A worktree is the absolute folder of a project session.", nameof(worktreeDirectory));
        if (permissionMode is not null && _runtime.ManagedPolicies.Current.Refusal(permissionMode) is { } refusal)
            throw new ArgumentException(refusal, nameof(permissionMode));
        if (permissionMode is not null && !OffersNewSessionPermissionMode(provider.ProviderId.Value, permissionMode))
            throw new ArgumentException($"The provider '{provider.ProviderId.Value}' does not offer the permission mode '{permissionMode}'.", nameof(permissionMode));
        string? normalizedMemoryMode = null;
        if (!string.IsNullOrWhiteSpace(memoryMode))
        {
            if (CodeAlta.Catalog.Memory.MemoryModes.Parse(memoryMode) is not { } parsedMemoryMode)
                throw new ArgumentException($"The memory mode '{memoryMode}' is not valid.", nameof(memoryMode));
            normalizedMemoryMode = CodeAlta.Catalog.Memory.MemoryModes.Format(parsedMemoryMode);
        }
        lock (_gate) { if (_closed || _retained) throw new ObjectDisposedException(nameof(OwnedSessionCommandService)); }
        var directory = project?.ProjectPath ?? _catalog.GlobalRoot;
        var resolvedPrompt = !string.IsNullOrWhiteSpace(agentPromptId) ? agentPromptId.Trim() : null;
        var policy = SessionExecutionPolicy.CapturePreferred(provider.ProviderId, directory,
            project is null ? [] : [directory], project, provider.DefaultModelId, provider.DefaultReasoningEffort, resolvedPrompt, sessionKind);
        var options = SessionExecutionPolicy.BuildOptions(policy, ToolsFor(null, project, worktreeDirectory ?? directory, provider.ProviderId.Value, provider.DefaultModelId, sessionOptions),
            _runtime.Permissions.OwnedDefaultPermissionHandler, _runtime.Permissions.OwnedDefaultUserInputHandler, permissionMode, AgentSessionOptions.Stored(sessionOptions), normalizedMemoryMode,
            project is null ? null : worktreeDirectory ?? directory);
        return Plugins is null ? Create(options) : CreateWithPluginsAsync(Plugins, options);

        Task<SessionViewDescriptor> Create(SessionExecutionOptions options)
            => project is null ? _runtime.CreateGlobalSessionAsync(options, title, parentSessionId, createdBy, spaceId, sessionId, CancellationToken.None)
                : _runtime.CreateProjectSessionAsync(project, options, title, parentSessionId, createdBy, worktreeDirectory, spaceId, sessionId, CancellationToken.None);

        // With what plugins give every run of this scope, so the first send keeps this attachment.
        async Task<SessionViewDescriptor> CreateWithPluginsAsync(PluginOrchestrationBridge plugins, SessionExecutionOptions options)
        {
            var space = await _runtime.ResolveSpaceAsync(spaceId, project, CancellationToken.None).ConfigureAwait(false);
            return await Create(await plugins.AugmentNewSessionAsync(options, project?.Id, space.Id, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    /// <summary>Renames only an exact catalog session without changing its active run.</summary>
    /// <param name="sessionId">Exact session identity.</param>
    /// <param name="projectId">Exact project identity, or null for a global session.</param>
    /// <param name="workspacePath">Exact catalog workspace path.</param>
    /// <param name="title">Validated nonempty title.</param>
    /// <returns>True if the session still belongs to the requested scope.</returns>
    /// <exception cref="ArgumentException">An identity or title is invalid.</exception>
    /// <exception cref="ObjectDisposedException">The owner is closing.</exception>
    public Task<bool> RenameSessionAsync(string sessionId, string? projectId, string workspacePath, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (SessionRuntimeService.SessionTitleError(title) is { } error) throw new ArgumentException(error, nameof(title));
        lock (_gate) { if (_closed || _retained) throw new ObjectDisposedException(nameof(OwnedSessionCommandService)); }
        return _runtime.RenameOwnedSessionAsync(sessionId, projectId, workspacePath, title);
    }

    internal Func<ModelProviderId, CancellationToken, Task<IReadOnlyList<AgentModelInfo>>>? SelectionModels { get; init; }
    internal Func<ModelProviderId, ModelProviderDescriptor?>? SelectionProvider { get; init; }
    internal Func<ModelProviderId, IReadOnlyList<AgentModelInfo>>? ObservedImageModels { get; init; }

    /// <summary>Sets an option of a model of a provider (<see cref="ModelProviderInitializationService.SetModelOptionAsync"/>).</summary>
    internal Func<ModelProviderId, string, string, string, CancellationToken, Task<AgentModelInfo?>>? ModelOptions { get; init; }

    /// <summary>Converts the documents attached to a prompt to Markdown for the models that cannot read them.</summary>
    internal AttachedDocumentConverter Documents { get; set; } = new();

    internal static bool SameAskContext(OwnedAskSubmission? first, OwnedAskSubmission? second) => ReferenceEquals(first, second);

    /// <summary>Reserves an immutable text submission without doing catalog or provider work inline.</summary>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentException">A request string is blank or the session identity has leading or trailing whitespace.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before acceptance.</exception>
    public OwnedSessionCommandAdmission AdmitSend(OwnedTextSendRequest request, CancellationToken cancellationToken = default)
        => AdmitSendCore(request, null, cancellationToken);

    // Queues an ask answer when the session is busy with another run so a continuously active session does not refuse
    // the user's response. Never enqueues while the command owner is closing or the session is reserved for deletion/retirement.
    private async Task<string?> TryQueueAskAnswerAsync(OwnedTextSendRequest request)
    {
        lock (_gate)
        {
            if (_closed || _retained || Reserved(request.SessionId)) return null;
        }

        var session = await _runtime.ResolveOwnedSessionAsync(request.SessionId, CancellationToken.None).ConfigureAwait(false);
        if (session is null) return null;
        var kind = request.Provenance ?? AgentPromptProvenance.UserAnswer;
        try
        {
            var queued = await _runtime.QueuePromptAsync(session, request.Text, kind, submittedBy: null, CancellationToken.None).ConfigureAwait(false);
            return queued.QueueItemId;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SessionInCloudException or SessionInUseException or SessionLeaseUnavailableException or ObjectDisposedException)
        {
            return null;
        }
    }

    private OwnedSessionCommandAdmission AdmitSendCore(OwnedTextSendRequest request, OwnedAskSubmission? askSubmission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentNullException.ThrowIfNull(request.Text);
        if (request.Text.Length != 0 || request.Images is not { Count: > 0 } && request.Attachments is not { Count: > 0 })
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);
        if (request.Images is { } images)
        {
            if (images.Count > 0 && (request.Selection?.ModelId is null || request.Text.Length > 32768))
                throw new ArgumentException("Images require an explicit model and text within the prompt limit.", nameof(request));
            request = request with { Images = images.Count == 0 ? null : Array.AsReadOnly(images.ToArray()) };
        }
        if (request.Attachments is { } attachments)
        {
            if (attachments.Any(static item => item is null)) throw new ArgumentException("An attachment is null.", nameof(request));
            request = request with { Attachments = Array.AsReadOnly(attachments.ToArray()) };
        }
        if (request.References is { } scope && (request.Text.Length > 32768 || string.IsNullOrWhiteSpace(scope.ProjectId)
            || scope.ProjectId.Length > 256 || string.IsNullOrWhiteSpace(scope.ProjectPath) || scope.ProjectPath.Length > 4096))
            throw new ArgumentException("Invalid bounded reference scope.", nameof(request));
        if (request.Selection is { } selection &&
            (string.IsNullOrWhiteSpace(selection.ProviderKey) || selection.ProviderKey.Length > 256
             || string.IsNullOrWhiteSpace(selection.AgentPromptId) || selection.AgentPromptId.Length > 256
             || selection.ModelId is { } model && (string.IsNullOrWhiteSpace(model) || model.Length > 256)
             || selection.ReasoningEffort is { } effort && !Enum.IsDefined(effort)
             || selection.PermissionMode is { } permissionMode && (string.IsNullOrWhiteSpace(permissionMode) || permissionMode.Length > 256)))
            throw new ArgumentException("Invalid next-send selection.", nameof(request));
        if (!string.Equals(request.SessionId, request.SessionId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Session identities must not have leading or trailing whitespace.", nameof(request));
        SendOperation operation;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sent = request;
            if (Known(request.ClientRequestId, previous => previous.Send is not null && SameAskContext(previous.Ask, askSubmission) &&
                    string.Equals(previous.Send.SessionId, sent.SessionId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(previous.Send.Text, sent.Text, StringComparison.Ordinal) && previous.Send.Selection == sent.Selection
                    && previous.Send.References == sent.References && previous.Send.Skills == sent.Skills
                    && (previous.Send.Attachments ?? []).SequenceEqual(sent.Attachments ?? [])
                    && string.Equals(previous.Send.Provenance, sent.Provenance, StringComparison.Ordinal)
                    && (previous.Send.Images ?? []).SequenceEqual(sent.Images ?? [])) is { } known)
                return known;
            if (_closed || _retained) return new(OwnedSessionCommandAdmissionKind.Closed);
            // A timer may already have taken a resume when Stop removes the pending ones. Under the
            // command gate, either Stop will find this send or the continuation sees its hold.
            if (request.Provenance == AgentPromptProvenance.ModelFallback && _runtime.GetAbortReason(request.SessionId) is not null)
                return new(OwnedSessionCommandAdmissionKind.Busy);
            if (Reserved(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            if (!HasRoom()) return new(OwnedSessionCommandAdmissionKind.Capacity);
            if (request.Images is { Count: > 0 })
            {
                // The images stay with their receipt: the owner keeps few of them, and no image history.
                if (_imageReceipts == MaximumImageReceipts && OldestSettled(images: true) is null)
                    return new(OwnedSessionCommandAdmissionKind.Capacity);
                request = request with { Images = OwnedPromptImages.Freeze(request.Images) };
            }
            // A session attached again for its queue, or already running/draining a queued turn, runs that first.
            if (_active.ContainsKey(request.SessionId) || _attachingForQueue.Contains(request.SessionId)
                || _runtime.IsSessionBusyForSend(request.SessionId)
                || (request.Provenance is null or AgentPromptProvenance.AgentSession && _runtime.IsScriptChildBusy(request.SessionId)))
                return new(OwnedSessionCommandAdmissionKind.Busy);
            if (request.Selection is not null && (_compacting.Contains(request.SessionId)
                || _steering.Contains(request.SessionId) || _abortingRuns.Contains(request.SessionId)))
                return new(OwnedSessionCommandAdmissionKind.Busy);

            var receipt = new OwnedSessionCommandReceipt(request.ClientRequestId, OwnedSessionCommandKind.Send, request.SessionId);
            // The policy of this send, fixed here: every later step of it, setup and cleanup alike, reads this.
            // Where a session has a policy of its own, it is known once the session is prepared: the send may then
            // be reviewed, and is closed as one that is.
            var review = _runtime.SessionPermissionModes || _reviewPermissions();
            if (review) _permissionsUsed = true;
            operation = new SendOperation(request, receipt) { AskSubmission = askSubmission, ReviewPermissions = review };
            Keep(new ReceiptEntry(receipt, request, Ask: askSubmission, Release: operation.ReleaseDecision));
            _operations.Add(receipt.OperationId, operation);
            _active.Add(request.SessionId, operation);
            // The first await is an unreleased asynchronous launch gate, not fallible setup.
            operation.Work = RunSendAsync(operation);
        }
        operation.Launch.TrySetResult();
        // A session given a prompt no longer waits for a resume after a limit.
        Fallback.NoteSend(request.SessionId, request.Provenance);
        return new(OwnedSessionCommandAdmissionKind.Accepted, operation.Receipt);
    }

    /// <summary>Reserves attachment-aware control for one owned send; retries never target a later send.</summary>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentException">The retry key is blank or the operation identity is empty.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before acceptance.</exception>
    public OwnedSessionCommandAdmission AdmitAbort(OwnedAbortRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientRequestId);
        if (request.TargetOperationId == Guid.Empty) throw new ArgumentException("An abort requires a send operation identity.", nameof(request));
        SendOperation operation;
        OwnedSessionCommandReceipt receipt;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Known(request.ClientRequestId, previous => previous.Abort == request) is { } known) return known;
            if (_closed) return new(OwnedSessionCommandAdmissionKind.Closed);
            if (!HasRoom()) return new(OwnedSessionCommandAdmissionKind.Capacity);
            // A send whose receipt made room has settled long ago: there is nothing of it to abort.
            if (!_operations.TryGetValue(request.TargetOperationId, out var target)) return new(OwnedSessionCommandAdmissionKind.UnknownTarget);
            operation = target;

            receipt = new OwnedSessionCommandReceipt(request.ClientRequestId, OwnedSessionCommandKind.Abort, operation.SessionId, request.TargetOperationId);
            Keep(new ReceiptEntry(receipt, Abort: request));
            if (operation.Released)
            {
                receipt.Complete(new(OwnedSessionCommandOutcome.Completed, Code: "already_terminal"));
            }
            else
            {
                operation.AbortReceipts.Add(receipt);
                EnsureControl(operation);
                if (operation.ControlResult is not null) receipt.Complete(operation.ControlResult);
            }
        }
        StartControl(operation);
        return new(OwnedSessionCommandAdmissionKind.Accepted, receipt);
    }

    /// <summary>Reserves exact-target steering, a text and optionally images and files, independently of an in-flight owned send.</summary>
    /// <remarks>The text goes through the prompt-submit hooks of plugins first, as a send does: a plugin may replace it,
    /// or answer it itself (<see cref="PluginHandledCode"/>, <see cref="PluginCancelledCode"/>), and then nothing reaches the turn.
    /// The images and files are saved with the session when the steering runs, as those of a send are: it fails with
    /// <see cref="ImageUnsupportedCode"/> when an image is for a model that does not read images.</remarks>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentException">An identity or text is blank, an identity is padded, or the runtime/attachment identity is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before acceptance.</exception>
    public OwnedSessionCommandAdmission AdmitSteer(OwnedTextSteerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);
        if (request.SessionId != request.SessionId.Trim() || request.ExpectedRunId != request.ExpectedRunId.Trim()
            || request.ExpectedRuntimeInstanceId == Guid.Empty || request.ExpectedAttachmentGeneration <= 0)
            throw new ArgumentException("Steering requires exact session, runtime, attachment and run identities.", nameof(request));
        // Freeze even empty lists: a caller cannot add an unchecked attachment after admission or change receipt accounting.
        if (request.Images is { } images)
        {
            if (images.Count > 0 && request.Text.Length > 32768) throw new ArgumentException("Steering text exceeds the prompt limit.", nameof(request));
            request = request with { Images = images.Count == 0 ? null : Array.AsReadOnly(images.ToArray()) };
        }
        if (request.Attachments is { } attached)
        {
            if (attached.Any(static item => item is null)) throw new ArgumentException("An attachment is null.", nameof(request));
            request = request with { Attachments = Array.AsReadOnly(attached.ToArray()) };
        }
        SteerOperation operation;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var steered = request;
            if (Known(request.ClientRequestId, previous => SameSteer(previous.Steer, steered)) is { } known) return known;
            if (_closed || _retained) return new(OwnedSessionCommandAdmissionKind.Closed);
            if (Retiring(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            if (!HasRoom()) return new(OwnedSessionCommandAdmissionKind.Capacity);
            if (_steering.Contains(request.SessionId) || _runtime.IsScriptTurn(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            if (request.Images is { Count: > 0 })
            {
                // The images stay with their receipt, as those of a send do: the owner keeps few of them.
                if (_imageReceipts == MaximumImageReceipts && OldestSettled(images: true) is null)
                    return new(OwnedSessionCommandAdmissionKind.Capacity);
                request = request with { Images = OwnedPromptImages.Freeze(request.Images) };
            }
            var receipt = new OwnedSessionCommandReceipt(request.ClientRequestId, OwnedSessionCommandKind.Steer, request.SessionId);
            operation = new(request, receipt);
            Keep(new ReceiptEntry(receipt, Steer: request, Release: operation.ReleaseDecision));
            _steers.Add(operation);
            _steering.Add(request.SessionId);
            operation.Work = RunSteerAsync(operation);
        }
        operation.Launch.TrySetResult();
        return new(OwnedSessionCommandAdmissionKind.Accepted, operation.Receipt);
    }

    // The skills a prompt typed in the composer names as `/name`, for the turn it steers.
    private async Task<IReadOnlyList<AgentInputItem>> SkillNotesAsync(bool skills, string sessionId, string text, CancellationToken cancellationToken)
    {
        if (!skills || SkillPromptMentions.Find(text).Count == 0) return [];
        var session = await _runtime.ResolveOwnedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return session is null ? [] : await _runtime.ResolvePromptSkillsAsync(session, text, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunSteerAsync(SteerOperation operation)
    {
        await operation.Launch.Task.ConfigureAwait(false);
        OwnedSessionCommandResult result;
        IReadOnlyList<AgentInputItem> savedImages = [];
        try
        {
            // Check image support before running hooks or saving copies, as a send does: a model without image input fails here.
            var target = await ResolveSteeringAttachmentTargetAsync(operation).ConfigureAwait(false);
            if (target is { Supported: false })
            {
                result = new(OwnedSessionCommandOutcome.Failed, Code: ImageUnsupportedCode);
            }
            else
            {
                // The plugins see the prompt as it was typed, before its copies are saved; one that answers it itself
                // settles the steer here, so nothing is saved and nothing reaches the turn.
                var prompt = await SubmitSteeringPromptAsync(operation).ConfigureAwait(false);
                if (prompt.Settled is { } settled)
                {
                    result = settled;
                }
                else
                {
                    var token = operation.Execution.Token;
                    var notes = await SkillNotesAsync(operation.Request.Skills, operation.Request.SessionId, prompt.Text, token).ConfigureAwait(false);
                    if (prompt.Images is { Count: > 0 } images)
                    {
                        var confidential = await _runtime.IsConfidentialAsync(target!.Session!, token).ConfigureAwait(false);
                        savedImages = await PromptAttachmentInput.SaveAsync(target.Session!, _catalog, images, operation.Receipt.OperationId.ToString("N"),
                            target.Model, Documents, confidential, token).ConfigureAwait(false);
                    }
                    IReadOnlyList<AgentInputItem>? attachments = prompt.Attachments is not { Count: > 0 } && savedImages.Count == 0
                        ? null
                        : [.. prompt.Attachments ?? [], .. savedImages];
                    var request = operation.Request with { Text = prompt.Text, Images = null, Attachments = attachments };
                    var runId = await operation.RuntimeInvocation.RunAsync(() => _runtime.SteerOwnedCommandAsync(request, notes, token,
                        savedImages.Count == 0 ? null : () => PromptAttachmentInput.DeleteCopies(savedImages))).ConfigureAwait(false);
                    result = new(OwnedSessionCommandOutcome.Completed, runId);
                }
            }
        }
        catch (OperationCanceledException failure) when (operation.Execution.IsCancellationRequested)
        {
            if (!OwnedProviderEventForwarding.HasRetention(failure)) PromptAttachmentInput.DeleteCopies(savedImages);
            RecordFailure(failure, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Cancelled);
        }
        catch (Exception ex)
        {
            if (!OwnedProviderEventForwarding.HasRetention(ex)) PromptAttachmentInput.DeleteCopies(savedImages);
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "steer_failed");
        }
        lock (_gate)
        {
            operation.ReleaseDecision.Complete();
            _steering.Remove(operation.Request.SessionId);
            operation.Receipt.Complete(result);
        }
    }

    private sealed record SteeringAttachmentTarget(bool Supported, SessionViewDescriptor? Session, AgentModelInfo? Model);

    // Resolves the session and observed model capability for a steering prompt with images or files.
    // Returns null when the steer has no encoded images or files; Supported=false when an image targets a model that does not read images.
    private async Task<SteeringAttachmentTarget?> ResolveSteeringAttachmentTargetAsync(SteerOperation operation)
    {
        var request = operation.Request;
        if (request.Images is not { Count: > 0 } images) return null;
        var token = operation.Execution.Token;
        var session = await _runtime.ResolveOwnedSessionAsync(request.SessionId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The observed steering target is unavailable.");
        // The persisted selection may already be for the next turn. Use the model of the exact running attachment,
        // both for image support and for PDF conversion. Dispatch checks the target again after the hooks and save.
        var state = await _runtime.GetCurrentStateAsync(request.SessionId, token).ConfigureAwait(false);
        if (state.RuntimeInstanceId != request.ExpectedRuntimeInstanceId || state.Entry is not { } entry
            || entry.AttachmentGeneration != request.ExpectedAttachmentGeneration || entry.ActiveRunId != request.ExpectedRunId)
            throw new InvalidOperationException("The observed steering target is stale.");
        var models = ObservedImageModels?.Invoke(new ModelProviderId(entry.ProviderKey)) ?? [];
        var (modelId, _) = StartingModel(entry.ProviderKey, entry.ModelId, entry.ReasoningEffort, models);
        var model = models.SingleOrDefault(candidate => candidate.Id == modelId);
        if (images.Any(OwnedPromptImages.IsImage) && AgentImageInputCapability.Read(model) != true)
            return new(Supported: false, null, null);
        return new(Supported: true, session, model);
    }

    // A retry is the same steering when it has the same fields, images and attachments: a record compares a list by reference.
    private static bool SameSteer(OwnedTextSteerRequest? previous, OwnedTextSteerRequest steered)
        => previous is not null && (previous with { Images = null, Attachments = null }) == (steered with { Images = null, Attachments = null })
            && (previous.Images ?? []).SequenceEqual(steered.Images ?? [])
            && (previous.Attachments ?? []).SequenceEqual(steered.Attachments ?? []);

    /// <summary>Takes back a steering message of a session, while its run has not given it to the model.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="clientRequestId">The <see cref="OwnedTextSteerRequest.ClientRequestId"/> of the steering message.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <c>withdrawn</c> when the message never reaches the model; <c>taken</c> when the model has it, or will have it, or
    /// no run holds it; <c>unavailable</c> when this owner does not have the session; <c>closed</c> when the owner is closing.
    /// </returns>
    /// <exception cref="ArgumentException">An identity is empty.</exception>
    /// <exception cref="OperationCanceledException">The request was cancelled.</exception>
    public async Task<string> TryWithdrawSteerAsync(string sessionId, string clientRequestId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        Task<OwnedSessionCommandResult>? admitted;
        lock (_gate)
        {
            if (_closed || _retained) return "closed";
            admitted = _steers.FirstOrDefault(operation => string.Equals(operation.Request.ClientRequestId, clientRequestId, StringComparison.Ordinal)
                && string.Equals(operation.Request.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))?.Receipt.Completion;
        }
        // A steer still on its way (the plugins, the skills it names) is waited for: taken back before it reached the run,
        // it would reach it afterwards. One that ended without reaching it (failed, answered by a plugin) has nothing to take back.
        if (admitted is not null && await admitted.WaitAsync(cancellationToken).ConfigureAwait(false) is not { Outcome: OwnedSessionCommandOutcome.Completed, RunId: not null })
            return "withdrawn";
        try
        {
            var session = await _runtime.ResolveOwnedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is null) return "unavailable";
            return await _runtime.TryWithdrawSteerAsync(session, clientRequestId, cancellationToken).ConfigureAwait(false) ? "withdrawn" : "taken";
        }
        catch (ObjectDisposedException) { return "closed"; }
    }

    /// <summary>Reserves an exact-attachment idle compaction attempt in an independent bounded slot.</summary>
    /// <remarks>Caller cancellation is checked only before acceptance. Busy requires a new explicit request;
    /// an exact retry always replays its original receipt. No permission execution or new attachment is created.</remarks>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentException">An identity is blank or padded, or the runtime/attachment identity is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before acceptance.</exception>
    public OwnedSessionCommandAdmission AdmitCompact(OwnedCompactRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        if (request.SessionId != request.SessionId.Trim() || request.ExpectedRuntimeInstanceId == Guid.Empty || request.ExpectedAttachmentGeneration <= 0)
            throw new ArgumentException("Compaction requires exact session, runtime and attachment identities.", nameof(request));
        CompactOperation operation;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Known(request.ClientRequestId, previous => previous.Compact == request) is { } known) return known;
            if (_closed || _retained) return new(OwnedSessionCommandAdmissionKind.Closed);
            if (Reserved(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            if (!HasRoom()) return new(OwnedSessionCommandAdmissionKind.Capacity);
            if (_compacting.Contains(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            var receipt = new OwnedSessionCommandReceipt(request.ClientRequestId, OwnedSessionCommandKind.Compact, request.SessionId);
            operation = new(request, receipt);
            Keep(new ReceiptEntry(receipt, Compact: request, Release: operation.ReleaseDecision));
            _compacts.Add(operation);
            _compacting.Add(request.SessionId);
            operation.Work = RunCompactAsync(operation);
        }
        operation.Launch.TrySetResult();
        return new(OwnedSessionCommandAdmissionKind.Accepted, operation.Receipt);
    }

    private async Task RunCompactAsync(CompactOperation operation)
    {
        await operation.Launch.Task.ConfigureAwait(false);
        OwnedSessionCommandResult result;
        CompactionHooks? hooks = null;
        // What the after-hooks of plugins are told, once a compaction their before-hooks let through settled.
        (bool Succeeded, string? Summary)? settled = null;
        try
        {
            if (Plugins is not null) hooks = await BeforeCompactionHooksAsync(Plugins, operation).ConfigureAwait(false);
            if (hooks?.Preparation.CancelReason is { } reason)
            {
                await RecordPluginCancelledCompactionAsync(hooks, reason).ConfigureAwait(false);
                result = new(OwnedSessionCommandOutcome.Failed, Code: CompactPluginCancelledCode);
            }
            else
            {
                var options = hooks?.Preparation.Instructions is { } instructions ? new AgentCompactionOptions { Instructions = instructions } : AgentCompactionOptions.Default;
                var outcome = await operation.RuntimeInvocation.RunAsync(() => _runtime.CompactOwnedCommandAsync(operation.Request, options, operation.Execution.Token)).ConfigureAwait(false);
                settled = outcome is null ? (false, "The session was busy: nothing was compacted.")
                    : outcome.Success ? (true, outcome.Summary) : (false, outcome.Message);
                result = outcome is null ? new(OwnedSessionCommandOutcome.Failed, Code: "compact_busy")
                    : outcome.Success ? new(OwnedSessionCommandOutcome.Completed)
                    : new(OwnedSessionCommandOutcome.Failed, Code: "compact_unsuccessful");
            }
        }
        catch (OperationCanceledException failure) when (operation.Execution.IsCancellationRequested)
        {
            RecordFailure(failure, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Cancelled);
        }
        catch (NotSupportedException failure)
        {
            RecordFailure(failure, cleanup: false, operation.ReleaseDecision);
            settled = (false, failure.Message);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "compact_unsupported");
        }
        catch (Exception ex)
        {
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            settled = (false, ex.Message);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "compact_failed");
        }
        // Before the receipt settles, so that a compaction that follows does not overtake them.
        if (hooks is not null && hooks.Preparation.CancelReason is null && settled is { } end)
            await AfterCompactionHooksAsync(hooks, end.Succeeded, end.Summary, operation.Execution.Token).ConfigureAwait(false);
        lock (_gate)
        {
            operation.ReleaseDecision.Complete();
            _compacting.Remove(operation.Request.SessionId);
            operation.Receipt.Complete(result);
        }
    }

    private static OwnedSessionCommandAdmission Replay(ReceiptEntry entry, bool same)
        => same ? new(OwnedSessionCommandAdmissionKind.Replay, entry.Receipt) : new(OwnedSessionCommandAdmissionKind.Conflict);

    /// <summary>Reserves cancellation of an immutable observed run in an independent bounded control slot.</summary>
    /// <remarks>Exact replay returns the original receipt. Caller cancellation after acceptance cannot
    /// abandon original provider work. Success means cancellation signalled, not run completion.</remarks>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentException">An identity is malformed, padded, blank, too long, or invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before acceptance.</exception>
    public OwnedSessionCommandAdmission AdmitAbortRun(OwnedAbortRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        AbortRunOperation operation;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Known(request.ClientRequestId, previous => previous.AbortRun == request) is { } known) return known;
            if (_closed) return new(OwnedSessionCommandAdmissionKind.Closed);
            if (Retiring(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            if (!HasRoom()) return new(OwnedSessionCommandAdmissionKind.Capacity);
            if (_abortingRuns.Contains(request.SessionId)) return new(OwnedSessionCommandAdmissionKind.Busy);
            var receipt = new OwnedSessionCommandReceipt(request.ClientRequestId, OwnedSessionCommandKind.AbortRun, request.SessionId);
            operation = new(request, receipt);
            Keep(new ReceiptEntry(receipt, AbortRun: request, Release: operation.ReleaseDecision));
            _abortRuns.Add(operation);
            _abortingRuns.Add(request.SessionId);
            operation.Work = RunAbortRunAsync(operation);
        }
        operation.Launch.TrySetResult();
        return new(OwnedSessionCommandAdmissionKind.Accepted, operation.Receipt);
    }

    private async Task RunAbortRunAsync(AbortRunOperation operation)
    {
        await operation.Launch.Task.ConfigureAwait(false);
        OwnedSessionCommandResult result;
        try
        {
            var outcome = await operation.RuntimeInvocation.RunAsync(() => _runtime.AbortRunOwnedCommandAsync(operation.Request, operation.Execution.Token)).ConfigureAwait(false);
            result = outcome switch
            {
                AgentTargetedAbortOutcome.CancellationSignalled => new(OwnedSessionCommandOutcome.Completed,
                    new AgentRunId(operation.Request.ExpectedRunId), "cancellation_signalled"),
                AgentTargetedAbortOutcome.TargetNotActive => new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_not_active"),
                null => new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_target_unavailable"),
                _ => new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_failed"),
            };
        }
        catch (OperationCanceledException failure) when (operation.Execution.IsCancellationRequested)
        {
            RecordFailure(failure, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_failed");
        }
        catch (NotSupportedException failure)
        {
            RecordFailure(failure, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_unsupported");
        }
        catch (Exception ex)
        {
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "abort_run_failed");
        }
        lock (_gate)
        {
            operation.ReleaseDecision.Complete();
            _abortingRuns.Remove(operation.Request.SessionId);
            operation.Receipt.Complete(result);
        }
    }

    // Called only under _gate. The worker cannot run until its record is published and unlocked.
    private void EnsureControl(SendOperation operation)
    {
        operation.CancelRequested = true;
        if (operation.Control is null)
            operation.Control = RunControlAsync(operation);
    }

    private void StartControl(SendOperation operation)
    {
        lock (_gate)
        {
            if (operation.Control is null || operation.CancellationInitiated) return;
            operation.CancellationInitiated = true;
        }
        // CancelAsync marks the token before returning, but runs callbacks asynchronously.
        // The retained control wrapper joins them; admission never runs callbacks under _gate.
        operation.CancellationInvocation.Launch(() => operation.Cancellation = operation.Execution.CancelAsync());
        operation.CancellationStarted.TrySetResult();
        operation.ControlLaunch.TrySetResult();
    }

    private async Task RunSendAsync(SendOperation operation)
    {
        await operation.Launch.Task.ConfigureAwait(false);
        OwnedSessionCommandResult result;
        try
        {
            // A session that runs in the cloud has no conversation here: nothing is prepared, nothing is attached.
            if (await _runtime.IsSessionInCloudAsync(operation.SessionId).ConfigureAwait(false))
                throw new SessionInCloudException(operation.SessionId);
            operation.PreparationInvocation.Launch(() => operation.Preparation = PrepareAsync(operation));
            if (await operation.PreparationInvocation.Outcome.ConfigureAwait(false) is { } preparationFailure) ExceptionDispatchInfo.Throw(preparationFailure);
            var prepared = await operation.Preparation!.ConfigureAwait(false);
            // A send a plugin answered attached nothing: there is no run to abort.
            operation.Attachment.TrySetResult(prepared?.Settled is null ? prepared : null);
            if (prepared is null)
            {
                result = new(OwnedSessionCommandOutcome.Failed, Code: "preparation_failed");
            }
            else if (prepared.Settled is { } settled)
            {
                result = settled;
            }
            else
            {
                bool cancelled;
                lock (_gate) cancelled = operation.CancelRequested;
                if (cancelled)
                {
                    result = new(OwnedSessionCommandOutcome.Cancelled);
                }
                else if (!await _runtime.IsSessionProviderInSpaceAsync(prepared.Session.SessionId).ConfigureAwait(false))
                {
                    // Its provider was taken out of the space of the session: it sends nothing until it switches.
                    result = new(OwnedSessionCommandOutcome.Failed, Code: SessionRuntimeService.ProviderOutsideSpace);
                }
                else
                {
                    // The policy of the session now that it is prepared (the mode a send chooses is saved by then)
                    // decides whether the send is reviewed. A session whose requests are all approved needs no execution,
                    // unless it asks questions; either way its requests follow the mode the session has when they come.
                    SessionPermissionPolicy? policy = _runtime.SessionPermissionModes ? _runtime.GetPermissionPolicy(prepared.Session.SessionId) : null;
                    var reviewed = policy is { } own ? own != SessionPermissionPolicy.Approve || _enableUserInput : operation.ReviewPermissions || _enableUserInput;
                    if (reviewed)
                        operation.PermissionExecution = policy is { } chosen
                            ? await _runtime.Permissions.CreateOwnedExecutionAsync(
                                operation.Receipt.OperationId, prepared.Session.SessionId, operation.Execution.Token, chosen, _enableUserInput).ConfigureAwait(false)
                            : await _runtime.Permissions.CreateOwnedExecutionAsync(
                                operation.Receipt.OperationId, prepared.Session.SessionId, operation.Execution.Token, operation.ReviewPermissions, _enableUserInput).ConfigureAwait(false);
                    if (reviewed && operation.PermissionExecution is null)
                    {
                        result = new(OwnedSessionCommandOutcome.Failed, Code: "permission_unavailable");
                    }
                    else
                    {
                        if (Asks.Enabled) operation.AskExecution = Asks.CreateExecution(operation.Receipt.OperationId, prepared.Session.SessionId,
                            operation.Execution.Token, operation.AskSubmission);
                        var sendOptions = new AgentSendOptions
                        {
                            Input = prepared.Input,
                            AskId = operation.AskSubmission?.AskId,
                            Provenance = operation.Request.Provenance,
                            ModelOverride = prepared.SkillOverride?.ModelId,
                            ReasoningEffortOverride = prepared.SkillOverride?.ReasoningEffort,
                            HasReasoningEffortOverride = prepared.SkillOverride?.HasReasoningEffortOverride == true,
                            ContextSizeOverride = prepared.SkillOverride?.ContextSize,
                            // Without an owned execution, the session's default decision, which follows its mode.
                            OnPermissionRequest = operation.PermissionExecution is null ? _runtime.Permissions.CreateSendDefaultPermissionHandler(policy) : null,
                        };
                        if (SendStarting is { } starting) await starting(operation.SessionId, operation.Execution.Token).ConfigureAwait(false);
                        // What the run does is followed from here: a session on Adaptive is decided at its end.
                        Adaptive.BeginRun(prepared.Session.SessionId, operation.Request.Provenance, operation.Request.Text);
                        operation.SendInvocation.Launch(() => operation.Send = _runtime.SendOwnedCommandAsync(prepared.Session, prepared.Options, sendOptions,
                            operation.PermissionExecution, operation.Execution.Token, operation.AskExecution, operation.AskSubmission));
                        if (await operation.SendInvocation.Outcome.ConfigureAwait(false) is { } sendFailure) ExceptionDispatchInfo.Throw(sendFailure);
                        var runId = await operation.Send!.ConfigureAwait(false);
                        result = new(OwnedSessionCommandOutcome.Completed, runId);
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (operation.Execution.IsCancellationRequested)
        {
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Cancelled);
        }
        catch (Exception ex) when (SessionRuntimeService.FindSessionInUse(ex) is not null)
        {
            // Another process runs the session: nothing was sent.
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: SessionRuntimeService.SessionInUseCode);
        }
        catch (Exception ex) when (SessionRuntimeService.FindInCloud(ex) is not null)
        {
            // The session runs in the cloud: nothing was sent, nothing was attached.
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: SessionRuntimeService.InCloudCode);
        }
        catch (Exception ex)
        {
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "send_failed");
        }
        // Also covers runtime admission failure before its body acquires a handle use.
        try { operation.AskExecution?.Close(); }
        catch (Exception ex)
        {
            RecordFailure(ex, cleanup: true, operation.ReleaseDecision);
            result = new(OwnedSessionCommandOutcome.Failed, Code: "ask_close_failed");
        }
        if (operation.PermissionExecution is { } permission)
        {
            try
            {
                operation.PermissionCloseInvocation.Launch(() => _runtime.Permissions.CloseOwnedExecutionAsync(permission));
                if (await operation.PermissionCloseInvocation.Outcome.ConfigureAwait(false) is { } failure) ExceptionDispatchInfo.Throw(failure);
            }
            catch (Exception ex)
            {
                RecordFailure(ex, cleanup: true, operation.ReleaseDecision);
                result = new(OwnedSessionCommandOutcome.Failed, Code: "permission_close_failed");
            }
        }
        // Also releases a control waiter if setup failed before publishing preparation.
        operation.Attachment.TrySetResult(null);

        Task? control;
        lock (_gate)
        {
            control = operation.Control;
            if (control is null) Release(operation, result);
        }
        if (control is not null)
        {
            // Actual preparation/send tasks have settled; keep the slot until actual control settles too.
            await control.ConfigureAwait(false);
            lock (_gate) Release(operation, result);
        }
        _runtime.OnOwnedSendReleased(operation.SessionId);
    }

    /// <summary>
    /// Whether an attached file is converted to Markdown when it is sent. The rule lives in <see cref="PromptAttachmentInput"/>.
    /// </summary>
    internal static bool NeedsConversion(string mediaType, AgentModelInfo? model)
        => PromptAttachmentInput.NeedsConversion(mediaType, model);

    private async Task<Prepared?> PrepareAsync(SendOperation operation)
    {
        try
        {
            var session = await _runtime.ResolveOwnedSessionAsync(operation.SessionId, CancellationToken.None).ConfigureAwait(false);
            if (session is null || !string.Equals(session.SessionId, operation.SessionId, StringComparison.OrdinalIgnoreCase)) return null;
            var project = string.IsNullOrWhiteSpace(session.ProjectRef) ? null
                : await _projects.GetByIdAsync(session.ProjectRef, CancellationToken.None).ConfigureAwait(false);
            if (operation.Request.References is { } referenceScope)
            {
                project = await ResolveReferenceProjectAsync(referenceScope, operation.Execution.Token).ConfigureAwait(false);
                if (!ReferenceScopeMatches(referenceScope, project) || session.ProjectRef != referenceScope.ProjectId
                    || session.WorkingDirectory != project!.ProjectPath || session.SessionId != operation.SessionId) return null;
            }
            var selection = operation.Request.Selection;
            // An image needs a model that reads images; a file is given to any model in a form it reads.
            var hasImages = operation.Request.Images?.Any(OwnedPromptImages.IsImage) == true;
            // A session on Adaptive: CodeAlta chooses the model of a turn the user starts (not of a prompt the host sends),
            // when its provider offers it; a prompt with images keeps the model chosen for them.
            if (operation.Request.Provenance is null && operation.Request.Images is not { Count: > 0 }
                && operation.Request.Attachments?.Any(static item => item is AgentInputItem.LocalImage) != true
                && await Adaptive.ChooseTurnSelectionAsync(session, selection, project is null ? null : WorkFolder(session, project),
                    operation.Execution.Token).ConfigureAwait(false) is { } adaptive && adaptive != selection)
            {
                var offered = await GetSelectionChoicesCoreAsync(operation.SessionId, CancellationToken.None, observedOnly: false).ConfigureAwait(false);
                if (offered is not null && IsValidSelection(offered, adaptive)) selection = adaptive;
            }
            if (selection is not null)
            {
                var choices = await GetSelectionChoicesCoreAsync(operation.SessionId, CancellationToken.None,
                    observedOnly: hasImages).ConfigureAwait(false);
                if (choices is null || !IsValidSelection(choices, selection))
                    throw new ArgumentException("The selected session configuration is no longer available.");
            }
            AgentModelInfo? imageModel = null;
            if (operation.Request.Images is { Count: > 0 })
            {
                imageModel = ObservedImageModels?.Invoke(new ModelProviderId(session.ResolvedProviderKey))
                    .SingleOrDefault(model => model.Id == selection!.ModelId);
                if (selection?.ProviderKey != session.ResolvedProviderKey || hasImages && AgentImageInputCapability.Read(imageModel) != true)
                    throw new ArgumentException("Image input capability is unknown, unsupported, or no longer available.");
                if (project is { Archived: true } || (!string.IsNullOrWhiteSpace(session.ProjectRef)
                    && (project is null || operation.Request.References is null)))
                    throw new ArgumentException("Image Send requires the exact current project scope.");
            }
            // A selection without a model keeps the model the session already runs with. A send never leaves
            // without a model while its provider lists one: a session that has none starts with the provider's.
            var keepsSessionModel = selection is { ModelId: null }
                && string.Equals(selection.ProviderKey, session.ResolvedProviderKey, StringComparison.Ordinal);
            if (selection is not null && !keepsSessionModel && !string.Equals(selection.ModelId, session.ModelId, StringComparison.OrdinalIgnoreCase))
                await _runtime.ClearRemovedSessionTierAsync(session.SessionId, operation.Execution.Token).ConfigureAwait(false);
            var (modelId, effort) = await CompleteModelAsync(session.ResolvedProviderKey,
                selection is null || keepsSessionModel ? session.ModelId : selection.ModelId,
                selection is null || keepsSessionModel ? session.ReasoningEffort : selection.ReasoningEffort,
                observedOnly: hasImages).ConfigureAwait(false);
            var policy = SessionExecutionPolicy.CaptureSession(
                session, project, _catalog.GlobalRoot, default, modelId, effort,
                selection?.AgentPromptId ?? session.AgentPromptId);
            // The tools a space limits follow the space of the session as it is at this send.
            var spaces = SessionTools is null ? null : await _runtime.GetSpaceFilterAsync(session.SpaceId, project, operation.Execution.Token).ConfigureAwait(false);
            // The options as they are at this send: a change since the last one gives other tools, and the session is
            // attached again with the instructions they decide.
            session.Options = AgentSessionOptions.Stored(await _runtime.GetSessionOptionsAsync(session.SessionId, operation.Execution.Token).ConfigureAwait(false));
            var workspace = project is null ? null : WorkFolder(session, project);
            var options = SessionExecutionPolicy.BuildOptions(
                policy, ToolsFor(session.SessionId, project, workspace ?? _catalog.GlobalRoot, session.ResolvedProviderKey, modelId,
                    session.Options, spaces),
                _runtime.Permissions.OwnedDefaultPermissionHandler,
                _runtime.Permissions.OwnedDefaultUserInputHandler,
                permissionMode: null, sessionOptions: null, memoryMode: null, workspaceDirectory: workspace);
            // The space decides which plugins apply to the session.
            var spaceId = Plugins is null ? null
                : (await _runtime.ResolveSpaceAsync(session.SpaceId, project, operation.Execution.Token).ConfigureAwait(false)).Id;
            // The plugins see the prompt as it was typed, before its references are resolved; one that answers it itself
            // settles the send here, before anything is saved or sent.
            // A policy of the organization that must be read again at each start, and was not, lets no session run: the
            // send is settled with why, before anything is saved or sent.
            if (_runtime.ManagedPolicies.Current.SendRefusal is { } refusal)
                return new Prepared(session, options, new AgentInput([]), new(OwnedSessionCommandOutcome.Cancelled, Code: ManagedPolicyRefusedCode) { Message = refusal });
            var prompt = await SubmitPromptAsync(operation, session, options, spaceId).ConfigureAwait(false);
            if (prompt.Settled is not null) return new Prepared(session, options, new AgentInput([]), prompt.Settled);
            var input = AgentInput.Text(prompt.Text);
            // Once per admitted original, before any provider creation. Replays retain the
            // original receipt/work and never resolve mutable filesystem metadata again.
            if (operation.Request.References is not null)
                input = _references.Resolve(prompt.Text, WorkFolder(session, project!), operation.Execution.Token);
            SkillModelOverrideResult? skillOverride = null;
            if (operation.Request.Skills)
            {
                var (skillNotes, activatedSkills) = await _runtime.ResolvePromptSkillActivationsAsync(session, prompt.Text, operation.Execution.Token).ConfigureAwait(false);
                if (skillNotes.Count > 0)
                {
                    input = new AgentInput([.. skillNotes, .. input.Items]);
                }

                if (activatedSkills.Count > 0)
                {
                    skillOverride = await _runtime.ResolveSkillOverridesAsync(
                        session,
                        activatedSkills,
                        modelId,
                        effort,
                        requiresImageInput: hasImages,
                        operation.Execution.Token).ConfigureAwait(false);
                    if (skillOverride.Warnings.Count > 0)
                    {
                        await _runtime.AppendSkillOverrideWarningsAsync(session, skillOverride.Warnings, operation.Execution.Token).ConfigureAwait(false);
                    }
                }
            }
            // Preserve exact empty request identity without inventing a textual provider prompt.
            if (prompt.Text.Length == 0) input = new AgentInput([]);
            if (prompt.Attachments is { Count: > 0 } attached) input = new AgentInput([.. input.Items, .. attached]);
            if (prompt.Images is { Count: > 0 } images)
            {
                var items = new List<AgentInputItem>(input.Items);
                // The PDFs of a confidential session go as their text, which is pseudonymized: they are converted whatever the model reads.
                var confidential = await _runtime.IsConfidentialAsync(session, operation.Execution.Token).ConfigureAwait(false);
                var attachmentModel = string.IsNullOrWhiteSpace(skillOverride?.ModelId)
                    ? imageModel
                    : skillOverride.ResolvedModelInfo;
                items.AddRange(await PromptAttachmentInput.SaveAsync(session, _catalog, images, operation.Receipt.OperationId.ToString("N"),
                    attachmentModel, Documents, confidential, operation.Execution.Token).ConfigureAwait(false));
                input = new AgentInput(items);
            }
            if (Plugins is not null)
            {
                // Contacts the MCP servers the session activated, so it follows the send's cancellation.
                var augmented = await Plugins.AugmentRunAsync(options, input, session.ProjectRef, session.SessionId, spaceId, prompt.Contributions,
                    skillOverride?.ModelId, operation.Execution.Token).ConfigureAwait(false);
                if (augmented.CancelReason is not null) throw new InvalidOperationException("A plugin cancelled the run: " + augmented.CancelReason);
                (options, input) = (augmented.ExecutionOptions, augmented.Input);
            }
            // The page recognizes the recorded message of its Send by this identity, not by its text, which the
            // references, the attachments and the plugins change.
            input = input with { ClientRequestId = operation.Request.ClientRequestId };
            // The mode is the session's until a send chooses another. It is given to the attachment, which keeps running.
            if (selection?.PermissionMode is { } chosen)
            {
                var permissionMode = chosen == OwnedSessionSelection.ProviderPermissionMode ? null : chosen;
                if (!string.Equals(permissionMode, session.PermissionMode, StringComparison.Ordinal))
                    await _runtime.SetOwnedPermissionModeAsync(session, permissionMode).ConfigureAwait(false);
            }
            if (selection is null)
                await _runtime.EnsureOwnedCoordinatorSessionAsync(session, options).ConfigureAwait(false);
            else
                await _runtime.EnsureOwnedCoordinatorSessionAsync(session, options, useExplicitPrompt: true).ConfigureAwait(false);
            return new Prepared(session, options, input, SkillOverride: skillOverride);
        }
        catch (OperationCanceledException) when ((operation.Request.References is not null || operation.Request.Skills || operation.Request.Images is { Count: > 0 } || Plugins is not null)
            && operation.Execution.IsCancellationRequested) { throw; }
        // A session another process holds, or that moved to another machine, is refused as such by the send.
        catch (Exception ex) when (SessionRuntimeService.FindSessionInUse(ex) is null)
        {
            RecordFailure(ex, cleanup: false, operation.ReleaseDecision);
            return null;
        }
    }

    private async Task RunControlAsync(SendOperation operation)
    {
        await operation.ControlLaunch.Task.ConfigureAwait(false);
        // A preparation that waits for the confirmation of a secret goes on at once without it: the abort below waits for it.
        _runtime.StopSecretWaits(operation.SessionId);
        var failed = operation.CancellationFailed;
        var attached = false;

        try
        {
            // StartControl already initiated source cancellation independently. Close this exact
            // operation before preparation/provider/cancellation joins, including provider None tokens.
            if (operation.ReviewPermissions || _enableUserInput)
                operation.PermissionInvalidationInvocation.Launch(() => _runtime.Permissions.InvalidateOwnedOperationAsync(operation.Receipt.OperationId));
        }
        catch (Exception ex)
        {
            failed = true;
            RecordFailure(ex, cleanup: true, operation.ReleaseDecision);
        }
        try
        {
            attached = await operation.Attachment.Task.ConfigureAwait(false) is not null;
            if (attached)
            {
                // Do not wait cancellation callbacks before making the real abort route available.
                operation.AbortInvocation.Launch(() => _runtime.AbortIfAttachedAsync(operation.SessionId, CancellationToken.None));
                if (await operation.AbortInvocation.Outcome.ConfigureAwait(false) is { } failure) ExceptionDispatchInfo.Throw(failure);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            RecordFailure(ex, cleanup: true, operation.ReleaseDecision);
        }
        try
        {
            if (operation.ReviewPermissions || _enableUserInput)
            {
                if (await operation.PermissionInvalidationInvocation.Outcome.ConfigureAwait(false) is { } permissionFailure)
                {
                    failed = true;
                    RecordFailure(permissionFailure, cleanup: true, operation.ReleaseDecision);
                }
            }
            if (await operation.CancellationInvocation.Outcome.ConfigureAwait(false) is { } failure)
            {
                if (operation.CancellationInvocation.Original is null)
                    throw new AgentDependencyRetentionException("send command", "cancellation launch", [failure], operation);
                ExceptionDispatchInfo.Throw(failure);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            RecordFailure(ex, cleanup: true, operation.ReleaseDecision);
        }
        var result = new OwnedSessionCommandResult(
            failed ? OwnedSessionCommandOutcome.Failed : OwnedSessionCommandOutcome.Completed,
            Code: failed ? "control_failed" : attached ? null : "not_attached");
        lock (_gate)
        {
            operation.ControlResult = result;
            foreach (var receipt in operation.AbortReceipts) receipt.Complete(result);
        }
    }

    // _gate owns slot release, receipt state and admission; no provider code runs here.
    private void Release(SendOperation operation, OwnedSessionCommandResult result)
    {
        operation.ReleaseDecision.Complete();
        operation.Released = operation.ReleaseDecision.Released;
        _active.Remove(operation.SessionId);
        operation.Receipt.Complete(result);
        // Its session may have settled with it. Under _gate: the signal only completes a task, whose waiters run elsewhere.
        _runtime.PulseSettlement();
    }

    private void RecordFailure(Exception failure, bool cleanup, DependencyReleaseDecision? decision = null)
    {
        lock (_gate)
        {
            decision?.Observe(failure);
            if (cleanup) _cleanupFailures.Add(failure);
            if (OwnedProviderEventForwarding.HasRetention(failure))
            {
                _retained = true;
                if (!cleanup) _cleanupFailures.Add(failure);
            }
        }
    }

    // Actual work completion is distinct from permission to release its source and admission slot.
    internal sealed class DependencyReleaseDecision
    {
        internal bool Active { get; private set; } = true;
        internal bool Retained { get; private set; }
        internal bool Released => !Active && !Retained;
        internal List<Exception> Failures { get; } = [];
        internal void Observe(Exception failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            Failures.Add(failure);
            Retained |= OwnedProviderEventForwarding.HasRetention(failure);
        }
        internal void Complete() => Active = false;
    }

    internal sealed class OriginalInvocation
    {
        private readonly TaskCompletionSource _launched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;
        internal OriginalInvocation() => Outcome = ObserveAsync();
        internal Task? Original { get; private set; }
        internal Task<Exception?> Outcome { get; }
        internal Exception? AwaitedFailure { get; private set; }
        internal AggregateException? OriginalFaults { get; private set; }
        internal object? Invocation { get; private set; }
        internal async Task<T> RunAsync<T>(Func<Task<T>> invoke)
        {
            Task<T>? original = null;
            Launch(() => original = invoke());
            if (await Outcome.ConfigureAwait(false) is { } failure) ExceptionDispatchInfo.Throw(failure);
            return await original!.ConfigureAwait(false);
        }
        internal void Launch(Func<Task> invoke)
        {
            ArgumentNullException.ThrowIfNull(invoke);
            if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Invocation already launched.");
            Invocation = invoke;
            try
            {
                Original = invoke() ?? throw new InvalidOperationException("Invocation returned no original.");
                _launched.TrySetResult();
            }
            catch (Exception failure) { _launched.TrySetException(failure); }
        }
        private async Task<Exception?> ObserveAsync()
        {
            try
            {
                await _launched.Task.ConfigureAwait(false);
                await Original!.ConfigureAwait(false);
                return null;
            }
            catch (Exception failure)
            {
                AwaitedFailure = failure;
                OriginalFaults = Original?.Exception;
                return OriginalFaults is { InnerExceptions.Count: > 1 } ? OriginalFaults : failure;
            }
        }
    }

    /// <summary>Closes admission, signals every owned operation, and joins all original work without disposing dependencies.</summary>
    /// <remarks>Repeated calls share one task. Noncooperative preparation can keep disposal pending indefinitely.</remarks>
    /// <exception cref="Exception">One control or cleanup operation failed, after all work was joined.</exception>
    /// <exception cref="AggregateException">Multiple control or cleanup operations failed, after all work was joined.</exception>
    public ValueTask DisposeAsync()
    {
        SendOperation[] operations;
        SteerOperation[] steers;
        CompactOperation[] compacts;
        AbortRunOperation[] abortRuns;
        Task<string>? deleteWork;
        TaskCompletionSource launch;
        Task disposal;
        lock (_gate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _closed = true;
            CancelScheduledSwitches();
            operations = [.. _operations.Values];
            steers = [.. _steers];
            compacts = [.. _compacts];
            abortRuns = [.. _abortRuns];
            deleteWork = _deleteWork;
            foreach (var operation in operations)
                if (!operation.Released) EnsureControl(operation);
            launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = DisposeCoreAsync(operations, steers, compacts, abortRuns, deleteWork, launch.Task);
            disposal = _disposeTask;
            // Stops any folder traversal still feeding the reference index; it completes synchronously.
            _ = _indexedReferences?.DisposeAsync().AsTask();
        }
        // A fallback that waits stops waiting and lets its failure through.
        _ = Fallback.CloseAsync();
        _ = Adaptive.CloseAsync();
        // Release every control before joining any of them. No cancellation callback runs under _gate.
        try { Asks.CloseAdmission(); }
        catch (Exception failure)
        {
            RecordFailure(new AgentDependencyRetentionException("command owner", "ask admission closure", [failure], this), cleanup: true);
        }
        foreach (var operation in operations) StartControl(operation);
        foreach (var steer in steers)
        {
            // Start every independent cancellation before any dependent join. No callbacks under _gate.
            steer.CancellationInvocation.Launch(() => steer.Cancellation = steer.Execution.CancelAsync());
        }
        foreach (var compact in compacts)
        {
            compact.CancellationInvocation.Launch(() => compact.Cancellation = compact.Execution.CancelAsync());
        }
        foreach (var abortRun in abortRuns)
        {
            abortRun.CancellationInvocation.Launch(() => abortRun.Cancellation = abortRun.Execution.CancelAsync());
        }
        launch.TrySetResult();
        return new(disposal);
    }

    private async Task ObserveCancellationAsync(OriginalInvocation invocation, DependencyReleaseDecision decision)
    {
        if (await invocation.Outcome.ConfigureAwait(false) is not { } failure) return;
        RecordFailure(invocation.Original is null
            ? new AgentDependencyRetentionException("command owner", "cancellation launch", [failure], this)
            : failure, cleanup: true, decision);
    }

    private async Task DisposeCoreAsync(SendOperation[] operations, SteerOperation[] steers, CompactOperation[] compacts,
        AbortRunOperation[] abortRuns, Task<string>? deleteWork, Task launch)
    {
        await launch.ConfigureAwait(false);
        if (deleteWork is not null) await deleteWork.ConfigureAwait(false);
        if (_permissionsUsed || _enableUserInput)
        {
            _permissionShutdown.Launch(() => _runtime.Permissions.CloseOwnedAdmissionAsync());
            if (await _permissionShutdown.Outcome.ConfigureAwait(false) is { } failure)
                RecordFailure(_permissionShutdown.Original is null
                    ? new AgentDependencyRetentionException("command owner", "permission shutdown launch", [failure], this) : failure, cleanup: true);
        }
        foreach (var operation in operations)
        {
            if (operation.Control is not null)
                await operation.CancellationStarted.Task.ConfigureAwait(false);
        }
        foreach (var operation in operations)
        {
            try { await operation.Work.ConfigureAwait(false); }
            catch (Exception ex) { RecordFailure(ex, cleanup: true); }
            if (operation.Control is { } control)
            {
                try { await control.ConfigureAwait(false); }
                catch (Exception ex) { RecordFailure(ex, cleanup: true); }
            }
        }
        foreach (var steer in steers)
        {
            try { await steer.Work.ConfigureAwait(false); }
            catch (Exception ex) { RecordFailure(ex, cleanup: true); }
            await ObserveCancellationAsync(steer.CancellationInvocation, steer.ReleaseDecision).ConfigureAwait(false);
        }
        foreach (var compact in compacts)
        {
            try { await compact.Work.ConfigureAwait(false); }
            catch (Exception ex) { RecordFailure(ex, cleanup: true); }
            await ObserveCancellationAsync(compact.CancellationInvocation, compact.ReleaseDecision).ConfigureAwait(false);
        }
        foreach (var abortRun in abortRuns)
        {
            try { await abortRun.Work.ConfigureAwait(false); }
            catch (Exception ex) { RecordFailure(ex, cleanup: true); }
            await ObserveCancellationAsync(abortRun.CancellationInvocation, abortRun.ReleaseDecision).ConfigureAwait(false);
        }
        _askDrain.Launch(Asks.DrainAsync);
        if (await _askDrain.Outcome.ConfigureAwait(false) is { } askFailure)
            RecordFailure(_askDrain.Original is null
                ? new AgentDependencyRetentionException("command owner", "ask drainage launch", [askFailure], this) : askFailure, cleanup: true);
        // All real work and independent controls have settled. Only now is release eligibility stable:
        // a later operation's retained marker must not arrive after an earlier dependent source release.
        bool retained;
        lock (_gate) retained = _retained;
        if (!retained)
        {
            foreach (var source in operations.Select(static operation => operation.Execution)
                .Concat(steers.Select(static operation => operation.Execution))
                .Concat(compacts.Select(static operation => operation.Execution))
                .Concat(abortRuns.Select(static operation => operation.Execution)))
            {
                try { source.Dispose(); }
                catch (Exception failure)
                {
                    RecordFailure(new AgentDependencyRetentionException("command owner", "source release", [failure], this), cleanup: true);
                    break;
                }
            }
        }
        Exception[] failures;
        lock (_gate) failures = [.. _cleanupFailures];
        lock (_gate) retained = _retained;
        if (retained) throw new AgentDependencyRetentionException("command owner", "retained terminal operations", failures, this);
        if (failures.Length == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Length > 1) throw new AggregateException(failures);
    }

    // Release is the decision of the work of the command; null for a control of the work of another command.
    private sealed record ReceiptEntry(OwnedSessionCommandReceipt Receipt, OwnedTextSendRequest? Send = null, OwnedAbortRequest? Abort = null,
        OwnedTextSteerRequest? Steer = null, OwnedCompactRequest? Compact = null, OwnedAbortRunRequest? AbortRun = null,
        OwnedAskSubmission? Ask = null,
        DependencyReleaseDecision? Release = null);
    // Settled is the result of a send a plugin answered itself (PluginHandledCode, PluginCancelledCode): nothing is sent.
    private sealed record Prepared(SessionViewDescriptor Session, SessionExecutionOptions Options, AgentInput Input, OwnedSessionCommandResult? Settled = null,
        SkillModelOverrideResult? SkillOverride = null);

    private sealed class AbortRunOperation(OwnedAbortRunRequest request, OwnedSessionCommandReceipt receipt)
    {
        internal DependencyReleaseDecision ReleaseDecision { get; } = new();
        internal OriginalInvocation RuntimeInvocation { get; } = new();
        internal OriginalInvocation CancellationInvocation { get; } = new();
        internal OwnedAbortRunRequest Request { get; } = request;
        internal OwnedSessionCommandReceipt Receipt { get; } = receipt;
        internal CancellationTokenSource Execution { get; } = new();
        internal TaskCompletionSource Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; set; } = Task.CompletedTask;
        internal Task? Cancellation { get; set; }
    }

    private sealed class CompactOperation(OwnedCompactRequest request, OwnedSessionCommandReceipt receipt)
    {
        internal DependencyReleaseDecision ReleaseDecision { get; } = new();
        internal OriginalInvocation RuntimeInvocation { get; } = new();
        internal OriginalInvocation CancellationInvocation { get; } = new();
        internal OwnedCompactRequest Request { get; } = request;
        internal OwnedSessionCommandReceipt Receipt { get; } = receipt;
        internal CancellationTokenSource Execution { get; } = new();
        internal TaskCompletionSource Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; set; } = Task.CompletedTask;
        internal Task? Cancellation { get; set; }
    }

    private sealed class SteerOperation(OwnedTextSteerRequest request, OwnedSessionCommandReceipt receipt)
    {
        internal DependencyReleaseDecision ReleaseDecision { get; } = new();
        internal OriginalInvocation RuntimeInvocation { get; } = new();
        internal OriginalInvocation CancellationInvocation { get; } = new();
        internal OwnedTextSteerRequest Request { get; } = request;
        internal OwnedSessionCommandReceipt Receipt { get; } = receipt;
        internal CancellationTokenSource Execution { get; } = new();
        internal TaskCompletionSource Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; set; } = Task.CompletedTask;
        internal Task? Cancellation { get; set; }
    }

    private sealed class SendOperation(OwnedTextSendRequest request, OwnedSessionCommandReceipt receipt)
    {
        internal DependencyReleaseDecision ReleaseDecision { get; } = new();
        internal OriginalInvocation PreparationInvocation { get; } = new();
        internal OriginalInvocation SendInvocation { get; } = new();
        internal OriginalInvocation PermissionCloseInvocation { get; } = new();
        internal OriginalInvocation PermissionInvalidationInvocation { get; } = new();
        internal OriginalInvocation AbortInvocation { get; } = new();
        internal OriginalInvocation CancellationInvocation { get; } = new();
        internal OwnedTextSendRequest Request { get; } = request;
        internal OwnedSessionCommandReceipt Receipt { get; } = receipt;
        internal string SessionId => Request.SessionId;
        internal CancellationTokenSource Execution { get; } = new();
        internal TaskCompletionSource Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ControlLaunch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Prepared?> Attachment { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Work { get; set; } = Task.CompletedTask;
        internal Task<Prepared?>? Preparation { get; set; }
        internal Task<AgentRunId>? Send { get; set; }
        internal SessionPermissionService.OwnedPermissionExecution? PermissionExecution { get; set; }
        internal OwnedSessionAskExecution? AskExecution { get; set; }
        internal OwnedAskSubmission? AskSubmission { get; init; }

        /// <summary>Whether this send runs under explicit permission review, as its admission decided.</summary>
        internal bool ReviewPermissions { get; init; }
        internal Task? Control { get; set; }
        internal Task? Cancellation { get; set; }
        internal bool CancelRequested { get; set; }
        internal bool CancellationInitiated { get; set; }
        internal bool CancellationFailed { get; set; }
        internal bool Released { get; set; }
        internal List<OwnedSessionCommandReceipt> AbortReceipts { get; } = [];
        internal OwnedSessionCommandResult? ControlResult { get; set; }
    }
}
