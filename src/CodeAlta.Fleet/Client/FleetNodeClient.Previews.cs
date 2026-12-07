using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.Client;

public sealed partial class FleetNodeClient
{
    private readonly ConcurrentDictionary<string, Channel<FleetPreviewHttpChunk>> _previewAnswers = new(StringComparer.Ordinal);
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
    /// Asks the machine for a file of the page of a preview; the body of its answer streams as it comes. Who reads it bounds
    /// what it takes: a machine is not trusted to send no more than a file a page is served.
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
        // The parts may come before the answer of the call: they wait here.
        var parts = Channel.CreateUnbounded<FleetPreviewHttpChunk>(new UnboundedChannelOptions { SingleReader = true });
        _previewAnswers[id] = parts;
        EndPreviewAnswersWithTheChannel();
        FleetPreviewHttpResponse answer;
        try
        {
            answer = await CallAsync(FleetPreviewMethods.Http, new FleetPreviewHttpRequest(id, previewId, head ? "HEAD" : "GET", path, viewPath, accept),
                FleetPreviewJsonContext.Default.FleetPreviewHttpRequest, FleetPreviewJsonContext.Default.FleetPreviewHttpResponse, null, cancellationToken).ConfigureAwait(false);
            // A status that is none, or a length that is none: the answer is dropped here, with what waits for it.
            if (answer.Status is < 200 or > 599 || answer.Length < 0) throw new FleetException(FleetErrorCodes.ProtocolError, null, "The machine answered what is no answer to a request.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped before its answer started: the node is told, or it would still send it.
            await CancelPreviewRequestAsync(id).ConfigureAwait(false);
            throw;
        }
        catch
        {
            _previewAnswers.TryRemove(id, out _);
            throw;
        }

        var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new StreamContent(new PreviewAnswerStream(this, id, parts.Reader, cancellationToken)) };
        if (answer.ContentType is { } type && MediaTypeHeaderValue.TryParse(type, out var contentType)) response.Content.Headers.ContentType = contentType;
        if (answer.Length is { } length) response.Content.Headers.ContentLength = length;
        return response;
    }

    // A channel that closes ends the answers under way with an error: the browser is told, instead of waiting forever.
    // Asked once for the channel, not at each request, which would each stay with the channel until it closes.
    private void EndPreviewAnswersWithTheChannel()
    {
        if (Interlocked.Exchange(ref _previewAnswersEndWithChannel, 1) != 0) return;
        _ = _channel.Connection.Completion.ContinueWith(_ =>
        {
            var closed = new IOException("The channel to the machine of the preview closed.");
            foreach (var key in _previewAnswers.Keys)
            {
                if (_previewAnswers.TryRemove(key, out var orphan)) orphan.Writer.TryComplete(closed);
            }

            foreach (var key in _webAnswers.Keys)
            {
                if (_webAnswers.TryRemove(key, out var orphan)) orphan.Fail(closed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Whether the event was one of a preview.
    private bool OnPreviewEvent(FleetEvent fleetEvent)
    {
        switch (fleetEvent.Event)
        {
            case FleetPreviewMethods.HttpChunkEvent:
                if (fleetEvent.Payload?.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpChunk) is { } chunk && _previewAnswers.TryGetValue(chunk.RequestId, out var parts))
                    parts.Writer.TryWrite(chunk);
                return true;
            case FleetPreviewMethods.HttpEndEvent:
                if (fleetEvent.Payload?.Deserialize(FleetPreviewJsonContext.Default.FleetPreviewHttpEnd) is { } end && _previewAnswers.TryGetValue(end.RequestId, out var ended))
                {
                    if (end.Error is { } error and not "cancelled") ended.Writer.TryComplete(new IOException("The machine stopped answering: " + error));
                    else ended.Writer.TryComplete();
                }

                return true;
            default:
                return OnWebPreviewEvent(fleetEvent);
        }
    }

    private async Task CancelPreviewRequestAsync(string id)
    {
        if (!_previewAnswers.TryRemove(id, out _)) return;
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

    // The body of an answer, read from the parts the node sends in order; disposing it before the end stops the request.
    private sealed class PreviewAnswerStream(FleetNodeClient client, string id, ChannelReader<FleetPreviewHttpChunk> parts, CancellationToken requestToken) : Stream
    {
        private byte[] _current = [];
        private int _offset;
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
                if (!await parts.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                {
                    _ended = true;
                    client._previewAnswers.TryRemove(id, out _);
                    return 0;
                }

                if (parts.TryRead(out var chunk))
                {
                    _current = Convert.FromBase64String(chunk.Data);
                    _offset = 0;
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
            if (disposing && !_ended) _ = client.CancelPreviewRequestAsync(id);
            base.Dispose(disposing);
        }
    }
}
