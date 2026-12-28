namespace CodeAlta.Fleet.NodeApi;

/// <summary>The plugins of a node, for <c>control.plugins.list</c>.</summary>
/// <param name="Started">Whether the plugin runtime started on this node (false with <c>--no-plugins</c> or <c>CODEALTA_DISABLE_PLUGINS=1</c>).</param>
/// <param name="PluginsDirectory">The global source plugins directory on the node (<c>~/.alta/plugins</c>).</param>
/// <param name="Plugins">The built-in, local source, Git-declared and configured plugins of the node.</param>
/// <param name="Problems">Configuration or plugin-folder problems that did not prevent listing the rest.</param>
public sealed record FleetPluginList(
    bool Started,
    string? PluginsDirectory,
    IReadOnlyList<FleetPluginInfo> Plugins,
    IReadOnlyList<string>? Problems = null)
{
    /// <summary>Why the plugin runtime is not running, when <see cref="Started"/> is false.</summary>
    public string? UnavailableReason { get; init; }
}

/// <summary>One plugin on a node.</summary>
/// <param name="Id">The plugin id (built-in id or source package folder name).</param>
/// <param name="Name">The display name.</param>
/// <param name="Description">One-line description from the plugin or its README, when known.</param>
/// <param name="Origin"><c>builtin</c>, <c>local</c>, <c>git</c> or <c>config</c>.</param>
/// <param name="Scope"><c>builtin</c>, <c>global</c> or <c>project</c>.</param>
/// <param name="Enabled">Whether configuration enables the plugin.</param>
/// <param name="State"><c>running</c>, <c>disabled</c>, <c>failed</c>, <c>unsupported</c>, <c>stopped</c> or <c>approval_required</c>.</param>
/// <param name="CanBuild">Whether this plugin is a loadable local source plugin that can be built or reloaded on this node.</param>
/// <param name="CanToggle">Whether this plugin can be enabled or disabled on this node.</param>
public sealed record FleetPluginInfo(
    string Id,
    string Name,
    string? Description,
    string Origin,
    string Scope,
    bool Enabled,
    string State,
    bool CanBuild,
    bool CanToggle)
{
    /// <summary>The plugin version, when known.</summary>
    public string? Version { get; init; }

    /// <summary>The source folder on the machine for a local source plugin.</summary>
    public string? Path { get; init; }

    /// <summary>Whether the source on disk changed since this plugin was loaded or last built.</summary>
    public bool SourceChanged { get; init; }

    /// <summary>First error or status reason (why a plugin failed, is unsupported, or awaits approval).</summary>
    public string? Detail { get; init; }

    /// <summary>Compiler errors from the last failed build.</summary>
    public IReadOnlyList<string>? Errors { get; init; }

    /// <summary>Runtime diagnostics (load, start, or callback warnings and errors).</summary>
    public IReadOnlyList<string>? Diagnostics { get; init; }

    /// <summary>For a Git plugin: its repository URL.</summary>
    public string? Repo { get; init; }

    /// <summary>For a Git plugin: its admission status (e.g. <c>Verified</c>, <c>ApprovalRequired</c>, <c>Modified</c>).</summary>
    public string? Admission { get; init; }
}

/// <summary>The parameters of <c>control.plugins.enable</c>.</summary>
/// <param name="Id">The plugin id to enable or disable.</param>
/// <param name="Enabled">Whether the plugin is turned on.</param>
public sealed record FleetPluginEnableParams(string Id, bool Enabled);

/// <summary>The parameters of <c>control.plugins.build</c> and <c>control.plugins.reload</c>.</summary>
/// <param name="Id">The local source plugin id.</param>
/// <param name="Force">Whether to rebuild even when the source on disk has not changed since the last build.</param>
public sealed record FleetPluginBuildParams(string Id, bool Force = false);

/// <summary>The result of <c>control.plugins.enable</c>, <c>control.plugins.build</c> or <c>control.plugins.reload</c>.</summary>
/// <param name="Change"><c>started</c>, <c>reloaded</c>, <c>stopped</c>, <c>built</c>, <c>build_failed</c>, <c>start_failed</c>, <c>disabled</c> or <c>unchanged</c>.</param>
/// <param name="Plugin">The plugin state after the operation.</param>
/// <param name="Message">Short summary or first error when a build or start failed.</param>
public sealed record FleetPluginChangeResult(string Change, FleetPluginInfo Plugin, string? Message = null);

/// <summary>One plugin entry changed by <c>control.plugins.refresh</c>.</summary>
/// <param name="Id">The plugin id.</param>
/// <param name="Scope"><c>global</c> or <c>project</c>.</param>
/// <param name="Change"><c>started</c>, <c>reloaded</c>, <c>stopped</c>, <c>build_failed</c>, <c>start_failed</c>, <c>disabled</c> or <c>unchanged</c>.</param>
/// <param name="State">The plugin state after the refresh.</param>
/// <param name="Message">First error when a build or start failed.</param>
public sealed record FleetPluginRefreshItem(string Id, string Scope, string Change, string State, string? Message = null);

/// <summary>The result of <c>control.plugins.refresh</c>.</summary>
/// <param name="Changes">The plugins that changed or failed during refresh.</param>
/// <param name="Unchanged">How many plugins did not change.</param>
public sealed record FleetPluginRefreshResult(IReadOnlyList<FleetPluginRefreshItem> Changes, int Unchanged);

/// <summary>
/// The plugins of a node, managed by its owner or a paired manager device (<c>control.plugins.*</c>): listing built-in,
/// local source and Git-declared plugins with their state and diagnostics, enabling/disabling plugins in global config,
/// and building, reloading or refreshing local source plugins without restarting the node.
/// </summary>
public interface IFleetNodePlugins
{
    /// <summary>Lists the plugins of the node, with their status, diagnostics and any config/folder problems.</summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The plugins list.</returns>
    Task<FleetPluginList> ListAsync(CancellationToken cancellationToken);

    /// <summary>Enables or disables a plugin in global configuration and applies the change to the running node.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="enabled">Whether the plugin is turned on.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The outcome and resulting plugin state.</returns>
    Task<FleetPluginChangeResult> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken);

    /// <summary>Compiles a local source plugin without loading or replacing the running version.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="force">Whether to rebuild even when unchanged.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The build outcome and diagnostics.</returns>
    Task<FleetPluginChangeResult> BuildAsync(string id, bool force, CancellationToken cancellationToken);

    /// <summary>Builds a local source plugin and replaces its running version, or starts it.</summary>
    /// <param name="id">The plugin id.</param>
    /// <param name="force">Whether to rebuild even when unchanged.</param>
    /// <param name="cancellationToken">Cancels the build before loading begins.</param>
    /// <returns>The reload outcome and resulting plugin state.</returns>
    Task<FleetPluginChangeResult> ReloadAsync(string id, bool force, CancellationToken cancellationToken);

    /// <summary>Applies plugin changes on disk and in configuration without restarting the node.</summary>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <returns>The plugins that changed or failed and how many were unchanged.</returns>
    Task<FleetPluginRefreshResult> RefreshAsync(CancellationToken cancellationToken);
}
