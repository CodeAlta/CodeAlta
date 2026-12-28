using System.Diagnostics;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Catalog;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Node;

/// <summary>
/// CodeAlta Node: a <see cref="CodeAltaHost"/> without a window that owns its profile. It takes the lock of the state
/// root (<c>alta.lock</c>) as CodeAlta Desktop and TUI do, so it is the one instance of its profile, and composes the
/// host with the configured providers, the plugins made for hosts without a user interface, the agent tools of CodeAlta
/// CLI (the <c>alta</c> tool and Code Mode), and the sessions other processes write followed.
/// </summary>
/// <remarks>
/// Its sessions run in their permission mode, else in the mode of the machine (<see cref="FleetSessionDefaults"/>), which
/// bypasses permissions by default. A request a mode asks about waits in the runtime's permission service
/// (<see cref="Orchestration.Runtime.SessionRuntimeService.Permissions"/>) for a person to answer it. Stopped by
/// <see cref="StopAsync"/>: it accepts no more work, gives running turns a bound to finish, then disposes the host and
/// releases the lock.
/// </remarks>
public sealed class NodeHost : IAsyncDisposable
{
    private readonly NodeHostOptions _options;
    private readonly CodeAltaSingleInstanceGuard _guard;
    private readonly ModelsDevCatalogService _modelsDev;
    private readonly LoopbackHarnessToolEndpoints _toolEndpoints;
    private readonly HeadlessAltaTools _alta;
    private readonly Logger _logger;
    private readonly object _gate = new();
    private readonly Lock _pluginGate = new();
    private Task? _pluginUpdates = Task.CompletedTask;
    private Task? _stop;
    private int _acceptsWork = 1;
    private int _admissionPaused;

    private NodeHost(NodeHostOptions options, CodeAltaSingleInstanceGuard guard, CodeAltaHost host, HeadlessAltaTools alta,
        ModelsDevCatalogService modelsDev, LoopbackHarnessToolEndpoints toolEndpoints, Logger logger, NodeAutomations? automations,
        PluginModelProviderTypes? pluginProviderTypes)
    {
        PluginProviderTypes = pluginProviderTypes;
        _options = options;
        _guard = guard;
        Host = host;
        _alta = alta;
        _modelsDev = modelsDev;
        _toolEndpoints = toolEndpoints;
        _logger = logger;
        Automations = automations;
        if (options.StartPlugins) Host.PluginRuntime.Changed += PluginsChanged;
    }

    /// <summary>Gets the runtime of the node.</summary>
    public CodeAltaHost Host { get; }

    /// <summary>Gets the provider types of the plugins of the node (Codex CLI, ACP agents); null when a test gives its providers.</summary>
    internal PluginModelProviderTypes? PluginProviderTypes { get; }

    /// <summary>Gets the configuration of the providers <c>alta provider refresh</c> applies, once the fleet part of the node gave its providers.</summary>
    internal NodeAltaProviderConfiguration? ProviderConfiguration { get; private init; }

    /// <summary>Gets the ports of this machine no sandboxed session reaches; the fleet part of the node adds its listener.</summary>
    internal NodeReservedPorts? ReservedPorts { get; private init; }

    internal Plugins.NodePluginServices? PluginServices { get; private init; }

    /// <summary>Gets the catalog of models the providers of the node are started with.</summary>
    internal ModelsDevCatalogService ModelCatalog => _modelsDev;

    /// <summary>
    /// Gets the automations the node runs (those of its profile and those its paired devices assigned to it); null when
    /// it runs none (<see cref="NodeHostOptions.RunAutomations"/>).
    /// </summary>
    internal NodeAutomations? Automations { get; }

    /// <summary>Gets or sets what admits the runs of the node to the budgets of its owner; null until the node joined a server.</summary>
    internal NodeBudgets? Budgets { get; set; }

    /// <summary>
    /// Gets the dispatcher of the <c>alta</c> commands, the one of the <c>alta</c> tool of the sessions of the node
    /// (<see cref="AltaCommandRegistryOptions.Node"/>).
    /// </summary>
    public AltaCommandDispatcher Alta => _alta.Dispatcher;

    /// <summary>Gets the profile the node owns.</summary>
    public CodeAltaInstanceProfile Profile => _options.Profile;

    /// <summary>Gets the options the node started with.</summary>
    public NodeHostOptions Options => _options;

    /// <summary>Gets the lock the node holds while it runs.</summary>
    public string LockFilePath => _guard.LockFilePath;

    /// <summary>
    /// Gets whether the node accepts new work. False from the start of <see cref="StopAsync"/>, and while admission is
    /// paused (<see cref="PauseAdmission"/>): what admits work from outside (the node API, automations) checks it.
    /// </summary>
    public bool AcceptsWork => Volatile.Read(ref _acceptsWork) == 1 && Volatile.Read(ref _admissionPaused) == 0;

    /// <summary>Gets whether admission is paused while the node drains its sessions to switch to a new version.</summary>
    public bool AdmissionPaused => Volatile.Read(ref _admissionPaused) == 1 && Volatile.Read(ref _acceptsWork) == 1;

    /// <summary>
    /// Pauses or resumes the admission of new work from outside, while the node drains its sessions to switch to a new
    /// version (<c>altanode update</c>): the node API refuses new work with <c>node.updating</c>, which callers retry.
    /// </summary>
    /// <param name="paused">Whether new work is refused.</param>
    public void PauseAdmission(bool paused) => Volatile.Write(ref _admissionPaused, paused ? 1 : 0);

    /// <summary>The ports of the node itself that the sandboxes of its sessions do not reach.</summary>
    /// <param name="mobile">Gives the port of the page of the phones while it listens.</param>
    internal sealed class NodeReservedPorts(Func<int?> mobile)
    {
        private int _listener;

        /// <summary>Gets or sets the port the node listens on for its devices and its local control; 0 for none.</summary>
        public int Listener
        {
            get => Volatile.Read(ref _listener);
            set => Volatile.Write(ref _listener, value);
        }

        /// <summary>The ports now.</summary>
        /// <returns>The listener of the node and the page of the phones, those that listen.</returns>
        public IReadOnlyCollection<int> Current()
        {
            var ports = new List<int>(2);
            if (Listener is > 0 and var listener) ports.Add(listener);
            if (mobile() is > 0 and var page) ports.Add(page);
            return ports;
        }
    }

    /// <summary>Takes the lock of the profile and starts the host.</summary>
    /// <param name="options">The profile and the options of the node.</param>
    /// <param name="cancellationToken">Cancels the start; what was acquired is released.</param>
    /// <returns>The running node.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="CodeAltaAlreadyRunningException">Another instance holds the profile.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="Exception">The host could not be created; the lock and what was acquired are released first.</exception>
    public static async Task<NodeHost> StartAsync(NodeHostOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (PluginRuntimeConfigResolver.IsSafeModeEnabled([])) options = options with { StartPlugins = false };
        var profile = options.Profile;
        Directory.CreateDirectory(profile.GlobalRoot);
        // One instance per profile: the lock is taken before anything of the profile is read or written.
        var guard = CodeAltaSingleInstanceGuard.Acquire(profile.LockFilePath);
        LoopbackHarnessToolEndpoints? toolEndpoints = null;
        ModelsDevCatalogService? modelsDev = null;
        CodeAltaHost? host = null;
        try
        {
            options.Admitted?.Invoke();
            var logger = LogManager.GetLogger("CodeAlta.Node");
            toolEndpoints = new LoopbackHarnessToolEndpoints(LogManager.GetLogger("CodeAlta.Node.ToolEndpoints"));
            modelsDev = new ModelsDevCatalogService(new ModelsDevCatalogServiceOptions
            {
                CacheFilePath = Path.Combine(profile.GlobalRoot, "cache", "model-catalog", "models_dev_db.json"),
            });
            if (!options.Offline && options.ConfigureModelProviders is null) modelsDev.StartBackgroundRefresh();
            var pluginProviderTypes = new PluginModelProviderTypes(toolEndpoints) { ModelCatalog = modelsDev };
            // What the plugins of the node are given: the alta commands and the permission requests once the host runs, the private
            // networks of the machine and of the plugins, and the files of the page of the phones.
            CodeAltaHost? created = null;
            var pluginServices = !options.StartPlugins ? null : new Plugins.NodePluginServices(
                new PluginAltaServiceBridge(),
                (CodeAlta.Plugins.Abstractions.IPluginAppFileService?)CodeAlta.Plugins.FolderPluginAppFiles.TryOpen(options.MobilePageRoot ?? NodeBuiltInPlugins.MobilePageRoot) ?? CodeAlta.Plugins.Abstractions.NoopPluginAppFileService.Instance,
                options.PrivateNetworks ?? new CodeAlta.Plugins.PrivateNetworks.PrivateNetworkRegistry(
                    () => Volatile.Read(ref created) is { } ready ? ready.PluginRuntime.ActivePlugins.Select(static plugin => (object?)plugin.Instance) : []),
                new PluginPermissionServiceBridge());
            // What no sandboxed session reaches on this machine: the listener of the node, which its own key drives, and the page
            // of the phones, where a session could sign in as a phone and answer its own requests.
            var reserved = new NodeReservedPorts(() => Volatile.Read(ref created)?.PluginRuntime.ActivePlugins
                .Select(static plugin => plugin.Instance).OfType<CodeAlta.Plugin.Mobile.IMobileHostControl>().FirstOrDefault()?.ListeningPort);
            host = await CodeAltaHost.CreateAsync(CreateHostOptions(options, guard, modelsDev, pluginProviderTypes, pluginServices, reserved.Current), cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref created, host);
            var running = host;
            var activePluginProviderTypes = options.ConfigureModelProviders is null ? pluginProviderTypes : null;
            var providerConfiguration = new NodeAltaProviderConfiguration(host.ModelProviderRegistry);
            var alta = HeadlessAltaTools.Attach(host, CreateAltaOptions(profile) with
            {
                // `alta provider refresh`: the providers changed in config.toml start again before they are tested.
                ProviderConfiguration = providerConfiguration,
                // `alta plugin create|build|reload|refresh` for unrestricted sessions (sandboxed sessions remain restricted by context.RestrictPlugins).
                // OpenEditor and RequestReview stay null: a headless node has no window/code editor and no interactive OS biometric prompt.
                Plugins = options.StartPlugins
                    ? new AltaPluginWorkshop(running.PluginRuntime)
                    {
                        WouldInterrupt = package => Plugins.NodePlugins.WouldInterrupt(running, activePluginProviderTypes, package),
                    }
                    : null,
                // `alta llama`: the model servers of the machine; what a session starts tells it its end as a background job does.
                ModelServers = options.ModelHost is { } modelHost
                    ? new LocalAltaModelServers(modelHost, Environment.MachineName,
                        (session, prompt) => running.RuntimeService.DeliverHostPromptAsync(session, prompt, CodeAlta.Orchestration.Runtime.SessionRuntimeService.JobPromptKind))
                    : null,
            });
            pluginServices?.AltaBridge.SetDispatcher(alta.Dispatcher);
            pluginServices?.PermissionBridge.Attach(host.RuntimeService.Permissions);
            // The schedules fire on the node: those of its profile, and those its devices assigned to it, which it keeps.
            NodeAutomations? automations = null;
            if (options.RunAutomations)
            {
                automations = new NodeAutomations(host, options.Automations);
                automations.RunScriptsWith(alta.Dispatcher);
                automations.Start();
            }

            logger.Info($"CodeAlta Node started on {profile.StateRoot} (PID {Environment.ProcessId}).");
            return new NodeHost(options, guard, host, alta, modelsDev, toolEndpoints, logger, automations, activePluginProviderTypes)
            {
                ProviderConfiguration = providerConfiguration,
                ReservedPorts = reserved,
                PluginServices = pluginServices,
            };
        }
        catch
        {
            try
            {
                if (host is not null) await host.DisposeAsync().ConfigureAwait(false);
                if (toolEndpoints is not null) await toolEndpoints.DisposeAsync().ConfigureAwait(false);
                if (modelsDev is not null) await modelsDev.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                guard.Dispose();
            }

            throw;
        }
    }

    /// <summary>The composition of the host of a node, as CodeAlta TUI composes its own, without a window.</summary>
    internal static CodeAltaHostOptions CreateHostOptions(NodeHostOptions options, CodeAltaSingleInstanceGuard? guard,
        ModelsDevCatalogService modelsDev, PluginModelProviderTypes pluginProviderTypes, CodeAlta.Plugins.Abstractions.IPluginServices? pluginServices = null,
        Func<IReadOnlyCollection<int>>? reservedPorts = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(modelsDev);
        ArgumentNullException.ThrowIfNull(pluginProviderTypes);
        var profile = options.Profile;
        var catalog = new CatalogOptions { GlobalRoot = profile.GlobalRoot, StateRoot = profile.StateRoot };
        return new CodeAltaHostOptions
        {
            GlobalRoot = profile.GlobalRoot,
            StateRoot = profile.StateRoot,
            // The node owns its state root as CodeAlta TUI does: the scratchpad left by its last run is cleared.
            StartupScratchpadCleanup = new ScratchpadStartupCleanup(profile, guard),
            CurrentProjectPath = options.CurrentProjectPath ?? Environment.CurrentDirectory,
            DiscoveryScope = options.DiscoveryScope,
            BuiltInSkillRoot = options.BuiltInSkillRoot,
            IsHeadless = true,
            HasInteractiveUi = false,
            // A person writes in the sessions of a node from a desktop or a phone, which show what the node API and the Mobile
            // plugin carry: its sessions suggest the next prompt as those of a desktop do.
            ShowsPromptSuggestions = true,
            OwnsLogging = false,
            // Permissions: a node is installed to run agents, as CodeAlta Desktop runs them, with the permission mode of each
            // session; it is not a headless run of altacli, whose FullTrust grants every request whatever the mode:
            // - a session without a mode of its own runs in the mode of the machine (fleet/session-defaults.json), which
            //   bypasses permissions until its owner, or a device that manages it, chooses to ask first;
            // - a request a mode asks about stays pending in the runtime's permission service (RuntimeService.Permissions),
            //   where the node API answers it for a person;
            // - a policy of the organization narrows the mode of a session, and a session an agent of another machine
            //   starts has at most the mode of its parent (FleetNodeService);
            // - a session another session creates asks what its creator asks.
            FullTrust = false,
            EnableOwnedAsks = true,
            ReviewOwnedPermissionsPolicy = () => FleetSessionDefaults.AsksByDefault(catalog.FleetRoot),
            SessionPermissionModes = true,
            InheritPermissionModePolicy = static () => true,
            // The commands of a node have no `alta review` (CreateAltaOptions): a session that waited for a review before
            // it commits would wait for one nobody can ask for nor give.
            WithoutReviews = !AltaCommandRegistryOptions.Node.AllowsBuiltInRoot("review"),
            // Sandboxed by default where the sandbox can run: workspace and the hosts of git hosting.
            DefaultSandbox = options.SandboxByDefault ? FleetNodeSandbox.ProfileName : null,
            // A session works under the Git, GitHub and CLI identity of its space, as in CodeAlta Desktop.
            AppliesSpaceIdentities = true,
            // The sessions it runs are leased, so that the command line does not run them meanwhile; the sessions the
            // command line writes are listed and followed.
            SessionLeaseOwner = SessionLeaseOwner.NodeKind,
            FollowExternalSessions = true,
            // The plugins made for hosts without a user interface: the built-in ones below, and source plugins that
            // declare the command-line application or the node.
            StartPlugins = options.StartPlugins,
            PluginFrontend = PluginFrontends.Node,
            PluginServices = pluginServices,
            ReservedLocalPorts = reservedPorts,
            // Nobody sits at a node, and CodeAlta takes no part in a Claude sign-in: the person signs Claude Code in on the machine,
            // with Anthropic's own flow, as the account the node runs as.
            CliSignInHint = $"Sign it in on the machine itself, with Anthropic's own sign-in: in a terminal there as {Environment.UserName}, run altanode providers sign-in followed by the key of the provider",
            PluginBuiltIns = NodeBuiltInPlugins.For(catalog),
            ModelServerTransports = options.ModelServerTransports,
            RawArguments = [],
            ConfigureModelProviders = options.ConfigureModelProviders ?? (registry => ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(
                registry, new CodeAltaConfigStore(catalog), profile.GlobalRoot, modelsDev, pluginProviderTypes)),
            ConfigurePluginModelProviders = options.ConfigureModelProviders is not null ? null : (registry, runtime) =>
            {
                pluginProviderTypes.Attach(runtime.GetModelProviderTypes);
                pluginProviderTypes.RegisterOrReplace(registry, new CodeAltaConfigStore(catalog), profile.GlobalRoot, includeDisabled: false);
            },
            // The policy the organization of a Copilot account of this machine sets narrows every session; a test that gives
            // its own providers reads none.
            StartManagedPolicies = options.ConfigureModelProviders is not null ? null
                : state => CopilotManagedPolicySource.Start(state, profile.GlobalRoot, new CodeAltaConfigStore(catalog)),
        };
    }

    /// <summary>
    /// The agent tools of the sessions of a node, as CodeAlta CLI gives them, for a host that outlives their turns: the
    /// <c>alta</c> commands of <see cref="AltaCommandRegistryOptions.Node"/> (reminders and automations, no <c>ask</c> nor
    /// <c>review</c> until they reach people), and Code Mode as the configuration sets it, whose scripts keep their values
    /// and their source in the profile the node owns. Nobody answers the questions of a script.
    /// </summary>
    internal static HeadlessAltaToolsOptions CreateAltaOptions(CodeAltaInstanceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new HeadlessAltaToolsOptions
        {
            Registry = AltaCommandRegistryOptions.Node,
            KeepsScriptValues = true,
            ReadsSessionSpaces = true,
            OwnsReminders = true,
            KeepsPreviews = true,
        };
    }

    /// <summary>
    /// Stops the node: it accepts no more work, gives the sessions at work <see cref="NodeHostOptions.DrainLimit"/> to
    /// finish, disposes the host (which stops what still runs; an interrupted session is resumable), and releases the
    /// lock. Repeated calls share the first stop.
    /// </summary>
    /// <param name="drainCancellation">Ends the wait for running turns early (a second Ctrl+C): the host is disposed at once.</param>
    /// <returns>A task that completes once the lock is released.</returns>
    public Task StopAsync(CancellationToken drainCancellation)
    {
        lock (_gate)
        {
            return _stop ??= StopCoreAsync(drainCancellation);
        }
    }

    /// <summary>Stops the node as <see cref="StopAsync"/> does.</summary>
    /// <returns>A task that completes once the lock is released.</returns>
    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    private async Task StopCoreAsync(CancellationToken drainCancellation)
    {
        Volatile.Write(ref _acceptsWork, 0);
        try
        {
            // No reminder fires once the node stops: it starts no more work by itself.
            try
            {
                await _alta.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                _logger.Error(failure, "The reminders failed while they stopped.");
            }

            // Nor an automation: its schedules stop, and the runs under way are drained as the other sessions are.
            try
            {
                if (Automations is not null) await Automations.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                _logger.Error(failure, "The automations failed while they stopped.");
            }

            await DrainAsync(drainCancellation).ConfigureAwait(false);
            try
            {
                await DisposeHostAsync().WaitAsync(_options.ShutdownLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.Warn($"The host did not stop within {(int)_options.ShutdownLimit.TotalSeconds} s: the process ends what is left.");
            }
            catch (Exception failure)
            {
                _logger.Error(failure, "The host failed while it stopped.");
            }

            await _toolEndpoints.DisposeAsync().ConfigureAwait(false);
            await _modelsDev.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _guard.Dispose();
            _logger.Info("CodeAlta Node stopped.");
        }
    }

    private void PluginsChanged(object? sender, PluginRuntimeChangedEventArgs args)
    {
        lock (_pluginGate)
        {
            if (_pluginUpdates is { } previous) _pluginUpdates = ApplyPluginRuntimeChangesAsync(previous);
        }
    }

    private async Task DisposeHostAsync()
    {
        Host.PluginRuntime.Changed -= PluginsChanged;
        Task? pending;
        lock (_pluginGate)
        {
            pending = _pluginUpdates;
            _pluginUpdates = null;
        }
        if (pending is not null) await pending.ConfigureAwait(false);
        await Host.DisposeAsync().ConfigureAwait(false);
    }

    // The runtime raises Changed outside its change gate. Serialize the callbacks and drain them before disposal.
    private async Task ApplyPluginRuntimeChangesAsync(Task previous)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (PluginProviderTypes is { } types && types.Signature != types.RegisteredSignature)
            {
                if (types.GetStoppingProviders() is { Count: > 0 } stopping)
                    await Host.RuntimeService.AbortRunsOfProvidersAsync(stopping, CancellationToken.None).ConfigureAwait(false);
                types.ApplyPluginChanges(Host.ModelProviderRegistry, new CodeAltaConfigStore(Host.CatalogOptions), Host.CatalogOptions.GlobalRoot);
            }
        }
        catch (Exception exception)
        {
            _logger.Warn($"Plugin model providers could not be updated after a plugin change: {exception.Message}");
        }

        try
        {
            if (Host.Credentials is { } credentials)
                await credentials.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.Warn($"Credential vaults could not be refreshed after a plugin change: {exception.Message}");
        }
    }

    // Waits until no session is at work (a run in flight, a background job, a script), within the drain limit.
    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        var runtime = Host.RuntimeService;
        var atWork = runtime.CountSessionsAtWork();
        if (atWork == 0) return;
        _logger.Info($"Stopping: waiting up to {(int)_options.DrainLimit.TotalSeconds} s for {atWork} session(s) at work.");
        var elapsed = Stopwatch.StartNew();
        try
        {
            while (atWork > 0 && elapsed.Elapsed < _options.DrainLimit)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                atWork = runtime.CountSessionsAtWork();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (atWork > 0) _logger.Warn($"Stopping {atWork} session(s) still at work; they can be resumed.");
    }
}
