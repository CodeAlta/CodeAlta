using CodeAlta.Catalog;
using CodeAlta.Plugin.Browser;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Status items that plugins show at the end of the composer's status line, such as the MCP plugin's count
/// of configured servers and of the tools a session activated, and the session status items of the other
/// active plugins.
/// </summary>
/// <remarks>
/// An item is what a plugin's <see cref="PluginStatusItem"/> carries: a label, a text and a tone. Only
/// configuration and what the host's plugins already know are read: nothing here connects to an MCP server.
/// Without a running MCP plugin (explicit roots, plugins turned off) the MCP item describes the
/// configuration alone.
/// </remarks>
[NeoRpcService("composerStatus", Version = 1)]
internal sealed class ComposerStatusService
{
    /// <summary>Plugin id of the built-in MCP plugin, as used in the configuration.</summary>
    internal const string McpPluginId = "mcp";

    private const string BrowserRuntimeKey = "builtin:" + BrowserPlugin.Id;

    /// <summary>Largest number of items in one response.</summary>
    internal const int MaximumItems = 8;

    /// <summary>Longest label or text of an item, in UTF-16 units; longer ones are cut.</summary>
    internal const int MaximumTextUnits = 160;

    /// <summary>Largest number of other ways to run one item.</summary>
    internal const int MaximumAlternatives = 12;

    /// <summary>The browser catalog also includes release channels, Chrome for Testing and a custom executable.</summary>
    internal const int MaximumBrowsers = 32;

    /// <summary>Largest number of MCP servers in one <c>mcp</c> response.</summary>
    internal const int MaximumMcpServers = 64;

    /// <summary>Largest number of tools of one MCP server in one <c>mcp</c> response.</summary>
    internal const int MaximumMcpTools = 256;

    /// <summary>Largest number of arguments of one MCP tool in one <c>mcp</c> response.</summary>
    internal const int MaximumMcpArguments = 32;

    /// <summary>Longest description of an MCP tool, in UTF-16 units; a longer one is cut.</summary>
    internal const int MaximumDescriptionUnits = 4000;

    /// <summary>Longest session id a request may name, in UTF-16 units.</summary>
    internal const int MaximumSessionIdUnits = 128;

    private readonly ProjectCatalog? _projects;
    private readonly string? _epoch;
    private readonly McpHome _home;
    private readonly PluginRuntimeManager? _plugins;
    private readonly McpManagementService _mcp = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Gets the space of a session, which the status items of its plugins are filtered by.</summary>
    internal Func<string, CancellationToken, Task<string?>>? SessionSpace { get; init; }

    /// <summary>Gets what the space of a session has, which the MCP servers it counts are filtered by.</summary>
    internal Func<string, CancellationToken, Task<SpaceFilter>>? SessionSpaceFilter { get; init; }

    /// <summary>
    /// Gets what the space a new session of a project (null for a chat) will be created in has: the space the window
    /// shows, as the creation of the session decides it. The composer of a session that does not exist yet counts by it.
    /// </summary>
    internal Func<string?, CancellationToken, Task<SpaceFilter>>? NewSessionSpaceFilter { get; init; }

    /// <summary>Gets the servers allowed by a session's sandbox, or null outside a sandbox.</summary>
    internal Func<string, CancellationToken, ValueTask<IReadOnlyList<string>?>>? SessionSandboxServers { get; init; }

    /// <summary>Gets the persisted MCP tool activity recorded in a session's state and journal.</summary>
    internal Func<string, CancellationToken, ValueTask<McpSessionObservedActivity>>? SessionMcpActivity { get; init; }

    /// <summary>Gets the active workspace folder of a session (its worktree when active, else its project root), or null.</summary>
    internal Func<string, CancellationToken, ValueTask<string?>>? SessionWorkspaceDirectory { get; init; }

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal ComposerStatusService()
    {
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its root.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="home">The home that holds the global <c>.alta</c> folder, or the CodeAlta folder of a separate profile; default for the user's.</param>
    /// <param name="plugins">The host's plugin runtime, or null when the host runs no plugin.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal ComposerStatusService(ProjectCatalog projects, string epoch, McpHome home, PluginRuntimeManager? plugins = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _projects = projects;
        _epoch = epoch;
        _home = home;
        _plugins = plugins;
    }

    /// <summary>Returns the status items for a composer of the named project, or of no project, and of its session.</summary>
    [NeoRpcMethod("read")]
    public async Task<ComposerStatusResponse> ReadAsync(ComposerStatusRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ComposerStatusResponse Failed(string status) => new(status, request.ProjectId, []);
        if (_projects is null) return Failed("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Failed("stale_epoch");
        if (request.SessionId is { } session && (session.Length is 0 or > MaximumSessionIdUnits || session.Any(char.IsControl))) return Failed("invalid_request");
        // An archived project still shows its sessions, and their composers show the same status.
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, allowArchived: true, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return Failed(project.Status);
        var observed = await ReadObservedActivityAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var items = new List<ComposerStatusItem>();
            ComposerBrowserStatus? browser = null;
            var (snapshot, inSpace) = await SnapshotAsync(project.Root, request, cancellationToken).ConfigureAwait(false);
            var active = _plugins?.ActivePlugins ?? [];
            var plugin = active.Select(static plugin => plugin.Instance).OfType<McpPlugin>().FirstOrDefault();
            var status = plugin is null ? McpPlugin.CreateStatus(snapshot, _home, observed) : plugin.CreateStatus(snapshot, request.SessionId, observed);
            if (snapshot.Policy.Enabled && status is { } mcp) items.Add(Item(McpPluginId, "mcp-status", mcp, "mcp") with { BuiltIn = true });
            if (_plugins is not null && active.Count > 0)
            {
                // The window is the interactive surface of these contributions.
                var options = new PluginAdapterOperationOptions
                {
                    ProjectId = request.ProjectId, ProjectPath = project.Root, SessionId = request.SessionId, HasInteractiveUi = true, UnrestrictedHostUi = true,
                    // The plugins of the session's space only.
                    SpaceId = request.SessionId is { } sessionId && SessionSpace is { } space ? await space(sessionId, cancellationToken).ConfigureAwait(false) : inSpace?.SpaceId,
                };
                var statuses = _plugins.Adapter.GetStatusEntries(active, PluginUiRegion.SessionStatus, options);
                var commands = _plugins.Adapter.GetContributions<PluginCommandContribution>(PluginPoint.Command, options);
                var browserCommandId = commands.FirstOrDefault(candidate =>
                    string.Equals(candidate.Handle.PluginRuntimeKey, BrowserRuntimeKey, StringComparison.Ordinal)
                    && string.Equals(((PluginCommandContribution)candidate.Contribution).Name, BrowserPlugin.OpenCommand, StringComparison.OrdinalIgnoreCase))?.Handle.RuntimeContributionKey;
                if (browserCommandId is not null && active.Select(static entry => entry.Instance).OfType<BrowserPlugin>().FirstOrDefault() is { } browserPlugin)
                {
                    var described = await browserPlugin.DescribeComposerBrowserAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
                    if (described is not null)
                    {
                        var browserOptions = described.Browsers.Take(MaximumBrowsers)
                            .Select(static option => new ComposerBrowserOption(Cut(option.Id), Cut(option.Name), option.BuiltIn))
                            .Where(static option => option.Id.Length > 0 && option.Name.Length > 0)
                            .ToArray();
                        browser = new ComposerBrowserStatus(
                            browserCommandId,
                            described.ActiveBrowserId is null ? null : Cut(described.ActiveBrowserId),
                            described.ActiveBrowserName is null ? null : Cut(described.ActiveBrowserName),
                            described.DefaultBrowserId is null ? null : Cut(described.DefaultBrowserId),
                            described.DefaultBrowserName is null ? null : Cut(described.DefaultBrowserName),
                            described.Profile is null ? null : Cut(described.Profile),
                            described.IsOpen,
                            Math.Max(0, described.PageCount),
                            described.Tone is { } tone ? ToneName(tone) : null,
                            described.Sandboxed,
                            browserOptions);
                    }
                }

                for (var index = 0; index < statuses.Count; index++)
                {
                    // An item can run a command of its own plugin.
                    var (registration, item) = (statuses[index].Registration, statuses[index].Item);
                    if (browser is not null && string.Equals(registration.Handle.PluginRuntimeKey, BrowserRuntimeKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string? CommandOf(string? name) => name is null ? null : commands.FirstOrDefault(candidate =>
                        string.Equals(candidate.Handle.PluginRuntimeKey, registration.Handle.PluginRuntimeKey, StringComparison.Ordinal)
                        && string.Equals(((PluginCommandContribution)candidate.Contribution).Name, name, StringComparison.OrdinalIgnoreCase))?.Handle.RuntimeContributionKey;
                    // The other ways to run it, each a command of the same plugin with an argument: the menu of a split button.
                    var alternatives = item.Alternatives.Take(MaximumAlternatives)
                        .Select(alternative => CommandOf(alternative.Command) is { } id && alternative.Argument is not { Length: > MaximumTextUnits }
                            ? new ComposerStatusAlternative(Cut(alternative.Label), id, alternative.Argument) : null)
                        .OfType<ComposerStatusAlternative>().Where(static alternative => alternative.Label.Length > 0).ToArray();
                    items.Add(Item("plugins", "status-" + index, item, null) with { CommandId = CommandOf(item.Command), Alternatives = alternatives, BuiltIn = registration.Handle.PluginRuntimeKey.StartsWith("builtin:", StringComparison.Ordinal) });
                }
            }

            return new("ok", request.ProjectId, [.. items.Take(MaximumItems)], browser);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failed("read_failed"); // Never serialize exceptions, file paths or parser diagnostics.
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns the MCP servers a composer of the named project, or of no project, and of its session can use: whether the
    /// session activated each, and their tools as CodeAlta last listed them, with what the session has of them. Nothing
    /// connects to a server.
    /// </summary>
    [NeoRpcMethod("mcp")]
    public async Task<ComposerMcpResponse> ReadMcpAsync(ComposerStatusRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ComposerMcpResponse Failed(string status) => new(status, request.ProjectId, false, 0, []);
        if (_projects is null) return Failed("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Failed("stale_epoch");
        if (request.SessionId is { } session && (session.Length is 0 or > MaximumSessionIdUnits || session.Any(char.IsControl))) return Failed("invalid_request");
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, allowArchived: true, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return Failed(project.Status);
        var observed = await ReadObservedActivityAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (snapshot, _) = await SnapshotAsync(project.Root, request, cancellationToken).ConfigureAwait(false);
            if (!snapshot.Policy.Enabled) return new("ok", request.ProjectId, false, 0, []);
            var plugin = (_plugins?.ActivePlugins ?? []).Select(static plugin => plugin.Instance).OfType<McpPlugin>().FirstOrDefault();
            var described = plugin is null ? McpPlugin.DescribeServers(snapshot, _home, observed) : plugin.DescribeSession(snapshot, request.SessionId, observed);
            var clipped = described.Count > MaximumMcpServers ? described.OrderByDescending(static server => server.InUse).Take(MaximumMcpServers) : described;
            var servers = clipped.Select(McpServer).ToArray();
            return new("ok", request.ProjectId, true, described.Count - servers.Length, servers);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Failed("read_failed"); // Never serialize exceptions, file paths or parser diagnostics.
        }
        finally
        {
            _gate.Release();
        }
    }

    // The configuration snapshot of a project, with the servers of the space of the session, or of the one the session of a
    // composer without one will be created in.
    private async Task<(McpManagementSnapshot Snapshot, SpaceFilter? Space)> SnapshotAsync(string? root, ComposerStatusRequest request, CancellationToken cancellationToken)
    {
        var workspace = root is not null && request.SessionId is { } sessionId && SessionWorkspaceDirectory is { } resolveWorkspace
            ? await resolveWorkspace(sessionId, cancellationToken).ConfigureAwait(false) ?? root
            : root;
        var snapshot = _mcp.RefreshSnapshot(new McpManagementRequest
        {
            ProjectDirectory = root,
            WorkspaceDirectory = workspace,
            InheritedProjectDirectories = _projects?.GetInheritedRootsOfFolder(root) ?? [],
            Home = _home,
            ProbeWritability = false,
        });
        var inSpace = request.SessionId is { } owner
            ? SessionSpaceFilter is { } filter ? await filter(owner, cancellationToken).ConfigureAwait(false) : null
            : NewSessionSpaceFilter is { } created ? await created(request.ProjectId, cancellationToken).ConfigureAwait(false) : null;
        var sandbox = request.SessionId is { } id && SessionSandboxServers is { } allowed
            ? await allowed(id, cancellationToken).ConfigureAwait(false) : null;
        return (inSpace is null && sandbox is null ? snapshot : VisibleServers(snapshot, inSpace, sandbox), inSpace);
    }

    private async ValueTask<McpSessionObservedActivity?> ReadObservedActivityAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (sessionId is null || SessionMcpActivity is not { } readActivity) return null;
        try
        {
            return await readActivity(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A journal that cannot be read must not break the status chip or the MCP dialog.
            return null;
        }
    }

    private static ComposerMcpServer McpServer(McpSessionServerView view)
    {
        var server = view.Server;
        // On a large server, keep the tools the dialog was opened to identify.
        var clipped = view.Tools.Count > MaximumMcpTools
            ? view.Tools.OrderByDescending(static tool => tool.Used).ThenByDescending(static tool => tool.Active).Take(MaximumMcpTools)
            : view.Tools;
        var tools = clipped.Select(static tool => new ComposerMcpTool(Cut(tool.Name), Cut(tool.Alias), tool.Title is null ? null : Cut(tool.Title),
            tool.Description is null ? null : Clip(tool.Description, MaximumDescriptionUnits),
            [.. tool.Arguments.Take(MaximumMcpArguments).Select(static argument => new ComposerMcpArgument(Cut(argument.Name),
                argument.Description is null ? null : Clip(argument.Description, MaximumTextUnits)))],
            tool.Enabled, tool.Active, tool.Used)).ToArray();
        return new ComposerMcpServer(Cut(server.Key), server.Transport == McpManagementTransport.Http ? "http" : "stdio", Cut(server.SourceName ?? string.Empty),
            server.SourceScope == McpManagementScope.Project ? "project" : "global", server.PolicyEnabled != false, server.PolicyRequired == true,
            view.Activated, view.InUse, view.ActiveToolCount, view.ListedAt, view.Tools.Count - tools.Length, tools);
    }

    // A long text kept whole up to a bound: line breaks stay, other control characters do not.
    private static string Clip(string text, int units)
    {
        var value = string.Concat(text.Select(static character => character is '\n' or '\t' || !char.IsControl(character) ? character : ' ')).Trim();
        if (value.Length <= units) return value;
        var length = units - 1;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + "…";
    }

    // Filter the view, not the activations: a sandbox grant can be temporary.
    private static McpManagementSnapshot VisibleServers(McpManagementSnapshot snapshot, SpaceFilter? space, IReadOnlyList<string>? sandbox)
    {
        var outside = snapshot.Servers.Where(server => server.State is McpManagementServerState.Configured or McpManagementServerState.Disabled
            && (space?.Allows(SpaceResourceKind.McpServer, server.Key) == false || sandbox is not null && !sandbox.Contains(server.Key, StringComparer.Ordinal))).ToArray();
        if (outside.Length == 0) return snapshot;
        var summary = snapshot.Summary;
        return snapshot with
        {
            Servers = [.. snapshot.Servers.Except(outside)],
            Summary = summary with
            {
                ConfiguredServerCount = summary.ConfiguredServerCount - outside.Length,
                ActiveServerCount = summary.ActiveServerCount - outside.Count(static server => server.State == McpManagementServerState.Configured && server.PolicyEnabled != false),
                UnavailableServerCount = summary.UnavailableServerCount - outside.Count(static server => server.State == McpManagementServerState.Disabled),
                ExposedToolCount = summary.ExposedToolCount - outside.Sum(static server => server.ExposedToolCount),
                TotalToolCount = summary.TotalToolCount - outside.Sum(static server => server.TotalToolCount),
            },
        };
    }

    private static ComposerStatusItem Item(string pluginId, string name, PluginStatusItem status, string? settingsPage)
        => new(pluginId, name, Cut(status.Label), Cut(status.Text), ToneName(status.Tone), settingsPage);

    private static string ToneName(PluginStatusTone tone) => tone switch
    {
        PluginStatusTone.Success => "success",
        PluginStatusTone.Warning => "warning",
        PluginStatusTone.Error => "error",
        PluginStatusTone.Muted => "muted",
        _ => "info",
    };

    private static string Cut(string text)
    {
        var line = string.Concat(text.Select(static value => char.IsControl(value) ? ' ' : value)).Trim();
        if (line.Length <= MaximumTextUnits) return line;
        var length = MaximumTextUnits - 1;
        if (char.IsHighSurrogate(line[length - 1])) length--;
        return line[..length] + "…";
    }
}

/// <summary>Asks for the composer status items of a project.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The composer's project, or null for a composer without one.</param>
/// <param name="SessionId">The composer's session, or null for a composer that has none yet.</param>
internal sealed record ComposerStatusRequest(string ExpectedEpoch, string? ProjectId, string? SessionId = null);

/// <summary><c>ok</c> with the items in display order, or a refusal code with none.</summary>
/// <param name="Status"><c>ok</c> or a refusal code.</param>
/// <param name="ProjectId">The asked project.</param>
/// <param name="Items">The status items in display order.</param>
/// <param name="Browser">The combined browser launcher and active browser state for the session, or null.</param>
internal sealed record ComposerStatusResponse(string Status, string? ProjectId, ComposerStatusItem[] Items, ComposerBrowserStatus? Browser = null);

/// <summary>Combined browser launcher and active status for a session's composer bar.</summary>
/// <param name="CommandId">The plugin command that opens or switches the browser.</param>
/// <param name="ActiveBrowserId">The active browser id for this session, or null when no browser is active.</param>
/// <param name="ActiveBrowserName">The short display name of the active browser, or null.</param>
/// <param name="DefaultBrowserId">The browser id launched when no browser is active yet, or null.</param>
/// <param name="DefaultBrowserName">The short display name of the default browser, or null.</param>
/// <param name="Profile">The profile kind of the active browser (<c>isolated</c>, <c>persistent</c>, <c>user</c>), or null.</param>
/// <param name="IsOpen">Whether the active browser currently has open tabs.</param>
/// <param name="PageCount">The number of open tabs in the active browser.</param>
/// <param name="Tone">The status dot tone when active (<c>info</c>, <c>warning</c>, <c>muted</c>), or null when idle.</param>
/// <param name="Sandboxed">Whether the session is sandboxed (excluding the built-in browser).</param>
/// <param name="Browsers">The browsers available to launch or switch to from the dropdown.</param>
internal sealed record ComposerBrowserStatus(
    string CommandId,
    string? ActiveBrowserId,
    string? ActiveBrowserName,
    string? DefaultBrowserId,
    string? DefaultBrowserName,
    string? Profile,
    bool IsOpen,
    int PageCount,
    string? Tone,
    bool Sandboxed,
    ComposerBrowserOption[] Browsers);

/// <summary>One browser listed in the composer browser dropdown.</summary>
/// <param name="Id">The browser identifier passed to the open command.</param>
/// <param name="Name">The display name shown in the menu.</param>
/// <param name="BuiltIn">Whether this option is CodeAlta's built-in browser.</param>
internal sealed record ComposerBrowserOption(string Id, string Name, bool BuiltIn);

/// <summary>One plugin status item of the composer.</summary>
/// <param name="PluginId">The plugin that contributes the item.</param>
/// <param name="Name">The contribution's name, unique within its plugin.</param>
/// <param name="Label">The short label shown first, such as <c>MCP</c>.</param>
/// <param name="Text">The status text after the label.</param>
/// <param name="Tone"><c>info</c>, <c>success</c>, <c>warning</c>, <c>error</c> or <c>muted</c>.</param>
/// <param name="SettingsPage">The Settings page the item opens (<c>mcp</c>), or null when it opens nothing.</param>
/// <param name="CommandId">The plugin command the item runs, as listed by <c>pluginUi.contributions</c>, or null.</param>
/// <param name="BuiltIn">The plugin is one of the application: the window translates its label and its text.</param>
internal sealed record ComposerStatusItem(string PluginId, string Name, string Label, string Text, string Tone, string? SettingsPage, string? CommandId = null, bool BuiltIn = false)
{
    /// <summary>Gets the other ways to run the item, which the window offers in the menu of a split button.</summary>
    public ComposerStatusAlternative[] Alternatives { get; init; } = [];
}

/// <summary>Another way to run a status item: a command with an argument.</summary>
/// <param name="Label">What the menu shows.</param>
/// <param name="CommandId">The plugin command, as listed by <c>pluginUi.contributions</c>.</param>
/// <param name="Argument">What the command is run with, or null.</param>
internal sealed record ComposerStatusAlternative(string Label, string CommandId, string? Argument);

/// <summary><c>ok</c> with the MCP servers a session can use, or a refusal code with none.</summary>
/// <param name="Status"><c>ok</c> or a refusal code.</param>
/// <param name="ProjectId">The asked project.</param>
/// <param name="Enabled">Whether MCP is turned on: when it is not, no server is listed.</param>
/// <param name="Omitted">The number of servers left out of a long list.</param>
/// <param name="Servers">The servers, by key.</param>
internal sealed record ComposerMcpResponse(string Status, string? ProjectId, bool Enabled, int Omitted, ComposerMcpServer[] Servers);

/// <summary>An MCP server as a session sees it.</summary>
/// <param name="Key">Its key.</param>
/// <param name="Transport"><c>stdio</c> or <c>http</c>.</param>
/// <param name="Source">The short name of the file that defines it.</param>
/// <param name="Scope"><c>global</c> or <c>project</c>.</param>
/// <param name="Enabled">Whether the policy lets sessions use it.</param>
/// <param name="Required">Whether the policy has every session of its space activate it.</param>
/// <param name="Activated">Whether the session activated it as a whole.</param>
/// <param name="InUse">Whether the session uses it: activated as a whole, or with a tool activated.</param>
/// <param name="ActiveToolCount">The number of active tools before clipping, or null if unknown.</param>
/// <param name="ListedAt">When CodeAlta last listed its tools, or null when it never did.</param>
/// <param name="OmittedTools">The number of tools left out of a long list.</param>
/// <param name="Tools">Its tools, by name.</param>
internal sealed record ComposerMcpServer(string Key, string Transport, string Source, string Scope, bool Enabled, bool Required, bool Activated, bool InUse,
    int? ActiveToolCount, DateTimeOffset? ListedAt, int OmittedTools, ComposerMcpTool[] Tools);

/// <summary>A tool of an MCP server as a session sees it.</summary>
/// <param name="Name">Its name on the server.</param>
/// <param name="Alias">The name a session calls it by.</param>
/// <param name="Title">Its title, or null.</param>
/// <param name="Description">What it does, or null.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="Enabled">Whether the policy lets a session call it.</param>
/// <param name="Active">Whether the session has loaded or used it.</param>
/// <param name="Used">Whether the session has called it.</param>
internal sealed record ComposerMcpTool(string Name, string Alias, string? Title, string? Description, ComposerMcpArgument[] Arguments, bool Enabled, bool Active, bool Used = false);

/// <summary>An argument of an MCP tool.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it is for, or null.</param>
internal sealed record ComposerMcpArgument(string Name, string? Description);
