using XenoAtom.CommandLine;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// Creates a fresh command node for one plugin-contributed <c>alta</c> command tree build.
/// </summary>
/// <param name="context">The per-invocation command contribution context.</param>
/// <returns>A fresh, unattached command node.</returns>
public delegate CommandNode PluginAltaCommandNodeFactory(PluginAltaCommandContext context);

/// <summary>
/// Describes a plugin-contributed <c>alta</c> command.
/// </summary>
public sealed record PluginAltaCommandContribution
{
    /// <summary>Gets the declared command path, such as <c>statistics session summarize</c>.</summary>
    public required string Path { get; init; }

    /// <summary>Gets a concise description used for diagnostics and capability listings.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the command policy classification.</summary>
    public PluginAltaCommandPolicy Policy { get; init; } = new();

    /// <summary>Gets a factory that creates a fresh command node for each registry build.</summary>
    public required PluginAltaCommandNodeFactory CreateCommandNode { get; init; }

    /// <summary>Gets the ordering hint among plugin alta command contributions.</summary>
    public int Order { get; init; }
}

/// <summary>
/// Classifies a plugin-contributed <c>alta</c> command for host policy and capability reporting.
/// </summary>
public sealed record PluginAltaCommandPolicy
{
    /// <summary>Gets a value indicating whether the command requires in-process runtime services.</summary>
    public bool RequiresInProcessRuntime { get; init; } = true;

    /// <summary>Gets a value indicating whether the command mutates CodeAlta or plugin state.</summary>
    public bool IsMutating { get; init; }

    /// <summary>Gets a value indicating whether the command can disrupt active work.</summary>
    public bool IsDisruptive { get; init; }

    /// <summary>Gets a value indicating whether the command can run with catalog-only services.</summary>
    public bool SupportsCatalogOnlyContext { get; init; }
}

/// <summary>
/// Carries per-invocation state supplied to plugin <c>alta</c> command-node factories.
/// </summary>
public sealed record PluginAltaCommandContext
{
    /// <summary>Gets the plugin descriptor that owns the contribution.</summary>
    public required PluginDescriptor Plugin { get; init; }

    /// <summary>Gets host services for the owning plugin.</summary>
    public required IPluginServices Services { get; init; }

    /// <summary>Gets the runtime-assigned plugin scope.</summary>
    public PluginScope Scope { get; init; }

    /// <summary>Gets the scoped project identifier for project plugins, when known.</summary>
    public string? ScopeProjectId { get; init; }

    /// <summary>Gets the scoped project path for project plugins, when known.</summary>
    public string? ScopeProjectPath { get; init; }

    /// <summary>Gets the command correlation identifier.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>Gets the invocation working directory.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the source CodeAlta session id associated with the command caller, when known.</summary>
    public string? SourceSessionId { get; init; }

    /// <summary>Gets the source project id associated with the command caller, when known.</summary>
    public string? SourceProjectId { get; init; }

    /// <summary>Gets the source agent id associated with the command caller, when known.</summary>
    public string? SourceAgentId { get; init; }

    /// <summary>
    /// Gets what reads the space of the session that calls the command: its identifier, or <see langword="null"/>
    /// when no session calls (the user, who is not limited to a space). A command refuses an agent what its space
    /// does not have. <see langword="null"/> where the host keeps no spaces.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? ResolveSourceSpaceIdAsync { get; init; }

    /// <summary>
    /// Gets what says why the caller may not start a program of its choice, or <see langword="null"/> when it may.
    /// It is given what the command would do, in a few words ("add an MCP server that starts a command"), and
    /// answers the message to refuse it with: the user reviews the commands of the session that calls, or the
    /// <c>shell_command</c> tool of that session is turned off. A command that would start a program, or connect to a
    /// server, that the caller chose refuses it then. <see langword="null"/> where the host does not say: the caller may.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<string?>>? ResolveSourceCommandRefusalAsync { get; init; }

    /// <summary>
    /// Gets what reads the MCP servers the session that calls may use when it is sandboxed: the servers its sandbox
    /// profile lists, or <see langword="null"/> when it is not sandboxed or no session calls. A command gives a sandboxed
    /// session only these servers: the others would run outside its sandbox. <see langword="null"/> where the host has
    /// no sandbox.
    /// </summary>
    public Func<CancellationToken, ValueTask<IReadOnlyList<string>?>>? ResolveSourceSandboxMcpServersAsync { get; init; }

    /// <summary>
    /// Gets what checks a call of a tool that the session that calls the command makes through it, as the host checks the
    /// tool calls of that session (the guard an automation gives the session of its runs: what it may call without a
    /// person, which may wait for one): it is given the tool as the session has it and the arguments of the call, and
    /// answers why the call is not made, or <see langword="null"/> to make it. A command that calls a tool for the caller
    /// (<c>alta mcp tool call</c>) asks it first, so that a command is never a way around the guard of the session.
    /// <see langword="null"/> where nothing checks the calls of the caller.
    /// </summary>
    public Func<CodeAlta.Agent.AgentToolSpec, System.Text.Json.JsonElement, CancellationToken, ValueTask<string?>>? CheckSourceToolCallAsync { get; init; }

    /// <summary>
    /// Gets what tells whether a guard checks the tool calls of the session that calls the command now, so that a command reads
    /// the tool it would check (an MCP server describes it) only then; <see langword="null"/> where it cannot be told: a
    /// command then checks every call through <see cref="CheckSourceToolCallAsync"/>.
    /// </summary>
    public Func<CancellationToken, ValueTask<bool>>? HasSourceToolGuardAsync { get; init; }

    /// <summary>
    /// Gets what asks the user to allow what the command would do, on the card of the session that calls it, in every
    /// permission mode for a request no mode answers (<see cref="CodeAlta.Agent.AgentSkillPermissionRequest"/>). The host
    /// gives the request the session and its provider. The answer is
    /// <see cref="CodeAlta.Agent.AgentPermissionDecisionKind.Deny"/> when the session cannot be asked now, and
    /// <see cref="CodeAlta.Agent.AgentPermissionDecisionKind.Cancel"/> when the command is canceled. <see langword="null"/>
    /// for a caller that is not an agent of a session, or a host that does not ask: the command then does not do it.
    /// </summary>
    public Func<CodeAlta.Agent.AgentPermissionRequest, CancellationToken, ValueTask<CodeAlta.Agent.AgentPermissionDecision>>? RequestPermissionAsync { get; init; }

    /// <summary>
    /// Gets this plugin's view of the calling agent run. Registered tools are bound to this activation, session
    /// and sandbox grants. Null for other callers or when the host does not grant tool registration.
    /// </summary>
    public CodeAlta.Agent.AgentRunTools? RunTools { get; init; }

    /// <summary>
    /// Gets what shows the view of an MCP App with the call of the <c>alta</c> tool that runs the command, as the host shows
    /// the view of a call of the tool of an MCP server: the last view attached is shown. Null for any caller but an agent
    /// of a session: there is no call to show it with.
    /// </summary>
    public Action<CodeAlta.Agent.AgentToolAppResult>? AttachApp { get; init; }

    /// <summary>Gets the command standard input reader.</summary>
    public required TextReader Stdin { get; init; }

    /// <summary>Gets the command standard output writer.</summary>
    public required TextWriter Stdout { get; init; }

    /// <summary>Gets the command diagnostic output writer.</summary>
    public required TextWriter Stderr { get; init; }

    /// <summary>Gets the invocation cancellation token.</summary>
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Exposes the in-process <c>alta</c> dispatcher to plugins.
/// </summary>
public interface IPluginAltaService
{
    /// <summary>
    /// Invokes an <c>alta</c> command in-process and returns the flat JSONL transcript.
    /// </summary>
    /// <param name="args">Command arguments excluding the <c>alta</c> executable name.</param>
    /// <param name="stdin">Optional standard input text.</param>
    /// <param name="options">Invocation options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The command result.</returns>
    ValueTask<PluginAltaCommandResult> InvokeAsync(
        IReadOnlyList<string> args,
        string? stdin = null,
        PluginAltaInvocationOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Host-owned extension of <see cref="IPluginAltaService"/> that supplies trusted plugin identity.
/// </summary>
public interface IPluginAltaRuntimeService : IPluginAltaService
{
    /// <summary>
    /// Invokes an <c>alta</c> command for a specific runtime-owned plugin key.
    /// </summary>
    /// <param name="pluginRuntimeKey">The runtime-owned plugin key.</param>
    /// <param name="args">Command arguments excluding the <c>alta</c> executable name.</param>
    /// <param name="stdin">Optional standard input text.</param>
    /// <param name="options">Invocation options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The command result.</returns>
    ValueTask<PluginAltaCommandResult> InvokeAsync(
        string pluginRuntimeKey,
        IReadOnlyList<string> args,
        string? stdin = null,
        PluginAltaInvocationOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Describes the result of a plugin <c>alta</c> invocation.
/// </summary>
public sealed record PluginAltaCommandResult
{
    /// <summary>Gets the stable alta exit code.</summary>
    public required int ExitCode { get; init; }

    /// <summary>Gets the flat JSONL transcript returned to the plugin.</summary>
    public required string TranscriptJsonl { get; init; }

    /// <summary>Gets a value indicating whether output was truncated.</summary>
    public bool Truncated { get; init; }

    /// <summary>Gets a short error summary, when the command failed.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Provides optional plugin <c>alta</c> invocation metadata.
/// </summary>
public sealed record PluginAltaInvocationOptions
{
    /// <summary>Gets the source session id associated with the plugin operation.</summary>
    public string? SourceSessionId { get; init; }

    /// <summary>Gets the source project id associated with the plugin operation.</summary>
    public string? SourceProjectId { get; init; }

    /// <summary>Gets the source agent id associated with the plugin operation.</summary>
    public string? SourceAgentId { get; init; }

    /// <summary>Gets the working directory for the command invocation.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the maximum number of output records to return.</summary>
    public int? MaxOutputRecords { get; init; }

    /// <summary>Gets the maximum output bytes to return.</summary>
    public int? MaxOutputBytes { get; init; }

    /// <summary>Gets the command timeout.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets a value indicating whether the user asked for the command in a client the plugin serves, such as the page of the
    /// Mobile plugin: the prompts it sends are recorded as the user's, not as prompts of the plugin. False by default.
    /// </summary>
    public bool OnBehalfOfUser { get; init; }

    /// <summary>
    /// Gets the id of a user action in a client served by the plugin. A remote machine namespaces this key by its calling
    /// device and deduplicates retries; null gives the invocation a fresh key. Never put credentials or prompt text here.
    /// </summary>
    public string? RequestId { get; init; }
}
