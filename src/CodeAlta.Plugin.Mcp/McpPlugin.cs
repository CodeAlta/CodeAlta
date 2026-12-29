using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mcp;

/// <summary>
/// Built-in plugin that inspects Model Context Protocol server configuration for CodeAlta.
/// </summary>
[Plugin("mcp", DisplayName = "MCP", Description = "Connects CodeAlta to configured Model Context Protocol servers.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed partial class McpPlugin : PluginBase
{
    private readonly McpActivationState _activationState = new();
    // What every tool call, prompt build and run start reads: the configuration and the policy, read again when a file changed.
    private readonly McpConfigCache _configCache;
    private readonly McpSessionConnections _connections;
    private readonly McpManagementService _managementService;
    private readonly McpPluginPresentation? _presentation;
    // The approvals and the files read of the skills of the servers, for a host that loads them.
    private readonly McpSkillServices? _skills;
    private readonly McpHome _home;
    // Servers the host asked to activate for every session from its first run (for example altacli run --activate-mcp).
    private readonly IReadOnlyList<string> _activatedServers;

    /// <summary>Initializes an MCP backend without terminal presentation.</summary>
    public McpPlugin()
        : this(createPresentation: null, userHomeDirectory: null)
    {
    }

    /// <summary>Initializes an MCP backend without terminal presentation, for a host with these options.</summary>
    /// <param name="options">What the host does with MCP servers beyond their tools.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public McpPlugin(McpPluginOptions options)
        : this(createPresentation: null, userHomeDirectory: null, options ?? throw new ArgumentNullException(nameof(options)))
    {
    }

    // The terminal host borrows these exact owners; presentation construction precedes contribution enumeration.
    internal McpPlugin(Func<McpManagementService, McpActivationState, McpPluginPresentation> createPresentation)
        : this(createPresentation ?? throw new ArgumentNullException(nameof(createPresentation)), userHomeDirectory: null)
    {
    }

    // A non-null home directory replaces the current user's for global MCP configuration, policy and OAuth tokens.
    internal McpPlugin(Func<McpManagementService, McpActivationState, McpPluginPresentation>? createPresentation, string? userHomeDirectory)
        : this(createPresentation, userHomeDirectory, new McpPluginOptions())
    {
    }

    internal McpPlugin(Func<McpManagementService, McpActivationState, McpPluginPresentation>? createPresentation, string? userHomeDirectory, McpPluginOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var home = new McpHome(userHomeDirectory ?? options.UserHomeDirectory, options.CodeAltaRoot) { ResolveCopilotFolder = options.ResolveCopilotFolder };
        _home = home;
        _configCache = new McpConfigCache(options.GlobalConfigContent) { InheritedProjectDirectories = InheritedRootsOf };
        ShowsApps = options.ShowsApps;
        LoadsSkills = options.LoadsSkills;
        ReadOnlyConfiguration = options.ReadOnlyConfiguration;
        _activatedServers = options.ActivatedServers
            .Where(static key => !string.IsNullOrWhiteSpace(key))
            .Select(static key => key.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // What the servers are given of the secrets of the store is masked by the host from then on.
        _connections = new McpSessionConnections(_configCache, options.ShowsApps, options.LoadsSkills) { SecretIssued = MaskSecret, BoundSecrets = BoundSecretsOfHost };
        // What the presentation saves through it is read again at once by the runtime and the prompt.
        // A test or a sign-in of the dialog starts a server with the secrets the sessions give it.
        _managementService = new McpManagementService(home, _configCache, options.ShowsApps, options.LoadsSkills) { SecretIssued = MaskSecret, BoundSecrets = BoundSecretsOfHost };
        _skills = options.LoadsSkills ? new McpSkillServices(new McpSkillApprovalStore(McpSkillApprovalStore.PathOf(home)), new McpSkillContentCache()) : null;
        if (createPresentation is not null)
        {
            _presentation = createPresentation(_managementService, _activationState)
                ?? throw new InvalidOperationException("The MCP presentation factory returned null.");
        }
    }

    // The folders a sub-project inherits its servers from (its repository), as the host tells; none before the plugin runs
    // in a host.
    private IReadOnlyList<string> InheritedRootsOf(string projectDirectory)
    {
        try
        {
            return Services.Workspace.GetInheritedProjectRoots(projectDirectory);
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    // The secrets kept in vaults the host holds; none before the plugin runs in a host.
    private CodeAlta.Agent.Runtime.IBoundSecretSource? BoundSecretsOfHost()
    {
        try
        {
            return Services.Secrets.BoundSecrets;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // Tells the host a value of a secret a server is given; nothing to tell before the plugin runs in a host.
    private void MaskSecret(string value)
    {
        IPluginSecretService secrets;
        try
        {
            secrets = Services.Secrets;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        secrets.Mask(value);
    }

    /// <summary>Gets whether the host shows the views of MCP Apps: the servers are told, and the calls of their tools carry their view.</summary>
    public bool ShowsApps { get; }

    /// <summary>Gets whether the host loads the skills of MCP servers: the servers are told, and their skills are listed and offered.</summary>
    public bool LoadsSkills { get; }

    /// <summary>Gets whether the <c>alta mcp</c> commands leave <c>mcp.json</c> and <c>config.toml</c> as they are (<see cref="McpPluginOptions.ReadOnlyConfiguration"/>).</summary>
    public bool ReadOnlyConfiguration { get; }

    // The configuration the plugin reads, kept between its requests.
    internal McpConfigCache ConfigCache => _configCache;

    // The management service the presentation borrows.
    internal McpManagementService ManagementService => _managementService;

    /// <inheritdoc />
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        if (_presentation is null)
        {
            yield break;
        }

        foreach (var contribution in _presentation.CreateCommands())
        {
            yield return contribution;
        }
    }

    /// <inheritdoc />
    public override IEnumerable<PluginUiContribution> GetUiContributions()
    {
        var status = new PluginContentContribution
        {
            Region = PluginUiRegion.SessionStatus,
            Name = "mcp-status",
            Order = 100,
            CreateContent = context =>
            {
                var projectPath = ResolveProjectPath(context.ProjectPath, context.Services.Workspace.SelectedProjectPath, null);
                var snapshot = ResolveStatusSnapshot(_managementService, projectPath);
                if (!snapshot.Summary.HasConfiguration && snapshot.Summary.ConfiguredServerCount == 0 && snapshot.Summary.InvalidSourceCount == 0)
                {
                    return null;
                }

                var activationScope = ResolveActivationScopeKey(context, projectPath);
                return new PluginRenderResult
                {
                    Text = CreateStatusLabel(snapshot, _activationState.GetToolCounts(activationScope), _activationState.GetUsedServers(activationScope, includeAutomatic: true)),
                };
            },
        };
        yield return _presentation is null ? status : _presentation.DecorateStatus(status);
    }

    /// <inheritdoc />
    public override IEnumerable<PluginAltaCommandContribution> GetAltaCommands()
    {
        yield return new PluginAltaCommandContribution
        {
            Path = "mcp",
            Description = "Inspect and manage configured Model Context Protocol servers.",
            Policy = new PluginAltaCommandPolicy
            {
                RequiresInProcessRuntime = true,
                IsMutating = true,
                SupportsCatalogOnlyContext = false,
            },
            CreateCommandNode = context =>
            {
                string? sessionProject = null;
                string? sessionWorkspace = null;
                var hasScope = !string.IsNullOrWhiteSpace(context.SourceSessionId)
                    && _activationState.TryGetSessionScope(McpActivationState.ResolveScopeKey(context.SourceSessionId, null), out sessionProject, out sessionWorkspace);
                return McpCommandFactory.CreateCommand(
                    context,
                    new McpCommandFactoryOptions
                    {
                        Home = _home,
                        Connections = _connections,
                        ConfigCache = _configCache,
                        SessionEnvironment = SessionEnvironmentAsync,
                        HasSessionScope = hasScope,
                        SessionProjectDirectory = hasScope ? sessionProject : null,
                        SessionWorkspaceDirectory = hasScope ? sessionWorkspace : null,
                        Skills = _skills,
                        ReadOnlyConfiguration = ReadOnlyConfiguration,
                    },
                    _activationState);
            },
        };
    }

    /// <summary>
    /// Describes the servers of a configuration snapshot as a status item, for a host that shows the MCP
    /// status without running this plugin. No server is contacted: the tool part says what the snapshot knows.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot.</param>
    /// <returns>The status item, or <see langword="null"/> when no MCP configuration exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public static PluginStatusItem? CreateStatus(McpManagementSnapshot snapshot)
        => CreateStatus(snapshot, new Dictionary<string, int>(), []);

    /// <summary>
    /// Describes the servers of a configuration snapshot as a status item for one session of the host that
    /// runs this plugin: the tool part counts the tools of the servers the session activated.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot of the session's project.</param>
    /// <param name="sessionId">The session, or <see langword="null"/> for the project as a whole.</param>
    /// <returns>The status item, or <see langword="null"/> when no MCP configuration exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public PluginStatusItem? CreateStatus(McpManagementSnapshot snapshot, string? sessionId)
        => CreateStatus(snapshot, sessionId, observed: null);

    /// <summary>
    /// Describes the servers of a configuration snapshot as a status item for one session of the host that
    /// runs this plugin, merging persisted session activity with live in-memory activations and tool calls.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot of the session's project.</param>
    /// <param name="sessionId">The session, or <see langword="null"/> for the project as a whole.</param>
    /// <param name="observed">Optional persisted tool activity observed in the session's state and journal.</param>
    /// <returns>The status item, or <see langword="null"/> when no MCP configuration exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public PluginStatusItem? CreateStatus(McpManagementSnapshot snapshot, string? sessionId, McpSessionObservedActivity? observed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var scope = McpActivationState.ResolveScopeKey(sessionId, snapshot.ProjectDirectory);
        var views = DescribeServers(snapshot, _configCache, _home, _activationState, scope, observed);
        return CreateStatusFromViews(snapshot, views);
    }

    /// <summary>
    /// Describes the servers of a configuration snapshot as a status item without a running plugin,
    /// using persisted session activity when available.
    /// </summary>
    /// <param name="snapshot">The configuration snapshot.</param>
    /// <param name="home">The home and CodeAlta root whose cached tool lists are read.</param>
    /// <param name="observed">Optional persisted tool activity observed in the session's state and journal.</param>
    /// <returns>The status item, or <see langword="null"/> when no MCP configuration exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    public static PluginStatusItem? CreateStatus(McpManagementSnapshot snapshot, McpHome home, McpSessionObservedActivity? observed)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (observed is null || !observed.HasAny)
        {
            return CreateStatus(snapshot);
        }

        var views = DescribeServers(snapshot, new McpConfigCache(), home, activation: null, scope: null, observed);
        return CreateStatusFromViews(snapshot, views);
    }

    /// <summary>Discards live state after deletion or rewind. A subsequent run restores only the retained journal's loads.</summary>
    /// <param name="sessionId">The session whose history changed.</param>
    /// <exception cref="ArgumentException">The session id is blank.</exception>
    public void ForgetSessionActivity(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _activationState.ForgetScope(McpActivationState.ResolveScopeKey(sessionId, null));
    }

    private static PluginStatusItem? CreateStatusFromViews(McpManagementSnapshot snapshot, IReadOnlyList<McpSessionServerView> views)
    {
        var activeServers = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var view in views)
        {
            if (!view.InUse || view.Server.PolicyEnabled == false)
            {
                continue;
            }

            activeServers.Add(view.Server.Key);
            if (view.ActiveToolCount is { } count)
            {
                counts[view.Server.Key] = count;
            }
            else if (view.Tools.Count > 0)
            {
                counts[view.Server.Key] = view.Tools.Count(static tool => tool.Active);
            }
        }

        return CreateStatus(snapshot, counts, activeServers);
    }

    private static PluginStatusItem? CreateStatus(
        McpManagementSnapshot snapshot,
        IReadOnlyDictionary<string, int> activatedToolCounts,
        IReadOnlyCollection<string> activeServers)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var summary = snapshot.Summary;
        if (!summary.HasConfiguration && summary.ConfiguredServerCount == 0 && summary.InvalidSourceCount == 0)
        {
            return null;
        }

        const string label = "MCP";
        return new PluginStatusItem
        {
            Label = label,
            Text = CreateStatusLabel(snapshot, activatedToolCounts, activeServers)[(label.Length + 1)..],
            Tone = summary.UnavailableServerCount > 0 ? PluginStatusTone.Warning
                : activeServers.Count > 0 ? PluginStatusTone.Success : PluginStatusTone.Info,
        };
    }

    internal static string CreateStatusLabel(
        McpManagementSnapshot snapshot,
        IReadOnlyDictionary<string, int> activatedToolCounts,
        IReadOnlyCollection<string> activeServers)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(activatedToolCounts);
        ArgumentNullException.ThrowIfNull(activeServers);

        var summary = snapshot.Summary;
        var builder = new StringBuilder();
        builder.Append("MCP ")
            .Append(summary.ActiveServerCount)
            .Append('/')
            .Append(summary.ConfiguredServerCount);
        if (summary.UnavailableServerCount > 0)
        {
            builder.Append(" · ")
                .Append(summary.UnavailableServerCount)
                .Append(" unavailable");
        }

        builder.Append(" · ")
            .Append(CreateStatusToolLabel(snapshot, activatedToolCounts, activeServers));
        return builder.ToString();
    }

    private static string CreateStatusToolLabel(
        McpManagementSnapshot snapshot,
        IReadOnlyDictionary<string, int> activatedToolCounts,
        IReadOnlyCollection<string> activeServers)
    {
        var summary = snapshot.Summary;
        if (activeServers.Count == 0 && (summary.TotalToolCount > 0 || HasCompletedManagementToolDiscovery(snapshot)))
        {
            return $"tools {summary.ExposedToolCount}/{summary.TotalToolCount}";
        }

        var loadedActiveServerCount = activeServers.Count(server => activatedToolCounts.ContainsKey(server));
        if (loadedActiveServerCount > 0)
        {
            return $"active tools {activeServers.Sum(server => activatedToolCounts.TryGetValue(server, out var count) ? count : 0)}";
        }

        return activeServers.Count > 0 ? "tools pending" : "tools not loaded";
    }

    internal static bool HasCompletedManagementToolDiscovery(McpManagementSnapshot snapshot)
        => snapshot.Servers.Any(static server => server.LastTestStatus == McpManagementTestStatus.Succeeded);

    internal static McpManagementSnapshot ResolveStatusSnapshot(McpManagementService managementService, string? projectPath)
    {
        var normalizedProjectPath = string.IsNullOrWhiteSpace(projectPath) ? null : Path.GetFullPath(projectPath);
        var cached = managementService.CachedSnapshot;
        return cached is not null && string.Equals(cached.ProjectDirectory, normalizedProjectPath, StringComparison.OrdinalIgnoreCase)
            ? cached
            : managementService.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = projectPath });
    }

    /// <inheritdoc />
    public override IEnumerable<PluginSystemPromptContribution> GetSystemPromptContributions()
    {
        yield return Prompt.Dynamic(
            PluginPromptChannel.Developer,
            CreatePromptDiscoveryAsync,
            title: "MCP servers",
            kind: PluginPromptPartKind.ToolGuidance,
            order: 50);
        // A host that does not load the skills of the servers does not offer them.
        if (LoadsSkills)
        {
            yield return Prompt.Dynamic(
                PluginPromptChannel.Developer,
                CreateSkillsPromptAsync,
                title: "MCP skills",
                kind: PluginPromptPartKind.SkillAdvertisement,
                order: 52);
        }
    }

    /// <inheritdoc />
    public override async ValueTask<PluginBeforeAgentRunResult?> OnBeforeAgentRunAsync(
        PluginBeforeAgentRunContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (projectPath, workspaceDirectory) = ResolveContextDirectories(context);
        var activationScope = ResolveActivationScopeKey(context, projectPath);
        // An `alta mcp` call of the session's runs is not given their project: it uses this one, and the same servers.
        if (!string.IsNullOrWhiteSpace(context.SessionId))
        {
            _activationState.SetSessionScope(activationScope, projectPath, workspaceDirectory);
        }

        // What the session loaded is in its journal: a resumed session, or one of another run of the application, gets it again.
        RestoreLoadedTools(activationScope, context.LoadedTools);
        // Use the same policy, space and sandbox filters for startup as for the directory. A failed
        // read must neither start a server nor erase the session's explicit activations.
        var catalog = await ReadCatalogAsync(context.SessionId, projectPath, workspaceDirectory, context.SpaceId, context.SandboxMcpServers, cancellationToken).ConfigureAwait(false);
        if (catalog is null) return null;
        // Keep explicit activations when temporarily sandboxed. Disabled servers still go through the
        // live listing so it closes any kept connection and reports the policy change to the session.
        if (context.SpaceId is { } spaceId)
            _activationState.RetainServers(activationScope, key => catalog.Policy.IsServerInSpace(key, spaceId));
        var sessionServers = _activationState.GetUsedServers(activationScope)
            .Where(key => context.SandboxMcpServers is null || context.SandboxMcpServers.Contains(key, StringComparer.Ordinal)).ToArray();
        var autoActivated = catalog.AutoActivatedServers;
        var usedServers = sessionServers.Union(autoActivated, StringComparer.Ordinal).ToArray();
        if (usedServers.Length == 0)
        {
            var cachedOnly = CreateCachedTools(context, projectPath, workspaceDirectory, [], catalog);
            _activationState.UpdateToolCounts(activationScope, ReadOnlyDictionary<string, int>.Empty, autoActivated);
            _activationState.SetEagerTools(activationScope, cachedOnly.EagerTools);
            return CachedToolsResult(cachedOnly);
        }

        // The servers are started as the session's own commands are: with the identity of its space.
        var environment = await SessionEnvironmentAsync(context.SessionId, cancellationToken).ConfigureAwait(false);
        var listed = await ListToolsAsync(
            context.SessionId,
            new McpRuntimeRequest { ProjectDirectory = projectPath, WorkspaceDirectory = workspaceDirectory, Home = _home, SpaceId = context.SpaceId, Environment = environment },
            usedServers,
            cancellationToken).ConfigureAwait(false);
        var direct = listed with
        {
            Tools = listed.Tools.Where(tool => autoActivated.Contains(tool.Server) || _activationState.IsActive(activationScope, tool.Server, tool.Name)).ToArray(),
        };
        _activationState.UpdateToolCounts(
            activationScope,
            direct.Tools
                .GroupBy(static tool => tool.Server, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal),
            autoActivated);
        var activeTools = direct.Tools.Select(tool => CreateAgentTool(tool, projectPath, workspaceDirectory, _home, _connections, context.SpaceId, SessionEnvironmentAsync, groupDescription: null, RecordUsedTool)).ToArray();
        // Listing an individually activated tool also makes the other tools of its server discoverable.
        if (sessionServers.Length > 0)
        {
            catalog = await ReadCatalogAsync(context.SessionId, projectPath, workspaceDirectory, context.SpaceId, context.SandboxMcpServers, cancellationToken).ConfigureAwait(false) ?? catalog;
        }
        var cached = CreateCachedTools(context, projectPath, workspaceDirectory, activeTools, catalog);
        _activationState.SetEagerTools(activationScope, cached.EagerTools);
        if (direct.Tools.Count == 0 && direct.Diagnostics.Count == 0)
        {
            return CachedToolsResult(cached);
        }

        // What the servers the session uses say of their tools, as they said it at this connection; then what the servers of
        // the other tools it is offered said when they were listed.
        var instructions = new Dictionary<string, string>(cached.Instructions, StringComparer.Ordinal);
        foreach (var (server, text) in direct.Instructions)
        {
            if ((catalog.Policy.DiscoverInPrompt || sessionServers.Contains(server, StringComparer.Ordinal))
                && direct.Tools.Any(tool => string.Equals(tool.Server, server, StringComparison.Ordinal)))
            {
                instructions[server] = text;
            }
        }

        return new PluginBeforeAgentRunResult
        {
            AdditionalTools = [.. activeTools, .. cached.Tools],
            AdditionalToolsFollowSandbox = true,
            // The instructions first: they stay the same from one run to the next, the diagnostics do not.
            TemporaryPromptContributions = [.. McpServerInstructions.CreatePrompt(instructions), .. CreateDirectToolDiagnosticsPrompt(direct.Diagnostics)],
        };
    }

    // The tools of the servers a session activated, listed on the session's own connections: the server started for the
    // listing is the one its tool calls use, and a server it keeps connected answers without being started again. Without
    // a session, the listing has a connection of its own, which ends with it.
    private async Task<McpRuntimeToolSearchResult> ListToolsAsync(string? sessionId, McpRuntimeRequest request, IReadOnlyCollection<string> servers, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                return await _connections.ListToolsForServersAsync(sessionId, request, servers, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return new McpRuntimeToolSearchResult
                {
                    Diagnostics = [new McpRuntimeDiagnostic { Code = "unavailable", Message = "The MCP plugin was stopped." }],
                };
            }
        }

        await using var runtime = _connections.CreateRuntime(_home);
        return await runtime.ListToolsForServersAsync(request, servers, cancellationToken).ConfigureAwait(false);
    }

    // Explicit activations come first. Policy-loaded tools (direct_exposure = "all" or direct_tools) are offered
    // directly regardless of Code Mode; the remaining tools cost no schemas up front and are offered only to providers
    // with native search (deferred) or Code Mode scripts.
    private CachedRunTools CreateCachedTools(PluginBeforeAgentRunContext context, string? projectPath, string? workspaceDirectory, IReadOnlyList<AgentToolDefinition> activeTools,
        McpCachedCatalog catalog)
    {
        var active = activeTools.Select(static tool => tool.Spec.Name).ToHashSet(StringComparer.Ordinal);
        var loaded = new List<AgentToolDefinition>();
        var eagerTools = new List<(string Server, string Tool)>();
        var onDemand = new List<AgentToolDefinition>();
        var instructions = new Dictionary<string, string>(StringComparer.Ordinal);
        var offersOnDemand = context.ProviderDefersTools || context.HasCodeMode;
        foreach (var server in catalog.VisibleServers)
        {
            // Do not fall back to stale schemas if the live listing failed or changed.
            if (server.EligibleToolCount == 0 || catalog.AutoActivatedServers.Contains(server.ServerKey)) continue;
            var groupDescription = McpServerDirectory.NamespaceDescription(server);
            var offered = false;
            foreach (var tool in server.Loaded)
            {
                if (active.Contains(tool.Alias)) continue;
                loaded.Add(CreateAgentTool(tool, projectPath, workspaceDirectory, _home, _connections, context.SpaceId, SessionEnvironmentAsync, groupDescription, RecordUsedTool));
                eagerTools.Add((tool.Server, tool.Name));
                offered = true;
            }

            if (offersOnDemand)
            {
                foreach (var tool in server.Deferred)
                {
                    if (active.Contains(tool.Alias)) continue;
                    var definition = CreateAgentTool(tool, projectPath, workspaceDirectory, _home, _connections, context.SpaceId, SessionEnvironmentAsync, groupDescription, RecordUsedTool);
                    onDemand.Add(definition with
                    {
                        Spec = definition.Spec with
                        {
                            Deferred = context.ProviderDefersTools,
                            Exposure = context.ProviderDefersTools ? AgentToolExposure.Direct : AgentToolExposure.Scripts,
                        },
                    });
                    offered |= context.ProviderDefersTools;
                }
            }

            // A script-only server gives its instructions on demand in codemode.help and codemode.describe, not in every prompt.
            if (offered && catalog.Policy.DiscoverInPrompt && server.Instructions is { } text) instructions.Add(server.ServerKey, text);
        }

        return new CachedRunTools([.. loaded, .. onDemand], instructions, eagerTools);
    }

    private static PluginBeforeAgentRunResult? CachedToolsResult(CachedRunTools cached)
        => cached.Tools.Count == 0 ? null : new PluginBeforeAgentRunResult
        {
            AdditionalTools = cached.Tools,
            AdditionalToolsFollowSandbox = true,
            TemporaryPromptContributions = McpServerInstructions.CreatePrompt(cached.Instructions),
        };

    // The listed tools a run is offered without an activation, and the instructions of their servers, by server.
    private sealed record CachedRunTools(
        IReadOnlyList<AgentToolDefinition> Tools,
        IReadOnlyDictionary<string, string> Instructions,
        IReadOnlyList<(string Server, string Tool)> EagerTools);

    private void RestoreLoadedTools(string activationScope, IReadOnlyList<string> loadedTools)
    {
        var servers = new List<string>();
        var tools = new List<(string Server, string Tool)>();
        foreach (var reference in loadedTools)
        {
            if (!McpToolReference.TryParse(reference, out var server, out var tool)) continue;
            if (tool is null) servers.Add(server);
            else tools.Add((server, tool));
        }

        if (servers.Count > 0) _activationState.ActivateServers(activationScope, servers);
        if (tools.Count > 0) _activationState.ActivateTools(activationScope, tools);
    }

    private async ValueTask<string?> CreatePromptDiscoveryAsync(PluginSystemPromptContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (projectPath, workspaceDirectory) = ResolveContextDirectories(context);
        var catalog = await ReadCatalogAsync(context.SessionId, projectPath, workspaceDirectory, context.SpaceId, context.SandboxMcpServers, cancellationToken).ConfigureAwait(false);
        if (catalog is null) return null;

        var activationScope = ResolveActivationScopeKey(context, projectPath);
        // A sandbox hides servers temporarily. Forget only servers that left the configuration or the session's space.
        var configuredKeys = catalog.ConfiguredServerKeys.ToHashSet(StringComparer.Ordinal);
        _activationState.RetainServers(activationScope, configuredKeys.Contains);
        if (!catalog.Policy.DiscoverInPrompt || catalog.VisibleServers.Count == 0) return null;

        var active = _activationState.GetUsedServers(activationScope).Union(catalog.AutoActivatedServers, StringComparer.Ordinal);
        return McpServerDirectory.Format(catalog, [.. active], context);
    }

    /// <summary>Reads the session's MCP directory for script discovery without starting any server.</summary>
    /// <param name="sessionId">The session whose identity scopes server instructions.</param>
    /// <param name="projectPath">The project of the session.</param>
    /// <param name="spaceId">The session's space, or null without a space filter.</param>
    /// <param name="sandboxMcpServers">The allowed servers, or null outside a sandbox.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ArgumentException">The session id is blank.</exception>
    public async ValueTask<McpDirectorySnapshot> GetCachedDirectorySnapshotAsync(string sessionId, string? projectPath, string? spaceId,
        IReadOnlyCollection<string>? sandboxMcpServers, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        string? effectiveProject = projectPath;
        string? effectiveWorkspace = projectPath;
        if (_activationState.TryGetSessionScope(McpActivationState.ResolveScopeKey(sessionId, null), out var recordedProject, out var recordedWorkspace))
        {
            effectiveProject = recordedProject;
            effectiveWorkspace = recordedWorkspace;
        }

        var catalog = await ReadCatalogAsync(sessionId, effectiveProject, effectiveWorkspace, spaceId, sandboxMcpServers, cancellationToken).ConfigureAwait(false);
        return McpServerDirectory.Snapshot(catalog?.VisibleServers ?? []);
    }

    private async ValueTask<McpCachedCatalog?> ReadCatalogAsync(string? sessionId, string? projectPath, string? workspaceDirectory, string? spaceId,
        IReadOnlyCollection<string>? sandboxMcpServers, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var environment = await SessionEnvironmentAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await using var runtime = _connections.CreateRuntime(_home);
        try
        {
            return runtime.GetCachedCatalog(new McpRuntimeRequest { ProjectDirectory = projectPath, WorkspaceDirectory = workspaceDirectory, SpaceId = spaceId, Environment = environment }, sandboxMcpServers, _activatedServers);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or Tomlyn.TomlException)
        {
            // Do not guess which servers are eligible, or discard activations, when the policy cannot be read.
            return null;
        }
    }

    internal static (string? ProjectDirectory, string? WorkspaceDirectory) ResolveContextDirectories(PluginOperationContext context)
    {
        if (context.IsGlobalScope)
        {
            return (null, null);
        }

        var project = ResolveProjectPath(context.ProjectPath, context.Services.Workspace.SelectedProjectPath, null);
        var workspace = string.IsNullOrWhiteSpace(context.WorkspaceDirectory) ? project : context.WorkspaceDirectory;
        return (project, workspace);
    }

    private McpPolicyOptions LoadPolicy(string? projectPath)
        => _configCache.LoadProjectPolicy(_home, string.IsNullOrWhiteSpace(projectPath) ? null : projectPath);

    internal static string ResolveActivationScopeKey(PluginOperationContext context, string? projectPath)
        => McpActivationState.ResolveScopeKey(
            string.IsNullOrWhiteSpace(context.SessionId) ? context.Services.Sessions.SelectedSessionId : context.SessionId,
            projectPath);

    internal static string? ResolveProjectPath(string? primary, string? secondary, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        if (!string.IsNullOrWhiteSpace(secondary))
        {
            return secondary;
        }

        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        // The servers the sessions kept connected end with the plugin, not with the process.
        await _connections.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    internal static AgentToolDefinition CreateAgentTool(McpRuntimeTool tool, string? projectPath, McpHome home, McpSessionConnections? connections,
        string? spaceId = null, Func<string?, CancellationToken, ValueTask<AgentProcessEnvironment>>? environment = null, string? groupDescription = null)
        => CreateAgentTool(tool, projectPath, projectPath, home, connections, spaceId, environment, groupDescription, onToolUsed: null);

    internal static AgentToolDefinition CreateAgentTool(McpRuntimeTool tool, string? projectPath, McpHome home, McpSessionConnections? connections,
        string? spaceId, Func<string?, CancellationToken, ValueTask<AgentProcessEnvironment>>? environment, string? groupDescription,
        Action<string, string, string>? onToolUsed)
        => CreateAgentTool(tool, projectPath, projectPath, home, connections, spaceId, environment, groupDescription, onToolUsed);

    internal static AgentToolDefinition CreateAgentTool(McpRuntimeTool tool, string? projectPath, string? workspaceDirectory, McpHome home, McpSessionConnections? connections,
        string? spaceId, Func<string?, CancellationToken, ValueTask<AgentProcessEnvironment>>? environment, string? groupDescription,
        Action<string, string, string>? onToolUsed)
    {
        var description = CreateToolDescription(tool);
        // The schema of the server is sent as it is: a provider that cannot take part of it rewrites it in its request.
        return new AgentToolDefinition(
            new AgentToolSpec(tool.Alias, description, tool.InputSchema.Clone())
            {
                // A script calls it as mcp.<server>.<tool>, at the same time as its other calls, and receives its
                // structured content when the server declares one.
                Group = tool.Server,
                GroupDescription = groupDescription,
                ScriptName = tool.Name,
                RunsInParallel = true,
                OutputSchema = tool.OutputSchema,
                ReadOnly = tool.ReadOnly,
                // What an automation pins an allowed tool to, besides the hash of its definition.
                Version = tool.ServerVersion,
            },
            async (invocation, cancellationToken) => await InvokeDirectToolAsync(
                tool.Server,
                tool.Name,
                projectPath,
                workspaceDirectory,
                home,
                connections,
                invocation,
                spaceId,
                environment,
                onToolUsed,
                cancellationToken).ConfigureAwait(false));
    }

    private void RecordUsedTool(string sessionId, string server, string tool)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _activationState.RecordUsedTool(McpActivationState.ResolveScopeKey(sessionId, null), server, tool);
    }

    // The variables of the identity of a session; none for no session, or outside a host.
    private async ValueTask<AgentProcessEnvironment> SessionEnvironmentAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return AgentProcessEnvironment.Empty;
        IPluginIdentityService identities;
        try { identities = Services.Identity; }
        catch (InvalidOperationException) { return AgentProcessEnvironment.Empty; }
        return (await identities.GetIdentityAsync(sessionId, cancellationToken).ConfigureAwait(false)).Environment;
    }

    private static string CreateToolDescription(McpRuntimeTool tool)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(tool.Title))
        {
            builder.Append(tool.Title.Trim()).Append(". ");
        }

        if (!string.IsNullOrWhiteSpace(tool.Description))
        {
            builder.Append(tool.Description.Trim()).Append(" ");
        }

        builder.Append("MCP tool '").Append(tool.Name).Append("' on server '").Append(tool.Server).Append("'.");
        return builder.ToString();
    }

    private static async Task<AgentToolResult> InvokeDirectToolAsync(
        string server,
        string tool,
        string? projectPath,
        string? workspaceDirectory,
        McpHome home,
        McpSessionConnections? connections,
        AgentToolInvocation invocation,
        string? spaceId,
        Func<string?, CancellationToken, ValueTask<AgentProcessEnvironment>>? environment,
        Action<string, string, string>? onToolUsed,
        CancellationToken cancellationToken)
    {
        if (!TryReadObjectArguments(invocation.Arguments, out var arguments, out var error))
        {
            return new AgentToolResult(false, [new AgentToolResultItem.Text(error)], error);
        }

        var diagnostics = new List<McpRuntimeDiagnostic>();
        var request = new McpRuntimeRequest
        {
            ProjectDirectory = projectPath, WorkspaceDirectory = workspaceDirectory, Home = home, SpaceId = spaceId,
            Environment = environment is null ? null : await environment(invocation.SessionId, cancellationToken).ConfigureAwait(false),
        };
        McpRuntimeToolCallResult? result;
        if (connections is not null && !string.IsNullOrWhiteSpace(invocation.SessionId))
        {
            // The session's server stays connected from one call to the next: it keeps its state, and
            // the call does not pay for a start.
            try
            {
                result = await connections.CallToolAsync(invocation.SessionId, request, server, tool, arguments, diagnostics, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                var stopped = $"MCP tool '{tool}' on server '{server}' is unavailable: the MCP plugin was stopped.";
                return new AgentToolResult(false, [new AgentToolResultItem.Text(stopped)], stopped);
            }
        }
        else
        {
            await using var runtime = connections?.CreateRuntime(home) ?? new McpRuntimeService(home);
            result = await runtime.CallToolAsync(request, server, tool, arguments, diagnostics, cancellationToken).ConfigureAwait(false);
        }

        if (result is null)
        {
            var message = diagnostics.Count == 0
                ? $"MCP tool '{tool}' on server '{server}' is unavailable."
                : string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message));
            return new AgentToolResult(false, [new AgentToolResultItem.Text(message)], message);
        }

        if (!string.IsNullOrWhiteSpace(invocation.SessionId))
        {
            onToolUsed?.Invoke(invocation.SessionId, result.Server, result.Name);
        }

        var text = FormatDirectToolResult(result);
        // The images of the result go to the model with its text: a screenshot tool is of no use without them.
        var images = result.Content
            .Where(static block => block.ImageBase64 is not null)
            .Select((block, index) => (AgentToolResultItem)new AgentToolResultItem.Image(
                block.ImageBase64!,
                string.IsNullOrWhiteSpace(block.MimeType) ? "image/png" : block.MimeType,
                index == 0 ? $"{server}-{tool}" : $"{server}-{tool}-{index + 1}"));
        return new AgentToolResult(!result.IsError, [new AgentToolResultItem.Text(text), .. images], result.IsError ? text : null)
        {
            // A script receives the structured content of the result, when the server sent one.
            Structured = result.StructuredContent,
            // A host that shows views gets the view of the call with it; the model never sees it.
            App = connections?.AdvertiseApps == true && result.App is { } app
                ? new AgentToolAppResult(server, tool, app.ResourceUri, app.StructuredContent, app.Meta, app.Content)
                : null,
        };
    }

    private static bool TryReadObjectArguments(JsonElement element, out IReadOnlyDictionary<string, object?> arguments, out string error)
    {
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            error = string.Empty;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            error = "MCP direct tool arguments must be a JSON object.";
            return false;
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            values[property.Name] = property.Value.Clone();
        }

        arguments = values;
        error = string.Empty;
        return true;
    }

    private static string FormatDirectToolResult(McpRuntimeToolCallResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.ContentText))
        {
            return result.Truncated ? result.ContentText + "\n[truncated]" : result.ContentText;
        }

        if (result.StructuredContent is { } structured)
        {
            var json = JsonSerializer.Serialize(structured);
            return result.Truncated ? json + "\n[truncated]" : json;
        }

        var summaries = result.Content
            .Select(static block => block.Summary)
            .Where(static summary => !string.IsNullOrWhiteSpace(summary))
            .ToArray();
        if (summaries.Length > 0)
        {
            var text = string.Join(Environment.NewLine, summaries);
            return result.Truncated ? text + "\n[truncated]" : text;
        }

        return result.Truncated ? "[truncated]" : "(empty MCP response)";
    }

    private static IReadOnlyList<PluginSystemPromptContribution> CreateDirectToolDiagnosticsPrompt(IReadOnlyList<McpRuntimeDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
        {
            return [];
        }

        var content = string.Join(Environment.NewLine, diagnostics.Take(5).Select(static diagnostic => "- " + diagnostic.Message));
        if (diagnostics.Count > 5)
        {
            content += Environment.NewLine + "- Additional MCP direct-tool diagnostics omitted; run `alta mcp status` or `alta mcp tool search` for details.";
        }

        return
        [
            new PluginSystemPromptContribution
            {
                Channel = PluginPromptChannel.Developer,
                Content = (_, _) => new ValueTask<string?>("Some MCP direct tools were unavailable for this run:\n" + content),
                Title = "MCP direct-tool diagnostics",
                Kind = PluginPromptPartKind.ToolGuidance,
                Order = 51,
            },
        ];
    }
}
