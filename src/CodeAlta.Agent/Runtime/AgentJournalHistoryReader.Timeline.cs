using System.Text;
using System.Text.Json;

namespace CodeAlta.Agent.Runtime;

internal static partial class AgentJournalHistoryReader
{
    internal const int TimelineRecordBytes = 8 * 1024 * 1024;
    internal const int SourceChunkBytes = 16 * 1024;

    internal static async Task<AgentSessionHistoryPage> ReadTimelineAsync(Stream stream, string sessionId,
        AgentSessionHistoryCursor? cursor, Func<Stamp> getStamp, CancellationToken token)
    {
        ValidateCursor(sessionId, cursor);
        var stamp = getStamp();
        AgentSessionHistoryPage page;
        // The record that is too large for a page is read here, up to its own limit: also a last one without its line end.
        try { page = await ReadTailAsync(stream, sessionId, cursor, getStamp, leaveOutLargeTail: false, token).ConfigureAwait(false); }
        catch (AgentSessionHistoryException error) when (error.Code == "record_too_large")
        {
            // The legacy reader has validated encoding, revision and exclusive cursor boundary.
            // Scan only the last physical record. Earlier records remain for explicit paging.
            CheckStamp(stream, stamp, getStamp);
            var end = cursor?.Offset ?? stamp.Length;
            var prefix = new byte[4];
            stream.Position = 0;
            await FillAsync(stream, prefix.AsMemory(0, (int)Math.Min(4, stamp.Length)), token).ConfigureAwait(false);
            var bom = prefix[0] == 0xef && prefix[1] == 0xbb && prefix[2] == 0xbf ? 3 : 0;
            var start = await LastRecordStartAsync(stream, end, bom, token).ConfigureAwait(false);
            var bytes = new byte[(int)(end - start)];
            stream.Position = start;
            const int blockBytes = 64 * 1024;
            // Keep individual stream requests bounded even for the exceptional single-record page.
            for (var offset = 0; offset < bytes.Length; offset += blockBytes)
            {
                var count = Math.Min(blockBytes, bytes.Length - offset);
                if (await FillAsync(stream, bytes.AsMemory(offset, count), token).ConfigureAwait(false) != count)
                    throw Failure("history_changed");
            }
            var terminated = bytes.Length > 0 && bytes[^1] == (byte)'\n';
            AgentEvent? value = null;
            var omitted = false;
            if (!TryDecode(bytes.AsSpan(0, bytes.Length - (terminated ? 1 : 0)), out var text))
            {
                if (terminated) throw Failure("unsupported_format", start);
                omitted = true;
            }
            else if (!string.IsNullOrWhiteSpace(text))
            {
                try { value = JsonSerializer.Deserialize(text, AgentJsonSerializerContext.Default.AgentEvent) ?? throw new JsonException(); }
                catch (Exception parseError) when (parseError is JsonException or NotSupportedException)
                {
                    if (end != stamp.Length) throw Failure("corrupt_record", start);
                    omitted = true;
                }
            }
            var entries = value is null or AgentRawEvent { BackendEventType: "local.sessionSummary" or "local.sessionState" or "codealta.sessionHeader" or "codealta.sessionState" }
                ? Array.Empty<AgentSessionHistoryEntry>() : [new AgentSessionHistoryEntry(start, value) { SourceEnd = end }];
            page = new(entries, start > bom ? new(sessionId, stamp.Length, stamp.LastWriteUtcTicks, start) : null, omitted);
        }
        token.ThrowIfCancellationRequested();
        CheckStamp(stream, stamp, getStamp);
        return page with { Revision = new(sessionId, stamp.Length, stamp.LastWriteUtcTicks) };
    }

    // The start of the record that ends at `end`, after the line feed before it, when the record has at most the size
    // of the largest record of a timeline: a larger one is not looked for further.
    private static async Task<long> LastRecordStartAsync(Stream stream, long end, int bom, CancellationToken token)
    {
        var block = new byte[64 * 1024];
        stream.Position = end - 1;
        await FillAsync(stream, block.AsMemory(0, 1), token).ConfigureAwait(false);
        var scan = block[0] == (byte)'\n' ? end - 1 : end;
        var start = (long)bom;
        while (scan > bom)
        {
            token.ThrowIfCancellationRequested();
            var from = Math.Max(bom, scan - block.Length);
            // Include the preceding newline probe, but never scan an unbounded record.
            from = Math.Max(from, end - TimelineRecordBytes - 1);
            if (from >= scan) throw Failure("record_too_large");
            stream.Position = from;
            var count = (int)(scan - from);
            if (await FillAsync(stream, block.AsMemory(0, count), token).ConfigureAwait(false) != count)
                throw Failure("history_changed");
            var newline = block.AsSpan(0, count).LastIndexOf((byte)'\n');
            if (newline >= 0) { start = from + newline + 1; break; }
            scan = from;
        }

        return end - start > TimelineRecordBytes ? throw Failure("record_too_large") : start;
    }

    internal static async Task<AgentHistorySourceChunk> ReadSourceAsync(Stream stream, AgentHistoryRevision revision,
        long start, long end, long offset, Func<Stamp> getStamp, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision.SessionId);
        if (start < 0 || end <= start || end > revision.Length || end - start > TimelineRecordBytes
            || offset < start || offset >= end || revision.LastWriteUtcTicks < 0 || revision.LastWriteUtcTicks > DateTime.MaxValue.Ticks)
            throw Failure("invalid_cursor");
        var stamp = new Stamp(revision.Length, revision.LastWriteUtcTicks);
        CheckStamp(stream, stamp, getStamp);
        var buffer = new byte[SourceChunkBytes + 4];
        // Ranges are selected journal bytes, never paths or authority to mutate a record.
        // Require physical boundaries (with the UTF-8 BOM exception) before opening a range.
        if (start != 0)
        {
            stream.Position = start - 1;
            await FillAsync(stream, buffer.AsMemory(0, 1), token).ConfigureAwait(false);
            if (buffer[0] != (byte)'\n')
            {
                stream.Position = 0;
                await FillAsync(stream, buffer.AsMemory(0, 3), token).ConfigureAwait(false);
                if (start != 3 || buffer[0] != 0xef || buffer[1] != 0xbb || buffer[2] != 0xbf) throw Failure("invalid_cursor");
            }
        }
        if (end != stamp.Length)
        {
            stream.Position = end - 1;
            await FillAsync(stream, buffer.AsMemory(0, 1), token).ConfigureAwait(false);
            if (buffer[0] != (byte)'\n') throw Failure("invalid_cursor");
        }
        stream.Position = offset;
        var count = (int)Math.Min(buffer.Length, end - offset);
        if (await FillAsync(stream, buffer.AsMemory(0, count), token).ConfigureAwait(false) != count) throw Failure("history_changed");
        var used = Math.Min(SourceChunkBytes, count);
        // Include only complete UTF-8 scalars; the next request starts at the first unconsumed byte.
        if (used < count) while (used > 0 && (buffer[used] & 0xc0) == 0x80) used--;
        string text;
        try { text = StrictUtf8.GetString(buffer, 0, used); }
        catch (DecoderFallbackException) { throw Failure("unsupported_format"); }
        token.ThrowIfCancellationRequested();
        CheckStamp(stream, stamp, getStamp);
        return new(text, offset + used < end ? offset + used : null);
    }

    // One physical record by its starting offset, for a reader that kept the offset of a page entry. A journal
    // only grows, so no revision is asked for: the offset must still be a record boundary.
    internal static async Task<AgentEvent?> ReadRecordAsync(Stream stream, long offset, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        token.ThrowIfCancellationRequested();
        var length = stream.Length;
        if (offset < 0 || offset >= length) throw Failure("invalid_cursor");
        var probe = new byte[3];
        if (offset != 0)
        {
            stream.Position = offset - 1;
            await FillAsync(stream, probe.AsMemory(0, 1), token).ConfigureAwait(false);
            if (probe[0] != (byte)'\n')
            {
                stream.Position = 0;
                await FillAsync(stream, probe, token).ConfigureAwait(false);
                if (offset != 3 || probe[0] != 0xef || probe[1] != 0xbb || probe[2] != 0xbf) throw Failure("invalid_cursor");
            }
        }
        stream.Position = offset;
        using var record = new MemoryStream();
        var block = new byte[64 * 1024];
        while (true)
        {
            var count = await FillAsync(stream, block.AsMemory(0, (int)Math.Min(block.Length, length - offset - record.Length)), token).ConfigureAwait(false);
            if (count == 0) break;
            var newline = block.AsSpan(0, count).IndexOf((byte)'\n');
            record.Write(block, 0, newline >= 0 ? newline : count);
            if (record.Length > TimelineRecordBytes) throw Failure("record_too_large");
            if (newline >= 0 || offset + record.Length >= length) break;
        }
        if (!TryDecode(record.GetBuffer().AsSpan(0, (int)record.Length), out var text)) throw Failure("unsupported_format", offset);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize(text, AgentJsonSerializerContext.Default.AgentEvent); }
        catch (Exception error) when (error is JsonException or NotSupportedException) { throw Failure("corrupt_record", offset); }
    }

    private static void CheckStamp(Stream stream, Stamp expected, Func<Stamp> getStamp)
    {
        if (stream.Length != expected.Length || getStamp() != expected) throw Failure("history_changed");
    }
}
