using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Hosting;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

// The providers whose type a plugin runs (ACP agents): listed and edited with the others, added from the catalog of
// their plugin, and registered again when the plugins change.
internal sealed partial class GlobalConfigService
{
    private const int MaximumPluginValueLength = 4096;
    private const int MaximumCatalogEntries = 200;
    // The settings every provider type has that order the models of a provider (see PluginModelProviderTypes).
    private const string ModelsOrderKey = "models_order";
    private const string SortModelsKey = "sort_models";
    // The size of context every provider type has (see PluginProviderSettings.DefaultContextSize).
    private const string ContextSizeKey = "context_size";
    // The limit of requests at once every provider type has (see PluginModelProviderTypes): turns, for an agent of a plugin.
    private const string MaxConcurrentRequestsKey = "max_concurrent_requests";
    // The rules that hide some models of a provider, and those that show some again (see ModelVisibility).
    private const string ModelsHideKey = "models_hide";
    private const string ModelsShowKey = "models_show";

    /// <summary>Gets the provider types of the running plugins, or <see langword="null"/> for a host without plugins.</summary>
    internal PluginModelProviderTypes? PluginProviderTypes { get; init; }

    /// <summary>
    /// Stops the runs of the sessions of some providers, before their runtimes are replaced or taken away; null leaves
    /// them to end with their runtime.
    /// </summary>
    internal Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyList<string>>>? AbortProviderRuns { get; init; }

    /// <summary>
    /// Registers the providers again when the provider types the running plugins contribute changed: a plugin that
    /// started brings its providers, one that stopped takes them away, one built again replaces their runtimes.
    /// The running turns of the providers that stop are stopped first, as the user stops a turn.
    /// A change of another plugin changes nothing.
    /// </summary>
    internal async Task ApplyPluginProviderChangesAsync()
    {
        if (_store is null || _registry is null || PluginProviderTypes is not { } types)
        {
            return;
        }

        if (AbortProviderRuns is { } abort && types.GetStoppingProviders() is { Count: > 0 } stopping)
        {
            try
            {
                var aborted = await abort(stopping, CancellationToken.None).ConfigureAwait(false);
                if (aborted.Count > 0)
                {
                    LogManager.GetLogger("CodeAlta.Desktop").Info($"Stopped {aborted.Count} running sessions of the providers of a plugin that stops: {string.Join(", ", stopping)}.");
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
            {
                // The host closes: the runtimes end with it.
            }
        }

        ApplyPluginProviderChanges(types);
    }

    private void ApplyPluginProviderChanges(PluginModelProviderTypes types)
    {
        lock (_gate)
        {
            if (string.Equals(types.Signature, types.RegisteredSignature, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                ApplyProviders(_store!, _registry!, _stateRoot!, types, ModelCatalog);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"The providers of the plugins could not be registered again: {exception.Message}");
            }
        }
    }

    // The provider types of the running plugins, as the form edits them.
    private IReadOnlyList<GlobalConfigPluginProviderType> DescribePluginTypes()
        => PluginProviderTypes is not { } types
            ? []
            : [.. types.Types.Take(16).Select(static type => new GlobalConfigPluginProviderType(
                Bound(type.ProviderType)!, Bound(type.DisplayName)!, Bound(type.Tag),
                [.. type.Settings.Take(32).Select(static setting => new GlobalConfigPluginProviderSetting(
                    Bound(setting.Key)!, Bound(setting.Label)!, setting.Kind.ToString().ToLowerInvariant(), Bound(setting.Description), Bound(setting.Placeholder), setting.Advanced, setting.ReadOnly))],
                type.PermissionModes.Take(16).ToArray(), type.Catalog is not null, Bound(type.Catalog?.Title), type.Account is not null) { ModelsOrder = ModelOrdering.Format(type.ModelOrder) })];

    // The providers of the configuration whose type a running plugin contributes, as the list of the page shows them.
    private IReadOnlyList<GlobalConfigProvider> ListPluginProviders(CodeAltaConfigDocument document)
    {
        if (_store is null || PluginProviderTypes is not { } types || types.Types.Count == 0)
        {
            return [];
        }

        var defaultProvider = document.Chat?.DefaultProvider?.Trim();
        var empty = new GlobalConfigProviderDefaults(null, null, null, null, null);
        return [.. _store.LoadGlobalExternalProviders()
            .Where(provider => types.Find(provider.ProviderType) is not null)
            .Take(MaximumProviders)
            .Select(provider =>
            {
                var contribution = types.Find(provider.ProviderType)!;
                var settings = PluginModelProviderTypes.CreateSettings(provider, defaultProvider);
                return new GlobalConfigProvider(
                    Bound(provider.ProviderKey)!, Bound(provider.ProviderType)!, settings.IsEnabled,
                    Bound(settings.GetString("display_name")), Bound(settings.DisplayName)!,
                    Bound(settings.GetString("model")), Bound(settings.GetString("reasoning_effort")),
                    null, null, null, false, empty)
                {
                    Icon = Bound(settings.GetString("icon")),
                    Color = Bound(settings.GetString("color")),
                    PermissionMode = Bound(settings.PermissionMode),
                    ModelsOrder = ConfiguredModelsOrder(settings.GetString(ModelsOrderKey), settings.GetBoolean(SortModelsKey)),
                    ModelsHide = ModelRules(settings.GetList(ModelsHideKey)),
                    ModelsShow = ModelRules(settings.GetList(ModelsShowKey)),
                    ContextSize = ContextSizeContract.Of(settings.DefaultContextSize),
                    MaxConcurrentRequests = settings.GetInt64(MaxConcurrentRequestsKey) is > 0 and var limit ? (int)Math.Min(limit, int.MaxValue) : null,
                    Plugin = new GlobalConfigPluginProviderValues(
                        Bound(contribution.Tag),
                        [.. contribution.Settings.Select(setting => ToValue(setting, settings))],
                        IconData(contribution, settings)),
                };
            })];
    }

    private static GlobalConfigPluginSettingValue ToValue(PluginProviderSetting setting, PluginProviderSettings settings)
        => setting.Kind switch
        {
            PluginProviderSettingKind.List => new(setting.Key) { List = [.. settings.GetList(setting.Key).Take(64).Select(static item => Bound(item)!)] },
            PluginProviderSettingKind.Map => new(setting.Key)
            {
                Map = [.. settings.GetMap(setting.Key).Take(64).Select(static pair => new GlobalConfigPluginMapEntry(Bound(pair.Key)!, Bound(pair.Value)!))],
            },
            PluginProviderSettingKind.Boolean => new(setting.Key) { Flag = settings.GetBoolean(setting.Key) },
            _ => new(setting.Key) { Text = Bound(settings.GetString(setting.Key)) },
        };

    // The icon a plugin gives a provider, rebuilt as a data URL that cannot run or fetch anything.
    internal static string? IconData(PluginModelProviderContribution contribution, PluginProviderSettings settings)
    {
        try
        {
            return contribution.GetIconSvg?.Invoke(settings) is { } svg ? PluginIcons.Sanitize(svg) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds or updates a provider whose type a running plugin contributes: the settings every provider has, the
    /// settings of its type the form shows, and the other keys of its section as they are. Optionally makes it the
    /// default provider; the providers are registered again.
    /// </summary>
    [NeoRpcMethod("savePluginProvider")]
    public async Task<GlobalConfigSaveResponse> SavePluginProviderAsync(GlobalConfigSavePluginProviderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = SavePluginProvider(request);
        var original = request.OriginalKey?.Trim();
        var key = request.Key?.Trim().ToLowerInvariant();
        if (response.Status is "ok" or "apply_failed" && !string.IsNullOrEmpty(original) && !string.IsNullOrEmpty(key)
            && !string.Equals(original, key, StringComparison.OrdinalIgnoreCase))
            await ReplaceProviderInSpaceTiersAsync(original, key).ConfigureAwait(false);
        return response;
    }

    internal GlobalConfigSaveResponse SavePluginProvider(GlobalConfigSavePluginProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = request.Key?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(key) || key.Length > 64 || !key.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            return new("invalid", null, "A provider key uses letters, digits, '-' or '_' (at most 64).", null, null, 0);
        if (PluginProviderTypes?.Find(request.Type) is not { } contribution)
            return new("invalid", null, "No running plugin provides this type of provider.", null, null, 0);
        var icon = Optional(request.Icon)?.ToLowerInvariant();
        if (icon is not null && (icon.Length > 64 || !icon.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-')))
            return new("invalid", null, "An icon is named by lowercase letters, digits or '-' (at most 64).", null, null, 0);
        var color = Optional(request.Color);
        if (color is not null && !IsHexColor(color))
            return new("invalid", null, "A color is written as #rgb or #rrggbb.", null, null, 0);
        var permissionMode = Optional(request.PermissionMode);
        if (permissionMode is not null && !contribution.PermissionModes.Contains(permissionMode, StringComparer.Ordinal))
            return new("invalid", null, $"A permission mode is one of: {string.Join(", ", contribution.PermissionModes)}.", null, null, 0);
        if (new[] { request.DisplayName, request.Model, request.ReasoningEffort }.Any(static value => value?.Length > 2048))
            return new("invalid", null, "A provider field is too long.", null, null, 0);
        if (!TryReadModelsOrder(request.ModelsOrder, out var modelsOrder))
            return new("invalid", null, $"An order of the models is one of: {string.Join(", ", ModelOrdering.Values)}.", null, null, 0);
        if (!TryReadModelRules(request.ModelsHide, request.ModelsShow, out var modelsHide, out var modelsShow, out var rulesProblem))
            return new("invalid", null, rulesProblem, null, null, 0);

        return MutateExternal(request.ExpectedEpoch, request.ExpectedRevision, applyProviders: true, store =>
        {
            var original = request.OriginalKey?.Trim();
            var external = store.LoadGlobalExternalProviders();
            var current = string.IsNullOrEmpty(original) ? null : external.FirstOrDefault(value => string.Equals(value.ProviderKey, original, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(original) && current is null) return "The provider no longer exists in the configuration.";
            if (!string.Equals(original, key, StringComparison.OrdinalIgnoreCase) && Exists(store, key)) return "Another provider already uses this key.";
            var values = new Dictionary<string, object?>(current?.Values ?? new Dictionary<string, object?>(), StringComparer.OrdinalIgnoreCase)
            {
                ["enabled"] = request.Enabled,
            };
            Set(values, "display_name", Optional(request.DisplayName));
            Set(values, "icon", icon);
            Set(values, "color", color);
            Set(values, "model", Optional(request.Model));
            Set(values, "reasoning_effort", Optional(request.ReasoningEffort));
            Set(values, "permission_mode", permissionMode);
            // The older sort_models gives way to the order the form names.
            Set(values, ModelsOrderKey, modelsOrder);
            values.Remove(SortModelsKey);
            if (request.ModelsHide is not null) Set(values, ModelsHideKey, modelsHide?.Select(static rule => (object?)rule).ToArray());
            if (request.ModelsShow is not null) Set(values, ModelsShowKey, modelsShow?.Select(static rule => (object?)rule).ToArray());
            Set(values, ContextSizeKey, request.ContextSize is > 0 and var size ? (long)size : null);
            Set(values, MaxConcurrentRequestsKey, request.MaxConcurrentRequests is > 0 and var limit ? (long)limit : null);
            foreach (var setting in contribution.Settings.Where(static setting => !setting.ReadOnly))
            {
                var value = request.Values?.FirstOrDefault(value => string.Equals(value.Key, setting.Key, StringComparison.Ordinal));
                if (value is null) continue;
                Set(values, setting.Key, FromValue(setting.Kind, value));
            }

            if (contribution.Validate?.Invoke(new PluginProviderSettings(key, contribution.ProviderType, values)) is { Count: > 0 } problems)
                return string.Join(" ", problems);
            var renamedSpaces = !string.IsNullOrEmpty(original) && !string.Equals(original, key, StringComparison.OrdinalIgnoreCase)
                ? store.LoadGlobalSpaceAssignments().Of(SpaceResourceKind.Provider, original) : [];
            store.SaveGlobalExternalProvider(key, contribution.ProviderType, values);
            if (!string.IsNullOrEmpty(original) && !string.Equals(original, key, StringComparison.OrdinalIgnoreCase))
            {
                store.RemoveGlobalExternalProvider(original);
                if (renamedSpaces.Count > 0) store.SaveGlobalSpaceAssignment(SpaceResourceKind.Provider, key, renamedSpaces);
                ReplaceProviderInTiers(store, original, key);
            }

            if (request.MakeDefault && request.Enabled) store.SaveGlobalDefaultProvider(key);
            else if (store.GetEffectiveDefaultProvider() is { } currentDefault
                && (string.Equals(currentDefault, key, StringComparison.OrdinalIgnoreCase) || string.Equals(currentDefault, original, StringComparison.OrdinalIgnoreCase)))
                store.SaveGlobalDefaultProvider(null);
            return null;
        });
    }

    /// <summary>Lists the entries of the catalog of a provider type of a plugin, such as the agents of the ACP registry.</summary>
    [NeoRpcMethod("pluginCatalog")]
    public async Task<GlobalConfigPluginCatalogResponse> PluginCatalogAsync(GlobalConfigPluginCatalogRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_store is null) return new("unavailable", null, [], null, null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null, [], null, null);
        if (PluginProviderTypes?.Find(request.Type)?.Catalog is not { } catalog) return new("not_found", null, [], null, null);
        PluginProviderCatalogSnapshot snapshot;
        try
        {
            snapshot = await catalog.ListAsync(request.Refresh, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return new("read_failed", Bound(catalog.Title), [], null, Bound(exception.Message));
        }

        var installed = InstalledEntries(request.Type!, snapshot.Entries);
        var entries = snapshot.Entries.Take(MaximumCatalogEntries).Select(entry =>
        {
            installed.TryGetValue(entry.Id, out var keys);
            return new GlobalConfigPluginCatalogEntry(
                Bound(entry.Id)!, Bound(entry.Name)!, Bound(entry.Version), Bound(entry.Description), Bound(entry.Website), Bound(entry.Authors),
                entry.IconSvg is { } svg ? PluginIcons.Sanitize(svg) : null, Bound(entry.Distribution), Bound(entry.Unavailable),
                keys is { Count: > 0 } ? keys[0] : null)
            {
                InstalledCount = keys?.Count ?? 0,
            };
        }).ToArray();
        return new("ok", Bound(catalog.Title), entries, snapshot.FetchedAt, Bound(snapshot.Error));
    }

    // The providers of the configuration that run an entry of the catalog, by the identifier of the entry: the
    // dialog shows how many were added and lets the user open one or add another. A provider records its entry in
    // "catalog_entry" (or "agent" for ACP); a single-entry catalog (Codex CLI, Copilot SDK) also matches legacy configs
    // of its type that predate "catalog_entry".
    private Dictionary<string, List<string>> InstalledEntries(string type, IReadOnlyList<PluginProviderCatalogEntry> catalogEntries)
    {
        var installed = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (_store is null) return installed;
        try
        {
            var singleEntryId = catalogEntries.Count == 1 ? catalogEntries[0].Id : null;
            foreach (var provider in _store.LoadGlobalExternalProviders().Where(provider => string.Equals(provider.ProviderType, type, StringComparison.OrdinalIgnoreCase)))
            {
                var id = CatalogEntryId(provider) ?? singleEntryId;
                if (id is null) continue;
                if (!installed.TryGetValue(id, out var keys)) installed[id] = keys = [];
                keys.Add(provider.ProviderKey);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }

        return installed;
    }

    private static string? CatalogEntryId(CodeAltaExternalProvider provider)
    {
        if (provider.Values.TryGetValue("catalog_entry", out var catalogEntry) && catalogEntry is string entryText && !string.IsNullOrWhiteSpace(entryText))
        {
            return entryText.Trim();
        }

        if (provider.Values.TryGetValue("agent", out var agent) && agent is string agentText && !string.IsNullOrWhiteSpace(agentText))
        {
            return agentText.Trim();
        }

        return null;
    }

    private static bool HasInstalledEntry(CodeAltaConfigStore store, string providerType, string entryId)
    {
        var normalizedEntry = entryId.Trim();
        var isSingleEntryFallback = string.Equals(normalizedEntry, providerType.Trim(), StringComparison.OrdinalIgnoreCase);
        foreach (var provider in store.LoadGlobalExternalProviders().Where(provider => string.Equals(provider.ProviderType, providerType, StringComparison.OrdinalIgnoreCase)))
        {
            var existingId = CatalogEntryId(provider);
            if (existingId is not null)
            {
                if (string.Equals(existingId, normalizedEntry, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (isSingleEntryFallback)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Installs an entry of the catalog of a provider type and adds its provider, enabled, under the key it suggests
    /// or the first free one after it. The stream gives the progress, then how it ended.
    /// </summary>
    [NeoRpcMethod("installPluginProvider")]
    public NeoRpcChannel<GlobalConfigPluginInstallEvent> InstallPluginProvider(GlobalConfigInstallPluginProviderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(InstallAsync(request, cancellationToken), DesktopJsonContext.Default.GlobalConfigPluginInstallEvent);
    }

    internal async IAsyncEnumerable<GlobalConfigPluginInstallEvent> InstallAsync(GlobalConfigInstallPluginProviderRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_store is null || _registry is null) { yield return Failed("unavailable"); yield break; }
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) { yield return Failed("stale_epoch"); yield break; }
        if (PluginProviderTypes?.Find(request.Type) is not { Catalog: { } catalog } contribution || string.IsNullOrWhiteSpace(request.EntryId))
        {
            yield return Failed("not_found");
            yield break;
        }

        var events = Channel.CreateUnbounded<GlobalConfigPluginInstallEvent>(new UnboundedChannelOptions { SingleReader = true });
        var work = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress(events.Writer);
                var result = await catalog.InstallAsync(request.EntryId!, progress, cancellationToken).ConfigureAwait(false);
                string? added = null;
                var saved = MutateExternal(request.ExpectedEpoch, null, applyProviders: true, store =>
                {
                    var normalizedEntry = request.EntryId!.Trim();
                    var alreadyInstalled = HasInstalledEntry(store, contribution.ProviderType, normalizedEntry);
                    added = FreeKey(store, result.SuggestedKey);
                    var values = new Dictionary<string, object?>(result.Values, StringComparer.OrdinalIgnoreCase)
                    {
                        ["enabled"] = true,
                        ["display_name"] = FreeDisplayName(result.DisplayName, contribution.Tag, contribution.ProviderType, store),
                    };
                    if (!values.TryGetValue("agent", out var agentRaw) || agentRaw is not string agentText || !string.Equals(agentText.Trim(), normalizedEntry, StringComparison.OrdinalIgnoreCase))
                    {
                        values["catalog_entry"] = normalizedEntry;
                    }

                    if (result.Icon is { } icon) values["icon"] = icon;
                    if (alreadyInstalled && contribution.PrepareAdditionalInstance?.Invoke(added, values) is { } prepared)
                    {
                        foreach (var (settingKey, settingValue) in prepared) Set(values, settingKey, settingValue);
                    }

                    store.SaveGlobalExternalProvider(added, contribution.ProviderType, values);
                    return null;
                }, checkRevision: false);
                events.Writer.TryWrite(saved.Status is "ok" or "apply_failed"
                    ? new GlobalConfigPluginInstallEvent("done", null, null, null) { Key = added, Status = saved.Status }
                    : Failed(saved.Status) with { Message = Bound(saved.Message) });
            }
            catch (OperationCanceledException)
            {
                events.Writer.TryWrite(Failed("canceled"));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The dialog shows the message; the log keeps the whole failure, its causes and where it was thrown.
                LogManager.GetLogger("CodeAlta.Desktop").Error(exception, $"{contribution.DisplayName} could not be added from the entry '{request.EntryId}' of {catalog.Title}.");
                events.Writer.TryWrite(Failed("install_failed") with { Message = Bound(exception.Message) });
            }
            finally
            {
                events.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await foreach (var item in events.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            yield return item;
        }

        await work.ConfigureAwait(false);
    }

    /// <summary>
    /// Updates a provider of a plugin to the version its catalog has now, and registers the providers again. The
    /// stream gives the progress, then how it ended.
    /// </summary>
    [NeoRpcMethod("updatePluginProvider")]
    public NeoRpcChannel<GlobalConfigPluginInstallEvent> UpdatePluginProvider(GlobalConfigPluginProviderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(UpdateAsync(request, cancellationToken), DesktopJsonContext.Default.GlobalConfigPluginInstallEvent);
    }

    internal async IAsyncEnumerable<GlobalConfigPluginInstallEvent> UpdateAsync(GlobalConfigPluginProviderRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_store is null || _registry is null) { yield return Failed("unavailable"); yield break; }
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) { yield return Failed("stale_epoch"); yield break; }
        if (FindPluginProvider(request.Key) is not { Contribution.Catalog: { } catalog } found)
        {
            yield return Failed("not_found");
            yield break;
        }

        var events = Channel.CreateUnbounded<GlobalConfigPluginInstallEvent>(new UnboundedChannelOptions { SingleReader = true });
        var work = Task.Run(async () =>
        {
            try
            {
                var changed = await catalog.UpdateAsync(found.Settings, new Progress(events.Writer), cancellationToken).ConfigureAwait(false);
                var saved = MutateExternal(request.ExpectedEpoch, null, applyProviders: true, store =>
                {
                    var current = store.LoadGlobalExternalProviders().FirstOrDefault(value => string.Equals(value.ProviderKey, found.Settings.ProviderKey, StringComparison.OrdinalIgnoreCase));
                    if (current is null) return "The provider no longer exists in the configuration.";
                    var values = new Dictionary<string, object?>(current.Values, StringComparer.OrdinalIgnoreCase);
                    foreach (var (name, value) in changed) values[name] = value;
                    store.SaveGlobalExternalProvider(current.ProviderKey, current.ProviderType, values);
                    return null;
                }, checkRevision: false);
                events.Writer.TryWrite(saved.Status is "ok" or "apply_failed"
                    ? new GlobalConfigPluginInstallEvent("done", null, null, null) { Key = found.Settings.ProviderKey, Status = saved.Status }
                    : Failed(saved.Status) with { Message = Bound(saved.Message) });
            }
            catch (OperationCanceledException)
            {
                events.Writer.TryWrite(Failed("canceled"));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogManager.GetLogger("CodeAlta.Desktop").Error(exception, $"The provider {found.Settings.ProviderKey} could not be updated from {catalog.Title}.");
                events.Writer.TryWrite(Failed("install_failed") with { Message = Bound(exception.Message) });
            }
            finally
            {
                events.Writer.TryComplete();
            }
        }, CancellationToken.None);

        await foreach (var item in events.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            yield return item;
        }

        await work.ConfigureAwait(false);
    }

    /// <summary>Says what a provider of a plugin runs, the version it can be updated to, and how it signs in.</summary>
    [NeoRpcMethod("pluginProviderDetails")]
    public async Task<GlobalConfigPluginProviderDetailsResponse> PluginProviderDetailsAsync(GlobalConfigPluginProviderDetailsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_store is null) return new("unavailable", null, null, null, []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null, null, null, []);
        if (FindPluginProvider(request.Key) is not { } found) return new("not_found", null, null, null, []);
        PluginProviderDescription? description = null;
        string? update = null;
        IReadOnlyList<PluginProviderSignInMethod> methods = [];
        HashSet<string>? maskedValues = null;
        HashSet<string>? referenceKeys = null;
        try
        {
            description = found.Contribution.Describe is { } describe ? await describe(found.Settings, cancellationToken).ConfigureAwait(false) : null;
            update = found.Contribution.Catalog is { } catalog ? await catalog.GetUpdateAsync(found.Settings, cancellationToken).ConfigureAwait(false) : null;
            if (request.SignIn && found.Contribution.Account is { } account)
            {
                referenceKeys = CollectReferenceVariableNames(found.Settings);
                maskedValues = new HashSet<string>(StringComparer.Ordinal);
                var accountSettings = ResolveForAccount(found.Settings, maskedValues, out var secretProblem);
                if (accountSettings is null)
                {
                    return new("read_failed", Bound(description?.Summary), Bound(secretProblem ?? "A secret referenced by this provider is not set."), update, []);
                }

                methods = await account.GetSignInMethodsAsync(accountSettings, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return new("read_failed", Bound(description?.Summary), Bound(MaskSensitiveValues(exception.Message, maskedValues)), update, []);
        }

        return new("ok", Bound(description?.Summary), Bound(description?.Detail), Bound(update),
            [.. methods
                .Where(method => !IsRedactedTerminalMethod(method, referenceKeys, maskedValues))
                .Take(8)
                .Select(static method => new GlobalConfigPluginSignInMethod(
                    Bound(method.Id)!, Bound(method.Label)!, Bound(method.Description),
                    method.TerminalCommand is { Count: > 0 } safeCommand ? [.. safeCommand.Take(32).Select(static part => Bound(part)!)] : null,
                    method.TerminalEnvironment is { Count: > 0 } safeEnvironment ? [.. safeEnvironment.Take(32).Select(static pair => new GlobalConfigPluginMapEntry(Bound(pair.Key)!, Bound(pair.Value)!))] : null))]);
    }

    /// <summary>Opens an https address of a sign-in in the browser of the system; tests replace it.</summary>
    internal Func<Uri, bool> OpenSignInBrowser { get; init; } = ProviderLoginService.OpenBrowser;

    /// <summary>
    /// Signs a provider of a plugin in with a method that is not a terminal command. The stream gives what the user
    /// opens, once the sign-in has it (the browser is opened on its address), then how the sign-in ended; closing the
    /// stream cancels the sign-in.
    /// </summary>
    [NeoRpcMethod("pluginProviderSignIn")]
    public NeoRpcChannel<GlobalConfigPluginSignInEvent> PluginProviderSignIn(GlobalConfigPluginSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(SignInAsync(request, cancellationToken), DesktopJsonContext.Default.GlobalConfigPluginSignInEvent);
    }

    internal async IAsyncEnumerable<GlobalConfigPluginSignInEvent> SignInAsync(GlobalConfigPluginSignInRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_store is null) { yield return GlobalConfigPluginSignInEvent.Failed("unavailable", null); yield break; }
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) { yield return GlobalConfigPluginSignInEvent.Failed("stale_epoch", null); yield break; }
        if (FindPluginProvider(request.Key) is not { Contribution.Account: { } account } found || string.IsNullOrWhiteSpace(request.MethodId))
        {
            yield return GlobalConfigPluginSignInEvent.Failed("not_found", null);
            yield break;
        }

        var events = Channel.CreateUnbounded<GlobalConfigPluginSignInEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var prompts = 0;
        var work = Task.Run(async () =>
        {
            var maskedValues = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var accountSettings = ResolveForAccount(found.Settings, maskedValues, out var secretProblem);
                if (accountSettings is null)
                {
                    events.Writer.TryWrite(GlobalConfigPluginSignInEvent.Failed("failed", Bound(secretProblem ?? "A secret referenced by this provider is not set.")));
                    return;
                }

                await account.SignInAsync(accountSettings, request.MethodId!, (prompt, _) =>
                {
                    if (Interlocked.Increment(ref prompts) > 4) return ValueTask.CompletedTask;
                    var address = prompt.Uri.IsAbsoluteUri ? prompt.Uri.AbsoluteUri : null;
                    // A device code is entered on the page: the browser is opened on it all the same.
                    var opened = address is not null && prompt.Uri.Scheme == Uri.UriSchemeHttps && OpenSignInBrowser(prompt.Uri);
                    events.Writer.TryWrite(new GlobalConfigPluginSignInEvent("prompt", address?.Length <= 4096 ? address : null, Bound(prompt.UserCode), prompt.ExpiresAt, opened, null, null));
                    return ValueTask.CompletedTask;
                }, cancellation.Token).ConfigureAwait(false);
                await RefreshAfterSignInAsync(found.Settings.ProviderKey, cancellation.Token).ConfigureAwait(false);
                events.Writer.TryWrite(new GlobalConfigPluginSignInEvent("completed", null, null, null, false, null, "ok"));
            }
            catch (OperationCanceledException)
            {
                events.Writer.TryWrite(GlobalConfigPluginSignInEvent.Failed("canceled", null));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                events.Writer.TryWrite(GlobalConfigPluginSignInEvent.Failed("failed", Bound(MaskSensitiveValues(exception.Message, maskedValues))));
            }
            finally
            {
                events.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var item in events.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            // Closing the stream cancels the sign-in: the plugin frees what it waited with (a port of the browser flow).
            cancellation.Cancel();
            await work.ConfigureAwait(false);
        }
    }

    // A provider signed in is prepared again before the page is told: its state (its account, its models) was read when
    // it was not signed in, and sessions and the list of models take it from that state. The sign-in stands even when
    // the preparation fails: the test of the page shows why.
    private async Task RefreshAfterSignInAsync(string providerKey, CancellationToken cancellationToken)
    {
        if (RefreshProviderAfterSignIn is not { } refresh) return;
        try
        {
            await refresh(providerKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            if (LogManager.IsInitialized)
            {
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"The provider {providerKey} could not be prepared again after its sign-in: {exception.Message}");
            }
        }
    }

    private (PluginModelProviderContribution Contribution, PluginProviderSettings Settings)? FindPluginProvider(string? key)
    {
        if (_store is null || PluginProviderTypes is not { } types || string.IsNullOrWhiteSpace(key)) return null;
        CodeAltaExternalProvider? provider;
        try
        {
            provider = _store.LoadGlobalExternalProviders().FirstOrDefault(value => string.Equals(value.ProviderKey, key.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        return provider is not null && types.Find(provider.ProviderType) is { } contribution
            ? (contribution, PluginModelProviderTypes.CreateSettings(provider, _store.GetEffectiveDefaultProvider()))
            : null;
    }

    // Resolves ${secret:...}, ${var:...} and ${env:...} references with the same resolver the provider runtime uses,
    // before handing settings to IPluginProviderAccount (resolved values are captured in the single resolution pass
    // and kept strictly on the process-launch path).
    private PluginProviderSettings? ResolveForAccount(PluginProviderSettings settings, HashSet<string>? maskedValues, out string? problem)
    {
        if (string.IsNullOrWhiteSpace(_stateRoot))
        {
            problem = null;
            return settings;
        }

        Action<string>? secretIssued = _registry?.SecretIssued;
        Action<string>? valueResolved = null;
        if (maskedValues is not null)
        {
            var hostIssued = secretIssued;
            secretIssued = secret =>
            {
                if (!string.IsNullOrEmpty(secret)) maskedValues.Add(secret);
                hostIssued?.Invoke(secret);
            };
            valueResolved = value =>
            {
                if (!string.IsNullOrEmpty(value)) maskedValues.Add(value);
            };
        }

        return PluginModelProviderTypes.ResolveSettings(settings, _stateRoot, secretIssued, _registry?.BoundSecrets, valueResolved, out problem);
    }

    private static HashSet<string> CollectReferenceVariableNames(PluginProviderSettings rawSettings)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in rawSettings.Values.Values)
        {
            if (value is not IReadOnlyDictionary<string, object?> table) continue;
            foreach (var (name, item) in table)
            {
                if (item is string text && text.Contains("${", StringComparison.Ordinal))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    private static bool IsRedactedTerminalMethod(PluginProviderSignInMethod method, HashSet<string>? referenceKeys, HashSet<string>? maskedValues)
        => (method.TerminalCommand is { Count: > 0 } rawCommand && ContainsMaskedValue(rawCommand, maskedValues)) ||
           (method.TerminalEnvironment is { Count: > 0 } rawEnvironment && rawEnvironment.Any(pair => IsReferencedOrMasked(pair.Key, pair.Value, referenceKeys, maskedValues)));

    private static bool IsReferencedOrMasked(string name, string value, HashSet<string>? referenceKeys, HashSet<string>? maskedValues)
        => (referenceKeys is { Count: > 0 } && referenceKeys.Contains(name)) ||
           (maskedValues is { Count: > 0 } && maskedValues.Any(secret => secret.Length >= 4 && value.Contains(secret, StringComparison.Ordinal)));

    private static bool ContainsMaskedValue(IReadOnlyList<string> parts, HashSet<string>? maskedValues)
        => maskedValues is { Count: > 0 } && parts.Any(part => maskedValues.Any(secret => secret.Length >= 4 && part.Contains(secret, StringComparison.Ordinal)));

    private static string MaskSensitiveValues(string text, HashSet<string>? maskedValues)
    {
        if (string.IsNullOrEmpty(text) || maskedValues is not { Count: > 0 }) return text;
        var masked = text;
        foreach (var secret in maskedValues.OrderByDescending(static value => value.Length))
        {
            if (secret.Length >= 4) masked = masked.Replace(secret, "***", StringComparison.Ordinal);
        }

        return masked;
    }

    // Runs one edit of the sections of the providers of plugins under the epoch, revision and apply rules of the others.
    private GlobalConfigSaveResponse MutateExternal(string? expectedEpoch, string? expectedRevision, bool applyProviders, Func<CodeAltaConfigStore, string?> edit, bool checkRevision = true)
        => Mutate(expectedEpoch, expectedRevision, applyProviders, (store, _) => (false, edit(store)), checkRevision: checkRevision);

    // Whether a provider of the configuration, built-in or of a plugin, has a key.
    private static bool Exists(CodeAltaConfigStore store, string key)
        => store.LoadGlobalProviderDefinitions(includeDisabled: true).Any(value => string.Equals(value.ProviderKey, key, StringComparison.OrdinalIgnoreCase))
           || store.LoadGlobal().UnsupportedProviders.Any(value => string.Equals(value.ProviderKey, key, StringComparison.OrdinalIgnoreCase));

    // The key itself when no provider has it, else <key>-2, <key>-3...
    private static string FreeKey(CodeAltaConfigStore store, string suggested)
    {
        var stem = new string([.. suggested.Trim().ToLowerInvariant().Select(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '-')]);
        if (stem.Length == 0) stem = "agent";
        if (stem.Length > 60) stem = stem[..60];
        if (!Exists(store, stem)) return stem;
        for (var number = 2; ; number++)
        {
            var candidate = $"{stem}-{number.ToString(CultureInfo.InvariantCulture)}";
            if (!Exists(store, candidate)) return candidate;
        }
    }

    // The name of an added provider, told apart by the tag of its type when another provider type has it already
    // (the agent Copilot of the ACP registry is "Copilot (ACP)" beside the built-in Copilot), and numbered when an
    // additional instance of the same name is added ("Google Antigravity 2", "Copilot (ACP) 2").
    internal string FreeDisplayName(string name, string? tag)
        => FreeDisplayName(name, tag, providerType: null, store: null);

    internal string FreeDisplayName(string name, string? tag, string? providerType, CodeAltaConfigStore? store)
    {
        var existing = new List<(string Name, string Type)>();
        if (_registry is not null)
        {
            foreach (var provider in _registry.ListProviders(includeDisabled: true))
            {
                existing.Add((provider.DisplayName, provider.ProviderType));
            }
        }

        if (store is not null)
        {
            foreach (var definition in store.LoadGlobalProviderDefinitions(includeDisabled: true))
            {
                var display = definition.DisplayName
                    ?? (definition.ProviderType is { } defType ? CodeAltaConfigStore.CreateProviderTypeDefaults(defType).DisplayName : null)
                    ?? definition.ProviderKey;
                existing.Add((display, definition.ProviderType ?? string.Empty));
            }

            foreach (var external in store.LoadGlobalExternalProviders())
            {
                var display = external.Values.TryGetValue("display_name", out var raw) && raw is string text && !string.IsNullOrWhiteSpace(text)
                    ? text.Trim()
                    : external.ProviderKey;
                existing.Add((display, external.ProviderType));
            }
        }

        var takenByOtherType = existing.Any(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) &&
            (providerType is null || !string.Equals(item.Type, providerType, StringComparison.OrdinalIgnoreCase)));
        var baseName = takenByOtherType && !string.IsNullOrWhiteSpace(tag) ? $"{name} ({tag})" : name;
        if (!existing.Any(item => string.Equals(item.Name, baseName, StringComparison.OrdinalIgnoreCase)))
        {
            return baseName;
        }

        if (store is null && string.IsNullOrWhiteSpace(tag))
        {
            return baseName;
        }

        for (var number = 2; ; number++)
        {
            var candidate = $"{baseName} {number.ToString(CultureInfo.InvariantCulture)}";
            if (!existing.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    private static void Set(Dictionary<string, object?> values, string key, object? value)
    {
        if (value is null) values.Remove(key);
        else values[key] = value;
    }

    private static object? FromValue(PluginProviderSettingKind kind, GlobalConfigPluginSettingValue value)
        => kind switch
        {
            PluginProviderSettingKind.List => value.List is { Count: > 0 } list
                ? list.Where(static item => !string.IsNullOrWhiteSpace(item)).Take(64).Select(static item => (object?)Limit(item)).ToArray()
                : null,
            PluginProviderSettingKind.Map => value.Map is { Count: > 0 } map
                ? map.Where(static entry => !string.IsNullOrWhiteSpace(entry.Name)).Take(64).ToDictionary(static entry => entry.Name.Trim(), static entry => (object?)Limit(entry.Value), StringComparer.Ordinal)
                : null,
            PluginProviderSettingKind.Boolean => value.Flag,
            _ => Optional(value.Text) is { } text ? Limit(text) : null,
        };

    private static string Limit(string value) => value.Length <= MaximumPluginValueLength ? value : value[..MaximumPluginValueLength];

    private static GlobalConfigPluginInstallEvent Failed(string status) => new("failed", null, null, null) { Status = status };

    private sealed class Progress(ChannelWriter<GlobalConfigPluginInstallEvent> writer) : IProgress<PluginProviderInstallProgress>
    {
        public void Report(PluginProviderInstallProgress value)
            => writer.TryWrite(new GlobalConfigPluginInstallEvent("progress", Bound(value.Message), Clamp(value.Received), Clamp(value.Total)));

        private static int? Clamp(long? value) => value is { } bytes ? (int)Math.Min(bytes, int.MaxValue) : null;
    }
}

/// <summary>A provider type a running plugin contributes, as the form edits it.</summary>
/// <param name="Type">Its type.</param>
/// <param name="Name">Its name.</param>
/// <param name="Tag">The short tag shown with its providers, or null.</param>
/// <param name="Settings">The settings of the type.</param>
/// <param name="PermissionModes">The permission modes of its sessions.</param>
/// <param name="HasCatalog">Whether it has a catalog of providers to add.</param>
/// <param name="CatalogTitle">The title of that catalog, or null.</param>
/// <param name="HasAccount">Whether its providers sign in.</param>
internal sealed record GlobalConfigPluginProviderType(string Type, string Name, string? Tag, IReadOnlyList<GlobalConfigPluginProviderSetting> Settings,
    IReadOnlyList<string> PermissionModes, bool HasCatalog, string? CatalogTitle, bool HasAccount)
{
    /// <summary>The order of the models of its providers when the file does not name one: <c>provider</c>, <c>name</c> or <c>name_version</c>.</summary>
    public string ModelsOrder { get; init; } = "provider";
}

/// <param name="Kind"><c>text</c>, <c>path</c>, <c>list</c>, <c>map</c> or <c>boolean</c>.</param>
internal sealed record GlobalConfigPluginProviderSetting(string Key, string Label, string Kind, string? Description, string? Placeholder, bool Advanced, bool ReadOnly);

/// <summary>The values of the settings of a provider of a plugin.</summary>
/// <param name="Tag">The short tag of its type, or null.</param>
/// <param name="Values">The value of each setting of its type.</param>
/// <param name="IconData">The icon its plugin gives it, as a data URL, or null.</param>
internal sealed record GlobalConfigPluginProviderValues(string? Tag, IReadOnlyList<GlobalConfigPluginSettingValue> Values, string? IconData);

/// <summary>The value of one setting: the field of its kind is set.</summary>
internal sealed record GlobalConfigPluginSettingValue(string Key)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? List { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GlobalConfigPluginMapEntry>? Map { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Flag { get; init; }
}

internal sealed record GlobalConfigPluginMapEntry(string Name, string Value);

internal sealed record GlobalConfigSavePluginProviderRequest(string? ExpectedEpoch, string? ExpectedRevision, string? OriginalKey, string? Key, string? Type, bool Enabled,
    string? DisplayName, string? Model, string? ReasoningEffort, IReadOnlyList<GlobalConfigPluginSettingValue>? Values, bool MakeDefault)
{
    public string? Icon { get; init; }

    public string? Color { get; init; }

    public string? PermissionMode { get; init; }

    /// <summary>The order of the models (<c>provider</c>, <c>name</c>, <c>name_version</c>); blank for the order of its type.</summary>
    public string? ModelsOrder { get; init; }

    /// <summary>The rules that hide some of its models (<c>models_hide</c>); empty for none, null to keep those of the file.</summary>
    public IReadOnlyList<string>? ModelsHide { get; init; }

    /// <summary>The rules that show a model again, whatever hides it (<c>models_show</c>); empty for none, null to keep those of the file.</summary>
    public IReadOnlyList<string>? ModelsShow { get; init; }

    /// <summary>The size of context, in input tokens, of the sessions whose model has it (<c>context_size</c>); null for the size of their model.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ContextSize { get; init; }

    /// <summary>The most turns of the agent at once (<c>max_concurrent_requests</c>); null for no limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxConcurrentRequests { get; init; }
}

internal sealed record GlobalConfigPluginCatalogRequest(string? ExpectedEpoch, string? Type, bool Refresh);

/// <param name="Status"><c>ok</c>, <c>not_found</c>, <c>read_failed</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Error">Why the catalog could not be fetched, when its entries are the ones kept from an earlier fetch.</param>
internal sealed record GlobalConfigPluginCatalogResponse(string Status, string? Title, IReadOnlyList<GlobalConfigPluginCatalogEntry> Entries, DateTimeOffset? FetchedAt, string? Error);

/// <param name="IconData">Its icon as a data URL, or null.</param>
/// <param name="Unavailable">Why it cannot be added on this computer, or null.</param>
/// <param name="InstalledKey">The key of the provider that runs it already, or null.</param>
internal sealed record GlobalConfigPluginCatalogEntry(string Id, string Name, string? Version, string? Description, string? Website, string? Authors,
    string? IconData, string? Distribution, string? Unavailable, string? InstalledKey)
{
    /// <summary>How many configured providers currently run this catalog entry.</summary>
    public int InstalledCount { get; init; }
}

internal sealed record GlobalConfigInstallPluginProviderRequest(string? ExpectedEpoch, string? Type, string? EntryId);

internal sealed record GlobalConfigPluginProviderRequest(string? ExpectedEpoch, string? Key);

/// <summary>One step of an installation or an update.</summary>
/// <param name="State"><c>progress</c>, <c>done</c> or <c>failed</c>.</param>
/// <param name="Message">What is being done.</param>
/// <param name="Received">The bytes received so far, or null.</param>
/// <param name="Total">The bytes to receive, or null when not known.</param>
internal sealed record GlobalConfigPluginInstallEvent(string State, string? Message, int? Received, int? Total)
{
    /// <summary>The key of the provider that was added or updated, once done.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }

    /// <summary>How the save ended once done (<c>ok</c>, <c>apply_failed</c>), or why it failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }
}

internal sealed record GlobalConfigPluginProviderDetailsRequest(string? ExpectedEpoch, string? Key, bool SignIn);

/// <param name="Summary">What the provider runs, such as the command line of its agent.</param>
/// <param name="Detail">A sentence that says more, or the error that stopped the reading.</param>
/// <param name="Update">The version the provider can be updated to, or null.</param>
internal sealed record GlobalConfigPluginProviderDetailsResponse(string Status, string? Summary, string? Detail, string? Update, IReadOnlyList<GlobalConfigPluginSignInMethod> SignInMethods);

/// <param name="TerminalCommand">The command to run in a terminal to sign in, or null for a sign-in the agent runs.</param>
internal sealed record GlobalConfigPluginSignInMethod(string Id, string Label, string? Description, IReadOnlyList<string>? TerminalCommand, IReadOnlyList<GlobalConfigPluginMapEntry>? TerminalEnvironment);

internal sealed record GlobalConfigPluginSignInRequest(string? ExpectedEpoch, string? Key, string? MethodId);

/// <summary>One step of the sign-in of a provider of a plugin.</summary>
/// <param name="Kind"><c>prompt</c>: what the user opens, and enters for a device code; <c>completed</c> or <c>failed</c>: how it ended.</param>
/// <param name="Url">The address of the sign-in, for a prompt.</param>
/// <param name="UserCode">The code to enter at <paramref name="Url"/>, for a device flow.</param>
/// <param name="ExpiresAt">When the code expires, or null.</param>
/// <param name="BrowserOpened">Whether the browser was opened on <paramref name="Url"/>.</param>
/// <param name="Message">Why the sign-in failed, as the plugin says it.</param>
/// <param name="Status"><c>ok</c>, <c>failed</c>, <c>canceled</c>, <c>not_found</c>, <c>unavailable</c> or <c>stale_epoch</c> once it ended.</param>
internal sealed record GlobalConfigPluginSignInEvent(string Kind, string? Url, string? UserCode, DateTimeOffset? ExpiresAt, bool BrowserOpened, string? Message, string? Status)
{
    public static GlobalConfigPluginSignInEvent Failed(string status, string? message) => new("failed", null, null, null, false, message, status);
}
