using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Jobs;
using XenoAtom.Logging;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>What deleting a session with all its descendants did.</summary>
/// <param name="Status"><c>ok</c>, or why nothing (or not everything) was deleted: <c>busy</c>, <c>closed</c>,
/// <c>session_missing</c>, <c>descendants_changed</c>, <c>session_in_use</c>, <c>not_authorized</c>,
/// <c>remote_children</c>, <c>queue_pending</c>, <c>invalid_lineage</c>, <c>delete_partial</c> or <c>delete_unconfirmed</c>.</param>
/// <param name="Deleted">The sessions that were deleted, the descendants first and the session last.</param>
/// <param name="BlockingSessionId">The session that stopped the deletion: the one at work for <c>session_in_use</c>,
/// the one whose deletion failed or could not be confirmed for <c>delete_partial</c>; null otherwise.</param>
public sealed record OwnedSessionTreeDeletion(string Status, IReadOnlyList<string> Deleted, string? BlockingSessionId)
{
    internal static OwnedSessionTreeDeletion Refused(string status, string? blockingSessionId = null) => new(status, [], blockingSessionId);
}

public sealed partial class SessionRuntimeService
{
    // The command owner excludes new owned sends and queues while this runs; each session of the tree is claimed, as
    // the sessions of a deleted project are, before the first one is deleted.
    internal Task<OwnedSessionTreeDeletion> DeleteOwnedCatalogSessionTreeAsync(string sessionId, string? projectId, string workspacePath,
        string confirmedTitle, IReadOnlyCollection<string> expectedDescendants, Func<string, bool> isBusy,
        Func<SessionViewDescriptor, ValueTask<bool>>? authorize, bool localOnly, Func<string, bool>? hasQueuedSend)
        => AdmitAsync(() => DeleteOwnedCatalogSessionTreeBodyAsync(sessionId, projectId, workspacePath, confirmedTitle, expectedDescendants, isBusy,
            authorize, localOnly, hasQueuedSend),
            CancellationToken.None);

    // The sessions among these that something goes on in, as a deletion would find them; nothing is claimed.
    internal Task<IReadOnlySet<string>> ReadSessionsAtWorkAsync(IReadOnlyCollection<string> sessionIds, Func<string, bool> isBusy)
        => AdmitAsync<IReadOnlySet<string>>(async () =>
        {
            var atWork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sessionIds.Count == 0) return atWork;

            var pendingPermissions = await ReadPendingPermissionSessionsAsync().ConfigureAwait(false);
            var runningJobs = new HashSet<string>(Jobs.ListSessionsWithRunningJobs(), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remaining = new List<string>();
            foreach (var rawId in sessionIds)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(rawId, nameof(sessionIds));
                var id = rawId.Trim();
                if (!seen.Add(id)) continue;
                if (isBusy(id) || pendingPermissions.Contains(id) || runningJobs.Contains(id)
                    || await HasRuntimeWorkAsync(id).ConfigureAwait(false))
                {
                    atWork.Add(id);
                }
                else
                {
                    remaining.Add(id);
                }
            }

            if (remaining.Count > 0)
            {
                var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
                var listed = await store.GetListedSessionsAsync(remaining, CancellationToken.None).ConfigureAwait(false);
                foreach (var id in remaining)
                {
                    if (listed.TryGetValue(id, out var metadata) && HasQueuedPromptForDeletion(metadata))
                        atWork.Add(id);
                }
            }

            return atWork;
        }, CancellationToken.None);

    // Same as above, checking persisted queued prompts against metadata the caller already holds instead of reading SQLite per session.
    internal Task<IReadOnlySet<string>> ReadSessionsAtWorkAsync(IReadOnlyCollection<AgentSessionMetadata> sessions, Func<string, bool> isBusy)
        => AdmitAsync<IReadOnlySet<string>>(async () =>
        {
            var atWork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sessions.Count == 0) return atWork;

            var pendingPermissions = await ReadPendingPermissionSessionsAsync().ConfigureAwait(false);
            var runningJobs = new HashSet<string>(Jobs.ListSessionsWithRunningJobs(), StringComparer.OrdinalIgnoreCase);
            foreach (var session in sessions)
            {
                ArgumentNullException.ThrowIfNull(session);
                ArgumentException.ThrowIfNullOrWhiteSpace(session.SessionId, nameof(sessions));
                var id = session.SessionId.Trim();
                if (atWork.Contains(id)) continue;
                if (HasQueuedPromptForDeletion(session)
                    || isBusy(id) || pendingPermissions.Contains(id) || runningJobs.Contains(id)
                    || await HasRuntimeWorkAsync(id).ConfigureAwait(false))
                {
                    atWork.Add(id);
                }
            }

            return atWork;
        }, CancellationToken.None);

    private async Task<HashSet<string>> ReadPendingPermissionSessionsAsync()
    {
        var waiting = new HashSet<string>(
            await Permissions.ListWaitingSessionsAsync().ConfigureAwait(false),
            StringComparer.OrdinalIgnoreCase);
        foreach (var item in await Permissions.ListAsync().ConfigureAwait(false))
            waiting.Add(item.Handle.SessionId);
        return waiting;
    }

    // Checks the actor's work state without creating an actor for an idle session that has none.
    private async Task<bool> HasRuntimeWorkAsync(string sessionId)
    {
        if (TryGetActorForWork(sessionId, out var actor))
        {
            return await actor!.QueryAsync(
                _ => ValueTask.FromResult(DeleteWorkRefusal(sessionId, unseen: true) is not null),
                CancellationToken.None).ConfigureAwait(false);
        }

        if (_transitions.ContainsKey(sessionId) || _cloudWork.ContainsKey(sessionId) || _remoteControlWanted.ContainsKey(sessionId))
            return true;
        if (_entries.ContainsKey(sessionId))
        {
            return await GetActorForWork(sessionId).QueryAsync(
                _ => ValueTask.FromResult(DeleteWorkRefusal(sessionId, unseen: true) is not null),
                CancellationToken.None).ConfigureAwait(false);
        }

        return false;
    }

    // A session and the sessions below it as the tree deletion finds them, with what is shown of each before it is
    // deleted; nothing is claimed.
    internal Task<SessionTreeForDeletion?> ReadSessionTreeForDeletionAsync(string sessionId, CancellationToken cancellationToken)
        => AdmitAsync<SessionTreeForDeletion?>(async () =>
        {
            var all = await ListSessionRowsAsync(_sessionViewCatalog.JournalStore.CreateSessionStore()).ConfigureAwait(false);
            var root = all.FirstOrDefault(metadata => string.Equals(metadata.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
            if (root?.WorkspacePath is not { Length: > 0 } workspacePath) return null;
            var projects = await _projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (TryCreateRecoverableSession(root, projects, resolveAgentPrompt: false) is not { } session) return null;

            async Task<SessionTreeMember> MemberAsync(AgentSessionMetadata metadata, string? parent, SessionViewDescriptor? recovered)
            {
                var title = recovered is null ? ListedTitle(metadata, null, null) : ListedTitle(metadata, recovered.Kind, ProjectOf(recovered, projects));
                var archived = metadata.ViewState is { } state
                    ? state.Archived
                    : (await _sessionViewCatalog.JournalStore.ReadLatestStateAsync(metadata.SessionId, metadata.CreatedAt, cancellationToken).ConfigureAwait(false))?.Archived == true;
                return new(metadata.SessionId, parent, title, archived, metadata.UpdatedAt, recovered?.ProjectRef);
            }

            var members = new List<SessionTreeMember> { await MemberAsync(root, null, session).ConfigureAwait(false) };
            foreach (var descendant in SessionLineage.Descendants(root.SessionId, all))
                members.Add(await MemberAsync(descendant.Session, descendant.ParentSessionId,
                    TryCreateRecoverableSession(descendant.Session, projects, resolveAgentPrompt: false)).ConfigureAwait(false));
            return new SessionTreeForDeletion(root.SessionId, session.ProjectRef, workspacePath, members);
        }, cancellationToken);

    private async Task<OwnedSessionTreeDeletion> DeleteOwnedCatalogSessionTreeBodyAsync(string sessionId, string? projectId, string workspacePath,
        string confirmedTitle, IReadOnlyCollection<string> expectedDescendants, Func<string, bool> isBusy,
        Func<SessionViewDescriptor, ValueTask<bool>>? authorize, bool localOnly, Func<string, bool>? hasQueuedSend)
    {
        var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
        var all = await ListSessionRowsAsync(store).ConfigureAwait(false);
        var root = all.FirstOrDefault(metadata => metadata.SessionId == sessionId);
        if (root is null || await ValidateListedSessionAsync(root, projectId, workspacePath, confirmedTitle, CancellationToken.None).ConfigureAwait(false) != "ok")
            return OwnedSessionTreeDeletion.Refused("session_missing");

        // What is deleted is what the user saw: a child that came or went since then is shown first.
        var descendants = SessionLineage.Descendants(root.SessionId, all);
        var ids = descendants.Select(static descendant => descendant.Session.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!ids.SetEquals(expectedDescendants)) return OwnedSessionTreeDeletion.Refused("descendants_changed");
        var claims = new List<IDisposable>();
        try
        {
            // A moved-away child may leave a read-only journal here. Do not mistake its lease refusal for running work.
            var members = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase) { root.SessionId };
            if (localOnly && (members.Any(id => Relinquishments.Read(id) is not null) || RemoteChildren?.HasChildOf(members) == true))
                return OwnedSessionTreeDeletion.Refused("remote_children");
            foreach (var id in members)
            {
                if (!TryClaimForDeletion(id, isBusy, claims))
                    return OwnedSessionTreeDeletion.Refused("session_in_use", id);
            }

            // A child could have been created or moved before its parent's claim was taken. Check the claimed tree
            // before removing anything, using the same rows for lineage, authorization and persisted queues.
            all = await ListSessionRowsAsync(store).ConfigureAwait(false);
            root = all.FirstOrDefault(metadata => metadata.SessionId == sessionId);
            if (root is null || await ValidateListedSessionAsync(root, projectId, workspacePath, confirmedTitle, CancellationToken.None).ConfigureAwait(false) != "ok")
                return OwnedSessionTreeDeletion.Refused("session_missing");
            descendants = SessionLineage.Descendants(root.SessionId, all);
            if (!ids.SetEquals(descendants.Select(static descendant => descendant.Session.SessionId)))
                return OwnedSessionTreeDeletion.Refused("descendants_changed");
            if (localOnly && RemoteChildren?.HasChildOf(members) == true)
                return OwnedSessionTreeDeletion.Refused("remote_children");

            var tree = descendants.Select(static descendant => descendant.Session).Prepend(root).ToArray();
            if (authorize is not null)
            {
                var projects = await _projectCatalog.LoadAsync(CancellationToken.None).ConfigureAwait(false);
                var knownPrompts = new KnownPromptNames(this);
                foreach (var metadata in tree)
                {
                    if (TryCreateRecoverableSession(metadata, projects, knownPrompts) is not { } session) return OwnedSessionTreeDeletion.Refused("not_authorized");
                    if (metadata.ViewState is { } state) ApplyCachedSessionLocalState(session, state, knownPrompts);
                    if (!await authorize(session).ConfigureAwait(false)) return OwnedSessionTreeDeletion.Refused("not_authorized");
                }
            }

            foreach (var member in tree)
            {
                if (FolderOf(member) is null) return OwnedSessionTreeDeletion.Refused("session_missing", member.SessionId);
                if (await IsAtWorkAsync(member.SessionId).ConfigureAwait(false))
                    return OwnedSessionTreeDeletion.Refused("session_in_use", member.SessionId);
                if (HasQueuedPromptForDeletion(member) || hasQueuedSend?.Invoke(member.SessionId) == true)
                    return OwnedSessionTreeDeletion.Refused("queue_pending", member.SessionId);
            }

            // All recorded parent links count. Reverse display order alone can delete a parent before a child
            // displayed under another link, orphaning the child if a later deletion fails.
            if (OrderForDeletion(tree) is not { } ordered) return OwnedSessionTreeDeletion.Refused("invalid_lineage");
            var hidden = all.Where(row => row.ViewState?.SideForkOpened is > 0).ToLookup(row => row.ForkedFrom?.SessionId);
            var deleted = new List<string>();
            foreach (var member in ordered)
            {
                string result;
                try
                {
                    result = member.SessionId == root.SessionId
                        ? await DeleteOwnedCatalogSessionBodyAsync(root.SessionId, projectId, workspacePath, confirmedTitle, oneOfSeveral: true).ConfigureAwait(false)
                        : await DeleteOwnedCatalogSessionBodyAsync(member.SessionId, null, FolderOf(member)!, confirmedTitle, ids).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AgentSessionCacheLockedException
                    || deleted.Count != 0 && !OwnedProviderEventForwarding.HasRetention(exception))
                {
                    result = "delete_unconfirmed";
                    if (LogManager.IsInitialized) DeletionLog.Warn($"Deletion of session {member.SessionId} could not be confirmed ({exception.GetType().Name}).");
                }
                if (result != "ok") return new(deleted.Count == 0 ? result : "delete_partial", deleted, member.SessionId);
                lock (_identityGate) _retiredSessionIds.Add(member.SessionId);
                // The root cleans its hidden forks as a single deletion does. Descendants are
                // batch members, but unlike a project deletion their hidden forks are not in the batch.
                if (member.SessionId != root.SessionId)
                    foreach (var fork in hidden[member.SessionId])
                        await TryDeleteSideForkAsync(member.SessionId, fork.SessionId).ConfigureAwait(false);
                deleted.Add(member.SessionId);
            }

            return new("ok", deleted, null);
        }
        finally
        {
            foreach (var claim in claims) claim.Dispose();
        }
    }

    private static IReadOnlyList<AgentSessionMetadata>? OrderForDeletion(AgentSessionMetadata[] tree)
    {
        var known = tree.ToDictionary(static member => member.SessionId, StringComparer.OrdinalIgnoreCase);
        var childCounts = known.Keys.ToDictionary(static id => id, static _ => 0, StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in tree)
        {
            string[] links = [.. new[] { member.ParentSessionId, SessionLineage.CreatorLink(member), member.ViewState?.ParentSessionId }
                .OfType<string>().Where(known.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase)];
            parents.Add(member.SessionId, links);
            foreach (var parent in links) childCounts[parent]++;
        }

        var leaves = new Queue<AgentSessionMetadata>(tree.Reverse().Where(member => childCounts[member.SessionId] == 0));
        var ordered = new List<AgentSessionMetadata>(tree.Length);
        while (leaves.TryDequeue(out var leaf))
        {
            ordered.Add(leaf);
            foreach (var parent in parents[leaf.SessionId])
                if (--childCounts[parent] == 0) leaves.Enqueue(known[parent]);
        }
        return ordered.Count == tree.Length ? ordered : null;
    }

    private static string? FolderOf(AgentSessionMetadata metadata)
        => (metadata.Context?.Cwd ?? metadata.WorkspacePath) is var path && !string.IsNullOrWhiteSpace(path) ? path : null;

    // The session as the list shows it: in that scope, with that title. For a session that was never named, the title
    // is the first line of its summary.
    private async Task<string> ValidateListedSessionAsync(AgentSessionMetadata metadata, string? projectId, string workspacePath, string confirmedTitle,
        CancellationToken cancellationToken, bool requireRemoteAccess = false)
    {
        if (metadata.WorkspacePath != workspacePath) return "session_missing";
        var projects = await _projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        var session = TryCreateRecoverableSession(metadata, projects, resolveAgentPrompt: false);
        if (session is null || session.SessionId != metadata.SessionId || session.ProjectRef != projectId
            || session.Kind != (projectId is null ? SessionViewKind.GlobalSession : SessionViewKind.ProjectSession))
            return "session_missing";
        var project = ProjectOf(session, projects);
        if (requireRemoteAccess && project is { Archived: true }) return "scope_missing";
        return ListedTitle(metadata, session.Kind, project) == confirmedTitle ? "ok" : "session_missing";
    }
}
