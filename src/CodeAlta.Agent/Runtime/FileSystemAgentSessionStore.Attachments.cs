using CodeAlta.Core.IO;

namespace CodeAlta.Agent.Runtime;

public sealed partial class FileSystemAgentSessionStore
{
    /// <summary>
    /// Reads the records of the journal of a session that name attachments: its completed user messages and tool results
    /// that have a <c>localImage</c> or <c>localFile</c> item, or a legacy <c>attachments</c> list.
    /// </summary>
    /// <param name="sessionId">An existing session identifier, never a path.</param>
    /// <param name="cancellationToken">Cancels lookup, gate admission or reading.</param>
    /// <param name="visit">Receives each candidate record and its offset in journal order, without retaining past messages.</param>
    /// <remarks>
    /// The journal is read once, from its start to the length it has when the read starts: what a run appends in the
    /// meantime is not read. A record that is too large or cannot be parsed is left out (see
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
    internal async Task ReadAttachmentRecordsAsync(string sessionId, Action<AgentSessionHistoryEntry> visit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(visit);
        var path = await TryGetSessionFilePathAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionHistoryException("missing_session");
        await AgentJournalHistoryReader.OpenContainedAsync(_layout.SessionsRootPath, path, async (contained, token) =>
        {
            // The gate only orders this read after admitted writes: the scan stops at the length captured here.
            var stamp = await _journalFile.WithPathLockAsync(contained, () => Task.FromResult(GetFileStamp(contained)), token).ConfigureAwait(false)
                ?? throw new AgentSessionHistoryException("missing_session");
            await using var stream = await OpenReadStreamAsync(contained, token).ConfigureAwait(false);
            // OpenContainedAsync checks the spelling. A link below the sessions root must not substitute a different journal.
            var expected = Path.Combine(PhysicalPath.Resolve(_layout.SessionsRootPath), Path.GetRelativePath(_layout.SessionsRootPath, contained));
            if (!string.Equals(PhysicalPath.PathOf(stream.SafeFileHandle), expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new AgentSessionHistoryException("outside_root");
            await AgentJournalAttachmentRecordReader.ReadAsync(stream, stamp.Length, token, visit).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }
}
