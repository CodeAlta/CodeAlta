using XenoAtom.Logging;

namespace CodeAlta.Plugin.Mcp;

/// <summary>
/// Keeps the MCP servers a session uses connected between its tool calls, from the listing of their tools at the start
/// of its runs to its last call.
/// </summary>
/// <remarks>
/// A server can hold state from one call to the next (a browser snapshot whose element ids the next call uses), and
/// starting it for every call, or for every run that lists its tools, costs seconds. Each session gets its own
/// connections, used by one call or listing at a time. They are closed when a call could not be completed (the next one
/// starts afresh), after they stayed unused for <see cref="DefaultIdleLifetime"/>, and with the plugin. A listing keeps
/// the connections that answer, and tries again at the next use the servers that could not be started.
/// </remarks>
internal sealed class McpSessionConnections : IAsyncDisposable
{
    /// <summary>How long the connections of a session stay open without a call or a listing.</summary>
    internal static readonly TimeSpan DefaultIdleLifetime = TimeSpan.FromMinutes(15);

    /// <summary>How long shutdown waits for an in-flight MCP call to unwind after cancellation before closing connections.</summary>
    internal TimeSpan ShutdownCallWait { get; init; } = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeSpan _idleLifetime;
    private readonly TimeProvider _time;
    private ITimer? _sweeper;
    private bool _disposed;

    public McpSessionConnections()
        : this(configCache: null)
    {
    }

    public McpSessionConnections(McpConfigCache? configCache)
        : this(DefaultIdleLifetime, TimeProvider.System, configCache)
    {
    }

    public McpSessionConnections(McpConfigCache? configCache, bool advertiseApps)
        : this(DefaultIdleLifetime, TimeProvider.System, configCache, advertiseApps)
    {
    }

    public McpSessionConnections(McpConfigCache? configCache, bool advertiseApps, bool loadsSkills)
        : this(DefaultIdleLifetime, TimeProvider.System, configCache, advertiseApps, loadsSkills)
    {
    }

    internal McpSessionConnections(TimeSpan idleLifetime, TimeProvider time, McpConfigCache? configCache = null, bool advertiseApps = false, bool loadsSkills = false)
    {
        ArgumentNullException.ThrowIfNull(time);
        _idleLifetime = idleLifetime;
        _time = time;
        ConfigCache = configCache;
        AdvertiseApps = advertiseApps;
        LoadsSkills = loadsSkills;
    }

    /// <summary>The cache of configuration the runtimes of the sessions read through, or null.</summary>
    internal McpConfigCache? ConfigCache { get; }

    /// <summary>Whether the servers are told that the host shows the views of MCP Apps.</summary>
    internal bool AdvertiseApps { get; }

    /// <summary>Whether the servers are told that the host loads their skills, and their skills are listed.</summary>
    internal bool LoadsSkills { get; }

    /// <summary>Creates a runtime as the ones of the sessions: same configuration cache, same capabilities.</summary>
    /// <summary>Gets or sets what is told each value of a secret the servers of the sessions are given (the masking of the host); null tells nothing.</summary>
    internal Action<string>? SecretIssued { get; set; }

    /// <summary>Gets or sets what gives the secrets kept in vaults the host holds; null for a host without them.</summary>
    internal Func<CodeAlta.Agent.Runtime.IBoundSecretSource?>? BoundSecrets { get; set; }

    internal McpRuntimeService CreateRuntime(McpHome home) => new(home, ConfigCache, AdvertiseApps, LoadsSkills) { SecretIssued = SecretIssued, BoundSecrets = BoundSecrets };

    /// <summary>The number of sessions that hold connections.</summary>
    internal int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary>Calls a tool on the connections of a session, opening them at its first call.</summary>
    /// <exception cref="ObjectDisposedException">The connections were closed with the plugin.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled.</exception>
    public async Task<McpRuntimeToolCallResult?> CallToolAsync(
        string sessionId,
        McpRuntimeRequest request,
        string server,
        string tool,
        IReadOnlyDictionary<string, object?> arguments,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        return await UseAsync(sessionId, request, async (entry, token) =>
        {
            var result = await entry.Runtime.CallToolAsync(request, server, tool, arguments, diagnostics, token).ConfigureAwait(false);
            if (result is null)
            {
                // The server did not start, the call timed out or the connection broke: what is cached
                // is no longer trusted. The next call connects again.
                await entry.Runtime.DisposeAsync().ConfigureAwait(false);
                entry.Runtime = CreateRuntime(request.Home);
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a request of the view of a tool call (MCP Apps) on the connections of its session: the server the model called
    /// is the one the view talks to, with its state. A refusal leaves the connections open; a call or a read that broke
    /// closes them, as a broken call of the model does.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The connections were closed with the plugin.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled.</exception>
    public async Task<T?> UseForViewAsync<T>(
        string sessionId,
        McpRuntimeRequest request,
        Func<McpRuntimeService, IList<McpRuntimeDiagnostic>, CancellationToken, Task<T?>> use,
        IList<McpRuntimeDiagnostic> diagnostics,
        CancellationToken cancellationToken)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(use);
        ArgumentNullException.ThrowIfNull(diagnostics);
        return await UseAsync(sessionId, request, async (entry, token) =>
        {
            var result = await use(entry.Runtime, diagnostics, token).ConfigureAwait(false);
            if (result is null && diagnostics.Any(static diagnostic => diagnostic.Code is "tool_timeout" or "tool_call_failed" or "resource_timeout" or "resource_read_failed"))
            {
                await entry.Runtime.DisposeAsync().ConfigureAwait(false);
                entry.Runtime = CreateRuntime(request.Home);
            }
            else
            {
                entry.Runtime.ForgetFailedServers();
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the tools of servers on the connections of a session, as the start of its run does: a server started for
    /// the listing stays connected for the calls that follow, and a connection already open answers without a new start.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The connections were closed with the plugin.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled.</exception>
    public async Task<McpRuntimeToolSearchResult> ListToolsForServersAsync(
        string sessionId,
        McpRuntimeRequest request,
        IReadOnlyCollection<string> serverKeys,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(serverKeys);
        return await UseAsync(sessionId, request, async (entry, token) =>
        {
            try
            {
                return await entry.Runtime.ListToolsForServersAsync(request, serverKeys, token).ConfigureAwait(false);
            }
            finally
            {
                // A server that could not be started is tried again by the next call or listing, as a new start would be.
                entry.Runtime.ForgetFailedServers();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    // Runs one use of the connections of a session: a call or a listing, one at a time.
    private async Task<T> UseAsync<T>(string sessionId, McpRuntimeRequest request, Func<Entry, CancellationToken, Task<T>> use, CancellationToken cancellationToken)
    {
        // A session attached again with another identity, workspace (worktree), or since the environment of the application changed, has other
        // servers: the ones it had close when idle.
        var projectDirectory = string.IsNullOrWhiteSpace(request.ProjectDirectory) ? string.Empty : Path.GetFullPath(request.ProjectDirectory);
        var workspaceDirectory = request.EffectiveWorkspaceDirectory ?? string.Empty;
        var key = string.Join('\n', sessionId, projectDirectory, workspaceDirectory, request.Home.Key, request.Environment?.Revision ?? 0, McpRuntimeService.EnvironmentKey(request.Environment));
        while (true)
        {
            Entry entry;
            CancellationTokenSource linked;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                if (!_entries.TryGetValue(key, out entry!))
                {
                    _entries[key] = entry = new Entry(CreateRuntime(request.Home));
                    _sweeper ??= _time.CreateTimer(static state => _ = ((McpSessionConnections)state!).CloseIdleAsync(), this,
                        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                }
            }

            using (linked)
            {
                try
                {
                    await entry.Calls.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _lifetime.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(McpSessionConnections));
                }

                try
                {
                    // Closed while this use waited for its turn: the session starts with new connections.
                    if (entry.Closed) continue;
                    return await use(entry, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _lifetime.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(McpSessionConnections));
                }
                finally
                {
                    // Also after a canceled use: the idle time counts from the end of the last one.
                    entry.LastUsed = _time.GetUtcNow();
                    entry.Calls.Release();
                }
            }
        }
    }

    /// <summary>Closes the connections that no call or listing used for the idle lifetime.</summary>
    internal async Task CloseIdleAsync()
    {
        List<Entry>? idle = null;
        lock (_gate)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            foreach (var (key, entry) in _entries)
            {
                // A session in a call is not idle, however long its previous call was ago.
                if (now - entry.LastUsed < _idleLifetime || !entry.Calls.Wait(0)) continue;
                entry.Closed = true;
                entry.Calls.Release();
                _entries.Remove(key);
                (idle ??= []).Add(entry);
            }

            if (_entries.Count == 0)
            {
                _sweeper?.Dispose();
                _sweeper = null;
            }
        }

        if (idle is null) return;
        foreach (var entry in idle) await CloseAsync(entry).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _sweeper?.Dispose();
            _sweeper = null;
            entries = [.. _entries.Values];
            _entries.Clear();
        }

        // Bound and isolate lifetime cancellation so a blocking or failing cancellation callback never skips closing entries.
        var cancelTask = _lifetime.CancelAsync();
        try
        {
            await cancelTask.WaitAsync(ShutdownCallWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogWarning($"Canceling in-flight MCP session calls did not finish within {(int)ShutdownCallWait.TotalSeconds} s during shutdown; closing connections.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogWarning($"Canceling in-flight MCP session calls failed ({exception.GetType().Name}); closing connections.");
        }

        if (entries.Length == 1)
        {
            await DisposeEntryAsync(entries[0]).ConfigureAwait(false);
        }
        else if (entries.Length > 1)
        {
            await Task.WhenAll(entries.Select(DisposeEntryAsync)).ConfigureAwait(false);
        }

        if (cancelTask.IsCompleted)
        {
            _ = cancelTask.Exception;
            _lifetime.Dispose();
        }
        else
        {
            _ = cancelTask.ContinueWith(
                static (task, state) =>
                {
                    _ = task.Exception;
                    ((CancellationTokenSource)state!).Dispose();
                },
                _lifetime,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task DisposeEntryAsync(Entry entry)
    {
        // Cancel any in-flight call first and give it a bounded grace period to unwind cleanly before closing its runtime.
        var acquired = await entry.Calls.WaitAsync(ShutdownCallWait).ConfigureAwait(false);
        entry.Closed = true;
        var runtime = entry.Runtime;
        if (acquired)
        {
            entry.Calls.Release();
        }
        else
        {
            LogWarning($"An in-flight MCP session call did not finish within {(int)ShutdownCallWait.TotalSeconds} s during shutdown; closing connections.");
        }

        await CloseAsync(runtime).ConfigureAwait(false);
    }

    private static void LogWarning(string message)
    {
        if (!LogManager.IsInitialized) return;
        try { LogManager.GetLogger("CodeAlta.Plugin.Mcp").Warn(message); }
        catch (InvalidOperationException) { }
    }

    private static async Task CloseAsync(Entry entry) => await CloseAsync(entry.Runtime).ConfigureAwait(false);

    private static async Task CloseAsync(McpRuntimeService runtime)
    {
        try { await runtime.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            // A server that does not close cleanly is closed all the same: there is nobody to tell.
        }
    }

    private sealed class Entry(McpRuntimeService runtime)
    {
        private volatile McpRuntimeService _runtime = runtime;
        private volatile bool _closed;

        public SemaphoreSlim Calls { get; } = new(1, 1);
        public McpRuntimeService Runtime { get => _runtime; set => _runtime = value; }
        public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.MaxValue;
        public bool Closed { get => _closed; set => _closed = value; }
    }
}
