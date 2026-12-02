namespace CodeAlta.Orchestration.Runtime;

public sealed partial class OwnedSessionCommandService
{
    /// <summary>
    /// Moves an idle project session, with the sessions it started in the same project, to another project.
    /// Caller cancellation is owned by the waiting bridge only.
    /// </summary>
    /// <remarks>Uses the exclusive catalog-mutation reservation shared with deletion and provider selection: send
    /// admission and shutdown honor and drain it. Refuses a session that runs, waits for an answer, or runs
    /// remotely, rather than stopping it. No automatic retry is performed.</remarks>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="projectId">Exact identity of the project the session belongs to.</param>
    /// <param name="workspacePath">Exact folder of that project.</param>
    /// <param name="targetProjectId">Exact identity of the project to move the session to.</param>
    /// <param name="targetPath">Exact folder of that project.</param>
    /// <returns>What moved, and the status of the move (see <see cref="OwnedSessionMoveResult.Status"/>).</returns>
    /// <exception cref="ArgumentException">A required identity is blank.</exception>
    public Task<OwnedSessionMoveResult> MoveSessionAsync(string sessionId, string projectId, string workspacePath, string targetProjectId, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult(OwnedSessionMoveResult.Refused("closed"));
            if (_deleteWork is not null || IsOwnerBusy(sessionId)) return Task.FromResult(OwnedSessionMoveResult.Refused("busy"));
            if (Asks.List(sessionId).Head is not null) return Task.FromResult(OwnedSessionMoveResult.Refused("interaction_pending"));
            // Some journals may already have been rewritten on failure; the caller must inspect, never retry automatically.
            return ReserveCatalogWork(
                () => _runtime.MoveOwnedSessionAsync(sessionId, projectId, workspacePath, targetProjectId, targetPath, OwnerBusyOrAsking),
                static _ => OwnedSessionMoveResult.Refused("move_unconfirmed"),
                static result => result.Status,
                afterRelease: ReconnectMovedRemoteControl);
        }
    }

    // A moved session that was controlled remotely is attached again in its new folder, and its remote control
    // turned on there: the move ended its process, and the link it had. Nobody waits for it; the state of the
    // session says whether it connected.
    private void ReconnectMovedRemoteControl(OwnedSessionMoveResult result)
    {
        foreach (var moved in result.Moved)
            if (_runtime.RemoteControlWanted(moved.SessionId)) _ = ReconnectRemoteControlAsync(moved.SessionId);
    }

    /// <summary>
    /// Binds to the folder of their project the idle sessions recorded for that project in a folder that is gone, as
    /// when the folder of the project was moved and its file names the new one. Without it such a session is listed under
    /// no project and cannot be opened. A session at work or that waits for an answer is left for a later call.
    /// </summary>
    /// <remarks>Uses the exclusive catalog-mutation reservation shared with deletion and moves. No automatic retry is performed.</remarks>
    /// <returns>The sessions that now work in the folder of their project; <c>busy</c> when another change of the catalog runs.</returns>
    public Task<OwnedSessionMoveResult> FollowMovedProjectFoldersAsync()
    {
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult(OwnedSessionMoveResult.Refused("closed"));
            if (_deleteWork is not null) return Task.FromResult(OwnedSessionMoveResult.Refused("busy"));
            return ReserveCatalogWork(
                () => _runtime.FollowMovedProjectFoldersAsync(OwnerBusyOrAsking),
                static _ => OwnedSessionMoveResult.Refused("move_unconfirmed"),
                static result => result.Status);
        }
    }

    private async Task ReconnectRemoteControlAsync(string sessionId)
    {
        try { await SetRemoteControlAsync(sessionId, true).ConfigureAwait(false); }
        catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException or InvalidOperationException or NotSupportedException or IOException)
        {
            // The session stays where it was moved, with its remote control off: the window shows it off.
        }
    }

    // Whether this owner has work of the session going on. The caller holds the gate.
    private bool IsOwnerBusy(string sessionId)
        => _active.ContainsKey(sessionId) || _steering.Contains(sessionId) || _compacting.Contains(sessionId)
            || _abortingRuns.Contains(sessionId) || _remoteControlling.ContainsKey(sessionId) || _attachingForQueue.Contains(sessionId)
            || _operations.Values.Any(operation => !operation.Released && string.Equals(operation.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
}
