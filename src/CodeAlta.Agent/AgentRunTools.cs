using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Agent;

/// <summary>
/// The tools of one running turn. A tool call can register tools for scripts or for the model's next request.
/// </summary>
/// <remarks>
/// The run owns it. Tools added here last until the run ends: the host prepares the session's own tools
/// again for the next run. It is how a tool that turns something on (an MCP server) makes it usable at once,
/// without ending the turn.
/// </remarks>
public sealed class AgentRunTools
{
    // Plugin commands receive a view of the same registry, with the owner fixed by the host.
    private sealed class Registry
    {
        public readonly Lock Gate = new();
        // A name alone (no definition) reserves a direct tool. A live session supplies the actual alias map.
        public readonly Dictionary<string, AgentToolDefinition?> Tools = new(StringComparer.Ordinal);
        public AgentPluginToolWrapper? Wrap;
        public Func<string, bool>? Disabled;
        public volatile bool Interactive;
        public Dictionary<string, AgentToolDefinition>? Added;
        public List<string>? Loaded;
    }

    private readonly Registry _registry;
    private readonly Guid? _owner;

    /// <summary>True only for a turn started by a direct, local user prompt. Never inferred from permission mode.</summary>
    public bool Interactive { get => _registry.Interactive; internal set => _registry.Interactive = value; }

    /// <summary>Creates the tools of a run that has none registered yet.</summary>
    public AgentRunTools() => _registry = new();

    internal AgentRunTools(IEnumerable<string> registeredNames) : this()
    {
        foreach (var name in registeredNames) _registry.Tools[name] = null;
    }

    internal AgentRunTools(IReadOnlyDictionary<string, AgentToolDefinition> tools, AgentPluginToolWrapper? wrap, Func<string, bool> disabled)
        : this()
    {
        foreach (var (name, tool) in tools) _registry.Tools.Add(name, tool);
        _registry.Wrap = wrap;
        _registry.Disabled = disabled;
    }

    private AgentRunTools(Registry registry, Guid owner) => (_registry, _owner) = (registry, owner);

    /// <summary>
    /// Gets the command's view of this run. Every registration goes through the host's wrapper for that activation.
    /// Returns null without a host binding or when asked to switch owners.
    /// </summary>
    public AgentRunTools? ForPlugin(Guid owner)
        => _registry.Wrap is null || owner == Guid.Empty || _owner is not null && _owner != owner ? null : new(_registry, owner);

    /// <summary>Registers absent tools for the rest of the run without replacing existing names.</summary>
    /// <returns>The names added.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tools"/> or one of its items is null.</exception>
    public IReadOnlyList<string> Add(IReadOnlyList<AgentToolDefinition> tools) => Register(tools, Change.Add);

    /// <summary>
    /// Registers or replaces tools for the rest of the run, for example after a plugin rebuild.
    /// A plugin command can only replace tools of its own activation.
    /// </summary>
    /// <returns>The names registered.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tools"/> or one of its items is null.</exception>
    public IReadOnlyList<string> Set(IReadOnlyList<AgentToolDefinition> tools) => Register(tools, Change.Set);

    /// <summary>
    /// Registers only absent names for scripts, never as deferred tools. Discovery does not demote existing tools
    /// or keep anything loaded in later runs.
    /// </summary>
    /// <returns>The names added.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tools"/> or one of its items is null.</exception>
    public IReadOnlyList<string> AddScriptTools(IReadOnlyList<AgentToolDefinition> tools) => Register(tools, Change.Script);

    /// <summary>
    /// Makes absent, script-only or deferred tools available to both the model and scripts. Leaves direct tools
    /// alone. A plugin command can promote only its own group's tools from the same activation.
    /// </summary>
    /// <param name="tools">The direct definitions to register.</param>
    /// <param name="canReplace">An optional further check on the existing definition, not called for absent names.</param>
    /// <returns>The names added or promoted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tools"/> or one of its items is null.</exception>
    public IReadOnlyList<string> Promote(IReadOnlyList<AgentToolDefinition> tools, Func<AgentToolSpec, bool>? canReplace = null)
        => Register(tools, Change.Promote, canReplace);

    private enum Change { Add, Set, Script, Promote }

    private IReadOnlyList<string> Register(IReadOnlyList<AgentToolDefinition> tools, Change change, Func<AgentToolSpec, bool>? canReplace = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var names = new List<string>(tools.Count);
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            // Pending tools can be called by scripts before the next request filters the updated tool list.
            if (_registry.Disabled?.Invoke(tool.Spec.Name) == true) continue;
            var name = AgentToolBridge.GetRegisteredToolName(tool.Spec.Name);
            var definition = change switch
            {
                Change.Script => tool with { Spec = tool.Spec with { Exposure = AgentToolExposure.Scripts, Deferred = false } },
                Change.Promote => tool with { Spec = tool.Spec with { Exposure = AgentToolExposure.Direct, Deferred = false } },
                _ => tool,
            };
            if (_owner is { } owner)
            {
                if (_registry.Wrap!(owner, definition) is not { } wrapped) continue;
                definition = wrapped;
            }

            lock (_registry.Gate)
            {
                if (_registry.Tools.TryGetValue(name, out var current))
                {
                    if (change is Change.Add or Change.Script) continue;
                    if (_owner is not null && current?.PluginOwner != _owner) continue;
                    if (change == Change.Promote)
                    {
                        if (current is null || Direct(current.Spec)) continue;
                        if (_owner is not null && current.Spec.Group != tool.Spec.Group) continue;
                        if (canReplace?.Invoke(current.Spec) == false) continue;
                    }
                }

                _registry.Tools[name] = definition;
                (_registry.Added ??= new(StringComparer.Ordinal))[name] = definition;
                names.Add(tool.Spec.Name);
            }
        }

        return names;
    }

    /// <summary>Whether a tool of this name is registered for the run, including script-only and deferred tools.</summary>
    /// <exception cref="ArgumentException"><paramref name="toolName"/> is blank.</exception>
    public bool Contains(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_registry.Gate) return _registry.Tools.ContainsKey(AgentToolBridge.GetRegisteredToolName(toolName));
    }

    /// <summary>Whether the model has this tool directly, without script-only exposure or deferral.</summary>
    /// <exception cref="ArgumentException"><paramref name="toolName"/> is blank.</exception>
    public bool IsDirect(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_registry.Gate) return _registry.Tools.TryGetValue(AgentToolBridge.GetRegisteredToolName(toolName), out var tool) && (tool is null || Direct(tool.Spec));
    }

    private static bool Direct(AgentToolSpec spec) => !spec.Deferred && spec.Exposure != AgentToolExposure.Scripts;

    /// <summary>Whether a tool of this name is registered for the run as a deferred tool (<see cref="AgentToolSpec.Deferred"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="toolName"/> is blank.</exception>
    public bool IsDeferred(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_registry.Gate) return _registry.Tools.GetValueOrDefault(AgentToolBridge.GetRegisteredToolName(toolName))?.Spec.Deferred == true;
    }

    /// <summary>Gets the deferred tools of the run (<see cref="AgentToolSpec.Deferred"/>), in no order.</summary>
    public IReadOnlyList<AgentToolSpec> GetDeferredTools()
    {
        lock (_registry.Gate) return [.. _registry.Tools.Values.Where(static tool => tool?.Spec.Deferred == true).Select(static tool => tool!.Spec)];
    }

    /// <summary>
    /// Records that the session loaded tools, by the references of what they come from (<c>mcp:server/tool</c>,
    /// <c>mcp:server</c>): the session journals them and keeps them in its state, and the plugins are given them
    /// at each later run, a resumed session included, to register those tools again.
    /// </summary>
    /// <remarks>It does not register a tool: <see cref="Add"/> does that for the rest of this run.</remarks>
    /// <param name="references">The references, in the form of the plugin that registers their tools.</param>
    /// <exception cref="ArgumentNullException"><paramref name="references"/> is null.</exception>
    public void KeepLoaded(IEnumerable<string> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        lock (_registry.Gate)
        {
            foreach (var reference in references)
            {
                if (string.IsNullOrWhiteSpace(reference)) continue;
                var trimmed = reference.Trim();
                if (_registry.Loaded?.Contains(trimmed, StringComparer.Ordinal) != true) (_registry.Loaded ??= []).Add(trimmed);
            }
        }
    }

    // The session takes the references kept since a tool call, to journal them.
    internal IReadOnlyList<string>? TakeLoaded()
    {
        lock (_registry.Gate)
        {
            var loaded = _registry.Loaded;
            _registry.Loaded = null;
            return loaded;
        }
    }

    // A second script in the same response can discover a new tool before the model's next request.
    internal IReadOnlyList<AgentToolSpec> ScriptTools(string parentName)
    {
        lock (_registry.Gate)
        {
            return [.. _registry.Tools.Values.OfType<AgentToolDefinition>()
                .Where(tool => tool.Spec.Exposure != AgentToolExposure.Model && tool.Spec.Name != parentName)
                .Select(static tool => tool.Spec)];
        }
    }

    // A tool added since the last model request, which a script may call at once: an MCP server it activated.
    internal AgentToolDefinition? FindPending(string toolName)
    {
        var name = AgentToolBridge.GetRegisteredToolName(toolName);
        lock (_registry.Gate) return _registry.Added?.GetValueOrDefault(name);
    }

    // The run takes what was added since its last model request.
    internal IReadOnlyList<AgentToolDefinition>? Take()
    {
        lock (_registry.Gate)
        {
            var added = _registry.Added;
            _registry.Added = null;
            return added is null ? null : [.. added.Values];
        }
    }
}

internal delegate AgentToolDefinition? AgentPluginToolWrapper(Guid owner, AgentToolDefinition tool);
