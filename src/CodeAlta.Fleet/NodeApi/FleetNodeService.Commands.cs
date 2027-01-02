using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.NodeApi;

public sealed partial class FleetNodeService
{
    private const int MaxPromptLength = 32 * 1024;
    private const int MaxTitleLength = 256;

    // A creation is not deduplicated by the runtime: the key of the request makes a retry return the first session.
    private Task<FleetCreateSessionResult> CreateSessionAsync(FleetNodeCall call, FleetCreateSessionParams parameters, CancellationToken cancellationToken)
    {
        ValidateCreation(parameters, call.Device!.Permissions);
        if (parameters.Agent is not null || parameters.ForScript) return CreateAgentSessionAsync(call, parameters);
        var retryKey = RetryKey(call);
        return CreateRecordedAsync(call, Once(call, FleetNodeJsonContext.Default.FleetCreateSessionResult, () => CreateSessionCoreAsync(call.Device, retryKey, parameters)));
    }

    private void ValidateCreation(FleetCreateSessionParams parameters, Identity.DevicePermissions permissions)
    {
        RequireWork();
        RequireNotHalted();
        if (parameters.Prompt is { } prompt && (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaxPromptLength))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, $"A prompt has 1 to {MaxPromptLength} characters.");
        if (parameters.Prompt is not null && (permissions & Identity.DevicePermissions.Drive) == 0)
            throw new FleetException(FleetErrorCodes.Forbidden, null, "This device may start sessions but not send them prompts.");
        if (parameters.Title is { } title && (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength || title.Any(char.IsControl)))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, $"A title has 1 to {MaxTitleLength} characters.");
    }

    // A session started through a team membership is its person's: recorded before its result returns, so that their next call finds it.
    private async Task<FleetCreateSessionResult> CreateRecordedAsync(FleetNodeCall call, Task<FleetCreateSessionResult> created)
    {
        var result = await created.ConfigureAwait(false);
        RecordPrincipal(call.Device, result.SessionId);
        return result;
    }

    private async Task<FleetCreateSessionResult> CreateSessionCoreAsync(Identity.TrustedDevice? device, string retryKey, FleetCreateSessionParams parameters)
    {
        ProjectDescriptor? project = null;
        if (parameters.ProjectId is { } projectId)
        {
            project = await _host.ProjectCatalog.GetByIdAsync(projectId).ConfigureAwait(false);
            if (project is null || project.Archived || !Directory.Exists(project.ProjectPath))
                throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"The node has no project '{projectId}'.");
        }

        if (parameters.SpaceId is { } spaceId && (!SpaceDescriptor.IsValidId(spaceId) || await _host.SpaceCatalog.GetAsync(spaceId).ConfigureAwait(false) is null))
            throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"The node has no space '{spaceId}'.");
        if (parameters.Environment is { } named && (_options.AdmitEnvironment is null || named.Length is 0 or > 64 || named.Any(char.IsControl)))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, _options.AdmitEnvironment is null ? "This node runs no session in an environment." : "The name of an environment has 1 to 64 characters.");

        var provider = ResolveProvider(parameters.Selection?.ProviderKey, project?.ProjectPath, device);
        // The policy of the organization of the space, before the session exists: who starts, the provider, the model, the mode.
        var policySpace = await PolicySpaceAsync(parameters.SpaceId, project?.Id, CancellationToken.None).ConfigureAwait(false);
        var rules = RequirePolicyStart(policySpace, provider, parameters.Selection?.ModelId, agent: false);
        // The first prompt may also name a mode. Validate it before creation and apply it once, as the draft's mode.
        if (parameters.Selection is { PermissionMode: { } mode } first)
        {
            if (parameters.PermissionMode is { } requested && requested != mode)
                throw new FleetException(FleetErrorCodes.InvalidParams, null, "The session and its first prompt name different permission modes.");
            parameters = parameters with { PermissionMode = mode, Selection = first with { PermissionMode = null } };
        }
        var permissionMode = RequestedPermissionMode(parameters.PermissionMode, provider.ProviderId.Value, rules?.PermissionMode)
            ?? PolicyPermissionMode(provider.ProviderId.Value, rules?.PermissionMode);
        var sandbox = await RequestedSandboxAsync(parameters.Sandbox, provider.ProviderId.Value, parameters.Selection?.ModelId, project?.Id, parameters.SpaceId, rules)
            .ConfigureAwait(false);
        // What goes with the first prompt is checked before the session exists: a refusal leaves no session behind.
        _ = Selection(parameters.Selection, provider.ProviderId.Value, null);
        if (parameters.Selection?.AgentPromptId is { } agentPrompt) await RequireAgentPromptAsync(agentPrompt, project, parameters.SpaceId).ConfigureAwait(false);
        var sessionId = Guid.NewGuid().ToString();
        if (rules?.ToolsOff is { Count: > 0 } off)
        {
            if (off.Select(AgentToolPatterns.Validate).FirstOrDefault(static error => error is not null) is { } invalid)
                throw Refused($"The tools the policy of the organization turns off do not read: {invalid}");
            _host.RuntimeService.SetDisabledToolPatterns(sessionId, off);
        }

        // Whose work it is is known before the session exists: its identity, read when it attaches, resolves only what that person may use.
        RecordPrincipal(device, sessionId);
        var worktree = await PrepareWorktreeAsync(project, sessionId).ConfigureAwait(false);
        SessionViewDescriptor session;
        try
        {
            session = await _host.Commands.CreateDraftSessionAsync(project, provider, parameters.Title, null, worktree.Folder, parameters.SpaceId, permissionMode, sessionId, null,
                parameters.SubSessions == false ? new AgentSessionOptions { SubSessions = false } : null, parameters.Selection?.AgentPromptId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _host.RuntimeService.SetDisabledToolPatterns(sessionId, null);
            await _worktrees.RemoveUnusedAsync(project, worktree).ConfigureAwait(false);
            if (exception is ObjectDisposedException) throw new FleetException(FleetNodeErrorCodes.NodeStopping, FleetErrorHints.Retry, "The node is stopping.");
            throw;
        }

        // Work of the fleet: a stop of the kill switch and the longest time of a policy reach it.
        Work.Record(session.SessionId, policySpace, "remote", _options.TimeProvider.GetUtcNow());
        // A draft without a first prompt keeps the chosen model and prompt too; a phone sends its first prompt separately.
        await KeepSelectionAsync(session, Selection(parameters.Selection, provider.ProviderId.Value, session.AgentPromptId)).ConfigureAwait(false);
        // The sandbox the person chose holds the policy already; without one, the policy gives its own.
        if (sandbox is not null)
        {
            var set = await _host.Commands.SetSandboxAsync(session.SessionId, sandbox).ConfigureAwait(false);
            if (set.Status != "ok") throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"{_options.Name} could not give the session the sandbox '{sandbox}' ({set.Status}).");
        }
        else if (rules is not null) await ApplyPolicySandboxAsync(session.SessionId, rules).ConfigureAwait(false);

        // The session is admitted to its environment before its first prompt: an approval may wait, the creation does not.
        if (parameters.Environment is { } environment)
        {
            _ = AdmitThenSendAsync(environment, session, provider, parameters, retryKey);
            return new FleetCreateSessionResult(session.SessionId, provider.ProviderId.Value, null);
        }

        FleetCommandResult? send = null;
        if (parameters.Prompt is { } prompt)
        {
            var selection = Selection(parameters.Selection, provider.ProviderId.Value, session.AgentPromptId);
            // The budgets of the machine admit the first run: it may wait for its owner, the creation does not.
            send = await WithinBudgetAsync(session, parameters.Title,
                HeldSendOf(retryKey, session.SessionId, prompt, parameters.Title, selection) with { BudgetRunId = session.SessionId }).ConfigureAwait(false);
        }

        return new FleetCreateSessionResult(session.SessionId, provider.ProviderId.Value, send);
    }

    // The worktree a new session of a project works in: one of its own in a git repository, so that the sessions of the
    // machine never share a checkout; none could be made, the session is not created.
    private async Task<FleetSessionWorktree> PrepareWorktreeAsync(ProjectDescriptor? project, string sessionId)
    {
        var worktree = await _worktrees.PrepareAsync(project, CancellationToken.None).ConfigureAwait(false);
        if (worktree.Problem is not { } problem) return worktree;
        _host.RuntimeService.SetDisabledToolPatterns(sessionId, null);
        LogWarn($"A session in {project?.Name} could not start: {problem}");
        throw new FleetException(FleetNodeErrorCodes.Unavailable, null, problem);
    }

    // A session whose worktree was removed while it was not used (FleetSessionWorktreeCleanup) works in a new one before its
    // prompt: from the branch that kept its commits, else from the commit the checkout is on.
    private async Task<SessionViewDescriptor> RequireWorktreeAsync(SessionViewDescriptor session)
        => await RequireWorktreeAsync(session, isolate: false).ConfigureAwait(false);

    private async Task<SessionViewDescriptor> RequireWorktreeAsync(SessionViewDescriptor session, bool isolate)
    {
        if (session.ProjectRef is not { } projectId || session.WorktreeDirectory is { Length: > 0 } folder && Directory.Exists(folder)
            && (File.Exists(Path.Combine(folder, ".git")) || !_worktreeCleanup.IsDamagedFolder(session.SessionId, folder))
            || !isolate && string.IsNullOrEmpty(session.WorktreeDirectory)) return session;
        var project = await _host.ProjectCatalog.GetByIdAsync(projectId).ConfigureAwait(false);
        if (project is null || project.Archived || !Directory.Exists(project.ProjectPath))
            throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"The node has no project '{projectId}' any more.");
        var kept = _worktreeCleanup.KeptBranch(session.SessionId);
        var worktree = await _worktrees.PrepareAsync(project, kept, CancellationToken.None).ConfigureAwait(false);
        // A kept branch that is gone meanwhile: the session goes on from the checkout.
        if (worktree.Problem is not null && kept is not null) worktree = await _worktrees.PrepareAsync(project, null, CancellationToken.None).ConfigureAwait(false);
        if (worktree.Problem is { } problem) throw new FleetException(FleetNodeErrorCodes.Unavailable, null, problem);
        var switched = await _host.Commands.SwitchWorkFolderAsync(session.SessionId, project.Id, project.ProjectPath, worktree.Folder).ConfigureAwait(false);
        if (switched.Status is not ("ok" or "unchanged"))
        {
            await _worktrees.RemoveUnusedAsync(project, worktree).ConfigureAwait(false);
            throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, $"The session could not be given a new worktree ({switched.Status}).");
        }

        _worktreeCleanup.Forget(session.SessionId);
        LogInfo($"The session {session.SessionId} works in a new worktree, {worktree.Root ?? project.ProjectPath}" + (kept is null ? "." : $", from {kept}."));
        return await RequireSessionAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AdmitThenSendAsync(string environment, SessionViewDescriptor session, ModelProviderDescriptor provider, FleetCreateSessionParams parameters, string retryKey)
    {
        try
        {
            var result = await _options.AdmitEnvironment!(environment, session.SessionId, parameters.Title ?? "A session", CancellationToken.None).ConfigureAwait(false);
            if (result.Admission is not { } admission)
            {
                LogInfo($"The session {session.SessionId} was not admitted to the environment '{environment}': {result.Problem}");
                return;
            }

            // A stop that came while the approval was awaited reaches the session: nothing is sent.
            if (Policy?.Halt is { } halt)
            {
                LogInfo($"The session {session.SessionId} was not sent its prompt once admitted to the environment '{environment}': {halt.Describe(_options.Name)}");
                return;
            }

            _host.Identities.Environments.Admit(session.SessionId, admission);
            if (parameters.Prompt is { } prompt)
            {
                var selection = Selection(parameters.Selection, provider.ProviderId.Value, session.AgentPromptId);
                // Admitted to its environment, the first run is admitted to the budgets as any other: one may stop or hold it.
                var sent = await WithinBudgetAsync(session, parameters.Title,
                    HeldSendOf(retryKey, session.SessionId, prompt, parameters.Title, selection) with { BudgetRunId = session.SessionId }).ConfigureAwait(false);
                if (sent.Code == FleetBudgetCommandStatuses.Reached) LogInfo($"The first prompt of the session {session.SessionId} was stopped by a budget.");
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException)
        {
            LogInfo($"The session {session.SessionId} was not admitted to the environment '{environment}': {exception.Message}");
        }
    }

    // The provider a request names, or the default of the node for the project, as the desktop chooses it: the one the
    // configuration names, else the registry's default, else the first enabled one. The work of another person than the owner
    // keeps to the providers that run with the key of an account.
    private ModelProviderDescriptor ResolveProvider(string? providerKey, string? projectPath, Identity.TrustedDevice? device)
    {
        var all = _host.ModelProviderRegistry.ListProviders();
        if (providerKey is not null)
        {
            var named = all.FirstOrDefault(value => value.IsEnabled && string.Equals(value.ProviderId.Value, providerKey, StringComparison.Ordinal))
                ?? throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"The node has no enabled provider '{providerKey}'.");
            return AllowsProvider(device, named) ? named : throw new FleetException(FleetErrorCodes.Forbidden, null, PersonalPlanRefusal(named));
        }

        var providers = all.Where(value => AllowsProvider(device, value)).ToArray();

        string? configured = null;
        try
        {
            configured = new CodeAltaConfigStore(_host.CatalogOptions).GetEffectiveDefaultProvider(projectPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // An unreadable configuration names no default: the registry's is taken.
        }

        return providers.FirstOrDefault(value => value.IsEnabled && configured is not null && string.Equals(value.ProviderId.Value, configured, StringComparison.Ordinal))
            ?? providers.FirstOrDefault(static value => value.IsEnabled && value.IsDefault)
            ?? providers.FirstOrDefault(static value => value.IsEnabled)
            ?? throw new FleetException(FleetNodeErrorCodes.Unavailable, null, "The node has no enabled provider.");
    }

    // An agent prompt a new session of the project and the space can run with.
    private async Task RequireAgentPromptAsync(string promptId, ProjectDescriptor? project, string? spaceId)
    {
        var prompts = await _host.Commands.GetDraftPromptsAsync(project is null ? null : new OwnedProjectReferenceScope(project.Id, project.ProjectPath), spaceId,
            CancellationToken.None).ConfigureAwait(false);
        if (prompts is not null && !prompts.Prompts.Any(prompt => string.Equals(prompt.Id, promptId, StringComparison.Ordinal)))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, $"{_options.Name} has no agent prompt '{promptId}' for the session.");
    }

    // The mode a person chose for a session started from another device: one the provider offers, never one that asks less
    // than the mode the session would run in without it, nor than the policy of the organization allows; null for none.
    private string? RequestedPermissionMode(string? requested, string providerKey, string? ceiling)
    {
        if (requested is null) return null;
        var choices = _host.Commands.GetNewSessionPermissionModes(providerKey);
        var mode = choices.Modes.FirstOrDefault(value => string.Equals(value, requested.Trim(), StringComparison.Ordinal))
            ?? throw new FleetException(FleetErrorCodes.InvalidParams, null,
                choices.Modes.Count == 0 ? $"The provider '{providerKey}' offers no permission mode." : $"The provider '{providerKey}' offers the modes {string.Join(", ", choices.Modes)}.");
        var given = _host.RuntimeService.GetNewSessionPermissionMode(providerKey);
        if (SessionPermissionModes.Rank(mode) > SessionPermissionModes.Rank(given))
            throw new FleetException(FleetErrorCodes.Forbidden, null,
                $"{_options.Name} runs its sessions in '{given}': a session started from another device cannot ask less ('{mode}'). Its owner can change that on the machine.");
        if (ceiling is not null && SessionPermissionModes.Rank(mode) > SessionPermissionModes.Rank(ceiling))
            throw Refused($"The policy of the organization allows no mode that asks less than '{ceiling}': '{mode}' is refused.");
        return mode;
    }

    // The sandbox a person chose for a session started from another device: a profile of this machine, or off, never weaker
    // than the sandbox its settings give the session, and one the policy of the organization allows; null for none.
    private async Task<string?> RequestedSandboxAsync(string? requested, string providerKey, string? modelId, string? projectId, string? spaceId, FleetPolicyRules? rules)
    {
        if (requested is null) return null;
        var name = requested.Trim();
        var off = string.Equals(name, CodeAlta.Sandbox.SandboxProfiles.Off, StringComparison.OrdinalIgnoreCase);
        var profiles = _host.RuntimeService.ReadSandboxSettings().Profiles;
        if (!off && !CodeAlta.Sandbox.SandboxProfiles.Names(profiles).Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, $"{_options.Name} has no sandbox profile '{name}'.");
        var given = (await _host.RuntimeService.ResolveSandboxAsync(null, providerKey, modelId, projectId, spaceId).ConfigureAwait(false)).Choice.Profile;
        if (given is not null && _host.RuntimeService.ResolveSandboxConfinement(given) is { } floor)
        {
            var weaker = off ? "it would run without a sandbox" : _host.RuntimeService.ResolveSandboxConfinement(name)?.WeakerThan(floor);
            if (weaker is not null)
                throw new FleetException(FleetErrorCodes.Forbidden, null,
                    $"The settings of {_options.Name} run the session in the sandbox '{given}': a session started from another device cannot have less ({weaker}).");
        }

        if (!off && !_host.RuntimeService.GetSandboxAvailability().IsAvailable)
            throw new FleetException(FleetNodeErrorCodes.Unavailable, null, $"{_options.Name} cannot start a sandbox.");
        if (rules is not null && PolicySandboxProblem(off ? null : name, rules) is { } problem) throw Refused($"{_options.Name} cannot run the session: {problem}.");
        return off ? CodeAlta.Sandbox.SandboxProfiles.Off : name;
    }

    private static OwnedSessionSelection? Selection(FleetModelSelection? selection, string sessionProvider, string? sessionPrompt)
    {
        if (selection is null || selection.ModelId is null && selection.ReasoningEffort is null && selection.AgentPromptId is null && selection.PermissionMode is null) return null;
        AgentReasoningEffort? effort = null;
        if (selection.ReasoningEffort is { } text)
        {
            if (!Enum.TryParse<AgentReasoningEffort>(text, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                throw new FleetException(FleetErrorCodes.InvalidParams, null, $"'{text}' is not a reasoning effort.");
            effort = parsed;
        }

        return new OwnedSessionSelection(selection.ProviderKey ?? sessionProvider, selection.AgentPromptId ?? sessionPrompt ?? "default", selection.ModelId, effort)
            { PermissionMode = selection.PermissionMode };
    }

    // A send is the owned command of the desktop: the key of the request is its client retry key, so a retry after a lost
    // reply returns the first receipt and never sends twice.
    private async Task<FleetCommandResult> SendAsync(FleetNodeCall call, FleetSendParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.Agent is null) return await SendPersonAsync(call.Caller.DeviceId, RetryKey(call), parameters, isolate: false, cancellationToken).ConfigureAwait(false);
        RequireWork();
        RequireNotHalted();
        var retryKey = RetryKey(call);
        RequirePrompt(parameters.Text, parameters.AttachmentIds);
        var session = await RequireWorktreeAsync(await RequireSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var policySpace = await PolicySpaceAsync(session.SpaceId, session.ProjectRef, cancellationToken).ConfigureAwait(false);
        RequirePolicySelection(session, parameters.Selection, policySpace);
        var text = parameters.Text;
        // An agent's prompt is checked and attributed once: a retry of the same key gets the first receipt.
        return await Once(call, FleetNodeJsonContext.Default.FleetCommandResult, async () =>
        {
            var attributed = await AgentPromptAsync(call, parameters.Agent, Protocol.FleetAgentRequestKinds.Send, session.SessionId, text, parameters.Selection,
                parameters.AttachmentIds, CancellationToken.None).ConfigureAwait(false);
            var files = await AttachmentsAsync(call.Caller.DeviceId, session, parameters.AttachmentIds, null, CancellationToken.None).ConfigureAwait(false);
            Work.Record(session.SessionId, policySpace, "agent", _options.TimeProvider.GetUtcNow());
            // Budgets first, then a seat of the machine, as any work of another machine: it may wait for its turn.
            return await WithinBudgetAsync(session, null, HeldSendOf(retryKey, session.SessionId, attributed, null, null) with { Attachments = files }, "agent").ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task<FleetQueueResult> QueueAsync(FleetNodeCall call, FleetQueueParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.Agent is null)
            return await Once(call, FleetNodeJsonContext.Default.FleetQueueResult, () => QueuePersonAsync(call.Caller.DeviceId, parameters, isolate: false)).ConfigureAwait(false);
        RequireWork();
        RequireNotHalted();
        RequirePrompt(parameters.Text, parameters.AttachmentIds);
        _ = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        return await Once(call, FleetNodeJsonContext.Default.FleetQueueResult, async () =>
        {
            var session = await RequireWorktreeAsync(await RequireSessionAsync(parameters.SessionId, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            var text = await AgentPromptAsync(call, parameters.Agent, Protocol.FleetAgentRequestKinds.Queue, session.SessionId, parameters.Text,
                parameters.Selection, parameters.AttachmentIds, CancellationToken.None).ConfigureAwait(false);
            var files = await AttachmentsAsync(call.Caller.DeviceId, session, parameters.AttachmentIds, null, CancellationToken.None).ConfigureAwait(false);
            Work.Record(session.SessionId, session.SpaceId, "agent", _options.TimeProvider.GetUtcNow());
            var item = await _host.RuntimeService.QueuePromptAsync(session, text, "queue", null, [.. files.Select(static file => file.Input())], CancellationToken.None).ConfigureAwait(false);
            return new FleetQueueResult("queued", item.QueueItemId);
        }).ConfigureAwait(false);
    }

    private async Task<FleetCommandResult> SteerAsync(FleetNodeCall call, FleetSteerParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.Agent is null) return await SteerPersonAsync(call.Caller.DeviceId, RetryKey(call), parameters, cancellationToken).ConfigureAwait(false);
        RequireWork();
        RequireNotHalted();
        var retryKey = RetryKey(call);
        RequirePrompt(parameters.Text);
        var sessionId = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        if (parameters.RuntimeInstanceId == Guid.Empty || parameters.AttachmentGeneration <= 0 || string.IsNullOrWhiteSpace(parameters.RunId))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "Steering is bound to the runtime, attachment and run of sessions.state.");
        return await Once(call, FleetNodeJsonContext.Default.FleetCommandResult, async () =>
        {
            var attributed = await AgentPromptAsync(call, parameters.Agent, Protocol.FleetAgentRequestKinds.Steer, sessionId, parameters.Text, null,
                parameters.AttachmentIds, CancellationToken.None).ConfigureAwait(false);
            return await AdmitSteerAsync(call.Caller.DeviceId, retryKey, sessionId, parameters, attributed, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task<FleetCommandResult> AbortAsync(FleetNodeCall call, FleetAbortParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.ChildOf is { } parent && parameters.ScriptOperationId is null)
        {
            // Access.Drive and RequireOwnSession apply separately to every named child. A peer must
            // never gain access to an unlisted, private or differently owned descendant through its parent.
            return await Once(call, FleetNodeJsonContext.Default.FleetCommandResult, async () =>
            {
                var child = await RequireViewedSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
                var lineage = _agents.Find(child.SessionId);
                if (string.IsNullOrWhiteSpace(parent) || child.ParentSessionId != parent
                    || (lineage is not null && (lineage.ParentDeviceId != call.Caller.DeviceId || lineage.ParentSessionId != parent))
                    || _host.RuntimeService.IsScriptChildBusy(child.SessionId))
                    return new FleetCommandResult("unknown_target");

                var state = await _host.RuntimeService.GetCurrentStateAsync(child.SessionId, cancellationToken).ConfigureAwait(false);
                if (parameters.RuntimeInstanceId != state.RuntimeInstanceId || parameters.AttachmentGeneration != state.Entry?.AttachmentGeneration
                    || parameters.RunId != state.Entry?.ActiveRunId) return new FleetCommandResult("unknown_target");

                // A session queue's admission is cancelled by the runtime, under its abort hold. Only
                // sends waiting outside the session queue have to be removed from the seat queue here.
                var removed = false;
                foreach (var seat in Seats.Snapshot().Queue.Where(item => item.SessionId == child.SessionId && _seatHolds.ContainsKey(item.Id)))
                    removed |= CancelSeat(call, new FleetSeatRef(seat.Id)).Status == "ok";
                var result = await _host.RuntimeService.StopChildSessionAsync(state, cancellationToken).ConfigureAwait(false);
                return new FleetCommandResult(removed || result.Stopped.Count > 0 ? "accepted" : "unknown_target");
            }).ConfigureAwait(false);
        }

        if (parameters.ScriptOperationId is not { } operation)
            return await AbortPersonAsync(RetryKey(call), parameters, cancellationToken).ConfigureAwait(false);

        var id = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        if (_agents.Find(id)?.ParentDeviceId != call.Caller.DeviceId)
            throw new FleetException(FleetErrorCodes.Forbidden, null, "Only the device that started the script child may stop its operation.");
        return await Once(call, FleetNodeJsonContext.Default.FleetCommandResult, () => StopScriptChildAsync(id, operation, cancellationToken)).ConfigureAwait(false);
    }

    // Stopped as the window of this machine stops it, whatever the session does: a job, a script or a task of its provider.
    private async Task<FleetCommandResult> StopTaskAsync(FleetNodeCall call, FleetStopTaskParams parameters, CancellationToken cancellationToken)
    {
        var sessionId = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(parameters.TaskId) || parameters.TaskId.Length > 64)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "A background task is named by its id.");
        var status = await _host.Commands.StopBackgroundTaskAsync(sessionId, parameters.TaskId, CancellationToken.None).ConfigureAwait(false);
        if (status == "ok") LogInfo($"{Capitalized(Who(call))} stopped a background task of the session {sessionId}.");
        return new FleetCommandResult(status);
    }

    private async Task<FleetCommandResult> AbortPersonAsync(string retryKey, FleetAbortParams parameters, CancellationToken cancellationToken)
    {
        var sessionId = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        if (parameters.OperationId is { } operation)
        {
            if (operation == Guid.Empty) throw new FleetException(FleetErrorCodes.InvalidParams, null, "The operation of a send is required.");
            return Admit(_host.Commands.AdmitAbort(new OwnedAbortRequest(retryKey, operation), cancellationToken));
        }

        if (parameters.RuntimeInstanceId is not { } runtime || runtime == Guid.Empty || parameters.AttachmentGeneration is not > 0 || string.IsNullOrWhiteSpace(parameters.RunId))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "Stopping names the operation of a send, or the runtime, attachment and run of sessions.state.");
        return Admit(_host.Commands.AdmitAbortRun(new OwnedAbortRunRequest(retryKey, sessionId, runtime,
            parameters.AttachmentGeneration.Value, parameters.RunId), cancellationToken));
    }

    // Keep the provider stable from the first session read until the prompt is admitted, held or queued.
    private IDisposable HoldPromptAdmission(string sessionId)
        => _host.RuntimeService.TryHoldForSessionWork(RequireSessionId(sessionId))
            ?? throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "The session is being changed.");

    // The same work admission for the node API and the page the personal node serves.
    private async Task<FleetCommandResult> SendPersonAsync(string device, string retryKey, FleetSendParams parameters, bool isolate, CancellationToken cancellationToken)
    {
        RequireWork();
        RequireNotHalted();
        RequirePrompt(parameters.Text, parameters.AttachmentIds);
        using var admission = HoldPromptAdmission(parameters.SessionId);
        var session = await RequireWorktreeAsync(await RequireSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false), isolate).ConfigureAwait(false);
        if (_host.RuntimeService.IsScriptChildBusy(session.SessionId)) return new FleetCommandResult("busy", Code: "busy");
        var policySpace = await PolicySpaceAsync(session.SpaceId, session.ProjectRef, cancellationToken).ConfigureAwait(false);
        var rules = RequirePolicySelection(session, parameters.Selection, policySpace);
        var selection = await CheckedSelectionAsync(session, parameters.Selection, rules?.PermissionMode, cancellationToken).ConfigureAwait(false);
        var files = await AttachmentsAsync(device, session, parameters.AttachmentIds, selection?.ModelId, cancellationToken).ConfigureAwait(false);
        Work.Record(session.SessionId, policySpace, "remote", _options.TimeProvider.GetUtcNow());
        return await WithinBudgetAsync(session, null, HeldSendOf(retryKey, session.SessionId, parameters.Text, null, selection) with { Attachments = files }).ConfigureAwait(false);
    }

    private async Task<FleetQueueResult> QueuePersonAsync(string device, FleetQueueParams parameters, bool isolate)
    {
        RequireWork();
        RequireNotHalted();
        RequirePrompt(parameters.Text, parameters.AttachmentIds);
        using var admission = HoldPromptAdmission(parameters.SessionId);
        var session = await RequireWorktreeAsync(await RequireSessionAsync(parameters.SessionId, CancellationToken.None).ConfigureAwait(false), isolate).ConfigureAwait(false);
        if (_host.RuntimeService.IsScriptChildBusy(session.SessionId))
            throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, SessionRuntimeService.ScriptChildBusyMessage);
        var policySpace = await PolicySpaceAsync(session.SpaceId, session.ProjectRef, CancellationToken.None).ConfigureAwait(false);
        var rules = RequirePolicySelection(session, parameters.Selection, policySpace);
        var selection = await CheckedSelectionAsync(session, parameters.Selection, rules?.PermissionMode, CancellationToken.None).ConfigureAwait(false);
        var files = await AttachmentsAsync(device, session, parameters.AttachmentIds, selection?.ModelId, CancellationToken.None).ConfigureAwait(false);
        await KeepSelectionAsync(session, selection).ConfigureAwait(false);
        Work.Record(session.SessionId, policySpace, "remote", _options.TimeProvider.GetUtcNow());
        var item = await _host.RuntimeService.QueuePromptAsync(session, parameters.Text, "queue", null, [.. files.Select(static file => file.Input())], CancellationToken.None).ConfigureAwait(false);
        return new FleetQueueResult("queued", item.QueueItemId);
    }

    private async Task<FleetCommandResult> SteerPersonAsync(string device, string retryKey, FleetSteerParams parameters, CancellationToken cancellationToken)
    {
        RequireWork();
        RequireNotHalted();
        RequirePrompt(parameters.Text);
        var sessionId = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        if (parameters.RuntimeInstanceId == Guid.Empty || parameters.AttachmentGeneration <= 0 || string.IsNullOrWhiteSpace(parameters.RunId))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "Steering is bound to the runtime, attachment and run of sessions.state.");
        return await AdmitSteerAsync(device, retryKey, sessionId, parameters, parameters.Text, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OwnedSessionSelection?> CheckedSelectionAsync(SessionViewDescriptor session, FleetModelSelection? requested, string? permissionCeiling, CancellationToken cancellationToken)
    {
        if (requested?.ProviderKey is { } provider && provider != session.ResolvedProviderKey)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "Change the session's provider before sending its prompt.");
        var selection = Selection(requested, session.ResolvedProviderKey, session.AgentPromptId);
        if (selection is null) return null;
        if (selection.PermissionMode is { } mode)
            _ = RequestedPermissionMode(mode == OwnedSessionSelection.ProviderPermissionMode ? _host.RuntimeService.GetNewSessionPermissionMode(session.ResolvedProviderKey) : mode,
                session.ResolvedProviderKey, permissionCeiling);
        var check = await _host.Commands.CheckSelectionAsync(session.SessionId, selection.ModelId, selection.ReasoningEffort,
            selection.AgentPromptId, selection.PermissionMode, cancellationToken).ConfigureAwait(false);
        if (check.Status != OwnedSelectionCheck.Ok) throw new FleetException(FleetErrorCodes.InvalidParams, null, $"The session did not accept the selection ({check.Status}).");
        return check.Selection;
    }

    private async Task KeepSelectionAsync(SessionViewDescriptor session, OwnedSessionSelection? selection)
    {
        if (selection is null) return;
        if (selection.PermissionMode is { } mode && (await _host.Commands.SetPermissionModeAsync(session.SessionId, mode).ConfigureAwait(false)).Status != "ok")
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The session did not accept the permission mode.");
        if (selection.ModelId is { } model)
        {
            await _host.RuntimeService.SetActiveSessionModelAsync(session.SessionId, model, selection.ReasoningEffort).ConfigureAwait(false);
            session.ModelId = model;
            session.ReasoningEffort = selection.ReasoningEffort;
        }
        var currentPrompt = string.IsNullOrWhiteSpace(session.AgentPromptId) ? "default" : session.AgentPromptId;
        if (!string.Equals(currentPrompt, selection.AgentPromptId, StringComparison.Ordinal))
        {
            await _host.RuntimeService.SetActiveSessionAgentPromptIdAsync(session.SessionId, selection.AgentPromptId).ConfigureAwait(false);
            session.AgentPromptId = selection.AgentPromptId;
        }
        await _host.RuntimeService.PersistSessionLocalStateAsync(session).ConfigureAwait(false);
    }

    private async Task<FleetCommandResult> AdmitSteerAsync(string device, string retryKey, string sessionId, FleetSteerParams parameters,
        string text, CancellationToken token)
    {
        var request = new OwnedTextSteerRequest(retryKey, sessionId, parameters.RuntimeInstanceId, parameters.AttachmentGeneration, parameters.RunId, text);
        if (parameters.AttachmentIds is { Count: > 0 })
        {
            var session = await RequireSessionAsync(sessionId, token).ConfigureAwait(false);
            // The session may already name the next turn's model, not the one that must read these attachments.
            var state = await _host.RuntimeService.GetCurrentStateAsync(sessionId, token).ConfigureAwait(false);
            var files = await AttachmentsAsync(device, session, parameters.AttachmentIds, state.Entry?.ModelId, token).ConfigureAwait(false);
            request = request with { Attachments = [.. files.Select(static file => file.Input())] };
        }
        return Admit(_host.Commands.AdmitSteer(request, token));
    }

    private static void RequirePrompt(string? text, IReadOnlyList<string>? attachmentIds = null)
    {
        if (text == "" && attachmentIds is { Count: > 0 }) return;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxPromptLength)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, $"A prompt has 1 to {MaxPromptLength} characters.");
    }

    private static FleetCommandResult Admit(OwnedSessionCommandAdmission admission)
    {
        var status = admission.Kind switch
        {
            OwnedSessionCommandAdmissionKind.Accepted => "accepted",
            OwnedSessionCommandAdmissionKind.Replay => "replay",
            OwnedSessionCommandAdmissionKind.Conflict => "conflict",
            OwnedSessionCommandAdmissionKind.Busy => "busy",
            OwnedSessionCommandAdmissionKind.Capacity => "capacity",
            OwnedSessionCommandAdmissionKind.Closed => "closed",
            OwnedSessionCommandAdmissionKind.UnknownTarget => "unknown_target",
            OwnedSessionCommandAdmissionKind.Expired => "expired",
            _ => admission.Kind.ToString().ToLowerInvariant(),
        };
        if (admission.Receipt is not { } receipt) return new FleetCommandResult(status);
        var settled = receipt.Completion.IsCompletedSuccessfully ? receipt.Completion.Result : null;
        return new FleetCommandResult(status, receipt.OperationId, settled?.Outcome.ToString(), settled?.RunId?.Value, settled?.Code);
    }
}
