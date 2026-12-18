using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Catalog;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Orchestration.Runtime.SystemPrompts;
using CodeAlta.Plugin.Acp;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Browser;
using CodeAlta.Plugin.CodexCli;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugin.Git;
using CodeAlta.Plugin.Jira;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Cli;

/// <summary>What a host of <c>altacli</c> is composed with, beside its roots.</summary>
internal sealed record CliHostRequest
{
    public required CliStorage Storage { get; init; }

    public required CodeAltaConfigOptions Config { get; init; }

    public required string ProjectFolder { get; init; }

    public bool StartPlugins { get; init; } = true;

    public bool StartMcp { get; init; } = true;

    public bool ListsSkills { get; init; } = true;

    /// <summary>Gets whether <c>alta artifact open</c> shows an artifact in the web browser of this computer: for a command a person runs, not for a run.</summary>
    public bool ShowsArtifacts { get; init; }

    public bool Offline { get; init; }

    /// <summary>Gets whether someone is there to answer a vault (<c>--interactive-vault</c>): a run may then ask one to unlock.</summary>
    public bool InteractiveVault { get; init; }

    /// <summary>Gets the mode of Code Mode of the sessions (<c>off</c>, <c>on</c>, <c>only</c>), or null for <c>[code_mode]</c> of the configuration.</summary>
    public string? CodeMode { get; init; }

    /// <summary>Gets the MCP servers explicitly activated for every session of this run (<c>--activate-mcp</c>).</summary>
    public IReadOnlyList<string> ActivatedMcpServers { get; init; } = [];

    // A run knows the session's actual folder, sandbox and space only after opening it. ACP also checks
    // requirements at host startup, before any client has requested a session.
    public bool ChecksMcpInSession { get; init; }

    /// <summary>
    /// Gets whether the host checks, once started, that the plugins and the MCP servers the configuration marks required
    /// started (<c>run</c> and <c>acp</c>); a failure is a <see cref="CliStartupException"/>.
    /// </summary>
    public bool ChecksRequired { get; init; }

    /// <summary>Gets the parts of the agent prompt the sessions leave out (<see cref="CliPromptFeatures"/>); empty for none.</summary>
    public IReadOnlyList<string> DisabledPromptFeatures { get; init; } = [];

    /// <summary>
    /// Gets whether the sessions run without a user and are told so (<see cref="CodeAltaHostOptions.HeadlessInstructions"/>):
    /// true, but for <c>acp</c>, whose user works in the editor.
    /// </summary>
    public bool Headless { get; init; } = true;
}

/// <summary>A host that cannot run as it was set up: a required plugin or MCP server did not start. Exit code 2.</summary>
/// <param name="message">What did not start, and why.</param>
internal sealed class CliStartupException(string message) : Exception(message);

/// <summary>
/// The host of a run of <c>altacli</c>, the composition every face shares (<c>run</c>, <c>alta</c>, <c>models</c>,
/// <c>auth check</c>, and <c>acp</c>): a headless <see cref="CodeAltaHost"/> with full trust, without reviews, and the headless
/// instructions but for <c>acp</c>, on a private application database and private scratchpads, that leaves the shared state of the global
/// root as it is (no <c>alta.lock</c>, no <c>AGENTS.md</c>, no project registered); the configured providers; the built-in
/// plugins that declare the command-line application; and the <c>alta</c> tool without the commands of a user or a window.
/// </summary>
/// <remarks>Disposed in order: the host, the endpoints of the tools of plugin agents, models.dev, the private database, an ephemeral state root.</remarks>
internal sealed class CliHost : IAsyncDisposable
{
    /// <summary>How long the host is waited for when it stops, by default: its sessions stop, its plugins and providers end.</summary>
    public static readonly TimeSpan DefaultShutdownLimit = TimeSpan.FromSeconds(10);

    private readonly PrivateApplicationDatabase _database;
    private readonly ModelsDevCatalogService _modelsDev;
    private readonly LoopbackHarnessToolEndpoints _toolEndpoints;
    private readonly TimeSpan _shutdownLimit;
    private int _disposed;

    private CliHost(CliStorage storage, CodeAltaHost host, AltaCommandDispatcher alta, PrivateApplicationDatabase database,
        ModelsDevCatalogService modelsDev, LoopbackHarnessToolEndpoints toolEndpoints, TimeSpan shutdownLimit)
    {
        Storage = storage;
        Host = host;
        Alta = alta;
        _database = database;
        _modelsDev = modelsDev;
        _toolEndpoints = toolEndpoints;
        _shutdownLimit = shutdownLimit;
    }

    public CliStorage Storage { get; }

    public CodeAltaHost Host { get; }

    /// <summary>Gets what models.dev knows of the models: their limits and their public prices.</summary>
    public ModelsDevCatalogService ModelsDev => _modelsDev;

    /// <summary>Gets the dispatcher of the <c>alta</c> commands, the one of the <c>alta</c> tool of the sessions.</summary>
    public AltaCommandDispatcher Alta { get; }

    /// <summary>Gets the MCP plugin that runs, which takes the servers of a session (<c>altacli acp</c>); null when MCP is off.</summary>
    public McpPlugin? Mcp { get; private init; }

    /// <summary>Gets the folder the host was started for, whose required plugins and MCP servers it checked as it started.</summary>
    public string ProjectFolder => Request.ProjectFolder;

    /// <summary>Gets the parts of the agent prompt the sessions of the host leave out.</summary>
    public IReadOnlyList<string> DisabledPromptFeatures => Request.DisabledPromptFeatures;

    // What the host was composed with, for the checks of the folders of later sessions.
    private CliHostRequest Request { get; init; } = null!;

    private CatalogOptions Catalog { get; init; } = null!;

    /// <summary>
    /// Checks that the plugins and the MCP servers the configuration of a folder marks required run, as the start of the host
    /// checked those of its own folder (<see cref="CliHostRequest.ChecksRequired"/>): <c>altacli acp</c> opens sessions in
    /// other folders, whose project configuration may require others.
    /// </summary>
    /// <param name="projectFolder">The folder of a session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What does not run, and why; null when everything required runs, or when the host checks nothing.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<string?> CheckRequiredAsync(string projectFolder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFolder);
        return Request.ChecksRequired
            ? CheckRequiredAsync(Host, Mcp, Request with { ProjectFolder = projectFolder }, Catalog, cancellationToken)
            : Task.FromResult<string?>(null);
    }

    /// <summary>Creates the host of a run.</summary>
    /// <exception cref="Exception">The host could not be created; what was acquired is released first.</exception>
    public static async Task<CliHost> CreateAsync(CliHostRequest request, CliEnvironment environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(environment);
        var storage = request.Storage;
        var database = PrivateApplicationDatabase.Create(Path.Combine(environment.TempRoot, PrivateApplicationDatabase.DefaultFolderName));
        var toolEndpoints = new LoopbackHarnessToolEndpoints(LogManager.GetLogger("CodeAlta.Cli.ToolEndpoints"));
        var modelsDev = new ModelsDevCatalogService(new ModelsDevCatalogServiceOptions
        {
            CacheFilePath = Path.Combine(storage.GlobalRoot, "cache", "model-catalog", "models_dev_db.json"),
        });
        CodeAltaHost? host = null;
        McpPlugin? mcp = null;
        try
        {
            // A test gives its own providers and stays off the network.
            if (!request.Offline && environment.ConfigureModelProviders is null) modelsDev.StartBackgroundRefresh();
            var pluginProviderTypes = new PluginModelProviderTypes(toolEndpoints) { ModelCatalog = modelsDev };
            var catalog = new CatalogOptions { GlobalRoot = storage.GlobalRoot, StateRoot = storage.StateRoot, Config = request.Config, OtherToolEnvironment = storage.Mode == CliStorageMode.Profile ? OtherToolEnvironment.Empty : environment.ToolEnvironment };
            // The MCP servers of CodeAlta Desktop, the free port of an instance on another profile too: no page and no sandbox reaches them.
            var mcpPorts = new CodeAlta.Core.IO.McpPortRecord(CodeAlta.Core.IO.McpPortRecord.DefaultFolder());
            // The browsers of the sessions: headless, in profiles of CodeAlta only, since nobody is there to agree to the user's own.
            var browser = new BrowserPluginHost(storage.StateRoot) { HasUser = false, ChromeForTestingRoot = catalog.ChromeForTestingRoot, SecretRoots = [storage.GlobalRoot, storage.StateRoot] };
            host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                McpPorts = mcpPorts,
                ReservedLocalPorts = () => browser.DebuggingPorts,
                GlobalRoot = storage.GlobalRoot,
                StateRoot = storage.StateRoot,
                Config = request.Config,
                CurrentProjectPath = request.ProjectFolder,
                ReadOnlyGlobalState = true,
                ApplicationDatabase = database.Database,
                // Desktop clears the scratchpad of ~/.alta when it starts: the run keeps its own, deleted with its database.
                ScratchpadRoot = Path.Combine(database.Directory, "scratchpad"),
                FullTrust = true,
                HeadlessInstructions = request.Headless,
                // altacli offers no review (alta review), with a user or without.
                WithoutReviews = !AltaCommandRegistryOptions.Cli.AllowsBuiltInRoot("review"),
                // A session another process runs (another altacli, CodeAlta Desktop or TUI) is refused as in use, exit code 5.
                SessionLeaseOwner = SessionLeaseOwner.CliKind,
                // The process ends with its command: a prompt it queues for a session it has not attached waits there.
                RunsQueuesOfDetachedSessions = false,
                ListsSkills = request.ListsSkills,
                // A separate profile reads none of the user's home: not the skills and agents other tools keep there.
                ReadsUserHome = storage.Mode != CliStorageMode.Profile,
                DisabledPromptFeatures = request.DisabledPromptFeatures.ToHashSet(StringComparer.Ordinal),
                IsHeadless = true,
                HasInteractiveUi = false,
                // A provider whose key a vault cannot give is listed waiting, and what uses it says why; a vault is asked only
                // when the command line says someone is there (CliVaults).
                CredentialPrompts = request.InteractiveVault,
                VaultProviderWaiter = broker => CliVaults.Waiter(broker, request.InteractiveVault),
                OwnsLogging = false,
                DiscoveryScope = environment.DiscoveryScope,
                BuiltInSkillRoot = environment.BuiltInSkillRoot,
                PluginEnvironment = environment.PluginEnvironment,
                StartPlugins = request.StartPlugins,
                PluginFrontend = PluginFrontends.Cli,
                PluginBuiltIns = BuiltInPlugins(request, catalog, plugin => Volatile.Write(ref mcp, plugin), browser),
                RawArguments = [],
                ConfigureModelProviders = environment.ConfigureModelProviders ?? (registry => ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(
                    registry, new CodeAltaConfigStore(catalog), storage.GlobalRoot, modelsDev, pluginProviderTypes)),
                ConfigurePluginModelProviders = environment.ConfigureModelProviders is not null ? null : (registry, runtime) =>
                {
                    pluginProviderTypes.Attach(runtime.GetModelProviderTypes);
                    pluginProviderTypes.RegisterOrReplace(registry, new CodeAltaConfigStore(catalog), storage.GlobalRoot, includeDisabled: false);
                },
                // The policy the organization of a Copilot account of this computer sets narrows every session, full trust
                // included; a run offline applies the policy kept from the last reading and reads none, and a test that
                // gives its own providers has none.
                StartManagedPolicies = environment.ConfigureModelProviders is not null ? null
                    : request.Offline ? state => CopilotManagedPolicySource.StartOffline(state, storage.GlobalRoot, new CodeAltaConfigStore(catalog))
                    : state => CopilotManagedPolicySource.Start(state, storage.GlobalRoot, new CodeAltaConfigStore(catalog)),
            }, cancellationToken).ConfigureAwait(false);
            // A vault that opens during the run brings the providers that waited for it, as in CodeAlta Desktop.
            if (host.Credentials is { } credentials && environment.ConfigureModelProviders is null)
            {
                var registry = host.ModelProviderRegistry;
                credentials.Changed += (_, _) => RegisterWaitingProviders(registry, new CodeAltaConfigStore(catalog), storage.GlobalRoot, modelsDev, pluginProviderTypes);
            }

            var runtime = host.RuntimeService;
            browser.WorkFolder = async (sessionId, token) => await runtime.TryGetActiveSessionDescriptorAsync(sessionId, token).ConfigureAwait(false) is { } session
                ? session.WorktreeDirectory ?? session.WorkingDirectory
                : null;
            browser.Sandbox = async (sessionId, token) => await runtime.GetSandboxReachAsync(sessionId, token).ConfigureAwait(false) is { } reach
                ? new BrowserSandbox(reach.Profile, reach.Read, reach.Write, _ =>
                {
                    var proxy = reach.StartProxy();
                    return ValueTask.FromResult(new BrowserSandboxProxy(new Uri(proxy.Endpoint).Authority, proxy));
                })
                {
                    Mode = reach.Browser,
                    Container = reach.Container,
                    LocalPorts = reach.LocalPorts,
                    Denied = reach.Denied,
                    ReadOnly = reach.Protected,
                    Fingerprint = reach.Fingerprint,
                }
                : null;
            browser.ReservedPorts = () => [2582, 2583, .. mcpPorts.Current(), .. browser.DebuggingPorts];
            // The alta commands without those of a user (ask, review), of a window, of a host that outlives the run (reminders,
            // automations) and of search; --code-mode wins over the settings, for every session.
            var altaRegistry = request.ListsSkills ? AltaCommandRegistryOptions.Cli : WithoutSkills(AltaCommandRegistryOptions.Cli);
            if (request.DisabledPromptFeatures.Contains(PromptFeatures.Memory, StringComparer.Ordinal))
            {
                altaRegistry = WithoutMemory(altaRegistry);
            }

            var alta = HeadlessAltaTools.Attach(host, new HeadlessAltaToolsOptions
            {
                Registry = altaRegistry,
                CodeMode = request.CodeMode,
                McpMetadata = async (request, token) =>
                {
                    var plugin = host.PluginRuntime.ActivePlugins.Select(static item => item.Instance).OfType<McpPlugin>().FirstOrDefault();
                    if (plugin is null) return CodeModeMcpMetadata.Empty;
                    var allowed = await host.RuntimeService.GetSandboxMcpServersAsync(request.SessionId, token).ConfigureAwait(false);
                    var spaceId = request.SpaceId ?? await host.RuntimeService.GetSessionSpaceIdAsync(request.SessionId, token).ConfigureAwait(false);
                    var snapshot = await plugin.GetCachedDirectorySnapshotAsync(request.SessionId, request.ProjectDirectory, spaceId, allowed, token).ConfigureAwait(false);
                    return new CodeModeMcpMetadata(snapshot.Servers.ToDictionary(static server => server.ServerKey,
                        static server => new CodeModeMcpServerMetadata(server.ServerKey, server.Summary, server.Instructions, server.UiToolNames)
                        {
                            Title = server.Title, Description = server.Description,
                        }, StringComparer.Ordinal),
                        snapshot.UncachedServers);
                },
                ShowsArtifacts = request.ShowsArtifacts,
            }).Dispatcher;
            // The MCP plugin that runs: one that was created but did not start is not used.
            var started = Volatile.Read(ref mcp) is { } created && host.PluginRuntime.ActivePlugins.Any(plugin => ReferenceEquals(plugin.Instance, created)) ? created : null;
            if (request.ChecksRequired && await CheckRequiredAsync(host, started, request, catalog, cancellationToken).ConfigureAwait(false) is { } missing)
            {
                throw new CliStartupException(missing);
            }

            return new CliHost(storage, host, alta, database, modelsDev, toolEndpoints, environment.ShutdownLimit ?? DefaultShutdownLimit)
            {
                Mcp = started,
                Request = request,
                Catalog = catalog,
            };
        }
        catch
        {
            if (host is not null) await host.DisposeAsync().ConfigureAwait(false);
            await toolEndpoints.DisposeAsync().ConfigureAwait(false);
            await modelsDev.DisposeAsync().ConfigureAwait(false);
            await database.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Registers again the providers that wait for a secret, now that the vaults changed: the ones that run are left as they are.
    private static void RegisterWaitingProviders(ModelProviderRegistry registry, CodeAltaConfigStore store, string globalRoot, ModelsDevCatalogService modelsDev, PluginModelProviderTypes pluginTypes)
    {
        try
        {
            var waiting = registry.ListProviders(includeDisabled: true).Where(static descriptor => descriptor.WaitsFor is not null)
                .Select(static descriptor => descriptor.ProviderId.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (waiting.Count == 0) return;
            ConfiguredModelProviderRegistryBuilder.RegisterOrReplaceConfiguredProviders(registry,
                store.LoadGlobalProviderDefinitions().Where(definition => waiting.Contains(definition.ProviderKey)), globalRoot, modelsDev);
            pluginTypes.RegisterMissing(registry, store, globalRoot, static _ => true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            LogManager.GetLogger("CodeAlta.Cli").Warn($"The providers that waited for a vault could not be registered: {exception.Message}");
        }
    }

    /// <summary>The built-in plugins of the command-line application: Git, Jira, MCP (unless <c>--no-mcp</c>) and ACP.</summary>
    /// <param name="request">What the host is composed with.</param>
    /// <param name="catalog">The roots and the configuration of the host, which the MCP plugin reads its policy through.</param>
    /// <param name="mcpCreated">Told the MCP plugin once it is created; null for nothing.</param>
    /// <param name="browser">What the browser plugin is given; null for none.</param>
    internal static IReadOnlyList<BuiltInPluginDefinition> BuiltInPlugins(CliHostRequest request, CatalogOptions catalog, Action<McpPlugin>? mcpCreated = null, BrowserPluginHost? browser = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var plugins = new List<BuiltInPluginDefinition>
        {
            new()
            {
                Id = "git", DisplayName = "Git",
                Description = "Exposes the GitHub, GitLab and Azure DevOps CLIs (gh, glab, az) to sessions when they are available.",
                PluginType = typeof(GitPlugin), Factory = static () => new GitPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            new()
            {
                Id = "jira", DisplayName = "Jira",
                Description = "The issues of a Jira project, for the projects whose configuration names one.",
                PluginType = typeof(JiraPlugin), Factory = static () => new JiraPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            new()
            {
                Id = ArtifactsPlugin.Id, DisplayName = "Artifacts",
                Description = "Brings the page, the plain type of artifact: an HTML or Markdown page with its files.",
                PluginType = typeof(ArtifactsPlugin), Factory = static () => new ArtifactsPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            new()
            {
                Id = DesignSystemPlugin.Id, DisplayName = "Design System",
                Description = "Brings the design-system artifact type: W3C DTCG 2025.10 tokens, multi-mode themes, WCAG 2.2 AA audit, component specimens, and deck masters.",
                PluginType = typeof(DesignSystemPlugin), Factory = static () => new DesignSystemPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            new()
            {
                Id = SlidesPlugin.Id, DisplayName = "Slides",
                Description = "Brings the slides artifact type: Markdown-first presentation decks with live stage editing, audience-safe presenting, and editable PPTX/PDF/HTML export.",
                PluginType = typeof(SlidesPlugin), Factory = static () => new SlidesPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            new()
            {
                Id = CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin.Id, DisplayName = "Artifact drives",
                Description = "Keeps artifacts in the drives of the user (Google Drive, Microsoft 365), in the part of a drive the user gave CodeAlta.",
                PluginType = typeof(CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin), Factory = static () => new CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin(),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
        };
        if (request.StartMcp)
        {
            var options = McpOptions(request, catalog);
            plugins.Add(new()
            {
                Id = "mcp", DisplayName = "MCP",
                Description = "Connects CodeAlta to configured Model Context Protocol servers.",
                PluginType = typeof(McpPlugin), Factory = () =>
                {
                    var plugin = new McpPlugin(options);
                    mcpCreated?.Invoke(plugin);
                    return plugin;
                },
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            });
        }

        plugins.Add(new()
        {
            Id = AcpPlugin.PluginId, DisplayName = "ACP",
            Description = "Runs the agents of the Agent Client Protocol (ACP) as model providers.",
            PluginType = typeof(AcpPlugin), Factory = static () => new AcpPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        plugins.Add(new()
        {
            Id = CodexCliPlugin.PluginId, DisplayName = "Codex CLI",
            Description = "Runs OpenAI's Codex app-server as a model provider.",
            PluginType = typeof(CodexCliPlugin), Factory = static () => new CodexCliPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        plugins.Add(new()
        {
            Id = CopilotSdkPlugin.PluginId, DisplayName = "Copilot SDK",
            Description = "Runs the GitHub Copilot coding agent through its native SDK.",
            PluginType = typeof(CopilotSdkPlugin), Factory = () => new CopilotSdkPlugin
            {
                ResolveCopilotFolder = () => new CodeAltaConfigStore(catalog).CopilotUserFolder(request.Storage.Mode == CliStorageMode.Profile ? null : Path.GetDirectoryName(catalog.GlobalRoot)),
            },
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        if (browser is not null)
        {
            plugins.Add(new()
            {
                Id = BrowserPlugin.Id, DisplayName = "Browser", Description = BrowserPlugin.Description,
                PluginType = typeof(BrowserPlugin), Factory = () => new BrowserPlugin(browser), Frontends = PluginFrontends.Cli,
            });
        }
        return plugins;
    }

    // The MCP plugin of a run. No window shows the views of MCP Apps; the skills of the servers are loaded like the others,
    // without asking. The policy ([plugins.mcp]) is the one of the configuration the run reads, -c and CODEALTA_CONFIG_CONTENT
    // included, and the alta mcp commands do not write the configuration files. The servers, their OAuth tokens and their
    // caches are those of the global root (mcp.json, auth/mcp, cache/mcp). The visible and isolated modes read the MCP
    // configurations of other tools in the user's home too, as CodeAlta Desktop does; a separate profile (--profile) reads
    // none of the user's home.
    internal static McpPluginOptions McpOptions(CliHostRequest request, CatalogOptions catalog)
    {
        var store = new CodeAltaConfigStore(catalog);
        var overlaid = request.Config.IgnoreUserConfig || request.Config.Overlays.Count > 0;
        var globalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Storage.GlobalRoot));
        return new McpPluginOptions
        {
            ShowsApps = false,
            LoadsSkills = request.ListsSkills,
            // Without overlays and without a file, there is no policy (the store would give the template of a new file).
            GlobalConfigContent = () => overlaid || File.Exists(catalog.ConfigPath) ? store.LoadGlobalConfigContent() : null,
            ReadOnlyConfiguration = true,
            CodeAltaRoot = globalRoot,
            // The global root of the other modes is <home>/.alta.
            UserHomeDirectory = request.Storage.Mode == CliStorageMode.Profile ? null : Path.GetDirectoryName(globalRoot),
            ResolveCopilotFolder = () => store.CopilotMcpFolder(Path.GetDirectoryName(globalRoot)),
            ActivatedServers = request.ActivatedMcpServers,
        };
    }

    public async Task CheckSessionServersAsync(HeadlessSession session, CancellationToken cancellationToken)
    {
        if (Mcp is null) return;
        var runtime = Host.RuntimeService;
        var allowed = await runtime.GetSandboxMcpServersAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        var spaceId = await runtime.GetSessionSpaceIdAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        var failures = await Mcp.CheckSessionServersAsync(session.SessionId, session.Descriptor.WorkingDirectory, spaceId, allowed, cancellationToken).ConfigureAwait(false);
        if (failures.Count > 0)
        {
            throw new CliStartupException(string.Join(Environment.NewLine, failures.Select(failure =>
                $"{ServerRequirement(Request, failure.Server)} did not start ({failure.Code}): {failure.Message}")));
        }
    }

    private static string ServerRequirement(CliHostRequest request, string key)
        => request.ActivatedMcpServers.Contains(key, StringComparer.Ordinal)
            ? $"The MCP server '{key}' requested by --activate-mcp"
            : $"The required MCP server '{key}'";

    // [plugins.<id>] required = true and [plugins.mcp.servers.<key>] required = true: the run does not go on with fewer of
    // them than it was set up with. --no-plugins and --no-mcp turn the check off with what they turn off.
    private static async Task<string?> CheckRequiredAsync(CodeAltaHost host, McpPlugin? mcp, CliHostRequest request, CatalogOptions catalog,
        CancellationToken cancellationToken)
    {
        if (!request.StartPlugins) return null;
        var problems = new List<string>();
        var options = host.PluginRuntime.StartOptions!;
        PluginInventory inventory;
        try
        {
            // An ACP session can be in a different project. Resolve that folder's winners without starting them.
            inventory = PluginInventory.Resolve(options with
            {
                ProjectContext = new PluginProjectContext
                {
                    ProjectPath = request.ProjectFolder,
                    InheritedRoots = host.ProjectCatalog.GetInheritedRootsOfFolder(request.ProjectFolder),
                },
            });
            if (!inventory.Config.Succeeded)
                return "The required plugins cannot be read from the configuration: " + inventory.Config.Diagnostics.FirstOrDefault()?.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or Tomlyn.TomlException)
        {
            return "The required plugins cannot be read from the configuration: " + exception.GetBaseException().Message;
        }

        var active = host.PluginRuntime.ActivePlugins;
        var resolver = new PluginRuntimeConfigResolver();
        foreach (var (id, claim) in RequiredPlugins(inventory))
        {
            if (id.Equals("mcp", StringComparison.OrdinalIgnoreCase) && !request.StartMcp) continue;
            if (claim is null)
            {
                if (active.Any(plugin => plugin.SourcePackage is null && string.Equals(PluginIdOf(plugin), id, StringComparison.OrdinalIgnoreCase))) continue;
            }
            else if (claim.Package is { } package
                && resolver.ResolveSourcePlugin(package, inventory.Config.GlobalConfig!, inventory.Config.ProjectConfig, options.SafeMode).Enabled
                && active.Any(plugin => package.Matches(plugin.SourcePackage))) continue;

            var diagnostic = claim?.Diagnostic ?? host.PluginRuntime.Diagnostics.LastOrDefault(candidate => candidate.Severity >= PluginDiagnosticSeverity.Error
                && (string.Equals(candidate.PackageId, id, StringComparison.OrdinalIgnoreCase) || string.Equals(candidate.RuntimeKey, "builtin:" + id, StringComparison.OrdinalIgnoreCase)));
            problems.Add($"The required plugin '{id}' did not start: {diagnostic?.Message ?? "it is not installed, it is turned off, or it is not made for the command line."}");
        }

        if (request.StartMcp && (!request.ChecksMcpInSession || mcp is null))
        {
            if (mcp is not null)
            {
                foreach (var failure in await mcp.CheckRequiredServersAsync(request.ProjectFolder, cancellationToken).ConfigureAwait(false))
                {
                    problems.Add($"The required MCP server '{failure.Server}' did not start ({failure.Code}): {failure.Message}");
                }
            }
            else
            {
                // The plugin did not start (turned off, or it failed): its policy is read all the same, by an instance of its own.
                await using var reader = new McpPlugin(McpOptions(request, catalog));
                IReadOnlyList<string> required;
                try
                {
                    required = reader.GetRequiredServers(request.ProjectFolder);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Tomlyn.TomlException)
                {
                    required = [];
                }

                foreach (var key in required.Union(request.ActivatedMcpServers, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    problems.Add($"{ServerRequirement(request, key)} did not start: the MCP plugin is not running.");
                }
            }
        }

        return problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    // Keep distinct requirements for distinct owners. A setting alone does not claim a package: a
    // run-wide -c requirement can still name a project package and a project can require a built-in.
    private static IEnumerable<(string Id, PluginInventoryEntry? Claim)> RequiredPlugins(PluginInventory inventory)
    {
        var global = inventory.Config.GlobalConfig!;
        var project = inventory.Config.ProjectConfig;
        foreach (var id in Required(global).Union(Required(project), StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var user = inventory.Find(PluginScope.Global, id);
            var local = inventory.Find(PluginScope.Project, id);
            var userRequired = global.Plugins?.GetValueOrDefault(id)?.Required == true;
            if (userRequired) yield return (id, user ?? local);
            if (project?.Plugins?.GetValueOrDefault(id)?.Required == true && (!userRequired || (local is not null && user is not null)))
                yield return (id, local ?? user);
        }

        static IEnumerable<string> Required(CodeAltaConfigDocument? document)
            => (document?.Plugins ?? []).Where(static entry => entry.Value?.Required == true).Select(static entry => entry.Key);
    }

    // The id of a plugin as the configuration names it: the package of a source plugin, the id of a built-in one.
    private static string PluginIdOf(ActivePluginInstance plugin)
        => plugin.SourcePackage?.PackageId
            ?? (plugin.Descriptor.RuntimeKey.StartsWith("builtin:", StringComparison.Ordinal) ? plugin.Descriptor.RuntimeKey["builtin:".Length..] : plugin.Descriptor.RuntimeKey);

    // --no-skills: the agents are offered no command that lists or loads a skill.
    private static AltaCommandRegistryOptions WithoutSkills(AltaCommandRegistryOptions options)
        => options with
        {
            AllowedBuiltInRoots = options.AllowedBuiltInRoots!.Where(static root => root is not ("skill" or "skills" or "skills_activate"))
                .ToHashSet(StringComparer.Ordinal),
        };

    // Memory turned off (the default of `altacli run`, or `--disable memory`): the agents are offered no `alta memory` command.
    private static AltaCommandRegistryOptions WithoutMemory(AltaCommandRegistryOptions options)
        => options with
        {
            AllowedBuiltInRoots = options.AllowedBuiltInRoots!.Where(static root => root is not "memory")
                .ToHashSet(StringComparer.Ordinal),
        };

    /// <summary>
    /// Stops the host, waiting for it no longer than the shutdown limit: a session whose provider does not stop is left
    /// behind, and the process, which exits after the run, ends it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await Host.DisposeAsync().AsTask().WaitAsync(_shutdownLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogManager.GetLogger("CodeAlta.Cli").Warn($"The host did not stop within {_shutdownLimit}: the run ends without waiting for it.");
        }
        finally
        {
            await _toolEndpoints.DisposeAsync().ConfigureAwait(false);
            await _modelsDev.DisposeAsync().ConfigureAwait(false);
            await _database.DisposeAsync().ConfigureAwait(false);
            Storage.DeleteEphemeralState();
        }
    }
}
