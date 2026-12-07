using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.Client;

/// <summary>What the web app of a preview answered: disposing it before its body is read to the end stops the request.</summary>
public sealed class FleetWebPreviewAnswer : IDisposable
{
    internal FleetWebPreviewAnswer(int status, IReadOnlyList<FleetPreviewHeader> headers, Stream body)
    {
        Status = status;
        Headers = headers;
        Body = body;
    }

    /// <summary>Gets the status the app answered.</summary>
    public int Status { get; }

    /// <summary>Gets the headers of the answer, without those of a connection.</summary>
    public IReadOnlyList<FleetPreviewHeader> Headers { get; }

    /// <summary>Gets the body, which streams as the app writes it.</summary>
    public Stream Body { get; }

    /// <inheritdoc />
    public void Dispose() => Body.Dispose();
}

public sealed partial class FleetNodeClient
{
    // How long the app may take to read a part of a body before the request is given up.
    private static readonly TimeSpan WebBodyPartTimeout = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, WebAnswer> _webAnswers = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks the web app of a preview, as a browser of this computer asks it: the machine asks the server the session
    /// showed. Both bodies stream, no faster than they are read.
    /// </summary>
    /// <param name="previewId">The preview.</param>
    /// <param name="method">The method.</param>
    /// <param name="target">The path and the query, from <c>/</c>, still encoded.</param>
    /// <param name="headers">The headers of the browser.</param>
    /// <param name="body">The body of the request, read to its end; null for none.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <returns>The answer of the app.</returns>
    /// <exception cref="FleetException">The node refused the request, or answered what is no answer.</exception>
    /// <exception cref="IOException">The app did not answer, or the channel to the machine closed.</exception>
    public async Task<FleetWebPreviewAnswer> SendWebPreviewRequestAsync(string previewId, string method, string target, IReadOnlyList<FleetPreviewHeader> headers, Stream? body,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var answer = new WebAnswer();
        _webAnswers[id] = answer;
        EndPreviewAnswersWithTheChannel();
        FleetWebPreviewHead head;
        try
        {
            await CallAsync(FleetWebPreviewMethods.Request, new FleetWebPreviewRequest(id, previewId, method, target, headers, body is not null),
                FleetPreviewJsonContext.Default.FleetWebPreviewRequest, FleetPreviewJsonContext.Default.FleetEmpty, null, cancellationToken).ConfigureAwait(false);
            // The body goes while the answer is waited for: an app may answer before it read all of it.
            if (body is not null) _ = SendWebPreviewBodyAsync(id, body, cancellationToken);
            head = await answer.Head.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            // A status that is none: the answer is dropped here, with what waits for it.
            if (head.Status is < 200 or > 599) throw new FleetException(FleetErrorCodes.ProtocolError, null, "The machine answered what is no answer to a request.");
        }
        catch
        {
            // Stopped, refused or no answer: the node is told, or it would still ask the app and send what it answers.
            await CancelWebPreviewRequestAsync(id).ConfigureAwait(false);
            throw;
        }

        return new FleetWebPreviewAnswer(head.Status, head.Headers ?? [], new WebAnswerStream(this, id, answer, cancellationToken));
    }

    private async Task SendWebPreviewBodyAsync(string id, Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[FleetWebPreviewMethods.ChunkBytes];
        try
        {
            while (true)
            {
                var read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                var last = read < buffer.Length;
                // Answered once the app took the part: the next one waits for it.
                await _channel.Connection.SendRequestAsync(FleetWebPreviewMethods.Body,
                    JsonSerializer.SerializeToElement(new FleetWebPreviewBody(id, read > 0 ? Convert.ToBase64String(buffer, 0, read) : null, last), FleetPreviewJsonContext.Default.FleetWebPreviewBody),
                    new FleetRequestOptions { Timeout = WebBodyPartTimeout }, cancellationToken).ConfigureAwait(false);
                if (last) return;
            }
        }
        catch (FleetException exception) when (exception.Error.Code == FleetPreviewMethods.NotFound)
        {
            // The request ended meanwhile: the app answered without reading its body.
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException or FleetConnectionClosedException
                                              or System.Net.HttpListenerException or InvalidOperationException or FleetException)
        {
            // The browser stopped sending, or the app stopped reading: there is no request to go on with.
            if (_webAnswers.TryGetValue(id, out var answer)) answer.Fail(new IOException("The body of the request could not be sent: " + exception.Message));
            await CancelWebPreviewRequestAsync(id).ConfigureAwait(false);
        }
    }

    // Whether the event was one of a web app.
    private bool OnWebPreviewEvent(FleetEvent fleetEvent)
    {
        switch (fleetEvent.Event)
        {
            case FleetWebPreviewMethods.HeadEvent:
                if (fleetEvent.Payload?.Deserialize(FleetPreviewJsonContext.Default.FleetWebPreviewHead) is { RequestId: { } headOf } head && _webAnswers.TryGetValue(headOf, out var started))
                    started.Head.TrySetResult(head);
                return true;
            case FleetWebPreviewMethods.ChunkEvent:
                if (fleetEvent.Payload?.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpChunk) is { RequestId: { } chunkOf } chunk && _webAnswers.TryGetValue(chunkOf, out var parts))
                {
                    // A machine sends parts of the size agreed, in base64, and no more of them than its window beyond what was
                    // acknowledged: one that does otherwise is not listened to.
                    if (!parts.TryAdd(chunk))
                    {
                        parts.Fail(new IOException("The machine sent what is no part of an answer, or more than it was asked for."));
                        _ = CancelWebPreviewRequestAsync(chunkOf);
                    }
                }

                return true;
            case FleetWebPreviewMethods.EndEvent:
                if (fleetEvent.Payload?.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpEnd) is { RequestId: { } endOf } end && _webAnswers.TryGetValue(endOf, out var ended))
                {
                    if (end.Error is { } error and not "cancelled") ended.Fail(new IOException("The web app did not answer: " + error));
                    else ended.End();
                }

                return true;
            default:
                return false;
        }
    }

    private async Task CancelWebPreviewRequestAsync(string id)
    {
        if (!_webAnswers.TryRemove(id, out var answer)) return;
        answer.Fail(new IOException("The request was stopped."));
        if (_channel.Connection.State != FleetConnectionState.Open) return;
        try
        {
            await CallAsync(FleetPreviewMethods.HttpCancel, new FleetPreviewHttpCancel(id), FleetPreviewJsonContext.Default.FleetPreviewHttpCancel,
                FleetPreviewJsonContext.Default.FleetEmpty, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or TimeoutException or IOException or ObjectDisposedException or FleetConnectionClosedException)
        {
        }
    }

    private async Task AcknowledgeWebPreviewAsync(string id, int count)
    {
        if (_channel.Connection.State != FleetConnectionState.Open) return;
        try
        {
            await CallAsync(FleetWebPreviewMethods.Ack, new FleetWebPreviewAck(id, count), FleetPreviewJsonContext.Default.FleetWebPreviewAck,
                FleetPreviewJsonContext.Default.FleetEmpty, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or TimeoutException or IOException or ObjectDisposedException or FleetConnectionClosedException)
        {
        }
    }

    // An answer under way: its head, then its parts, never more of them than a few windows.
    private sealed class WebAnswer
    {
        private readonly Channel<byte[]> _parts = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private int _waiting;

        public TaskCompletionSource<FleetWebPreviewHead> Head { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChannelReader<byte[]> Parts => _parts.Reader;

        // Takes a part when it is one: of the size agreed at most, in base64, and not beyond what may wait here.
        public bool TryAdd(FleetPreviewHttpChunk chunk)
        {
            if (chunk.Data is not { Length: <= FleetWebPreviewMethods.ChunkCharacters } data || Interlocked.Increment(ref _waiting) > 4 * FleetWebPreviewMethods.Window) return false;
            var bytes = new byte[data.Length / 4 * 3 + 3];
            if (!Convert.TryFromBase64String(data, bytes, out var written)) return false;
            _parts.Writer.TryWrite(written == bytes.Length ? bytes : bytes[..written]);
            return true;
        }

        public void Taken() => Interlocked.Decrement(ref _waiting);

        public void End()
        {
            Head.TrySetException(new IOException("The web app ended its answer before it started one."));
            _parts.Writer.TryComplete();
        }

        public void Fail(Exception exception)
        {
            Head.TrySetException(exception);
            _parts.Writer.TryComplete(exception);
        }
    }

    // The body of an answer, read from the parts the node sends in order. It says what it read, so that the node sends
    // more; disposing it before the end stops the request.
    private sealed class WebAnswerStream(FleetNodeClient client, string id, WebAnswer answer, CancellationToken requestToken) : Stream
    {
        private byte[] _current = [];
        private int _offset;
        private int _unacknowledged;
        private bool _ended;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (_ended) return 0;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestToken);
                bool more;
                try
                {
                    more = await answer.Parts.WaitToReadAsync(linked.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    _ended = true;
                    client._webAnswers.TryRemove(id, out _);
                    throw;
                }

                if (!more)
                {
                    _ended = true;
                    client._webAnswers.TryRemove(id, out _);
                    return 0;
                }

                if (answer.Parts.TryRead(out var part))
                {
                    answer.Taken();
                    _current = part;
                    _offset = 0;
                    // Said by halves of the window: the node goes on before it ran out of what it may send.
                    if (++_unacknowledged >= FleetWebPreviewMethods.Window / 2)
                    {
                        _ = client.AcknowledgeWebPreviewAsync(id, _unacknowledged);
                        _unacknowledged = 0;
                    }
                }
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_ended) _ = client.CancelWebPreviewRequestAsync(id);
            base.Dispose(disposing);
        }
    }
}
