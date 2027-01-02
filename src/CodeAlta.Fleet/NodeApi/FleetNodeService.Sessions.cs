using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.SessionMoves;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.NodeApi;

public sealed partial class FleetNodeService
{
    /// <summary>The most sessions of a list.</summary>
    internal const int MaxListedSessions = 500;

    /// <summary>The longest text of a record of a history window; a longer one is cut.</summary>
    internal const int MaxHistoryText = 16 * 1024;

    /// <summary>The most bytes of the records of one history window, well under the frame limit.</summary>
    internal const int MaxHistoryWindowBytes = 1024 * 1024;

    private const int MaxSessionIdLength = 256;

    private async Task<FleetNodeInfo> NodeInfoAsync(FleetNodeCall call, FleetEmpty parameters, CancellationToken cancellationToken)
    {
        var spaces = await _host.SpaceCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        // A project file the node cannot read leaves that project out, not the node: the others are listed, and the owner is told.
        var load = await _host.ProjectCatalog.LoadReadableAsync(cancellationToken).ConfigureAwait(false);
        var projects = load.Projects.Where(static project => !project.Archived).ToArray();
        var diagnostics = load.Unreadable.Select(FleetProjectEditor.Diagnose).ToArray();
        WarnUnreadableProjects(load.Unreadable);
        // The repository of each project, so that another machine recognizes its own checkout of it; a few at a time.
        var locations = new RepositoryLocation?[projects.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, projects.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (index, token) => locations[index] = string.IsNullOrWhiteSpace(projects[index].ProjectPath) ? null
                : await _locations.GetAsync(projects[index].ProjectPath, token).ConfigureAwait(false)).ConfigureAwait(false);
        var prompts = await ReadAgentPromptsAsync(cancellationToken).ConfigureAwait(false);
        return new FleetNodeInfo(_options.Name, _options.Identity.DeviceId, FleetChannelProtocol.OperatingSystemName, _options.Version,
            [.. spaces.Select(static space => new FleetSpaceInfo(space.Id, space.Name) { Published = space.Settings.Fleet?.Server is { Length: > 0 } })],
            [.. projects.Select((project, index) => FleetProjectEditor.Describe(project, locations[index]))],
            Describe(call.Device!.Permissions))
        {
            Features = _options.Alta is null ? [FleetUploadParams.Feature] : [FleetSessionReads.Feature, FleetUploadParams.Feature],
            Providers = await ReadyProvidersAsync(call.Device, cancellationToken).ConfigureAwait(false),
            Diagnostics = diagnostics,
            Update = _options.UpdateStatus?.Invoke(),
            Load = await ReadLoadAsync(cancellationToken).ConfigureAwait(false),
            Tags = ReadTags(),
            AgentPrompts = prompts?.Prompts.Take(MaxListedPrompts).Select(static prompt => new FleetAgentPromptInfo(prompt.Id, prompt.Name)).ToArray(),
            DefaultAgentPromptId = prompts?.DefaultPromptId,
            SandboxProfiles = SandboxProfilesOffered(),
        };
    }

    /// <summary>The most agent prompts <c>node.info</c> lists.</summary>
    internal const int MaxListedPrompts = 64;

    // The agent prompts of a new session, as the composer of a new session of this machine lists them: of its default space.
    private async Task<OwnedDraftPrompts?> ReadAgentPromptsAsync(CancellationToken cancellationToken)
    {
        try { return await _host.Commands.GetDraftPromptsAsync(null, null, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException) { return null; }
    }

    // The sandbox profiles a new session can be given; none where this machine cannot start a sandbox.
    private IReadOnlyList<string> SandboxProfilesOffered()
        => _host.RuntimeService.GetSandboxAvailability().IsAvailable
            ? [.. CodeAlta.Sandbox.SandboxProfiles.Names(_host.RuntimeService.ReadSandboxSettings().Profiles).Take(MaxListedPrompts)]
            : [];

    // The tags of the machine as its file says them; none when the file does not read.
    private IReadOnlyList<string> ReadTags()
    {
        try
        {
            return Server.FleetMachineLabels.Read(_host.CatalogOptions.FleetRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    // Each unreadable file once while it stays as it is: node.info is called again and again by the devices that watch the node.
    private void WarnUnreadableProjects(IReadOnlyList<UnreadableProjectFile> unreadable)
    {
        lock (_unreadableGate)
        {
            var now = unreadable.Select(static file => file.SourcePath + "\n" + file.Message).ToHashSet(StringComparer.Ordinal);
            foreach (var file in unreadable)
            {
                if (_warnedUnreadable.Contains(file.SourcePath + "\n" + file.Message)) continue;
                LogWarn($"The project file {file.SourcePath} cannot be read; its project is left out of node.info: {file.Message}");
            }

            _warnedUnreadable.Clear();
            _warnedUnreadable.UnionWith(now);
        }
    }

    /// <summary>The most providers, and models of a provider, <c>node.info</c> lists.</summary>
    internal const int MaxListedProviders = 32, MaxListedModels = 200;

    // How long node.info waits for the providers it prepares: one that takes longer is listed by a later call.
    private static readonly TimeSpan ProviderPreparationWait = TimeSpan.FromSeconds(5);

    // The providers that can run a session now: enabled, and ready at their last probe. A node prepares a provider when a
    // session first needs it: the enabled ones not prepared yet are prepared now, for a while, so that a person who starts
    // a session from another machine chooses among them. The default is the one a creation that names no provider takes
    // (ResolveProvider).
    private async Task<IReadOnlyList<FleetProviderInfo>> ReadyProvidersAsync(Identity.TrustedDevice? device, CancellationToken cancellationToken)
    {
        await PrepareProvidersAsync(cancellationToken).ConfigureAwait(false);

        // The sandbox the settings give a new session of each provider, with its default model.
        var ready = ReadyProviders(device);
        var described = new FleetProviderInfo[ready.Count];
        for (var index = 0; index < ready.Count; index++)
        {
            var provider = ready[index];
            string? sandbox = null;
            try
            {
                sandbox = (await _host.RuntimeService.ResolveSandboxAsync(null, provider.Key, provider.DefaultModelId, null, null, cancellationToken).ConfigureAwait(false)).Choice.Profile;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Unknown: the provider is listed without it.
            }

            described[index] = provider with { Sandbox = sandbox };
        }

        return described;
    }

    private async Task PrepareProvidersAsync(CancellationToken cancellationToken)
    {
        var initialization = _host.ModelProviderInitializationService;
        var preparing = initialization.CurrentStates
            .Where(static state => state.Descriptor.IsEnabled && state.Availability is ModelProviderAvailability.Unknown or ModelProviderAvailability.Probing)
            .Select(state => PrepareAsync(state.ProviderId)).ToArray();
        if (preparing.Length > 0)
        {
            try { await Task.WhenAll(preparing).WaitAsync(ProviderPreparationWait, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { /* Listed once ready, by a later call. */ }
        }

        async Task PrepareAsync(ModelProviderId provider)
        {
            try
            {
                _ = await initialization.GetModelsAsync(provider, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A provider that cannot be prepared is not ready: its state says why, and it is not listed.
                LogInfo($"The provider {provider.Value} could not be prepared: {exception.Message}");
            }
        }
    }

    // The work of another person than the owner is offered only the providers it may run with.
    private IReadOnlyList<FleetProviderInfo> ReadyProviders(Identity.TrustedDevice? device)
    {
        string? defaultKey;
        try { defaultKey = ResolveProvider(null, null, device).ProviderId.Value; }
        catch (FleetException) { defaultKey = null; }
        return [.. _host.ModelProviderInitializationService.CurrentStates
            .Where(state => state.Descriptor.IsEnabled && state.Availability == ModelProviderAvailability.Ready && AllowsProvider(device, state.Descriptor))
            .Take(MaxListedProviders)
            .Select(state => new FleetProviderInfo(state.ProviderId.Value,
                string.IsNullOrWhiteSpace(state.Descriptor.DisplayName) ? state.ProviderId.Value : state.Descriptor.DisplayName,
                string.Equals(state.ProviderId.Value, defaultKey, StringComparison.Ordinal),
                state.SelectedModelId ?? state.Descriptor.DefaultModelId,
                [.. state.Models.Take(MaxListedModels).Select(static model => new FleetModelInfo(model.Id, string.IsNullOrWhiteSpace(model.DisplayName) ? model.Id : model.DisplayName)
                {
                    ImageInput = AgentImageInputCapability.Read(model),
                    Efforts = [.. (model.SupportedReasoningEfforts ?? []).Take(8).Select(static effort => effort.ToString())],
                    DefaultEffort = model.DefaultReasoningEffort?.ToString(),
                })])
            {
                PermissionModes = RemotePermissionModes(state.ProviderId.Value, out var defaultMode),
                DefaultPermissionMode = defaultMode,
            })];
    }

    // The modes a session started from another device can be given on a provider: never one that asks less than the
    // mode its sessions run in without one (the settings of the provider, else what no mode means on this machine).
    private IReadOnlyList<string>? RemotePermissionModes(string providerKey, out string? defaultMode)
    {
        defaultMode = null;
        try
        {
            var choices = _host.Commands.GetNewSessionPermissionModes(providerKey);
            defaultMode = choices.DefaultMode;
            var ceiling = SessionPermissionModes.Rank(_host.RuntimeService.GetNewSessionPermissionMode(providerKey));
            return [.. choices.Modes.Where(mode => SessionPermissionModes.Rank(mode) <= ceiling)];
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    // The sessions as the desktop lists them: the snapshot of the owned workspace (WorkspaceReads), the project and the
    // space the journal header records, and the title lists show (SessionRuntimeService.ListedTitle).
    private async Task<FleetSessionListResult> ListSessionsAsync(FleetNodeCall call, FleetSessionListParams parameters, CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(parameters.Limit ?? 100, 1, MaxListedSessions);
        OwnedWorkspaceSnapshot snapshot;
        try
        {
            snapshot = await _host.WorkspaceReads.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OwnedWorkspaceBusyException)
        {
            throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "The node is busy reading its sessions.");
        }

        var listed = new List<(AgentSessionMetadata Session, string? ProjectId, string? SpaceId, string Title, bool Archived)>();
        // A session this node gave to another machine runs there: its read-only copy here is not listed. A Private
        // session is never listed to another machine.
        var movedAway = _host.RuntimeService.Relinquishments.ListRelinquished();
        foreach (var session in snapshot.Sessions.OrderByDescending(static value => value.UpdatedAt).ThenByDescending(static value => value.SessionId, StringComparer.Ordinal))
        {
            if (movedAway.Contains(session.SessionId) || session.ViewState?.Options?.Private == true) continue;
            // On a team machine a person sees only the sessions they started here.
            if (call.Device is { OwnSessionsOnly: true } device && !Principals.Owns(session.SessionId, device.PersonId, device.OrganizationId)) continue;
            var archived = session.ViewState?.Archived == true;
            if (archived && !parameters.IncludeArchived) continue;
            var (kind, project, space) = Scope(session, snapshot);
            if (parameters.ProjectId is { } projectId && !string.Equals(project?.Id, projectId, StringComparison.Ordinal)) continue;
            if (parameters.SpaceId is { } spaceId && !string.Equals(space ?? "default", spaceId, StringComparison.OrdinalIgnoreCase)) continue;
            listed.Add((session, project?.Id, space, SessionRuntimeService.ListedTitle(session, kind, project), archived));
            if (listed.Count > limit) break;
        }

        var page = listed.Take(limit).ToArray();
        var atWork = await _host.Commands.ReadSessionsAtWorkAsync([.. page.Select(static item => item.Session)]).ConfigureAwait(false);
        // A question, a command or a file change to allow, a conversation held elsewhere: the session waits for a person.
        var waiting = new HashSet<string>(await _host.ListSessionsWaitingForPersonAsync().ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
        // The place of the first run of each session that waits for a seat of the machine, and the load, decided now.
        var seats = await ReadSeatsAsync(cancellationToken).ConfigureAwait(false);
        var queued = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in seats.Queue)
        {
            if (item.SessionId is { } queuedSession) queued.TryAdd(queuedSession, item.Position);
        }

        return new FleetSessionListResult([.. page.Select(item => new FleetSessionSummary(item.Session.SessionId, item.Title, item.ProjectId, item.SpaceId,
            item.Session.ParentSessionId ?? item.Session.ViewState?.ParentSessionId, item.Session.ViewState?.ProviderKey ?? item.Session.ProviderKey,
            item.Session.ViewState?.ModelId ?? item.Session.ModelId, item.Session.CreatedAt, item.Session.UpdatedAt,
            item.Archived ? "archived" : waiting.Contains(item.Session.SessionId) ? "waiting" : atWork.Contains(item.Session.SessionId) ? "working" : "idle")
            {
                // A session an agent of another machine started names that machine: its parent is there.
                ParentMachineId = _agents.Find(item.Session.SessionId)?.ParentDeviceId,
                ParentMachineName = _agents.Find(item.Session.SessionId)?.ParentMachineName,
                QueuedPosition = queued.TryGetValue(item.Session.SessionId, out var position) ? position : null,
            })],
            listed.Count > limit)
        {
            Load = new FleetMachineLoad(seats.Working, seats.Queue.Count, seats.Limit),
        };
    }

    private static (SessionViewKind? Kind, ProjectDescriptor? Project, string? Space) Scope(AgentSessionMetadata session, OwnedWorkspaceSnapshot snapshot)
    {
        var space = session.SpaceId;
        if (!snapshot.SessionHeaders.TryGetValue(session.SessionId, out var header) || header.SessionId != session.SessionId
            || header.CreatedAt != session.CreatedAt || header.WorkingDirectory != session.WorkspacePath)
            return (null, null, space);
        space = header.SpaceId ?? space;
        if (header.Kind == SessionViewKind.GlobalSession && header.ProjectRef is null) return (SessionViewKind.GlobalSession, null, space);
        if (header.Kind == SessionViewKind.ProjectSession
            && ProjectCatalog.ResolveSessionProject(header.ProjectRef, session.WorkspacePath, snapshot.Projects) is { } project)
            return (SessionViewKind.ProjectSession, project, space);
        return (null, null, space);
    }

    private async Task<FleetSessionState> SessionStateAsync(FleetNodeCall call, FleetSessionRef parameters, CancellationToken cancellationToken)
        => await ReadSessionStateAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);

    private async Task<FleetSessionState> ReadSessionStateAsync(string id, CancellationToken cancellationToken)
    {
        var sessionId = await RequireRemoteSessionAsync(id, cancellationToken).ConfigureAwait(false);
        // The state a desktop shows, with the suggestion of the session as this node would show it (its entry's, or the one its
        // journal keeps once it has none), cut to its bound. The entry keeps what its last run suggested whatever the setting
        // says now: a node that shows none, or whose user turned them off since, carries none, and the entry keeps it.
        var state = await _host.RuntimeService.GetShownStateAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var (text, runId) = state.Entry is { } entry
            ? (entry.PromptSuggestion, entry.PromptSuggestionRunId)
            : (state.PromptSuggestion, state.PromptSuggestionRunId);
        var suggestion = _host.RuntimeService.ShowsPromptSuggestions && _configStore.LoadGlobalPromptSuggestions()
            ? AgentPromptSuggestionEvent.Normalize(text)
            : null;
        var tasks = state.Entry?.BackgroundTasks ?? state.BackgroundTasks;
        return new FleetSessionState(sessionId, state.RuntimeInstanceId, state.Entry?.AttachmentGeneration, state.Entry?.ActiveRunId,
            state.Entry?.QueueDrainInProgress ?? false)
        {
            PromptSuggestion = suggestion,
            PromptSuggestionRunId = suggestion is not null && IsSuggestionRunId(runId) ? runId : null,
            BackgroundTasks = tasks.Count > 0 ? [.. tasks.Take(MaximumBackgroundTasks).Select(ToBackgroundTask)] : null,
        };
    }

    // As many as a desktop shows: the tasks of the provider and the jobs of the session.
    private const int MaximumBackgroundTasks = 24;
    private const int MaximumTaskDescription = 512;

    private static FleetBackgroundTask ToBackgroundTask(SessionRuntimeBackgroundTask task)
        => new(task.TaskId, task.Kind,
            task.Description is { Length: > MaximumTaskDescription } described ? described[..MaximumTaskDescription] : task.Description,
            task.ToolCallId is { } call ? RuntimeDisplayProjection.CompactIdentifier(call) : null, task.StartedAt,
            task.Outcome switch { null => "running", AgentBackgroundTaskOutcome.Failed => "failed", AgentBackgroundTaskOutcome.Stopped => "stopped", _ => "completed" })
        { IsJob = task.IsJob, ExitCode = task.ExitCode, EndedAt = task.EndedAt };

    // The run of a suggestion as the desktop's runtime state takes an identity (SessionRuntimeStateRpc): trimmed, not blank,
    // at most 256 characters, without control characters or a broken surrogate pair. Another one is left out, never cut: the
    // suggestion goes without its run.
    private static bool IsSuggestionRunId(string? value)
    {
        if (value is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(value) || value != value.Trim()) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i])) return false;
            if (char.IsSurrogate(value[i]) && (!char.IsHighSurrogate(value[i]) || ++i == value.Length || !char.IsLowSurrogate(value[i]))) return false;
        }

        return true;
    }

    // Windows of the journal by cursor, read by the owned workspace as the desktop's history routes read them
    // (ReadHistoryTailPageAsync backward, ReadHistoryPageAsync forward), each record projected and cut to a bound.
    private async Task<FleetHistoryResult> HistoryAsync(FleetNodeCall call, FleetHistoryParams parameters, CancellationToken cancellationToken)
    {
        var sessionId = await RequireRemoteSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        var backward = parameters.Direction switch
        {
            null or "backward" => true,
            "forward" => false,
            _ => throw new FleetException(FleetErrorCodes.InvalidParams, null, "The direction of a history window is 'backward' or 'forward'."),
        };
        var events = parameters.Format switch
        {
            null or "entries" => false,
            "events" or "record" => true,
            _ => throw new FleetException(FleetErrorCodes.InvalidParams, null, "The format of a history window is 'entries', 'events' or 'record'."),
        };
        var singleRecord = parameters.Format == "record";
        var cursor = singleRecord || parameters.Cursor is null ? null : ParseCursor(sessionId, parameters.Cursor, backward);
        AgentSessionHistoryPage page;
        string? stamp = null;
        try
        {
            if (singleRecord)
            {
                if (parameters.Cursor is not { Length: > 0 and <= 19 }
                    || !long.TryParse(parameters.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                    throw new FleetException(FleetErrorCodes.InvalidParams, null, "A record read requires a nonnegative journal offset.");
                // A message/tool window reads the same whole record as the local desktop, not a projected or shortened history entry.
                var record = await _host.WorkspaceReads.ReadHistoryRecordAsync(sessionId, offset, cancellationToken).ConfigureAwait(false);
                if (record is null) return new FleetHistoryResult([], null, false) { Events = [] };
                using var json = JsonDocument.Parse(record.ToJson());
                return new FleetHistoryResult([], null, false) { Events = [new(offset, null, json.RootElement.Clone())] };
            }
            if (events && backward)
            {
                // The timeline route: the events with the end of their records and the revision, as the desktop reads them.
                if (cursor is null)
                {
                    var known = parameters.Known is { Length: > 0 and <= 512 } value ? value : null;
                    var tail = await _host.WorkspaceReads.ReadTimelineTailAsync(sessionId, known, cancellationToken).ConfigureAwait(false);
                    if (tail.Unchanged) return new FleetHistoryResult([], null, false) { Events = [], Stamp = tail.Stamp, Unchanged = true };
                    page = tail.Page!;
                    stamp = tail.Stamp;
                }
                else
                {
                    page = await _host.WorkspaceReads.ReadTimelinePageAsync(sessionId, cursor, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                page = backward
                    ? await _host.WorkspaceReads.ReadHistoryTailPageAsync(sessionId, cursor, cancellationToken).ConfigureAwait(false)
                    : await _host.WorkspaceReads.ReadHistoryPageAsync(sessionId, cursor, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OwnedWorkspaceBusyException)
        {
            throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "The node is busy reading histories.");
        }
        catch (AgentSessionHistoryException exception) when (exception.Code == "missing_session")
        {
            throw SessionNotFound(sessionId);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw SessionNotFound(sessionId);
        }
        catch (AgentSessionHistoryException exception) when (exception.Code is "invalid_cursor" or "history_changed")
        {
            throw new FleetException(FleetErrorCodes.InvalidParams, FleetErrorHints.Refresh, "The history changed since the cursor was given: read it again from its end.");
        }

        if (events) return EventsWindow(sessionId, page, backward, stamp);

        // Every record that fits: a window that would pass the budget ends before it, and its cursor resumes there.
        var entries = new List<FleetHistoryEntry>(page.Entries.Count);
        var budget = MaxHistoryWindowBytes;
        var ordered = backward ? page.Entries.Reverse() : page.Entries;
        AgentSessionHistoryEntry? stoppedAt = null;
        foreach (var entry in ordered)
        {
            var projected = Project(entry);
            var size = JsonSerializer.SerializeToUtf8Bytes(projected, FleetNodeJsonContext.Default.FleetHistoryEntry).Length;
            if (size > budget && entries.Count > 0)
            {
                stoppedAt = entry;
                break;
            }

            budget -= size;
            entries.Add(projected);
        }

        if (backward) entries.Reverse();
        var next = page.Next;
        if (stoppedAt is not null && (page.Next ?? (page.Revision is { } revision ? new AgentSessionHistoryCursor(sessionId, revision.Length, revision.LastWriteUtcTicks, 0) : null)) is { } basis)
        {
            // Backward, the next window ends before the oldest record kept; forward, it starts at the first record left out.
            var offset = backward ? entries[0].Offset : stoppedAt.Offset;
            next = offset > 0 && offset < basis.Length ? basis with { Offset = offset } : next;
        }

        return new FleetHistoryResult(entries, next is null ? null : FormatCursor(next, backward), next is not null);
    }

    // The journal's own events, as many as fit the budget of a window: one that would pass it ends the window before it
    // (backward, before the oldest kept; forward, at the first left out), and the cursor resumes there. A window that
    // is cut has no stamp: the next read of the latest window is a whole one.
    private static FleetHistoryResult EventsWindow(string sessionId, AgentSessionHistoryPage page, bool backward, string? stamp)
    {
        var events = new List<FleetHistoryEvent>(page.Entries.Count);
        var budget = MaxHistoryWindowBytes;
        var ordered = backward ? page.Entries.Reverse() : page.Entries;
        AgentSessionHistoryEntry? stoppedAt = null;
        foreach (var entry in ordered)
        {
            var json = entry.Event.ToJson();
            if (json.Length * 3 > budget && events.Count > 0)
            {
                stoppedAt = entry;
                break;
            }

            using var document = JsonDocument.Parse(json);
            budget -= json.Length * 3;
            events.Add(new FleetHistoryEvent(entry.Offset, backward ? entry.SourceEnd : null, document.RootElement.Clone()));
        }

        if (backward) events.Reverse();
        var next = page.Next;
        if (stoppedAt is not null && (page.Next ?? (page.Revision is { } revision ? new AgentSessionHistoryCursor(sessionId, revision.Length, revision.LastWriteUtcTicks, 0) : null)) is { } basis)
        {
            var offset = backward ? events[0].Offset : stoppedAt.Offset;
            next = offset > 0 && offset < basis.Length ? basis with { Offset = offset } : next;
            stamp = null;
        }

        return new FleetHistoryResult([], next is null ? null : FormatCursor(next, backward), next is not null)
        {
            Events = events,
            Revision = page.Revision is { } read ? new FleetHistoryRevision(read.Length, read.LastWriteUtcTicks) : null,
            Stamp = stamp,
        };
    }

    private static FleetHistoryEntry Project(AgentSessionHistoryEntry entry)
    {
        var value = entry.Event;
        var runId = value.RunId?.Value;
        return value switch
        {
            AgentContentCompletedEvent content => Entry("content", content.Kind.ToString(), content.Content) with { ActivityId = content.ContentId, ParentId = content.ParentActivityId },
            AgentContentDeltaEvent delta => Entry("contentDelta", delta.Kind.ToString(), delta.Delta) with { ActivityId = delta.ContentId, ParentId = delta.ParentActivityId },
            AgentActivityEvent activity => Entry("activity", activity.Kind.ToString(), activity.Message) with
            {
                Name = activity.Name, Phase = activity.Phase.ToString(), ActivityId = activity.ActivityId, ParentId = activity.ParentActivityId,
            },
            AgentErrorEvent error => Entry("error", null, error.Message),
            AgentNotesEvent notes => Entry("notes", notes.Kind.ToString(), notes.Markdown),
            AgentWorkflowEvent workflow => Entry("workflow", workflow.Kind.ToString(), workflow.Markdown ?? workflow.Title ?? workflow.Message) with
            {
                Name = workflow.WorkflowRunId, Phase = workflow.Status, ActivityId = workflow.ChildSessionId ?? workflow.StepId, ParentId = workflow.CallId,
            },
            AgentSessionUpdateEvent update => Entry("sessionUpdate", update.Kind.ToString(), null),
            _ => Entry("other", value.GetType().Name, null),
        };

        FleetHistoryEntry Entry(string type, string? kind, string? text)
        {
            var truncated = text is { Length: > MaxHistoryText };
            if (truncated)
            {
                var length = MaxHistoryText;
                if (char.IsHighSurrogate(text![length - 1])) length--;
                text = text[..length];
            }

            return new FleetHistoryEntry(entry.Offset, value.Timestamp, type, kind, text, truncated, runId);
        }
    }

    // A cursor is opaque to clients: its direction, then the journal revision and the offset of the store's cursor.
    private static string FormatCursor(AgentSessionHistoryCursor cursor, bool backward)
        => string.Create(CultureInfo.InvariantCulture, $"{(backward ? 'b' : 'f')}.{cursor.Length}.{cursor.LastWriteUtcTicks}.{cursor.Offset}");

    private static AgentSessionHistoryCursor ParseCursor(string sessionId, string text, bool backward)
    {
        var parts = text.Split('.');
        if (parts.Length != 4 || parts[0] != (backward ? "b" : "f")
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || length <= 0 || offset <= 0 || offset >= length || ticks > DateTime.MaxValue.Ticks)
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The history cursor is not one this node gave for that direction.");
        return new AgentSessionHistoryCursor(sessionId, length, ticks, offset);
    }

    private static string RequireSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > MaxSessionIdLength || sessionId != sessionId.Trim()
            || sessionId.Any(static c => char.IsControl(c) || c is '/' or '\\' or ':'))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "A session id is required.");
        return sessionId;
    }

    private static FleetException SessionNotFound(string sessionId)
        => new(FleetNodeErrorCodes.SessionNotFound, null, $"The node has no session '{sessionId}'.");

    // A session the node has, to drive: found as a resume finds it (which may add a transient project for its folder).
    private async Task<SessionViewDescriptor> RequireSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var id = await RequireRemoteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return await _host.RuntimeService.TryGetResumableSessionAsync(id, cancellationToken).ConfigureAwait(false) ?? throw SessionNotFound(id);
    }

    // A session the node has, to look at: found without changing anything of the node.
    private async Task<SessionViewDescriptor> RequireViewedSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var id = await RequireRemoteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return await _host.RuntimeService.TryGetRecoverableSessionAsync(id, cancellationToken).ConfigureAwait(false) ?? throw SessionNotFound(id);
    }

    // The one check of every call that names a session (the list filters the same way): a Private session is never
    // reachable from another machine (doc/fleet/sessions-across-machines.md), and it answers as a session the node does
    // not have, so that its existence is not told either.
    private async Task<string> RequireRemoteSessionAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var id = RequireSessionId(sessionId);
        if (await IsPrivateAsync(id, cancellationToken).ConfigureAwait(false)) throw SessionNotFound(id);
        return id;
    }

    // Private by the options its journal records (whatever its folder), or by those of its live entry.
    private async Task<bool> IsPrivateAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await _host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (metadata is null) return false;
            if (metadata.ViewState?.Options?.Private == true) return true;
            return (await _host.RuntimeService.GetSessionOptionsAsync(metadata.SessionId, cancellationToken).ConfigureAwait(false)).Private;
        }
        catch (ObjectDisposedException)
        {
            throw new FleetException(FleetNodeErrorCodes.NodeStopping, FleetErrorHints.Retry, "The node is stopping.");
        }
    }
}
