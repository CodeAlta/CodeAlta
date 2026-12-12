using System.Buffers;

namespace CodeAlta.Core.Processes;

/// <summary>Reads Chromium's NUL-delimited JSON frames, also used for the stdio leg of BiDi.</summary>
internal sealed class BrowserPipeReader(Stream input)
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private readonly byte[] _buffer = new byte[32 * 1024];
    private int _offset;
    private int _end;

    internal async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
    {
        var frame = new ArrayBufferWriter<byte>();
        while (true)
        {
            if (_offset == _end)
            {
                _offset = 0;
                _end = await input.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (_end == 0) throw new EndOfStreamException("The browser relay ended before a complete message.");
            }

            var delimiter = Array.IndexOf(_buffer, (byte)0, _offset, _end - _offset);
            var count = (delimiter < 0 ? _end : delimiter) - _offset;
            if (frame.WrittenCount + count > MaximumBytes) throw new InvalidDataException("A browser frame exceeded 16 MiB.");
            frame.Write(_buffer.AsSpan(_offset, count));
            _offset += count;
            if (delimiter < 0) continue;
            _offset++;
            if (frame.WrittenCount == 0) throw new InvalidDataException("Empty browser frame.");
            return frame.WrittenMemory;
        }
    }
}
