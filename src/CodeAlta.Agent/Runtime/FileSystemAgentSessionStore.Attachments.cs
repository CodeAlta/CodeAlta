namespace CodeAlta.Agent.Runtime;

public sealed partial class FileSystemAgentSessionStore
{
    /// <summary>
    /// Reads the records of the journal of a session that name attachments: its completed user messages and tool results
    /// that have a <c>localImage</c> or <c>localFile</c> item, or a legacy <c>attachments</c> list.
    /// </summary>
    /// <param name="sessionId">An existing session identifier, never a path.</param>
    /// <param name="cancellationToken">Cancels lookup, gate admission or reading.</param>
    /// <returns>The records with the offset of their line, in journal order; empty when the journal names no attachment.</returns>
    /// <remarks>
    /// The journal is read once, from its start to the length it has when the read starts: what a run appends in the
    /// meantime is not read. The other records are known by the start of their line and are never loaded, whatever
    /// their size. A record that is too large or cannot be parsed is left out (see
    /// <see cref="AgentJournalAttachmentRecordReader.ReadAsync"/>). The journal gate orders the read after admitted writes
    /// and is not held while reading.
    /// </remarks>
    /// <exception cref="ArgumentException">The session identifier is blank.</exception>
    /// <exception cref="AgentSessionHistoryException">
    /// The session is missing (<c>missing_session</c>), its journal is outside the sessions root (<c>outside_root</c>)
    /// or is not UTF-8 (<c>unsupported_format</c>).
    /// </exception>
    /// <exception cref="IOException">Journal access fails.</exception>
    /// <exception cref="UnauthorizedAccessException">Journal access is denied.</exception>
    /// <exception cref="OperationCanceledException">The read is canceled.</exception>
    public async Task<IReadOnlyList<AgentSessionHistoryEntry>> ReadAttachmentRecordsAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var path = await TryGetSessionFilePathAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionHistoryException("missing_session");
        return await AgentJournalHistoryReader.OpenContainedAsync(_layout.SessionsRootPath, path, async (contained, token) =>
        {
            // The gate only orders this read after admitted writes: the scan stops at the length captured here.
            var stamp = await _journalFile.WithPathLockAsync(contained, () => Task.FromResult(GetFileStamp(contained)), token).ConfigureAwait(false)
                ?? throw new AgentSessionHistoryException("missing_session");
            await using var stream = await OpenReadStreamAsync(contained, token).ConfigureAwait(false);
            return (IReadOnlyList<AgentSessionHistoryEntry>)await AgentJournalAttachmentRecordReader.ReadAsync(stream, stamp.Length, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }
}
