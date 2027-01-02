using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Fleet;

internal sealed partial class RemoteSessionHost
{
    // The last revision of a session, for record reads on older nodes that only serve forward windows.
    private readonly ConcurrentDictionary<string, AgentHistoryRevision> _revisions = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <remarks>The projects and sessions of the last listing; the page's list is made from <see cref="Listing"/>.</remarks>
    public Task<OwnedWorkspaceSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        var listing = Listing;
        var projects = (listing.Info?.Projects ?? []).Select(static project => new ProjectDescriptor
        {
            Id = project.Id, Name = project.Name, DisplayName = project.Name, ProjectPath = project.Path,
        }).ToArray();
        var sessions = listing.Sessions.Select(static session => new AgentSessionMetadata(session.Id, session.CreatedAt, session.UpdatedAt, session.Title,
            ProviderKey: session.ProviderKey, ModelId: session.ModelId, ParentSessionId: session.ParentSessionId)).ToArray();
        return Task.FromResult(new OwnedWorkspaceSnapshot(projects, sessions));
    }

    /// <inheritdoc />
    public Task<AgentSessionHistoryPage> ReadHistoryPageAsync(string sessionId, AgentSessionHistoryCursor? cursor, CancellationToken cancellationToken)
        => ReadWindowAsync(sessionId, cursor, backward: false, cancellationToken);

    /// <inheritdoc />
    public Task<AgentSessionHistoryPage> ReadHistoryTailPageAsync(string sessionId, AgentSessionHistoryCursor? cursor, CancellationToken cancellationToken)
        => ReadWindowAsync(sessionId, cursor, backward: true, cancellationToken);

    /// <inheritdoc />
    public Task<AgentSessionHistoryPage> ReadTimelinePageAsync(string sessionId, AgentSessionHistoryCursor? cursor, CancellationToken cancellationToken)
        => ReadWindowAsync(sessionId, cursor, backward: true, cancellationToken);

    /// <inheritdoc />
    public async Task<OwnedTimelineTail> ReadTimelineTailAsync(string sessionId, string? knownStamp, CancellationToken cancellationToken)
    {
        var result = await ReadEventsAsync(new FleetHistoryParams(sessionId, null, "backward", "events", knownStamp), cancellationToken).ConfigureAwait(false);
        if (result.Unchanged) return new OwnedTimelineTail(null, knownStamp);
        return new OwnedTimelineTail(ToPage(sessionId, result, backward: true), result.Stamp);
    }

    /// <inheritdoc />
    /// <remarks>The source of a journal stays on its machine: a remote session has no source view.</remarks>
    public Task<AgentHistorySourceChunk> ReadHistorySourceAsync(AgentHistoryRevision revision, long start, long end, long offset, CancellationToken cancellationToken)
        => Task.FromException<AgentHistorySourceChunk>(new AgentSessionHistoryException("unsupported_format"));

    /// <inheritdoc />
    public async Task<AgentEvent?> ReadHistoryRecordAsync(string sessionId, long offset, CancellationToken cancellationToken)
    {
        if (offset < 0) throw new AgentSessionHistoryException("invalid_cursor");
        try
        {
            var result = await RequireClient().ReadHistoryAsync(new FleetHistoryParams(sessionId,
                offset.ToString(CultureInfo.InvariantCulture), "forward", "record"), cancellationToken).ConfigureAwait(false);
            return ToPage(sessionId, result, backward: false).Entries.FirstOrDefault(entry => entry.Offset == offset)?.Event;
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.InvalidParams && exception.Error.Hint is null)
        {
            // A node before 5.5 does not know the record format. Keep its existing read path, never a partial entry.
        }
        catch (FleetException exception) when (exception.Error.Code == FleetNodeErrorCodes.SessionNotFound)
        {
            throw new AgentSessionHistoryException("missing_session");
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.ServerBusy)
        {
            throw new OwnedWorkspaceBusyException();
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.InvalidParams)
        {
            throw new AgentSessionHistoryException("invalid_cursor");
        }
        if (offset == 0) return await ReadForwardAsync(null).ConfigureAwait(false);
        if (_revisions.TryGetValue(sessionId, out var cached) && offset < cached.Length)
        {
            try { return await ReadForwardAsync(cached).ConfigureAwait(false); }
            catch (AgentSessionHistoryException exception) when (exception.Code == "history_changed") { }
        }

        // A live row (or one restored by the page) may be newer than the last revision this host saw.
        // Refresh once. The tail usually already contains the record; older offsets need a forward read.
        var tail = await ReadTimelineTailAsync(sessionId, null, cancellationToken).ConfigureAwait(false);
        if (tail.Page?.Entries.FirstOrDefault(entry => entry.Offset == offset) is { } entry) return entry.Event;
        if (tail.Page?.Revision is not { } latest || offset >= latest.Length) throw new AgentSessionHistoryException("invalid_cursor");
        return await ReadForwardAsync(latest).ConfigureAwait(false);

        async Task<AgentEvent> ReadForwardAsync(AgentHistoryRevision? revision)
        {
            var cursor = revision is null ? null : Cursor('f', revision.Length, revision.LastWriteUtcTicks, offset);
            var result = await ReadEventsAsync(new FleetHistoryParams(sessionId, cursor, "forward", "events"), cancellationToken).ConfigureAwait(false);
            return ToPage(sessionId, result, backward: false).Entries.FirstOrDefault(entry => entry.Offset == offset)?.Event
                ?? throw new AgentSessionHistoryException("invalid_cursor");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The record names the file by a path of the machine; the machine serves the saved copy of that name from the folder
    /// of the session (<c>session.image</c>), whatever system it runs on. The type is read again from the bytes here.
    /// </remarks>
    public async Task<PromptImageReadResult> ReadPromptImageAsync(string sessionId, long offset, int index, CancellationToken cancellationToken)
    {
        AgentEvent? record;
        try { record = await ReadHistoryRecordAsync(sessionId, offset, cancellationToken).ConfigureAwait(false); }
        catch (AgentSessionHistoryException exception)
        {
            return new(exception.Code switch
            {
                "missing_session" => PromptImageReadStatus.MissingSession,
                "invalid_cursor" => PromptImageReadStatus.MissingRecord,
                _ => PromptImageReadStatus.ReadFailed,
            });
        }

        if (record is not AgentContentCompletedEvent { Kind: AgentContentKind.User or AgentContentKind.ToolOutput } message) return new(PromptImageReadStatus.MissingRecord);
        var recorded = PromptImageHistory.ReadImages(message.Details);
        if (index < 0 || index >= recorded.Count) return new(PromptImageReadStatus.MissingImage);
        var path = recorded[index].Path;
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var client = RequireClient();
        var answer = await new FleetMachineAlta(Machine.Name, _ => ValueTask.FromResult<FleetNodeClient?>(client))
            .InvokeAsync(["session", "image", sessionId, name], options: new PluginAltaInvocationOptions { MaxOutputBytes = PromptImageHistory.MaximumImageBytes / 3 * 4 + 64 * 1024 },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.ExitCode == AltaExitCodes.NotFound) return new(PromptImageReadStatus.MissingFile);
        if (answer.ExitCode != 0 || answer.Truncated) return new(PromptImageReadStatus.ReadFailed);
        byte[] bytes;
        try
        {
            using var lines = new StringReader(answer.TranscriptJsonl);
            string? base64 = null;
            while (lines.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "alta.session.image" && json.RootElement.TryGetProperty("base64", out var text))
                    base64 = text.GetString();
            }

            if (base64 is null) return new(PromptImageReadStatus.ReadFailed);
            bytes = Convert.FromBase64String(base64);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return new(PromptImageReadStatus.ReadFailed);
        }

        if (bytes.Length > PromptImageHistory.MaximumImageBytes) return new(PromptImageReadStatus.TooLarge);
        return PromptImageHistory.FindMediaType(bytes) is { } mediaType ? new(PromptImageReadStatus.Ok, mediaType, bytes) : new(PromptImageReadStatus.UnsupportedType);
    }

    /// <inheritdoc />
    /// <remarks>The machine lists them from its journal (<c>session attachments</c>); only the names of their files come back, never a path.</remarks>
    public async Task<SessionAttachmentList> ReadSessionAttachmentsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var client = RequireClient();
        var answer = await new FleetMachineAlta(Machine.Name, _ => ValueTask.FromResult<FleetNodeClient?>(client))
            .InvokeAsync(["session", "attachments", sessionId], options: new PluginAltaInvocationOptions { MaxOutputBytes = FleetSessionReads.MaxBytes },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.ExitCode == AltaExitCodes.NotFound) throw new AgentSessionHistoryException("missing_session");
        if (answer.ExitCode != 0 || answer.Truncated) throw new AgentSessionHistoryException("read_failed");
        return ParseAttachments(answer.TranscriptJsonl, sessionId, cancellationToken);
    }

    internal static SessionAttachmentList ParseAttachments(string transcript, string sessionId, CancellationToken cancellationToken)
    {
        var attachments = new List<SessionAttachmentEntry>();
        var seen = new HashSet<(long Offset, int Index, SessionAttachmentKind Kind)>();
        try
        {
            using var lines = new StringReader(transcript);
            while (lines.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length == 0) continue;
                using var json = JsonDocument.Parse(line);
                var entry = json.RootElement;
                if (!entry.TryGetProperty("type", out var type)) continue;
                // The summary ends the list: it says whether older attachments were left out.
                if (type.GetString() == "alta.session.attachments.summary")
                {
                    if (entry.GetProperty("count").GetInt32() != attachments.Count) throw new AgentSessionHistoryException("read_failed");
                    return new(attachments, entry.GetProperty("truncated").GetBoolean());
                }
                if (type.GetString() != "alta.session.attachments.entry") continue;
                // A machine of an older version lists images only, without their kind.
                var kind = !entry.TryGetProperty("kind", out var named) ? SessionAttachmentKind.Image : named.GetString() switch
                {
                    "file" => SessionAttachmentKind.File,
                    "image" => SessionAttachmentKind.Image,
                    _ => throw new AgentSessionHistoryException("read_failed"),
                };
                if (entry.GetProperty("sessionId").GetString() != sessionId || entry.GetProperty("offset").GetString() is not { Length: > 0 and <= 19 } offsetText
                    || offsetText.Any(static character => !char.IsAsciiDigit(character))
                    || !long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                    throw new AgentSessionHistoryException("read_failed");
                var index = entry.GetProperty("index").GetInt32();
                if (index < 0 || attachments.Count >= PromptImageHistory.MaximumListedAttachments || !seen.Add((offset, index, kind)))
                    throw new AgentSessionHistoryException("read_failed");
                attachments.Add(new(offset, index, kind,
                    entry.GetProperty("title").GetString() ?? "",
                    entry.GetProperty("mediaType").GetString() ?? (kind == SessionAttachmentKind.File ? "application/octet-stream" : "image/*"),
                    entry.GetProperty("fromUser").GetBoolean(),
                    entry.TryGetProperty("tool", out var tool) && tool.ValueKind == JsonValueKind.String ? tool.GetString() : null,
                    entry.GetProperty("timestamp").GetDateTimeOffset(), entry.GetProperty("id").GetString() ?? ""));
            }
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            throw new AgentSessionHistoryException("read_failed");
        }

        // A list without its summary was cut: it is not taken for the whole.
        throw new AgentSessionHistoryException("read_failed");
    }

    /// <inheritdoc />
    /// <remarks>The file is on the machine of the session: this computer cannot show it.</remarks>
    public Task<AttachedFileLocation> LocateAttachedFileAsync(string sessionId, long offset, int index, CancellationToken cancellationToken)
        => Task.FromResult(new AttachedFileLocation(PromptImageReadStatus.Remote, null));

    /// <inheritdoc />
    /// <remarks>The system prompt of a remote session stays on its machine.</remarks>
    public Task<AgentSystemPromptRecord> ReadSystemPromptAsync(string sessionId, long offset, CancellationToken cancellationToken)
        => Task.FromException<AgentSystemPromptRecord>(new AgentSessionHistoryException("unsupported_format"));

    private async Task<AgentSessionHistoryPage> ReadWindowAsync(string sessionId, AgentSessionHistoryCursor? cursor, bool backward, CancellationToken cancellationToken)
    {
        var direction = backward ? 'b' : 'f';
        var text = cursor is null ? null : Cursor(direction, cursor.Length, cursor.LastWriteUtcTicks, cursor.Offset);
        var result = await ReadEventsAsync(new FleetHistoryParams(sessionId, text, backward ? "backward" : "forward", "events"), cancellationToken).ConfigureAwait(false);
        return ToPage(sessionId, result, backward);
    }

    // A window of the journal's own events, with the errors of the node said as the history of this process says them.
    private async Task<FleetHistoryResult> ReadEventsAsync(FleetHistoryParams parameters, CancellationToken cancellationToken)
    {
        var client = RequireClient();
        try
        {
            return await client.ReadHistoryAsync(parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (FleetException exception) when (exception.Error.Code == FleetNodeErrorCodes.SessionNotFound)
        {
            throw new AgentSessionHistoryException("missing_session");
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.ServerBusy)
        {
            throw new OwnedWorkspaceBusyException();
        }
        catch (FleetException exception) when (exception.Error.Code == FleetErrorCodes.InvalidParams)
        {
            throw new AgentSessionHistoryException(exception.Error.Hint == FleetErrorHints.Refresh ? "history_changed" : "invalid_cursor");
        }
    }

    private AgentSessionHistoryPage ToPage(string sessionId, FleetHistoryResult result, bool backward)
    {
        var entries = new List<AgentSessionHistoryEntry>(result.Events?.Count ?? 0);
        foreach (var value in result.Events ?? [])
        {
            AgentEvent? read;
            try { read = ReadEvent(value.Event); }
            catch (JsonException) { read = null; }
            // An event this version does not read is left out, as the journal reader of this process leaves it out.
            if (read is null) continue;
            entries.Add(new AgentSessionHistoryEntry(value.Offset, read) { SourceEnd = value.End });
        }

        AgentHistoryRevision? revision = null;
        if (result.Revision is { } read2)
        {
            revision = new AgentHistoryRevision(sessionId, read2.Length, read2.LastWriteUtcTicks);
            _revisions[sessionId] = revision;
        }

        return new AgentSessionHistoryPage(entries, ParseCursor(sessionId, result.Next, backward ? 'b' : 'f'), false) { Revision = revision };
    }

    // An event of the journal of the node; a prompt this device sent gets back the key the page gave it.
    private AgentEvent? ReadEvent(JsonElement value)
    {
        if (_ownKeyPrefix is null) return value.Deserialize(AgentJsonSerializerContext.Default.AgentEvent);
        var text = value.GetRawText();
        if (text.Contains(_ownKeyPrefix, StringComparison.Ordinal)) text = text.Replace(_ownKeyPrefix, "\"clientRequestId\":\"", StringComparison.Ordinal);
        return JsonSerializer.Deserialize(text, AgentJsonSerializerContext.Default.AgentEvent);
    }

    private static string Cursor(char direction, long length, long ticks, long offset)
        => string.Create(CultureInfo.InvariantCulture, $"{direction}.{length}.{ticks}.{offset}");

    // The cursors of the node name the journal and the offset, as the cursors of this process do: they go to the page
    // and back unchanged in meaning.
    private static AgentSessionHistoryCursor? ParseCursor(string sessionId, string? text, char direction)
    {
        if (text is null) return null;
        var parts = text.Split('.');
        if (parts.Length != 4 || parts[0].Length != 1 || parts[0][0] != direction
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            throw new AgentSessionHistoryException("invalid_cursor");
        return new AgentSessionHistoryCursor(sessionId, length, ticks, offset);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The display of the node, as replacements of a display of this one session. The observation outlives the
    /// connection: when the channel closes it waits for the machine and watches again, from a new baseline.
    /// </remarks>
    public async IAsyncEnumerable<RuntimeDisplayReplacement> ObserveDisplayAsync(string sessionId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var watch = await StartWatchAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (watch is null) yield break;
            await using (watch)
            {
                var epoch = Guid.NewGuid();
                var first = true;
                while (await ReadAsync(watch, cancellationToken).ConfigureAwait(false) is { } display)
                {
                    yield return ToReplacement(epoch, display, first, _ownKey);
                    first = false;
                    if (display.IsClosed) break;
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                // The node ended the watch or the channel closed: the display comes back with the machine.
                try { await Task.Delay(_options.MinimumBackoff, _time, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
            }
        }
    }

    // The watch of a session once the machine is online; null when the node does not have the session.
    private async Task<FleetSessionWatch?> StartWatchAsync(string sessionId, CancellationToken cancellationToken)
    {
        while (true)
        {
            FleetNodeClient client;
            try { client = await WaitOnlineAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
            try
            {
                return await client.WatchAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (FleetException exception) when (exception.Error.Code is FleetNodeErrorCodes.SessionNotFound or FleetErrorCodes.Forbidden)
            {
                return null;
            }
            catch (Exception exception) when (exception is FleetException or IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
            {
                try { await Task.Delay(_options.MinimumBackoff, _time, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    private static async Task<FleetSessionDisplay?> ReadAsync(FleetSessionWatch watch, CancellationToken cancellationToken)
    {
        try
        {
            return await watch.Updates.WaitToReadAsync(cancellationToken).ConfigureAwait(false) && watch.Updates.TryRead(out var display) ? display : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    internal static RuntimeDisplayReplacement ToReplacement(Guid epoch, FleetSessionDisplay display, bool initial, string? ownKey = null)
    {
        // The display of the node keeps the texts of earlier runs, without their times: the page shows what it does not
        // find in the loaded timeline after it, so only the run of the session now (the one updated last) is given.
        var run = display.Lifecycle?.RunId ?? display.Text.LastOrDefault(static text => text.RunId is not null)?.RunId;
        var texts = ImmutableArray.CreateBuilder<RuntimeDisplayText>(display.Text.Count);
        foreach (var text in display.Text)
        {
            if (run is not null && text.RunId != run) continue;
            if (!Enum.TryParse<AgentContentKind>(text.Kind, out var kind)) continue;
            // A prompt this device sent is known to the page by its own key: the echo it shows is then the same message.
            var key = text.ClientRequestId is { } recorded && ownKey is not null && recorded.StartsWith(ownKey, StringComparison.Ordinal) ? recorded[ownKey.Length..] : text.ClientRequestId;
            texts.Add(new RuntimeDisplayText(text.RunId, text.ContentId, kind, text.Text, text.IsComplete, text.IsTruncated, false) { ClientRequestId = key });
        }

        var tools = ImmutableArray.CreateBuilder<RuntimeDisplayToolActivity>(display.Tools.Count);
        foreach (var tool in display.Tools)
        {
            if (run is not null && tool.RunId != run) continue;
            if (!Enum.TryParse<AgentActivityPhase>(tool.Phase, out var phase)) continue;
            tools.Add(new RuntimeDisplayToolActivity("fleet", tool.RunId, tool.ActivityId, phase, tool.Name, false));
        }

        RuntimeDisplayLifecycle? lifecycle = display.Lifecycle is { } life && Enum.TryParse<SessionLifecycleEventKind>(life.Kind, out var lifeKind)
            ? new RuntimeDisplayLifecycle(lifeKind, life.RunId, life.Message)
            : null;
        AgentSessionUpdateKind? status = display.StatusKind is { } statusKind && Enum.TryParse<AgentSessionUpdateKind>(statusKind, out var parsed) ? parsed : null;
        var session = new RuntimeDisplaySession(display.SessionId, display.Revision, lifecycle, display.QueuedPromptCount, null, status, display.StatusMessage,
            texts.ToImmutable(), false, 0, 0) { ToolActivities = tools.ToImmutable() };
        return new RuntimeDisplayReplacement(new RuntimeDisplaySnapshot(epoch, display.Revision, false, [session], 0, 0), initial,
            initial ? null : display.PreviousRevision, !initial && display.HasGap);
    }

    /// <inheritdoc />
    public async Task<SessionRuntimeCurrentState> ReadRuntimeStateAsync(string sessionId, CancellationToken cancellationToken)
    {
        var state = await RequireClient().GetSessionStateAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var summary = Listing.Sessions.FirstOrDefault(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        var provider = summary?.ProviderKey ?? "fleet";
        // The suggestion the machine shows, unless the user of this computer turned suggestions off.
        var suggestion = _options.ShowsPromptSuggestions?.Invoke() == true ? AgentPromptSuggestionEvent.Normalize(state.PromptSuggestion) : null;
        var suggestionRunId = suggestion is null ? null : state.PromptSuggestionRunId;
        if (state.AttachmentGeneration is { } generation and > 0)
        {
            return new SessionRuntimeCurrentState(state.RuntimeInstanceId, sessionId, false,
                new SessionRuntimeCurrentEntry(generation, false, false, state.ActiveRunId, state.QueueDrainInProgress, provider, provider, summary?.ModelId,
                    null, null, null)
                { PromptSuggestion = suggestion, PromptSuggestionRunId = suggestionRunId, BackgroundTasks = ToBackgroundTasks(state.BackgroundTasks) });
        }

        return new SessionRuntimeCurrentState(state.RuntimeInstanceId, sessionId, false, null)
        {
            PromptSuggestion = suggestion,
            PromptSuggestionRunId = suggestionRunId,
            BackgroundTasks = ToBackgroundTasks(state.BackgroundTasks),
        };
    }

    // A state this computer does not know reads as completed, which the window lists for a job only.
    private static IReadOnlyList<SessionRuntimeBackgroundTask> ToBackgroundTasks(IReadOnlyList<FleetBackgroundTask>? tasks)
        => tasks is null ? [] : [.. tasks.Select(static task => new SessionRuntimeBackgroundTask(task.TaskId, task.Kind, task.Description, task.ToolCallId, task.StartedAt,
            task.State switch { "running" => null, "failed" => AgentBackgroundTaskOutcome.Failed, "stopped" => AgentBackgroundTaskOutcome.Stopped, _ => AgentBackgroundTaskOutcome.Completed })
        { IsJob = task.IsJob, ExitCode = task.ExitCode, EndedAt = task.EndedAt })];

    /// <inheritdoc />
    /// <remarks>The scope the page names is the one of this window; the node checks its own.</remarks>
    public async Task<OwnedRuntimeObservation> ObserveRuntimeStateAsync(string sessionId, DateTimeOffset createdAt, string scope, string? projectId,
        string? projectPath, CancellationToken cancellationToken)
    {
        try
        {
            return new OwnedRuntimeObservation("ok", await ReadRuntimeStateAsync(sessionId, cancellationToken).ConfigureAwait(false));
        }
        catch (FleetException exception) when (exception.Error.Code == FleetNodeErrorCodes.SessionNotFound)
        {
            return new OwnedRuntimeObservation("metadata_unavailable", null);
        }
        catch (ObjectDisposedException)
        {
            return new OwnedRuntimeObservation("metadata_unavailable", null);
        }
    }

    /// <inheritdoc />
    /// <remarks>What a tool call writes is not followed across machines yet: its result shows in the timeline.</remarks>
    public IAsyncEnumerable<RuntimeToolOutputUpdate> ObserveToolOutputAsync(string sessionId, string activityId, CancellationToken cancellationToken)
        => AsyncEnumerable.Empty<RuntimeToolOutputUpdate>();
}
