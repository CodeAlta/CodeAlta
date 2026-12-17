using System.Text;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>A conversation in the side panel, without the turns it inherited.</summary>
public sealed record SideThread(string ForkId, DateTimeOffset UpdatedAt, IReadOnlyList<SideTurn> Turns);

/// <summary>One exchange in a side conversation.</summary>
public sealed record SideTurn(string Question, string Answer);

public sealed partial class SessionRuntimeService
{
    private const string SideRule = "This is a read-only side question. Answer it without changing files or state. Use shell commands only to inspect.";
    private const string QuestionMarker = "\n\nSide question: ";

    internal bool UsesSideFork(SessionViewDescriptor session)
    {
        var type = SelectionProviderOf(session.ResolvedProviderKey)?.ProviderType;
        return type is "anthropic" or "azure-openai" or "codex" or "copilot" or "xai" or "google-genai" or "vertex-ai" or "mistral" or "claude-code" or "codex-cli"
            || type?.StartsWith("openai-", StringComparison.Ordinal) == true;
    }

    internal async Task<(SessionViewDescriptor Fork, string Prompt)> PrepareSideForkAsync(SessionViewDescriptor source, string? forkId, string question, CancellationToken token)
    {
        if (forkId is not null)
        {
            var existing = await ChangeSideForkAsync(source.SessionId, forkId, SideAction.Open, token).ConfigureAwait(false);
            return (existing, question);
        }

        if (source.Hidden || source.Status == SessionViewStatus.Archived) throw new InvalidOperationException("The source session is not available.");
        var title = question.Split('\n', 2)[0].Trim();
        var result = await ForkSessionAsync(new SessionForkRequest
        {
            SessionId = source.SessionId,
            Title = title.Length > 100 ? title[..100] : title,
            SideForkOpened = DateTimeOffset.UtcNow.UtcTicks,
        }, token).ConfigureAwait(false);
        var fork = result.Session ?? throw new InvalidOperationException($"Could not create a side fork: {result.Status}.");
        var prompt = new StringBuilder(SideRule);
        if (result.NextTurn is { } running)
        {
            var history = await TryReadStoredLastTurnHistoryAsync(source, null, token).ConfigureAwait(false);
            var conversation = AgentSession.ReadConversation(history?.Where(item => item.RunId?.Value == running.RunId).ToArray() ?? []);
            prompt.Append("\n\nTurn in progress:\n").Append(SideQuestionTranscript.Build(conversation, SideQuestionTranscript.DefaultBudget));
        }

        if (RunAsks?.List(source.SessionId).Head is { } ask)
        {
            foreach (var item in ask.Request.Questions)
            {
                prompt.Append("\nPending question: ").Append(item.Question).Append(' ').Append(item.Description);
                foreach (var choice in item.Choices) prompt.Append("\n- ").Append(choice.Title).Append(' ').Append(choice.Description);
            }
        }

        foreach (var permission in await Permissions.ListAsync().ConfigureAwait(false))
        {
            if (permission.Handle.SessionId != source.SessionId) continue;
            prompt.Append("\nPending permission: ").Append(permission.Kind).Append(' ').Append(permission.Command).Append(' ').Append(permission.Reason);
            if (permission.GrantRoot is { } root) prompt.Append(' ').Append(root);
            if (permission.Skill is { } skill) prompt.Append(' ').Append(skill.Server).Append('/').Append(skill.Name);
            if (permission.Browser is { } browser) prompt.Append(' ').Append(browser.Browser).Append(' ').Append(browser.Site);
            if (permission.Credential is { } credential) prompt.Append(' ').Append(credential.Detail);
            if (permission.SessionDeletion is { } deletion) prompt.Append(' ').Append(deletion.Detail);
        }
        return (fork, prompt.Append(QuestionMarker).Append(question).ToString());
    }

    /// <summary>Reads the side panel from the hidden conversations of a session.</summary>
    public async Task<IReadOnlyList<SideThread>> ReadSideThreadsAsync(string sourceId, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var threads = new List<SideThread>();
        var rows = await ListSessionRowsAsync(_sessionViewCatalog.JournalStore.CreateSessionStore()).ConfigureAwait(false);
        foreach (var row in rows.Where(row => row.ViewState?.SideForkOpened is > 0 && row.ForkedFrom?.SessionId == sourceId).OrderByDescending(row => row.UpdatedAt))
        {
            var fork = await TryGetResumableSessionBodyAsync(row.SessionId, token, resolveAgentPrompt: false).ConfigureAwait(false);
            if (fork is not { Hidden: true }) continue;
            var turns = await ReadSessionTurnsAsync(row.SessionId, token).ConfigureAwait(false);
            if (turns is null) continue;
            // Start at the first side turn, not the (potentially large) history inherited from the source.
            var own = turns.Turns.Turns.Skip(row.ForkedFrom!.TurnCount).Select(turn => turn.RunId).ToArray();
            if (own.Length == 0) continue;
            var history = await AdmitAsync(() => TryReadStoredHistoryFromRunOwnedBodyAsync(fork, new AgentRunId(own[0]), token), token)
                .WaitAsync(token).ConfigureAwait(false);
            if (history is null) continue;
            var exchanges = new List<SideTurn>();
            foreach (var run in history.Where(item => item.RunId is { } id && own.Contains(id.Value)).GroupBy(item => item.RunId))
            {
                var question = run.OfType<AgentContentCompletedEvent>().FirstOrDefault(item => item.Kind == AgentContentKind.User)?.Content;
                if (question is null) continue;
                if (exchanges.Count == 0 && question.StartsWith(SideRule, StringComparison.Ordinal) && question.IndexOf(QuestionMarker, StringComparison.Ordinal) is >= 0 and var marker)
                    question = question[(marker + QuestionMarker.Length)..];
                exchanges.Add(new SideTurn(question, SessionOutcome.From(run.ToArray(), false).FinalMessage ?? string.Empty));
            }
            threads.Add(new SideThread(row.SessionId, row.UpdatedAt, exchanges));
        }
        return threads;
    }

    /// <summary>Shows the very session that answered, without a send. A standalone conversation is copied once.</summary>
    public async Task<string> ShowSideForkAsync(string sourceId, string? forkId, IReadOnlyList<SideTurn> thread, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (forkId is null)
        {
            var source = await TryGetResumableSessionAsync(sourceId, token).ConfigureAwait(false) ?? throw new KeyNotFoundException(sourceId);
            if (UsesSideFork(source) || thread.Count == 0) throw new InvalidOperationException("The thread is missing.");
            var (fork, prompt) = await PrepareSideForkAsync(source, null, thread[0].Question, token).ConfigureAwait(false);
            forkId = fork.SessionId;
            // The timeline uses completed content, while a provider replays raw messages. Append both, without a send.
            var provider = new ModelProviderId(fork.ResolvedProviderKey);
            var events = new List<AgentEvent>();
            for (var i = 0; i < thread.Count; i++)
            {
                var run = new AgentRunId(Guid.CreateVersion7().ToString());
                var now = DateTimeOffset.UtcNow;
                var text = i == 0 ? prompt : thread[i].Question;
                var answer = thread[i].Answer;
                events.Add(new AgentRawEvent(provider, forkId, now, AgentSession.UserMessageEventType, AgentSession.SerializeAgentInput(AgentInput.Text(text)), run));
                events.Add(new AgentContentCompletedEvent(provider, forkId, now, run, AgentContentKind.User, $"user:{Guid.CreateVersion7()}", null, text));
                events.Add(new AgentRawEvent(provider, forkId, now, AgentSession.AssistantMessageEventType,
                    AgentSession.SerializeLocalMessage(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(answer)])), run));
                events.Add(new AgentContentCompletedEvent(provider, forkId, now, run, AgentContentKind.Assistant, Guid.CreateVersion7().ToString(), null, answer));
                events.Add(new AgentSessionUpdateEvent(provider, forkId, now, run, AgentSessionUpdateKind.Idle, null));
            }
            using var lease = HoldForWrite(forkId);
            await _sessionViewCatalog.JournalStore.CreateSessionStore().AppendEventsAsync(fork.ProviderId, fork.ResolvedProviderKey, forkId, events, token).ConfigureAwait(false);
        }
        return (await ChangeSideForkAsync(sourceId, forkId, SideAction.Show, token).ConfigureAwait(false)).SessionId;
    }

    /// <summary>Makes a shown side fork independent. Its fork origin and prompt-cache lineage remain.</summary>
    public Task MakeSideForkIndependentAsync(string sourceId, string forkId, CancellationToken token = default)
        => ChangeSideForkAsync(sourceId, forkId, SideAction.Unlink, token);

    /// <summary>Records a visit to a thread, without touching other threads when the panel lists them.</summary>
    public Task OpenSideForkAsync(string sourceId, string forkId, CancellationToken token = default)
        => ChangeSideForkAsync(sourceId, forkId, SideAction.Open, token);

    /// <summary>Deletes only a hidden fork of this source.</summary>
    public Task DeleteSideForkAsync(string sourceId, string forkId, CancellationToken token = default)
        => ChangeSideForkAsync(sourceId, forkId, SideAction.Delete, token);

    private enum SideAction { Open, Show, Unlink, Delete }

    private async Task<SessionViewDescriptor> ChangeSideForkAsync(string sourceId, string forkId, SideAction action, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(forkId);
        var fork = await TryGetResumableSessionBodyAsync(forkId, token, resolveAgentPrompt: action != SideAction.Delete).ConfigureAwait(false);
        if (fork is null || fork.ForkedFrom?.SessionId != sourceId || fork.SideForkOpened is null || fork.Hidden == (action == SideAction.Unlink))
            throw new KeyNotFoundException("The side conversation is no longer available.");
        using var lease = HoldForWrite(forkId);
        if (action == SideAction.Delete)
        {
            if (OwnedSendActive?.Invoke(forkId) == true || await HasActiveRunAsync(fork, token).ConfigureAwait(false))
                await AbortTreeAsync(forkId, "side thread deleted", token).ConfigureAwait(false);
            await WhenSettledAsync(forkId, token).ConfigureAwait(false);
        }
        if (action is SideAction.Delete or SideAction.Unlink)
        {
            if (await HasActiveRunAsync(fork, token).ConfigureAwait(false)) throw new InvalidOperationException("The fork is running.");
            await DetachRuntimeSessionAsync(forkId, token).ConfigureAwait(false);
        }
        await GetActorForWork(forkId).QueryAsync(async ct =>
        {
            var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
            var row = await store.GetSessionAsync(forkId, ct).ConfigureAwait(false);
            // A simultaneous visit updates the timestamp but does not change the role.
            if (row?.ForkedFrom?.SessionId != sourceId || row?.ViewState?.SideForkOpened is not { } opened || (opened > 0) != fork.Hidden)
                throw new InvalidOperationException("The side conversation changed.");
            if (action == SideAction.Delete)
            {
                await DeleteProviderCopyAsync(row, ct).ConfigureAwait(false);
                if (!await _agentSessionCatalog.DeleteSessionAsync(forkId, ct).ConfigureAwait(false)) throw new IOException("Cannot delete the side fork.");
                lock (_identityGate) _retiredSessionIds.Add(forkId);
                return true;
            }
            var local = await ReadLatestLocalStateAsync(forkId, fork.CreatedAt, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException(forkId);
            local.SideForkOpened = action switch { SideAction.Open => DateTimeOffset.UtcNow.UtcTicks, SideAction.Show => 0, _ => null };
            fork.SideForkOpened = local.SideForkOpened;
            await _sessionViewCatalog.JournalStore.AppendStateAsync(fork, local, ct).ConfigureAwait(false);
            if (_entries.TryGetValue(forkId, out var entry)) entry.SideForkOpened = local.SideForkOpened;
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
        if (action == SideAction.Delete) NotifySessionDeleted(forkId);
        else
        {
            await _agentSessionCatalog.NotifySessionUpdatedAsync(forkId, CancellationToken.None).ConfigureAwait(false);
            if (!fork.Hidden) PublishSessionCatalogEvent(fork);
        }
        return fork;
    }

    private async Task DeleteProviderCopyAsync(AgentSessionMetadata row, CancellationToken token)
    {
        var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
        // Until the CLI has actually forked, the copied state still names the source transcript.
        if (await store.GetStateAsync(row.SessionId, token).ConfigureAwait(false) is not { ProviderBranch: null, ProviderSessionId: { } id } state
            || !Guid.TryParseExact(id, "D", out var conversation)
            || SelectionProviderOf(state.ProviderKey)?.ProviderType is not ("claude-code" or "codex-cli")) return;
        if (row.ForkedFrom is { } origin && Guid.TryParse((await store.GetStateAsync(origin.SessionId, token).ConfigureAwait(false))?.ProviderSessionId,
                out var sourceConversation) && sourceConversation == conversation) return;
        if ((row.WorktreePath ?? row.WorkspacePath) is { } folder)
            await _agentHub.DeleteSideForkCopyAsync(state.ProviderKey, conversation, folder, token).ConfigureAwait(false);
    }

    private Task DeleteSideForksAsync(string sourceId) => CleanSideForksAsync(DateTimeOffset.UtcNow, sourceId);

    internal async Task CleanSideForksAsync(DateTimeOffset now, string? removedSource = null)
    {
        var rows = await ListSessionRowsAsync(_sessionViewCatalog.JournalStore.CreateSessionStore()).ConfigureAwait(false);
        var sources = removedSource is null
            ? rows.Where(row => row.ViewState?.Archived != true).Select(row => row.SessionId).ToHashSet(StringComparer.Ordinal)
            : null;
        foreach (var row in rows)
        {
            if (row.ViewState?.SideForkOpened is not (> 0 and var opened)) continue;
            var source = row.ForkedFrom?.SessionId;
            if (removedSource is not null ? removedSource != source : source is not null && sources!.Contains(source) && opened >= now.AddDays(-7).UtcTicks) continue;
            await TryDeleteSideForkAsync(source!, row.SessionId).ConfigureAwait(false);
        }
    }

    private async Task TryDeleteSideForkAsync(string source, string fork)
    {
        try { await DeleteSideForkAsync(source, fork).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            // In use by another process, already shown or removed: the next startup retries any hidden orphan.
        }
    }
}
