#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Images;
using CodeAlta.Agent.Runtime.Tools;
using OpenAI.Chat;
using XenoAtom.Logging;

namespace CodeAlta.Agent.OpenAI;

internal sealed class OpenAIChatTurnExecutor(OpenAIProviderOptions provider) : IModelProviderTurnExecutor, IModelProviderModelCatalog
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.OpenAI");

    // The waits before a response that a transient failure stopped is asked again: five more requests over half a
    // minute. The retries of the SDK only cover a request whose answer has not started.
    private static ReadOnlySpan<int> RetryDelaySeconds => [1, 2, 4, 8, 15];

    // A provider that asks to wait longer than this is not asked again within the turn.
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(1);

    public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
        ModelProviderRuntimeDescriptor providerDescriptor,
        CancellationToken cancellationToken = default)
        => OpenAIProviderSdkFactory.ListModelsAsync(provider, providerDescriptor, cancellationToken);

    public Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        CancellationToken cancellationToken = default)
        => ExecuteTurnAsync(request, onUpdate, static (_, _) => ValueTask.CompletedTask, cancellationToken);

    public async Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ArgumentNullException.ThrowIfNull(onSessionUpdate);

        try
        {
            var protocolTrace = OpenAIProtocolTraceLogger.Create(provider.ProtocolTracing, request);
            var client = OpenAIProviderSdkFactory.CreateChatClient(provider, request.ModelId, protocolTrace);
            var modelRequest = OpenAIModelRequestOverrides.Find(provider.ModelRequestOverrides, request.ModelId);
            using var headerScope = provider.RequestHeaderContext?.Push(
                OpenAIRequestHeaderPlaceholders.ForTurn(provider.ExtraHeaders, modelRequest, request));
            var messages = CreateMessages(request);
            var options = CreateOptions(request);
            for (var attemptNumber = 1; ; attemptNumber++)
            {
                // What an attempt streams is a draft until its response is complete: tools only run then, so a response
                // cut anywhere, in a tool call too, is asked again and its draft discarded.
                var attempt = new StreamAttempt(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{request.RunId.Value}:{attemptNumber}"));
                try
                {
                    return await StreamAsync(request, client, messages, options, attempt, onUpdate, protocolTrace, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (ShouldAskAgain(exception, attempt, attemptNumber - 1, cancellationToken, out var delay, out var reason))
                {
                    Logger.Warn($"The response of an OpenAI chat turn stopped; asking again provider={request.Provider.ProviderKey} model={request.ModelId ?? "(none)"} session={request.SessionId} run={request.RunId.Value} attempt={attemptNumber}: {AgentErrorData.RedactText(exception.Message)}");
                    protocolTrace?.WriteLine($"!!! retry attempt={attemptNumber} reason={reason} error={SanitizeProtocolTraceValue(exception.Message)}");
                    await onSessionUpdate(
                        CreateRetrySessionUpdate(provider.ProviderKey, request, attempt, attemptNumber, exception, reason, delay),
                        cancellationToken).ConfigureAwait(false);
                    await (provider.RetryDelayAsync?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, cancellationToken)).ConfigureAwait(false);
                }
            }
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
            throw CreateTurnExecutionException(ex, provider.BaseUri);
        }
    }

    private static async Task<AgentTurnResponse> StreamAsync(
        AgentTurnRequest request,
        ChatClient client,
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions options,
        StreamAttempt attempt,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        OpenAIProtocolTraceLogger? protocolTrace,
        CancellationToken cancellationToken)
    {
        var streamedToolCalls = new Dictionary<int, StreamingToolCallState>();
        var streamedAssistantContent = new StringBuilder();
        var streamedReasoning = new StringBuilder();
        var assistantContentId = $"assistant:{Guid.CreateVersion7()}";
        var reasoningContentId = $"reasoning:{Guid.CreateVersion7()}";
        ChatTokenUsage? usage = null;
        ChatFinishReason? finishReason = null;
        string? completionId = null;
        string? modelId = null;

        await foreach (var update in client.CompleteChatStreamingAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            attempt.Started = true;
            completionId ??= update.CompletionId;
            modelId ??= update.Model;
            usage = update.Usage ?? usage;
            finishReason = update.FinishReason ?? finishReason;

            // A provider that fails after the stream started (OpenRouter) sends its error as a chunk of the stream.
            if (TryCreateStreamError(update) is { } streamError)
            {
                throw streamError;
            }

            foreach (var contentPart in update.ContentUpdate)
            {
                if (contentPart.Kind == ChatMessageContentPartKind.Text && !string.IsNullOrEmpty(contentPart.Text))
                {
                    streamedAssistantContent.Append(contentPart.Text);
                    await EmitAsync(AgentContentKind.Assistant, assistantContentId, contentPart.Text).ConfigureAwait(false);
                }
            }

            if (!string.IsNullOrEmpty(update.RefusalUpdate))
            {
                streamedAssistantContent.Append(update.RefusalUpdate);
                await EmitAsync(AgentContentKind.Assistant, assistantContentId, update.RefusalUpdate).ConfigureAwait(false);
            }

            if (TryGetReasoningDelta(
                update,
                request.Provider.Profile?.ReasoningFieldNames,
                streamedReasoning,
                out var reasoningDelta))
            {
                streamedReasoning.Append(reasoningDelta);
                await EmitAsync(AgentContentKind.Reasoning, reasoningContentId, reasoningDelta).ConfigureAwait(false);
            }

            foreach (var toolUpdate in update.ToolCallUpdates)
            {
                if (!streamedToolCalls.TryGetValue(toolUpdate.Index, out var toolState))
                {
                    toolState = new StreamingToolCallState();
                    streamedToolCalls.Add(toolUpdate.Index, toolState);
                }

                if (!string.IsNullOrWhiteSpace(toolUpdate.ToolCallId))
                {
                    toolState.CallId = toolUpdate.ToolCallId;
                }

                if (!string.IsNullOrWhiteSpace(toolUpdate.FunctionName))
                {
                    toolState.Name = toolUpdate.FunctionName;
                }

                var argumentDelta = toolUpdate.FunctionArgumentsUpdate?.ToString();
                if (!string.IsNullOrEmpty(argumentDelta))
                {
                    toolState.Arguments.Append(argumentDelta);
                }
            }
        }

        // A stream that ends after its reasoning without a finish reason was cut: a degraded provider (DeepSeek) ends
        // the stream cleanly, without an error, before the answer or the tool call that follows.
        if (finishReason is null && streamedAssistantContent.Length == 0 && streamedToolCalls.Count == 0 && streamedReasoning.Length > 0)
        {
            throw new OpenAIChatProtocolException(
                OpenAIChatProtocolErrorCode.StreamEndedWithoutAnswer,
                "OpenAI chat stream ended after its reasoning, without an answer or a tool call.");
        }

        var parts = new List<AgentMessagePart>();
        var assistantPartContentIds = new List<string?>();
        if (streamedAssistantContent.Length > 0)
        {
            parts.Add(new AgentMessagePart.Text(streamedAssistantContent.ToString()));
            assistantPartContentIds.Add(assistantContentId);
        }

        if (streamedReasoning.Length > 0)
        {
            parts.Add(new AgentMessagePart.Reasoning(
                streamedReasoning.ToString(),
                ProtectedData: null,
                AgentReasoningReplay.CreateProvenance(request)));
            assistantPartContentIds.Add(reasoningContentId);
        }

        foreach (var toolState in streamedToolCalls.OrderBy(static pair => pair.Key).Select(static pair => pair.Value))
        {
            parts.Add(new AgentMessagePart.ToolCall(
                toolState.CallId ?? $"tool:{Guid.CreateVersion7()}",
                toolState.Name ?? string.Empty,
                DeserializeToolArguments(
                    toolState.Arguments.ToString(),
                    toolState.Name,
                    toolState.CallId,
                    request,
                    protocolTrace)));
            assistantPartContentIds.Add(null);
        }

        if (parts.Count == 0)
        {
            throw new OpenAIChatProtocolException(
                OpenAIChatProtocolErrorCode.StreamCompletedWithoutAssistantContent,
                "OpenAI chat stream completed without assistant content, refusal, reasoning, or tool calls.");
        }

        var assistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, parts);
        protocolTrace?.WriteLine(
            $"### turn end provider={request.Provider.ProviderKey} session={request.SessionId} run={request.RunId.Value} completion={completionId ?? "<none>"} model={modelId ?? "<none>"}");
        return new AgentTurnResponse
        {
            AssistantMessage = assistantMessage,
            AssistantPartContentIds = assistantPartContentIds,
            Usage = CreateUsage(request, modelId, usage),
            ProviderSessionId = string.IsNullOrWhiteSpace(completionId) ? null : completionId,
            ProviderState = CreateProviderState(completionId),
            Summary = ExtractSummary(assistantMessage),
        };

        ValueTask EmitAsync(AgentContentKind kind, string contentId, string text)
        {
            attempt.EmittedDelta = true;
            return onUpdate(
                new AgentTurnDelta
                {
                    Kind = kind,
                    ContentId = contentId,
                    Text = text,
                    AttemptId = attempt.Id,
                },
                cancellationToken);
        }
    }

    // A response a transient failure stopped: the connection broke or could not be made, a gateway failed, the
    // provider reported in the stream an outage, a throttle, or the finish reason of a failure, or the stream ended
    // incomplete (nothing in it, a tool call cut in its arguments, reasoning without what follows it). A request the
    // endpoint refused, a quota, a context overflow, a cancellation, or a wait over a minute the provider asks for end
    // the turn.
    private bool ShouldAskAgain(
        Exception exception,
        StreamAttempt attempt,
        int retries,
        CancellationToken cancellationToken,
        out TimeSpan delay,
        out string reason)
    {
        delay = TimeSpan.Zero;
        reason = string.Empty;
        if (cancellationToken.IsCancellationRequested ||
            retries >= RetryDelaySeconds.Length ||
            exception is AgentTurnExecutionException ||
            OpenAIResponsesTurnExecutor.HasNonRetryableResponseError(exception))
        {
            return false;
        }

        if (exception is OpenAIChatProtocolException)
        {
            reason = "The response of the provider was incomplete";
        }
        else if (OpenAIResponsesTurnExecutor.TryGetConnectionFailureReason(exception, out _))
        {
            reason = "The connection to the provider failed";
        }
        else if (OpenAIResponsesTurnExecutor.IsGatewayFailure(exception))
        {
            reason = "The gateway of the provider failed";
        }
        else if (OpenAIResponsesTurnExecutor.IsTransportFailure(exception))
        {
            reason = "The response of the provider was cut off";
        }
        else if (attempt.Started &&
                 exception is not OperationCanceledException &&
                 CreateTurnExecutionException(exception, provider.BaseUri).Failure is { IsContextOverflow: false, Failure.Kind: var kind } &&
                 kind is AgentFailureKind.Unavailable or AgentFailureKind.RateLimited)
        {
            reason = kind is AgentFailureKind.RateLimited
                ? "The provider is rate limiting the requests"
                : "The provider is unavailable";
        }
        else
        {
            return false;
        }

        if (OpenAIResponsesTurnExecutor.GetRetryAfterDelay(exception) is { } retryAfter)
        {
            delay = retryAfter;
            return retryAfter <= MaxRetryAfter;
        }

        delay = TimeSpan.FromSeconds(RetryDelaySeconds[retries]);
        return true;
    }

    // The shape the session reads to discard the draft of the attempt that failed (discardDraft, draftAttemptId).
    private static AgentTurnSessionUpdate CreateRetrySessionUpdate(
        string providerKey,
        AgentTurnRequest request,
        StreamAttempt attempt,
        int attemptNumber,
        Exception exception,
        string reason,
        TimeSpan delay)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("provider", providerKey);
            writer.WriteString("runId", request.RunId.Value);
            writer.WriteNumber("attempt", attemptNumber);
            writer.WriteNumber("nextAttempt", attemptNumber + 1);
            writer.WriteNumber("maxRetries", RetryDelaySeconds.Length);
            writer.WriteNumber("delaySeconds", seconds);
            writer.WriteString("draftAttemptId", attempt.Id);
            writer.WriteBoolean("discardDraft", attempt.EmittedDelta);
            writer.WriteString("reason", exception.GetType().Name);
            AgentErrorData.WriteDiagnostics(writer, exception);
            writer.WriteEndObject();
        }

        return new AgentTurnSessionUpdate
        {
            Kind = AgentSessionUpdateKind.Reconnecting,
            Message = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{reason}: asking again in {seconds} s... {attemptNumber}/{RetryDelaySeconds.Length}"),
            Details = JsonDocument.Parse(stream.ToArray()).RootElement.Clone(),
        };
    }

    // The `error` object of a chunk: its code is an HTTP status (OpenRouter) or a code of the provider.
    private static Exception? TryCreateStreamError(StreamingChatCompletionUpdate update)
    {
        if (!update.Patch.TryGetJson("$.error"u8, out var json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var error = document.RootElement;
            if (error.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var message = error.TryGetProperty("message"u8, out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : null;
            message = string.IsNullOrWhiteSpace(message) ? "The provider reported an error in the chat stream." : message;
            if (!error.TryGetProperty("code"u8, out var code))
            {
                return OpenAIResponsesTurnExecutor.CreateStreamErrorException(message, code: null);
            }

            if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var status) && status is >= 400 and <= 599)
            {
                return new HttpRequestException(message, null, (System.Net.HttpStatusCode)status);
            }

            var codeText = code.ValueKind == JsonValueKind.String ? code.GetString() : code.GetRawText();
            return OpenAIResponsesTurnExecutor.CreateStreamErrorException(
                codeText is null || message.Contains(codeText, StringComparison.OrdinalIgnoreCase) ? message : $"{codeText}: {message}",
                codeText);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The SDK knows five finish reasons and throws on any other one; the ones of a failure end the turn as a provider
    // that stays unavailable: OpenRouter's `error`, DeepSeek's `insufficient_system_resource` and `aborted`.
    private static string? GetUnknownFinishReason(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ArgumentOutOfRangeException { ActualValue: string reason } outOfRange &&
                outOfRange.Message.Contains("ChatFinishReason", StringComparison.Ordinal))
            {
                return reason;
            }
        }

        return null;
    }

    private static IReadOnlyList<ChatMessage> CreateMessages(AgentTurnRequest request)
    {
        var supportsDeveloperRole = request.Provider.Profile?.SupportsDeveloperRole ?? true;
        var messages = new List<ChatMessage>();

        if (!string.IsNullOrWhiteSpace(request.SystemMessage))
        {
            messages.Add(ChatMessage.CreateSystemMessage(request.SystemMessage.Trim()));
        }

        // The instructions of the session come last: what is before them is the same for every session of a prompt.
        if (AgentInstructionText.DeveloperAndSession(request) is { } developerInstructions)
        {
            if (supportsDeveloperRole)
            {
                messages.Add(ChatMessage.CreateDeveloperMessage(developerInstructions));
            }
            else if (messages.LastOrDefault() is SystemChatMessage systemMessage)
            {
                messages[^1] = ChatMessage.CreateSystemMessage(
                    MergeSystemAndDeveloperInstructions(
                        string.Concat(systemMessage.Content.Select(static part => part.Text)),
                        developerInstructions));
            }
            else
            {
                messages.Add(ChatMessage.CreateSystemMessage(
                    MergeSystemAndDeveloperInstructions(null, developerInstructions)));
            }
        }

        // A Chat Completions tool message is text: the images of tool results follow in a user message.
        foreach (var message in AgentToolResultImages.MoveToUserMessages(AgentReasoningReplay.SanitizeForRequest(request.Conversation, request)))
        {
            messages.Add(MapMessage(message, request.Provider.Profile));
        }

        return messages;
    }

    private ChatCompletionOptions CreateOptions(AgentTurnRequest request)
    {
        var options = new ChatCompletionOptions
        {
            ToolChoice = request.Tools.Count > 0 ? ChatToolChoice.CreateAutoChoice() : null,
            StoredOutputEnabled = request.Provider.Profile?.SupportsStore == false ? null : false,
            AllowParallelToolCalls = request.Provider.Profile?.SupportsParallelToolCalls == false
                ? null
                : request.Tools.Count > 0,
        };

        ApplyMaxOutputTokens(request, options);

        var modelRequest = OpenAIModelRequestOverrides.Find(provider.ModelRequestOverrides, request.ModelId);
        var extraBody = OpenAIModelRequestOverrides.MergeExtraBody(provider.ExtraBody, modelRequest);
        // A reasoning the configuration sets in the body (OpenRouter's reasoning.max_tokens) is the one sent: an effort beside
        // it would make the request one the endpoint refuses.
        if ((request.Provider.Profile?.SupportsReasoningEffort ?? true) &&
            extraBody?.ContainsKey("reasoning") != true && extraBody?.ContainsKey("reasoning_effort") != true &&
            request.ReasoningEffort is { } reasoningEffort &&
            SupportsRequestedReasoningEffort(request, reasoningEffort) &&
            TryMapReasoningEffort(reasoningEffort, request.ModelInfo, out var reasoningEffortLevel))
        {
            options.ReasoningEffortLevel = reasoningEffortLevel;
        }

        OpenAIExtraBodyPatchHelper.Apply(ref options.Patch, extraBody);

        var allowStrictTools = request.Provider.Profile?.SupportsStrictTools ?? provider.Profile?.SupportsStrictTools ?? false;
        var supportsTypeUnions = request.Provider.Profile?.SupportsToolSchemaTypeUnions ?? provider.Profile?.SupportsToolSchemaTypeUnions ?? true;
        foreach (var tool in request.Tools)
        {
            var inputSchema = AgentToolBridge.CreateOpenAIInputSchema(tool.Spec.InputSchema, allowStrictTools, out var strict);
            if (!supportsTypeUnions)
            {
                inputSchema = AgentToolBridge.CreateInputSchemaWithoutTypeUnions(inputSchema);
            }

            options.Tools.Add(
                ChatTool.CreateFunctionTool(
                    AgentToolBridge.GetRegisteredToolName(tool.Spec.Name),
                    tool.Spec.Description,
                    BinaryData.FromString(inputSchema.GetRawText()),
                    functionSchemaIsStrict: strict ? true : null));
        }

        return options;
    }

    private static void ApplyMaxOutputTokens(AgentTurnRequest request, ChatCompletionOptions options)
    {
        if (request.MaxOutputTokens is not { } maxOutputTokens)
        {
            return;
        }

        var fieldName = NormalizeMaxOutputTokensFieldName(request.Provider.Profile?.MaxTokensFieldName);
        if (string.Equals(fieldName, "max_completion_tokens", StringComparison.Ordinal))
        {
            options.MaxOutputTokenCount = maxOutputTokens;
            return;
        }

        OpenAIExtraBodyPatchHelper.Apply(
            ref options.Patch,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [fieldName] = maxOutputTokens,
            });
    }

    private static string NormalizeMaxOutputTokensFieldName(string? fieldName)
        => string.IsNullOrWhiteSpace(fieldName)
            ? "max_completion_tokens"
            : fieldName.Trim();

    private static bool SupportsRequestedReasoningEffort(AgentTurnRequest request, AgentReasoningEffort reasoningEffort)
    {
        // None sends no effort, unless the endpoint lists none, which turns the reasoning off.
        if (reasoningEffort == AgentReasoningEffort.None)
        {
            return AgentReasoningEffortCapability.IsNoneListed(request.ModelInfo) && AgentReasoningEffortCapability.IsListComplete(request.ModelInfo);
        }

        return request.ModelInfo?.SupportedReasoningEfforts is not { } supportedReasoningEfforts ||
            supportedReasoningEfforts.Contains(reasoningEffort);
    }

    internal static bool TryMapReasoningEffort(AgentReasoningEffort reasoningEffort, AgentModelInfo? model, out ChatReasoningEffortLevel reasoningEffortLevel)
    {
        // An effort the endpoint itself lists for the model (its /models) is sent as the endpoint names it: max is max.
        if (AgentReasoningEffortCapability.IsListComplete(model) && model!.SupportedReasoningEfforts?.Contains(reasoningEffort) == true &&
            WireName(reasoningEffort) is { } listed)
        {
            reasoningEffortLevel = new ChatReasoningEffortLevel(listed);
            return true;
        }

        // A model models.dev gives xhigh or max is sent the highest effort as that level, and Max as max where it has
        // both; any other model gets the levels of the API, high at most.
        if (AgentReasoningEffortCapability.GetHighestEffort(model) is { } highest)
        {
            if (reasoningEffort == AgentReasoningEffort.XHigh)
            {
                reasoningEffortLevel = new ChatReasoningEffortLevel(highest);
                return true;
            }

            if (reasoningEffort == AgentReasoningEffort.Max)
            {
                reasoningEffortLevel = new ChatReasoningEffortLevel("max");
                return true;
            }
        }

        switch (reasoningEffort)
        {
            case AgentReasoningEffort.Minimal:
            case AgentReasoningEffort.Low:
                reasoningEffortLevel = ChatReasoningEffortLevel.Low;
                return true;
            case AgentReasoningEffort.Medium:
                reasoningEffortLevel = ChatReasoningEffortLevel.Medium;
                return true;
            case AgentReasoningEffort.High:
            case AgentReasoningEffort.XHigh:
                reasoningEffortLevel = ChatReasoningEffortLevel.High;
                return true;
            default:
                reasoningEffortLevel = default;
                return false;
        }
    }

    private static string? WireName(AgentReasoningEffort effort) => effort switch
    {
        AgentReasoningEffort.None => "none",
        AgentReasoningEffort.Minimal => "minimal",
        AgentReasoningEffort.Low => "low",
        AgentReasoningEffort.Medium => "medium",
        AgentReasoningEffort.High => "high",
        AgentReasoningEffort.XHigh => "xhigh",
        AgentReasoningEffort.Max => "max",
        _ => null,
    };

    private static ChatMessage MapMessage(
        AgentConversationMessage message,
        AgentProviderProfile? profile)
    {
        return message.Role switch
        {
            AgentConversationRole.System => ChatMessage.CreateSystemMessage(CreateContentParts(message.Parts)),
            AgentConversationRole.User => ChatMessage.CreateUserMessage(CreateContentParts(message.Parts)),
            AgentConversationRole.Assistant => CreateAssistantMessage(message.Parts, profile),
            AgentConversationRole.Tool => CreateToolMessage(message.Parts),
            _ => ChatMessage.CreateUserMessage(string.Empty),
        };
    }

    private static ChatMessageContentPart[] CreateContentParts(IReadOnlyList<AgentMessagePart> parts)
    {
        var contentParts = new List<ChatMessageContentPart>(parts.Count);
        foreach (var part in parts)
        {
            switch (part)
            {
                case AgentMessagePart.Text text:
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(text.Value));
                    break;
                case AgentMessagePart.Uri uri when Uri.TryCreate(uri.Value, UriKind.Absolute, out var absoluteUri):
                    contentParts.Add(
                        IsImageMediaType(uri.MediaType)
                            ? ChatMessageContentPart.CreateImagePart(absoluteUri)
                            : ChatMessageContentPart.CreateTextPart(uri.Value));
                    break;
                case AgentMessagePart.Data data when AgentAudioInputs.IsAudio(data.MediaType):
                    contentParts.Add(AgentAudioMediaTypes.Normalize(data.MediaType) switch
                    {
                        "audio/wav" => ChatMessageContentPart.CreateInputAudioPart(BinaryData.FromBytes(Convert.FromBase64String(data.Base64Data)), ChatInputAudioFormat.Wav),
                        "audio/mpeg" => ChatMessageContentPart.CreateInputAudioPart(BinaryData.FromBytes(Convert.FromBase64String(data.Base64Data)), ChatInputAudioFormat.Mp3),
                        _ => ChatMessageContentPart.CreateTextPart("[Audio attachment omitted: Chat Completions supports only WAV and MP3 audio.]"),
                    });
                    break;
                case AgentMessagePart.Data data:
                    var bytes = BinaryData.FromBytes(Convert.FromBase64String(data.Base64Data));
                    contentParts.Add(
                        IsImageMediaType(data.MediaType)
                            ? ChatMessageContentPart.CreateImagePart(bytes, data.MediaType ?? "image/*")
                            : ChatMessageContentPart.CreateFilePart(bytes, data.MediaType ?? "application/octet-stream", data.Name ?? "attachment"));
                    break;
                case AgentMessagePart.Reasoning reasoning when !string.IsNullOrWhiteSpace(reasoning.Value):
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(CreateReasoningFallbackText(reasoning.Value)));
                    break;
            }
        }

        return contentParts.Count == 0
            ? [ChatMessageContentPart.CreateTextPart(string.Empty)]
            : [.. contentParts];
    }

    private static AssistantChatMessage CreateAssistantMessage(
        IReadOnlyList<AgentMessagePart> parts,
        AgentProviderProfile? profile)
    {
        var contentParts = new List<ChatMessageContentPart>();
        var toolCalls = new List<ChatToolCall>();
        var reasoningInputFieldName = NormalizeReasoningInputFieldName(profile?.ReasoningInputFieldName);
        StringBuilder? reasoningInput = null;

        foreach (var part in parts)
        {
            switch (part)
            {
                case AgentMessagePart.Text text:
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(text.Value));
                    break;
                case AgentMessagePart.Uri uri:
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(uri.Value));
                    break;
                case AgentMessagePart.Data data:
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(data.Name ?? data.MediaType ?? "attachment"));
                    break;
                case AgentMessagePart.Reasoning reasoning when !string.IsNullOrEmpty(reasoning.Value) &&
                    reasoningInputFieldName is not null:
                    reasoningInput ??= new StringBuilder();
                    if (reasoningInput.Length > 0)
                    {
                        reasoningInput.AppendLine();
                    }

                    reasoningInput.Append(reasoning.Value);
                    break;
                case AgentMessagePart.Reasoning reasoning when !string.IsNullOrWhiteSpace(reasoning.Value):
                    contentParts.Add(ChatMessageContentPart.CreateTextPart(CreateReasoningFallbackText(reasoning.Value)));
                    break;
                case AgentMessagePart.ToolCall toolCall:
                    toolCalls.Add(
                        ChatToolCall.CreateFunctionToolCall(
                            toolCall.CallId,
                            AgentToolBridge.GetRegisteredToolName(toolCall.Name),
                            BinaryData.FromString(toolCall.Arguments.GetRawText())));
                    break;
            }
        }

        var assistantMessage = contentParts.Count == 0
            ? new AssistantChatMessage(string.Empty)
            : new AssistantChatMessage(contentParts);
        foreach (var toolCall in toolCalls)
        {
            assistantMessage.ToolCalls.Add(toolCall);
        }

        if (reasoningInputFieldName is not null && (reasoningInput is not null || toolCalls.Count > 0))
        {
            assistantMessage.Patch.Set(
                Encoding.UTF8.GetBytes($"$.{reasoningInputFieldName}"),
                CreateJsonStringValue(reasoningInput?.ToString() ?? string.Empty));
        }

        return assistantMessage;
    }

    private static BinaryData CreateJsonStringValue(string value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStringValue(value);
        }

        return BinaryData.FromBytes(stream.ToArray());
    }

    private static string CreateReasoningFallbackText(string value)
        => $"Assistant reasoning:\n{value.Trim()}";

    private static string? NormalizeReasoningInputFieldName(string? reasoningInputFieldName)
    {
        if (string.IsNullOrWhiteSpace(reasoningInputFieldName))
        {
            return null;
        }

        var normalized = reasoningInputFieldName.Trim();
        return normalized.StartsWith("$.", StringComparison.Ordinal)
            ? normalized[2..]
            : normalized;
    }

    private static ToolChatMessage CreateToolMessage(IReadOnlyList<AgentMessagePart> parts)
    {
        var toolResult = parts.OfType<AgentMessagePart.ToolResult>().FirstOrDefault();
        if (toolResult is null)
        {
            return new ToolChatMessage($"tool:{Guid.CreateVersion7()}", string.Empty);
        }

        return new ToolChatMessage(toolResult.CallId, RenderToolResult(toolResult.Result));
    }

    private static JsonElement DeserializeToolArguments(
        string arguments,
        string? toolName,
        string? toolCallId,
        AgentTurnRequest request,
        OpenAIProtocolTraceLogger? protocolTrace)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return CreateObjectElement(static writer => { });
        }

        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            var diagnostic =
                $"Malformed OpenAI chat tool-call arguments provider={request.Provider.ProviderKey} " +
                $"session={request.SessionId} run={request.RunId.Value} " +
                $"tool={FormatProtocolTraceValue(toolName)} call={FormatProtocolTraceValue(toolCallId)}";
            protocolTrace?.WriteLine(
                $"!!! {diagnostic} arguments={SanitizeProtocolTraceValue(arguments)} error={SanitizeProtocolTraceValue(ex.Message)}");
            Logger.Error(ex, diagnostic);
            throw new OpenAIChatProtocolException(
                OpenAIChatProtocolErrorCode.InvalidToolCallArguments,
                "OpenAI chat stream returned malformed tool-call arguments.",
                ex);
        }
    }

    private static AgentSessionUsage? CreateUsage(AgentTurnRequest request, string? modelId, ChatTokenUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        return AgentUsageFactory.CreateOperationUsage(
            modelId: modelId ?? request.ModelId,
            modelInfo: request.ModelInfo,
            inputTokens: usage.InputTokenCount,
            outputTokens: usage.OutputTokenCount,
            totalTokens: usage.TotalTokenCount,
            cachedInputTokens: usage.InputTokenDetails?.CachedTokenCount,
            reasoningTokens: usage.OutputTokenDetails?.ReasoningTokenCount,
            updatedAt: DateTimeOffset.UtcNow);
    }

    private static JsonElement? CreateProviderState(string? completionId)
    {
        if (string.IsNullOrWhiteSpace(completionId))
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("completionId", completionId);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static JsonElement CreateObjectElement(Action<Utf8JsonWriter> writeProperties)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static string? ExtractSummary(AgentConversationMessage message)
        => message.Parts
            .OfType<AgentMessagePart.Text>()
            .Select(static part => part.Value)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static bool TryGetReasoningDelta(
        StreamingChatCompletionUpdate update,
        IReadOnlyList<string>? reasoningFieldNames,
        StringBuilder accumulatedReasoning,
        [NotNullWhen(true)] out string? reasoningText)
    {
        ArgumentNullException.ThrowIfNull(accumulatedReasoning);

        foreach (var reasoningFieldName in EnumerateReasoningFieldNames(reasoningFieldNames))
        {
            if (!TryGetReasoningValue(update, reasoningFieldName, out var reasoningValue))
            {
                continue;
            }

            // A chunk of only a space or a newline is reasoning too: what goes back to the provider is what the model
            // wrote, byte for byte, or its cache of the previous answer stops at the first chunk left out.
            reasoningText = ComputeReasoningDelta(accumulatedReasoning, reasoningValue);
            if (!string.IsNullOrEmpty(reasoningText))
            {
                return true;
            }
        }

        reasoningText = null;
        return false;
    }

    private static IEnumerable<string> EnumerateReasoningFieldNames(IReadOnlyList<string>? reasoningFieldNames)
        => reasoningFieldNames is { Count: > 0 }
            ? reasoningFieldNames.Where(static value => !string.IsNullOrWhiteSpace(value))
            : ["reasoning_content", "reasoning"];

    private static bool TryGetReasoningValue(
        StreamingChatCompletionUpdate update,
        string reasoningFieldName,
        [NotNullWhen(true)] out string? reasoningValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasoningFieldName);

        var normalizedFieldName = reasoningFieldName.Trim();
        var jsonPath = normalizedFieldName.StartsWith("$", StringComparison.Ordinal)
            ? normalizedFieldName
            : $"$.choices[0].delta.{normalizedFieldName}";

        return update.Patch.TryGetValue(Encoding.UTF8.GetBytes(jsonPath), out reasoningValue) &&
            !string.IsNullOrEmpty(reasoningValue);
    }

    private static string? ComputeReasoningDelta(StringBuilder accumulatedReasoning, string reasoningValue)
    {
        ArgumentNullException.ThrowIfNull(accumulatedReasoning);
        ArgumentException.ThrowIfNullOrEmpty(reasoningValue);

        if (accumulatedReasoning.Length == 0)
        {
            return reasoningValue;
        }

        var currentReasoning = accumulatedReasoning.ToString();
        return reasoningValue.StartsWith(currentReasoning, StringComparison.Ordinal)
            ? reasoningValue[currentReasoning.Length..]
            : reasoningValue;
    }

    private static string MergeSystemAndDeveloperInstructions(string? systemMessage, string developerInstructions)
        => string.IsNullOrWhiteSpace(systemMessage)
            ? developerInstructions
            : $"""
               {systemMessage.Trim()}

               <developer_instructions>
               {developerInstructions}
               </developer_instructions>
               """;

    private static bool IsImageMediaType(string? mediaType)
        => mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    private static string RenderToolResult(AgentToolResult result)
        => AgentToolResultImages.RenderText(result);

    private static string FormatProtocolTraceValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? "<none>" : value.Trim();

    private static string SanitizeProtocolTraceValue(string value)
    {
        const int maxChars = 4096;
        var sanitized = value.Length <= maxChars
            ? value
            : value[..maxChars] + $"<truncated {value.Length - maxChars} chars>";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStringValue(sanitized);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static AgentTurnExecutionException CreateTurnExecutionException(Exception ex, Uri? baseUri)
    {
        if (ex is OpenAIChatProtocolException protocolException)
        {
            return new AgentTurnExecutionException(
                new AgentTurnFailure(
                    CreateOpenAIChatProtocolFailureMessage(protocolException.ErrorCode),
                    IsContextOverflow: false),
                ex);
        }

        if (GetUnknownFinishReason(ex) is { } finishReason)
        {
            var failed = finishReason.ToLowerInvariant() is "error" or "insufficient_system_resource" or "aborted";
            return new AgentTurnExecutionException(
                new AgentTurnFailure(
                    failed
                        ? $"The provider stopped the answer before its end (finish reason \"{finishReason}\")."
                        : $"The provider ended the answer with an unknown finish reason \"{finishReason}\".",
                    IsContextOverflow: false,
                    new AgentFailureInfo(failed ? AgentFailureKind.Unavailable : AgentFailureKind.Other)),
                ex);
        }

        var contextOverflow = IsContextOverflowMessage(ex.Message);
        return new AgentTurnExecutionException(
            new AgentTurnFailure(
                ex.Message,
                contextOverflow,
                contextOverflow ? new AgentFailureInfo(AgentFailureKind.Other) : OpenAIResponsesTurnExecutor.ClassifyFailure(ex, baseUri)),
            ex);
    }

    private static string CreateOpenAIChatProtocolFailureMessage(OpenAIChatProtocolErrorCode errorCode)
        => errorCode switch
        {
            OpenAIChatProtocolErrorCode.StreamCompletedWithoutAssistantContent =>
                "OpenAI chat stream completed without assistant content, refusal, reasoning, or tool calls.",
            OpenAIChatProtocolErrorCode.InvalidToolCallArguments =>
                "OpenAI chat stream returned malformed tool-call arguments.",
            OpenAIChatProtocolErrorCode.StreamEndedWithoutAnswer =>
                "OpenAI chat stream ended after its reasoning, without an answer or a tool call.",
            _ => "OpenAI chat stream did not match the expected protocol.",
        };

    private static bool IsContextOverflowMessage(string? message)
        => !string.IsNullOrWhiteSpace(message) &&
           (message.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("too many tokens", StringComparison.OrdinalIgnoreCase));

    // One request of a turn: whether its response started, and whether it streamed a draft that a retry discards.
    private sealed class StreamAttempt(string id)
    {
        public string Id { get; } = id;

        public bool Started { get; set; }

        public bool EmittedDelta { get; set; }
    }

    private sealed class StreamingToolCallState
    {
        public StringBuilder Arguments { get; } = new();

        public string? CallId { get; set; }

        public string? Name { get; set; }
    }
}

internal enum OpenAIChatProtocolErrorCode
{
    StreamCompletedWithoutAssistantContent,
    InvalidToolCallArguments,
    StreamEndedWithoutAnswer,
}

internal sealed class OpenAIChatProtocolException : InvalidOperationException
{
    public OpenAIChatProtocolException(
        OpenAIChatProtocolErrorCode errorCode,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public OpenAIChatProtocolErrorCode ErrorCode { get; }
}
