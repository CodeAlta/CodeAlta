using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugins;

/// <summary>
/// Describes one active plugin instance.
/// </summary>
public sealed partial class ActivePluginInstance : IAsyncDisposable
{
    private readonly PluginActivationLifetime _lifetime;
    private readonly PluginContributionRegistry _contributionRegistry;
    private readonly PluginRuntimeTaskService _taskService;
    private PluginBase? _instance;
    private PluginAssemblyLoadContext? _loadContext;

    internal ActivePluginInstance(
        PluginBase instance,
        PluginDescriptor descriptor,
        SourcePluginPackage? sourcePackage,
        PluginAssemblyLoadContext? loadContext,
        PluginRuntimeContext runtimeContext,
        IReadOnlyList<PluginContributionRegistration> contributions,
        PluginContributionRegistry contributionRegistry,
        PluginRuntimeTaskService taskService,
        PluginActivationLifetime lifetime)
    {
        _instance = instance;
        (ObservesAgentEvents, ObservesContentDeltas) = ReadEventObservation(instance);
        Hooks = ReadHooks(instance);
        Descriptor = descriptor;
        SourcePackage = sourcePackage;
        _loadContext = loadContext;
        RuntimeContext = runtimeContext;
        Contributions = contributions;
        _contributionRegistry = contributionRegistry;
        _taskService = taskService;
        _lifetime = lifetime;
        State = PluginRuntimeState.Active;
    }

    /// <summary>Gets the plugin instance while the activation is still holding it.</summary>
    public PluginBase? Instance => _instance;

    // Whether the plugin looks at agent events at all (it overrides OnAgentEventAsync), and at the deltas of streaming content:
    // a plugin that does not is not called for them.
    internal bool ObservesAgentEvents { get; }

    internal bool ObservesContentDeltas { get; }

    private static (bool Events, bool Deltas) ReadEventObservation(PluginBase instance)
    {
        try
        {
            var method = instance.GetType().GetMethod(
                nameof(PluginBase.OnAgentEventAsync),
                [typeof(PluginAgentEventContext), typeof(CancellationToken)]);
            var events = method is null || method.DeclaringType != typeof(PluginBase);
            return (events, events && instance.ObservesContentDeltas);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // What cannot be read is assumed: the plugin is given every event, as before.
            return (true, true);
        }
    }

    // The hooks the plugin overrides, read once: a plugin that does not hook tool calls is not called for each of them.
    internal PluginHookSettings Hooks { get; }

    private static PluginHookSettings ReadHooks(PluginBase instance)
    {
        var type = instance.GetType();
        bool Overrides(string name, Type contextType)
        {
            try
            {
                var method = type.GetMethod(name, [contextType, typeof(CancellationToken)]);
                return method is null || method.DeclaringType != typeof(PluginBase);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // What cannot be read is assumed: the plugin is called.
                return true;
            }
        }

        TimeSpan timeout;
        bool failClosed;
        try
        {
            timeout = instance.HookTimeout;
            failClosed = instance.ToolHooksFailClosed;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            (timeout, failClosed) = (PluginBase.DefaultHookTimeout, false);
        }

        return new PluginHookSettings(
            Overrides(nameof(PluginBase.OnToolCallAsync), typeof(PluginToolCallContext)),
            Overrides(nameof(PluginBase.OnToolResultAsync), typeof(PluginToolResultContext)),
            Overrides(nameof(PluginBase.OnAgentRunEndedAsync), typeof(PluginAgentRunEndedContext)),
            timeout < PluginHookSettings.MinimumTimeout ? PluginHookSettings.MinimumTimeout
                : timeout > PluginHookSettings.MaximumTimeout ? PluginHookSettings.MaximumTimeout : timeout,
            failClosed);
    }

    /// <summary>Gets the plugin descriptor.</summary>
    public PluginDescriptor Descriptor { get; }

    /// <summary>Gets the source plugin package for dynamic plugins, when available.</summary>
    public SourcePluginPackage? SourcePackage { get; }

    /// <summary>Gets the provenance the host assigned at activation.</summary>
    public PluginOrigin Origin => SourcePackage?.Origin ?? PluginOrigin.BuiltIn;

    /// <summary>Opaque identity of this activation, including plugins contributing only before-run hooks.</summary>
    public Guid OwnerToken { get; } = Guid.NewGuid();

    /// <summary>Gets the plugin load context for dynamic plugins while the activation is still holding it.</summary>
    public PluginAssemblyLoadContext? LoadContext => _loadContext;

    /// <summary>Gets the runtime context attached to the plugin.</summary>
    public PluginRuntimeContext RuntimeContext { get; }

    /// <summary>Gets the contribution registrations owned by this activation.</summary>
    public IReadOnlyList<PluginContributionRegistration> Contributions { get; private set; }

    /// <summary>Gets the current runtime state.</summary>
    public PluginRuntimeState State { get; private set; }

    internal CancellationToken LifetimeToken => _lifetime.Token;

    /// <summary>
    /// Deactivates the plugin instance and removes its contributions.
    /// </summary>
    /// <param name="timeout">Bounds only this caller's wait, never the retained original or dependency lifetime.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    /// <returns>Runtime diagnostics raised during deactivation.</returns>
    /// <exception cref="InvalidOperationException">The caller would join its own outstanding event attempt.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is invalid.</exception>
    /// <exception cref="OperationCanceledException">The caller's wait was cancelled.</exception>
    /// <exception cref="Exception">The retained prerequisite or deactivation failed; dependencies are retained.</exception>
    public ValueTask<IReadOnlyList<PluginRuntimeDiagnostic>> DeactivateAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => WaitDeactivationAsync(timeout, cancellationToken);

    private void VerifyUnload(List<PluginRuntimeDiagnostic> diagnostics)
    {
        var unloadReference = DetachLoadContext();
        if (unloadReference is null)
        {
            return;
        }

        var unloaded = PluginAssemblyLoader.VerifyUnload(unloadReference);
        State = unloaded ? PluginRuntimeState.Unloaded : PluginRuntimeState.Failed;
        if (!unloaded)
        {
            diagnostics.Add(PluginRuntimeDiagnostic.Warning(
                PluginRuntimeDiagnosticSource.Unload,
                "Plugin load context did not unload after bounded GC verification. The plugin may still hold references or active tasks.",
                SourcePackage?.PackageId,
                SourcePackage?.PackageDirectory));
        }
    }

    // Keep the last strong local out of the stack frame that forces GC. Assigning null in that
    // frame is not sufficient: the JIT may keep the local live through unload verification.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? DetachLoadContext()
    {
        var loadContext = _loadContext;
        _loadContext = null;
        return loadContext is null ? null : PluginAssemblyLoader.CreateUnloadWeakReference(loadContext);
    }

    private static async ValueTask DeactivatePluginInstanceAsync(PluginBase? instance, CancellationToken cancellationToken)
    {
        if (instance is null)
        {
            return;
        }

        await instance.OnDeactivatingAsync(cancellationToken).ConfigureAwait(false);
        await instance.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(DeactivateOriginalAsync());
}

/// <summary>
/// Describes plugin activation options.
/// </summary>
public sealed record PluginActivationOptions
{
    /// <summary>Gets the host's admission owner for session-affecting plugin tasks, or null for hosts without retention.</summary>
    public CodeAlta.Agent.ISessionRetentionAdmission? SessionRetentionAdmission { get; init; }

    /// <summary>Gets host information exposed to plugins.</summary>
    public required PluginHostInfo HostInfo { get; init; }

    /// <summary>Gets the instance's state root, or null if it is the user's data directory.</summary>
    internal string? InstanceStateRoot { get; init; }

    /// <summary>Gets the host services exposed to plugins.</summary>
    public IPluginServices? Services { get; init; }

    /// <summary>Gets the configuration layers and policy for settings when the host supplies no settings service.</summary>
    internal CodeAltaConfigOptions Config { get; init; } = CodeAltaConfigOptions.Default;

    /// <summary>Gets the current project, including a transient project not written to the catalog.</summary>
    internal PluginProjectContext? ProjectContext { get; init; }

    /// <summary>Gets the activation generation.</summary>
    public int ActivationGeneration { get; init; } = 1;

    /// <summary>Gets the application database the plugins get their tables from, or <see langword="null"/> for a host without one.</summary>
    public IApplicationDatabase? ApplicationDatabase { get; init; }

    /// <summary>Gets the masking the plugins tell the secrets they give out (<see cref="IPluginServices.Secrets"/>); null for that of the host services.</summary>
    public IPluginSecretService? Secrets { get; init; }

    /// <summary>Gets the explicitly composed built-in factory; source plugins retain type-based activation.</summary>
    internal Func<PluginBase>? BuiltInFactory { get; init; }

    /// <summary>
    /// Gets where the spaces of the plugins are read from, the global configuration; <see langword="null"/> puts every plugin in
    /// every space, as the host services say it.
    /// </summary>
    public Func<SpaceAssignments>? SpaceAssignments { get; init; }

    /// <summary>
    /// Gets what gives the folders a project inherits its setup from, by the folder of the project
    /// (<see cref="IPluginWorkspaceService.GetInheritedProjectRoots"/>); null when the host gives none.
    /// </summary>
    public Func<string, IReadOnlyList<string>>? InheritedProjectRoots { get; init; }
}

/// <summary>
/// Describes the result of plugin activation.
/// </summary>
public sealed record PluginActivationResult
{
    /// <summary>Gets the active plugin instance, when activation succeeded.</summary>
    public ActivePluginInstance? ActivePlugin { get; init; }

    /// <summary>Gets diagnostics raised during activation.</summary>
    public IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>Gets a value indicating whether activation succeeded.</summary>
    public bool Succeeded => ActivePlugin is not null && Diagnostics.All(static diagnostic => diagnostic.Severity < PluginDiagnosticSeverity.Error);
}

/// <summary>
/// Creates plugin instances, attaches runtime contexts, invokes lifecycle callbacks, and owns contribution cleanup.
/// </summary>
public sealed class PluginRuntimeActivator
{
    private readonly PluginContributionRegistry _contributionRegistry;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginRuntimeActivator"/> class.
    /// </summary>
    /// <param name="contributionRegistry">The contribution registry.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="contributionRegistry"/> is <see langword="null"/>.</exception>
    public PluginRuntimeActivator(PluginContributionRegistry contributionRegistry)
    {
        ArgumentNullException.ThrowIfNull(contributionRegistry);
        _contributionRegistry = contributionRegistry;
    }

    /// <summary>
    /// Activates a discovered plugin type.
    /// </summary>
    /// <param name="discoveredType">The discovered plugin type.</param>
    /// <param name="sourcePackage">The source package, when the plugin is dynamic.</param>
    /// <param name="loadContext">The load context, when the plugin is dynamic.</param>
    /// <param name="options">Activation options.</param>
    /// <param name="cancellationToken">A token to cancel activation.</param>
    /// <returns>The activation result.</returns>
    /// <exception cref="AgentDependencyRetentionException">Dependency release was not confirmed; the constructed activation and original failure graphs remain retained.</exception>
    public async ValueTask<PluginActivationResult> ActivateAsync(
        DiscoveredPluginType discoveredType,
        SourcePluginPackage? sourcePackage,
        PluginAssemblyLoadContext? loadContext,
        PluginActivationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(discoveredType);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.HostInfo);

        var diagnostics = new List<PluginRuntimeDiagnostic>();
        PluginBase? instance = null;
        Task? activationOriginal = null;
        // A failed callback's marker need not reference this activation. Keep every acquisition and
        // original explicitly; the retained result transfers this inventory to the startup owner.
        var dependencies = new List<object> { discoveredType, options, _contributionRegistry };
        if (sourcePackage is not null) dependencies.Add(sourcePackage);
        if (loadContext is not null) dependencies.Add(loadContext);
        try
        {
            instance = CreateInstance(options.BuiltInFactory, () => (PluginBase?)Activator.CreateInstance(discoveredType.Type));
            if (instance is null)
            {
                throw new InvalidOperationException($"Failed to instantiate plugin type '{discoveredType.Type.FullName}'.");
            }
            dependencies.Add(instance);

            if (instance.GetType() != discoveredType.Type)
            {
                throw new InvalidOperationException($"Plugin factory returned type '{instance.GetType().FullName}' instead of '{discoveredType.Type.FullName}'.");
            }

            var logger = LogManager.GetLogger($"CodeAlta.Plugin.{discoveredType.Descriptor.RuntimeKey}");
            dependencies.Add(logger);
            var lifetime = new PluginActivationLifetime(cancellationToken);
            dependencies.Add(lifetime);
            var taskService = new PluginRuntimeTaskService(lifetime.Token, options.SessionRetentionAdmission);
            dependencies.Add(taskService);
            var hostServices = options.Services ?? new NoopPluginServices(logger);
            dependencies.Add(hostServices);
            // A host that keeps no plugin data of its own gives each plugin a folder in the CodeAlta home.
            var state = hostServices.State is NoopPluginStateStore && !string.IsNullOrWhiteSpace(options.HostInfo.UserDataDirectory)
                ? new PluginFileStateStore(Path.Combine(options.HostInfo.UserDataDirectory, "plugin-data"),
                    discoveredType.Descriptor.RuntimeKey, sourcePackage?.Root.ProjectPath, hostServices,
                    string.IsNullOrWhiteSpace(options.InstanceStateRoot) ? null : Path.Combine(options.InstanceStateRoot, "plugin-data"))
                : null;
            if (state is not null) dependencies.Add(state);
            // The tables of this plugin: its key decides the prefix, so it finds them again after a restart.
            IPluginDatabase? database = options.ApplicationDatabase is { } applicationDatabase
                ? new PluginDatabase(applicationDatabase, discoveredType.Descriptor.RuntimeKey, lifetime.Token)
                : null;
            if (database is not null) dependencies.Add(database);
            // Settings are available without a frontend. Keep a supplied store (and its change notifications);
            // otherwise read the same profile and configuration layers as the rest of the host.
            var settings = hostServices.Settings;
            if (settings is NoopPluginSettingsService && !string.IsNullOrWhiteSpace(options.HostInfo.UserDataDirectory))
            {
                settings = CreateSettings(options.HostInfo.UserDataDirectory, options.Config, options.ProjectContext, sourcePackage?.Root);
            }
            var services = new PluginRuntimeServices(
                logger,
                discoveredType.Descriptor.RuntimeKey,
                sourcePackage?.Root.Scope ?? PluginScope.Global,
                sourcePackage?.Root.ProjectId,
                hostServices,
                taskService,
                state,
                database,
                PluginContributionRegistry.PluginIdOf(discoveredType.Descriptor.RuntimeKey, sourcePackage?.PackageId),
                options.SpaceAssignments,
                builtIn: sourcePackage is null,
                settings: settings)
            {
                SecretsOverride = options.Secrets,
                InheritedProjectRoots = options.InheritedProjectRoots,
            };
            dependencies.Add(services);
            var context = new PluginRuntimeContext
            {
                Plugin = discoveredType.Descriptor,
                Host = options.HostInfo,
                Logger = logger,
                Services = services,
                PackageDirectory = sourcePackage?.PackageDirectory ?? AppContext.BaseDirectory,
                Scope = sourcePackage?.Root.Scope ?? PluginScope.Global,
                ScopeProjectId = sourcePackage?.Root.ProjectId,
                ScopeProjectPath = sourcePackage?.Root.ProjectPath,
                LifetimeCancellationToken = lifetime.Token,
            };
            dependencies.Add(context);
            instance.AttachRuntimeContext(context);
            var initialization = activationOriginal = instance.InitializeAsync(cancellationToken).AsTask();
            dependencies.Add(initialization);
            try { await initialization.ConfigureAwait(false); }
            catch when (initialization.Exception is { } failure && PluginDependencyRetention.Contains(failure)) { throw failure; }
            var contributions = CollectContributions(discoveredType.Descriptor, context, instance, options.ActivationGeneration, diagnostics,
                PluginContributionRegistry.PluginIdOf(discoveredType.Descriptor.RuntimeKey, sourcePackage?.PackageId), sourcePackage?.Origin ?? PluginOrigin.BuiltIn);
            dependencies.Add(contributions);
            var original = activationOriginal = instance.OnActivatedAsync(cancellationToken).AsTask();
            dependencies.Add(original);
            try { await original.ConfigureAwait(false); }
            catch when (original.Exception is { } failure && PluginDependencyRetention.Contains(failure)) { throw failure; }
            var active = new ActivePluginInstance(
                instance,
                discoveredType.Descriptor,
                sourcePackage,
                loadContext,
                context,
                contributions,
                _contributionRegistry,
                taskService,
                lifetime);
            return new PluginActivationResult
            {
                ActivePlugin = active,
                Diagnostics = diagnostics,
            };
        }
        catch (Exception failure) when (PluginDependencyRetention.Contains(failure))
        {
            throw new AgentDependencyRetentionException(discoveredType.Descriptor.RuntimeKey, "plugin activation", [failure], dependencies.AsReadOnly());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (instance is not null)
            {
                Task? disposal = null;
                try
                {
                    disposal = instance.DisposeAsync().AsTask();
                    dependencies.Add(disposal);
                    await disposal.ConfigureAwait(false);
                }
                catch (Exception cleanup) when (PluginDependencyRetention.Contains(cleanup)
                    || disposal?.Exception is { } failures && PluginDependencyRetention.Contains(failures))
                {
                    throw new AgentDependencyRetentionException(discoveredType.Descriptor.RuntimeKey, "failed plugin activation disposal",
                        [activationOriginal?.Exception ?? ex, disposal?.Exception ?? cleanup], dependencies.AsReadOnly());
                }
                catch
                {
                }
            }

            _contributionRegistry.RemoveByPlugin(discoveredType.Descriptor.RuntimeKey);
            diagnostics.Add(PluginRuntimeDiagnostic.Error(
                PluginRuntimeDiagnosticSource.Activation,
                $"Plugin activation failed: {ex.Message}",
                sourcePackage?.PackageId,
                sourcePackage?.PackageDirectory,
                ex));
            return new PluginActivationResult { Diagnostics = diagnostics };
        }
    }

    // The resolver lives on in the runtime context. Keep it out of the activation closure, which holds the plugin Type.
    private static PluginSettingsStore CreateSettings(string home, CodeAltaConfigOptions config, PluginProjectContext? current, PluginRoot? root)
    {
        var catalog = new CatalogOptions { GlobalRoot = home, Config = config, ReadOnlyGlobalState = true };
        var projects = new ProjectCatalog(catalog);
        return new PluginSettingsStore(new CodeAltaConfigStore(catalog), projectId =>
        {
            // A source plugin of a project reads that folder even when it has no catalog id.
            if (root is { Scope: PluginScope.Project }) return root.ProjectPath;
            if (current is not null && string.Equals(current.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) return current.ProjectPath;
            return projects.GetByIdAsync(projectId).GetAwaiter().GetResult() is { Archived: false } project ? project.ProjectPath : null;
        });
    }

    // No retry or reflection fallback after a supplied factory returns null or throws (including cancellation).
    internal static PluginBase? CreateInstance(Func<PluginBase>? builtInFactory, Func<PluginBase?> createFromType)
        => builtInFactory is not null ? builtInFactory() : createFromType();

    private IReadOnlyList<PluginContributionRegistration> CollectContributions(
        PluginDescriptor descriptor,
        PluginRuntimeContext context,
        PluginBase instance,
        int activationGeneration,
        List<PluginRuntimeDiagnostic> diagnostics,
        string pluginId,
        PluginOrigin origin)
    {
        var registrations = new List<PluginContributionRegistration>();
        Add(PluginPoint.Startup, instance.GetStartupContributions());
        Add(PluginPoint.CommandLine, instance.GetCommandLineContributions().Cast<object>());
        Add(PluginPoint.Command, instance.GetCommands());
        Add(PluginPoint.AgentTool, instance.GetAgentTools());
        Add(PluginPoint.AltaCommand, instance.GetAltaCommands());
        Add(PluginPoint.SystemPrompt, instance.GetSystemPromptContributions());
        Add(PluginPoint.PromptProcessor, instance.GetPromptProcessors());
        Add(PluginPoint.InstructionProcessor, instance.GetInstructionProcessors());
        Add(PluginPoint.PromptEditor, instance.GetPromptEditorContributions());
        Add(PluginPoint.PromptPicker, instance.GetPromptPickers());
        Add(PluginPoint.Compaction, instance.GetCompactionContributions());
        Add(PluginPoint.Ui, PluginButtonValidation.Filter(descriptor, instance.GetUiContributions(), diagnostics));
        Add(PluginPoint.SessionEventProjection, instance.GetSessionEventProjections());
        Add(PluginPoint.Resource, instance.GetResources());
        Add(PluginPoint.Canvas, PluginCanvasValidation.Filter(descriptor, instance.GetCanvases(), diagnostics));
        Add(PluginPoint.LandingCard, PluginLandingCardValidation.Filter(descriptor, instance.GetLandingCards(), diagnostics));
        Add(PluginPoint.ModelProvider, PluginModelProviderValidation.Filter(descriptor, instance.GetModelProviders(), diagnostics));
        Add(PluginPoint.AutomationTrigger, PluginAutomationTriggerValidation.Filter(descriptor, instance.GetAutomationTriggers(), diagnostics));
        Add(PluginPoint.Script, PluginAutomationTriggerValidation.FilterScripts(descriptor, instance.GetScripts(), diagnostics));
        Add(PluginPoint.CredentialProvider, PluginCredentialProviderValidation.Filter(descriptor, context.Scope, instance.GetCredentialProviders(), diagnostics));
        Add(PluginPoint.ArtifactType, PluginArtifactValidation.FilterTypes(descriptor, instance.GetArtifactTypes(), diagnostics));
        Add(PluginPoint.ArtifactStore, PluginArtifactValidation.FilterStores(descriptor, instance.GetArtifactStores(), diagnostics));
        Add(PluginPoint.ArtifactExporter, PluginArtifactValidation.FilterExporters(descriptor, instance.GetArtifactExporters(), diagnostics));
        var settings = PluginSettingValidation.Filter(descriptor, context.Scope, instance.GetSettings(), diagnostics);
        // The plugin reads its settings from OnActivatedAsync on, before the host lists it among the running plugins.
        if (context.Services.Settings is PluginSettingsStore.PluginScopedSettings own) own.Declare(settings);
        Add(PluginPoint.Settings, settings);
        return registrations;

        void Add(PluginPoint point, IEnumerable<object> contributions)
        {
            registrations.AddRange(_contributionRegistry.Register(
                descriptor,
                context.Scope,
                context.ScopeProjectId,
                context.ScopeProjectPath,
                point,
                contributions,
                activationGeneration,
                pluginId,
                origin));
        }
    }
}

/// <summary>The hooks a plugin overrides, and how the host waits for them.</summary>
/// <param name="ToolCalls">Whether it overrides <see cref="PluginBase.OnToolCallAsync"/>.</param>
/// <param name="ToolResults">Whether it overrides <see cref="PluginBase.OnToolResultAsync"/>.</param>
/// <param name="RunEnded">Whether it overrides <see cref="PluginBase.OnAgentRunEndedAsync"/>.</param>
/// <param name="Timeout">How long a hook is waited for.</param>
/// <param name="FailClosed">Whether a tool call is blocked when its hook fails.</param>
internal sealed record PluginHookSettings(bool ToolCalls, bool ToolResults, bool RunEnded, TimeSpan Timeout, bool FailClosed)
{
    internal static readonly TimeSpan MinimumTimeout = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan MaximumTimeout = TimeSpan.FromMinutes(10);
}
