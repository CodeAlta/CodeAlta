using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Mcp;

internal enum McpConfigScope
{
    Global,
    Project,
}

internal enum McpConfigFlavor
{
    CodeAlta,
    Copilot,
    Vscode,
    Claude,
    Intellij,
}

// Whose file a definition comes from. CodeAlta writes only its own; the others are read where another tool keeps them.
internal enum McpConfigOrigin
{
    // <project>/.alta/mcp.json, ~/.alta/mcp.json
    CodeAlta,

    // <project>/.mcp.json, the file several tools share
    Common,

    // <project>/.github/mcp.json, ~/.copilot/mcp-config.json
    Copilot,

    // <project>/.vscode/mcp.json
    Vscode,
}

internal enum McpTransportKind
{
    Stdio,
    Http,
}

// Why a server of a file of another tool is left out.
internal enum McpSkipReason
{
    // The definition is not one CodeAlta can read (no command and no URL, an unknown transport, a field of the wrong type).
    Invalid,

    // It uses ${input:...}, a value Visual Studio Code asks the user for.
    InputVariable,

    // It uses a variable CodeAlta does not know.
    UnknownVariable,

    // It takes its environment from a file (envFile).
    EnvironmentFile,
}

internal sealed record McpServerDefinition
{
    public required string Key { get; init; }

    public required McpTransportKind Transport { get; init; }

    public required McpConfigScope SourceScope { get; init; }

    public required string SourcePath { get; init; }

    public required McpConfigFlavor SourceFlavor { get; init; }

    public McpConfigOrigin SourceOrigin { get; init; }

    public string? Command { get; init; }

    public IReadOnlyList<string> Args { get; init; } = [];

    public string? Cwd { get; init; }

    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string? Url { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public McpOAuthOptions? OAuth { get; init; }

    // Set when an external definition resolved ${workspaceFolder} or ${workspaceFolderBasename} during discovery,
    // so caches still know its resolved fields depend on the workspace folder.
    public bool UsesWorkspaceFolder { get; init; }

    // Normalized external fields with folder placeholders kept unexpanded so runtime expansion happens in one pass
    // (preventing double-expansion when a folder path contains ${...}) and follows the session's active workspace (worktree).
    [System.Text.Json.Serialization.JsonIgnore]
    internal McpExternalTemplate? ExternalTemplate { get; init; }
}

internal sealed record McpExternalTemplate
{
    public string? Command { get; init; }

    public IReadOnlyList<string> Args { get; init; } = [];

    public string? Cwd { get; init; }

    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string? Url { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    // For an inherited external file (.mcp.json of a parent repository), pins folder resolution to that repository.
    public string? FixedWorkspaceDirectory { get; init; }
}

internal sealed record McpConfigSource
{
    public int? InheritedIndex { get; init; }

    public required McpConfigScope Scope { get; init; }

    public required string Path { get; init; }

    public bool Exists { get; init; }

    public bool DirectoryExists { get; init; }

    public bool IsWritable { get; init; }

    public McpConfigFlavor? Flavor { get; init; }

    public string? RootKey { get; init; }

    public bool IsValid { get; init; } = true;

    public string? Diagnostic { get; init; }

    public IReadOnlyList<McpServerDefinition> Servers { get; init; } = [];

    public McpConfigOrigin Origin { get; init; }

    // The servers of a file of another tool that are left out; a file of CodeAlta is invalid as a whole instead.
    public IReadOnlyList<McpSkippedServer> SkippedServers { get; init; } = [];
}

internal sealed record McpSkippedServer
{
    public required string Key { get; init; }

    public required McpConfigScope Scope { get; init; }

    public required McpConfigOrigin Origin { get; init; }

    public required string Path { get; init; }

    public required McpSkipReason Reason { get; init; }

    // Names the field or the variable; never holds a value of the definition.
    public required string Message { get; init; }
}

internal sealed record McpEffectiveServer
{
    public int? InheritedIndex { get; init; }

    public required McpServerDefinition Definition { get; init; }

    public bool OverridesGlobal { get; init; }

    public McpServerDefinition? ShadowedGlobalDefinition { get; init; }
}

// A definition that is not used because a source that comes first defines the same key.
internal sealed record McpShadowedServer
{
    public required McpServerDefinition Definition { get; init; }

    public required McpServerDefinition OverriddenBy { get; init; }
}

internal sealed record McpConfigSnapshot
{
    // The two files CodeAlta writes: global first, then the project one when a project is given.
    public IReadOnlyList<McpConfigSource> Sources { get; init; } = [];

    // The files of other tools that exist, in the order they are applied. CodeAlta never writes them.
    public IReadOnlyList<McpConfigSource> ExternalSources { get; init; } = [];

    public IReadOnlyList<McpEffectiveServer> EffectiveServers { get; init; } = [];

    public IReadOnlyList<McpShadowedServer> ShadowedServers { get; init; } = [];

    public McpConfigScope DefaultWriteScope { get; init; }
}

internal sealed record McpConfigPathOptions
{
    public bool ProbeWritability { get; init; } = true;

    // Whether the files of CodeAlta are read with the bounded reader; null reads them so when writability is not probed.
    // The runtime, which never writes them, reads them whole without probing.
    public bool? BoundedRead { get; init; }

    public string? UserHomeDirectory { get; init; }

    // The CodeAlta root in place of <home>/.alta (McpHome.CodeAltaRoot).
    public string? CodeAltaRoot { get; init; }

    public McpHome Home
    {
        get => new(UserHomeDirectory, CodeAltaRoot) { ResolveCopilotFolder = _resolveCopilotFolder };
        init => (UserHomeDirectory, CodeAltaRoot, _resolveCopilotFolder) = (value.UserHomeDirectory, value.CodeAltaRoot, value.ResolveCopilotFolder);
    }

    private readonly Func<string?>? _resolveCopilotFolder;

    public string? ProjectDirectory { get; init; }

    // The folders the project inherits its setup from, the nearest first (a sub-project of a monorepo: its repository):
    // their files are read after those of the project, whose servers win on a name. They are never written.
    public IReadOnlyList<string> InheritedProjectDirectories { get; init; } = [];

    // The servers a host was given in memory for its sessions (McpPlugin.AddSessionServers): a source of the project that no
    // file holds, read after the file of CodeAlta of the project.
    public IReadOnlyList<McpServerDefinition> SessionServers { get; init; } = [];

    private readonly IReadOnlyList<McpServerDefinition>? _builtInServers;

    // The servers CodeAlta knows without a file (Safari's own, on a Mac), below every file: a definition of the same key in
    // a file wins. Those of this computer for the home of the user, none for another home (a separate profile, a test).
    public IReadOnlyList<McpServerDefinition> BuiltInServers
    {
        get => _builtInServers ?? (UserHomeDirectory is null && CodeAltaRoot is null ? McpBuiltInServers.ForThisComputer() : []);
        init => _builtInServers = value;
    }
}

internal sealed record McpConfigMutationResult
{
    public required string Path { get; init; }

    public required McpConfigScope Scope { get; init; }

    public required McpConfigFlavor Flavor { get; init; }

    public bool CreatedFile { get; init; }

    public bool Changed { get; init; }
}

internal sealed record McpConfigDocument
{
    public required JsonObject Root { get; init; }

    public required McpConfigFlavor Flavor { get; init; }

    public required string RootKey { get; init; }
}
