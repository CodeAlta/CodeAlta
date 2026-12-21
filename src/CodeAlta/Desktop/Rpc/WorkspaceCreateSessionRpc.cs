using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

internal sealed partial class WorkspaceService
{
    private readonly ModelProviderRegistry? _sessionProviders;
    // The provider of a session that names none: the default of the configuration, as the page shows it.
    private readonly DesktopDefaultProvider? _defaultProvider;
    // Project, provider, title, the space of the session, its permission mode, options, optional agent prompt id, kind, and memory mode.
    private readonly Func<ProjectDescriptor?, ModelProviderDescriptor, string?, string?, string?, CodeAlta.Agent.AgentSessionOptions?, string?, string?, string?, Task<SessionViewDescriptor>>? _createSession;
    // The spaces a new session can be created in: the one the page shows, which it names.
    private readonly SpaceCatalog? _sessionSpaces;
    // A session that works in a worktree: the worktree is created first, and removed again when no session comes of it.
    private readonly GitWorktreeService? _worktrees;
    private readonly Func<ProjectDescriptor, ModelProviderDescriptor, string?, string, string?, string?, CodeAlta.Agent.AgentSessionOptions?, string?, string?, string?, Task<SessionViewDescriptor>>? _createInWorktree;
    // The permission modes a new session of a provider can be given; null where the host has no command owner.
    private readonly Func<string, OwnedPermissionModeChoices>? _newSessionPermissionModes;
    private readonly Func<OwnedProjectReferenceScope?, string?, string?, CancellationToken, Task<OwnedDraftPrompts?>>? _draftPrompts;
    private readonly Func<string, string?, string, string, Task<bool>>? _renameSession;
    private readonly Func<string, string?, string, string, Task<string>>? _deleteSession;
    private readonly Func<string, string, string, string, string, Task<OwnedSessionMoveResult>>? _moveSession;
    // One instance monitor makes catalog-affecting admission atomic. Workers keep
    // their own original tasks; no monitor is held over awaited work.
    private object _sessionGate => _importGate;
    private Task<WorkspaceCreateSessionResponse>? _sessionWork;
    // The outcome of the last admitted creations, by the identifier the page gave them: a page that lost the answer
    // (it waited too long, or its call failed) asks for it again instead of guessing. Guarded by _sessionGate.
    private readonly Dictionary<string, SessionCreation> _sessionOutcomes = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOutcomeOrder = new();
    private const int KeptSessionOutcomes = 32;
    private Task<WorkspaceRenameSessionResponse>? _renameWork;
    private Task<WorkspaceDeleteSessionResponse>? _deleteWork;
    private Task<WorkspaceMoveSessionResponse>? _moveWork;
    private bool _sessionsClosed;

    internal WorkspaceService(CodeAltaHost host, string epoch, GitWorktreeService? worktrees = null)
        : this(new SessionHostRegistry(new LocalSessionHost(host)), host, epoch, worktrees) { }

    /// <summary>
    /// Creates the service of the window over the hosts of the sessions: the list, the history windows and the creation
    /// of sessions go through them; the catalog commands (rename, delete, move, archive, fork, import) still go to the
    /// host of this process.
    /// </summary>
    /// <param name="hosts">The hosts of the sessions.</param>
    /// <param name="host">The host of this process.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="worktrees">The git worktrees new sessions can work in, or null.</param>
    /// <param name="locations">
    /// The repositories of the projects of this computer, which put a session of a paired machine under the project of the
    /// same repository; null to match the projects of the machines by id and name only.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="hosts"/> or <paramref name="host"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is not a canonical epoch.</exception>
    internal WorkspaceService(SessionHostRegistry hosts, CodeAltaHost host, string epoch, GitWorktreeService? worktrees = null,
        CodeAlta.Catalog.SessionMoves.RepositoryLocationCache? locations = null)
        : this(host.WorkspaceReads, host.ProjectCatalog, epoch)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        // The list of the host of this process, with the sessions the paired machines last listed.
        var local = hosts.Local;
        _readAllSessions = local.ReadSnapshotAsync;
        _remoteHosts = () => [.. hosts.Remotes.OfType<CodeAlta.Desktop.Fleet.RemoteSessionHost>()];
        var projected = ProjectedSnapshot(local.ReadSnapshotAsync, token => host.SpaceCatalog.LoadAsync(token));
        // A session this process gave to a paired machine (a move) gives its row to the one that machine lists.
        Func<string, bool> movedAway = id => host.RuntimeService.Relinquishments.Read(id) is { IsRelinquished: true };
        var privacy = _privacy!;
        var cards = new WorkspaceArtifactCards(host.Artifacts.GetTypes);
        _read = async (wanted, token) =>
        {
            var snapshot = WithArtifactCards(WithPrivacy(await projected(wanted, token).ConfigureAwait(false), privacy), cards.Of);
            CodeAlta.Desktop.Fleet.RemoteSessionHost[] remotes = [.. hosts.Remotes.OfType<CodeAlta.Desktop.Fleet.RemoteSessionHost>()];
            if (remotes.Length == 0) return snapshot;
            // A remote session goes under the project of this catalog in the same repository: the repositories of the
            // projects here are read when a machine lists sessions in projects that name theirs.
            var located = locations is null ? static _ => null
                : await ReadLocalLocationsAsync(snapshot, remotes, locations, token).ConfigureAwait(false);
            return WithRemoteSessions(snapshot, remotes, located, movedAway);
        };
        // A history window is read from the host of its session; its cursor goes back to that host only.
        _readHistory = (sessionId, cursor, token) => hosts.Resolve(sessionId).ReadHistoryPageAsync(sessionId, cursor, token);
        _readHistoryTail = (sessionId, cursor, token) => hosts.Resolve(sessionId).ReadHistoryTailPageAsync(sessionId, cursor, token);
        _readTimeline = (sessionId, cursor, token) => hosts.Resolve(sessionId).ReadTimelinePageAsync(sessionId, cursor, token);
        _readTimelineTail = (sessionId, stamp, token) => hosts.Resolve(sessionId).ReadTimelineTailAsync(sessionId, stamp, token);
        _readHistorySource = (revision, start, end, offset, token) => hosts.Resolve(revision.SessionId).ReadHistorySourceAsync(revision, start, end, offset, token);
        _sessionProviders = host.ModelProviderRegistry;
        _defaultProvider = new(host.CatalogOptions);
        ListsClaudeCodeConversations = new CodeAltaConfigStore(host.CatalogOptions).LoadGlobalClaudeCodeConversations;
        // A new session is created on the host of this process, the only one the page creates sessions on for now.
        _createSession = (project, provider, title, space, mode, options, agentPromptId, kind, memoryMode) => local.CreateSessionAsync(project, provider, title, null, space, mode, options, agentPromptId, kind, memoryMode);
        _sessionSpaces = host.SpaceCatalog;
        _worktrees = worktrees;
        _createInWorktree = (project, provider, title, folder, space, mode, options, agentPromptId, kind, memoryMode) => local.CreateSessionAsync(project, provider, title, folder, space, mode, options, agentPromptId, kind, memoryMode);
        _newSessionPermissionModes = local.GetNewSessionPermissionModes;
        _draftPrompts = local.GetDraftPromptsAsync;
        _renameSession = host.Commands.RenameSessionAsync;
        _deleteSession = host.Commands.DeleteCatalogSessionAsync;
        _sessionsAtWork = host.Commands.ReadSessionsAtWorkAsync;
        _sessionsAtWorkFromMetadata = host.Commands.ReadSessionsAtWorkAsync;
        _deleteSessionTree = host.Commands.DeleteCatalogSessionTreeAsync;
        _deleteProject = host.Commands.DeleteCatalogProjectAsync;
        _readTurns = host.Commands.ReadSessionTurnsAsync;
        _readRecord = host.WorkspaceReads.ReadHistoryRecordAsync;
        _forkSession = host.Commands.ForkSessionAsync;
        _rewindSession = host.Commands.RewindSessionAsync;
        _moveSession = host.Commands.MoveSessionAsync;
        _switchFolder = host.Commands.SwitchWorkFolderAsync;
        _moveToSpace = host.Commands.MoveSessionToSpaceAsync;
        _archiveSession = host.Commands.SetSessionArchivedAsync;
        _listExternalConversations = host.Commands.ListExternalConversationsAsync;
        _importExternalConversation = host.Commands.ImportExternalConversationAsync;
        _describeExternalConversation = host.Commands.DescribeExternalConversationAsync;
        _previewExternalConversation = host.Commands.PreviewExternalConversationAsync;
        _listAllExternalConversations = host.Commands.ListAllExternalConversationsAsync;
    }

    // Only catalogs: this read does not initialize a provider, create a session or confer send authority.
    [NeoRpcMethod("draftPrompts")]
    public async Task<WorkspaceDraftPromptsResponse> DraftPromptsAsync(WorkspaceDraftPromptsRequest request, CancellationToken cancellationToken)
    {
        WorkspaceDraftPromptsResponse Reply(string status, OwnedDraftPrompts? drafts = null)
            => new(status, _importEpoch, request?.ProjectId, request?.ProjectPath,
                drafts?.Prompts.Select(p => new SessionPromptChoice(p.Id, p.Name)).ToArray() ?? [])
            {
                DefaultPromptId = drafts?.DefaultPromptId,
            };
        if (_draftPrompts is null || _importEpoch is null) return Reply("unconfigured");
        if (request is null || !ValidEpoch(request.ExpectedHostEpoch)
            || (request.ProjectId is null) != (request.ProjectPath is null)
            || request.ProjectId is not null && (!ValidScopeValue(request.ProjectId, 256) || !ValidScopeValue(request.ProjectPath, 4096))
            || !ValidSessionKind(request.SessionKind) || request.SpaceId is not null && !SpaceDescriptor.IsValidId(request.SpaceId))
            return Reply("invalid_scope");
        if (request.ExpectedHostEpoch != _importEpoch) return Reply("stale_epoch");
        try
        {
            var drafts = await _draftPrompts(request.ProjectId is null ? null : new(request.ProjectId, request.ProjectPath!), request.SpaceId, request.SessionKind, cancellationToken).ConfigureAwait(false);
            return Reply(drafts is null ? "unavailable" : "ok", drafts);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return Reply("read_failed"); }
    }

    internal WorkspaceService(CodeAlta.Orchestration.Runtime.OwnedSessionWorkspace reads, ProjectCatalog catalog, string epoch,
        ModelProviderRegistry providers, Func<ProjectDescriptor?, ModelProviderDescriptor, string?, Task<SessionViewDescriptor>> createSession)
        : this(reads, catalog, epoch, providers, (project, provider, title, _) => createSession(project, provider, title))
    {
        ArgumentNullException.ThrowIfNull(createSession);
    }

    internal WorkspaceService(CodeAlta.Orchestration.Runtime.OwnedSessionWorkspace reads, ProjectCatalog catalog, string epoch,
        ModelProviderRegistry providers, Func<ProjectDescriptor?, ModelProviderDescriptor, string?, string?, Task<SessionViewDescriptor>> createSession)
        : this(reads, catalog, epoch)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(createSession);
        _sessionProviders = providers;
        _createSession = (project, provider, title, space, _, _, _, _, _) => createSession(project, provider, title, space);
        _sessionSpaces = new SpaceCatalog(catalog);
    }

    /// <summary>
    /// Reads the permission modes a new session of a provider can be created with, and the one it runs in when it is
    /// given none, as the composer of an existing session of that provider offers them. Nothing is started.
    /// </summary>
    /// <param name="request">The expected host epoch and the provider the composer of the new session names.</param>
    /// <returns>The modes and the default one; no mode where the provider offers none, or a refusal of the request.</returns>
    [NeoRpcMethod("draftPermissionModes")]
    public WorkspaceDraftPermissionModesResponse DraftPermissionModes(WorkspaceDraftPermissionModesRequest request)
    {
        WorkspaceDraftPermissionModesResponse Reply(string status, OwnedPermissionModeChoices? choices = null)
            => new(status, _importEpoch, request?.ProviderId, choices?.Modes.Select(mode => new SessionPermissionModeChoice(mode)).ToArray() ?? [], choices?.DefaultMode);
        if (_newSessionPermissionModes is null || _sessionProviders is null || _importEpoch is null) return Reply("unconfigured");
        if (request is null || !ValidEpoch(request.ExpectedHostEpoch) || !ValidScopeValue(request.ProviderId, 256)) return Reply("invalid_scope");
        if (request.ExpectedHostEpoch != _importEpoch) return Reply("stale_epoch");
        if (!_sessionProviders.TryGetProvider(new ModelProviderId(request.ProviderId), out var provider) || !provider.IsEnabled) return Reply("provider_unavailable");
        try { return Reply("ok", _newSessionPermissionModes(provider.ProviderId.Value)); }
        catch (ObjectDisposedException) { return Reply("closed"); }
    }

    /// <summary>Creates an owned global or exact-catalog-project session; never accepts a renderer-supplied project descriptor.</summary>
    /// <remarks>
    /// A project session can be asked to work in a new git worktree: the worktree is created first, from the
    /// commit the folder of the project is on or from a named branch, and the answer is <c>worktree_failed</c>
    /// with the reason when git creates none. It can also be asked to work in a worktree that exists, beside the
    /// sessions that already work there. The page names the space it shows: the session belongs to it for
    /// its whole life, and the answer is <c>space_missing</c> when no such space exists (any more). A permission mode
    /// chosen before the session exists is one its provider offers, else the answer is <c>invalid_permission_mode</c>
    /// and nothing is created; the session is saved in that mode, which its first turn already runs in.
    /// </remarks>
    /// <param name="request">Exact scope, expected host epoch and optional canonical enabled provider identity. Null uses the default or first enabled provider.</param>
    /// <param name="cancellationToken">Cancels only the wait after admission, not the creation.</param>
    /// <returns>The created identity, a definite refusal, or an uncertain outcome after admission.</returns>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    [NeoRpcMethod("createSession", TimeoutMilliseconds = 600_000)]
    public async Task<WorkspaceCreateSessionResponse> CreateSessionAsync(WorkspaceCreateSessionRequest request, CancellationToken cancellationToken)
    {
        WorkspaceCreateSessionResponse Reply(string status, string? id = null, string? workspacePath = null)
            => status is "invalid_scope" or "unconfigured"
                ? new(status, _importEpoch, null, null, null, null, null)
                : new(status, _importEpoch, request?.Scope, request?.ProjectId, request?.ProjectPath, id, workspacePath, request?.ProviderId);
        if (_sessionProviders is null || _importCatalog is null || _importEpoch is null) return Reply("unconfigured");
        if (request is null || !ValidEpoch(request.ExpectedHostEpoch) || !ValidTitle(request.Title)
            || request.ProviderId is not null && !ValidScopeValue(request.ProviderId, 256)
            || request.Scope is not ("global" or "project")
            || request.Scope == "global" && (request.ProjectId is not null || request.ProjectPath is not null)
            || request.Scope == "project" && (!ValidScopeValue(request.ProjectId, 256) || !ValidScopeValue(request.ProjectPath, 4096))
            || request.Worktree && request.Scope != "project"
            || request.BaseBranch is not null && (!request.Worktree || !GitWorktreeService.IsReferenceName(request.BaseBranch))
            || request.SpaceId is not null && !SpaceDescriptor.IsValidId(request.SpaceId)
            || request.RequestId is not null && !ValidRequestId(request.RequestId)
            || request.PreparedWorktreeId is not null && (!request.Worktree || !ValidRequestId(request.PreparedWorktreeId))
            // A worktree that exists is not made: it has no branch to start from and none made ahead.
            || request.WorktreeFolder is not null && (!request.Worktree || request.BaseBranch is not null || request.PreparedWorktreeId is not null
                || !ValidScopeValue(request.WorktreeFolder, 4096))
            || request.PermissionMode is not null && !ValidScopeValue(request.PermissionMode, 64)
            || request.MemoryMode is not null && CodeAlta.Catalog.Memory.MemoryModes.Parse(request.MemoryMode) is null
            || !ValidSessionKind(request.SessionKind) || request.AgentPromptId is not null && !ValidScopeValue(request.AgentPromptId, 128))
            return Reply("invalid_scope");
        if (request.Worktree && (_createInWorktree is null || request.WorktreeFolder is null && _worktrees is null)) return Reply("unconfigured");
        if (request.Scope == "project")
        {
            try { if (!Path.IsPathFullyQualified(request.ProjectPath!)) return Reply("invalid_scope"); }
            catch (ArgumentException) { return Reply("invalid_scope"); }
        }
        if (request.ExpectedHostEpoch != _importEpoch) return Reply("stale_epoch");
        cancellationToken.ThrowIfCancellationRequested();

        Task<WorkspaceCreateSessionResponse> work;
        Func<Task>? create = null;
        lock (_sessionGate)
        {
            // The same request again is the same creation: its outcome, never a second session.
            if (request.RequestId is not null && _sessionOutcomes.TryGetValue(request.RequestId, out var known)) work = known.Work;
            else
            {
                if (CatalogAdmissionClosed) return Reply("closed");
                if (CatalogAdmissionBusy) return Reply("busy");
                var providers = _sessionProviders.ListProviders();
                var matches = request.ProviderId is null ? [] : providers.Where(value => value.ProviderId.Value == request.ProviderId).Take(2).ToArray();
                if (request.ProviderId is not null && matches.Length != 1) return Reply("provider_unavailable");
                var completion = new TaskCompletionSource<WorkspaceCreateSessionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                _sessionWork = work = completion.Task;
                var steps = new SessionCreationSteps();
                RecordSessionOutcome(request.RequestId, new(work, steps));
                var named = matches.Length == 1 ? matches[0] : null;
                create = () => CreateSessionOwnedAsync(request, named, providers, steps, completion);
            }
        }

        // Out of the gate, on the thread pool where NeoAstra runs the handler: the configuration, the catalog and the
        // folders are read there. The creation is not the wait's: it goes on when the page stops waiting.
        if (create is not null) _ = create();
        return await work.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets the outcome of a creation the page asked for, by the identifier it gave the request, waiting for it while it runs.</summary>
    /// <remarks>
    /// The page asks when the answer of <c>createSession</c> was lost: it waited too long, or its call failed. The
    /// answer is that of the creation, or <c>unknown</c> when the host admitted no creation with that identifier, so
    /// that none was made.
    /// </remarks>
    /// <param name="request">The expected host epoch and the identifier of the request.</param>
    /// <param name="cancellationToken">Cancels only the wait, not the creation.</param>
    /// <returns>The answer of the creation, <c>unknown</c>, or a refusal of the request.</returns>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    [NeoRpcMethod("createSessionOutcome", TimeoutMilliseconds = 600_000)]
    public async Task<WorkspaceCreateSessionResponse> CreateSessionOutcomeAsync(WorkspaceCreateSessionOutcomeRequest request, CancellationToken cancellationToken)
    {
        WorkspaceCreateSessionResponse Reply(string status) => new(status, _importEpoch, null, null, null, null, null);
        if (_sessionProviders is null || _importCatalog is null || _importEpoch is null) return Reply("unconfigured");
        if (request is null || !ValidEpoch(request.ExpectedHostEpoch) || !ValidRequestId(request.RequestId)) return Reply("invalid_scope");
        if (request.ExpectedHostEpoch != _importEpoch) return Reply("stale_epoch");
        SessionCreation? creation;
        lock (_sessionGate) _sessionOutcomes.TryGetValue(request.RequestId, out creation);
        return creation is null ? Reply("unknown") : await creation.Work.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the steps of a creation the page asked for, by the identifier it gave the request, as they are now.</summary>
    /// <remarks>
    /// The page reads them while it waits for the creation, to show what takes time: the worktree, the checkout of its
    /// files (with the progress git gives), the session. A step that failed says why. Nothing is waited for.
    /// </remarks>
    /// <param name="request">The expected host epoch and the identifier of the request.</param>
    /// <returns>The steps, <c>unknown</c> when the host admitted no creation with that identifier, or a refusal of the request.</returns>
    [NeoRpcMethod("createSessionProgress")]
    public WorkspaceCreateSessionProgressResponse CreateSessionProgress(WorkspaceCreateSessionOutcomeRequest request)
    {
        WorkspaceCreateSessionProgressResponse Reply(string status, IReadOnlyList<WorkspaceCreationStep>? steps = null) => new(status, _importEpoch, steps ?? []);
        if (_importEpoch is null) return Reply("unconfigured");
        if (request is null || !ValidEpoch(request.ExpectedHostEpoch) || !ValidRequestId(request.RequestId)) return Reply("invalid_scope");
        if (request.ExpectedHostEpoch != _importEpoch) return Reply("stale_epoch");
        SessionCreation? creation;
        lock (_sessionGate) _sessionOutcomes.TryGetValue(request.RequestId, out creation);
        return creation is null ? Reply("unknown") : Reply("ok", creation.Steps.Read());
    }

    // An admitted creation: its outcome, and its steps while it runs.
    private static bool ValidSessionKind(string? value)
        => string.IsNullOrWhiteSpace(value) || value.Length <= 256 && value.Trim() != "*" && PromptTargets.IsValid(PromptTargets.Normalize(value));

    private sealed record SessionCreation(Task<WorkspaceCreateSessionResponse> Work, SessionCreationSteps Steps);

    // Keeps the outcome of the last creations; an older one is forgotten. Called under _sessionGate.
    private void RecordSessionOutcome(string? requestId, SessionCreation creation)
    {
        if (requestId is null) return;
        _sessionOutcomes[requestId] = creation;
        _sessionOutcomeOrder.Enqueue(requestId);
        while (_sessionOutcomeOrder.Count > KeptSessionOutcomes) _sessionOutcomes.Remove(_sessionOutcomeOrder.Dequeue());
    }

    private static bool ValidRequestId(string? value) => value is { Length: 36 } && Guid.TryParseExact(value, "D", out _);

    internal async Task CloseSessionsAsync()
    {
        Task? create;
        Task? rename;
        Task? delete;
        Task? branch;
        Task? move;
        Task? import;
        lock (_sessionGate)
        {
            _sessionsClosed = true; create = _sessionWork; rename = _renameWork; delete = _deleteWork; branch = _branchWork; move = _moveWork;
            import = _claudeImportWork;
        }

        await ClosePreparedWorktreesAsync().ConfigureAwait(false);
        if (create is not null) await create.ConfigureAwait(false);
        if (rename is not null) await rename.ConfigureAwait(false);
        if (delete is not null) await delete.ConfigureAwait(false);
        if (branch is not null) await branch.ConfigureAwait(false);
        if (move is not null) await move.ConfigureAwait(false);
        if (import is not null) await import.ConfigureAwait(false);
    }

    private async Task CreateSessionOwnedAsync(WorkspaceCreateSessionRequest request, ModelProviderDescriptor? named,
        IReadOnlyList<ModelProviderDescriptor> providers, SessionCreationSteps steps, TaskCompletionSource<WorkspaceCreateSessionResponse> completion)
    {
        WorkspaceCreateSessionResponse response;
        try { response = await CreateAdmittedSessionAsync(request, named, providers, steps).ConfigureAwait(false); }
        catch (AgentPromptSelectionException refused)
        {
            steps.Fail(refused.Message);
            response = new("invalid_agent_prompt", _importEpoch, request.Scope, request.ProjectId, request.ProjectPath, null, null, request.ProviderId)
                { Message = refused.Message };
        }
        catch (Exception failure)
        {
            steps.Fail(null);
            // A journal/provider write may have committed before failure. Never retry or claim no creation.
            if (LogManager.IsInitialized)
                LogManager.GetLogger("CodeAlta.Desktop.Rpc").Error(failure, "Session creation failed");
            response = new("create_unconfirmed", _importEpoch, request.Scope, request.ProjectId, request.ProjectPath, null, null, request.ProviderId);
        }
        // Admission is free again before the answer is given: whoever reads the answer can create the next session.
        lock (_sessionGate) { if (ReferenceEquals(_sessionWork, completion.Task)) _sessionWork = null; }
        completion.TrySetResult(response);
    }

    private async Task<WorkspaceCreateSessionResponse> CreateAdmittedSessionAsync(WorkspaceCreateSessionRequest request, ModelProviderDescriptor? named,
        IReadOnlyList<ModelProviderDescriptor> providers, SessionCreationSteps steps)
    {
        WorkspaceCreateSessionResponse Reply(string status, string? id = null, string? workspacePath = null)
            => new(status, _importEpoch, request.Scope, request.ProjectId, request.ProjectPath, id, workspacePath, request.ProviderId);
        // The providers of a session are those of its space: a provider assigned to other spaces is refused, and
        // a session that names none starts with the default one of its space. Both read the configuration.
        if (named is not null && _defaultProvider is not null && !_defaultProvider.IsInSpace(named.ProviderId.Value, request.SpaceId))
            return Reply("provider_outside_space");
        var provider = named ?? (_defaultProvider is not null ? _defaultProvider.Of(providers, request.ProjectPath, request.SpaceId)
            : providers.FirstOrDefault(static value => value.IsDefault) ?? providers.FirstOrDefault());
        if (provider is null) return Reply("provider_unavailable");
        ProjectDescriptor? project = null;
        if (request.Scope == "project")
        {
            project = await _importCatalog!.GetByIdAsync(request.ProjectId!, CancellationToken.None).ConfigureAwait(false);
            if (project is null || project.Archived || project.Id != request.ProjectId || project.ProjectPath != request.ProjectPath
                || !Directory.Exists(project.ProjectPath))
                return Reply("project_missing");
        }
        if (request.SpaceId is { } spaceId && _sessionSpaces is not null
            && await _sessionSpaces.GetAsync(spaceId, CancellationToken.None).ConfigureAwait(false) is null)
            return Reply("space_missing");
        // Catalog resolution can yield. Revalidate the original descriptor, not a replacement
        // carrying the same key or a newly configured default. This read never starts a runtime.
        if (!_sessionProviders!.TryGetProvider(provider.ProviderId, out var current)
            || !ReferenceEquals(provider, current) || !current.IsEnabled)
            return Reply("provider_unavailable");
        // The mode chosen before the session exists is one its provider offers, checked before anything is created.
        if (request.PermissionMode is { } mode && (_newSessionPermissionModes is null
            || !_newSessionPermissionModes(provider.ProviderId.Value).Modes.Contains(mode, StringComparer.Ordinal)))
            return Reply("invalid_permission_mode");
        GitWorktreeCreation? worktree = null;
        // The folder the session works in, in a checkout of the repository of its project that is already there.
        string? existing = null;
        if (request.WorktreeFolder is { } folder)
        {
            // Nothing is made: no step of a worktree is shown.
            var (status, resolved) = GitWorktreeService.ResolveSessionCheckout(project!.ProjectPath, folder);
            // The checkout the project lives in is the folder of the project: no worktree to work in.
            if (status == GitWorktreeService.Ok && resolved is null) status = "invalid";
            // A worktree made ahead that no session took goes when its page gives it up: it is not one to join.
            if (status == GitWorktreeService.Ok && IsUntakenPreparedWorktree(resolved!)) status = "not_found";
            if (status != GitWorktreeService.Ok) return Reply("worktree_failed") with { Reason = "existing_" + status };
            existing = resolved;
        }
        else if (request.Worktree)
        {
            // The worktree made while the prompt was typed, when it is the one asked for: one git still makes is
            // waited for. Without it (unknown, discarded, taken), the worktree is made here.
            var prepared = TakePreparedWorktree(request.PreparedWorktreeId, project!, request.BaseBranch);
            steps.Start(SessionCreationSteps.Worktree);
            if (prepared?.Work is { } work)
            {
                worktree = await work.ConfigureAwait(false);
                if (worktree.Branch is { } branch) steps.Detail(branch);
            }
            else worktree = await _worktrees!.CreateAsync(project!, request.BaseBranch, WorktreeSteps(steps), CancellationToken.None).ConfigureAwait(false);
            if (!worktree.Succeeded)
            {
                steps.Fail(worktree.Message);
                return Reply("worktree_failed") with { Reason = worktree.Status, Message = worktree.Message };
            }
        }
        steps.Start(SessionCreationSteps.Session);
        SessionViewDescriptor session;
        try
        {
            var options = SessionOptionsChoice.Record(request.Options);
            session = (existing ?? worktree?.Folder) is not { } worktreeFolder
                ? await _createSession!(project, provider, request.Title, request.SpaceId, request.PermissionMode, options, request.AgentPromptId, request.SessionKind, request.MemoryMode).ConfigureAwait(false)
                : await _createInWorktree!(project!, provider, request.Title, worktreeFolder, request.SpaceId, request.PermissionMode, options, request.AgentPromptId, request.SessionKind, request.MemoryMode).ConfigureAwait(false);
        }
        catch (Exception) when (worktree is not null)
        {
            // Nothing was written there yet: the checkout that no session will use goes, and the failure stays what it is.
            try { await _worktrees!.RemoveAsync(project!.ProjectPath, worktree.Root!, force: false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            throw;
        }
        if (!ValidScopeValue(session.SessionId, 256)
            || session.Kind != (project is null ? SessionViewKind.GlobalSession : SessionViewKind.ProjectSession)
            || session.ProjectRef != project?.Id || session.WorkingDirectory != (project?.ProjectPath ?? _importCatalog!.Options.GlobalRoot)
            || !ValidScopeValue(session.WorkingDirectory, 4096))
        {
            if (LogManager.IsInitialized)
                LogManager.GetLogger("CodeAlta.Desktop.Rpc").Error(
                    $"Session creation returned an unexpected scope: kind={session.Kind} project={session.ProjectRef ?? "none"} directory={session.WorkingDirectory}");
            steps.Fail(null);
            return Reply("create_unconfirmed");
        }
        steps.Finish();
        return Reply("ok", session.SessionId, session.WorkingDirectory) with { WorktreePath = session.WorktreeDirectory, Warning = worktree?.Warning };
    }

    private static bool ValidScopeValue(string? value, int maximum)
        => value is { Length: > 0 } && value.Length <= maximum && value == value.Trim()
            && !value.Any(char.IsControl) && WellFormed(value);

    private static bool ValidTitle(string? value) => value is null || ValidScopeValue(value, 256);

    private static bool WellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsHighSurrogate(value[i]) || ++i == value.Length || !char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }
}

/// <param name="Worktree">Creates a git worktree for a project session, which then works there.</param>
/// <param name="BaseBranch">The branch the worktree starts from; the commit the folder of the project is on when null.</param>
/// <param name="SpaceId">The space the page shows, which the session belongs to; null records none.</param>
/// <param name="RequestId">
/// A GUID the page gives the request, to ask for its outcome again (<c>createSessionOutcome</c>) when the answer is
/// lost; null when the page will not ask.
/// </param>
/// <param name="PermissionMode">
/// The permission mode the session is created in, one of those its provider offers (<c>draftPermissionModes</c>); null
/// for the one its provider is configured with. Another mode creates nothing: <c>invalid_permission_mode</c>.
/// </param>
/// <param name="PreparedWorktreeId">
/// With <paramref name="Worktree"/>: the worktree made for this session while its prompt was typed (<c>prepareWorktree</c>),
/// for the same project and base branch. The session works there; a worktree that is unknown, discarded or taken by
/// another session is replaced by a new one.
/// </param>
/// <param name="Options">The options the session is created with, such as whether it can start sessions of its own; null for the defaults.</param>
/// <param name="WorktreeFolder">
/// With <paramref name="Worktree"/>: a folder of a worktree of the repository of the project that exists, which the
/// session works in with the sessions that already do; none is made. Another folder creates nothing:
/// <c>worktree_failed</c>, with a reason that starts with <c>existing_</c>.
/// </param>
internal sealed record WorkspaceCreateSessionRequest(string ExpectedHostEpoch, string Scope, string? ProjectId, string? ProjectPath, string? Title,
    string? ProviderId = null, bool Worktree = false, string? BaseBranch = null, string? SpaceId = null, string? RequestId = null,
    string? PermissionMode = null, string? PreparedWorktreeId = null, SessionOptionsChoice? Options = null, string? WorktreeFolder = null,
    string? AgentPromptId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MemoryMode = null);
/// <param name="ExpectedHostEpoch">The host the page reads.</param>
/// <param name="ProviderId">The provider the composer of the new session names.</param>
internal sealed record WorkspaceDraftPermissionModesRequest(string ExpectedHostEpoch, string ProviderId);
/// <param name="PermissionModes">The modes a new session of the provider can be given; empty when it offers none.</param>
/// <param name="DefaultPermissionMode">The mode a session without one runs in; null where the CLI of the provider decides.</param>
internal sealed record WorkspaceDraftPermissionModesResponse(string Status, string? HostEpoch, string? ProviderId,
    IReadOnlyList<SessionPermissionModeChoice> PermissionModes, string? DefaultPermissionMode);
/// <param name="ExpectedHostEpoch">The host the creation was asked of.</param>
/// <param name="RequestId">The identifier the page gave the request of the creation.</param>
internal sealed record WorkspaceCreateSessionOutcomeRequest(string ExpectedHostEpoch, string RequestId);
/// <param name="WorktreePath">The folder the session works in, when it is a worktree.</param>
/// <param name="Reason">
/// With <c>worktree_failed</c>: <c>not_repository</c>, <c>no_commit</c>, <c>git_unavailable</c>, <c>invalid</c>, <c>timeout</c> or <c>failed</c>; for a
/// worktree that exists, <c>existing_invalid</c>, <c>existing_not_found</c>, <c>existing_not_repository</c>, <c>existing_other_repository</c> or
/// <c>existing_project_missing</c>.
/// </param>
/// <param name="Message">With <c>worktree_failed</c>: what git said.</param>
/// <param name="Warning">With <c>ok</c>: what git said when it could not check the submodules of the new worktree out; the session works there all the same.</param>
internal sealed record WorkspaceCreateSessionResponse(string Status, string? HostEpoch, string? Scope, string? ProjectId, string? ProjectPath,
    string? SessionId, string? WorkspacePath, string? ProviderId = null, string? WorktreePath = null, string? Reason = null, string? Message = null,
    string? Warning = null);
/// <param name="SpaceId">The space the page shows, which a new session belongs to; null for none.</param>
internal sealed record WorkspaceDraftPromptsRequest(string ExpectedHostEpoch, string? ProjectId, string? ProjectPath, string? SpaceId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionKind = null);
internal sealed record WorkspaceDraftPromptsResponse(string Status, string? HostEpoch, string? ProjectId, string? ProjectPath,
    IReadOnlyList<SessionPromptChoice> Prompts)
{
    /// <summary>Gets the prompt a new session starts with when the user chooses none: the agent prompt of its space, else <c>default</c>.</summary>
    public string? DefaultPromptId { get; init; }
}
