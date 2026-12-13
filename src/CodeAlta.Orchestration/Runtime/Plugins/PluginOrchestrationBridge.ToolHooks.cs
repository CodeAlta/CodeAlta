using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Runtime.Plugins;

/// <summary>What the tool hooks of a session are for: the session, its project, its folder and its space.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProjectId">The project of the session, or <see langword="null"/> for a global session.</param>
/// <param name="WorkingDirectory">The folder the session works in.</param>
/// <param name="SpaceId">The space of the session; <see langword="null"/> applies no space.</param>
public sealed record SessionToolHookScope(string SessionId, string? ProjectId, string? WorkingDirectory, string? SpaceId)
{
    /// <summary>Gets the session this one comes from (its parent, or the session that created it); null for none.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Gets who created the session, as the session records it (an automation, a workflow, a person); null when it records none.</summary>
    public CodeAlta.Catalog.AltaActorProvenance? CreatedBy { get; init; }
}

public sealed partial class PluginOrchestrationBridge
{
    /// <summary>
    /// Creates the tool hooks of a session: every tool call the session runs, or that its agent CLI asks about, goes
    /// through the <see cref="PluginBase.OnToolCallAsync"/> and <see cref="PluginBase.OnToolResultAsync"/> of the plugins
    /// running when it is made, in their order.
    /// </summary>
    /// <param name="scope">The session.</param>
    /// <returns>The hooks, which do nothing while no plugin hooks tool calls.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is <see langword="null"/>.</exception>
    public AgentToolInterceptor CreateToolInterceptor(SessionToolHookScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new PluginToolInterceptor(this, scope);
    }

    /// <summary>
    /// Gets the boundary the requests of a confidential session pass through: the one the running plugins that apply to
    /// the session give (<see cref="PluginBase.GetProviderBoundary"/>), asked at each request.
    /// </summary>
    /// <param name="scope">The session.</param>
    /// <returns>The boundary; <see langword="null"/> when no running plugin gives boundaries to the sessions of this project.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is <see langword="null"/>.</exception>
    /// <exception cref="AgentProviderBoundaryException">
    /// Two plugins give one, a plugin failed to, or the plugin that gives boundaries is not given to the space of the
    /// session: the session sends nothing.
    /// </exception>
    public IAgentProviderBoundary? GetProviderBoundary(SessionToolHookScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var context = new PluginProviderBoundaryContext
        {
            SessionId = scope.SessionId,
            ProjectId = scope.ProjectId,
            WorkingDirectory = scope.WorkingDirectory,
            SpaceId = scope.SpaceId,
        };
        IAgentProviderBoundary? found = null;
        // The plugins the tool hooks of the session are run for: a plugin of another project or space is not asked.
        var running = _getActivePlugins();
        var options = new PluginAdapterOperationOptions { ProjectId = scope.ProjectId, ProjectPath = scope.WorkingDirectory, SessionId = scope.SessionId, SpaceId = scope.SpaceId };
        var applicable = _adapter.GetApplicableActivePlugins(running, options).ToArray();
        foreach (var active in applicable)
        {
            if (active.Instance is not { } plugin) continue;
            IAgentProviderBoundary? boundary;
            try
            {
                boundary = plugin.GetProviderBoundary(context);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or AgentProviderBoundaryException))
            {
                // A plugin that failed. What a plugin refuses itself is not caught: its message tells the user why and what to do.
                throw new AgentProviderBoundaryException($"The plugin {active.Descriptor.DisplayName ?? active.Descriptor.TypeName} could not prepare the pseudonymization of this session: nothing was sent.", exception);
            }

            if (boundary is null) continue;
            if (found is not null)
            {
                throw new AgentProviderBoundaryException("Two plugins pseudonymize this session: turn one of them off. Nothing was sent.");
            }

            found = boundary;
        }

        if (found is not null || scope.SpaceId is null) return found;
        // A plugin that pseudonymizes runs, and only the space of the session keeps it from this one: turning it on would
        // change nothing, giving it the space does. It is not asked for a boundary: it says itself that it gives some.
        var elsewhere = _adapter.GetApplicableActivePlugins(running, options with { SpaceId = null })
            .FirstOrDefault(active => !applicable.Contains(active) && GivesBoundaries(active));
        return elsewhere is null ? null : throw new AgentProviderBoundaryException(
            $"This session is confidential, and the {elsewhere.Descriptor.DisplayName ?? elsewhere.Descriptor.TypeName} plugin is limited to other spaces: give it the space of this session in Settings > Plugins. Nothing was sent.");
    }

    // A plugin whose answer fails is not named: the session is told that no plugin pseudonymizes, and sends nothing.
    private static bool GivesBoundaries(ActivePluginInstance active)
    {
        try
        {
            return active.Instance is { GivesProviderBoundaries: true };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private sealed class PluginToolInterceptor(PluginOrchestrationBridge bridge, SessionToolHookScope scope) : AgentToolInterceptor
    {
        public override async ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(call);
            var activePlugins = bridge._getActivePlugins();
            if (!PluginContributionAdapterService.HasToolHooks(activePlugins)) return AgentToolCallDecision.Allow;
            var seed = activePlugins[0];
            var (kind, plugin) = KindOf(call);
            var template = new PluginToolCallContext
            {
                Plugin = seed.Descriptor,
                Services = seed.RuntimeContext.Services,
                Invocation = call.Invocation,
                ToolKind = kind,
                ToolPluginId = plugin,
                WorkingDirectory = call.WorkingDirectory ?? scope.WorkingDirectory,
                ShellCommand = call.ShellCommand is { } shell ? new PluginShellCommand(shell.Command, shell.WorkingDirectory) : null,
                ModifiedFiles = call.ModifiedFiles,
                ParentToolCallId = call.Invocation.ParentToolCallId,
                Capabilities = CapabilitiesOf(call),
            };
            var result = await bridge._adapter.RunToolCallHooksAsync(activePlugins, template, await bridge.ResolveSessionAsync(OptionsOf(call), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            if (result.BlockMessage is { } blocked) return AgentToolCallDecision.Block(blocked);
            return result.Result is { Disposition: PluginToolCallDisposition.ReplaceArguments, ReplacementArguments: { } arguments }
                ? AgentToolCallDecision.WithArguments(arguments)
                : AgentToolCallDecision.Allow;
        }

        public override async ValueTask<AgentToolResult> AfterToolCallAsync(AgentToolHookCall call, AgentToolResult result, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(call);
            ArgumentNullException.ThrowIfNull(result);
            var activePlugins = bridge._getActivePlugins();
            if (!PluginContributionAdapterService.HasToolHooks(activePlugins)) return result;
            var seed = activePlugins[0];
            var (kind, plugin) = KindOf(call);
            var template = new PluginToolResultContext
            {
                Plugin = seed.Descriptor,
                Services = seed.RuntimeContext.Services,
                Invocation = call.Invocation,
                Result = result,
                ToolKind = kind,
                ToolPluginId = plugin,
                WorkingDirectory = call.WorkingDirectory ?? scope.WorkingDirectory,
                ShellCommand = call.ShellCommand is { } shell ? new PluginShellCommand(shell.Command, shell.WorkingDirectory) : null,
                ModifiedFiles = call.ModifiedFiles,
                ParentToolCallId = call.Invocation.ParentToolCallId,
                Capabilities = CapabilitiesOf(call),
            };
            return (await bridge._adapter.RunToolResultHooksAsync(activePlugins, template, await bridge.ResolveSessionAsync(OptionsOf(call), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)).Result;
        }

        // Plugins answer no permission prompt: only the guard of an automation approves a call in place of the user.
        private static PluginToolHookCapabilities CapabilitiesOf(AgentToolHookCall call)
            => (PluginToolHookCapabilities)(int)(call.Capabilities & AgentToolHookCapabilities.All);

        private (PluginToolKind Kind, string? Plugin) KindOf(AgentToolHookCall call)
        {
            if (call.RunByAgent) return (PluginToolKind.Agent, null);
            if (call.Spec is not { } spec) return (PluginToolKind.BuiltIn, null);
            var plugin = bridge._adapter.FindToolPlugin(spec, out var builtIn);
            return plugin switch
            {
                null => (PluginToolKind.BuiltIn, null),
                "mcp" when builtIn => (PluginToolKind.Mcp, plugin),
                _ => (PluginToolKind.Plugin, plugin),
            };
        }

        private PluginAdapterOperationOptions OptionsOf(AgentToolHookCall call)
            => MarkHeadless(new PluginAdapterOperationOptions
            {
                ProjectId = scope.ProjectId,
                ProjectPath = scope.WorkingDirectory,
                SessionId = call.Invocation.SessionId,
                SpaceId = scope.SpaceId,
                ProviderId = call.Invocation.ProviderId.Value,
                IsCodeAltaManagedProvider = IsCodeAltaManagedProvider(call.Invocation.ProviderId),
            });
    }
}
