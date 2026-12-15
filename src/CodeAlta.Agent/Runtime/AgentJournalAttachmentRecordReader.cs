using System.Buffers;
using System.Text.Json;
using System.Text.Unicode;

namespace CodeAlta.Agent.Runtime;

// Reads the records of an already opened journal that can name attachments (images and files), in one pass. No filesystem
// acquisition or locking here: a record is known by the start of its line (see AgentJournalRecordText), and only a
// completed user message or tool result that mentions an attachment is kept whole and parsed.
internal static class AgentJournalAttachmentRecordReader
{
    private const int ReadBytes = 128 * 1024;

    /// <summary>
    /// Reads the completed user messages and tool results of the journal in <c>[0, length)</c> that mention an attachment
    /// (a <c>localImage</c> or <c>localFile</c> item, or a legacy <c>attachments</c> list).
    /// </summary>
    /// <param name="stream">The opened journal.</param>
    /// <param name="length">The journal length to read up to.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <param name="visit">Receives each candidate with its offset, in journal order. An unterminated tail is not listed.</param>
    /// <remarks>
    /// The scan costs the reading of the file and holds one read buffer, whatever the size of the other records: of
    /// them only the first <see cref="AgentJournalRecordText.HeadBytes"/> bytes are looked at. The list serves to find
    /// attachments again, so a record that is larger than <see cref="AgentJournalHistoryReader.TimelineRecordBytes"/> or
    /// cannot be parsed is left out rather than failing the scan: its attachments are only not listed.
    /// </remarks>
    /// <exception cref="AgentSessionHistoryException">The journal is not UTF-8 (<c>unsupported_format</c>).</exception>
    /// <exception cref="OperationCanceledException">The scan is canceled.</exception>
    internal static async Task ReadAsync(Stream stream, long length, CancellationToken cancellationToken, Action<AgentSessionHistoryEntry> visit)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        var end = Math.Min(length, stream.Length);
        var scan = new Scan(visit, cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBytes);
        try
        {
            stream.Position = 0;
            var prefixLength = 0;
            var prefixLimit = (int)Math.Min(4, end);
            while (prefixLength < prefixLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(prefixLength, prefixLimit - prefixLength), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                prefixLength += read;
            }

            // A byte order mark of UTF-16 or UTF-32: only the tolerant text reader decodes such a journal.
            if ((prefixLength >= 2 && ((buffer[0] == 0xfe && buffer[1] == 0xff) || (buffer[0] == 0xff && buffer[1] == 0xfe)))
                || (prefixLength >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xfe && buffer[3] == 0xff))
            {
                throw new AgentSessionHistoryException("unsupported_format");
            }

            // A UTF-8 byte order mark precedes the first record; offsets start after it, as AgentJournalHistoryReader expects.
            var bom = prefixLength >= 3 && buffer[0] == 0xef && buffer[1] == 0xbb && buffer[2] == 0xbf ? 3 : 0;
            var position = (long)bom;
            stream.Position = position;
            while (position < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - position)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    // The journal became shorter after its length was captured; what was read is all there is.
                    break;
                }

                scan.Consume(buffer.AsSpan(0, read), position);
                position += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Tells whether the start of a line is that of a completed user message or tool result.</summary>
    /// <param name="head">The first bytes of the line.</param>
    /// <returns>True when the record can hold attachments.</returns>
    private static bool CanHoldAttachments(ReadOnlySpan<byte> head)
    {
        // Only discard a known different discriminator. Whitespace, escaped strings and the position
        // of "kind" can differ from what the current writer emits.
        ReadOnlySpan<byte> prefix = "{\"$type\":\""u8;
        if (!head.StartsWith(prefix)) return true;
        var type = head[prefix.Length..];
        var end = type.IndexOfAny((byte)'"', (byte)'\\');
        return end < 0 || type[end] == (byte)'\\' || type[..end].SequenceEqual("contentCompleted"u8);
    }

    private enum LineState
    {
        // No byte of the line was read yet.
        Start,

        // The start of the line is being collected: its kind is not known yet.
        Undecided,

        // A record that can hold attachments: all of it is collected.
        Kept,

        // Another record, or one too large to keep: nothing of it is kept.
        Skipped,
    }

    private sealed class Scan(Action<AgentSessionHistoryEntry> visit, CancellationToken cancellationToken)
    {
        // The line that a read cuts: its start until its kind is known, then all of it for a record that can hold attachments.
        private byte[] _line = new byte[AgentJournalRecordText.HeadBytes];
        private int _lineLength;
        private long _lineOffset;
        private LineState _state;

        internal void Consume(ReadOnlySpan<byte> buffer, long position)
        {
            var index = 0;
            while (index < buffer.Length)
            {
                if (_state == LineState.Start) _lineOffset = position + index;
                var newline = buffer[index..].IndexOf((byte)'\n');
                var part = newline < 0 ? buffer[index..] : buffer.Slice(index, newline);
                if (_state == LineState.Start && newline >= 0)
                {
                    // The usual case: the whole line is in the buffer, and nothing is copied.
                    if (CanHoldAttachments(part[..Math.Min(part.Length, AgentJournalRecordText.HeadBytes)]) && part.Length <= AgentJournalHistoryReader.TimelineRecordBytes)
                    {
                        Record(part, _lineOffset);
                    }
                }
                else if (_state != LineState.Skipped)
                {
                    Append(part, complete: newline >= 0);
                }

                if (newline < 0)
                {
                    return;
                }

                _state = LineState.Start;
                _lineLength = 0;
                index += newline + 1;
            }
        }

        private void Append(ReadOnlySpan<byte> part, bool complete)
        {
            if (_state != LineState.Kept)
            {
                var head = Math.Min(AgentJournalRecordText.HeadBytes - _lineLength, part.Length);
                part[..head].CopyTo(_line.AsSpan(_lineLength));
                _lineLength += head;
                part = part[head..];
                if (!complete && _lineLength < AgentJournalRecordText.HeadBytes)
                {
                    _state = LineState.Undecided;
                    return;
                }

                if (!CanHoldAttachments(_line.AsSpan(0, _lineLength)))
                {
                    _state = LineState.Skipped;
                    return;
                }

                _state = LineState.Kept;
            }

            if (part.Length > AgentJournalHistoryReader.TimelineRecordBytes - _lineLength)
            {
                // Too large to be read as one record: its attachments are not listed.
                _state = LineState.Skipped;
                _line = new byte[AgentJournalRecordText.HeadBytes];
                return;
            }

            if (_line.Length - _lineLength < part.Length)
            {
                Array.Resize(ref _line, Math.Max(_lineLength + part.Length, Math.Min(_line.Length * 2, AgentJournalHistoryReader.TimelineRecordBytes)));
            }

            part.CopyTo(_line.AsSpan(_lineLength));
            _lineLength += part.Length;
            if (complete)
            {
                Record(_line.AsSpan(0, _lineLength), _lineOffset);
            }
        }

        private static bool MentionsAttachment(ReadOnlySpan<byte> line)
        {
            if (line.IndexOf("\"localImage\""u8) >= 0 || line.IndexOf("\"localFile\""u8) >= 0 || line.IndexOf("\"attachments\""u8) >= 0) return true;
            if (line.IndexOf("\\u"u8) < 0) return false;
            // Do not materialize every non-ASCII message merely because it has a Unicode escape.
            var reader = new Utf8JsonReader(line);
            while (reader.Read())
            {
                if (!reader.ValueIsEscaped) continue;
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("attachments"u8)
                    || reader.TokenType == JsonTokenType.String && (reader.ValueTextEquals("localImage"u8) || reader.ValueTextEquals("localFile"u8))) return true;
            }

            return false;
        }

        private void Record(ReadOnlySpan<byte> line, long offset)
        {
            // Journals written on Windows end their lines with CR LF.
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            cancellationToken.ThrowIfCancellationRequested();
            AgentEvent? value;
            try
            {
                if (!MentionsAttachment(line) || line.IndexOfAny((byte)'\r', (byte)0) >= 0 || !Utf8.IsValid(line)) return;
                value = JsonSerializer.Deserialize(line, AgentJsonSerializerContext.Default.AgentEvent);
            }
            catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                return;
            }

            if (value is AgentContentCompletedEvent { Kind: AgentContentKind.User or AgentContentKind.ToolOutput })
            {
                visit(new(offset, value));
            }
        }
    }
}
