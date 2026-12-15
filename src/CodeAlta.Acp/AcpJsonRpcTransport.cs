using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using XenoAtom.Logging;

namespace CodeAlta.Acp;

internal sealed class AcpJsonRpcTransport : IAsyncDisposable
{
    private static readonly byte[] NewLine = [(byte)'\n'];
    private static readonly TimeSpan CancelRequestWriteTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<CancellationToken, ValueTask<string?>> _readLine;
    private readonly Stream _outputStream;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Func<string?>? _describeClose;
    private readonly Action<AcpServerMessage>? _messageHandler;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    private readonly Channel<AcpServerMessage> _incomingMessages;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _readLoop;
    private readonly Logger? _logger;
    private long _nextId;
    private volatile Exception? _closedError;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal AcpJsonRpcTransport(Stream inputStream, Stream outputStream, JsonSerializerOptions jsonOptions, Logger? logger = null)
        : this(CreateLineReader(inputStream), outputStream, jsonOptions, logger, describeClose: null)
    {
    }

    internal AcpJsonRpcTransport(Stream inputStream, Stream outputStream, JsonSerializerOptions jsonOptions, Logger? logger, Action<AcpServerMessage>? messageHandler)
        : this(CreateLineReader(inputStream), outputStream, jsonOptions, logger, describeClose: null, messageHandler)
    {
    }

    internal AcpJsonRpcTransport(
        Func<CancellationToken, ValueTask<string?>> readLine,
        Stream outputStream,
        JsonSerializerOptions jsonOptions,
        Logger? logger,
        Func<string?>? describeClose)
        : this(readLine, outputStream, jsonOptions, logger, describeClose, messageHandler: null)
    {
    }

    // A message handler is called on the reading loop for each message of the agent, in the order of its output,
    // before the response that follows it completes its request: it must not wait. Without one, the messages go
    // to Messages.
    internal AcpJsonRpcTransport(
        Func<CancellationToken, ValueTask<string?>> readLine,
        Stream outputStream,
        JsonSerializerOptions jsonOptions,
        Logger? logger,
        Func<string?>? describeClose,
        Action<AcpServerMessage>? messageHandler)
    {
        ArgumentNullException.ThrowIfNull(readLine);
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentNullException.ThrowIfNull(jsonOptions);

        _readLine = readLine;
        _outputStream = outputStream;
        _jsonOptions = jsonOptions;
        _logger = logger;
        _describeClose = describeClose;
        _messageHandler = messageHandler;
        _incomingMessages = Channel.CreateUnbounded<AcpServerMessage>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true
        });
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    internal ChannelReader<AcpServerMessage> Messages => _incomingMessages.Reader;

    /// <summary>Gets a task that ends when the agent's output ends or the transport is disposed.</summary>
    internal Task Completion => _completion.Task;

    internal Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default)
        => SendRequestAsync<TParams, TResult>(method, parameters, timeout: null, cancellationToken);

    internal async Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ThrowIfClosed(method);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;

        using var timeoutSource = timeout is { } limit && limit != Timeout.InfiniteTimeSpan ? new CancellationTokenSource(limit) : null;
        using var linked = timeoutSource is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var token = linked?.Token ?? cancellationToken;
        try
        {
            await using var registration = token.Register(() => tcs.TrySetCanceled(token));
            var requestSent = false;
            JsonElement resultElement;
            try
            {
                await WriteEnvelopeAsync(
                        method,
                        id,
                        writer =>
                        {
                            writer.WritePropertyName("params");
                            JsonSerializer.Serialize(writer, parameters, GetJsonTypeInfo<TParams>());
                        },
                        token,
                        cancelRequestIdOnLateWrite: id)
                    .ConfigureAwait(false);
                requestSent = true;
                resultElement = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!IsDisposed && _closedError is null)
            {
                if (requestSent)
                {
                    await TrySendCancelRequestAsync(id).ConfigureAwait(false);
                }

                if (timeoutSource?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"The ACP agent did not answer '{method}' within {timeout!.Value.TotalSeconds:0} seconds.");
                }

                throw;
            }

            return resultElement.Deserialize(GetJsonTypeInfo<TResult>())
                ?? throw new AcpJsonRpcException(-1, $"Failed to deserialize ACP response for '{method}'.");
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
            // Settle an abandoned request TCS before returning and observe any fault already set by FaultConnection.
            tcs.TrySetCanceled();
            if (tcs.Task.IsFaulted)
            {
                _ = tcs.Task.Exception;
            }
        }
    }

    internal async Task SendNotificationAsync<TParams>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ThrowIfClosed(method);

        await WriteEnvelopeAsync(
                method,
                id: null,
                writer =>
                {
                    writer.WritePropertyName("params");
                    JsonSerializer.Serialize(writer, parameters, GetJsonTypeInfo<TParams>());
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task SendResponseAsync<TResult>(
        RequestId id,
        TResult result,
        CancellationToken cancellationToken = default)
    {
        var bufferWriter = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            JsonSerializer.Serialize(writer, id, GetJsonTypeInfo<RequestId>());
            writer.WritePropertyName("result");
            JsonSerializer.Serialize(writer, result, GetJsonTypeInfo<TResult>());
            writer.WriteEndObject();
        }

        bufferWriter.Write(NewLine);
        await WriteBufferAsync(bufferWriter.WrittenMemory, cancellationToken).ConfigureAwait(false);
    }

    internal Task SendErrorResponseAsync(
        RequestId id,
        int code,
        string message,
        CancellationToken cancellationToken = default)
        => SendErrorResponseAsync(id, code, message, data: null, cancellationToken);

    internal async Task SendErrorResponseAsync(
        RequestId id,
        int code,
        string message,
        JsonElement? data,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var bufferWriter = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            JsonSerializer.Serialize(writer, id, GetJsonTypeInfo<RequestId>());
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            if (data is { ValueKind: not JsonValueKind.Undefined } value)
            {
                writer.WritePropertyName("data");
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        bufferWriter.Write(NewLine);
        await WriteBufferAsync(bufferWriter.WrittenMemory, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _closedError ??= new AcpConnectionClosedException("The ACP connection was closed.");
        await _cts.CancelAsync().ConfigureAwait(false);
        FailPendingRequests();
        _incomingMessages.Writer.TryComplete();

        try
        {
            await _readLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _completion.TrySetResult();
        _cts.Dispose();
    }

    private static Func<CancellationToken, ValueTask<string?>> CreateLineReader(Stream inputStream)
    {
        ArgumentNullException.ThrowIfNull(inputStream);
        var reader = new StreamReader(inputStream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return reader.ReadLineAsync;
    }

    private void ThrowIfClosed(string method)
    {
        if (_closedError is { } error)
        {
            throw new AcpConnectionClosedException($"The ACP agent cannot take '{method}': {error.Message}", error);
        }
    }

    private async Task TrySendCancelRequestAsync(long id)
    {
        CancellationTokenSource? cancelTimeout = null;
        try
        {
            cancelTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cancelTimeout.CancelAfter(CancelRequestWriteTimeout);
            await WriteEnvelopeAsync(
                    "$/cancel_request",
                    id: null,
                    writer =>
                    {
                        writer.WriteStartObject("params");
                        writer.WriteNumber("requestId", id);
                        writer.WriteEndObject();
                    },
                    cancelTimeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The agent is gone or stopped reading its input: nothing to cancel.
        }
        finally
        {
            cancelTimeout?.Dispose();
        }
    }

    private async Task WriteEnvelopeAsync(
        string method,
        long? id,
        Action<Utf8JsonWriter>? writeParams,
        CancellationToken cancellationToken,
        long? cancelRequestIdOnLateWrite = null)
    {
        var bufferWriter = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", method);
            if (id.HasValue)
            {
                writer.WriteNumber("id", id.Value);
            }

            writeParams?.Invoke(writer);
            writer.WriteEndObject();
        }

        bufferWriter.Write(NewLine);
        await WriteBufferAsync(bufferWriter.WrittenMemory, cancellationToken, cancelRequestIdOnLateWrite).ConfigureAwait(false);
    }

    private volatile Exception? _writeError;

    private async Task WriteBufferAsync(ReadOnlyMemory<byte> framedBuffer, CancellationToken cancellationToken, long? cancelRequestIdOnLateWrite = null)
    {
        var payload = framedBuffer.Length > 0 && framedBuffer.Span[^1] == (byte)'\n'
            ? framedBuffer[..^1]
            : framedBuffer;
        _logger?.Trace($"ACP Send: {Encoding.UTF8.GetString(payload.Span)}");

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_writeError is { } priorError)
        {
            _writeLock.Release();
            throw new AcpConnectionClosedException($"The ACP output stream is closed after a previous write failure: {priorError.Message}", priorError);
        }

        if (!cancellationToken.CanBeCanceled)
        {
            await WriteLockedAsync(framedBuffer).ConfigureAwait(false);
            return;
        }

        // Start the indivisible frame write on the thread pool so a stream that blocks synchronously inside WriteAsync
        // cannot defeat the caller's WaitAsync(cancellationToken). The frame (payload + newline + flush) always finishes
        // or faults the connection before _writeLock is released so no later write can interleave or corrupt framing.
        var writeTask = Task.Run(() => WriteLockedAsync(framedBuffer));
        try
        {
            await writeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = writeTask.ContinueWith(
                static (task, state) =>
                {
                    if (task.IsFaulted)
                    {
                        _ = task.Exception;
                        return;
                    }

                    // If an already-admitted request write finishes late after the caller timed out/canceled, send a bounded
                    // $/cancel_request so the agent does not keep executing an unowned request.
                    if (state is (AcpJsonRpcTransport transport, long lateRequestId) && !transport.IsDisposed && transport._closedError is null)
                    {
                        _ = transport.TrySendCancelRequestAsync(lateRequestId);
                    }
                },
                cancelRequestIdOnLateWrite is { } lateId ? (object)(this, lateId) : null,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private async Task WriteLockedAsync(ReadOnlyMemory<byte> framedBuffer)
    {
        try
        {
            await _outputStream.WriteAsync(framedBuffer, CancellationToken.None).ConfigureAwait(false);
            await _outputStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _writeError ??= exception;
            var closed = _closedError as AcpConnectionClosedException;
            if (closed is null)
            {
                var description = _describeClose?.Invoke();
                closed = new AcpConnectionClosedException(
                    string.IsNullOrWhiteSpace(description) ? $"The ACP output stream failed: {exception.Message}" : description,
                    exception);
            }

            FaultConnection(closed);
            throw closed;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void FaultConnection(AcpConnectionClosedException error)
    {
        _closedError ??= error;
        FailPendingRequests();
        _incomingMessages.Writer.TryComplete();
        _completion.TrySetResult();
        if (!IsDisposed)
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _readLine(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                ProcessLine(line);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            error = ex;
        }
        finally
        {
            if (_closedError is null)
            {
                var description = _describeClose?.Invoke();
                _closedError = new AcpConnectionClosedException(
                    string.IsNullOrWhiteSpace(description) ? "The ACP agent closed its output." : description,
                    error);
            }

            FailPendingRequests();
            _incomingMessages.Writer.TryComplete();
            _completion.TrySetResult();
        }
    }

    private void FailPendingRequests()
    {
        var error = _closedError ?? new AcpConnectionClosedException("The ACP connection was closed.");
        foreach (var pending in _pendingRequests.Values)
        {
            pending.TrySetException(new AcpConnectionClosedException(error.Message, error.InnerException));
        }
    }

    private void ProcessLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        _logger?.Trace($"ACP Receive: {line}");

        JsonElement element;
        try
        {
            using var document = JsonDocument.Parse(line);
            element = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Agents can write logs to their standard output before the protocol starts.
            _logger?.Debug($"ACP agent wrote a line that is not JSON-RPC: {(line.Length > 500 ? line[..500] : line)}");
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var hasId = element.TryGetProperty("id", out var idProp);
        var hasMethod = element.TryGetProperty("method", out var methodProp);
        var hasResult = element.TryGetProperty("result", out var resultProp);
        var hasError = element.TryGetProperty("error", out var errorProp);

        if (hasId && !hasMethod && (hasResult || hasError))
        {
            if (TryGetResponseId(idProp, out var numericId) && _pendingRequests.TryRemove(numericId, out var pending))
            {
                if (hasError)
                {
                    var code = errorProp.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var parsedCode) ? parsedCode : -1;
                    var message = errorProp.TryGetProperty("message", out var messageProp)
                        ? messageProp.GetString() ?? "Unknown error"
                        : "Unknown error";
                    pending.TrySetException(new AcpJsonRpcException(code, message, errorProp.Clone()));
                }
                else
                {
                    pending.TrySetResult(resultProp.Clone());
                }
            }

            return;
        }

        if (!hasMethod)
        {
            return;
        }

        RequestId? requestId = null;
        if (hasId)
        {
            requestId = idProp.Deserialize(GetJsonTypeInfo<RequestId>());
        }

        var method = methodProp.GetString() ?? string.Empty;
        var parameters = element.TryGetProperty("params", out var paramsProp) ? paramsProp.Clone() : default;
        var serverMessage = new AcpServerMessage(method, parameters, requestId);
        if (_messageHandler is { } handler)
        {
            try
            {
                handler(serverMessage);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger?.Error(ex, $"The handler of an ACP message '{method}' failed.");
            }

            return;
        }

        _incomingMessages.Writer.TryWrite(serverMessage);
    }

    private static bool TryGetResponseId(JsonElement id, out long value)
    {
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out value))
        {
            return true;
        }

        // Some agents echo a numeric id as a string.
        if (id.ValueKind == JsonValueKind.String && long.TryParse(id.GetString(), out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private JsonTypeInfo<T> GetJsonTypeInfo<T>()
    {
        var typeInfo = _jsonOptions.GetTypeInfo(typeof(T));
        if (typeInfo is JsonTypeInfo<T> typedTypeInfo)
        {
            return typedTypeInfo;
        }

        throw new InvalidOperationException($"ACP JSON metadata is not available for type '{typeof(T).FullName}'.");
    }
}
