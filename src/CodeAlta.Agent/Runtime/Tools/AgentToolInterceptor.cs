using System.Text.Json;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// Runs the hooks of a session around its tool calls: before a call (to block it or change its arguments) and after it
/// (to change its result). A session applies it to every tool of its own (built-in, plugin and MCP tools, the calls of
/// Code Mode scripts, the tools of CodeAlta an agent CLI calls); a turn executor whose agent runs its own tools asks it
/// before them, with the capabilities that apply there.
/// </summary>
/// <remarks>
/// The hooks run before the guards of the host (<see cref="AgentCommandGuard"/>, <see cref="AgentWriteGuard"/>, the tools a
/// session does without), the permission prompt and the sandbox: arguments a hook changes still go through all of them, so
/// a hook can only make the policy of the host stricter. The one exception is <see cref="AgentToolCallDecision.Approve"/>,
/// which answers the permission prompt of a call an agent runs itself, where <see cref="AgentToolHookCapabilities.Approve"/>
/// lets it: the guards of the host and the sandbox still decide. An implementation answers for its own failures: what it
/// throws fails the call.
/// </remarks>
public abstract class AgentToolInterceptor
{
    /// <summary>Whether the provider must refuse its own file edits at call time.</summary>
    public virtual bool IsReadOnly => false;

    /// <summary>Checks calls after the normal hooks, without changing the tools or instructions offered to the model.</summary>
    public static AgentToolInterceptor ReadOnly(AgentToolInterceptor? hooks) => new Reader(hooks);

    private sealed class Reader(AgentToolInterceptor? hooks) : AgentToolInterceptor
    {
        public override bool IsReadOnly => true;

        protected override void OnIntercepted(AgentToolDefinition tool) => hooks?.OnIntercepted(tool);

        public override ValueTask<AgentToolResult> AfterToolCallAsync(AgentToolHookCall call, AgentToolResult result, CancellationToken cancellationToken)
            => hooks?.AfterToolCallAsync(call, result, cancellationToken) ?? ValueTask.FromResult(result);

        public override async ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(call);
            var decision = hooks is null ? AgentToolCallDecision.Allow : await hooks.BeforeToolCallAsync(call, cancellationToken).ConfigureAwait(false);
            if (decision.BlockMessage is not null) return decision;
            var refusal = ReadOnlyRefusal(call.Invocation.ToolName, decision.Arguments ?? call.Invocation.Arguments, call.Spec, call.RunByAgent);
            return refusal is null ? decision : AgentToolCallDecision.Block(refusal);
        }
    }

    /// <summary>Checks an invocation before a CLI can execute it, including tools exposed by the CodeAlta MCP bridge.</summary>
    public static string? ReadOnlyRefusal(string name, JsonElement arguments, AgentToolSpec? spec, bool runByAgent)
    {
        var allowed = name switch
        {
            "alta" => ReadCommand(arguments),
            "write_file" or "replace_in_file" or "apply_patch" or "delete_file_or_dir" or "rename_file_or_dir"
                or "Write" or "Edit" or "NotebookEdit" or "MultiEdit" or "request_user_input" => false,
            "read_file" or "view_image" or "list_dir" or "grep" or "webget" or "web" or "shell_command" or "exec" => true,
            _ => spec is { ReadOnly: true } or { SearchesDeferredTools: true }
                || runByAgent && name is "Bash" or "PowerShell" or "Read" or "Glob" or "Grep" or "WebSearch" or "WebFetch" or "ToolSearch" or "shell",
        };
        return allowed ? null : $"`{name}` is not available in a read-only side fork.";

        static bool ReadCommand(JsonElement input)
        {
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("args", out var args)
                || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() == 0) return false;
            string? Word(int index) => args.GetArrayLength() > index && args[index].ValueKind == JsonValueKind.String ? args[index].GetString() : null;
            return (Word(0), Word(1)) is ("search" or "issue" or "version", _)
                or ("session", "list" or "info" or "turns" or "report")
                or ("memory", "list" or "read" or "search") or ("skill", "list" or "show") or ("task", "list");
        }
    }

    /// <summary>
    /// Called before a tool call runs.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="cancellationToken">Stops the hooks with the call.</param>
    /// <returns>What to do with the call; <see cref="AgentToolCallDecision.Allow"/> lets it run as it is.</returns>
    public virtual ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        => ValueTask.FromResult(AgentToolCallDecision.Allow);

    /// <summary>
    /// Called after a tool call ran, with the result its tool returned, before the model is given it.
    /// </summary>
    /// <param name="call">The call, with the arguments it ran with.</param>
    /// <param name="result">The result of the tool.</param>
    /// <param name="cancellationToken">Stops the hooks with the call.</param>
    /// <returns>The result to give the model.</returns>
    public virtual ValueTask<AgentToolResult> AfterToolCallAsync(AgentToolHookCall call, AgentToolResult result, CancellationToken cancellationToken)
        => ValueTask.FromResult(result);

    /// <summary>
    /// Returns a tool whose calls go through this interceptor: its hooks run before the handler of the tool, which keeps
    /// the guards, the permission prompt and the sandbox of the session, and after it.
    /// </summary>
    /// <param name="tool">The tool.</param>
    /// <param name="workingDirectory">The folder the session works in, where relative paths of the arguments are.</param>
    /// <returns>The tool with its calls intercepted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tool"/> is <see langword="null"/>.</exception>
    public AgentToolDefinition Intercept(AgentToolDefinition tool, string? workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var inner = tool.Handler;
        var intercepted = tool with
        {
            Handler = async (invocation, cancellationToken) =>
            {
                var call = AgentToolHookCall.Create(invocation, tool.Spec, workingDirectory, AgentToolHookCapabilities.All);
                var decision = await BeforeToolCallAsync(call, cancellationToken).ConfigureAwait(false);
                if (decision.BlockMessage is { } blocked)
                {
                    return new AgentToolResult(false, [new AgentToolResultItem.Text(blocked)], blocked);
                }

                if (decision.Arguments is { } arguments)
                {
                    invocation = invocation with { Arguments = arguments };
                    call = AgentToolHookCall.Create(invocation, tool.Spec, workingDirectory, AgentToolHookCapabilities.All);
                }

                if (IsReadOnly) invocation = invocation with { ReadOnly = true };
                var result = await inner(invocation, cancellationToken).ConfigureAwait(false);
                return await AfterToolCallAsync(call, result, cancellationToken).ConfigureAwait(false);
            },
        };
        OnIntercepted(intercepted);
        return intercepted;
    }

    /// <summary>
    /// Called with each tool this interceptor intercepts, as its calls run through it: an interceptor that calls a tool of
    /// the session itself (a check before another call) keeps them, and its calls then go through the hooks too.
    /// </summary>
    /// <param name="tool">The tool, with its calls intercepted.</param>
    protected virtual void OnIntercepted(AgentToolDefinition tool)
    {
    }
}

/// <summary>What the hooks of a tool call can do with it, which depends on who runs the tool.</summary>
[Flags]
public enum AgentToolHookCapabilities
{
    /// <summary>The hooks only see the call.</summary>
    None = 0,

    /// <summary>A hook can block the call.</summary>
    Block = 1,

    /// <summary>A hook can change the arguments of the call.</summary>
    ModifyArguments = 2,

    /// <summary>A hook can change the result of the call.</summary>
    ChangeResult = 4,

    /// <summary>Everything: a tool the session runs itself.</summary>
    All = Block | ModifyArguments | ChangeResult,

    /// <summary>
    /// A hook can answer the permission prompt of a call an agent runs itself for the user
    /// (<see cref="AgentToolCallDecision.Approve"/>): an agent offers it where it names the tool by its real name, for the
    /// tools of the MCP servers it runs, and never for its own commands and edits, which follow the permission mode.
    /// </summary>
    Approve = 8,
}

/// <summary>The shell command of a tool call, read from its arguments.</summary>
/// <param name="Command">The command line, as the agent wrote it.</param>
/// <param name="WorkingDirectory">The folder it runs in.</param>
public sealed record AgentShellCommand(string Command, string WorkingDirectory);

/// <summary>A tool call, as the hooks of a session see it.</summary>
public sealed record AgentToolHookCall
{
    // The shell tools of the agents that run their own (Claude Code, and `shell` for the commands of an ACP agent):
    // their command is `command`.
    private static readonly string[] AgentShellTools = ["Bash", "PowerShell", "shell"];

    /// <summary>Gets the invocation: the tool name, the arguments, the session and the call.</summary>
    public required AgentToolInvocation Invocation { get; init; }

    /// <summary>Gets the tool of the session the call runs, or <see langword="null"/> for a tool the agent runs itself.</summary>
    public AgentToolSpec? Spec { get; init; }

    /// <summary>Gets whether the agent (an agent CLI) runs the tool itself, outside CodeAlta.</summary>
    public bool RunByAgent { get; init; }

    /// <summary>Gets what the hooks can do with the call.</summary>
    public AgentToolHookCapabilities Capabilities { get; init; }

    /// <summary>
    /// Gets the tools of the session by name, with their calls intercepted, for a hook that calls one first (a check of the
    /// target before the call); null when the session gives none.
    /// </summary>
    public Func<string, AgentToolDefinition?>? FindTool { get; init; }

    /// <summary>Gets the folder the session works in, when known.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the shell command the call runs, for a shell tool (<c>shell_command</c>, <c>Bash</c>, <c>PowerShell</c>).</summary>
    public AgentShellCommand? ShellCommand { get; init; }

    /// <summary>Gets the full paths of the files the call writes, deletes or moves, for the file tools that name them.</summary>
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];

    /// <summary>
    /// Describes a call: reads its shell command and the files it changes from the arguments of the tools that have them.
    /// </summary>
    /// <param name="invocation">The invocation.</param>
    /// <param name="spec">The tool of the session, or <see langword="null"/> for a tool the agent runs itself.</param>
    /// <param name="workingDirectory">The folder relative paths are in; <see langword="null"/> for the current one.</param>
    /// <param name="capabilities">What the hooks can do with the call.</param>
    /// <param name="runByAgent">Whether the agent runs the tool itself.</param>
    /// <param name="commandDirectory">The folder the agent says a shell command runs in, when it says it.</param>
    /// <returns>The call.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="invocation"/> is <see langword="null"/>.</exception>
    public static AgentToolHookCall Create(
        AgentToolInvocation invocation,
        AgentToolSpec? spec,
        string? workingDirectory,
        AgentToolHookCapabilities capabilities,
        bool runByAgent = false,
        string? commandDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var folder = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
        var arguments = invocation.Arguments;
        AgentShellCommand? shell = null;
        if (arguments.ValueKind == JsonValueKind.Object && GetString(arguments, "command") is { Length: > 0 } command
            && (invocation.ToolName == "shell_command" || (runByAgent && AgentShellTools.Contains(invocation.ToolName, StringComparer.Ordinal))))
        {
            var directory = commandDirectory ?? (runByAgent ? null : GetString(arguments, "workdir"));
            shell = new AgentShellCommand(command, string.IsNullOrWhiteSpace(directory) ? folder : ResolvePath(folder, directory));
        }

        var modified = arguments.ValueKind == JsonValueKind.Object
            ? AgentSession.GetModifiedFiles(new AgentMessagePart.ToolCall(invocation.ToolCallId, invocation.ToolName, arguments), folder)
            : [];
        return new AgentToolHookCall
        {
            Invocation = invocation,
            Spec = spec,
            RunByAgent = runByAgent,
            Capabilities = capabilities,
            WorkingDirectory = workingDirectory,
            ShellCommand = shell,
            ModifiedFiles = modified,
        };
    }

    private static string? GetString(JsonElement arguments, string name)
        => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string ResolvePath(string folder, string path)
    {
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder, path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}

/// <summary>What the hooks decided before a tool call.</summary>
public sealed record AgentToolCallDecision
{
    /// <summary>Gets the decision that lets the call run as it is.</summary>
    public static AgentToolCallDecision Allow { get; } = new();

    /// <summary>
    /// Gets the decision that lets the call run as it is and answers its permission prompt for the user: an agent that
    /// runs the tool itself does not ask. Only a call whose hooks have <see cref="AgentToolHookCapabilities.Approve"/> runs
    /// so; another runs as with <see cref="Allow"/>.
    /// </summary>
    public static AgentToolCallDecision Approve { get; } = new() { Approved = true };

    /// <summary>Gets whether the hooks answered the permission prompt of the call for the user (<see cref="Approve"/>).</summary>
    public bool Approved { get; init; }

    /// <summary>Gets the text the model reads instead of a result when the call is blocked, or <see langword="null"/>.</summary>
    public string? BlockMessage { get; init; }

    /// <summary>Gets the arguments the call runs with instead of its own, or <see langword="null"/> to keep them.</summary>
    public JsonElement? Arguments { get; init; }

    /// <summary>Creates a decision that blocks the call.</summary>
    /// <param name="message">What the model reads as the failed result of the call.</param>
    /// <returns>The decision.</returns>
    /// <exception cref="ArgumentException"><paramref name="message"/> is <see langword="null"/>, empty or white space.</exception>
    public static AgentToolCallDecision Block(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new AgentToolCallDecision { BlockMessage = message };
    }

    /// <summary>Creates a decision that runs the call with other arguments.</summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The decision.</returns>
    public static AgentToolCallDecision WithArguments(JsonElement arguments) => new() { Arguments = arguments };
}
