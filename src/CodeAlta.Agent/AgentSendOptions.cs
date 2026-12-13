namespace CodeAlta.Agent;

/// <summary>
/// Options for starting a new run in a session.
/// </summary>
public sealed class AgentSendOptions
{
    /// <summary>
    /// Gets or initializes the input to send.
    /// </summary>
    public required AgentInput Input { get; init; }

    /// <summary>
    /// Gets the optional ask identifier associated with this user prompt.
    /// </summary>
    public string? AskId { get; init; }

    /// <summary>
    /// Gets the session of the agent that sends this prompt: a parent that gives work to a sub-agent, or a peer.
    /// Null for a prompt of a person or of the host. It is recorded with the user message, and changes nothing
    /// of what the model receives.
    /// </summary>
    public string? SourceSessionId { get; init; }

    /// <summary>
    /// Gets the provenance of a prompt the host sends, nobody having typed it: one of <see cref="AgentPromptProvenance"/>
    /// or another well-formed identifier. Null for a prompt the user typed. It is recorded with the user message, so the
    /// timeline does not show the message as the user's, and changes nothing of what the model receives.
    /// </summary>
    public string? Provenance { get; init; }

    /// <summary>
    /// Gets a value indicating whether the prompt was submitted by a non-interactive external caller (such as a CLI
    /// script or MCP client without <c>OnBehalfOfUser</c>) rather than a person interacting directly, without changing
    /// its timeline provenance badge.
    /// </summary>
    public bool IsNonHumanCaller { get; init; }

    /// <summary>Whether a client relayed this input on the user's behalf rather than the local composer.</summary>
    public bool IsRelayed { get; init; }

    /// <summary>
    /// Gets or initializes an optional permission callback for this send.
    /// </summary>
    /// <remarks>
    /// The in-process <see cref="Runtime.AgentSession"/> uses this callback when constructing this
    /// send's built-in tools, falling back to <see cref="AgentSessionCreateOptions.OnPermissionRequest"/>
    /// when null. Custom tool definitions and user-input handling are unchanged. Other provider session
    /// implementations must explicitly support this option; setting it does not replace their existing
    /// session-level callback automatically. This option selects a callback only: it provides no automatic
    /// lifecycle cancellation, approval, stale-callback rejection, or recovery. Retained tool definitions
    /// retain their selected callback after the send returns.
    /// </remarks>
    public AgentPermissionRequestHandler? OnPermissionRequest { get; init; }

    /// <summary>Gets the optional user-input callback selected when constructing this send's built-in tools.</summary>
    /// <remarks>Null falls back to the session callback. Retained tools retain this selection; custom
    /// tools are unchanged. Other providers must explicitly support this option and the run lifecycle.
    /// Selection alone confers no authority, cancellation or recovery guarantee.</remarks>
    public AgentUserInputRequestHandler? OnUserInputRequest { get; init; }

    /// <summary>
    /// Gets the optional handler asked when the conversation this send continues is held by another process (the same
    /// conversation open in an editor or a terminal). Null falls back to
    /// <see cref="AgentSessionCreateOptions.OnConversationHeld"/>; without either the run fails with a message that
    /// says how to go on. Only providers that keep a conversation outside the session ask it.
    /// </summary>
    public AgentConversationHeldHandler? OnConversationHeld { get; init; }

    /// <summary>
    /// Gets the optional interactive question handler for providers that request structured user input while a turn
    /// runs (such as ACP <c>elicitation/create</c>). Null falls back to
    /// <see cref="AgentSessionCreateOptions.OnInteractiveAsk"/>.
    /// </summary>
    public AgentInteractiveAskHandler? OnInteractiveAsk { get; init; }

    /// <summary>Gets explicit activation of the user-input built-in for this send; defaults to false.</summary>
    /// <remarks>Requires a selected callback and respects provider profile opt-out. Neither callback presence
    /// nor a profile override activates the tool. Other providers must explicitly support this option.</remarks>
    public bool EnableUserInputTool { get; init; }

    /// <summary>Gets or initializes the optional authoritative lifecycle observer for this send.</summary>
    /// <remarks>The in-process session awaits this observer outside state gates before permission-capable
    /// work and during closing before source release. Other providers must explicitly support it; an ignored
    /// option supplies no run binding or cancellation guarantee. It never grants permission automatically.</remarks>
    public AgentRunLifecycle? RunLifecycle { get; init; }

    /// <summary>Gets additional tools used only by this send, empty by default.</summary>
    /// <remarks>The in-process session rejects collisions with actual registered tool aliases.
    /// Session tools are not replaced. Other session implementations must explicitly support this
    /// option. Tool handlers must enforce their own lifetime; this option confers no authority.</remarks>
    public IReadOnlyList<AgentToolDefinition>? AdditionalTools { get; init; }

    /// <summary>
    /// Gets an optional model identifier override applied only to the run started by this send.
    /// The session's own persisted model is never changed.
    /// </summary>
    public string? ModelOverride { get; init; }

    /// <summary>
    /// Gets an optional reasoning effort override applied only to the run started by this send when
    /// <see cref="HasReasoningEffortOverride"/> is <see langword="true"/> (or when non-null).
    /// The session's own persisted reasoning effort is never changed.
    /// </summary>
    public AgentReasoningEffort? ReasoningEffortOverride { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ReasoningEffortOverride"/> explicitly replaces the session's
    /// reasoning effort for this run, including clearing it to <see langword="null"/> for models without reasoning.
    /// </summary>
    public bool HasReasoningEffortOverride { get; init; }

    /// <summary>
    /// Gets an optional context window size override (in input tokens) applied only to the run started by this send
    /// (for example when a skill requests a <c>[1m]</c> context model).
    /// </summary>
    public long? ContextSizeOverride { get; init; }

    /// <summary>
    /// Gets a value indicating whether the run shows a turn the provider started by itself
    /// (<see cref="IAgentProviderInitiatedRuns"/>). The input is recorded as the message of the run and says what
    /// started the turn; the provider is not sent it.
    /// </summary>
    internal bool IsProviderInitiated { get; init; }

    /// <summary>Copies these options with another input: the same callbacks, tools and identity of the run.</summary>
    /// <param name="input">The input of the copy.</param>
    /// <returns>The copy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is null.</exception>
    public AgentSendOptions WithInput(AgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new AgentSendOptions
        {
            Input = input,
            AskId = AskId,
            SourceSessionId = SourceSessionId,
            Provenance = Provenance,
            OnPermissionRequest = OnPermissionRequest,
            OnUserInputRequest = OnUserInputRequest,
            OnConversationHeld = OnConversationHeld,
            OnInteractiveAsk = OnInteractiveAsk,
            EnableUserInputTool = EnableUserInputTool,
            RunLifecycle = RunLifecycle,
            AdditionalTools = AdditionalTools,
            ModelOverride = ModelOverride,
            ReasoningEffortOverride = ReasoningEffortOverride,
            HasReasoningEffortOverride = HasReasoningEffortOverride,
            ContextSizeOverride = ContextSizeOverride,
            IsProviderInitiated = IsProviderInitiated,
            IsNonHumanCaller = IsNonHumanCaller,
            IsRelayed = IsRelayed,
        };
    }
}
