using System.Text;
using System.Text.Json;

namespace CodeAlta.Agent.Runtime;

// Mandatory production parser/containment seams. No filesystem acquisition or catalog discovery here.
internal static partial class AgentJournalHistoryReader
{
    internal const int PageBytes = 256 * 1024;
    internal const int RecordBytes = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal readonly record struct Stamp(long Length, long LastWriteUtcTicks);

    internal static async Task<T> OpenContainedAsync<T>(string sessionsRoot, string path,
        Func<string, CancellationToken, Task<T>> open, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(open);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(sessionsRoot) || !Path.IsPathFullyQualified(path)) throw Failure("outside_root");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionsRoot)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(root, comparison) || fullPath.Length <= root.Length) throw Failure("outside_root");
        return await open(fullPath, cancellationToken).ConfigureAwait(false);
    }

    internal static void ValidateCursor(string sessionId, AgentSessionHistoryCursor? cursor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (cursor is not null && (!string.Equals(cursor.SessionId, sessionId, StringComparison.Ordinal) ||
            cursor.Length <= 0 || cursor.Offset <= 0 || cursor.Offset >= cursor.Length ||
            cursor.LastWriteUtcTicks < 0 || cursor.LastWriteUtcTicks > DateTime.MaxValue.Ticks))
            throw Failure("invalid_cursor");
    }

    internal static async Task<AgentSessionHistoryPage> ReadAsync(Stream stream, string sessionId,
        AgentSessionHistoryCursor? cursor, Func<Stamp> getStamp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(getStamp);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCursor(sessionId, cursor);
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("History requires a readable seekable stream.", nameof(stream));
        var stamp = getStamp();
        if (stamp.Length < 0 || stamp.Length != stream.Length ||
            (cursor is not null && (cursor.Length != stamp.Length || cursor.LastWriteUtcTicks != stamp.LastWriteUtcTicks)))
            throw Failure("history_changed");

        // Four BOM probe bytes and one cursor-boundary byte are the only reads outside the page window.
        var prefix = new byte[4];
        stream.Position = 0;
        var prefixLength = await FillAsync(stream, prefix.AsMemory(0, (int)Math.Min(4, stamp.Length)), cancellationToken).ConfigureAwait(false);
        if ((prefixLength >= 2 && ((prefix[0] == 0xff && prefix[1] == 0xfe) || (prefix[0] == 0xfe && prefix[1] == 0xff))) ||
            (prefixLength >= 4 && prefix[0] == 0 && prefix[1] == 0 && prefix[2] == 0xfe && prefix[3] == 0xff))
            throw Failure("unsupported_format");
        var bom = prefixLength >= 3 && prefix[0] == 0xef && prefix[1] == 0xbb && prefix[2] == 0xbf ? 3 : 0;
        var start = cursor?.Offset ?? bom;
        if (cursor is not null)
        {
            stream.Position = start - 1;
            if (await FillAsync(stream, prefix.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 1 || prefix[0] != (byte)'\n')
                throw Failure("invalid_cursor");
        }
        stream.Position = start;
        var buffer = new byte[(int)Math.Min(PageBytes, stamp.Length - start)];
        var count = await FillAsync(stream, buffer, cancellationToken).ConfigureAwait(false);
        if (count != buffer.Length) throw Failure("history_changed");
        var entries = new List<AgentSessionHistoryEntry>();
        var position = 0;
        var physicalRecords = 0;
        var tailOmitted = false;
        var reachedEnd = false;
        while (position < count && physicalRecords < 100)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var newline = buffer.AsSpan(position, count - position).IndexOf((byte)'\n');
            var terminated = newline >= 0;
            var length = terminated ? newline : count - position;
            if (length > RecordBytes)
            {
                // A record too large for a page that has no line feed up to the end of the journal is its last record,
                // left unfinished by a writer that stopped: it is left out unread, as a smaller one that cannot be read.
                if (terminated || await HasLineFeedAsync(stream, start + count, start + position, stamp.Length, cancellationToken).ConfigureAwait(false))
                    throw Failure("record_too_large");
                tailOmitted = true;
                reachedEnd = true;
                break;
            }
            // A partial record at the page limit remains entirely unconsumed for the next page.
            if (!terminated && start + count < stamp.Length) break;
            var end = position + length + (terminated ? 1 : 0);
            if (!TryDecode(buffer.AsSpan(position, length), out var text))
            {
                if (terminated) throw Failure("unsupported_format", start + position);
                tailOmitted = true;
                position = end;
                break;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                AgentEvent value;
                try
                {
                    value = JsonSerializer.Deserialize(text, AgentJsonSerializerContext.Default.AgentEvent)
                        ?? throw new JsonException("Null journal event.");
                }
                catch (Exception error) when (error is JsonException or NotSupportedException)
                {
                    if (start + end != stamp.Length) throw Failure("corrupt_record", start + position);
                    tailOmitted = true;
                    position = end;
                    break;
                }
                if (value is not AgentRawEvent { BackendEventType: "local.sessionSummary" or "local.sessionState" or "codealta.sessionHeader" or "codealta.sessionState" })
                    entries.Add(new(start + position, value) { SourceEnd = start + end });
            }
            physicalRecords++;
            position = end;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (getStamp() != stamp || stream.Length != stamp.Length) throw Failure("history_changed");
        var nextOffset = reachedEnd ? stamp.Length : start + position;
        var next = nextOffset < stamp.Length ? new AgentSessionHistoryCursor(sessionId, stamp.Length, stamp.LastWriteUtcTicks, nextOffset) : null;
        return new(entries.ToArray(), next, tailOmitted);
    }

    // Whether the journal holds a line feed in [from, length). A journal that ends with one, as nearly all do, is
    // answered by its last byte. Otherwise it is looked for, no further than the largest record of a timeline after
    // the start of the record that is asked about: beyond it the record is too large either way.
    private static async Task<bool> HasLineFeedAsync(Stream stream, long from, long recordStart, long length, CancellationToken cancellationToken)
    {
        if (length - recordStart > TimelineRecordBytes) return true;
        if (from >= length) return false;
        var block = new byte[64 * 1024];
        stream.Position = length - 1;
        if (await FillAsync(stream, block.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 1) throw Failure("history_changed");
        if (block[0] == (byte)'\n') return true;
        stream.Position = from;
        for (var position = from; position < length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await FillAsync(stream, block.AsMemory(0, (int)Math.Min(block.Length, length - position)), cancellationToken).ConfigureAwait(false);
            if (count == 0) throw Failure("history_changed");
            if (block.AsSpan(0, count).Contains((byte)'\n')) return true;
            position += count;
        }

        return false;
    }

    // A reverse page cursor's offset is the exclusive end (the first record of the newer page).
    // The returned entries remain in journal order. This probes at most one bounded window,
    // not the intervening journal; older corruption is reported when its page is requested.
    internal static Task<AgentSessionHistoryPage> ReadTailAsync(Stream stream, string sessionId,
        AgentSessionHistoryCursor? cursor, Func<Stamp> getStamp, CancellationToken cancellationToken)
        => ReadTailAsync(stream, sessionId, cursor, getStamp, leaveOutLargeTail: true, cancellationToken);

    // `leaveOutLargeTail`: a last record without its line end that is too large for a page is left out unread, as one
    // a writer that stopped left unfinished. False for the timeline, which reads such a record to know (see ReadTimelineAsync).
    private static async Task<AgentSessionHistoryPage> ReadTailAsync(Stream stream, string sessionId,
        AgentSessionHistoryCursor? cursor, Func<Stamp> getStamp, bool leaveOutLargeTail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(getStamp);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCursor(sessionId, cursor);
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("History requires a readable seekable stream.", nameof(stream));
        var stamp = getStamp();
        if (stamp.Length < 0 || stamp.Length != stream.Length ||
            (cursor is not null && (cursor.Length != stamp.Length || cursor.LastWriteUtcTicks != stamp.LastWriteUtcTicks)))
            throw Failure("history_changed");

        var prefix = new byte[4];
        stream.Position = 0;
        var prefixLength = await FillAsync(stream, prefix.AsMemory(0, (int)Math.Min(4, stamp.Length)), cancellationToken).ConfigureAwait(false);
        if ((prefixLength >= 2 && ((prefix[0] == 0xff && prefix[1] == 0xfe) || (prefix[0] == 0xfe && prefix[1] == 0xff))) ||
            (prefixLength >= 4 && prefix[0] == 0 && prefix[1] == 0 && prefix[2] == 0xfe && prefix[3] == 0xff))
            throw Failure("unsupported_format");
        var bom = prefixLength >= 3 && prefix[0] == 0xef && prefix[1] == 0xbb && prefix[2] == 0xbf ? 3 : 0;
        var end = cursor?.Offset ?? stamp.Length;
        if (cursor is not null)
        {
            if (end <= bom) throw Failure("invalid_cursor");
            stream.Position = end - 1;
            if (await FillAsync(stream, prefix.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 1 || prefix[0] != (byte)'\n')
                throw Failure("invalid_cursor");
        }
        // Include the alignment probe within the 256 KiB window, leaving just four
        // BOM bytes and (for a continuation) one exclusive-end boundary probe outside it.
        var windowStart = Math.Max(bom, end - PageBytes + 1);
        var start = windowStart > bom ? windowStart - 1 : windowStart;
        stream.Position = start;
        var buffer = new byte[(int)(end - start)];
        var count = await FillAsync(stream, buffer, cancellationToken).ConfigureAwait(false);
        if (count != buffer.Length) throw Failure("history_changed");

        var probe = start < windowStart ? 1 : 0;
        var aligned = probe == 0 || buffer[0] == (byte)'\n';
        var first = aligned ? probe : buffer.AsSpan(probe).IndexOf((byte)'\n') + probe + 1;
        if ((!aligned && first == probe) || (first == count && start > bom))
        {
            // No record starts in the window. When it ends the journal without a line feed, what fills it is the last
            // record, left unfinished: the page holds nothing, and the page before it ends where that record starts.
            if (!leaveOutLargeTail || cursor is not null || buffer[count - 1] == (byte)'\n') throw Failure("record_too_large");
            var tailStart = await LastRecordStartAsync(stream, end, bom, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (getStamp() != stamp || stream.Length != stamp.Length) throw Failure("history_changed");
            return new([], tailStart > bom ? new AgentSessionHistoryCursor(sessionId, stamp.Length, stamp.LastWriteUtcTicks, tailStart) : null, true);
        }

        var boundaries = new List<int>();
        if (first < count) boundaries.Add(first);
        for (var index = first; index < count; index++)
            if (buffer[index] == (byte)'\n' && index + 1 < count) boundaries.Add(index + 1);

        var firstRetained = Math.Max(0, boundaries.Count - 100);
        var entries = new List<AgentSessionHistoryEntry>();
        var tailOmitted = false;
        for (var index = firstRetained; index < boundaries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = boundaries[index];
            var recordEnd = index + 1 < boundaries.Count ? boundaries[index + 1] : count;
            var terminated = buffer[recordEnd - 1] == (byte)'\n';
            var length = recordEnd - position - (terminated ? 1 : 0);
            if (length > RecordBytes)
            {
                // Without its line end, it is the last record of the journal, left unfinished.
                if (terminated || !leaveOutLargeTail) throw Failure("record_too_large");
                tailOmitted = true;
                continue;
            }

            if (!TryDecode(buffer.AsSpan(position, length), out var text))
            {
                if (terminated) throw Failure("unsupported_format", start + position);
                tailOmitted = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(text)) continue;
            AgentEvent value;
            try { value = JsonSerializer.Deserialize(text, AgentJsonSerializerContext.Default.AgentEvent) ?? throw new JsonException("Null journal event."); }
            catch (Exception error) when (error is JsonException or NotSupportedException)
            {
                if (start + recordEnd != stamp.Length) throw Failure("corrupt_record", start + position);
                tailOmitted = true;
                continue;
            }
            if (value is not AgentRawEvent { BackendEventType: "local.sessionSummary" or "local.sessionState" or "codealta.sessionHeader" or "codealta.sessionState" })
                entries.Add(new(start + position, value) { SourceEnd = start + recordEnd });
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (getStamp() != stamp || stream.Length != stamp.Length) throw Failure("history_changed");
        var nextOffset = boundaries.Count == 0 ? start + first : start + boundaries[firstRetained];
        var next = nextOffset > bom ? new AgentSessionHistoryCursor(sessionId, stamp.Length, stamp.LastWriteUtcTicks, nextOffset) : null;
        return new(entries.ToArray(), next, tailOmitted);
    }

    // Decodes the bytes of a record, without its line feed. False for what the serializer never writes: a NUL byte, a
    // carriage return that does not end the record, or bytes that are not UTF-8. In a record that has its line feed
    // this is another format. The record without one is the last of the journal and was being written when the writer
    // stopped (a crash, a power loss, which can also leave zeros there): the caller omits it, as it omits one whose
    // JSON is cut, and the next append removes it (AgentSessionJournalFile).
    private static bool TryDecode(ReadOnlySpan<byte> record, out string text)
    {
        text = string.Empty;
        // A journal written on Windows ends its lines with CR LF, and a cut can fall between the two.
        if (record.Length > 0 && record[^1] == (byte)'\r') record = record[..^1];
        if (record.IndexOfAny((byte)'\r', (byte)0) >= 0) return false;
        try { text = StrictUtf8.GetString(record); }
        catch (DecoderFallbackException) { return false; }
        return true;
    }

    private static async Task<int> FillAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer[count..], cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
        }
        return count;
    }

    private static AgentSessionHistoryException Failure(string code, long? recordOffset = null) => new(code) { RecordOffset = recordOffset };
}
