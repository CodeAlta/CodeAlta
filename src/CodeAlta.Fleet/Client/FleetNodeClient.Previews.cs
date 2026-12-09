using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Artifacts;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.Client;

public sealed partial class FleetNodeClient
{
    private readonly ConcurrentDictionary<string, PreviewAnswerStream> _previewAnswers = new(StringComparer.Ordinal);
    private readonly Lock _previewAnswerGate = new();
    private long _previewReservedBytes;
    private int _previewAnswersEndWithChannel;

    /// <summary>Lists what a session of the machine showed, the last first.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Its previews.</returns>
    /// <exception cref="FleetException">The node refused the call.</exception>
    public Task<FleetPreviewList> ListPreviewsAsync(string sessionId, CancellationToken cancellationToken = default)
        => CallAsync(FleetPreviewMethods.List, new FleetPreviewListParams(sessionId), FleetPreviewJsonContext.Default.FleetPreviewListParams, FleetPreviewJsonContext.Default.FleetPreviewList,
            null, cancellationToken);

    /// <summary>
    /// Asks the machine for a file of the page of a preview; the body of its answer streams as it comes. Open files
    /// share a byte budget on the channel, including bytes declared but not yet received.
    /// </summary>
    /// <param name="previewId">The preview.</param>
    /// <param name="head">Whether the browser asks about the file without reading it.</param>
    /// <param name="path">The path of the file below the page, still encoded.</param>
    /// <param name="viewPath">The path of the view on this computer: <c>/a/&lt;token&gt;/</c>.</param>
    /// <param name="accept">The <c>Accept</c> header of the request, or null.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <returns>The status, the type and the bytes of the file.</returns>
    /// <exception cref="FleetException">The node refused the request, or answered what is no answer.</exception>
    public async Task<HttpResponseMessage> SendPreviewRequestAsync(string previewId, bool head, string path, string viewPath, string? accept, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var stream = OpenPreviewAnswer(id, head);
        EndPreviewAnswersWithTheChannel();
        try
        {
            stream.RegisterCancellation(cancellationToken);
            var answer = await CallAsync(FleetPreviewMethods.Http, new FleetPreviewHttpRequest(id, previewId, head ? "HEAD" : "GET", path, viewPath, accept),
                FleetPreviewJsonContext.Default.FleetPreviewHttpRequest, FleetPreviewJsonContext.Default.FleetPreviewHttpResponse, null, cancellationToken).ConfigureAwait(false);
            if (answer.Status is < 200 or > 599 || answer.Length is < 0 or > ArtifactContent.MaximumServedBytes)
                throw new FleetException(FleetErrorCodes.ProtocolError, null, "The preview returned an invalid status or file length.");
            stream.SetExpectedLength(head ? 0 : answer.Length);
            // HEAD has no reader to observe a bad or missing end event.
            if (head) await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);

            var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new StreamContent(stream) };
            if (answer.ContentType is { } type && MediaTypeHeaderValue.TryParse(type, out var contentType)) response.Content.Headers.ContentType = contentType;
            if (answer.Length is { } length) response.Content.Headers.ContentLength = length;
            return response;
        }
        catch (JsonException exception)
        {
            var error = new IOException("The machine returned an invalid preview header.", exception);
            stream.Fail(error, cancel: true);
            throw error;
        }
        catch (Exception exception)
        {
            stream.Fail(exception, cancel: exception is not FleetException fleet || fleet.Error.Code == FleetErrorCodes.ProtocolError);
            throw;
        }
    }

    private PreviewAnswerStream OpenPreviewAnswer(string id, bool head)
    {
        lock (_previewAnswerGate)
        {
            if (_previewAnswers.Count >= FleetNodeService.MaxPreviewRequestsPerChannel)
                throw new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, "Too many preview files are open on this channel.");
            return _previewAnswers[id] = new PreviewAnswerStream(this, id, head);
        }
    }

    // A channel that closes ends the answers under way with an error: the browser is told, instead of waiting forever.
    // Asked once for the channel, not at each request, which would each stay with the channel until it closes.
    private void EndPreviewAnswersWithTheChannel()
    {
        if (Interlocked.Exchange(ref _previewAnswersEndWithChannel, 1) != 0) return;
        _ = _channel.Connection.Completion.ContinueWith(_ =>
        {
            var closed = new IOException("The channel to the machine of the preview closed.");
            foreach (var answer in _previewAnswers.Values) answer.OnChannelClosed(closed);

            foreach (var key in _webAnswers.Keys)
            {
                if (_webAnswers.TryRemove(key, out var orphan)) orphan.Fail(closed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool OnPreviewEvent(FleetEvent fleetEvent)
    {
        if (fleetEvent.Event is not (FleetPreviewMethods.HttpChunkEvent or FleetPreviewMethods.HttpEndEvent)) return OnWebPreviewEvent(fleetEvent);
        if (fleetEvent.Payload is not { ValueKind: JsonValueKind.Object } payload || !payload.TryGetProperty("requestId", out var id)
            || id.ValueKind != JsonValueKind.String || !_previewAnswers.TryGetValue(id.GetString()!, out var answer)) return true;
        try
        {
            var isChunk = fleetEvent.Event == FleetPreviewMethods.HttpChunkEvent;
            if (!payload.TryGetProperty(isChunk ? "sequence" : "count", out _)) throw new IOException("The preview event has no chunk number.");
            if (isChunk)
                answer.Append(payload.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpChunk)!);
            else
                answer.End(payload.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpEnd)!);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or IOException)
        {
            answer.Fail(new IOException("The machine returned an invalid or incomplete preview file.", exception), cancel: true);
        }
        return true;
    }

    private async Task CancelPreviewRequestAsync(string id)
    {
        if (_channel.Connection.State != FleetConnectionState.Open) return;
        try
        {
            await CallAsync(FleetPreviewMethods.HttpCancel, new FleetPreviewHttpCancel(id), FleetPreviewJsonContext.Default.FleetPreviewHttpCancel,
                FleetPreviewJsonContext.Default.FleetEmpty, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or TimeoutException or IOException or ObjectDisposedException or JsonException or OperationCanceledException)
        {
        }
    }

    // Chunks and the end can arrive before the header. Check them on arrival, and check the header
    // against anything already received. Never wait for a reader on the shared connection's event loop.
    private sealed class PreviewAnswerStream(FleetNodeClient client, string id, bool head) : Stream
    {
        private const int ChunkBytes = FleetNodeService.PreviewChunkBytes;
        private const int EncodedChunkChars = (ChunkBytes + 2) / 3 * 4;
        private const int QueueCapacity = (int)((ArtifactContent.MaximumServedBytes + ChunkBytes - 1) / ChunkBytes);
        private readonly Channel<byte[]> _parts = Channel.CreateBounded<byte[]>(QueueCapacity);
        private long? _expected = head ? 0 : null;
        private long _received;
        private long _next;
        private long _reserved;
        private bool _ended;
        private Exception? _error;
        private CancellationTokenRegistration _registration;
        private byte[] _current = [];
        private int _offset;

        public void RegisterCancellation(CancellationToken token)
        {
            lock (client._previewAnswerGate)
            {
                if (_error is not null) throw _error;
                _registration = token.Register(() => Fail(new OperationCanceledException(token), cancel: true));
            }
        }

        public void SetExpectedLength(long? length)
        {
            lock (client._previewAnswerGate)
            {
                if (_error is not null) throw _error;
                _expected = length;
                if (_received > length || (_ended && length.HasValue && _received != length)) throw new IOException("The preview file length does not match its header.");
                // A caller may allocate the declared size as soon as it sees the header.
                Reserve(length ?? _received);
            }
        }

        public void Append(FleetPreviewHttpChunk chunk)
        {
            lock (client._previewAnswerGate)
            {
                if (_error is not null) return;
                if (_ended || chunk.Sequence != _next || chunk.Data is not { Length: > 0 and <= EncodedChunkChars }
                    || !Base64.IsValid(chunk.Data, out var length) || length is 0 or > ChunkBytes)
                    throw new IOException("Invalid preview chunk.");
                if (_received + length > _expected) throw new IOException("The preview exceeds its declared length.");
                Reserve(_expected ?? (_received + length));
                if (!_parts.Writer.TryWrite(Convert.FromBase64String(chunk.Data))) throw new IOException("Too many preview chunks are waiting to be read.");
                _next++;
                _received += length;
            }
        }

        // Called under the channel's gate. Keep the reservation through EOF or disposal, including
        // bytes already handed to a reader that may be assembling the file.
        private void Reserve(long length)
        {
            var total = client._previewReservedBytes - _reserved + length;
            if (total > ArtifactContent.MaximumServedBytes) throw new IOException("The open preview files exceed the channel's byte limit.");
            client._previewReservedBytes = total;
            _reserved = length;
        }

        public void End(FleetPreviewHttpEnd end)
        {
            lock (client._previewAnswerGate)
            {
                if (_error is not null) return;
                if (_ended || end.Error is not null || _next != end.Count || (_expected.HasValue && _received != _expected))
                    throw new IOException("The machine did not finish the preview file.");
                _ended = true;
                _parts.Writer.TryComplete();
            }
        }

        public void OnChannelClosed(IOException error)
        {
            lock (client._previewAnswerGate)
            {
                // A file that ended before the channel closed is still readable.
                if (!_ended) Fail(error, cancel: false);
            }
        }

        public void Fail(Exception error, bool cancel)
        {
            lock (client._previewAnswerGate)
            {
                if (!client._previewAnswers.TryRemove(id, out _)) return;
                _error = error;
                _registration.Unregister();
                _parts.Writer.TryComplete();
                while (_parts.Reader.TryRead(out _)) { }
                _current = [];
                Reserve(0);
                if (_ended) cancel = false;
            }
            if (cancel) _ = client.CancelPreviewRequestAsync(id);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (true)
                {
                    if (ReadBuffered(buffer.Span) is { } count) return count;
                    await _parts.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException exception)
            {
                Fail(exception, cancel: true);
                throw;
            }
        }

        // Null means the next chunk or the end has not arrived yet.
        private int? ReadBuffered(Span<byte> buffer)
        {
            lock (client._previewAnswerGate)
            {
                if (_error is not null) throw _error;
                if (buffer.IsEmpty) return 0;
                if (_current.Length == 0)
                {
                    if (_parts.Reader.TryRead(out var next)) _current = next;
                    else
                    {
                        if (!_ended) return null;
                        _registration.Unregister();
                        client._previewAnswers.TryRemove(id, out _);
                        Reserve(0);
                        return 0;
                    }
                }

                var count = Math.Min(buffer.Length, _current.Length - _offset);
                _current.AsSpan(_offset, count).CopyTo(buffer);
                _offset += count;
                if (_offset == _current.Length)
                {
                    _current = [];
                    _offset = 0;
                }
                return count;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) Fail(new ObjectDisposedException(nameof(PreviewAnswerStream)), cancel: true);
            base.Dispose(disposing);
        }
    }
}
