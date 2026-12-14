using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.Processes;
using XenoAtom.Logging;

namespace CodeAlta.Acp;

/// <summary>
/// High-level ACP JSON-RPC client.
/// </summary>
public sealed partial class AcpClient : IAsyncDisposable
{
    private readonly AcpProcess? _process;
    private static readonly TimeSpan HostedExitGrace = TimeSpan.FromSeconds(2);

    private AcpHostedProcess? _hosted;
    private ProcessOutputLineReader? _hostedOutput;
    private readonly AcpJsonRpcTransport _transport;
    private readonly JsonSerializerOptions _jsonOptions;
    private InitializeResponse? _initializeResponse;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private AcpClient(
        AcpProcess? process,
        AcpJsonRpcTransport transport,
        JsonSerializerOptions jsonOptions)
    {
        _process = process;
        _transport = transport;
        _jsonOptions = jsonOptions;
    }

    /// <summary>
    /// Gets the initialize response returned by the agent.
    /// </summary>
    public InitializeResponse InitializeResponse => _initializeResponse
        ?? throw new InvalidOperationException("The ACP client has not been initialized.");

    /// <summary>
    /// Starts an ACP process, performs initialization, and returns a connected client.
    /// </summary>
    public static async Task<AcpClient> StartAsync(
        AcpClientOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var logger = LogManager.GetLogger("acp.client");
        var process = AcpProcess.Start(options.ProcessOptions, logger);
        var jsonOptions = CreateJsonSerializerOptions();
        var transport = new AcpJsonRpcTransport(
            process.ReadLineAsync,
            process.StandardInput,
            jsonOptions,
            logger,
            () => DescribeExit(options.ProcessOptions.FileName, process),
            options.MessageHandler);

        var client = new AcpClient(process, transport, jsonOptions);
        try
        {
            await client.InitializeFromOptionsAsync(options, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Connects an ACP client to existing streams and performs initialization.
    /// </summary>
    public static Task<AcpClient> ConnectAsync(
        Stream serverOutput,
        Stream clientInput,
        InitializeRequest initializeRequest,
        CancellationToken cancellationToken = default)
        => ConnectAsync(serverOutput, clientInput, initializeRequest, messageHandler: null, cancellationToken);

    /// <summary>
    /// Connects an ACP client to existing streams, gives each message of the agent to a handler, and performs initialization.
    /// </summary>
    /// <param name="serverOutput">What the agent writes.</param>
    /// <param name="clientInput">What the agent reads.</param>
    /// <param name="initializeRequest">The initialize request.</param>
    /// <param name="messageHandler">
    /// Called on the reading loop for each notification and request of the agent, in order, before the response that
    /// follows it completes: it must not wait. <see langword="null" /> to read the messages with <see cref="StreamAsync" />.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the initialization.</param>
    /// <returns>The connected client.</returns>
    public static async Task<AcpClient> ConnectAsync(
        Stream serverOutput,
        Stream clientInput,
        InitializeRequest initializeRequest,
        Action<AcpServerMessage>? messageHandler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverOutput);
        ArgumentNullException.ThrowIfNull(clientInput);
        ArgumentNullException.ThrowIfNull(initializeRequest);

        var logger = LogManager.GetLogger("acp.client");
        var jsonOptions = CreateJsonSerializerOptions();
        var transport = new AcpJsonRpcTransport(serverOutput, clientInput, jsonOptions, logger, messageHandler);
        var client = new AcpClient(process: null, transport, jsonOptions);
        try
        {
            client._initializeResponse = await client.InitializeCoreAsync(initializeRequest, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Connects an ACP client to the process of an agent that another component started (in the sandbox of a session),
    /// gives each message of the agent to a handler, and performs initialization. The client ends the process when it
    /// is disposed, and explains its exit with the last lines of its errors.
    /// </summary>
    /// <param name="process">The process of the agent.</param>
    /// <param name="initializeRequest">The initialize request.</param>
    /// <param name="messageHandler">Called on the reading loop for each notification and request of the agent, in order: it must not wait.</param>
    /// <param name="initializeTimeout">How long the agent has to answer <c>initialize</c>.</param>
    /// <param name="cancellationToken">A token to cancel the initialization.</param>
    /// <returns>The connected client.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="process"/> or <paramref name="initializeRequest"/> is null.</exception>
    /// <exception cref="TimeoutException">The agent did not answer <c>initialize</c> in time.</exception>
    public static async Task<AcpClient> ConnectAsync(
        AcpHostedProcess process,
        InitializeRequest initializeRequest,
        Action<AcpServerMessage>? messageHandler,
        TimeSpan initializeTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(initializeRequest);

        var logger = LogManager.GetLogger("acp.client");
        var jsonOptions = CreateJsonSerializerOptions();
        var lines = new StreamReader(process.StandardOutput, new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        // On Windows, a synchronous pipe from a sandboxed process ignores CancellationToken during ReadLineAsync:
        // read it through ProcessOutputLineReader so disposal always unblocks the transport read loop immediately.
        var output = OperatingSystem.IsWindows()
            ? ProcessOutputLineReader.StartOnThread(lines, $"ACP {process.Name} output")
            : ProcessOutputLineReader.Start(lines, AcpProcess.ReadAheadLines);
        var transport = new AcpJsonRpcTransport(
            output.ReadLineAsync,
            process.StandardInput,
            jsonOptions,
            logger,
            process.DescribeExit,
            messageHandler);
        var client = new AcpClient(process: null, transport, jsonOptions) { _hosted = process, _hostedOutput = output };
        try
        {
            client._initializeResponse = await transport.SendRequestAsync<InitializeRequest, InitializeResponse>("initialize", initializeRequest, initializeTimeout, cancellationToken)
                .ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Gets a task that ends when the agent's output ends (it exited) or the client is disposed.
    /// </summary>
    public Task Completion => _transport.Completion;

    /// <summary>
    /// Gets the process id of the agent, or <see langword="null" /> for a client connected to streams.
    /// </summary>
    public int? ProcessId => _process?.Id;

    /// <summary>
    /// Gets whether the agent process exited; always <see langword="false" /> for a client connected to streams.
    /// </summary>
    public bool HasExited => _process?.HasExited ?? _hosted?.Exited.IsCompleted ?? false;

    /// <summary>
    /// Gets the last lines the agent wrote to its standard error, or an empty string.
    /// </summary>
    public string ErrorTail => _process?.ErrorTail ?? _hosted?.ErrorTail ?? string.Empty;

    /// <summary>
    /// Streams raw server-initiated ACP messages.
    /// </summary>
    public async IAsyncEnumerable<AcpServerMessage> StreamAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var message in _transport.Messages.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    /// <summary>
    /// Sends a raw typed JSON-RPC response to a server-initiated request.
    /// </summary>
    public Task RespondToRequestAsync<TResult>(
        RequestId requestId,
        TResult result,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _transport.SendResponseAsync(requestId, result, cancellationToken);
    }

    /// <summary>
    /// Answers a server-initiated request with a JSON-RPC error.
    /// </summary>
    /// <param name="requestId">The id of the request.</param>
    /// <param name="code">The JSON-RPC error code, such as <c>-32601</c> for a method the client does not have.</param>
    /// <param name="message">The error message.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="message" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the client is disposed.</exception>
    public Task RespondWithErrorAsync(
        RequestId requestId,
        int code,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _transport.SendErrorResponseAsync(requestId, code, message, cancellationToken);
    }

    /// <summary>
    /// Sends a raw typed ACP JSON-RPC request.
    /// </summary>
    public Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(parameters);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _transport.SendRequestAsync<TParams, TResult>(method, parameters, cancellationToken);
    }

    /// <summary>
    /// Sends a raw typed ACP JSON-RPC request that fails with a <see cref="TimeoutException" /> when the agent does not
    /// answer in time. The agent is sent <c>$/cancel_request</c> for a request that times out or is cancelled.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="parameters">The parameters.</param>
    /// <param name="timeout">How long the agent has to answer; <see cref="Timeout.InfiniteTimeSpan" /> for no limit.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The result of the request.</returns>
    /// <exception cref="TimeoutException">Thrown when the agent does not answer in time.</exception>
    /// <exception cref="AcpJsonRpcException">Thrown when the agent answers with an error.</exception>
    /// <exception cref="AcpConnectionClosedException">Thrown when the agent exited.</exception>
    public Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(parameters);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _transport.SendRequestAsync<TParams, TResult>(method, parameters, timeout, cancellationToken);
    }

    /// <summary>
    /// Asks the agent to stop the prompt turn of a session (<c>session/cancel</c>). The pending
    /// <c>session/prompt</c> then ends with the stop reason <c>cancelled</c>.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="sessionId" /> is empty.</exception>
    public Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return SessionCancelAsync(new CancelNotification { SessionId = new SessionId { Value = sessionId } }, cancellationToken);
    }

    /// <summary>
    /// Sends a raw ACP JSON-RPC notification.
    /// </summary>
    public Task SendNotificationAsync<TParams>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(parameters);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _transport.SendNotificationAsync(method, parameters, cancellationToken);
    }

    /// <summary>
    /// Creates serializer options for ACP DTOs.
    /// </summary>
    public static JsonSerializerOptions CreateJsonSerializerOptions()
    {
        return new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = AcpJsonSerializerContext.Default
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hosted is not null)
        {
            // A read of the output of a process another component started may not stop when it is cancelled: the
            // process ends first, which closes its output. It is told to end, as its input closes, and given a moment.
            try
            {
                await _hosted.StandardInput.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }

            await Task.WhenAny(_hosted.Exited, Task.Delay(HostedExitGrace)).ConfigureAwait(false);
            await _hosted.End().ConfigureAwait(false);
        }

        _hostedOutput?.Dispose();
        await _transport.DisposeAsync().ConfigureAwait(false);
        if (_process is not null)
        {
            await _process.DisposeAsync().ConfigureAwait(false);
        }

        GC.KeepAlive(_jsonOptions);
    }

    private async Task InitializeFromOptionsAsync(
        AcpClientOptions options,
        CancellationToken cancellationToken)
    {
        var initializeRequest = new InitializeRequest
        {
            ClientInfo = options.ClientInfo,
            ClientCapabilities = options.ClientCapabilities,
            ProtocolVersion = new ProtocolVersion
            {
                Value = CreateNumberElement(options.ProtocolVersion)
            },
        };
        _initializeResponse = await _transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
                "initialize",
                initializeRequest,
                options.InitializeTimeout,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string DescribeExit(string fileName, AcpProcess process)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var (exitCode, errorTail) = process.DescribeExit(TimeSpan.FromSeconds(2));
        var tail = errorTail.Trim();
        var message = exitCode is { } code
            ? $"The ACP agent '{name}' exited with code {code}."
            : $"The ACP agent '{name}' closed its output.";
        return tail.Length == 0 ? message : $"{message}{Environment.NewLine}{tail}";
    }

    private static JsonElement CreateNumberElement(ushort value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteNumberValue(value);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private Task<InitializeResponse> InitializeCoreAsync(
        InitializeRequest request,
        CancellationToken cancellationToken)
    {
        return _transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
            "initialize",
            request,
            cancellationToken);
    }
}
