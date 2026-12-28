using CodeAlta.Catalog;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using Tomlyn;

namespace CodeAlta.Node.Plugins;

/// <summary>
/// Manages the plugins of a running <see cref="CodeAltaHost"/> for <c>control.plugins.*</c> and <c>altanode plugins</c>,
/// and provides the shared running-provider-session check used by both node control and the agent <see cref="LiveTool.AltaPluginWorkshop"/>.
/// </summary>
internal sealed class NodePlugins(CodeAltaHost host, PluginModelProviderTypes? providerTypes = null) : IFleetNodePlugins
{
    private const int MaximumErrors = 20;
    private const int MaximumDiagnostics = 12;
    private const int MaximumTextLength = 512;

    private readonly CodeAltaHost _host = host ?? throw new ArgumentNullException(nameof(host));
    private readonly CodeAltaConfigStore _store = new(host.CatalogOptions);
    private readonly SemaphoreSlim _toggleGate = new(1, 1);

    /// <summary>Checks whether stopping or reloading <paramref name="package"/> would interrupt any running provider session.</summary>
    internal static bool WouldInterrupt(CodeAltaHost host, PluginModelProviderTypes? providerTypes, SourcePluginPackage? package)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (package is null || providerTypes is null) return false;
        var keys = host.PluginRuntime.ActivePlugins
            .Where(plugin => package.Matches(plugin.SourcePackage))
            .Select(static plugin => plugin.Descriptor.RuntimeKey)
            .ToHashSet(StringComparer.Ordinal);
        return HasRunningProviderSession(host, providerTypes, keys);
    }

    /// <summary>Checks whether disabling a built-in plugin would interrupt any running provider session.</summary>
    internal static bool WouldInterruptBuiltIn(CodeAltaHost host, PluginModelProviderTypes? providerTypes, string builtInId)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (providerTypes is null || string.IsNullOrWhiteSpace(builtInId)) return false;
        var keys = host.PluginRuntime.ActivePlugins
            .Where(plugin => plugin.SourcePackage is null
                && string.Equals(PluginContributionRegistry.PluginIdOf(plugin.Descriptor.RuntimeKey, null), builtInId, StringComparison.OrdinalIgnoreCase))
            .Select(static plugin => plugin.Descriptor.RuntimeKey)
            .ToHashSet(StringComparer.Ordinal);
        return HasRunningProviderSession(host, providerTypes, keys);
    }

    private static bool HasRunningProviderSession(CodeAltaHost host, PluginModelProviderTypes providerTypes, HashSet<string> runtimeKeys)
    {
        if (runtimeKeys.Count == 0) return false;
        var contributions = host.PluginRuntime.Registry.GetSnapshot()
            .Where(registration => runtimeKeys.Contains(registration.Handle.PluginRuntimeKey))
            .Select(static registration => registration.Contribution)
            .OfType<PluginModelProviderContribution>();
        var providers = providerTypes.GetProvidersOf(contributions);
        if (providers.Count == 0) return false;
        var providerSet = providers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return host.RuntimeService.ListOverview()
            .Any(session => session.Running && session.ProviderKey is { } key && providerSet.Contains(key));
    }

    private bool WouldInterruptPackage(SourcePluginPackage? package) => WouldInterrupt(_host, providerTypes, package);

    /// <summary>Reads the plugins of a profile directly from disk when no running node answers.</summary>
    internal static FleetPluginList ListOffline(CatalogOptions catalog, string? unavailableReason = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var problems = new List<string>();
        var builtIns = NodeBuiltInPlugins.For(catalog);
        var options = new PluginRuntimeManagerOptions
        {
            GlobalRoot = catalog.GlobalRoot,
            Config = catalog.Config,
            BuiltIns = builtIns,
            Frontend = PluginFrontends.Node,
            SafeMode = unavailableReason is not null || PluginRuntimeConfigResolver.IsSafeModeEnabled([]),
        };
        var inventory = PluginInventory.Resolve(options);
        var globalConfig = inventory.Config.GlobalConfig ?? new CodeAltaConfigDocument();
        AddInventoryProblems(inventory, problems);
        var resolver = new PluginRuntimeConfigResolver();
        var items = new List<FleetPluginInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in inventory.Entries)
        {
            seen.Add(entry.PackageId);
            var enabled = PluginRuntimeConfigResolver.ResolveSourcePlugin(entry.PackageId, entry.Root.Scope, globalConfig, projectConfig: null, safeMode: false).Enabled;
            items.Add(DescribeInventoryEntry(entry, status: null, enabled: enabled, runtimeStarted: false));
        }

        foreach (var builtIn in builtIns)
        {
            seen.Add(builtIn.Id);
            var enabled = resolver.ResolveBuiltInPlugin(builtIn, globalConfig, safeMode: false).Enabled;
            items.Add(new FleetPluginInfo(
                builtIn.Id,
                builtIn.DisplayName ?? builtIn.Id,
                Clean(builtIn.Description),
                "builtin",
                "builtin",
                enabled,
                enabled ? "stopped" : "disabled",
                CanBuild: false,
                CanToggle: false));
        }

        AddConfiguredOnlyEntries(globalConfig, seen, items, canToggle: false);
        return new FleetPluginList(false, Path.Combine(catalog.GlobalRoot, "plugins"), items, problems.Count > 0 ? problems : null)
        {
            UnavailableReason = unavailableReason,
        };
    }

    /// <inheritdoc />
    public Task<FleetPluginList> ListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(List());
    }

    private FleetPluginList List()
    {
        var pluginsDir = Path.Combine(_host.CatalogOptions.GlobalRoot, "plugins");
        if (!_host.PluginRuntime.IsStarted || _host.PluginRuntime.StartOptions is not { } startOptions)
        {
            return ListOffline(_host.CatalogOptions,
                unavailableReason: "This node runs without its plugins (--no-plugins or CODEALTA_DISABLE_PLUGINS=1).");
        }

        var problems = new List<string>();
        var hosted = _host.PluginRuntime.GetPackages(out var inventory);
        if (inventory is not null) AddInventoryProblems(inventory, problems);
        var globalConfig = inventory?.Config.GlobalConfig ?? new CodeAltaConfigDocument();
        var valid = inventory?.Config.Succeeded == true;

        var resolver = new PluginRuntimeConfigResolver();
        var active = _host.PluginRuntime.ActivePlugins;
        var allDiagnostics = _host.PluginRuntime.Diagnostics;
        var items = new List<FleetPluginInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in inventory?.Entries ?? [])
        {
            seen.Add(entry.PackageId);
            var status = entry.Package is { } pkg ? hosted.FirstOrDefault(row => pkg.Matches(row.Package)) : null;
            var enabled = status?.Enabled ?? PluginRuntimeConfigResolver.ResolveSourcePlugin(entry.PackageId, entry.Root.Scope, globalConfig, inventory?.Config.ProjectConfig, startOptions.SafeMode).Enabled;
            items.Add(DescribeInventoryEntry(entry, status, enabled, runtimeStarted: true));
        }

        foreach (var builtIn in startOptions.BuiltIns)
        {
            seen.Add(builtIn.Id);
            var descriptor = builtIn.CreateDescriptor();
            var enabled = resolver.ResolveBuiltInPlugin(builtIn, globalConfig, startOptions.SafeMode).Enabled;
            var isActive = active.Any(plugin => plugin.SourcePackage is null && string.Equals(plugin.Descriptor.RuntimeKey, descriptor.RuntimeKey, StringComparison.Ordinal));
            var builtInDiagnostics = allDiagnostics
                .Where(diagnostic => string.Equals(diagnostic.RuntimeKey, descriptor.RuntimeKey, StringComparison.Ordinal)
                    || (diagnostic.Path is null && string.Equals(diagnostic.PackageId, builtIn.Id, StringComparison.OrdinalIgnoreCase)))
                .Where(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Warning)
                .ToArray();
            var firstError = builtInDiagnostics.FirstOrDefault(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error);
            var state = isActive ? "running" : !enabled ? "disabled" : firstError is not null ? "failed" : "stopped";
            items.Add(new FleetPluginInfo(
                builtIn.Id,
                builtIn.DisplayName ?? builtIn.Id,
                Clean(builtIn.Description),
                "builtin",
                "builtin",
                enabled,
                state,
                CanBuild: false,
                CanToggle: true)
            {
                Detail = firstError is null ? null : Clean(firstError.Message),
                Diagnostics = FormatDiagnostics(builtInDiagnostics),
            });
        }

        AddConfiguredOnlyEntries(globalConfig, seen, items, canToggle: true);
        // A toggle writes one global key. An id alone cannot select one of several owners.
        var ambiguous = items.GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!valid || ambiguous.Contains(item.Id) || !FleetNodeService.IsPluginId(item.Id))
                items[index] = item with { CanToggle = false, CanBuild = false, Detail = item.Detail ??
                    (ambiguous.Contains(item.Id) ? "Several plugins share this id. Choose a unique id to manage it here." : null) };
        }
        return new FleetPluginList(true, pluginsDir, items, problems.Count > 0 ? problems : null);
    }

    /// <inheritdoc />
    public async Task<FleetPluginChangeResult> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        // Keep the snapshot, write, live application and any rollback together across concurrent control calls.
        await _toggleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApplyEnabledAsync(id, enabled, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    private async Task<FleetPluginChangeResult> ApplyEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        RequireStarted();
        var runtime = _host.PluginRuntime;
        var startOptions = runtime.StartOptions!;
        var hosted = runtime.GetPackages(out var inventory);
        var builtIn = startOptions.BuiltIns.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        var beforeConfig = RequireValidConfig(inventory);
        var globalEntry = inventory!.Find(PluginScope.Global, id);
        if (inventory.Find(PluginScope.Project, id) is not null || (globalEntry is not null && builtIn is not null))
            throw new NotSupportedException($"Plugin '{id}' has a project or conflicting owner. Its global setting cannot be changed here.");
        if (globalEntry is { Declaration: not null, Admission: not ExternalPluginAdmission.Verified })
            throw new NotSupportedException($"Git plugin '{id}' requires interactive verification and cannot be approved on a headless node.");
        if (globalEntry is { Package: null })
            throw new NotSupportedException($"Plugin '{id}' has no loadable source package on this node.");

        var configuredBefore = ConfiguredEnabled(beforeConfig, id);
        if (builtIn is null && globalEntry is null && beforeConfig.Plugins?.Keys.Contains(id, StringComparer.OrdinalIgnoreCase) != true)
            throw new KeyNotFoundException($"No plugin '{id}' was found on this node.");

        var globalPackage = globalEntry?.Package is { } pkg ? hosted.FirstOrDefault(status => pkg.Matches(status.Package)) : null;
        if (!enabled)
        {
            if ((builtIn is not null && WouldInterruptBuiltIn(_host, providerTypes, builtIn.Id))
                || (globalPackage is not null && WouldInterruptPackage(globalPackage.Package)))
            {
                throw new FleetException(FleetNodeErrorCodes.PluginRunning, null,
                    $"Plugin '{id}' has running provider sessions. Stop them before disabling it.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        SaveGlobalEnabled(id, enabled);

        PluginPackageChange change = PluginPackageChange.Unchanged;
        string? message = null;
        try
        {
            if (globalPackage is not null)
            {
                var result = await runtime.ReloadPackageAsync(globalPackage.Package, force: false, cancellationToken, WouldInterruptPackage).ConfigureAwait(false);
                change = result.Change;
                message = DescribeChangeFailure(result.Status, result.Change);
            }
            else if (builtIn is not null)
            {
                change = await runtime.ApplyBuiltInAsync(builtIn.Id, cancellationToken,
                    _ => WouldInterruptBuiltIn(_host, providerTypes, builtIn.Id)).ConfigureAwait(false);
                if (change == PluginPackageChange.StartFailed)
                    message = $"Built-in plugin '{builtIn.Id}' failed to start.";
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            RestoreGlobalEnabled(id, configuredBefore);
            if (exception is not PluginStopRefusedException) throw;
            throw new FleetException(FleetNodeErrorCodes.PluginRunning, null,
                $"Plugin '{id}' has running provider sessions. Stop them before disabling it.");
        }

        var updated = FindListedPlugin(id)
            ?? new FleetPluginInfo(id, id, null, builtIn is not null ? "builtin" : "config", builtIn is not null ? "builtin" : "global",
                enabled, enabled ? "stopped" : "disabled", CanBuild: false, CanToggle: true);
        return new FleetPluginChangeResult(ChangeName(change), updated, message);
    }

    /// <inheritdoc />
    public async Task<FleetPluginChangeResult> BuildAsync(string id, bool force, CancellationToken cancellationToken)
    {
        RequireStarted();
        var (entry, status) = ResolveBuildablePackage(id, allowVerifiedGit: false);
        if (!status.Enabled)
        {
            var disabledInfo = DescribeInventoryEntry(entry, status, enabled: false, runtimeStarted: true);
            return new FleetPluginChangeResult("disabled", disabledInfo, $"Plugin '{id}' is disabled. Enable it first.");
        }

        var built = await _host.PluginRuntime.BuildPackageAsync(status.Package, force, cancellationToken).ConfigureAwait(false);
        var info = DescribeInventoryEntry(entry, built, built.Enabled, runtimeStarted: true);
        var succeeded = built.Build is { Succeeded: true };
        var message = succeeded ? null : FirstError(built) ?? "The plugin build failed.";
        return new FleetPluginChangeResult(succeeded ? "built" : "build_failed", info, message);
    }

    /// <inheritdoc />
    public async Task<FleetPluginChangeResult> ReloadAsync(string id, bool force, CancellationToken cancellationToken)
    {
        RequireStarted();
        var (entry, status) = ResolveBuildablePackage(id, allowVerifiedGit: true);
        if (!status.Enabled)
            return new FleetPluginChangeResult("disabled", DescribeInventoryEntry(entry, status, false, true), $"Plugin '{id}' is disabled. Enable it first.");
        if (WouldInterruptPackage(status.Package))
        {
            throw new FleetException(FleetNodeErrorCodes.PluginRunning, null,
                $"Plugin '{id}' has running provider sessions. Stop them before reloading it.");
        }

        try
        {
            var result = await _host.PluginRuntime.ReloadPackageAsync(status.Package, force, cancellationToken, WouldInterruptPackage).ConfigureAwait(false);
            var info = DescribeInventoryEntry(entry, result.Status, result.Status.Enabled, runtimeStarted: true);
            return new FleetPluginChangeResult(ChangeName(result.Change), info, DescribeChangeFailure(result.Status, result.Change));
        }
        catch (PluginStopRefusedException)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginRunning, null,
                $"Plugin '{id}' has running provider sessions. Stop them before reloading it.");
        }
    }

    /// <inheritdoc />
    public async Task<FleetPluginRefreshResult> RefreshAsync(CancellationToken cancellationToken)
    {
        RequireStarted();
        try
        {
            var results = await _host.PluginRuntime.RefreshPackagesAsync(cancellationToken, WouldInterruptPackage).ConfigureAwait(false);
            var changes = results
                .Where(static result => result.Change is not (PluginPackageChange.Unchanged or PluginPackageChange.Disabled))
                .Select(static result => new FleetPluginRefreshItem(
                    result.Status.Package.PackageId,
                    result.Status.Package.Root.Scope == PluginScope.Project ? "project" : "global",
                    ChangeName(result.Change),
                    StateName(result.Status.State),
                    DescribeChangeFailure(result.Status, result.Change)))
                .ToArray();
            var unchanged = results.Count(static result => result.Change is PluginPackageChange.Unchanged or PluginPackageChange.Disabled);
            return new FleetPluginRefreshResult(changes, unchanged);
        }
        catch (PluginConfigurationException)
        {
            throw InvalidConfig();
        }
        catch (PluginStopRefusedException)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginRunning, null,
                "Refreshing plugins would stop running provider sessions. Stop them first.");
        }
    }

    /// <summary>Toggles a plugin in global <c>config.toml</c> when no node is running on the profile.</summary>
    internal static FleetPluginInfo SetEnabledOffline(CatalogOptions catalog, string id, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var store = new CodeAltaConfigStore(catalog);
        var list = ListOffline(catalog);
        if (list.Problems is { Count: > 0 }) throw new InvalidDataException(list.Problems[0]);
        var matches = list.Plugins.Where(plugin => string.Equals(plugin.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1) throw new NotSupportedException($"Several plugins share id '{id}'.");
        var match = matches.FirstOrDefault()
            ?? throw new KeyNotFoundException($"No plugin '{id}' was found in this profile.");
        if (match.Origin == "git" && !string.Equals(match.Admission, nameof(ExternalPluginAdmission.Verified), StringComparison.Ordinal))
            throw new NotSupportedException($"Git plugin '{id}' requires interactive verification and cannot be approved on a headless node.");
        if (match.Origin == "local" && match.Path is null) throw new NotSupportedException($"Plugin '{id}' is unavailable.");
        store.EnsureGlobalConfigExists();
        store.SaveGlobalPluginEnabled(id, enabled);
        return match with { Enabled = enabled, State = enabled ? "stopped" : "disabled" };
    }

    private (PluginInventoryEntry Entry, PluginPackageStatus Status) ResolveBuildablePackage(string id, bool allowVerifiedGit)
    {
        var hosted = _host.PluginRuntime.GetPackages(out var inventory);
        RequireValidConfig(inventory);
        var entries = inventory!.Entries
            .Where(entry => string.Equals(entry.PackageId, id, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (entries.Length > 1 || _host.PluginRuntime.StartOptions!.BuiltIns.Any(builtIn => string.Equals(builtIn.Id, id, StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException($"Plugin '{id}' is built in or has multiple owners. Choose a unique source plugin id.");
        if (entries.Length == 0)
        {
            throw new KeyNotFoundException($"No source plugin '{id}' was found on this node.");
        }

        var entry = entries[0];
        if (entry.Root.Inherited) throw new NotSupportedException($"Plugin '{id}' is inherited. Manage it in its own project.");
        if (entry.Declaration is not null)
        {
            if (entry.Admission != ExternalPluginAdmission.Verified || entry.Package is null)
                throw new NotSupportedException($"Git plugin '{id}' requires interactive verification and cannot be built or approved on a headless node.");
            if (!allowVerifiedGit)
                throw new NotSupportedException($"Git plugin '{id}' is managed from Git and cannot be built as a local source plugin.");
        }

        if (entry.Package is not { } package)
            throw new NotSupportedException($"Plugin '{id}' has no loadable source package on this node.");

        var status = hosted.FirstOrDefault(row => package.Matches(row.Package))
            ?? throw new KeyNotFoundException($"Source plugin '{id}' is not loaded by this node.");
        return (entry, status);
    }

    private void RequireStarted()
    {
        if (!_host.PluginRuntime.IsStarted || _host.PluginRuntime.StartOptions is null)
            throw new FleetException(FleetNodeErrorCodes.PluginsUnavailable, null, "This node runs without its plugins (--no-plugins or CODEALTA_DISABLE_PLUGINS=1).");
    }

    private void SaveGlobalEnabled(string id, bool enabled)
    {
        try
        {
            _store.SaveGlobalPluginEnabled(id, enabled);
        }
        catch (Exception exception) when (exception is TomlException or InvalidDataException or InvalidOperationException or FormatException)
        {
            throw InvalidConfig();
        }
    }

    private void RestoreGlobalEnabled(string id, bool? previous)
    {
        if (previous is { } value) _store.SaveGlobalPluginEnabled(id, value);
        else _store.RemoveGlobalPluginEnabled(id);
    }

    private FleetPluginInfo? FindListedPlugin(string id)
        => List().Plugins.FirstOrDefault(plugin => string.Equals(plugin.Id, id, StringComparison.OrdinalIgnoreCase));

    private static FleetPluginInfo DescribeInventoryEntry(PluginInventoryEntry entry, PluginPackageStatus? status, bool enabled, bool runtimeStarted)
    {
        var isGit = entry.Declaration is not null;
        var scope = entry.Root.Scope == PluginScope.Project ? "project" : "global";
        var running = status?.Plugins.Count == 1 ? status.Plugins[0] : null;
        var name = Clean(running?.DisplayName) ?? DisplayNameOf(entry.PackageId);
        // Listing never sends arbitrary sidecar text (a README can also be a link outside the package).
        var description = Clean(running?.Description);
        var version = Clean(running?.Version);
        var path = !isGit ? entry.Package?.PackageDirectory : null;

        if (isGit)
        {
            var admission = entry.Admission == ExternalPluginAdmission.None ? "Invalid" : entry.Admission.ToString();
            var verified = entry.Admission == ExternalPluginAdmission.Verified && entry.Package is not null;
            var state = !verified
                ? (entry.Admission == ExternalPluginAdmission.None ? "failed" : "approval_required")
                : !runtimeStarted ? (enabled ? "stopped" : "disabled")
                : status is null ? "stopped" : StateName(status.State);
            var detail = !verified
                ? (entry.Admission == ExternalPluginAdmission.None
                    ? Clean(entry.Diagnostic?.Message) ?? "Invalid Git plugin declaration."
                    : Clean(entry.Diagnostic?.Message) is { } diag
                        ? $"{diag} Git plugins require interactive verification and cannot be approved on a headless node."
                        : "Git plugins require interactive verification and cannot be approved on a headless node.")
                : DescribePackageDetail(status, entry.Diagnostic);
            return new FleetPluginInfo(
                entry.PackageId,
                name,
                description,
                "git",
                scope,
                enabled,
                state,
                CanBuild: false,
                CanToggle: runtimeStarted && verified && entry.Root.Scope == PluginScope.Global)
            {
                Version = version,
                Detail = detail,
                Errors = FormatErrors(status),
                Diagnostics = FormatDiagnostics(status?.Diagnostics),
                Repo = Clean(entry.Declaration?.Spec?.Git),
                Admission = admission,
            };
        }

        var localState = entry.Package is null ? "failed" : !runtimeStarted ? (enabled ? "stopped" : "disabled") : status is null ? "stopped" : StateName(status.State);
        return new FleetPluginInfo(
            entry.PackageId,
            name,
            description,
            "local",
            scope,
            enabled,
            localState,
            CanBuild: runtimeStarted && status is not null && enabled && !entry.Root.Inherited,
            CanToggle: runtimeStarted && status is not null && entry.Root.Scope == PluginScope.Global)
        {
            Version = version,
            Path = path,
            SourceChanged = status?.SourceChanged ?? false,
            Detail = DescribePackageDetail(status, entry.Diagnostic),
            Errors = FormatErrors(status),
            Diagnostics = FormatDiagnostics(status?.Diagnostics),
        };
    }

    private static string? DescribePackageDetail(PluginPackageStatus? status, PluginRuntimeDiagnostic? inventoryDiagnostic)
    {
        if (inventoryDiagnostic is not null) return Clean(inventoryDiagnostic.Message);
        if (status is null) return null;
        if (status.State == PluginPackageState.Unsupported)
            return "This plugin does not target CodeAlta Node: include PluginFrontends.Node or PluginFrontends.Cli in its [Plugin] attribute.";
        return FirstError(status);
    }

    private static string? DescribeChangeFailure(PluginPackageStatus status, PluginPackageChange change) => change switch
    {
        PluginPackageChange.BuildFailed => FirstError(status) ?? "The plugin build failed.",
        PluginPackageChange.StartFailed => FirstError(status) ?? "The plugin failed to start.",
        _ => null,
    };

    private static string? FirstError(PluginPackageStatus status)
    {
        var buildError = status.Build is { Succeeded: false } build
            ? build.Diagnostics.FirstOrDefault(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error)
            : null;
        if (buildError is not null) return FormatBuildDiagnostic(buildError);
        var runtimeError = status.Diagnostics.FirstOrDefault(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error);
        return runtimeError is null ? null : Clean(runtimeError.Message);
    }

    private static IReadOnlyList<string>? FormatErrors(PluginPackageStatus? status)
    {
        if (status?.Build is not { Succeeded: false } build) return null;
        var errors = build.Diagnostics
            .Where(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error)
            .Take(MaximumErrors)
            .Select(FormatBuildDiagnostic)
            .ToArray();
        return errors.Length > 0 ? errors : null;
    }

    private static string FormatBuildDiagnostic(PluginBuildDiagnostic diagnostic)
        => Clean(diagnostic.LineNumber > 0
            ? $"{diagnostic.File}({diagnostic.LineNumber},{diagnostic.ColumnNumber}): error {diagnostic.Code}: {diagnostic.Message}"
            : $"error {diagnostic.Code}: {diagnostic.Message}")!;

    private static IReadOnlyList<string>? FormatDiagnostics(IReadOnlyList<PluginRuntimeDiagnostic>? diagnostics)
    {
        if (diagnostics is not { Count: > 0 }) return null;
        var list = diagnostics
            .Where(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Warning)
            .Select(static diagnostic => Clean($"{diagnostic.Severity}/{diagnostic.Source}: {diagnostic.Message}"))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaximumDiagnostics)
            .ToArray();
        return list.Length > 0 ? list : null;
    }

    private static void AddInventoryProblems(PluginInventory inventory, List<string> problems)
    {
        foreach (var diagnostic in inventory.Diagnostics.Where(static diagnostic => diagnostic.PackageId is null))
        {
            if (Clean(diagnostic.Message) is { } message) problems.Add(message);
        }
    }

    private static void AddConfiguredOnlyEntries(CodeAltaConfigDocument globalConfig, HashSet<string> seen, List<FleetPluginInfo> items, bool canToggle)
    {
        if (globalConfig.Plugins is not { Count: > 0 } configured) return;
        foreach (var pair in configured.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!FleetNodeService.IsPluginId(pair.Key) || !seen.Add(pair.Key)) continue;
            var enabled = pair.Value?.Enabled ?? true;
            items.Add(new FleetPluginInfo(
                pair.Key,
                DisplayNameOf(pair.Key),
                null,
                "config",
                "global",
                enabled,
                enabled ? "stopped" : "disabled",
                CanBuild: false,
                CanToggle: canToggle));
        }
    }

    private static CodeAltaConfigDocument RequireValidConfig(PluginInventory? inventory)
        => inventory?.Config is { Succeeded: true, GlobalConfig: { } config } ? config
            : throw InvalidConfig();

    private static FleetException InvalidConfig()
        => new(FleetErrorCodes.InvalidParams, null, "Fix the plugin configuration errors in config.toml before changing plugins.");

    private static bool? ConfiguredEnabled(CodeAltaConfigDocument document, string id)
        => document.Plugins?.FirstOrDefault(pair => string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase)).Value?.Enabled;

    private static string StateName(PluginPackageState state) => state switch
    {
        PluginPackageState.Running => "running",
        PluginPackageState.Disabled => "disabled",
        PluginPackageState.Failed => "failed",
        PluginPackageState.Unsupported => "unsupported",
        _ => "stopped",
    };

    private static string ChangeName(PluginPackageChange change) => change switch
    {
        PluginPackageChange.Started => "started",
        PluginPackageChange.Reloaded => "reloaded",
        PluginPackageChange.Stopped => "stopped",
        PluginPackageChange.BuildFailed => "build_failed",
        PluginPackageChange.StartFailed => "start_failed",
        PluginPackageChange.Disabled => "disabled",
        _ => "unchanged",
    };

    private static string DisplayNameOf(string id)
    {
        var words = string.Join(' ', id.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries));
        return words.Length == 0 ? id : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string? Clean(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var text = new string([.. message.Where(static character => !char.IsControl(character)).Take(MaximumTextLength)]).Trim();
        return text.Length == 0 ? null : text;
    }
}
