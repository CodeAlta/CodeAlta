using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Hosting;

/// <summary>
/// The model provider types the running plugins contribute (<see cref="PluginModelProviderContribution"/>), and the
/// registration of the providers of the configuration that have one of them as their type.
/// </summary>
/// <remarks>
/// The host attaches the source of the contributions once its plugins started; until then, and when no plugin
/// contributes a type, no provider is registered through a plugin. A provider of a type no running plugin
/// contributes stays in the configuration, set aside as one of a newer version is.
/// </remarks>
public sealed class PluginModelProviderTypes
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.RawApi");

    private readonly IHarnessToolEndpoints _toolEndpoints;
    private readonly Lock _gate = new();
    private ModelsDevCatalogService? _modelCatalog;
    private Func<IReadOnlyList<PluginModelProviderContribution>> _source = static () => [];
    // The contribution each provider was last registered with, by the key of the provider.
    private Dictionary<string, PluginModelProviderContribution> _registered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginModelProviderTypes"/> class.
    /// </summary>
    /// <param name="toolEndpoints">Serves the tools of sessions to the providers that ask for an MCP endpoint.</param>
    /// <exception cref="ArgumentNullException"><paramref name="toolEndpoints"/> is <see langword="null"/>.</exception>
    public PluginModelProviderTypes(IHarnessToolEndpoints toolEndpoints)
    {
        _toolEndpoints = toolEndpoints ?? throw new ArgumentNullException(nameof(toolEndpoints));
    }

    /// <summary>
    /// Gets or sets the catalog of models.dev that describes the models of the providers of plugins
    /// (<see cref="PluginModelProviderContext.ModelCatalog"/>), or <see langword="null"/> for none. It is read when a
    /// model is described, so it can be set after the providers were registered.
    /// </summary>
    public ModelsDevCatalogService? ModelCatalog
    {
        get => Volatile.Read(ref _modelCatalog);
        set => Volatile.Write(ref _modelCatalog, value);
    }

    /// <summary>Gets the provider types the running plugins contribute now.</summary>
    public IReadOnlyList<PluginModelProviderContribution> Types => Volatile.Read(ref _source)();

    /// <summary>
    /// Gets a value that changes when the contributed types change: another type, or the same type from a plugin that
    /// was started again.
    /// </summary>
    public string Signature
        => string.Join('\u001f', Types.Select(static type => $"{type.ProviderType}:{RuntimeHelpers.GetHashCode(type)}"));

    /// <summary>
    /// Gets the <see cref="Signature"/> of the types when their providers were last registered
    /// (<see cref="RegisterOrReplace"/>), or <see langword="null"/> before.
    /// </summary>
    public string? RegisteredSignature { get; private set; }

    /// <summary>Attaches the source of the contributions: the host calls it once its plugins started.</summary>
    /// <param name="source">Returns the contributions of the running plugins.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    public void Attach(Func<IReadOnlyList<PluginModelProviderContribution>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Volatile.Write(ref _source, source);
    }

    /// <summary>
    /// Returns the keys of the registered providers whose type is given by one of some contributions: the providers of
    /// a plugin, which stop when it stops.
    /// </summary>
    /// <param name="contributions">The contributions of the plugin.</param>
    /// <returns>The keys, in no particular order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="contributions"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<string> GetProvidersOf(IEnumerable<PluginModelProviderContribution> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);
        var owners = contributions.ToHashSet(ReferenceEqualityComparer.Instance);
        lock (_gate)
        {
            return [.. _registered.Where(pair => owners.Contains(pair.Value)).Select(static pair => pair.Key)];
        }
    }

    /// <summary>
    /// Returns the keys of the registered providers that the next <see cref="RegisterOrReplace"/> replaces or takes
    /// away: their type is given by no running plugin any more, or by another contribution (the plugin was built
    /// again). Their runtimes end with that registration, the running turns of their sessions with them.
    /// </summary>
    /// <returns>The keys, in no particular order.</returns>
    public IReadOnlyList<string> GetStoppingProviders()
    {
        var types = Types;
        lock (_gate)
        {
            return [.. _registered.Where(pair => !types.Any(type => ReferenceEquals(type, pair.Value))).Select(static pair => pair.Key)];
        }
    }

    /// <summary>Returns the contribution of a type, or <see langword="null"/> when no running plugin contributes it.</summary>
    /// <param name="providerType">The type.</param>
    public PluginModelProviderContribution? Find(string? providerType)
        => string.IsNullOrWhiteSpace(providerType)
            ? null
            : Types.FirstOrDefault(type => string.Equals(type.ProviderType, providerType.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Creates the settings of a provider of the configuration, as a plugin is given them.</summary>
    /// <param name="provider">The provider.</param>
    /// <param name="defaultProviderKey">The key of the default provider of the configuration, or <see langword="null"/>.</param>
    /// <returns>The settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    public static PluginProviderSettings CreateSettings(CodeAltaExternalProvider provider, string? defaultProviderKey)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new PluginProviderSettings(provider.ProviderKey, provider.ProviderType, provider.Values)
        {
            IsDefault = string.Equals(provider.ProviderKey, defaultProviderKey, StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Tries to compose the descriptor of a provider of a contributed type and its lazy runtime factory, without
    /// registering or invoking it.
    /// </summary>
    /// <param name="settings">The settings of the provider.</param>
    /// <param name="stateRootPath">The state folder of the application.</param>
    /// <param name="descriptor">The descriptor, or null when the provider is skipped.</param>
    /// <param name="createRuntime">The factory, or null when the provider is skipped.</param>
    /// <returns>Whether a running plugin contributes the type and accepts the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is empty.</exception>
    public bool TryCreateProviderRegistration(
        PluginProviderSettings settings,
        string stateRootPath,
        out ModelProviderDescriptor descriptor,
        out Func<IModelProviderRuntime> createRuntime)
        => TryCreateProviderRegistration(settings, stateRootPath, null, out descriptor, out createRuntime);

    /// <summary>
    /// Tries to compose the descriptor of a provider of a contributed type and its lazy runtime factory, without
    /// registering or invoking it. The runtime is given the values of the references of the tables of the settings (its
    /// environment: <c>${secret:NAME}</c>, <c>${var:NAME}</c>, <c>${env:NAME}</c>); a reference that is not set leaves the provider out.
    /// </summary>
    /// <param name="settings">The settings of the provider.</param>
    /// <param name="stateRootPath">The state folder of the application, whose store holds the secrets of the machine.</param>
    /// <param name="secretIssued">Told each secret read for the runtime, before the runtime gets it (the masking of the host); null for none.</param>
    /// <param name="descriptor">The descriptor, or null when the provider is skipped.</param>
    /// <param name="createRuntime">The factory, or null when the provider is skipped.</param>
    /// <returns>Whether a running plugin contributes the type and accepts the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is empty.</exception>
    public bool TryCreateProviderRegistration(
        PluginProviderSettings settings,
        string stateRootPath,
        Action<string>? secretIssued,
        out ModelProviderDescriptor descriptor,
        out Func<IModelProviderRuntime> createRuntime)
        => TryCreateProviderRegistration(settings, stateRootPath, secretIssued, null, out descriptor, out createRuntime);

    /// <summary>
    /// Tries to compose the descriptor of a provider of a contributed type and its lazy runtime factory, as
    /// <see cref="TryCreateProviderRegistration(PluginProviderSettings, string, Action{string}?, out ModelProviderDescriptor, out Func{IModelProviderRuntime})"/>
    /// does, with the secrets kept in vaults the host holds.
    /// </summary>
    /// <param name="settings">The settings of the provider.</param>
    /// <param name="stateRootPath">The state folder of the application, whose store holds the secrets of the machine.</param>
    /// <param name="secretIssued">Told each secret read for the runtime, before the runtime gets it; null for none.</param>
    /// <param name="boundSecrets">The secrets kept in vaults the host holds; null for a host without them.</param>
    /// <param name="descriptor">The descriptor, or null when the provider is skipped.</param>
    /// <param name="createRuntime">The factory, or null when the provider is skipped.</param>
    /// <returns>Whether a running plugin contributes the type and accepts the settings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is empty.</exception>
    public bool TryCreateProviderRegistration(
        PluginProviderSettings settings,
        string stateRootPath,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        out ModelProviderDescriptor descriptor,
        out Func<IModelProviderRuntime> createRuntime)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        descriptor = null!;
        createRuntime = null!;
        if (Find(settings.ProviderType) is not { } contribution)
        {
            return false;
        }

        IReadOnlyList<string> problems;
        try
        {
            problems = contribution.Validate?.Invoke(settings) ?? [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems = [ex.Message];
        }

        if (problems.Count > 0)
        {
            Logger.Warn($"Skipped model provider key={settings.ProviderKey} type={settings.ProviderType}: {string.Join(" ", problems)}");
            return false;
        }

        if (ResolveReferences(settings, stateRootPath, secretIssued, boundSecrets, out var problem) is not { } resolved)
        {
            Logger.Warn($"Skipped model provider key={settings.ProviderKey} type={settings.ProviderType}: {problem ?? "a reference of its settings is not set."}");
            return false;
        }

        var created = CreateDescriptor(contribution, settings);
        descriptor = created;
        var endpoints = _toolEndpoints;
        createRuntime = () => contribution.CreateRuntime(new PluginModelProviderContext(resolved, created, stateRootPath, endpoints)
        {
            Logger = LogManager.GetLogger($"CodeAlta.Provider.{settings.ProviderType}"),
            ModelCatalog = new HostModelCatalog(this),
        });
        return true;
    }

    /// <summary>
    /// Registers or replaces the providers of the global configuration whose type a running plugin contributes.
    /// </summary>
    /// <param name="registry">The registry to update.</param>
    /// <param name="store">The configuration store.</param>
    /// <param name="stateRootPath">The state folder of the application.</param>
    /// <param name="includeDisabled">Whether to register the providers that are turned off, as such.</param>
    /// <returns>The descriptors registered, in the order of the configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> or <paramref name="store"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is empty.</exception>
    public IReadOnlyList<ModelProviderDescriptor> RegisterOrReplace(
        ModelProviderRegistry registry,
        CodeAltaConfigStore store,
        string stateRootPath,
        bool includeDisabled)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        RegisteredSignature = Signature;
        var owners = new Dictionary<string, PluginModelProviderContribution>(StringComparer.OrdinalIgnoreCase);
        if (Types.Count == 0)
        {
            lock (_gate) _registered = owners;
            return [];
        }

        var defaultProvider = store.GetEffectiveDefaultProvider();
        var registered = new List<ModelProviderDescriptor>();
        foreach (var provider in store.LoadGlobalExternalProviders())
        {
            var settings = CreateSettings(provider, defaultProvider);
            if (!includeDisabled && !settings.IsEnabled)
            {
                continue;
            }

            if (TryCreateProviderRegistration(settings, stateRootPath, registry.SecretIssued, registry.BoundSecrets, out var descriptor, out var createRuntime))
            {
                registry.RegisterOrReplace(descriptor, createRuntime);
                registered.Add(descriptor);
                owners[descriptor.ProviderId.Value] = Find(settings.ProviderType)!;
            }
            else if (RegisterWaiting(registry, settings) is { } waiting)
            {
                owners[waiting.ProviderId.Value] = Find(settings.ProviderType)!;
            }
        }

        lock (_gate) _registered = owners;
        return registered;
    }

    /// <summary>Registers a configured provider and records its owning plugin for live stop and reload checks.</summary>
    /// <param name="registry">The registry to update.</param>
    /// <param name="settings">The settings of the provider.</param>
    /// <param name="stateRootPath">The state folder of the application.</param>
    /// <returns>The provider descriptor, or null when the provider cannot be registered.</returns>
    /// <exception cref="ArgumentNullException">The registry or settings are null.</exception>
    /// <exception cref="ArgumentException">The state folder is empty.</exception>
    /// <exception cref="InvalidOperationException">A model preparation still owns the provider runtime.</exception>
    public ModelProviderDescriptor? RegisterProvider(ModelProviderRegistry registry, PluginProviderSettings settings, string stateRootPath)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        if (Find(settings.ProviderType) is not { } contribution ||
            !TryCreateProviderRegistration(settings, stateRootPath, registry.SecretIssued, registry.BoundSecrets, out var descriptor, out var createRuntime))
            return null;

        registry.RegisterOrReplace(descriptor, createRuntime);
        lock (_gate) _registered[descriptor.ProviderId.Value] = contribution;
        return descriptor;
    }

    /// <summary>Removes providers of retired plugins and adds newly available providers without replacing unrelated runtimes.</summary>
    /// <param name="registry">The registry previously populated by this instance.</param>
    /// <param name="store">The configuration store.</param>
    /// <param name="stateRootPath">The state folder of the application.</param>
    /// <exception cref="ArgumentNullException">The registry or store is null.</exception>
    /// <exception cref="ArgumentException">The state folder is empty.</exception>
    /// <exception cref="InvalidOperationException">A model preparation still owns the provider runtime.</exception>
    public void ApplyPluginChanges(ModelProviderRegistry registry, CodeAltaConfigStore store, string stateRootPath)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        var signature = Signature;
        foreach (var key in GetStoppingProviders())
        {
            registry.Unregister(new ModelProviderId(key));
            lock (_gate) _registered.Remove(key);
        }

        RegisterMissing(registry, store, stateRootPath, static _ => true, registerWaiting: true);
        RegisteredSignature = signature;
    }

    /// <summary>
    /// Registers the providers of the global configuration whose type a running plugin contributes, that are turned on, not
    /// registered, and kept by a filter: those left out when a secret they name could not be given, once it can. A provider
    /// already registered is left as it is, so that no runtime in use is replaced.
    /// </summary>
    /// <param name="registry">The registry to update.</param>
    /// <param name="store">The configuration store.</param>
    /// <param name="stateRootPath">The state folder of the application.</param>
    /// <param name="include">Whether to try a provider, by its settings.</param>
    /// <returns>The descriptors registered, in the order of the configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/>, <paramref name="store"/> or <paramref name="include"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is empty.</exception>
    public IReadOnlyList<ModelProviderDescriptor> RegisterMissing(
        ModelProviderRegistry registry,
        CodeAltaConfigStore store,
        string stateRootPath,
        Func<PluginProviderSettings, bool> include)
        => RegisterMissing(registry, store, stateRootPath, include, registerWaiting: false);

    private IReadOnlyList<ModelProviderDescriptor> RegisterMissing(ModelProviderRegistry registry, CodeAltaConfigStore store,
        string stateRootPath, Func<PluginProviderSettings, bool> include, bool registerWaiting)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        ArgumentNullException.ThrowIfNull(include);
        if (Types.Count == 0) return [];
        // A provider registered waiting for its secrets is registered again: only a provider that runs is left as it is.
        var running = registry.ListProviders(includeDisabled: true).Where(static descriptor => descriptor.WaitsFor is null)
            .Select(static descriptor => descriptor.ProviderId.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaultProvider = store.GetEffectiveDefaultProvider();
        var registered = new List<ModelProviderDescriptor>();
        foreach (var provider in store.LoadGlobalExternalProviders())
        {
            if (running.Contains(provider.ProviderKey) || Find(provider.ProviderType) is not { } contribution) continue;
            var settings = CreateSettings(provider, defaultProvider);
            if (!settings.IsEnabled || !include(settings)) continue;
            if (RegisterProvider(registry, settings, stateRootPath) is { } descriptor)
                registered.Add(descriptor);
            else if (registerWaiting && RegisterWaiting(registry, settings) is { } waiting)
            {
                lock (_gate) _registered[waiting.ProviderId.Value] = contribution;
            }
        }

        return registered;
    }

    // The settings a runtime is given: the texts of the tables of the section (the environment of an agent) with the values of their
    // references, each secret told to the masking first; the settings themselves when nothing refers; null with what is not set.
    // A provider left out because a secret of its settings is kept in a vault that cannot give it now (locked, waiting for a
    // confirmation) is registered waiting, with the descriptor it would have: a run of it asks for the secret, and the host
    // registers the provider again once the secret can be given. Without a waiter, or for any other reason, it stays left out.
    private ModelProviderDescriptor? RegisterWaiting(ModelProviderRegistry registry, PluginProviderSettings settings)
    {
        if (registry.SecretWaiter is not { } waiter || Find(settings.ProviderType) is not { } contribution) return null;
        var names = SecretNamesOf(settings);
        if (names.Count == 0) return null;
        var use = $"provider {settings.ProviderKey}";
        if (waiter.WaitsFor(names, use) is not { } waitsFor) return null;
        try
        {
            if (contribution.Validate?.Invoke(settings) is { Count: > 0 }) return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        var descriptor = CreateDescriptor(contribution, settings) with { WaitsFor = $"The provider {settings.ProviderKey} waits: {waitsFor}" };
        registry.RegisterWaiting(descriptor, cancellationToken => waiter.WaitAsync(names, use, cancellationToken));
        Logger.Info($"Registered model provider key={settings.ProviderKey} type={settings.ProviderType} waiting for its secrets");
        return descriptor;
    }

    // The secrets the tables of the settings of a provider name (${secret:NAME}), such as the variables of its program.
    internal static IReadOnlyList<string> SecretNamesOf(PluginProviderSettings settings)
    {
        var names = new List<string>();
        foreach (var value in settings.Values.Values)
        {
            if (value is not IReadOnlyDictionary<string, object?> table) continue;
            foreach (var item in table.Values)
            {
                if (item is not string text) continue;
                foreach (var reference in CodeAlta.Catalog.Secrets.SecretReferences.Find(text))
                    if (reference.Kind == CodeAlta.Catalog.Secrets.SecretReferenceKind.Secret && !names.Contains(reference.Name, StringComparer.OrdinalIgnoreCase)) names.Add(reference.Name);
            }
        }

        return names;
    }

    /// <summary>
    /// Resolves <c>${secret:NAME}</c>, <c>${var:NAME}</c> and <c>${env:NAME}</c> references in the map settings of a
    /// plugin provider (such as its <c>env</c>), telling <paramref name="secretIssued"/> before returning them.
    /// Returns <see langword="null"/> and sets <paramref name="problem"/> when a referenced value is missing.
    /// </summary>
    public static PluginProviderSettings? ResolveSettings(
        PluginProviderSettings settings,
        string stateRootPath,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        out string? problem)
        => ResolveSettings(settings, stateRootPath, secretIssued, boundSecrets, valueResolved: null, out problem);

    /// <summary>
    /// Resolves <c>${secret:NAME}</c>, <c>${var:NAME}</c> and <c>${env:NAME}</c> references in the map settings of a
    /// plugin provider (such as its <c>env</c>), telling <paramref name="secretIssued"/> for each secret and
    /// <paramref name="valueResolved"/> for every substituted reference value (captured in the single resolution pass).
    /// Returns <see langword="null"/> and sets <paramref name="problem"/> when a referenced value is missing.
    /// </summary>
    public static PluginProviderSettings? ResolveSettings(
        PluginProviderSettings settings,
        string stateRootPath,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        Action<string>? valueResolved,
        out string? problem)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        return ResolveReferences(settings, stateRootPath, secretIssued, boundSecrets, valueResolved, out problem);
    }

    private static PluginProviderSettings? ResolveReferences(PluginProviderSettings settings, string stateRootPath, Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets, out string? problem)
        => ResolveReferences(settings, stateRootPath, secretIssued, boundSecrets, valueResolved: null, out problem);

    private static PluginProviderSettings? ResolveReferences(PluginProviderSettings settings, string stateRootPath, Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets, Action<string>? valueResolved, out string? problem)
    {
        problem = null;
        Dictionary<string, object?>? values = null;
        CodeAlta.Catalog.Secrets.SecretReferenceResolver? resolver = null;
        foreach (var (key, value) in settings.Values)
        {
            if (value is not IReadOnlyDictionary<string, object?> table || !table.Values.Any(static item => item is string text && text.Contains("${", StringComparison.Ordinal))) continue;
            resolver ??= CodeAlta.Catalog.Secrets.SecretReferenceResolver.ForMachine(stateRootPath, secretIssued, boundSecrets, $"provider {settings.ProviderKey}");
            var resolved = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (name, item) in table)
            {
                if (item is string text && text.Contains("${", StringComparison.Ordinal))
                {
                    if (!TryResolveText(resolver, text, valueResolved, out var given, out var missing))
                    {
                        problem = $"{key}.{name}: {missing}";
                        return null;
                    }

                    resolved[name] = given;
                }
                else
                {
                    resolved[name] = item;
                }
            }

            values ??= new Dictionary<string, object?>(settings.Values, StringComparer.OrdinalIgnoreCase);
            values[key] = resolved;
        }

        return values is null ? settings : new PluginProviderSettings(settings.ProviderKey, settings.ProviderType, values) { IsDefault = settings.IsDefault };
    }

    private static bool TryResolveText(
        CodeAlta.Catalog.Secrets.SecretReferenceResolver resolver,
        string text,
        Action<string>? valueResolved,
        out string resolved,
        out string? problem)
    {
        if (valueResolved is null)
        {
            if (resolver.TryResolve(text, out var given, out problem))
            {
                resolved = given;
                return true;
            }

            resolved = string.Empty;
            return false;
        }

        try
        {
            var start = text.IndexOf("${", StringComparison.Ordinal);
            if (start < 0)
            {
                resolved = text;
                problem = null;
                return true;
            }

            var builder = new System.Text.StringBuilder(text.Length);
            var offset = 0;
            var substitutedAny = false;
            for (; start >= 0; start = text.IndexOf("${", start + 2, StringComparison.Ordinal))
            {
                if (start < offset || !CodeAlta.Catalog.Secrets.SecretReferences.TryReadAt(text, start, out var reference, out var length))
                {
                    continue;
                }

                var substituted = resolver.Get(reference);
                valueResolved(substituted);
                substitutedAny = true;
                builder.Append(text, offset, start - offset).Append(substituted);
                offset = start + length;
            }

            resolved = builder.Append(text, offset, text.Length - offset).ToString();
            if (substitutedAny)
            {
                valueResolved(resolved);
            }

            problem = null;
            return true;
        }
        catch (CodeAlta.Catalog.Secrets.SecretReferenceException exception)
        {
            resolved = string.Empty;
            problem = exception.Message;
            return false;
        }
    }

    // The catalog of the host as a plugin sees it: none yet describes nothing.
    private sealed class HostModelCatalog(PluginModelProviderTypes owner) : IPluginModelCatalog
    {
        public AgentModelInfo Describe(AgentModelInfo model, string? catalogModelId, string? catalogProviderId)
        {
            ArgumentNullException.ThrowIfNull(model);
            return owner.ModelCatalog?.Describe(model, catalogModelId, catalogProviderId) ?? model;
        }
    }

    private static ModelProviderDescriptor CreateDescriptor(PluginModelProviderContribution contribution, PluginProviderSettings settings)
    {
        var permissionMode = settings.PermissionMode;
        return new ModelProviderDescriptor(new ModelProviderId(settings.ProviderKey), settings.DisplayName, contribution.ProviderType)
        {
            IsDefault = settings.IsDefault,
            IsEnabled = settings.IsEnabled,
            DefaultModelId = settings.DefaultModelId,
            DefaultReasoningEffort = settings.DefaultReasoningEffort,
            DefaultContextSize = settings.DefaultContextSize,
            // A value a newer version of CodeAlta wrote is left to the type.
            ModelOrder = ModelOrdering.Resolve(settings.GetString("models_order"), settings.GetBoolean("sort_models"), contribution.ModelOrder),
            ModelVisibility = ModelVisibility.ParseValid(settings.GetList("models_hide"), settings.GetList("models_show"), out _),
            PermissionModes = contribution.PermissionModes,
            DefaultPermissionMode = permissionMode is not null && contribution.PermissionModes.Contains(permissionMode, StringComparer.Ordinal) ? permissionMode : null,
            // The agent of the type runs its own loop: what the limit counts is its turns.
            MaxConcurrentRequests = settings.GetInt64("max_concurrent_requests") is > 0 and var limit ? (int)Math.Min(limit, int.MaxValue) : null,
        };
    }
}
