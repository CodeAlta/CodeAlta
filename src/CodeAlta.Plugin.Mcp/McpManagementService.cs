using System.Collections.ObjectModel;

namespace CodeAlta.Plugin.Mcp;

/// <summary>
/// Describes the MCP configuration scope used by management snapshots.
/// </summary>
public enum McpManagementScope
{
    /// <summary>Global user configuration.</summary>
    Global,

    /// <summary>Project-local configuration.</summary>
    Project,
}

/// <summary>
/// Describes the detected MCP JSON configuration format.
/// </summary>
public enum McpManagementConfigFormat
{
    /// <summary>CodeAlta-native <c>mcpServers</c> format.</summary>
    CodeAlta,

    /// <summary>GitHub Copilot MCP configuration format.</summary>
    Copilot,

    /// <summary>Visual Studio Code MCP configuration format.</summary>
    Vscode,

    /// <summary>Claude MCP configuration format.</summary>
    Claude,

    /// <summary>IntelliJ MCP configuration format.</summary>
    Intellij,
}

/// <summary>
/// Says whose file an MCP server definition comes from. CodeAlta writes only its own files; it reads the
/// others where another tool keeps them.
/// </summary>
public enum McpManagementConfigOrigin
{
    /// <summary>A file of CodeAlta: <c>.alta/mcp.json</c> of a project or of the user.</summary>
    CodeAlta,

    /// <summary>The file several tools share: <c>.mcp.json</c> of a project.</summary>
    Common,

    /// <summary>A file of GitHub Copilot: <c>.github/mcp.json</c> of a project or <c>~/.copilot/mcp-config.json</c>.</summary>
    Copilot,

    /// <summary>The file of Visual Studio Code: <c>.vscode/mcp.json</c> of a project.</summary>
    Vscode,
}

/// <summary>
/// Describes an MCP server transport in a management snapshot.
/// </summary>
public enum McpManagementTransport
{
    /// <summary>Standard-input/standard-output process transport.</summary>
    Stdio,

    /// <summary>HTTP, Streamable HTTP, or SSE transport.</summary>
    Http,
}

/// <summary>
/// Describes the management state of an MCP server or configuration row.
/// </summary>
public enum McpManagementServerState
{
    /// <summary>The server is configured and enabled by policy.</summary>
    Configured,

    /// <summary>The server is configured but disabled by policy.</summary>
    Disabled,

    /// <summary>The fixed configuration file for a scope is missing.</summary>
    MissingConfig,

    /// <summary>A configuration source exists but could not be parsed or normalized.</summary>
    InvalidConfig,

    /// <summary>A server definition is not used because a source that comes first defines the same key.</summary>
    Shadowed,

    /// <summary>A server of a file of another tool is left out because CodeAlta cannot use its definition.</summary>
    Unsupported,
}

/// <summary>
/// Describes the latest dialog/server accessibility test result.
/// </summary>
public enum McpManagementTestStatus
{
    /// <summary>No test has run for this snapshot row.</summary>
    NotRun,

    /// <summary>The server connected and listed tools successfully.</summary>
    Succeeded,

    /// <summary>The server uses a transport whose runtime support is unavailable.</summary>
    Unsupported,

    /// <summary>The server did not finish startup or tool discovery before the configured timeout.</summary>
    TimedOut,

    /// <summary>The test was canceled by the caller.</summary>
    Canceled,

    /// <summary>The server test failed before tools could be listed.</summary>
    Failed,
}

/// <summary>
/// Supplies inputs for an MCP management snapshot refresh.
/// </summary>
public sealed record McpManagementRequest
{
    /// <summary>Gets the repository folders inherited by this project, nearest first, for hosts without the plugin cache.</summary>
    public IReadOnlyList<string> InheritedProjectDirectories { get; init; } = [];

    /// <summary>Gets the project directory whose <c>.alta</c> configuration should be included.</summary>
    public string? ProjectDirectory { get; init; }

    /// <summary>
    /// Gets the active workspace directory (such as an active git worktree) used to resolve workspace-scoped
    /// placeholders and caches when it differs from <see cref="ProjectDirectory"/>; <see langword="null"/> defaults to <see cref="ProjectDirectory"/>.
    /// </summary>
    public string? WorkspaceDirectory { get; init; }

    /// <summary>Gets the user home directory override, primarily for tests.</summary>
    public string? UserHomeDirectory { get; init; }

    /// <summary>
    /// Gets the CodeAlta folder of a separate profile in place of <c>&lt;home&gt;/.alta</c> (<see cref="McpHome.CodeAltaRoot"/>):
    /// its <c>mcp.json</c>, policy and OAuth tokens; null for the one of the home. A plugin with one gives it to its requests.
    /// </summary>
    public string? CodeAltaRoot { get; init; }

    /// <summary>Gets the home and the CodeAlta root together.</summary>
    public McpHome Home
    {
        get => new(UserHomeDirectory, CodeAltaRoot) { ResolveCopilotFolder = _resolveCopilotFolder };
        init => (UserHomeDirectory, CodeAltaRoot, _resolveCopilotFolder) = (value.UserHomeDirectory, value.CodeAltaRoot, value.ResolveCopilotFolder);
    }

    private readonly Func<string?>? _resolveCopilotFolder;

    /// <summary>
    /// Gets a value indicating whether a refresh probes each configuration source for writability, which
    /// can create and delete a temporary file next to a missing source. Hosts that only need the server
    /// definitions set this to <see langword="false" />; sources then report as not writable and are read
    /// with the bounded configuration reader.
    /// </summary>
    public bool ProbeWritability { get; init; } = true;
}

/// <summary>
/// Describes one fixed MCP JSON configuration source.
/// </summary>
public sealed record McpManagementConfigSourceSnapshot
{
    /// <summary>Gets the source scope.</summary>
    public required McpManagementScope Scope { get; init; }

    /// <summary>Gets the fixed file path for the source.</summary>
    public required string Path { get; init; }

    /// <summary>Gets a value indicating whether the file exists.</summary>
    public bool Exists { get; init; }

    /// <summary>Gets a value indicating whether the parent directory exists.</summary>
    public bool DirectoryExists { get; init; }

    /// <summary>Gets a value indicating whether the source is currently writable or creatable.</summary>
    public bool IsWritable { get; init; }

    /// <summary>Gets the detected JSON format, when a valid file exists.</summary>
    public McpManagementConfigFormat? Format { get; init; }

    /// <summary>Gets the root server collection key, when detected.</summary>
    public string? RootKey { get; init; }

    /// <summary>Gets a value indicating whether the source parsed successfully.</summary>
    public bool IsValid { get; init; } = true;

    /// <summary>Gets a redacted diagnostic for invalid or inaccessible configuration.</summary>
    public string? Diagnostic { get; init; }

    /// <summary>Gets configured server keys found in this source.</summary>
    public IReadOnlyList<string> ServerKeys { get; init; } = [];

    /// <summary>Gets whose file this is.</summary>
    public McpManagementConfigOrigin Origin { get; init; }

    /// <summary>Gets whether the file is inherited or belongs to another tool: it is never edited here.</summary>
    public bool IsReadOnly => InheritedIndex is not null || Origin != McpManagementConfigOrigin.CodeAlta;

    /// <summary>Gets the index of the inherited root, nearest first, or null for a non-inherited source.</summary>
    public int? InheritedIndex { get; init; }
}

/// <summary>
/// Describes merged MCP TOML policy state for management UI.
/// </summary>
public sealed record McpManagementPolicySnapshot
{
    /// <summary>Gets the global policy path.</summary>
    public required string GlobalPath { get; init; }

    /// <summary>Gets the project policy path, when a project is selected.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>Gets a value indicating whether MCP support is enabled by merged policy.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets a value indicating whether servers should connect on startup when runtime support exists.</summary>
    public bool ConnectOnStartup { get; init; } = true;

    /// <summary>Gets the configured startup timeout in milliseconds.</summary>
    public int StartupTimeoutMs { get; init; }

    /// <summary>Gets the configured tool-call timeout in milliseconds.</summary>
    public int ToolTimeoutMs { get; init; }

    /// <summary>Gets the maximum tool output character budget.</summary>
    public int MaxToolOutputChars { get; init; }

    /// <summary>Gets a value indicating whether MCP discovery appears in prompt guidance.</summary>
    public bool DiscoverInPrompt { get; init; }

    /// <summary>Gets the maximum server rows to include in prompt guidance.</summary>
    public int PromptMaxServers { get; init; } = 10;

    /// <summary>Gets the maximum per-server tool names to include in prompt guidance.</summary>
    public int PromptMaxTools { get; init; } = 20;

    /// <summary>Gets the direct exposure policy value.</summary>
    public string DirectExposure { get; init; } = "auto";

    /// <summary>Gets the preferred write scope policy value.</summary>
    public string PreferredWriteScope { get; init; } = "project";

    /// <summary>Gets a diagnostic when policy could not be loaded.</summary>
    public string? Diagnostic { get; init; }
}

/// <summary>
/// Describes one MCP tool row discovered for management UI display.
/// </summary>
public sealed record McpManagementToolSnapshot
{
    /// <summary>Gets the raw MCP tool name used for protocol calls.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the optional MCP tool title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the optional MCP tool description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the CodeAlta-qualified routing alias.</summary>
    public required string Alias { get; init; }

    /// <summary>Gets a value indicating whether the tool is enabled by current policy.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Gets the latest availability label for the management table.</summary>
    public required string Availability { get; init; }

    /// <summary>Gets the policy or runtime diagnostic explaining unavailable state, when present.</summary>
    public string? Diagnostic { get; init; }
}

/// <summary>
/// Describes one MCP server or configuration state row for management UI.
/// </summary>
public sealed record McpManagementServerSnapshot
{
    /// <summary>Gets the server key or synthetic configuration row key.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the display name for the row.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets the row state.</summary>
    public required McpManagementServerState State { get; init; }

    /// <summary>Gets a short state reason.</summary>
    public string? StateReason { get; init; }

    /// <summary>Gets the transport kind for configured servers.</summary>
    public McpManagementTransport? Transport { get; init; }

    /// <summary>Gets the source scope.</summary>
    public McpManagementScope? SourceScope { get; init; }

    /// <summary>Gets the source JSON path.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Gets the source JSON format.</summary>
    public McpManagementConfigFormat? SourceFormat { get; init; }

    /// <summary>Gets whose file the definition comes from.</summary>
    public McpManagementConfigOrigin SourceOrigin { get; init; }

    /// <summary>
    /// Gets whether the definition is inherited or belongs to another tool. Its source file is never edited here;
    /// enablement is kept separately in policy.
    /// </summary>
    public bool IsReadOnly => InheritedFrom is not null || SourceOrigin != McpManagementConfigOrigin.CodeAlta;

    /// <summary>Gets the repository folder name for an inherited definition.</summary>
    public string? InheritedFrom { get; init; }

    /// <summary>Gets the index of the inherited root, nearest first.</summary>
    public int? InheritedIndex { get; init; }

    /// <summary>Gets the repository that explicitly disabled this server.</summary>
    public string? DisabledByRepository { get; init; }

    /// <summary>Gets each explicitly disabled tool and the repository controlling it.</summary>
    public IReadOnlyDictionary<string, string> ToolLocks { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Gets the path of the file whose definition is used instead of this one, for a shadowed row.</summary>
    public string? OverriddenByPath { get; init; }

    /// <summary>
    /// Gets the short name of the source file for a list, relative to the project or to the home of the user:
    /// <c>.mcp.json</c>, <c>.github/mcp.json</c>, <c>~/.copilot/mcp-config.json</c>.
    /// </summary>
    public string? SourceName { get; init; }

    /// <summary>
    /// Gets why a row in the <see cref="McpManagementServerState.Unsupported" /> state is left out:
    /// <c>input_variable</c>, <c>unknown_variable</c>, <c>environment_file</c> or <c>invalid</c>.
    /// </summary>
    public string? UnsupportedReason { get; init; }

    /// <summary>Gets a value indicating whether this project server overrides a global server.</summary>
    public bool OverridesGlobal { get; init; }

    /// <summary>Gets the shadowed global source path, when present.</summary>
    public string? ShadowedGlobalPath { get; init; }

    /// <summary>Gets the redacted stdio command.</summary>
    public string? Command { get; init; }

    /// <summary>Gets redacted stdio arguments.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Gets unredacted stdio arguments for edit forms. Do not use this value in command output or diagnostics.</summary>
    public IReadOnlyList<string>? EditableArgs { get; init; }

    /// <summary>Gets the configured working directory.</summary>
    public string? Cwd { get; init; }

    /// <summary>Gets redacted environment variables.</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets unredacted environment variables for edit forms. Do not use this value in command output or diagnostics.</summary>
    public IReadOnlyDictionary<string, string>? EditableEnv { get; init; }

    /// <summary>Gets the redacted remote endpoint URL.</summary>
    public string? Url { get; init; }

    /// <summary>Gets the unredacted remote endpoint URL for edit forms. Do not use this value in command output or diagnostics.</summary>
    public string? EditableUrl { get; init; }

    /// <summary>Gets redacted remote headers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets unredacted remote headers for edit forms. Do not use this value in command output or diagnostics.</summary>
    public IReadOnlyDictionary<string, string>? EditableHeaders { get; init; }

    /// <summary>Gets whether browser OAuth authorization is configured or available for this HTTP server.</summary>
    public bool OAuthAvailable { get; init; }

    /// <summary>Gets whether OAuth authorization is enabled in the server definition.</summary>
    public bool OAuthConfigured { get; init; }

    /// <summary>Gets whether CodeAlta has cached OAuth tokens for this server.</summary>
    public bool OAuthTokenCached { get; init; }

    /// <summary>Gets the cached OAuth token expiry, when known and available.</summary>
    public DateTimeOffset? OAuthTokenExpiresAt { get; init; }

    /// <summary>Gets whether the server is enabled by effective policy.</summary>
    public bool? PolicyEnabled { get; init; }

    /// <summary>Gets whether the server is required by policy.</summary>
    public bool? PolicyRequired { get; init; }

    /// <summary>Gets whether the server is activated from session start by policy.</summary>
    public bool? PolicyActivate { get; init; }

    /// <summary>Gets the server direct exposure policy.</summary>
    public string? DirectExposure { get; init; }

    /// <summary>Gets directly exposed tool names from policy.</summary>
    public IReadOnlyList<string> DirectTools { get; init; } = [];

    /// <summary>Gets allowed tool names from policy.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>Gets disabled tool names from policy.</summary>
    public IReadOnlyList<string> DisabledTools { get; init; } = [];

    /// <summary>Gets the server startup timeout override.</summary>
    public int? StartupTimeoutMs { get; init; }

    /// <summary>Gets the server tool timeout override.</summary>
    public int? ToolTimeoutMs { get; init; }

    /// <summary>Gets the cached exposed tool count. This remains zero until a runtime test updates the cached snapshot.</summary>
    public int ExposedToolCount { get; init; }

    /// <summary>Gets the cached total tool count. This remains zero until a runtime test updates the cached snapshot.</summary>
    public int TotalToolCount { get; init; }

    /// <summary>Gets discovered tool rows for the most recent server test in this snapshot.</summary>
    public IReadOnlyList<McpManagementToolSnapshot> Tools { get; init; } = [];

    /// <summary>Gets the latest server accessibility test status.</summary>
    public McpManagementTestStatus LastTestStatus { get; init; } = McpManagementTestStatus.NotRun;

    /// <summary>Gets the latest server accessibility test completion time, when available.</summary>
    public DateTimeOffset? LastTestedAt { get; init; }

    /// <summary>Gets row diagnostics.</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
}

/// <summary>
/// Summarizes an MCP management snapshot.
/// </summary>
public sealed record McpManagementSummary
{
    /// <summary>Gets a value indicating whether any MCP JSON or TOML configuration exists.</summary>
    public bool HasConfiguration { get; init; }

    /// <summary>Gets the number of effective configured servers.</summary>
    public int ConfiguredServerCount { get; init; }

    /// <summary>Gets the number of effective configured servers enabled by policy.</summary>
    public int ActiveServerCount { get; init; }

    /// <summary>Gets the number of disabled or invalid server/configuration rows.</summary>
    public int UnavailableServerCount { get; init; }

    /// <summary>Gets the number of invalid JSON sources.</summary>
    public int InvalidSourceCount { get; init; }

    /// <summary>Gets the number of missing fixed JSON sources.</summary>
    public int MissingSourceCount { get; init; }

    /// <summary>Gets the number of server definitions that are not used because a source that comes first defines the same key.</summary>
    public int ShadowedServerCount { get; init; }

    /// <summary>Gets the cached exposed tool count. This remains zero until a runtime test updates the cached snapshot.</summary>
    public int ExposedToolCount { get; init; }

    /// <summary>Gets the cached total tool count. This remains zero until a runtime test updates the cached snapshot.</summary>
    public int TotalToolCount { get; init; }
}

/// <summary>
/// Describes an editable MCP server JSON definition for management UI saves.
/// </summary>
public sealed record McpManagementServerEdit
{
    /// <summary>Gets the server key.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the server transport.</summary>
    public required McpManagementTransport Transport { get; init; }

    /// <summary>Gets the stdio command for <see cref="McpManagementTransport.Stdio" /> servers.</summary>
    public string? Command { get; init; }

    /// <summary>Gets stdio arguments for <see cref="McpManagementTransport.Stdio" /> servers.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Gets the stdio working directory for <see cref="McpManagementTransport.Stdio" /> servers.</summary>
    public string? Cwd { get; init; }

    /// <summary>Gets stdio environment variables for <see cref="McpManagementTransport.Stdio" /> servers.</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets the HTTP/SSE endpoint URL for <see cref="McpManagementTransport.Http" /> servers.</summary>
    public string? Url { get; init; }

    /// <summary>Gets HTTP headers for <see cref="McpManagementTransport.Http" /> servers.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// Describes an MCP JSON configuration mutation result.
/// </summary>
public sealed record McpManagementConfigMutationResult
{
    /// <summary>Gets the written path.</summary>
    public required string Path { get; init; }

    /// <summary>Gets the written scope.</summary>
    public required McpManagementScope Scope { get; init; }

    /// <summary>Gets the server key.</summary>
    public required string Server { get; init; }

    /// <summary>Gets the JSON config flavor that was written.</summary>
    public required string Format { get; init; }

    /// <summary>Gets a value indicating whether the file was created.</summary>
    public bool CreatedFile { get; init; }

    /// <summary>Gets a value indicating whether content changed.</summary>
    public bool Changed { get; init; }
}

/// <summary>
/// Captures MCP configuration and policy state for management UI and command surfaces without connecting to servers.
/// </summary>
public sealed record McpManagementSnapshot
{
    /// <summary>Gets the selected project directory, when available.</summary>
    public string? ProjectDirectory { get; init; }

    /// <summary>Gets the active workspace directory (for example, a git worktree), when it differs from <see cref="ProjectDirectory"/>.</summary>
    public string? WorkspaceDirectory { get; init; }

    /// <summary>Gets the fixed JSON configuration sources of CodeAlta, the ones it writes.</summary>
    public IReadOnlyList<McpManagementConfigSourceSnapshot> Sources { get; init; } = [];

    /// <summary>Gets the files of other tools that exist and are read, in the order they are applied. CodeAlta never writes them.</summary>
    public IReadOnlyList<McpManagementConfigSourceSnapshot> ExternalSources { get; init; } = [];

    /// <summary>Gets server and configuration rows.</summary>
    public IReadOnlyList<McpManagementServerSnapshot> Servers { get; init; } = [];

    /// <summary>Gets merged policy state.</summary>
    public required McpManagementPolicySnapshot Policy { get; init; }

    /// <summary>Gets the default write scope for new JSON servers.</summary>
    public McpManagementScope DefaultWriteScope { get; init; }

    /// <summary>Gets summary counts.</summary>
    public required McpManagementSummary Summary { get; init; }

    /// <summary>Gets the snapshot creation time.</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Describes a management service mutation result.
/// </summary>
public sealed record McpManagementMutationResult
{
    /// <summary>Gets the written path.</summary>
    public required string Path { get; init; }

    /// <summary>Gets the written scope.</summary>
    public required McpManagementScope Scope { get; init; }

    /// <summary>Gets the server key.</summary>
    public required string Server { get; init; }

    /// <summary>Gets whether the server was enabled.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Gets a value indicating whether the file was created.</summary>
    public bool CreatedFile { get; init; }

    /// <summary>Gets a value indicating whether content changed.</summary>
    public bool Changed { get; init; }
}

/// <summary>
/// Describes the result of testing one MCP server from the management service.
/// </summary>
public sealed record McpManagementServerTestResult
{
    /// <summary>Gets the tested MCP server key.</summary>
    public required string Server { get; init; }

    /// <summary>Gets the test status.</summary>
    public required McpManagementTestStatus Status { get; init; }

    /// <summary>Gets a value indicating whether the server connected and listed tools.</summary>
    public bool Succeeded => Status == McpManagementTestStatus.Succeeded;

    /// <summary>Gets discovered tool rows.</summary>
    public IReadOnlyList<McpManagementToolSnapshot> Tools { get; init; } = [];

    /// <summary>Gets redacted test diagnostics.</summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>Gets the test completion time.</summary>
    public DateTimeOffset CompletedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Describes a per-tool enablement policy mutation result.
/// </summary>
public sealed record McpManagementToolMutationResult
{
    /// <summary>Gets the written path.</summary>
    public required string Path { get; init; }

    /// <summary>Gets the written scope.</summary>
    public required McpManagementScope Scope { get; init; }

    /// <summary>Gets the server key.</summary>
    public required string Server { get; init; }

    /// <summary>Gets the raw MCP tool name.</summary>
    public required string Tool { get; init; }

    /// <summary>Gets whether the tool was enabled.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Gets the disabled tool names remaining in the written policy scope.</summary>
    public IReadOnlyList<string> DisabledTools { get; init; } = [];

    /// <summary>Gets a value indicating whether the policy file was created.</summary>
    public bool CreatedFile { get; init; }

    /// <summary>Gets a value indicating whether content changed.</summary>
    public bool Changed { get; init; }
}

/// <summary>
/// Builds cached MCP management snapshots, applies focused policy mutations, and runs explicit server tests on request.
/// </summary>
public sealed class McpManagementService
{
    private readonly object _syncRoot = new();
    private readonly McpConfigDiscovery _discovery = new();
    private readonly McpConfigWriter _configWriter = new();
    private readonly McpPolicyLoader _policyLoader = new();
    private readonly McpPolicyWriter _policyWriter = new();
    private readonly McpHome _home;
    private readonly McpConfigCache? _configCache;
    private readonly bool _advertiseApps;
    private readonly bool _loadsSkills;
    private McpManagementSnapshot? _cachedSnapshot;
    private McpManagementRequest _lastRequest = new();

    /// <summary>Initializes a management service that reads the current user's global MCP configuration.</summary>
    public McpManagementService()
    {
    }

    /// <summary>
    /// Initializes a management service whose tests of a server tell it what the plugin of the host tells it: that the host
    /// shows views (MCP Apps) and loads skills; a test of a server that publishes skills then lists them. It reads the
    /// configuration, the policy and the tokens of the home or the CodeAlta folder the options name, as that plugin does.
    /// </summary>
    /// <param name="options">What the host does with MCP servers beyond their tools.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public McpManagementService(McpPluginOptions options)
        : this(new McpHome((options ?? throw new ArgumentNullException(nameof(options))).UserHomeDirectory, options.CodeAltaRoot) { ResolveCopilotFolder = options.ResolveCopilotFolder }, configCache: null, options.ShowsApps, options.LoadsSkills)
    {
    }

    // Requests without their own home directory read global configuration, policy and OAuth tokens under this one.
    internal McpManagementService(string userHomeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userHomeDirectory);
        _home = userHomeDirectory;
        _lastRequest = new McpManagementRequest { UserHomeDirectory = userHomeDirectory };
    }

    // The service of a plugin: what it writes is read again at once through the plugin's cache. A default home is the user's.
    internal McpManagementService(McpHome home, McpConfigCache? configCache)
        : this(home, configCache, advertiseApps: false)
    {
    }

    // A test of a server tells it what the sessions' connections tell it: that the host shows views (MCP Apps), or not.
    internal McpManagementService(McpHome home, McpConfigCache? configCache, bool advertiseApps)
        : this(home, configCache, advertiseApps, loadsSkills: false)
    {
    }

    // ... and that it loads skills (MCP Skills): a test then lists the skills of the server too.
    internal McpManagementService(McpHome home, McpConfigCache? configCache, bool advertiseApps, bool loadsSkills)
    {
        if (home.UserHomeDirectory is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(home.UserHomeDirectory, nameof(home));
        }

        if (!home.IsUnspecified)
        {
            _home = home;
            _lastRequest = new McpManagementRequest { Home = home };
        }

        _configCache = configCache;
        _advertiseApps = advertiseApps;
        _loadsSkills = loadsSkills;
    }

    /// <summary>
    /// Gets or initializes what is told each value of a secret given to a server that a test or a sign-in starts, before the
    /// server gets it: the masking of the host, as the runtime of the sessions tells it. <see langword="null" /> tells nothing.
    /// </summary>
    public Action<string>? SecretIssued { get; init; }

    /// <summary>
    /// Gets or initializes what gives the secrets kept in vaults the host holds, and its confirmations of the secrets that ask
    /// before use, to a server that a test or a sign-in starts, as the runtime of the sessions has them. <see langword="null" />
    /// is a host without them: a server that needs such a secret then does not start.
    /// </summary>
    public Func<CodeAlta.Agent.Runtime.IBoundSecretSource?>? BoundSecrets { get; init; }

    // The runtime of a test or a sign-in: it starts the server as a session does, with the secrets a session gives it.
    private McpRuntimeService CreateRuntime(McpManagementRequest request)
    {
        var cache = _configCache;
        if (cache is null && request.InheritedProjectDirectories.Count > 0)
            cache = new McpConfigCache { InheritedProjectDirectories = _ => request.InheritedProjectDirectories };
        return new McpRuntimeService(_home, cache, _advertiseApps, _loadsSkills) { SecretIssued = SecretIssued, BoundSecrets = BoundSecrets };
    }

    /// <summary>Gets the last refreshed snapshot, or <see langword="null" /> when none has been loaded.</summary>
    public McpManagementSnapshot? CachedSnapshot
    {
        get
        {
            lock (_syncRoot)
            {
                return _cachedSnapshot;
            }
        }
    }

    /// <summary>
    /// Refreshes the management snapshot from fixed MCP JSON and TOML policy files.
    /// </summary>
    /// <param name="request">The refresh request.</param>
    /// <returns>The refreshed snapshot.</returns>
    public McpManagementSnapshot RefreshSnapshot(McpManagementRequest? request = null)
    {
        request ??= new McpManagementRequest();
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? projectDirectory;
        var inherited = InheritedFolders(request, projectDirectory);
        var configSnapshot = _discovery.Discover(new McpConfigPathOptions
        {
            ProjectDirectory = projectDirectory,
            InheritedProjectDirectories = inherited,
            Home = request.Home,
            ProbeWritability = request.ProbeWritability,
            SessionServers = _configCache?.SessionServers ?? [],
        });
        var globalPolicyPath = McpPolicyWriter.GetGlobalPolicyPath(request.Home);
        var projectPolicyPath = projectDirectory is null ? null : McpPolicyWriter.GetProjectPolicyPath(projectDirectory);
        var (policy, policyDiagnostic) = LoadPolicy(globalPolicyPath, inherited, projectPolicyPath);
        var sources = configSnapshot.Sources.Select(MapSource).ToArray();
        var externalSources = configSnapshot.ExternalSources.Select(MapSource).ToArray();
        var servers = BuildServers(configSnapshot, policy, [.. sources, .. externalSources], request.Home, workspaceDirectory, inherited);
        var snapshot = new McpManagementSnapshot
        {
            ProjectDirectory = projectDirectory,
            WorkspaceDirectory = workspaceDirectory,
            Sources = sources,
            ExternalSources = externalSources,
            Servers = servers,
            Policy = MapPolicy(policy, globalPolicyPath, projectPolicyPath, policyDiagnostic),
            DefaultWriteScope = MapScope(configSnapshot.DefaultWriteScope),
            Summary = BuildSummary(configSnapshot, [.. sources, .. externalSources], servers, globalPolicyPath, projectPolicyPath),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        lock (_syncRoot)
        {
            _lastRequest = request with { ProjectDirectory = projectDirectory, WorkspaceDirectory = workspaceDirectory };
            _cachedSnapshot = snapshot;
        }

        return snapshot;
    }

    /// <summary>
    /// Adds or updates one MCP server JSON definition in the selected configuration scope and refreshes the cached snapshot.
    /// </summary>
    /// <param name="definition">The editable server definition to save.</param>
    /// <param name="scope">The JSON configuration scope to write, or <see langword="null" /> to use the default.</param>
    /// <param name="originalKey">
    /// The previous server key when renaming or moving an existing server of a file of CodeAlta. Leave it
    /// <see langword="null" /> when the edited server is read-only (<see cref="McpManagementServerSnapshot.IsReadOnly" />):
    /// its definition stays where it is, and the saved one comes first.
    /// </param>
    /// <param name="originalScope">The previous JSON configuration scope when renaming or moving an existing server.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="definition" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">Thrown when the definition is invalid or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the JSON configuration file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the JSON configuration file cannot be written.</exception>
    public async Task<McpManagementConfigMutationResult> AddOrUpdateServerAsync(
        McpManagementServerEdit definition,
        McpManagementScope? scope = null,
        string? originalKey = null,
        McpManagementScope? originalScope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        request ??= CachedSnapshot is null ? _lastRequest : _lastRequest with { ProjectDirectory = CachedSnapshot.ProjectDirectory };
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var targetScope = ResolveWriteScope(scope, projectDirectory, nameof(scope));
        var targetPath = GetJsonConfigPath(targetScope, projectDirectory, request.Home);
        var normalized = ToServerDefinition(definition, targetScope, targetPath);
        McpConfigMutationResult result;
        try
        {
            result = await _configWriter.AddOrUpdateServerAsync(targetPath, MapScope(targetScope), normalized, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(originalKey) &&
                (!string.Equals(originalKey.Trim(), normalized.Key, StringComparison.Ordinal) || originalScope != targetScope))
            {
                var sourceScope = originalScope ?? targetScope;
                var sourcePath = GetJsonConfigPath(sourceScope, projectDirectory, request.Home);
                await _configWriter.RemoveServerAsync(sourcePath, MapScope(sourceScope), originalKey.Trim(), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _configCache?.Invalidate();
        }

        RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        return new McpManagementConfigMutationResult
        {
            Path = result.Path,
            Scope = MapScope(result.Scope),
            Server = normalized.Key,
            Format = FormatFlavor(result.Flavor),
            CreatedFile = result.CreatedFile,
            Changed = result.Changed,
        };
    }

    // The skills CodeAlta listed of a server the user removed are forgotten, once no other file defines it.
    internal static void ForgetSkillsOfRemovedServer(McpHome home, string? projectDirectory, string serverKey, IReadOnlyList<string>? inherited = null)
    {
        var config = new McpConfigDiscovery().Discover(new McpConfigPathOptions { ProjectDirectory = projectDirectory, Home = home, ProbeWritability = false, InheritedProjectDirectories = inherited ?? [] });
        if (config.EffectiveServers.Any(server => string.Equals(server.Definition.Key, serverKey, StringComparison.Ordinal))) return;
        new McpSkillListCache(McpSkillListCache.FolderOf(home)).Delete(serverKey);
    }

    /// <summary>
    /// Removes one MCP server JSON definition from the selected configuration scope and refreshes the cached snapshot.
    /// </summary>
    /// <param name="serverKey">The server key to remove.</param>
    /// <param name="scope">The JSON configuration scope to write, or <see langword="null" /> to use the default.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the JSON configuration file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the JSON configuration file cannot be written.</exception>
    public async Task<McpManagementConfigMutationResult> RemoveServerAsync(
        string serverKey,
        McpManagementScope? scope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= CachedSnapshot is null ? _lastRequest : _lastRequest with { ProjectDirectory = CachedSnapshot.ProjectDirectory };
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var targetScope = ResolveWriteScope(scope, projectDirectory, nameof(scope));
        var targetPath = GetJsonConfigPath(targetScope, projectDirectory, request.Home);
        McpConfigMutationResult result;
        try
        {
            result = await _configWriter.RemoveServerAsync(targetPath, MapScope(targetScope), serverKey.Trim(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configCache?.Invalidate();
        }

        ForgetSkillsOfRemovedServer(request.Home, projectDirectory, serverKey.Trim(), InheritedFolders(request, projectDirectory));
        RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        return new McpManagementConfigMutationResult
        {
            Path = result.Path,
            Scope = MapScope(result.Scope),
            Server = serverKey.Trim(),
            Format = FormatFlavor(result.Flavor),
            CreatedFile = result.CreatedFile,
            Changed = result.Changed,
        };
    }

    /// <summary>
    /// Sets a server enabled flag in the selected policy scope and refreshes the cached snapshot.
    /// </summary>
    /// <param name="serverKey">The server key.</param>
    /// <param name="enabled">Whether the server should be enabled.</param>
    /// <param name="scope">The policy scope to write, or <see langword="null" /> to use the default.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the policy file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the policy file cannot be written.</exception>
    public async Task<McpManagementMutationResult> SetServerEnabledAsync(
        string serverKey,
        bool enabled,
        McpManagementScope? scope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var targetScope = scope ?? (projectDirectory is null ? McpManagementScope.Global : McpManagementScope.Project);
        if (targetScope == McpManagementScope.Project && projectDirectory is null)
        {
            throw new ArgumentException("Project policy scope requires a project directory.", nameof(scope));
        }

        var path = targetScope == McpManagementScope.Project
            ? McpPolicyWriter.GetProjectPolicyPath(projectDirectory!)
            : McpPolicyWriter.GetGlobalPolicyPath(request.Home);
        McpPolicyMutationResult result;
        try
        {
            if (enabled && targetScope == McpManagementScope.Project && InheritedFolders(request, projectDirectory).Count > 0)
                McpRepositoryPolicyException.ThrowIfLocked(InheritedPolicy(targetScope, request, serverKey.Trim())?.DisabledByRepository);
            result = await _policyWriter.SetServerEnabledAsync(path, MapScope(targetScope), serverKey.Trim(), enabled, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configCache?.Invalidate();
        }

        RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        return new McpManagementMutationResult
        {
            Path = result.Path,
            Scope = MapScope(result.Scope),
            Server = result.Server,
            Enabled = result.Enabled,
            CreatedFile = result.CreatedFile,
            Changed = result.Changed,
        };
    }

    /// <summary>
    /// Turns a skill of a server on or off in the selected policy scope by removing or writing its URI in <c>disabled_skills</c>.
    /// </summary>
    /// <param name="serverKey">The server key.</param>
    /// <param name="skillUri">The URI of the <c>SKILL.md</c> of the skill.</param>
    /// <param name="enabled">Whether the skill should be offered.</param>
    /// <param name="scope">The policy scope to write, or <see langword="null" /> for the project one when there is a project.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> or <paramref name="skillUri" /> is empty, or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the policy file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the policy file cannot be written.</exception>
    public Task<McpManagementMutationResult> SetSkillEnabledAsync(
        string serverKey,
        string skillUri,
        bool enabled,
        McpManagementScope? scope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
        => SetSkillEnabledAsync(serverKey, skillUri, skillName: null, enabled, scope, request, cancellationToken);

    /// <summary>
    /// Turns a skill of a server on or off in the selected policy scope, as the overload without a name does, and also when
    /// <c>disabled_skills</c> names the skill by its name, as a person may write it: turning the skill on removes that entry
    /// too, which offers again every skill of the server with that name.
    /// </summary>
    /// <param name="serverKey">The server key.</param>
    /// <param name="skillUri">The URI of the <c>SKILL.md</c> of the skill.</param>
    /// <param name="skillName">The name of the skill, or <see langword="null" /> when it is not known.</param>
    /// <param name="enabled">Whether the skill should be offered.</param>
    /// <param name="scope">The policy scope to write, or <see langword="null" /> for the project one when there is a project.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> or <paramref name="skillUri" /> is empty, or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the policy file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the policy file cannot be written.</exception>
    public async Task<McpManagementMutationResult> SetSkillEnabledAsync(
        string serverKey,
        string skillUri,
        string? skillName,
        bool enabled,
        McpManagementScope? scope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillUri);
        request = WithDefaultHome(request ?? _lastRequest);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var targetScope = scope ?? (projectDirectory is null ? McpManagementScope.Global : McpManagementScope.Project);
        // A repository server belongs to this project context, even when the Skills page is editing global skills.
        if (targetScope == McpManagementScope.Global && InheritedFolders(request, projectDirectory).Count > 0
            && ResolveEffectiveServer(serverKey.Trim(), request)?.InheritedIndex is not null)
            targetScope = McpManagementScope.Project;
        if (targetScope == McpManagementScope.Project && projectDirectory is null)
        {
            throw new ArgumentException("Project policy scope requires a project directory.", nameof(scope));
        }

        var path = targetScope == McpManagementScope.Project
            ? McpPolicyWriter.GetProjectPolicyPath(projectDirectory!)
            : McpPolicyWriter.GetGlobalPolicyPath(request.Home);
        McpPolicyMutationResult result;
        try
        {
            var parent = InheritedPolicy(targetScope, request, serverKey.Trim());
            if (enabled) McpRepositoryPolicyException.ThrowIfLocked(parent?.SkillLock(skillUri.Trim(), skillName?.Trim()));
            var inherited = parent?.DisabledSkills ?? [];
            result = await _policyWriter.SetSkillEnabledAsync(path, MapScope(targetScope), serverKey.Trim(), skillUri.Trim(), skillName, enabled, inherited, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configCache?.Invalidate();
        }

        return new McpManagementMutationResult
        {
            Path = result.Path,
            Scope = MapScope(result.Scope),
            Server = result.Server,
            Enabled = result.Enabled,
            CreatedFile = result.CreatedFile,
            Changed = result.Changed,
        };
    }

    /// <summary>
    /// Sets a tool enabled flag in the selected policy scope by writing or removing a <c>disabled_tools</c> entry.
    /// </summary>
    /// <param name="serverKey">The server key.</param>
    /// <param name="toolName">The raw MCP tool name.</param>
    /// <param name="enabled">Whether the tool should be enabled.</param>
    /// <param name="scope">The policy scope to write, or <see langword="null" /> to use the default.</param>
    /// <param name="request">Optional path request used to resolve scope paths.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>The mutation result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> or <paramref name="toolName" /> is empty, or project scope has no project directory.</exception>
    /// <exception cref="IOException">Thrown when the policy file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when the policy file cannot be written.</exception>
    public async Task<McpManagementToolMutationResult> SetToolEnabledAsync(
        string serverKey,
        string toolName,
        bool enabled,
        McpManagementScope? scope = null,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var targetScope = scope ?? (projectDirectory is null ? McpManagementScope.Global : McpManagementScope.Project);
        if (targetScope == McpManagementScope.Project && projectDirectory is null)
        {
            throw new ArgumentException("Project policy scope requires a project directory.", nameof(scope));
        }

        var path = targetScope == McpManagementScope.Project
            ? McpPolicyWriter.GetProjectPolicyPath(projectDirectory!)
            : McpPolicyWriter.GetGlobalPolicyPath(request.Home);
        var previousTools = GetCachedTools(serverKey.Trim());
        var previousStatus = GetCachedTestStatus(serverKey.Trim());
        var previousTestedAt = GetCachedTestedAt(serverKey.Trim());
        var parent = InheritedPolicy(targetScope, request, serverKey.Trim());
        if (enabled) McpRepositoryPolicyException.ThrowIfLocked(parent?.ToolLocks.GetValueOrDefault(toolName.Trim()));
        var inherited = parent?.DisabledTools ?? [];
        McpPolicyToolMutationResult result;
        try
        {
            result = await _policyWriter.SetToolEnabledAsync(path, MapScope(targetScope), serverKey.Trim(), toolName.Trim(), enabled, inherited, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configCache?.Invalidate();
        }

        var snapshot = RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        if (previousTools.Count > 0)
        {
            UpdateCachedSnapshotWithTools(serverKey.Trim(), previousTools, previousStatus, previousTestedAt);
        }

        return new McpManagementToolMutationResult
        {
            Path = result.Path,
            Scope = MapScope(result.Scope),
            Server = result.Server,
            Tool = result.Tool,
            Enabled = result.Enabled,
            DisabledTools = snapshot.Servers.FirstOrDefault(server => string.Equals(server.Key, result.Server, StringComparison.Ordinal))?.DisabledTools ?? result.DisabledTools,
            CreatedFile = result.CreatedFile,
            Changed = result.Changed,
        };
    }

    /// <summary>
    /// Tests connectivity for one configured MCP server and updates the cached management snapshot with discovered tools.
    /// </summary>
    /// <param name="serverKey">The server key.</param>
    /// <param name="request">Optional path request used to resolve configuration and policy paths.</param>
    /// <param name="cancellationToken">A token that cancels the test.</param>
    /// <returns>The server test result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty.</exception>
    public async Task<McpManagementServerTestResult> TestServerAsync(
        string serverKey,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? projectDirectory;
        var normalizedRequest = request with { ProjectDirectory = projectDirectory, WorkspaceDirectory = workspaceDirectory };
        var snapshot = CachedSnapshot;
        if (snapshot is null || !string.Equals(snapshot.ProjectDirectory, projectDirectory, StringComparison.Ordinal)
            || !string.Equals(snapshot.WorkspaceDirectory, workspaceDirectory, StringComparison.Ordinal))
        {
            RefreshSnapshot(normalizedRequest);
        }

        McpManagementServerTestResult result;
        try
        {
            await using var runtime = CreateRuntime(request);
            var runtimeResult = await runtime.TestServerAsync(
                new McpRuntimeRequest
                {
                    ProjectDirectory = projectDirectory,
                    WorkspaceDirectory = workspaceDirectory,
                    Home = normalizedRequest.Home,
                },
                serverKey.Trim(),
                cancellationToken).ConfigureAwait(false);
            result = MapTestResult(runtimeResult);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Canceled,
                Diagnostics = [$"MCP server '{serverKey.Trim()}' test was canceled."],
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Tomlyn.TomlException)
        {
            result = new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Failed,
                Diagnostics = [McpRedactor.RedactValue(null, ex.GetBaseException().Message)],
            };
        }

        UpdateCachedSnapshotWithTestResult(result);
        return result;
    }

    /// <summary>
    /// Gets the CodeAlta-owned OAuth token cache status for one MCP server.
    /// </summary>
    internal McpOAuthTokenStatus GetOAuthStatus(string serverKey, McpManagementRequest? request = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var effective = ResolveEffectiveServer(serverKey.Trim(), request);
        if (effective is null)
        {
            return new McpOAuthTokenStatus { Server = serverKey.Trim(), HasToken = false };
        }

        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? NormalizeProjectDirectory(request.ProjectDirectory);
        return GetOAuthStatus(effective.Definition, request.Home, workspaceDirectory);
    }

    /// <summary>
    /// Runs an explicit browser OAuth login for one MCP HTTP server and updates cached status.
    /// </summary>
    /// <param name="serverKey">The MCP server key.</param>
    /// <param name="reportStatus">An optional callback that receives redacted progress messages and the login URL when available.</param>
    /// <param name="request">Optional path request used to resolve config and token-cache paths.</param>
    /// <param name="cancellationToken">A token that cancels the browser login.</param>
    /// <returns>The server test result produced after login/list-tools completes or fails.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty.</exception>
    public Task<McpManagementServerTestResult> LoginOAuthAsync(
        string serverKey,
        Action<string>? reportStatus,
        McpManagementRequest? request = null,
        CancellationToken cancellationToken = default)
        => LoginOAuthAsync(serverKey, reportStatus, reportPrompt: null, request, cancellationToken);

    /// <summary>
    /// Runs an explicit browser OAuth login for one MCP HTTP server and updates cached status, reporting the
    /// authorization address with the time the browser has to come back.
    /// </summary>
    /// <param name="serverKey">The MCP server key.</param>
    /// <param name="reportStatus">An optional callback that receives redacted progress messages and the login URL when available.</param>
    /// <param name="reportPrompt">An optional callback that receives the authorization address and when the login stops waiting for the browser.</param>
    /// <param name="request">Optional path request used to resolve config and token-cache paths.</param>
    /// <param name="cancellationToken">A token that cancels the browser login.</param>
    /// <returns>The server test result produced after login/list-tools completes or fails.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty.</exception>
    public async Task<McpManagementServerTestResult> LoginOAuthAsync(
        string serverKey,
        Action<string>? reportStatus,
        Action<McpOAuthBrowserPrompt>? reportPrompt,
        McpManagementRequest? request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? projectDirectory;
        var effective = ResolveEffectiveServer(serverKey.Trim(), request with { ProjectDirectory = projectDirectory });
        if (effective is null)
        {
            return new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Failed,
                Diagnostics = [$"MCP server '{serverKey.Trim()}' is not configured in the effective MCP configuration."],
            };
        }

        if (effective.Definition.Transport != McpTransportKind.Http)
        {
            return new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Unsupported,
                Diagnostics = [$"MCP server '{serverKey.Trim()}' does not use HTTP/SSE transport; browser OAuth is only available for remote HTTP MCP servers."],
            };
        }

        await using var runtime = CreateRuntime(request);
        var runtimeResult = await runtime.TestServerAsync(
            new McpRuntimeRequest
            {
                ProjectDirectory = projectDirectory,
                WorkspaceDirectory = workspaceDirectory,
                Home = request.Home,
                ForceOAuth = true,
                AllowOAuthBrowserLogin = true,
                OpenOAuthBrowser = true,
                OAuthStatus = reportStatus,
                OAuthPrompt = reportPrompt,
            },
            serverKey.Trim(),
            cancellationToken).ConfigureAwait(false);
        var result = MapTestResult(runtimeResult);
        RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        UpdateCachedSnapshotWithTestResult(result);
        return result;
    }

    /// <summary>
    /// Runs an OAuth login for one MCP HTTP server with the browser of another computer (a desktop that signs a node in):
    /// <paramref name="forwarded"/> is given the page to open and the loopback address that browser comes back to, and returns
    /// the callback that computer caught. The code is exchanged and the tokens are kept here.
    /// </summary>
    /// <param name="serverKey">The MCP server key.</param>
    /// <param name="forwarded">The browser of the other computer.</param>
    /// <param name="reportStatus">An optional callback that receives redacted progress messages.</param>
    /// <param name="request">Optional path request used to resolve config and token-cache paths.</param>
    /// <param name="cancellationToken">A token that cancels the login.</param>
    /// <returns>The server test result produced after login/list-tools completes or fails.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="forwarded" /> is null.</exception>
    public async Task<McpManagementServerTestResult> LoginOAuthForwardedAsync(
        string serverKey,
        McpOAuthForwardedAuthorize forwarded,
        Action<string>? reportStatus,
        McpManagementRequest? request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        ArgumentNullException.ThrowIfNull(forwarded);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? projectDirectory;
        var effective = ResolveEffectiveServer(serverKey.Trim(), request with { ProjectDirectory = projectDirectory });
        if (effective is null)
        {
            return new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Failed,
                Diagnostics = [$"MCP server '{serverKey.Trim()}' is not configured in the effective MCP configuration."],
            };
        }

        if (effective.Definition.Transport != McpTransportKind.Http)
        {
            return new McpManagementServerTestResult
            {
                Server = serverKey.Trim(),
                Status = McpManagementTestStatus.Unsupported,
                Diagnostics = [$"MCP server '{serverKey.Trim()}' does not use HTTP/SSE transport; browser OAuth is only available for remote HTTP MCP servers."],
            };
        }

        await using var runtime = CreateRuntime(request);
        var runtimeResult = await runtime.TestServerAsync(
            new McpRuntimeRequest
            {
                ProjectDirectory = projectDirectory,
                WorkspaceDirectory = workspaceDirectory,
                Home = request.Home,
                ForceOAuth = true,
                AllowOAuthBrowserLogin = true,
                OpenOAuthBrowser = false,
                OAuthStatus = reportStatus,
                OAuthForwarded = forwarded,
            },
            serverKey.Trim(),
            cancellationToken).ConfigureAwait(false);
        var result = MapTestResult(runtimeResult);
        RefreshSnapshot(request with { ProjectDirectory = projectDirectory });
        UpdateCachedSnapshotWithTestResult(result);
        return result;
    }

    /// <summary>
    /// Deletes CodeAlta-owned cached OAuth tokens for one MCP server.
    /// </summary>
    /// <param name="serverKey">The MCP server key.</param>
    /// <param name="request">Optional path request used to resolve config and token-cache paths.</param>
    /// <returns><see langword="true" /> when a cached token file existed before deletion; otherwise <see langword="false" />.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="serverKey" /> is empty.</exception>
    public bool LogoutOAuth(string serverKey, McpManagementRequest? request = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverKey);
        request ??= _lastRequest;
        request = WithDefaultHome(request);
        var effective = ResolveEffectiveServer(serverKey.Trim(), request);
        if (effective is null)
        {
            return false;
        }

        var workspaceDirectory = NormalizeProjectDirectory(request.WorkspaceDirectory) ?? NormalizeProjectDirectory(request.ProjectDirectory);
        var cache = new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(request.Home, effective.Definition, workspaceDirectory));
        var existed = cache.Exists;
        cache.Delete();
        RefreshSnapshot(request);
        return existed;
    }

    // A project list replaces the inherited list: seed its first write with the merged user and repository policy.
    // If any of those files cannot be read, refuse the write rather than treating that policy as empty.
    private McpServerPolicyOptions? InheritedPolicy(McpManagementScope scope, McpManagementRequest request, string serverKey)
    {
        if (scope != McpManagementScope.Project) return null;
        var (policy, diagnostic) = LoadPolicy(McpPolicyWriter.GetGlobalPolicyPath(request.Home), InheritedFolders(request, NormalizeProjectDirectory(request.ProjectDirectory)), null);
        if (diagnostic is not null) throw new InvalidDataException($"The inherited MCP policy cannot be read: {diagnostic}");
        return policy.Servers.GetValueOrDefault(serverKey);
    }

    private IReadOnlyList<string> InheritedFolders(McpManagementRequest request, string? projectDirectory)
        => projectDirectory is null ? [] : _configCache?.InheritedFolders(projectDirectory) ?? McpConfigDiscovery.InheritedFolders(request.InheritedProjectDirectories);

    private McpManagementRequest WithDefaultHome(McpManagementRequest request)
        => request.Home.IsUnspecified && !_home.IsUnspecified
            ? request with { Home = _home }
            : request;

    private static string? NormalizeProjectDirectory(string? projectDirectory)
        => string.IsNullOrWhiteSpace(projectDirectory) ? null : Path.GetFullPath(projectDirectory);

    private McpEffectiveServer? ResolveEffectiveServer(string serverKey, McpManagementRequest request)
    {
        var projectDirectory = NormalizeProjectDirectory(request.ProjectDirectory);
        var snapshot = _discovery.Discover(new McpConfigPathOptions
        {
            ProjectDirectory = projectDirectory,
            Home = request.Home,
            InheritedProjectDirectories = InheritedFolders(request, projectDirectory),
            ProbeWritability = false,
            BoundedRead = false,
            SessionServers = _configCache?.SessionServers ?? [],
        });
        return snapshot.EffectiveServers.FirstOrDefault(server => string.Equals(server.Definition.Key, serverKey, StringComparison.Ordinal));
    }

    private IReadOnlyList<McpManagementToolSnapshot> GetCachedTools(string serverKey)
    {
        lock (_syncRoot)
        {
            return _cachedSnapshot?.Servers.FirstOrDefault(server => string.Equals(server.Key, serverKey, StringComparison.Ordinal))?.Tools ?? [];
        }
    }

    private McpManagementTestStatus GetCachedTestStatus(string serverKey)
    {
        lock (_syncRoot)
        {
            return _cachedSnapshot?.Servers.FirstOrDefault(server => string.Equals(server.Key, serverKey, StringComparison.Ordinal))?.LastTestStatus ?? McpManagementTestStatus.NotRun;
        }
    }

    private DateTimeOffset? GetCachedTestedAt(string serverKey)
    {
        lock (_syncRoot)
        {
            return _cachedSnapshot?.Servers.FirstOrDefault(server => string.Equals(server.Key, serverKey, StringComparison.Ordinal))?.LastTestedAt;
        }
    }

    private void UpdateCachedSnapshotWithTestResult(McpManagementServerTestResult result)
    {
        UpdateCachedSnapshotWithTools(result.Server, result.Tools, result.Status, result.CompletedAt, result.Diagnostics);
    }

    private void UpdateCachedSnapshotWithTools(
        string serverKey,
        IReadOnlyList<McpManagementToolSnapshot> tools,
        McpManagementTestStatus status,
        DateTimeOffset? testedAt,
        IReadOnlyList<string>? diagnostics = null)
    {
        lock (_syncRoot)
        {
            if (_cachedSnapshot is null)
            {
                return;
            }

            var servers = _cachedSnapshot.Servers
                .Select(server =>
                {
                    if (!string.Equals(server.Key, serverKey, StringComparison.Ordinal))
                    {
                        return server;
                    }

                    var appliedTools = ApplyToolPolicy(server, tools);
                    return server with
                    {
                        Tools = appliedTools,
                        ExposedToolCount = appliedTools.Count(static tool => tool.Enabled),
                        TotalToolCount = tools.Count,
                        LastTestStatus = status,
                        LastTestedAt = testedAt,
                        Diagnostics = MergeDiagnostics(server.Diagnostics, diagnostics ?? []),
                    };
                })
                .ToArray();
            _cachedSnapshot = _cachedSnapshot with
            {
                Servers = servers,
                Summary = BuildSummaryFromServers(_cachedSnapshot.Summary, servers),
            };
        }
    }

    private static IReadOnlyList<McpManagementToolSnapshot> ApplyToolPolicy(McpManagementServerSnapshot server, IReadOnlyList<McpManagementToolSnapshot> tools)
        => tools.Select(tool => ApplyToolPolicy(server, tool)).ToArray();

    private static McpManagementToolSnapshot ApplyToolPolicy(McpManagementServerSnapshot server, McpManagementToolSnapshot tool)
    {
        var disabledReason = GetToolDisabledReason(server, tool.Name);
        return tool with
        {
            Enabled = disabledReason is null && server.PolicyEnabled != false,
            Availability = disabledReason is null && server.PolicyEnabled != false ? "available" : "disabled_by_policy",
            Diagnostic = disabledReason,
        };
    }

    private static string? GetToolDisabledReason(McpManagementServerSnapshot server, string toolName)
    {
        if (server.PolicyEnabled == false)
        {
            return $"MCP server '{server.Key}' is disabled by policy.";
        }

        if (server.AllowedTools.Count > 0 && !server.AllowedTools.Contains(toolName, StringComparer.Ordinal))
        {
            return $"MCP tool '{toolName}' on server '{server.Key}' is not in the policy allowed_tools list.";
        }

        if (server.DisabledTools.Contains(toolName, StringComparer.Ordinal))
        {
            return $"MCP tool '{toolName}' on server '{server.Key}' is disabled by policy.";
        }

        return null;
    }

    private static IReadOnlyList<string> MergeDiagnostics(IReadOnlyList<string> existing, IReadOnlyList<string> latest)
        => latest.Count == 0 ? existing : existing.Concat(latest).Distinct(StringComparer.Ordinal).ToArray();

    private static McpManagementSummary BuildSummaryFromServers(McpManagementSummary current, IReadOnlyList<McpManagementServerSnapshot> servers)
        => current with
        {
            ExposedToolCount = servers.Sum(static server => server.ExposedToolCount),
            TotalToolCount = servers.Sum(static server => server.TotalToolCount),
        };

    private static McpManagementServerTestResult MapTestResult(McpRuntimeServerTestResult result)
    {
        var diagnostics = result.Diagnostics.Select(static diagnostic => McpRedactor.RedactValue(null, diagnostic.Message)).ToArray();
        return new McpManagementServerTestResult
        {
            Server = result.Server,
            Status = MapTestStatus(result.Diagnostics),
            Tools = result.Tools.Select(MapTool).ToArray(),
            Diagnostics = diagnostics,
        };
    }

    private static McpManagementTestStatus MapTestStatus(IReadOnlyList<McpRuntimeDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
        {
            return McpManagementTestStatus.Succeeded;
        }

        if (diagnostics.Any(static diagnostic => string.Equals(diagnostic.Code, "unsupported_transport", StringComparison.Ordinal)))
        {
            return McpManagementTestStatus.Unsupported;
        }

        if (diagnostics.Any(static diagnostic => diagnostic.Code is "server_startup_timeout" or "oauth_login_timeout"))
        {
            return McpManagementTestStatus.TimedOut;
        }

        return McpManagementTestStatus.Failed;
    }

    private static McpManagementToolSnapshot MapTool(McpRuntimeTool tool)
        => new()
        {
            Name = tool.Name,
            Title = tool.Title,
            Description = tool.Description,
            Alias = tool.Alias,
            Enabled = tool.Enabled,
            Availability = tool.Enabled ? "available" : "disabled_by_policy",
            Diagnostic = tool.DisabledReason,
        };

    private (McpPolicyOptions Policy, string? Diagnostic) LoadPolicy(string globalPolicyPath, IReadOnlyList<string> inherited, string? projectPolicyPath)
    {
        try
        {
            return ((_configCache?.PolicyLoader ?? _policyLoader).Load(globalPolicyPath, [.. inherited.Select(McpPolicyWriter.GetProjectPolicyPath)], projectPolicyPath), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Tomlyn.TomlException)
        {
            return (new McpPolicyOptions(), ex.GetBaseException().Message);
        }
    }

    private static IReadOnlyList<McpManagementServerSnapshot> BuildServers(
        McpConfigSnapshot configSnapshot,
        McpPolicyOptions policy,
        IReadOnlyList<McpManagementConfigSourceSnapshot> sources,
        McpHome home,
        string? workspaceDirectory,
        IReadOnlyList<string> inherited)
    {
        var rows = new List<McpManagementServerSnapshot>();
        foreach (var source in sources.Where(static source => !source.Exists || !source.IsValid))
        {
            var name = GetSourceName(MapScope(source.Scope), MapOrigin(source.Origin), source.Path, home);
            rows.Add(new McpManagementServerSnapshot
            {
                Key = source.IsReadOnly ? $"{FormatScope(source.Scope)}-{source.Origin.ToString().ToLowerInvariant()}-config" : $"{FormatScope(source.Scope)}-config",
                DisplayName = source.IsReadOnly ? name : $"{FormatScope(source.Scope)} MCP config",
                State = source.Exists ? McpManagementServerState.InvalidConfig : McpManagementServerState.MissingConfig,
                StateReason = source.Exists ? "Invalid JSON configuration" : "Config file is missing",
                SourceScope = source.Scope,
                SourcePath = source.Path,
                SourceName = name,
                SourceOrigin = source.Origin,
                SourceFormat = source.Format,
                Diagnostics = string.IsNullOrWhiteSpace(source.Diagnostic) ? [] : [source.Diagnostic!],
            });
        }

        foreach (var server in configSnapshot.EffectiveServers)
        {
            rows.Add(MapServer(server, policy, McpManagementServerState.Configured, home, workspaceDirectory));
        }

        foreach (var shadowed in configSnapshot.ShadowedServers)
        {
            rows.Add(MapShadowedServer(shadowed, policy, home, workspaceDirectory));
        }

        foreach (var skipped in configSnapshot.ExternalSources.SelectMany(static source => source.SkippedServers))
        {
            rows.Add(new McpManagementServerSnapshot
            {
                Key = skipped.Key,
                DisplayName = skipped.Key,
                State = McpManagementServerState.Unsupported,
                StateReason = skipped.Reason switch
                {
                    McpSkipReason.InputVariable => "Needs a value Visual Studio Code asks for",
                    McpSkipReason.UnknownVariable => "Uses a variable CodeAlta does not resolve",
                    McpSkipReason.EnvironmentFile => "Reads its environment from a file",
                    _ => "Invalid definition",
                },
                UnsupportedReason = skipped.Reason switch
                {
                    McpSkipReason.InputVariable => "input_variable",
                    McpSkipReason.UnknownVariable => "unknown_variable",
                    McpSkipReason.EnvironmentFile => "environment_file",
                    _ => "invalid",
                },
                SourceScope = MapScope(skipped.Scope),
                SourcePath = skipped.Path,
                SourceName = GetSourceName(skipped.Scope, skipped.Origin, skipped.Path, home),
                SourceOrigin = MapOrigin(skipped.Origin),
                Diagnostics = [skipped.Message],
            });
        }

        var inheritedFiles = sources.Where(static source => source.InheritedIndex.HasValue)
            .ToDictionary(static source => source.Path, static source => source.InheritedIndex!.Value, StringComparer.Ordinal);
        return rows.Select(row => row.SourcePath is { } path && inheritedFiles.TryGetValue(path, out var index)
                ? row with { InheritedIndex = index, InheritedFrom = new DirectoryInfo(inherited[index]).Name } : row)
            .OrderBy(static row => GetStateSort(row.State))
            .ThenBy(static row => row.Key, StringComparer.Ordinal)
            .ToArray();
    }

    private static McpManagementServerSnapshot MapServer(McpEffectiveServer effective, McpPolicyOptions policy, McpManagementServerState defaultState, McpHome home, string? workspaceDirectory)
    {
        var definition = effective.Definition;
        policy.Servers.TryGetValue(definition.Key, out var serverPolicy);
        var policyEnabled = serverPolicy?.Enabled ?? policy.Enabled;
        var state = policyEnabled ? defaultState : McpManagementServerState.Disabled;
        var oauthStatus = GetOAuthStatus(definition, home, workspaceDirectory);
        return new McpManagementServerSnapshot
        {
            Key = definition.Key,
            DisplayName = definition.Key,
            State = state,
            StateReason = state == McpManagementServerState.Disabled ? "Disabled by policy" : "Configured; runtime connection not started",
            Transport = MapTransport(definition.Transport),
            SourceScope = MapScope(definition.SourceScope),
            SourcePath = definition.SourcePath,
            SourceName = GetSourceName(definition.SourceScope, definition.SourceOrigin, definition.SourcePath, home),
            SourceOrigin = MapOrigin(definition.SourceOrigin),
            SourceFormat = MapFormat(definition.SourceFlavor),
            OverridesGlobal = effective.OverridesGlobal,
            ShadowedGlobalPath = effective.ShadowedGlobalDefinition?.SourcePath,
            Command = definition.Transport == McpTransportKind.Stdio ? definition.Command : null,
            Args = definition.Transport == McpTransportKind.Stdio ? McpRedactor.RedactArguments(definition.Args) : [],
            EditableArgs = definition.Transport == McpTransportKind.Stdio ? definition.Args.ToArray() : [],
            Cwd = definition.Cwd,
            Env = definition.Env.Count > 0 ? McpRedactor.RedactDictionary(definition.Env) : new Dictionary<string, string>(StringComparer.Ordinal),
            EditableEnv = definition.Env.Count > 0 ? new Dictionary<string, string>(definition.Env, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
            Url = definition.Transport == McpTransportKind.Http ? McpRedactor.RedactUrl(definition.Url) : null,
            EditableUrl = definition.Transport == McpTransportKind.Http ? definition.Url : null,
            Headers = definition.Headers.Count > 0 ? McpRedactor.RedactDictionary(definition.Headers) : new Dictionary<string, string>(StringComparer.Ordinal),
            EditableHeaders = definition.Headers.Count > 0 ? new Dictionary<string, string>(definition.Headers, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
            OAuthAvailable = definition.Transport == McpTransportKind.Http,
            OAuthConfigured = definition.OAuth?.Enabled == true,
            OAuthTokenCached = oauthStatus.HasToken,
            OAuthTokenExpiresAt = oauthStatus.ExpiresAt,
            PolicyEnabled = policyEnabled,
            PolicyRequired = serverPolicy?.Required,
            PolicyActivate = serverPolicy?.Activate,
            DirectExposure = serverPolicy?.DirectExposure ?? policy.DirectExposure,
            DirectTools = serverPolicy?.DirectTools ?? [],
            AllowedTools = serverPolicy?.AllowedTools ?? [],
            DisabledTools = serverPolicy?.DisabledTools ?? [],
            DisabledByRepository = serverPolicy?.DisabledByRepository,
            ToolLocks = serverPolicy?.ToolLocks ?? ReadOnlyDictionary<string, string>.Empty,
            StartupTimeoutMs = serverPolicy?.StartupTimeoutMs,
            ToolTimeoutMs = serverPolicy?.ToolTimeoutMs,
            Diagnostics = effective.OverridesGlobal ? [$"Project config overrides global definition at {effective.ShadowedGlobalDefinition?.SourcePath}."] : [],
        };
    }

    private static McpManagementServerSnapshot MapShadowedServer(McpShadowedServer shadowed, McpPolicyOptions policy, McpHome home, string? workspaceDirectory)
    {
        var definition = shadowed.Definition;
        var winner = shadowed.OverriddenBy;
        // The wording of a global definition under a project one is the one this had before other files were read.
        var byProject = definition.SourceScope == McpConfigScope.Global && winner.SourceScope == McpConfigScope.Project;
        policy.Servers.TryGetValue(definition.Key, out var serverPolicy);
        var oauthStatus = GetOAuthStatus(definition, home, workspaceDirectory);
        return new McpManagementServerSnapshot
        {
            Key = definition.Key,
            DisplayName = definition.Key,
            State = McpManagementServerState.Shadowed,
            StateReason = byProject ? "Shadowed by project config" : $"Shadowed by {GetSourceName(winner.SourceScope, winner.SourceOrigin, winner.SourcePath, home)}",
            Transport = MapTransport(definition.Transport),
            SourceScope = MapScope(definition.SourceScope),
            SourcePath = definition.SourcePath,
            SourceName = GetSourceName(definition.SourceScope, definition.SourceOrigin, definition.SourcePath, home),
            SourceOrigin = MapOrigin(definition.SourceOrigin),
            OverriddenByPath = winner.SourcePath,
            SourceFormat = MapFormat(definition.SourceFlavor),
            Command = definition.Transport == McpTransportKind.Stdio ? definition.Command : null,
            Args = definition.Transport == McpTransportKind.Stdio ? McpRedactor.RedactArguments(definition.Args) : [],
            EditableArgs = definition.Transport == McpTransportKind.Stdio ? definition.Args.ToArray() : [],
            Cwd = definition.Cwd,
            Env = definition.Env.Count > 0 ? McpRedactor.RedactDictionary(definition.Env) : new Dictionary<string, string>(StringComparer.Ordinal),
            EditableEnv = definition.Env.Count > 0 ? new Dictionary<string, string>(definition.Env, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
            Url = definition.Transport == McpTransportKind.Http ? McpRedactor.RedactUrl(definition.Url) : null,
            EditableUrl = definition.Transport == McpTransportKind.Http ? definition.Url : null,
            Headers = definition.Headers.Count > 0 ? McpRedactor.RedactDictionary(definition.Headers) : new Dictionary<string, string>(StringComparer.Ordinal),
            EditableHeaders = definition.Headers.Count > 0 ? new Dictionary<string, string>(definition.Headers, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
            OAuthAvailable = definition.Transport == McpTransportKind.Http,
            OAuthConfigured = definition.OAuth?.Enabled == true,
            OAuthTokenCached = oauthStatus.HasToken,
            OAuthTokenExpiresAt = oauthStatus.ExpiresAt,
            PolicyEnabled = serverPolicy?.Enabled ?? policy.Enabled,
            PolicyRequired = serverPolicy?.Required,
            PolicyActivate = serverPolicy?.Activate,
            DirectExposure = serverPolicy?.DirectExposure ?? policy.DirectExposure,
            DirectTools = serverPolicy?.DirectTools ?? [],
            AllowedTools = serverPolicy?.AllowedTools ?? [],
            DisabledTools = serverPolicy?.DisabledTools ?? [],
            DisabledByRepository = serverPolicy?.DisabledByRepository,
            ToolLocks = serverPolicy?.ToolLocks ?? ReadOnlyDictionary<string, string>.Empty,
            Diagnostics = [byProject
                ? "This global definition is ignored because a project server uses the same key."
                : $"This definition is ignored because {winner.SourcePath} defines a server with the same key."],
        };
    }

    // The name a list shows for the file of a definition.
    private static string GetSourceName(McpConfigScope scope, McpConfigOrigin origin, string path, McpHome home)
        => (origin, scope) switch
        {
            (McpConfigOrigin.Common, _) => ".mcp.json",
            (McpConfigOrigin.Vscode, _) => ".vscode/mcp.json",
            (McpConfigOrigin.Copilot, McpConfigScope.Project) => ".github/mcp.json",
            (McpConfigOrigin.Copilot, _) => home.OtherToolsHome is { } root && string.Equals(path, Path.Combine(root, ".copilot", "mcp-config.json"),
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ? "~/.copilot/mcp-config.json" : path,
            (_, McpConfigScope.Project) => ".alta/mcp.json",
            _ => "~/.alta/mcp.json",
        };

    private static McpManagementConfigOrigin MapOrigin(McpConfigOrigin origin)
        => origin switch
        {
            McpConfigOrigin.Common => McpManagementConfigOrigin.Common,
            McpConfigOrigin.Copilot => McpManagementConfigOrigin.Copilot,
            McpConfigOrigin.Vscode => McpManagementConfigOrigin.Vscode,
            _ => McpManagementConfigOrigin.CodeAlta,
        };

    private static McpConfigOrigin MapOrigin(McpManagementConfigOrigin origin)
        => origin switch
        {
            McpManagementConfigOrigin.Common => McpConfigOrigin.Common,
            McpManagementConfigOrigin.Copilot => McpConfigOrigin.Copilot,
            McpManagementConfigOrigin.Vscode => McpConfigOrigin.Vscode,
            _ => McpConfigOrigin.CodeAlta,
        };

    private static McpOAuthTokenStatus GetOAuthStatus(McpServerDefinition definition, McpHome home, string? workspaceDirectory)
    {
        if (definition.Transport != McpTransportKind.Http)
        {
            return new McpOAuthTokenStatus { Server = definition.Key, HasToken = false };
        }

        var cache = new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(home, definition, workspaceDirectory), definition.OAuth?.ClientId);
        try
        {
            // A snapshot is built synchronously: the file is read so, without blocking on an asynchronous read.
            return cache.GetStatus(definition.Key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new McpOAuthTokenStatus { Server = definition.Key, HasToken = false, Path = cache.Path };
        }
    }

    private static McpManagementSummary BuildSummary(
        McpConfigSnapshot configSnapshot,
        IReadOnlyList<McpManagementConfigSourceSnapshot> sources,
        IReadOnlyList<McpManagementServerSnapshot> servers,
        string globalPolicyPath,
        string? projectPolicyPath)
    {
        var configured = servers.Count(static server => server.State is McpManagementServerState.Configured or McpManagementServerState.Disabled);
        var active = servers.Count(static server => server.State == McpManagementServerState.Configured && server.PolicyEnabled != false);
        var unavailable = servers.Count(static server => server.State is McpManagementServerState.Disabled or McpManagementServerState.InvalidConfig);
        return new McpManagementSummary
        {
            HasConfiguration = sources.Any(static source => source.Exists) || File.Exists(globalPolicyPath) || (!string.IsNullOrWhiteSpace(projectPolicyPath) && File.Exists(projectPolicyPath)),
            ConfiguredServerCount = configSnapshot.EffectiveServers.Count,
            ActiveServerCount = active,
            UnavailableServerCount = unavailable,
            InvalidSourceCount = sources.Count(static source => source.Exists && !source.IsValid),
            MissingSourceCount = sources.Count(static source => !source.Exists),
            ShadowedServerCount = configSnapshot.ShadowedServers.Count,
            ExposedToolCount = 0,
            TotalToolCount = 0,
        };
    }

    private static McpManagementConfigSourceSnapshot MapSource(McpConfigSource source)
        => new()
        {
            Scope = MapScope(source.Scope),
            Origin = MapOrigin(source.Origin),
            InheritedIndex = source.InheritedIndex,
            Path = source.Path,
            Exists = source.Exists,
            DirectoryExists = source.DirectoryExists,
            IsWritable = source.IsWritable,
            Format = source.Flavor is { } flavor ? MapFormat(flavor) : null,
            RootKey = source.RootKey,
            IsValid = source.IsValid,
            Diagnostic = source.Diagnostic,
            ServerKeys = source.Servers.Select(static server => server.Key).OrderBy(static key => key, StringComparer.Ordinal).ToArray(),
        };

    private static McpManagementPolicySnapshot MapPolicy(McpPolicyOptions policy, string globalPath, string? projectPath, string? diagnostic)
        => new()
        {
            GlobalPath = globalPath,
            ProjectPath = projectPath,
            Enabled = policy.Enabled,
            ConnectOnStartup = policy.ConnectOnStartup,
            StartupTimeoutMs = policy.StartupTimeoutMs,
            ToolTimeoutMs = policy.ToolTimeoutMs,
            MaxToolOutputChars = policy.MaxToolOutputChars,
            DiscoverInPrompt = policy.DiscoverInPrompt,
            PromptMaxServers = policy.PromptMaxServers,
            PromptMaxTools = policy.PromptMaxTools,
            DirectExposure = policy.DirectExposure,
            PreferredWriteScope = policy.PreferredWriteScope,
            Diagnostic = diagnostic,
        };

    private static int GetStateSort(McpManagementServerState state)
        => state switch
        {
            McpManagementServerState.InvalidConfig => 0,
            McpManagementServerState.Configured => 1,
            McpManagementServerState.Disabled => 2,
            McpManagementServerState.Shadowed => 3,
            McpManagementServerState.MissingConfig => 4,
            McpManagementServerState.Unsupported => 5,
            _ => 9,
        };

    private static McpManagementScope ResolveWriteScope(McpManagementScope? scope, string? projectDirectory, string parameterName)
    {
        var targetScope = scope ?? (projectDirectory is null ? McpManagementScope.Global : McpManagementScope.Project);
        if (targetScope == McpManagementScope.Project && projectDirectory is null)
        {
            throw new ArgumentException("Project JSON config scope requires a project directory.", parameterName);
        }

        return targetScope;
    }

    private static string GetJsonConfigPath(McpManagementScope scope, string? projectDirectory, McpHome home)
        => scope == McpManagementScope.Project
            ? McpConfigDiscovery.GetProjectConfigPath(projectDirectory ?? throw new ArgumentException("Project JSON config scope requires a project directory.", nameof(projectDirectory)))
            : McpConfigDiscovery.GetGlobalConfigPath(home);

    private static McpServerDefinition ToServerDefinition(McpManagementServerEdit edit, McpManagementScope scope, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(edit.Key, nameof(edit));
        var key = edit.Key.Trim();
        var isStdio = edit.Transport == McpManagementTransport.Stdio;
        var command = string.IsNullOrWhiteSpace(edit.Command) ? null : edit.Command.Trim();
        var url = string.IsNullOrWhiteSpace(edit.Url) ? null : edit.Url.Trim();
        if (isStdio && string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("A stdio MCP server requires a command.", nameof(edit));
        }

        if (!isStdio && string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("An HTTP/SSE MCP server requires a URL.", nameof(edit));
        }

        return new McpServerDefinition
        {
            Key = key,
            Transport = isStdio ? McpTransportKind.Stdio : McpTransportKind.Http,
            SourceScope = MapScope(scope),
            SourcePath = path,
            SourceFlavor = McpConfigFlavor.CodeAlta,
            Command = isStdio ? command : null,
            Args = isStdio ? edit.Args.Where(static value => !string.IsNullOrWhiteSpace(value)).Select(static value => value.Trim()).ToArray() : [],
            Cwd = isStdio && !string.IsNullOrWhiteSpace(edit.Cwd) ? edit.Cwd.Trim() : null,
            Env = isStdio ? TrimDictionary(edit.Env) : new Dictionary<string, string>(StringComparer.Ordinal),
            Url = isStdio ? null : url,
            Headers = isStdio ? new Dictionary<string, string>(StringComparer.Ordinal) : TrimDictionary(edit.Headers),
        };
    }

    private static IReadOnlyDictionary<string, string> TrimDictionary(IReadOnlyDictionary<string, string> values)
        => values
            .Where(static item => !string.IsNullOrWhiteSpace(item.Key))
            .ToDictionary(static item => item.Key.Trim(), static item => item.Value, StringComparer.Ordinal);

    private static McpManagementScope MapScope(McpConfigScope scope)
        => scope == McpConfigScope.Project ? McpManagementScope.Project : McpManagementScope.Global;

    private static McpConfigScope MapScope(McpManagementScope scope)
        => scope == McpManagementScope.Project ? McpConfigScope.Project : McpConfigScope.Global;

    private static McpManagementConfigFormat MapFormat(McpConfigFlavor flavor)
        => flavor switch
        {
            McpConfigFlavor.Copilot => McpManagementConfigFormat.Copilot,
            McpConfigFlavor.Vscode => McpManagementConfigFormat.Vscode,
            McpConfigFlavor.Claude => McpManagementConfigFormat.Claude,
            McpConfigFlavor.Intellij => McpManagementConfigFormat.Intellij,
            _ => McpManagementConfigFormat.CodeAlta,
        };

    private static McpManagementTransport MapTransport(McpTransportKind transport)
        => transport == McpTransportKind.Http ? McpManagementTransport.Http : McpManagementTransport.Stdio;

    private static string FormatFlavor(McpConfigFlavor flavor)
        => flavor switch
        {
            McpConfigFlavor.Copilot => "copilot",
            McpConfigFlavor.Vscode => "vscode",
            McpConfigFlavor.Claude => "claude",
            McpConfigFlavor.Intellij => "intellij",
            _ => "codealta",
        };

    private static string FormatScope(McpManagementScope scope)
        => scope == McpManagementScope.Project ? "project" : "global";
}
