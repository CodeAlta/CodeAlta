using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Agent.Runtime;

/// <summary>
/// Represents a replayable agent-runtime conversation message.
/// </summary>
/// <param name="Role">The conversation role.</param>
/// <param name="Parts">The message parts.</param>
public sealed record AgentConversationMessage(
    AgentConversationRole Role,
    IReadOnlyList<AgentMessagePart> Parts)
{
    /// <summary>Gets whether this input was supplied by a person on an interactive host. Replayed and synthesized inputs carry no authority.</summary>
    [JsonIgnore]
    public bool IsInteractiveUserInput { get; init; }
}

/// <summary>
/// Identifies a replayable agent-runtime conversation role.
/// </summary>
public enum AgentConversationRole
{
    /// <summary>
    /// A system message.
    /// </summary>
    System,

    /// <summary>
    /// A user-authored message.
    /// </summary>
    User,

    /// <summary>
    /// An assistant-authored message.
    /// </summary>
    Assistant,

    /// <summary>
    /// A tool-result message.
    /// </summary>
    Tool,
}

/// <summary>
/// Base type for replayable agent-runtime message parts.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(AgentMessagePart.Text), "text")]
[JsonDerivedType(typeof(AgentMessagePart.Reasoning), "reasoning")]
[JsonDerivedType(typeof(AgentMessagePart.ToolCall), "toolCall")]
[JsonDerivedType(typeof(AgentMessagePart.ToolResult), "toolResult")]
[JsonDerivedType(typeof(AgentMessagePart.Uri), "uri")]
[JsonDerivedType(typeof(AgentMessagePart.Data), "data")]
public abstract record AgentMessagePart
{
    /// <summary>
    /// A plain text message part.
    /// </summary>
    /// <param name="Value">The text value.</param>
    public sealed record Text(string Value) : AgentMessagePart
    {
        /// <summary>
        /// Gets or initializes the phase of the assistant message for replay (commentary, partial_answer or
        /// final_answer), or null when the provider did not supply one.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Phase { get; init; }
    }

    /// <summary>
    /// A reasoning message part.
    /// </summary>
    /// <param name="Value">The optional visible reasoning text.</param>
    /// <param name="ProtectedData">Optional provider-protected reasoning payload.</param>
    /// <param name="Provenance">Optional provider/model identity that produced the reasoning payload.</param>
    /// <param name="SummaryParts">Optional provider reasoning-summary parts in their original order.</param>
    public sealed record Reasoning(
        string? Value,
        string? ProtectedData = null,
        AgentReasoningProvenance? Provenance = null,
        IReadOnlyList<string>? SummaryParts = null) : AgentMessagePart
    {
        /// <summary>
        /// Gets or initializes whether the provider sent the reasoning encrypted (a <c>redacted_thinking</c> block of the
        /// Anthropic Messages API): <see cref="ProtectedData"/> is its payload, which goes back the way it came. Null
        /// for any other reasoning.
        /// </summary>
        public bool? Redacted { get; init; }

        /// <summary>
        /// Gets or initializes whether the provider sent the reasoning as its own text rather than as a summary (the
        /// <c>reasoning_text</c> content of a reasoning item of the OpenAI Responses API): <see cref="Value"/> is that
        /// text, which goes back the way it came. Null for any other reasoning.
        /// </summary>
        public bool? RawText { get; init; }
    }

    /// <summary>
    /// A tool-call message part.
    /// </summary>
    /// <param name="CallId">The stable tool call identifier.</param>
    /// <param name="Name">The tool name.</param>
    /// <param name="Arguments">The tool arguments.</param>
    public sealed record ToolCall(string CallId, string Name, JsonElement Arguments) : AgentMessagePart
    {
        /// <summary>
        /// Gets or initializes whether the model sent the input as raw text (a custom tool call of the OpenAI Responses
        /// API, for a tool with an <see cref="AgentToolSpec.FreeformInput"/>): <see cref="Arguments"/> holds that text in
        /// its JSON form, and a provider that declares the tool the same way sends the call back the way it came. Null for
        /// a call with JSON arguments.
        /// </summary>
        public bool? Freeform { get; init; }

        /// <summary>Gets or initializes whether this was a native tool search, even if it found no tools.</summary>
        public bool? IsToolSearch { get; init; }

        /// <summary>Gets or initializes the namespace of a function call for providers that replay it.</summary>
        public string? ToolNamespace { get; init; }
    }

    /// <summary>
    /// A tool-result message part.
    /// </summary>
    /// <param name="CallId">The stable tool call identifier.</param>
    /// <param name="Result">The structured tool result.</param>
    public sealed record ToolResult(string CallId, AgentToolResult Result) : AgentMessagePart;

    /// <summary>
    /// A URI-backed content part.
    /// </summary>
    /// <param name="Value">The URI value.</param>
    /// <param name="MediaType">The optional media type.</param>
    /// <param name="Name">The optional display name.</param>
    public sealed record Uri(string Value, string? MediaType = null, string? Name = null) : AgentMessagePart;

    /// <summary>
    /// An inline data content part.
    /// </summary>
    /// <param name="Base64Data">The base64-encoded payload.</param>
    /// <param name="MediaType">The media type.</param>
    /// <param name="Name">The optional display name.</param>
    public sealed record Data(string Base64Data, string MediaType, string? Name = null) : AgentMessagePart;
}
