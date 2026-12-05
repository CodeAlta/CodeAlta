using System.Text.Json;
using CodeAlta.Agent;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// Identifies a plugin contribution point.
/// </summary>
public enum PluginPoint
{
    /// <summary>Startup hook.</summary>
    Startup,
    /// <summary>Command-line option.</summary>
    CommandLine,
    /// <summary>Command or shortcut.</summary>
    Command,
    /// <summary>Agent tool.</summary>
    AgentTool,
    /// <summary>Alta live command.</summary>
    AltaCommand,
    /// <summary>System/developer prompt part.</summary>
    SystemPrompt,
    /// <summary>Prompt processor.</summary>
    PromptProcessor,
    /// <summary>Final system/developer instruction processor.</summary>
    InstructionProcessor,
    /// <summary>Prompt editor attachment.</summary>
    PromptEditor,
    /// <summary>Prompt picker opened by a trigger character.</summary>
    PromptPicker,
    /// <summary>Before-agent-run hook.</summary>
    BeforeAgentRun,
    /// <summary>Tool-call hook.</summary>
    ToolCall,
    /// <summary>Tool-result hook.</summary>
    ToolResult,
    /// <summary>Agent event observer.</summary>
    AgentEvent,
    /// <summary>Plugin-derived transient session event projector.</summary>
    SessionEventProjection,
    /// <summary>Compaction hook.</summary>
    Compaction,
    /// <summary>UI contribution.</summary>
    Ui,
    /// <summary>Resource contribution.</summary>
    Resource,
    /// <summary>Canvas: a tab that the plugin provides.</summary>
    Canvas,
    /// <summary>Landing card: a card that the plugin pins on the landing page.</summary>
    LandingCard,
    /// <summary>Model provider type: the providers of a type of the configuration that the plugin runs.</summary>
    ModelProvider,
    /// <summary>Setting: a value of the plugin that the user changes in Settings and agents find with <c>alta settings</c>.</summary>
    Settings,
    /// <summary>Automation trigger: what starts automations, with the source of its events.</summary>
    AutomationTrigger,
    /// <summary>Script: a script of Code Mode the plugin gives to the library.</summary>
    Script,
    /// <summary>Credential provider type: a vault the secrets of the user can be kept in.</summary>
    CredentialProvider,
    /// <summary>Artifact type: what gives a kind of artifact its own way to be created, checked, changed and upgraded.</summary>
    ArtifactType,
    /// <summary>Artifact store: a place where people keep their files and an artifact can be kept.</summary>
    ArtifactStore,
    /// <summary>Artifact exporter: a format artifacts are exported to.</summary>
    ArtifactExporter,
}

/// <summary>
/// Runtime-owned handle for a materialized contribution.
/// </summary>
public sealed record PluginContributionHandle
{
    /// <summary>Gets the plugin runtime key.</summary>
    public required string PluginRuntimeKey { get; init; }

    /// <summary>Gets the plugin type name.</summary>
    public required string PluginTypeName { get; init; }

    /// <summary>Gets the contribution point.</summary>
    public required PluginPoint Point { get; init; }

    /// <summary>Gets the runtime contribution key.</summary>
    public required string RuntimeContributionKey { get; init; }

    /// <summary>Gets the contribution natural name, when available.</summary>
    public string? NaturalName { get; init; }

    /// <summary>Gets the ordinal within the plugin contribution list.</summary>
    public int Ordinal { get; init; }

    /// <summary>Gets the plugin activation generation.</summary>
    public int ActivationGeneration { get; init; }

    /// <summary>
    /// Creates a deterministic runtime-owned handle.
    /// </summary>
    /// <param name="pluginRuntimeKey">The plugin runtime key.</param>
    /// <param name="pluginTypeName">The plugin type name.</param>
    /// <param name="point">The contribution point.</param>
    /// <param name="naturalName">The natural contribution name, when available.</param>
    /// <param name="ordinal">The contribution ordinal.</param>
    /// <param name="activationGeneration">The activation generation.</param>
    /// <returns>The contribution handle.</returns>
    public static PluginContributionHandle Create(
        string pluginRuntimeKey,
        string pluginTypeName,
        PluginPoint point,
        string? naturalName,
        int ordinal,
        int activationGeneration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRuntimeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeName);
        var name = string.IsNullOrWhiteSpace(naturalName) ? ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) : naturalName.Trim();
        return new PluginContributionHandle
        {
            PluginRuntimeKey = pluginRuntimeKey,
            PluginTypeName = pluginTypeName,
            Point = point,
            NaturalName = string.IsNullOrWhiteSpace(naturalName) ? null : naturalName.Trim(),
            Ordinal = ordinal,
            ActivationGeneration = activationGeneration,
            RuntimeContributionKey = $"{pluginRuntimeKey}:{pluginTypeName}:{point}:{name}:{ordinal}:{activationGeneration}",
        };
    }
}

/// <summary>
/// Common metadata for plugin contributions.
/// </summary>
public sealed record PluginContributionMetadata
{
    /// <summary>Gets the natural contribution name, when available.</summary>
    public string? NaturalName { get; init; }

    /// <summary>Gets the label shown in UI.</summary>
    public string? Label { get; init; }

    /// <summary>Gets the description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the explicit ordering hint.</summary>
    public int Order { get; init; }

    /// <summary>Gets the source path, when available.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Gets additional metadata.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>Delegate for early startup contributions.</summary>
/// <param name="context">The startup context.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>A task representing asynchronous startup work.</returns>
public delegate ValueTask PluginStartupHandler(PluginStartupContext context, CancellationToken cancellationToken);

/// <summary>Delegate for command handlers.</summary>
/// <param name="context">The command context.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>The command result.</returns>
public delegate ValueTask<PluginCommandResult> PluginCommandHandler(PluginCommandContext context, CancellationToken cancellationToken);

/// <summary>Delegate for prompt processors.</summary>
/// <param name="context">The prompt submission context.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>The prompt result.</returns>
public delegate ValueTask<PluginPromptResult> PluginPromptProcessorHandler(PluginPromptSubmittingContext context, CancellationToken cancellationToken);

/// <summary>Delegate for final system/developer instruction processors.</summary>
/// <param name="context">The instruction processing context.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>The instruction processing result.</returns>
public delegate ValueTask<PluginInstructionProcessingResult> PluginInstructionProcessorHandler(PluginInstructionProcessingContext context, CancellationToken cancellationToken);

/// <summary>Delegate for system prompt content providers.</summary>
/// <param name="context">The prompt context.</param>
/// <param name="cancellationToken">A token to cancel the operation.</param>
/// <returns>The prompt content, or <see langword="null"/> for no content.</returns>
public delegate ValueTask<string?> PluginSystemPromptContentProvider(PluginSystemPromptContext context, CancellationToken cancellationToken);

/// <summary>Delegate for tool renderers.</summary>
/// <param name="context">The renderer context.</param>
/// <param name="cancellationToken">A token to cancel rendering.</param>
/// <returns>Portable Markdown or text content, or null for intentional absence.</returns>
public delegate ValueTask<PluginRenderResult?> PluginRenderer(PluginRendererContext context, CancellationToken cancellationToken);

/// <summary>Delegate for before-compaction hooks.</summary>
/// <param name="context">The compaction context.</param>
/// <param name="cancellationToken">A token to cancel the hook.</param>
/// <returns>The hook result.</returns>
public delegate ValueTask<PluginBeforeCompactionResult> PluginBeforeCompactionHandler(PluginBeforeCompactionContext context, CancellationToken cancellationToken);

/// <summary>Delegate for compaction instruction providers.</summary>
/// <param name="context">The instruction context.</param>
/// <param name="cancellationToken">A token to cancel the provider.</param>
/// <returns>The instruction result.</returns>
public delegate ValueTask<PluginCompactionInstructionResult> PluginCompactionInstructionProvider(PluginCompactionInstructionContext context, CancellationToken cancellationToken);

/// <summary>Delegate for compaction reducers.</summary>
/// <param name="context">The reducer context.</param>
/// <param name="cancellationToken">A token to cancel reduction.</param>
/// <returns>The reduction result.</returns>
public delegate ValueTask<PluginCompactionReducerResult> PluginCompactionReducer(PluginCompactionReducerContext context, CancellationToken cancellationToken);

/// <summary>Delegate for after-compaction hooks.</summary>
/// <param name="context">The compaction context.</param>
/// <param name="cancellationToken">A token to cancel the hook.</param>
/// <returns>A task representing asynchronous hook work.</returns>
public delegate ValueTask PluginAfterCompactionHandler(PluginAfterCompactionContext context, CancellationToken cancellationToken);

/// <summary>Represents an early startup contribution.</summary>
public sealed record PluginStartupContribution
{
    /// <summary>Gets the natural name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the ordering hint.</summary>
    public int Order { get; init; }

    /// <summary>Gets the startup handler.</summary>
    public PluginStartupHandler? Handler { get; init; }

    /// <summary>Gets early resource contributions.</summary>
    public IReadOnlyList<PluginResourceContribution> Resources { get; init; } = [];
}

/// <summary>Describes a command or shortcut contribution.</summary>
public sealed record PluginCommandContribution
{
    /// <summary>Gets the command-palette name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the command label.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Gets the command description.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Gets the frontend placements where the command should be registered.</summary>
    public PluginCommandPlacement Placement { get; init; } = PluginCommandPlacement.ShellRoot;

    /// <summary>Gets command-palette search text.</summary>
    public string? SearchText { get; init; }

    /// <summary>Gets an optional key binding.</summary>
    public PluginKeyBinding? KeyBinding { get; init; }

    /// <summary>Gets a value indicating whether to show in the command palette.</summary>
    public bool ShowInCommandPalette { get; init; } = true;

    /// <summary>Gets a value indicating whether to show in the command bar.</summary>
    public bool ShowInCommandBar { get; init; } = true;

    /// <summary>Gets a value indicating whether to show in help.</summary>
    public bool ShowInHelp { get; init; } = true;

    /// <summary>Gets optional icon or markup text.</summary>
    public string? IconMarkup { get; init; }

    /// <summary>Gets an optional grouping label.</summary>
    public string? Group { get; init; }

    /// <summary>Gets command availability metadata.</summary>
    public PluginCommandAvailability Availability { get; init; } = PluginCommandAvailability.Always;

    /// <summary>Gets the command handler.</summary>
    public required PluginCommandHandler Handler { get; init; }

    /// <summary>Gets the ordering hint.</summary>
    public int Order { get; init; }
}

/// <summary>Identifies frontend placements for plugin commands.</summary>
[Flags]
public enum PluginCommandPlacement
{
    /// <summary>No frontend placement.</summary>
    None = 0,
    /// <summary>The shell root command scope.</summary>
    ShellRoot = 1,
    /// <summary>The prompt editor command scope.</summary>
    PromptEditor = 2,
    /// <summary>The workspace root command scope.</summary>
    WorkspaceRoot = 4,
}

/// <summary>Describes when a command is available.</summary>
public sealed record PluginCommandAvailability
{
    /// <summary>Gets the always-available predicate.</summary>
    public static PluginCommandAvailability Always { get; } = new();

    /// <summary>Gets a predicate requiring interactive UI.</summary>
    public static PluginCommandAvailability InteractiveUi { get; } = new() { RequiresInteractiveUi = true };

    /// <summary>Gets a predicate requiring a project.</summary>
    public static PluginCommandAvailability ProjectSelected { get; } = new() { RequiresProject = true };

    /// <summary>Gets a predicate requiring a session.</summary>
    public static PluginCommandAvailability SessionSelected { get; } = new() { RequiresSession = true };

    /// <summary>Gets a value indicating whether interactive UI is required.</summary>
    public bool RequiresInteractiveUi { get; init; }

    /// <summary>Gets a value indicating whether a project is required.</summary>
    public bool RequiresProject { get; init; }

    /// <summary>Gets a value indicating whether a session is required.</summary>
    public bool RequiresSession { get; init; }

    /// <summary>Gets a value indicating whether an idle session is required.</summary>
    public bool RequiresIdleSession { get; init; }

    /// <summary>Gets a value indicating whether a busy session is required.</summary>
    public bool RequiresBusySession { get; init; }

    /// <summary>Gets a value indicating whether a CodeAlta-managed provider is required.</summary>
    public bool RequiresCodeAltaManagedProvider { get; init; }

    /// <summary>Gets allowed provider families.</summary>
    public IReadOnlyList<string> ProviderFamilies { get; init; } = [];
}

/// <summary>Describes a command result.</summary>
public sealed record PluginCommandResult
{
    /// <summary>Gets a handled result.</summary>
    public static PluginCommandResult Handled { get; } = new() { Disposition = PluginCommandDisposition.Handled };

    /// <summary>Gets a not-handled result.</summary>
    public static PluginCommandResult NotHandled { get; } = new() { Disposition = PluginCommandDisposition.NotHandled };

    /// <summary>Gets a cancelled result.</summary>
    public static PluginCommandResult Cancelled { get; } = new() { Disposition = PluginCommandDisposition.Cancelled };

    /// <summary>Gets the command disposition.</summary>
    public PluginCommandDisposition Disposition { get; init; }

    /// <summary>Gets an optional user-visible message.</summary>
    public string? UserMessage { get; init; }

    /// <summary>Gets an optional prompt to send or enqueue.</summary>
    public string? PromptText { get; init; }

    /// <summary>Gets a value indicating whether <see cref="PromptText"/> should be enqueued instead of sent immediately.</summary>
    public bool EnqueuePrompt { get; init; }

    /// <summary>Creates a message result.</summary>
    /// <param name="message">The message to show.</param>
    /// <returns>The command result.</returns>
    public static PluginCommandResult Message(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new PluginCommandResult { Disposition = PluginCommandDisposition.Handled, UserMessage = message };
    }
}

/// <summary>Identifies the command result disposition.</summary>
public enum PluginCommandDisposition
{
    /// <summary>The command was handled.</summary>
    Handled,
    /// <summary>The command was not handled.</summary>
    NotHandled,
    /// <summary>The command was cancelled.</summary>
    Cancelled,
}

/// <summary>Describes a plugin-contributed agent tool.</summary>
public sealed record PluginAgentToolContribution
{
    /// <summary>Gets the tool definition.</summary>
    public required AgentToolDefinition Definition { get; init; }

    /// <summary>Gets an optional prompt snippet advertising the tool.</summary>
    public string? PromptSnippet { get; init; }

    /// <summary>Gets optional prompt guidance.</summary>
    public string? PromptGuidance { get; init; }

    /// <summary>Gets the activation policy.</summary>
    public PluginToolActivationPolicy ActivationPolicy { get; init; } = PluginToolActivationPolicy.Default;

    /// <summary>Gets an optional renderer.</summary>
    public PluginRenderer? Renderer { get; init; }
}

/// <summary>Describes tool activation policy.</summary>
public sealed record PluginToolActivationPolicy
{
    /// <summary>Gets the default always-active policy.</summary>
    public static PluginToolActivationPolicy Default { get; } = new();

    /// <summary>Gets a policy for CodeAlta-managed providers only.</summary>
    public static PluginToolActivationPolicy CodeAltaManagedOnly { get; } = new() { RequiresCodeAltaManagedProvider = true };

    /// <summary>Gets a value indicating whether a CodeAlta-managed provider is required.</summary>
    public bool RequiresCodeAltaManagedProvider { get; init; }

    /// <summary>Gets allowed provider families.</summary>
    public IReadOnlyList<string> ProviderFamilies { get; init; } = [];

    /// <summary>Gets allowed provider names.</summary>
    public IReadOnlyList<string> ProviderNames { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether the tool starts programs, or runs commands, with the arguments the model gives
    /// it, as a shell does (a command line tool that takes any arguments, for example). A session whose
    /// <c>shell_command</c> is turned off cannot use it: the host refuses its calls there.
    /// </summary>
    public bool StartsPrograms { get; init; }

    /// <summary>
    /// Gets a value indicating whether a sandboxed session may use the tool. A plugin tool runs in CodeAlta, with the
    /// rights of the user, outside the sandbox of the session: only a tool that reads or changes nothing the sandbox keeps
    /// from the session (no file outside its folders, no program, no account of the user) is marked so. The host gives
    /// a sandboxed session the tools marked so, and refuses the calls of the others.
    /// </summary>
    public bool SafeInSandbox { get; init; }
}

/// <summary>Describes the result of a tool-call hook.</summary>
public sealed record PluginToolCallResult
{
    /// <summary>Gets an allow result.</summary>
    public static PluginToolCallResult Allow { get; } = new() { Disposition = PluginToolCallDisposition.Allow };

    /// <summary>Gets the hook disposition.</summary>
    public PluginToolCallDisposition Disposition { get; init; }

    /// <summary>Gets replacement arguments when <see cref="Disposition"/> is <see cref="PluginToolCallDisposition.ReplaceArguments"/>.</summary>
    public JsonElement? ReplacementArguments { get; init; }

    /// <summary>Gets a block reason when the call is blocked.</summary>
    public string? BlockReason { get; init; }

    /// <summary>Creates a replacement-arguments result.</summary>
    /// <param name="arguments">The replacement JSON arguments.</param>
    /// <returns>The hook result.</returns>
    public static PluginToolCallResult ReplaceArguments(JsonElement arguments) => new() { Disposition = PluginToolCallDisposition.ReplaceArguments, ReplacementArguments = arguments };

    /// <summary>Creates a block result.</summary>
    /// <param name="reason">The block reason.</param>
    /// <returns>The hook result.</returns>
    public static PluginToolCallResult Block(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new PluginToolCallResult { Disposition = PluginToolCallDisposition.Block, BlockReason = reason };
    }
}

/// <summary>Identifies tool-call hook disposition.</summary>
public enum PluginToolCallDisposition
{
    /// <summary>Allow the call unchanged.</summary>
    Allow,
    /// <summary>Replace tool arguments.</summary>
    ReplaceArguments,
    /// <summary>Block the call.</summary>
    Block,
}

/// <summary>Describes the result of a tool-result hook.</summary>
public sealed record PluginToolResult
{
    /// <summary>Gets an unchanged result.</summary>
    public static PluginToolResult Unchanged { get; } = new() { Disposition = PluginToolResultDisposition.Unchanged };

    /// <summary>Gets the hook disposition.</summary>
    public PluginToolResultDisposition Disposition { get; init; }

    /// <summary>Gets a replacement tool result.</summary>
    public AgentToolResult? ReplacementResult { get; init; }

    /// <summary>
    /// Gets structured details for the host, recorded with the call under the id of the plugin
    /// (<see cref="AgentToolResult.Details"/>); the model never sees them.
    /// </summary>
    public JsonElement? Details { get; init; }

    /// <summary>Gets the text appended to the result for the model when <see cref="Disposition"/> is <see cref="PluginToolResultDisposition.Append"/>.</summary>
    public string? AppendedText { get; init; }

    /// <summary>Creates a result that appends text to the result of the call, for the model: a diagnostic, a reminder.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The hook result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="text"/> is <see langword="null"/>, empty or white space.</exception>
    public static PluginToolResult Append(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return new PluginToolResult { Disposition = PluginToolResultDisposition.Append, AppendedText = text };
    }

    /// <summary>Creates a replacement-result hook result.</summary>
    /// <param name="result">The replacement result.</param>
    /// <returns>The hook result.</returns>
    public static PluginToolResult Replace(AgentToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new PluginToolResult { Disposition = PluginToolResultDisposition.Replace, ReplacementResult = result };
    }

    /// <summary>Creates a details attachment result.</summary>
    /// <param name="details">Structured details.</param>
    /// <returns>The hook result.</returns>
    public static PluginToolResult AttachDetails(JsonElement details) => new() { Disposition = PluginToolResultDisposition.AttachDetails, Details = details };
}

/// <summary>Identifies tool-result hook disposition.</summary>
public enum PluginToolResultDisposition
{
    /// <summary>Leave the result unchanged.</summary>
    Unchanged,
    /// <summary>Replace the result.</summary>
    Replace,
    /// <summary>Attach structured details.</summary>
    AttachDetails,
    /// <summary>Append text to the result.</summary>
    Append,
}

/// <summary>Who provides a tool that a tool hook sees.</summary>
public enum PluginToolKind
{
    /// <summary>A tool of CodeAlta: <c>shell_command</c>, the file tools, <c>alta</c>, <c>exec</c>...</summary>
    BuiltIn,
    /// <summary>A tool of a plugin (<see cref="PluginToolCallContext.ToolPluginId"/> names it).</summary>
    Plugin,
    /// <summary>A tool of an MCP server, given by the MCP plugin.</summary>
    Mcp,
    /// <summary>A tool the agent CLI of the session runs itself (the <c>Bash</c> or <c>Edit</c> of Claude Code, the tools of an ACP agent).</summary>
    Agent,
}

/// <summary>What the tool hooks can do with a call: it depends on who runs the tool.</summary>
[Flags]
public enum PluginToolHookCapabilities
{
    /// <summary>The hooks only see the call.</summary>
    None = 0,
    /// <summary>A hook can block the call (<see cref="PluginToolCallResult.Block"/>).</summary>
    Block = 1,
    /// <summary>A hook can replace its arguments (<see cref="PluginToolCallResult.ReplaceArguments"/>).</summary>
    ModifyArguments = 2,
    /// <summary>A hook can change its result (<see cref="PluginBase.OnToolResultAsync"/>).</summary>
    ChangeResult = 4,
    /// <summary>Everything: a tool CodeAlta runs.</summary>
    All = Block | ModifyArguments | ChangeResult,
}

/// <summary>The shell command of a tool call.</summary>
/// <param name="Command">The command line, as the agent wrote it.</param>
/// <param name="WorkingDirectory">The full path of the folder it runs in.</param>
public sealed record PluginShellCommand(string Command, string WorkingDirectory);

/// <summary>Describes the result of a run-end hook (<see cref="PluginBase.OnAgentRunEndedAsync"/>).</summary>
public sealed record PluginAgentRunEndedResult
{
    /// <summary>Gets the result that leaves the session idle.</summary>
    public static PluginAgentRunEndedResult Done { get; } = new();

    /// <summary>Gets the hook disposition.</summary>
    public PluginAgentRunEndedDisposition Disposition { get; init; }

    /// <summary>Gets the prompt the session continues with when <see cref="Disposition"/> is <see cref="PluginAgentRunEndedDisposition.Continue"/>.</summary>
    public string? Prompt { get; init; }

    /// <summary>Creates a result that continues the session with a new prompt.</summary>
    /// <param name="prompt">The prompt, which the agent reads as a prompt of the plugin.</param>
    /// <returns>The hook result.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="prompt"/> is <see langword="null"/>, empty or white space.</exception>
    public static PluginAgentRunEndedResult Continue(string prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return new PluginAgentRunEndedResult { Disposition = PluginAgentRunEndedDisposition.Continue, Prompt = prompt };
    }
}

/// <summary>Identifies run-end hook disposition.</summary>
public enum PluginAgentRunEndedDisposition
{
    /// <summary>The session stays idle.</summary>
    Done,
    /// <summary>The session continues with a prompt of the plugin.</summary>
    Continue,
}
