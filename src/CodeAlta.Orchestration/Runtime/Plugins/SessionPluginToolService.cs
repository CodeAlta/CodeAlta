using CodeAlta.Agent;
using CodeAlta.Plugins;

namespace CodeAlta.Orchestration.Runtime.Plugins;

/// <summary>
/// Merges plugin-contributed tools into session-view execution options.
/// </summary>
public sealed class SessionPluginToolService
{
    private readonly PluginOrchestrationBridge _plugins;

    /// <summary>
    /// Initializes a new instance of the <see cref="SessionPluginToolService"/> class.
    /// </summary>
    /// <param name="plugins">The headless plugin orchestration bridge.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="plugins"/> is <see langword="null"/>.</exception>
    public SessionPluginToolService(PluginOrchestrationBridge plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        _plugins = plugins;
    }

    /// <summary>
    /// Returns execution options with applicable plugin tool definitions appended by unique tool name.
    /// </summary>
    /// <param name="options">The source execution options.</param>
    /// <param name="operationOptions">Plugin operation scope options.</param>
    /// <returns>Execution options with merged plugin tools.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    public SessionExecutionOptions MergeTools(
        SessionExecutionOptions options,
        PluginAdapterOperationOptions? operationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var contributions = _plugins.CreateAgentTools(operationOptions);
        var existing = _plugins.HostTools(options.Tools);
        if (contributions.Count == 0 && ReferenceEquals(existing, options.Tools))
        {
            return options;
        }

        var tools = new List<AgentToolDefinition>(existing ?? []);
        var toolNames = new HashSet<string>(tools.Select(static tool => tool.Spec.Name), StringComparer.OrdinalIgnoreCase);
        var preferredNames = new List<string>();

        foreach (var contribution in contributions)
        {
            if (!toolNames.Add(contribution.Spec.Name))
            {
                continue;
            }

            tools.Add(contribution);
            preferredNames.Add(contribution.Spec.Name);
        }

        return new PluginAgentRunAugmentation { Tools = tools, PreferredToolNames = preferredNames }.ApplyTo(options);
    }
}
