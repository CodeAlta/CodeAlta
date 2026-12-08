using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>Deletes sessions for a caller that names only the id of the session: the <c>alta</c> command, the phone.</summary>
public interface ISessionDeletion
{
    /// <summary>Reads a session and the sessions below it, as a deletion would find them; nothing is claimed.</summary>
    /// <param name="sessionId">Exact catalog session identity.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>The session and the sessions below it; null when the session is not in the catalog of this computer.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    Task<SessionTreeForDeletion?> ReadSessionTreeAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Tells which of these sessions something goes on in: a run, a queue, a question, a job, background work.</summary>
    /// <param name="sessionIds">The sessions to look at.</param>
    /// <returns>Those at work.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessionIds"/> is null.</exception>
    Task<IReadOnlySet<string>> ReadSessionsAtWorkAsync(IReadOnlyCollection<string> sessionIds);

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

/// <summary>A session and the sessions below it, as a deletion of them reads them before anything is deleted.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProjectId">Its project; null for a chat.</param>
/// <param name="WorkspacePath">Its folder, as the list of sessions has it.</param>
/// <param name="Members">The session first, then the sessions below it, each after its parent.</param>
public sealed record SessionTreeForDeletion(string SessionId, string? ProjectId, string WorkspacePath, IReadOnlyList<SessionTreeMember> Members)
{
    /// <summary>Gets the title of the session, as the lists show it.</summary>
    public string Title => Members[0].Title;

    /// <summary>Gets the sessions below the session.</summary>
    public IReadOnlyList<string> Descendants => [.. Members.Skip(1).Select(static member => member.SessionId)];
}

/// <summary>A session of a <see cref="SessionTreeForDeletion"/>.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ParentSessionId">The session it is shown under; null for the session the tree starts from.</param>
/// <param name="Title">Its title, as the lists show it.</param>
/// <param name="Archived">Whether it is archived.</param>
/// <param name="UpdatedAt">When it was last changed.</param>
/// <param name="ProjectId">Its project, which can differ from the one of the session above it; null for a chat, or for a
/// session whose folder or provider cannot be read.</param>
public sealed record SessionTreeMember(string SessionId, string? ParentSessionId, string Title, bool Archived, DateTimeOffset UpdatedAt, string? ProjectId);

public sealed partial class OwnedSessionCommandService : ISessionDeletion
{
    /// <inheritdoc/>
    public Task<SessionTreeForDeletion?> ReadSessionTreeAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _runtime.ReadSessionTreeForDeletionAsync(sessionId, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Reads the scope, the title and the descendants of the session, then deletes as the window's Delete does:
    /// the exclusive catalog-mutation reservation, a check of all of it again, no run stopped. No automatic retry.</remarks>
    public Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren)
        => DeleteSessionAsync(sessionId, withChildren, authorize: null);

    /// <inheritdoc/>
    public async Task<OwnedSessionTreeDeletion> DeleteSessionAsync(string sessionId, bool withChildren, Func<SessionViewDescriptor, ValueTask<bool>>? authorize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (await _runtime.ReadSessionTreeForDeletionAsync(sessionId, CancellationToken.None).ConfigureAwait(false) is not { } tree)
            return OwnedSessionTreeDeletion.Refused("session_missing");
        if (!withChildren && tree.Members.Count > 1)
            return OwnedSessionTreeDeletion.Refused("has_children", tree.Members[1].SessionId);
        return await DeleteCatalogSessionTreeAsync(tree.SessionId, tree.ProjectId, tree.WorkspacePath, tree.Title, tree.Descendants,
            authorize, localOnly: true).ConfigureAwait(false);
    }
}
