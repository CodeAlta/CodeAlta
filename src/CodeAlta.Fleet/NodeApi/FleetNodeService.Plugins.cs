using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.NodeApi;

// The plugins of the node: read by the owner or any device that manages it; changed (enable/disable, build, reload,
// refresh) only by the owner's local control or a directly paired device that manages it, because plugins compile and
// execute code with host privileges outside the sandbox.
public sealed partial class FleetNodeService
{
    private const int MaxPluginIdLength = 128;

    private void RegisterPlugins(FleetNodeCaller caller, Access read, Access change)
    {
        On(caller, FleetNodeMethods.ControlPluginsList, read, FleetNodeJsonContext.Default.FleetEmpty,
            FleetNodeJsonContext.Default.FleetPluginList, ControlListPluginsAsync, optionalParams: true);
        On(caller, FleetNodeMethods.ControlPluginsEnable, change, FleetNodeJsonContext.Default.FleetPluginEnableParams,
            FleetNodeJsonContext.Default.FleetPluginChangeResult, ControlSetPluginEnabledAsync);
        On(caller, FleetNodeMethods.ControlPluginsBuild, change, FleetNodeJsonContext.Default.FleetPluginBuildParams,
            FleetNodeJsonContext.Default.FleetPluginChangeResult, ControlBuildPluginAsync);
        On(caller, FleetNodeMethods.ControlPluginsReload, change, FleetNodeJsonContext.Default.FleetPluginBuildParams,
            FleetNodeJsonContext.Default.FleetPluginChangeResult, ControlReloadPluginAsync);
        On(caller, FleetNodeMethods.ControlPluginsRefresh, change, FleetNodeJsonContext.Default.FleetEmpty,
            FleetNodeJsonContext.Default.FleetPluginRefreshResult, ControlRefreshPluginsAsync, optionalParams: true);
    }

    private IFleetNodePlugins Plugins => _options.Plugins
        ?? throw new FleetException(FleetNodeErrorCodes.PluginsUnavailable, null, "This node cannot manage plugins.");

    private Task<FleetPluginList> ControlListPluginsAsync(FleetNodeCall call, FleetEmpty parameters, CancellationToken cancellationToken)
        => RunPluginCallAsync(() => Plugins.ListAsync(cancellationToken));

    private async Task<FleetPluginChangeResult> ControlSetPluginEnabledAsync(FleetNodeCall call, FleetPluginEnableParams parameters, CancellationToken cancellationToken)
    {
        if (!IsPluginId(parameters.Id))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-' (at most 128).");
        // Never allow enabling the Mobile plugin through plugin controls when the machine lets other people in.
        if (parameters.Enabled && string.Equals(parameters.Id, "mobile", StringComparison.OrdinalIgnoreCase) && LetsOtherPeopleIn)
            throw new FleetException(FleetNodeErrorCodes.PolicyRefused, null, MobileSharedMachine);
        var result = await RunPluginCallAsync(() => Plugins.SetEnabledAsync(parameters.Id, parameters.Enabled, cancellationToken)).ConfigureAwait(false);
        LogInfo($"{Capitalized(Who(call))} {(parameters.Enabled ? "enabled" : "disabled")} plugin {parameters.Id} ({result.Change}).");
        return result;
    }

    private async Task<FleetPluginChangeResult> ControlBuildPluginAsync(FleetNodeCall call, FleetPluginBuildParams parameters, CancellationToken cancellationToken)
    {
        if (!IsPluginId(parameters.Id))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-' (at most 128).");
        var result = await RunPluginCallAsync(() => Plugins.BuildAsync(parameters.Id, parameters.Force, cancellationToken)).ConfigureAwait(false);
        LogInfo($"{Capitalized(Who(call))} built plugin {parameters.Id} ({result.Change}).");
        return result;
    }

    private async Task<FleetPluginChangeResult> ControlReloadPluginAsync(FleetNodeCall call, FleetPluginBuildParams parameters, CancellationToken cancellationToken)
    {
        if (!IsPluginId(parameters.Id))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "A plugin id starts with a letter or digit and uses letters, digits, '.', '_' or '-' (at most 128).");
        var result = await RunPluginCallAsync(() => Plugins.ReloadAsync(parameters.Id, parameters.Force, cancellationToken)).ConfigureAwait(false);
        LogInfo($"{Capitalized(Who(call))} reloaded plugin {parameters.Id} ({result.Change}).");
        return result;
    }

    private async Task<FleetPluginRefreshResult> ControlRefreshPluginsAsync(FleetNodeCall call, FleetEmpty parameters, CancellationToken cancellationToken)
    {
        var result = await RunPluginCallAsync(() => Plugins.RefreshAsync(cancellationToken)).ConfigureAwait(false);
        LogInfo($"{Capitalized(Who(call))} refreshed plugins ({result.Changes.Count} changed, {result.Unchanged} unchanged).");
        return result;
    }

    private static async Task<T> RunPluginCallAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (FleetException)
        {
            throw;
        }
        catch (KeyNotFoundException exception)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginNotFound, null, exception.Message);
        }
        catch (NotSupportedException exception)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginReadOnly, null, exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginReadOnly, null, exception.Message);
        }
        catch (ArgumentException exception)
        {
            throw new FleetException(FleetErrorCodes.InvalidParams, null, exception.Message.Split(" (Parameter", 2)[0]);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginReadOnly, null, "The node could not read or update its plugin files.");
        }
        catch (InvalidOperationException exception)
        {
            throw new FleetException(FleetNodeErrorCodes.PluginsUnavailable, null, exception.Message);
        }
    }

    /// <summary>Whether a text is a valid plugin id: 1 to 128 letters, digits, <c>.</c>, <c>_</c> or <c>-</c>, starting with a letter or digit.</summary>
    /// <param name="id">The text.</param>
    /// <returns>Whether it is a valid plugin id.</returns>
    public static bool IsPluginId(string? id)
        => id is { Length: > 0 and <= MaxPluginIdLength } && char.IsAsciiLetterOrDigit(id[0])
            && id.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}
