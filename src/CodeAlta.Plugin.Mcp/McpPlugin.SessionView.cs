namespace CodeAlta.Plugin.Mcp;

/// <summary>
/// Persisted MCP tool activity observed in a session's state and journal, merged with live in-memory state when
/// describing the session's servers and tools.
/// </summary>
/// <param name="LoadedTools">Explicitly kept references (<c>mcp:server</c> or <c>mcp:server/tool</c>).</param>
/// <param name="DeferredLoadedToolNames">MCP tool aliases (<c>mcp__server__tool</c>) loaded via tool search.</param>
/// <param name="CalledToolNames">MCP tool aliases (<c>mcp__server__tool</c>) or references (<c>mcp:server/tool</c>) called by the session.</param>
public sealed record McpSessionObservedActivity(
    IReadOnlyList<string> LoadedTools,
    IReadOnlyList<string> DeferredLoadedToolNames,
    IReadOnlyList<string> CalledToolNames)
{
    /// <summary>Gets an empty activity record.</summary>
    public static McpSessionObservedActivity Empty { get; } = new([], [], []);

    internal bool HasAny => LoadedTools.Count > 0 || DeferredLoadedToolNames.Count > 0 || CalledToolNames.Count > 0;
}

/// <summary>A tool of an MCP server as a session sees it.</summary>
/// <param name="Name">Its name on the server.</param>
/// <param name="Alias">The name a session calls it by (<c>mcp__server__tool</c>).</param>
/// <param name="Title">Its title, or null.</param>
/// <param name="Description">What it does, or null.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="Enabled">Whether the policy lets a session call it.</param>
/// <param name="Active">Whether the session has loaded or used it (explicitly activated, eager, loaded via tool search, or called).</param>
public sealed record McpSessionToolView(string Name, string Alias, string? Title, string? Description, IReadOnlyList<McpCachedArgument> Arguments, bool Enabled, bool Active)
{
    /// <summary>Gets whether the session has called this tool.</summary>
    public bool Used { get; init; }
}

/// <summary>An MCP server of a session's project as the session sees it, with its tools as CodeAlta last listed them.</summary>
/// <param name="Server">The server in the configuration snapshot.</param>
/// <param name="Activated">Whether the session activated the server as a whole.</param>
/// <param name="InUse">Whether the session uses the server: activated as a whole, with a tool loaded, or with a tool called.</param>
/// <param name="ActiveToolCount">The number of its tools active in the session, or null when unknown.</param>
/// <param name="ListedAt">When CodeAlta last listed its tools, or null when it never did for its definition now.</param>
/// <param name="Tools">Its tools, by name; empty when they were never listed.</param>
public sealed record McpSessionServerView(McpManagementServerSnapshot Server, bool Activated, bool InUse, int? ActiveToolCount, DateTimeOffset? ListedAt, IReadOnlyList<McpSessionToolView> Tools);

public sealed partial class McpPlugin
{
    // What the sessions activated, for a test.
    internal McpActivationState ActivationState => _activationState;

    /// <summary>
    /// Describes the servers of a configuration snapshot for one session of the host that runs this plugin: those the
    /// session activated, loaded or used, and the tools it could activate, from the lists CodeAlta keeps of their
    /// tools. No server is started.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot of the session's project.</param>
    /// <param name="sessionId">The session, or <see langword="null"/> for the project as a whole.</param>
    /// <returns>The servers in effect (enabled or disabled by policy), by key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<McpSessionServerView> DescribeSession(McpManagementSnapshot snapshot, string? sessionId)
        => DescribeSession(snapshot, sessionId, observed: null);

    /// <summary>
    /// Describes the servers of a configuration snapshot for one session, merging persisted session activity with
    /// live in-memory activations and tool calls. No server is started.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot of the session's project.</param>
    /// <param name="sessionId">The session, or <see langword="null"/> for the project as a whole.</param>
    /// <param name="observed">Optional persisted tool activity observed in the session's state and journal.</param>
    /// <returns>The servers in effect (enabled or disabled by policy), by key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<McpSessionServerView> DescribeSession(McpManagementSnapshot snapshot, string? sessionId, McpSessionObservedActivity? observed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var scope = McpActivationState.ResolveScopeKey(sessionId, snapshot.ProjectDirectory);
        return DescribeServers(snapshot, _configCache, _home, _activationState, scope, observed);
    }

    /// <summary>
    /// Describes the servers of a configuration snapshot without a session, for a host that does not run this plugin:
    /// no server is activated, and their tools are the ones CodeAlta last listed. No server is started.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot.</param>
    /// <param name="userHomeDirectory">The folder of the user that holds the global <c>.alta</c> folder, or null for the profile.</param>
    /// <returns>The servers in effect (enabled or disabled by policy), by key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<McpSessionServerView> DescribeServers(McpManagementSnapshot snapshot, string? userHomeDirectory)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return DescribeServers(snapshot, new McpConfigCache(), new McpHome(userHomeDirectory, null), null, null, observed: null);
    }

    /// <summary>
    /// Describes the servers of a configuration snapshot without a session, as <see cref="DescribeServers(McpManagementSnapshot, string?)"/>,
    /// for a home and its CodeAlta root (a separate profile).
    /// </summary>
    /// <param name="snapshot">The configuration snapshot.</param>
    /// <param name="home">The home and the CodeAlta root whose lists of tools are read.</param>
    /// <returns>The servers in effect (enabled or disabled by policy), by key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<McpSessionServerView> DescribeServers(McpManagementSnapshot snapshot, McpHome home)
        => DescribeServers(snapshot, home, observed: null);

    /// <summary>
    /// Describes the servers of a configuration snapshot without a running plugin, merging persisted session activity
    /// when available. No server is started.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot.</param>
    /// <param name="home">The home and the CodeAlta root whose lists of tools are read.</param>
    /// <param name="observed">Optional persisted tool activity observed in the session's state and journal.</param>
    /// <returns>The servers in effect (enabled or disabled by policy), by key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<McpSessionServerView> DescribeServers(McpManagementSnapshot snapshot, McpHome home, McpSessionObservedActivity? observed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return DescribeServers(snapshot, new McpConfigCache(), home, null, null, observed);
    }

    private static IReadOnlyList<McpSessionServerView> DescribeServers(McpManagementSnapshot snapshot, McpConfigCache configCache, McpHome home,
        McpActivationState? activation, string? scope, McpSessionObservedActivity? observed)
    {
        // The definitions as they are now: a list of tools kept for another definition of a server is stale.
        var effective = configCache.Discover(snapshot.ProjectDirectory, home).EffectiveServers;
        var definitions = effective
            .GroupBy(static server => server.Definition.Key, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().Definition, StringComparer.Ordinal);
        var cache = new McpToolListCache(McpToolListCache.FolderOf(home));

        var whole = activation is null || scope is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : activation.GetActiveServers(scope).ToHashSet(StringComparer.Ordinal);
        var activeTools = activation is null || scope is null
            ? new HashSet<(string Server, string Tool)>()
            : activation.GetActiveTools(scope).ToHashSet();
        var eagerTools = activation is null || scope is null
            ? new HashSet<(string Server, string Tool)>()
            : activation.GetEagerTools(scope).ToHashSet();
        var usedTools = activation is null || scope is null
            ? new HashSet<(string Server, string Tool)>()
            : activation.GetUsedTools(scope).ToHashSet();
        var counts = activation is null || scope is null
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : activation.GetToolCounts(scope);
        var deferredAliases = new HashSet<string>(StringComparer.Ordinal);
        var calledAliases = new HashSet<string>(StringComparer.Ordinal);

        if (observed is not null)
        {
            foreach (var reference in observed.LoadedTools)
            {
                if (!McpToolReference.TryParse(reference, out var serverKey, out var toolName)) continue;
                if (toolName is null) whole.Add(serverKey);
                else activeTools.Add((serverKey, toolName));
            }

            foreach (var alias in observed.DeferredLoadedToolNames)
            {
                if (!string.IsNullOrWhiteSpace(alias)) deferredAliases.Add(alias.Trim());
            }

            foreach (var entry in observed.CalledToolNames)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var trimmed = entry.Trim();
                if (McpToolReference.TryParse(trimmed, out var serverKey, out var toolName) && toolName is not null)
                {
                    usedTools.Add((serverKey, toolName));
                }
                else
                {
                    calledAliases.Add(trimmed);
                }
            }
        }

        var workspaceDirectory = snapshot.WorkspaceDirectory ?? snapshot.ProjectDirectory;
        if (activation is not null && scope is not null && activation.TryGetSessionScope(scope, out _, out var sessionWorkspace))
        {
            workspaceDirectory = sessionWorkspace;
        }

        // Use the runtime's map over the entire configuration, even if a space or sandbox hides a collision.
        var aliasParts = McpRuntimeService.CreateServerAliasPartMap(effective);
        var views = new List<McpSessionServerView>();
        foreach (var server in snapshot.Servers.Where(static server => server.State is McpManagementServerState.Configured or McpManagementServerState.Disabled)
                     .OrderBy(static server => server.Key, StringComparer.OrdinalIgnoreCase))
        {
            var list = definitions.TryGetValue(server.Key, out var definition)
                && !(string.IsNullOrWhiteSpace(workspaceDirectory) && McpExternalVariables.UsesWorkspaceFolder(definition))
                ? cache.Read(server.Key, McpToolListCache.Fingerprint(definition, workspaceDirectory, home))
                : null;
            var serverEnabled = server.PolicyEnabled != false;
            var serverWhole = serverEnabled && whole.Contains(server.Key);
            var tools = (list?.Tools ?? [])
                // A tool only the view of its server calls (MCP Apps) is not the model's.
                .Where(static tool => McpApps.IsVisibleToModel(tool.Visibility))
                .OrderBy(static tool => tool.Name, StringComparer.Ordinal)
                .Select(tool =>
                {
                    var enabled = serverEnabled && ToolAllowed(server, tool.Name);
                    var used = enabled && (usedTools.Contains((server.Key, tool.Name)) || calledAliases.Contains(tool.Alias));
                    var loaded = enabled && (serverWhole
                        || activeTools.Contains((server.Key, tool.Name))
                        || eagerTools.Contains((server.Key, tool.Name))
                        || deferredAliases.Contains(tool.Alias));
                    var active = loaded || used;
                    return new McpSessionToolView(tool.Name, tool.Alias, tool.Title, tool.Description, tool.Arguments, enabled, active) { Used = used };
                })
                .ToArray();

            // Count before the RPC limits the rows. A previous run's count can include tools now disabled,
            // or be zero because the server was hidden in a sandbox.
            var activeCount = tools.Count(static tool => tool.Active);
            if (list is null && serverEnabled)
            {
                var names = activeTools.Concat(eagerTools).Concat(usedTools)
                    .Where(entry => entry.Server == server.Key && ToolAllowed(server, entry.Tool))
                    .Select(static entry => entry.Tool).ToHashSet(StringComparer.Ordinal);
                if (aliasParts.TryGetValue(server.Key, out var part))
                {
                    var prefix = $"mcp__{part}__";
                    var knownAliases = names.Select(McpRuntimeService.SanitizeAliasPart).ToHashSet(StringComparer.Ordinal);
                    foreach (var alias in deferredAliases.Concat(calledAliases))
                    {
                        if (!alias.StartsWith(prefix, StringComparison.Ordinal) || alias.Length <= prefix.Length) continue;
                        var name = alias[prefix.Length..];
                        if (!knownAliases.Contains(name) && ToolAllowed(server, name)) names.Add(name);
                    }
                }

                activeCount = serverWhole ? Math.Max(names.Count, counts.GetValueOrDefault(server.Key)) : names.Count;
            }

            var inUse = serverWhole || activeCount > 0;
            int? activeToolCount = activeCount > 0 || serverWhole && list is not null ? activeCount : null;

            views.Add(new McpSessionServerView(server, serverWhole, inUse, activeToolCount, list?.ListedAt, tools));
        }

        return views;
    }

    private static bool ToolAllowed(McpManagementServerSnapshot server, string tool)
        => (server.AllowedTools.Count == 0 || server.AllowedTools.Contains(tool, StringComparer.Ordinal))
            && !server.DisabledTools.Contains(tool, StringComparer.Ordinal);
}
