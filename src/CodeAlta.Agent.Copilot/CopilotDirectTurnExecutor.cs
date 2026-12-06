#pragma warning disable OPENAI001
#pragma warning disable SCME0001 // The request patch of the OpenAI SDK is how a field it has no property for is sent.

using System.ClientModel;
using System.Collections.Concurrent;
using CodeAlta.Agent.Anthropic;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.OpenAI;
using OpenAI.Responses;
using XenoAtom.Logging;

namespace CodeAlta.Agent.Copilot;

internal sealed class CopilotDirectTurnExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.Copilot");

    private static readonly AgentProviderProfile OpenAIChatProfile = new()
    {
        SupportsDeveloperRole = false,
        SupportsReasoningEffort = false,
        SupportsStore = false,
        StreamsUsage = true,
        MaxTokensFieldName = "max_completion_tokens",
        ReasoningFieldNames = ["reasoning_text", "reasoning_content", "reasoning"],
        ReasoningInputFieldName = "reasoning_opaque",
    };

    private static readonly AgentProviderProfile OpenAIResponsesProfile = new()
    {
        SupportsDeveloperRole = true,
        SupportsReasoningEffort = true,
        SupportsStore = false,
        StreamsUsage = true,
        MaxTokensFieldName = "max_output_tokens",
        ReasoningFieldNames = ["reasoning"],
    };

    private static readonly AgentProviderProfile AnthropicMessagesProfile = new()
    {
        SupportsDeveloperRole = false,
        StreamsUsage = true,
        SupportsThoughtSignatures = true,
    };

    private readonly CopilotDirectProviderOptions _provider;
    private readonly HttpClient _httpClient;
    private readonly CopilotDirectAuthManager _authManager;
    private readonly CopilotModelDiscoveryClient _modelDiscovery;
    // The models the endpoint rejected an effort for: they are sent none for as long as the provider runs.
    private readonly ConcurrentDictionary<string, byte> _modelsWithoutReasoningEffort = new(StringComparer.OrdinalIgnoreCase);
    // The thinking of Claude models the endpoint refused to verify, sent as text for as long as the provider runs.
    private readonly AgentRefusedReasoning _refusedReasoning = new();

    public CopilotDirectTurnExecutor(CopilotDirectProviderOptions provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        var services = provider.SharedServices ?? new CopilotDirectProviderServices(provider, provider.HttpClient ?? new HttpClient());
        _httpClient = services.HttpClient;
        _authManager = services.AuthManager;
        _modelDiscovery = new CopilotModelDiscoveryClient(provider, _authManager, _httpClient);
    }

    public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
        ModelProviderRuntimeDescriptor provider,
        CancellationToken cancellationToken = default)
        => _modelDiscovery.ListModelsAsync(provider, cancellationToken);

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

        var endpointKind = CopilotEndpointDispatcher.Resolve(request.ModelInfo);
        try
        {
            return await ExecuteTurnCoreAsync(request, endpointKind, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ShouldRefreshCredential(ex))
        {
            await _authManager.ForceRefreshAsync(cancellationToken).ConfigureAwait(false);
            return await ExecuteTurnCoreAsync(request, endpointKind, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AgentTurnResponse> ExecuteTurnCoreAsync(
        AgentTurnRequest request,
        CopilotEndpointKind endpointKind,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        var credential = await _authManager.GetCredentialAsync(cancellationToken).ConfigureAwait(false);
        var modelId = request.ModelId ?? request.ModelInfo?.Id;
        // The efforts the catalog lists for a model are all it has (the endpoint rejects any other one), and a model
        // the endpoint rejected an effort for has none.
        if (HasReasoningEffort(request) &&
            (request.ModelInfo?.SupportedReasoningEfforts is { } listed && !listed.Contains(request.ReasoningEffort!.Value) ||
             modelId is not null && _modelsWithoutReasoningEffort.ContainsKey(modelId)))
        {
            request = request with { ReasoningEffort = null };
        }

        try
        {
            return await ExecuteEndpointAsync(request, credential, endpointKind, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (HasReasoningEffort(request) && modelId is not null && IsRejectedReasoningEffort(ex))
        {
            // A model the catalog says nothing of may have no effort: the endpoint rejects the request before it answers.
            // The model is sent none from now on.
            _modelsWithoutReasoningEffort.TryAdd(modelId, 0);
            Logger.Info($"GitHub Copilot rejected the reasoning effort of a model; sending it none provider={_provider.ProviderKey} model={modelId} effort={request.ReasoningEffort}");
            return await ExecuteEndpointAsync(request with { ReasoningEffort = null }, credential, endpointKind, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AgentTurnResponse> ExecuteEndpointAsync(
        AgentTurnRequest request,
        CopilotDirectCredential credential,
        CopilotEndpointKind endpointKind,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        return endpointKind switch
        {
            CopilotEndpointKind.Responses => await ExecuteOpenAIResponsesAsync(request, credential, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false),
            CopilotEndpointKind.AnthropicMessages => await ExecuteAnthropicMessagesAsync(request, credential, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false),
            _ => await ExecuteOpenAIChatAsync(request, credential, onUpdate, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<AgentTurnResponse> ExecuteOpenAIChatAsync(
        AgentTurnRequest request,
        CopilotDirectCredential credential,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        CancellationToken cancellationToken)
    {
        var profile = _provider.Profile ?? CreateOpenAIChatProfile(request.ModelInfo);
        if (profile.SupportsToolSchemaTypeUnions && IsModelOfFamily(request, "gemini"))
        {
            // Copilot refuses a Gemini request whose tool schema gives a value several types, such as the path of grep
            // (["string", "array"]): HTTP 400 invalid_request_body. The schema of Gemini has a single type.
            profile = profile with { SupportsToolSchemaTypeUnions = false };
        }

        var usage = new CopilotRequestUsage();
        var provider = CreateOpenAIProviderOptions(credential, request, profile, usage);
        var executor = new OpenAIChatTurnExecutor(provider);
        var response = await executor.ExecuteTurnAsync(
            CreateDelegatedRequest(request, credential, "openai-chat", AgentTransportKind.OpenAIChatCompletions, profile),
            onUpdate,
            cancellationToken).ConfigureAwait(false);
        return usage.Apply(response);
    }

    private static AgentProviderProfile CreateOpenAIChatProfile(AgentModelInfo? modelInfo)
        => OpenAIChatProfile with
        {
            SupportsReasoningEffort = modelInfo?.SupportedReasoningEfforts is { Count: > 0 },
        };

    private static bool IsModelOfFamily(AgentTurnRequest request, string family)
        => (request.ModelId ?? request.ModelInfo?.Id)?.StartsWith(family, StringComparison.OrdinalIgnoreCase) == true ||
           request.ModelInfo?.Capabilities?.TryGetValue("family", out var modelFamily) == true &&
           modelFamily?.ToString()?.StartsWith(family, StringComparison.OrdinalIgnoreCase) == true;

    private async Task<AgentTurnResponse> ExecuteOpenAIResponsesAsync(
        AgentTurnRequest request,
        CopilotDirectCredential credential,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        var profile = _provider.Profile ?? OpenAIResponsesProfile;
        var usage = new CopilotRequestUsage();
        var provider = CreateOpenAIProviderOptions(credential, request, profile, usage);
        await using var executor = new OpenAIResponsesTurnExecutor(provider);
        var response = await executor.ExecuteTurnAsync(
            CreateDelegatedRequest(request, credential, "openai-responses", AgentTransportKind.OpenAIResponses, profile),
            onUpdate,
            onSessionUpdate,
            cancellationToken).ConfigureAwait(false);
        return usage.Apply(response);
    }

    private async Task<AgentTurnResponse> ExecuteAnthropicMessagesAsync(
        AgentTurnRequest request,
        CopilotDirectCredential credential,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        var usage = new CopilotRequestUsage();
        var provider = new AnthropicProviderOptions
        {
            ProviderKey = _provider.ProviderKey,
            DisplayName = _provider.DisplayName,
            AuthToken = credential.Token,
            BaseUri = credential.BaseUri,
            HttpClient = _httpClient,
            HttpHandlerFactory = () => new CopilotAnthropicSseHandler(usage),
            IsDefault = _provider.IsDefault,
            Profile = _provider.Profile ?? AnthropicMessagesProfile,
            Compaction = _provider.Compaction,
            ModelOverrides = _provider.ModelOverrides,
            ExtraHeaders = CreateAnthropicHeaders(request),
            RefusedReasoning = _refusedReasoning,
        };
        var executor = AnthropicModelProviderRuntime.CreateTurnExecutor(provider);
        var response = await executor.ExecuteTurnAsync(
            CreateDelegatedRequest(request, credential, "anthropic-messages", AgentTransportKind.AnthropicMessages, _provider.Profile ?? AnthropicMessagesProfile),
            onUpdate,
            onSessionUpdate,
            cancellationToken).ConfigureAwait(false);
        return usage.Apply(response);
    }

    private OpenAIProviderOptions CreateOpenAIProviderOptions(
        CopilotDirectCredential credential,
        AgentTurnRequest request,
        AgentProviderProfile profile,
        CopilotRequestUsage usage)
        => new()
        {
            ProviderKey = _provider.ProviderKey,
            DisplayName = _provider.DisplayName,
            ApiKey = credential.Token,
            BaseUri = credential.BaseUri,
            HttpClient = _httpClient,
            IsDefault = _provider.IsDefault,
            Profile = profile,
            Compaction = _provider.Compaction,
            ModelOverrides = _provider.ModelOverrides,
            ProtocolTracing = _provider.ProtocolTraceEnabled
                ? new OpenAIProtocolTraceOptions { Enabled = true, StateRootPath = _provider.StateRootPath }
                : null,
            ResponsesRequestCustomizer = ConfigureOpenAIResponsesRequest,
            ResponseStreamObserver = stream => new CopilotUsageSseStream(stream, usage),
            ExtraHeaders = CreateCopilotTurnHeaders(request, anthropicMessages: false),
        };

    private static void ConfigureOpenAIResponsesRequest(OpenAIResponsesRequestCustomizationContext context)
    {
        // Nothing of the conversation is kept by the endpoint: every request carries it whole.
        context.Options.StoredOutputEnabled = false;
        // The key keeps the requests of a session on the cache that holds its prefix. Without it the endpoint routes
        // by the start of the prompt, which every session of CodeAlta shares.
        // A session that was forked gives the key of the session it comes from.
        context.Options.Patch.Set("$.prompt_cache_key"u8, context.Request.PromptCacheKey ?? context.Request.SessionId);
        ConfigureOpenAIResponsesReasoning(context);
    }

    private static void ConfigureOpenAIResponsesReasoning(OpenAIResponsesRequestCustomizationContext context)
    {
        var reasoningOptions = context.Options.ReasoningOptions;
        if (reasoningOptions is null)
        {
            return;
        }

        if (reasoningOptions.ReasoningEffortLevel is not null)
        {
            // Copilot's Responses endpoint only streams user-visible reasoning when the
            // request opts into summaries. Use the same conservative summary setting as
            // other Copilot API clients and request encrypted reasoning for local replay.
            reasoningOptions.ReasoningSummaryVerbosity = ResponseReasoningSummaryVerbosity.Auto;
            if (!context.Options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent))
            {
                context.Options.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
            }
        }
        else
        {
            context.Options.ReasoningOptions = null;
        }
    }

    private static IReadOnlyDictionary<string, string> CreateAnthropicHeaders(AgentTurnRequest request)
        => CreateCopilotTurnHeaders(request, anthropicMessages: true);

    private static IReadOnlyDictionary<string, string> CreateCopilotTurnHeaders(AgentTurnRequest request, bool anthropicMessages)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = "CodeAlta/1.0",
            ["Editor-Version"] = "CodeAlta/1.0",
            ["Editor-Plugin-Version"] = "codealta/1.0",
            ["Copilot-Integration-Id"] = "vscode-chat",
            ["Openai-Intent"] = "conversation-edits",
            ["X-Initiator"] = IsAgentInitiated(request) ? "agent" : "user",
        };
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            // The requests of one conversation, as the Copilot clients name them.
            headers["X-Interaction-Id"] = request.SessionId;
        }

        if (anthropicMessages)
        {
            headers["anthropic-beta"] = "interleaved-thinking-2025-05-14";
        }

        if (HasVisionInput(request))
        {
            headers["Copilot-Vision-Request"] = "true";
        }

        return headers;
    }

    private static AgentTurnRequest CreateDelegatedRequest(
        AgentTurnRequest request,
        CopilotDirectCredential credential,
        string protocolFamily,
        AgentTransportKind transportKind,
        AgentProviderProfile profile)
    {
        var provider = request.Provider with
        {
            ProtocolFamily = protocolFamily,
            TransportKind = transportKind,
            BaseUri = credential.BaseUri,
            Profile = profile,
        };
        // Every endpoint of Copilot refuses the same parts of a tool schema.
        return request with { Provider = provider, Tools = CopilotToolSchemas.Normalize(request.Tools, IsModelOfFamily(request, "gpt-4")) };
    }

    private static bool ShouldRefreshCredential(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ClientResultException { Status: 401 })
            {
                return true;
            }

            if (current is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized })
            {
                return true;
            }

            var typeName = current.GetType().Name;
            if (typeName.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReasoningEffort(AgentTurnRequest request)
        => request.ReasoningEffort is { } effort && effort != AgentReasoningEffort.None;

    // {"error":{"message":"output_config.effort \"high\" was provided, but model claude-haiku-4.5 does not support
    // reasoning effort","code":"invalid_reasoning_effort"}}
    private static bool IsRejectedReasoningEffort(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("invalid_reasoning_effort", StringComparison.Ordinal) ||
                current.Data[AgentErrorData.Payload] is string payload && payload.Contains("invalid_reasoning_effort", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAgentInitiated(AgentTurnRequest request)
        => request.Conversation.LastOrDefault()?.Role != AgentConversationRole.User;

    private static bool HasVisionInput(AgentTurnRequest request)
        => request.Conversation.SelectMany(static message => message.Parts).Any(static part => part switch
        {
            AgentMessagePart.Uri uri => IsImageMediaType(uri.MediaType),
            AgentMessagePart.Data data => IsImageMediaType(data.MediaType),
            AgentMessagePart.ToolResult toolResult => toolResult.Result.Items.Any(static item => item is AgentToolResultItem.Image),
            _ => false,
        });

    private static bool IsImageMediaType(string? mediaType)
        => mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
}
