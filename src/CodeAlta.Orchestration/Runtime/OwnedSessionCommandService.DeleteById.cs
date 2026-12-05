using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>Deletes sessions for a caller that names only the id of the session: the <c>alta</c> command, the phone.</summary>
public interface ISessionDeletion
{
    /// <summary>
    /// Deletes a session, and with <paramref name="withChildren"/> every session below it. Nothing is deleted while one
    /// of them is at work, and a session that has sessions below it is not deleted without them.
    /// </summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="withChildren">Whether the sessions below it are deleted with it.</param>
    /// <returns>What was deleted; see <see cref="OwnedSessionTreeDeletion.Status"/>, which is <c>has_children</c> for a
    /// session that has sessions below it and was not asked to delete them.</returns>
    /// <exception cref="ArgumentException">The session is blank.</exception>
    Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren);

    /// <summary>Deletes by id, requiring authorization for every member of the exact tree before removing any of it.</summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="withChildren">Whether the sessions below it are deleted with it.</param>
    /// <param name="authorize">Checks each member's current scope after the tree is claimed. Null for an unrestricted caller.</param>
    /// <returns>What was deleted, or <c>not_authorized</c> if the caller cannot delete the entire tree.</returns>
    /// <exception cref="ArgumentException">The session is blank.</exception>
    Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren, Func<SessionViewDescriptor, ValueTask<bool>>? authorize);
}

public sealed partial class OwnedSessionCommandService : ISessionDeletion
{
    /// <inheritdoc/>
    /// <remarks>Reads the scope, the title and the descendants of the session, then deletes as the window's Delete does:
    /// the exclusive catalog-mutation reservation, a check of all of it again, no run stopped. No automatic retry.</remarks>
    public Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren)
        => DeleteSessionAsync(sessionId, withChildren, authorize: null);

    /// <inheritdoc/>
    public async Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren, Func<SessionViewDescriptor, ValueTask<bool>>? authorize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (await _runtime.ReadSessionDeletionTargetAsync(sessionId).ConfigureAwait(false) is not { } target)
            return OwnedSessionTreeDeletion.Refused("session_missing");
        if (!withChildren && target.Descendants.Count > 0)
            return OwnedSessionTreeDeletion.Refused("has_children", target.Descendants[0]);
        return await DeleteCatalogSessionTreeAsync(sessionId, target.ProjectId, target.WorkspacePath, target.Title, target.Descendants,
            authorize, localOnly: true).ConfigureAwait(false);
    }
}
