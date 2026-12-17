using CodeAlta.Agent;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>What giving sessions another space did.</summary>
/// <param name="Status"><c>ok</c>, or why nothing (or not everything) moved: <c>busy</c>, <c>closed</c>,
/// <c>session_in_use</c>, <c>interaction_pending</c>, <c>session_missing</c>, <c>requires_recovery</c>,
/// <c>move_partial</c> or <c>move_unconfirmed</c>.</param>
/// <param name="Moved">The sessions whose space changed.</param>
/// <param name="Skipped">The sessions that were left where they were because they were at work (a bulk move only).</param>
/// <param name="Warnings">What went wrong without stopping the move, in words.</param>
public sealed record OwnedSessionSpaceMoveResult(string Status, IReadOnlyList<string> Moved, IReadOnlyList<string> Skipped, IReadOnlyList<string> Warnings)
{
    private static readonly IReadOnlyDictionary<string, string> NoTitles = System.Collections.Frozen.FrozenDictionary<string, string>.Empty;

    /// <summary>Gets the titles of the sessions that moved or were left, by identifier (a move of the sessions of a project only).</summary>
    public IReadOnlyDictionary<string, string> Titles { get; init; } = NoTitles;

    internal static OwnedSessionSpaceMoveResult Refused(string status) => new(status, [], [], []);
}

public sealed partial class SessionRuntimeService
{
    // The command owner excludes new owned sends and queues while this runs. Each session is checked again by its
    // actor where its journal is rewritten and its attachment retired.
    internal Task<OwnedSessionSpaceMoveResult> MoveOwnedSessionToSpaceAsync(string sessionId, string spaceId, Func<string, bool> ownerBusy)
        => AdmitAsync(() => MoveOwnedSessionToSpaceBodyAsync(sessionId, spaceId, ownerBusy), CancellationToken.None);

    // The chats of a space that is gone go to another space, the default one: those at work are left, and read as in
    // the default space all the same, since their space no longer exists.
    internal Task<OwnedSessionSpaceMoveResult> MoveOwnedSpaceChatsAsync(string fromSpaceId, string toSpaceId, Func<string, bool> ownerBusy)
        => AdmitAsync(() => MoveOwnedSpaceChatsBodyAsync(fromSpaceId, toSpaceId, ownerBusy), CancellationToken.None);

    // The sessions of a project that are in one space go to another one, the sessions they started with them: what
    // moving the project between spaces does with them. A session at work is left, with the sessions of its family.
    internal Task<OwnedSessionSpaceMoveResult> MoveOwnedProjectSessionsAsync(string projectId, string fromSpaceId, string toSpaceId, Func<string, bool> ownerBusy)
        => AdmitAsync(() => MoveOwnedProjectSessionsBodyAsync(projectId, fromSpaceId, toSpaceId, ownerBusy), CancellationToken.None);

    private async Task<OwnedSessionSpaceMoveResult> MoveOwnedSessionToSpaceBodyAsync(string sessionId, string spaceId, Func<string, bool> ownerBusy)
    {
        var all = await ListStoredSessionsAsync().ConfigureAwait(false);
        var members = SessionFamily(sessionId, all);
        if (members.Count == 0) return OwnedSessionSpaceMoveResult.Refused("session_missing");
        foreach (var member in members)
        {
            if (RefuseIfHeldElsewhere(member) is { } inUse) return OwnedSessionSpaceMoveResult.Refused(inUse);
            if (ownerBusy(member)) return OwnedSessionSpaceMoveResult.Refused("busy");
            var refusal = await GetActorForWork(member).QueryAsync(token => new ValueTask<string?>(MoveRefusalAsync(member, token)), CancellationToken.None)
                .ConfigureAwait(false);
            if (refusal is not null) return OwnedSessionSpaceMoveResult.Refused(refusal);
        }

        // The sessions it started first and the session last, as a move to another project.
        var moved = new List<string>();
        var warnings = new List<string>();
        var knownPrompts = new KnownPromptNames(this);
        for (var index = members.Count - 1; index >= 0; index--)
        {
            var status = await MoveOneSessionToSpaceGuardedAsync(members[index], spaceId, ownerBusy, moved, warnings, knownPrompts).ConfigureAwait(false);
            if (status != "ok") return new(moved.Count == 0 ? status : "move_partial", moved, [], warnings);
        }

        return new("ok", moved, [], warnings);
    }

    private async Task<OwnedSessionSpaceMoveResult> MoveOwnedSpaceChatsBodyAsync(string fromSpaceId, string toSpaceId, Func<string, bool> ownerBusy)
    {
        var chats = (await ListStoredSessionsAsync().ConfigureAwait(false))
            .Where(session => session.Kind == SessionViewKind.GlobalSession && string.Equals(session.SpaceId, fromSpaceId, StringComparison.Ordinal))
            .Select(static session => session.SessionId).ToArray();
        var moved = new List<string>();
        var skipped = new List<string>();
        var warnings = new List<string>();
        var knownPrompts = new KnownPromptNames(this);
        foreach (var chat in chats)
        {
            var status = await MoveOneSessionToSpaceGuardedAsync(chat, toSpaceId, ownerBusy, moved, warnings, knownPrompts).ConfigureAwait(false);
            if (status != "ok") skipped.Add(chat);
        }

        return new("ok", moved, skipped, warnings);
    }

    private async Task<OwnedSessionSpaceMoveResult> MoveOwnedProjectSessionsBodyAsync(string projectId, string fromSpaceId, string toSpaceId, Func<string, bool> ownerBusy)
    {
        var spaces = await _spaceCatalog.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        var project = (await _projectCatalog.LoadAsync(CancellationToken.None).ConfigureAwait(false))
            .FirstOrDefault(value => string.Equals(value.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (project is null) return OwnedSessionSpaceMoveResult.Refused("session_missing");
        var all = await ListStoredSessionsAsync().ConfigureAwait(false);
        var candidates = all.Where(session => session.Kind == SessionViewKind.ProjectSession
                && string.Equals(session.ProjectRef, project.Id, StringComparison.OrdinalIgnoreCase)
                && IsInSpaceForProjectMove(session.SpaceId, project, spaces, fromSpaceId, toSpaceId))
            .ToDictionary(static session => session.SessionId, StringComparer.OrdinalIgnoreCase);
        var moved = new List<string>();
        var skipped = new List<string>();
        var warnings = new List<string>();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownPrompts = new KnownPromptNames(this);
        // A family is a session whose parent does not move, with the sessions below it that move too: the same unit
        // as a move to a space, so that a session and the sessions it started stay together.
        foreach (var root in candidates.Values.Where(session => session.ParentSessionId is null || !candidates.ContainsKey(session.ParentSessionId))
            .OrderBy(static session => session.CreatedAt).ToArray())
        {
            if (!done.Add(root.SessionId)) continue;
            var members = new List<string> { root.SessionId };
            for (var index = 0; index < members.Count; index++)
            {
                foreach (var child in candidates.Values)
                {
                    if (string.Equals(child.ParentSessionId, members[index], StringComparison.OrdinalIgnoreCase) && done.Add(child.SessionId)) members.Add(child.SessionId);
                }
            }

            var refused = false;
            foreach (var member in members)
            {
                if (RefuseIfHeldElsewhere(member) is not null || ownerBusy(member)
                    || await GetActorForWork(member).QueryAsync(token => new ValueTask<string?>(MoveRefusalAsync(member, token)), CancellationToken.None)
                        .ConfigureAwait(false) is not null)
                {
                    refused = true;
                    break;
                }
            }

            if (refused)
            {
                skipped.AddRange(members);
                continue;
            }

            // The sessions it started first and the session last, as a move to a space.
            for (var index = members.Count - 1; index >= 0; index--)
            {
                var status = await MoveOneSessionToSpaceGuardedAsync(members[index], toSpaceId, ownerBusy, moved, warnings, knownPrompts).ConfigureAwait(false);
                if (status != "ok") skipped.Add(members[index]);
            }
        }

        var titles = moved.Concat(skipped).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static id => id, id => candidates[id].Title, StringComparer.OrdinalIgnoreCase);
        return new("ok", moved, skipped, warnings) { Titles = titles };
    }

    /// <summary>
    /// Tells whether a session of a project is in a space for a move of the project out of it: a session that records
    /// the space, the default one for a session that records a space that no longer exists. A session created before
    /// sessions had a space is in the default space when the project was in no other space before it joined the target.
    /// </summary>
    internal static bool IsInSpaceForProjectMove(string? recordedSpaceId, ProjectDescriptor project, IReadOnlyList<SpaceDescriptor> spaces,
        string fromSpaceId, string toSpaceId)
    {
        if (!string.IsNullOrWhiteSpace(recordedSpaceId)) return string.Equals(SpaceCatalog.ResolveSessionSpace(recordedSpaceId, null, spaces), fromSpaceId, StringComparison.Ordinal);
        if (!string.Equals(fromSpaceId, SpaceDescriptor.DefaultId, StringComparison.Ordinal)) return false;
        // It follows the spaces of its project: it is listed in the default space only while the project is in no other.
        return !SpaceDescriptor.NormalizeIds(project.Spaces).Any(id => !string.Equals(id, toSpaceId, StringComparison.Ordinal)
            && spaces.Any(space => string.Equals(space.Id, id, StringComparison.Ordinal)));
    }

    // The stored sessions as the lists read them, with what their journal says of their space.
    private async Task<IReadOnlyList<SessionViewDescriptor>> ListStoredSessionsAsync()
    {
        var projects = await _projectCatalog.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        var store = _sessionViewCatalog.JournalStore.CreateSessionStore();
        var sessions = new List<SessionViewDescriptor>();
        await foreach (var metadata in store.ListSessionsAsync(filter: null, cancellationToken: CancellationToken.None).ConfigureAwait(false))
        {
            if (TryCreateRecoverableSession(metadata, projects, resolveAgentPrompt: false) is { } session)
            {
                session.ParentSessionId ??= NormalizeOptionalText(metadata.ViewState?.ParentSessionId)
                    ?? (metadata.NoParent ? null : NormalizeOptionalText(metadata.CreatedBySessionId));
                sessions.Add(session);
            }
        }

        return sessions;
    }

    // The session and, below it, the sessions it started, the session first: they work together, in one space.
    private static IReadOnlyList<string> SessionFamily(string sessionId, IReadOnlyList<SessionViewDescriptor> all)
    {
        var root = all.FirstOrDefault(session => string.Equals(session.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        if (root is null || root.Kind is not (SessionViewKind.GlobalSession or SessionViewKind.ProjectSession)) return [];
        var members = new List<string> { root.SessionId };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.SessionId };
        for (var index = 0; index < members.Count; index++)
        {
            foreach (var candidate in all)
            {
                if (seen.Contains(candidate.SessionId) || !string.Equals(candidate.ParentSessionId, members[index], StringComparison.OrdinalIgnoreCase)) continue;
                seen.Add(candidate.SessionId);
                members.Add(candidate.SessionId);
            }
        }

        return members;
    }

    private async Task<string> MoveOneSessionToSpaceGuardedAsync(string sessionId, string spaceId, Func<string, bool> ownerBusy, List<string> moved, List<string> warnings,
        KnownPromptNames knownPrompts)
    {
        // A session another process runs keeps its space.
        if (!TryHoldForWrite(sessionId, out var lease)) return "session_in_use";
        using var held = lease;
        try
        {
            return await MoveOneSessionToSpaceAsync(sessionId, spaceId, ownerBusy, moved, warnings, knownPrompts).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (moved.Contains(sessionId, StringComparer.OrdinalIgnoreCase))
            {
                // Its journal was rewritten before what failed: it moved.
                warnings.Add($"The session {sessionId} changed space, but: {exception.Message}");
                return "ok";
            }

            warnings.Add($"The session {sessionId} did not change space: {exception.Message}");
            return exception is InvalidOperationException ? "requires_recovery" : "move_unconfirmed";
        }
    }

    private async Task<string> MoveOneSessionToSpaceAsync(string sessionId, string spaceId, Func<string, bool> ownerBusy, List<string> moved, List<string> warnings,
        KnownPromptNames knownPrompts)
    {
        if (ownerBusy(sessionId)) return "busy";
        var actor = GetActorForWork(sessionId);
        Task? retirement = null;
        var changed = false;
        var status = await actor.QueryAsync(async token =>
        {
            if (await MoveRefusalAsync(sessionId, token).ConfigureAwait(false) is { } refusal) return refusal;
            if (await ResolveOwnedSessionBodyAsync(sessionId, token, resolveAgentPrompt: false).ConfigureAwait(false) is not { } session) return "session_missing";
            if (string.Equals(session.SpaceId, spaceId, StringComparison.Ordinal)) return "ok";
            var family = await RuntimeFamilyOfKeyWrittenAsFamilyAsync(
                await _sessionViewCatalog.JournalStore.CreateSessionStore().GetSessionSummaryAsync(sessionId, token).ConfigureAwait(false), token).ConfigureAwait(false);
            await _sessionViewCatalog.JournalStore.MoveSessionToSpaceAsync(session, spaceId, family, token).ConfigureAwait(false);
            changed = true;
            if (_entries.TryGetValue(sessionId, out var entry))
            {
                // The attachment has the instructions, the tools and the resources of the old space: the next send
                // attaches the session again, in its new space.
                retirement = _forwarding.RetireAsync(entry.Attachment);
                if (_entries.TryRemove(sessionId, out _)) ReleaseEntryLeaseAfter(sessionId, retirement);
                _transitions[sessionId] = retirement;
            }

            return "ok";
        }, CancellationToken.None).ConfigureAwait(false);
        if (status != "ok" || !changed) return status;
        moved.Add(sessionId);

        // The space is changed: what follows never undoes it, and the transition of the retired attachment is always
        // removed, or the session could never be attached again.
        try
        {
            try
            {
                PublishSessionLifecycleEvent(sessionId);
                if (await ResolveOwnedSessionBodyAsync(sessionId, CancellationToken.None, knownPrompts: knownPrompts).ConfigureAwait(false) is { } session)
                    PublishSessionCatalogEvent(session);
                await _agentSessionCatalog.NotifySessionUpdatedAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                warnings.Add($"The session {sessionId} changed space, but the lists may show it in its old space until they are read again: {exception.Message}");
            }

            if (retirement is not null)
            {
                try
                {
                    await retirement.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    warnings.Add($"The session {sessionId} changed space, but its provider did not stop cleanly: {exception.Message}");
                }
            }
        }
        finally
        {
            if (retirement is not null)
            {
                await actor.QueryAsync(_ =>
                {
                    if (_transitions.TryGetValue(sessionId, out var current) && ReferenceEquals(current, retirement))
                        _transitions.TryRemove(sessionId, out var removed);
                    return ValueTask.FromResult(true);
                }, CancellationToken.None).ConfigureAwait(false);
                PublishSessionLifecycleEvent(sessionId);
            }
        }

        return "ok";
    }
}
