using CodeAlta.Agent;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class OwnedSessionCommandService
{
    internal Func<string, bool>? HasExternalQueuedSend { get; init; }

    /// <summary>Deletes an exact confirmed project and its journals, never the project's working files.</summary>
    /// <remarks>Reserves command admission until completion. A session of the project that runs, or retained commands, refuse deletion.
    /// A failure after removal starts can leave some sessions deleted; it must not be retried automatically.</remarks>
    /// <param name="projectId">Exact catalog identity.</param>
    /// <param name="projectPath">Exact catalog folder.</param>
    /// <param name="confirmedName">Project display name shown in the confirmation.</param>
    /// <param name="expectedArchived">Archive state shown in the confirmation.</param>
    /// <returns>ok, closed, busy, scope_missing, has_children, session_in_use or delete_unconfirmed.</returns>
    /// <exception cref="ArgumentException">A required identity or confirmation is blank.</exception>
    public Task<string> DeleteCatalogProjectAsync(string projectId, string projectPath, string confirmedName, bool expectedArchived)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedName);
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult("closed");
            // The reservation holds every session while the project is deleted. Work that already goes on refuses the
            // deletion only when it is of a session of the project, which the runtime asks about once it has read
            // them from disk: the sessions of the other projects go on.
            if (_deleteWork is not null) return Task.FromResult("busy");
            // A failure after removal starts can leave some sessions deleted; the caller must inspect, never retry automatically.
            return ReserveCatalogWork(
                () => _runtime.DeleteOwnedCatalogProjectAsync(projectId, projectPath, confirmedName, expectedArchived, OwnerBusyOrAsking),
                static _ => "delete_unconfirmed");
        }
    }

    /// <summary>Reserves one exact-session journal deletion. Caller cancellation is owned by the waiting bridge only.</summary>
    /// <remarks>Refuses retained commands and refuses active runtime sessions rather than terminating a run or losing queued work.</remarks>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="projectId">Exact project identity, or null for global scope.</param>
    /// <param name="workspacePath">Exact catalog workspace path.</param>
    /// <param name="confirmedTitle">User-confirmed current title.</param>
    /// <returns>
    /// ok, busy, closed, session_missing, has_children, queue_pending or delete_unconfirmed; or why the runtime has the session in use:
    /// held_elsewhere (another process holds its lease), session_moved (it moved or moves to another machine),
    /// transition_pending (its attachment is being attached, replaced or retired), cloud_work, run_active (a run this
    /// owner did not start), queue_draining, remote_control, background_running, session_in_use, or reattached (attached again
    /// while the deletion retired its attachment).
    /// </returns>
    /// <exception cref="ArgumentException">A required identity or confirmation is blank.</exception>
    public Task<string> DeleteCatalogSessionAsync(string sessionId, string? projectId, string workspacePath, string confirmedTitle)
        => DeleteCatalogSessionAsync(sessionId, projectId, workspacePath, confirmedTitle, requireRemoteAccess: false, hasQueuedSend: null);

    /// <summary>Deletes an exact session, optionally requiring it to remain reachable from another machine until removal.</summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="projectId">Exact project identity, or null for global scope.</param>
    /// <param name="workspacePath">Exact catalog workspace path.</param>
    /// <param name="confirmedTitle">User-confirmed current title.</param>
    /// <param name="requireRemoteAccess">
    /// The deletion is asked from another machine: refuse private sessions and sessions in an archived project, including changes
    /// while deletion is pending, and a session that waits (a question it asked, a queued prompt, Remote Control, background work).
    /// </param>
    /// <param name="hasQueuedSend">Whether an external queue holds a send for the session, checked with new work excluded; null when there is no such queue.</param>
    /// <returns>The deletion status; see the four-argument overload. An archived project returns <c>scope_missing</c> when remote access is required.</returns>
    /// <exception cref="ArgumentException">A required identity or confirmation is blank.</exception>
    public Task<string> DeleteCatalogSessionAsync(string sessionId, string? projectId, string workspacePath, string confirmedTitle, bool requireRemoteAccess,
        Func<string, bool>? hasQueuedSend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedTitle);
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult("closed");
            // A question the session asked is answered where it shows: another machine does not delete the session under it.
            if (_deleteWork is not null || IsOwnerBusy(sessionId) || requireRemoteAccess && Asks.List(sessionId).Head is not null) return Task.FromResult("busy");
            // The exact journal may already have been removed on failure; the caller must inspect, never retry automatically.
            return ReserveCatalogWork(
                () => _runtime.DeleteOwnedCatalogSessionAsync(sessionId, projectId, workspacePath, confirmedTitle, requireRemoteAccess, hasQueuedSend),
                static _ => "delete_unconfirmed");
        }
    }

    /// <summary>
    /// Deletes an exact confirmed session with every session below it (<see cref="SessionLineage.Descendants"/>), in
    /// any project, chat or space; never a project or its files.
    /// </summary>
    /// <remarks>Reserves command admission until completion. Nothing is deleted while one of the sessions is at work,
    /// or when its descendants are no longer the ones that were shown. A failure after the first removal can leave some
    /// sessions deleted; it must not be retried automatically.</remarks>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="projectId">Exact project identity, or null for global scope.</param>
    /// <param name="workspacePath">Exact catalog workspace path.</param>
    /// <param name="confirmedTitle">User-confirmed current title.</param>
    /// <param name="expectedDescendants">The descendants the user saw and confirmed.</param>
    /// <returns>What was deleted; see <see cref="OwnedSessionTreeDeletion"/> for the statuses.</returns>
    /// <exception cref="ArgumentException">A required identity or confirmation is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="expectedDescendants"/> is null.</exception>
    public Task<OwnedSessionTreeDeletion> DeleteCatalogSessionTreeAsync(string sessionId, string? projectId, string workspacePath, string confirmedTitle,
        IReadOnlyCollection<string> expectedDescendants)
        => DeleteCatalogSessionTreeAsync(sessionId, projectId, workspacePath, confirmedTitle, expectedDescendants, authorize: null, localOnly: false);

    private Task<OwnedSessionTreeDeletion> DeleteCatalogSessionTreeAsync(string sessionId, string? projectId, string workspacePath, string confirmedTitle,
        IReadOnlyCollection<string> expectedDescendants, Func<SessionViewDescriptor, ValueTask<bool>>? authorize, bool localOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedTitle);
        ArgumentNullException.ThrowIfNull(expectedDescendants);
        var descendants = expectedDescendants.ToArray();
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult(OwnedSessionTreeDeletion.Refused("closed"));
            if (_deleteWork is not null) return Task.FromResult(OwnedSessionTreeDeletion.Refused("busy"));
            // Some journals may already have been removed on failure; the caller must inspect, never retry automatically.
            return ReserveCatalogWork(
                () => _runtime.DeleteOwnedCatalogSessionTreeAsync(sessionId, projectId, workspacePath, confirmedTitle, descendants, OwnerBusyOrAsking,
                    authorize, localOnly, HasExternalQueuedSend),
                static _ => OwnedSessionTreeDeletion.Refused("delete_unconfirmed"),
                static deletion => deletion.Status);
        }
    }

    /// <summary>Tells which of these sessions something goes on in: a run, a queue, a question, a job, background work.</summary>
    /// <param name="sessionIds">The sessions to look at.</param>
    /// <returns>Those at work; a deletion of several sessions is refused while one of them is.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessionIds"/> is null.</exception>
    public Task<IReadOnlySet<string>> ReadSessionsAtWorkAsync(IReadOnlyCollection<string> sessionIds)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        return _runtime.ReadSessionsAtWorkAsync(sessionIds, CreateBusyOrAskingSnapshot());
    }

    /// <summary>
    /// Tells which of these sessions something goes on in (a run, a queue, a question, a job, background work),
    /// checking persisted queued prompts against the metadata the caller already holds.
    /// </summary>
    /// <param name="sessions">The sessions to look at, with their current listing metadata.</param>
    /// <returns>Those at work.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessions"/> is null.</exception>
    public Task<IReadOnlySet<string>> ReadSessionsAtWorkAsync(IReadOnlyCollection<AgentSessionMetadata> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return _runtime.ReadSessionsAtWorkAsync(sessions, CreateBusyOrAskingSnapshot());
    }

    // Snapshots owner-busy and pending-ask session sets once for a batch work check instead of locking/scanning per session.
    private Func<string, bool> CreateBusyOrAskingSnapshot()
    {
        HashSet<string> busy;
        lock (_gate)
        {
            busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in _active.Keys) busy.Add(id);
            foreach (var id in _steering) busy.Add(id);
            foreach (var id in _compacting) busy.Add(id);
            foreach (var id in _abortingRuns) busy.Add(id);
            foreach (var id in _remoteControlling.Keys) busy.Add(id);
            foreach (var id in _attachingForQueue) busy.Add(id);
            foreach (var operation in _operations.Values)
            {
                if (!operation.Released) busy.Add(operation.SessionId);
            }
        }

        foreach (var id in Asks.ListWaitingSessions()) busy.Add(id);
        return busy.Contains;
    }

    // Called under _gate. Reserves _deleteWork until work settles, clears the reservation under _gate first,
    // and then completes the reservation and caller task so immediate follow-up mutations never observe "busy".
    private Task<string> ReserveCatalogWork(Func<Task<string>> work, Func<Exception, string> onFailure, string? retiringSessionId = null)
        => ReserveCatalogWork<string>(work, onFailure, static status => status, beforeReleaseUnderGate: null, afterRelease: null, retiringSessionId: retiringSessionId);

    private Task<TResult> ReserveCatalogWork<TResult>(Func<Task<TResult>> work, Func<Exception, TResult> onFailure, Func<TResult, string> statusOf,
        Action<TResult>? beforeReleaseUnderGate = null, Action<TResult>? afterRelease = null, string? retiringSessionId = null)
    {
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _deleteWork = reservation.Task;
        _retiringSessionId = retiringSessionId;
        _ = RunReservedCatalogWorkAsync(work, onFailure, statusOf, beforeReleaseUnderGate, afterRelease, completion, reservation);
        return completion.Task;
    }

    private async Task RunReservedCatalogWorkAsync<TResult>(Func<Task<TResult>> work, Func<Exception, TResult> onFailure, Func<TResult, string> statusOf,
        Action<TResult>? beforeReleaseUnderGate, Action<TResult>? afterRelease, TaskCompletionSource<TResult> completion, TaskCompletionSource<string> reservation)
    {
        TResult result;
        try { result = await work().ConfigureAwait(false); }
        catch (Exception exception) { result = onFailure(exception); }

        lock (_gate)
        {
            beforeReleaseUnderGate?.Invoke(result);
            if (ReferenceEquals(_deleteWork, reservation.Task))
            {
                _deleteWork = null;
                _retiringSessionId = null;
            }
        }

        reservation.TrySetResult(statusOf(result));
        completion.TrySetResult(result);
        afterRelease?.Invoke(result);
    }
}
