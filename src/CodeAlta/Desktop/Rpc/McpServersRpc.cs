using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Mcp;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Lists and edits MCP server definitions (<c>mcp.json</c>) and their enablement policy, the one of each of their
/// tools included, for the desktop Settings page, and authorizes an HTTP server in the browser (OAuth) as the
/// terminal's MCP dialog does. Listing and editing never connect to a server: the tools of a server are the ones
/// CodeAlta last listed, and sessions reach the servers through the MCP plugin (<c>alta mcp</c> and activated
/// tools). Only an authorization and a test connect, to the one server they are asked for.
/// </summary>
/// <remarks>
/// Environment and header values never leave the host. Arguments and URLs are returned with the same
/// redaction the terminal uses for display; a redacted value the form sends back unchanged is replaced
/// by the stored one, so editing one field does not require re-entering a secret. Tokens stay in the MCP
/// plugin's own store: the page learns only whether one is stored and when it expires.
/// </remarks>
[NeoRpcService("mcpServers", Version = 1)]
internal sealed class McpServersService
{
    /// <summary>Largest number of server definitions returned by one listing.</summary>
    internal const int MaximumServers = 128;

    private const int MaximumKeyLength = 128;
    private const int MaximumFieldLength = 4096;
    private const int MaximumArguments = 128;
    private const int MaximumNamedValues = 64;
    private const int MaximumNameLength = 128;
    private const int MaximumValueLength = 8192;
    private const int MaximumDisabledTools = 128;

    /// <summary>Most tools of one server returned by a listing.</summary>
    internal const int MaximumTools = 256;

    /// <summary>Largest authorization address sent to the page, in UTF-16 units; a longer one is opened but not sent.</summary>
    internal const int MaximumUrlLength = 8 * 1024;

    /// <summary>Most addresses forwarded for one authorization.</summary>
    internal const int MaximumPrompts = 8;

    private const int MaximumDetailLength = 512;
    private readonly ProjectCatalog? _projects;
    private readonly string? _epoch;
    private readonly McpHome _home;
    // A test tells a server what the sessions of the window tell it: a server that publishes skills lists them then.
    private readonly McpManagementService _management = new(HostOptions);
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The secrets of the host: a test and an authorization start a server with what a session gives it. Null for a host without them.
    private readonly McpHostSecrets? _secrets;
    private readonly McpServerTest _test;
    private readonly McpServerLogin _login;
    private readonly Lock _loginGate = new();
    private readonly CancellationTokenSource _closing = new();
    private Task? _activeLogin; // The running authorization, if any; guarded by the login gate.
    private Task? _activeTest; // The running test, if any; guarded by the login gate.
    private bool _closed;

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal McpServersService()
    {
        // Each its own service: a test waits for a server to start and an authorization runs for minutes, beside the listing
        // and the edits of the other one.
        _test = (key, paths, cancellationToken) => new McpManagementService(HostOptions) { SecretIssued = _secrets?.Issued, BoundSecrets = BoundSecrets }
            .TestServerAsync(key, paths, cancellationToken);
        _login = (key, paths, report, prompt, cancellationToken) => new McpManagementService { SecretIssued = _secrets?.Issued, BoundSecrets = BoundSecrets }
            .LoginOAuthAsync(key, report, prompt, paths, cancellationToken);
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its root.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="home">The home that holds the global <c>.alta</c> folder, or the CodeAlta folder of a separate profile; default for the user's.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal McpServersService(ProjectCatalog projects, string epoch, McpHome home)
        : this(projects, epoch, home, secrets: null)
    {
    }

    /// <summary>Creates the service for an owned host that keeps secrets in vaults and masks the ones it gives.</summary>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its root.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="home">The home that holds the global <c>.alta</c> folder, or the CodeAlta folder of a separate profile; default for the user's.</param>
    /// <param name="secrets">The secrets of the host, or null for a host without them.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal McpServersService(ProjectCatalog projects, string epoch, McpHome home, McpHostSecrets? secrets)
        : this()
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _projects = projects;
        _epoch = epoch;
        _home = home;
        _secrets = secrets;
    }

    private Func<CodeAlta.Agent.Runtime.IBoundSecretSource?>? BoundSecrets => _secrets?.Bound is { } bound ? () => bound : null;

    /// <summary>Creates the service for an owned host over a literal authorization.</summary>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its root.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="home">The home that holds the global <c>.alta</c> folder, or the CodeAlta folder of a separate profile; default for the user's.</param>
    /// <param name="login">The browser authorization of one server.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> or <paramref name="login"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal McpServersService(ProjectCatalog projects, string epoch, McpHome home, McpServerLogin login)
        : this(projects, epoch, home)
    {
        ArgumentNullException.ThrowIfNull(login);
        _login = login;
    }

    /// <summary>Creates the service for an owned host over a literal test of a server.</summary>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its root.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <param name="home">The home that holds the global <c>.alta</c> folder, or the CodeAlta folder of a separate profile; default for the user's.</param>
    /// <param name="test">The test of one server.</param>
    /// <param name="secrets">The secrets of the host, or null for a host without them.</param>
    /// <exception cref="ArgumentNullException"><paramref name="projects"/> or <paramref name="test"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal McpServersService(ProjectCatalog projects, string epoch, McpHome home, McpServerTest test, McpHostSecrets? secrets = null)
        : this(projects, epoch, home, secrets)
    {
        ArgumentNullException.ThrowIfNull(test);
        _test = test;
    }

    // What a test tells a server, as the sessions of the window do: a server that publishes skills lists them then.
    private static McpPluginOptions HostOptions => new() { ShowsApps = DesktopMcpAppViews.IsSupported, LoadsSkills = true };

    /// <summary>
    /// Lists the global definitions and, when a project is named, that project's definitions. A definition in effect
    /// comes with the tools CodeAlta last listed for it, read from the lists it keeps: no server is started.
    /// </summary>
    [NeoRpcMethod("list")]
    public async Task<McpServersListResponse> ListAsync(McpServersListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        McpServersListResponse Failed(string status) => new(status, request.ProjectId, [], null, null, false, false, 0, []);
        if (_projects is null) return Failed("unavailable");
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return Failed("stale_epoch");
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return Failed(project.Status);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = _management.RefreshSnapshot(Paths(project.Root));
            var listed = new Dictionary<string, McpSessionServerView>(StringComparer.Ordinal);
            foreach (var view in McpPlugin.DescribeServers(snapshot, _home)) listed.TryAdd(view.Server.Key, view);
            var servers = new List<McpServerEntry>();
            var omitted = 0;
            // Under one key: the definition in effect first, then the ones it overrides.
            foreach (var row in snapshot.Servers.Where(IsDefinition)
                         .OrderBy(static row => row.Key, StringComparer.OrdinalIgnoreCase).ThenBy(static row => row.SourceScope)
                         .ThenBy(static row => row.State == McpManagementServerState.Shadowed).ThenBy(static row => row.SourceOrigin))
            {
                // A definition the editor cannot represent exactly is counted, never shortened into another one.
                // The tools of a key are those of the definition in effect: an overridden one has none.
                var tools = row.State == McpManagementServerState.Shadowed ? null : listed.GetValueOrDefault(row.Key);
                if (servers.Count < MaximumServers && Entry(row, tools) is { } entry) servers.Add(entry);
                else omitted++;
            }

            // What a file of another tool defines and CodeAlta leaves out: the name and why, never the definition.
            var unsupported = snapshot.Servers
                .Where(static row => row is { State: McpManagementServerState.Unsupported, SourceScope: not null } && ValidKey(row.Key))
                .OrderBy(static row => row.Key, StringComparer.OrdinalIgnoreCase).Take(MaximumServers)
                .Select(static row => new McpUnsupportedServer(row.Key, row.SourceScope.ToString()!, OriginOf(row),
                    row.SourceName ?? string.Empty, row.UnsupportedReason ?? "invalid", row.InheritedFrom))
                .ToArray();

            return new("ok", request.ProjectId, servers, SourceState(snapshot, McpManagementScope.Global),
                project.Root is null ? null : SourceState(snapshot, McpManagementScope.Project),
                snapshot.Policy.Enabled, snapshot.Policy.Diagnostic is not null, omitted, unsupported);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log?.Warn(exception, "The MCP servers could not be read.");
            return Failed("read_failed"); // Never serialize exceptions, file paths or parser diagnostics.
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Adds a server definition or updates the one named by the original key and scope, then applies the
    /// requested enablement when it differs from the effective policy. <c>policy_overridden</c> says that the
    /// definition is saved and its enablement written, and that the server is as it was: the policy file of the
    /// project decides it.
    /// </summary>
    [NeoRpcMethod("save")]
    public async Task<McpServersMutationResponse> SaveAsync(McpServersSaveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_projects is null) return new("unavailable", null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (!TryScope(request.Scope, out var scope)) return Invalid("The scope must be Global or Project.");
        var originalKey = string.IsNullOrWhiteSpace(request.OriginalKey) ? null : request.OriginalKey.Trim();
        var originalScope = scope;
        if (originalKey is not null && request.OriginalScope is not null && !TryScope(request.OriginalScope, out originalScope))
            return Invalid("The original scope must be Global or Project.");
        var originalOrigin = "CodeAlta";
        if (originalKey is not null && !TryOrigin(request.OriginalOrigin, out originalOrigin)) return Invalid(OriginRule);
        if (Validate(request.Server, out var transport) is { } refusal) return Invalid(refusal);
        var edit = request.Server!;
        var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return new(project.Status, null);
        if (project.Root is null && (scope == McpManagementScope.Project || originalScope == McpManagementScope.Project))
            return Invalid("The project scope requires a project.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var paths = Paths(project.Root);
            var snapshot = _management.RefreshSnapshot(paths);
            if (SourceState(snapshot, scope) == "invalid") return new("config_invalid", null);
            var previous = originalKey is null ? null : Find(snapshot, originalKey, originalScope, originalOrigin);
            if (originalKey is not null && previous is null) return new("not_found", null);
            if (previous?.InheritedFrom is not null) return new("read_only", null);
            // A definition of another tool stays in its file: the saved one is written to the file of CodeAlta and comes first.
            var replacedKey = previous is { IsReadOnly: false } ? originalKey : null;
            var key = edit.Key!.Trim();
            // Saving must never replace another definition that happens to use the requested key.
            if (Find(snapshot, key, scope) is { } occupant && !ReferenceEquals(occupant, previous)) return new("conflict", null);

            var stdio = transport == McpManagementTransport.Stdio;
            IReadOnlyList<string> arguments = [];
            if (stdio && RestoreArguments(edit.Arguments ?? [], previous, out arguments) is { } hidden) return Invalid(hidden);
            if (Values(stdio ? edit.Environment : null, previous?.EditableEnv, "environment variable", out var environment) is { } missing) return Invalid(missing);
            if (Values(stdio ? null : edit.Headers, previous?.EditableHeaders, "header", out var headers) is { } absent) return Invalid(absent);
            var url = edit.Url?.Trim();
            // The redacted URL the listing returned stands for the stored one.
            if (previous?.EditableUrl is { } stored && string.Equals(url, previous.Url, StringComparison.Ordinal)) url = stored;

            await _management.AddOrUpdateServerAsync(new McpManagementServerEdit
            {
                Key = key, Transport = transport, Command = edit.Command, Args = arguments, Cwd = edit.WorkingDirectory,
                Env = environment, Url = url, Headers = headers,
            }, scope, replacedKey, replacedKey is null ? null : originalScope, paths, CancellationToken.None).ConfigureAwait(false);

            var saved = _management.CachedSnapshot is { } refreshed ? Find(refreshed, key, scope) : null;
            if (saved is null || (saved.PolicyEnabled != false) == edit.Enabled) return new("ok", null);
            if (_management.CachedSnapshot?.Policy.Diagnostic is not null) return new("policy_failed", null);
            try
            {
                await _management.SetServerEnabledAsync(key, edit.Enabled, scope, paths, CancellationToken.None).ConfigureAwait(false);
                return new(EnabledAs(key, edit.Enabled) ? "ok" : "policy_overridden", null);
            }
            catch (McpRepositoryPolicyException)
            {
                return new("repository_locked", null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log?.Warn(exception, $"The MCP server {key} is saved, but whether it is on could not be written.");
                return new("policy_failed", null); // The definition is saved; only its enablement was not written.
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return new("config_invalid", null);
        }
        catch (ArgumentException)
        {
            return Invalid("The server definition is not valid.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log?.Warn(exception, "An MCP server could not be saved.");
            return new("write_failed", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes one server definition from the named scope; its policy entry is left untouched.</summary>
    [NeoRpcMethod("remove")]
    public Task<McpServersMutationResponse> RemoveAsync(McpServersRemoveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateExistingAsync(request.ExpectedEpoch, request.ProjectId, request.Scope, request.Key, request.Origin, policy: false,
            async (key, scope, paths) =>
                (await _management.RemoveServerAsync(key, scope, paths, CancellationToken.None).ConfigureAwait(false)).Changed ? "ok" : "not_found",
            cancellationToken);
    }

    /// <summary>
    /// Enables or disables one configured server in the policy file of the named scope. <c>overridden</c> says that
    /// the file is written and the server is as it was: the policy file of the project decides it.
    /// </summary>
    [NeoRpcMethod("setEnabled")]
    public Task<McpServersMutationResponse> SetEnabledAsync(McpServersSetEnabledRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateExistingAsync(request.ExpectedEpoch, request.ProjectId, request.Scope, request.Key, request.Origin, policy: true,
            async (key, scope, paths) =>
            {
                await _management.SetServerEnabledAsync(key, request.Enabled, scope, paths, CancellationToken.None).ConfigureAwait(false);
                return EnabledAs(key, request.Enabled) ? "ok" : "overridden";
            }, cancellationToken);
    }

    // Whether the policy in effect, read again after a write, has a server as the write asked. The policy is the one of
    // its key: the file of the project decides over the one of the user, whichever file defines the server.
    private bool EnabledAs(string key, bool enabled)
        => _management.CachedSnapshot?.Servers.FirstOrDefault(row => IsDefinition(row) && string.Equals(row.Key, key, StringComparison.Ordinal)) is not { } row
            || (row.PolicyEnabled != false) == enabled;

    /// <summary>
    /// Turns one tool of a configured server off, or on again, by writing or removing its name in <c>disabled_tools</c>
    /// of the policy file of the named scope. <c>overridden</c> says that the file is written and the tool is as it
    /// was: the policy file of the project sets the tools of the server.
    /// </summary>
    [NeoRpcMethod("setToolEnabled")]
    public Task<McpServersMutationResponse> SetToolEnabledAsync(McpServersSetToolEnabledRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateExistingAsync(request.ExpectedEpoch, request.ProjectId, request.Scope, request.Key, request.Origin, policy: true,
            async (key, scope, paths) =>
            {
                var result = await _management.SetToolEnabledAsync(key, request.Tool!, request.Enabled, scope, paths, CancellationToken.None).ConfigureAwait(false);
                return result.DisabledTools.Contains(request.Tool!, StringComparer.Ordinal) == request.Enabled ? "overridden" : "ok";
            }, cancellationToken, ValidTool(request.Tool) ? null : ToolRule);
    }

    /// <summary>
    /// Connects to one server, the definition in effect, and lists its tools, which the next listing returns. One test
    /// runs at a time; the call ends with the test, and canceling the call ends the test.
    /// </summary>
    [NeoRpcMethod("test")]
    public async Task<McpServerTestResponse> TestAsync(McpServerLoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (code, key, paths) = await ResolveServerAsync(request, http: false, null, cancellationToken).ConfigureAwait(false);
        if (key is null || paths is null) return new(code, 0, null);
        CancellationTokenSource cancellation;
        Task<McpServerTestResponse> test;
        lock (_loginGate)
        {
            if (_closed) return new("unavailable", 0, null);
            if (_activeTest is { IsCompleted: false }) return new("busy", 0, null);
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            _activeTest = test = RunTestAsync(_test, key, paths, cancellation.Token);
        }

        try
        {
            return await test.ConfigureAwait(false);
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    /// <summary>
    /// Authorizes one HTTP server in the browser. The channel carries <c>prompt</c> events and then one
    /// <c>completed</c> or <c>failed</c> event; closing it cancels the authorization.
    /// </summary>
    [NeoRpcMethod("login")]
    public NeoRpcChannel<McpServerLoginEvent> Login(McpServerLoginRequest request, CancellationToken cancellationToken)
        => new(LoginAsync(request, cancellationToken), DesktopJsonContext.Default.McpServerLoginEvent);

    /// <summary>Removes the tokens stored for one HTTP server.</summary>
    [NeoRpcMethod("logout")]
    public async Task<McpServerLogoutResponse> LogoutAsync(McpServerLoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var removed = false;
        var (code, _, _) = await ResolveServerAsync(request, http: true, (key, paths) =>
        {
            lock (_loginGate)
            {
                // An authorization writes the tokens that this would remove.
                if (_activeLogin is { IsCompleted: false }) return "busy";
            }

            try
            {
                removed = _management.LogoutOAuth(key, paths);
                return "ok";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return "logout_failed";
            }
        }, cancellationToken).ConfigureAwait(false);
        return new(code, removed);
    }

    /// <summary>Cancels a running authorization and a running test, refuses new ones and waits for the canceled ones to end.</summary>
    internal async Task CloseAsync()
    {
        Task? active, test;
        lock (_loginGate)
        {
            if (_closed) return;
            _closed = true;
            active = _activeLogin;
            test = _activeTest;
        }

        _closing.Cancel();
        if (active is not null) await active.ConfigureAwait(false); // An authorization settles as an event; it never throws.
        if (test is not null) await test.ConfigureAwait(false); // Nor does a test: it settles as its answer.
    }

    // Never throws: every outcome is the answer. Runs off the caller's thread.
    private async Task<McpServerTestResponse> RunTestAsync(McpServerTest test, string key, McpManagementRequest paths, CancellationToken cancellationToken)
    {
        try
        {
            var result = await Task.Run(() => test(key, paths, cancellationToken), cancellationToken).ConfigureAwait(false);
            // The plugin's texts are written for display and redacted by it.
            var detail = Detail(result.Diagnostics.FirstOrDefault());
            return result.Status switch
            {
                McpManagementTestStatus.Succeeded => new("ok", result.Tools.Count, null),
                McpManagementTestStatus.Canceled => new("canceled", 0, null),
                McpManagementTestStatus.TimedOut => new("timeout", 0, detail),
                McpManagementTestStatus.Unsupported => new("unsupported", 0, detail),
                _ => new("test_failed", 0, detail),
            };
        }
        catch (OperationCanceledException)
        {
            return new("canceled", 0, null);
        }
        catch (Exception exception)
        {
            // Only the exception type: its message can quote a server response.
            return new("test_failed", 0, exception.GetType().Name);
        }
    }

    internal async IAsyncEnumerable<McpServerLoginEvent> LoginAsync(McpServerLoginRequest? request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (code, key, paths) = request is null ? ("invalid", null, null)
            : await ResolveServerAsync(request, http: true, null, cancellationToken).ConfigureAwait(false);
        if (key is null || paths is null)
        {
            yield return LoginFailed(code, null);
            yield break;
        }

        var prompts = Channel.CreateUnbounded<McpServerLoginEvent>(new UnboundedChannelOptions { SingleReader = true });
        CancellationTokenSource? cancellation = null;
        Task<McpServerLoginEvent>? login = null;
        string? refusal = null;
        lock (_loginGate)
        {
            if (_closed) refusal = "unavailable";
            else if (_activeLogin is { IsCompleted: false }) refusal = "busy";
            else
            {
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
                _activeLogin = login = RunLoginAsync(_login, key, paths, prompts.Writer, cancellation.Token);
            }
        }

        if (login is null || cancellation is null)
        {
            yield return LoginFailed(refusal ?? "unavailable", null);
            yield break;
        }

        try
        {
            // The reader ends when the authorization settles, also after cancellation: no token is needed here.
            await foreach (var prompt in prompts.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false)) yield return prompt;
            yield return await login.ConfigureAwait(false);
        }
        finally
        {
            // Closing the channel disposes this enumeration: the authorization is canceled and joined before the next one starts.
            cancellation.Cancel();
            await login.ConfigureAwait(false);
            cancellation.Dispose();
        }
    }

    // Never throws: every outcome is the terminal event. Runs off the caller's thread.
    private async Task<McpServerLoginEvent> RunLoginAsync(McpServerLogin login, string key, McpManagementRequest paths,
        ChannelWriter<McpServerLoginEvent> prompts, CancellationToken cancellationToken)
    {
        try
        {
            var count = 0;
            string? refused = null;
            var result = await Task.Run(() => login(key, paths,
                // The plugin's texts say why the browser's answer was refused or why the browser did not come back.
                message => { if (AuthorizationAddress(message) is null) Volatile.Write(ref refused, message); },
                // The address to open, with when the host stops waiting for the browser.
                prompt =>
                {
                    if (AuthorizationAddress(prompt.AuthorizationUri.AbsoluteUri) is { } address && Interlocked.Increment(ref count) <= MaximumPrompts)
                        prompts.TryWrite(new("prompt", address.Length <= MaximumUrlLength ? address : null, 0, null, null, prompt.ExpiresAt));
                }, cancellationToken), cancellationToken).ConfigureAwait(false);
            // The plugin's texts are written for display and redacted by it.
            var detail = Detail(Volatile.Read(ref refused) ?? result.Diagnostics.FirstOrDefault());
            return result.Status switch
            {
                McpManagementTestStatus.Succeeded => new("completed", null, result.Tools.Count, null, null),
                McpManagementTestStatus.Canceled => LoginFailed("canceled", null),
                McpManagementTestStatus.TimedOut => LoginFailed("timeout", detail),
                McpManagementTestStatus.Unsupported => LoginFailed("unsupported", detail),
                _ => LoginFailed("login_failed", detail),
            };
        }
        catch (OperationCanceledException)
        {
            return LoginFailed("canceled", null);
        }
        catch (Exception exception)
        {
            // Only the exception type: its message can quote a server response.
            return LoginFailed("login_failed", exception.GetType().Name);
        }
        finally
        {
            prompts.TryComplete();
        }
    }

    // Resolves a request to a saved definition that is the one in effect, an HTTP one when asked, then runs an
    // optional step while the configuration is held; the step's code replaces "ok".
    private async Task<(string Code, string? Key, McpManagementRequest? Paths)> ResolveServerAsync(McpServerLoginRequest request, bool http,
        Func<string, McpManagementRequest, string>? then, CancellationToken cancellationToken)
    {
        if (_projects is null) return ("unavailable", null, null);
        if (!string.Equals(request.ExpectedEpoch, _epoch, StringComparison.Ordinal)) return ("stale_epoch", null, null);
        if (!TryScope(request.Scope, out var scope) || !ValidKey(request.Key) || !TryOrigin(request.Origin, out var origin)) return ("invalid", null, null);
        try
        {
            var project = await SettingsProjectScope.ResolveAsync(_projects, request.ProjectId, cancellationToken).ConfigureAwait(false);
            if (project.Status != "ok") return (project.Status, null, null);
            if (project.Root is null && scope == McpManagementScope.Project) return ("invalid", null, null);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var paths = Paths(project.Root);
                var snapshot = _management.RefreshSnapshot(paths);
                if (SourceState(snapshot, scope) == "invalid") return ("config_invalid", null, null);
                if (Find(snapshot, request.Key!, scope, origin) is not { } row) return ("not_found", null, null);
                if (http && row.Transport != McpManagementTransport.Http) return ("unsupported", null, null);
                // The plugin authorizes and tests the definition in effect: one that another definition overrides is not it.
                if (row.State == McpManagementServerState.Shadowed) return ("shadowed", null, null);
                var code = then?.Invoke(row.Key, paths) ?? "ok";
                return code == "ok" ? ("ok", row.Key, paths) : (code, null, null);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return ("canceled", null, null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return ("config_invalid", null, null);
        }
        catch (Exception)
        {
            return ("read_failed", null, null); // Never serialize exceptions, file paths or parser diagnostics.
        }
    }

    // The address a status message ends with, when it is an absolute http or https one.
    // XenoAtom.Logging throws for a message with values before the log starts, as in a test: nothing is logged then.
    private static Logger? Log => LogManager.IsInitialized ? LogManager.GetLogger("CodeAlta.Desktop.Mcp") : null;

    private static string? AuthorizationAddress(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var text = message.TrimEnd();
        var candidate = text[(text.LastIndexOfAny([' ', '\t', '\r', '\n']) + 1)..];
        return Uri.TryCreate(candidate, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            ? address.AbsoluteUri : null;
    }

    // What a failure says, for the page: the host masks in it the secrets it gave out, the ones a server was just given included,
    // before the text is cut.
    private string? Detail(string? value)
    {
        value = _secrets?.Mask is { } mask ? mask(value) : value;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Select(static character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();
        return text.Length <= MaximumDetailLength ? text : text[..MaximumDetailLength];
    }

    private static McpServerLoginEvent LoginFailed(string code, string? detail) => new("failed", null, 0, detail, code);

    // Runs one edit of a definition that the listing for the same scope still contains; the edit gives the status.
    // A refusal is what the caller found wrong in the rest of its request.
    private async Task<McpServersMutationResponse> MutateExistingAsync(string? expectedEpoch, string? projectId, string? requestedScope,
        string? requestedKey, string? requestedOrigin, bool policy, Func<string, McpManagementScope, McpManagementRequest, Task<string>> edit,
        CancellationToken cancellationToken, string? refusal = null)
    {
        if (_projects is null) return new("unavailable", null);
        if (!string.Equals(expectedEpoch, _epoch, StringComparison.Ordinal)) return new("stale_epoch", null);
        if (!TryScope(requestedScope, out var scope)) return Invalid("The scope must be Global or Project.");
        if (!ValidKey(requestedKey)) return Invalid(KeyRule);
        if (!TryOrigin(requestedOrigin, out var origin)) return Invalid(OriginRule);
        if (refusal is not null) return Invalid(refusal);
        // Enablement is policy of CodeAlta, for a server of any file; a definition is changed only in a file of CodeAlta.
        if (!policy && origin != "CodeAlta") return Invalid("Only a server defined in this scope’s CodeAlta file can be removed here.");
        var project = await SettingsProjectScope.ResolveAsync(_projects, projectId, cancellationToken).ConfigureAwait(false);
        if (project.Status != "ok") return new(project.Status, null);
        if (project.Root is null && scope == McpManagementScope.Project) return Invalid("The project scope requires a project.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var paths = Paths(project.Root);
            var snapshot = _management.RefreshSnapshot(paths);
            // A policy file that cannot be read cannot be rewritten without losing what it contains.
            if (policy ? snapshot.Policy.Diagnostic is not null : SourceState(snapshot, scope) == "invalid") return new("config_invalid", null);
            if (Find(snapshot, requestedKey!, scope, origin) is null) return new("not_found", null);
            return new(await edit(requestedKey!, scope, paths).ConfigureAwait(false), null);
        }
        catch (McpRepositoryPolicyException)
        {
            return new("repository_locked", null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return new("config_invalid", null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log?.Warn(exception, "An MCP server could not be saved.");
            return new("write_failed", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The files the servers are read from: those of CodeAlta, whether they exist or not, then the files of
    /// other tools that exist. The files of a project are left out without one.
    /// </summary>
    /// <param name="projectRoot">The folder of the project whose files are listed too, or null.</param>
    internal IReadOnlyList<McpConfigFile> Files(string? projectRoot)
    {
        if (_projects is null) return [];
        // Its own service: this only reads where the files are, beside the listing and the edits of the other one.
        var snapshot = new McpManagementService().RefreshSnapshot(Paths(projectRoot));
        return ConfigFiles(snapshot.Sources.Concat(snapshot.ExternalSources), projectRoot is not null);
    }

    // Synthetic sources, such as the built-in MCP servers, have no file to show.
    internal static IReadOnlyList<McpConfigFile> ConfigFiles(IEnumerable<McpManagementConfigSourceSnapshot> sources, bool includeProject)
        => [.. sources.Where(source => source.InheritedIndex is null && HasConfigFile(source.Path) && (includeProject || source.Scope == McpManagementScope.Global))
            .Select(static source => new McpConfigFile(source.Scope.ToString(), source.Origin.ToString(), source.Path, source.Exists))];

    private static bool HasConfigFile(string? path) => path is not null && Path.IsPathFullyQualified(path);

    private McpManagementRequest Paths(string? projectRoot)
        => new() { ProjectDirectory = projectRoot, InheritedProjectDirectories = _projects?.GetInheritedRootsOfFolder(projectRoot) ?? [], Home = _home, ProbeWritability = false };

    private static bool IsDefinition(McpManagementServerSnapshot row)
        => row is { SourceScope: not null, Transport: not null }
           && row.State is not (McpManagementServerState.MissingConfig or McpManagementServerState.InvalidConfig);

    // A definition is named by its key, its scope and whose file it is in: a file of CodeAlta unless another is given.
    private static McpManagementServerSnapshot? Find(McpManagementSnapshot snapshot, string key, McpManagementScope scope,
        string origin = "CodeAlta")
        => snapshot.Servers.FirstOrDefault(row => IsDefinition(row) && row.SourceScope == scope && OriginOf(row) == origin
            && string.Equals(row.Key, key, StringComparison.Ordinal));

    // The same scope, origin and key can occur in the child and in multiple inherited roots.
    private static string OriginOf(McpManagementServerSnapshot row)
        => row.InheritedIndex is { } index ? $"Inherited:{index}:{row.SourceOrigin}" : row.SourceOrigin.ToString();

    private static string SourceState(McpManagementSnapshot snapshot, McpManagementScope scope)
        => snapshot.Sources.FirstOrDefault(source => source.Scope == scope) switch
        {
            null or { Exists: false } => "missing",
            { IsValid: false } => "invalid",
            _ => "ok",
        };

    /// <summary>The entry of a definition, with the tools CodeAlta last listed for it when it is the one in effect.</summary>
    /// <param name="row">The definition.</param>
    /// <param name="listed">Its server as the lists of tools describe it, or null for none.</param>
    /// <returns>The entry, or null for a definition the editor cannot represent exactly.</returns>
    internal static McpServerEntry? Entry(McpManagementServerSnapshot row, McpSessionServerView? listed = null)
    {
        var environment = row.EditableEnv ?? row.Env;
        var headers = row.EditableHeaders ?? row.Headers;
        if (!ValidKey(row.Key) || row.Command?.Length > MaximumFieldLength || row.Cwd?.Length > MaximumFieldLength
            || row.Url?.Length > MaximumFieldLength || row.Args.Count > MaximumArguments
            || row.Args.Any(static value => value.Length > MaximumFieldLength)
            || environment.Count > MaximumNamedValues || headers.Count > MaximumNamedValues
            || environment.Keys.Concat(headers.Keys).Any(static name => !ValidName(name)))
            return null;
        return new(row.Key, row.SourceScope.ToString()!, row.Transport.ToString()!, row.Command, row.Args,
            row.EditableArgs is { } arguments && !arguments.SequenceEqual(row.Args, StringComparer.Ordinal),
            row.Cwd, row.Url, row.EditableUrl is { } url && !string.Equals(url, row.Url, StringComparison.Ordinal),
            row.PolicyEnabled != false, row.OverridesGlobal, row.State == McpManagementServerState.Shadowed,
            Names(environment), Names(headers),
            row.DisabledTools.Where(static tool => tool.Length <= MaximumNameLength).Take(MaximumDisabledTools).ToArray(),
            row.OAuthTokenCached, row.OAuthTokenCached ? row.OAuthTokenExpiresAt : null,
            OriginOf(row), HasConfigFile(row.SourcePath) ? row.SourceName : null,
            Tools(row, listed, out var omitted), listed?.ListedAt, omitted, row.InheritedFrom, row.DisabledByRepository);
    }

    // The tools of a server for its switches: the ones CodeAlta last listed, then the names the policy turns off that
    // the server does not list (any more), so that they can be turned back on.
    private static McpServerTool[] Tools(McpManagementServerSnapshot row, McpSessionServerView? listed, out int omitted)
    {
        omitted = 0;
        var tools = new List<McpServerTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in listed?.Tools ?? [])
        {
            // Every listed name is known, shown or not, so that none is taken below for a name only the policy holds. A name
            // its switch could not send back is counted, never shortened into another one, as is a tool past the limit.
            if (!names.Add(tool.Name) || !ValidTool(tool.Name) || tools.Count >= MaximumTools)
            {
                omitted++;
                continue;
            }

            tools.Add(new(tool.Name, Label(tool.Alias), Label(tool.Title), !row.DisabledTools.Contains(tool.Name, StringComparer.Ordinal), true,
                row.AllowedTools.Count > 0 && !row.AllowedTools.Contains(tool.Name, StringComparer.Ordinal), row.ToolLocks.GetValueOrDefault(tool.Name)));
        }

        var unlisted = 0;
        foreach (var name in row.DisabledTools.Where(ValidTool))
        {
            if (!names.Add(name)) continue;
            if (unlisted++ < MaximumDisabledTools) tools.Add(new(name, null, null, false, false, false, row.ToolLocks.GetValueOrDefault(name)));
            else omitted++;
        }

        return [.. tools];
    }

    // A name or a title a server gave, on one line and bounded.
    private static string? Label(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Select(static character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();
        return text.Length <= MaximumFieldLength ? text : text[..MaximumFieldLength];
    }

    private static McpServerValueName[] Names(IReadOnlyDictionary<string, string> values)
        => values.OrderBy(static value => value.Key, StringComparer.Ordinal)
            .Select(static value => new McpServerValueName(value.Key, !string.IsNullOrEmpty(value.Value))).ToArray();

    // Returns the refusal for a definition the editor cannot save, or null.
    private static string? Validate(McpServerEdit? edit, out McpManagementTransport transport)
    {
        transport = McpManagementTransport.Stdio;
        if (edit is null) return "A server definition is required.";
        if (!ValidKey(edit.Key?.Trim())) return KeyRule;
        if (!TryTransport(edit.Transport, out transport)) return "The transport must be Stdio or Http.";
        if (new[] { edit.Command, edit.WorkingDirectory, edit.Url }.Any(static value => !Text(value, MaximumFieldLength)))
            return "A server field is too long or contains control characters.";
        if (transport == McpManagementTransport.Stdio && string.IsNullOrWhiteSpace(edit.Command)) return "A stdio server requires a command.";
        if (transport == McpManagementTransport.Http && string.IsNullOrWhiteSpace(edit.Url)) return "An HTTP server requires a URL.";
        if (edit.Arguments is { } arguments && (arguments.Count > MaximumArguments || arguments.Any(static value => value is null || !Text(value, MaximumFieldLength))))
            return "The arguments are too many, too long or contain control characters.";
        foreach (var values in new[] { edit.Environment, edit.Headers })
        {
            if (values is null) continue;
            // Environment values may span lines (certificates); header values may not.
            var multiline = ReferenceEquals(values, edit.Environment);
            if (values.Count > MaximumNamedValues || values.Any(value => value is null || !ValidName(value.Name?.Trim()) || !Text(value.Value, MaximumValueLength, multiline)))
                return "An environment variable or header has an invalid name or value.";
            if (values.Select(static value => value.Name!.Trim()).Distinct(StringComparer.Ordinal).Count() != values.Count)
                return "An environment variable or header is listed twice.";
        }

        return null;
    }

    // Resolves submitted name/value pairs; a null value keeps the value stored under that name.
    private static string? Values(IReadOnlyList<McpServerValueEdit>? edits, IReadOnlyDictionary<string, string>? stored, string kind,
        out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var edit in edits ?? [])
        {
            var name = edit.Name!.Trim();
            if (edit.Value is { } value) values[name] = value;
            else if (stored is not null && stored.TryGetValue(name, out var kept)) values[name] = kept;
            else return $"The {kind} '{name}' has no stored value to keep.";
        }

        return null;
    }

    // Replaces each redacted argument the form returned unchanged by the stored argument it was shown for.
    private static string? RestoreArguments(IReadOnlyList<string> submitted, McpManagementServerSnapshot? previous, out IReadOnlyList<string> arguments)
    {
        arguments = submitted;
        if (previous?.EditableArgs is not { } stored || stored.Count != previous.Args.Count) return null;
        var hidden = new List<(string Shown, string Stored)>();
        for (var index = 0; index < stored.Count; index++)
        {
            if (!string.Equals(previous.Args[index], stored[index], StringComparison.Ordinal)) hidden.Add((previous.Args[index], stored[index]));
        }

        if (hidden.Count == 0) return null;
        var placeholders = hidden.Select(static value => value.Shown).ToHashSet(StringComparer.Ordinal);
        var restored = new string[submitted.Count];
        for (var index = 0; index < submitted.Count; index++)
        {
            var match = hidden.FindIndex(value => string.Equals(value.Shown, submitted[index], StringComparison.Ordinal));
            if (match < 0 && placeholders.Contains(submitted[index])) return "An argument still shows a redacted value; enter it again.";
            restored[index] = match < 0 ? submitted[index] : hidden[match].Stored;
            if (match >= 0) hidden.RemoveAt(match);
        }

        arguments = restored;
        return null;
    }

    private const string KeyRule = "A server key uses letters, digits, '-', '_' or '.' (at most 128).";

    // Only opaque configuration identifiers: a URL, path or command used as a key is never listed or written.
    private static bool ValidKey(string? key)
        => key is { Length: > 0 and <= MaximumKeyLength } && key.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private const string ToolRule = "A tool name has no control character and no space around it (at most 128).";

    // A tool is named as its server names it: the name is written to the policy as it is.
    private static bool ValidTool(string? name)
        => name is { Length: > 0 and <= MaximumNameLength } && !char.IsWhiteSpace(name[0]) && !char.IsWhiteSpace(name[^1]) && !name.Any(char.IsControl);

    private static bool ValidName(string? name)
        => name is { Length: > 0 and <= MaximumNameLength } && !name.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character) || character == '=');

    private static bool Text(string? value, int maximum, bool multiline = false)
        => value is null || (value.Length <= maximum && !value.Any(character => char.IsControl(character) && !(multiline && character is '\n' or '\r' or '\t')));

    private static bool TryScope(string? value, out McpManagementScope scope)
    {
        scope = string.Equals(value, "Project", StringComparison.OrdinalIgnoreCase) ? McpManagementScope.Project : McpManagementScope.Global;
        return scope == McpManagementScope.Project || string.Equals(value, "Global", StringComparison.OrdinalIgnoreCase);
    }

    private const string OriginRule = "The source must identify a listed MCP definition.";

    // No origin names a file of CodeAlta.
    private static bool TryOrigin(string? value, out string origin)
    {
        origin = value ?? "CodeAlta";
        return origin is "CodeAlta" or "Common" or "Copilot" or "Vscode"
            || origin.Length < 40 && origin.Split(':') is ["Inherited", var depth, "CodeAlta" or "Common"] && int.TryParse(depth, out var index) && index >= 0;
    }

    private static bool TryTransport(string? value, out McpManagementTransport transport)
    {
        transport = string.Equals(value, "Http", StringComparison.OrdinalIgnoreCase) ? McpManagementTransport.Http : McpManagementTransport.Stdio;
        return transport == McpManagementTransport.Http || string.Equals(value, "Stdio", StringComparison.OrdinalIgnoreCase);
    }

    private static McpServersMutationResponse Invalid(string message) => new("invalid", message);
}

/// <summary>Resolves the optional project of a Settings request through the host's project catalog.</summary>
internal static class SettingsProjectScope
{
    /// <summary>The selected project and its normalized local root, or the status of a refused request.</summary>
    internal readonly record struct Resolution(string Status, string? Root, ProjectDescriptor? Project = null);

    /// <summary>
    /// Returns <c>ok</c> with the project and its root (null for the global scope), or the refusal for a project
    /// that is unknown, archived or whose folder is gone. The frontend only ever names a project id.
    /// </summary>
    internal static Task<Resolution> ResolveAsync(ProjectCatalog projects, string? projectId, CancellationToken cancellationToken)
        => ResolveAsync(projects, projectId, allowArchived: false, cancellationToken);

    /// <summary>Resolves only the status and the normalized local root, for callers that do not read project resources.</summary>
    internal static async Task<(string Status, string? Root)> ResolveRootAsync(ProjectCatalog projects, string? projectId, CancellationToken cancellationToken)
    {
        var project = await ResolveAsync(projects, projectId, cancellationToken).ConfigureAwait(false);
        return (project.Status, project.Root);
    }

    /// <summary>
    /// Resolves like the overload above; with <paramref name="allowArchived"/> an archived project resolves
    /// too, for requests that only read information about it.
    /// </summary>
    internal static async Task<Resolution> ResolveAsync(ProjectCatalog projects, string? projectId, bool allowArchived,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (projectId is null) return new("ok", null);
        if (projectId.Length is 0 or > 256 || projectId.Trim() != projectId || projectId.Any(char.IsControl)) return new("unknown_project", null);
        ProjectDescriptor? project;
        try
        {
            project = await projects.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Shared by the pages of Settings: the page says the project could not be read, the log why.
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn(exception, "The project of a Settings page could not be read.");
            return new("read_failed", null);
        }

        if (project is null || !string.Equals(project.Id, projectId, StringComparison.Ordinal)) return new("unknown_project", null);
        if (project.Archived && !allowArchived) return new("archived_project", null);
        return Path.IsPathFullyQualified(project.ProjectPath) && Directory.Exists(project.ProjectPath)
            ? new("ok", Path.GetFullPath(project.ProjectPath), project)
            : new("project_unavailable", null);
    }
}

/// <summary>A file servers are read from: its scope (<c>Global</c> or <c>Project</c>), whose file it is, its path and whether it exists.</summary>
internal readonly record struct McpConfigFile(string Scope, string Origin, string Path, bool Exists);

internal sealed record McpServersListRequest(string? ExpectedEpoch, string? ProjectId);

/// <summary>
/// The listed definitions; a configuration state is <c>missing</c>, <c>ok</c> or <c>invalid</c> and is the one of
/// a file of CodeAlta. <c>Unsupported</c> names the servers of files of other tools that are left out.
/// </summary>
internal sealed record McpServersListResponse(string Status, string? ProjectId, IReadOnlyList<McpServerEntry> Servers,
    string? GlobalConfigState, string? ProjectConfigState, bool McpEnabled, bool PolicyReadError, int Omitted,
    IReadOnlyList<McpUnsupportedServer> Unsupported);

/// <summary>
/// One definition in one scope; redacted arguments or URL may be sent back unchanged to keep the stored value.
/// <c>Authorized</c> says that tokens of a browser authorization are stored for an HTTP server.
/// <c>Origin</c> identifies the file within its scope (prefixed with Inherited and the depth for a repository file), and
/// <c>Source</c> is the short name of that file, or null for a built-in definition. Only a definition from
/// CodeAlta's file can be changed or removed here. <c>Tools</c> are the tools of a definition in effect, as CodeAlta
/// listed them at <c>ToolsListedAt</c> (null when it never did for the definition as it is now), with the names
/// only <c>disabled_tools</c> holds; <c>ToolsOmitted</c> counts the tools and the names that are left out.
/// </summary>
internal sealed record McpServerEntry(string Key, string Scope, string Transport, string? Command, IReadOnlyList<string> Arguments,
    bool ArgumentsRedacted, string? WorkingDirectory, string? Url, bool UrlRedacted, bool Enabled, bool OverridesGlobal, bool Shadowed,
    IReadOnlyList<McpServerValueName> Environment, IReadOnlyList<McpServerValueName> Headers, IReadOnlyList<string> DisabledTools,
    bool Authorized, DateTimeOffset? AuthorizationExpiresAt, string Origin, string? Source,
    IReadOnlyList<McpServerTool> Tools, DateTimeOffset? ToolsListedAt, int ToolsOmitted, string? InheritedFrom = null, string? DisabledByRepository = null);

/// <summary>
/// One tool of a server. <c>Listed</c>: CodeAlta last listed it, and <c>Alias</c> is the name a session calls it by; a
/// name that only <c>disabled_tools</c> holds is not listed and has no alias. <c>Enabled</c>: <c>disabled_tools</c>
/// does not name it. <c>Excluded</c>: <c>allowed_tools</c> leaves it out, which the page does not change.
/// </summary>
internal sealed record McpServerTool(string Name, string? Alias, string? Title, bool Enabled, bool Listed, bool Excluded, string? DisabledByRepository = null);

/// <summary>
/// A server of a file of another tool that is left out. <c>Reason</c> is <c>input_variable</c>,
/// <c>unknown_variable</c>, <c>environment_file</c> or <c>invalid</c>.
/// </summary>
internal sealed record McpUnsupportedServer(string Key, string Scope, string Origin, string Source, string Reason, string? InheritedFrom = null);
internal sealed record McpServerValueName(string Name, bool HasValue);

/// <summary>An environment variable or header to save; a null value keeps the stored value.</summary>
internal sealed record McpServerValueEdit(string? Name, string? Value);
internal sealed record McpServerEdit(string? Key, string? Transport, string? Command, IReadOnlyList<string>? Arguments,
    string? WorkingDirectory, string? Url, IReadOnlyList<McpServerValueEdit>? Environment, IReadOnlyList<McpServerValueEdit>? Headers, bool Enabled);

/// <summary>
/// Saves a definition to the file of CodeAlta of <c>Scope</c>. An original in a file of another tool
/// (<c>OriginalOrigin</c>) is left where it is: the saved definition comes first.
/// </summary>
internal sealed record McpServersSaveRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? OriginalKey,
    string? OriginalScope, McpServerEdit? Server, string? OriginalOrigin = null);
internal sealed record McpServersRemoveRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Key, string? Origin = null);
internal sealed record McpServersSetEnabledRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Key, bool Enabled, string? Origin = null);
internal sealed record McpServersSetToolEnabledRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Key, string? Tool, bool Enabled, string? Origin = null);
internal sealed record McpServersMutationResponse(string Status, string? Message);

/// <summary>Names one server for an authorization, a sign-out or a test.</summary>
internal sealed record McpServerLoginRequest(string? ExpectedEpoch, string? ProjectId, string? Scope, string? Key, string? Origin = null);

/// <summary>
/// The outcome of a test: <c>ok</c> with the number of tools the server listed, or a code (<c>test_failed</c>,
/// <c>timeout</c>, <c>unsupported</c>, <c>canceled</c>, <c>busy</c>, <c>shadowed</c> and the ones of a refused
/// request) with, as detail, the MCP plugin's redacted explanation or an exception type name.
/// </summary>
internal sealed record McpServerTestResponse(string Status, int Tools, string? Detail);

/// <summary>
/// One authorization event. <c>prompt</c> carries the address to open in a browser and when the host stops
/// waiting for the browser (<c>ExpiresAt</c>); <c>completed</c> the number of tools the server listed; <c>failed</c>
/// a code and, as detail, the MCP plugin's redacted explanation or an exception type name.
/// </summary>
internal sealed record McpServerLoginEvent(string Kind, string? Url, int Tools, string? Detail, string? Code, DateTimeOffset? ExpiresAt = null);
internal sealed record McpServerLogoutResponse(string Status, bool Removed);

/// <summary>
/// The secrets of the host for the servers a test or an authorization starts, as the sessions have them.
/// </summary>
/// <param name="Issued">Told each value of a secret given to a server, before the server gets it: the masking of the host.</param>
/// <param name="Bound">The secrets kept in vaults the host holds, and its confirmations of the secrets that ask before use.</param>
/// <param name="Mask">Masks, in a text shown to the user, the secrets the host gave out.</param>
internal sealed record McpHostSecrets(Action<string>? Issued, CodeAlta.Agent.Runtime.IBoundSecretSource? Bound, Func<string?, string?>? Mask);

/// <summary>The browser authorization of one server: tests supply a literal one.</summary>
/// <param name="key">The server key.</param>
/// <param name="paths">The configuration and token paths.</param>
/// <param name="report">Receives the plugin's redacted progress messages.</param>
/// <param name="prompt">Receives the address to open and when the authorization stops waiting for the browser.</param>
/// <param name="cancellationToken">Cancels the authorization.</param>
internal delegate Task<McpManagementServerTestResult> McpServerLogin(string key, McpManagementRequest paths, Action<string> report,
    Action<McpOAuthBrowserPrompt> prompt, CancellationToken cancellationToken);

/// <summary>The test of one server, which connects to it and lists its tools: tests supply a literal one.</summary>
/// <param name="key">The server key.</param>
/// <param name="paths">The configuration and token paths.</param>
/// <param name="cancellationToken">Cancels the test.</param>
internal delegate Task<McpManagementServerTestResult> McpServerTest(string key, McpManagementRequest paths, CancellationToken cancellationToken);
