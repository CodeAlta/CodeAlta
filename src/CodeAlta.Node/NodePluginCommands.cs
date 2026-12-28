using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Hosting;
using CodeAlta.Node.Plugins;

namespace CodeAlta.Node;

/// <summary>The options of <c>altanode plugins</c>.</summary>
internal sealed class NodePluginCommandOptions
{
    /// <summary>Gets the profile options.</summary>
    public NodeProfileOptions Profile { get; } = new();

    /// <summary>Gets or sets whether <c>build</c> or <c>reload</c> rebuilds even when the source has not changed.</summary>
    public bool Force { get; set; }

    /// <summary>Gets the words: the subcommand and its argument.</summary>
    public List<string> Words { get; } = [];
}

/// <summary>
/// <c>altanode plugins</c>: inspect, enable, disable, build, reload and refresh plugins of the node, through the running
/// node's local control, or offline against the profile when no node runs (<c>list</c>, <c>enable</c>, <c>disable</c>).
/// </summary>
internal sealed class NodePluginCommands(TextWriter output, TextWriter error)
{
    /// <summary>Gets or sets what stops a call to the node, for tests; none by default.</summary>
    public CancellationToken Stop { get; init; }

    public async ValueTask<int> RunAsync(NodePluginCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Profile.Resolve(out var invalid) is not { } profile) return await UsageAsync(invalid!).ConfigureAwait(false);
        var (command, arguments) = options.Words is [var first, .. var rest] ? (first, rest) : ("list", []);
        if (command is not ("list" or "enable" or "disable" or "build" or "reload" or "refresh"))
            return await UsageAsync($"'{command}' is not a command of plugins: list, enable, disable, build, reload or refresh.").ConfigureAwait(false);
        if (options.Force && command is not ("build" or "reload"))
            return await UsageAsync("--force goes with plugins build and plugins reload.").ConfigureAwait(false);
        if (command is "list" or "refresh" ? arguments.Count != 0 : arguments.Count != 1)
        {
            return await UsageAsync(command switch
            {
                "list" or "refresh" => $"plugins {command} takes no argument.",
                _ => $"plugins {command} takes the id of a plugin, as altanode plugins list shows it.",
            }).ConfigureAwait(false);
        }

        var control = NodeLocalControl.Read(profile);
        return command switch
        {
            "list" => await ListAsync(control).ConfigureAwait(false),
            "enable" => await SetEnabledAsync(control, arguments[0], enabled: true).ConfigureAwait(false),
            "disable" => await SetEnabledAsync(control, arguments[0], enabled: false).ConfigureAwait(false),
            "build" => await BuildOrReloadAsync(control, arguments[0], options.Force, reload: false).ConfigureAwait(false),
            "reload" => await BuildOrReloadAsync(control, arguments[0], options.Force, reload: true).ConfigureAwait(false),
            _ => await RefreshAsync(control).ConfigureAwait(false),
        };
    }

    private async Task<int> ListAsync(NodeLocalControl control)
    {
        FleetPluginList? list;
        if (control.NodeListens)
        {
            list = await CallAsync(control, static (client, token) => client.ListPluginsAsync(token)).ConfigureAwait(false);
            if (list is null) return NodeExitCodes.Failure;
        }
        else
        {
            list = NodePlugins.ListOffline(control.Catalog);
        }

        if (!list.Started && list.UnavailableReason is { } unavailable)
            await output.WriteLineAsync("warning: " + unavailable).ConfigureAwait(false);
        foreach (var problem in list.Problems ?? [])
            await output.WriteLineAsync("warning: " + problem).ConfigureAwait(false);

        if (list.Plugins.Count == 0)
        {
            await output.WriteLineAsync($"No plugin found. Place source plugins in {list.PluginsDirectory ?? Path.Combine(control.Catalog.GlobalRoot, "plugins")}.").ConfigureAwait(false);
        }
        else
        {
            var ordered = list.Plugins
                .OrderBy(static plugin => plugin.Origin switch { "local" => 0, "git" => 1, "builtin" => 2, _ => 3 })
                .ThenBy(static plugin => plugin.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var idWidth = Math.Min(32, Math.Max(2, ordered.Max(static plugin => plugin.Id.Length)));
            await output.WriteLineAsync($"{"ID".PadRight(idWidth)}  {"ORIGIN",-8}  {"STATE",-17}  DETAIL").ConfigureAwait(false);
            foreach (var plugin in ordered)
            {
                var parts = new List<string>();
                if (plugin.SourceChanged) parts.Add("source changed");
                if (plugin.Detail is { } detail) parts.Add(detail);
                else if (plugin.Description is { } description) parts.Add(description);
                await output.WriteLineAsync($"{Fit(plugin.Id, idWidth)}  {Fit(plugin.Origin, 8)}  {plugin.State,-17}  {string.Join(" · ", parts)}".TrimEnd()).ConfigureAwait(false);
                foreach (var compilerError in plugin.Errors ?? [])
                    await output.WriteLineAsync("  " + compilerError).ConfigureAwait(false);
            }
        }

        if (!control.NodeListens)
            await output.WriteLineAsync($"(read from {control.Catalog.GlobalRoot}: no node that listens runs on this profile)").ConfigureAwait(false);
        return NodeExitCodes.Success;
    }

    private async Task<int> SetEnabledAsync(NodeLocalControl control, string id, bool enabled)
    {
        if (!FleetNodeService.IsPluginId(id))
            return await UsageAsync("A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-'.").ConfigureAwait(false);

        if (control.NodeListens)
        {
            var result = await CallAsync(control, (client, token) => client.SetPluginEnabledAsync(id, enabled, token)).ConfigureAwait(false);
            if (result is null) return NodeExitCodes.Failure;
            return await PrintChangeAsync(result, enabled ? "enabled" : "disabled").ConfigureAwait(false);
        }

        if (control.Status.IsHeld)
        {
            await error.WriteLineAsync($"altanode plugins: {control.Status.Describe()} Start the node without --no-listen, or change it there.").ConfigureAwait(false);
            return NodeExitCodes.Failure;
        }

        try
        {
            // A node may have started since the initial profile check.
            using var guard = CodeAltaSingleInstanceGuard.Acquire(control.Profile.LockFilePath);
            var updated = NodePlugins.SetEnabledOffline(control.Catalog, id, enabled);
            await output.WriteLineAsync($"Plugin {updated.Id}: {(enabled ? "enabled" : "disabled")} in config.toml (no node runs on this profile; applies at next start).").ConfigureAwait(false);
            return NodeExitCodes.Success;
        }
        catch (Exception exception) when (exception is CodeAltaAlreadyRunningException or KeyNotFoundException or NotSupportedException or InvalidOperationException or Tomlyn.TomlException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync("altanode plugins: " + exception.Message).ConfigureAwait(false);
            return NodeExitCodes.Failure;
        }
    }

    private async Task<int> BuildOrReloadAsync(NodeLocalControl control, string id, bool force, bool reload)
    {
        if (!FleetNodeService.IsPluginId(id))
            return await UsageAsync("A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-'.").ConfigureAwait(false);
        if (!control.NodeListens)
        {
            await error.WriteLineAsync(control.Status.IsHeld
                ? "altanode plugins: the node of this profile listens nowhere (--no-listen), so it takes no command here. Start it without --no-listen, or manage it from CodeAlta Desktop."
                : $"altanode plugins: no node runs on this profile: start it with altanode run (or its service) before running altanode plugins {(reload ? "reload" : "build")}.").ConfigureAwait(false);
            return NodeExitCodes.Failure;
        }

        var result = await CallAsync(control, (client, token) => reload
            ? client.ReloadPluginAsync(id, force, token)
            : client.BuildPluginAsync(id, force, token)).ConfigureAwait(false);
        if (result is null) return NodeExitCodes.Failure;
        return await PrintChangeAsync(result, reload ? "reload" : "build").ConfigureAwait(false);
    }

    private async Task<int> RefreshAsync(NodeLocalControl control)
    {
        if (!control.NodeListens)
        {
            await error.WriteLineAsync(control.Status.IsHeld
                ? "altanode plugins: the node of this profile listens nowhere (--no-listen), so it takes no command here."
                : "altanode plugins: no node runs on this profile: start it with altanode run (or its service) before running altanode plugins refresh.").ConfigureAwait(false);
            return NodeExitCodes.Failure;
        }

        var result = await CallAsync(control, static (client, token) => client.RefreshPluginsAsync(token)).ConfigureAwait(false);
        if (result is null) return NodeExitCodes.Failure;
        foreach (var item in result.Changes)
        {
            var detail = item.Message is { } message ? $": {message}" : "";
            await output.WriteLineAsync($"{item.Id} ({item.Scope}): {item.Change} ({item.State}){detail}").ConfigureAwait(false);
        }

        if (result.Changes.Count == 0)
            await output.WriteLineAsync($"Plugins refreshed: no changes ({result.Unchanged} unchanged).").ConfigureAwait(false);
        else
            await output.WriteLineAsync($"Plugins refreshed: {result.Changes.Count} changed, {result.Unchanged} unchanged.").ConfigureAwait(false);

        return result.Changes.Any(static item => item.Change is "build_failed" or "start_failed")
            ? NodeExitCodes.Failure
            : NodeExitCodes.Success;
    }

    private async Task<int> PrintChangeAsync(FleetPluginChangeResult result, string action)
    {
        var failed = result.Change is "build_failed" or "start_failed" || (action is "build" or "reload" && result.Change == "disabled");
        var writer = failed ? error : output;
        var summary = $"Plugin {result.Plugin.Id}: {result.Change} ({result.Plugin.State}).";
        await writer.WriteLineAsync(failed ? "altanode plugins: " + summary : summary).ConfigureAwait(false);
        if (result.Message is { } message && !(result.Plugin.Errors?.Contains(message, StringComparer.Ordinal) ?? false))
            await writer.WriteLineAsync("  " + message).ConfigureAwait(false);
        foreach (var compilerError in result.Plugin.Errors ?? [])
            await writer.WriteLineAsync("  " + compilerError).ConfigureAwait(false);
        if (result.Plugin.State == "unsupported" && result.Plugin.Detail is { } detail)
            await writer.WriteLineAsync("  " + detail).ConfigureAwait(false);
        return failed ? NodeExitCodes.Failure : NodeExitCodes.Success;
    }

    private async Task<T?> CallAsync<T>(NodeLocalControl control, Func<FleetNodeClient, CancellationToken, Task<T>> call) where T : class
    {
        var (client, identity) = await control.ConnectAsync(Stop).ConfigureAwait(false);
        using (identity)
        await using (client.ConfigureAwait(false))
        {
            try
            {
                return await call(client, Stop).ConfigureAwait(false);
            }
            catch (FleetException exception) when (exception.Error.Code is not (FleetErrorCodes.ConnectionClosed or FleetErrorCodes.TransportError or FleetErrorCodes.InternalError))
            {
                await error.WriteLineAsync("altanode plugins: " + exception.Error.Message).ConfigureAwait(false);
                return null;
            }
        }
    }

    private static string Fit(string text, int width) => text.Length <= width ? text.PadRight(width) : text[..(width - 1)] + "…";

    private async ValueTask<int> UsageAsync(string message)
    {
        await error.WriteLineAsync("altanode: " + message).ConfigureAwait(false);
        return NodeExitCodes.InvalidUsage;
    }
}
