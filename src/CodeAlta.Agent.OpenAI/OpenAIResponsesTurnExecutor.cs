#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.Buffers;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Images;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Agent.OpenAI.Codex;
using OpenAI;
using OpenAI.Responses;
using XenoAtom.Logging;

namespace CodeAlta.Agent.OpenAI;

internal sealed class OpenAIResponsesTurnExecutor(
    OpenAIProviderOptions provider,
    CodexSubscriptionConcurrencyLimiter? codexSubscriptionConcurrencyLimiter = null,
    TimeProvider? timeProvider = null) : IModelProviderTurnExecutor, IModelProviderModelCatalog, IModelProviderToolDeferral, IAgentProviderSessionCleanup, IAsyncDisposable
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.OpenAI");
    private static readonly ResponseReasoningEffortLevel XHighReasoningEffortLevel = new("xhigh");
    private static readonly ResponseReasoningEffortLevel MaxReasoningEffortLevel = new("max");
    private static readonly TimeSpan CodexBaseRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxApiKeyStreamRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WebSocketFallbackCooldown = TimeSpan.FromMinutes(5);
    // How long a Codex stream may send nothing, over either transport: the limit of Codex CLI.
    internal static readonly TimeSpan DefaultStreamIdleTimeout = TimeSpan.FromMinutes(5);
    // A stream cut after this long was most likely ended by the endpoint, which stops a response at 15 minutes
    // (openai/codex#51886), or fell silent. Another request can take as long again, so it is sent fewer times.
    private static readonly TimeSpan LongStreamDuration = TimeSpan.FromMinutes(5);
    private const int MaxLongStreamRetries = 2;
    private const int MaxReasoningOnlyRetries = 2;
    private static readonly Random SharedRandom = Random.Shared;
    private const string WebSocketErrorCodeDataKey = "OpenAI.WebSocketErrorCode";
    private const string WebSocketErrorPayloadDataKey = "OpenAI.WebSocketErrorPayload";
    private const string WebSocketErrorTypeDataKey = "OpenAI.WebSocketErrorType";
    private const string WebSocketWrappedErrorDataKey = "OpenAI.WebSocketWrappedError";
    private const string WebSocketConnectionLimitReachedCode = "websocket_connection_limit_reached";

    private readonly CodexSubscriptionConcurrencyLimiter _codexSubscriptionConcurrencyLimiter = codexSubscriptionConcurrencyLimiter ?? new CodexSubscriptionConcurrencyLimiter();
    private readonly ConcurrentDictionary<string, OpenAIResponsesLiveContinuation> _liveContinuations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OpenAIResponsesWebSocketSessionEntry> _webSocketSessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _webSocketHttpFallbackSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<OpenAIResponsesTurnStateKey, CodexTurnState> _codexTurnStates = new();
    private readonly ConcurrentDictionary<string, CodexPersistentContext> _persistentContexts = new(StringComparer.Ordinal);

    internal int LiveContinuationCount => _liveContinuations.Count;

    public bool DefersTools(AgentTurnRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return provider.CodexSubscription is null && !provider.IsAzureOpenAI &&
            AgentToolDeferral.SupportsOpenAIResponses(request.Provider, request.ModelId, provider.BaseUri, provider.Profile);
    }

    public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
        ModelProviderRuntimeDescriptor providerDescriptor,
        CancellationToken cancellationToken = default)
        => OpenAIProviderSdkFactory.ListModelsAsync(provider, providerDescriptor, cancellationToken);

    public ValueTask DisposeAsync()
    {
        foreach (var session in _webSocketSessions.Values)
        {
            session.Dispose();
        }

        _webSocketSessions.Clear();
        _liveContinuations.Clear();
        _webSocketHttpFallbackSessions.Clear();
        _codexTurnStates.Clear();
        _persistentContexts.Clear();
        return ValueTask.CompletedTask;
    }

    ValueTask IAgentProviderSessionCleanup.DisposeProviderSessionAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ResetWebSocketSession(sessionId);
        ClearLiveContinuation(sessionId);
        _webSocketHttpFallbackSessions.TryRemove(sessionId, out _);
        ClearCodexTurnStates(sessionId);
        _persistentContexts.TryRemove(sessionId, out _);
        return ValueTask.CompletedTask;
    }

    public Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        CancellationToken cancellationToken = default)
        => ExecuteTurnAsync(
            request,
            onUpdate,
            static (_, _) => ValueTask.CompletedTask,
            cancellationToken);

    public async Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ArgumentNullException.ThrowIfNull(onSessionUpdate);

        // What the error of the turn says of its requests: how many were sent, over which transport, and the id the
        // provider gave the last one.
        var attemptsSent = 0;
        OpenAIResponsesTransport? lastTransport = null;
        string? lastRequestId = null;
        var lastStreamDuration = TimeSpan.Zero;
        try
        {
            // Asked without a model, the Codex endpoint answers "The 'None' model is not supported": say what is missing.
            if (provider.CodexSubscription is not null && string.IsNullOrWhiteSpace(request.ModelId))
            {
                throw new AgentTurnExecutionException(new AgentTurnFailure(
                    $"No model is selected for this session, and provider '{provider.ProviderKey}' has no default model. " +
                    "Select a model for the session, or set `model` for the provider.",
                    IsContextOverflow: false));
            }

            var requestContext = await CreateCodexRequestContextAsync(request, cancellationToken).ConfigureAwait(false);
            // The Codex endpoint can drop long-lived response streams, and an API-key provider reports a throttle or an
            // outage in the stream, so retry a small turn-level budget before surfacing the failure.
            const int retryBudget = 6;
            // A connection that cannot be made or breaks is asked again on a budget of its own, long enough to outlast
            // a network outage of a minute (TransportRetryDelaySeconds).
            var transportRetries = 0;
            var longStreamRetries = 0;
            var reasoningOnlyRetries = 0;
            var refreshedCredentialAfterUnauthorized = false;
            var activatedHttpFallbackAfterWebSocketRetries = false;
            var prunedAudio = false;
            for (var attempt = 1; ; attempt++)
            {
                var attemptState = new CodexStreamAttemptState(
                    Attempt: attempt,
                    DraftAttemptId: CreateDraftAttemptId(request, attempt));
                var initialTransport = ResolveInitialTransport(request);
                attemptsSent++;
                lastRequestId = null;
                lastStreamDuration = TimeSpan.Zero;
                try
                {
                    var turnState = requestContext?.TurnState;
                    var modelRequest = OpenAIModelRequestOverrides.Find(provider.ModelRequestOverrides, request.ModelId);
                    using var headerScope = provider.RequestHeaderContext?.Push(
                        OpenAIRequestHeaderPlaceholders.ForTurn(provider.ExtraHeaders, modelRequest, request));
                    await using var concurrencyLease = await CreateCodexConcurrencyLeaseAsync(
                        request,
                        onSessionUpdate,
                        cancellationToken).ConfigureAwait(false);
                    var client = OpenAIProviderSdkFactory.CreateResponsesClient(
                        provider,
                        new OpenAIResponsesClientFactoryContext(
                            request.ModelId,
                            request.SessionId,
                            request.RunId,
                            request.Provider,
                             turnState,
                             requestContext));
                    var fullOptions = await CreateRequestPayloadAsync(request, requestContext, cancellationToken).ConfigureAwait(false);
                    if (prunedAudio)
                    {
                        // A previous response, even one set by request customization, still references the omitted audio.
                        fullOptions.PreviousResponseId = null;
                        fullOptions.Patch.Remove("$.previous_response_id"u8);
                    }

                    // A session that chose its fast mode is not told about the one of the provider.
                    if (attempt == 1 && request.FastMode is null && provider.CodexSubscription?.ServiceTier == "priority" && fullOptions.ServiceTier is null)
                    {
                        var message = $"Codex provider '{provider.ProviderKey}' requested fast routing, but model '{request.ModelId}' does not advertise priority in service_tiers (or discovery metadata is unavailable); using standard routing.";
                        Logger.Warn($"{message}");
                        await onSessionUpdate(new AgentTurnSessionUpdate
                        {
                            Kind = AgentSessionUpdateKind.Warning,
                            Message = message,
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    LogCodexDiagnostic("request", request, attempt);
                    WriteCodexConsoleDiagnostic(
                        provider,
                        $"request attempt={attempt} session={request.SessionId} run={request.RunId.Value} transport={initialTransport}");
                    ResponseResult? completedResponse = null;
                    ResponseResult? latestResponse = null;
                    var streamedOutputItems = new SortedDictionary<int, ResponseItem>();
                    var streamedOutputItemIds = new Dictionary<int, string>();
                    var streamedReasoningSummarySections = new HashSet<(string ItemId, int SummaryIndex)>();
                    var streamedReasoningTextSections = new HashSet<(string ItemId, int ContentIndex)>();
                    int? activeReasoningOutputIndex = null;
                    var sideChannelEvents = new List<OpenAIResponsesWebSocketSideChannelEvent>();
                    var codexMetadata = new CodexMetadataAccumulator();
                    var requiresProviderFollowUp = false;

                    async Task ProcessStreamAsync(OpenAIResponsesTransport transport)
                    {
                        lastTransport = transport;
                        attemptState.Transport = transport;
                        var started = _clock.GetTimestamp();
                        try
                        {
                            await ReadStreamAsync(transport).ConfigureAwait(false);
                        }
                        finally
                        {
                            attemptState.StreamDuration = lastStreamDuration = _clock.GetElapsedTime(started);
                        }
                    }

                    async Task ReadStreamAsync(OpenAIResponsesTransport transport)
                    {
                        await foreach (var protocolEvent in CreateResponseStreamingEventsAsync(
                                client,
                                request,
                                fullOptions,
                                requestContext,
                                transport,
                                sideChannelEvents,
                                attemptState,
                                cancellationToken).ConfigureAwait(false))
                        {
                            if (provider.CodexSubscription is not null)
                            {
                                foreach (var sessionUpdate in codexMetadata.Apply(request.ModelId, protocolEvent.Metadata))
                                {
                                    await onSessionUpdate(sessionUpdate, cancellationToken).ConfigureAwait(false);
                                }

                                lastRequestId = codexMetadata.RequestId ?? lastRequestId;

                                if (protocolEvent.Terminal?.EndTurn is false)
                                {
                                    requiresProviderFollowUp = true;
                                }
                            }

                            if (requestContext is not null && !string.IsNullOrWhiteSpace(protocolEvent.Metadata.TurnState))
                            {
                                requestContext.TurnState.Capture(protocolEvent.Metadata.TurnState);
                            }

                            var update = protocolEvent.Update;
                            if (update is null)
                            {
                                continue;
                            }

                            // The dump serializes the update again, which fails for some compatible providers (#103): only when it is printed.
                            if (IsCodexConsoleDiagnosticEnabled(provider))
                            {
                                WriteCodexConsoleDiagnostic(
                                    provider,
                                    $"stream transport={transport} update={update.GetType().Name} payload={FormatStreamUpdatePayload(update)}");
                            }
                            switch (update)
                            {
                                case StreamingResponseCreatedUpdate created:
                                    latestResponse = created.Response;
                                    break;
                                case StreamingResponseInProgressUpdate inProgress:
                                    latestResponse = inProgress.Response;
                                    break;
                                case StreamingResponseOutputItemAddedUpdate outputItemAdded when outputItemAdded.Item is not null:
                                    if (IsToolCallResponseItem(outputItemAdded.Item))
                                    {
                                        attemptState.ObservedToolCallItem = true;
                                    }

                                    TrackStreamingOutputItem(
                                        outputItemAdded.OutputIndex,
                                        outputItemAdded.Item,
                                        streamedOutputItemIds,
                                        ref activeReasoningOutputIndex);
                                    break;
                                case StreamingResponseOutputTextDeltaUpdate outputTextDelta when !string.IsNullOrEmpty(outputTextDelta.Delta):
                                    attemptState.EmittedAssistantDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Assistant,
                                            ContentId = ResolveStreamingContentId(
                                                AgentContentKind.Assistant,
                                                outputTextDelta.ItemId,
                                                outputTextDelta.OutputIndex,
                                                outputTextDelta.ContentIndex,
                                                streamedOutputItemIds),
                                            Text = outputTextDelta.Delta,
                                            AttemptId = attemptState.DraftAttemptId,
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseRefusalDeltaUpdate refusalDelta when !string.IsNullOrEmpty(refusalDelta.Delta):
                                    attemptState.EmittedAssistantDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Assistant,
                                            ContentId = ResolveStreamingContentId(
                                                AgentContentKind.Assistant,
                                                refusalDelta.ItemId,
                                                refusalDelta.OutputIndex,
                                                refusalDelta.ContentIndex,
                                                streamedOutputItemIds),
                                            Text = refusalDelta.Delta,
                                            AttemptId = attemptState.DraftAttemptId,
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseReasoningSummaryTextDeltaUpdate reasoningSummaryDelta when !string.IsNullOrEmpty(reasoningSummaryDelta.Delta):
                                    streamedReasoningSummarySections.Add((reasoningSummaryDelta.ItemId, reasoningSummaryDelta.SummaryIndex));
                                    attemptState.EmittedReasoningDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Reasoning,
                                            ContentId = ResolveStreamingReasoningContentId(
                                                reasoningSummaryDelta.ItemId,
                                                reasoningSummaryDelta.OutputIndex,
                                                streamedOutputItemIds,
                                                activeReasoningOutputIndex),
                                            Text = reasoningSummaryDelta.Delta,
                                            AttemptId = attemptState.DraftAttemptId,
                                             Details = CreateReasoningSummaryDeltaDetails(reasoningSummaryDelta.SummaryIndex),
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseReasoningSummaryTextDoneUpdate reasoningSummaryDone
                                    when !string.IsNullOrEmpty(reasoningSummaryDone.Text) &&
                                         IsActiveReasoningItem(reasoningSummaryDone.ItemId, reasoningSummaryDone.OutputIndex, streamedOutputItemIds, activeReasoningOutputIndex) &&
                                         streamedReasoningSummarySections.Add((reasoningSummaryDone.ItemId, reasoningSummaryDone.SummaryIndex)):
                                    attemptState.EmittedReasoningDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Reasoning,
                                            ContentId = reasoningSummaryDone.ItemId,
                                            Text = reasoningSummaryDone.Text,
                                            AttemptId = attemptState.DraftAttemptId,
                                            Details = CreateReasoningSummaryDeltaDetails(reasoningSummaryDone.SummaryIndex),
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseReasoningSummaryPartAddedUpdate:
                                case StreamingResponseReasoningSummaryPartDoneUpdate:
                                    // Section boundaries carry no visible text. Text delta/done events own rendering.
                                    break;
                                case StreamingResponseReasoningTextDeltaUpdate reasoningTextDelta when !string.IsNullOrEmpty(reasoningTextDelta.Delta):
                                    streamedReasoningTextSections.Add((reasoningTextDelta.ItemId, reasoningTextDelta.ContentIndex));
                                    attemptState.EmittedReasoningDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Reasoning,
                                            ContentId = ResolveStreamingContentId(
                                                AgentContentKind.Reasoning,
                                                reasoningTextDelta.ItemId,
                                                reasoningTextDelta.OutputIndex,
                                                reasoningTextDelta.ContentIndex,
                                                streamedOutputItemIds),
                                            Text = reasoningTextDelta.Delta,
                                            AttemptId = attemptState.DraftAttemptId,
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseReasoningTextDoneUpdate reasoningTextDone
                                    when !string.IsNullOrEmpty(reasoningTextDone.Text) &&
                                         IsActiveReasoningItem(reasoningTextDone.ItemId, reasoningTextDone.OutputIndex, streamedOutputItemIds, activeReasoningOutputIndex) &&
                                         streamedReasoningTextSections.Add((reasoningTextDone.ItemId, reasoningTextDone.ContentIndex)):
                                    attemptState.EmittedReasoningDelta = true;
                                    await onUpdate(
                                        new AgentTurnDelta
                                        {
                                            Kind = AgentContentKind.Reasoning,
                                            ContentId = reasoningTextDone.ItemId,
                                            Text = reasoningTextDone.Text,
                                            AttemptId = attemptState.DraftAttemptId,
                                        },
                                        cancellationToken).ConfigureAwait(false);
                                    break;
                                case StreamingResponseOutputItemDoneUpdate outputItemDone when outputItemDone.Item is not null:
                                    attemptState.ObservedOutputItemDone = true;
                                    if (IsToolCallResponseItem(outputItemDone.Item))
                                    {
                                        attemptState.ObservedToolCallItem = true;
                                    }

                                    streamedOutputItems[outputItemDone.OutputIndex] = outputItemDone.Item;
                                    TrackStreamingOutputItem(
                                        outputItemDone.OutputIndex,
                                        outputItemDone.Item,
                                        streamedOutputItemIds,
                                        ref activeReasoningOutputIndex);
                                    if (outputItemDone.Item is ReasoningResponseItem &&
                                        activeReasoningOutputIndex == outputItemDone.OutputIndex)
                                    {
                                        activeReasoningOutputIndex = null;
                                    }

                                    break;
                                case StreamingResponseIncompleteUpdate incomplete:
                                    latestResponse = incomplete.Response;
                                    completedResponse = incomplete.Response;
                                    if (provider.CodexSubscription is not null)
                                    {
                                        throw CreateResponseFailureException(incomplete.Response, "incomplete");
                                    }

                                    break;
                                case StreamingResponseFailedUpdate failed:
                                    throw CreateResponseFailureException(failed.Response, "failed");
                                case StreamingResponseErrorUpdate error:
                                    throw CreateStreamErrorException(error);
                                case StreamingResponseCompletedUpdate completed:
                                    latestResponse = completed.Response;
                                    completedResponse = completed.Response;
                                    if (provider.CodexSubscription is not null)
                                    {
                                        return;
                                    }

                                    break;
                            }
                        }
                    }

                    try
                    {
                        await ProcessStreamAsync(initialTransport).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ShouldFallbackFromWebSocket(provider, initialTransport, attemptState, ex))
                    {
                        MarkWebSocketHttpFallback(request.SessionId, ex);
                        ResetWebSocketSession(request.SessionId);
                        WriteCodexConsoleDiagnostic(
                            provider,
                            $"websocket fallback session={request.SessionId} run={request.RunId.Value} error={ex.GetType().Name}");
                        completedResponse = null;
                        latestResponse = null;
                        streamedOutputItems.Clear();
                        streamedOutputItemIds.Clear();
                        streamedReasoningSummarySections.Clear();
                        streamedReasoningTextSections.Clear();
                        activeReasoningOutputIndex = null;
                        sideChannelEvents.Clear();
                        attemptState.ResetAfterTransportFallback();
                        if (fullOptions.Patch.Contains("$.input"u8))
                        {
                            // The SDK marks patched arrays as model-owned during serialization.
                            // Rebuild the Lite payload so the WebSocket attempt cannot corrupt the HTTP fallback.
                            fullOptions = await CreateRequestPayloadAsync(request, requestContext, cancellationToken).ConfigureAwait(false);
                        }

                        await ProcessStreamAsync(OpenAIResponsesTransport.Http).ConfigureAwait(false);
                    }

                    WriteCodexConsoleDiagnostic(
                        provider,
                        $"stream end latestOutputItems={latestResponse?.OutputItems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"} streamedOutputItems={streamedOutputItems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} terminal={(completedResponse is null ? "(none)" : completedResponse.Status.ToString())}");
                    var receivedTerminalResponse = completedResponse is not null;
                    if (provider.CodexSubscription is not null && !receivedTerminalResponse)
                    {
                        throw new OpenAIResponsesProtocolException(
                            OpenAIResponsesProtocolErrorCode.StreamClosedBeforeTerminalResponse,
                            "ChatGPT/Codex response stream closed before response.completed.");
                    }

                    if (!receivedTerminalResponse && attemptState.ObservedToolCallItem)
                    {
                        throw new OpenAIResponsesProtocolException(
                            OpenAIResponsesProtocolErrorCode.StreamClosedAfterToolCall,
                            "The OpenAI Responses stream closed after a tool call but before a terminal response; the unterminated tool call was discarded.");
                    }

                    completedResponse = CreateResponseFromTerminalOrStreamedItems(
                        request,
                        completedResponse,
                        latestResponse,
                        streamedOutputItems,
                        provider.CodexSubscription is not null);

                    if (completedResponse is null)
                    {
                        throw new OpenAIResponsesProtocolException(
                            OpenAIResponsesProtocolErrorCode.StreamCompletedWithoutTerminalPayload,
                            "The OpenAI Responses stream completed without a terminal response payload or reconstructable output.");
                    }

                    if (completedResponse.Status is ResponseStatus.Failed)
                    {
                        throw CreateResponseFailureException(completedResponse, "failed");
                    }

                    if (completedResponse.Status is ResponseStatus.Incomplete)
                    {
                        throw CreateResponseFailureException(completedResponse, "incomplete");
                    }

                    var (assistantMessage, assistantPartContentIds, providerActivities) = MapAssistantMessage(request, completedResponse, streamedOutputItemIds);
                    if (provider.CodexSubscription is not null && !requiresProviderFollowUp && !HasAnswer(assistantMessage))
                    {
                        // Reasoning alone is how a model ends a turn it has nothing to add to, and sometimes a slip:
                        // after its retries the turn ends as the model ended it. A standalone request needs its text.
                        if (request.IsStandalone || assistantMessage.Parts.Count == 0 || reasoningOnlyRetries++ < MaxReasoningOnlyRetries)
                        {
                            throw new OpenAIResponsesProtocolException(
                                OpenAIResponsesProtocolErrorCode.TerminalResponseWithoutAssistantOutput,
                                "ChatGPT/Codex terminal response completed without assistant output or a tool call.");
                        }

                        await onSessionUpdate(new AgentTurnSessionUpdate
                        {
                            Kind = AgentSessionUpdateKind.Warning,
                            Message = "The model ended its turn without an answer.",
                        }, cancellationToken).ConfigureAwait(false);
                    }

                    attemptState.CommittedFinalContent = true;
                    UpdateLiveContinuation(request, fullOptions, completedResponse, assistantMessage);
                    WriteCodexConsoleDiagnostic(
                        provider,
                        $"mapped assistantParts={assistantMessage.Parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} textParts={assistantMessage.Parts.OfType<AgentMessagePart.Text>().Count().ToString(System.Globalization.CultureInfo.InvariantCulture)} reasoningParts={assistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Count().ToString(System.Globalization.CultureInfo.InvariantCulture)} toolCalls={assistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Count().ToString(System.Globalization.CultureInfo.InvariantCulture)} response={completedResponse.Id ?? "(none)"}");
                    LogCodexDiagnostic("response", request, attempt, completedResponse.Id);
                    return new AgentTurnResponse
                    {
                        AssistantMessage = assistantMessage,
                        AssistantPartContentIds = assistantPartContentIds,
                        Usage = CreateUsage(request, completedResponse, codexMetadata, provider.PromptCacheLifetime, readsServiceTier: IsOfficialOpenAIResponsesEndpoint(provider)),
                        UsageIsIncremental = attemptState.SentContinuation,
                        ProviderSessionId = string.IsNullOrWhiteSpace(completedResponse.Id) ? null : completedResponse.Id,
                        ProviderState = CreateProviderState(completedResponse, codexMetadata),
                        Summary = ExtractSummary(assistantMessage),
                        RequiresProviderFollowUp = requiresProviderFollowUp,
                        ProviderActivities = providerActivities,
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The run was stopped: .NET reports the read it ends as an aborted transport, which is not an outage.
                    throw;
                }
                catch (Exception ex) when (!prunedAudio && provider.CodexSubscription is null &&
                    !attemptState.HasObservedDraftOrOutput && !cancellationToken.IsCancellationRequested &&
                    IsCombinedAudioLimit(ex) && TryPruneEarlierAudio(request, out var smallerRequest))
                {
                    ClearLiveContinuation(request.SessionId);
                    request = smallerRequest;
                    prunedAudio = true;
                }
                catch (Exception ex) when (ShouldRefreshCodexSubscriptionCredential(
                    provider,
                    ex,
                    attemptState.HasEmittedVisibleDelta,
                    refreshedCredentialAfterUnauthorized))
                {
                    ClearLiveContinuation(request.SessionId);
                    refreshedCredentialAfterUnauthorized = true;
                    LogCodexDiagnostic(
                        "credential-refresh",
                        request,
                        attempt,
                        httpStatus: System.Net.HttpStatusCode.Unauthorized,
                        errorType: ex.GetType().Name);
                    try
                    {
                        await OpenAIProviderSdkFactory.ForceRefreshCodexSubscriptionCredentialAsync(
                                provider,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception refreshException) when (refreshException is not OperationCanceledException)
                    {
                        throw new InvalidOperationException(
                            "ChatGPT/Codex authentication failed; re-authentication is required.",
                            refreshException);
                    }
                }
                catch (Exception ex) when (ShouldSwitchToHttpFallbackAfterWebSocketRetryExhaustion(
                    provider,
                    initialTransport,
                    attemptState,
                    ex,
                    attempt,
                    retryBudget,
                    activatedHttpFallbackAfterWebSocketRetries))
                {
                    ClearLiveContinuation(request.SessionId);
                    MarkWebSocketHttpFallback(request.SessionId, ex);
                    ResetWebSocketSession(request.SessionId);
                    activatedHttpFallbackAfterWebSocketRetries = true;
                    LogCodexDiagnostic(
                        "websocket-http-fallback",
                        request,
                        attempt,
                        httpStatus: GetHttpStatusCode(ex),
                        errorType: ex.GetType().Name);
                    await onSessionUpdate(
                            CreateCodexTransportFallbackSessionUpdate(request, attemptState, retryBudget, ex),
                            cancellationToken)
                        .ConfigureAwait(false);
                    attempt = 0;
                }
                catch (Exception ex) when (ShouldRetryTransportFailure(
                    ex,
                    attemptState,
                    attemptState.Transport ?? initialTransport,
                    transportRetries,
                    longStreamRetries,
                    cancellationToken,
                    out var delay))
                {
                    transportRetries++;
                    var (retry, maxRetries) = IsLongHttpStream(attemptState)
                        ? (++longStreamRetries, MaxLongStreamRetries)
                        : (transportRetries, TransportRetryDelaySeconds.Length);
                    ClearLiveContinuation(request.SessionId);
                    if (LogManager.IsInitialized)
                    {
                        Logger.Warn($"Responses transport retry provider={provider.ProviderKey} session={request.SessionId} run={request.RunId.Value} retry={retry}/{maxRetries} reason={GetRetryReason(ex)} streamed={(long)attemptState.StreamDuration.TotalMilliseconds}ms delay={(long)delay.TotalMilliseconds}ms: {AgentErrorData.RedactText(ex.Message)}");
                    }

                    await onSessionUpdate(
                            CreateTransportRetrySessionUpdate(provider, request, attemptState, retry, maxRetries, ex, delay),
                            cancellationToken)
                        .ConfigureAwait(false);
                    await DelayRetryAsync(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ShouldRetryCodexSubscriptionRequest(
                    provider,
                    ex,
                    attemptState,
                    attempt,
                    retryBudget,
                    longStreamRetries,
                    out var delay))
                {
                    if (IsLongHttpStream(attemptState))
                    {
                        longStreamRetries++;
                    }

                    ClearLiveContinuation(request.SessionId);
                    if (initialTransport == OpenAIResponsesTransport.WebSocket)
                    {
                        ResetWebSocketSession(request.SessionId);
                    }

                    LogCodexDiagnostic(
                        "retry",
                        request,
                        attempt,
                        httpStatus: GetHttpStatusCode(ex),
                        errorType: ex.GetType().Name);
                    if (ShouldReportCodexRetry(attempt, initialTransport))
                    {
                        await onSessionUpdate(
                                CreateCodexReconnectSessionUpdate(request, attemptState, attempt, retryBudget, ex, initialTransport),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (LogManager.IsInitialized)
                    {
                        // The first drop of a WebSocket is not shown: the log still has it.
                        Logger.Info($"ChatGPT/Codex retry session={request.SessionId} run={request.RunId.Value} attempt={attempt} transport={initialTransport}: {AgentErrorData.RedactText(ex.Message)}");
                    }

                    await DelayRetryAsync(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ShouldRetryApiKeyStreamError(
                    provider,
                    ex,
                    attemptState,
                    attempt,
                    retryBudget,
                    out var delay,
                    out var failureKind))
                {
                    ClearLiveContinuation(request.SessionId);
                    if (LogManager.IsInitialized)
                    {
                        Logger.Info($"Responses stream retry provider={provider.ProviderKey} session={request.SessionId} run={request.RunId.Value} attempt={attempt} kind={failureKind} delay={(long)delay.TotalMilliseconds}ms: {AgentErrorData.RedactText(ex.Message)}");
                    }

                    await onSessionUpdate(
                            CreateStreamErrorRetrySessionUpdate(provider.ProviderKey, request, attemptState, attempt, retryBudget, ex, initialTransport, failureKind, delay),
                            cancellationToken)
                        .ConfigureAwait(false);
                    await DelayRetryAsync(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && IsTransportAbortedOperationCanceled(ex))
        {
            ClearLiveContinuation(request.SessionId);
            LogCodexDiagnostic(
                "error",
                request,
                attempt: 1,
                httpStatus: GetHttpStatusCode(ex),
                errorType: ex.GetType().Name);
            throw CreateTurnExecutionException(AttachRequestDiagnostics(TranslateCodexSubscriptionException(provider, ex, lastStreamDuration), attemptsSent, lastTransport, lastRequestId));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AgentTurnExecutionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ClearLiveContinuation(request.SessionId);
            LogCodexDiagnostic(
                "error",
                request,
                attempt: 1,
                httpStatus: GetHttpStatusCode(ex),
                errorType: ex.GetType().Name);
            throw CreateTurnExecutionException(AttachRequestDiagnostics(TranslateCodexSubscriptionException(provider, ex, lastStreamDuration), attemptsSent, lastTransport, lastRequestId));
        }
    }

    private static bool IsCombinedAudioLimit(Exception exception)
    {
        const string message = "The combined audio input is too large.";
        return exception switch
        {
            OpenAIResponsesStreamErrorException { Code: "audio_too_large", ProviderMessage: message } => true,
            ClientResultException http => ReadHttpError(http) is { Code: "audio_too_large", Message: message },
            _ => false,
        };
    }

    // Work on this request only. Keep the latest recording turn intact and never discard a lone recording.
    private static bool TryPruneEarlierAudio(AgentTurnRequest request, out AgentTurnRequest smaller)
    {
        smaller = request;
        var messages = request.Conversation;
        var latest = messages.Count - 1;
        while (latest >= 0 && (messages[latest].Role != AgentConversationRole.User || !messages[latest].Parts.Any(IsInlineAudio)))
        {
            latest--;
        }

        AgentConversationMessage[]? pruned = null;
        for (var i = 0; i < latest; i++)
        {
            var message = messages[i];
            if (message.Role != AgentConversationRole.User || !message.Parts.Any(IsInlineAudio)) continue;

            pruned ??= messages.ToArray();
            pruned[i] = message with
            {
                Parts = [.. message.Parts.Select(static part => IsInlineAudio(part)
                    ? new AgentMessagePart.Text("[Earlier recording omitted to fit the combined audio limit.]")
                    : part)],
            };
        }

        if (pruned is null) return false;
        smaller = request with { Conversation = pruned, CanUseProviderContinuation = false };
        return true;

        static bool IsInlineAudio(AgentMessagePart part)
            => part is AgentMessagePart.Data data && AgentAudioMediaTypes.IsAudio(data.MediaType);
    }

    // Adds to the failure of a turn how many requests were sent, the transport and the request id, and what an SDK
    // HTTP error carries (its status, the id of the request, its body), for the error card, the log and `alta`.
    private static Exception AttachRequestDiagnostics(
        Exception exception,
        int attempts,
        OpenAIResponsesTransport? transport,
        string? requestId)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ClientResultException clientResult)
            {
                AttachClientResultDiagnostics(clientResult);
            }
        }

        if (attempts > 0)
        {
            AgentErrorData.SetIfMissing(exception, AgentErrorData.Attempts, attempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        AgentErrorData.SetIfMissing(exception, AgentErrorData.Transport, transport switch
        {
            OpenAIResponsesTransport.WebSocket => "websocket",
            OpenAIResponsesTransport.Http => "http",
            _ => null,
        });
        AgentErrorData.SetIfMissing(exception, AgentErrorData.RequestId, requestId);
        return exception;
    }

    internal static void AttachClientResultDiagnostics(ClientResultException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception.Status is >= 100 and <= 599)
        {
            AgentErrorData.Set(exception, AgentErrorData.HttpStatus, exception.Status);
        }

        if (exception.GetRawResponse() is not { } response)
        {
            return;
        }

        foreach (var name in (ReadOnlySpan<string>)["x-request-id", "x-oai-request-id", "cf-ray"])
        {
            if (response.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                AgentErrorData.Set(exception, AgentErrorData.RequestId, value);
                break;
            }
        }

        try
        {
            AgentErrorData.Set(exception, AgentErrorData.Payload, response.Content?.ToString());
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // A streamed body that was not buffered cannot be read again.
        }
    }

    private OpenAIResponsesTransport ResolveInitialTransport(AgentTurnRequest request)
    {
        var transport = ResolveConfiguredInitialTransport(provider);
        if (transport == OpenAIResponsesTransport.WebSocket &&
            _webSocketHttpFallbackSessions.TryGetValue(request.SessionId, out var until))
        {
            if (_clock.GetUtcNow() < until)
            {
                return OpenAIResponsesTransport.Http;
            }

            _webSocketHttpFallbackSessions.TryRemove(new(request.SessionId, until));
        }

        return transport;
    }

    private static OpenAIResponsesTransport ResolveConfiguredInitialTransport(OpenAIProviderOptions provider)
    {
        if (provider.CodexSubscription is not { } codexOptions)
        {
            return OpenAIResponsesTransport.Http;
        }

        return string.Equals(codexOptions.ResponseTransport, "http", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(codexOptions.ResponseTransport, "sse", StringComparison.OrdinalIgnoreCase)
            ? OpenAIResponsesTransport.Http
            : OpenAIResponsesTransport.WebSocket;
    }

    private static bool ShouldFallbackFromWebSocket(
        OpenAIProviderOptions provider,
        OpenAIResponsesTransport transport,
        CodexStreamAttemptState attemptState,
        Exception exception)
    {
        if (provider.CodexSubscription is null ||
            transport != OpenAIResponsesTransport.WebSocket ||
            attemptState.HasObservedDraftOrOutput ||
            exception is OperationCanceledException && !IsTransportAbortedOperationCanceled(exception))
        {
            return false;
        }

        if (IsWebSocketConnectionLimitReached(exception) || HasNonRetryableResponseError(exception))
        {
            return false;
        }

        if (IsWrappedWebSocketError(exception))
        {
            return GetHttpStatusCode(exception) == HttpStatusCode.UpgradeRequired;
        }

        if (GetHttpStatusCode(exception) is { } statusCode)
        {
            return statusCode == HttpStatusCode.UpgradeRequired;
        }

        return false;
    }

    private async IAsyncEnumerable<CodexProtocolEvent> CreateResponseStreamingEventsAsync(
        ResponsesClient client,
        AgentTurnRequest request,
        CreateResponseOptions fullOptions,
        CodexSubscriptionRequestContext? requestContext,
        OpenAIResponsesTransport transport,
        List<OpenAIResponsesWebSocketSideChannelEvent> sideChannelEvents,
        CodexStreamAttemptState attemptState,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (transport == OpenAIResponsesTransport.WebSocket)
        {
            if (requestContext is null)
            {
                throw new InvalidOperationException("Codex WebSocket requests require an immutable request context.");
            }

            var entry = await GetOrCreateWebSocketSessionAsync(request, cancellationToken).ConfigureAwait(false);
            var options = entry.Session.HasOpenConnection
                ? CreateWebSocketContinuationRequestOptions(request, fullOptions)
                : fullOptions;
            attemptState.SentContinuation = !string.IsNullOrWhiteSpace(options.PreviousResponseId);
            var previousSideChannelReceived = entry.Session.SideChannelReceived;
            try
            {
                entry.Session.SideChannelReceived = sideChannelEvent =>
                {
                    sideChannelEvents.Add(sideChannelEvent);
                    previousSideChannelReceived?.Invoke(sideChannelEvent);
                };
                await foreach (var protocolEvent in entry.Session
                    .CreateProtocolEventsAsync(options, fullOptions, requestContext, cancellationToken)
                    .ConfigureAwait(false))
                {
                    yield return protocolEvent;
                }
            }
            finally
            {
                entry.Session.SideChannelReceived = previousSideChannelReceived;
                ArmWebSocketSessionIdle(request.SessionId, entry);
            }

            yield break;
        }

        if (provider.CodexSubscription is not null &&
            provider.ResponsesClientFactory is null &&
            provider.ResponsesClientContextFactory is null)
        {
            var authManager = OpenAIProviderSdkFactory.CreateCodexSubscriptionAuthManager(
                provider,
                provider.CodexSubscription,
                OpenAIProviderSdkFactory.ResolveStateRootPath(provider));
            var trace = OpenAIProtocolTraceLogger.Create(provider.ProtocolTracing, request);
            var session = new CodexSubscriptionHttpStreamSession(
                provider,
                authManager,
                requestContext ?? throw new InvalidOperationException("Codex HTTP requests require an immutable request context."),
                trace);
            await foreach (var protocolEvent in session.CreateResponseStreamingAsync(fullOptions, cancellationToken).ConfigureAwait(false))
            {
                yield return protocolEvent;
            }

            yield break;
        }

        // The stream is the response itself: disposing it ends the request, also when the turn stops reading.
        await using var updates = await client.CreateResponseStreamingAsync(fullOptions, cancellationToken).ConfigureAwait(false);
        await foreach (var update in ((IAsyncEnumerable<StreamingResponseUpdate>)updates).ConfigureAwait(false))
        {
            yield return new CodexProtocolEvent(
                CodexProtocolTransport.Http,
                update.GetType().Name,
                update,
                new CodexResponseMetadata());
        }
    }

    private async ValueTask<OpenAIResponsesWebSocketSessionEntry> GetOrCreateWebSocketSessionAsync(
        AgentTurnRequest request,
        CancellationToken cancellationToken)
    {
        while (_webSocketSessions.TryGetValue(request.SessionId, out var existing))
        {
            if (existing.TryBeginUse())
            {
                return existing;
            }

            _webSocketSessions.TryRemove(new KeyValuePair<string, OpenAIResponsesWebSocketSessionEntry>(request.SessionId, existing));
        }

        var created = provider.ResponsesWebSocketSessionFactory is not null
            ? await provider.ResponsesWebSocketSessionFactory(
                    new OpenAIResponsesWebSocketSessionFactoryContext(
                        request.ModelId,
                        request.SessionId,
                        request.Provider))
                .ConfigureAwait(false)
            : await CreateDefaultWebSocketSessionAsync(request, cancellationToken).ConfigureAwait(false);
        var createdEntry = new OpenAIResponsesWebSocketSessionEntry(created);

        if (_webSocketSessions.TryAdd(request.SessionId, createdEntry))
        {
            if (createdEntry.TryBeginUse())
            {
                return createdEntry;
            }

            ResetWebSocketSession(request.SessionId, createdEntry);
        }

        createdEntry.Dispose();
        return await GetOrCreateWebSocketSessionAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IOpenAIResponsesWebSocketSession> CreateDefaultWebSocketSessionAsync(
        AgentTurnRequest request,
        CancellationToken cancellationToken)
    {
        if (provider.CodexSubscription is not { } codexOptions)
        {
            throw new InvalidOperationException("OpenAI Responses WebSocket transport is only configured for Codex subscription providers.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var authManager = OpenAIProviderSdkFactory.CreateCodexSubscriptionAuthManager(
            provider,
            codexOptions,
            OpenAIProviderSdkFactory.ResolveStateRootPath(provider));
        IOpenAIResponsesWebSocketSession session = new OpenAICodexSubscriptionWebSocketSession(
            provider.BaseUri,
            codexOptions,
            authManager,
            request.SessionId,
            OpenAIProviderSdkFactory.CreateCodeAltaUserAgentApplicationId(),
            provider.ResponsesStreamIdleTimeout ?? DefaultStreamIdleTimeout,
            request.PromptCacheKey);
        return ValueTask.FromResult(session);
    }

    private void ResetWebSocketSession(string sessionId)
        => ResetWebSocketSession(sessionId, expectedEntry: null);

    private void ResetWebSocketSession(string sessionId, OpenAIResponsesWebSocketSessionEntry? expectedEntry)
    {
        OpenAIResponsesWebSocketSessionEntry? removed = null;
        if (expectedEntry is null)
        {
            _webSocketSessions.TryRemove(sessionId, out removed);
        }
        else if (_webSocketSessions.TryRemove(new KeyValuePair<string, OpenAIResponsesWebSocketSessionEntry>(sessionId, expectedEntry)))
        {
            removed = expectedEntry;
        }

        removed?.Dispose();
    }

    private void MarkWebSocketHttpFallback(string sessionId, Exception exception)
    {
        var delay = GetRetryAfterDelay(exception) is { } retryAfter && retryAfter > WebSocketFallbackCooldown
            ? retryAfter
            : WebSocketFallbackCooldown;
        _webSocketHttpFallbackSessions[sessionId] = _clock.GetUtcNow() + delay;
    }

    private void ArmWebSocketSessionIdle(string sessionId, OpenAIResponsesWebSocketSessionEntry entry)
    {
        if (!_webSocketSessions.TryGetValue(sessionId, out var current) ||
            !ReferenceEquals(current, entry))
        {
            entry.EndUse();
            return;
        }

        var timeout = provider.ResponsesStreamIdleTimeout ?? DefaultStreamIdleTimeout;
        entry.EndUseAndArmIdle(timeout, generation => ExpireIdleWebSocketSession(sessionId, entry, generation));
    }

    private void ExpireIdleWebSocketSession(
        string sessionId,
        OpenAIResponsesWebSocketSessionEntry entry,
        long generation)
    {
        if (!entry.TryExpireIdle(generation))
        {
            return;
        }

        _webSocketSessions.TryRemove(new KeyValuePair<string, OpenAIResponsesWebSocketSessionEntry>(sessionId, entry));
    }

    private void ClearLiveContinuation(string sessionId)
        => _liveContinuations.TryRemove(sessionId, out _);

    private CodexTurnState? GetCodexTurnState(AgentTurnRequest request)
    {
        if (provider.CodexSubscription is null)
        {
            return null;
        }

        var currentKey = new OpenAIResponsesTurnStateKey(request.SessionId, request.RunId.Value);
        foreach (var key in _codexTurnStates.Keys)
        {
            if (string.Equals(key.SessionId, request.SessionId, StringComparison.Ordinal) &&
                !string.Equals(key.RunId, request.RunId.Value, StringComparison.Ordinal))
            {
                if (_codexTurnStates.TryRemove(key, out var oldState))
                {
                    oldState.Clear();
                }
            }
        }

        return _codexTurnStates.GetOrAdd(currentKey, static _ => new CodexTurnState());
    }

    private void ClearCodexTurnStates(string sessionId)
    {
        foreach (var key in _codexTurnStates.Keys)
        {
            if (string.Equals(key.SessionId, sessionId, StringComparison.Ordinal))
            {
                if (_codexTurnStates.TryRemove(key, out var oldState))
                {
                    oldState.Clear();
                }
            }
        }
    }

    private CreateResponseOptions CreateWebSocketContinuationRequestOptions(
        AgentTurnRequest request,
        CreateResponseOptions fullOptions)
    {
        if (provider.CodexSubscription is null)
        {
            return fullOptions;
        }

        if (fullOptions.Patch.Contains("$.input"u8))
        {
            // Responses Lite stores its custom input as a raw patch, which the SDK cannot serialize twice.
            ClearLiveContinuation(request.SessionId);
            return fullOptions;
        }

        if (!request.CanUseProviderContinuation)
        {
            ClearLiveContinuation(request.SessionId);
            return fullOptions;
        }

        if (!_liveContinuations.TryGetValue(request.SessionId, out var continuation) ||
            !string.IsNullOrWhiteSpace(fullOptions.PreviousResponseId))
        {
            return fullOptions;
        }

        if (!TryCreateContinuationOptions(fullOptions, continuation, out var continuationOptions))
        {
            ClearLiveContinuation(request.SessionId);
            return fullOptions;
        }

        return continuationOptions;
    }

    internal static bool TryCreateContinuationOptions(
        CreateResponseOptions fullOptions,
        OpenAIResponsesLiveContinuation continuation,
        out CreateResponseOptions continuationOptions)
    {
        continuationOptions = null!;

        if (OpenAIResponsesRequestFingerprint.OfRequestWithoutInput(fullOptions) != continuation.RequestWithoutInput)
        {
            return false;
        }

        var currentInputItems = OpenAIResponsesRequestFingerprint.OfInputItems(fullOptions);
        var baselineCount = continuation.InputItems.Length + continuation.OutputItems.Length;
        if (currentInputItems.Length < baselineCount)
        {
            return false;
        }

        if (!currentInputItems.AsSpan(0, continuation.InputItems.Length).SequenceEqual(continuation.InputItems) ||
            !currentInputItems.AsSpan(continuation.InputItems.Length, continuation.OutputItems.Length).SequenceEqual(continuation.OutputItems))
        {
            return false;
        }

        continuationOptions = CloneResponseOptions(fullOptions);
        continuationOptions.PreviousResponseId = continuation.ResponseId;
        continuationOptions.InputItems.Clear();
        foreach (var inputItem in fullOptions.InputItems.Skip(baselineCount))
        {
            continuationOptions.InputItems.Add(inputItem);
        }

        return true;
    }

    private void UpdateLiveContinuation(
        AgentTurnRequest request,
        CreateResponseOptions fullOptions,
        ResponseResult response,
        AgentConversationMessage assistantMessage)
    {
        // Only WebSocket requests continue a previous response. Start fresh after an HTTP fallback.
        if (!request.CanUseProviderContinuation ||
            provider.CodexSubscription is null ||
            ResolveInitialTransport(request) != OpenAIResponsesTransport.WebSocket ||
            fullOptions.Patch.Contains("$.input"u8) ||
            string.IsNullOrWhiteSpace(response.Id))
        {
            ClearLiveContinuation(request.SessionId);
            return;
        }

        var replayOutputItems = CreateAssistantItems(assistantMessage.Parts, OpenAIResponsesFreeformTools.Select(provider, request), customCallIds: null).ToArray();
        // A hosted web search is not replayed: the response kept by the provider has it already.
        if (replayOutputItems.Length != response.OutputItems.Count(static item => item is not WebSearchCallResponseItem))
        {
            ClearLiveContinuation(request.SessionId);
            return;
        }

        _liveContinuations[request.SessionId] = OpenAIResponsesLiveContinuation.Create(fullOptions, replayOutputItems, response.Id);
    }

    private static CreateResponseOptions CloneResponseOptions(CreateResponseOptions options)
    {
        var clone = new CreateResponseOptions
        {
            BackgroundModeEnabled = options.BackgroundModeEnabled,
            ConversationOptions = options.ConversationOptions,
            EndUserId = options.EndUserId,
            Instructions = options.Instructions,
            MaxOutputTokenCount = options.MaxOutputTokenCount,
            MaxToolCallCount = options.MaxToolCallCount,
            Model = options.Model,
            ParallelToolCallsEnabled = options.ParallelToolCallsEnabled,
            PreviousResponseId = options.PreviousResponseId,
            ReasoningOptions = options.ReasoningOptions,
            SafetyIdentifier = options.SafetyIdentifier,
            ServiceTier = options.ServiceTier,
            StoredOutputEnabled = options.StoredOutputEnabled,
            StreamingEnabled = options.StreamingEnabled,
            Temperature = options.Temperature,
            TextOptions = options.TextOptions,
            ToolChoice = options.ToolChoice,
            TopLogProbabilityCount = options.TopLogProbabilityCount,
            TopP = options.TopP,
            TruncationMode = options.TruncationMode,
        };

        foreach (var includedProperty in options.IncludedProperties)
        {
            clone.IncludedProperties.Add(includedProperty);
        }

        foreach (var inputItem in options.InputItems)
        {
            clone.InputItems.Add(inputItem);
        }

        foreach (var metadata in options.Metadata)
        {
            clone.Metadata[metadata.Key] = metadata.Value;
        }

        foreach (var tool in options.Tools)
        {
            clone.Tools.Add(tool);
        }

        return clone;
    }

    private void LogCodexDiagnostic(
        string eventName,
        AgentTurnRequest request,
        int attempt,
        string? responseId = null,
        System.Net.HttpStatusCode? httpStatus = null,
        string? errorType = null)
    {
        if (provider.CodexSubscription is null)
        {
            return;
        }

        Logger.Debug($"{OpenAICodexSubscriptionDiagnostics.CreateRequestShape(
            provider,
            request,
            Math.Max(attempt - 1, 0),
            eventName,
            responseId,
            httpStatus,
            errorType)}");
    }

    private static bool IsCodexConsoleDiagnosticEnabled(OpenAIProviderOptions provider)
        => provider.CodexSubscription is not null &&
           !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEALTA_CODEX_SUB_DEBUG"));

    private static void WriteCodexConsoleDiagnostic(OpenAIProviderOptions provider, string message)
    {
        if (!IsCodexConsoleDiagnosticEnabled(provider))
        {
            return;
        }

        Console.WriteLine($"[codex-sub-debug] {message}");
    }

    private static string FormatStreamUpdatePayload(StreamingResponseUpdate update)
    {
        try
        {
            return FormatCodexConsolePayload(SerializeModel(update));
        }
        catch (Exception exception)
        {
            // A console diagnostic must never abort the turn when a provider payload cannot be round-tripped.
            return $"(payload unavailable: {exception.GetType().Name}: {exception.Message})";
        }
    }

    private static string SerializeModel<T>(T model)
        where T : notnull
        => model is IPersistableModel<T> persistable
            ? persistable.Write(new ModelReaderWriterOptions("J")).ToString()
            : model.ToString() ?? string.Empty;

    private static string TruncateForConsole(string text, int maxLength)
        => text.Length <= maxLength ? text : text[..maxLength] + "…";

    private static string FormatCodexConsolePayload(string payload)
        => TruncateForConsole(
            Regex.Replace(
                OpenAICodexSubscriptionSecretRedactor.Redact(payload),
                "\"encrypted_content\"\\s*:\\s*\"[^\"]*\"",
                "\"encrypted_content\":\"(redacted)\"",
                RegexOptions.CultureInvariant),
            2048);

    private static System.Net.HttpStatusCode? GetHttpStatusCode(Exception exception)
    {
        if (exception is HttpRequestException { StatusCode: { } statusCode })
        {
            return statusCode;
        }

        if (exception is ClientResultException { Status: >= 100 and <= 599 } clientResultException)
        {
            return (System.Net.HttpStatusCode)clientResultException.Status;
        }

        return exception.InnerException is null ? null : GetHttpStatusCode(exception.InnerException);
    }

    private ValueTask<IAsyncDisposable?> CreateCodexConcurrencyLeaseAsync(
        AgentTurnRequest request,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        if (provider.CodexSubscription is not { } codexOptions)
        {
            return ValueTask.FromResult<IAsyncDisposable?>(null);
        }

        return AcquireCodexConcurrencyLeaseAsync(request, codexOptions, onSessionUpdate, cancellationToken);
    }

    private async ValueTask<IAsyncDisposable?> AcquireCodexConcurrencyLeaseAsync(
        AgentTurnRequest request,
        OpenAICodexSubscriptionOptions codexOptions,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
        => await _codexSubscriptionConcurrencyLimiter.AcquireAsync(
            provider.ProviderKey,
            request.SessionId,
            codexOptions.AccountId,
            codexOptions.MaxConcurrentRequests,
            async (waitInfo, waitCancellationToken) =>
                await onSessionUpdate(
                        CreateCodexConcurrencyLimitWaitSessionUpdate(provider.ProviderKey, waitInfo.MaxConcurrentRequests),
                        waitCancellationToken)
                    .ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    private static void TrackStreamingOutputItem(
        int outputIndex,
        ResponseItem item,
        Dictionary<int, string> outputItemIds,
        ref int? activeReasoningOutputIndex)
    {
        if (!string.IsNullOrWhiteSpace(item.Id) && !outputItemIds.ContainsKey(outputIndex))
        {
            outputItemIds[outputIndex] = item.Id;
        }

        if (item is ReasoningResponseItem)
        {
            activeReasoningOutputIndex = outputIndex;
        }
    }

    private static string ResolveStreamingContentId(
        AgentContentKind kind,
        string? itemId,
        int outputIndex,
        int contentIndex,
        IReadOnlyDictionary<int, string> outputItemIds)
    {
        if (outputItemIds.TryGetValue(outputIndex, out var outputItemId) &&
            !string.IsNullOrWhiteSpace(outputItemId))
        {
            return outputItemId;
        }

        if (!string.IsNullOrWhiteSpace(itemId))
        {
            return itemId;
        }

        return $"responses:{kind.ToString().ToLowerInvariant()}:{outputIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{contentIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static string ResolveStreamingReasoningContentId(
        string? itemId,
        int outputIndex,
        IReadOnlyDictionary<int, string> outputItemIds,
        int? activeReasoningOutputIndex)
    {
        if (activeReasoningOutputIndex is { } activeOutputIndex &&
            outputItemIds.TryGetValue(activeOutputIndex, out var activeReasoningItemId) &&
            !string.IsNullOrWhiteSpace(activeReasoningItemId))
        {
            return activeReasoningItemId;
        }

        if (outputItemIds.TryGetValue(outputIndex, out var outputItemId) &&
            !string.IsNullOrWhiteSpace(outputItemId))
        {
            return outputItemId;
        }

        if (!string.IsNullOrWhiteSpace(itemId))
        {
            return itemId;
        }

        return $"responses:reasoning:{outputIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static bool IsActiveReasoningItem(
        string? itemId,
        int outputIndex,
        IReadOnlyDictionary<int, string> outputItemIds,
        int? activeReasoningOutputIndex)
        => !string.IsNullOrWhiteSpace(itemId) &&
           ((outputItemIds.TryGetValue(outputIndex, out var outputItemId) &&
             string.Equals(outputItemId, itemId, StringComparison.Ordinal)) ||
            (activeReasoningOutputIndex is { } activeOutputIndex &&
             outputItemIds.TryGetValue(activeOutputIndex, out var activeItemId) &&
             string.Equals(activeItemId, itemId, StringComparison.Ordinal)));

    private static ResponseResult? CreateResponseFromTerminalOrStreamedItems(
        AgentTurnRequest request,
        ResponseResult? completedResponse,
        ResponseResult? latestResponse,
        IReadOnlyDictionary<int, ResponseItem> streamedOutputItems,
        bool useIndexedDoneItems)
    {
        if (completedResponse is not null)
        {
            if (!useIndexedDoneItems)
            {
                return completedResponse.OutputItems.Count > 0 || streamedOutputItems.Count == 0
                    ? completedResponse
                    : CreateResponseWithStreamedOutputItems(request, completedResponse, streamedOutputItems);
            }

            if (streamedOutputItems.Count > 0)
            {
                var mergedItems = completedResponse.OutputItems
                    .Select(static (item, index) => new KeyValuePair<int, ResponseItem>(index, item))
                    .ToDictionary();
                foreach (var streamedItem in streamedOutputItems)
                {
                    mergedItems[streamedItem.Key] = streamedItem.Value;
                }

                completedResponse.OutputItems.Clear();
                foreach (var item in mergedItems.OrderBy(static pair => pair.Key).Select(static pair => pair.Value))
                {
                    completedResponse.OutputItems.Add(item);
                }
            }

            return completedResponse;
        }

        return TryCreateResponseWithoutTerminalPayload(request, latestResponse, streamedOutputItems);
    }

    private static ResponseResult? TryCreateResponseWithoutTerminalPayload(
        AgentTurnRequest request,
        ResponseResult? latestResponse,
        IReadOnlyDictionary<int, ResponseItem> streamedOutputItems)
    {
        if (latestResponse?.OutputItems.Count > 0)
        {
            return latestResponse;
        }

        if (streamedOutputItems.Count == 0)
        {
            return null;
        }

        return CreateResponseWithStreamedOutputItems(request, latestResponse, streamedOutputItems);
    }

    private static ResponseResult CreateResponseWithStreamedOutputItems(
        AgentTurnRequest request,
        ResponseResult? sourceResponse,
        IReadOnlyDictionary<int, ResponseItem> streamedOutputItems)
    {
        var response = new ResponseResult
        {
            Id = sourceResponse?.Id,
            Model = sourceResponse?.Model ?? request.ModelId,
            CreatedAt = sourceResponse?.CreatedAt ?? DateTimeOffset.UtcNow,
            Status = sourceResponse?.Status ?? ResponseStatus.Completed,
            Error = sourceResponse?.Error,
            Usage = sourceResponse?.Usage,
            IncompleteStatusDetails = sourceResponse?.IncompleteStatusDetails,
            ServiceTier = sourceResponse?.ServiceTier,
        };

        foreach (var item in streamedOutputItems.OrderBy(static pair => pair.Key).Select(static pair => pair.Value))
        {
            response.OutputItems.Add(item);
        }

        return response;
    }

    private async ValueTask<CreateResponseOptions> CreateRequestPayloadAsync(
        AgentTurnRequest request,
        CodexSubscriptionRequestContext? requestContext,
        CancellationToken cancellationToken)
    {
        var freeformTools = OpenAIResponsesFreeformTools.Select(provider, request);
        var allowStrictTools = request.Provider.Profile?.SupportsStrictTools ?? provider.Profile?.SupportsStrictTools ?? false;
        var deferral = DefersTools(request) ? new OpenAIResponsesToolDeferral(request, allowStrictTools) : null;
        var options = new CreateResponseOptions
        {
            Model = request.ModelId,
            Instructions = AgentInstructionText.ComposeShared(request),
            StoredOutputEnabled = request.Provider.Profile?.SupportsStore == false ? null : false,
            PreviousResponseId = null,
            StreamingEnabled = true,
            MaxOutputTokenCount = request.MaxOutputTokens,
        };

        var conversation = AgentReasoningReplay.SanitizeForRequest(request.Conversation, request);
        if (provider.CodexSubscription is not null)
        {
            // Also guard direct executor calls that did not pass through the session's audio resolver.
            conversation = AgentAudioInputs.Resolve(conversation, request.ModelInfo, profile: null, cache: null, asText: false);
        }

        if (!SupportsToolResultImages(request))
        {
            conversation = AgentToolResultImages.MoveToUserMessages(conversation);
        }

        // The instructions of the session alone go first in the input, as a user message, as Codex sends its environment
        // context: the endpoint reuses a cached prefix only when the instructions, and the system and developer messages
        // that join them, are the same. Every session of a prompt then shares the instructions and the tools; in the
        // instructions or in a system message, the folder of a session made two sessions share nothing (live probe of
        // 2026-10-27).
        if (AgentInstructionText.Session(request.SessionInstructions) is { } sessionInstructions)
        {
            options.InputItems.Add(ResponseItem.CreateUserMessageItem([ResponseContentPart.CreateInputTextPart(sessionInstructions)]));
        }

        var modelCapabilities = CodexSubscriptionModelCapabilities.FromModel(request.ModelInfo);
        // Select detail for the receiving model, not the one that originally saw the image. Lite takes no detail.
        ResponseImageDetailLevel? imageDetail = null;
        if (IsOpenAIResponsesHost(provider) && modelCapabilities.SupportsImageDetailOriginal && !modelCapabilities.UseResponsesLite)
        {
            imageDetail = new ResponseImageDetailLevel("original");
        }

        foreach (var tool in request.Tools)
        {
            if (deferral is not null && (tool.Spec.Deferred || tool.Spec.SearchesDeferredTools)) continue;
            options.Tools.Add(CreateTool(tool, freeformTools, allowStrictTools));
        }

        deferral?.AddTools(options, request.Tools);
        options.ParallelToolCallsEnabled = options.Tools.Count > 0;
        if (options.Tools.Count > 0)
        {
            options.ToolChoice = ResponseToolChoice.CreateAutoChoice();
        }

        var sessionContext = request.IsStandalone ? null : requestContext;
        var persistent = false;
        if (request.Provider.Profile?.SupportsReasoningEffort ?? true)
        {
            var explicitReasoningEffort = request.ReasoningEffort;
            var modelDefault = request.ModelInfo?.DefaultReasoningEffort;
            var effectiveReasoningEffort = explicitReasoningEffort ?? (requestContext is not null ? modelDefault : null);
            // The wire value "disabled" only makes sense alongside the Codex session's persistent instructions.
            if (effectiveReasoningEffort == AgentReasoningEffort.Persistent && sessionContext is null)
            {
                effectiveReasoningEffort = modelDefault == AgentReasoningEffort.Persistent ? null : modelDefault;
            }

            var supportsEffectiveReasoningEffort = effectiveReasoningEffort is { } reasoningEffort &&
                SupportsRequestedReasoningEffort(request, reasoningEffort);
            persistent = supportsEffectiveReasoningEffort && effectiveReasoningEffort == AgentReasoningEffort.Persistent;

            var shouldRequestSummary = explicitReasoningEffort is not AgentReasoningEffort.None &&
                ((provider.CodexSubscription is not null && modelCapabilities.SupportsReasoningSummaries) ||
                 (IsOfficialOpenAIResponsesEndpoint(provider) &&
                  request.ModelInfo?.SupportedReasoningEfforts is { Count: > 0 }));
            if (supportsEffectiveReasoningEffort || shouldRequestSummary)
            {
                options.ReasoningOptions = new ResponseReasoningOptions
                {
                    ReasoningEffortLevel = supportsEffectiveReasoningEffort
                        ? MapReasoningEffortLevel(effectiveReasoningEffort!.Value, request.ModelInfo)
                        : null,
                };
                // A headless run asks for no summary: the reasoning, and its replay, stay as they are.
                if (!request.OmitReasoningSummaries &&
                    (provider.CodexSubscription is null || modelCapabilities.SupportsReasoningSummaries))
                {
                    options.ReasoningOptions.ReasoningSummaryVerbosity =
                        provider.CodexSubscription is not null || IsOfficialOpenAIResponsesEndpoint(provider)
                            ? ResponseReasoningSummaryVerbosity.Auto
                            : ResponseReasoningSummaryVerbosity.Detailed;
                }
            }
        }

        var items = CreateConversationItems(conversation, freeformTools, imageDetail, deferral);
        if (persistent && sessionContext is not null && request.ModelInfo is { } model)
        {
            var context = _persistentContexts.GetOrAdd(request.SessionId, static _ => new CodexPersistentContext());
            context.AppendTo(options.InputItems, items, model, request.RunId, sessionContext.StartedAt, !request.IsChildSession);
        }
        else
        {
            if (sessionContext is not null)
                _persistentContexts.TryRemove(request.SessionId, out _);
            foreach (var item in items) options.InputItems.Add(item);
        }

        if (options.ReasoningOptions is not null && IsOfficialOpenAIResponsesEndpoint(provider))
        {
            options.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
        }

        if (provider.CodexSubscription is null)
        {
            // No prompt_cache_key: the OpenAI API routes a request by its prefix, so the sessions of a prompt share the
            // cache of their instructions and tools (a second session read 97% of its first request from the cache). A
            // key of the session kept apart what two sessions sent the same (live probe of 2026-10-27).
            SetTextVerbosity(
                options,
                OpenAITextVerbosity.ForResponses(
                    provider.TextVerbosity,
                    request.ModelId,
                    request.ModelInfo,
                    IsOfficialOpenAIResponsesEndpoint(provider)));
        }

        var modelRequest = OpenAIModelRequestOverrides.Find(provider.ModelRequestOverrides, request.ModelId);
        OpenAIExtraBodyPatchHelper.Apply(
            ref options.Patch,
            OpenAIModelRequestOverrides.MergeExtraBody(provider.ExtraBody, modelRequest));
        provider.ResponsesRequestCustomizer?.Invoke(new OpenAIResponsesRequestCustomizationContext(request, options));

        // A session's explicit speed wins over provider and model defaults, including their raw JSON patches.
        // With no choice, leave those defaults alone; otherwise off also overrides a project's priority default.
        if (request.FastMode is { } fastMode && IsOfficialOpenAIResponsesEndpoint(provider))
        {
            var tier = fastMode ? "priority" : "default";
            options.ServiceTier = new ResponseServiceTier(tier);
            options.Patch.Set("$.service_tier"u8, tier);
        }

        if (provider.CodexSubscription is not null)
        {
            await ApplyCodexSubscriptionRequestCustomizationAsync(
                request,
                options,
                provider.CodexSubscription,
                requestContext ?? throw new InvalidOperationException("Codex requests require an immutable request context."),
                cancellationToken).ConfigureAwait(false);
        }

        return options;
    }

    // The highest effort of a session is sent as max to a model models.dev gives max and no xhigh.
    internal static ResponseReasoningEffortLevel? MapReasoningEffortLevel(AgentReasoningEffort effort, AgentModelInfo? model)
        => effort == AgentReasoningEffort.None
            ? AgentReasoningEffortCapability.IsNoneListed(model) ? new ResponseReasoningEffortLevel("none") : (ResponseReasoningEffortLevel?)null
            : effort == AgentReasoningEffort.XHigh && AgentReasoningEffortCapability.GetHighestEffort(model) == "max"
            ? MaxReasoningEffortLevel
            : MapReasoningEffortLevel(effort);

    internal static ResponseReasoningEffortLevel? MapReasoningEffortLevel(AgentReasoningEffort effort)
        => effort switch
        {
            AgentReasoningEffort.None => (ResponseReasoningEffortLevel?)null,
            AgentReasoningEffort.Minimal => ResponseReasoningEffortLevel.Minimal,
            AgentReasoningEffort.Low => ResponseReasoningEffortLevel.Low,
            AgentReasoningEffort.Medium => ResponseReasoningEffortLevel.Medium,
            AgentReasoningEffort.High => ResponseReasoningEffortLevel.High,
            AgentReasoningEffort.XHigh => XHighReasoningEffortLevel,
            AgentReasoningEffort.Max => MaxReasoningEffortLevel,
            // Codex calls the local "persistent" effort "disabled" on the Responses wire.
            AgentReasoningEffort.Persistent => new ResponseReasoningEffortLevel("disabled"),
            _ => (ResponseReasoningEffortLevel?)null,
        };

    private static bool SupportsRequestedReasoningEffort(AgentTurnRequest request, AgentReasoningEffort reasoningEffort)
    {
        // None sends no effort, unless the endpoint lists none, which turns the reasoning off.
        if (reasoningEffort == AgentReasoningEffort.None)
        {
            return AgentReasoningEffortCapability.IsNoneListed(request.ModelInfo) && AgentReasoningEffortCapability.IsListComplete(request.ModelInfo);
        }

        if (reasoningEffort == AgentReasoningEffort.Persistent)
        {
            return request.ModelInfo?.SupportedReasoningEfforts?.Contains(reasoningEffort) == true;
        }

        return request.ModelInfo?.SupportedReasoningEfforts is not { } supportedReasoningEfforts ||
            supportedReasoningEfforts.Contains(reasoningEffort);
    }

    // OpenAI's own Responses endpoints take images in a function call output. Another endpoint that speaks the
    // protocol may not: it gets them in a user message unless its profile says otherwise.
    private bool SupportsToolResultImages(AgentTurnRequest request)
        => request.Provider.Profile?.SupportsToolResultImages
           ?? (provider.CodexSubscription is not null || provider.IsAzureOpenAI || IsOfficialOpenAIResponsesEndpoint(provider));

    private static void SetTextVerbosity(CreateResponseOptions options, string? verbosity)
    {
        if (verbosity is null)
        {
            return;
        }

        // Avoid the SDK's root-level "$.text.*" propagator, which dereferences null text options.
        var textOptions = options.TextOptions ??= new ResponseTextOptions();
        textOptions.Patch.Set("$.verbosity"u8, verbosity);
    }

    internal static bool IsOfficialOpenAIResponsesEndpoint(OpenAIProviderOptions provider)
        => provider.CodexSubscription is null && IsOpenAIResponsesHost(provider);

    // Both platform API keys and Sign in with ChatGPT use the public Responses endpoint.
    private static bool IsOpenAIResponsesHost(OpenAIProviderOptions provider)
        => !provider.IsAzureOpenAI && CodexSubscriptionHttpStreamSession.IsOpenAIEndpoint(provider.BaseUri);

    private ValueTask ApplyCodexSubscriptionRequestCustomizationAsync(
        AgentTurnRequest request,
        CreateResponseOptions options,
        OpenAICodexSubscriptionOptions codexOptions,
        CodexSubscriptionRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        options.StoredOutputEnabled = false;
        options.StreamingEnabled = true;
        options.PreviousResponseId = null;
        // The Codex subscription responses endpoint currently rejects max_output_tokens.
        options.MaxOutputTokenCount = null;
        var modelCapabilities = CodexSubscriptionModelCapabilities.FromModel(request.ModelInfo);
        // Regular Codex prompts allow multiple tool calls regardless of legacy model metadata.
        // The Responses Lite builder below retains its protocol-specific false override.
        options.ParallelToolCallsEnabled = true;
        // The fast mode the session chose, else the service_tier of the provider, for a model that advertises priority.
        // Explicit nullable null avoids the SDK's implicit string-to-tier conversion.
        options.ServiceTier = (request.FastMode ?? codexOptions.ServiceTier == "priority") && modelCapabilities.SupportsPriorityServiceTier
            ? new ResponseServiceTier("priority")
            : (ResponseServiceTier?)null;
        if (request.FastMode is not null || !modelCapabilities.SupportsPriorityServiceTier)
        {
            // Raw defaults must not undo an explicit choice, nor bypass discovery for an unchosen session.
            if (options.ServiceTier is { } tier) options.Patch.Set("$.service_tier"u8, tier.ToString());
            else options.Patch.Remove("$.service_tier"u8);
        }
        options.ToolChoice ??= ResponseToolChoice.CreateAutoChoice();

        if (codexOptions.IncludeEncryptedReasoning &&
            !options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent))
        {
            options.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
        }

        // A session that was forked gives the key of the session it comes from, and reads what that one cached.
        options.Patch.Set("$.prompt_cache_key"u8, request.PromptCacheKey ?? request.SessionId);
        if (modelCapabilities.SupportsVerbosity)
        {
            SetTextVerbosity(options, OpenAITextVerbosity.ForCodexSubscription(codexOptions.TextVerbosity, request.ModelId, request.ModelInfo));
        }

        if (codexOptions.EnableSequentialCutoffReasoningSummaries &&
            options.ReasoningOptions?.ReasoningSummaryVerbosity is not null)
        {
            options.Patch.Set("$.stream_options.reasoning_summary_delivery"u8, "sequential_cutoff");
        }

        // The summary of a compaction stands alone and has nothing to search for; a session without the web has no search.
        if (codexOptions.WebSearch is not OpenAICodexWebSearchMode.Disabled && !request.IsStandalone
            && request.DisabledTools?.Contains(AgentToolPatterns.WebSearchToolName) != true)
        {
            // Run by OpenAI during the response: it stays a top-level tool, Responses Lite included.
            var webSearch = ResponseTool.CreateWebSearchTool();
            webSearch.Patch.Set("$.external_web_access"u8, codexOptions.WebSearch is OpenAICodexWebSearchMode.Live);
            if (modelCapabilities.WebSearchSupportsImage)
            {
                webSearch.Patch.Set("$.search_content_types"u8, BinaryData.FromString("""["text","image"]"""));
            }

            options.Tools.Add(webSearch);
        }

        if (modelCapabilities.UseResponsesLite)
        {
            CodexResponsesLiteRequestBuilder.Apply(options, options.Instructions);
        }

        _ = cancellationToken;
        requestContext.ApplyClientMetadata(options, includeTurnState: false);
        return ValueTask.CompletedTask;
    }

    private async ValueTask<CodexSubscriptionRequestContext?> CreateCodexRequestContextAsync(
        AgentTurnRequest request,
        CancellationToken cancellationToken)
    {
        if (provider.CodexSubscription is not { } codexOptions)
        {
            return null;
        }

        var stateRootPath = string.IsNullOrWhiteSpace(provider.StateRootPath)
            ? Path.Combine(AppContext.BaseDirectory, ".codealta-state")
            : provider.StateRootPath;
        var installationIdProvider = new CodexSubscriptionInstallationIdProvider(
            stateRootPath,
            CodexHomeResolver.ExpandCodexHome(codexOptions.CodexHome) ?? CodexHomeResolver.ResolveCodexHome());
        var installationId = await installationIdProvider.ResolveAsync(
            codexOptions.SendInstallationId,
            codexOptions.InstallationIdSource,
            cancellationToken).ConfigureAwait(false);
        return new CodexSubscriptionRequestContext(
            request.SessionId,
            request.RunId,
            "turn",
            _clock.GetUtcNow(),
            installationId,
            GetCodexTurnState(request) ?? new CodexTurnState(),
            request.PromptCacheKey);
    }

    // The instructions of the session come last: what is before them is the same for every session of a prompt, and the
    // provider reads it from its prompt cache.

    private IReadOnlyList<ResponseItem> CreateConversationItems(
        IReadOnlyList<AgentConversationMessage> messages,
        IReadOnlyDictionary<string, AgentToolFreeformInput>? freeformTools,
        ResponseImageDetailLevel? imageDetail,
        OpenAIResponsesToolDeferral? deferral)
    {
        var items = new List<ResponseItem>();
        // The output of a call goes back in the kind of the call: a custom_tool_call_output for a custom_tool_call.
        var customCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case AgentConversationRole.System:
                    if (TryCreateTextualMessage(message.Parts, null, static parts => ResponseItem.CreateSystemMessageItem(parts), out var systemMessage))
                    {
                        items.Add(systemMessage);
                    }

                    break;
                case AgentConversationRole.User:
                    if (TryCreateTextualMessage(message.Parts, imageDetail, static parts => ResponseItem.CreateUserMessageItem(parts), out var userMessage))
                    {
                        items.Add(userMessage);
                    }

                    break;
                case AgentConversationRole.Assistant:
                    items.AddRange(CreateAssistantItems(message.Parts, freeformTools, customCallIds, deferral));
                    break;
                case AgentConversationRole.Tool:
                    items.AddRange(CreateToolResultItems(message.Parts, customCallIds, imageDetail, deferral));
                    break;
            }
        }

        return items;
    }

    private static string? NormalizePhase(string? phase)
    {
        var normalized = phase?.Trim();
        return normalized is "commentary" or "partial_answer" or "final_answer" ? normalized : null;
    }

    private IEnumerable<ResponseItem> CreateAssistantItems(
        IReadOnlyList<AgentMessagePart> parts,
        IReadOnlyDictionary<string, AgentToolFreeformInput>? freeformTools,
        HashSet<string>? customCallIds,
        OpenAIResponsesToolDeferral? deferral = null)
    {
        var items = new List<ResponseItem>();
        var contentParts = new List<ResponseContentPart>();
        var replayPhase = IsOpenAIResponsesHost(provider);
        string? phase = null;

        foreach (var part in parts)
        {
            // Phase belongs to a message, never to its content parts or a tool call.
            var nextPhase = replayPhase && part is AgentMessagePart.Text textPart ? NormalizePhase(textPart.Phase) : null;
            if (nextPhase != phase || part is AgentMessagePart.Reasoning or AgentMessagePart.ToolCall)
            {
                FlushAssistantContent(items, contentParts, phase);
                phase = nextPhase;
            }

            switch (part)
            {
                case AgentMessagePart.Text text:
                    contentParts.Add(ResponseContentPart.CreateOutputTextPart(text.Value, []));
                    break;
                case AgentMessagePart.Uri uri:
                    contentParts.Add(ResponseContentPart.CreateOutputTextPart(uri.Value, []));
                    break;
                case AgentMessagePart.Data data:
                    contentParts.Add(ResponseContentPart.CreateOutputTextPart(data.Name ?? data.MediaType ?? "attachment", []));
                    break;
                case AgentMessagePart.Reasoning reasoning:
                    var reasoningItem = reasoning.RawText == true
                        ? CreateReasoningTextItem(reasoning.Value ?? string.Empty)
                        : reasoning.SummaryParts is { Count: > 0 } summaryParts
                            ? new ReasoningResponseItem(summaryParts.Select(ReasoningSummaryPart.CreateTextPart))
                            : ResponseItem.CreateReasoningItem(reasoning.Value ?? string.Empty);
                    if (!string.IsNullOrWhiteSpace(reasoning.ProtectedData))
                    {
                        reasoningItem.EncryptedContent = reasoning.ProtectedData;
                    }

                    items.Add(reasoningItem);
                    break;
                case AgentMessagePart.ToolCall { IsToolSearch: true } search when deferral is not null:
                    items.Add(deferral.CreateSearchCall(search));
                    break;
                case AgentMessagePart.ToolCall toolCall:
                    var registeredName = AgentToolBridge.GetRegisteredToolName(toolCall.Name);
                    if (OpenAIResponsesFreeformTools.TryGetReplayText(toolCall, registeredName, freeformTools, out var freeformText))
                    {
                        items.Add(new CustomToolCallItem(toolCall.CallId, freeformText, registeredName));
                        customCallIds?.Add(toolCall.CallId);
                        break;
                    }

                    var function = ResponseItem.CreateFunctionCallItem(
                        toolCall.CallId, registeredName, BinaryData.FromString(toolCall.Arguments.GetRawText()));
                    if (deferral is not null && toolCall.ToolNamespace is { Length: > 0 } toolNamespace)
                    {
                        function.Patch.Set("$.namespace"u8, toolNamespace);
                    }

                    items.Add(function);
                    break;
            }
        }

        FlushAssistantContent(items, contentParts, phase);
        return items;
    }

    private static void FlushAssistantContent(List<ResponseItem> items, List<ResponseContentPart> contentParts, string? phase)
    {
        if (contentParts.Count == 0)
        {
            return;
        }

        var message = ResponseItem.CreateAssistantMessageItem(contentParts.ToArray());
        if (phase is not null)
        {
            message.Patch.Set("$.phase"u8, phase);
        }

        items.Add(message);
        contentParts.Clear();
    }

    private static IEnumerable<ResponseItem> CreateToolResultItems(
        IReadOnlyList<AgentMessagePart> parts,
        HashSet<string> customCallIds,
        ResponseImageDetailLevel? imageDetail,
        OpenAIResponsesToolDeferral? deferral)
    {
        foreach (var part in parts.OfType<AgentMessagePart.ToolResult>())
        {
            if (deferral?.CreateSearchOutput(part) is { } output)
            {
                yield return output;
                continue;
            }

            var result = AgentToolDeferral.ReferencesAsText(part.Result);
            var item = ResponseItem.CreateFunctionCallOutputItem(part.CallId, RenderToolResult(result));
            if (customCallIds.Contains(part.CallId))
            {
                // OpenAI 2.15 consumes a patch to CustomToolCallOutputItem's array on the first write.
                // Use the same string-or-parts output for both kinds so fingerprinting and reconnects can write it again.
                item.Patch.Set("$.type"u8, "custom_tool_call_output");
            }

            if (result.Items.Any(static item => item is AgentToolResultItem.Image))
            {
                // The output of a function call is a string or a list of input parts: the list carries the images.
                item.Patch.Set("$.output"u8, CreateFunctionOutputParts(result, imageDetail));
            }

            yield return item;
        }
    }

    private static BinaryData CreateFunctionOutputParts(AgentToolResult result, ResponseImageDetailLevel? imageDetail)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var item in result.Items)
            {
                switch (item)
                {
                    case AgentToolResultItem.Image image:
                        writer.WriteStartObject();
                        writer.WriteString("type", "input_image");
                        writer.WriteString("image_url", $"data:{image.MediaType};base64,{image.Base64Data}");
                        if (imageDetail is { } detail)
                        {
                            writer.WriteString("detail", detail.ToString());
                        }
                        writer.WriteEndObject();
                        break;
                    default:
                        var text = AgentToolResultImages.RenderText(result with { Items = [item] });
                        if (string.IsNullOrWhiteSpace(text)) break;
                        writer.WriteStartObject();
                        writer.WriteString("type", "input_text");
                        writer.WriteString("text", text);
                        writer.WriteEndObject();
                        break;
                }
            }

            writer.WriteEndArray();
        }

        return BinaryData.FromBytes(stream.ToArray());
    }

    private static bool TryCreateTextualMessage(
        IReadOnlyList<AgentMessagePart> parts,
        ResponseImageDetailLevel? imageDetail,
        Func<ResponseContentPart[], MessageResponseItem> factory,
        out MessageResponseItem message)
    {
        var contentParts = new List<ResponseContentPart>(parts.Count);
        foreach (var part in parts)
        {
            switch (part)
            {
                case AgentMessagePart.Text text:
                    contentParts.Add(ResponseContentPart.CreateInputTextPart(text.Value));
                    break;
                case AgentMessagePart.Uri uri when TryCreateInputContentPart(uri, imageDetail, out var uriPart):
                    contentParts.Add(uriPart);
                    break;
                case AgentMessagePart.Data data when TryCreateInputContentPart(data, imageDetail, out var dataPart):
                    contentParts.Add(dataPart);
                    break;
            }
        }

        if (contentParts.Count == 0)
        {
            message = null!;
            return false;
        }

        message = factory(contentParts.ToArray());
        return true;
    }

    private static bool TryCreateInputContentPart(AgentMessagePart.Uri part, ResponseImageDetailLevel? imageDetail, out ResponseContentPart contentPart)
    {
        if (Uri.TryCreate(part.Value, UriKind.Absolute, out var uri))
        {
            contentPart = IsImageMediaType(part.MediaType)
                ? ResponseContentPart.CreateInputImagePart(uri, imageDetail)
                : ResponseContentPart.CreateInputFilePart(uri.AbsoluteUri);
            return true;
        }

        contentPart = null!;
        return false;
    }

    private static bool TryCreateInputContentPart(AgentMessagePart.Data part, ResponseImageDetailLevel? imageDetail, out ResponseContentPart contentPart)
    {
        var mediaType = string.IsNullOrWhiteSpace(part.MediaType)
            ? "application/octet-stream"
            : part.MediaType;
        if (AgentAudioMediaTypes.Normalize(mediaType) is { } audioType)
        {
            var prefix = $"data:{audioType};base64,";
            if (part.Base64Data.Length > AgentAudioInputs.MaximumInlineDataUrlBytes - prefix.Length)
            {
                contentPart = ResponseContentPart.CreateInputTextPart("[Audio attachment omitted: the encoded data URL exceeds 50 MiB.]");
                return true;
            }

            // The SDK's input_audio factory writes data and format, not the audio_url taken by Responses.
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "input_audio");
                writer.WriteString("audio_url", prefix + part.Base64Data);
                writer.WriteEndObject();
            }

            contentPart = ModelReaderWriter.Read<ResponseContentPart>(
                BinaryData.FromBytes(buffer.WrittenMemory), new ModelReaderWriterOptions("J"), OpenAIContext.Default)!;
            contentPart.Patch.Remove("$.data"u8);
            contentPart.Patch.Remove("$.format"u8);
            return true;
        }

        var data = BinaryData.FromBytes(Convert.FromBase64String(part.Base64Data), mediaType);
        contentPart = IsImageMediaType(mediaType)
            ? ResponseContentPart.CreateInputImagePart(data, imageDetail)
            : ResponseContentPart.CreateInputFilePart(data, mediaType, part.Name ?? "attachment");
        return true;
    }

    private static ResponseTool CreateTool(
        AgentToolDefinition tool,
        IReadOnlyDictionary<string, AgentToolFreeformInput>? freeformTools,
        bool allowStrictTools)
        => freeformTools is not null && tool.Spec.FreeformInput is { } input
            ? OpenAIResponsesFreeformTools.CreateTool(tool, input)
            : CreateFunctionTool(tool, allowStrictTools);

    // The Responses API makes a function strict when the flag is absent: it is always sent.
    private static FunctionTool CreateFunctionTool(AgentToolDefinition tool, bool allowStrictTools)
    {
        var inputSchema = AgentToolBridge.CreateOpenAIInputSchema(tool.Spec.InputSchema, allowStrictTools, out var strict);
        return ResponseTool.CreateFunctionTool(
            AgentToolBridge.GetRegisteredToolName(tool.Spec.Name),
            BinaryData.FromString(inputSchema.GetRawText()),
            strictModeEnabled: strict,
            functionDescription: tool.Spec.Description);
    }

    private static (AgentConversationMessage Message, IReadOnlyList<string?> PartContentIds, IReadOnlyList<AgentTurnProviderActivity>? Activities) MapAssistantMessage(
        AgentTurnRequest request,
        ResponseResult response,
        IReadOnlyDictionary<int, string>? streamedOutputItemIds = null)
    {
        var parts = new List<AgentMessagePart>();
        var partContentIds = new List<string?>();
        List<AgentTurnProviderActivity>? activities = null;
        var reasoningProvenance = AgentReasoningReplay.CreateProvenance(request);
        for (var outputIndex = 0; outputIndex < response.OutputItems.Count; outputIndex++)
        {
            var item = response.OutputItems[outputIndex];
            var stableItemId = ResolveCompletedItemContentId(response, item, outputIndex, streamedOutputItemIds);
            switch (item)
            {
                case MessageResponseItem message when message.Role == MessageRole.Assistant:
                    var textBuilder = new System.Text.StringBuilder();
                    foreach (var content in message.Content)
                    {
                        switch (content.Kind)
                        {
                            // A part of only whitespace stays: it separates the parts around it.
                            case ResponseContentPartKind.OutputText when !string.IsNullOrEmpty(content.Text):
                                textBuilder.Append(content.Text);
                                break;
                            case ResponseContentPartKind.Refusal when !string.IsNullOrEmpty(content.Refusal):
                                textBuilder.Append(content.Refusal);
                                break;
                        }
                    }

                    var text = textBuilder.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        // OpenAI 2.15 keeps the unmodeled message phase in the JSON patch.
                        message.Patch.TryGetValue("$.phase"u8, out string? phase);
                        parts.Add(new AgentMessagePart.Text(text) { Phase = NormalizePhase(phase) });
                        partContentIds.Add(stableItemId);
                    }

                    break;
                case ReasoningResponseItem reasoning:
                    var summaryParts = reasoning.SummaryParts
                        .OfType<ReasoningSummaryTextPart>()
                        .Select(static part => part.Text ?? string.Empty)
                        .ToArray();
                    var summaryText = string.Concat(summaryParts);
                    // A reasoning item may carry the text of the reasoning instead of a summary (open-weight models).
                    var reasoningText = string.IsNullOrWhiteSpace(summaryText) ? ReadReasoningText(reasoning) : null;
                    if (!string.IsNullOrWhiteSpace(summaryText) || reasoningText is not null || !string.IsNullOrWhiteSpace(reasoning.EncryptedContent))
                    {
                        parts.Add(new AgentMessagePart.Reasoning(
                            reasoningText ?? summaryText,
                            string.IsNullOrWhiteSpace(reasoning.EncryptedContent) ? null : reasoning.EncryptedContent,
                            reasoningProvenance,
                            reasoningText is null ? summaryParts : null)
                        {
                            RawText = reasoningText is null ? null : true,
                        });
                        partContentIds.Add(stableItemId);
                    }

                    break;
                case FunctionCallResponseItem toolCall:
                    // The function name is the registered alias, not a qualified namespace.name.
                    toolCall.Patch.TryGetValue("$.namespace"u8, out string? toolNamespace);
                    parts.Add(new AgentMessagePart.ToolCall(
                        toolCall.CallId,
                        toolCall.FunctionName,
                        DeserializeJson(toolCall.FunctionArguments)) { ToolNamespace = toolNamespace });
                    partContentIds.Add(null);
                    break;
                case ResponseItem search when OpenAIResponsesToolDeferral.IsSearchCall(search):
                    parts.Add(OpenAIResponsesToolDeferral.ReadSearchCall(search));
                    partContentIds.Add(null);
                    break;
                case CustomToolCallItem customToolCall:
                    parts.Add(OpenAIResponsesFreeformTools.CreateToolCall(request, customToolCall));
                    partContentIds.Add(null);
                    break;
                case WebSearchCallResponseItem webSearch:
                    (activities ??= []).Add(CreateWebSearchActivity(webSearch, stableItemId ?? $"web_search:{outputIndex}", parts.Count));
                    break;
            }
        }

        return (new AgentConversationMessage(AgentConversationRole.Assistant, parts), partContentIds, activities);
    }

    // The reasoning_text parts of the content of a reasoning item, which the SDK does not model; null when it has none.
    private static string? ReadReasoningText(ReasoningResponseItem reasoning)
    {
        if (!reasoning.Patch.TryGetJson("$.content"u8, out var json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var text = new System.Text.StringBuilder();
        foreach (var part in document.RootElement.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                part.TryGetProperty("type", out var type) && type.ValueEquals("reasoning_text") &&
                part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
            {
                text.Append(value.GetString());
            }
        }

        var result = text.ToString();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    // Reasoning sent as text goes back as text: llama.cpp refuses a reasoning item without it in its content.
    private static ReasoningResponseItem CreateReasoningTextItem(string text)
    {
        var item = new ReasoningResponseItem(Array.Empty<ReasoningSummaryPart>());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("type", "reasoning_text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        item.Patch.Set("$.content"u8, BinaryData.FromBytes(stream.ToArray()));
        return item;
    }

    // The answer cites its sources in its own text: the activity shows what was searched or opened.
    private static AgentTurnProviderActivity CreateWebSearchActivity(WebSearchCallResponseItem item, string activityId, int partIndex)
    {
        string? query = null;
        string? url = null;
        switch (item.Action)
        {
            case WebSearchSearchAction search:
                query = string.Join("; ", search.Queries.Where(static text => !string.IsNullOrWhiteSpace(text)));
                break;
            case WebSearchOpenPageAction openPage:
                url = openPage.Uri?.ToString();
                break;
            case WebSearchFindInPageAction findInPage:
                query = findInPage.Pattern;
                url = findInPage.Uri?.ToString();
                break;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(query))
            {
                writer.WriteString("query", query);
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                writer.WriteString("url", url);
            }

            writer.WriteEndObject();
        }

        return new AgentTurnProviderActivity(
            AgentActivityKind.WebSearch,
            activityId,
            partIndex,
            item.Status == WebSearchCallStatus.Failed ? AgentActivityPhase.Failed : AgentActivityPhase.Completed,
            "web_search",
            string.IsNullOrWhiteSpace(query) ? url : query,
            JsonDocument.Parse(stream.ToArray()).RootElement.Clone());
    }

    private static JsonElement CreateReasoningSummaryDeltaDetails(int summaryIndex)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("summaryIndex", summaryIndex);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static bool HasAnswer(AgentConversationMessage assistantMessage)
        => assistantMessage.Parts.Any(static part =>
            part is AgentMessagePart.ToolCall ||
            part is AgentMessagePart.Text text && !string.IsNullOrWhiteSpace(text.Value));

    private static string? ResolveCompletedItemContentId(
        ResponseResult response,
        ResponseItem item,
        int outputIndex,
        IReadOnlyDictionary<int, string>? streamedOutputItemIds)
    {
        if (streamedOutputItemIds is not null &&
            streamedOutputItemIds.TryGetValue(outputIndex, out var streamedItemId) &&
            !string.IsNullOrWhiteSpace(streamedItemId))
        {
            return streamedItemId;
        }

        return string.IsNullOrWhiteSpace(item.Id) ? response.Id : item.Id;
    }

    private static AgentSessionUsage? CreateUsage(
        AgentTurnRequest request,
        ResponseResult response,
        CodexMetadataAccumulator codexMetadata,
        TimeSpan? promptCacheLifetime,
        bool readsServiceTier)
    {
        var cachedTokens = response.Usage?.InputTokenDetails?.CachedTokenCount;
        var cacheWriteTokens = response.Usage?.InputTokenDetails?.CacheWriteTokenCount;
        var operationUsage = response.Usage is null
            ? null
            : AgentUsageFactory.CreateOperationUsage(
                modelId: codexMetadata.EffectiveModel ?? response.Model,
                modelInfo: request.ModelInfo,
                inputTokens: response.Usage.InputTokenCount,
                outputTokens: response.Usage.OutputTokenCount,
                totalTokens: response.Usage.TotalTokenCount,
                cachedInputTokens: cachedTokens,
                reasoningTokens: response.Usage.OutputTokenDetails?.ReasoningTokenCount,
                updatedAt: response.CreatedAt == default ? DateTimeOffset.UtcNow : response.CreatedAt,
                cacheWriteTokens: cacheWriteTokens is > 0 ? cacheWriteTokens : null);
        // The tier that ran the request, which may not be the one asked: priority (named fast by later models) is the fast mode.
        // Not for Codex: with a ChatGPT sign-in it routes fast mode on its side, and its responses say "default" whatever
        // ran them (openai/codex#14204).
        if (readsServiceTier && operationUsage?.LastOperation is { } operation && response.ServiceTier?.ToString() is { Length: > 0 } tier)
        {
            operationUsage = operationUsage with { LastOperation = operation with { FastMode = tier is "priority" or "fast" } };
        }
        // A request that read or wrote the cache keeps it for the lifetime of the provider from its start (the time the
        // response was created): a read refreshes it too.
        if (operationUsage is not null && promptCacheLifetime is { } lifetime && (cachedTokens is > 0 || cacheWriteTokens is > 0))
        {
            operationUsage = operationUsage with { PromptCacheExpiresAt = operationUsage.UpdatedAt + lifetime };
        }

        if (codexMetadata.RateLimits.Count == 0)
        {
            return operationUsage;
        }

        var snapshots = codexMetadata.RateLimits.Values.Select(MapRateLimitSnapshot).ToArray();
        var defaultSnapshot = snapshots.FirstOrDefault(static snapshot => snapshot.LimitId == "codex") ?? snapshots[0];
        return (operationUsage ?? new AgentSessionUsage(
            Scope: AgentUsageScope.RateLimitOnly,
            Source: AgentUsageSource.ProviderUsage,
            UpdatedAt: DateTimeOffset.UtcNow)) with
        {
            RateLimits = new AgentRateLimitSummary(
                defaultSnapshot.LimitName ?? defaultSnapshot.LimitId,
                defaultSnapshot.PlanType,
                MapRateLimitWindow(defaultSnapshot.Primary),
                MapRateLimitWindow(defaultSnapshot.Secondary),
                "Codex rate limits"),
            Details = new CodexSessionUsageDetails(
                RateLimits: defaultSnapshot,
                NamedRateLimits: snapshots),
        };
    }

    private static CodexRateLimitSnapshot MapRateLimitSnapshot(CodexNamedRateLimitSnapshot snapshot)
        => new(
            snapshot.Name,
            snapshot.LimitName,
            snapshot.PlanType,
            snapshot.Primary is null ? null : new CodexRateLimitWindow(
                (int)Math.Round(snapshot.Primary.UsedPercent ?? 0, MidpointRounding.AwayFromZero),
                snapshot.Primary.ResetAt,
                snapshot.Primary.WindowDurationMinutes),
            snapshot.Secondary is null ? null : new CodexRateLimitWindow(
                (int)Math.Round(snapshot.Secondary.UsedPercent ?? 0, MidpointRounding.AwayFromZero),
                snapshot.Secondary.ResetAt,
                snapshot.Secondary.WindowDurationMinutes),
            snapshot.Credits is null ? null : new CodexCreditsSnapshot(
                snapshot.Credits.HasCredits,
                snapshot.Credits.Unlimited,
                snapshot.Credits.Balance));

    private static AgentRateLimitWindow? MapRateLimitWindow(CodexRateLimitWindow? window)
        => window is null
            ? null
            : new AgentRateLimitWindow(window.UsedPercent, window.ResetsAt, window.WindowDurationMinutes);

    private static void WriteRateLimitSnapshot(Utf8JsonWriter writer, CodexNamedRateLimitSnapshot snapshot)
    {
        writer.WriteStartObject();
        writer.WriteString("limitId"u8, TruncateForConsole(snapshot.Name, 128));
        if (!string.IsNullOrWhiteSpace(snapshot.LimitName))
        {
            writer.WriteString("limitName"u8, TruncateForConsole(snapshot.LimitName, 128));
        }
        if (!string.IsNullOrWhiteSpace(snapshot.PlanType))
        {
            writer.WriteString("planType"u8, TruncateForConsole(snapshot.PlanType, 64));
        }
        WriteRateLimitWindow(writer, "primary", snapshot.Primary);
        WriteRateLimitWindow(writer, "secondary", snapshot.Secondary);
        if (snapshot.Credits is { } credits)
        {
            writer.WritePropertyName("credits"u8);
            writer.WriteStartObject();
            writer.WriteBoolean("hasCredits"u8, credits.HasCredits);
            writer.WriteBoolean("unlimited"u8, credits.Unlimited);
            if (!string.IsNullOrWhiteSpace(credits.Balance))
            {
                writer.WriteString("balance"u8, TruncateForConsole(credits.Balance, 64));
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteRateLimitWindow(Utf8JsonWriter writer, string name, CodexNamedRateLimitWindow? window)
    {
        if (window is null)
        {
            return;
        }
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        if (window.UsedPercent is { } usedPercent)
        {
            writer.WriteNumber("usedPercent"u8, usedPercent);
        }
        if (window.WindowDurationMinutes is { } minutes)
        {
            writer.WriteNumber("windowDurationMinutes"u8, minutes);
        }
        if (window.ResetAt is { } resetAt)
        {
            writer.WriteString("resetsAt"u8, resetAt);
        }
        writer.WriteEndObject();
    }

    private static JsonElement? CreateProviderState(
        ResponseResult response,
        CodexMetadataAccumulator metadata)
    {
        if (string.IsNullOrWhiteSpace(response.Id) && !metadata.HasPersistableData)
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(response.Id))
            {
                writer.WriteString("responseId", response.Id);
            }

            if (!string.IsNullOrWhiteSpace(metadata.RequestId))
            {
                writer.WriteString("requestId"u8, TruncateForConsole(metadata.RequestId, 256));
            }
            if (!string.IsNullOrWhiteSpace(metadata.EffectiveModel))
            {
                writer.WriteString("effectiveModel"u8, TruncateForConsole(metadata.EffectiveModel, 128));
            }
            if (!string.IsNullOrWhiteSpace(metadata.ModelsETag))
            {
                writer.WriteString("modelsEtag"u8, TruncateForConsole(metadata.ModelsETag, 256));
            }
            if (metadata.ReasoningIncluded is { } reasoningIncluded)
            {
                writer.WriteBoolean("reasoningIncluded"u8, reasoningIncluded);
            }
            if (metadata.RateLimits.Count > 0)
            {
                writer.WritePropertyName("rateLimits"u8);
                writer.WriteStartArray();
                foreach (var snapshot in metadata.RateLimits.Values.Take(8))
                {
                    WriteRateLimitSnapshot(writer, snapshot);
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static void WriteSideChannelSummary(
        Utf8JsonWriter writer,
        OpenAIResponsesWebSocketSideChannelEvent sideChannelEvent)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, TruncateForConsole(
            OpenAICodexSubscriptionSecretRedactor.Redact(sideChannelEvent.Type),
            128));

        try
        {
            using var document = JsonDocument.Parse(sideChannelEvent.Payload);
            var root = document.RootElement;
            if (string.Equals(sideChannelEvent.Type, "codex.rate_limits", StringComparison.Ordinal))
            {
                WriteRateLimitSummary(writer, root);
            }
            else
            {
                var metadata = SelectSideChannelMetadata(root);
                if (!TryWriteOptionalStringProperty(writer, "model", metadata, "model", "server_model", "serverModel") &&
                    !TryWriteOptionalStringProperty(writer, "model", root, "model", "server_model", "serverModel"))
                {
                    TryWriteHeaderStringProperty(writer, "model", root, "OpenAI-Model", "openai-model", "x-openai-model");
                }

                WriteOptionalStringProperty(writer, "status", metadata, "status");
                if (!TryWriteOptionalStringProperty(writer, "modelsEtag", metadata, "models_etag", "modelsEtag", "etag") &&
                    !TryWriteOptionalStringProperty(writer, "modelsEtag", root, "models_etag", "modelsEtag", "etag"))
                {
                    TryWriteHeaderStringProperty(writer, "modelsEtag", root, "x-models-etag", "OpenAI-Models-Etag");
                }

                if (!TryWriteOptionalStringProperty(
                        writer,
                        "serverReasoning",
                        metadata,
                        "server_reasoning",
                        "serverReasoning",
                        "reasoning_included",
                        "reasoningIncluded"))
                {
                    TryWriteHeaderStringProperty(writer, "serverReasoning", root, "x-reasoning-included", "X-Reasoning-Included");
                }
                if (!TryWriteOptionalStringProperty(writer, "message", metadata, "message", "detail"))
                {
                    WriteOptionalStringProperty(writer, "message", root, "message", "detail");
                }

                WriteStringArrayProperty(writer, "verifications", metadata, "verifications", "openai_verification_recommendation");
            }
        }
        catch (JsonException)
        {
            // The event type is still useful if a future side-channel frame changes shape.
        }

        writer.WriteEndObject();
    }

    private static void WriteRateLimitSummary(Utf8JsonWriter writer, JsonElement root)
    {
        var rateLimitDetails = TryGetProperty(root, out var nested, "rate_limits", "rateLimits") ? nested : root;
        if (!TryWriteOptionalStringProperty(
                writer,
                "limitId",
                root,
                "metered_limit_name",
                "limit_id",
                "limitId",
                "limit_name"))
        {
            WriteOptionalStringProperty(
                writer,
                "limitId",
                rateLimitDetails,
                "metered_limit_name",
                "limit_id",
                "limitId",
                "limit_name");
        }

        if (!TryWriteOptionalStringProperty(writer, "limitName", root, "limit_name", "limitName"))
        {
            WriteOptionalStringProperty(writer, "limitName", rateLimitDetails, "limit_name", "limitName");
        }

        if (!TryWriteOptionalStringProperty(writer, "planType", root, "plan_type", "planType"))
        {
            WriteOptionalStringProperty(writer, "planType", rateLimitDetails, "plan_type", "planType");
        }

        if (!TryWriteOptionalStringProperty(
                writer,
                "rateLimitReachedType",
                root,
                "rate_limit_reached_type",
                "rateLimitReachedType"))
        {
            WriteOptionalStringProperty(
                writer,
                "rateLimitReachedType",
                rateLimitDetails,
                "rate_limit_reached_type",
                "rateLimitReachedType");
        }

        WriteRateLimitWindowSummary(writer, "primary", rateLimitDetails, "primary");
        WriteRateLimitWindowSummary(writer, "secondary", rateLimitDetails, "secondary");
        WriteCreditsSummary(writer, root);
        if (!TryGetProperty(root, out _, "credits"))
        {
            WriteCreditsSummary(writer, rateLimitDetails);
        }
    }

    private static JsonElement SelectSideChannelMetadata(JsonElement root)
    {
        if (TryGetProperty(root, out var parameters, "params") && parameters.ValueKind == JsonValueKind.Object)
        {
            return parameters;
        }

        if (TryGetProperty(root, out var response, "response") && response.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(response, out var responseMetadata, "metadata") &&
                responseMetadata.ValueKind == JsonValueKind.Object)
            {
                return responseMetadata;
            }

            return response;
        }

        if (TryGetProperty(root, out var metadata, "metadata") && metadata.ValueKind == JsonValueKind.Object)
        {
            return metadata;
        }

        return root;
    }

    private static void WriteRateLimitWindowSummary(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        string propertyName)
    {
        if (!TryGetProperty(element, out var window, propertyName) ||
            window.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        writer.WritePropertyName(outputName);
        writer.WriteStartObject();
        WriteOptionalNumberProperty(writer, "usedPercent", window, "used_percent", "usedPercent");
        WriteOptionalNumberProperty(writer, "resetsAt", window, "reset_at", "resets_at", "resetsAt");
        WriteOptionalNumberProperty(
            writer,
            "windowDurationMins",
            window,
            "window_minutes",
            "window_duration_mins",
            "windowDurationMins",
            "windowMinutes");
        writer.WriteEndObject();
    }

    private static void WriteCreditsSummary(Utf8JsonWriter writer, JsonElement rateLimits)
    {
        if (!TryGetProperty(rateLimits, out var credits, "credits") || credits.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        writer.WritePropertyName("credits"u8);
        writer.WriteStartObject();
        WriteOptionalBooleanProperty(writer, "hasCredits", credits, "has_credits", "hasCredits");
        WriteOptionalBooleanProperty(writer, "unlimited", credits, "unlimited");
        WriteOptionalStringProperty(
            writer,
            "balance",
            credits,
            "balance",
            "remaining",
            "remaining_credits",
            "remainingCredits");
        writer.WriteEndObject();
    }

    private static void WriteOptionalStringProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        params string[] propertyNames)
        => TryWriteOptionalStringProperty(writer, outputName, element, propertyNames);

    private static bool TryWriteOptionalStringProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        params string[] propertyNames)
    {
        if (!TryGetProperty(element, out var property, propertyNames) ||
            !TryGetStringValue(property, out var value))
        {
            return false;
        }

        writer.WriteString(outputName, TruncateForConsole(
            OpenAICodexSubscriptionSecretRedactor.Redact(value),
            512));
        return true;
    }

    private static bool TryWriteHeaderStringProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement root,
        params string[] headerNames)
    {
        if (!TryGetHeadersElement(root, out var headers))
        {
            return false;
        }

        return TryWriteOptionalStringProperty(writer, outputName, headers, headerNames);
    }

    private static void WriteStringArrayProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        params string[] propertyNames)
    {
        if (!TryGetProperty(element, out var array, propertyNames) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        writer.WritePropertyName(outputName);
        writer.WriteStartArray();
        foreach (var item in array.EnumerateArray().Take(16))
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                writer.WriteStringValue(TruncateForConsole(
                    OpenAICodexSubscriptionSecretRedactor.Redact(item.GetString()),
                    128));
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteOptionalBooleanProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        params string[] propertyNames)
    {
        if (!TryGetProperty(element, out var property, propertyNames) ||
            property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            return;
        }

        writer.WriteBoolean(outputName, property.GetBoolean());
    }

    private static void WriteOptionalNumberProperty(
        Utf8JsonWriter writer,
        string outputName,
        JsonElement element,
        params string[] propertyNames)
    {
        if (!TryGetProperty(element, out var property, propertyNames) ||
            property.ValueKind != JsonValueKind.Number)
        {
            return;
        }

        if (property.TryGetInt64(out var longValue))
        {
            writer.WriteNumber(outputName, longValue);
            return;
        }

        if (property.TryGetDouble(out var doubleValue))
        {
            writer.WriteNumber(outputName, doubleValue);
        }
    }

    private static bool TryGetProperty(
        JsonElement element,
        out JsonElement property,
        params string[] propertyNames)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var propertyName in propertyNames)
            {
                if (element.TryGetProperty(propertyName, out property))
                {
                    return true;
                }
            }

            foreach (var candidate in element.EnumerateObject())
            {
                foreach (var propertyName in propertyNames)
                {
                    if (string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        property = candidate.Value;
                        return true;
                    }
                }
            }
        }

        property = default;
        return false;
    }

    private static bool TryGetHeadersElement(JsonElement root, out JsonElement headers)
    {
        if (TryGetProperty(root, out headers, "headers") && headers.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (TryGetProperty(root, out var response, "response") &&
            response.ValueKind == JsonValueKind.Object &&
            TryGetProperty(response, out headers, "headers") &&
            headers.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        headers = default;
        return false;
    }

    private static bool TryGetStringValue(JsonElement element, out string value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = element.GetString() ?? string.Empty;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (TryGetStringValue(item, out value))
                    {
                        return true;
                    }
                }

                value = string.Empty;
                return false;
            default:
                value = string.Empty;
                return false;
        }

        return !string.IsNullOrWhiteSpace(value);
    }

    private static JsonElement DeserializeJson(BinaryData data)
    {
        using var document = JsonDocument.Parse(data);
        return document.RootElement.Clone();
    }

    private static string? ExtractSummary(AgentConversationMessage message)
    {
        string? first = null;
        foreach (var part in message.Parts.OfType<AgentMessagePart.Text>())
        {
            if (string.IsNullOrWhiteSpace(part.Value)) continue;
            if (part.Phase == "final_answer") return part.Value;
            first ??= part.Value;
        }

        return first;
    }

    private static bool IsImageMediaType(string? mediaType)
        => mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    private static string RenderToolResult(AgentToolResult result)
        => AgentToolResultImages.RenderText(result);

    private static Exception CreateResponseFailureException(ResponseResult response, string fallbackStatus)
    {
        ArgumentNullException.ThrowIfNull(response);

        var message = response.Error?.Message;
        if (string.IsNullOrWhiteSpace(message) &&
            response.IncompleteStatusDetails?.Reason is { } incompleteReason)
        {
            message = $"The OpenAI Responses request ended {fallbackStatus} ({incompleteReason}).";
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"The OpenAI Responses request ended {fallbackStatus}.";
        }

        if (response.Error is { Code: { } errorCode } &&
            !string.IsNullOrWhiteSpace(errorCode.ToString()) &&
            !message.Contains(errorCode.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            message = $"{errorCode}: {message}";
        }

        var code = response.Error is null ? null : response.Error.Code.ToString();
        var exception = new OpenAIResponsesStreamErrorException(
            message,
            string.IsNullOrWhiteSpace(code) ? null : code,
            param: null,
            retryAfter: TryParseRetryDelayFromMessage(message, out var retryDelay) ? retryDelay : null)
        {
            ProviderMessage = response.Error?.Message,
        };
        AgentErrorData.Set(exception, AgentErrorData.Code, string.IsNullOrWhiteSpace(code) ? null : code);
        AgentErrorData.Set(exception, AgentErrorData.Type, $"response.{fallbackStatus}");
        AgentErrorData.Set(exception, AgentErrorData.RequestId, response.Id);
        if (response.Error is { } error)
        {
            AgentErrorData.Set(exception, AgentErrorData.Payload, SerializeModel(error));
        }
        else if (response.IncompleteStatusDetails?.Reason is { } reason)
        {
            AgentErrorData.Set(exception, AgentErrorData.Payload, $"incomplete_details.reason: {reason}");
        }

        return exception;
    }

    // An error a provider reported in the stream, with its code, as ClassifyFailure reads it.
    internal static Exception CreateStreamErrorException(string message, string? code)
        => new OpenAIResponsesStreamErrorException(
            message,
            string.IsNullOrWhiteSpace(code) ? null : code,
            param: null,
            TryParseRetryDelayFromMessage(message, out var retryDelay) ? retryDelay : null);

    // An `error` event of the stream. The Responses API puts its fields at the top level, the ChatGPT plan route and
    // the Codex backend in a nested `error` object (`{"type":"error","error":{"code":...},"status":400}`), which the
    // SDK keeps only as an unknown property: both are read, and the event itself is kept for the diagnostics.
    internal static Exception CreateStreamErrorException(StreamingResponseErrorUpdate error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var code = NullIfEmpty(error.Code);
        var rawMessage = NullIfEmpty(error.Message);
        var param = NullIfEmpty(error.Param);
        string? type = null;
        int? status = null;
        string? payload = null;
        try
        {
            payload = ModelReaderWriter.Write(error, new ModelReaderWriterOptions("J"), OpenAIContext.Default).ToString();
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error"u8, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                code ??= ReadScalar(nested, "code"u8);
                rawMessage ??= ReadScalar(nested, "message"u8);
                param ??= ReadScalar(nested, "param"u8);
                type = ReadScalar(nested, "type"u8);
            }

            if ((root.TryGetProperty("status"u8, out var statusElement) || root.TryGetProperty("status_code"u8, out statusElement)) &&
                statusElement.ValueKind == JsonValueKind.Number &&
                statusElement.TryGetInt32(out var statusValue) &&
                statusValue is >= 100 and <= 599)
            {
                status = statusValue;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
        }

        var message = rawMessage ?? (code is null && type is null
            ? "The OpenAI Responses stream reported an error without a code or a message."
            : "The OpenAI Responses stream reported an error.");
        var identifier = code ?? type;
        if (identifier is not null &&
            !message.Contains(identifier, StringComparison.OrdinalIgnoreCase))
        {
            message = $"{identifier}: {message}";
        }

        if (param is not null)
        {
            message = $"{message} (param: {param})";
        }

        if (status is { } httpStatus)
        {
            message = $"{message} (HTTP {httpStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)})";
        }

        var exception = new OpenAIResponsesStreamErrorException(
            message,
            code,
            param,
            TryParseRetryDelayFromMessage(message, out var retryDelay) ? retryDelay : null)
        {
            Type = type,
            ProviderMessage = rawMessage,
        };
        AgentErrorData.Set(exception, AgentErrorData.Code, code);
        AgentErrorData.Set(exception, AgentErrorData.Type, type);
        AgentErrorData.Set(exception, AgentErrorData.Param, param);
        AgentErrorData.Set(exception, AgentErrorData.HttpStatus, status);
        AgentErrorData.Set(exception, AgentErrorData.Payload, payload);
        return exception;

        static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

        static string? ReadScalar(JsonElement element, ReadOnlySpan<byte> name)
            => element.TryGetProperty(name, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => NullIfEmpty(value.GetString()),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null,
                }
                : null;
    }

    private static AgentTurnExecutionException CreateTurnExecutionException(Exception ex)
    {
        var contextOverflow = IsContextOverflow(ex);
        return new(
            new AgentTurnFailure(
                ex.Message,
                contextOverflow,
                contextOverflow ? new AgentFailureInfo(AgentFailureKind.Other) : ClassifyFailure(ex)),
            ex);
    }

    // What kind of failure ended the turn, after the retries of the executor: an exhausted quota or allowance, a
    // short rate limit, a sign-in, a model the account cannot use, or a service that stays unavailable.
    internal static AgentFailureInfo? ClassifyFailure(Exception exception)
        => ClassifyFailure(exception, baseUri: null);

    // The codes of the error decide first (its `code`, its `type`, the status); the words of the error are read only
    // when they say nothing, and only in what the provider wrote: its body and messages, not the headers of the
    // response nor the messages CodeAlta wraps it in. The codes of a provider of its own (Z.ai, Alibaba) are read when
    // the request went to it.
    internal static AgentFailureInfo? ClassifyFailure(Exception exception, Uri? baseUri)
    {
        var status = GetHttpStatusCode(exception);
        var text = GetProviderErrorText(exception);
        var retryAfter = GetRetryAfterDelay(exception)
            ?? (AgentFailureClassifier.TryParseRetryDelay(text, out var written) ? written : null);
        int? retryAfterSeconds = retryAfter is { } delay ? (int)Math.Ceiling(delay.TotalSeconds) : null;
        // The body says which limit was reached; the reset header is the one of the primary window.
        var resetsAt = TryGetResetsAt(text)
            ?? TryGetResetsAt(GetCodexSubscriptionErrorDetail(exception))
            ?? (retryAfter is { } wait ? DateTimeOffset.UtcNow + wait : null);
        var codes = GetErrorCodes(exception);
        // Azure OpenAI writes the HTTP status as the code of an error it sends in a stream that started with 200
        // (`"code":"429"`): it stands for the status the response could not have.
        if (status is null)
        {
            foreach (var code in codes)
            {
                if (int.TryParse(code, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var codeStatus) &&
                    codeStatus is >= 400 and <= 599)
                {
                    status = (System.Net.HttpStatusCode)codeStatus;
                    break;
                }
            }
        }

        if ((ClassifyProviderCode(codes, baseUri) ?? OpenAIResponseError.ClassifyNonRetryable(codes)) is { } kind)
        {
            return kind is AgentFailureKind.QuotaExhausted or AgentFailureKind.RateLimited or AgentFailureKind.Unavailable
                ? new AgentFailureInfo(kind, resetsAt, retryAfterSeconds)
                : new AgentFailureInfo(kind);
        }

        if (codes.Any(static code => code is "model_not_found" or "model_not_supported") ||
            (status is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound &&
             text.Contains("does not have access to model", StringComparison.OrdinalIgnoreCase)))
        {
            return new AgentFailureInfo(AgentFailureKind.ModelUnavailable);
        }

        if (codes.Any(IsQuotaErrorCode))
        {
            return new AgentFailureInfo(AgentFailureKind.QuotaExhausted, resetsAt, retryAfterSeconds);
        }

        if (codes.Any(IsRateLimitErrorCode))
        {
            return new AgentFailureInfo(AgentFailureKind.RateLimited, resetsAt, retryAfterSeconds);
        }

        if (codes.Any(IsUnavailableErrorCode))
        {
            return new AgentFailureInfo(AgentFailureKind.Unavailable, resetsAt, retryAfterSeconds);
        }

        if (status is not System.Net.HttpStatusCode.Unauthorized &&
            !IsWebSocketConnectionLimitReached(exception) &&
            ContainsNonRetryableCodexSubscriptionLimitSignal(text))
        {
            var limit = OpenAIResponseError.FindNonRetryableSignal(text) ?? AgentFailureKind.QuotaExhausted;
            return limit == AgentFailureKind.Other ? new AgentFailureInfo(limit) : new AgentFailureInfo(limit, resetsAt, retryAfterSeconds);
        }

        if (status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden ||
            GetCodexSubscriptionErrorDetail(exception).Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
        {
            return new AgentFailureInfo(AgentFailureKind.Auth);
        }

        if (status is System.Net.HttpStatusCode.TooManyRequests)
        {
            return new AgentFailureInfo(AgentFailureKind.RateLimited, resetsAt, retryAfterSeconds);
        }

        if (status is System.Net.HttpStatusCode.RequestTimeout or >= System.Net.HttpStatusCode.InternalServerError ||
            ContainsRetryableCodexSubscriptionFailureSignal(text) ||
            IsTransportFailure(exception))
        {
            return new AgentFailureInfo(AgentFailureKind.Unavailable, resetsAt, retryAfterSeconds);
        }

        // A status of the SDK client (402 of a Copilot account without credits) is not an HttpRequestException.
        return (status is { } other ? AgentFailureClassifier.FromHttpStatus((int)other, text, retryAfterSeconds, resetsAt) : null)
            ?? AgentFailureClassifier.Classify(exception);
    }

    private static bool IsQuotaErrorCode(string code)
        => code is "insufficient_quota" or "usage_not_included" or "usage_limit_reached" or "subscription_sharing_usage_limit_exceeded"
            or "credit_balance_exhausted" or "organization_spend_limit_exceeded" or "project_spend_limit_exceeded"
            or "organization_usage_limit_exceeded";

    internal static bool HasNonRetryableResponseError(Exception exception)
        => GetErrorCodes(exception).Any(OpenAIResponseError.IsNonRetryable);

    // `rate_limit_exceeded`, `slow_down`, Azure OpenAI's `429`, and the limits of Copilot: `user_weekly_rate_limited`,
    // `user_global_rate_limited:<plan>`, `integration_rate_limited`.
    private static bool IsRateLimitErrorCode(string code)
        => code is "rate_limit_exceeded" or "slow_down" or "429" ||
           code.Contains("rate_limit", StringComparison.Ordinal);

    private static bool IsUnavailableErrorCode(string code)
        => code is "server_error" or "service_unavailable" or "upstream_error" or "server_overloaded" or "server_is_overloaded"
            or "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable";

    // The business codes of providers that answer with their own codes, mostly as HTTP 429: they mean something else
    // at another provider.
    private static AgentFailureKind? ClassifyProviderCode(IReadOnlyList<string> codes, Uri? baseUri)
    {
        if (baseUri is null || codes.Count == 0)
        {
            return null;
        }

        var host = baseUri.Host;
        if (IsHostOf(host, "z.ai") || IsHostOf(host, "bigmodel.cn"))
        {
            foreach (var code in codes)
            {
                switch (code)
                {
                    // Balance empty, plan expired, usage caps of the plan (5 hours, 7 days, fair use).
                    case "1113" or "1308" or "1309" or "1310" or "1313" or "1316" or "1317" or "1318" or "1319" or "1320" or "1321":
                        return AgentFailureKind.QuotaExhausted;
                    case "1311":
                        return AgentFailureKind.ModelUnavailable;
                    case "1302":
                        return AgentFailureKind.RateLimited;
                    case "1305":
                        return AgentFailureKind.Unavailable;
                }
            }
        }
        else if (IsHostOf(host, "aliyuncs.com"))
        {
            foreach (var code in codes)
            {
                if (code is "arrearage")
                {
                    return AgentFailureKind.QuotaExhausted;
                }

                // Throttles per second or per minute, whatever their name says of a quota.
                if (code.StartsWith("throttling", StringComparison.Ordinal) || code is "limit_requests")
                {
                    return AgentFailureKind.RateLimited;
                }
            }
        }

        return null;

        static bool IsHostOf(string host, string domain)
            => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    // The codes the provider gave: the `code` and `type` of a stream error, the code of a WebSocket error frame, and the
    // `code` and `type` of the error body of an HTTP response (a string or a number), in lower case.
    private static IReadOnlyList<string> GetErrorCodes(Exception exception)
    {
        var codes = new List<string>();
        if (TryGetResponsesErrorCode(exception, out var streamCode))
        {
            codes.Add(streamCode.ToLowerInvariant());
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OpenAIResponsesStreamErrorException { Type: { } streamType } && !string.IsNullOrWhiteSpace(streamType))
            {
                codes.Add(streamType.Trim().ToLowerInvariant());
            }

            if (current.Data[WebSocketErrorTypeDataKey] is string webSocketType && !string.IsNullOrWhiteSpace(webSocketType))
            {
                codes.Add(webSocketType.Trim().ToLowerInvariant());
            }

            if (current is ClientResultException clientResult)
            {
                var error = ReadHttpError(clientResult);
                AddCode(error.Code);
                AddCode(error.Type);
            }
            else if (current is HttpRequestException)
            {
                AddCode(current.Data[AgentErrorData.Code] as string);
                AddCode(current.Data[AgentErrorData.Type] as string);
            }
        }

        return codes;

        void AddCode(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                codes.Add(text.Trim().ToLowerInvariant());
            }
        }
    }

    private static OpenAIResponseError ReadHttpError(ClientResultException exception)
    {
        try
        {
            return OpenAIResponseError.Parse(exception.GetRawResponse()?.Content.ToString());
        }
        catch (InvalidOperationException)
        {
            return default; // A streamed body that was not buffered cannot be read again.
        }
    }

    // What the provider wrote of the error: its body and the messages of its exceptions, without the headers of the
    // response and without the messages CodeAlta wrapped it in.
    private static string GetProviderErrorText(Exception exception)
    {
        var details = new List<string>();
        AppendCodexSubscriptionErrorDetails(exception, details, providerTextOnly: true);
        return string.Join(
            ' ',
            details
                .Where(static detail => !string.IsNullOrWhiteSpace(detail))
                .Select(static detail => detail.Trim())
                .Distinct(StringComparer.Ordinal));
    }

    // The reset of an exhausted Codex limit: `resets_at` (Unix seconds) or `resets_in_seconds` of the error body, or
    // the reset header of the primary window.
    private static DateTimeOffset? TryGetResetsAt(string detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return null;
        }

        var match = Regex.Match(detail, "\"?(?:resets_at|x-codex-primary-reset-at)\"?\\s*[:=]\\s*\"?(\\d{9,12})", RegexOptions.CultureInvariant);
        if (match.Success && long.TryParse(match.Groups[1].ValueSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var unixSeconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }

        match = Regex.Match(detail, "\"?resets_in_seconds\"?\\s*[:=]\\s*(\\d{1,9})", RegexOptions.CultureInvariant);
        return match.Success && long.TryParse(match.Groups[1].ValueSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.UtcNow.AddSeconds(seconds)
            : null;
    }

    private static bool IsContextOverflow(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OpenAIResponsesStreamErrorException streamError &&
                string.Equals(streamError.Code, "context_length_exceeded", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return IsContextOverflowMessage(exception.Message);
    }

    private static Exception TranslateCodexSubscriptionException(OpenAIProviderOptions provider, Exception exception, TimeSpan streamDuration)
    {
        if (provider.CodexSubscription is null)
        {
            return exception;
        }

        if (GetHttpStatusCode(exception) is { } statusCode)
        {
            var message = statusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "ChatGPT/Codex authentication failed; re-authentication is required.",
                System.Net.HttpStatusCode.Forbidden => "ChatGPT/Codex account, workspace, plan, or policy does not allow this request.",
                System.Net.HttpStatusCode.TooManyRequests => "ChatGPT/Codex rate limit or quota was reached. Retry later or after the service-provided Retry-After time.",
                >= System.Net.HttpStatusCode.InternalServerError => "ChatGPT/Codex service is temporarily unavailable.",
                System.Net.HttpStatusCode.BadRequest => "ChatGPT/Codex rejected the request shape.",
                _ => $"ChatGPT/Codex request failed with HTTP {(int)statusCode}.",
            };
            var detail = GetCodexSubscriptionErrorDetail(exception);
            if (!string.IsNullOrWhiteSpace(detail) &&
                !detail.StartsWith("Response status code", StringComparison.OrdinalIgnoreCase) &&
                !detail.StartsWith("Service request failed", StringComparison.OrdinalIgnoreCase))
            {
                message = $"{message} {detail}";
            }

            return new InvalidOperationException(message, exception);
        }

        if (exception is JsonException)
        {
            return new InvalidOperationException(
                "ChatGPT/Codex response stream did not match the expected protocol; no terminal response payload was received.",
                exception);
        }

        if (TryGetOpenAIResponsesProtocolError(exception, out var protocolErrorCode))
        {
            return protocolErrorCode switch
            {
                OpenAIResponsesProtocolErrorCode.TerminalResponseWithoutAssistantOutput => new InvalidOperationException(
                    "ChatGPT/Codex response stream did not match the expected protocol; terminal response did not contain assistant output or a tool call.",
                    exception),
                OpenAIResponsesProtocolErrorCode.StreamCompletedWithoutTerminalPayload => new InvalidOperationException(
                    "ChatGPT/Codex response stream did not match the expected protocol; no terminal response payload was received.",
                    exception),
                OpenAIResponsesProtocolErrorCode.UnsupportedTerminalResponseUpdate => new InvalidOperationException(
                    "ChatGPT/Codex response stream did not match the expected protocol; unsupported terminal response update was received.",
                    exception),
                _ => CreateStreamCutException(exception, streamDuration),
            };
        }

        if (IsPrematureResponseEnded(exception))
        {
            return CreateStreamCutException(exception, streamDuration);
        }

        return exception;
    }

    private static InvalidOperationException CreateStreamCutException(Exception exception, TimeSpan streamDuration)
        => new(
            streamDuration >= LongStreamDuration
                ? string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"ChatGPT/Codex response stream ended prematurely after {(int)streamDuration.TotalMinutes} minutes, before a terminal response was received. The service ends a response that runs for about 15 minutes: ask for a smaller step, or use a lower reasoning effort.")
                : "ChatGPT/Codex response stream ended prematurely before a terminal response was received. This is usually a transient network or service hiccup; retry the prompt if no answer was recorded.",
            exception);

    private static bool ShouldRefreshCodexSubscriptionCredential(
        OpenAIProviderOptions provider,
        Exception exception,
        bool emittedUpdate,
        bool alreadyRefreshed)
        => provider.CodexSubscription is not null &&
           !emittedUpdate &&
           !alreadyRefreshed &&
           GetHttpStatusCode(exception) == System.Net.HttpStatusCode.Unauthorized;

    private static bool ShouldRetryCodexSubscriptionRequest(
        OpenAIProviderOptions provider,
        Exception exception,
        CodexStreamAttemptState attemptState,
        int attempt,
        int retryBudget,
        int longStreamRetries,
        out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (provider.CodexSubscription is null ||
            !attemptState.CanRetrySafely ||
            attempt >= retryBudget ||
            IsLongHttpStream(attemptState) && longStreamRetries >= MaxLongStreamRetries ||
            exception is AgentTurnExecutionException ||
            exception is OperationCanceledException && !IsTransportAbortedOperationCanceled(exception))
        {
            return false;
        }

        if (IsRetryableCodexSubscriptionException(exception))
        {
            delay = GetRetryAfterDelay(exception) ?? GetExponentialBackoffDelay(attempt);
            return true;
        }

        return false;
    }

    // The waits before the turn asks again after a connection failure, in seconds: 90 s in all, so that a network outage
    // of a minute (a DNS gap, a Wi-Fi that reconnects) does not end the turn.
    private static ReadOnlySpan<int> TransportRetryDelaySeconds => [2, 4, 8, 16, 30, 30];

    // A WebSocket keeps its own retries, which end in its fallback to HTTP.
    private static bool IsLongHttpStream(CodexStreamAttemptState attemptState)
        => attemptState.Transport is OpenAIResponsesTransport.Http && attemptState.StreamDuration >= LongStreamDuration;

    // A connection to the endpoint that could not be made (a name that does not resolve, a connection refused or reset,
    // a TLS failure), a gateway in front of it that could not reach it (IsGatewayFailure) or a stream that ended or
    // fell silent before its terminal response, over HTTP, on either provider: asked again while nothing of the
    // attempt was committed, after the waits of TransportRetryDelaySeconds or the Retry-After of the answer. Any other
    // answer of the endpoint (an HTTP status, an error event: authentication, an invalid request, a quota) is not a
    // connection failure.
    // A WebSocket keeps its own retries and its fallback to HTTP.
    private static bool ShouldRetryTransportFailure(
        Exception exception,
        CodexStreamAttemptState attemptState,
        OpenAIResponsesTransport transport,
        int transportRetries,
        int longStreamRetries,
        CancellationToken cancellationToken,
        out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (transport != OpenAIResponsesTransport.Http ||
            !attemptState.CanRetrySafely ||
            transportRetries >= TransportRetryDelaySeconds.Length ||
            IsLongHttpStream(attemptState) && longStreamRetries >= MaxLongStreamRetries ||
            cancellationToken.IsCancellationRequested ||
            exception is AgentTurnExecutionException ||
            exception is OperationCanceledException && !IsTransportAbortedOperationCanceled(exception) ||
            GetHttpStatusCode(exception) is not null && !IsGatewayFailure(exception) ||
            !IsTransportFailure(exception) || HasNonRetryableResponseError(exception))
        {
            return false;
        }

        delay = GetRetryAfterDelay(exception) ?? TimeSpan.FromSeconds(TransportRetryDelaySeconds[transportRetries]);
        return true;
    }

    internal static bool IsTransportFailure(Exception exception)
        => TryGetConnectionFailureReason(exception, out _) || IsPrematureResponseEnded(exception) || IsTransportTimeout(exception) || IsGatewayFailure(exception);

    // The statuses Cloudflare, in front of api.openai.com, answers when it cannot reach OpenAI: 520 (unknown error),
    // 521 (down), 522 (connection timed out), 523 (unreachable), 524 (timeout). Transient, like a 502 or a 503, but
    // the SDK's retry policy does not ask them again.
    internal static bool IsGatewayFailure(Exception exception)
        => GetHttpStatusCode(exception) is { } status && (int)status is >= 520 and <= 524;

    // Why a connection could not be made, from the errors .NET gives for it.
    internal static bool TryGetConnectionFailureReason(Exception exception, [NotNullWhen(true)] out string? reason)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            reason = current switch
            {
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "name_resolution_failed",
                HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError } => "connection_failed",
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "tls_failed",
                System.Security.Authentication.AuthenticationException => "tls_failed",
                System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NoData } => "name_resolution_failed",
                System.Net.Sockets.SocketException
                {
                    SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused
                        or System.Net.Sockets.SocketError.ConnectionReset
                        or System.Net.Sockets.SocketError.ConnectionAborted
                        or System.Net.Sockets.SocketError.HostUnreachable
                        or System.Net.Sockets.SocketError.HostDown
                        or System.Net.Sockets.SocketError.NetworkUnreachable
                        or System.Net.Sockets.SocketError.NetworkDown
                        or System.Net.Sockets.SocketError.NetworkReset
                        or System.Net.Sockets.SocketError.TimedOut,
                } => "connection_failed",
                _ => null,
            };
            if (reason is not null)
            {
                return true;
            }
        }

        reason = null;
        return false;
    }

    private static AgentTurnSessionUpdate CreateTransportRetrySessionUpdate(
        OpenAIProviderOptions provider,
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int transportRetry,
        int maxRetries,
        Exception exception,
        TimeSpan delay)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
        var reason = TryGetConnectionFailureReason(exception, out _)
            ? "The connection to the provider failed"
            : IsGatewayFailure(exception)
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The gateway of the provider failed (HTTP {(int)GetHttpStatusCode(exception)!.Value})")
                : IsTransportTimeout(exception)
                    ? "The provider stopped sending its response"
                    : attemptState.StreamDuration >= LongStreamDuration
                        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The response of the provider was cut off after {(int)attemptState.StreamDuration.TotalMinutes} minutes")
                        : "The response of the provider was cut off";
        var target = provider.CodexSubscription is not null ? "ChatGPT/Codex" : "the provider";
        return new AgentTurnSessionUpdate
        {
            Kind = AgentSessionUpdateKind.Reconnecting,
            Message = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{reason}: reconnecting to {target} in {seconds} s... {transportRetry}/{maxRetries}"),
            Details = CreateCodexReconnectDetails(
                provider.CodexSubscription is not null ? "codex" : provider.ProviderKey,
                request,
                attemptState,
                transportRetry,
                maxRetries + 1,
                exception,
                OpenAIResponsesTransport.Http),
        };
    }

    private Task DelayRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
        => provider.RetryDelayAsync?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, cancellationToken);

    // A provider other than a Codex subscription (Azure OpenAI with an API key) reports a throttle or an outage as an
    // `error` event of a stream that started with HTTP 200, where the SDK's own retries of a 429 or a 5xx never apply.
    // Such an error, `RateLimited` or
    // `Unavailable`, is asked again while nothing of the attempt reached the session, after the wait the provider
    // gives or the backoff of the Codex retries; a wait over a minute, a quota, or any other failure ends the turn.
    private static bool ShouldRetryApiKeyStreamError(
        OpenAIProviderOptions provider,
        Exception exception,
        CodexStreamAttemptState attemptState,
        int attempt,
        int retryBudget,
        out TimeSpan delay,
        out AgentFailureKind failureKind)
    {
        delay = TimeSpan.Zero;
        failureKind = AgentFailureKind.Other;
        if (provider.CodexSubscription is not null ||
            attemptState.HasObservedDraftOrOutput ||
            attempt >= retryBudget ||
            exception is not OpenAIResponsesStreamErrorException streamError ||
            IsFatalResponsesStreamErrorCode(streamError.Code) || IsFatalResponsesStreamErrorCode(streamError.Type) ||
            IsContextOverflow(exception) ||
            ClassifyFailure(exception) is not { Kind: AgentFailureKind.RateLimited or AgentFailureKind.Unavailable } failure)
        {
            return false;
        }

        delay = GetRetryAfterDelay(exception)
            ?? (AgentFailureClassifier.TryParseRetryDelay(exception.Message, out var written) ? written : GetExponentialBackoffDelay(attempt));
        failureKind = failure.Kind;
        return delay <= MaxApiKeyStreamRetryDelay;
    }

    private static AgentTurnSessionUpdate CreateStreamErrorRetrySessionUpdate(
        string providerKey,
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int retryAttempt,
        int retryBudget,
        Exception exception,
        OpenAIResponsesTransport transport,
        AgentFailureKind failureKind,
        TimeSpan delay)
    {
        var maxRetries = Math.Max(retryBudget - 1, 1);
        var reason = failureKind is AgentFailureKind.RateLimited
            ? "The provider is rate limiting the requests"
            : "The provider is unavailable";
        var seconds = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
        return new AgentTurnSessionUpdate
        {
            Kind = AgentSessionUpdateKind.Reconnecting,
            Message = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{reason}: asking again in {seconds} s... {retryAttempt}/{maxRetries}"),
            Details = CreateCodexReconnectDetails(providerKey, request, attemptState, retryAttempt, retryBudget, exception, transport),
        };
    }

    private static bool ShouldSwitchToHttpFallbackAfterWebSocketRetryExhaustion(
        OpenAIProviderOptions provider,
        OpenAIResponsesTransport transport,
        CodexStreamAttemptState attemptState,
        Exception exception,
        int attempt,
        int retryBudget,
        bool alreadyActivatedFallback)
    {
        if (provider.CodexSubscription is null ||
            transport != OpenAIResponsesTransport.WebSocket ||
            alreadyActivatedFallback ||
            attempt < retryBudget ||
            !attemptState.CanRetrySafely ||
            exception is AgentTurnExecutionException ||
            exception is OperationCanceledException && !IsTransportAbortedOperationCanceled(exception) ||
            !IsRetryableCodexSubscriptionException(exception))
        {
            return false;
        }

        return true;
    }

    // Codex hides the first WebSocket reconnect notification because short socket drops are
    // common and self-healing; later WebSocket retries and all HTTP retries stay visible.
    private static bool ShouldReportCodexRetry(int attempt, OpenAIResponsesTransport transport)
        => attempt > 1 || transport != OpenAIResponsesTransport.WebSocket;

    private static AgentTurnSessionUpdate CreateCodexReconnectSessionUpdate(
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int retryAttempt,
        int retryBudget,
        Exception exception,
        OpenAIResponsesTransport transport)
    {
        var maxRetries = Math.Max(retryBudget - 1, 1);
        var retryText = retryAttempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var maxRetriesText = maxRetries.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new AgentTurnSessionUpdate
        {
            Kind = AgentSessionUpdateKind.Reconnecting,
            Message = $"Reconnecting to ChatGPT/Codex... {retryText}/{maxRetriesText}",
            Details = CreateCodexReconnectDetails("codex", request, attemptState, retryAttempt, retryBudget, exception, transport),
        };
    }

    private static AgentTurnSessionUpdate CreateCodexTransportFallbackSessionUpdate(
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int retryBudget,
        Exception exception)
        => new()
        {
            Kind = AgentSessionUpdateKind.Warning,
            Durable = true,
            Message = $"Falling back from WebSocket to HTTP transport for ChatGPT/Codex. {exception.Message}",
            Details = CreateCodexTransportFallbackDetails(request, attemptState, retryBudget, exception),
        };

    private static JsonElement CreateCodexTransportFallbackDetails(
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int retryBudget,
        Exception exception)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("provider", "codex");
            writer.WriteString("transport", "websocket");
            writer.WriteString("fallbackTransport", "http");
            writer.WriteNumber("maxRetries", Math.Max(retryBudget - 1, 1));
            writer.WriteString("runId", request.RunId.Value);
            writer.WriteString("draftAttemptId", attemptState.DraftAttemptId);
            writer.WriteBoolean("discardDraft", attemptState.HasEmittedVisibleDelta);
            writer.WriteString("reason", GetRetryReason(exception));
            if (TryGetResponsesErrorCode(exception, out var errorCode))
            {
                writer.WriteString("errorCode", errorCode);
            }
            else
            {
                writer.WriteNull("errorCode");
            }

            WriteRetryErrorDiagnostics(writer, exception);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    // What failed before a retry or a fallback: the message of the error and what the provider said of it (code, HTTP
    // status, request id, a bounded payload), since the journal keeps these updates.
    private static void WriteRetryErrorDiagnostics(Utf8JsonWriter writer, Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ClientResultException clientResult)
            {
                AttachClientResultDiagnostics(clientResult);
            }
        }

        AgentErrorData.WriteDiagnostics(writer, exception);
    }

    private static AgentTurnSessionUpdate CreateCodexConcurrencyLimitWaitSessionUpdate(
        string providerKey,
        int maxConcurrentRequests)
    {
        var maxConcurrentRequestsText = maxConcurrentRequests.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new AgentTurnSessionUpdate
        {
            Kind = AgentSessionUpdateKind.Warning,
            Message = $"Waiting for CodeAlta's local ChatGPT/Codex concurrency guard: {maxConcurrentRequestsText} active request(s) for this ChatGPT account are already running. To allow more parallel sessions, set max_concurrent_requests to a higher value under [providers.{providerKey}] in config.toml.",
        };
    }

    private static JsonElement CreateCodexReconnectDetails(
        string providerKey,
        AgentTurnRequest request,
        CodexStreamAttemptState attemptState,
        int retryAttempt,
        int retryBudget,
        Exception exception,
        OpenAIResponsesTransport transport)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("provider", providerKey);
            writer.WriteString("transport", transport.ToString().ToLowerInvariant());
            writer.WriteNumber("attempt", retryAttempt);
            writer.WriteNumber("nextAttempt", retryAttempt + 1);
            writer.WriteNumber("maxRetries", Math.Max(retryBudget - 1, 1));
            writer.WriteString("runId", request.RunId.Value);
            writer.WriteString("draftAttemptId", attemptState.DraftAttemptId);
            writer.WriteBoolean("discardDraft", attemptState.HasEmittedVisibleDelta);
            writer.WriteString("reason", GetRetryReason(exception));
            if (TryGetResponsesErrorCode(exception, out var errorCode))
            {
                writer.WriteString("errorCode", errorCode);
            }
            else
            {
                writer.WriteNull("errorCode");
            }

            WriteRetryErrorDiagnostics(writer, exception);
            writer.WriteBoolean("assistantDelta", attemptState.EmittedAssistantDelta);
            writer.WriteBoolean("reasoningDelta", attemptState.EmittedReasoningDelta);
            writer.WriteBoolean("observedOutputItemDone", attemptState.ObservedOutputItemDone);
            writer.WriteBoolean("observedToolCallItem", attemptState.ObservedToolCallItem);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static string CreateDraftAttemptId(AgentTurnRequest request, int attempt)
        => $"{request.RunId.Value}:{attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string GetRetryReason(Exception exception)
    {
        if (IsWebSocketConnectionLimitReached(exception))
        {
            return "websocket_connection_limit_reached";
        }

        if (TryGetOpenAIResponsesProtocolError(exception, out var protocolErrorCode))
        {
            return protocolErrorCode switch
            {
                OpenAIResponsesProtocolErrorCode.StreamClosedBeforeTerminalResponse or
                OpenAIResponsesProtocolErrorCode.StreamCompletedWithoutTerminalPayload => "stream_closed_before_terminal",
                OpenAIResponsesProtocolErrorCode.TerminalResponseWithoutAssistantOutput => "terminal_response_without_assistant_output",
                OpenAIResponsesProtocolErrorCode.UnsupportedTerminalResponseUpdate => "unsupported_terminal_response_update",
                OpenAIResponsesProtocolErrorCode.UnexpectedBinaryFrame => "unexpected_binary_frame",
                _ => "responses_protocol_error",
            };
        }

        if (TryGetOpenAIResponsesTransportError(exception, out var transportErrorCode))
        {
            return transportErrorCode switch
            {
                OpenAIResponsesTransportErrorCode.WebSocketConnectTimeout => "websocket_connect_timeout",
                _ => "stream_idle_timeout",
            };
        }

        if (IsPrematureResponseEnded(exception))
        {
            return "stream_closed_before_terminal";
        }

        if (TryGetResponsesErrorCode(exception, out var errorCode))
        {
            return errorCode;
        }

        if (TryGetConnectionFailureReason(exception, out var connectionFailure))
        {
            return connectionFailure;
        }

        if (IsGatewayFailure(exception))
        {
            return "gateway_error";
        }

        return "retryable_stream_error";
    }

    private static bool IsPrematureResponseEnded(Exception exception)
    {
        if (IsTransportAbortedOperationCanceled(exception))
        {
            return true;
        }

        if (TryGetOpenAIResponsesProtocolError(exception, out var protocolErrorCode) &&
            protocolErrorCode is OpenAIResponsesProtocolErrorCode.StreamClosedBeforeTerminalResponse or
                OpenAIResponsesProtocolErrorCode.StreamCompletedWithoutTerminalPayload)
        {
            return true;
        }

        if (exception is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded })
        {
            return true;
        }

        if (exception is WebSocketException &&
            (exception.Message.Contains("close handshake", StringComparison.OrdinalIgnoreCase) ||
             exception.Message.Contains("closed", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (exception.Message.Contains("response ended prematurely", StringComparison.OrdinalIgnoreCase) &&
            exception.Message.Contains("ResponseEnded", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return exception.InnerException is not null && IsPrematureResponseEnded(exception.InnerException);
    }

    private static bool IsTransportAbortedOperationCanceled(Exception exception)
    {
        if (exception is not OperationCanceledException)
        {
            return false;
        }

        return ContainsAbortedTransportSignal(exception.InnerException);
    }

    private static bool ContainsAbortedTransportSignal(Exception? exception)
    {
        while (exception is not null)
        {
            if (exception is System.Net.Sockets.SocketException socketException &&
                socketException.SocketErrorCode == System.Net.Sockets.SocketError.OperationAborted)
            {
                return true;
            }

            if (exception is IOException &&
                exception.Message.Contains("operation has been aborted", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            exception = exception.InnerException;
        }

        return false;
    }

    private static bool IsRetryableCodexSubscriptionException(Exception exception)
    {
        if (HasNonRetryableResponseError(exception))
        {
            return false;
        }

        if (IsWebSocketConnectionLimitReached(exception))
        {
            return true;
        }

        if (IsPrematureResponseEnded(exception))
        {
            return true;
        }

        if (IsTransportTimeout(exception))
        {
            return true;
        }

        if (TryGetOpenAIResponsesProtocolError(exception, out var protocolErrorCode) &&
            protocolErrorCode is OpenAIResponsesProtocolErrorCode.TerminalResponseWithoutAssistantOutput or
                OpenAIResponsesProtocolErrorCode.UnexpectedBinaryFrame)
        {
            return true;
        }

        if (IsNonRetryableCodexSubscriptionLimit(exception))
        {
            return false;
        }

        if (exception is OpenAIResponsesStreamErrorException streamError)
        {
            return IsRetryableResponsesStreamError(streamError);
        }

        var statusCode = GetHttpStatusCode(exception);
        var retryableResponseFailure = ContainsRetryableCodexSubscriptionFailureSignal(
            GetCodexSubscriptionErrorDetail(exception));

        return retryableResponseFailure ||
            statusCode is null && exception is HttpRequestException ||
            statusCode is System.Net.HttpStatusCode.TooManyRequests ||
            statusCode >= System.Net.HttpStatusCode.InternalServerError;
    }

    private static bool IsRetryableResponsesStreamError(OpenAIResponsesStreamErrorException exception)
    {
        if (IsFatalResponsesStreamErrorCode(exception.Code) ||
            ContainsNonRetryableCodexSubscriptionLimitSignal(exception.Message))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(exception.Code))
        {
            return true;
        }

        var normalized = exception.Code.ToLowerInvariant();
        if (normalized is "rate_limit_exceeded"
            or "server_error"
            or "service_unavailable"
            or "upstream_error"
            or "server_overloaded"
            or "server_is_overloaded"
            or "slow_down"
            or WebSocketConnectionLimitReachedCode)
        {
            return true;
        }

        return !ContainsNonRetryableCodexSubscriptionLimitSignal(exception.Code) &&
               (ContainsRetryableCodexSubscriptionFailureSignal(exception.Message) ||
                !IsFatalResponsesStreamErrorCode(exception.Code));
    }

    private static bool IsFatalResponsesStreamErrorCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var normalized = code.ToLowerInvariant();
        // A weekly or global limit of Copilot lasts hours: it is not asked again.
        if (normalized.StartsWith("user_weekly_rate_limited", StringComparison.Ordinal) ||
            normalized.StartsWith("user_global_rate_limited", StringComparison.Ordinal))
        {
            return true;
        }

        return OpenAIResponseError.IsNonRetryable(normalized) || normalized is "context_length_exceeded"
            or "insufficient_quota"
            or "usage_not_included"
            or "usage_limit_reached"
            or "credit_balance_exhausted"
            or "organization_spend_limit_exceeded"
            or "project_spend_limit_exceeded"
            or "organization_usage_limit_exceeded"
            or "model_not_found"
            or "model_not_supported"
            or "invalid_prompt"
            or "cyber_policy"
            or "bio_policy"
            or "misalignment_policy_violation"
            or "subscription_sharing_user_not_eligible"
            or "subscription_sharing_usage_limit_exceeded"
            or "subscription_sharing_unsupported_capability"
            or "subscription_sharing_route_not_supported"
            or "subscription_sharing_invalid_user"
            or "chatpass_v2_scope_not_authorized"
            or "chatpass_v2_invalid_authorization_context";
    }

    private static bool IsTransportTimeout(Exception exception)
        => TryGetOpenAIResponsesTransportError(exception, out _);

    private static bool TryGetOpenAIResponsesProtocolError(
        Exception exception,
        out OpenAIResponsesProtocolErrorCode errorCode)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OpenAIResponsesProtocolException protocolException)
            {
                errorCode = protocolException.ErrorCode;
                return true;
            }
        }

        errorCode = default;
        return false;
    }

    private static bool TryGetOpenAIResponsesTransportError(
        Exception exception,
        out OpenAIResponsesTransportErrorCode errorCode)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OpenAIResponsesTransportException transportException)
            {
                errorCode = transportException.ErrorCode;
                return true;
            }
        }

        errorCode = default;
        return false;
    }

    private static bool IsNonRetryableCodexSubscriptionLimit(Exception exception)
    {
        if (IsWebSocketConnectionLimitReached(exception))
        {
            return false;
        }

        var detail = GetCodexSubscriptionErrorDetail(exception);
        return ContainsNonRetryableCodexSubscriptionLimitSignal(detail);
    }

    private static bool ContainsNonRetryableCodexSubscriptionLimitSignal(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        var normalized = detail.ToLowerInvariant();
        return OpenAIResponseError.FindNonRetryableSignal(normalized) is not null ||
               normalized.Contains("usage_limit_reached", StringComparison.Ordinal) ||
               normalized.Contains("subscription_sharing_usage_limit_exceeded", StringComparison.Ordinal) ||
               normalized.Contains("usage_not_included", StringComparison.Ordinal) ||
               normalized.Contains("insufficient_quota", StringComparison.Ordinal) ||
               normalized.Contains("quota", StringComparison.Ordinal) ||
               normalized.Contains("usage limit", StringComparison.Ordinal) ||
               normalized.Contains("usage has been reached", StringComparison.Ordinal) ||
               normalized.Contains("not included in your plan", StringComparison.Ordinal) ||
               normalized.Contains("upgrade your plan", StringComparison.Ordinal) ||
               normalized.Contains("plan limit", StringComparison.Ordinal) ||
               normalized.Contains("retry limit", StringComparison.Ordinal) ||
               normalized.Contains("billing limit", StringComparison.Ordinal) ||
               (normalized.Contains("billing", StringComparison.Ordinal) && normalized.Contains("limit", StringComparison.Ordinal)) ||
               (normalized.Contains("plan", StringComparison.Ordinal) && normalized.Contains("limit", StringComparison.Ordinal));
    }

    private static bool ContainsRetryableCodexSubscriptionFailureSignal(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        var normalized = detail.ToLowerInvariant();
        return normalized.Contains("server_overloaded", StringComparison.Ordinal) ||
               normalized.Contains("server overloaded", StringComparison.Ordinal) ||
               normalized.Contains("overloaded", StringComparison.Ordinal) ||
               normalized.Contains("service unavailable", StringComparison.Ordinal) ||
               normalized.Contains("temporarily unavailable", StringComparison.Ordinal) ||
               normalized.Contains("upstream", StringComparison.Ordinal);
    }

    private static string GetCodexSubscriptionErrorDetail(Exception exception)
    {
        var details = new List<string>();
        AppendCodexSubscriptionErrorDetails(exception, details);
        if (details.Count == 0)
        {
            return string.Empty;
        }

        var combined = string.Join(
            ' ',
            details
                .Where(static detail => !string.IsNullOrWhiteSpace(detail))
                .Select(static detail => detail.Trim())
                .Distinct(StringComparer.Ordinal));
        return TruncateForConsole(OpenAICodexSubscriptionSecretRedactor.Redact(combined), 2048);
    }

    // With providerTextOnly, what the provider wrote only: no header of the response (in the response or kept in the
    // data of the exception), and no message of the exceptions CodeAlta wraps a Codex failure in.
    private static void AppendCodexSubscriptionErrorDetails(Exception exception, List<string> details, bool providerTextOnly = false)
    {
        var clientResultException = exception as ClientResultException;
        if (clientResultException is not null)
        {
            AppendClientResultErrorDetails(clientResultException, details, includeHeaders: !providerTextOnly);
        }

        var wrappedByCodeAlta = providerTextOnly &&
            exception is InvalidOperationException { InnerException: not null } &&
            exception.Message.StartsWith("ChatGPT/Codex ", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(exception.Message) &&
            !wrappedByCodeAlta &&
            (clientResultException is null || !IsGenericClientResultExceptionMessage(exception.Message)))
        {
            details.Add(exception.Message);
        }

        foreach (var key in exception.Data.Keys)
        {
            if (key is null || exception.Data[key] is not { } value)
            {
                continue;
            }

            if (providerTextOnly && !(key is string name && name.StartsWith("OpenAI.WebSocketError", StringComparison.Ordinal)))
            {
                continue;
            }

            var valueText = value switch
            {
                string text => text,
                TimeSpan timeSpan => timeSpan.ToString(),
                DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
            if (string.IsNullOrWhiteSpace(valueText))
            {
                continue;
            }

            details.Add($"{key}: {valueText}");
            AppendJsonErrorDetails(valueText, details);
        }

        if (exception.InnerException is not null)
        {
            AppendCodexSubscriptionErrorDetails(exception.InnerException, details, providerTextOnly);
        }
    }

    private static bool IsGenericClientResultExceptionMessage(string message)
        => message.StartsWith("Service request failed", StringComparison.OrdinalIgnoreCase) ||
           message.StartsWith("Response status code", StringComparison.OrdinalIgnoreCase);

    private static void AppendClientResultErrorDetails(ClientResultException exception, List<string> details, bool includeHeaders = true)
    {
        var response = exception.GetRawResponse();
        if (response is null)
        {
            return;
        }

        if (includeHeaders)
        {
            foreach (var header in response.Headers)
            {
                if (!string.IsNullOrWhiteSpace(header.Value))
                {
                    details.Add($"{header.Key}: {header.Value}");
                }
            }
        }

        string? content;
        try
        {
            content = response.Content.ToString();
        }
        catch
        {
            content = null;
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            AppendJsonErrorDetails(content, details);
            details.Add(content);
        }
    }

    private static void AppendJsonErrorDetails(string? content, List<string> details)
    {
        if (string.IsNullOrWhiteSpace(content) ||
            !content.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            AppendJsonErrorDetails(document.RootElement, details);
        }
        catch (JsonException)
        {
        }
    }

    private static void AppendJsonErrorDetails(JsonElement element, List<string> details)
    {
        AppendJsonStringProperty(element, "code", details);
        AppendJsonStringProperty(element, "type", details);
        AppendJsonStringProperty(element, "message", details);
        AppendJsonStringProperty(element, "detail", details);

        if (element.TryGetProperty("error"u8, out var errorElement) &&
            errorElement.ValueKind == JsonValueKind.Object)
        {
            AppendJsonErrorDetails(errorElement, details);
        }
    }

    private static void AppendJsonStringProperty(JsonElement element, string propertyName, List<string> details)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            details.Add(property.GetString()!);
        }
    }

    private static bool IsWebSocketConnectionLimitReached(Exception exception)
    {
        if (exception is OpenAIResponsesStreamErrorException streamError &&
            string.Equals(streamError.Code, WebSocketConnectionLimitReachedCode, StringComparison.Ordinal))
        {
            return true;
        }

        if (exception.Data.Contains(WebSocketErrorCodeDataKey) &&
            exception.Data[WebSocketErrorCodeDataKey] is string code &&
            string.Equals(code, WebSocketConnectionLimitReachedCode, StringComparison.Ordinal))
        {
            return true;
        }

        return exception.InnerException is not null && IsWebSocketConnectionLimitReached(exception.InnerException);
    }

    private static bool IsWrappedWebSocketError(Exception exception)
    {
        if (exception.Data.Contains(WebSocketWrappedErrorDataKey) &&
            exception.Data[WebSocketWrappedErrorDataKey] is bool wrappedError && wrappedError)
        {
            return true;
        }

        return exception.InnerException is not null && IsWrappedWebSocketError(exception.InnerException);
    }

    private static bool TryGetResponsesErrorCode(Exception exception, out string code)
    {
        if (exception is OpenAIResponsesStreamErrorException streamError &&
            !string.IsNullOrWhiteSpace(streamError.Code))
        {
            code = streamError.Code;
            return true;
        }

        if (exception.Data.Contains(WebSocketErrorCodeDataKey) &&
            exception.Data[WebSocketErrorCodeDataKey] is string webSocketCode &&
            !string.IsNullOrWhiteSpace(webSocketCode))
        {
            code = webSocketCode;
            return true;
        }

        if (exception.InnerException is not null)
        {
            return TryGetResponsesErrorCode(exception.InnerException, out code);
        }

        code = string.Empty;
        return false;
    }

    internal static TimeSpan? GetRetryAfterDelay(Exception exception)
    {
        if (exception is OpenAIResponsesStreamErrorException { RetryAfter: { } retryAfter })
        {
            return retryAfter;
        }

        foreach (var key in new[] { "Retry-After", "retry-after", "RetryAfter" })
        {
            if (!exception.Data.Contains(key))
            {
                continue;
            }

            var value = exception.Data[key];
            switch (value)
            {
                case TimeSpan timeSpan when timeSpan >= TimeSpan.Zero:
                    return timeSpan;
                case int seconds when seconds >= 0:
                    return TimeSpan.FromSeconds(seconds);
                case long seconds when seconds >= 0:
                    return TimeSpan.FromSeconds(seconds);
                case DateTimeOffset retryAt:
                    return retryAt <= DateTimeOffset.UtcNow
                        ? TimeSpan.Zero
                        : retryAt - DateTimeOffset.UtcNow;
                case string text when TryParseRetryAfter(text, out var delay):
                    return delay;
            }
        }

        if (exception is ClientResultException clientResultException &&
            clientResultException.GetRawResponse() is { } response)
        {
            foreach (var key in new[] { "Retry-After", "retry-after", "RetryAfter" })
            {
                if (response.Headers.TryGetValue(key, out var retryAfterHeader) &&
                    retryAfterHeader is not null &&
                    TryParseRetryAfter(retryAfterHeader, out var delay))
                {
                    return delay;
                }
            }
        }

        if (exception.InnerException is not null)
        {
            return GetRetryAfterDelay(exception.InnerException);
        }

        return null;
    }

    private static bool TryParseRetryAfter(string text, out TimeSpan delay)
    {
        if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
            seconds >= 0)
        {
            delay = TimeSpan.FromSeconds(seconds);
            return true;
        }

        if (DateTimeOffset.TryParse(
                text,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var retryAt))
        {
            delay = retryAt <= DateTimeOffset.UtcNow
                ? TimeSpan.Zero
                : retryAt - DateTimeOffset.UtcNow;
            return true;
        }

        delay = TimeSpan.Zero;
        return false;
    }

    private static bool TryParseRetryDelayFromMessage(string? message, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var match = Regex.Match(
            message,
            @"try\s+again\s+in\s+(?<value>\d+(?:\.\d+)?)\s*(?<unit>ms|milliseconds?|s|sec(?:onds?)?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success ||
            !double.TryParse(
                match.Groups["value"].Value,
                System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,
                out var value) ||
            value < 0)
        {
            return false;
        }

        var unit = match.Groups["unit"].Value;
        delay = unit.StartsWith("m", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromMilliseconds(value)
            : TimeSpan.FromSeconds(value);
        return true;
    }

    private static TimeSpan GetExponentialBackoffDelay(int attempt)
    {
        // Mirrors Codex `backoff()`: 200ms base, doubling per retry, multiplicative 0.9-1.1 jitter.
        var exponent = Math.Max(attempt - 1, 0);
        var baseDelay = CodexBaseRetryDelay.TotalMilliseconds * Math.Pow(2, exponent);
        var jitter = 0.9 + (SharedRandom.NextDouble() * 0.2);
        return TimeSpan.FromMilliseconds(baseDelay * jitter);
    }

    private static bool IsContextOverflowMessage(string? message)
        => !string.IsNullOrWhiteSpace(message) &&
           (message.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("context window", StringComparison.OrdinalIgnoreCase));

    private static bool IsToolCallResponseItem(ResponseItem item)
        => item is FunctionCallResponseItem or CustomToolCallItem || OpenAIResponsesToolDeferral.IsSearchCall(item);

    private sealed class OpenAIResponsesStreamErrorException(
        string message,
        string? code,
        string? param,
        TimeSpan? retryAfter) : InvalidOperationException(message)
    {
        public string? Code { get; } = code;

        public string? ProviderMessage { get; init; } = message;

        public string? Param { get; } = param;

        public TimeSpan? RetryAfter { get; } = retryAfter;

        // The `type` of the nested error of an `error` event (`server_error`), the code when Azure OpenAI sends none.
        public string? Type { get; init; }
    }

    private sealed class CodexMetadataAccumulator
    {
        private string? _fallbackRetryModel;
        private bool _safetyBufferingReported;
        private string? _lastSafetyBufferingRetryModel;
        private string? _lastEffectiveModelUpdate;

        public string? RequestId { get; private set; }

        public string? EffectiveModel { get; private set; }

        public string? ModelsETag { get; private set; }

        public bool? ReasoningIncluded { get; private set; }

        public SortedDictionary<string, CodexNamedRateLimitSnapshot> RateLimits { get; } = new(StringComparer.Ordinal);

        public bool HasPersistableData =>
            !string.IsNullOrWhiteSpace(RequestId) ||
            !string.IsNullOrWhiteSpace(EffectiveModel) ||
            !string.IsNullOrWhiteSpace(ModelsETag) ||
            ReasoningIncluded is not null ||
            RateLimits.Count > 0;

        public IReadOnlyList<AgentTurnSessionUpdate> Apply(string? requestedModel, CodexResponseMetadata metadata)
        {
            var updates = new List<AgentTurnSessionUpdate>();
            RequestId = Normalize(metadata.RequestId) ?? RequestId;
            ModelsETag = Normalize(metadata.ModelsETag) ?? ModelsETag;
            ReasoningIncluded = metadata.ReasoningIncluded ?? ReasoningIncluded;

            if (Normalize(metadata.EffectiveModel) is { } effectiveModel)
            {
                EffectiveModel = effectiveModel;
                if (!string.IsNullOrWhiteSpace(requestedModel) &&
                    !string.Equals(effectiveModel, requestedModel, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(effectiveModel, _lastEffectiveModelUpdate, StringComparison.Ordinal))
                {
                    _lastEffectiveModelUpdate = effectiveModel;
                    updates.Add(new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.ModelChanged,
                        Message = $"Provider rerouted the request to {effectiveModel}.",
                        Details = CreateDetails(("requestedModel", requestedModel), ("effectiveModel", effectiveModel)),
                    });
                }
            }

            if (metadata.RateLimits is { Count: > 0 })
            {
                foreach (var snapshot in metadata.RateLimits.Take(8))
                {
                    if (RateLimits.ContainsKey(snapshot.Name) || RateLimits.Count < 8)
                    {
                        RateLimits[snapshot.Name] = snapshot;
                    }
                }

                var snapshots = RateLimits.Values.Select(MapRateLimitSnapshot).ToArray();
                var defaultSnapshot = snapshots.FirstOrDefault(static item => item.LimitId == "codex") ?? snapshots[0];
                updates.Add(new AgentTurnSessionUpdate
                {
                    Kind = AgentSessionUpdateKind.UsageUpdated,
                    Message = "Codex rate limits updated.",
                    Usage = new AgentSessionUsage(
                        RateLimits: new AgentRateLimitSummary(
                            defaultSnapshot.LimitName ?? defaultSnapshot.LimitId,
                            defaultSnapshot.PlanType,
                            MapRateLimitWindow(defaultSnapshot.Primary),
                            MapRateLimitWindow(defaultSnapshot.Secondary),
                            "Codex rate limits"),
                        Scope: AgentUsageScope.RateLimitOnly,
                        Source: AgentUsageSource.ProviderUsage,
                        UpdatedAt: DateTimeOffset.UtcNow,
                        Details: new CodexSessionUsageDetails(
                            RateLimits: defaultSnapshot,
                            NamedRateLimits: snapshots)),
                });
            }

            if (metadata.SafetyBufferingTreatment is { } treatment)
            {
                // Like the official client, the latest treatment headers replace the fallback model.
                _fallbackRetryModel = Normalize(treatment.FasterModel);
            }

            if (metadata.SafetyBuffering is { } safety)
            {
                var retryModel = safety.RetryModelPresent ? Normalize(safety.RetryModel) : _fallbackRetryModel;
                // The server repeats the buffering payload on many stream events; report it once per attempt
                // unless the offered retry model changes.
                if (!_safetyBufferingReported || !string.Equals(retryModel, _lastSafetyBufferingRetryModel, StringComparison.Ordinal))
                {
                    _safetyBufferingReported = true;
                    _lastSafetyBufferingRetryModel = retryModel;
                    updates.Add(new AgentTurnSessionUpdate
                    {
                        Kind = retryModel is null ? AgentSessionUpdateKind.Info : AgentSessionUpdateKind.Warning,
                        Message = retryModel is null
                            ? "Codex is giving this request extra safety review; the response may be delayed."
                            : $"Codex is giving this request extra safety review; the response may be delayed. A faster model ({retryModel}) is available if you prefer to retry.",
                        Details = CreateDetails(
                            ("retryModel", retryModel),
                            ("retryModelSource", safety.RetryModelPresent ? "event" : retryModel is null ? null : "header"),
                            ("useCases", safety.UseCases.Count == 0 ? null : string.Join(", ", safety.UseCases)),
                            ("reasons", safety.Reasons.Count == 0 ? null : string.Join(", ", safety.Reasons))),
                    });
                }
            }

            if (Normalize(metadata.VerificationRecommendation) is { } verification)
            {
                updates.Add(new AgentTurnSessionUpdate
                {
                    Kind = AgentSessionUpdateKind.Info,
                    Message = "Codex model verification is recommended.",
                    Details = CreateDetails(("verification", verification)),
                });
            }

            if (Normalize(metadata.TurnModeration) is { } moderation)
            {
                updates.Add(new AgentTurnSessionUpdate
                {
                    Kind = AgentSessionUpdateKind.Warning,
                    Message = "Codex reported turn moderation metadata.",
                    Details = CreateDetails(("metadata", moderation)),
                });
            }

            return updates;
        }

        private static string? Normalize(string? value)
            => string.IsNullOrWhiteSpace(value) ? null : value.Length <= 4096 ? value : value[..4096];

        private static JsonElement CreateDetails(params (string Name, string? Value)[] values)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in values)
                {
                    if (value is not null)
                    {
                        writer.WriteString(name, value);
                    }
                }
                writer.WriteEndObject();
            }
            return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
        }
    }

    private sealed record CodexStreamAttemptState(int Attempt, string DraftAttemptId)
    {
        public bool EmittedAssistantDelta { get; set; }

        public bool EmittedReasoningDelta { get; set; }

        public bool ObservedOutputItemDone { get; set; }

        public bool ObservedToolCallItem { get; set; }

        public bool CommittedFinalContent { get; set; }

        // The request continued a response the provider kept (previous_response_id) and sent only the new input.
        public bool SentContinuation { get; set; }

        // The transport of the stream the attempt opened last; null before it opens one.
        public OpenAIResponsesTransport? Transport { get; set; }

        // How long that stream lasted, once it ended.
        public TimeSpan StreamDuration { get; set; }

        public bool HasEmittedVisibleDelta => EmittedAssistantDelta || EmittedReasoningDelta;

        public bool HasObservedDraftOrOutput =>
            HasEmittedVisibleDelta ||
            ObservedOutputItemDone ||
            ObservedToolCallItem ||
            CommittedFinalContent;

        // The session runs the tools of a response after its turn returned: a call that was only streamed did nothing yet.
        public bool CanRetrySafely => !CommittedFinalContent;

        public void ResetAfterTransportFallback()
        {
            EmittedAssistantDelta = false;
            EmittedReasoningDelta = false;
            ObservedOutputItemDone = false;
            ObservedToolCallItem = false;
            CommittedFinalContent = false;
            SentContinuation = false;
        }
    }

    private enum OpenAIResponsesTransport
    {
        Http,
        WebSocket,
    }

    private sealed class OpenAIResponsesWebSocketSessionEntry(IOpenAIResponsesWebSocketSession session) : IDisposable
    {
        private readonly object _gate = new();
        private Timer? _idleTimer;
        private bool _active;
        private bool _disposed;
        private int _sessionDisposed;
        private long _idleGeneration;

        public IOpenAIResponsesWebSocketSession Session { get; } = session;

        public bool TryBeginUse()
        {
            Timer? timer;
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _active = true;
                _idleGeneration++;
                timer = _idleTimer;
                _idleTimer = null;
            }

            timer?.Dispose();
            return true;
        }

        public void EndUse()
        {
            lock (_gate)
            {
                _active = false;
            }
        }

        public void EndUseAndArmIdle(TimeSpan timeout, Action<long> expire)
        {
            ArgumentNullException.ThrowIfNull(expire);

            Timer? previousTimer;
            long generation;
            lock (_gate)
            {
                _active = false;
                if (_disposed || timeout == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                previousTimer = _idleTimer;
                _idleTimer = null;
                generation = ++_idleGeneration;
            }

            previousTimer?.Dispose();
            if (timeout <= TimeSpan.Zero)
            {
                expire(generation);
                return;
            }

            var timer = new Timer(
                static state =>
                {
                    var callback = (IdleExpirationCallback)state!;
                    callback.Expire(callback.Generation);
                },
                new IdleExpirationCallback(expire, generation),
                timeout,
                Timeout.InfiniteTimeSpan);

            lock (_gate)
            {
                if (_disposed || _active || _idleGeneration != generation)
                {
                    timer.Dispose();
                    return;
                }

                _idleTimer = timer;
            }
        }

        public bool TryExpireIdle(long generation)
        {
            Timer? timer;
            lock (_gate)
            {
                if (_disposed || _active || _idleGeneration != generation)
                {
                    return false;
                }

                _disposed = true;
                timer = _idleTimer;
                _idleTimer = null;
            }

            timer?.Dispose();
            DisposeSession();
            return true;
        }

        public void Dispose()
        {
            Timer? timer;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _active = false;
                timer = _idleTimer;
                _idleTimer = null;
            }

            timer?.Dispose();
            DisposeSession();
        }

        private void DisposeSession()
        {
            if (Interlocked.Exchange(ref _sessionDisposed, 1) == 0)
            {
                Session.Dispose();
            }
        }

        private sealed record IdleExpirationCallback(Action<long> Expire, long Generation);
    }

    // The response a session can continue: the fingerprints of the request that produced it (without its input and of
    // each item of its input) and of the items its output is replayed as.
    internal sealed record OpenAIResponsesLiveContinuation(
        UInt128 RequestWithoutInput,
        UInt128[] InputItems,
        UInt128[] OutputItems,
        string ResponseId)
    {
        public static OpenAIResponsesLiveContinuation Create(
            CreateResponseOptions fullOptions,
            IEnumerable<ResponseItem> replayOutputItems,
            string responseId)
            => new(
                OpenAIResponsesRequestFingerprint.OfRequestWithoutInput(fullOptions),
                OpenAIResponsesRequestFingerprint.OfInputItems(fullOptions),
                replayOutputItems.Select(OpenAIResponsesRequestFingerprint.OfItem).ToArray(),
                responseId);
    }

    private sealed record OpenAIResponsesTurnStateKey(string SessionId, string RunId);
}
