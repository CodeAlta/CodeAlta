using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugins;

/// <summary>
/// Runtime-owned plugin task service that links scheduled work to the plugin activation lifetime.
/// </summary>
public sealed class PluginRuntimeTaskService : IPluginTaskService
{
    private readonly object _gate = new();
    private readonly CancellationToken _lifetimeCancellationToken;
    private readonly ISessionRetentionAdmission? _sessionRetentionAdmission;
    private readonly List<TrackedPluginTask> _runningTasks = [];
    private bool _closed;
    private PluginOwnedOperation? _close;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginRuntimeTaskService"/> class.
    /// </summary>
    /// <param name="lifetimeCancellationToken">The token cancelled when the plugin activation is deactivated.</param>
    public PluginRuntimeTaskService(CancellationToken lifetimeCancellationToken)
        : this(lifetimeCancellationToken, null)
    {
    }

    /// <summary>Creates a task owner with the host's optional session-retention admission.</summary>
    /// <param name="lifetimeCancellationToken">The token cancelled when the plugin activation is deactivated.</param>
    /// <param name="sessionRetentionAdmission">The admission owner, or null for a host without retention.</param>
    public PluginRuntimeTaskService(CancellationToken lifetimeCancellationToken, ISessionRetentionAdmission? sessionRetentionAdmission)
    {
        _lifetimeCancellationToken = lifetimeCancellationToken;
        _sessionRetentionAdmission = sessionRetentionAdmission;
    }

    /// <inheritdoc />
    public bool HasRunningTasks
    {
        get
        {
            lock (_gate)
            {
                RemoveCompletedTasks();
                return _runningTasks.Count != 0;
            }
        }
    }

    /// <inheritdoc />
    public int RunningTaskCount
    {
        get
        {
            lock (_gate)
            {
                RemoveCompletedTasks();
                return _runningTasks.Count;
            }
        }
    }

    /// <inheritdoc />
    public PluginTaskHandle Run(string name, Func<CancellationToken, ValueTask> work, PluginTaskOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(work);

        options ??= new PluginTaskOptions();
        TrackedPluginTask tracked;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            RemoveCompletedTasks();
            IDisposable? protection = null;
            if (!options.SessionRetentionIndependent && _sessionRetentionAdmission is { } admission)
                protection = admission.TryProtectAll() ?? throw new InvalidOperationException("Session retirement prevents starting this plugin task.");
            try
            {
                tracked = new TrackedPluginTask(this, name, work, options, protection);
                _runningTasks.Add(tracked);
            }
            catch
            {
                protection?.Dispose();
                throw;
            }
        }

        tracked.Launch();
        return tracked.Handle;
    }

    /// <inheritdoc />
    public async ValueTask WhenIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            PluginOwnedOperation[] runningTasks;
            lock (_gate)
            {
                RemoveCompletedTasks();
                if (_runningTasks.Count == 0)
                {
                    return;
                }

                runningTasks = [.. _runningTasks.Select(static task => task.Cleanup)];
            }

            // Work faults remain on the handle. Cancellation-cleanup faults prohibit lifetime release.
            await PluginOwnedOperation.JoinAsync(runningTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Requests cancellation for all currently tracked plugin tasks.
    /// </summary>
    public void CancelAll()
    {
        TrackedPluginTask[] runningTasks;
        lock (_gate)
        {
            RemoveCompletedTasks();
            runningTasks = [.. _runningTasks];
        }

        foreach (var task in runningTasks)
        {
            task.RequestCancellation();
        }
    }

    internal Task CloseForReleaseAsync()
    {
        PluginOwnedOperation close;
        lock (_gate)
        {
            _closed = true;
            close = _close ??= new PluginOwnedOperation(async () =>
            {
                CancelAll();
                await WhenIdleAsync().ConfigureAwait(false);
            });
        }
        close.Launch();
        return close.Work;
    }

    private static Task StartTask(Func<CancellationToken, ValueTask> work, CancellationToken cancellationToken, bool longRunning)
    {
        return longRunning
            ? Task.Factory.StartNew(
                static state => RunWorkAsync((WorkState)state!),
                new WorkState(work, cancellationToken),
                cancellationToken,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default).Unwrap()
            : Task.Run(() => RunWorkAsync(new WorkState(work, cancellationToken)), cancellationToken);
    }

    private static async Task RunWorkAsync(WorkState state)
    {
        await state.Work(state.CancellationToken).ConfigureAwait(false);
    }

    private void RemoveCompletedTasks()
    {
        // Metadata only: both original cleanup and its observer are terminal before retirement.
        for (var index = _runningTasks.Count - 1; index >= 0; index--)
        {
            var outcome = _runningTasks[index].Cleanup.Outcome;
            if (outcome.IsCompletedSuccessfully && outcome.Result is null) _runningTasks.RemoveAt(index);
        }
    }

    private readonly record struct WorkState(Func<CancellationToken, ValueTask> Work, CancellationToken CancellationToken);

    private sealed class TrackedPluginTask
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly PluginRuntimeTaskService _owner;
        private readonly PluginOwnedOperation _work;
        private readonly IDisposable? _protection;
        private PluginOwnedOperation? _cancel;
        private bool _completed;

        internal TrackedPluginTask(PluginRuntimeTaskService owner, string name, Func<CancellationToken, ValueTask> work, PluginTaskOptions options, IDisposable? protection)
        {
            _owner = owner;
            _protection = protection;
            _work = new PluginOwnedOperation(async () =>
            {
                // Do not use a linked CTS whose synchronous propagation can run plugin control callbacks.
                using var registration = owner._lifetimeCancellationToken.UnsafeRegister(static state => ((TrackedPluginTask)state!).RequestCancellation(), this);
                owner._lifetimeCancellationToken.ThrowIfCancellationRequested();
                await StartTask(async token =>
                {
                    // Async control propagation is not the entry gate: recheck lifetime at actual callback entry.
                    owner._lifetimeCancellationToken.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    var original = work(token).AsTask();
                    try { await original.ConfigureAwait(false); }
                    catch when (original.Exception is { } failure && PluginDependencyRetention.Contains(failure))
                    {
                        // Await selects one failure; a retained dependency may be a different sibling.
                        throw failure;
                    }
                }, _cancellation.Token, options.LongRunning).ConfigureAwait(false);
            });
            Handle = new PluginTaskHandle(name, options.Description, options.LongRunning, DateTimeOffset.UtcNow, _work.Work, RequestCancellation);
            Cleanup = new PluginOwnedOperation(CleanupAsync);
        }

        internal PluginTaskHandle Handle { get; }
        internal PluginOwnedOperation Cleanup { get; }
        internal void Launch() { Cleanup.Launch(); _work.Launch(); }

        internal void RequestCancellation()
        {
            PluginOwnedOperation cancel;
            lock (_gate)
            {
                if (_completed) return;
                cancel = _cancel ??= new PluginOwnedOperation(_cancellation.CancelAsync);
            }
            cancel.Launch();
        }

        private async Task CleanupAsync()
        {
            var failure = await _work.Outcome.ConfigureAwait(false);
            PluginOwnedOperation? cancel;
            lock (_gate) { _completed = true; cancel = _cancel; }
            try
            {
                if (cancel is not null) await PluginOwnedOperation.JoinAsync([cancel]).ConfigureAwait(false);
                if (failure is not null && PluginDependencyRetention.Contains(failure))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                _cancellation.Dispose();
                _protection?.Dispose();
            }
            catch
            {
                // Retain the failed control and CTS and refuse further work. Idle cannot authorize release.
                lock (_owner._gate) _owner._closed = true;
                throw;
            }
        }
    }
}

internal sealed class PluginRuntimeServices : IPluginServices
{
    private const string UnresolvedProjectScopeId = "__codealta_unresolved_project_scope__";

    private readonly IPluginServices _inner;
    private readonly IPluginStateStore? _state;
    private readonly IPluginDatabase? _database;

    public PluginRuntimeServices(
        Logger logger,
        string pluginRuntimeKey,
        PluginScope scope,
        string? scopeProjectId,
        IPluginServices inner,
        IPluginTaskService tasks,
        IPluginStateStore? state = null,
        IPluginDatabase? database = null,
        string? pluginId = null,
        Func<CodeAlta.Catalog.SpaceAssignments>? spaceAssignments = null,
        bool builtIn = false,
        IPluginSettingsService? settings = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRuntimeKey);
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(tasks);
        Logger = logger;
        _inner = inner;
        _state = state;
        _database = database;
        Tasks = tasks;
        Alta = new PluginRuntimeAltaService(pluginRuntimeKey, scope, scopeProjectId, inner.Alta);
        // The host that shows canvases tells each plugin's service apart: a plugin only sees its own.
        Canvases = inner.Canvases is IPluginCanvasRuntimeService canvases ? canvases.ForPlugin(pluginRuntimeKey) : inner.Canvases;
        Ui = inner.Ui is IPluginUiRuntimeService ui ? ui.ForPlugin(pluginRuntimeKey) : inner.Ui;
        // A plugin of the user is assigned to spaces by its id; a plugin of a project follows its project.
        Spaces = scope == PluginScope.Global && spaceAssignments is not null
            ? new AssignedSpaces(pluginId ?? PluginContributionRegistry.PluginIdOf(pluginRuntimeKey, null), spaceAssignments)
            : inner.Spaces;
        // Asks answer for the user: the host decides which plugin may, and a host that does not tell plugins apart gives none.
        Asks = inner.Asks is IPluginAskRuntimeService asks ? asks.ForPlugin(pluginRuntimeKey, builtIn) : NoopPluginAskService.Instance;
        Permissions = inner.Permissions is IPluginPermissionRuntimeService permissions ? permissions.ForPlugin(pluginRuntimeKey, builtIn) : NoopPluginPermissionService.Instance;
        Machines = inner.Machines is IPluginMachineRuntimeService machines ? machines.ForPlugin(pluginRuntimeKey, builtIn) : NoopPluginMachineService.Instance;
        // The settings of this plugin alone, under its id in the configuration.
        var hostSettings = settings ?? inner.Settings;
        Settings = hostSettings is PluginSettingsStore store
            ? store.ForPlugin(pluginId ?? PluginContributionRegistry.PluginIdOf(pluginRuntimeKey, null), scope == PluginScope.Project ? scopeProjectId ?? UnresolvedProjectScopeId : null)
            : hostSettings;
    }

    public Logger Logger { get; }

    // The host that tells the plugins apart gives each its own: what a plugin shows is tied to it.
    public IPluginUiService Ui { get; }

    // The store of the host when it has one; else the files of this plugin.
    public IPluginStateStore State => _state ?? _inner.State;

    // The tables of this plugin when the host has a database; else what the host gave, which has none.
    public IPluginDatabase Database => _database ?? _inner.Database;

    // The workspace of the host, which tells the folders a sub-project inherits from when the runtime knows them.
    public IPluginWorkspaceService Workspace => _workspace ??= InheritedProjectRoots is { } inherited ? new InheritingWorkspace(_inner.Workspace, inherited) : _inner.Workspace;

    private IPluginWorkspaceService? _workspace;

    internal Func<string, IReadOnlyList<string>>? InheritedProjectRoots { get; init; }

    public IPluginSessionService Sessions => _inner.Sessions;

    public IPluginPromptService Prompts => _inner.Prompts;

    public IPluginAgentService Agents => _inner.Agents;

    public IPluginProviderService Providers => _inner.Providers;

    public IPluginTaskService Tasks { get; }

    public IPluginAltaService Alta { get; }

    public IPluginCanvasService Canvases { get; }

    public IPluginIdentityService Identity => _inner.Identity;

    // The masking of the runtime when it has one (the host attaches its own to it); else that of the host services.
    public IPluginSecretService Secrets => SecretsOverride ?? _inner.Secrets;

    internal IPluginSecretService? SecretsOverride { get; init; }

    public IPluginSpaceService Spaces { get; }

    public IPluginAppFileService AppFiles => _inner.AppFiles;

    public IPluginPrivateNetworkService PrivateNetworks => _inner.PrivateNetworks;

    public IPluginAskService Asks { get; }

    public IPluginPermissionService Permissions { get; }

    public IPluginMachineService Machines { get; }

    public IPluginSettingsService Settings { get; }

    // The spaces of the plugin as the global configuration says them when they are asked.
    private sealed class AssignedSpaces(string pluginId, Func<CodeAlta.Catalog.SpaceAssignments> read) : IPluginSpaceService
    {
        public IReadOnlyList<string> GetAssignedSpaces() => read().Of(CodeAlta.Catalog.SpaceResourceKind.Plugin, pluginId);
    }

    private sealed class PluginRuntimeAltaService(
        string pluginRuntimeKey,
        PluginScope scope,
        string? scopeProjectId,
        IPluginAltaService inner) : IPluginAltaService
    {
        public ValueTask<PluginAltaCommandResult> InvokeAsync(
            IReadOnlyList<string> args,
            string? stdin = null,
            PluginAltaInvocationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(args);
            var effectiveOptions = scope == PluginScope.Project
                ? (options ?? new PluginAltaInvocationOptions()) with
                {
                    SourceProjectId = string.IsNullOrWhiteSpace(scopeProjectId)
                        ? UnresolvedProjectScopeId
                        : scopeProjectId,
                }
                : options;
            return inner is IPluginAltaRuntimeService runtime
                ? runtime.InvokeAsync(pluginRuntimeKey, args, stdin, effectiveOptions, cancellationToken)
                : inner.InvokeAsync(args, stdin, effectiveOptions, cancellationToken);
        }
    }
}

// The workspace of the host, with the folders a sub-project inherits its setup from as the runtime knows them.
internal sealed class InheritingWorkspace(IPluginWorkspaceService inner, Func<string, IReadOnlyList<string>> inheritedProjectRoots) : IPluginWorkspaceService
{
    public string? SelectedProjectId => inner.SelectedProjectId;

    public string? SelectedProjectPath => inner.SelectedProjectPath;

    public string? SelectedSpaceId => inner.SelectedSpaceId;

    public IReadOnlyList<string> ProjectPaths => inner.ProjectPaths;

    public string? GetSelectedProjectPath(string relativePath) => inner.GetSelectedProjectPath(relativePath);

    public bool IsInsideSelectedProject(string path) => inner.IsInsideSelectedProject(path);

    public IReadOnlyList<string> GetInheritedProjectRoots(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        return inheritedProjectRoots(projectPath) is { Count: > 0 } roots ? roots : inner.GetInheritedProjectRoots(projectPath);
    }
}
