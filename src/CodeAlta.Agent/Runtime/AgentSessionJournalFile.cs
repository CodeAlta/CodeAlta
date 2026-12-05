using System.Collections.Concurrent;
using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Agent.Runtime;

internal sealed class AgentSessionJournalFile
{
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private static readonly TimeSpan FileRetryDelay = TimeSpan.FromMilliseconds(10);
    // How many times the end of a journal is looked at while another writer changes it, before the write gives up.
    private const int MaximumEndLooks = 20;
    // How long a read waits for a journal it could repair: a read does not wait for a writer as an append does.
    private static readonly TimeSpan SeparationRetryTime = TimeSpan.FromSeconds(1);
    // One lock per journal, forgotten once no writer holds or waits for it.
    private readonly FilePathLocks _pathLocks = new();
    private readonly ConcurrentDictionary<string, NotesScanState> _notesScans = new(StringComparer.Ordinal);
    // The stamp each journal had when this instance last wrote it or looked at its end: a journal that still has it
    // ends with a line end, and its end is not looked at again.
    private readonly ConcurrentDictionary<string, JournalStamp> _wholeEnds = new(StringComparer.Ordinal);
    // The last record removed from the end of each journal: the stamp the journal had with it, and where it ends without it.
    private readonly ConcurrentDictionary<string, (JournalStamp Before, long Kept)> _removedEnds = new(StringComparer.Ordinal);
    // For the tests: called with the path of a journal whose end was just looked at and found whole, before the look
    // is trusted, where another writer can change the journal.
    internal Action<string>? EndLooked { get; set; }

    // The stamp each journal had when it was read whole for records to separate, and held none.
    private readonly ConcurrentDictionary<string, JournalStamp> _nothingJoined = new(StringComparer.Ordinal);

    public async Task AppendLinesAsync(
        string path,
        IReadOnlyList<string> lines,
        Encoding encoding,
        CancellationToken cancellationToken)
        => await AppendLinesIfAsync(
                path,
                lines,
                encoding,
                static (_, _) => Task.FromResult(true),
                cancellationToken)
            .ConfigureAwait(false);

    // Appends like AppendLinesAsync, and gives `appended` the journal as it was just before and just after, still under
    // the journal gate: whoever remembers what the journal held at the first stamp knows what it holds at the second.
    public async Task AppendLinesTrackedAsync(
        string path,
        IReadOnlyList<string> lines,
        Encoding encoding,
        Action<JournalAppend> appended,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(appended);
        if (lines.Count == 0)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");
        Directory.CreateDirectory(directory);

        await WithPathLockAsync(
                path,
                async () =>
                {
                    var before = await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                    var bytes = await AppendLinesCoreAsync(path, lines, encoding, cancellationToken).ConfigureAwait(false);
                    // A line is written with the line end of the platform, as StreamWriter.WriteLine does.
                    var written = 0L;
                    var newLine = encoding.GetByteCount(Environment.NewLine);
                    foreach (var line in lines) written += encoding.GetByteCount(line) + newLine;
                    appended(new JournalAppend(before, EndsWhole(path), written) { Bytes = bytes });
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task AppendLinesIfAsync(
        string path,
        IReadOnlyList<string> lines,
        Encoding encoding,
        Func<string, CancellationToken, Task<bool>> shouldAppendAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(shouldAppendAsync);
        if (lines.Count == 0)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");
        Directory.CreateDirectory(directory);

        await WithPathLockAsync(
                path,
                async () =>
                {
                    if (!await shouldAppendAsync(path, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                    await AppendLinesCoreAsync(path, lines, encoding, cancellationToken).ConfigureAwait(false);
                    EndsWhole(path);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task EnsureFirstLineAsync(
        string path,
        string firstLine,
        Encoding encoding,
        Func<string?, bool> isExpectedFirstLine,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(firstLine);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(isExpectedFirstLine);

        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");
        Directory.CreateDirectory(directory);

        await WithPathLockAsync(
                path,
                async () =>
                {
                    await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                    await EnsureFirstLineCoreAsync(path, firstLine, encoding, isExpectedFirstLine, cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task AppendLinesWithRequiredFirstLineAsync(
        string path,
        string firstLine,
        IReadOnlyList<string> lines,
        Encoding encoding,
        Func<string?, bool> isExpectedFirstLine,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(firstLine);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(isExpectedFirstLine);

        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");
        Directory.CreateDirectory(directory);

        await WithPathLockAsync(
                path,
                async () =>
                {
                    await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                    await EnsureFirstLineCoreAsync(path, firstLine, encoding, isExpectedFirstLine, cancellationToken).ConfigureAwait(false);
                    if (lines.Count == 0)
                    {
                        return;
                    }

                    await AppendLinesCoreAsync(path, lines, encoding, cancellationToken).ConfigureAwait(false);
                    EndsWhole(path);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Appends like AppendLinesWithRequiredFirstLineAsync, under the journal gate, and says what the journal was just before
    // and just after, with the bytes added at its end. `isFirstLineKnown` is asked with the stamp of the journal before the
    // write: when it answers that the journal is known to start with the expected line at that stamp, the first line is not
    // read again. Otherwise it is checked (and written when it is missing), and the result gives the line the journal starts
    // with. A first line put before existing records moves them: the append is then not continuous (see JournalAppend).
    public async Task<JournalFirstLineAppend> AppendLinesWithRequiredFirstLineTrackedAsync(
        string path,
        string firstLine,
        IReadOnlyList<string> lines,
        Encoding encoding,
        Func<string?, bool> isExpectedFirstLine,
        Func<JournalStamp?, bool> isFirstLineKnown,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(firstLine);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(isExpectedFirstLine);
        ArgumentNullException.ThrowIfNull(isFirstLineKnown);

        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");
        Directory.CreateDirectory(directory);

        return await WithPathLockAsync(
                path,
                async () =>
                {
                    var before = await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                    string? first = null;
                    byte[] prefix = [];
                    if (!isFirstLineKnown(before))
                    {
                        first = await EnsureFirstLineCoreAsync(path, firstLine, encoding, isExpectedFirstLine, cancellationToken).ConfigureAwait(false);
                        // A journal that was missing or empty now starts with the first line: it is part of what was added.
                        if (before is not { Length: > 0 } && JournalStamp.Read(path) is { Length: > 0 })
                        {
                            prefix = [.. encoding.GetPreamble(), .. encoding.GetBytes(firstLine + Environment.NewLine)];
                        }
                    }

                    var bytes = lines.Count == 0 ? [] : await AppendLinesCoreAsync(path, lines, encoding, cancellationToken).ConfigureAwait(false);
                    return new JournalFirstLineAppend(before, EndsWhole(path), first) { Bytes = prefix.Length == 0 ? bytes : [.. prefix, .. bytes] };
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task AppendLineAsync(
        string path,
        string line,
        Encoding encoding,
        CancellationToken cancellationToken)
        => AppendLinesAsync(path, [line], encoding, cancellationToken);

    // Notes use the existing journal gate, but never create a missing journal. Once the
    // stream is open and cancellation is checked, finish the single record and feedback
    // without caller cancellation: cancellation must not masquerade as a rollback.
    //
    // Every existing record must be valid before the append: a malformed tail must not become an
    // interior record that hides an acknowledged notes write. Records in the remembered notes
    // prefix were already deserialized and are not read again. The rest is read through `open`
    // without the journal gate, as a notes read does, which leaves only what is written in the
    // meantime to validate strictly on the append handle.
    public Task AppendNotesLineAsync(
        string path, string line, Encoding encoding, Func<string, CancellationToken, Task<Stream>> open,
        Func<Task> committed, CancellationToken cancellationToken)
        => AppendNotesLineAsync(
            path, line, encoding, open,
            static file => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, useAsync: true),
            committed, cancellationToken);

    // Opening the append handle is a parameter only for tests that record what is read through it.
    internal async Task AppendNotesLineAsync(
        string path, string line, Encoding encoding, Func<string, CancellationToken, Task<Stream>> open,
        Func<string, Stream> openAppend, Func<Task> committed, CancellationToken cancellationToken)
    {
        // Only for the prefix it remembers; the journal can still change before the append is admitted.
        await ReadLatestNotesAsync(path, open, cancellationToken).ConfigureAwait(false);
        var fullPath = Path.GetFullPath(path);
        var state = _notesScans.GetOrAdd(fullPath, static _ => new NotesScanState());
        // The scan state is taken before the journal gate, in the order a notes read takes them.
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WithPathLockAsync(path, async () =>
            {
                await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
                // Retry only opening, never a partially written record.
                await using (var stream = await RetryFileOperationAsync(
                    () => Task.FromResult(openAppend(path)), cancellationToken).ConfigureAwait(false))
                {
                    // Validate through the canonical parser on this same handle, before
                    // changing any bytes, with read-only file sharing requested.
                    var validated = await AgentJournalNotesReader.ScanAsync(
                        stream, state.Prefix, stream.Length, new FileInfo(fullPath).LastWriteTimeUtc.Ticks,
                        tolerateIncompleteTail: false, cancellationToken).ConfigureAwait(false);
                    if (!validated.Supported)
                    {
                        // Canonical writes are UTF-8. Tolerant reads may detect legacy BOMs, but
                        // appending UTF-8 to a different encoding would acknowledge unreadable notes.
                        throw new InvalidDataException("Notes cannot append to a non-UTF-8 journal. No journal bytes were changed.");
                    }

                    // The appended record is left to the next scan, which reads it back from the journal.
                    if (validated.Prefix is not null)
                    {
                        state.Prefix = validated.Prefix;
                    }

                    stream.Seek(0, SeekOrigin.End);
                    cancellationToken.ThrowIfCancellationRequested();
                    await using var writer = new StreamWriter(stream, encoding);
                    await writer.WriteLineAsync(line.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                EndsWhole(path);
                await committed().ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    // Appends notes as AppendNotesLineAsync does, for a journal whose records up to an offset the session index already
    // read: the prefix it gives is not read again, but for its guard, and only what follows it is validated on the
    // append handle. A null prefix validates every record. `committed` is given the append, with the bytes written.
    internal async Task AppendNotesLineIndexedAsync(
        string path, string line, Encoding encoding, AgentJournalNotesReader.Prefix? prefix,
        Func<string, Stream> openAppend, Func<JournalAppend, Task> committed, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(openAppend);
        ArgumentNullException.ThrowIfNull(committed);
        var fullPath = Path.GetFullPath(path);
        await WithPathLockAsync(path, async () =>
        {
            JournalAppend append;
            var before = await EndWithWholeRecordAsync(path, cancellationToken).ConfigureAwait(false);
            // Retry only opening, never a partially written record.
            await using (var stream = await RetryFileOperationAsync(
                () => Task.FromResult(openAppend(path)), cancellationToken).ConfigureAwait(false))
            {
                var validated = await AgentJournalNotesReader.ScanAsync(
                    stream, prefix, stream.Length, new FileInfo(fullPath).LastWriteTimeUtc.Ticks,
                    tolerateIncompleteTail: false, cancellationToken).ConfigureAwait(false);
                if (!validated.Supported)
                {
                    throw new InvalidDataException("Notes cannot append to a non-UTF-8 journal. No journal bytes were changed.");
                }

                var bytes = encoding.GetBytes(line + Environment.NewLine);
                stream.Seek(0, SeekOrigin.End);
                cancellationToken.ThrowIfCancellationRequested();
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                append = new JournalAppend(before, null, bytes.Length) { Bytes = bytes };
            }

            await committed(append with { After = EndsWhole(path) }).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    // Reads the latest notes event without rescanning what an earlier read of this journal already covered.
    // Every store sharing this instance shares the result: an unchanged journal (length and last-write time)
    // is answered without opening it, and a longer one is scanned only past the remembered prefix.
    public async Task<AgentJournalNotesReader.Result> ReadLatestNotesAsync(
        string path, Func<string, CancellationToken, Task<Stream>> open, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(open);
        var fullPath = Path.GetFullPath(path);
        var state = _notesScans.GetOrAdd(fullPath, static _ => new NotesScanState());
        // One scan per journal at a time, so a reader that waited reuses the finished scan instead of repeating it.
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The journal gate only orders this read after admitted writes. The scan runs outside it and stops at
            // the length captured here, so a long first scan delays neither history pages nor appends.
            var (length, lastWriteUtcTicks) = await WithPathLockAsync(path, () =>
            {
                var info = new FileInfo(fullPath);
                return info.Exists
                    ? Task.FromResult((info.Length, info.LastWriteTimeUtc.Ticks))
                    : throw new FileNotFoundException("The session journal does not exist.", fullPath);
            }, cancellationToken).ConfigureAwait(false);
            var previous = state.Prefix;
            if (previous is not null && previous.Offset == length && previous.LastWriteUtcTicks == lastWriteUtcTicks)
            {
                return new(true, previous.Latest, previous);
            }

            await using var stream = await open(path, cancellationToken).ConfigureAwait(false);
            var result = await AgentJournalNotesReader.ScanAsync(stream, previous, length, lastWriteUtcTicks, tolerateIncompleteTail: true, cancellationToken).ConfigureAwait(false);
            if (result.Prefix is not null)
            {
                state.Prefix = result.Prefix;
            }

            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    // Drops the remembered notes prefix of a journal that was deleted or rewritten in place.
    public void ForgetLatestNotes(string path)
        => _notesScans.TryRemove(Path.GetFullPath(path), out _);

    // A same-directory rename is the commit point. No canonical bytes are changed before it.
    // Used for idle provider selection only, not normal streaming event writes.
    internal Task ReplaceWithSnapshotsAsync(string path, AgentHistoryRevision expected, string? header,
        IReadOnlyList<string> snapshots, CancellationToken token)
        => WithPathLockAsync(path, async () =>
        {
            var temporary = path + ".selection-" + Guid.NewGuid().ToString("N");
            var notesKey = Path.GetFullPath(path);
            try
            {
                await using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var info = new FileInfo(path);
                if (original.Length != expected.Length || info.LastWriteTimeUtc.Ticks != expected.LastWriteUtcTicks)
                    throw new InvalidOperationException("The session changed before provider selection could commit.");
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
                    if (header is not null)
                    {
                        var count = 0;
                        while (original.ReadByte() is var value && value >= 0 && value != '\n')
                            if (++count > 128 * 1024) throw new InvalidDataException("Session header is oversized.");
                        await writer.WriteLineAsync(header.AsMemory(), token).ConfigureAwait(false);
                        await writer.FlushAsync(token).ConfigureAwait(false);
                    }
                    await original.CopyToAsync(output, token).ConfigureAwait(false);
                    // An extra empty line is harmless and prevents joining a final unterminated record.
                    await writer.WriteLineAsync(ReadOnlyMemory<char>.Empty, token).ConfigureAwait(false);
                    foreach (var line in snapshots) await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
                    await writer.FlushAsync(token).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                // Windows replacement needs the read handle closed. The shared journal gate
                // remains held; reject an externally changed path immediately before rename.
                await original.DisposeAsync().ConfigureAwait(false);
                info.Refresh();
                if (info.Length != expected.Length || info.LastWriteTimeUtc.Ticks != expected.LastWriteUtcTicks)
                    throw new InvalidOperationException("The session changed before journal replacement.");
                await StagedFileReplacement.MoveOverAsync(temporary, path).ConfigureAwait(false);
                // Nothing fallible follows the durable decision; caches reproject from the changed stamp.
                // A replaced header moves every later record, so the notes prefix is dropped rather than left to its guard.
                _notesScans.TryRemove(notesKey, out _);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }, token);

    // Before a write, under the journal gate: makes the journal end with a whole record, and returns its stamp. A
    // writer that stopped while it wrote (a crash, a power loss, which can also leave zeros in place of the last bytes)
    // leaves a last record without its line end. An append after it would join the two into one record that no reader
    // takes, in the middle of the journal. A last record that is whole only lacks its line end and is given it; any
    // other is cut off, which loses nothing a reader listed (see AgentJournalHistoryReader.TryDecode).
    // The look reads the last byte of the journal, and no more of a journal that ends with a line feed. It is skipped
    // for a journal this instance wrote last, or whose end a store vouches for (TrustEnd): a write of normal operation
    // reads no journal. A cut record that such a write follows is repaired by the read that meets it
    // (SeparateJoinedRecordsAsync).
    internal async Task<JournalStamp?> EndWithWholeRecordAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        var stamp = new JournalStamp(info.LastWriteTimeUtc, info.Length);
        if (info.Length == 0 || (_wholeEnds.TryGetValue(info.FullName, out var known) && known == stamp))
        {
            return stamp;
        }

        // A few looks: an end another writer changed meanwhile, and an end that was just repaired, are looked at again.
        for (var look = 1; look <= MaximumEndLooks; look++)
        {
            if (JournalStamp.Read(info.FullName) is not { } before)
            {
                return null;
            }

            // Read as any reader reads it: a journal that ends with its line feed, as nearly all do, is not opened for writing.
            var lineFeedAt = await RetryFileOperationAsync(
                    async () =>
                    {
                        await using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, useAsync: true);
                        var length = stream.Length;
                        if (length == 0)
                        {
                            return 0L;
                        }

                        var last = new byte[1];
                        stream.Position = length - 1;
                        return await stream.ReadAtLeastAsync(last, 1, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) == 1 && last[0] == (byte)'\n' ? length : -1L;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (lineFeedAt >= 0)
            {
                EndLooked?.Invoke(info.FullName);
                // Only the end that was looked at is remembered: the stamp the journal had before the look and still
                // has after it, with the length whose last byte was read.
                if (before.Length == lineFeedAt && JournalStamp.Read(info.FullName) == before)
                {
                    _wholeEnds[info.FullName] = before;
                    return before;
                }

                continue;
            }

            var repair = await RetryFileOperationAsync(
                    async () =>
                    {
                        // Opened as an append is: no other writer meanwhile, and readers go on.
                        await using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 4096, useAsync: true);
                        return await EndWithWholeRecordAsync(stream, cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (repair.LeftAsItIs)
            {
                // Left as it is, and not looked at again while it has this stamp.
                if (JournalStamp.Read(info.FullName) == before)
                {
                    _wholeEnds[info.FullName] = before;
                    return before;
                }

                continue;
            }

            // The stamp of a journal whose length is the one the repair found is the stamp it had with the record.
            if (repair is { Settled: true, Removed: { } removed } && before.Length == removed)
            {
                _removedEnds[info.FullName] = (before, repair.Kept);
            }
        }

        // Never remembered as whole: an append after an end nobody looked at could join two records.
        throw new IOException("The end of the session journal changes while it is looked at: another program writes it.");
    }

    // Whether this instance knows that the journal, as it is now, ends with a line end: nothing is read to look at it.
    internal bool IsEndKnown(string path)
    {
        var info = new FileInfo(path);
        return !info.Exists || info.Length == 0
            || (_wholeEnds.TryGetValue(info.FullName, out var known) && known == new JournalStamp(info.LastWriteTimeUtc, info.Length));
    }

    // Told by a store whose index read the journal to its end when it had this stamp, and found a line end there: a
    // write of normal operation then opens no journal for reading (see EndWithWholeRecordAsync).
    internal void TrustEnd(string path, JournalStamp stamp)
        => _wholeEnds[Path.GetFullPath(path)] = stamp;

    // The offset to read a journal up to, for a reader that noted the stamp of the journal before its last record was
    // removed: the records written since start where that record did, before the length it noted. A stamp noted
    // later is of the journal without that record, whatever its length: its length is the offset.
    internal long EndBeforeRemovedRecord(string path, JournalStamp noted)
        => _removedEnds.TryGetValue(Path.GetFullPath(path), out var removed) && removed.Before == noted ? removed.Kept : noted.Length;

    // What a look at the end of a journal did: whether it is settled (false when another writer changed the end
    // meanwhile), the bytes that were removed, from Kept to Removed, when a record was, and whether the journal has
    // nothing to settle: an encoding whose line ends are not looked for, or no record after its byte order mark.
    private readonly record struct EndRepair(bool Settled, long Kept = 0, long? Removed = null, bool LeftAsItIs = false);

    // After a write that ended with a line end, or a look at the end of the journal: its stamp, remembered.
    private JournalStamp? EndsWhole(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        var stamp = new JournalStamp(info.LastWriteTimeUtc, info.Length);
        _wholeEnds[info.FullName] = stamp;
        return stamp;
    }

    private static async Task<EndRepair> EndWithWholeRecordAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        if (length == 0)
        {
            return new(true);
        }

        var block = new byte[64 * 1024];
        stream.Position = length - 1;
        await stream.ReadExactlyAsync(block.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var last = block[0];
        if (last == (byte)'\n')
        {
            return new(true);
        }

        stream.Position = 0;
        var read = await stream.ReadAtLeastAsync(block.AsMemory(0, 4), 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        // A journal of another encoding has other line ends: only the tolerant text reader decodes it, and it is left as it is.
        if ((read >= 2 && ((block[0] == 0xff && block[1] == 0xfe) || (block[0] == 0xfe && block[1] == 0xff)))
            || (read == 4 && block[0] == 0 && block[1] == 0 && block[2] == 0xfe && block[3] == 0xff))
        {
            return new(true, LeftAsItIs: true);
        }

        var kept = length;
        var start = read >= 3 && block[0] == 0xef && block[1] == 0xbb && block[2] == 0xbf ? 3L : 0L;
        if (last != (byte)'\r')
        {
            var final = last;
            // The last record starts after the last line end: a line feed, or a carriage return alone, which ends a
            // line for the readers of text (the serializer writes neither inside a record).
            last = 0;
            for (var scanned = length; scanned > start;)
            {
                var from = Math.Max(start, scanned - block.Length);
                var count = (int)(scanned - from);
                stream.Position = from;
                await stream.ReadExactlyAsync(block.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                var lineEnd = block.AsSpan(0, count).LastIndexOfAny((byte)'\n', (byte)'\r');
                if (lineEnd >= 0)
                {
                    start = from + lineEnd + 1;
                    last = block[lineEnd];
                    break;
                }

                scanned = from;
            }

            if (start == length)
            {
                return new(true, LeftAsItIs: true);
            }

            // A record is removed only once it is known to be cut: it is read whole to know. One too large to read is
            // given its line end unread: left cut inside the journal, it is an error for the page that holds it, and
            // nothing is lost. One larger than a timeline reads that ends with a byte no object ends with, and holds
            // no zero a whole record could precede, is cut: it is removed without being held in memory.
            var whole = false;
            var carriageReturn = false;
            if (length - start > Array.MaxLength)
            {
                whole = true;
            }
            else if (length - start > AgentJournalHistoryReader.TimelineRecordBytes && final is not ((byte)'}' or (byte)' ' or (byte)'\t' or 0)
                && !await HoldsZeroAsync(stream, start, length, block, cancellationToken).ConfigureAwait(false))
            {
            }
            else
            {
                var record = new byte[length - start];
                stream.Position = start;
                await stream.ReadExactlyAsync(record, cancellationToken).ConfigureAwait(false);
                (whole, var size, carriageReturn) = ExamineLastRecord(record);
                kept = start + size;
            }

            // Another writer wrote meanwhile (outside Windows, where a second writer can open the journal): the end
            // that was looked at is no longer the end, and the next look decides.
            if (stream.Length != length)
            {
                return new(false);
            }

            // Begun, the change is not cancelled halfway.
            if (whole)
            {
                if (kept < length)
                {
                    stream.SetLength(kept);
                }

                stream.Seek(0, SeekOrigin.End);
                await stream.WriteAsync(carriageReturn ? "\n"u8.ToArray() : Encoding.ASCII.GetBytes(Environment.NewLine), CancellationToken.None).ConfigureAwait(false);
                last = (byte)'\n';
            }
            else
            {
                kept = start;
                stream.SetLength(start);
            }
        }

        // The journal ends with a carriage return: a cut between it and its line feed in a journal written on Windows,
        // or a line that it ends alone. With its line feed, the next record starts a line for every reader.
        if (last == (byte)'\r')
        {
            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync("\n"u8.ToArray(), CancellationToken.None).ConfigureAwait(false);
        }

        await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        return new(true, kept, kept < length ? length : null);
    }

    // Whether the journal holds a zero from `start` to `end`, read block by block.
    private static async Task<bool> HoldsZeroAsync(FileStream stream, long start, long end, byte[] block, CancellationToken cancellationToken)
    {
        stream.Position = start;
        for (var position = start; position < end;)
        {
            var count = (int)Math.Min(block.Length, end - position);
            await stream.ReadExactlyAsync(block.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            if (block.AsSpan(0, count).IndexOf((byte)0) >= 0)
            {
                return true;
            }

            position += count;
        }

        return false;
    }

    // Whether a last record without its line end is whole, and how many of its bytes are the record. Zeros can stand
    // for the line end alone, in place of bytes that were never written: the record before them is whole, and stays
    // (with the carriage return a journal written on Windows ends its lines with, when it was written). So it is when
    // a later write follows the zeros: the serializer writes no zero inside a record. A later write that was cut goes;
    // one that is a whole event stays on the line with what precedes it, which gets its line end: the read that
    // meets that line gives each record a line of its own (AgentJournalJoinedRecords).
    private static (bool Whole, int Size, bool CarriageReturn) ExamineLastRecord(ReadOnlySpan<byte> record)
    {
        var zero = record.IndexOf((byte)0);
        var body = zero >= 0 ? record[..zero] : record;
        var carriageReturn = body.Length < record.Length && body.Length > 0 && body[^1] == (byte)'\r';
        var whole = body.Length > 0 && AgentJournalJoinedRecords.IsWholeRecord(carriageReturn ? body[..^1] : body);
        if (zero >= 0 && (whole || body.Length == 0))
        {
            var written = record.TrimEnd((byte)0);
            var later = written.Length > zero ? written[zero..].TrimStart((byte)0) : default;
            if (later.Length > 0 && later.IndexOf((byte)0) < 0 && AgentJournalJoinedRecords.IsEvent(later))
            {
                return (true, written.Length, false);
            }
        }

        return (whole, body.Length, carriageReturn);
    }

    // Under the journal gate, once a read met a record it cannot take: repairs the lines where a version before 5.0
    // wrote a record after a cut one (see AgentJournalJoinedRecords), the line at `offset` or, without one, every line
    // of the journal. True when a line was repaired: the journal is then read again. A journal read whole with nothing
    // to repair is not read whole again while it keeps its stamp.
    internal async Task<bool> SeparateJoinedRecordsAsync(string path, long? offset, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        if (offset is null && JournalStamp.Read(fullPath) is { } stamp && _nothingJoined.TryGetValue(fullPath, out var known) && known == stamp)
        {
            return false;
        }

        int separated;
        try
        {
            separated = await RetryFileOperationAsync(
                    async () =>
                    {
                        // Opened as an append is: no other writer meanwhile, and readers go on.
                        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 4096, useAsync: true);
                        return await AgentJournalJoinedRecords.SeparateAsync(stream, offset, cancellationToken).ConfigureAwait(false);
                    },
                    SeparationRetryTime,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A journal that cannot be written now (read-only, held by another writer) stays as it is: the read fails as it did.
            return false;
        }

        if (separated > 0)
        {
            // The records of the journal changed in place: nothing remembered of it holds.
            _notesScans.TryRemove(fullPath, out _);
            _wholeEnds.TryRemove(fullPath, out _);
            return true;
        }

        if (offset is null && JournalStamp.Read(fullPath) is { } unchanged)
        {
            _nothingJoined[fullPath] = unchanged;
        }

        return false;
    }

    // Returns the bytes it wrote.
    private static async Task<byte[]> AppendLinesCoreAsync(
        string path,
        IReadOnlyList<string> lines,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        // The records are written with one write: a process that ends meanwhile leaves all of them or none, never the
        // first records of a turn without the state that follows them.
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            builder.Append(line).Append(Environment.NewLine);
        }

        var text = builder.ToString();
        return await RetryFileOperationAsync(
                async () =>
                {
                    await using var stream = new FileStream(
                        path,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.Read,
                        bufferSize: 0,
                        useAsync: true);
                    // As a writer would: the preamble of the encoding only at the start of the file.
                    var preamble = stream.Length == 0 ? encoding.GetPreamble() : [];
                    var bytes = new byte[preamble.Length + encoding.GetByteCount(text)];
                    preamble.CopyTo(bytes, 0);
                    encoding.GetBytes(text, 0, text.Length, bytes, preamble.Length);
                    // Begun, the write is not cancelled halfway.
                    cancellationToken.ThrowIfCancellationRequested();
                    await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                    return bytes;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Returns the line the journal starts with afterwards: the expected one it had, or the one written.
    private static async Task<string> EnsureFirstLineCoreAsync(
        string path,
        string firstLine,
        Encoding encoding,
        Func<string?, bool> isExpectedFirstLine,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Path '{path}' did not resolve to a parent directory.");

        return await RetryFileOperationAsync(
                async () =>
                {
                    await using var stream = new FileStream(
                        path,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 81920,
                        useAsync: true);
                    string? existingFirstLine = null;
                    if (stream.Length > 0)
                    {
                        using (var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true))
                        {
                            existingFirstLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (isExpectedFirstLine(existingFirstLine))
                    {
                        return existingFirstLine!;
                    }

                    stream.Position = 0;
                    if (stream.Length == 0)
                    {
                        await WriteFirstLineAsync(stream, firstLine, encoding, cancellationToken).ConfigureAwait(false);
                        return firstLine;
                    }

                    await PrependFirstLineAsync(stream, directory, path, firstLine, encoding, cancellationToken).ConfigureAwait(false);
                    return firstLine;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WriteFirstLineAsync(
        FileStream stream,
        string firstLine,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        stream.Position = 0;
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, encoding, bufferSize: 4096, leaveOpen: true);
        await writer.WriteLineAsync(firstLine.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task PrependFirstLineAsync(
        FileStream stream,
        string directory,
        string path,
        string firstLine,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                await using (var writer = new StreamWriter(tempStream, encoding, bufferSize: 4096, leaveOpen: true))
                {
                    await writer.WriteLineAsync(firstLine.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                stream.Position = 0;
                await stream.CopyToAsync(tempStream, cancellationToken).ConfigureAwait(false);
                await tempStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                tempStream.Position = 0;
                stream.Position = 0;
                stream.SetLength(0);
                await tempStream.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    public async Task WithPathLockAsync(
        string path,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        await WithPathLockAsync(
                path,
                async () =>
                {
                    await action().ConfigureAwait(false);
                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<T> WithPathLockAsync<T>(
        string path,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(action);

        using var held = await _pathLocks.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        return await action().ConfigureAwait(false);
    }

    internal static async Task RetryFileOperationAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await RetryFileOperationAsync(
                async () =>
                {
                    await action().ConfigureAwait(false);
                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<T> RetryFileOperationAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        => await RetryFileOperationAsync(action, maxRetryTime: null, cancellationToken).ConfigureAwait(false);

    internal static async Task<T> RetryFileOperationAsync<T>(
        Func<Task<T>> action,
        TimeSpan? maxRetryTime,
        CancellationToken cancellationToken)
    {
        var startedAt = maxRetryTime is null ? default : TimeProvider.System.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (IOException ex) when (IsRetryableFileAccessException(ex))
            {
                if (HasRetryWindowElapsed(startedAt, maxRetryTime))
                {
                    throw;
                }

                await Task.Delay(FileRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                if (HasRetryWindowElapsed(startedAt, maxRetryTime))
                {
                    throw;
                }

                await Task.Delay(FileRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool HasRetryWindowElapsed(long startedAt, TimeSpan? maxRetryTime)
        => maxRetryTime is not null && TimeProvider.System.GetElapsedTime(startedAt) >= maxRetryTime.Value;

    private static bool IsRetryableFileAccessException(IOException ex)
    {
        var errorCode = ex.HResult & 0xFFFF;
        return errorCode is SharingViolation or LockViolation ||
            ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("locked", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class NotesScanState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);

        // Read and replaced only while Gate is held.
        internal AgentJournalNotesReader.Prefix? Prefix;
    }
}

// The length and last-write time of a journal; null for one that does not exist.
internal readonly record struct JournalStamp(DateTime LastWriteTimeUtc, long Length)
{
    public static JournalStamp? Read(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new JournalStamp(info.LastWriteTimeUtc, info.Length) : null;
    }
}

// An append that required a first line, seen from its journal gate: the stamps of the journal just before and just after,
// and the line the journal starts with when it was read or written (null when it was known and not read).
internal readonly record struct JournalFirstLineAppend(JournalStamp? Before, JournalStamp? After, string? FirstLine)
{
    // The bytes added at the end of the journal: the first line of a journal that was missing or empty, then the lines.
    public ReadOnlyMemory<byte> Bytes { get; init; }

    // The append as the session index takes it: a journal that was missing is one of no bytes.
    public JournalAppend ToAppend()
        => new(Before is { Length: > 0 } before ? before : new JournalStamp(default, 0), After, Bytes.Length) { Bytes = Bytes };
}

// An append seen from its journal gate: the stamps of the journal just before and just after, and the bytes written.
internal readonly record struct JournalAppend(JournalStamp? Before, JournalStamp? After, long Written)
{
    // The bytes written at the end of the journal, when the writer keeps them; empty otherwise.
    public ReadOnlyMemory<byte> Bytes { get; init; }

    // The journal after the append is the journal before it followed by the appended lines, and nothing else: no other
    // writer appended meanwhile, and the file was not replaced (a journal only grows, other than by replacement).
    public bool IsContinuous => Before is { } before && After is { } after && after.Length == before.Length + Written;
}
