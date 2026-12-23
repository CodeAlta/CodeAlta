using System.Reflection;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

/// <summary>
/// Options used to start the CodeAlta plugin runtime.
/// </summary>
public sealed record PluginRuntimeManagerOptions
{
    /// <summary>Gets the explicit source-plugin authoring profile; defaults to Neutral.</summary>
    /// <remarks>Terminal hosts must opt in even on noninteractive or CLI paths. This does not select presentation capabilities.</remarks>
    public PluginAuthoringProfile AuthoringProfile { get; init; } = PluginAuthoringProfile.Neutral;

    /// <summary>Gets the global CodeAlta home directory.</summary>
    public required string GlobalRoot { get; init; }

    /// <summary>Gets the host's configuration layers and read policy for startup and subsequent changes.</summary>
    public CodeAltaConfigOptions Config { get; init; } = CodeAltaConfigOptions.Default;

    /// <summary>Whether this host may not publish or clean installations in the shared profile.</summary>
    public bool ReadOnlyGlobalState { get; init; }

    // Only the host chooses a credential context. The Git runner and admission override are test seams.
    internal ExternalPluginGit? GitOverride { get; init; }
    internal ExternalPluginGit CreateGit() => GitOverride ?? new(GlobalRoot, $"host-git-v1\0{Environment.MachineName}\0{Environment.UserDomainName}");
    internal Func<string, PluginSourceDeclaration, string?>? ApprovedGeneration { get; init; }

    /// <summary>Gets the current project descriptor, when project plugins are in scope.</summary>
    public PluginProjectContext? ProjectContext { get; init; }

    /// <summary>Gets a value indicating whether dynamic plugins are disabled for this process.</summary>
    public bool SafeMode { get; init; }

    /// <summary>Gets a value indicating whether the host is running without an interactive UI.</summary>
    public bool IsHeadless { get; init; }

    /// <summary>Gets a value indicating whether the host is the developer instance, which runs beside the normal one (see <see cref="PluginHostInfo.IsDeveloper"/>).</summary>
    public bool IsDeveloper { get; init; }

    /// <summary>
    /// Gets the CodeAlta application of the host; the default is <see cref="PluginFrontends.None"/>, a host
    /// without a user interface.
    /// </summary>
    /// <remarks>A plugin that does not support the application of the host is discovered but not started.</remarks>
    public PluginFrontends Frontend { get; init; }

    /// <summary>Gets the raw process arguments visible to startup contributions.</summary>
    public IReadOnlyList<string> RawArguments { get; init; } = [];

    /// <summary>Gets additional built-in plugins to activate before dynamic plugins.</summary>
    public IReadOnlyList<BuiltInPluginDefinition> BuiltIns { get; init; } = [];

    /// <summary>Gets host services exposed to activated plugins.</summary>
    public IPluginServices? Services { get; init; }

    /// <summary>Gets the host's admission owner for the original lifetime of session-affecting plugin tasks.</summary>
    /// <remarks>Null is for hosts without automatic retention. The original startup options are retained for reload.</remarks>
    public ISessionRetentionAdmission? SessionRetentionAdmission { get; init; }

    /// <summary>
    /// Gets the application database the plugins keep their tables in. It is borrowed: its owner disposes it after the
    /// runtime. When it is <see langword="null"/> and <see cref="StateRoot"/> is set, the runtime opens the database
    /// of that state root itself and disposes it with its own deactivation.
    /// </summary>
    public ApplicationDatabase? ApplicationDatabase { get; init; }

    /// <summary>
    /// Gets the instance's <see cref="CatalogOptions.StateRoot"/> for instance-scoped plugin files and, when
    /// <see cref="ApplicationDatabase"/> is not given, the database. A host that has neither gives its plugins no database.
    /// </summary>
    public string? StateRoot { get; init; }

    /// <summary>Gets the maximum number of source plugin builds that can run in parallel.</summary>
    public int MaxParallelBuilds { get; init; } = Math.Min(Environment.ProcessorCount, 4);

    /// <summary>Gets a value indicating whether interactive plugin build live output should wait for Enter after builds complete.</summary>
    public bool WaitForEnterAfterBuildLiveOutput { get; init; }

    /// <summary>Gets borrowed startup presentation; the default is silent even for nonheadless callers.</summary>
    /// <remarks>The runtime never disposes this port. Hosts must explicitly inject frontend feedback.</remarks>
    public IPluginStartupFeedback StartupFeedback { get; init; } = new SilentPluginStartupFeedback();
}

/// <summary>
/// Describes the result of starting the plugin runtime.
/// </summary>
public sealed record PluginRuntimeManagerStartResult
{
    /// <summary>Gets activated plugin instances.</summary>
    public IReadOnlyList<ActivePluginInstance> ActivePlugins { get; init; } = [];

    /// <summary>Gets build results produced for enabled source plugins.</summary>
    public IReadOnlyList<PluginBuildResult> BuildResults { get; init; } = [];

    /// <summary>Gets diagnostics raised during startup.</summary>
    public IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics { get; init; } = [];
}

/// <summary>
/// Reusable runtime manager that discovers, builds, loads, activates, adapts, and unloads plugins.
/// </summary>
public sealed partial class PluginRuntimeManager : IAsyncDisposable
{
    private readonly PluginContributionRegistry _registry = new();
    private readonly PluginRuntimeDiagnosticStore _diagnostics = new();
    private readonly List<ActivePluginInstance> _activePlugins = [];
    private readonly object _lock = new();
    private ApplicationDatabase? _ownedDatabase;
    private int _activationGeneration;
    private bool _disposed;

    /// <summary>Gets the contribution registry owned by the runtime.</summary>
    public PluginContributionRegistry Registry => _registry;

    /// <summary>
    /// Gets the masking the plugins of this runtime tell the secrets they give out (<see cref="CodeAlta.Plugins.Abstractions.IPluginServices.Secrets"/>):
    /// the host attaches its own to it once it runs.
    /// </summary>
    public PluginSecretSink Secrets { get; } = new();

    /// <summary>Gets the model provider types the running plugins contribute, in their registration order.</summary>
    /// <returns>The contributions.</returns>
    public IReadOnlyList<PluginModelProviderContribution> GetModelProviderTypes()
        => [.. _registry.GetSnapshot()
            .Where(static registration => registration.Origin.Allows(false) && registration.Handle.Point == PluginPoint.ModelProvider)
            .Select(static registration => registration.Contribution)
            .OfType<PluginModelProviderContribution>()];

    /// <summary>
    /// Gets the types of credential providers the running plugins contribute, in their registration order: only those of the
    /// built-in plugins and of the plugins of the user, never those of a plugin of a project.
    /// </summary>
    /// <returns>The contributions.</returns>
    public IReadOnlyList<PluginCredentialProviderContribution> GetCredentialProviderTypes()
        => [.. _registry.GetSnapshot()
            .Where(static registration => registration.Origin.Allows(false) && registration.Handle.Point == PluginPoint.CredentialProvider && registration.Scope == PluginScope.Global)
            .Select(static registration => registration.Contribution)
            .OfType<PluginCredentialProviderContribution>()];

    /// <summary>
    /// Gets the automation triggers the running plugins contribute, in their registration order: for a type that two plugins
    /// give, the first is the one used.
    /// </summary>
    /// <returns>The triggers with the plugin that gives each one.</returns>
    public IReadOnlyList<PluginAutomationTriggerRegistration> GetAutomationTriggers()
        => [.. _registry.GetSnapshot()
            .Where(static registration => registration.Handle.Point == PluginPoint.AutomationTrigger && registration.Contribution is PluginAutomationTriggerContribution)
            .Select(static registration => new PluginAutomationTriggerRegistration((PluginAutomationTriggerContribution)registration.Contribution,
                registration.PluginId ?? PluginContributionRegistry.PluginIdOf(registration.Handle.PluginRuntimeKey, null), registration.Scope, registration.ScopeProjectId))];

    /// <summary>Gets the types of artifact the running plugins bring, in their registration order: for an id that two plugins give, the first is the one used.</summary>
    /// <returns>The types with the plugin that brings each one.</returns>
    public IReadOnlyList<PluginArtifactRegistration<ArtifactTypeContribution>> GetArtifactTypes() => GetArtifactContributions<ArtifactTypeContribution>(PluginPoint.ArtifactType);

    /// <summary>Gets the stores of artifacts the running plugins bring, in their registration order.</summary>
    /// <returns>The stores with the plugin that brings each one.</returns>
    public IReadOnlyList<PluginArtifactRegistration<ArtifactStoreContribution>> GetArtifactStores() => GetArtifactContributions<ArtifactStoreContribution>(PluginPoint.ArtifactStore);

    /// <summary>Gets the formats the running plugins export artifacts to, in their registration order.</summary>
    /// <returns>The exporters with the plugin that brings each one.</returns>
    public IReadOnlyList<PluginArtifactRegistration<ArtifactExporterContribution>> GetArtifactExporters() => GetArtifactContributions<ArtifactExporterContribution>(PluginPoint.ArtifactExporter);

    private IReadOnlyList<PluginArtifactRegistration<T>> GetArtifactContributions<T>(PluginPoint point)
        where T : class
        => [.. _registry.GetSnapshot()
            .Where(registration => registration.Handle.Point == point && registration.Contribution is T)
            .Select(static registration => new PluginArtifactRegistration<T>((T)registration.Contribution,
                registration.PluginId ?? PluginContributionRegistry.PluginIdOf(registration.Handle.PluginRuntimeKey, null), registration.Scope, registration.ScopeProjectId,
                registration.ScopeProjectPath) { RuntimeKey = registration.Handle.PluginRuntimeKey })];

    /// <summary>Gets the scripts the running plugins give to the library, in their registration order, with the plugin of each.</summary>
    /// <returns>The scripts.</returns>
    public IReadOnlyList<(PluginScriptContribution Script, string PluginId)> GetScripts()
        => [.. GetOwnedScripts().Where(static entry => entry.Origin.Allows(false)).Select(static entry => (entry.Script, entry.PluginId))];

    /// <summary>Gets scripts with the host origin needed for session admission.</summary>
    public IReadOnlyList<(PluginScriptContribution Script, string PluginId, PluginOrigin Origin)> GetOwnedScripts()
        => [.. _registry.GetSnapshot()
            .Where(static registration => registration.Handle.Point == PluginPoint.Script && registration.Contribution is PluginScriptContribution)
            .Select(static registration => ((PluginScriptContribution)registration.Contribution,
                registration.PluginId ?? PluginContributionRegistry.PluginIdOf(registration.Handle.PluginRuntimeKey, null), registration.Origin))];

    /// <summary>
    /// Gets the model provider types one running plugin contributes: the id configuration names it by (the folder of
    /// a source package, the name of a plugin of the application).
    /// </summary>
    /// <param name="pluginId">The id of the plugin.</param>
    /// <returns>The contributions, in their registration order; none when the plugin does not run.</returns>
    /// <exception cref="ArgumentException"><paramref name="pluginId"/> is empty.</exception>
    public IReadOnlyList<PluginModelProviderContribution> GetModelProviderTypes(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return [.. _registry.GetSnapshot()
            .Where(registration => registration.Origin.Allows(false) && registration.Handle.Point == PluginPoint.ModelProvider
                && string.Equals(registration.PluginId ?? PluginContributionRegistry.PluginIdOf(registration.Handle.PluginRuntimeKey, null), pluginId, StringComparison.OrdinalIgnoreCase))
            .Select(static registration => registration.Contribution)
            .OfType<PluginModelProviderContribution>()];
    }

    /// <summary>
    /// Gets the services the host gave its plugins when it started the runtime, or null before the start
    /// and for a host that gave none. A host that starts its plugins before its user interface reads them
    /// back here to attach that interface later.
    /// </summary>
    public IPluginServices? HostServices { get; private set; }

    /// <summary>Gets the admission owner captured by the original admitted startup, or null before startup and for hosts without retention.</summary>
    /// <remarks>
    /// A host borrowing a prestarted runtime can compare this identity with its own admission owner before
    /// qualifying plugin tasks for retention. A rejected repeated start cannot replace it; reload retains it.
    /// The identity alone does not establish that the original startup has completed.
    /// </remarks>
    public ISessionRetentionAdmission? SessionRetentionAdmission
    {
        get { lock (_lock) return _options?.SessionRetentionAdmission; }
    }

    /// <summary>Gets whether the original admitted startup completed successfully.</summary>
    /// <remarks>An admission identity exposed during startup is not proof of this condition.</remarks>
    public bool IsStarted
    {
        get { lock (_lock) return _retainedStartup is null && _ownedStart is { Work.IsCompletedSuccessfully: true }; }
    }

    private (IDisposable? Protection, Exception Failure)? _retainedStartup;

    /// <summary>
    /// Gets the application database the plugins were given, or <see langword="null"/> before the start and for a
    /// host that gave none. A host that starts its plugins before the rest of its services shares this database with
    /// them: the list of sessions and the plugins use one file.
    /// </summary>
    public ApplicationDatabase? ApplicationDatabase { get; private set; }

    /// <summary>Gets the adapter service used by hosts to materialize contribution points.</summary>
    public PluginContributionAdapterService Adapter { get; }

    /// <summary>Initializes a new instance of the <see cref="PluginRuntimeManager"/> class.</summary>
    public PluginRuntimeManager()
    {
        Adapter = new PluginContributionAdapterService(_registry, _diagnostics);
    }

    /// <summary>Gets a snapshot of active plugins.</summary>
    public IReadOnlyList<ActivePluginInstance> ActivePlugins
    {
        get
        {
            lock (_lock)
            {
                return _activePlugins.ToArray();
            }
        }
    }

    /// <summary>Gets a snapshot of runtime diagnostics.</summary>
    public IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics => _diagnostics.GetSnapshot();

    /// <summary>
    /// Discovers enabled plugins, builds stale source plugins, loads assemblies, activates plugin types, and runs startup hooks.
    /// </summary>
    /// <remarks>Only the original admitted startup may publish host services or acquire its database.</remarks>
    /// <param name="options">Startup options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The startup result.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> or its startup feedback is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the authoring profile is invalid, before startup acquires resources.</exception>
    /// <exception cref="InvalidOperationException">Startup was already admitted, manager-wide event admission is closed, or session retirement refuses startup.</exception>
    public async ValueTask<PluginRuntimeManagerStartResult> StartAsync(
        PluginRuntimeManagerOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.StartupFeedback);
        PluginAuthoringPolicy.Validate(options.AuthoringProfile);
        ObjectDisposedException.ThrowIf(_disposed, this);

        PluginRuntimeManagerStartResult? result = null;
        await RunOwnedStartAsync(async () =>
        {
            IDisposable? protection = null;
            if (options.SessionRetentionAdmission is { } admission)
                protection = admission.TryProtectAll() ?? throw new InvalidOperationException("Session retirement prevents plugin startup.");
            try
            {
                HostServices = options.Services;
                if (options.ApplicationDatabase is { } applicationDatabase)
                {
                    ApplicationDatabase = applicationDatabase;
                }
                else if (!string.IsNullOrWhiteSpace(options.StateRoot))
                {
                    _ownedDatabase = ApplicationDatabase = ApplicationDatabase.Create(new CatalogOptions { GlobalRoot = options.GlobalRoot, StateRoot = options.StateRoot });
                }

                result = await StartOwnedCoreAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (PluginDependencyRetention.Contains(failure))
            {
                lock (_lock) _retainedStartup = (protection, failure);
                protection = null;
                throw;
            }
            finally { protection?.Dispose(); }
        }).ConfigureAwait(false);
        return result!;
    }

    private async Task<PluginRuntimeManagerStartResult> StartOwnedCoreAsync(PluginRuntimeManagerOptions options, CancellationToken cancellationToken)
    {
        var diagnostics = new List<PluginRuntimeDiagnostic>();
        var activePlugins = new List<ActivePluginInstance>();
        var buildResults = new List<PluginBuildResult>();
        var hostInfo = CreateHostInfo(options);
        lock (_lock)
        {
            _options = options;
            _hostInfo = hostInfo;
        }

        if (!options.SafeMode && !options.Config.ReadOnly && !options.ReadOnlyGlobalState) ExternalPluginGenerations.CollectDeferred(options.GlobalRoot);
        var inventory = ReadInventory(options);
        var configLoad = inventory.Config;
        diagnostics.AddRange(inventory.Diagnostics);
        if (!configLoad.Succeeded)
        {
            _diagnostics.AddRange(diagnostics);
            return new PluginRuntimeManagerStartResult
            {
                ActivePlugins = activePlugins,
                BuildResults = buildResults,
                Diagnostics = diagnostics,
            };
        }

        var globalConfig = configLoad.GlobalConfig!;
        var projectConfig = configLoad.ProjectConfig;
        var activator = new PluginRuntimeActivator(_registry);

        foreach (var builtIn in options.BuiltIns)
        {
            var enablement = new PluginRuntimeConfigResolver().ResolveBuiltInPlugin(builtIn, globalConfig, options.SafeMode);
            if (!enablement.Enabled)
            {
                diagnostics.Add(PluginRuntimeDiagnostic.Info(PluginRuntimeDiagnosticSource.Config, $"Built-in plugin '{builtIn.Id}' skipped: {enablement.Reason}", builtIn.Id));
                continue;
            }

            var discovered = new DiscoveredPluginType
            {
                Type = builtIn.ResolvePluginType(),
                Descriptor = builtIn.CreateDescriptor(),
            };
            if (CreateUnsupportedFrontendDiagnostic(discovered.Descriptor, options.Frontend, builtIn.Id, null) is { } unsupportedBuiltIn)
            {
                diagnostics.Add(unsupportedBuiltIn);
                continue;
            }

            var activation = await activator.ActivateAsync(
                    discovered,
                    sourcePackage: null,
                    loadContext: null,
                    new PluginActivationOptions { HostInfo = hostInfo, InstanceStateRoot = options.StateRoot, Services = options.Services, Config = options.Config, ProjectContext = options.ProjectContext, SessionRetentionAdmission = options.SessionRetentionAdmission, ActivationGeneration = ++_activationGeneration, BuiltInFactory = builtIn.Factory, ApplicationDatabase = ApplicationDatabase, SpaceAssignments = ReadSpaceAssignments, Secrets = Secrets, InheritedProjectRoots = InheritedRootsOfFolder },
                    cancellationToken)
                .ConfigureAwait(false);
            if (activation.ActivePlugin is not null)
            {
                OwnActivation(activation.ActivePlugin);
                activePlugins.Add(activation.ActivePlugin);
            }
            diagnostics.AddRange(activation.Diagnostics);
        }

        var plan = new PluginStartupPlanner().PlanSourceBuilds(inventory.Packages, globalConfig, projectConfig, options.SafeMode);
        diagnostics.AddRange(plan.Diagnostics);

        return await PluginStartupFeedbackRouting.RunAsync(
                plan.BuildRequests,
                options.StartupFeedback,
                CompleteStartupAsync,
                static (result, elapsed) => PluginStartupFeedbackReporter.BuildStartupSummary(
                    result.BuildResults,
                    result.ActivePlugins.Count(static plugin => plugin.SourcePackage is not null),
                    elapsed),
                options.IsHeadless,
                options.WaitForEnterAfterBuildLiveOutput,
                cancellationToken)
            .ConfigureAwait(false);

        async ValueTask<PluginRuntimeManagerStartResult> CompleteStartupAsync(IPluginStartupProgress? liveStatus, CancellationToken token)
        {
            await BuildAndActivateSourcePluginsAsync(liveStatus, token).ConfigureAwait(false);

            liveStatus?.MarkActivating();
            var startup = await Adapter.RunHostStartupAsync(activePlugins, options.RawArguments, CreateAdapterOptions(options), token).ConfigureAwait(false);
            diagnostics.AddRange(startup.Diagnostics);
            _diagnostics.AddRange(diagnostics);
            return new PluginRuntimeManagerStartResult
            {
                ActivePlugins = activePlugins,
                BuildResults = buildResults,
                Diagnostics = diagnostics,
            };
        }

        async ValueTask BuildAndActivateSourcePluginsAsync(IPluginStartupProgress? liveStatus, CancellationToken token)
        {
            if (plan.BuildRequests.Count == 0)
            {
                return;
            }

            liveStatus?.MarkPreparing();
            var generationOptions = CreateBuildFileOptions(options);
            var successfulRoots = new List<string>();
            foreach (var root in plan.BuildRequests.Select(static request => request.Package.Root).DistinctBy(static root => root.RootPath, StringComparer.OrdinalIgnoreCase))
            {
                if (root.Origin.Kind == PluginOriginKind.External)
                {
                    // Verify and generate under the generation's build lock, just before the build.
                    successfulRoots.Add(root.RootPath);
                    continue;
                }
                var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, generationOptions, token).ConfigureAwait(false);
                diagnostics.AddRange(generation.Diagnostics);
                if (generation.Succeeded) successfulRoots.Add(root.RootPath);
            }
            var admittedBuildRequests = PluginAuthoringPolicy.FilterBuildRequests(plan.BuildRequests, successfulRoots);

            liveStatus?.MarkBuilding();
            var cacheRoot = Path.Combine(options.GlobalRoot, "cache");
            var manifestStore = new PluginBuildManifestStore(cacheRoot, ResolveCodeAltaBuildIdentity(), ResolveSdkIdentity());
            var scheduler = new PluginBuildScheduler(new StartupBuilds(options, new PluginBuildService(manifestStore)), new PluginBuildSchedulerOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelBuilds) });
            void OnProgress(object? _, PluginBuildProgress progress)
            {
                liveStatus?.Report(progress);
            }

            if (liveStatus is not null)
            {
                scheduler.ProgressChanged += OnProgress;
            }

            try
            {
                buildResults.AddRange(await scheduler.BuildAsync(admittedBuildRequests, token).ConfigureAwait(false));
            }
            finally
            {
                if (liveStatus is not null)
                {
                    scheduler.ProgressChanged -= OnProgress;
                }
            }

            liveStatus?.MarkBuildsCompleted();
            liveStatus?.MarkActivating();
            foreach (var buildResult in buildResults)
            {
                RememberBuild(buildResult);
                diagnostics.AddRange(buildResult.RuntimeDiagnostics);
                if (!buildResult.Succeeded)
                {
                    continue;
                }

                var stamp = PluginBuildManifestStore.ComputeSourceStamp(buildResult.Package);
                activePlugins.AddRange(await LoadAndActivateAsync(options, hostInfo, buildResult, stamp, diagnostics, token).ConfigureAwait(false));
            }
        }
    }

    private sealed class StartupBuilds(PluginRuntimeManagerOptions options, PluginBuildService local) : IPluginBuildService
    {
        public ValueTask<PluginBuildResult> BuildAsync(PluginBuildRequest request, CancellationToken cancellationToken)
            => request.Package.Origin.Kind == PluginOriginKind.External
                ? BuildSourceAsync(options, request.Package, request.ForceRebuild, cancellationToken)
                : local.BuildAsync(request, cancellationToken);
    }

    /// <summary>Deactivates all active plugins and releases runtime-owned handles.</summary>
    /// <remarks>Permanently closes event/start admission. Cancellation bounds the caller's wait only.</remarks>
    /// <exception cref="InvalidOperationException">The caller would await its own startup/event attempt.</exception>
    public async ValueTask DeactivateAllAsync(CancellationToken cancellationToken = default)
    {
        await DeactivateManagerOriginalAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        ThrowIfAgentEventSelfJoin();
        lock (_lock) _disposed = true;
        return new(DeactivateManagerOriginalAsync());
    }

    private static PluginAdapterOperationOptions CreateAdapterOptions(PluginRuntimeManagerOptions options)
        => new()
        {
            ProjectId = options.ProjectContext?.ProjectId,
            ProjectPath = options.ProjectContext?.ProjectPath,
            HasInteractiveUi = !options.IsHeadless,
            ConfigurationPaths = [Path.Combine(options.GlobalRoot, "config.toml")],
            Environment = Environment.GetEnvironmentVariables()
                .Cast<System.Collections.DictionaryEntry>()
                .Where(static entry => entry.Key is string)
                .ToDictionary(static entry => (string)entry.Key, static entry => entry.Value?.ToString(), StringComparer.OrdinalIgnoreCase),
        };

    internal static IReadOnlyList<PluginRoot> BuildRoots(PluginRuntimeManagerOptions options)
        => GetDiscoveryRoots(options.GlobalRoot, options.ProjectContext);

    /// <summary>Gets the global, local and inherited plugin roots in discovery order, whether or not they exist.</summary>
    /// <param name="globalRoot">The global CodeAlta directory.</param>
    /// <param name="projectContext">The selected project and its inherited folders, or null for no project.</param>
    /// <returns>The roots, with each folder represented at most once.</returns>
    /// <exception cref="ArgumentException">The global root is blank.</exception>
    public static IReadOnlyList<PluginRoot> GetDiscoveryRoots(string globalRoot, PluginProjectContext? projectContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(globalRoot);
        var roots = new List<PluginRoot>
        {
            new() { RootPath = Path.Combine(globalRoot, "plugins"), Scope = PluginScope.Global, ProfileRoot = globalRoot },
        };
        // A host started in the folder that holds the global root (the home folder) has one plugin folder: its
        // packages are the global ones, and are not found a second time as those of the project.
        if (projectContext is not null && !SameDirectory(Path.Combine(projectContext.ProjectPath, ".alta", "plugins"), roots[0].RootPath))
        {
            roots.Add(new PluginRoot
            {
                RootPath = Path.Combine(projectContext.ProjectPath, ".alta", "plugins"),
                ProfileRoot = globalRoot,
                Scope = PluginScope.Project,
                ProjectId = projectContext.ProjectId,
                ProjectPath = projectContext.ProjectPath,
            });
        }

        // A sub-project started in its own folder: the plugins of the folders it inherits from (its repository) apply
        // to it, each scoped to its folder, the nearest first.
        foreach (var inherited in projectContext?.InheritedRoots ?? [])
        {
            if (string.IsNullOrWhiteSpace(inherited)) continue;
            var root = Path.Combine(inherited, ".alta", "plugins");
            if (roots.Any(known => SameDirectory(known.RootPath, root))) continue;
            roots.Add(new PluginRoot { RootPath = root, Scope = PluginScope.Project, ProjectPath = inherited, Inherited = true, ProfileRoot = globalRoot });
        }

        return roots;
    }

    /// <summary>
    /// Keeps packages in discovery order, dropping an inherited package if a nearer project package uses its id.
    /// A global package does not hide a project package.
    /// </summary>
    /// <exception cref="ArgumentNullException">The packages are null.</exception>
    public static SourcePluginPackage[] WithoutInheritedShadows(IEnumerable<SourcePluginPackage> packages)
    {
        ArgumentNullException.ThrowIfNull(packages);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<SourcePluginPackage>();
        foreach (var package in packages)
        {
            var known = !string.IsNullOrWhiteSpace(package.PackageId) && package.Root.Scope == PluginScope.Project && !seen.Add(package.PackageId);
            if (known && package.Root.Inherited) continue;
            kept.Add(package);
        }

        return [.. kept];
    }

    private static bool SameDirectory(string left, string right)
    {
        try
        {
            return PathComparer.Equals(PluginRuntimePathService.NormalizeDirectory(left), PluginRuntimePathService.NormalizeDirectory(right));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false; // A path that names no folder is the folder of nothing.
        }
    }

    // The spaces of the plugins as the adapter reads them when a plugin asks; none read puts every plugin in every space.
    private SpaceAssignments ReadSpaceAssignments() => Adapter.SpaceAssignments is { } read ? read() : SpaceAssignments.Empty;

    // The folders a project inherits its setup from, by its folder, as the host tells the adapter.
    private IReadOnlyList<string> InheritedRootsOfFolder(string projectPath) => Adapter.InheritedProjectRootsOfFolder is { } read ? read(projectPath) : [];

    private static PluginHostInfo CreateHostInfo(PluginRuntimeManagerOptions options)
        => new()
        {
            ApplicationName = "CodeAlta",
            Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0",
            HostApiVersion = PluginAuthoringPolicy.HostApiVersion,
            UserDataDirectory = options.GlobalRoot,
            IsHeadless = options.IsHeadless,
            HasInteractiveUi = !options.IsHeadless,
            IsDeveloper = options.IsDeveloper,
            Frontend = options.Frontend,
        };

    /// <summary>The metadata key of the diagnostic for a plugin that does not support the application of the host.</summary>
    public const string UnsupportedFrontendMetadataKey = "UnsupportedFrontend";

    // A plugin that does not support this application is not an error: it is simply not started here.
    internal static PluginRuntimeDiagnostic? CreateUnsupportedFrontendDiagnostic(PluginDescriptor descriptor, PluginFrontends host, string? packageId, string? path)
    {
        if (descriptor.Frontends.Supports(host)) return null;
        return PluginRuntimeDiagnostic.Info(
            PluginRuntimeDiagnosticSource.Activation,
            $"Plugin '{descriptor.DisplayName ?? descriptor.RuntimeKey}' was not started: it does not support the {host.ToDisplayName()}.",
            packageId,
            path) with
        {
            RuntimeKey = descriptor.RuntimeKey,
            Metadata = new Dictionary<string, string> { [UnsupportedFrontendMetadataKey] = host.ToString() },
        };
    }

    private static string ResolveCodeAltaBuildIdentity()
        => typeof(PluginRuntimeManager).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    private static string ResolveSdkIdentity()
        => Environment.Version.ToString();

    private static string ResolveGlobalJsonContent()
    {
        foreach (var path in EnumerateAncestorFiles(AppContext.BaseDirectory, "global.json"))
        {
            return File.ReadAllText(path);
        }

        return """
{
    "sdk": {
        "version": "11.0.100",
        "rollForward": "latestMinor",
        "allowPrerelease": false
    }
}
""";
    }

    private static IReadOnlyList<PluginPackageVersion> ResolvePackageVersions()
    {
        foreach (var path in EnumerateAncestorFiles(AppContext.BaseDirectory, "Directory.Packages.props"))
        {
            return PluginPackageVersionProvider.ExtractPluginPackageVersionsFromFile(path);
        }

        return ResolveInstalledPackageVersions(AppContext.BaseDirectory);
    }

    /// <summary>
    /// Reads the versions of the shared authoring packages from the assemblies installed beside the host, so
    /// that a source plugin of an installed application compiles against the versions it will run with.
    /// </summary>
    /// <param name="hostFolder">The folder that contains the host assemblies.</param>
    /// <returns>One version per shared package whose assembly is present and carries a product version.</returns>
    internal static IReadOnlyList<PluginPackageVersion> ResolveInstalledPackageVersions(string hostFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostFolder);
        var versions = new List<PluginPackageVersion>();
        foreach (var package in PluginRootBuildFileGenerator.DefaultSharedPackageNames)
        {
            var path = Path.Combine(hostFolder, package + ".dll");
            if (!File.Exists(path)) continue;
            // "3.10.0+0123abc": the package version, then the build metadata.
            var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
            var version = product?.Split('+', 2)[0].Trim();
            if (!string.IsNullOrEmpty(version) && char.IsAsciiDigit(version[0])) versions.Add(new PluginPackageVersion { Include = package, Version = version });
        }

        return versions;
    }

    private static IEnumerable<string> EnumerateAncestorFiles(string startDirectory, string fileName)
    {
        var directory = new DirectoryInfo(startDirectory);
        while (directory is not null)
        {
            var path = Path.Combine(directory.FullName, fileName);
            if (File.Exists(path))
            {
                yield return path;
            }

            path = Path.Combine(directory.FullName, "src", fileName);
            if (File.Exists(path))
            {
                yield return path;
            }

            directory = directory.Parent;
        }
    }
}
