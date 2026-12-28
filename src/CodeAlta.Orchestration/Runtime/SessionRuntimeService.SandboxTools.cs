using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Orchestration.Jobs;
using CodeAlta.Orchestration.Runtime.Sandbox;
using CodeAlta.Sandbox;
using CodeAlta.Sandbox.Mxc;
using CodeAlta.Sandbox.Network;
using CodeAlta.Sandbox.Worker;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    // The ports of CodeAlta's own MCP servers (the window and the developer instance): no profile reaches them.
    private static readonly IReadOnlySet<int> ReservedSandboxPorts = System.Collections.Frozen.FrozenSet.ToFrozenSet([2582, 2583]);

    private readonly Lock _sandboxGate = new();
    private SessionSandboxWorkers? _sandboxWorkers;

    /// <summary>
    /// Gets or initializes the sandbox the sessions run in when they are sandboxed; null, the default, for the one of
    /// this computer (<see cref="MxcSandboxBackend"/>). Tests give another.
    /// </summary>
    public ISandboxBackend? SandboxBackend { get; init; }

    /// <summary>
    /// Gets or initializes the command line of the sandbox worker; null, the default, for this executable with
    /// <see cref="SandboxWorker.Option"/>. Tests, which run in a test host, give the one of an executable of CodeAlta.
    /// </summary>
    public string? SandboxWorkerCommandLine { get; init; }

    /// <summary>
    /// Gets or initializes the ports of this computer of the host itself that no sandbox reaches, beside 2582 and 2583, the
    /// ports of the MCP servers of CodeAlta Desktop: the port the MCP server of the window listens on, which is another one
    /// when that one was taken. It is read at each start of a worker and of a proxy, so a port that changes is followed.
    /// Null for none.
    /// </summary>
    public Func<IReadOnlyCollection<int>>? ReservedLocalPorts { get; init; }

    // The ports no sandbox reaches now: CodeAlta's own.
    internal IReadOnlySet<int> CurrentReservedPorts()
    {
        if (ReservedLocalPorts?.Invoke() is not { Count: > 0 } more || more.All(ReservedSandboxPorts.Contains)) return ReservedSandboxPorts;
        return new HashSet<int>([.. ReservedSandboxPorts, .. more.Where(static port => port > 0)]);
    }

    /// <summary>
    /// Gets or initializes the folder where the sandboxes keep their data; null for the one of the profile of the catalog
    /// (<see cref="SandboxHostDiscovery.DataRootFor(string)"/>): <see cref="SandboxHostDiscovery.DefaultDataRoot"/> for
    /// <c>~/.alta</c>, a folder of its own for a separate profile.
    /// </summary>
    public string? SandboxDataRoot { get; init; }

    // The folder where the sandboxes of this runtime keep their data.
    internal string EffectiveSandboxDataRoot => SandboxDataRoot ?? SandboxHostDiscovery.DataRootFor(_catalogOptions.GlobalRoot);

    /// <summary>
    /// Gets or initializes the values that never enter a sandbox, whatever the variable that carries them: the secrets kept in
    /// vaults the shells of the sessions were given. It is read at each policy, so a collection that grows is followed. Null for none.
    /// </summary>
    public IReadOnlyCollection<string>? SandboxWithheldValues { get; init; }

    internal SessionSandboxWorkers SandboxWorkers
    {
        get
        {
            lock (_sandboxGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _sandboxWorkers ??= new SessionSandboxWorkers(SandboxBackend ?? new MxcSandboxBackend(), WorkerCommandLine,
                    _ => SandboxHostDiscovery.Current(EffectiveSandboxDataRoot, [_catalogOptions.GlobalRoot, _catalogOptions.StateRoot])
                        with { WithheldValues = new WithheldSandboxValues(this) },
                    CurrentReservedPorts);
            }
        }
    }

    // Live view of every secret value that must never enter a sandbox: configured vault secrets plus secret values from
    // the current process environment and every earlier or later reloaded revision.
    private sealed class WithheldSandboxValues(SessionRuntimeService runtime) : IReadOnlyCollection<string>
    {
        private List<string> Snapshot()
        {
            var values = new HashSet<string>(StringComparer.Ordinal);
            if (runtime.SandboxWithheldValues is { } configured)
            {
                foreach (var value in configured)
                {
                    if (value.Length > 0) values.Add(value);
                }
            }

            foreach (var value in runtime._environmentSecretValues.Keys) values.Add(value);
            foreach (var (name, value) in CodeAlta.Core.Processes.SystemEnvironment.GetProcessVariables())
            {
                if (SandboxPolicyBuilder.IsSecretName(name) && value.Length >= 6) values.Add(value);
            }

            return [.. values];
        }

        public int Count => Snapshot().Count;

        public IEnumerator<string> GetEnumerator() => Snapshot().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Gets whether the sandbox can run on this computer, and what it can do here.</summary>
    /// <returns>The availability.</returns>
    public SandboxAvailability GetSandboxAvailability() => SandboxWorkers.Backend.GetAvailability();

    /// <summary>Gets the hosts the proxy of a sandboxed session refused last, the newest last; none while its worker does not run.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The hosts and ports, such as <c>example.com:443</c>.</returns>
    public IReadOnlyList<string> GetSandboxRefusals(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionSandboxWorkers? workers;
        lock (_sandboxGate) workers = _sandboxWorkers;
        return workers?.RecentRefusals(sessionId) ?? [];
    }

    /// <summary>
    /// Gets what starts the background commands of a session: for a sandboxed session, its worker; null for a
    /// session that is not sandboxed, whose commands start in the shell of the host.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The starter, or null; what gives the worker back when the starter starts no command (a job that is refused), to
    /// be disposed then; and why no command can start, when the sandbox cannot run.
    /// </returns>
    public async Task<(ShellCommandStarter? Starter, IDisposable? Unused, string? Refusal)> GetJobStarterAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var sandbox = await GetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!sandbox.IsSandboxed) return (null, null, null);
        if (sandbox.Profile is not { } profile) return (null, null, SandboxProblem(sandbox));
        if (!_entries.TryGetValue(sessionId, out var entry) || entry.IsTerminated)
            return (null, null, "The session is not attached: its sandbox starts with its next turn.");
        var sessionFolder = entry.WorktreeDirectory ?? entry.WorkingDirectory;
        var start = await SandboxStartOfAsync(sessionId, entry.ProviderKey, profile, sessionFolder, entry.ProjectRoots, entry.ProcessEnvironment, commandGuard: false,
            cancellationToken).ConfigureAwait(false);
        SessionSandboxWorkers.Lease lease;
        try
        {
            lease = await SandboxWorkers.AcquireAsync(start, cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxUnavailableException unavailable)
        {
            return (null, null, unavailable.Message);
        }

        // One lease per starter: the first command takes it and keeps the worker until it ends.
        var taken = 0;
        // The variables of the session are those of its worker already.
        return ((command, folder, sessionVariables, onOutput) =>
        {
            var held = Interlocked.Exchange(ref taken, 1) == 0 ? lease : null;
            var process = lease.Client.StartProcess(command, JobFolder(folder, sessionFolder, lease.Policy.WorkingDirectory), onOutput);
            if (held is not null) process.Completion.ContinueWith(_ => held.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new SandboxedShellCommand(process);
        }, new Unused(() =>
        {
            // A job that was refused before it started any command gives the worker back.
            if (Interlocked.Exchange(ref taken, 1) == 0) lease.Dispose();
        }), null);
    }

    /// <summary>
    /// The folder a background command of a sandboxed session starts in: the folder of the session is the one its
    /// sandbox gives it, which differs when the session works in a folder of secrets (a global session, in the folder of
    /// CodeAlta, which the sandbox does not grant).
    /// </summary>
    internal static string JobFolder(string folder, string? sessionFolder, string sandboxFolder)
    {
        if (sessionFolder is null) return folder;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionFolder)), comparison)
            ? sandboxFolder
            : folder;
    }

    private sealed class Unused(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>
    /// Gets the MCP servers a sandboxed session may use, as its profile lists them; null for a session that is not
    /// sandboxed. An unknown session or a sandbox whose profile cannot be used may use none.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The servers, or null.</returns>
    public async ValueTask<IReadOnlyList<string>?> GetSandboxMcpServersAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var sandbox = await TryGetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return sandbox is { IsSandboxed: false } ? null : sandbox?.Profile?.McpServers ?? [];
    }

    /// <summary>
    /// Gets what the sandbox of a session lets a program that CodeAlta runs for it outside the container reach, such as the
    /// browser of the session: the folders of its policy and the network of its profile. Null for a session that is not
    /// sandboxed; a sandbox that cannot run reaches no folder and no network.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The reach, or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    public async Task<SessionSandboxReach?> GetSandboxReachAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var sandbox = await GetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!sandbox.IsSandboxed) return null;
        var name = sandbox.Profile?.Name ?? sandbox.Choice.Profile ?? "?";
        if (sandbox.Profile is not { } profile || !_entries.TryGetValue(sessionId, out var entry) || entry.IsTerminated)
        {
            return new SessionSandboxReach(name, [], [], SandboxNetwork.Off, [], [], CurrentReservedPorts()) { LiveReservedPorts = CurrentReservedPorts, Browser = sandbox.Profile?.Browser ?? "off" };
        }

        var start = await SandboxStartOfAsync(sessionId, entry.ProviderKey, profile, entry.WorktreeDirectory ?? entry.WorkingDirectory, entry.ProjectRoots, entry.ProcessEnvironment,
            commandGuard: false, cancellationToken).ConfigureAwait(false);
        return SandboxReachOf(start);
    }

    internal SessionSandboxReach SandboxReachOf(SessionSandboxStart start)
    {
        var policy = SandboxWorkers.PolicyOf(start);
        var profile = start.Profile;
        return new SessionSandboxReach(policy.ProfileName, [.. policy.ReadWrite, .. profile.Read], policy.ReadWrite, policy.Network,
            policy.ProxyHosts, policy.LocalPorts, CurrentReservedPorts())
        {
            LiveReservedPorts = CurrentReservedPorts,
            Browser = profile.Browser,
            Container = profile.Browser != "contained" ? null : new CodeAlta.Core.Processes.BrowserContainer(policy.Temp,
                (launch, token) => SandboxWorkers.StartBrowserAsync(start, launch, token),
                async (path, root, bytes, token) =>
                {
                    using var lease = await SandboxWorkers.AcquireAsync(start, token).ConfigureAwait(false);
                    return await lease.Client.BrowserFileAsync(path, root, bytes, token).ConfigureAwait(false);
                }),
            Denied = policy.Denied,
            Protected = policy.Protected,
        };
    }

    /// <summary>
    /// Gets the scratchpad folder of a sandboxed session, the only folder of the scratchpad its commands and its file tools
    /// write: a sandboxed session writes a scratchpad of its own, since the shared one would let it leave instructions for
    /// others. What it reads beside that folder is what its backend lets it read. CodeAlta itself writes nothing there: a
    /// session that writes a folder could make a file CodeAlta writes in it land elsewhere, through a link.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The folder, which may not exist yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    public string SandboxScratchpadOf(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return Path.Combine(ScratchpadRoot, "sandbox", sessionId);
    }

    // The scratchpad folder the instructions of a session name its scratchpad file in, as the session is attached: its
    // own while it is sandboxed, since its sandbox reaches no other folder of the scratchpad; null for the scratchpad of
    // every session. The choice of the session is the one its attachment takes: the one saved with it, unless it starts
    // now. A session keeps the sandbox it runs with when its new model would not sandbox it (KeptSandboxAsync).
    // The instructions stay as they are until the session is attached again: a sandbox that changes meanwhile is told by
    // the note of its runs (SandboxNoteForAsync), which names the folder.
    private async Task<string?> InstructionScratchpadAsync(SessionViewDescriptor session, SessionExecutionOptions options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(session.SessionId)) return null;
        bool starts;
        lock (_identityGate) starts = _newSessionIds.Contains(session.SessionId);
        var own = NormalizeOptionalText(starts
            ? session.Sandbox
            : (await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false))?.Sandbox);
        var sandboxed = (await ResolveSandboxAsync(own, options.ProviderKey ?? options.ProviderId.Value, options.Model, session.ProjectRef, session.SpaceId, cancellationToken)
                .ConfigureAwait(false)).IsSandboxed
            || (!starts && own is null && (await GetSessionSandboxAsync(session.SessionId, cancellationToken).ConfigureAwait(false)).IsSandboxed);
        return sandboxed ? SandboxScratchpadOf(session.SessionId) : null;
    }

    /// <summary>
    /// Gets the folder where CodeAlta keeps the source of the runs of the scripts of a session (Code Mode), for the agent to
    /// read, change and run again: <c>&lt;scratchpad&gt;/codemode/&lt;session&gt;</c>. Null for a sandboxed session, whose
    /// source is not kept: its sandbox is granted no folder of the scratchpad but its own, and CodeAlta writes nothing in
    /// that one, so the session is told of no file it cannot reach.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The folder, which may not exist yet, or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    public async ValueTask<string?> GetScriptSourcesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return (await GetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false)).IsSandboxed ? null : Path.Combine(ScriptSourcesRoot, sessionId);
    }

    /// <summary>Gets the folder of the sources of the runs of the scripts of every session (<see cref="GetScriptSourcesAsync"/>).</summary>
    public string ScriptSourcesRoot => Path.Combine(ScratchpadRoot, "codemode");

    // The note a run carries about the sandbox of its session: what it allows, when the agent was told something else, or
    // nothing yet while it is sandboxed. Null when there is nothing to tell. The instructions stay the same: their text
    // is what the provider keeps in its cache.
    private async Task<(string Text, string Noted)?> SandboxNoteForAsync(RuntimeSessionEntry entry, CancellationToken cancellationToken)
    {
        var sandbox = await GetSessionSandboxAsync(entry.SessionId, cancellationToken).ConfigureAwait(false);
        var scratchpad = sandbox.IsSandboxed ? SandboxScratchpadOf(entry.SessionId) : null;
        var note = SandboxOutsideCommands.Note(sandbox, scratchpad, SandboxedProviders.RunsCodeAltaShell(ProviderTypeOf(entry.ProviderKey)));
        return entry.SandboxNoted is { } told ? told == note.Noted ? null : note : note.Noted == "off" ? null : note;
    }

    // What the agent was told is kept with the session, so that a session that comes back is not told twice.
    private async Task RecordSandboxNotedAsync(SessionViewDescriptor session, RuntimeSessionEntry entry, string noted)
    {
        entry.SandboxNoted = noted;
        try
        {
            await GetActorForWork(session.SessionId).QueryAsync(async actorCancellationToken =>
            {
                var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, actorCancellationToken).ConfigureAwait(false);
                if (localState is not null && localState.SandboxNoted != noted)
                {
                    localState.SandboxNoted = noted;
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorCancellationToken).ConfigureAwait(false);
                }

                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
            // The next run of a session that comes back tells it again, which is harmless.
        }
    }

    /// <summary>
    /// Gets the folder of a session's tool output, in the folder of its attachments, beside its journal: where the whole of
    /// a long output of a command or a long result of <c>exec</c> is kept, and goes with the session. Its sandbox reads it.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The folder, which may not exist yet; null for a session without journal.</returns>
    internal async ValueTask<string?> GetToolOutputDirectoryAsync(string sessionId, CancellationToken cancellationToken)
        => await GetAttachmentDirectoryAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } folder
            ? Path.Combine(folder, AgentBuiltInToolOptions.ToolOutputFolderName)
            : null;

    private ValueTask<string?> GetAttachmentDirectoryAsync(string sessionId, CancellationToken cancellationToken)
        => _sessionViewCatalog.JournalStore.CreateSessionStore().GetAttachmentDirectoryAsync(sessionId, cancellationToken);

    // The router of the built-in tools of a session, which reads its sandbox at each call.
    internal IAgentBuiltInToolRouter CreateSandboxToolRouter(string sessionId, string providerId, IReadOnlyList<string> projectRoots,
        string? workingDirectory = null, AgentProcessEnvironment? environment = null)
        => new SandboxToolRouter(this, sessionId, providerId, projectRoots, token => GetSessionSandboxAsync(sessionId, token), workingDirectory, environment);

    /// <summary>
    /// Gets the built-in tools of a script that runs with no session (a script of an automation without a model), in the
    /// sandbox it is given: the tools that read, write and execute run in the worker of that sandbox when it is one, and
    /// here otherwise, as those of a session do.
    /// </summary>
    /// <param name="runId">The run, which names its sandbox worker and its scratchpad.</param>
    /// <param name="sandbox">The sandbox of the run, as <see cref="ResolveSandboxAsync"/> gives it.</param>
    /// <param name="options">The options of its tools: its folder, its environment, what answers their permissions.</param>
    /// <param name="projectRoots">The folders of its project, whose repositories its sandbox may write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The tools, or why its sandbox cannot run them.</returns>
    /// <exception cref="ArgumentException"><paramref name="runId"/> is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="sandbox"/>, <paramref name="options"/> or <paramref name="projectRoots"/> is null.</exception>
    public async Task<(IReadOnlyList<AgentToolDefinition>? Tools, string? Refusal)> CreateUnattendedToolsAsync(string runId, SessionSandbox sandbox, AgentBuiltInToolOptions options,
        IReadOnlyList<string> projectRoots, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(projectRoots);
        var router = new SandboxToolRouter(this, runId, options.ProviderId.Value, projectRoots, _ => Task.FromResult(sandbox));
        if (await router.RefuseRunAsync(providerRunsItsOwnTools: false, cancellationToken).ConfigureAwait(false) is { } refusal) return (null, refusal);
        return (router.Route(options, AgentBuiltInToolFactory.CreateDefaultTools(options)), null);
    }

    /// <summary>Lets go of the sandbox worker of a run of <see cref="CreateUnattendedToolsAsync"/>, once it ended.</summary>
    /// <param name="runId">The run.</param>
    /// <exception cref="ArgumentException"><paramref name="runId"/> is blank.</exception>
    public void ReleaseUnattendedTools(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        StopUnusedSandboxWorker(runId);
    }

    private string WorkerCommandLine()
        => SandboxWorkerCommandLine ?? SandboxCommandLine.ForCurrentProcess();

    // The sandbox of a session runs only what it can hold; this says why it cannot run, for the user and the agent.
    private static string SandboxProblem(SessionSandbox sandbox)
        => $"This session is sandboxed (profile '{sandbox.Choice.Profile}'), and its sandbox cannot run: {sandbox.Problem}";

    private async Task<SessionSandboxStart> SandboxStartOfAsync(string sessionId, string providerId, ResolvedSandboxProfile profile, string workingDirectory,
        IReadOnlyList<string> projectRoots, AgentProcessEnvironment? environment, bool commandGuard, CancellationToken cancellationToken)
    {
        // The session writes its working directory, never its project folder besides: a session in a worktree leaves
        // the checkout of the user as it is. The project folders are the repositories whose git folder its worktree
        // may write.
        var (writable, projectFolders) = await SandboxProjectFoldersAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tools = _configStore.LoadOtherTools(UserHomeRoot);
        var (skillFolders, untrustedSkillBoundaries) = await SkillFoldersOfAsync(sessionId, tools, cancellationToken).ConfigureAwait(false);
        var folders = new SandboxSessionFolders
        {
            WorkingDirectory = Path.GetFullPath(workingDirectory),
            Writable = writable,
            // What an installed artifact keeps from the session that works in it, by where that folder is: the catalog is not asked.
            Protected = ProjectResourceRoots.ProtectedIn(workingDirectory),
            ProjectFolders = projectFolders,
            Repositories = [.. projectRoots.Where(static root => !string.IsNullOrWhiteSpace(root)).Select(Path.GetFullPath)],
            Scratchpad = SandboxScratchpadOf(sessionId),
            Readable = await AttachmentGrantAsync(sessionId, cancellationToken).ConfigureAwait(false),
            SkillFolders = skillFolders,
            UntrustedSkillBoundaries = untrustedSkillBoundaries,
            ProjectSecrets = await SandboxProjectSecretsAsync(sessionId, cancellationToken).ConfigureAwait(false),
            WithheldVariables = _entries.TryGetValue(sessionId, out var attached) ? attached.Identity.SharedSecretVariables : [],
        };
        var (withValues, problem) = await SandboxVariablesOfAsync(sessionId, profile, cancellationToken).ConfigureAwait(false);
        return new SessionSandboxStart(sessionId, providerId, withValues, folders, environment?.Variables ?? [], commandGuard)
        {
            VariableProblem = problem, OtherTools = tools, EnvironmentRevision = environment?.Revision ?? Volatile.Read(ref _environmentRevision),
        };
    }

    // The secrets the project of an attached session gives its sandbox: the variables whose secrets only the project gets, as
    // its identity read them when it attached. The session's own project names the home folder they are used in: a sub-project
    // that gets a secret of its repository keeps a home of its own, since it may get others the repository does not.
    private async Task<SandboxProjectSecrets?> SandboxProjectSecretsAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!_entries.TryGetValue(sessionId, out var entry) || entry.IsTerminated || entry.Identity.ProjectSecretVariables is not { Count: > 0 } variables) return null;
        return await GetSessionSpaceAsync(sessionId, cancellationToken).ConfigureAwait(false) is { ProjectId: { Length: > 0 } projectId }
            ? new SandboxProjectSecrets(projectId, variables)
            : null;
    }

    // What the project of a session adds to its sandbox: the folder of the repository a sub-project writes when the session
    // works in the folder of its project (ProjectResourceRoots.WriteRoots), and the folders of the projects of the
    // repository, whose settings stay protected wherever the session writes. In a worktree, which is a checkout of its own,
    // those folders are where they are in it: at the same place from the folder the session works in as from the folder
    // of its project. They come from the catalog: no folder of the repository is walked.
    private async Task<(IReadOnlyList<string> Writable, IReadOnlyList<string> ProjectFolders)> SandboxProjectFoldersAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            if (await GetSessionSpaceAsync(sessionId, cancellationToken).ConfigureAwait(false) is not { ProjectId: { } projectId }) return ([], []);
            var projects = await _projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (projects.FirstOrDefault(candidate => string.Equals(candidate.Id, projectId, StringComparison.OrdinalIgnoreCase)) is not { } project) return ([], []);
            var repositoryId = project.ParentId ?? project.Id;
            // Every entry of the map, those listed and those nobody added (optional, or claimed by no project yet): the
            // settings of each are out of reach, used or not.
            var map = await _projectCatalog.ReadRepositoryMapAsync(repositoryId, cancellationToken).ConfigureAwait(false);
            // The sub-projects of the maps of its sub-projects too (nested maps), at every level: they are in its folder.
            var inside = new List<ProjectDescriptor>();
            var level = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { repositoryId };
            var entries = new List<SubProjectStatus>(map?.Entries ?? []);
            var parents = projects.Select(static candidate => candidate.ParentId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var depth = 0; depth < ProjectManifest.MaximumDepth && level.Count > 0; depth++)
            {
                var below = projects.Where(candidate => candidate.ParentId is { } parentId && level.Contains(parentId)).ToList();
                inside.AddRange(below);
                level = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var child in below)
                {
                    // Its own map counts whether or not one of its entries is a project yet: the settings of an optional
                    // entry nobody added are out of reach too.
                    if (!parents.Contains(child.Id) && !File.Exists(ProjectManifest.PathOf(child.ProjectPath))) continue;
                    level.Add(child.Id);
                    if (await _projectCatalog.ReadRepositoryMapAsync(child.Id, cancellationToken).ConfigureAwait(false) is { } nested) entries.AddRange(nested.Entries);
                }
            }

            var declared = inside.Select(static candidate => candidate.ProjectPath)
                // A folder that is not there yet is kept too: what the session would make there is no setting of its own.
                .Concat(entries.Where(static entry => entry.Folder != ProjectManifestFolderState.Outside).Select(static entry => entry.FullPath))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (declared.Count == 0) return ([], []);
            var worktree = _entries.TryGetValue(sessionId, out var entry) ? entry.WorktreeDirectory : null;
            var anchor = Path.GetFullPath(worktree ?? project.ProjectPath);
            IReadOnlyList<string> folders = [.. declared.Select(folder => Path.GetFullPath(Path.Combine(anchor, Path.GetRelativePath(project.ProjectPath, folder))))];
            return (worktree is null ? ProjectResourceRoots.WriteRoots(project) : ProjectResourceRoots.WorktreeWriteRoots(project, worktree), folders);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // A catalog that cannot be read adds nothing: the session writes its own folder, whose settings stay protected.
            return ([], []);
        }
    }

    // CodeAlta saves prompt attachments and long tool outputs here. Grant only this session's folder and make it
    // before the sandbox starts: its mount then covers files saved later too.
    // No file of the scratchpad of every session is granted with it, not even the files named for this session: a
    // fork is told the file name of the session it comes from, so that name does not say who wrote a file.
    private async Task<IReadOnlyList<string>> AttachmentGrantAsync(string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            return await GetAttachmentDirectoryAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } folder
                && new PrivatePluginPaths([_catalogOptions.GlobalRoot, _catalogOptions.StateRoot]).Allows(folder)
                ? [Directory.CreateDirectory(folder).FullName]
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

    // The folders of skills the session sees outside of its project, which its sandbox reads (see
    // SandboxSessionFolders.SkillFolders): those of the user, and those the user added for every space, for its space and for
    // its project. Only the user adds a folder, in the window, and the sandbox cannot write the files that list them. They
    // are read at each call, as the sandbox is: a folder added during a session is read from the next call.
    private async Task<(IReadOnlyList<string> Folders, IReadOnlyList<string> UntrustedBoundaries)> SkillFoldersOfAsync(string sessionId, Agent.OtherToolFolders tools, CancellationToken cancellationToken)
    {
        var folders = new List<string> { Path.Combine(_catalogOptions.GlobalRoot, "skills") };
        var untrustedBoundaries = new List<string>();
        if (!string.IsNullOrWhiteSpace(UserHomeRoot))
        {
            if (tools.Shared.SkillsRoot is { } shared) folders.Add(shared);
            if (tools.Claude.SkillsRoot is { } claude) folders.Add(claude);
            if (tools.Copilot.SkillsRoot is { } copilot) folders.Add(copilot);
        }

        try
        {
            // The project and the space of a session never change: an attached session has them at hand.
            var record = await GetSessionSpaceAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var project = record?.ProjectId is { } projectId ? await _projectCatalog.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false) : null;
            var space = await GetSpaceFilterAsync(record?.SpaceId, project, cancellationToken).ConfigureAwait(false);
            folders.AddRange(CodeAlta.Catalog.Skills.AddedSkillFolders.Roots(_configStore.LoadGlobalSkillFolders(), space.SpaceId, space.SkillFolders, project?.EffectiveSkillFolders,
                UserHomeRoot, _catalogOptions.GlobalRoot, project?.ProjectPath).Select(static root => root.RootPath));
            // The skills a sub-project inherits from the folders above it, which its sandbox may not reach otherwise.
            foreach (var root in ProjectResourceRoots.Inherited(project))
            {
                untrustedBoundaries.Add(root);
                folders.AddRange([Path.Combine(root, ".alta", "skills"), Path.Combine(root, ".agents", "skills"), Path.Combine(root, ".claude", "skills"), Path.Combine(root, ".github", "skills")]);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // A configuration that cannot be read adds no folder: the folders of the user stay.
        }

        return (folders, untrustedBoundaries);
    }

    // A session that goes away leaves no worker behind; none is created for a runtime that never sandboxed anything.
    private void StopUnusedSandboxWorker(string sessionId)
    {
        SessionSandboxWorkers? workers;
        lock (_sandboxGate) workers = _sandboxWorkers;
        ForgetSandboxVariables(sessionId);
        if (workers is not null) _ = workers.StopIfUnusedAsync(sessionId);
    }

    private async ValueTask DisposeSandboxWorkersAsync()
    {
        SessionSandboxWorkers? workers;
        lock (_sandboxGate)
        {
            workers = _sandboxWorkers;
            _sandboxWorkers = null;
        }

        if (workers is not null) await workers.DisposeAsync().ConfigureAwait(false);
    }

    // The type of a provider, as its descriptor says; null for a provider that is not registered.
    internal string? ProviderTypeOf(string providerKey) => SelectionProviderOf(providerKey)?.ProviderType;

    // Starts the process of an agent that runs its own tools in the sandbox of its session.
    // variables: the variables of the profile with the values it sets, which only the key reads.
    private sealed class AgentProcessHost(SessionRuntimeService runtime, SessionSandboxStart start,
        IReadOnlyList<string> variables, AgentSandboxSpecification? specification = null) : IAgentSandboxProcessHost
    {
        public AgentSandboxSpecification? SandboxSpecification => specification is { AllowBypass: true } && runtime.ManagedPolicies.Current.RunOutsideSandboxDisallowed
            ? specification with { AllowBypass = false } : specification;

        // A running process keeps its mounts and environment from launch. Hash the grants of the admitted run and
        // its variables (the key must not reveal their values).
        public string Key { get; } = KeyOf(start, variables, specification);

        private static string KeyOf(SessionSandboxStart start, IReadOnlyList<string> variables, AgentSandboxSpecification? specification)
        {
            var profile = start.Profile;
            var folders = start.Folders;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\u001F',
            [profile.Name, profile.Network.ToString(), profile.Outside.ToString(), .. profile.Hosts, "|", .. profile.Write, "|", .. profile.Read, "|", .. profile.Deny, "|",
             .. profile.LocalPorts.Select(static port => port.ToString(System.Globalization.CultureInfo.InvariantCulture)), "|", .. variables, "|", .. profile.McpServers, "|",
             folders.WorkingDirectory, "|", .. folders.Readable, "|", .. folders.Writable, "|", .. folders.SkillFolders, "|", start.OtherTools?.Claude.Folder, start.OtherTools?.Copilot.Folder, "|",
             .. specification?.ReadWritePaths ?? [], "|", .. specification?.ReadOnlyPaths ?? [], "|", .. specification?.DeniedPaths ?? [], "|", specification?.AllowBypass.ToString()]))), 0, 8);
        }

        public async Task<IAgentHostedProcess> StartAsync(AgentProcessLaunch launch, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(launch);
            var folders = launch.WorkingDirectory is { } folder
                ? start.Folders with { WorkingDirectory = Path.GetFullPath(folder), Protected = ProjectResourceRoots.ProtectedIn(folder) }
                : start.Folders;
            try
            {
                return await runtime.SandboxWorkers.StartAgentProcessAsync(start with { Folders = folders }, launch, cancellationToken).ConfigureAwait(false);
            }
            catch (SandboxUnavailableException unavailable)
            {
                throw new InvalidOperationException($"The sandbox of this session (profile '{start.Profile.Name}') did not start the agent: {unavailable.Message}", unavailable);
            }
        }
    }

    // A background command of the job service, run by the worker of the session.
    private sealed class SandboxedShellCommand(SandboxedProcess process) : IShellCommandProcess
    {
        public int? ProcessId => process.ProcessId;

        public Task<int> Completion => process.Completion;

        public void Kill() => process.Kill();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Routes the built-in tools of a session: those that read, write and execute on the computer go to the worker of
    /// the sandbox when the session is sandboxed at the moment of the call, and run here otherwise; <c>webget</c> runs
    /// here, with the network of the sandbox.
    /// </summary>
    private sealed class SandboxToolRouter(SessionRuntimeService runtime, string sessionId, string providerId, IReadOnlyList<string> projectRoots,
        Func<CancellationToken, Task<SessionSandbox>> sandboxOf, string? workingDirectory = null, AgentProcessEnvironment? environment = null) : IAgentBuiltInToolRouter
    {
        private const string WebGet = "webget";
        private const string ShellCommand = "shell_command";

        // The profile of the session when its run started, for the parameters its tools get in that run.
        private ResolvedSandboxProfile? _runProfile;

        // What starts the process of a provider that runs its own tools, for the run admitted last.
        private IAgentProcessHost? _processHost;

        public IAgentProcessHost? ProcessHost => Volatile.Read(ref _processHost);

        public IReadOnlyList<AgentToolDefinition> Route(AgentBuiltInToolOptions options, IReadOnlyList<AgentToolDefinition> tools)
        {
            var profile = Volatile.Read(ref _runProfile);
            return [.. tools.Select(tool => tool.Spec.Name == ShellCommand
                ? tool with
                {
                    Spec = profile is { Outside: SandboxOutside.Ask } ? SandboxOutsideCommands.WithParameter(tool.Spec) : tool.Spec,
                    Handler = (invocation, cancellationToken) => ShellCommandAsync(tool, options, invocation, cancellationToken),
                }
                : SandboxWorker.Tools.Contains(tool.Spec.Name)
                    ? tool with { Handler = (invocation, cancellationToken) => RunInWorkerAsync(tool, options, invocation, cancellationToken) }
                    : tool.Spec.Name == WebGet
                        ? tool with { Handler = (invocation, cancellationToken) => WebGetAsync(tool, options, invocation, cancellationToken) }
                        : tool)];
        }

        public async ValueTask<string?> RefuseRunAsync(bool providerRunsItsOwnTools, CancellationToken cancellationToken)
        {
            var sandbox = await sandboxOf(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _runProfile, sandbox.IsSandboxed ? sandbox.Profile : null);
            Volatile.Write(ref _processHost, null);
            if (!sandbox.IsSandboxed) return null;
            if (sandbox.Profile is not { } profile) return SandboxProblem(sandbox);
            if (!providerRunsItsOwnTools) return runtime.GetSandboxAvailability().Refusal(profile.Network);
            // A provider that runs its own tools runs them in its own process: that process starts in the sandbox, or
            // the run does not start.
            var type = runtime.ProviderTypeOf(providerId);
            var native = SandboxedProviders.HasNativeSandbox(type);
            if (!native && !SandboxedProviders.StartsInSandbox(type))
                return $"This session is sandboxed (profile '{profile.Name}'), and its provider runs its own tools in a process the sandbox cannot start. " +
                       "Choose another provider, or turn the sandbox off for this session.";
            // The agent reaches the service of its vendor even with a profile without network.
            if (runtime.GetSandboxAvailability().Refusal(profile.Network == SandboxNetwork.Off ? SandboxNetwork.Hosts : profile.Network) is { } refusal) return refusal;
            if (native && workingDirectory is null) return "Cannot resolve the sandbox folders of this session.";
            var folder = workingDirectory ?? projectRoots.FirstOrDefault(static root => !string.IsNullOrWhiteSpace(root)) ?? Environment.CurrentDirectory;
            var start = await runtime.SandboxStartOfAsync(sessionId, providerId, profile, folder, projectRoots, environment: null, commandGuard: false, cancellationToken).ConfigureAwait(false);
            // The process brings the variables of the session: its sandbox keeps out the secrets the application had with them.
            if (environment is not null) start = start with { EnvironmentRevision = environment.Revision };
            if (native)
            {
                if (start.VariableProblem is { } problem) return problem;
                var policy = runtime.SandboxWorkers.PolicyOf(start with { Environment = environment?.Variables ?? [] });
                policy.PrepareFolders();
                var existing = policy.Protected.Where(Path.Exists).ToHashSet(StringComparer.Ordinal);
                // A port exception is not a grant of the entire local network: keep it closed on a native sandbox.
                var spec = new AgentSandboxSpecification(policy.ReadWrite, [.. policy.ReadOnly, .. existing], [.. policy.Denied, .. policy.Protected.Where(path => !existing.Contains(path))],
                    policy.Network != SandboxNetwork.Off, policy.Network == SandboxNetwork.Hosts ? policy.Hosts : null, AllowLocalNetwork: false,
                    AllowBypass: policy.Outside == SandboxOutside.Ask && !runtime.ManagedPolicies.Current.RunOutsideSandboxDisallowed, AllowDevToolAccess: false)
                    { Environment = policy.Environment, WorkingDirectory = policy.WorkingDirectory };
                Volatile.Write(ref _processHost, new AgentProcessHost(runtime, start,
                    [.. policy.Environment.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => pair.Key + "=" + pair.Value)], spec));
            }
            else
            {
                Volatile.Write(ref _processHost, new AgentProcessHost(runtime, start, start.Profile.Env));
            }
            return null;
        }

        private async Task<AgentToolResult> RunInWorkerAsync(AgentToolDefinition tool, AgentBuiltInToolOptions options, AgentToolInvocation invocation, CancellationToken cancellationToken)
        {
            var sandbox = await sandboxOf(cancellationToken).ConfigureAwait(false);
            if (!sandbox.IsSandboxed) return await tool.Handler(invocation, cancellationToken).ConfigureAwait(false);
            if (sandbox.Profile is not { } profile) return Refused(tool, SandboxProblem(sandbox));
            try
            {
                var refusedBefore = runtime.SandboxWorkers.RecentRefusals(sessionId);
                using var lease = await runtime.SandboxWorkers.AcquireAsync(await StartOfAsync(profile, options, cancellationToken).ConfigureAwait(false), cancellationToken)
                    .ConfigureAwait(false);
                var result = await lease.Client.InvokeAsync(invocation, new SandboxToolHost(options.OnPermissionRequest,
                    options.CommandGuard is { } guard ? (command, folder, token) => guard(command, folder, token) : null), cancellationToken).ConfigureAwait(false);
                // What blocked a command, when it can be told, stops the agent from trying it again the same way.
                return tool.Spec.Name == ShellCommand && !result.Success
                    && SandboxOutsideCommands.FailureNote(profile, result, refusedBefore, runtime.SandboxWorkers.RecentRefusals(sessionId)) is { } note
                    ? SandboxOutsideCommands.WithNote(result, note)
                    : result;
            }
            catch (SandboxUnavailableException unavailable)
            {
                return Refused(tool, unavailable.Message);
            }
        }

        // A command of a sandboxed session runs in its worker; one it asks to run outside, with a reason, runs here once
        // the user allows it, whatever the permission mode.
        private async Task<AgentToolResult> ShellCommandAsync(AgentToolDefinition tool, AgentBuiltInToolOptions options, AgentToolInvocation invocation, CancellationToken cancellationToken)
        {
            var taken = SandboxOutsideCommands.TryTake(invocation, out var inside, out var reason);
            // The guard of the host checks the command here: the worker that would check it runs in the sandbox, and a
            // worker started for a background command checks none.
            if (options.CommandGuard is { } guard && CommandOf(inside) is { } guarded
                && await guard(guarded, FolderOf(inside, options) ?? Environment.CurrentDirectory, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return new AgentToolResult(false, [], refusal);
            }

            if (!taken) return await RunInWorkerAsync(tool, options, inside, cancellationToken).ConfigureAwait(false);
            var sandbox = await sandboxOf(cancellationToken).ConfigureAwait(false);
            // A session that is no longer sandboxed runs its commands here, as it asks for them.
            if (!sandbox.IsSandboxed) return await tool.Handler(inside, cancellationToken).ConfigureAwait(false);
            if (sandbox.Profile is not { } profile) return Refused(tool, SandboxProblem(sandbox));
            if (profile.Outside != SandboxOutside.Ask)
                return Refused(tool, $"the sandbox of this session (profile '{profile.Name}') runs no command outside it. Ask the user to run it.");
            var command = CommandOf(inside);
            var folder = FolderOf(inside, options);
            var request = new AgentCommandPermissionRequest(options.ProviderId, options.SessionId, DateTimeOffset.UtcNow, RunId: null, InteractionId: invocation.ToolCallId,
                ApprovalId: null, Command: command, WorkingDirectory: folder, Actions: null, Reason: reason.Trim(), Network: null, ProposedExecPolicyAmendment: null,
                ProposedNetworkPolicyAmendments: null) { OutsideSandbox = true, DenialTakesFeedback = true };
            var decision = await options.OnPermissionRequest(request, cancellationToken).ConfigureAwait(false);
            if (decision.Kind is not (AgentPermissionDecisionKind.AllowOnce or AgentPermissionDecisionKind.AllowForSession))
                return Refused(tool, decision is { Kind: AgentPermissionDecisionKind.Deny, Source: AgentPermissionDecisionSource.Policy or AgentPermissionDecisionSource.Unattended }
                    ? $"it may not run outside the sandbox. {decision.DescribeDenial()}"
                    // What the user said with the refusal (what to do instead) is read with it, in the same result.
                    : $"the user did not allow it to run outside the sandbox.{decision.DescribeUserFeedback()}");
            // The policy of the organization may have kept every command in the sandbox while the user answered.
            if (await sandboxOf(cancellationToken).ConfigureAwait(false) is { IsSandboxed: true } now && now.Profile is not { Outside: SandboxOutside.Ask })
                return Refused(tool, "the sandbox of this session no longer lets a command run outside it. Ask the user to run it.");
            // Allowed once, for this command: the shell of the host does not ask it again. The whole of a long output goes
            // where the sandbox of the session reads it, not in the temporary folder of CodeAlta.
            var allowed = Copy(options, null, static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                token => runtime.GetToolOutputDirectoryAsync(sessionId, token));
            var host = AgentBuiltInToolFactory.CreateDefaultTools(allowed).Single(static candidate => candidate.Spec.Name == ShellCommand);
            var result = await host.Handler(inside, cancellationToken).ConfigureAwait(false);
            // After the output, which starts with its exit code as the timelines read it.
            return SandboxOutsideCommands.WithNote(result, $"[sandbox: {profile.Name}] The command ran outside the sandbox, as the user allowed.");
        }

        private async Task<AgentToolResult> WebGetAsync(AgentToolDefinition tool, AgentBuiltInToolOptions options, AgentToolInvocation invocation, CancellationToken cancellationToken)
        {
            var sandbox = await sandboxOf(cancellationToken).ConfigureAwait(false);
            if (!sandbox.IsSandboxed) return await tool.Handler(invocation, cancellationToken).ConfigureAwait(false);
            if (sandbox.Profile is not { } profile) return Refused(tool, SandboxProblem(sandbox));
            if (profile.Network == SandboxNetwork.Off) return Refused(tool, $"the sandbox of this session (profile '{profile.Name}') has no network.");
            var policy = runtime.SandboxWorkers.PolicyOf(await StartOfAsync(profile, options, cancellationToken).ConfigureAwait(false));
            // Through the manual proxy of CodeAlta while one applies, as the programs of the sandbox go.
            using var http = SandboxHttp.Create(policy, runtime.SandboxWorkers.ReservedPorts, CodeAlta.Catalog.Network.NetworkProxy.ProcessUpstream);
            var sandboxed = AgentBuiltInToolFactory.CreateDefaultTools(Copy(options, http, null, null)).Single(static candidate => candidate.Spec.Name == WebGet);
            return await sandboxed.Handler(invocation, cancellationToken).ConfigureAwait(false);
        }

        private Task<SessionSandboxStart> StartOfAsync(ResolvedSandboxProfile profile, AgentBuiltInToolOptions options, CancellationToken cancellationToken)
            => runtime.SandboxStartOfAsync(sessionId, providerId, profile, options.WorkingDirectory ?? Environment.CurrentDirectory, projectRoots, options.Environment,
                options.CommandGuard is not null, cancellationToken);

        private static AgentToolResult Refused(AgentToolDefinition tool, string reason) => new(false, [], $"{tool.Spec.Name} did not run: {reason}");

        private static string? CommandOf(AgentToolInvocation invocation)
            => invocation.Arguments.ValueKind == System.Text.Json.JsonValueKind.Object && invocation.Arguments.TryGetProperty("command", out var text)
               && text.ValueKind == System.Text.Json.JsonValueKind.String
                ? text.GetString()
                : null;

        // The folder of a command, as the shell tool resolves it.
        private static string? FolderOf(AgentToolInvocation invocation, AgentBuiltInToolOptions options)
            => invocation.Arguments.ValueKind == System.Text.Json.JsonValueKind.Object && invocation.Arguments.TryGetProperty("workdir", out var workdir)
               && workdir.ValueKind == System.Text.Json.JsonValueKind.String
                ? Path.GetFullPath(Path.Combine(options.WorkingDirectory ?? Environment.CurrentDirectory, workdir.GetString()!))
                : options.WorkingDirectory;

        // The options of the tools of the session, with another client for the web, another answer to their permissions or
        // another folder for their long outputs.
        private static AgentBuiltInToolOptions Copy(AgentBuiltInToolOptions options, HttpClient? http, AgentPermissionRequestHandler? permissions,
            Func<CancellationToken, ValueTask<string?>>? toolOutput) => new()
        {
            ProviderId = options.ProviderId,
            SessionId = options.SessionId,
            WorkingDirectory = options.WorkingDirectory,
            Environment = options.Environment,
            OnPermissionRequest = permissions ?? options.OnPermissionRequest,
            OnUserInputRequest = options.OnUserInputRequest,
            EnableUserInputTool = false,
            DisabledTools = options.DisabledTools,
            WriteGuard = options.WriteGuard,
            CommandGuard = options.CommandGuard,
            HttpClient = http ?? options.HttpClient,
            Provider = options.Provider,
            DefaultReadFileLineLimit = options.DefaultReadFileLineLimit,
            MaxReadFileLineLimit = options.MaxReadFileLineLimit,
            MaxGrepMatches = options.MaxGrepMatches,
            MaxWebGetBytes = options.MaxWebGetBytes,
            WebGetTimeout = options.WebGetTimeout,
            ResolveToolOutputDirectoryAsync = toolOutput ?? options.ResolveToolOutputDirectoryAsync,
            SecretMasker = options.SecretMasker,
        };
    }
}
