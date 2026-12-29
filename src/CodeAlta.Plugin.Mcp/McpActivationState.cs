namespace CodeAlta.Plugin.Mcp;

internal sealed class McpActivationState
{
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, McpActivationScopeState> _scopes = new(StringComparer.Ordinal);

    internal event Action<string>? Changed;

    public IReadOnlyList<string> GetActiveServers(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.ActiveServers.Union(state.AutomaticServers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    // The tools activated one by one, on servers that are not active as a whole: (server, tool name on the server).
    public IReadOnlyList<(string Server, string Tool)> GetActiveTools(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.ActiveTools.Where(tool => !state.ActiveServers.Contains(tool.Server))
                    .OrderBy(static tool => tool.Server, StringComparer.Ordinal).ThenBy(static tool => tool.Tool, StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    // The servers the session uses: those active as a whole and those with a tool activated.
    public IReadOnlyList<string> GetUsedServers(string scopeKey, bool includeAutomatic = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.ActiveServers.Concat(state.ActiveTools.Select(static tool => tool.Server))
                    .Union(includeAutomatic ? state.AutomaticServers : [], StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    // Whether a session has explicitly activated this tool: its server is active, or the tool is.
    public bool IsActive(string scopeKey, string server, string tool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state) && (state.ActiveServers.Contains(server) || state.ActiveTools.Contains((server, tool)));
        }
    }

    // Tools actually called by the session (direct, deferred, exec, or alta mcp tool call).
    public IReadOnlyList<(string Server, string Tool)> GetUsedTools(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.UsedTools.OrderBy(static tool => tool.Server, StringComparer.Ordinal).ThenBy(static tool => tool.Tool, StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    // Policy-configured eager tools loaded on the session's last run.
    public IReadOnlyList<(string Server, string Tool)> GetEagerTools(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.EagerTools.OrderBy(static tool => tool.Server, StringComparer.Ordinal).ThenBy(static tool => tool.Tool, StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    public void RecordUsedTool(string scopeKey, string server, string tool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(tool))
        {
            return;
        }

        var changed = false;
        lock (_syncRoot)
        {
            changed = GetOrCreateScope(scopeKey).UsedTools.Add((server.Trim(), tool.Trim()));
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }
    }

    public void SetEagerTools(string scopeKey, IEnumerable<(string Server, string Tool)> tools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(tools);
        var next = new HashSet<(string Server, string Tool)>();
        foreach (var (server, tool) in tools)
        {
            if (!string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(tool))
            {
                next.Add((server.Trim(), tool.Trim()));
            }
        }

        var changed = false;
        lock (_syncRoot)
        {
            if (!_scopes.TryGetValue(scopeKey, out var state))
            {
                if (next.Count == 0)
                {
                    return;
                }

                state = GetOrCreateScope(scopeKey);
            }

            if (!state.EagerTools.SetEquals(next))
            {
                state.EagerTools.Clear();
                foreach (var entry in next)
                {
                    state.EagerTools.Add(entry);
                }

                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }
    }

    public IReadOnlyList<(string Server, string Tool)> ActivateTools(string scopeKey, IEnumerable<(string Server, string Tool)> tools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(tools);
        var changed = false;
        lock (_syncRoot)
        {
            var state = GetOrCreateScope(scopeKey);
            foreach (var (server, tool) in tools)
            {
                if (!string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(tool))
                {
                    changed |= state.ActiveTools.Add((server.Trim(), tool.Trim()));
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }

        return GetActiveTools(scopeKey);
    }

    public IReadOnlyDictionary<string, int> GetToolCounts(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? new Dictionary<string, int>(state.ToolCounts, StringComparer.Ordinal)
                : new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }

    public IReadOnlyList<string> ActivateServers(string scopeKey, IEnumerable<string> serverKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(serverKeys);
        IReadOnlyList<string> activeServers;
        var changed = false;
        lock (_syncRoot)
        {
            var state = GetOrCreateScope(scopeKey);
            foreach (var serverKey in serverKeys)
            {
                if (!string.IsNullOrWhiteSpace(serverKey))
                {
                    changed |= state.ActiveServers.Add(serverKey.Trim());
                }
            }

            activeServers = state.ActiveServers.OrderBy(static server => server, StringComparer.Ordinal).ToArray();
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }

        return activeServers;
    }

    public void ForgetScope(string scopeKey)
    {
        lock (_syncRoot)
        {
            if (!_scopes.Remove(scopeKey)) return;
        }

        Changed?.Invoke(scopeKey);
    }

    // Forgets the servers, and the tools of the servers, a session may no longer use (removed, or out of its space).
    public void RetainServers(string scopeKey, Func<string, bool> keep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(keep);
        var changed = false;
        lock (_syncRoot)
        {
            if (!_scopes.TryGetValue(scopeKey, out var state))
            {
                return;
            }

            changed |= state.ActiveServers.RemoveWhere(server => !keep(server)) > 0;
            changed |= state.AutomaticServers.RemoveWhere(server => !keep(server)) > 0;
            changed |= state.ActiveTools.RemoveWhere(tool => !keep(tool.Server)) > 0;
            changed |= state.UsedTools.RemoveWhere(tool => !keep(tool.Server)) > 0;
            changed |= state.EagerTools.RemoveWhere(tool => !keep(tool.Server)) > 0;
            foreach (var serverKey in state.ToolCounts.Keys.Where(server => !keep(server)).ToArray())
            {
                changed |= state.ToolCounts.Remove(serverKey);
            }
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }
    }

    public void UpdateToolCounts(string scopeKey, IReadOnlyDictionary<string, int> counts, IReadOnlySet<string>? automatic = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(counts);
        var changed = false;
        lock (_syncRoot)
        {
            if (!_scopes.TryGetValue(scopeKey, out var state) && counts.Count == 0) return;
            state ??= GetOrCreateScope(scopeKey);
            // Automatic activations describe this run only. Never restore them as explicit loads.
            if (automatic is not null && (automatic.Count > 0 || state.AutomaticServers.Count > 0))
            {
                var next = counts.Keys.Where(automatic.Contains).ToHashSet(StringComparer.Ordinal);
                if (!state.AutomaticServers.SetEquals(next))
                {
                    foreach (var key in state.AutomaticServers) state.ToolCounts.Remove(key);
                    state.AutomaticServers = next;
                    changed = true;
                }
            }

            foreach (var serverKey in state.ActiveServers.Concat(state.ActiveTools.Select(static tool => tool.Server)).Concat(state.AutomaticServers).Distinct(StringComparer.Ordinal))
            {
                if (automatic is null && state.AutomaticServers.Contains(serverKey)) continue;
                var count = counts.TryGetValue(serverKey, out var value) ? value : 0;
                if (!state.ToolCounts.TryGetValue(serverKey, out var previous) || previous != count)
                {
                    state.ToolCounts[serverKey] = count;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke(scopeKey);
        }
    }

    // The project and active workspace folders the runs of a session start their servers for: its activations and
    // alta mcp calls use the same scope (including an explicit projectless global scope where both are null).
    public void SetSessionScope(string scopeKey, string? projectDirectory, string? workspaceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            var state = GetOrCreateScope(scopeKey);
            state.HasSessionScope = true;
            state.ProjectDirectory = string.IsNullOrWhiteSpace(projectDirectory) ? null : projectDirectory;
            state.WorkspaceDirectory = string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory;
        }
    }

    public bool TryGetSessionScope(string scopeKey, out string? projectDirectory, out string? workspaceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            if (_scopes.TryGetValue(scopeKey, out var state) && state.HasSessionScope)
            {
                projectDirectory = state.ProjectDirectory;
                workspaceDirectory = state.WorkspaceDirectory;
                return true;
            }
        }

        projectDirectory = null;
        workspaceDirectory = null;
        return false;
    }

    public void SetProjectDirectory(string scopeKey, string? projectDirectory)
        => SetSessionScope(scopeKey, projectDirectory, projectDirectory);

    public string? GetProjectDirectory(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state) ? state.ProjectDirectory : null;
        }
    }

    // Holds the entry a skill of a server was loaded from: its files are read against it until it is loaded again.
    public void HoldSkill(string scopeKey, McpHeldSkill held)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        ArgumentNullException.ThrowIfNull(held);
        lock (_syncRoot)
        {
            GetOrCreateScope(scopeKey).HeldSkills[(held.Server, held.Entry.Uri)] = held;
        }
    }

    // The skills of a server a session loaded, with the entries they were loaded from.
    public IReadOnlyList<McpHeldSkill> GetHeldSkills(string scopeKey, string server)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            return _scopes.TryGetValue(scopeKey, out var state)
                ? state.HeldSkills.Values.Where(held => string.Equals(held.Server, server, StringComparison.Ordinal))
                    .OrderBy(static held => held.Entry.Uri, StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    // Lets a skill go: it changed on its server, and is to be loaded again.
    public void ReleaseSkill(string scopeKey, string server, string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        lock (_syncRoot)
        {
            if (_scopes.TryGetValue(scopeKey, out var state)) state.HeldSkills.Remove((server, uri));
        }
    }

    public static string ResolveScopeKey(string? sessionId, string? projectPath)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return "session:" + sessionId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            return "project:" + Path.GetFullPath(projectPath.Trim());
        }

        return "global";
    }

    private McpActivationScopeState GetOrCreateScope(string scopeKey)
    {
        if (!_scopes.TryGetValue(scopeKey, out var state))
        {
            state = new McpActivationScopeState();
            _scopes.Add(scopeKey, state);
        }

        return state;
    }

    private sealed class McpActivationScopeState
    {
        public HashSet<string> ActiveServers { get; } = new(StringComparer.Ordinal);

        public HashSet<string> AutomaticServers { get; set; } = new(StringComparer.Ordinal);

        public HashSet<(string Server, string Tool)> ActiveTools { get; } = [];

        public HashSet<(string Server, string Tool)> UsedTools { get; } = [];

        public HashSet<(string Server, string Tool)> EagerTools { get; } = [];

        public Dictionary<string, int> ToolCounts { get; } = new(StringComparer.Ordinal);

        public bool HasSessionScope { get; set; }

        public string? ProjectDirectory { get; set; }

        public string? WorkspaceDirectory { get; set; }

        public Dictionary<(string Server, string Uri), McpHeldSkill> HeldSkills { get; } = [];
    }
}

// A skill of a server a session loaded: the entry it was loaded from, against which its files are read, and the bytes
// read of it, which bound a skill whose server generates its files.
internal sealed class McpHeldSkill(string server, McpSkillEntry entry)
{
    private long _bytesRead;

    public string Server { get; } = server;

    public McpSkillEntry Entry { get; } = entry;

    public long BytesRead => Interlocked.Read(ref _bytesRead);

    // Counts bytes read of the skill; false, without counting them, when they would go over the limit of a skill.
    public bool TryCount(long bytes)
    {
        while (true)
        {
            var read = Interlocked.Read(ref _bytesRead);
            if (read + bytes > McpSkills.MaximumTotalBytes) return false;
            if (Interlocked.CompareExchange(ref _bytesRead, read + bytes, read) == read) return true;
        }
    }
}
