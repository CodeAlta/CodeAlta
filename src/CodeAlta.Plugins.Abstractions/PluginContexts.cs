using CodeAlta.Agent;
using XenoAtom.Logging;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// Identifies where a plugin was loaded from and where its contributions apply by default.
/// </summary>
/// <remarks>
/// The runtime sets this value from the plugin load location. Plugin authors do not choose their own scope.
/// Plugins loaded from the user plugin directory are global; plugins loaded from a project-local plugin
/// directory are project-scoped.
/// </remarks>
public enum PluginScope
{
    /// <summary>
    /// The plugin was loaded from the user-wide plugin location and applies globally.
    /// </summary>
    Global,

    /// <summary>
    /// The plugin was loaded from a project-local plugin location and applies only to that project by default.
    /// </summary>
    Project,
}

/// <summary>
/// Describes the CodeAlta host seen by a plugin.
/// </summary>
public sealed record PluginHostInfo
{
    /// <summary>Gets the application name.</summary>
    public required string ApplicationName { get; init; }

    /// <summary>Gets the application version.</summary>
    public required string Version { get; init; }

    /// <summary>Gets the host API version exposed to plugins.</summary>
    public required string HostApiVersion { get; init; }

    /// <summary>Gets the user data directory.</summary>
    public required string UserDataDirectory { get; init; }

    /// <summary>Gets the current working directory, when known.</summary>
    public string? CurrentWorkingDirectory { get; init; }

    /// <summary>Gets a value indicating whether an interactive UI is available.</summary>
    public bool HasInteractiveUi { get; init; }

    /// <summary>Gets a value indicating whether the host is running in headless mode.</summary>
    public bool IsHeadless { get; init; }

    /// <summary>Gets a value indicating whether plugins are in the bootstrap phase.</summary>
    public bool IsBootstrapPhase { get; init; }

    /// <summary>
    /// Gets a value indicating whether this is the developer instance (<c>--dev</c>), which runs beside the normal instance on the
    /// same profile: a plugin that listens on a fixed port takes another one there.
    /// </summary>
    public bool IsDeveloper { get; init; }

    /// <summary>
    /// Gets the CodeAlta application that hosts the plugin, or <see cref="PluginFrontends.None"/> for a host
    /// without a user interface.
    /// </summary>
    public PluginFrontends Frontend { get; init; }
}

/// <summary>
/// Runtime context attached to a plugin by the host.
/// </summary>
public sealed class PluginRuntimeContext
{
    private bool _isValid = true;

    /// <summary>Gets the plugin descriptor.</summary>
    public required PluginDescriptor Plugin { get; init; }

    /// <summary>Gets host information.</summary>
    public required PluginHostInfo Host { get; init; }

    /// <summary>Gets the plugin logger.</summary>
    public required Logger Logger { get; init; }

    /// <summary>Gets host services.</summary>
    public required IPluginServices Services { get; init; }

    /// <summary>Gets the plugin package directory.</summary>
    public required string PackageDirectory { get; init; }

    /// <summary>
    /// Gets the runtime-assigned plugin scope.
    /// </summary>
    /// <remarks>
    /// This value is determined by where the runtime loaded the plugin from, such as <c>~/.alta/plugins</c>
    /// for global plugins or <c>{project}/.alta/plugins</c> for project-scoped plugins.
    /// </remarks>
    public PluginScope Scope { get; init; } = PluginScope.Global;

    /// <summary>Gets the project identifier for a project-scoped plugin, when known.</summary>
    public string? ScopeProjectId { get; init; }

    /// <summary>Gets the project path for a project-scoped plugin, when known.</summary>
    public string? ScopeProjectPath { get; init; }

    /// <summary>Gets a lifetime cancellation token cancelled when the plugin is deactivated.</summary>
    public CancellationToken LifetimeCancellationToken { get; init; }

    /// <summary>Gets a value indicating whether this plugin is global.</summary>
    public bool IsGlobalScope => Scope == PluginScope.Global;

    /// <summary>Gets a value indicating whether this plugin is project-scoped.</summary>
    public bool IsProjectScope => Scope == PluginScope.Project;

    /// <summary>Gets a value indicating whether this context is still valid.</summary>
    public bool IsValid => _isValid && !LifetimeCancellationToken.IsCancellationRequested;

    /// <summary>Invalidates the context after deactivation or reload.</summary>
    public void Invalidate() => _isValid = false;

    /// <summary>
    /// Determines whether this plugin scope applies to a project.
    /// </summary>
    /// <param name="projectId">The project identifier to test.</param>
    /// <param name="projectPath">The project path to test.</param>
    /// <returns><see langword="true"/> when a global plugin applies, or when a project-scoped plugin matches the supplied project.</returns>
    public bool AppliesToProject(string? projectId, string? projectPath)
    {
        if (Scope == PluginScope.Global)
        {
            return true;
        }

        return MatchesScopedProject(projectId, projectPath);
    }

    /// <summary>
    /// Determines whether this plugin scope applies to a project, as <see cref="AppliesToProject(string?, string?)"/>
    /// does, a sub-project of a monorepo included: a plugin of the folder of a project the sub-project inherits its setup
    /// from (its repository) applies to it.
    /// </summary>
    /// <param name="projectId">The project identifier to test.</param>
    /// <param name="projectPath">The project path to test.</param>
    /// <param name="inheritedRoots">The folders the project inherits its setup from, the nearest first; empty for a project that is no sub-project.</param>
    /// <returns><see langword="true"/> when the plugin applies to the project or to a folder it inherits from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="inheritedRoots"/> is <see langword="null"/>.</exception>
    public bool AppliesToProject(string? projectId, string? projectPath, IReadOnlyList<string> inheritedRoots)
    {
        ArgumentNullException.ThrowIfNull(inheritedRoots);
        return AppliesToProject(projectId, projectPath) || inheritedRoots.Any(root => MatchesScopedProject(null, root));
    }

    /// <summary>Throws when the context is no longer valid.</summary>
    /// <exception cref="ObjectDisposedException">Thrown when the context is invalid.</exception>
    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw new ObjectDisposedException(nameof(PluginRuntimeContext), "The plugin runtime context is no longer valid.");
        }
    }

    private bool MatchesScopedProject(string? projectId, string? projectPath)
    {
        if (!string.IsNullOrWhiteSpace(ScopeProjectId) &&
            !string.IsNullOrWhiteSpace(projectId) &&
            string.Equals(ScopeProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(ScopeProjectPath) &&
            !string.IsNullOrWhiteSpace(projectPath))
        {
            var scopedPath = Path.GetFullPath(ScopeProjectPath);
            var candidatePath = Path.GetFullPath(projectPath);
            return string.Equals(scopedPath, candidatePath, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}

/// <summary>
/// Base context for plugin operations.
/// </summary>
public abstract class PluginOperationContext
{
    private bool _isValid = true;

    /// <summary>Gets the plugin descriptor.</summary>
    public required PluginDescriptor Plugin { get; init; }

    /// <summary>Gets host services.</summary>
    public required IPluginServices Services { get; init; }

    /// <summary>Gets the runtime-assigned plugin scope.</summary>
    public PluginScope Scope { get; init; } = PluginScope.Global;

    /// <summary>Gets the project identifier for a project-scoped plugin, when known.</summary>
    public string? ScopeProjectId { get; init; }

    /// <summary>Gets the project path for a project-scoped plugin, when known.</summary>
    public string? ScopeProjectPath { get; init; }

    /// <summary>Gets the project identifier, when known.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets the project path, when known.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>
    /// Gets the active workspace directory for the operation when it differs from <see cref="ProjectPath"/>
    /// (for example, a git worktree checkout), or <see langword="null"/> when <see cref="ProjectPath"/> is already the workspace folder.
    /// </summary>
    public string? WorkspaceDirectory { get; init; }

    /// <summary>
    /// Gets a value indicating whether the operation explicitly runs in a projectless global session, so plugins must not
    /// fall back to a selected project path.
    /// </summary>
    public bool IsGlobalScope { get; init; }

    /// <summary>Gets the session identifier, when known.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the space the operation is for: the space of its session, or the space the window shows for what is not
    /// of a session; <see langword="null"/> when no space applies (startup, background work). The host already leaves
    /// a plugin out of the spaces it is not assigned to; a plugin reads this to scope what it offers itself.
    /// </summary>
    public string? SpaceId { get; init; }

    /// <summary>Gets the run identifier, when known.</summary>
    public string? RunId { get; init; }

    /// <summary>Gets the model provider identifier, when known.</summary>
    public string? ProviderId { get; init; }

    /// <summary>Gets the active model name, when known.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the operation cancellation token.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>Gets a value indicating whether this context is still valid.</summary>
    public bool IsValid => _isValid && !CancellationToken.IsCancellationRequested;

    /// <summary>Invalidates the context after the operation finishes.</summary>
    public void Invalidate() => _isValid = false;

    /// <summary>
    /// Determines whether this plugin operation applies to its current project.
    /// </summary>
    /// <returns><see langword="true"/> when the plugin is global, or when the project-scoped plugin matches the operation project.</returns>
    public bool AppliesToCurrentProject()
    {
        if (Scope == PluginScope.Global)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(ScopeProjectId) &&
            !string.IsNullOrWhiteSpace(ProjectId) &&
            string.Equals(ScopeProjectId, ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(ScopeProjectPath) &&
            !string.IsNullOrWhiteSpace(ProjectPath))
        {
            var scopedPath = Path.GetFullPath(ScopeProjectPath);
            var candidatePath = Path.GetFullPath(ProjectPath);
            return string.Equals(scopedPath, candidatePath, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>Throws when the context is no longer valid.</summary>
    /// <exception cref="ObjectDisposedException">Thrown when the context is invalid.</exception>
    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw new ObjectDisposedException(GetType().Name, "The plugin operation context is no longer valid.");
        }
    }
}

/// <summary>Context for early startup contributions.</summary>
public sealed class PluginStartupContext : PluginOperationContext
{
    /// <summary>Gets raw startup arguments.</summary>
    public IReadOnlyList<string> RawArguments { get; init; } = [];

    /// <summary>Gets configuration paths known during bootstrap.</summary>
    public IReadOnlyList<string> ConfigurationPaths { get; init; } = [];

    /// <summary>Gets environment values visible to the host.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
}

/// <summary>Context for plugin command handlers.</summary>
public sealed class PluginCommandContext : PluginOperationContext
{
    /// <summary>
    /// Gets what the command was run with, or null: the argument of the <see cref="PluginStatusAlternative"/> the user
    /// chose. A command that is run any other way gets null.
    /// </summary>
    public string? Argument { get; init; }

    /// <summary>Gets UI services.</summary>
    public IPluginUiService Ui => Services.Ui;

    /// <summary>Gets session services.</summary>
    public IPluginSessionService Sessions => Services.Sessions;

    /// <summary>Gets prompt services.</summary>
    public IPluginPromptService Prompts => Services.Prompts;

    /// <summary>Gets workspace services.</summary>
    public IPluginWorkspaceService Workspace => Services.Workspace;
}

/// <summary>Context for prompt processor and prompt-submission callbacks.</summary>
public sealed class PluginPromptSubmittingContext : PluginOperationContext
{
    /// <summary>Gets the prompt text being submitted.</summary>
    public required string Text { get; init; }

    /// <summary>Gets prompt attachments.</summary>
    public IReadOnlyList<PluginPromptAttachment> Attachments { get; init; } = [];

    /// <summary>Gets a value indicating whether the target provider is CodeAlta-managed local/raw.</summary>
    public bool IsCodeAltaManagedProvider { get; init; }
}

/// <summary>Context for system prompt content providers.</summary>
public sealed class PluginSystemPromptContext : PluginOperationContext
{
    /// <summary>Gets the prompt channel being built.</summary>
    public PluginPromptChannel Channel { get; init; }

    /// <summary>Gets a value indicating whether the provider supports direct prompt contribution injection.</summary>
    public bool SupportsDirectInjection { get; init; }

    /// <summary>Whether the host offers exec after resolving Code Mode and disabled tools.</summary>
    public bool HasCodeMode { get; init; }

    /// <summary>Whether the session can use alta, directly or through exec.</summary>
    public bool HasAlta { get; init; }

    /// <summary>Whether this provider and model support deferred tools.</summary>
    public bool ProviderDefersTools { get; init; }

    /// <summary>Whether the provider's harness runs its own tool search instead of CodeAlta's tool_search.</summary>
    public bool UsesHarnessToolSearch { get; init; }

    /// <summary>The sandbox's MCP server allowlist. Null means unrestricted; an empty list grants no servers.</summary>
    public IReadOnlyList<string>? SandboxMcpServers { get; init; }

    /// <summary>True for a run; false while preparing an attachment without before-run hooks.</summary>
    public bool IsRun { get; init; }
}

/// <summary>Context for before-agent-run callbacks.</summary>
public sealed class PluginBeforeAgentRunContext : PluginOperationContext
{
    /// <summary>Gets the user prompt text for the turn, when available.</summary>
    public string? PromptText { get; init; }

    /// <summary>Gets the input sent to the agent provider, when already materialized.</summary>
    public AgentInput? Input { get; init; }

    /// <summary>Gets active tool names.</summary>
    public IReadOnlyList<string> ActiveToolNames { get; init; } = [];

    /// <summary>
    /// Gets the references of the tools the session loaded, in the order it loaded them (<c>mcp:server/tool</c>, for
    /// example): what a command recorded with <see cref="CodeAlta.Agent.AgentRunTools.KeepLoaded"/>, kept in the session's
    /// journal. A plugin registers again the tools of its own references. Empty where the host does not keep them.
    /// </summary>
    public IReadOnlyList<string> LoadedTools { get; init; } = [];

    /// <summary>Whether the host offers exec after resolving Code Mode and disabled tools.</summary>
    public bool HasCodeMode { get; init; }

    /// <summary>Whether the session can use alta, directly or through exec.</summary>
    public bool HasAlta { get; init; }

    /// <summary>Whether the provider's harness runs its own tool search instead of CodeAlta's tool_search.</summary>
    public bool UsesHarnessToolSearch { get; init; }

    /// <summary>True for a run; false while preparing an attachment without before-run hooks.</summary>
    public bool IsRun { get; init; }

    /// <summary>
    /// Gets whether the provider and the model of the run defer tools (<see cref="CodeAlta.Agent.AgentToolSpec.Deferred"/>): a
    /// plugin may then offer many tools as deferred ones, whose definitions stay out of the model's context until it loads
    /// them. False where the host does not say.
    /// </summary>
    public bool ProviderDefersTools { get; init; }

    /// <summary>
    /// Gets the MCP servers a sandboxed session may use, as its sandbox profile lists them, or <see langword="null"/> when
    /// the session is not sandboxed. A plugin that gives a session the tools of servers gives a sandboxed one only the
    /// tools of these servers: the others would run outside its sandbox.
    /// </summary>
    public IReadOnlyList<string>? SandboxMcpServers { get; init; }
}

/// <summary>The confidential session a plugin is asked a boundary for (<see cref="PluginBase.GetProviderBoundary"/>).</summary>
public sealed class PluginProviderBoundaryContext
{
    /// <summary>Gets the session.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the project of the session, or <see langword="null"/> for a session without a project.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets the folder the session works in, or <see langword="null"/> when it is not known.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the space of the session, or <see langword="null"/>.</summary>
    public string? SpaceId { get; init; }
}

/// <summary>Context of a tool-call hook (<see cref="PluginBase.OnToolCallAsync"/>): a call of any tool of a session.</summary>
public sealed class PluginToolCallContext : PluginOperationContext
{
    /// <summary>Gets the tool invocation, with the arguments the hooks before this one left.</summary>
    public required AgentToolInvocation Invocation { get; init; }

    /// <summary>Gets the name of the tool, as the model calls it (<c>shell_command</c>, <c>Bash</c> for the shell of Claude Code).</summary>
    public string ToolName => Invocation.ToolName;

    /// <summary>Gets the JSON arguments of the call.</summary>
    public System.Text.Json.JsonElement Arguments => Invocation.Arguments;

    /// <summary>Gets who provides the tool: CodeAlta, a plugin, an MCP server, or the agent CLI itself.</summary>
    public PluginToolKind ToolKind { get; init; }

    /// <summary>Gets the id of the plugin that provides the tool (<c>mcp</c> for an MCP server), or <see langword="null"/>.</summary>
    public string? ToolPluginId { get; init; }

    /// <summary>Gets the folder the session works in, when known.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets the shell command the call runs, read from its arguments, for the shell tools (<c>shell_command</c>, and the
    /// <c>Bash</c> and <c>PowerShell</c> tools of an agent CLI); <see langword="null"/> for any other tool.
    /// </summary>
    public PluginShellCommand? ShellCommand { get; init; }

    /// <summary>Gets the full paths of the files the call writes, deletes or moves, for the file tools that name them.</summary>
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];

    /// <summary>Gets the tool call whose Code Mode script makes this call, or <see langword="null"/> for a call of the model.</summary>
    public string? ParentToolCallId { get; init; }

    /// <summary>Gets what the hooks can do with this call, which depends on who runs the tool.</summary>
    public PluginToolHookCapabilities Capabilities { get; init; } = PluginToolHookCapabilities.All;

    /// <summary>Gets whether a hook can block the call.</summary>
    public bool CanBlock => (Capabilities & PluginToolHookCapabilities.Block) != 0;

    /// <summary>Gets whether a hook can replace the arguments of the call.</summary>
    public bool CanModifyArguments => (Capabilities & PluginToolHookCapabilities.ModifyArguments) != 0;

    /// <summary>Gets whether a hook can change the result of the call.</summary>
    public bool CanChangeResult => (Capabilities & PluginToolHookCapabilities.ChangeResult) != 0;
}

/// <summary>Context of a tool-result hook (<see cref="PluginBase.OnToolResultAsync"/>).</summary>
public sealed class PluginToolResultContext : PluginOperationContext
{
    /// <summary>Gets the tool invocation, with the arguments the call ran with.</summary>
    public required AgentToolInvocation Invocation { get; init; }

    /// <summary>Gets the tool result, as the hooks before this one left it.</summary>
    public required AgentToolResult Result { get; init; }

    /// <summary>Gets the name of the tool, as the model calls it (<c>shell_command</c>, <c>Bash</c> for the shell of Claude Code).</summary>
    public string ToolName => Invocation.ToolName;

    /// <summary>Gets the JSON arguments of the call.</summary>
    public System.Text.Json.JsonElement Arguments => Invocation.Arguments;

    /// <summary>Gets who provides the tool: CodeAlta, a plugin, an MCP server, or the agent CLI itself.</summary>
    public PluginToolKind ToolKind { get; init; }

    /// <summary>Gets the id of the plugin that provides the tool (<c>mcp</c> for an MCP server), or <see langword="null"/>.</summary>
    public string? ToolPluginId { get; init; }

    /// <summary>Gets the folder the session works in, when known.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets the shell command the call runs, read from its arguments, for the shell tools (<c>shell_command</c>, and the
    /// <c>Bash</c> and <c>PowerShell</c> tools of an agent CLI); <see langword="null"/> for any other tool.
    /// </summary>
    public PluginShellCommand? ShellCommand { get; init; }

    /// <summary>Gets the full paths of the files the call writes, deletes or moves, for the file tools that name them.</summary>
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];

    /// <summary>Gets the tool call whose Code Mode script makes this call, or <see langword="null"/> for a call of the model.</summary>
    public string? ParentToolCallId { get; init; }

    /// <summary>Gets what the hooks can do with this call, which depends on who runs the tool.</summary>
    public PluginToolHookCapabilities Capabilities { get; init; } = PluginToolHookCapabilities.All;

    /// <summary>Gets whether a hook can block the call.</summary>
    public bool CanBlock => (Capabilities & PluginToolHookCapabilities.Block) != 0;

    /// <summary>Gets whether a hook can replace the arguments of the call.</summary>
    public bool CanModifyArguments => (Capabilities & PluginToolHookCapabilities.ModifyArguments) != 0;

    /// <summary>Gets whether a hook can change the result of the call.</summary>
    public bool CanChangeResult => (Capabilities & PluginToolHookCapabilities.ChangeResult) != 0;
}

/// <summary>Context of a run-end hook (<see cref="PluginBase.OnAgentRunEndedAsync"/>).</summary>
public sealed class PluginAgentRunEndedContext : PluginOperationContext
{
    /// <summary>Gets the last answer of the agent in the run, when there is one.</summary>
    public string? LastAssistantMessage { get; init; }

    /// <summary>Gets how many runs in a row plugins already continued before this one ended.</summary>
    public int Continuations { get; init; }

    /// <summary>Gets how many runs in a row plugins may continue; a hook is not called once the session reached it.</summary>
    public int MaxContinuations { get; init; }
}

/// <summary>Context for normalized agent event observation.</summary>
public sealed class PluginAgentEventContext : PluginOperationContext
{
    /// <summary>Gets the normalized agent event.</summary>
    public required AgentEvent Event { get; init; }

    /// <summary>Gets read-only session metadata, when available.</summary>
    public AgentSessionMetadata? Session { get; init; }
}

/// <summary>Context for UI visual factory callbacks.</summary>
public sealed class PluginVisualContext : PluginOperationContext
{
    /// <summary>Gets the UI region being rendered.</summary>
    public required PluginUiRegion Region { get; init; }

    /// <summary>Gets a value indicating whether the host has an interactive UI.</summary>
    public bool HasInteractiveUi { get; init; }
}

/// <summary>Context for status provider callbacks.</summary>
public sealed class PluginStatusContext : PluginOperationContext
{
    /// <summary>Gets the current UTC time supplied by the runtime.</summary>
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>Context for UI renderer callbacks.</summary>
public sealed class PluginRendererContext : PluginOperationContext
{
    /// <summary>Gets the schema or target name being rendered.</summary>
    public string? Target { get; init; }

    /// <summary>Gets the payload to render.</summary>
    public object? Payload { get; init; }
}

/// <summary>Context for resolving plugin resources.</summary>
public sealed class PluginResourceContext : PluginOperationContext
{
    /// <summary>Gets the plugin package directory.</summary>
    public required string PackageDirectory { get; init; }
}

/// <summary>Base context for compaction-related callbacks.</summary>
public abstract class PluginCompactionContext : PluginOperationContext
{
    /// <summary>Gets the compaction operation identifier, when known.</summary>
    public string? CompactionId { get; init; }

    /// <summary>Gets metadata about the compaction plan or result.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>Context for before-compaction hooks.</summary>
public sealed class PluginBeforeCompactionContext : PluginCompactionContext
{
    /// <summary>Gets a textual summary of the compaction plan, when available.</summary>
    public string? PlanSummary { get; init; }
}

/// <summary>Context for compaction instruction providers.</summary>
public sealed class PluginCompactionInstructionContext : PluginCompactionContext
{
    /// <summary>Gets the maximum preferred instruction length in characters, when known.</summary>
    public int? PreferredMaximumCharacters { get; init; }
}

/// <summary>Context for compaction reducer callbacks.</summary>
public sealed class PluginCompactionReducerContext : PluginCompactionContext
{
    /// <summary>Gets the plugin-owned payload to reduce.</summary>
    public object? Payload { get; init; }

    /// <summary>Gets the payload schema or kind.</summary>
    public string? PayloadKind { get; init; }
}

/// <summary>Context for after-compaction hooks.</summary>
public sealed class PluginAfterCompactionContext : PluginCompactionContext
{
    /// <summary>Gets a value indicating whether compaction succeeded.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Gets the resulting summary text, when available.</summary>
    public string? Summary { get; init; }
}
