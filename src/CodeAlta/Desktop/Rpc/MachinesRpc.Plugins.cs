using System.Text.Json.Serialization;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The plugins of a machine this computer manages (<c>control.plugins.*</c>): listing built-in, local source and Git-declared
/// plugins with their status and build errors, enabling/disabling plugins in global config, and building, reloading or
/// refreshing local source plugins without restarting the node.
/// </summary>
internal sealed partial class MachinesService
{
    // Leave room for Fleet's five-minute build timeout and the subsequent management status read.
    private const int PluginCallTimeoutMilliseconds = 360_000;
    private const int MaximumMachinePlugins = 256;
    private const int MaximumPluginDiagnostics = 20;

    /// <summary>Lists the plugins of a machine, with their state, build errors and diagnostics.</summary>
    [NeoRpcMethod("plugins")]
    public async Task<MachinePluginsView> PluginsAsync(MachineRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return MachinePluginsView.Refused(refused);
        if (request!.MachineId is not { Length: > 0 and <= 64 } id) return MachinePluginsView.Refused("invalid_request");
        if (_fleet!.Find(id) is not { } host) return MachinePluginsView.Refused("not_found");
        try
        {
            var list = await host.ManageAsync(static (client, token) => client.ListPluginsAsync(token), changes: false, cancellationToken).ConfigureAwait(false);
            return new MachinePluginsView(
                "ok",
                null,
                list.Started,
                Bound(list.PluginsDirectory),
                [.. list.Plugins.Take(MaximumMachinePlugins).Select(ViewPlugin)],
                list.Problems is { Count: > 0 } problems ? [.. problems.Take(MaximumPluginDiagnostics).Select(static item => Bound(item)!)] : [])
            {
                UnavailableReason = Bound(list.UnavailableReason),
            };
        }
        catch (ObjectDisposedException) { return MachinePluginsView.Refused(RemoteSessionHost.Describe(host.State)); }
        catch (FleetException exception) { return MachinePluginsView.Refused(PluginCode(exception)) with { Message = Bound(exception.Error.Message) }; }
        catch (Exception exception) when (exception is IOException or TimeoutException) { return MachinePluginsView.Refused(RemoteSessionHost.MachineOfflineCode) with { Message = Bound(exception.Message) }; }
    }

    /// <summary>Enables or disables a plugin on a machine and applies the change live.</summary>
    [NeoRpcMethod("setPluginEnabled", TimeoutMilliseconds = PluginCallTimeoutMilliseconds)]
    public Task<MachinePluginChangeView> SetPluginEnabledAsync(MachinePluginEnableRequest request, CancellationToken cancellationToken)
        => ChangePluginAsync(request?.ExpectedEpoch, request?.MachineId, request?.Id,
            (client, token) => client.SetPluginEnabledAsync(request!.Id, request.Enabled, token), cancellationToken);

    /// <summary>Compiles a local source plugin on a machine without replacing the running version.</summary>
    [NeoRpcMethod("buildPlugin", TimeoutMilliseconds = PluginCallTimeoutMilliseconds)]
    public Task<MachinePluginChangeView> BuildPluginAsync(MachinePluginBuildRequest request, CancellationToken cancellationToken)
        => ChangePluginAsync(request?.ExpectedEpoch, request?.MachineId, request?.Id,
            (client, token) => client.BuildPluginAsync(request!.Id, request.Force, token), cancellationToken);

    /// <summary>Builds and reloads (or starts) a local source plugin on a machine.</summary>
    [NeoRpcMethod("reloadPlugin", TimeoutMilliseconds = PluginCallTimeoutMilliseconds)]
    public Task<MachinePluginChangeView> ReloadPluginAsync(MachinePluginBuildRequest request, CancellationToken cancellationToken)
        => ChangePluginAsync(request?.ExpectedEpoch, request?.MachineId, request?.Id,
            (client, token) => client.ReloadPluginAsync(request!.Id, request.Force, token), cancellationToken);

    /// <summary>Applies plugin changes on disk and in configuration on a machine without restarting it.</summary>
    [NeoRpcMethod("refreshPlugins", TimeoutMilliseconds = PluginCallTimeoutMilliseconds)]
    public async Task<MachinePluginRefreshView> RefreshPluginsAsync(MachineRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return MachinePluginRefreshView.Refused(refused);
        if (request!.MachineId is not { Length: > 0 and <= 64 } id) return MachinePluginRefreshView.Refused("invalid_request");
        if (_fleet!.Find(id) is not { } host) return MachinePluginRefreshView.Refused("not_found");
        try
        {
            var result = await host.ManageAsync(static (client, token) => client.RefreshPluginsAsync(token), changes: true, cancellationToken).ConfigureAwait(false);
            Changed();
            return new MachinePluginRefreshView(
                "ok",
                null,
                [.. result.Changes.Take(MaximumMachinePlugins).Select(static item => new MachinePluginRefreshItemView(item.Id, item.Scope, item.Change, item.State, Bound(item.Message)))],
                result.Unchanged);
        }
        catch (ObjectDisposedException) { return MachinePluginRefreshView.Refused(RemoteSessionHost.Describe(host.State)); }
        catch (FleetException exception) { return MachinePluginRefreshView.Refused(PluginCode(exception)) with { Message = Bound(exception.Error.Message) }; }
        catch (Exception exception) when (exception is IOException or TimeoutException) { return MachinePluginRefreshView.Refused(RemoteSessionHost.MachineOfflineCode) with { Message = Bound(exception.Message) }; }
    }

    private async Task<MachinePluginChangeView> ChangePluginAsync(
        string? expectedEpoch,
        string? machineId,
        string? pluginId,
        Func<FleetNodeClient, CancellationToken, Task<FleetPluginChangeResult>> call,
        CancellationToken cancellationToken)
    {
        if (Refuse(expectedEpoch) is { } refused) return MachinePluginChangeView.Refused(refused);
        if (machineId is not { Length: > 0 and <= 64 } id || !FleetNodeService.IsPluginId(pluginId))
            return MachinePluginChangeView.Refused("invalid_request");
        if (_fleet!.Find(id) is not { } host) return MachinePluginChangeView.Refused("not_found");
        try
        {
            var result = await host.ManageAsync(call, changes: true, cancellationToken).ConfigureAwait(false);
            Changed();
            return new MachinePluginChangeView("ok", Bound(result.Message), result.Change, ViewPlugin(result.Plugin));
        }
        catch (ObjectDisposedException) { return MachinePluginChangeView.Refused(RemoteSessionHost.Describe(host.State)); }
        catch (FleetException exception) { return MachinePluginChangeView.Refused(PluginCode(exception)) with { Message = Bound(exception.Error.Message) }; }
        catch (Exception exception) when (exception is IOException or TimeoutException) { return MachinePluginChangeView.Refused(RemoteSessionHost.MachineOfflineCode) with { Message = Bound(exception.Message) }; }
    }

    private static string PluginCode(FleetException exception)
        => exception.Error.Code == FleetErrorCodes.MethodNotFound ? "plugins.unsupported" : Code(exception);

    private static MachinePluginView ViewPlugin(FleetPluginInfo plugin) => new(
        plugin.Id,
        Bound(plugin.Name) ?? plugin.Id,
        Bound(plugin.Description),
        plugin.Origin,
        plugin.Scope,
        plugin.Enabled,
        plugin.State,
        plugin.CanBuild,
        plugin.CanToggle,
        plugin.SourceChanged,
        Bound(plugin.Detail),
        plugin.Errors is { Count: > 0 } errors ? [.. errors.Take(MaximumPluginDiagnostics).Select(static item => Bound(item)!)] : [],
        plugin.Diagnostics is { Count: > 0 } diagnostics ? [.. diagnostics.Take(MaximumPluginDiagnostics).Select(static item => Bound(item)!)] : [])
    {
        Version = Bound(plugin.Version),
        Path = Bound(plugin.Path),
        Repo = Bound(plugin.Repo),
        Admission = Bound(plugin.Admission),
    };
}

/// <summary>One plugin of a machine, as shown on the machine's page.</summary>
internal sealed record MachinePluginView(
    string Id,
    string Name,
    string? Description,
    string Origin,
    string Scope,
    bool Enabled,
    string State,
    bool CanBuild,
    bool CanToggle,
    bool SourceChanged,
    string? Detail,
    string[] Errors,
    string[] Diagnostics)
{
    /// <summary>The plugin version, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    /// <summary>The source folder on the machine for a local source plugin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    /// <summary>The repository URL for a Git plugin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }

    /// <summary>The admission state for a Git plugin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Admission { get; init; }
}

/// <summary>The plugins of a machine, as shown on the machine's page.</summary>
internal sealed record MachinePluginsView(
    string Status,
    string? Message,
    bool Started,
    string? PluginsDirectory,
    MachinePluginView[] Plugins,
    string[] Problems)
{
    internal static MachinePluginsView Refused(string status) => new(status, null, false, null, [], []);

    /// <summary>Why the plugin runtime is not running, when <see cref="Started"/> is false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnavailableReason { get; init; }
}

/// <summary>Enabling or disabling a plugin on a machine.</summary>
internal sealed record MachinePluginEnableRequest(string ExpectedEpoch, string MachineId, string Id, bool Enabled);

/// <summary>Building or reloading a local source plugin on a machine.</summary>
internal sealed record MachinePluginBuildRequest(string ExpectedEpoch, string MachineId, string Id, bool Force);

/// <summary>The outcome of enabling, disabling, building or reloading a plugin on a machine.</summary>
internal sealed record MachinePluginChangeView(string Status, string? Message, string? Change, MachinePluginView? Plugin)
{
    internal static MachinePluginChangeView Refused(string status) => new(status, null, null, null);
}

/// <summary>One plugin entry changed during a refresh on a machine.</summary>
internal sealed record MachinePluginRefreshItemView(string Id, string Scope, string Change, string State, string? Message);

/// <summary>The outcome of refreshing plugins on a machine.</summary>
internal sealed record MachinePluginRefreshView(string Status, string? Message, MachinePluginRefreshItemView[] Changes, int Unchanged)
{
    internal static MachinePluginRefreshView Refused(string status) => new(status, null, [], 0);
}
