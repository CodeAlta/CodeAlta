using System.Text.Json.Serialization;
using Tomlyn.Model;

namespace CodeAlta.Catalog;

/// <summary>
/// Represents a configurable compatibility profile override for a provider.
/// </summary>
public sealed class CodeAltaProviderProfileDocument
{
    /// <summary>
    /// Gets or sets whether the provider supports the developer role.
    /// </summary>
    [JsonPropertyName("supports_developer_role")]
    public bool? SupportsDeveloperRole { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports the store flag.
    /// </summary>
    [JsonPropertyName("supports_store")]
    public bool? SupportsStore { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports reasoning effort.
    /// </summary>
    [JsonPropertyName("supports_reasoning_effort")]
    public bool? SupportsReasoningEffort { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports parallel tool-call controls.
    /// </summary>
    [JsonPropertyName("supports_parallel_tool_calls")]
    public bool? SupportsParallelToolCalls { get; set; }

    /// <summary>
    /// Gets or sets whether the provider streams usage information.
    /// </summary>
    [JsonPropertyName("streams_usage")]
    public bool? StreamsUsage { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports thought signatures.
    /// </summary>
    [JsonPropertyName("supports_thought_signatures")]
    public bool? SupportsThoughtSignatures { get; set; }

    /// <summary>
    /// Gets or sets whether tool result messages require a tool name field.
    /// </summary>
    [JsonPropertyName("requires_tool_result_name")]
    public bool? RequiresToolResultName { get; set; }

    /// <summary>
    /// Gets or sets whether tool results require a synthetic assistant turn before the next user turn.
    /// </summary>
    [JsonPropertyName("requires_assistant_after_tool_result")]
    public bool? RequiresAssistantAfterToolResult { get; set; }

    /// <summary>
    /// Gets or sets whether a tool result can carry an image; when false, images follow in a user message.
    /// </summary>
    [JsonPropertyName("supports_tool_result_images")]
    public bool? SupportsToolResultImages { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports cache-control metadata.
    /// </summary>
    [JsonPropertyName("supports_cache_control")]
    public bool? SupportsCacheControl { get; set; }

    /// <summary>
    /// Gets or sets whether the provider takes deferred tools (<c>defer_loading</c> and <c>tool_reference</c>).
    /// </summary>
    [JsonPropertyName("supports_tool_deferral")]
    public bool? SupportsToolDeferral { get; set; }

    /// <summary>
    /// Gets or sets whether the provider supports strict tool schemas.
    /// </summary>
    [JsonPropertyName("supports_strict_tools")]
    public bool? SupportsStrictTools { get; set; }

    /// <summary>
    /// Gets or sets the provider-specific thinking/reasoning format name.
    /// </summary>
    [JsonPropertyName("thinking_format")]
    public string? ThinkingFormat { get; set; }

    /// <summary>
    /// Gets or sets the provider-specific max-tokens field name.
    /// </summary>
    [JsonPropertyName("max_tokens_field_name")]
    public string? MaxTokensFieldName { get; set; }

    /// <summary>
    /// Gets or sets the provider-specific reasoning field names.
    /// </summary>
    [JsonPropertyName("reasoning_field_names")]
    public List<string>? ReasoningFieldNames { get; set; }

    /// <summary>
    /// Gets or sets the provider-specific assistant-message field used to replay reasoning content.
    /// </summary>
    [JsonPropertyName("reasoning_input_field_name")]
    public string? ReasoningInputFieldName { get; set; }
}

/// <summary>
/// Represents configurable provider compaction settings.
/// </summary>
public sealed class CodeAltaProviderCompactionDocument
{
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("ratio")]
    public double? Ratio { get; set; }

    [JsonPropertyName("summary_output_ratio")]
    public double? SummaryOutputRatio { get; set; }

    [JsonPropertyName("post_compaction_target_ratio")]
    public double? PostCompactionTargetRatio { get; set; }

    [JsonPropertyName("summary_share_of_target")]
    public double? SummaryShareOfTarget { get; set; }

    [JsonPropertyName("file_context_share_of_summary_target")]
    public double? FileContextShareOfSummaryTarget { get; set; }

    [JsonPropertyName("keep_last_user_message")]
    public bool? KeepLastUserMessage { get; set; }

    [JsonPropertyName("allow_split_turn")]
    public bool? AllowSplitTurn { get; set; }
}

/// <summary>
/// Represents one configurable provider model metadata override.
/// </summary>
public sealed class CodeAltaProviderModelOverrideDocument
{
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("context_window")]
    public long? ContextWindow { get; set; }

    [JsonPropertyName("input_token_limit")]
    public long? InputTokenLimit { get; set; }

    [JsonPropertyName("output_token_limit")]
    public long? OutputTokenLimit { get; set; }

    [JsonPropertyName("max_tokens")]
    public long? MaxTokens { get; set; }

    [JsonPropertyName("supports_reasoning")]
    public bool? SupportsReasoning { get; set; }

    [JsonPropertyName("supports_tool_call")]
    public bool? SupportsToolCall { get; set; }

    [JsonPropertyName("supports_attachments")]
    public bool? SupportsAttachments { get; set; }

    [JsonPropertyName("supports_structured_output")]
    public bool? SupportsStructuredOutput { get; set; }

    /// <summary>
    /// Gets or sets the sandbox of the sessions on this model: the name of a sandbox profile, or <c>off</c>; null
    /// for the one of its provider.
    /// </summary>
    [JsonPropertyName("sandbox")]
    public string? Sandbox { get; set; }

    /// <summary>
    /// Gets or sets the mode of Code Mode of the sessions on this model (<c>off</c>, <c>on</c> or <c>only</c>); null
    /// for the one of its provider (<see cref="CodeModeScopes"/>).
    /// </summary>
    [JsonPropertyName("code_mode")]
    public string? CodeMode { get; set; }
}

/// <summary>
/// Represents request-level provider customization.
/// </summary>
public sealed class CodeAltaProviderRequestDocument
{
    /// <summary>
    /// Gets or sets static HTTP headers added to provider requests.
    /// </summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Gets or sets default/content headers to remove before user headers are applied.
    /// Required authentication headers cannot be removed.
    /// </summary>
    [JsonPropertyName("remove_headers")]
    public List<string>? RemoveHeaders { get; set; }

    /// <summary>
    /// Gets or sets provider-specific OpenAI-compatible request-body fields.
    /// Existing top-level <c>extra_body</c> values take precedence over these values.
    /// </summary>
    [JsonPropertyName("extra_body")]
    public TomlTable? ExtraBody { get; set; }

    /// <summary>
    /// Gets or sets default/content OpenAI-compatible request-body fields to remove before user fields are applied.
    /// </summary>
    [JsonPropertyName("remove_extra_body")]
    public List<string>? RemoveExtraBody { get; set; }
}

/// <summary>
/// Represents one configured provider model request override.
/// </summary>
public sealed class CodeAltaProviderModelRequestDocument
{
    /// <summary>
    /// Gets or sets static HTTP headers added to requests for this model.
    /// </summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// Gets or sets default/provider headers to remove before this model's headers are applied.
    /// Required authentication headers cannot be removed.
    /// </summary>
    [JsonPropertyName("remove_headers")]
    public List<string>? RemoveHeaders { get; set; }

    /// <summary>
    /// Gets or sets OpenAI-compatible request-body fields added to requests for this model.
    /// </summary>
    [JsonPropertyName("extra_body")]
    public TomlTable? ExtraBody { get; set; }

    /// <summary>
    /// Gets or sets provider/default request-body fields to remove before this model's fields are applied.
    /// </summary>
    [JsonPropertyName("remove_extra_body")]
    public List<string>? RemoveExtraBody { get; set; }
}

/// <summary>
/// Represents one configured provider.
/// </summary>
public sealed class CodeAltaProviderDocument
{
    /// <summary>
    /// The default enabled value.
    /// </summary>
    public const bool DefaultEnabled = true;

    /// <summary>
    /// Gets or sets the normalized provider key.
    /// </summary>
    [JsonIgnore]
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether the provider registration is enabled.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>
    /// Gets or sets the user-facing provider display name.
    /// </summary>
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    /// <summary>
    /// Gets or sets the icon the provider is shown with, the id of a brand logo such as <c>mistral</c> or the
    /// name of a general icon such as <c>rocket</c>; null for the
    /// icon that goes with its key and type. A frontend shows its own fallback for an id it does not know.
    /// </summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// Gets or sets the color the icon of the provider is drawn in, as <c>#rgb</c> or <c>#rrggbb</c>; null for
    /// the colors of the icon.
    /// </summary>
    [JsonPropertyName("color")]
    public string? Color { get; set; }

    /// <summary>
    /// Gets or sets the canonical provider type.
    /// </summary>
    [JsonPropertyName("type")]
    public string? ProviderType { get; set; }

    /// <summary>
    /// Gets or sets the default model for the provider.
    /// </summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    /// <summary>
    /// Gets or sets the default reasoning effort for the provider.
    /// </summary>
    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; set; }

    /// <summary>
    /// Gets or sets the size of context, in input tokens, of the sessions of the provider whose model has that size.
    /// </summary>
    [JsonPropertyName("context_size")]
    public long? ContextSize { get; set; }

    /// <summary>
    /// Gets or sets the API key literal when configured directly.
    /// </summary>
    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    /// <summary>
    /// Gets or sets the environment variable used to resolve the API key.
    /// </summary>
    [JsonPropertyName("api_key_env")]
    public string? ApiKeyEnv { get; set; }

    /// <summary>
    /// Gets or sets the name of the secret of this machine that holds the API key (Settings &gt; Secrets,
    /// <c>altanode secrets set</c>). It comes before <see cref="ApiKeyEnv"/>; a secret that is not set is an error
    /// that names it, never an empty key.
    /// </summary>
    [JsonPropertyName("api_key_secret")]
    public string? ApiKeySecret { get; set; }

    /// <summary>
    /// Gets or sets the API endpoint override.
    /// </summary>
    [JsonPropertyName("api_url")]
    public string? ApiUrl { get; set; }

    /// <summary>
    /// Gets or sets the optional OpenAI SDK network timeout, in seconds.
    /// </summary>
    [JsonPropertyName("network_timeout_seconds")]
    public int? NetworkTimeoutSeconds { get; set; }

    /// <summary>
    /// Gets or sets the path or the name of the executable of a provider that runs a CLI (<c>claude-code</c>).
    /// </summary>
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    /// <summary>
    /// Gets or sets arguments added to the command line of a provider that runs a CLI (<c>claude-code</c>).
    /// </summary>
    [JsonPropertyName("args")]
    public List<string>? Arguments { get; set; }

    /// <summary>
    /// Gets or sets the permission mode a provider that runs a CLI starts it with (<c>claude-code</c>).
    /// </summary>
    [JsonPropertyName("permission_mode")]
    public string? PermissionMode { get; set; }

    /// <summary>
    /// Gets or sets the sandbox of the sessions of the provider: the name of a sandbox profile, or <c>off</c>; null
    /// for none, when the project, the space or the setting of every session decides.
    /// </summary>
    [JsonPropertyName("sandbox")]
    public string? Sandbox { get; set; }

    /// <summary>
    /// Gets or sets the mode of Code Mode of the sessions of the provider (<c>off</c>, <c>on</c> or <c>only</c>); null
    /// for the setting of every session (<see cref="CodeModeScopes"/>).
    /// </summary>
    [JsonPropertyName("code_mode")]
    public string? CodeMode { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>claude-code</c> provider gives the CLI the API key of the environment
    /// (<c>ANTHROPIC_API_KEY</c>): <c>use</c> or <c>ignore</c>. When it is empty the answer Claude Code saved for the
    /// key is followed, and a turn does not start while there is none.
    /// </summary>
    [JsonPropertyName("anthropic_api_key")]
    public string? AnthropicApiKey { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>claude-code</c> provider sets <c>CLAUDE_CODE_DISABLE_CLAUDE_MDS=1</c> so CodeAlta
    /// owns project instructions identically across every provider. False when absent (native-compatible default).
    /// </summary>
    [JsonPropertyName("disable_claude_mds")]
    public bool? DisableClaudeMds { get; set; }

    /// <summary>
    /// Gets or sets whether a <c>claude-code</c> provider keeps Claude Code's native auto-memory active instead of
    /// deferring to CodeAlta Memory (<c>CLAUDE_CODE_DISABLE_AUTO_MEMORY=1</c>). False when absent.
    /// </summary>
    [JsonPropertyName("use_native_memory")]
    public bool? UseNativeMemory { get; set; }

    [JsonPropertyName("native_subagents")]
    public bool? NativeSubagents { get; set; }

    /// <summary>
    /// Gets or sets whether an <c>anthropic</c> provider asks the Claude API to run a request its safety classifiers
    /// decline again on another model (<c>fallbacks: "default"</c>), for the models that take it; true when absent.
    /// </summary>
    [JsonPropertyName("refusal_fallback")]
    public bool? RefusalFallback { get; set; }

    /// <summary>
    /// Gets or sets how long an <c>anthropic</c> provider asks the API to keep the prompt cache: <c>5m</c> (when absent)
    /// or <c>1h</c>, whose writes cost twice the input price instead of 1.25 times.
    /// </summary>
    [JsonPropertyName("prompt_cache_ttl")]
    public string? PromptCacheTtl { get; set; }

    /// <summary>
    /// Gets or sets the configuration folder of a <c>claude-code</c> provider, given to the CLI as
    /// <c>CLAUDE_CONFIG_DIR</c>: one folder per Claude account. A leading <c>~</c> is the home folder. When it is
    /// empty the CLI uses its own folder (<c>~/.claude</c>, or <c>CLAUDE_CONFIG_DIR</c> of the environment).
    /// </summary>
    [JsonPropertyName("config_dir")]
    public string? ConfigDir { get; set; }

    /// <summary>
    /// Gets or sets the variables a <c>claude-code</c> provider starts its CLI with, besides those CodeAlta inherits,
    /// by name: a token of the account (<c>CLAUDE_CODE_OAUTH_TOKEN</c>) signs the CLI in where its login cannot be
    /// read, as in a sandbox on macOS, where they are given with their values too.
    /// </summary>
    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    /// <summary>
    /// Gets or sets the folder of the Codex CLI of a <c>codex</c> provider, given to it as <c>CODEX_HOME</c>: the
    /// account whose usage is read, and the installation id. A leading <c>~</c> is the home folder. When it is empty
    /// the CLI uses its own folder (<c>~/.codex</c>, or <c>CODEX_HOME</c> of the environment).
    /// </summary>
    [JsonPropertyName("codex_home")]
    public string? CodexHome { get; set; }

    /// <summary>
    /// Gets or sets the key of a configured <c>codex-cli</c> provider whose Codex CLI sign-in is used to read
    /// subscription usage for this <c>codex</c> provider. When empty, CodeAlta matches a signed-in
    /// <c>codex-cli</c> provider or default <c>CODEX_HOME</c> automatically.
    /// </summary>
    [JsonPropertyName("codex_cli_provider")]
    public string? CodexCliProvider { get; set; }

    /// <summary>
    /// Gets or sets the GitHub Enterprise URL or domain for the GitHub Copilot direct provider.
    /// </summary>
    [JsonPropertyName("github_enterprise_url")]
    public string? GitHubEnterpriseUrl { get; set; }

    /// <summary>
    /// Gets or sets the environment variable containing a GitHub OAuth token for the GitHub Copilot direct provider.
    /// </summary>
    [JsonPropertyName("github_token_env")]
    public string? GitHubTokenEnv { get; set; }

    /// <summary>
    /// Gets or sets the environment variable containing a pre-exchanged Copilot API token for the GitHub Copilot direct provider.
    /// </summary>
    [JsonPropertyName("copilot_token_env")]
    public string? CopilotTokenEnv { get; set; }

    /// <summary>
    /// Gets or sets whether Copilot model policies may be enabled on demand by the GitHub Copilot direct provider.
    /// </summary>
    [JsonPropertyName("enable_model_policies")]
    public bool? EnableModelPolicies { get; set; }

    /// <summary>
    /// Gets or sets whether preview Copilot models should be included by the GitHub Copilot direct provider.
    /// </summary>
    [JsonPropertyName("include_preview_models")]
    public bool? IncludePreviewModels { get; set; }

    /// <summary>
    /// Gets or sets whether low-level provider protocol tracing is enabled.
    /// </summary>
    [JsonPropertyName("protocol_trace")]
    public bool? ProtocolTrace { get; set; }

    /// <summary>
    /// Gets or sets the ChatGPT/Codex OAuth credential source for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("auth_source")]
    public string? AuthSource { get; set; }

    /// <summary>
    /// Gets or sets the explicit ChatGPT account or workspace identifier for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    /// <summary>
    /// Gets or sets the maximum concurrent requests per ChatGPT account for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("max_concurrent_requests")]
    public int? MaxConcurrentRequests { get; set; }

    /// <summary>
    /// Gets or sets the configured text verbosity for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("text_verbosity")]
    public string? TextVerbosity { get; set; }

    /// <summary>
    /// Gets or sets the API of the server a <c>llama-cpp</c> provider sends its requests to: <c>chat</c> (Chat
    /// Completions, the default, held as null) or <c>responses</c> (the Responses API).
    /// </summary>
    [JsonPropertyName("api")]
    public string? Api { get; set; }

    /// <summary>
    /// Gets or sets the Codex subscription service tier: <c>priority</c> (alias <c>fast</c>)
    /// opts into fast routing when advertised by the model; <c>default</c> or null uses standard routing.
    /// Applies provider-wide, including child sessions and compaction, and may increase subscription usage or cost.
    /// </summary>
    [JsonPropertyName("service_tier")]
    public string? ServiceTier { get; set; }

    /// <summary>
    /// Gets or sets the hosted web search of the Codex subscription provider: <c>cached</c> (the default) searches an
    /// index that OpenAI maintains, <c>live</c> fetches pages from the web, and <c>disabled</c> sends no search tool.
    /// </summary>
    [JsonPropertyName("web_search")]
    public string? WebSearch { get; set; }

    /// <summary>
    /// Gets or sets whether encrypted reasoning continuity should be requested for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("include_encrypted_reasoning")]
    public bool? IncludeEncryptedReasoning { get; set; }

    /// <summary>
    /// Gets or sets the model discovery mode for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("model_discovery")]
    public string? ModelDiscovery { get; set; }

    /// <summary>
    /// Gets or sets the Responses transport mode for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("response_transport")]
    public string? ResponseTransport { get; set; }

    /// <summary>
    /// Gets or sets whether to send the Responses experimental beta header for the Codex subscription provider.
    /// </summary>
    [JsonPropertyName("send_responses_beta_header")]
    public bool? SendResponsesBetaHeader { get; set; }

    /// <summary>
    /// Gets or sets whether to include a stable installation id in Codex subscription request metadata.
    /// </summary>
    [JsonPropertyName("send_installation_id")]
    public bool? SendInstallationId { get; set; }

    /// <summary>
    /// Gets or sets the installation id source used when installation metadata is enabled.
    /// </summary>
    [JsonPropertyName("installation_id_source")]
    public string? InstallationIdSource { get; set; }

    /// <summary>
    /// Gets or sets whether the experimental Codex subscription provider is explicitly enabled.
    /// </summary>
    [JsonPropertyName("experimental")]
    public bool? Experimental { get; set; }

    /// <summary>
    /// Gets or sets the optional OpenAI organization id.
    /// </summary>
    [JsonPropertyName("organization_id")]
    public string? OrganizationId { get; set; }

    /// <summary>
    /// Gets or sets the optional OpenAI project id.
    /// </summary>
    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    /// <summary>
    /// Gets or sets the Google Cloud project for Vertex AI.
    /// </summary>
    [JsonPropertyName("project")]
    public string? Project { get; set; }

    /// <summary>
    /// Gets or sets the Google Cloud location for Vertex AI.
    /// </summary>
    [JsonPropertyName("location")]
    public string? Location { get; set; }

    /// <summary>
    /// Gets or sets the optional models.dev provider identifier used to enrich model metadata.
    /// </summary>
    [JsonPropertyName("models_dev_provider_id")]
    public string? ModelsDevProviderId { get; set; }

    /// <summary>
    /// Gets or sets the optional fixed model identifier for single-model endpoints.
    /// </summary>
    [JsonPropertyName("single_model_id")]
    public string? SingleModelId { get; set; }

    /// <summary>
    /// Gets or sets the model server a <c>llama-cpp</c> provider uses, as <c>&lt;machine&gt;/&lt;server&gt;</c> (the machine by its id or
    /// <c>local</c> for this computer): CodeAlta finds its address and its key, and reaches another machine through the fleet.
    /// </summary>
    [JsonPropertyName("server")]
    public string? Server { get; set; }

    /// <summary>
    /// Gets or sets the optional regular expression used to include discovered model ids.
    /// </summary>
    [JsonPropertyName("models_include_regex")]
    public string? ModelsIncludeRegex { get; set; }

    /// <summary>
    /// Gets or sets whether discovered models are sorted alphabetically for presentation; <see cref="ModelsOrder"/>
    /// takes precedence over it.
    /// </summary>
    [JsonPropertyName("sort_models")]
    public bool? SortModels { get; set; }

    /// <summary>
    /// Gets or sets the order discovered models are listed in: <c>provider</c>, <c>name</c> or <c>name_version</c>;
    /// null leaves it to <see cref="SortModels"/>, then to the order of the provider.
    /// </summary>
    [JsonPropertyName("models_order")]
    public string? ModelsOrder { get; set; }

    /// <summary>
    /// Gets or sets the rules that hide discovered models from the lists: <c>regex:&lt;pattern&gt;</c>, <c>exact:&lt;id&gt;</c>, or an id
    /// matched whatever its case (<see cref="Agent.ModelVisibility"/>).
    /// </summary>
    [JsonPropertyName("models_hide")]
    public List<string>? ModelsHide { get; set; }

    /// <summary>Gets or sets the rules that show a model again, whatever <see cref="ModelsHide"/> says.</summary>
    [JsonPropertyName("models_show")]
    public List<string>? ModelsShow { get; set; }

    /// <summary>
    /// Gets or sets provider-specific OpenAI-compatible request-body fields that should be added to outgoing requests.
    /// </summary>
    [JsonPropertyName("extra_body")]
    public TomlTable? ExtraBody { get; set; }

    /// <summary>
    /// Gets or sets optional request-level customizations.
    /// </summary>
    [JsonPropertyName("request")]
    public CodeAltaProviderRequestDocument? Request { get; set; }

    /// <summary>
    /// Gets or sets the optional compatibility-profile override.
    /// </summary>
    [JsonPropertyName("profile")]
    public CodeAltaProviderProfileDocument? Profile { get; set; }

    /// <summary>
    /// Gets or sets the optional compaction override.
    /// </summary>
    [JsonPropertyName("compaction")]
    public CodeAltaProviderCompactionDocument? Compaction { get; set; }

    /// <summary>
    /// Gets or sets optional per-model metadata overrides.
    /// </summary>
    [JsonPropertyName("model_overrides")]
    public Dictionary<string, CodeAltaProviderModelOverrideDocument>? ModelOverrides { get; set; }

    /// <summary>
    /// Gets or sets optional per-model request customizations.
    /// </summary>
    [JsonPropertyName("model_request")]
    public Dictionary<string, CodeAltaProviderModelRequestDocument>? ModelRequest { get; set; }
}
