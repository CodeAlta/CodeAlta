namespace CodeAlta.Orchestration.Runtime;

/// <summary>Archives sessions and takes them out of the archive.</summary>
public interface ISessionArchive
{
    /// <summary>
    /// Archives a session, or takes it out of the archive; with <paramref name="withChildren"/> the sessions below it
    /// too. A session at work, or one below it, cannot be archived.
    /// </summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="archived">Whether the session is archived (true) or restored (false).</param>
    /// <param name="withChildren">Whether the sessions below it are archived or restored with it.</param>
    /// <returns>What changed, and the status (see <see cref="SessionArchiveResult.Status"/>).</returns>
    /// <exception cref="ArgumentException">The session is blank.</exception>
    Task<SessionArchiveResult> SetSessionArchivedAsync(string sessionId, bool archived, bool withChildren);

    /// <summary>
    /// Archives a session with the sessions below it, only when every one of them is a session of one project
    /// (<see cref="SessionRuntimeService.ArchiveSessionFamilyWithinProjectAsync"/>).
    /// </summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="projectId">The project every session of the family must be of.</param>
    /// <returns>What changed, and the status: <c>outside_project</c> when a session of the family is not of the project.</returns>
    /// <exception cref="ArgumentException">The session or the project is blank.</exception>
    Task<SessionArchiveResult> ArchiveSessionFamilyWithinProjectAsync(string sessionId, string projectId);
}

public sealed partial class OwnedSessionCommandService : ISessionArchive
{
    /// <inheritdoc/>
    /// <remarks>Uses the exclusive catalog-mutation reservation shared with deletion and moves: send admission and
    /// shutdown honor and drain it. Refuses a session that runs, waits for an answer or has a send of this owner
    /// under way, rather than stopping it. No automatic retry is performed.</remarks>
    public Task<SessionArchiveResult> SetSessionArchivedAsync(string sessionId, bool archived, bool withChildren)
        => SetSessionArchivedAsync(sessionId, archived, withChildren, withinProject: null);

    /// <inheritdoc/>
    public Task<SessionArchiveResult> ArchiveSessionFamilyWithinProjectAsync(string sessionId, string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return SetSessionArchivedAsync(sessionId, archived: true, withChildren: true, projectId);
    }

    private Task<SessionArchiveResult> SetSessionArchivedAsync(string sessionId, bool archived, bool withChildren, string? withinProject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (_closed || _retained) return Task.FromResult(SessionArchiveResult.Refused("closed"));
            if (_deleteWork is not null) return Task.FromResult(SessionArchiveResult.Refused("busy"));
            if (archived && Asks.List(sessionId).Head is not null) return Task.FromResult(SessionArchiveResult.Refused("interaction_pending", sessionId));
            // Some journals may already have been written on failure; the caller must inspect, never retry automatically.
            return ReserveCatalogWork(
                () => withinProject is null
                    ? _runtime.SetOwnedSessionArchivedAsync(sessionId, archived, withChildren, OwnerBusyOrAsking)
                    : _runtime.ArchiveOwnedSessionFamilyWithinProjectAsync(sessionId, withinProject, OwnerBusyOrAsking),
                static _ => SessionArchiveResult.Refused("archive_unconfirmed"),
                static result => result.Status);
        }
    }
}
