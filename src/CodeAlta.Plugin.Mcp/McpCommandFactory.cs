using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.Plugin.Mcp;

internal sealed record McpCommandFactoryOptions
{
    public string? UserHomeDirectory { get; init; }

    // The CodeAlta root in place of <home>/.alta (McpHome.CodeAltaRoot).
    public string? CodeAltaRoot { get; init; }

    public McpHome Home
    {
        get => new(UserHomeDirectory, CodeAltaRoot) { ResolveCopilotFolder = _resolveCopilotFolder };
        init => (UserHomeDirectory, CodeAltaRoot, _resolveCopilotFolder) = (value.UserHomeDirectory, value.CodeAltaRoot, value.ResolveCopilotFolder);
    }

    private readonly Func<string?>? _resolveCopilotFolder;

    // The plugin's connections, which the tools an activation registers in a run call through.
    public McpSessionConnections? Connections { get; init; }

    // The plugin's cache of configuration, which the runtimes of the commands read through and their writes invalidate.
    public McpConfigCache? ConfigCache { get; init; }

    // The variables of the identity of a session, which the servers of the session that calls are started with.
    public Func<string?, CancellationToken, ValueTask<AgentProcessEnvironment>>? SessionEnvironment { get; init; }

    // Whether the session's runs explicitly recorded its scope (distinguishing a projectless global session from an unknown scope).
    public bool HasSessionScope { get; init; }

    // The project the runs of the session that calls start its servers for; null to resolve it from the call (unless HasSessionScope is true).
    public string? SessionProjectDirectory { get; init; }

    // The active workspace (such as a git worktree) of the calling session; null falls back to SessionProjectDirectory.
    public string? SessionWorkspaceDirectory { get; init; }

    // What the skill commands keep, for a host that loads the skills of the servers; null for another host.
    public McpSkillServices? Skills { get; init; }

    // Whether the commands that write mcp.json or config.toml fail instead (McpPluginOptions.ReadOnlyConfiguration).
    public bool ReadOnlyConfiguration { get; init; }
}

internal static class McpCommandFactory
{
    public static Command CreateCommand(PluginAltaCommandContext context)
        => CreateCommand(context, new McpCommandFactoryOptions());

    public static Command CreateCommand(PluginAltaCommandContext context, McpActivationState activationState)
        => CreateCommand(context, new McpCommandFactoryOptions(), activationState);

    internal static Command CreateCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => CreateCommand(context, options, activationState: null);

    internal static Command CreateCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, McpActivationState? activationState)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var command = Group("mcp", "Inspect and manage configured Model Context Protocol servers.");
        if (activationState is not null)
        {
            command.Add(CreateActivateCommand(context, options, activationState));
        }

        command.Add(CreateListCommand(context, options));
        command.Add(CreateStatusCommand(context, options));
        command.Add(CreateAuthCommand(context, options));
        command.Add(CreateConfigCommand(context, options));
        command.Add(CreateServerCommand(context, options));
        command.Add(CreateToolCommand(context, options, activationState));
        if (options.Skills is { } skills && activationState is not null)
        {
            command.Add(McpSkillCommands.Create(context, options, skills, activationState));
        }
        AddHelpText(
            command,
            "Configuration commands read and write the CodeAlta MCP files: project .alta/mcp.json and global ~/.alta/mcp.json.",
            "Servers of other tools are read where they are and never written: project .mcp.json, .github/mcp.json, .vscode/mcp.json and ~/.copilot/mcp-config.json.",
            "Tool commands lazily connect to configured stdio and HTTP/SSE MCP servers with bounded startup and tool-call timeouts.",
            "`alta mcp activate <id>` called by an agent registers the server's tools in the running turn: call them in the next step, without ending the turn.",
            "Examples: `alta mcp list`; `alta mcp auth login docs`; `alta mcp tool search`; `alta mcp tool describe --server memory --tool read_graph`; `alta mcp tool call --server memory --tool echo --arguments {\"text\":\"hi\"}`.");
        return command;
    }

    private static Command CreateActivateCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, McpActivationState activationState)
    {
        var ids = new List<string>();
        var command = Leaf("activate", "Activate configured MCP servers, or single tools of them, for the current session: their tools are registered in the running turn and on later agent runs.");
        command.Add("<id>*", "MCP server ids to activate, or `<server>/<tool>` for one tool of a server.", value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                ids.Add(value.Trim());
            }
        });
        command.Add(async (_, _) =>
        {
            if (ids.Count == 0)
            {
                return WriteError(context, "missing_server", "Specify at least one MCP server id to activate.");
            }

            var sandboxServers = await SandboxServersAsync(context).ConfigureAwait(false);
            var snapshot = Discover(context, options);
            var configured = snapshot.EffectiveServers
                .Where(server => sandboxServers is null || sandboxServers.Contains(server.Definition.Key, StringComparer.Ordinal))
                .Select(static server => server.Definition.Key)
                .ToHashSet(StringComparer.Ordinal);
            // An id is a server, or a server and one of its tools: a tool name of MCP has no '/', a server key may.
            var serverKeys = new List<string>();
            var toolKeys = new List<(string Server, string Tool)>();
            var missing = new List<string>();
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                var slash = id.LastIndexOf('/');
                if (configured.Contains(id)) serverKeys.Add(id);
                else if (slash > 0 && slash < id.Length - 1 && configured.Contains(id[..slash])) toolKeys.Add((id[..slash], id[(slash + 1)..]));
                else missing.Add(slash > 0 ? id[..slash] : id);
            }

            if (missing.Count > 0)
            {
                if (RefuseOutsideSandbox(context, missing, sandboxServers) is { } unlisted) return unlisted;
                return WriteError(context, "server_not_found", "MCP server(s) are not configured: " + string.Join(", ", missing.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
            }

            var usedServers = serverKeys.Concat(toolKeys.Select(static tool => tool.Server)).Distinct(StringComparer.Ordinal).ToArray();
            if (await RefuseOutsideSpaceAsync(context, options, usedServers).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            var projectDirectory = ResolveProjectDirectory(context, options);
            var workspaceDirectory = ResolveWorkspaceDirectory(context, options);
            var scopeKey = ResolveActivationScopeKey(context, projectDirectory);
            var request = await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false);
            // The servers a sandboxed session activated before its sandbox are not started for it.
            var listed = await ListActivatedToolsAsync(
                    context,
                    options,
                    request,
                    usedServers.Concat(activationState.GetUsedServers(scopeKey).Where(server => sandboxServers is null || sandboxServers.Contains(server, StringComparer.Ordinal)))
                        .Distinct(StringComparer.Ordinal).ToArray())
                .ConfigureAwait(false);
            // A tool the server does not give, or that the policy turns off, is not activated: the server answered without it.
            var failedServers = listed.Diagnostics.Select(static diagnostic => diagnostic.Server).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var unknownTools = toolKeys
                .Where(key => !failedServers.Contains(key.Server) && !listed.Tools.Any(tool => tool.Server == key.Server && tool.Name == key.Tool))
                .Select(static key => key.Server + "/" + key.Tool)
                .ToArray();
            if (unknownTools.Length > 0)
            {
                foreach (var diagnostic in listed.Diagnostics)
                {
                    WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
                }

                return WriteError(context, "tool_not_found", "MCP tool(s) are not given by their server, or are turned off by the policy: " + string.Join(", ", unknownTools)
                    + ". List them with `alta mcp tool search --server <id>`.");
            }

            var activated = activationState.ActivateServers(scopeKey, serverKeys);
            activationState.ActivateTools(scopeKey, toolKeys);
            var direct = listed with { Tools = listed.Tools.Where(tool => activationState.IsActive(scopeKey, tool.Server, tool.Name)).ToArray() };
            activationState.UpdateToolCounts(
                scopeKey,
                direct.Tools
                    .GroupBy(static tool => tool.Server, StringComparer.Ordinal)
                    .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal));
            foreach (var diagnostic in direct.Diagnostics)
            {
                WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
            }

            // An agent run that called the command takes the tools at once: its next model request offers them,
            // so the model goes on in the same turn. Later runs get them from the activation, which the session keeps
            // in its journal: a resumed session has them again.
            var requested = direct.Tools.Where(tool => serverKeys.Contains(tool.Server, StringComparer.Ordinal) || toolKeys.Contains((tool.Server, tool.Name))).ToArray();
            // They are called as the tools of the session's runs are: on its server, with its identity.
            Action<string, string, string> recordUsed = (sessionId, server, tool) =>
                activationState.RecordUsedTool(McpActivationState.ResolveScopeKey(sessionId, null), server, tool);
            var registered = context.RunTools?.Promote(
                requested.Select(tool => McpPlugin.CreateAgentTool(tool, projectDirectory, workspaceDirectory, options.Home, options.Connections, request.SpaceId, options.SessionEnvironment, groupDescription: null, recordUsed)).ToArray()) ?? [];
            context.RunTools?.KeepLoaded([.. serverKeys.Select(McpToolReference.OfServer), .. toolKeys.Select(static key => McpToolReference.OfTool(key.Server, key.Tool))]);
            var availableNow = context.RunTools is { } runTools && requested.Length > 0 && requested.All(tool => runTools.IsDirect(tool.Alias));
            // What the servers of these tools say of them to the model: the run that activates them reads it here, the next
            // runs of the session in their prompt. A text that would not leave room for the record in the result is left to the prompt.
            var instructions = InstructionFields(listed.Instructions.Where(pair => requested.Any(tool => string.Equals(tool.Server, pair.Key, StringComparison.Ordinal))), activated: true);

            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.activate",
                version = 1,
                correlationId = context.CorrelationId,
                activatedServers = serverKeys.Order(StringComparer.Ordinal).ToArray(),
                activatedTools = toolKeys.Count == 0 ? null : toolKeys.Select(static key => key.Server + "/" + key.Tool).Order(StringComparer.Ordinal).ToArray(),
                activeServers = sandboxServers is null ? activated : activated.Where(key => sandboxServers.Contains(key, StringComparer.Ordinal)).ToArray(),
                activeToolCount = direct.Tools.Count,
                diagnosticCount = direct.Diagnostics.Count,
                toolsAvailable = availableNow ? "now" : "next_run",
                registeredToolCount = registered.Count,
                tools = toolKeys.Count == 0 ? null : requested.Select(static tool => tool.Alias).ToArray(),
                nextTurnRequired = !availableNow,
                note = availableNow
                    ? "The tools are registered for this turn: call them as mcp__<server>__<tool> in your next step, or as mcp.<server>.<tool> in your next exec script. Do not end the turn and do not wait for another message."
                    : "Activated for future runs; tools are available on the next agent run as mcp__<server>__<tool>.",
                serverInstructions = instructions.Entries,
                serverInstructionsNote = instructions.Note,
            });
            return 0;
        });
        AddHelpText(command, "Examples: `alta mcp activate memory`; `alta mcp activate github docs`; `alta mcp activate github/create_issue` (one tool).",
            "Called by an agent, the result says `toolsAvailable: now`: the tools are registered in the running turn and are called in the next step. Called from a terminal, or when a server gave no tool, they come with the next agent run.",
            "An agent's session keeps what it activated: a resumed session has the same tools again.",
            "A server may publish instructions for the model on the use of its tools: the result gives them in `serverInstructions`, and the later runs of the session have them in their prompt.");
        return command;
    }

    private static Command CreateListCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var command = Leaf("list", "List configured MCP servers without connecting to them.");
        command.Add(async (_, _) =>
        {
            var snapshot = await DiscoverVisibleAsync(context, options).ConfigureAwait(false);
            // A session lists the servers of its space.
            var spaceId = await SourceSpaceAsync(context).ConfigureAwait(false);
            var policy = spaceId is null ? null : LoadPolicy(context, options);
            var workspaceDirectory = ResolveWorkspaceDirectory(context, options);
            foreach (var server in snapshot.EffectiveServers.Where(server => policy?.IsServerInSpace(server.Definition.Key, spaceId) != false))
            {
                WriteRecord(context.Stdout, await CreateServerRecordAsync("alta.mcp.server", context, server, options.Home, workspaceDirectory).ConfigureAwait(false));
            }

            return 0;
        });
        return command;
    }

    private static Command CreateToolCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, McpActivationState? activationState)
    {
        var command = Group("tool", "Search, describe, and call tools from configured MCP servers.");
        command.Add(CreateToolSearchCommand(context, options, activationState));
        command.Add(CreateToolDescribeCommand(context, options));
        command.Add(CreateToolCallCommand(context, options, activationState));
        AddHelpText(
            command,
            "Tool commands lazily connect to stdio and HTTP/SSE MCP servers, list tools with a bounded startup timeout, and apply MCP policy filters.",
            "HTTP/SSE servers use headers from MCP JSON config; header values may reference environment variables with ${NAME}. For OAuth-enabled servers, run `alta mcp auth login <server>` first when browser authorization is required.");
        return command;
    }

    private static Command CreateAuthCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var command = Group("auth", "Manage CodeAlta-owned OAuth browser login tokens for HTTP MCP servers.");
        command.Add(CreateAuthStatusCommand(context, options));
        command.Add(CreateAuthLoginCommand(context, options));
        command.Add(CreateAuthLogoutCommand(context, options));
        AddHelpText(command, "Examples: `alta mcp auth status`; `alta mcp auth login docs`; `alta mcp auth logout docs`.");
        return command;
    }

    private static Command CreateAuthStatusCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? server = null;
        var command = Leaf("status", "Show OAuth token cache status for HTTP MCP servers without connecting to them.");
        command.Add("server=", "Filter by MCP server key.", value => server = value);
        command.Add(async (_, _) =>
        {
            var snapshot = await DiscoverVisibleAsync(context, options).ConfigureAwait(false);
            var workspaceDirectory = ResolveWorkspaceDirectory(context, options);
            foreach (var effective in snapshot.EffectiveServers.Where(item => string.IsNullOrWhiteSpace(server) || string.Equals(item.Definition.Key, server, StringComparison.Ordinal)))
            {
                WriteRecord(context.Stdout, await CreateOAuthStatusRecordAsync(context, effective.Definition, options.Home, workspaceDirectory).ConfigureAwait(false));
            }

            return 0;
        });
        return command;
    }

    private static Command CreateAuthLoginCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? server = null;
        var command = Leaf("login", "Open a browser OAuth flow for one HTTP MCP server and cache tokens in CodeAlta plugin state.");
        command.Add("<server>", "MCP HTTP server key.", value => server = value);
        command.Add(async (_, _) =>
        {
            var serverKey = RequireServerKey(server);
            if (await RefuseOutsideSandboxAsync(context, [serverKey]).ConfigureAwait(false) is { } unlisted) return unlisted;
            var definition = Discover(context, options).EffectiveServers.FirstOrDefault(item => string.Equals(item.Definition.Key, serverKey, StringComparison.Ordinal))?.Definition;
            if (definition is null)
            {
                return WriteError(context, "server_not_found", $"MCP server '{serverKey}' is not configured.");
            }

            if (definition.Transport != McpTransportKind.Http)
            {
                return WriteError(context, "unsupported_transport", $"MCP server '{serverKey}' does not use HTTP/SSE transport; browser OAuth is only available for remote HTTP MCP servers.");
            }

            await using var runtime = CreateRuntime(options);
            var result = await runtime.TestServerAsync(
                (await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false)) with
                {
                    ForceOAuth = true,
                    AllowOAuthBrowserLogin = true,
                    OpenOAuthBrowser = true,
                    OAuthStatus = message => WriteRecord(context.Stdout, new
                    {
                        type = "alta.mcp.auth.progress",
                        version = 1,
                        correlationId = context.CorrelationId,
                        server = serverKey,
                        message,
                    }),
                    OAuthPrompt = prompt => WriteRecord(context.Stdout, new
                    {
                        type = "alta.mcp.auth.progress",
                        version = 1,
                        correlationId = context.CorrelationId,
                        server = serverKey,
                        message = McpOAuthBrowserAuthorization.FormatPrompt(prompt),
                        authorizationUrl = prompt.AuthorizationUri.ToString(),
                        expiresAt = prompt.ExpiresAt,
                        timeoutSeconds = (long)prompt.Timeout.TotalSeconds,
                    }),
                },
                serverKey,
                context.CancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in result.Diagnostics)
            {
                WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
            }

            var succeeded = result.Tools.Count > 0 || result.Diagnostics.Count == 0;
            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.auth.login",
                version = 1,
                correlationId = context.CorrelationId,
                server = result.Server,
                status = succeeded ? "succeeded" : "failed",
                toolCount = result.Tools.Count,
                completedAt = DateTimeOffset.UtcNow,
            });
            return succeeded ? 0 : 1;
        });
        AddHelpText(command, $"Opens the browser and waits up to {McpOAuthBrowserAuthorization.FormatDuration(McpOAuthBrowserAuthorization.DefaultTimeout)} for it to come back; the progress record gives `authorizationUrl` and `expiresAt`. Example: `alta mcp auth login docs`.");
        return command;
    }

    private static Command CreateAuthLogoutCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? server = null;
        var command = Leaf("logout", "Delete CodeAlta-owned cached OAuth tokens for one HTTP MCP server.");
        command.Add("<server>", "MCP HTTP server key.", value => server = value);
        command.Add(async (_, _) =>
        {
            var serverKey = RequireServerKey(server);
            if (await RefuseOutsideSandboxAsync(context, [serverKey]).ConfigureAwait(false) is { } unlisted) return unlisted;
            var definition = Discover(context, options).EffectiveServers.FirstOrDefault(item => string.Equals(item.Definition.Key, serverKey, StringComparison.Ordinal))?.Definition;
            if (definition is null)
            {
                return WriteError(context, "server_not_found", $"MCP server '{serverKey}' is not configured.");
            }

            if (definition.Transport != McpTransportKind.Http)
            {
                return WriteError(context, "unsupported_transport", $"MCP server '{serverKey}' does not use HTTP/SSE transport; OAuth tokens are only available for remote HTTP MCP servers.");
            }

            var cache = new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(options.Home, definition, ResolveWorkspaceDirectory(context, options)));
            var existed = cache.Exists;
            cache.Delete();
            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.auth.logout",
                version = 1,
                correlationId = context.CorrelationId,
                server = serverKey,
                removed = existed,
            });
            return 0;
        });
        AddHelpText(command, "Example: `alta mcp auth logout docs`.");
        return command;
    }

    private static Command CreateToolSearchCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, McpActivationState? activationState)
    {
        string? server = null;
        string? query = null;
        var command = Leaf("search", "Search enabled tools from configured MCP servers.");
        command.Add("server=", "Only search one MCP server key.", value => server = value);
        command.Add("query=", "Case-insensitive text to match server, tool name, title, or description.", value => query = value);
        var refresh = false;
        command.Add("refresh", "Ask every server for its tools, also one listed less than a day ago: it is started.", value => refresh = value is not null);
        command.Add(async (_, _) =>
        {
            // A sandboxed session searches the servers of its profile alone: the others would start outside its sandbox.
            var sandboxServers = await SandboxServersAsync(context).ConfigureAwait(false);
            if (server is not null && RefuseOutsideSandbox(context, [server], sandboxServers) is { } unlisted)
            {
                return unlisted;
            }

            await using var runtime = CreateRuntime(options);
            var request = await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false);
            var tools = new List<McpRuntimeTool>();
            var diagnostics = new List<McpRuntimeDiagnostic>();
            var listedInstructions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var searched in server is null && sandboxServers is not null ? sandboxServers.Select(static key => (string?)key) : [server])
            {
                // A blank search filter means all servers to the runtime, never a sandbox grant.
                if (sandboxServers is not null && (string.IsNullOrWhiteSpace(searched) || searched != searched.Trim())) continue;
                var found = await runtime.SearchToolsAsync(request, searched, query: null, context.CancellationToken, useCache: !refresh).ConfigureAwait(false);
                tools.AddRange(found.Tools);
                diagnostics.AddRange(found.Diagnostics);
                foreach (var (key, text) in found.Instructions) listedInstructions[key] = text;
            }

            foreach (var diagnostic in diagnostics)
            {
                WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
            }

            // SearchToolsAsync returns only enabled, model-visible tools from successful listings. The query limits
            // the answer, not the next script. Unlike activation, discovery never journals a load or replaces a tool.
            Action<string, string, string>? recordUsed = activationState is null
                ? null
                : (sessionId, serverKey, toolName) => activationState.RecordUsedTool(McpActivationState.ResolveScopeKey(sessionId, null), serverKey, toolName);
            var indexed = context.RunTools?.AddScriptTools([.. tools.Select(tool => McpPlugin.CreateAgentTool(
                tool, request.ProjectDirectory, options.Home, options.Connections, request.SpaceId, options.SessionEnvironment, groupDescription: null, recordUsed))]);
            var matched = McpRuntimeService.FilterByQuery(tools, query);
            foreach (var tool in matched)
            {
                WriteRecord(context.Stdout, CreateToolRecord("alta.mcp.tool", context, tool));
            }
            var matching = matched.Count;
            var instructions = InstructionFields(listedInstructions);

            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.tool.search",
                version = 1,
                correlationId = context.CorrelationId,
                server,
                query,
                matchingToolCount = matching,
                serverInstructions = instructions.Entries,
                serverInstructionsNote = instructions.Note,
                diagnosticCount = diagnostics.Count,
                note = indexed is { Count: > 0 } ? "Indexed tools are available in the next `exec` without activation." : null,
            });
            return 0;
        });
        AddHelpText(
            command,
            "A server whose tools CodeAlta listed less than a day ago (an activation, a test, a run) is searched from that list, without starting it.",
            "In CodeAlta Desktop, `alta search --kind mcp <need>` also finds them by meaning, with the servers of every project of the space.",
            "Examples: `alta mcp tool search`; `alta mcp tool search --server memory --query graph`.");
        return command;
    }

    private static Command CreateToolDescribeCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? server = null;
        string? tool = null;
        var command = Leaf("describe", "Describe one enabled MCP tool.");
        command.Add("server=", "MCP server key.", value => server = value);
        command.Add("tool=", "MCP tool name on the server.", value => tool = value);
        command.Add(async (_, _) =>
        {
            var serverKey = RequireServerKey(server);
            var toolName = RequireToolName(tool);
            if (await RefuseOutsideSandboxAsync(context, [serverKey]).ConfigureAwait(false) is { } unlisted)
            {
                return unlisted;
            }

            var diagnostics = new List<McpRuntimeDiagnostic>();
            await using var runtime = CreateRuntime(options);
            var request = await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false);
            var (result, instructions) = await runtime.DescribeToolWithInstructionsAsync(request, serverKey, toolName, diagnostics, context.CancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in diagnostics)
            {
                WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
            }

            if (result is null)
            {
                return 1;
            }

            WriteRecord(context.Stdout, CreateToolRecord("alta.mcp.tool.describe", context, result, instructions));
            return 0;
        });
        AddHelpText(command, "Example: `alta mcp tool describe --server memory --tool read_graph`.");
        return command;
    }

    private static Command CreateToolCallCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, McpActivationState? activationState)
    {
        string? server = null;
        string? tool = null;
        string? argumentsJson = null;
        var command = Leaf("call", "Call one enabled MCP tool with a JSON object argument payload.");
        command.Add("server=", "MCP server key.", value => server = value);
        command.Add("tool=", "MCP tool name on the server.", value => tool = value);
        command.Add("arguments=", "JSON object with tool arguments. Defaults to {}.", value => argumentsJson = value);
        command.Add(async (_, _) =>
        {
            var serverKey = RequireServerKey(server);
            var toolName = RequireToolName(tool);
            if (!TryParseArguments(argumentsJson, out var arguments, out var errorMessage))
            {
                return WriteError(context, "invalid_arguments", errorMessage!);
            }

            if (await RefuseOutsideSandboxAsync(context, [serverKey]).ConfigureAwait(false) is { } unlisted)
            {
                return unlisted;
            }

            if (await RefuseByGuardAsync(context, options, serverKey, toolName, argumentsJson).ConfigureAwait(false) is { } guarded)
            {
                return guarded;
            }

            var diagnostics = new List<McpRuntimeDiagnostic>();
            var result = await CallToolAsync(context, options, await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false), serverKey, toolName, arguments, diagnostics).ConfigureAwait(false);
            foreach (var diagnostic in diagnostics)
            {
                WriteRecord(context.Stdout, CreateDiagnosticRecord(context, diagnostic));
            }

            if (result is null)
            {
                return 1;
            }

            if (activationState is not null && !string.IsNullOrWhiteSpace(context.SourceSessionId))
            {
                activationState.RecordUsedTool(McpActivationState.ResolveScopeKey(context.SourceSessionId, null), result.Server, result.Name);
            }

            // A host that shows views shows the one of the tool with the call of the command, as with the tool of the server.
            if (context.AttachApp is { } attach && options.Connections?.AdvertiseApps == true && result.App is { } app)
            {
                attach(new AgentToolAppResult(result.Server, result.Name, app.ResourceUri, app.StructuredContent, app.Meta, app.Content)
                {
                    // The view is told the arguments the server got, not the ones of the call of the alta tool.
                    Arguments = ParseArgumentsObject(argumentsJson),
                });
            }

            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.tool.call",
                version = 1,
                correlationId = context.CorrelationId,
                server = result.Server,
                tool = result.Name,
                alias = result.Alias,
                isError = result.IsError,
                contentText = result.ContentText,
                content = result.Content,
                structuredContent = result.StructuredContent,
                truncated = result.Truncated,
            });
            return result.IsError ? 2 : 0;
        });
        AddHelpText(
            command,
            "In CodeAlta Desktop, the view of a tool of an MCP App is shown to the user under this call.",
            "Example: `alta mcp tool call --server memory --tool echo --arguments {\"text\":\"hi\"}`.");
        return command;
    }

    private static Command CreateStatusCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? serverFilter = null;
        var command = Leaf("status", "Show MCP configuration status without connecting to servers.");
        command.Add("server=", "Filter by MCP server key.", value => serverFilter = value);
        command.Add(async (_, _) =>
        {
            var snapshot = await DiscoverVisibleAsync(context, options).ConfigureAwait(false);
            var effective = snapshot.EffectiveServers
                .Where(item => string.IsNullOrWhiteSpace(serverFilter) || string.Equals(item.Definition.Key, serverFilter, StringComparison.Ordinal))
                .ToArray();
            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.status",
                version = 1,
                correlationId = context.CorrelationId,
                configuredServerCount = snapshot.EffectiveServers.Count,
                matchingServerCount = effective.Length,
                invalidSourceCount = AllSources(snapshot).Count(static source => source.Exists && !source.IsValid),
                shadowedGlobalServerCount = snapshot.ShadowedServers.Count(static server => server.Definition.SourceScope == McpConfigScope.Global),
                shadowedServerCount = snapshot.ShadowedServers.Count,
                skippedServerCount = snapshot.ExternalSources.Sum(static source => source.SkippedServers.Count),
                defaultWriteScope = FormatScope(snapshot.DefaultWriteScope),
                connectionRuntime = "not_started",
            });
            foreach (var source in AllSources(snapshot).Where(static source => source.Exists && !source.IsValid))
            {
                WriteRecord(context.Stdout, CreateSourceRecord("alta.mcp.config.source", context, source, snapshot));
            }

            WriteSkippedServers(context, snapshot, "all");

            var workspaceDirectory = ResolveWorkspaceDirectory(context, options);
            foreach (var server in effective)
            {
                WriteRecord(context.Stdout, await CreateServerRecordAsync("alta.mcp.status.server", context, server, options.Home, workspaceDirectory).ConfigureAwait(false));
            }

            return 0;
        });
        return command;
    }

    private static Command CreateConfigCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var command = Group("config", "Inspect MCP configuration files.");
        command.Add(CreateConfigSourcesCommand(context, options));
        return command;
    }

    private static Command CreateConfigSourcesCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var includeMissing = false;
        var scope = "all";
        var command = Leaf("sources", "Show the global/project MCP config sources, the files of other tools that are read, and overlay diagnostics.");
        command.Add("include-missing", "Include missing fixed config files in output.", value => includeMissing = value is not null);
        command.Add("scope=", "Source scope to show: all, project, or global.", value => scope = ValidateScope(value));
        command.Add(async (_, _) =>
        {
            var snapshot = await DiscoverVisibleAsync(context, options).ConfigureAwait(false);
            foreach (var source in AllSources(snapshot).Where(source => ShouldEmitSource(source, includeMissing, scope)))
            {
                WriteRecord(context.Stdout, CreateSourceRecord("alta.mcp.config.source", context, source, snapshot));
            }

            foreach (var effective in snapshot.EffectiveServers.Where(item => ShouldEmitEffective(item, scope)))
            {
                WriteRecord(context.Stdout, new
                {
                    type = "alta.mcp.config.effective_server",
                    version = 1,
                    correlationId = context.CorrelationId,
                    server = effective.Definition.Key,
                    sourceScope = FormatScope(effective.Definition.SourceScope),
                    sourcePath = effective.Definition.SourcePath,
                    overlay = effective.OverridesGlobal ? "project-overrides-global" : FormatScope(effective.Definition.SourceScope),
                    shadowedGlobalPath = effective.ShadowedGlobalDefinition?.SourcePath,
                });
            }

            foreach (var shadowed in snapshot.ShadowedServers.Where(server => scope == "all" || scope == FormatScope(server.Definition.SourceScope)))
            {
                var definition = shadowed.Definition;
                WriteRecord(context.Stdout, new
                {
                    type = "alta.mcp.config.shadowed_server",
                    version = 1,
                    correlationId = context.CorrelationId,
                    server = definition.Key,
                    sourceScope = FormatScope(definition.SourceScope),
                    sourcePath = definition.SourcePath,
                    sourceOrigin = FormatOrigin(definition.SourceOrigin),
                    reason = definition.SourceScope == shadowed.OverriddenBy.SourceScope ? "same-scope-source-comes-first" : "project-overrides-global",
                    overriddenByPath = shadowed.OverriddenBy.SourcePath,
                });
            }

            WriteSkippedServers(context, snapshot, scope);

            return 0;
        });
        AddHelpText(command, "Examples: `alta mcp config sources --include-missing`; `alta mcp config sources --scope project`.");
        return command;
    }

    private static Command CreateServerCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var command = Group("server", "Add, remove, enable, and disable MCP server definitions.");
        command.Add(CreateServerAddCommand(context, options));
        command.Add(CreateServerRemoveCommand(context, options));
        command.Add(CreateServerEnableCommand(context, options));
        command.Add(CreateServerDisableCommand(context, options));
        AddHelpText(
            command,
            "Add/remove update only fixed MCP JSON config files. Enable/disable updates CodeAlta TOML policy and preserves JSON server definitions.",
            "Examples:",
            "  `alta mcp server add memory --command npx --arg -y --arg @modelcontextprotocol/server-memory`",
            "  `alta mcp server add docs --url https://example.test/mcp --header Authorization=Bearer... --scope project`",
            "  `alta mcp server remove memory --scope project`",
            "  `alta mcp server disable docs`.");
        return command;
    }

    private static Command CreateServerAddCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? serverKey = null;
        string? commandValue = null;
        string? url = null;
        string? cwd = null;
        string? scopeValue = null;
        var args = new List<string>();
        var envValues = new List<string>();
        var headerValues = new List<string>();
        var command = Leaf("add", "Add or update an MCP server in the selected JSON config scope.");
        command.Add("<server>", "MCP server key.", value => serverKey = value);
        command.Add("command=", "Stdio command to launch.", value => commandValue = value);
        command.Add("url=", "HTTP/SSE MCP endpoint URL.", value => url = value);
        command.Add("arg=", "Argument for a stdio server. Repeat for multiple arguments.", value => AddRequired(args, value, "--arg"));
        command.Add("cwd=", "Working directory for a stdio server.", value => cwd = value);
        command.Add("env=", "Environment entry KEY=VALUE for a stdio server. Repeat for multiple entries.", value => AddRequired(envValues, value, "--env"));
        command.Add("header=", "HTTP header KEY=VALUE for a remote server. Repeat for multiple entries.", value => AddRequired(headerValues, value, "--header"));
        command.Add("scope=", "Write scope: project or global. Defaults to project when available, otherwise global.", value => scopeValue = ValidateWriteScope(value));
        command.Add(async (_, _) =>
        {
            var key = RequireServerKey(serverKey);
            if (string.IsNullOrWhiteSpace(commandValue) == string.IsNullOrWhiteSpace(url))
            {
                return WriteError(context, "invalid_transport", "Specify exactly one of --command or --url.");
            }

            if (!string.IsNullOrWhiteSpace(commandValue) && headerValues.Count > 0)
            {
                return WriteError(context, "invalid_transport_fields", "--header can only be used with --url MCP servers.");
            }

            if (!string.IsNullOrWhiteSpace(url) && (args.Count > 0 || envValues.Count > 0 || !string.IsNullOrWhiteSpace(cwd)))
            {
                return WriteError(context, "invalid_transport_fields", "--arg, --env, and --cwd can only be used with --command MCP servers.");
            }

            // A stdio server is a program the caller chose, and an HTTP one may be CodeAlta's own server, where no session calls.
            if (await RefuseCommandsAsync(context, "add an MCP server, which runs a program or reaches a server of its choice").ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            var target = ResolveJsonWriteTarget(context, options, scopeValue, requireExplicitGlobalWhenProjectExists: false, serverKey: null);
            if (target.ErrorMessage is not null)
            {
                return WriteError(context, "invalid_scope", target.ErrorMessage);
            }

            try
            {
                var definition = new McpServerDefinition
                {
                    Key = key,
                    Transport = string.IsNullOrWhiteSpace(url) ? McpTransportKind.Stdio : McpTransportKind.Http,
                    SourceScope = target.Scope,
                    SourcePath = target.Path,
                    SourceFlavor = McpConfigFlavor.CodeAlta,
                    Command = string.IsNullOrWhiteSpace(commandValue) ? null : commandValue,
                    Args = args.ToArray(),
                    Cwd = string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                    Env = ParseAssignments(envValues, "--env"),
                    Url = string.IsNullOrWhiteSpace(url) ? null : url,
                    Headers = ParseAssignments(headerValues, "--header"),
                };
                var result = await WriteAsync(options, () => new McpConfigWriter().AddOrUpdateServerAsync(target.Path, target.Scope, definition, context.CancellationToken)).ConfigureAwait(false);
                WriteRecord(context.Stdout, new
                {
                    type = "alta.mcp.server.add",
                    version = 1,
                    correlationId = context.CorrelationId,
                    server = key,
                    scope = FormatScope(result.Scope),
                    path = result.Path,
                    format = FormatFlavor(result.Flavor),
                    transport = definition.Transport == McpTransportKind.Stdio ? "stdio" : "http",
                    createdFile = result.CreatedFile,
                    changed = result.Changed,
                });
                return 0;
            }
            catch (Exception ex) when (IsUserConfigException(ex))
            {
                return WriteError(context, "config_write_failed", ex.Message);
            }
        });
        return command;
    }

    private static Command CreateServerRemoveCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        string? serverKey = null;
        string? scopeValue = null;
        var command = Leaf("remove", "Remove an MCP server from one JSON config scope.");
        command.Add("<server>", "MCP server key.", value => serverKey = value);
        command.Add("scope=", "Write scope: project or global. Defaults to the project overlay entry when present.", value => scopeValue = ValidateWriteScope(value));
        command.Add(async (_, _) =>
        {
            var key = RequireServerKey(serverKey);
            var target = ResolveJsonWriteTarget(context, options, scopeValue, requireExplicitGlobalWhenProjectExists: true, key);
            if (target.ErrorMessage is not null)
            {
                return WriteError(context, "invalid_scope", target.ErrorMessage);
            }

            if (FindReadOnlyDefinition(Discover(context, options), key, target.Scope) is { } readOnly)
            {
                return WriteError(context, "read_only_source", $"MCP server '{key}' is defined in {readOnly.SourcePath}, which CodeAlta does not change. Use `alta mcp server disable {key}` to turn it off.");
            }

            try
            {
                var result = await WriteAsync(options, () => new McpConfigWriter().RemoveServerAsync(target.Path, target.Scope, key, context.CancellationToken)).ConfigureAwait(false);
                var project = ResolveProjectDirectory(context, options);
                McpManagementService.ForgetSkillsOfRemovedServer(options.Home, project, key, options.ConfigCache?.InheritedFolders(project));
                WriteRecord(context.Stdout, new
                {
                    type = "alta.mcp.server.remove",
                    version = 1,
                    correlationId = context.CorrelationId,
                    server = key,
                    scope = FormatScope(result.Scope),
                    path = result.Path,
                    format = FormatFlavor(result.Flavor),
                    changed = result.Changed,
                });
                return 0;
            }
            catch (Exception ex) when (IsUserConfigException(ex))
            {
                return WriteError(context, "config_write_failed", ex.Message);
            }
        });
        return command;
    }

    private static Command CreateServerEnableCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => CreateServerPolicyCommand(context, options, "enable", true, "Enable an MCP server in CodeAlta TOML policy while preserving its JSON definition.");

    private static Command CreateServerDisableCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => CreateServerPolicyCommand(context, options, "disable", false, "Disable an MCP server in CodeAlta TOML policy while preserving its JSON definition.");

    private static Command CreateServerPolicyCommand(PluginAltaCommandContext context, McpCommandFactoryOptions options, string name, bool enabled, string description)
    {
        string? serverKey = null;
        string? scopeValue = null;
        var global = false;
        var command = Leaf(name, description);
        command.Add("<server>", "MCP server key.", value => serverKey = value);
        command.Add("scope=", "Policy scope: project or global. Defaults to project when available, otherwise global.", value => scopeValue = ValidateWriteScope(value));
        command.Add("global", "Write global ~/.alta/config.toml policy.", value => global = value is not null);
        command.Add(async (_, _) =>
        {
            var key = RequireServerKey(serverKey);
            if (global && string.Equals(scopeValue, "project", StringComparison.OrdinalIgnoreCase))
            {
                return WriteError(context, "invalid_scope", "Use either --global or --scope project, not both.");
            }

            var target = ResolvePolicyWriteTarget(context, options, global ? "global" : scopeValue);
            if (target.ErrorMessage is not null)
            {
                return WriteError(context, "invalid_scope", target.ErrorMessage);
            }

            // A session cannot turn on a server its space does not have; turning one off is always allowed.
            if (enabled && await RefuseOutsideSpaceAsync(context, options, [key]).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            // Nor one the user turned off, when it may not start programs: the server is one.
            if (enabled && await RefuseCommandsAsync(context, "turn on an MCP server").ConfigureAwait(false) is { } denied)
            {
                return denied;
            }

            try
            {
                if (enabled && target.Scope == McpConfigScope.Project && LoadPolicy(context, options).Servers.GetValueOrDefault(key)?.DisabledByRepository is { } repo)
                    return WriteError(context, "repository_locked", $"Disabled by repository '{repo}'.");
                var result = await WriteAsync(options, () => new McpPolicyWriter().SetServerEnabledAsync(target.Path, target.Scope, key, enabled, context.CancellationToken)).ConfigureAwait(false);
                WriteRecord(context.Stdout, new
                {
                    type = enabled ? "alta.mcp.server.enable" : "alta.mcp.server.disable",
                    version = 1,
                    correlationId = context.CorrelationId,
                    server = key,
                    enabled = result.Enabled,
                    scope = FormatScope(result.Scope),
                    path = result.Path,
                    createdFile = result.CreatedFile,
                    changed = result.Changed,
                });
                return 0;
            }
            catch (Exception ex) when (IsUserConfigException(ex))
            {
                return WriteError(context, "policy_write_failed", ex.Message);
            }
        });
        return command;
    }

    // A write of the configuration or the policy: what the plugin read before is read again at its next request.
    private static async Task<T> WriteAsync<T>(McpCommandFactoryOptions options, Func<Task<T>> write)
    {
        if (options.ReadOnlyConfiguration)
        {
            throw new UnauthorizedAccessException("The MCP configuration is read-only in this process: mcp.json and config.toml are not written.");
        }

        try
        {
            return await write().ConfigureAwait(false);
        }
        finally
        {
            options.ConfigCache?.Invalidate();
        }
    }

    // A runtime of its own, with the capabilities of the sessions' connections: a server answers it as it answers them.
    internal static McpRuntimeService CreateRuntime(McpCommandFactoryOptions options)
        => options.Connections?.CreateRuntime(options.Home) ?? new McpRuntimeService(options.Home, options.ConfigCache);

    internal static McpConfigSnapshot Discover(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var projectPath = ResolveProjectDirectory(context, options);
        return new McpConfigDiscovery().Discover(new McpConfigPathOptions
        {
            Home = options.Home,
            ProjectDirectory = projectPath,
            InheritedProjectDirectories = options.ConfigCache?.InheritedFolders(projectPath) ?? [],
            SessionServers = options.ConfigCache?.SessionServers ?? [],
        });
    }

    // All configuration listings, including status and source details, must hide servers outside the sandbox.
    private static async ValueTask<McpConfigSnapshot> DiscoverVisibleAsync(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var snapshot = Discover(context, options);
        if (await SandboxServersAsync(context).ConfigureAwait(false) is not { } allowed) return snapshot;
        bool Visible(string key) => allowed.Contains(key, StringComparer.Ordinal);
        McpConfigSource Filter(McpConfigSource source) => source with
        {
            Servers = [.. source.Servers.Where(server => Visible(server.Key))],
            SkippedServers = [.. source.SkippedServers.Where(server => Visible(server.Key))],
            Diagnostic = null, // A file diagnostic can name any server of the file.
        };

        return snapshot with
        {
            EffectiveServers = [.. snapshot.EffectiveServers.Where(server => Visible(server.Definition.Key))],
            ShadowedServers = [.. snapshot.ShadowedServers.Where(server => Visible(server.Definition.Key))],
            Sources = [.. snapshot.Sources.Select(Filter)],
            ExternalSources = [.. snapshot.ExternalSources.Select(Filter)],
        };
    }

    // A session's call uses the project of the session's runs, which their servers were started for.
    internal static string? ResolveProjectDirectory(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => options.HasSessionScope ? options.SessionProjectDirectory
            : options.SessionProjectDirectory ?? McpPlugin.ResolveProjectPath(
                context.Services.Workspace.SelectedProjectPath,
                context.ScopeProjectPath,
                context.WorkingDirectory);

    // The active execution workspace (worktree when in a worktree, project folder otherwise, or null in a global session).
    internal static string? ResolveWorkspaceDirectory(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => options.HasSessionScope ? options.SessionWorkspaceDirectory
            : options.SessionWorkspaceDirectory ?? ResolveProjectDirectory(context, options);

    internal static string ResolveActivationScopeKey(PluginAltaCommandContext context, string? projectDirectory)
        => McpActivationState.ResolveScopeKey(
            string.IsNullOrWhiteSpace(context.SourceSessionId) ? context.Services.Sessions.SelectedSessionId : context.SourceSessionId,
            projectDirectory);

    // What the runtime is asked for a caller: the servers of the space of its session only, started with its identity.
    internal static async ValueTask<McpRuntimeRequest> CreateRuntimeRequestAsync(PluginAltaCommandContext context, McpCommandFactoryOptions options)
        => new()
        {
            Home = options.Home,
            ProjectDirectory = ResolveProjectDirectory(context, options),
            WorkspaceDirectory = ResolveWorkspaceDirectory(context, options),
            SpaceId = await SourceSpaceAsync(context).ConfigureAwait(false),
            Environment = options.SessionEnvironment is { } environment && !string.IsNullOrWhiteSpace(context.SourceSessionId)
                ? await environment(context.SourceSessionId, context.CancellationToken).ConfigureAwait(false)
                : null,
        };

    // The tools an activation lists: on the connections of the session that calls, as its runs list them, so the server
    // started for the activation is the one its calls and its next runs use. Without a session, on a connection of its own.
    private static async Task<McpRuntimeToolSearchResult> ListActivatedToolsAsync(
        PluginAltaCommandContext context,
        McpCommandFactoryOptions options,
        McpRuntimeRequest request,
        IReadOnlyCollection<string> servers)
    {
        if (options.Connections is { } connections && !string.IsNullOrWhiteSpace(context.SourceSessionId))
        {
            try
            {
                return await connections.ListToolsForServersAsync(context.SourceSessionId, request, servers, context.CancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return new McpRuntimeToolSearchResult
                {
                    Diagnostics = [new McpRuntimeDiagnostic { Code = "unavailable", Message = "The MCP plugin was stopped." }],
                };
            }
        }

        await using var runtime = CreateRuntime(options);
        return await runtime.ListToolsForServersAsync(request, servers, context.CancellationToken).ConfigureAwait(false);
    }

    // A call of a tool: on the connections of the session that calls, as the tools of an activation call, so the server
    // keeps its state between the calls and the view of the call talks to the server that answered. Without a session, on a
    // connection of its own.
    private static async Task<McpRuntimeToolCallResult?> CallToolAsync(
        PluginAltaCommandContext context,
        McpCommandFactoryOptions options,
        McpRuntimeRequest request,
        string server,
        string tool,
        IReadOnlyDictionary<string, object?> arguments,
        List<McpRuntimeDiagnostic> diagnostics)
    {
        if (options.Connections is { } connections && !string.IsNullOrWhiteSpace(context.SourceSessionId))
        {
            try
            {
                return await connections.CallToolAsync(context.SourceSessionId, request, server, tool, arguments, diagnostics, context.CancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                diagnostics.Add(new McpRuntimeDiagnostic { Code = "unavailable", Message = "The MCP plugin was stopped." });
                return null;
            }
        }

        await using var runtime = CreateRuntime(options);
        return await runtime.CallToolAsync(request, server, tool, arguments, diagnostics, context.CancellationToken).ConfigureAwait(false);
    }

    // A call the session makes through the command is checked as its own calls of that tool are (the guard of the run of an
    // automation): with the tool as the session has it, so that what the guard allows by name, pin and bounds is the same, and
    // never a way around it. A tool that cannot be described is not called: its call could not be checked.
    private static async ValueTask<int?> RefuseByGuardAsync(PluginAltaCommandContext context, McpCommandFactoryOptions options, string serverKey, string toolName,
        string? argumentsJson)
    {
        if (context.CheckSourceToolCallAsync is not { } check
            || context.HasSourceToolGuardAsync is { } guarded && !await guarded(context.CancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var diagnostics = new List<McpRuntimeDiagnostic>();
        McpRuntimeTool? described;
        await using (var runtime = CreateRuntime(options))
        {
            described = await runtime.DescribeToolAsync(await CreateRuntimeRequestAsync(context, options).ConfigureAwait(false), serverKey, toolName, diagnostics,
                context.CancellationToken).ConfigureAwait(false);
        }

        if (described is null)
        {
            return WriteError(context, "tool_call_refused",
                $"The tool {toolName} of the MCP server {serverKey} could not be described, so its call cannot be checked as the calls of this session are: it was not made."
                + (diagnostics.FirstOrDefault() is { } first ? " " + first.Message : string.Empty));
        }

        var spec = McpPlugin.CreateAgentTool(described, ResolveProjectDirectory(context, options), options.Home, null).Spec;
        return await check(spec, ParseArgumentsObject(argumentsJson), context.CancellationToken).ConfigureAwait(false) is { } refused
            ? WriteError(context, "tool_call_refused", refused)
            : null;
    }

    // The space of the session that calls the command; null for the user, who is not limited to a space.
    internal static async ValueTask<string?> SourceSpaceAsync(PluginAltaCommandContext context)
        => context.ResolveSourceSpaceIdAsync is { } resolve && !string.IsNullOrWhiteSpace(context.SourceSessionId)
            ? await resolve(context.CancellationToken).ConfigureAwait(false) ?? McpPolicyOptions.DefaultSpaceId
            : null;

    internal static McpPolicyOptions LoadPolicy(PluginAltaCommandContext context, McpCommandFactoryOptions options)
    {
        var projectDirectory = ResolveProjectDirectory(context, options);
        return options.ConfigCache?.LoadProjectPolicy(options.Home, projectDirectory) ?? new McpPolicyLoader().Load(McpPolicyWriter.GetGlobalPolicyPath(options.Home),
            projectDirectory is null ? null : McpPolicyWriter.GetProjectPolicyPath(projectDirectory));
    }

    // Refuses, for a session, the servers its space does not have, and for a sandboxed session the servers its profile does
    // not list, which would run outside its sandbox: nothing is activated, enabled or called then.
    internal static async ValueTask<int?> RefuseOutsideSpaceAsync(PluginAltaCommandContext context, McpCommandFactoryOptions options, IEnumerable<string> keys)
    {
        keys = keys.ToArray();
        if (await RefuseOutsideSandboxAsync(context, keys).ConfigureAwait(false) is { } unlisted) return unlisted;
        if (await SourceSpaceAsync(context).ConfigureAwait(false) is not { } spaceId) return null;
        var policy = LoadPolicy(context, options);
        var outside = keys.Where(key => !policy.IsServerInSpace(key, spaceId)).Distinct(StringComparer.Ordinal).OrderBy(static key => key, StringComparer.Ordinal).ToArray();
        return outside.Length == 0 ? null
            : WriteError(context, "server_not_in_space", string.Join(" ", outside.Select(key => McpRuntimeService.NotInSpaceMessage(key, spaceId))));
    }

    private static ValueTask<IReadOnlyList<string>?> SandboxServersAsync(PluginAltaCommandContext context)
        => context.ResolveSourceSandboxMcpServersAsync?.Invoke(context.CancellationToken) ?? default;

    // Refuses, for a sandboxed session, the servers its sandbox profile does not list.
    internal static async ValueTask<int?> RefuseOutsideSandboxAsync(PluginAltaCommandContext context, IEnumerable<string> keys)
        => RefuseOutsideSandbox(context, keys, await SandboxServersAsync(context).ConfigureAwait(false));

    private static int? RefuseOutsideSandbox(PluginAltaCommandContext context, IEnumerable<string> keys, IReadOnlyList<string>? sandboxServers)
    {
        if (sandboxServers is null) return null;
        var unlisted = keys.Where(key => !sandboxServers.Contains(key, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return unlisted.Length == 0 ? null
            : WriteError(context, "server_not_in_sandbox",
                $"This session is sandboxed, and its sandbox profile does not list the MCP server(s) {string.Join(", ", unlisted)}: they would run outside its sandbox. Ask the user to add them to the profile (`mcp_servers`).");
    }

    // Refuses what starts a program, or reaches a server, of the caller's choice to a session that may not do it: one
    // whose commands the user reviews, or whose shell is turned off.
    private static async ValueTask<int?> RefuseCommandsAsync(PluginAltaCommandContext context, string what)
        => context.ResolveSourceCommandRefusalAsync is { } resolve && await resolve(what, context.CancellationToken).ConfigureAwait(false) is { } message
            ? WriteError(context, "commands_refused", message)
            : null;

    private static McpWriteTarget ResolveJsonWriteTarget(
        PluginAltaCommandContext context,
        McpCommandFactoryOptions options,
        string? scopeValue,
        bool requireExplicitGlobalWhenProjectExists,
        string? serverKey)
    {
        var projectDirectory = ResolveProjectDirectory(context, options);
        var snapshot = Discover(context, options);
        var scope = ResolveJsonWriteScope(scopeValue, projectDirectory, snapshot, requireExplicitGlobalWhenProjectExists, serverKey);
        if (scope.ErrorMessage is not null)
        {
            return new McpWriteTarget(McpConfigScope.Global, string.Empty, scope.ErrorMessage);
        }

        var path = scope.Scope == McpConfigScope.Project
            ? McpConfigDiscovery.GetProjectConfigPath(projectDirectory!)
            : McpConfigDiscovery.GetGlobalConfigPath(options.Home);
        return new McpWriteTarget(scope.Scope, path, null);
    }

    private static McpScopeResolution ResolveJsonWriteScope(
        string? scopeValue,
        string? projectDirectory,
        McpConfigSnapshot snapshot,
        bool requireExplicitGlobalWhenProjectExists,
        string? serverKey)
    {
        if (!string.IsNullOrWhiteSpace(scopeValue))
        {
            var explicitScope = ParseScope(scopeValue);
            if (explicitScope == McpConfigScope.Project && string.IsNullOrWhiteSpace(projectDirectory))
            {
                return new McpScopeResolution(McpConfigScope.Project, "Project scope requires an invocation project directory.");
            }

            return new McpScopeResolution(explicitScope, null);
        }

        if (!string.IsNullOrWhiteSpace(projectDirectory))
        {
            if (!string.IsNullOrWhiteSpace(serverKey))
            {
                var projectHasServer = snapshot.Sources.Any(source => source.Scope == McpConfigScope.Project && source.IsValid && source.Servers.Any(server => string.Equals(server.Key, serverKey, StringComparison.Ordinal)));
                if (projectHasServer)
                {
                    return new McpScopeResolution(McpConfigScope.Project, null);
                }

                var globalHasServer = snapshot.Sources.Any(source => source.Scope == McpConfigScope.Global && source.IsValid && source.Servers.Any(server => string.Equals(server.Key, serverKey, StringComparison.Ordinal)));
                if (globalHasServer && requireExplicitGlobalWhenProjectExists)
                {
                    return new McpScopeResolution(McpConfigScope.Global, "The server exists only in global MCP config. Use --scope global to remove it from inside a project.");
                }
            }

            return new McpScopeResolution(McpConfigScope.Project, null);
        }

        return new McpScopeResolution(McpConfigScope.Global, null);
    }

    private static McpWriteTarget ResolvePolicyWriteTarget(PluginAltaCommandContext context, McpCommandFactoryOptions options, string? scopeValue)
    {
        var projectDirectory = ResolveProjectDirectory(context, options);
        var scope = string.IsNullOrWhiteSpace(scopeValue)
            ? string.IsNullOrWhiteSpace(projectDirectory) ? McpConfigScope.Global : McpConfigScope.Project
            : ParseScope(scopeValue);
        if (scope == McpConfigScope.Project && string.IsNullOrWhiteSpace(projectDirectory))
        {
            return new McpWriteTarget(McpConfigScope.Project, string.Empty, "Project policy scope requires an invocation project directory.");
        }

        var path = scope == McpConfigScope.Project
            ? McpPolicyWriter.GetProjectPolicyPath(projectDirectory!)
            : McpPolicyWriter.GetGlobalPolicyPath(options.Home);
        return new McpWriteTarget(scope, path, null);
    }

    private static bool ShouldEmitSource(McpConfigSource source, bool includeMissing, string scope)
        => (includeMissing || source.Exists) &&
           (scope == "all" || string.Equals(scope, FormatScope(source.Scope), StringComparison.OrdinalIgnoreCase));

    private static bool ShouldEmitEffective(McpEffectiveServer effective, string scope)
        => scope == "all" || string.Equals(scope, FormatScope(effective.Definition.SourceScope), StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<object> CreateServerRecordAsync(string type, PluginAltaCommandContext context, McpEffectiveServer server, McpHome home, string? workspaceDirectory = null)
    {
        var definition = server.Definition;
        var tokenStatus = definition.Transport == McpTransportKind.Http
            ? await new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(home, definition, workspaceDirectory), definition.OAuth?.ClientId).GetStatusAsync(definition.Key, CancellationToken.None).ConfigureAwait(false)
            : null;
        return new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            server = definition.Key,
            transport = definition.Transport == McpTransportKind.Stdio ? "stdio" : "http",
            status = "configured",
            sourceScope = FormatScope(definition.SourceScope),
            sourcePath = definition.SourcePath,
            sourceFormat = FormatFlavor(definition.SourceFlavor),
            sourceOrigin = FormatOrigin(definition.SourceOrigin),
            readOnly = definition.SourceOrigin != McpConfigOrigin.CodeAlta,
            overlay = server.OverridesGlobal ? "project-overrides-global" : FormatScope(definition.SourceScope),
            command = definition.Transport == McpTransportKind.Stdio ? definition.Command : null,
            args = definition.Transport == McpTransportKind.Stdio && definition.Args.Count > 0 ? McpRedactor.RedactArguments(definition.Args) : null,
            cwd = definition.Cwd,
            env = definition.Env.Count > 0 ? McpRedactor.RedactDictionary(definition.Env) : null,
            url = definition.Transport == McpTransportKind.Http ? McpRedactor.RedactUrl(definition.Url) : null,
            headers = definition.Headers.Count > 0 ? McpRedactor.RedactDictionary(definition.Headers) : null,
            oauthConfigured = definition.OAuth?.Enabled == true,
            oauthTokenCached = tokenStatus?.HasToken,
            oauthTokenExpiresAt = tokenStatus?.ExpiresAt,
            shadowedGlobalPath = server.ShadowedGlobalDefinition?.SourcePath,
        };
    }

    private static async ValueTask<object> CreateOAuthStatusRecordAsync(PluginAltaCommandContext context, McpServerDefinition definition, McpHome home, string? workspaceDirectory = null)
    {
        var status = definition.Transport == McpTransportKind.Http
            ? await new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(home, definition, workspaceDirectory), definition.OAuth?.ClientId).GetStatusAsync(definition.Key, CancellationToken.None).ConfigureAwait(false)
            : new McpOAuthTokenStatus { Server = definition.Key, HasToken = false };
        return new
        {
            type = "alta.mcp.auth.status",
            version = 1,
            correlationId = context.CorrelationId,
            server = definition.Key,
            transport = definition.Transport == McpTransportKind.Http ? "http" : "stdio",
            oauthAvailable = definition.Transport == McpTransportKind.Http,
            oauthConfigured = definition.OAuth?.Enabled == true,
            tokenCached = status.HasToken,
            tokenExpiresAt = status.ExpiresAt,
            cachePath = status.Path,
        };
    }

    private static (object[]? Entries, string? Note) InstructionFields(IEnumerable<KeyValuePair<string, string>> instructions, bool activated = false)
    {
        var entries = McpServerInstructions.ForRecord(instructions)
            .Select(static entry => new { server = entry.Server, instructions = entry.Instructions, omitted = entry.Instructions is null ? true : (bool?)null })
            .ToArray();
        if (entries.Length == 0) return default;

        var note = "Read `serverInstructions` before you use these tools. " + McpServerInstructions.Provenance;
        if (entries.Any(static entry => entry.omitted == true))
        {
            note += activated
                ? " An entry marked `omitted` was too long for this result: the prompt of the next run has it."
                : " An entry marked `omitted` was too long for this result.";
        }

        return (entries, note);
    }

    private static object CreateToolRecord(string type, PluginAltaCommandContext context, McpRuntimeTool tool, string? serverInstructions = null)
    {
        var instructions = serverInstructions is null ? default : InstructionFields([new(tool.Server, serverInstructions)]);
        return new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            server = tool.Server,
            tool = tool.Name,
            alias = tool.Alias,
            title = tool.Title,
            description = tool.Description,
            enabled = tool.Enabled,
            disabledReason = tool.DisabledReason,
            inputSchema = tool.InputSchema,
            outputSchema = tool.OutputSchema,
            serverInstructions = instructions.Entries,
            serverInstructionsNote = instructions.Note,
        };
    }

    internal static object CreateDiagnosticRecord(PluginAltaCommandContext context, McpRuntimeDiagnostic diagnostic)
        => new
        {
            type = "alta.mcp.tool.diagnostic",
            version = 1,
            correlationId = context.CorrelationId,
            code = diagnostic.Code,
            message = diagnostic.Message,
            server = diagnostic.Server,
            tool = diagnostic.Tool,
            transport = diagnostic.Transport,
        };

    private static object CreateSourceRecord(string type, PluginAltaCommandContext context, McpConfigSource source, McpConfigSnapshot snapshot)
        => new
        {
            type,
            version = 1,
            correlationId = context.CorrelationId,
            scope = FormatScope(source.Scope),
            origin = FormatOrigin(source.Origin),
            readOnly = source.Origin != McpConfigOrigin.CodeAlta,
            path = source.Path,
            exists = source.Exists,
            directoryExists = source.DirectoryExists,
            writable = source.IsWritable,
            valid = source.IsValid,
            format = source.Flavor is { } flavor ? FormatFlavor(flavor) : null,
            rootKey = source.RootKey,
            serverKeys = source.Servers.Select(static server => server.Key).OrderBy(static key => key, StringComparer.Ordinal).ToArray(),
            diagnostic = source.Diagnostic,
            defaultWriteScope = FormatScope(snapshot.DefaultWriteScope),
            wouldCreateParentDirectory = source.Origin == McpConfigOrigin.CodeAlta && !source.DirectoryExists,
            skippedServerKeys = source.SkippedServers.Count == 0 ? null : source.SkippedServers.Select(static server => server.Key).OrderBy(static key => key, StringComparer.Ordinal).ToArray(),
        };

    private static IEnumerable<McpConfigSource> AllSources(McpConfigSnapshot snapshot)
        => snapshot.Sources.Concat(snapshot.ExternalSources);

    // The definition in a file of another tool, when the CodeAlta file of the scope has none to remove.
    private static McpServerDefinition? FindReadOnlyDefinition(McpConfigSnapshot snapshot, string key, McpConfigScope scope)
    {
        var owned = snapshot.Sources.Any(source => source.Scope == scope && source.Servers.Any(server => string.Equals(server.Key, key, StringComparison.Ordinal)));
        return owned
            ? null
            : snapshot.ExternalSources.SelectMany(static source => source.Servers)
                .FirstOrDefault(server => string.Equals(server.Key, key, StringComparison.Ordinal));
    }

    private static void WriteSkippedServers(PluginAltaCommandContext context, McpConfigSnapshot snapshot, string scope)
    {
        foreach (var skipped in snapshot.ExternalSources.SelectMany(static source => source.SkippedServers).Where(server => scope == "all" || scope == FormatScope(server.Scope)))
        {
            WriteRecord(context.Stdout, new
            {
                type = "alta.mcp.config.skipped_server",
                version = 1,
                correlationId = context.CorrelationId,
                server = skipped.Key,
                sourceScope = FormatScope(skipped.Scope),
                sourcePath = skipped.Path,
                sourceOrigin = FormatOrigin(skipped.Origin),
                reason = FormatSkipReason(skipped.Reason),
                message = skipped.Message,
            });
        }
    }

    private static string FormatOrigin(McpConfigOrigin origin)
        => origin switch
        {
            McpConfigOrigin.Common => "common",
            McpConfigOrigin.Copilot => "copilot",
            McpConfigOrigin.Vscode => "vscode",
            _ => "codealta",
        };

    private static string FormatSkipReason(McpSkipReason reason)
        => reason switch
        {
            McpSkipReason.InputVariable => "input_variable",
            McpSkipReason.UnknownVariable => "unknown_variable",
            McpSkipReason.EnvironmentFile => "environment_file",
            _ => "invalid",
        };

    private static string ValidateScope(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "all";
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "all" or "project" or "global"
            ? normalized
            : throw new CommandOptionException("Scope must be 'all', 'project', or 'global'.", "--scope");
    }

    private static string ValidateWriteScope(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "project" or "global"
            ? normalized
            : throw new CommandOptionException("Scope must be 'project' or 'global'.", "--scope");
    }

    private static McpConfigScope ParseScope(string value)
        => string.Equals(value, "project", StringComparison.OrdinalIgnoreCase) ? McpConfigScope.Project : McpConfigScope.Global;

    internal static string RequireServerKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CommandOptionException("A non-empty MCP server key is required.", "<server>");
        }

        return value.Trim();
    }

    private static string RequireToolName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CommandOptionException("A non-empty MCP tool name is required.", "--tool");
        }

        return value.Trim();
    }

    // The arguments TryParseArguments accepted, as one JSON object.
    private static JsonElement ParseArgumentsObject(string? json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return document.RootElement.Clone();
    }

    private static bool TryParseArguments(string? json, out IReadOnlyDictionary<string, object?> arguments, out string? errorMessage)
    {
        arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "--arguments must be a JSON object.";
                return false;
            }

            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                result[property.Name] = property.Value.Clone();
            }

            arguments = result;
            return true;
        }
        catch (JsonException ex)
        {
            errorMessage = $"--arguments must be valid JSON: {ex.Message}";
            return false;
        }
    }

    private static void AddRequired(List<string> values, string? value, string optionName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CommandOptionException($"{optionName} requires a non-empty value.", optionName);
        }

        values.Add(value);
    }

    private static IReadOnlyDictionary<string, string> ParseAssignments(IEnumerable<string> values, string optionName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var separatorIndex = value.IndexOf('=', StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                throw new CommandOptionException($"{optionName} values must use KEY=VALUE syntax.", optionName);
            }

            var key = value[..separatorIndex].Trim();
            if (key.Length == 0)
            {
                throw new CommandOptionException($"{optionName} values must include a non-empty key.", optionName);
            }

            result[key] = value[(separatorIndex + 1)..];
        }

        return result;
    }

    internal static int WriteError(PluginAltaCommandContext context, string code, string message)
    {
        WriteRecord(context.Stdout, new
        {
            type = "alta.mcp.error",
            version = 1,
            correlationId = context.CorrelationId,
            code,
            message,
        });
        return 1;
    }

    private static bool IsUserConfigException(Exception exception)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;

    private static string FormatScope(McpConfigScope scope)
        => scope == McpConfigScope.Project ? "project" : "global";

    private static string FormatFlavor(McpConfigFlavor flavor)
        => flavor switch
        {
            McpConfigFlavor.CodeAlta => "codealta",
            McpConfigFlavor.Copilot => "copilot",
            McpConfigFlavor.Vscode => "vscode",
            McpConfigFlavor.Claude => "claude",
            McpConfigFlavor.Intellij => "intellij",
            _ => flavor.ToString().ToLowerInvariant(),
        };

    internal static Command Group(string name, string description)
        => new(name, description)
        {
            new CommandUsage(),
            new HelpOption(),
        };

    internal static Command Leaf(string name, string description)
        => new(name, description)
        {
            new CommandUsage(),
            new HelpOption(),
        };

    internal static void AddHelpText(Command command, params string[] lines)
    {
        command.Add("");
        foreach (var line in lines)
        {
            command.Add(line);
        }
    }

    internal static void WriteRecord(TextWriter writer, object record)
    {
        writer.Write(JsonSerializer.Serialize(record, CreateJsonOptions()));
        writer.WriteLine();
    }

    private static JsonSerializerOptions CreateJsonOptions()
        => new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

    private readonly record struct McpWriteTarget(McpConfigScope Scope, string Path, string? ErrorMessage);

    private readonly record struct McpScopeResolution(McpConfigScope Scope, string? ErrorMessage);
}
