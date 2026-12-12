using System.Text.Json;
using CodeAlta.Agent.Runtime.Compaction;

namespace CodeAlta.Agent.Runtime;

/// <summary>
/// Describes a configured agent-runtime provider.
/// </summary>
public sealed record ModelProviderRuntimeDescriptor
{
    /// <summary>
    /// Gets or initializes the protocol family.
    /// </summary>
    public required string ProtocolFamily { get; init; }

    /// <summary>
    /// Gets or initializes the stable provider key.
    /// </summary>
    public required string ProviderKey { get; init; }

    /// <summary>
    /// Gets or initializes the display name.
    /// </summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// Gets or initializes the transport kind.
    /// </summary>
    public required AgentTransportKind TransportKind { get; init; }

    /// <summary>
    /// Gets or initializes the base URI when applicable.
    /// </summary>
    public Uri? BaseUri { get; init; }

    /// <summary>
    /// Gets or initializes whether this is the default provider for its provider runtime.
    /// </summary>
    public bool IsDefault { get; init; }

    /// <summary>
    /// Gets or initializes the provider capability profile.
    /// </summary>
    public AgentProviderProfile? Profile { get; init; }

    /// <summary>
    /// Gets or initializes normalized compaction settings for the provider.
    /// </summary>
    public AgentCompactionSettings? Compaction { get; init; }

    /// <summary>
    /// Gets or initializes non-secret provider metadata.
    /// </summary>
    public JsonElement? Metadata { get; init; }
}

/// <summary>
/// Identifies the provider transport family.
/// </summary>
public enum AgentTransportKind
{
    /// <summary>
    /// OpenAI-compatible Chat/Completions.
    /// </summary>
    OpenAIChatCompletions,

    /// <summary>
    /// OpenAI Responses.
    /// </summary>
    OpenAIResponses,

    /// <summary>
    /// Anthropic Messages.
    /// </summary>
    AnthropicMessages,

    /// <summary>
    /// Google Gemini Developer API.
    /// </summary>
    GoogleGeminiApi,

    /// <summary>
    /// Google Vertex AI.
    /// </summary>
    GoogleVertexAI,

    /// <summary>
    /// Mistral chat completions.
    /// </summary>
    MistralChat,

    /// <summary>
    /// The Claude Code CLI, driven over its stream-json input and output.
    /// </summary>
    ClaudeCodeCli,

    /// <summary>
    /// An agent driven over the Agent Client Protocol (ACP), which runs its own loop and tools.
    /// </summary>
    AgentClientProtocol,
}

/// <summary>
/// Captures compatibility features for a configured provider.
/// </summary>
public sealed record AgentProviderProfile
{
    /// <summary>
    /// Gets or initializes whether the provider supports a developer role.
    /// </summary>
    public bool SupportsDeveloperRole { get; init; } = true;

    /// <summary>
    /// Gets or initializes whether the provider supports the store parameter.
    /// </summary>
    public bool SupportsStore { get; init; }

    /// <summary>Gets or initializes whether this transport accepts audio for models that advertise audio input.</summary>
    public bool SupportsAudioInput { get; init; }

    /// <summary>
    /// Gets or initializes whether the provider supports reasoning-effort controls.
    /// </summary>
    public bool SupportsReasoningEffort { get; init; }

    /// <summary>
    /// Gets or initializes the permission modes a session of the provider can be given, empty when the provider has
    /// none (<see cref="AgentTurnRequest.PermissionMode"/>).
    /// </summary>
    public IReadOnlyList<string> PermissionModes { get; init; } = [];

    /// <summary>
    /// Gets or initializes whether the provider supports parallel tool-call controls.
    /// </summary>
    public bool SupportsParallelToolCalls { get; init; } = true;

    /// <summary>
    /// Gets or initializes whether usage can appear during streaming.
    /// </summary>
    public bool StreamsUsage { get; init; }

    /// <summary>
    /// Gets or initializes the max-token field name.
    /// </summary>
    public string MaxTokensFieldName { get; init; } = "max_completion_tokens";

    /// <summary>
    /// Gets or initializes the reasoning field names in priority order.
    /// </summary>
    public IReadOnlyList<string> ReasoningFieldNames { get; init; } = [];

    /// <summary>
    /// Gets or initializes the assistant-message field name used to replay reasoning content back to the provider.
    /// </summary>
    public string? ReasoningInputFieldName { get; init; }

    /// <summary>
    /// Gets or initializes whether tool results require a synthetic assistant turn before the next user turn.
    /// </summary>
    public bool RequiresAssistantAfterToolResult { get; init; }

    /// <summary>
    /// Gets or initializes whether tool results require the tool name field.
    /// </summary>
    public bool RequiresToolResultName { get; init; }

    /// <summary>
    /// Gets or initializes whether a tool result can carry an image. When false, the images of tool results are
    /// attached to a user message that follows them. Null lets the transport decide: the vendor's own endpoint
    /// takes images in tool results, any other endpoint gets the user message.
    /// </summary>
    public bool? SupportsToolResultImages { get; init; }

    /// <summary>
    /// Gets or initializes whether a request can carry prompt-cache markers (<c>cache_control</c> of the Anthropic
    /// Messages protocol). When false, no marker is sent and the endpoint caches nothing of the prompt. Null lets
    /// the transport decide: Anthropic Messages requests carry them.
    /// </summary>
    public bool? SupportsCacheControl { get; init; }

    /// <summary>
    /// Gets or initializes whether a request can carry deferred tools (<c>defer_loading</c> of the Anthropic Messages
    /// protocol, with <c>tool_reference</c> blocks in tool results): their definitions are out of the model's context until
    /// it loads them. Null lets the transport decide: the Claude API defers tools for Claude 4.5 models and later
    /// (<see cref="AgentToolDeferral.IsSupported"/>).
    /// </summary>
    public bool? SupportsToolDeferral { get; init; }

    /// <summary>
    /// Gets or initializes whether the provider preserves thought signatures.
    /// </summary>
    public bool SupportsThoughtSignatures { get; init; }

    /// <summary>
    /// Gets or initializes whether the provider supports strict tool schemas.
    /// </summary>
    public bool SupportsStrictTools { get; init; }

    /// <summary>
    /// Gets or initializes whether a Chat Completions tool schema can give a value several types in one <c>type</c> array,
    /// such as <c>["string", "array"]</c>. When false, such a value is sent as an <c>anyOf</c> of one schema per type,
    /// for an endpoint whose schemas have a single type (Gemini behind GitHub Copilot); a single type that may be null
    /// stays as it is.
    /// </summary>
    public bool SupportsToolSchemaTypeUnions { get; init; } = true;

    /// <summary>
    /// Gets or initializes the provider-specific thinking/reasoning format name, when applicable.
    /// </summary>
    public string? ThinkingFormat { get; init; }

    /// <summary>
    /// Gets or initializes additional provider-specific flags.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Flags { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>
    /// Gets or initializes per-tool availability overrides for the local built-in tool set.
    /// </summary>
    /// <remarks>
    /// Use this to explicitly enable or disable named built-in tools for a provider when the
    /// default provider-based policy is not sufficient.
    /// </remarks>
    public IReadOnlyDictionary<string, bool>? BuiltInToolOverrides { get; init; }
}
