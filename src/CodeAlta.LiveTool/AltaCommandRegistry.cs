using System.Collections.Concurrent;
using System.Diagnostics;
using CodeAlta.Agent;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

/// <summary>
/// Builds fresh <c>alta</c> command trees and dispatches in-process invocations.
/// </summary>
public sealed class AltaCommandRegistry
{
    private readonly IReadOnlyList<IAltaCommandContributor> _contributors;
    private readonly ConcurrentQueue<AltaCommandRetentionLifetime> _retainedInvocations = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="AltaCommandRegistry"/> class.
    /// </summary>
    /// <param name="contributors">Command contributors. When omitted, built-in commands are registered.</param>
    public AltaCommandRegistry(IEnumerable<IAltaCommandContributor>? contributors = null)
    {
        _contributors = (contributors ?? [new BuiltInAltaCommandContributor(), new PluginAltaCommandContributor()]).ToArray();
        Options = AltaCommandRegistryOptions.Default;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AltaCommandRegistry"/> class with the built-in and plugin
    /// commands that <paramref name="options"/> allow.
    /// </summary>
    /// <param name="options">The options of the registry, such as <see cref="AltaCommandRegistryOptions.Cli"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public AltaCommandRegistry(AltaCommandRegistryOptions options)
        : this()
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
    }

    /// <summary>Gets the options of the registry.</summary>
    public AltaCommandRegistryOptions Options { get; }

    /// <summary>Gets policies contributed by the registered command contributors.</summary>
    /// <param name="context">The invocation context used to build policies.</param>
    public IReadOnlyList<AltaCommandPolicy> GetPolicies(AltaCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var contributionContext = new AltaCommandContributionContext { Invocation = context };
        return _contributors
            .SelectMany(contributor => contributor is BuiltInAltaCommandContributor
                ? contributor.GetCommandPolicies(contributionContext).Where(policy => Options.AllowsBuiltInRoot(RootOf(policy.Path)))
                : contributor.GetCommandPolicies(contributionContext))
            .Where(policy => !context.RestrictPlugins || !IsRestrictedPluginPath(policy.Path))
            .OrderBy(static policy => policy.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The command of a plugin that calls a tool for its caller, and checks that call as the tool itself.</summary>
    private const string McpToolCallPath = "mcp tool call";

    // A session whose tool calls a guard checks (the run of an automation, what it may do without a person) runs a command of
    // a plugin that changes something only as the guard allows a call of a tool named `alta <path>` with its arguments: a
    // command is never a way around the guard. `alta mcp tool call` checks the tool it calls, as the tool of the session.
    private async ValueTask<string?> CheckGuardedPluginCommandAsync(AltaCommandContext context, string? path, IReadOnlyList<string> args)
    {
        if (context.Caller.Kind != "agent" || context.Caller.SourceSessionId is not { Length: > 0 } sessionId
            || context.Services.Get<CodeAlta.Orchestration.Runtime.SessionRuntimeService>()?.ToolGuards is not { } guards)
            return null;
        var contributionContext = new AltaCommandContributionContext { Invocation = context };
        var (command, policy) = GuardedCommand(path,
            _contributors.OfType<PluginAltaCommandContributor>().SelectMany(contributor => contributor.GetCommandPolicies(contributionContext)));
        // The guard of the session is looked up for a command of a plugin that changes something only.
        if (policy is not { IsMutating: true } || await guards.FindAsync(sessionId, context.CancellationToken).ConfigureAwait(false) is null) return null;
        using var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("args");
            foreach (var arg in args) writer.WriteStringValue(arg);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        using var arguments = System.Text.Json.JsonDocument.Parse(buffer.ToArray());
        using var schema = System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"args":{"type":"array","items":{"type":"string"}}}}""");
        var spec = new AgentToolSpec("alta " + command, $"The command `alta {command}` of a plugin.", schema.RootElement.Clone());
        return await guards.CheckAsync(sessionId, spec, arguments.RootElement.Clone(), context.Cwd, context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds what the guard of a session checks for a command: the command without the name of the application the parser
    /// puts first (<c>alta jira comment</c> is <c>jira comment</c>), and its policy, the one of the command itself or the
    /// nearest one above it (a plugin that declares <c>jira</c> declares its whole tree). <c>mcp tool call</c> has none:
    /// it checks the tool it calls.
    /// </summary>
    /// <param name="resolvedPath">The path of the command, as the parser resolves it.</param>
    /// <param name="policies">The policies of the commands of plugins.</param>
    /// <returns>The command and its policy, or no policy when no plugin declares the command.</returns>
    internal static (string Command, AltaCommandPolicy? Policy) GuardedCommand(string? resolvedPath, IEnumerable<AltaCommandPolicy> policies)
    {
        var space = resolvedPath?.IndexOf(' ', StringComparison.Ordinal) ?? -1;
        var command = space < 0 ? string.Empty : resolvedPath![(space + 1)..].Trim();
        if (command.Length == 0 || string.Equals(command, McpToolCallPath, StringComparison.OrdinalIgnoreCase)) return (command, null);
        return (command, policies
            .Where(candidate => string.Equals(candidate.Path, command, StringComparison.OrdinalIgnoreCase)
                || command.StartsWith(candidate.Path + " ", StringComparison.OrdinalIgnoreCase))
            .MaxBy(static candidate => candidate.Path.Length));
    }

    private static string RootOf(string path)
    {
        var space = path.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? path : path[..space];
    }

    /// <summary>Creates a fresh <see cref="CommandApp"/> for one invocation.</summary>
    /// <param name="context">The invocation context captured by command actions.</param>
    /// <exception cref="InvalidOperationException">Commands require an owned <see cref="InvokeAsync"/> invocation when retention admission is registered.</exception>
    public CommandApp CreateCommandApp(AltaCommandContext context)
        => CreateCommandAppCore(context, pluginRoots: null);

    private CommandApp CreateCommandAppCore(AltaCommandContext context, HashSet<Command>? pluginRoots)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.RetentionLifetime is null && context.Services.Get<ISessionRetentionAdmission>() is not null)
            throw new InvalidOperationException("Retention admission requires AltaCommandRegistry.InvokeAsync.");
        var contributionContext = new AltaCommandContributionContext { Invocation = context };
        var app = new CommandApp(
            "alta",
            "Inspect and control the current CodeAlta host through finite JSONL commands.",
            new CommandConfig
            {
                StrictOptionParsing = true,
            })
        {
            new CommandUsage("Usage: {NAME} [options] <command> [command-options]"),
            new HelpOption(),
        };

        foreach (var contributor in _contributors)
        {
            if (contributor is not BuiltInAltaCommandContributor and not PluginAltaCommandContributor)
            {
                context.ClaimUnknownCommandWork();
            }
            var builtIn = contributor is BuiltInAltaCommandContributor;
            var isPlugin = contributor is PluginAltaCommandContributor;
            foreach (var node in contributor.CreateCommandLineNodes(contributionContext))
            {
                if (builtIn && node is Command { Name: var root } && !Options.AllowsBuiltInRoot(root)) continue;
                if (node is Command command)
                {
                    ObserveCommandOriginals(command, context);
                    if (isPlugin) pluginRoots?.Add(command);
                }
                app.Add(node);
            }
        }

        // An allow-list leaves out the guidance of the roots it removes; without one, the guidance is complete.
        AddRootGuidance(app, Options.AllowedBuiltInRoots is null ? static _ => true : app.SubCommands.ContainsKey, context.Caller.SubSessions);

        return app;
    }

    /// <summary>
    /// Describes the commands of the tree a caller gets, for the scripts of Code Mode: their paths, arguments, options
    /// and policies. The tree is built under a retention lifetime, as an invocation builds it, and nothing runs.
    /// </summary>
    /// <param name="context">The context of the caller, which decides the roots and the commands of plugins it gets.</param>
    /// <returns>The commands that run something, in the order of the tree.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public IReadOnlyList<Scripts.AltaCommandDescriptor> Describe(AltaCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var retentionLifetime = new AltaCommandRetentionLifetime(_retainedInvocations.Enqueue);
        var pluginRoots = new HashSet<Command>(ReferenceEqualityComparer.Instance);
        var app = CreateCommandAppCore(context with { RetentionLifetime = retentionLifetime }, pluginRoots);
        var policies = new Dictionary<string, AltaCommandPolicy>(StringComparer.OrdinalIgnoreCase);
        foreach (var policy in GetPolicies(context))
        {
            policies.TryAdd(policy.Path, policy);
        }

        var commands = new List<Scripts.AltaCommandDescriptor>();
        var seen = new HashSet<Command>(ReferenceEqualityComparer.Instance);
        foreach (var command in app.SubCommands.Values)
        {
            Describe(command, command.Name, policies, seen, commands, pluginRoots.Contains(command));
        }

        return context.RestrictPlugins ? [.. commands.Where(static command => !IsRestrictedPluginPath(command.Path))] : commands;
    }

    /// <summary>
    /// Describes the commands of the tree a caller gets after resolving session sub-session, sandbox, and plugin gates.
    /// </summary>
    /// <param name="context">The context of the caller, which decides the roots and the commands of plugins it gets.</param>
    /// <returns>The commands that run something, in the order of the tree.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public async ValueTask<IReadOnlyList<Scripts.AltaCommandDescriptor>> DescribeAsync(AltaCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (resolved, _) = await ResolveContextAsync(context, resolvePluginGit: true).ConfigureAwait(false);
        return Describe(resolved);
    }

    private static async ValueTask<(AltaCommandContext Context, AltaSessionSandbox? Sandbox)> ResolveContextAsync(
        AltaCommandContext context,
        bool resolvePluginGit)
    {
        // A session without sub-sessions sees no command that starts a session, in its help as in its calls.
        context = await AltaSubSessionsGate.ResolveAsync(context).ConfigureAwait(false);
        // Parsing, help and describing policies can all execute plugin factories.
        var (sandbox, unrestricted) = await AltaSandboxGate.ResolveAsync(context, context.Caller.SourceSessionId).ConfigureAwait(false);
        context = context with
        {
            UnrestrictedSession = unrestricted,
            Cwd = sandbox is null ? context.Cwd : await AltaSandboxGate.FolderOfCallerAsync(context).ConfigureAwait(false),
        };
        if (resolvePluginGit && unrestricted && context.Services.Get<AltaPluginWorkshop>()?.RequestReview is not null)
        {
            context = context with { PluginGitAllowed = await BuiltInAltaCommandContributor.CanManageGitAsync(context).ConfigureAwait(false) };
        }

        return (context, sandbox);
    }

    private static bool IsRestrictedPluginPath(string path)
        => string.Equals(RootOf(path), "plugin", StringComparison.OrdinalIgnoreCase) && !AltaSandboxGate.Allows("alta " + path);

    private static void Describe(Command command, string path, Dictionary<string, AltaCommandPolicy> policies, HashSet<Command> seen, List<Scripts.AltaCommandDescriptor> commands, bool isPluginCommand)
    {
        if (command.Hidden || !seen.Add(command))
        {
            return;
        }

        if (command.Action is not null)
        {
            var arguments = command.Arguments
                .Where(static argument => !argument.Hidden)
                // What a command takes after its named arguments (`<>`) is a list a script gives under `rest`.
                .Select(static argument => argument.IsRemainder
                    ? new Scripts.AltaArgumentDescriptor(Scripts.AltaArgumentDescriptor.RemainderName, Optional: true, IsList: true) { Description = argument.Description }
                    : new Scripts.AltaArgumentDescriptor(argument.BasePrototype.Trim('<', '>', '[', ']', '?', '*', '+'), argument.Optional, argument.IsList)
                    {
                        Description = argument.Description,
                    })
                .ToArray();
            var options = command.Options.Values
                .Distinct()
                .Where(static option => !option.Hidden && option is not HelpOption and not VersionOption)
                .Select(static option =>
                {
                    var names = option.GetNames().OrderByDescending(static name => name.Length).ToArray();
                    return new Scripts.AltaOptionDescriptor(names[0], names[1..], option.OptionValueType != OptionValueType.None)
                    {
                        Description = option.Description,
                        ValueOptional = option.OptionValueType == OptionValueType.Optional,
                    };
                })
                .ToArray();
            // A command whose first words choose what it does (`search load <ref>`) declares a policy for each of them, and
            // is one function for scripts: it is told as the form that changes something, so a script never repeats it as a read.
            var policy = command.SubCommands.Count == 0
                && policies.Values.FirstOrDefault(form => form.IsMutating && form.Path.StartsWith(path + " ", StringComparison.OrdinalIgnoreCase)) is { } changing
                ? changing
                : policies.GetValueOrDefault(path);
            commands.Add(new Scripts.AltaCommandDescriptor(path, command.Description, arguments, options) { Policy = policy, IsPluginCommand = isPluginCommand });
        }

        foreach (var child in command.SubCommands.Values)
        {
            Describe(child, path + " " + child.Name, policies, seen, commands, isPluginCommand);
        }
    }

    private static void ObserveCommandOriginals(Command command, AltaCommandContext context)
    {
        if (command.Action is { } action)
        {
            command.Action = async (run, args) =>
            {
                try { return await context.ObserveOriginalAsync(action(run, args).AsTask()).ConfigureAwait(false); }
                catch (Exception failure)
                {
                    context.RetentionLifetime?.ObserveFailure(failure);
                    throw;
                }
            };
        }
        foreach (var child in command.SubCommands.Values) ObserveCommandOriginals(child, context);
    }

    private static bool StartsSession(string line)
        => line.Contains("alta session create", StringComparison.Ordinal) || line.Contains("alta session fork", StringComparison.Ordinal);

    // Each example is written when the tree has its root command.
    private static readonly (string Root, string Line)[] RootGuidanceExamples =
    [
        ("project", "  `alta project current`; `alta project list`"),
        ("space", "  `alta space list`; `alta space show <space>` for the spaces that group the projects"),
        ("ask", "  `alta ask --stdin` to ask the user structured questions, then yield"),
        ("notes", "  `alta notes get`; `alta notes set --stdin`; `alta notes clear`"),
        ("session", "  `alta session current` to get the calling agent session id"),
        ("session", "  `alta session list --project <project> --state all --limit 20`"),
        ("session", "  `alta session result <session-id>`; `alta session metrics <session-id>`"),
        ("session", "  `alta session report <session-id-1> <session-id-2> --include=result,metrics`"),
        ("session", "  `alta session status <session-id>`"),
        ("session", "  `alta session tail <session-id> --last 10 --include assistant`"),
        ("session", "  `alta session create --project <project> --reasoning low`"),
        ("session", "  `alta session create --project <project> --same-model-as <session-id>`"),
        ("session", "  `alta session create --project <project> --no-sub-sessions`"),
        ("prompt", "  `alta prompt list`; `alta prompt create <prompt-id> --scope global --stdin`"),
        ("session", "  `alta session send <session-id> --prompt-id <prompt-id> --stdin`"),
        ("session", "  `alta session send <session-id> --stdin`"),
        ("session", "  `alta session steer <session-id> --message \"...\"`"),
        ("session", "  `alta session request <session-id> --reply-requested --stdin`"),
        ("session", "  `alta session fork <session-id> --before <turn>`; see `alta session turns`"),
        ("reminder", "  `alta reminder create --duration 60 --content \"...\"`; `alta reminder list`"),
        ("job", "  `alta job start --command \"...\"` to run a long command in the background and be sent its result; `alta job list`; `alta job output <job-id>`"),
        ("tool", "  `alta tool status`; `alta tool capability list`"),
    ];

    // A caller without sub-sessions is shown no example of a command that starts a session.
    private static void AddRootGuidance(CommandApp app, Func<string, bool> hasRoot, bool subSessions)
    {
        app.Add("");
        app.Add("Guidance: non-help commands return JSONL headed by `alta.result`; help is plain text.");
        app.Add("Use small limits for snapshots. Common examples:");
        foreach (var (root, line) in RootGuidanceExamples)
        {
            if (hasRoot(root) && (subSessions || !StartsSession(line))) app.Add(line);
        }

        if (hasRoot("session"))
        {
            app.Add(subSessions
                ? "Coordinate: delegate project-folder work to project sessions; use `session request`/`message` for peer-agent notes and `session steer` only for active runs."
                : "Coordinate: this session starts no session of its own; use `session request`/`message` for peer-agent notes and `session steer` only for active runs.");
        }
        app.Add("Discover: `alta <command> --help` or `alta <command> <subcommand> --help`.");
    }

    /// <summary>Dispatches one in-process invocation.</summary>
    /// <param name="args">Command arguments excluding the executable name.</param>
    /// <param name="context">The command context.</param>
    public async ValueTask<AltaCommandResult> InvokeAsync(
        IReadOnlyList<string> args,
        AltaCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);

        using var retentionLifetime = new AltaCommandRetentionLifetime(_retainedInvocations.Enqueue);
        context = context with { RetentionLifetime = retentionLifetime };
        var stopwatch = Stopwatch.StartNew();
        int commandExitCode;
        try
        {
            var (resolved, sandbox) = await ResolveContextAsync(context, resolvePluginGit: false).ConfigureAwait(false);
            context = resolved;
            var unrestricted = context.UnrestrictedSession;
            // These operations require positive attribution even on hosts that cannot resolve a session.
            if (args.Count >= 2 && string.Equals(args[0], "plugin", StringComparison.OrdinalIgnoreCase)
                && args[1].ToLowerInvariant() is "inspect" or "check-updates" or "add" or "upgrade" or "remove"
                && !context.UnrestrictedSession)
            {
                var what = $"run `alta plugin {args[1]}`";
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "sandbox.refused", AltaExitCodes.PolicyDenied,
                    AltaSandboxGate.Refusal(sandbox ?? new AltaSessionSandbox("unknown", []), what));
                return CaptureResult(AltaExitCodes.PolicyDenied, context, stopwatch.Elapsed, isHelp: false, error: what);
            }
            if (unrestricted && context.Services.Get<AltaPluginWorkshop>()?.RequestReview is not null
                && (args.Count == 0 || args[0].ToLowerInvariant() is "plugin" or "help" or "capabilities" or "--help"))
            {
                context = context with { PluginGitAllowed = await BuiltInAltaCommandContributor.CanManageGitAsync(context).ConfigureAwait(false) };
                if (!context.PluginGitAllowed && args.Count >= 2 && args[0].Equals("plugin", StringComparison.OrdinalIgnoreCase)
                    && BuiltInAltaCommandContributor.PluginGitVerbs.Contains(args[1], StringComparer.OrdinalIgnoreCase))
                {
                    const string reason = "Git plugin management requires an interactive, unrestricted Desktop session.";
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "plugin.denied", AltaExitCodes.PolicyDenied, reason);
                    return CaptureResult(AltaExitCodes.PolicyDenied, context, stopwatch.Elapsed, isHelp: false, error: reason);
                }
            }
            var parseApp = CreateCommandApp(context);
            var parseResult = parseApp.Parse(args, new CommandRunConfig { Out = TextWriter.Null, Error = TextWriter.Null });
            if (parseResult.HasErrors)
            {
                foreach (var error in parseResult.Errors)
                {
                    AltaJsonlWriter.WriteError(
                        context.Stderr,
                        context.CorrelationId,
                        "usage.invalid",
                        AltaExitCodes.Usage,
                        error.Message,
                        parseResult.ResolvedCommandPath,
                        BuildUsageHint(parseResult.ResolvedCommandPath),
                        ExtractSuggestions(error.Message));
                }

                return CaptureResult(
                    AltaExitCodes.Usage,
                    context,
                    stopwatch.Elapsed,
                    isHelp: false,
                    error: parseResult.Errors[0].Message);
            }

            if (parseResult.HelpRequested)
            {
                var helpApp = CreateCommandApp(context);
                var exitCode = await helpApp.RunAsync(
                        args,
                        new CommandRunConfig { Out = context.Stdout, Error = context.Stderr })
                    .ConfigureAwait(false);
                return CaptureResult(exitCode, context, stopwatch.Elapsed, isHelp: true, error: null);
            }

            if (!context.Caller.SubSessions && AltaSubSessionsGate.Gates(parseResult.ResolvedCommand))
            {
                var what = $"run `{parseResult.ResolvedCommandPath}`";
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "subSessions.refused", AltaExitCodes.PolicyDenied, AltaSubSessionsGate.Refusal(parseResult.ResolvedCommandPath));
                return CaptureResult(AltaExitCodes.PolicyDenied, context, stopwatch.Elapsed, isHelp: false, error: what);
            }

            // A sandboxed session runs only the commands that keep it in its sandbox: they all run here, outside it.
            if (sandbox is not null && !AltaSandboxGate.Allows(parseResult.ResolvedCommandPath))
            {
                var what = $"run `{parseResult.ResolvedCommandPath}`";
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "sandbox.refused", AltaExitCodes.PolicyDenied, AltaSandboxGate.Refusal(sandbox, what));
                return CaptureResult(AltaExitCodes.PolicyDenied, context, stopwatch.Elapsed, isHelp: false, error: what);
            }

            // A command of a plugin that changes something is, for the guard of the caller's session, one of its tool calls.
            if (await CheckGuardedPluginCommandAsync(context, parseResult.ResolvedCommandPath, args).ConfigureAwait(false) is { } guarded)
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "guard.refused", AltaExitCodes.PolicyDenied, guarded);
                return CaptureResult(AltaExitCodes.PolicyDenied, context, stopwatch.Elapsed, isHelp: false, error: guarded);
            }

            var runApp = CreateCommandApp(context);
            commandExitCode = await runApp.RunAsync(
                    args,
                    new CommandRunConfig { Out = context.Stdout, Error = context.Stderr })
                .ConfigureAwait(false);
            if (commandExitCode == 1 && HasJsonlError(context.Stderr))
            {
                // Built-in handlers return stable exit codes directly. Library action failures default to 1.
                commandExitCode = AltaExitCodes.Failure;
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            commandExitCode = AltaExitCodes.TimeoutOrCancellation;
            AltaJsonlWriter.WriteError(
                context.Stderr,
                context.CorrelationId,
                "runtime.cancelled",
                commandExitCode,
                "The alta command was cancelled.");
        }
        catch (Exception ex) when (CodeAlta.Orchestration.Runtime.SessionRuntimeService.FindSessionInUse(ex) is { } inUse)
        {
            // Another process (the command line, another instance) runs the session: nothing was changed.
            retentionLifetime.ObserveFailure(ex);
            commandExitCode = AltaExitCodes.Unsupported;
            AltaJsonlWriter.WriteError(
                context.Stderr,
                context.CorrelationId,
                "session.inUse",
                commandExitCode,
                inUse.Message);
        }
        catch (Exception ex)
        {
            retentionLifetime.ObserveFailure(ex);
            commandExitCode = AltaExitCodes.Failure;
            AltaJsonlWriter.WriteError(
                context.Stderr,
                context.CorrelationId,
                "runtime.failed",
                commandExitCode,
                ex.Message);
        }

        var firstError = ReadNonEmptyLines(context.Stderr.ToString() ?? string.Empty)
            .FirstOrDefault(line => line.Contains("\"type\":\"alta.error\"", StringComparison.Ordinal));
        return CaptureResult(commandExitCode, context, stopwatch.Elapsed, isHelp: false, error: firstError);
    }

    private static AltaCommandResult CaptureResult(
        int exitCode,
        AltaCommandContext context,
        TimeSpan duration,
        bool isHelp,
        string? error)
        => new()
        {
            ExitCode = exitCode,
            Stdout = context.Stdout.ToString() ?? string.Empty,
            Stderr = context.Stderr.ToString() ?? string.Empty,
            IsHelp = isHelp,
            Truncated = false,
            CorrelationId = context.CorrelationId,
            Duration = duration,
            MaxOutputRecords = context.MaxOutputRecords,
            MaxOutputBytes = context.MaxOutputBytes,
            Error = error,
        };

    private static IEnumerable<string> ReadNonEmptyLines(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return line;
            }
        }
    }

    private static bool HasJsonlError(TextWriter writer)
        => (writer.ToString() ?? string.Empty).Contains("\"type\":\"alta.error\"", StringComparison.Ordinal);

    private static string BuildUsageHint(string commandPath)
    {
        var normalized = string.IsNullOrWhiteSpace(commandPath) ? "alta" : commandPath.Trim();
        return $"Use `{normalized} --help` for usage.";
    }

    private static IReadOnlyList<string>? ExtractSuggestions(string message)
    {
        const string marker = "Did you mean: ";
        var index = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var suggestions = message[(index + marker.Length)..]
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return suggestions.Length == 0 ? null : suggestions;
    }
}
