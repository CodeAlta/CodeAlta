using System.Buffers;
using System.Text.Json;

namespace CodeAlta.Agent.Runtime;

// Repairs, in an already opened journal, the lines where a record follows a cut one. Before version 5.0, an append
// after a record that a stopped writer left unfinished (a power loss) wrote its first record on the same line: the
// cut record and a whole one, which no reader takes. The cut record is overwritten with spaces and line feeds, so
// that the whole record starts a line of its own, and no other byte of the journal moves. A record that was whole
// but for its line feed is never overwritten: the carriage return between it and the next one becomes a line feed.
// No filesystem acquisition, locking or caching here.
internal static class AgentJournalJoinedRecords
{
    // A longer line is passed over: its records are read by their two ends only.
    internal const int MaximumLineBytes = 2 * AgentJournalHistoryReader.TimelineRecordBytes;
    private const int ReadBytes = 256 * 1024;

    // The most bytes of a line of spaces written in place of a cut record, its line feed included.
    private const int BlankLineBytes = AgentJournalRecordText.TailBytes;

    // How the serializer starts every record.
    private static ReadOnlySpan<byte> RecordStart => "{\"$type\":\""u8;

    /// <summary>Separates the whole record of each such line from the cut record before it.</summary>
    /// <param name="stream">The journal, opened for reading and writing.</param>
    /// <param name="offset">The start of the only line to look at; null for every line of the journal.</param>
    /// <param name="cancellationToken">Cancels the scan; a line is never left half written.</param>
    /// <returns>The number of lines that were repaired.</returns>
    /// <remarks>
    /// Only a line that has its line feed is looked at: the last record of a journal, when it has none, is the one an
    /// append removes. A line that is not a cut record followed by a whole one stays as it is, whatever it holds.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The scan is canceled.</exception>
    internal static async Task<int> SeparateAsync(Stream stream, long? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        var probe = new byte[4];
        stream.Position = 0;
        var count = await stream.ReadAtLeastAsync(probe, probe.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        // A journal of another encoding: only the tolerant text reader decodes it.
        if ((count >= 2 && ((probe[0] == 0xff && probe[1] == 0xfe) || (probe[0] == 0xfe && probe[1] == 0xff)))
            || (count == 4 && probe[0] == 0 && probe[1] == 0 && probe[2] == 0xfe && probe[3] == 0xff))
        {
            return 0;
        }

        var start = count >= 3 && probe[0] == 0xef && probe[1] == 0xbb && probe[2] == 0xbf ? 3L : 0L;
        if (offset is { } only)
        {
            if (only < start || only >= stream.Length)
            {
                return 0;
            }

            if (only > start)
            {
                stream.Position = only - 1;
                if (await stream.ReadAtLeastAsync(probe.AsMemory(0, 1), 1, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) != 1 || probe[0] != (byte)'\n')
                {
                    return 0;
                }
            }

            start = only;
        }

        var cuts = await FindAsync(stream, start, offset is not null, cancellationToken).ConfigureAwait(false);
        foreach (var (cutOffset, length) in cuts)
        {
            // Blank lines, each short enough for the readers that tell a blank line by its end (AgentJournalRecordText).
            // The first byte is a line feed too: it ends the whole record that the bytes may follow.
            var blank = new byte[length];
            blank.AsSpan().Fill((byte)' ');
            blank[0] = (byte)'\n';
            for (var end = length - 1; end >= 0; end -= BlankLineBytes)
            {
                blank[end] = (byte)'\n';
            }

            stream.Position = cutOffset;
            // Begun, the write of a line is not cancelled halfway.
            await stream.WriteAsync(blank, CancellationToken.None).ConfigureAwait(false);
        }

        if (cuts.Count > 0)
        {
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return cuts.Count;
    }

    /// <summary>Tells whether bytes are one JSON object and nothing else, as the serializer writes a record.</summary>
    /// <param name="record">The bytes of a line, without its line end.</param>
    /// <returns><see langword="true"/> for a whole record.</returns>
    internal static bool IsWholeRecord(ReadOnlySpan<byte> record)
    {
        try
        {
            var reader = new Utf8JsonReader(record);
            return reader.Read() && reader.TokenType == JsonTokenType.StartObject && reader.TrySkip() && !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The cut records of the lines from `start` on (of its first line alone when `single`): where each starts and its length.
    private static async Task<List<(long Offset, int Length)>> FindAsync(Stream stream, long start, bool single, CancellationToken cancellationToken)
    {
        var cuts = new List<(long Offset, int Length)>();
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBytes);
        try
        {
            stream.Position = start;
            // The offset of the first byte of the buffer, which starts a line unless a longer one is being passed over.
            var position = start;
            var filled = 0;
            var passing = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (filled == buffer.Length)
                {
                    if (buffer.Length >= MaximumLineBytes)
                    {
                        if (single) return cuts;
                        passing = true;
                        position += filled;
                        filled = 0;
                    }
                    else
                    {
                        var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(buffer.Length * 2L, MaximumLineBytes));
                        buffer.AsSpan(0, filled).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = larger;
                    }
                }

                var read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return cuts;
                }

                filled += read;
                var consumed = 0;
                while (buffer.AsSpan(consumed, filled - consumed).IndexOf((byte)'\n') is >= 0 and var newline)
                {
                    if (passing)
                    {
                        passing = false;
                    }
                    else if (TryFindCut(buffer.AsSpan(consumed, newline), out var cutStart, out var cutLength))
                    {
                        cuts.Add((position + consumed + cutStart, cutLength));
                    }

                    consumed += newline + 1;
                    if (single) return cuts;
                }

                buffer.AsSpan(consumed, filled - consumed).CopyTo(buffer);
                position += consumed;
                filled -= consumed;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The bytes of a line to overwrite so that the event that ends it starts a line of its own: the cut record before
    // it, or only what follows a whole record there (zeros in place of its line end, or its carriage return when the
    // cut fell before its line feed). False for any other line: nothing a reader can read is ever overwritten.
    private static bool TryFindCut(ReadOnlySpan<byte> line, out int start, out int length)
    {
        start = length = 0;
        // Journals written on Windows end their lines with CR LF.
        if (line.Length > 0 && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        // A record starts inside the line: rare enough that only such a line is parsed.
        if (line.Length <= RecordStart.Length || line[1..].IndexOf(RecordStart) < 0 || IsWholeRecord(line))
        {
            return false;
        }

        // The event is the first start of a record whose object ends the line: an object inside a record is followed
        // by the rest of that record.
        for (var at = 1; line[at..].IndexOf(RecordStart) is >= 0 and var next; at++)
        {
            at += next;
            if (!IsEvent(line[at..]))
            {
                continue;
            }

            // What precedes the event may be a whole record whose line end was never written: zeros stand for it, or a
            // carriage return is all of it. That record stays, and only what follows it is overwritten.
            var before = line[..at];
            var kept = before.TrimEnd((byte)0);
            var record = kept.Length > 0 && kept[^1] == (byte)'\r' ? kept[..^1] : kept;
            if (record.Length > 0 && IsWholeRecord(record))
            {
                if (kept.Length < at)
                {
                    start = kept.Length;
                    length = at - kept.Length;
                    return true;
                }

                if (record.Length == kept.Length)
                {
                    // Nothing between the two records: no byte can be given to a line end.
                    return false;
                }

                // The readers of text read both records; with a line feed in place of the carriage return, every reader does.
                start = at - 1;
                length = 1;
                return true;
            }

            // Other line ends are not ours.
            if (before.Contains((byte)'\r'))
            {
                return false;
            }

            length = at;
            return true;
        }

        return false;
    }

    // Whether the bytes are an event of a journal, as every reader deserializes it.
    internal static bool IsEvent(ReadOnlySpan<byte> record)
    {
        try
        {
            return JsonSerializer.Deserialize(record, AgentJsonSerializerContext.Default.AgentEvent) is not null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return false;
        }
    }
}
