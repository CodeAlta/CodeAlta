#pragma warning disable OPENAI001

using System.Buffers;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.OpenAI.Codex;
using OpenAI;
using OpenAI.Responses;

namespace CodeAlta.Agent.OpenAI;

internal sealed class OpenAICodexSubscriptionWebSocketSession : IOpenAIResponsesWebSocketSession
{
    private const int ReceiveBufferSize = 1024 * 16;
    private const string ResponsesWebSocketsBetaHeader = "responses_websockets=2026-02-06";
    private const string WebSocketErrorCodeDataKey = "OpenAI.WebSocketErrorCode";
    private const string WebSocketErrorPayloadDataKey = "OpenAI.WebSocketErrorPayload";
    private const string WebSocketErrorTypeDataKey = "OpenAI.WebSocketErrorType";
    private const string WebSocketWrappedErrorDataKey = "OpenAI.WebSocketWrappedError";
    private const string WebSocketConnectionLimitReachedCode = "websocket_connection_limit_reached";
    private const string WebSocketConnectionLimitReachedMessage = "Responses websocket connection limit reached (60 minutes). Create a new websocket connection to continue.";
    private const string PreviousResponseNotFoundCode = "previous_response_not_found";
    private const string PreviousResponseNotFoundMessage = "Previous response was not found. Retrying the full request.";
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly Uri _baseUri;
    private readonly OpenAICodexSubscriptionOptions _options;
    private readonly OpenAICodexSubscriptionAuthManager _authManager;
    private readonly string _sessionId;
    private readonly string _cacheKey;
    private readonly string _userAgentApplicationId;
    private readonly TimeSpan _receiveIdleTimeout;
    private readonly SemaphoreSlim _streamSemaphore = new(initialCount: 1, maxCount: 1);

    private ClientWebSocket? _webSocket;
    private string? _authenticatedAccessToken;
    private bool _disposed;

    public OpenAICodexSubscriptionWebSocketSession(
        Uri? baseUri,
        OpenAICodexSubscriptionOptions options,
        OpenAICodexSubscriptionAuthManager authManager,
        string sessionId,
        string userAgentApplicationId,
        TimeSpan receiveIdleTimeout,
        string? cacheKey = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authManager);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userAgentApplicationId);

        _baseUri = baseUri ?? CodexSubscriptionHttpRequestFactory.DefaultBaseUri;
        _options = options;
        _authManager = authManager;
        _sessionId = sessionId.Trim();
        _cacheKey = string.IsNullOrWhiteSpace(cacheKey) ? _sessionId : cacheKey.Trim();
        _userAgentApplicationId = userAgentApplicationId.Trim();
        _receiveIdleTimeout = receiveIdleTimeout;
    }

    public bool HasOpenConnection => _webSocket?.State == WebSocketState.Open;

    public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

    public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
        CreateResponseOptions options,
        CreateResponseOptions? reconnectOptions = null,
        CancellationToken cancellationToken = default)
        => new OpenAIResponsesWebSocketUpdateCollection(
            SelectUpdatesAsync(CreateProtocolEventsAsync(options, reconnectOptions, cancellationToken)));

    public IAsyncEnumerable<CodexProtocolEvent> CreateProtocolEventsAsync(
        CreateResponseOptions options,
        CreateResponseOptions? reconnectOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.StreamingEnabled != true)
        {
            throw new InvalidOperationException(
                $"{nameof(CreateResponseOptions.StreamingEnabled)} must be set to true for Codex subscription WebSocket streaming.");
        }

        reconnectOptions ??= options;
        if (reconnectOptions.StreamingEnabled != true)
        {
            throw new InvalidOperationException(
                $"{nameof(CreateResponseOptions.StreamingEnabled)} must be set to true for Codex subscription WebSocket reconnect streaming.");
        }

        var legacyContext = new CodexSubscriptionRequestContext(
            _sessionId,
            new AgentRunId("legacy-websocket-send"),
            "turn",
            DateTimeOffset.UtcNow,
            installationId: null,
            new CodexTurnState());
        return CreateResponseStreamingCoreAsync(options, reconnectOptions, legacyContext, cancellationToken);
    }

    public IAsyncEnumerable<CodexProtocolEvent> CreateProtocolEventsAsync(
        CreateResponseOptions options,
        CreateResponseOptions? reconnectOptions,
        CodexSubscriptionRequestContext requestContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        ArgumentNullException.ThrowIfNull(options);
        if (options.StreamingEnabled != true)
        {
            throw new InvalidOperationException(
                $"{nameof(CreateResponseOptions.StreamingEnabled)} must be set to true for Codex subscription WebSocket streaming.");
        }

        reconnectOptions ??= options;
        return CreateResponseStreamingCoreAsync(options, reconnectOptions, requestContext, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _webSocket?.Dispose();
        _webSocket = null;
        _authenticatedAccessToken = null;
        // Keep the semaphore alive because Dispose can race an active stream whose finally block still releases it.
    }

    internal static Uri ResolveWebSocketUri(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var responsesUri = CodexSubscriptionHttpRequestFactory.ResolveEndpoint(baseUri, "responses");
        var builder = new UriBuilder(responsesUri)
        {
            Scheme = responsesUri.Scheme.ToLowerInvariant() switch
            {
                "http" => "ws",
                "https" => "wss",
                _ => responsesUri.Scheme,
            },
        };
        return builder.Uri;
    }

    private async IAsyncEnumerable<CodexProtocolEvent> CreateResponseStreamingCoreAsync(
        CreateResponseOptions options,
        CreateResponseOptions reconnectOptions,
        CodexSubscriptionRequestContext requestContext,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await _streamSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        var sawTerminalEvent = false;

        try
        {
            var reusedOpenConnection = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            await SendRequestWithStaleReconnectAsync(
                    options,
                    reconnectOptions,
                    requestContext,
                    reusedOpenConnection,
                    cancellationToken)
                .ConfigureAwait(false);

            await foreach (var message in ReceiveMessagesAsync(_webSocket!, cancellationToken).ConfigureAwait(false))
            {
                var handled = TryCreateResponseUpdateMessage(
                    message,
                    out var normalizedMessage,
                    out var eventType,
                    out var messageException,
                    out var sideChannelEvent);
                if (sideChannelEvent is not null)
                {
                    SideChannelReceived?.Invoke(sideChannelEvent);
                }

                if (!handled)
                {
                    if (messageException is not null)
                    {
                        throw messageException;
                    }

                    continue;
                }

                var protocolEvent = CodexProtocolEventParser.Parse(
                    CodexProtocolTransport.WebSocket,
                    normalizedMessage,
                    eventType);
                var update = protocolEvent.Update;

                if (update is null)
                {
                    if (IsTerminalEvent(eventType))
                    {
                        throw new OpenAIResponsesProtocolException(
                            OpenAIResponsesProtocolErrorCode.UnsupportedTerminalResponseUpdate,
                            "Codex subscription WebSocket returned an unsupported terminal response update.");
                    }

                    continue;
                }

                yield return protocolEvent;

                if (IsTerminalEvent(eventType))
                {
                    sawTerminalEvent = true;
                    yield break;
                }
            }

            if (!sawTerminalEvent)
            {
                throw new OpenAIResponsesProtocolException(
                    OpenAIResponsesProtocolErrorCode.StreamClosedBeforeTerminalResponse,
                    "Codex subscription WebSocket stream closed before a terminal response event was received.");
            }
        }
        finally
        {
            if (!sawTerminalEvent)
            {
                await CloseWebSocketSilentlyAsync().ConfigureAwait(false);
            }

            _streamSemaphore.Release();
        }
    }

    private static async IAsyncEnumerable<StreamingResponseUpdate> SelectUpdatesAsync(
        IAsyncEnumerable<CodexProtocolEvent> events)
    {
        await foreach (var protocolEvent in events.ConfigureAwait(false))
        {
            if (protocolEvent.Update is { } update)
            {
                yield return update;
            }
        }
    }

    private async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Reload even on an open socket: sign-out must stop new turns, and renewal
        // must reconnect with the new credential rather than retain the old identity.
        var credential = await _authManager.GetCredentialAsync(cancellationToken).ConfigureAwait(false);
        if (_webSocket?.State == WebSocketState.Open && credential.AccessToken == _authenticatedAccessToken)
        {
            return true;
        }

        _webSocket?.Dispose();
        _webSocket = await CreateAndConnectWebSocketAsync(credential, cancellationToken).ConfigureAwait(false);
        _authenticatedAccessToken = credential.AccessToken;
        return false;
    }

    private async Task<ClientWebSocket> CreateAndConnectWebSocketAsync(OpenAICodexSubscriptionCredential credential, CancellationToken cancellationToken)
    {
        var accountContext = new OpenAICodexSubscriptionAccountContext(
            OpenAICodexSubscriptionAuthManager.ResolveAccountId(_options.AccountId, credential),
            credential.AccountLabel,
            credential.IsFedRamp);
        var webSocket = new ClientWebSocket();
        ApplyHeaders(webSocket.Options, credential.AccessToken, accountContext);

        try
        {
            await ConnectWithTimeoutAsync(
                    webSocket,
                    ResolveWebSocketUri(_baseUri),
                    DefaultConnectTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            CaptureHandshakeSideChannels(webSocket.HttpResponseHeaders);
            return webSocket;
        }
        catch
        {
            webSocket.Dispose();
            throw;
        }
    }

    private void ApplyHeaders(
        ClientWebSocketOptions options,
        string accessToken,
        OpenAICodexSubscriptionAccountContext accountContext)
    {
        options.DangerousDeflateOptions = new WebSocketDeflateOptions
        {
            ClientContextTakeover = false,
            ServerContextTakeover = false,
        };
        options.SetRequestHeader("Authorization", $"Bearer {accessToken}");
        options.SetRequestHeader("OpenAI-Beta", ResponsesWebSocketsBetaHeader);
        options.SetRequestHeader("originator", "codealta");
        // As over HTTP: the affinity of the prompt cache comes from this header, the identity from the others.
        options.SetRequestHeader("session-id", _cacheKey);
        options.SetRequestHeader("thread-id", _sessionId);
        options.SetRequestHeader("x-client-request-id", _sessionId);
        options.SetRequestHeader("User-Agent", _userAgentApplicationId);
        options.CollectHttpResponseDetails = true;
        var accountId = !string.IsNullOrWhiteSpace(_options.AccountId)
            ? _options.AccountId
            : accountContext.AccountId;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            options.SetRequestHeader("ChatGPT-Account-Id", accountId);
        }

        if (accountContext.IsFedRamp)
        {
            options.SetRequestHeader("X-OpenAI-Fedramp", "true");
        }
    }

    private async Task SendRequestWithStaleReconnectAsync(
        CreateResponseOptions options,
        CreateResponseOptions reconnectOptions,
        CodexSubscriptionRequestContext requestContext,
        bool reusedOpenConnection,
        CancellationToken cancellationToken)
    {
        var payload = CreateWebSocketRequest(reusedOpenConnection ? options : reconnectOptions, requestContext);
        try
        {
            await SendRequestAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (reusedOpenConnection && ex is not OperationCanceledException)
        {
            await CloseWebSocketSilentlyAsync().ConfigureAwait(false);
            await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            // Only a continuation needs a different payload. The SDK cannot write Lite's patched input twice.
            if (!ReferenceEquals(options, reconnectOptions))
            {
                payload = CreateWebSocketRequest(reconnectOptions, requestContext);
            }

            await SendRequestAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendRequestAsync(BinaryData request, CancellationToken cancellationToken)
    {
        var bytes = request.ToArray();
        await _webSocket!.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async IAsyncEnumerable<BinaryData> ReceiveMessagesAsync(
        ClientWebSocket webSocket,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferSize);
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                stream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ReceiveFrameWithIdleTimeoutAsync(
                            webSocket,
                            new ArraySegment<byte>(buffer),
                            _receiveIdleTimeout,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        yield break;
                    }

                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        throw new OpenAIResponsesProtocolException(
                            OpenAIResponsesProtocolErrorCode.UnexpectedBinaryFrame,
                            "Codex subscription WebSocket returned a non-text frame.");
                    }

                    stream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                yield return BinaryData.FromBytes(stream.ToArray());
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task ConnectWithTimeoutAsync(
        ClientWebSocket webSocket,
        Uri uri,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webSocket);
        ArgumentNullException.ThrowIfNull(uri);

        if (connectTimeout != Timeout.InfiniteTimeSpan && connectTimeout <= TimeSpan.Zero)
        {
            throw new OpenAIResponsesTransportException(
                OpenAIResponsesTransportErrorCode.WebSocketConnectTimeout,
                "Codex subscription WebSocket did not connect before the configured connect timeout elapsed.");
        }

        using CancellationTokenSource? timeoutSource = connectTimeout == Timeout.InfiniteTimeSpan
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource?.CancelAfter(connectTimeout);
        try
        {
            await webSocket.ConnectAsync(uri, timeoutSource?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (
            timeoutSource is not null &&
            !cancellationToken.IsCancellationRequested &&
            timeoutSource.IsCancellationRequested)
        {
            throw new OpenAIResponsesTransportException(
                OpenAIResponsesTransportErrorCode.WebSocketConnectTimeout,
                $"Codex subscription WebSocket did not connect within {connectTimeout}.",
                ex);
        }
        catch (WebSocketException ex)
        {
            // Preserve the upgrade response status so retry, credential refresh, and HTTP fallback
            // classification can treat handshake failures like the equivalent HTTP responses.
            throw CreateHandshakeFailureException(webSocket, ex);
        }
    }

    internal static Exception CreateHandshakeFailureException(
        ClientWebSocket webSocket,
        WebSocketException exception)
    {
        ArgumentNullException.ThrowIfNull(webSocket);
        ArgumentNullException.ThrowIfNull(exception);

        var statusCode = webSocket.HttpStatusCode;
        var message = statusCode == default
            ? $"Codex subscription WebSocket handshake failed: {exception.Message}"
            : $"Codex subscription WebSocket handshake failed with HTTP {(int)statusCode}: {exception.Message}";
        var failure = statusCode is >= HttpStatusCode.BadRequest and <= (HttpStatusCode)599
            ? new HttpRequestException(message, exception, statusCode)
            : new HttpRequestException(message, exception);
        foreach (var name in new[] { "Retry-After", "x-request-id", "x-oai-request-id", "cf-ray" })
        {
            if (TryGetHeaderValue(webSocket.HttpResponseHeaders, name, out var value))
            {
                failure.Data[name] = value;
                if (name != "Retry-After")
                {
                    AgentErrorData.SetIfMissing(failure, AgentErrorData.RequestId, value);
                }
            }
        }

        AgentErrorData.Set(failure, AgentErrorData.Transport, "websocket");
        return failure;
    }

    internal static async Task<WebSocketReceiveResult> ReceiveFrameWithIdleTimeoutAsync(
        WebSocket webSocket,
        ArraySegment<byte> buffer,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webSocket);

        if (idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return await webSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new OpenAIResponsesTransportException(
                OpenAIResponsesTransportErrorCode.WebSocketReceiveIdleTimeout,
                "Codex subscription WebSocket did not receive a message before the configured idle timeout elapsed.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(idleTimeout);
        try
        {
            return await webSocket.ReceiveAsync(buffer, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
        {
            throw new OpenAIResponsesTransportException(
                OpenAIResponsesTransportErrorCode.WebSocketReceiveIdleTimeout,
                $"Codex subscription WebSocket did not receive a message within {idleTimeout}.",
                ex);
        }
    }

    private void CaptureHandshakeSideChannels(IReadOnlyDictionary<string, IEnumerable<string>>? headers)
    {
        var hasServerModel = TryGetHeaderValue(headers, "OpenAI-Model", out var serverModel);
        var hasModelsEtag = TryGetHeaderValue(headers, "x-models-etag", out var modelsEtag);
        var hasServerReasoning = TryGetHeaderValue(headers, "x-reasoning-included", out var serverReasoning);
        if (!hasServerModel && !hasModelsEtag && !hasServerReasoning)
        {
            return;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "websocket.handshake");
            writer.WritePropertyName("headers"u8);
            writer.WriteStartObject();
            if (hasServerModel)
            {
                writer.WriteString("OpenAI-Model"u8, serverModel);
            }

            if (hasModelsEtag)
            {
                writer.WriteString("x-models-etag"u8, modelsEtag);
            }

            if (hasServerReasoning)
            {
                writer.WriteString("x-reasoning-included"u8, serverReasoning);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        SideChannelReceived?.Invoke(new OpenAIResponsesWebSocketSideChannelEvent(
            "websocket.handshake",
            BinaryData.FromBytes(stream.ToArray())));
    }

    internal static bool TryGetHeaderValue(
        IReadOnlyDictionary<string, IEnumerable<string>>? headers,
        string name,
        out string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (headers is not null)
        {
            foreach (var header in headers)
            {
                if (!string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var candidate in header.Value)
                {
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        value = candidate;
                        return true;
                    }
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private async Task CloseWebSocketSilentlyAsync()
    {
        var webSocket = _webSocket;
        _webSocket = null;
        if (webSocket is null)
        {
            return;
        }

        try
        {
            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await webSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "done",
                        cancellationTokenSource.Token)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort shutdown only.
        }
        finally
        {
            webSocket.Dispose();
        }
    }

    internal static BinaryData CreateWebSocketRequest(
        CreateResponseOptions options,
        CodexSubscriptionRequestContext requestContext)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        requestContext.ApplyClientMetadata(options, includeTurnState: true);
        using var optionsDocument = JsonDocument.Parse(ChatGptPlanRequestNormalizer.Normalize(
            BinaryData.FromString(SerializeModel(options)), isHttp: false).ToMemory());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "response.create");
            foreach (var property in optionsDocument.RootElement.EnumerateObject())
            {
                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return BinaryData.FromBytes(stream.ToArray());
    }

    internal static bool TryCreateResponseUpdateMessage(
        BinaryData message,
        out BinaryData normalizedMessage,
        out string? eventType,
        out Exception? exception,
        out OpenAIResponsesWebSocketSideChannelEvent? sideChannelEvent)
    {
        ArgumentNullException.ThrowIfNull(message);

        normalizedMessage = message;
        eventType = null;
        exception = null;
        sideChannelEvent = null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message);
        }
        catch (JsonException ex)
        {
            exception = new InvalidOperationException("Codex subscription WebSocket returned an invalid JSON text frame.", ex);
            return false;
        }

        using (document)
        {
            eventType = document.RootElement.TryGetProperty("type"u8, out var typeElement)
                ? typeElement.GetString()
                : null;

            if (string.Equals(eventType, "error", StringComparison.Ordinal))
            {
                exception = CreateWrappedWebSocketErrorException(document.RootElement, message.ToString());
                return false;
            }

            sideChannelEvent = TryCreateSideChannelEvent(document.RootElement, eventType, message);

            if (IsIgnorableSideChannelEvent(eventType))
            {
                return false;
            }

            if (!string.Equals(eventType, "response.done", StringComparison.Ordinal))
            {
                return true;
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("type"u8))
                    {
                        writer.WriteString("type"u8, "response.completed");
                    }
                    else
                    {
                        property.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            normalizedMessage = BinaryData.FromBytes(stream.ToArray());
            return true;
        }
    }

    internal static bool IsIgnorableSideChannelEvent(string? eventType)
        => string.IsNullOrWhiteSpace(eventType) ||
           !eventType.StartsWith("response.", StringComparison.Ordinal) ||
           eventType.StartsWith("response.rate_limits", StringComparison.Ordinal) ||
           eventType.StartsWith("response.model_verification", StringComparison.Ordinal) ||
           string.Equals(eventType, "response.metadata", StringComparison.Ordinal) ||
           string.Equals(eventType, "response.server_model", StringComparison.Ordinal) ||
           string.Equals(eventType, "response.models_etag", StringComparison.Ordinal);

    private static OpenAIResponsesWebSocketSideChannelEvent? TryCreateSideChannelEvent(
        JsonElement root,
        string? eventType,
        BinaryData message)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            return null;
        }

        return IsIgnorableSideChannelEvent(eventType) || HasResponseSideChannelMetadata(root)
            ? new OpenAIResponsesWebSocketSideChannelEvent(eventType, message)
            : null;
    }

    private static bool HasResponseSideChannelMetadata(JsonElement root)
        => HasObjectProperty(root, "headers") ||
           HasObjectProperty(root, "metadata") ||
           (root.TryGetProperty("response"u8, out var response) &&
            (HasObjectProperty(response, "headers") || HasObjectProperty(response, "metadata")));

    private static bool HasObjectProperty(JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(propertyName, out var property) &&
           property.ValueKind == JsonValueKind.Object;

    internal static Exception CreateWrappedWebSocketErrorException(JsonElement errorEvent, string payload)
    {
        var code = GetNestedString(errorEvent, "error", "code");
        var errorType = GetNestedString(errorEvent, "error", "type");
        var message = GetNestedString(errorEvent, "error", "message") ??
                      GetString(errorEvent, "message");

        if (TryGetRetryableWrappedErrorMessage(code, message, out var retryableMessage))
        {
            var retryable = new HttpRequestException(retryableMessage);
            PopulateWebSocketErrorData(retryable, errorEvent, payload, code, errorType);
            return retryable;
        }

        if (TryGetStatusCode(errorEvent, out var statusCode) && (int)statusCode >= 400)
        {
            var httpException = new HttpRequestException(
                CreateWrappedWebSocketErrorMessage(statusCode, code, errorType, message),
                inner: null,
                statusCode);
            PopulateWebSocketErrorData(httpException, errorEvent, payload, code, errorType);
            return httpException;
        }

        var protocolException = new InvalidOperationException(
            CreateWrappedWebSocketErrorMessage(null, code, errorType, message));
        PopulateWebSocketErrorData(protocolException, errorEvent, payload, code, errorType);
        return protocolException;
    }

    /// <summary>
    /// Maps wrapped error codes that the service expects the client to recover from by opening a new
    /// connection and resending the full request, instead of failing the turn.
    /// </summary>
    private static bool TryGetRetryableWrappedErrorMessage(string? code, string? message, out string retryableMessage)
    {
        var fallbackMessage = code switch
        {
            WebSocketConnectionLimitReachedCode => WebSocketConnectionLimitReachedMessage,
            PreviousResponseNotFoundCode => PreviousResponseNotFoundMessage,
            _ => null,
        };
        if (fallbackMessage is null)
        {
            retryableMessage = string.Empty;
            return false;
        }

        retryableMessage = string.IsNullOrWhiteSpace(message) ? fallbackMessage : message;
        return true;
    }

    private static string CreateWrappedWebSocketErrorMessage(
        HttpStatusCode? statusCode,
        string? code,
        string? errorType,
        string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? "Codex subscription WebSocket returned an error event."
            : message.Trim();
        var identifier = !string.IsNullOrWhiteSpace(code) ? code : errorType;
        if (!string.IsNullOrWhiteSpace(identifier) &&
            !detail.Contains(identifier, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"{identifier}: {detail}";
        }

        return statusCode is { } status
            ? $"Codex subscription WebSocket failed with HTTP {(int)status}: {detail}"
            : detail;
    }

    private static void PopulateWebSocketErrorData(
        Exception exception,
        JsonElement errorEvent,
        string payload,
        string? code,
        string? errorType)
    {
        exception.Data[WebSocketWrappedErrorDataKey] = true;
        exception.Data[WebSocketErrorPayloadDataKey] = payload;
        if (!string.IsNullOrWhiteSpace(code))
        {
            exception.Data[WebSocketErrorCodeDataKey] = code;
        }

        if (!string.IsNullOrWhiteSpace(errorType))
        {
            exception.Data[WebSocketErrorTypeDataKey] = errorType;
        }

        // The same details under the names every provider uses, for the error card, the log and `alta`.
        AgentErrorData.Set(exception, AgentErrorData.Transport, "websocket");
        AgentErrorData.Set(exception, AgentErrorData.Payload, WithoutHeaders(errorEvent));
        AgentErrorData.Set(exception, AgentErrorData.Code, code);
        AgentErrorData.Set(exception, AgentErrorData.Type, errorType);
        AgentErrorData.Set(exception, AgentErrorData.Param, GetNestedString(errorEvent, "error", "param"));
        if (TryGetStatusCode(errorEvent, out var status))
        {
            AgentErrorData.Set(exception, AgentErrorData.HttpStatus, (int)status);
        }

        if (errorEvent.TryGetProperty("headers"u8, out var requestHeaders) && requestHeaders.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in (ReadOnlySpan<string>)["x-request-id", "x-oai-request-id", "cf-ray"])
            {
                if (requestHeaders.TryGetProperty(name, out var value) && TryGetScalarString(value, out var requestId))
                {
                    AgentErrorData.Set(exception, AgentErrorData.RequestId, requestId);
                    break;
                }
            }
        }

        if (!errorEvent.TryGetProperty("headers"u8, out var headersElement) ||
            headersElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var header in headersElement.EnumerateObject())
        {
            if (TryGetScalarString(header.Value, out var value))
            {
                exception.Data[header.Name] = value;
            }
        }
    }

    // The frame of an error as it is recorded: its raw headers (rate limits, organization, turn state) stay out.
    private static string WithoutHeaders(JsonElement errorEvent)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in errorEvent.EnumerateObject())
            {
                if (!property.NameEquals("headers"u8))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool TryGetStatusCode(JsonElement element, out HttpStatusCode statusCode)
    {
        if ((TryGetInt32(element, "status", out var status) || TryGetInt32(element, "status_code", out status)) &&
            status is >= 100 and <= 599)
        {
            statusCode = (HttpStatusCode)status;
            return true;
        }

        statusCode = default;
        return false;
    }

    private static bool TryGetInt32(JsonElement element, string propertyName, out int value)
    {
        if (element.TryGetProperty(propertyName, out var property))
        {
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value))
            {
                return true;
            }

            if (property.ValueKind == JsonValueKind.String &&
                int.TryParse(property.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetNestedString(JsonElement element, string objectName, string propertyName)
        => element.TryGetProperty(objectName, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, propertyName)
            : null;

    private static string? GetString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) &&
           property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetScalarString(JsonElement element, out string value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = element.GetString() ?? string.Empty;
                return true;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                value = element.GetRawText();
                return true;
            default:
                value = string.Empty;
                return false;
        }
    }

    private static bool IsTerminalEvent(string? eventType)
        => eventType is "response.completed" or "response.incomplete" or "response.failed" or "response.done";

    private static string SerializeModel<T>(T model)
        where T : notnull
        => model is IPersistableModel<T> persistable
            ? persistable.Write(new ModelReaderWriterOptions("J")).ToString()
            : model.ToString() ?? string.Empty;

    private sealed class OpenAIResponsesWebSocketUpdateCollection(
        IAsyncEnumerable<StreamingResponseUpdate> updates) : AsyncCollectionResult<StreamingResponseUpdate>
    {
        public override async IAsyncEnumerable<ClientResult> GetRawPagesAsync()
        {
            yield return ClientResult.FromResponse(new OpenAIResponsesWebSocketPipelineResponse());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        protected override async IAsyncEnumerable<StreamingResponseUpdate> GetValuesFromPageAsync(ClientResult page)
        {
            await foreach (var update in updates.ConfigureAwait(false))
            {
                yield return update;
            }
        }

        public override ContinuationToken GetContinuationToken(ClientResult page) => default!;
    }

    private sealed class OpenAIResponsesWebSocketPipelineResponse : PipelineResponse
    {
        private readonly PipelineResponseHeaders _headers = new EmptyPipelineResponseHeaders();
        private readonly BinaryData _content = BinaryData.FromString("{}");

        public override int Status => 200;

        public override string ReasonPhrase => "OK";

        protected override PipelineResponseHeaders HeadersCore => _headers;

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => _content;

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => _content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_content);

        public override void Dispose()
        {
        }
    }

    private sealed class EmptyPipelineResponseHeaders : PipelineResponseHeaders
    {
        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            yield break;
        }

        public override bool TryGetValue(string name, out string? value)
        {
            value = null;
            return false;
        }

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }
}
