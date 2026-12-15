using CodeAlta.Catalog;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;
using Tomlyn;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The plugins of the Settings page: lists them from what is on disk (source packages under the global and
/// project plugin folders, plus plugin ids named in configuration) with what the running host did with each,
/// saves plugin enablement in the global or project configuration, creates a source plugin, builds one
/// again in the running host, and removes one: its folder is moved to the trash of the system.
/// </summary>
/// <remarks>
/// The page lists the built-in plugins itself, so one is returned here only when configuration names
/// it. Enablement can be saved for any well-formed plugin id; a source plugin or a built-in plugin of the running
/// host is started or stopped at once, and the plugin runtime reads the rest when the host starts.
/// </remarks>
[NeoRpcService("plugins", Version = 1)]
internal sealed partial class PluginsService
{
    /// <summary>Largest number of plugins returned by one listing.</summary>
    internal const int MaximumPlugins = 256;

    /// <summary>The most compiler errors listed for one plugin.</summary>
    internal const int MaximumErrors = 5;

    /// <summary>The most tags listed for one plugin.</summary>
    internal const int MaximumTags = 8;

    private const int MaximumIdLength = 128;
    private const int MaximumDescriptionLength = 512;
    private const string InheritedScope = "Inherited";
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly ProjectCatalog? _projects;
    private readonly CodeAltaConfigStore? _store;
    private readonly string? _epoch;
    private readonly PluginRuntimeManager? _runtime;
    private readonly IDesktopFileTrash _trash;
    private readonly PluginManagementModelBuilder _builder = new();
    private readonly Lock _gate = new();

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal PluginsService()
    {
        _trash = new DesktopFileTrash();
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="projects">The host's project catalog; its global root holds the configuration and global plugins.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="runtime">The host's plugin runtime, which says what was started and loads a plugin again; null leaves that out.</param>
    /// <param name="trash">Where the folder of a removed plugin goes; the trash of the system by default.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal PluginsService(ProjectCatalog projects, string epoch, PluginRuntimeManager? runtime = null, IDesktopFileTrash? trash = null)
    {
        _trash = trash ?? new DesktopFileTrash();
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _projects = projects;
        _store = new CodeAltaConfigStore(projects.Options);
        _epoch = epoch;
        _runtime = runtime;
    }

    /// <summary>Gets the provider types of the running plugins and their providers; null for a host without them.</summary>
    internal CodeAlta.Hosting.PluginModelProviderTypes? ProviderTypes { get; init; }

    /// <summary>Lists what the sessions of the runtime are doing now; null for a host without sessions.</summary>
    internal Func<IReadOnlyList<CodeAlta.Orchestration.Runtime.SessionRuntimeOverview>>? Sessions { get; init; }

    /// <summary>
    /// Counts the sessions that run now with a provider of a plugin (an agent of the ACP plugin, for instance): turning
    /// the plugin off or building it again stops their turns, which the page asks about first.
    /// </summary>
    [NeoRpcMethod("providerSessions")]
    public PluginsProviderSessionsResponse ProviderSessions(PluginsProviderSessionsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_runtime is null || ProviderTypes is null || Sessions is not { } sessions) return new("unavailable", 0, []);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", 0, []);
        if (!ValidId(request.Id)) return new("invalid", 0, []);
        var providers = Providers(request.Id!, request.Scope, request.Key);
        if (providers.Count == 0) return new("ok", 0, []);
        var running = sessions().Where(session => session.Running && session.ProviderKey is { } key && providers.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray();
        return new("ok", running.Length, [.. running.Select(static session => session.ProviderKey!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Take(16)]);
    }

    /// <summary>Lists discovered source plugins and configured plugin ids with their enablement.</summary>
    [NeoRpcMethod("list")]
    public async Task<PluginsListResponse> ListAsync(PluginsListRequest request, CancellationToken cancellationToken)
    {
        var listing = await ListInventoryAsync(request, cancellationToken).ConfigureAwait(false);
        if (listing.Status != "ok") return listing;
        return listing with
        {
            Verification = CanManage ? await CheckVerificationAsync(cancellationToken).ConfigureAwait(false) : null,
            Review = LiveReview(),
        };
    }

    private async Task<PluginsListResponse> ListInventoryAsync(PluginsListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PluginsListResponse Failed(string status) => new(status, request.ProjectId, [], 0);
        if (_projects is null || _store is null) return Failed("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Failed("stale_epoch");
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return Failed(project.Status);
        try
        {
            // What cannot be read is named and the rest is listed: one file or one folder hides nothing else.
            var problems = new List<PluginsProblem>();
            CodeAltaConfigDocument global;
            CodeAltaConfigDocument? local = null, effective = null, inherited = null;
            lock (_gate)
            {
                global = Configuration(_store.LoadGlobal, _projects.Options.ConfigPath, PluginScope.Global, problems);
                if (project.Root is { } projectRoot)
                {
                    var ownFile = Path.Combine(projectRoot, ".alta", "config.toml");
                    (effective, local, inherited) = _store.LoadProject(projectRoot, ProjectResourceRoots.Inherited(project.Project), (path, exception) =>
                        problems.Add(new("config", path, Clean(exception.GetBaseException().Message), SameDirectory(path, ownFile) ? "Project" : InheritedScope)));
                }
            }

            var options = InventoryOptions(project.Project);
            var inventory = PluginInventory.Resolve(options, new PluginRuntimeConfigLoadResult
            {
                Succeeded = true, GlobalConfig = global, ProjectConfig = effective,
            });
            foreach (var problem in inventory.Diagnostics.Where(static diagnostic => diagnostic.PackageId is null))
            {
                var root = PluginRuntimeManager.BuildRoots(options).First(item => item.RootPath == problem.Path);
                problems.Add(new("folder", root.RootPath, Clean(problem.Message), root.Inherited ? InheritedScope : root.Scope.ToString()));
            }

            // The page supplies its own built-in rows. Their IDs still participate in admission.
            var entries = _builder.Build([], inventory, safeMode: options.SafeMode);
            // What the running host did with the packages of its own folders, by the file of each.
            var hosted = new Dictionary<string, PluginPackageStatus>(PathComparer);
            var runtimeKnown = _runtime is not null;
            try
            {
                foreach (var package in _runtime?.GetPackages() ?? []) hosted.TryAdd(package.Package.EntryFilePath, package);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                // The plugins are listed without what the host did with them.
                Log(exception, "The running plugins could not be listed");
                runtimeKnown = false;
                hosted.Clear();
                problems.Add(new("runtime", null, Clean(exception.Message)));
            }

            var checks = inventory.Entries.Any(entry => entry.Declaration is not null) ? GitRows(options.ProjectContext) : [];
            var plugins = new List<PluginsEntry>();
            var omitted = 0;
            foreach (var entry in entries)
            {
                var discovered = entry.State != PluginManagementState.UnknownConfig;
                var fromAncestor = discovered ? entry.Source?.Root.Inherited == true
                    : entry.PluginId is { } configuredId && inherited?.Plugins?.ContainsKey(configuredId) == true
                        && local?.Plugins?.ContainsKey(configuredId) != true && global.Plugins?.ContainsKey(configuredId) != true;
                if (!ValidId(entry.PluginId))
                {
                    // A package whose folder name is no plugin id is named with its folder; an id of configuration is counted.
                    if (discovered && Path.GetDirectoryName(entry.SourcePath) is { } skipped) problems.Add(new("name", skipped, null, fromAncestor ? InheritedScope : entry.Scope.ToString()));
                    else omitted++;
                    continue;
                }

                if (plugins.Count == MaximumPlugins)
                {
                    omitted++;
                    continue;
                }

                var id = entry.PluginId!;
                var enabledGlobal = Configured(global, id);
                var enabledProject = Configured(local, id);
                var enabled = discovered ? entry.Enabled : enabledGlobal ?? Configured(effective, id) ?? true;
                var status = entry.SourcePath is { } source ? hosted.GetValueOrDefault(source) : null;
                if (status is not null && !status.Package.Matches(entry.Source?.Package)) status = null;
                // A package the host does not load (the one of another project) is not started.
                var (runtime, message) = !runtimeKnown || !discovered || !enabled ? (null, null) : status is null ? ("stopped", null) : RuntimeState(status);
                if (entry.Source?.Diagnostic is { } diagnostic) message = Clean(diagnostic.Message);
                var folder = entry.Source?.Package?.Origin.Kind == PluginOriginKind.Local && !fromAncestor ? new PluginFolder(entry.Scope == PluginScope.Project ? request.ProjectId : null, id) : (PluginFolder?)null;
                // A plugin that runs says its own name and what it does; the README of its package otherwise.
                var running = status?.Plugins.Count == 1 ? status.Plugins[0] : null;
                var description = Text(running?.Description) ?? (discovered ? Describe(entry.ReadmePath) : null);
                var directory = discovered ? Path.GetDirectoryName(entry.SourcePath) : null;
                // How its card looks: what the plugin says while it runs, what its source says otherwise.
                var written = running is null && entry.SourcePath is not null ? PluginPresentation.ReadSource(entry.SourcePath) : default;
                var git = entry.Source?.Declaration is { } claim
                    ? GitInfo(entry.Source, checks.FirstOrDefault(row => row.Entry.Declaration == claim && row.Entry.Origin == entry.Source.Origin), status) : null;
                if (git is not null && enabled && _runtime?.ActivePlugins.Any(p => p.SourcePackage is { } active
                    && active.Root.Scope == entry.Scope && active.PackageId == id && active.Origin.OwnerRoot == entry.Source!.Origin.OwnerRoot
                    && active.Origin.Generation != entry.Source.Origin.Generation) == true) runtime = "previous";
                plugins.Add(new(id, Text(running?.DisplayName) ?? entry.DisplayName, description, discovered ? "Source" : "Config",
                    fromAncestor ? InheritedScope : entry.Scope.ToString(), enabledGlobal, enabledProject, enabled,
                    discovered ? entry.State.ToString() : enabled ? "Configured" : nameof(PluginManagementState.Disabled), runtime, message,
                    folder?.Id, git is null ? directory : null, status is not null, status?.SourceChanged ?? false, Errors(status))
                {
                    Origin = git is not null ? "git" : discovered ? "local" : "config",
                    Git = git,
                    DisabledByRepository = (entry.Scope == PluginScope.Project || fromAncestor) && Configured(inherited, id) == false,
                    Icon = running is null ? written.Icon : PluginPresentation.Icon(running.Icon),
                    Color = running is null ? written.Color : PluginPresentation.Color(running.Color),
                    Version = running is null ? written.Version : Text(running.Version),
                    Author = running is null ? written.Author : Text(running.Authors.FirstOrDefault()),
                    Tags = running?.Tags is { Count: > 0 } tags ? [.. tags.Take(MaximumTags).Select(Clean)] : null,
                    Image = directory is null ? null : PluginPresentation.FindImage(directory)?.Token,
                });
            }

            return new("ok", request.ProjectId, plugins, omitted, problems)
            {
                GlobalConfig = CanManage && !options.Config.IgnoreUserConfig ? _store.ConfigPath : null,
                ProjectConfig = CanManage && project.Root is { } rootPath && !_store.IsGlobalConfigOfProject(rootPath) ? Path.Combine(rootPath, ".alta", "config.toml") : null,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log(exception, "The plugins could not be listed");
            return Failed("read_failed");
        }
    }

    // The configuration of a scope; an empty one, and the file named, when the file cannot be read or parsed: the
    // plugins are then listed as if it said nothing of them.
    private static CodeAltaConfigDocument Configuration(Func<CodeAltaConfigDocument> load, string path, PluginScope scope, List<PluginsProblem> problems)
    {
        try
        {
            return load();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The parser says where; the system says why a file being written cannot be opened.
            problems.Add(new("config", path, Clean(exception.GetBaseException().Message), scope.ToString()));
            return new CodeAltaConfigDocument();
        }
    }

    private static bool SameDirectory(string left, string right)
        => PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));

    // The exception only: its message may name a path, and nothing of a file is written.
    private static void Log(Exception exception, string message)
    {
        if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop.Rpc").Error(exception, message);
    }

    /// <summary>Saves the enablement override of one plugin id in the global or project configuration.</summary>
    [NeoRpcMethod("setEnabled")]
    public async Task<PluginsMutationResponse> SetEnabledAsync(PluginsSetEnabledRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null || _store is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (IsInheritedScope(request.Scope)) return new("read_only", null);
        var projectScope = string.Equals(request.Scope, "Project", StringComparison.OrdinalIgnoreCase);
        if (!projectScope && !string.Equals(request.Scope, "Global", StringComparison.OrdinalIgnoreCase)) return new("invalid", "The scope must be Global or Project.");
        if (!ValidId(request.Id)) return new("invalid", "A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-' (at most 128).");
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return new(project.Status, null);
        if (projectScope && project.Root is null) return new("invalid", "The project scope requires a project.");
        var selectedScope = projectScope ? PluginScope.Project : PluginScope.Global;
        var selected = FindClaim(project.Project, selectedScope, request.Id!);
        if (selected is { Declaration: not null } external)
        {
            if (external.Root.Inherited || external.Admission != ExternalPluginAdmission.Verified || !CanManage
                || !MatchesKey(external, request.Key)) return new("read_only", null);
        }
        else if (request.Key is not null) return new("stale", null);
        bool StillSelected()
        {
            var current = FindClaim(project.Project, selectedScope, request.Id!);
            return current?.Origin == selected?.Origin && current?.Declaration == selected?.Declaration;
        }
        var guard = request.Enabled ? default : await ProtectAsync(request.Id!, projectScope ? "Project" : null, project.Root,
            cancellationToken, StillSelected).ConfigureAwait(false);
        if (guard.Refusal is { } refusal) return new(refusal.Status, refusal.Reason);
        try
        {
            lock (_gate)
            {
                if (projectScope)
                {
                    var inherited = ProjectResourceRoots.Inherited(project.Project);
                    // The write targets the child alone; unreadable ancestors contribute nothing, as in the listing.
                    if (inherited.Count > 0 && (FindProjectClaim(project.Project, request.Id!)?.Root.Inherited == true
                        || Configured(_store.LoadProject(inherited[0], [.. inherited.Skip(1)], static (_, _) => { }).Effective, request.Id!) == false))
                        return new("read_only", null);
                    _store.SaveProjectPluginEnabled(project.Root!, request.Id!, request.Enabled);
                }
                else
                {
                    // A missing global file means the bundled template, exactly as the configuration editor reads it.
                    _store.EnsureGlobalConfigExists();
                    _store.SaveGlobalPluginEnabled(request.Id!, request.Enabled);
                }
            }
        }
        catch (Exception exception) when (exception is TomlException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return new("config_invalid", null); // The file does not parse and is left as it is.
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new("write_failed", null);
        }

        // Only the startup chain runs. An ancestor switch applies even to a nearer package of the same ID.
        var applied = false;
        var startup = _runtime?.StartOptions?.ProjectContext;
        var affectsStartup = startup is not null && project.Root is { } path
            && (SameDirectory(startup.ProjectPath, path) || startup.InheritedRoots.Any(root => SameDirectory(root, path)));
        foreach (var package in Hosted().Where(package => string.Equals(package.Package.PackageId, request.Id, StringComparison.OrdinalIgnoreCase)
            && (!projectScope || (affectsStartup && package.Package.Root.Scope == PluginScope.Project))))
        {
            try
            {
                await _runtime!.ReloadPackageAsync(package.Package, force: false, cancellationToken, guard.RefuseStop ?? WouldInterrupt).ConfigureAwait(false);
                applied = true;
            }
            catch (PluginStopRefusedException) { return new("stale", null); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // The host is closing: the saved configuration is read at the next start.
            }
        }

        // A built-in plugin of the running host follows as well; the global configuration alone turns one on or off.
        if (!projectScope && _runtime?.StartOptions?.BuiltIns.Any(builtIn => string.Equals(builtIn.Id, request.Id, StringComparison.OrdinalIgnoreCase)) == true)
        {
            try
            {
                await _runtime.ApplyBuiltInAsync(request.Id!, cancellationToken, guard.RefuseStop).ConfigureAwait(false);
                applied = true;
            }
            catch (PluginStopRefusedException) { return new("stale", null); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // The host is closing: the saved configuration is read at the next start.
            }
        }

        return new("ok", null, applied);
    }

    /// <summary>
    /// Builds a source plugin again and replaces its running plugins, or starts it. When the build fails, what
    /// ran keeps running and the answer is <c>build_failed</c> with the first error.
    /// </summary>
    [NeoRpcMethod("reload")]
    public async Task<PluginsMutationResponse> ReloadAsync(PluginsPackageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null || _runtime is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        var (status, root) = await RootAsync(request.ProjectId, request.Scope, cancellationToken).ConfigureAwait(false);
        if (root is null) return new(status, null);
        if (!ValidId(request.Id)) return new("invalid", null);
        var claim = await ClaimAsync(request, cancellationToken).ConfigureAwait(false);
        if (claim?.Declaration is not null && (!CanManage || !MatchesKey(claim, request.Key) || claim.Package is null)
            || claim?.Declaration is null && request.Key is not null) return new("read_only", null);
        var file = claim?.Package?.EntryFilePath ?? Path.Combine(root.RootPath, request.Id!, "plugin.cs");
        if (claim?.Declaration is null && PluginInventory.IsManagedPath(_projects.Options.GlobalRoot, file)) return new("read_only", null);
        if (claim?.Root.Inherited == true || !File.Exists(file)) return new("unknown", null);
        if (Hosted().FirstOrDefault(package => PathComparer.Equals(package.Package.EntryFilePath, Path.GetFullPath(file))) is not { } hosted)
        {
            // Plugins that were not started for this run, or a plugin of a project the host was not started in.
            return new(_runtime.StartOptions is null ? "unavailable" : "not_loaded", null);
        }

        var guard = await ProtectAsync(request.Id!, root.Scope.ToString(), root.ProjectPath, cancellationToken,
            () => Hosted().Any(p => p.Package.Matches(hosted.Package))).ConfigureAwait(false);
        if (guard.Refusal is { } refusal) return new(refusal.Status, refusal.Reason);
        try
        {
            var result = await _runtime.ReloadPackageAsync(hosted.Package, force: false, cancellationToken, guard.RefuseStop).ConfigureAwait(false);
            return result.Change switch
            {
                PluginPackageChange.BuildFailed => new("build_failed", Errors(result.Status).FirstOrDefault() ?? RuntimeState(result.Status).Message),
                PluginPackageChange.StartFailed => new("start_failed", RuntimeState(result.Status).Message),
                PluginPackageChange.Disabled or PluginPackageChange.Stopped => new("disabled", null),
                _ => new("ok", null, true),
            };
        }
        catch (PluginStopRefusedException) { return new("stale", null); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            return new("unavailable", null);
        }
    }

    /// <summary>
    /// Creates a source plugin with a first <c>plugin.cs</c>, in the plugin folder of the user or of a project,
    /// and starts it when the running host loads that folder.
    /// </summary>
    [NeoRpcMethod("create")]
    public async Task<PluginsCreateResponse> CreateAsync(PluginsCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PluginsCreateResponse Refused(string status, string? message = null) => new(status, message, null, null, null);
        if (_projects is null) return Refused("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Refused("stale_epoch");
        var (status, root) = await RootAsync(request.ProjectId, request.Scope, cancellationToken).ConfigureAwait(false);
        if (root is null) return Refused(status);
        if (request.Description is { Length: > MaximumDescriptionLength }) return Refused("invalid", "The description is too long.");
        var created = SourcePluginScaffold.Create(root, request.Id?.Trim(), displayName: null, request.Description);
        if (created.Package is not { } package)
        {
            return Refused(created.Error == "invalid_id" ? "invalid" : created.Error!, created.Error == "write_failed" ? null : created.Message);
        }

        if (Hosted().FirstOrDefault(found => PathComparer.Equals(found.Package.EntryFilePath, package.EntryFilePath)) is { } hosted)
        {
            try
            {
                await _runtime!.ReloadPackageAsync(hosted.Package, force: false, cancellationToken, WouldInterrupt).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // The host is closing: the plugin is started the next time.
            }
        }

        return new("ok", null, PluginFolder.Of(package, request.ProjectId).Id, package.PackageDirectory, package.PackageId);
    }

    /// <summary>
    /// Removes a source plugin: its plugins are stopped in the running host, its folder is moved to the trash of
    /// the system, and the entry of the configuration of its scope that turns it on or off is dropped. A plugin
    /// that ships with CodeAlta has no folder and is never removed. Answers <c>unknown</c> for a package that is
    /// not there, and <c>trash_unavailable</c> or <c>trash_failed</c> when nothing was moved: the plugin then
    /// runs as before.
    /// </summary>
    [NeoRpcMethod("delete", TimeoutMilliseconds = 120_000)]
    public async Task<PluginsMutationResponse> DeleteAsync(PluginsPackageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null || _store is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        var (status, root) = await RootAsync(request.ProjectId, request.Scope, cancellationToken).ConfigureAwait(false);
        if (root is null) return new(status, null);
        if (!ValidId(request.Id)) return new("invalid", null);
        var id = request.Id!;
        var folder = Path.Combine(root.RootPath, id);
        if (request.Key is not null || (await ClaimAsync(request, cancellationToken).ConfigureAwait(false))?.Declaration is not null
            || PluginInventory.IsManagedPath(_projects.Options.GlobalRoot, folder)
            || PluginInventory.IsManagedPath(_projects.Options.GlobalRoot, Path.Combine(folder, "plugin.cs"))) return new("read_only", null);
        var file = Path.GetFullPath(Path.Combine(folder, "plugin.cs"));
        if (!File.Exists(file)) return new("unknown", null);
        if (!_trash.Available) return new("trash_unavailable", null);
        var guard = await ProtectAsync(id, root.Scope.ToString(), root.ProjectPath, cancellationToken,
            () => !PluginInventory.IsManagedPath(_projects.Options.GlobalRoot, file)).ConfigureAwait(false);
        if (guard.Refusal is { } refusal) return new(refusal.Status, refusal.Reason);

        // Stopped first, as turning it off does: nothing of it runs while its folder goes.
        var hosted = Hosted().FirstOrDefault(package => PathComparer.Equals(package.Package.EntryFilePath, file));
        var stopped = false;
        if (hosted is not null)
        {
            try
            {
                await _runtime!.StopPackageAsync(hosted.Package, cancellationToken, guard.RefuseStop).ConfigureAwait(false);
                stopped = true;
            }
            catch (PluginStopRefusedException) { return new("stale", null); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // The host is closing: nothing of the plugin is started the next time.
            }
        }

        // Not under the gate: the system may ask a question before it moves something.
        if (!await _trash.MoveAsync(folder, CancellationToken.None).ConfigureAwait(false))
        {
            if (stopped) await RestartAsync(hosted!.Package).ConfigureAwait(false);
            return new("trash_failed", null);
        }

        // The switch of a plugin that ships with CodeAlta under the same id is not the one of this package.
        if (!(_runtime?.StartOptions?.BuiltIns.Any(builtIn => string.Equals(builtIn.Id, id, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            try
            {
                lock (_gate)
                {
                    if (root.Scope == PluginScope.Project) _store.RemoveProjectPluginEnabled(root.ProjectPath!, id);
                    else _store.RemoveGlobalPluginEnabled(id);
                }
            }
            catch (Exception exception) when (exception is TomlException or InvalidDataException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException)
            {
                // The package is gone. A file that cannot be written keeps its entry, which the list shows as an id of configuration.
                Log(exception, "The configuration entry of a removed plugin was not dropped");
            }
        }

        return new("ok", null, stopped);
    }

    // The folder was not moved: what was stopped for the removal runs again.
    private async Task RestartAsync(SourcePluginPackage package)
    {
        try
        {
            await _runtime!.ReloadPackageAsync(package, force: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or IOException or UnauthorizedAccessException)
        {
            Log(exception, "A plugin that was not removed was not started again");
        }
    }

    /// <summary>
    /// Reads the picture of the card of a source package: the file <c>plugin.webp</c>, <c>plugin.png</c> or
    /// <c>plugin.jpg</c> of its folder, in base64 with its media type.
    /// </summary>
    [NeoRpcMethod("image")]
    public async Task<PluginsImageResponse> ImageAsync(PluginsPackageRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null || _store is null) return new("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch");
        try
        {
            if (!ValidId(request.Id)) return new("invalid");
            var claim = await ClaimAsync(request, cancellationToken).ConfigureAwait(false);
            using var lease = claim?.Package is { } selected ? ExternalPluginGenerations.Lease(selected) : null;
            string directory;
            if (claim?.Declaration is not null)
            {
                if (claim.Package is not { } managed || !MatchesKey(claim, request.Key)) return new("unknown");
                directory = managed.PackageDirectory;
            }
            else if (request.Key is not null) return new("unknown");
            else if (IsInheritedScope(request.Scope))
            {
                var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
                if (project.Status != "ok") return new(project.Status);
                if (!ValidId(request.Id)) return new("invalid");
                if (FindProjectClaim(project.Project, request.Id!) is not { Root.Inherited: true, Declaration: null, Package: { } package }) return new("unknown");
                directory = package.PackageDirectory;
            }
            else
            {
                var (status, root) = await RootAsync(request.ProjectId, request.Scope, cancellationToken).ConfigureAwait(false);
                if (root is null) return new(status);
                if (!ValidId(request.Id)) return new("invalid");
                directory = Path.Combine(root.RootPath, request.Id!);
                if (PluginInventory.IsManagedPath(_projects.Options.GlobalRoot, directory)) return new("unknown");
            }

            if (PluginPresentation.FindImage(directory) is not { } image) return new("unknown");
            var bytes = await File.ReadAllBytesAsync(image.Path, cancellationToken).ConfigureAwait(false);
            // The file may have grown since it was looked at.
            return bytes.Length is 0 or > PluginPresentation.MaximumImageLength ? new("unknown") : new("ok", image.Mime, Convert.ToBase64String(bytes), image.Token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new("read_failed");
        }
    }

    /// <summary>
    /// Says what the running host did with an enabled source package: <c>running</c> when one of its plugins is
    /// active, <c>unsupported</c> when none supports this application, <c>failed</c> with the first error when
    /// its build or start failed, and <c>stopped</c> when the host has not started it (enabled since the start).
    /// </summary>
    /// <param name="status">The package, as the plugin runtime describes it.</param>
    internal static (string State, string? Message) RuntimeState(PluginPackageStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var error = status.Diagnostics.FirstOrDefault(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error);
        return status.State switch
        {
            // The first error also says why the last build of a running plugin was not loaded.
            PluginPackageState.Running => ("running", error is null ? null : Clean(error.Message)),
            PluginPackageState.Failed => ("failed", error is null ? null : Clean(error.Message)),
            PluginPackageState.Unsupported => ("unsupported", null),
            _ => ("stopped", null),
        };
    }

    // The compiler errors of the last build, as the compiler writes them without the folder.
    private static IReadOnlyList<string> Errors(PluginPackageStatus? status)
        => status?.Build is not { Succeeded: false } build ? [] : [.. build.Diagnostics
            .Where(static diagnostic => diagnostic.Severity >= PluginDiagnosticSeverity.Error)
            .Take(MaximumErrors)
            .Select(static diagnostic => Clean(diagnostic.LineNumber > 0
                ? $"{diagnostic.File}({diagnostic.LineNumber},{diagnostic.ColumnNumber}): error {diagnostic.Code}: {diagnostic.Message}"
                : $"error {diagnostic.Code}: {diagnostic.Message}"))];

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : Clean(value);

    private static string Clean(string message)
    {
        var text = new string([.. message.Where(static character => !char.IsControl(character))]).Trim();
        return text.Length <= MaximumDescriptionLength ? text : text[..MaximumDescriptionLength];
    }

    private IReadOnlyList<PluginPackageStatus> Hosted() => _runtime?.GetPackages() ?? [];

    private PluginRuntimeManagerOptions InventoryOptions(ProjectDescriptor? project)
        => new()
        {
            GlobalRoot = _projects!.Options.GlobalRoot,
            Config = _projects.Options.Config,
            BuiltIns = _runtime?.StartOptions?.BuiltIns ?? DesktopPlugins.BuiltIns,
            ApprovedGeneration = _runtime?.StartOptions?.ApprovedGeneration,
            GitOverride = _runtime?.StartOptions?.GitOverride,
            SafeMode = _runtime?.StartOptions?.SafeMode ?? DesktopPlugins.SafeMode,
            ProjectContext = project is null ? null : new PluginProjectContext
            {
                ProjectPath = project.ProjectPath,
                ProjectId = project.Id,
                InheritedRoots = ProjectResourceRoots.Inherited(project),
            },
        };

    private PluginInventoryEntry? FindProjectClaim(ProjectDescriptor? project, string id)
        => FindClaim(project, PluginScope.Project, id);

    private PluginInventoryEntry? FindClaim(ProjectDescriptor? project, PluginScope scope, string id)
        => PluginInventory.Resolve(InventoryOptions(project)).Find(scope, id);

    private async Task<PluginInventoryEntry?> ClaimAsync(PluginsPackageRequest request, CancellationToken token)
    {
        var global = string.Equals(request.Scope, "Global", StringComparison.OrdinalIgnoreCase);
        if (!global && !IsInheritedScope(request.Scope) && !string.Equals(request.Scope, "Project", StringComparison.OrdinalIgnoreCase)) return null;
        var project = await SettingsProjectScope.ResolveAsync(_projects!, request.ProjectId, token).ConfigureAwait(false);
        if (project.Status != "ok") return null;
        var claim = FindClaim(project.Project, global ? PluginScope.Global : PluginScope.Project, request.Id!);
        return claim?.Root.Inherited == IsInheritedScope(request.Scope) ? claim : null;
    }

    // The local plugin folder a request names by its scope, or why it cannot be changed.
    private async Task<(string Status, PluginRoot? Root)> RootAsync(string? projectId, string? scope, CancellationToken cancellationToken)
    {
        if (IsInheritedScope(scope)) return ("read_only", null);
        var projectScope = string.Equals(scope, "Project", StringComparison.OrdinalIgnoreCase);
        if (!projectScope && !string.Equals(scope, "Global", StringComparison.OrdinalIgnoreCase)) return ("invalid", null);
        var project = await SettingsProjectScope.ResolveAsync(_projects!, projectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return (project.Status, null);
        var wantedScope = projectScope ? PluginScope.Project : PluginScope.Global;
        var root = PluginRuntimeManager.BuildRoots(InventoryOptions(project.Project)).FirstOrDefault(root => !root.Inherited && root.Scope == wantedScope);
        return root is null ? ("invalid", null) : ("ok", root);
    }

    private static bool IsInheritedScope(string? scope) => string.Equals(scope, InheritedScope, StringComparison.OrdinalIgnoreCase);

    private static bool? Configured(CodeAltaConfigDocument? document, string id)
        => document?.Plugins?.FirstOrDefault(plugin => string.Equals(plugin.Key, id, StringComparison.OrdinalIgnoreCase)).Value?.Enabled;

    private static bool ValidId(string? id)
        => id is { Length: > 0 and <= MaximumIdLength } && char.IsAsciiLetterOrDigit(id[0])
           && id.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    // The first heading or sentence of the package README, read with a hard limit.
    private static string? Describe(string? readmePath)
    {
        if (readmePath is null) return null;
        try
        {
            using var reader = new StreamReader(readmePath);
            var buffer = new char[4096];
            var text = new string(buffer, 0, reader.ReadBlock(buffer));
            foreach (var line in text.Split('\n'))
            {
                var summary = new string(line.Where(static character => !char.IsControl(character)).ToArray()).Trim().TrimStart('#').Trim();
                if (summary.Length > 0) return summary.Length <= MaximumDescriptionLength ? summary : summary[..MaximumDescriptionLength];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A README that cannot be read only leaves the description empty.
        }

        return null;
    }
}

internal sealed record PluginsListRequest(string? ExpectedEpoch, string? ProjectId);

/// <summary>Names a plugin by the id configuration names it by.</summary>
internal sealed record PluginsProviderSessionsRequest(string? ExpectedEpoch, string? Id, string? Scope = null, string? Key = null);

/// <summary>How many sessions run now with a provider of the plugin, and the keys of those providers.</summary>
internal sealed record PluginsProviderSessionsResponse(string Status, int Sessions, IReadOnlyList<string> Providers);

/// <summary>Whether the operating system can verify the user for external plugin changes, and why not when it cannot.</summary>
internal sealed record PluginsVerification(bool Available, string? Reason);

/// <summary>The plugins that could be listed, and what could not be read.</summary>
/// <param name="Omitted">How many plugins are neither listed nor named by a problem: past the limit, or an id of configuration that is no plugin id.</param>
/// <param name="Problems">What could not be read; the plugins beside it are listed.</param>
internal sealed record PluginsListResponse(string Status, string? ProjectId, IReadOnlyList<PluginsEntry> Plugins, int Omitted, IReadOnlyList<PluginsProblem>? Problems = null)
{
    public string? GlobalConfig { get; init; }
    public string? ProjectConfig { get; init; }
    public PluginsGitReview? Review { get; init; }
    public PluginsVerification? Verification { get; init; }
}

/// <summary>
/// One thing the listing could not read. The kind is <c>config</c> (a configuration file that cannot be read or
/// parsed: what it says of the plugins is not applied), <c>folder</c> (a plugin folder that cannot be listed),
/// <c>name</c> (a package that is not listed because the name of its folder is no plugin id) or <c>runtime</c>
/// (what the running host did with the packages is not known).
/// </summary>
/// <param name="Path">The file or the folder, when the problem is about one.</param>
/// <param name="Message">What the parser or the system said.</param>
/// <param name="Scope"><c>Global</c>, <c>Project</c> or <c>Inherited</c>, when the file or the folder is of one of them.</param>
internal sealed record PluginsProblem(string Kind, string? Path, string? Message, string? Scope = null);

/// <summary>
/// One plugin. The kind is <c>Source</c> (a package or source claim) or <c>Config</c> (an id only named in configuration);
/// the configured values are null where that configuration has no override; the state is <c>Enabled</c>,
/// <c>Disabled</c>, <c>ApprovalRequired</c>, <c>Failed</c> or <c>Configured</c>. <c>Runtime</c> says what the running host did with an
/// enabled source package (<c>running</c>, <c>unsupported</c>, <c>failed</c>, <c>stopped</c>) and is null when
/// that is not known; <c>RuntimeMessage</c> is its first error.
/// </summary>
/// <param name="Folder">For a source package, the id that names its folder to the code editor.</param>
/// <param name="Path">For a source package, the path of its folder.</param>
/// <param name="Loadable">Whether the running host loads the package: one of its own plugin folders holds it.</param>
/// <param name="Changed">Whether the source on disk is another one than the source the host runs or last built.</param>
/// <param name="Errors">The compiler errors of its last build when that build failed.</param>
internal sealed record PluginsEntry(string Id, string Name, string? Description, string Kind, string Scope, bool? EnabledGlobal,
    bool? EnabledProject, bool Enabled, string State, string? Runtime = null, string? RuntimeMessage = null,
    string? Folder = null, string? Path = null, bool Loadable = false, bool Changed = false, IReadOnlyList<string>? Errors = null)
{
    /// <summary>Gets whether the repository supplied the effective off for this project plugin.</summary>
    public bool DisabledByRepository { get; init; }

    public string? Origin { get; init; }
    public PluginsGitInfo? Git { get; init; }

    /// <summary>The name of the icon of a source package, as its plugin gives it (a Lucide icon); null for the icon of plugins.</summary>
    public string? Icon { get; init; }

    /// <summary>The color of a source package, as <c>#rgb</c> or <c>#rrggbb</c>; null when its plugin gives none.</summary>
    public string? Color { get; init; }

    /// <summary>The version its plugin gives.</summary>
    public string? Version { get; init; }

    /// <summary>The author its plugin gives.</summary>
    public string? Author { get; init; }

    /// <summary>The tags its plugin gives while it runs.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>
    /// For a source package whose folder has a picture for its card, a token that changes when the picture does;
    /// <c>plugins.image</c> reads the picture.
    /// </summary>
    public string? Image { get; init; }
}

/// <summary>The picture of the card of a source package, in base64, with its media type and the token of the listing.</summary>
internal sealed record PluginsImageResponse(string Status, string? Mime = null, string? Data = null, string? Token = null);
internal sealed record PluginsSetEnabledRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Id, bool Enabled, string? Key = null);

/// <summary>Names a source package: the scope is <c>Global</c> or <c>Project</c>, the project the one of a project package.</summary>
internal sealed record PluginsPackageRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Id, string? Key = null);

/// <summary>Asks for a new source package; the description is the sentence its README and its plugin start with.</summary>
internal sealed record PluginsCreateRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Id, string? Description);

/// <summary>
/// The answer to a change. <c>Applied</c> says the running host already follows it; without it the change is read
/// the next time the host starts.
/// </summary>
internal sealed record PluginsMutationResponse(string Status, string? Message, bool Applied = false);

/// <summary>The package that was created: the id of its folder for the code editor, its path and its name.</summary>
internal sealed record PluginsCreateResponse(string Status, string? Message, string? Folder, string? Path, string? Name);
