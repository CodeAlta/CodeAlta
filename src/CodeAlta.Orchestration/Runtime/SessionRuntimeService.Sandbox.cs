using CodeAlta.Catalog;
using CodeAlta.Sandbox;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// The sandbox of a session as it applies now: whether it is sandboxed and with which profile, the scope that decided
/// it, and what is wrong when the profile cannot be used.
/// </summary>
/// <param name="Choice">The profile, or none, and the scope that decided it.</param>
/// <param name="Profile">The resolved profile when the session is sandboxed and it resolves; null otherwise.</param>
/// <param name="Problem">Why the sandbox cannot run the session (an unknown or invalid profile); null when nothing is wrong.
/// A sandboxed session with a problem runs no command: it is never run without its sandbox.</param>
/// <param name="ProjectSetsSandbox">Whether the configuration file of the project has a <c>[sandbox]</c> table, which is ignored.</param>
public sealed record SessionSandbox(SandboxChoice Choice, ResolvedSandboxProfile? Profile, string? Problem, bool ProjectSetsSandbox = false)
{
    /// <summary>Gets the sandbox of a session that no scope sandboxes.</summary>
    public static SessionSandbox None { get; } = new(SandboxChoice.None, null, null);

    /// <summary>Gets whether the session is sandboxed.</summary>
    public bool IsSandboxed => Choice.IsSandboxed;
}

/// <summary>
/// What the sandbox of a session lets a program that CodeAlta runs for it outside its container reach: the browser of a
/// sandboxed session reads and writes these folders only, and reaches the network through a proxy of these rules.
/// </summary>
/// <param name="Profile">The name of the profile.</param>
/// <param name="Read">The folders it may read.</param>
/// <param name="Write">The folders it may write.</param>
/// <param name="Network">What the network of the profile reaches.</param>
/// <param name="Hosts">The host patterns it reaches, or null for every host of the internet; empty with no network.</param>
/// <param name="LocalPorts">The ports of this computer it reaches.</param>
/// <param name="ReservedPorts">The ports of this computer it never reaches: CodeAlta's own.</param>
public sealed record SessionSandboxReach(string Profile, IReadOnlyList<string> Read, IReadOnlyList<string> Write, SandboxNetwork Network,
    IReadOnlyList<string>? Hosts, IReadOnlyList<int> LocalPorts, IReadOnlySet<int> ReservedPorts)
{
    /// <summary>Gets where this session may browse: host, contained or off.</summary>
    public string Browser { get; init; } = "host";

    /// <summary>Gets the process and file capabilities for a contained browser only.</summary>
    public CodeAlta.Core.Processes.BrowserContainer? Container { get; init; }

    /// <summary>Gets the folders and files never read or written, also inside <see cref="Read"/> and <see cref="Write"/>.</summary>
    public IReadOnlyList<string> Denied { get; init; } = [];

    /// <summary>
    /// Gets the entries inside <see cref="Write"/> that are never written: what other programs run later (git hooks and
    /// configuration, the settings of CodeAlta and of coding agents).
    /// </summary>
    public IReadOnlyList<string> Protected { get; init; } = [];

    // Live proxies see new debugging ports immediately. Including those ports in the fingerprint
    // would deactivate the session on the first tool call after its own browser starts.
    internal Func<IReadOnlySet<int>>? LiveReservedPorts { get; init; }

    /// <summary>
    /// Gets a text that changes whenever what the sandbox reaches changes (its profile, folders, network, hosts or ports):
    /// a program started with the reach of before is stopped when it differs.
    /// </summary>
    public string Fingerprint => string.Join('\u001f', [Profile, Browser, Network.ToString(), Hosts is null ? "*" : string.Join(',', Hosts),
        string.Join(',', LocalPorts), LiveReservedPorts is null ? string.Join(',', ReservedPorts.Order()) : "live", string.Join('|', Read), string.Join('|', Write), string.Join('|', Denied), string.Join('|', Protected)]);

    /// <summary>
    /// Starts a proxy of the network of the profile on a free port of the loopback: the program goes through it only. It
    /// reaches the hosts through the manual proxy of CodeAlta while one applies (<c>[network.proxy]</c>).
    /// </summary>
    /// <returns>The proxy, which its owner disposes.</returns>
    /// <exception cref="System.Net.Sockets.SocketException">No port could be listened on.</exception>
    public CodeAlta.Sandbox.Network.SandboxNetworkProxy StartProxy()
        => CodeAlta.Sandbox.Network.SandboxNetworkProxy.Start(Hosts, LocalPorts, LiveReservedPorts ?? (() => ReservedPorts), CodeAlta.Catalog.Network.NetworkProxy.ProcessUpstream);
}

public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Gets or initializes the profile the sessions of the host run in when no scope sandboxes them, where the sandbox can
    /// run: a machine of the fleet runs its agents in <see cref="SandboxProfiles.Node"/> by default. Null, the default,
    /// leaves such a session without a sandbox. The settings come first: a value of every session (<c>off</c> included)
    /// decides.
    /// </summary>
    public string? DefaultSandbox { get; init; }

    /// <summary>Reads the sandbox settings of the user: the setting of every session, and the profiles, mapped for the sandbox.</summary>
    /// <returns>
    /// The value of every session (a profile name, <c>off</c>, or null) and the profiles of the user; with a
    /// <see cref="DefaultSandbox"/>, its name as the value of every session when the settings name none and the sandbox can run.
    /// </returns>
    public (string? AllSessions, IReadOnlyList<SandboxProfile> Profiles) ReadSandboxSettings()
    {
        CodeAltaSandboxSettings settings;
        try
        {
            settings = _configStore.LoadGlobalSandbox();
            Volatile.Write(ref _lastSandboxSettings, settings);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A configuration that cannot be read now is not one without a sandbox: the last one read applies.
            settings = Volatile.Read(ref _lastSandboxSettings) ?? CodeAltaSandboxSettings.Empty;
        }

        var allSessions = settings.AllSessions;
        if (DefaultSandbox is { Length: > 0 } host && string.IsNullOrWhiteSpace(allSessions) && SandboxCanRun()) allSessions = host;
        return (allSessions, [.. settings.Profiles.Select(ToSandboxProfile)]);
    }

    // Whether the sandbox of this computer can start; a runtime that closes starts none.
    private bool SandboxCanRun()
    {
        try
        {
            return GetSandboxAvailability().IsAvailable;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // The sandbox settings and the providers read last: what applies while the configuration cannot be read, so that
    // a file broken for a moment, or by a session, never turns a sandbox off.
    private CodeAltaSandboxSettings? _lastSandboxSettings;
    private IReadOnlyDictionary<string, CodeAltaProviderDocument>? _lastSandboxProviders;

    /// <summary>
    /// Gets the sandbox of a session as it applies now: its own choice, else the sandbox of its model, of its provider,
    /// of its project, of its space, else the setting of every session (<see cref="SandboxScopes.Resolve"/>). It is read
    /// again at each call, so that a change of the settings applies from the next command of the session.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sandbox; <see cref="SessionSandbox.None"/> for a session that is not known.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is empty.</exception>
    public async Task<SessionSandbox> GetSessionSandboxAsync(string sessionId, CancellationToken cancellationToken = default)
        => await TryGetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false) ?? SessionSandbox.None;

    /// <summary>Resolves confinement without conflating an unknown session with one known to be unrestricted.</summary>
    public async Task<SessionSandbox?> TryGetSessionSandboxAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SandboxSubject subject;
        if (_entries.TryGetValue(sessionId, out var entry) && !entry.IsTerminated)
        {
            subject = SandboxSubject.Of(entry);
        }
        else if (await ResolveOwnedSessionAsync(sessionId, cancellationToken, resolveAgentPrompt: false).ConfigureAwait(false) is { } session)
        {
            subject = SandboxSubject.Of(session);
        }
        else
        {
            return null;
        }

        var scopes = await ReadSandboxScopesAsync(cancellationToken).ConfigureAwait(false);
        return await ResolveSandboxAsync(scopes, subject, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the sandbox of each of some listed sessions, as <see cref="GetSessionSandboxAsync"/> gives it, for a listing:
    /// a session this runtime attached by what it was attached with, another by what its listed descriptor records,
    /// without reading it again. The settings, the providers, the projects and the spaces are read once for all of them.
    /// </summary>
    /// <param name="sessions">The sessions, as <see cref="ListRecoverableSessionsAsync(CancellationToken)"/> lists them.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sandboxes, in the order of <paramref name="sessions"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessions"/> or one of them is null.</exception>
    /// <exception cref="OperationCanceledException">The listing was canceled.</exception>
    public async Task<IReadOnlyList<SessionSandbox>> GetSessionSandboxesAsync(IReadOnlyList<SessionViewDescriptor> sessions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0) return [];
        var scopes = await ReadSandboxScopesAsync(cancellationToken).ConfigureAwait(false);
        var sandboxes = new SessionSandbox[sessions.Count];
        for (var index = 0; index < sessions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = sessions[index] ?? throw new ArgumentNullException(nameof(sessions), "A session is null.");
            var subject = _entries.TryGetValue(session.SessionId, out var entry) && !entry.IsTerminated ? SandboxSubject.Of(entry) : SandboxSubject.Of(session);
            sandboxes[index] = await ResolveSandboxAsync(scopes, subject, cancellationToken).ConfigureAwait(false);
        }

        return sandboxes;
    }

    // What decides the sandbox of one session: its own choice, its provider and model, its project and its space.
    private readonly record struct SandboxSubject(string? Own, string? ProviderKey, string? ModelId, string? ProjectId, string? SpaceId)
    {
        // An attached session has what it was attached with: it never changes while it runs (see GetSessionSpaceAsync).
        public static SandboxSubject Of(RuntimeSessionEntry entry) => new(entry.OwnSandbox, entry.ProviderKey, entry.Model, entry.ProjectId, entry.SpaceId);

        public static SandboxSubject Of(SessionViewDescriptor session) => new(session.Sandbox, session.ResolvedProviderKey, session.ModelId, session.ProjectRef, session.SpaceId);
    }

    // What the scopes of a sandbox read beyond the session (the settings and the providers of the user, the spaces, the
    // projects and their files), read once for one call however many sessions it resolves, and again at the next call,
    // so that a change of the settings applies from the next command of a session.
    private sealed class SandboxScopeInputs(
        string? allSessions,
        IReadOnlyList<SandboxProfile> profiles,
        IReadOnlyDictionary<string, CodeAltaProviderDocument>? providers,
        IReadOnlyList<SpaceDescriptor> spaces,
        ProjectCatalog projectCatalog,
        Func<string?, bool> projectSetsSandbox)
    {
        private IReadOnlyList<ProjectDescriptor>? _projects;
        private Dictionary<string, bool>? _projectSetsSandbox;

        public string? AllSessions => allSessions;

        public IReadOnlyList<SandboxProfile> Profiles => profiles;

        public IReadOnlyList<SpaceDescriptor> Spaces => spaces;

        public async Task<ProjectDescriptor?> GetProjectAsync(string projectId, CancellationToken cancellationToken)
        {
            _projects ??= await projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
            return _projects.FirstOrDefault(project => string.Equals(project.Id, projectId, StringComparison.OrdinalIgnoreCase));
        }

        public bool ProjectSetsSandbox(string projectPath)
        {
            _projectSetsSandbox ??= new(StringComparer.Ordinal);
            if (!_projectSetsSandbox.TryGetValue(projectPath, out var sets)) _projectSetsSandbox[projectPath] = sets = projectSetsSandbox(projectPath);
            return sets;
        }

        // The sandbox of a provider, and of a model of it, as the user's configuration sets them.
        public (string? Provider, string? Model) ProviderSandbox(string? providerKey, string? modelId)
        {
            if (string.IsNullOrWhiteSpace(providerKey) || providers is null || !providers.TryGetValue(providerKey, out var provider)) return (null, null);
            var model = !string.IsNullOrWhiteSpace(modelId) && provider.ModelOverrides is { } overrides && overrides.TryGetValue(modelId, out var modelOverride)
                ? modelOverride.Sandbox
                : null;
            return (provider.Sandbox, model);
        }
    }

    // How many times the scopes of a sandbox were read, for tests that bound the reads of a listing.
    internal int SandboxScopeReadCount => Volatile.Read(ref _sandboxScopeReadCount);

    private int _sandboxScopeReadCount;

    private async Task<SandboxScopeInputs> ReadSandboxScopesAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sandboxScopeReadCount);
        var (allSessions, profiles) = ReadSandboxSettings();
        var spaces = await _spaceCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new SandboxScopeInputs(allSessions, profiles, ReadSandboxProviders(), spaces, _projectCatalog, _configStore.ProjectSetsSandbox);
    }

    /// <summary>
    /// Gets the sandbox a session would have: a session that is about to be created, or one about to change its
    /// provider or model.
    /// </summary>
    /// <param name="own">The choice made for the session itself, or null.</param>
    /// <param name="providerKey">Its provider.</param>
    /// <param name="modelId">Its model, or null.</param>
    /// <param name="projectId">Its project, or null.</param>
    /// <param name="spaceId">The space it records, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sandbox.</returns>
    public async Task<SessionSandbox> ResolveSandboxAsync(string? own, string? providerKey, string? modelId, string? projectId, string? spaceId, CancellationToken cancellationToken = default)
    {
        var scopes = await ReadSandboxScopesAsync(cancellationToken).ConfigureAwait(false);
        return await ResolveSandboxAsync(scopes, new SandboxSubject(own, providerKey, modelId, projectId, spaceId), cancellationToken).ConfigureAwait(false);
    }

    private async Task<SessionSandbox> ResolveSandboxAsync(SandboxScopeInputs scopes, SandboxSubject subject, CancellationToken cancellationToken)
    {
        var project = string.IsNullOrWhiteSpace(subject.ProjectId) ? null : await scopes.GetProjectAsync(subject.ProjectId, cancellationToken).ConfigureAwait(false);
        var resolvedSpace = SpaceCatalog.ResolveSessionSpace(subject.SpaceId, project, scopes.Spaces);
        var space = scopes.Spaces.FirstOrDefault(candidate => string.Equals(candidate.Id, resolvedSpace, StringComparison.OrdinalIgnoreCase));
        var (providerSandbox, modelSandbox) = scopes.ProviderSandbox(subject.ProviderKey, subject.ModelId);
        var choice = SandboxScopes.Resolve(new SandboxScopeValues
        {
            Session = subject.Own,
            Model = modelSandbox,
            Provider = providerSandbox,
            Project = project?.EffectiveSandbox,
            Space = space?.Settings.NewSessions?.Sandbox,
            AllSessions = scopes.AllSessions,
        });
        // The policy of the organization requires the sandbox: a session that no scope sandboxes, or whose scope turns
        // it off, runs in the profile CodeAlta sandboxes sessions with by default; where the sandbox cannot run, it runs
        // no command when the policy says so, else it runs without it.
        var policy = _managedPolicies.Current;
        if (policy.SandboxRequired && choice.Profile is null && (policy.SandboxUnavailableBlocks || SandboxCanRun()))
            choice = new(SandboxProfiles.Workspace, SandboxScope.Organization);
        var projectSetsSandbox = project is not null && scopes.ProjectSetsSandbox(project.ProjectPath);
        if (choice.Profile is not { } name) return new(choice, null, null, projectSetsSandbox);
        try
        {
            var resolved = SandboxProfiles.Resolve(name, scopes.Profiles);
            // Nor may a command leave it, when the policy says so, whatever the profile allows.
            if (policy.RunOutsideSandboxDisallowed && resolved.Outside != SandboxOutside.Never) resolved = resolved with { Outside = SandboxOutside.Never };
            return new(choice, resolved, null, projectSetsSandbox);
        }
        catch (SandboxProfileException exception)
        {
            return new(choice, null, exception.Message, projectSetsSandbox);
        }
    }

    /// <summary>
    /// Gets the sandbox a session is created with when another session creates it: the profile of its creator when
    /// the creator is sandboxed, saved as the new session's own choice so that no later setting makes it less
    /// sandboxed than the session that made it. Null when no sandboxed session creates it.
    /// </summary>
    /// <param name="creatorSessionId">The session that creates it, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The profile name, or null.</returns>
    public async Task<string?> GetCreatedSessionSandboxAsync(string? creatorSessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(creatorSessionId)) return null;
        var creator = await GetSessionSandboxAsync(creatorSessionId, cancellationToken).ConfigureAwait(false);
        return creator.Choice.Profile;
    }

    /// <summary>
    /// Saves the sandbox chosen for an owned session: from its next command on, it runs in that sandbox, or in none
    /// with <c>off</c>, whatever its scopes say. Null goes back to the scopes.
    /// </summary>
    /// <param name="session">The session, resolved by the owner.</param>
    /// <param name="sandbox">A profile name, <c>off</c>, or null.</param>
    /// <returns>A task that completes once the choice is saved.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is closing.</exception>
    internal Task SetOwnedSandboxAsync(SessionViewDescriptor session, string? sandbox)
    {
        ArgumentNullException.ThrowIfNull(session);
        sandbox = NormalizeOptionalText(sandbox);
        return AdmitAsync(async () =>
        {
            using var lease = HoldForWrite(session.SessionId);
            ObjectDisposedException.ThrowIf(_forwarding.IsClosed, this);
            await GetActorForWork(session.SessionId).QueryAsync(async actorCancellationToken =>
            {
                if (_entries.TryGetValue(session.SessionId, out var entry) && !entry.IsTerminated) entry.OwnSandbox = sandbox;
                var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, actorCancellationToken).ConfigureAwait(false);
                if (!string.Equals(NormalizeOptionalText(localState?.Sandbox), sandbox, StringComparison.Ordinal))
                {
                    if (localState is null)
                    {
                        localState = new SessionViewLocalState();
                        CopySessionMetadata(session, localState);
                    }

                    localState.Sandbox = sandbox;
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorCancellationToken).ConfigureAwait(false);
                }

                session.Sandbox = sandbox;
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            PublishSessionCatalogEvent(session);
        }, CancellationToken.None);
    }

    // The profile a session keeps as its own choice when it changes provider: the one it is sandboxed with now, when
    // it has no choice of its own and the new provider or model would not sandbox it. Null when nothing is kept.
    private async Task<string?> KeptSandboxAsync(SessionViewDescriptor session, string providerKey, string? modelId, CancellationToken cancellationToken)
    {
        if (NormalizeOptionalText(session.Sandbox) is not null) return null;
        var current = await GetSessionSandboxAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        if (current.Choice.Profile is not { } profile) return null;
        var next = await ResolveSandboxAsync(null, providerKey, modelId, session.ProjectRef, session.SpaceId, cancellationToken).ConfigureAwait(false);
        return next.IsSandboxed ? null : profile;
    }

    // The sandbox a new session saves as its own: the one of the sandboxed session that creates it, whatever was asked
    // (an agent never makes a session less sandboxed than itself), else the one asked for, else none. A session an
    // agent creates takes what the agent asks only where the settings of the user do not sandbox it: an agent turns a
    // sandbox on, it never takes one away nor replaces the one the user chose.
    private async Task<string?> CreatedSandboxAsync(string? asked, AltaActorProvenance? createdBy, string? providerKey, string? modelId, string? projectId, string? spaceId,
        CancellationToken cancellationToken)
    {
        if (await GetCreatedSessionSandboxAsync(createdBy?.SourceSessionId, cancellationToken).ConfigureAwait(false) is { } creator) return creator;
        if (NormalizeOptionalText(asked) is not { } wanted) return null;
        if (string.IsNullOrWhiteSpace(createdBy?.SourceSessionId)) return wanted;
        if (string.Equals(wanted, SandboxProfiles.Off, StringComparison.OrdinalIgnoreCase)) return null;
        var scoped = await ResolveSandboxAsync(null, providerKey, modelId, projectId, spaceId, cancellationToken).ConfigureAwait(false);
        return scoped.IsSandboxed ? null : wanted;
    }

    // The providers of the user's configuration, for the sandbox each sets; the last ones read while it cannot be read.
    private IReadOnlyDictionary<string, CodeAltaProviderDocument>? ReadSandboxProviders()
    {
        try
        {
            var providers = _configStore.LoadGlobal().Providers ?? new Dictionary<string, CodeAltaProviderDocument>();
            Volatile.Write(ref _lastSandboxProviders, providers);
            return providers;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Volatile.Read(ref _lastSandboxProviders);
        }
    }

    private static SandboxProfile ToSandboxProfile(CodeAltaSandboxProfileSettings settings) => new()
    {
        Name = settings.Name,
        Extends = settings.Extends,
        Write = settings.Write,
        Read = settings.Read,
        Deny = settings.Deny,
        Network = settings.Network switch
        {
            null => null,
            "off" => SandboxNetwork.Off,
            "hosts" => SandboxNetwork.Hosts,
            "on" => SandboxNetwork.On,
            // A value no version knows is the safest one: nothing goes out.
            _ => SandboxNetwork.Off,
        },
        Hosts = settings.Hosts,
        LocalPorts = settings.LocalPorts,
        Env = settings.Env,
        McpServers = settings.McpServers,
        Outside = settings.Outside switch
        {
            null => null,
            "ask" => SandboxOutside.Ask,
            _ => SandboxOutside.Never,
        },
        Browser = settings.Browser,
        Fleet = settings.Fleet switch
        {
            null => null,
            "allow" => SandboxFleet.Allow,
            // A value no version knows is the safest one: nothing goes to another machine.
            _ => SandboxFleet.Never,
        },
    };
}
