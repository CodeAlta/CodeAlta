using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Hosting;

/// <summary>Where the reading of the managed settings of the Copilot providers stands, for the page of a provider.</summary>
/// <param name="State">
/// <c>none</c> (no Copilot provider, nothing is downloaded), <c>installing</c> (the runtime is being downloaded),
/// <c>reading</c>, <c>ready</c> or <c>failed</c>.
/// </param>
/// <param name="Message">What it does or what failed, as a sentence; null when there is nothing to say.</param>
/// <param name="Received">The bytes of the runtime downloaded so far, while it is installed.</param>
/// <param name="Total">The bytes of the runtime, while it is installed.</param>
/// <param name="ReadAt">When the settings were read last; null when they never were.</param>
public sealed record CopilotManagedPolicyStatus(string State, string? Message = null, long? Received = null, long? Total = null, DateTimeOffset? ReadAt = null)
{
    /// <summary>Gets the per-provider results of this reading, including policies that impose no restrictions.</summary>
    public IReadOnlyList<CopilotPolicySnapshot> Snapshots { get; init; } = [];

    /// <summary>Gets the status of a host without a Copilot provider.</summary>
    public static CopilotManagedPolicyStatus None { get; } = new("none");
}

/// <summary>
/// Reads the enterprise managed settings that apply to the GitHub accounts of the Copilot providers of this computer,
/// and gives each its policy (<see cref="ManagedPolicyState"/>), which then applies to every session whatever its
/// provider. The Copilot runtime is downloaded the first time a Copilot provider exists, never before; the settings are
/// read again about every hour, when the providers change, and on <see cref="RefreshAsync"/>. The last policy of each
/// provider is kept on disk and applies from the next start, offline included, until a newer one replaces it.
/// </summary>
public sealed class CopilotManagedPolicySource : IAsyncDisposable
{
    /// <summary>The source the policies name, for people.</summary>
    public const string SourceName = "GitHub Copilot";

    /// <summary>How often the settings are read again.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    private const string KeyPrefix = "copilot:";
    private const string UnverifiedConfiguration = KeyPrefix + ":configuration";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMinutes(2);

    private readonly ManagedPolicyState _state;
    private readonly string _globalRoot;
    private readonly Func<IReadOnlyList<CodeAltaProviderDocument>> _providers;
    private readonly CopilotRuntimeInstaller _installer;
    private readonly Func<string, string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<CopilotManagedSettings>>> _read;
    private readonly TimeProvider _time;
    private readonly bool _keeps = true;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _statusGate = new();
    private readonly HashSet<Account> _freshThisStart = [];
    private CopilotManagedPolicyStatus _status = CopilotManagedPolicyStatus.None;
    private Task? _loop;
    private TaskCompletionSource _soon = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Initializes a new instance of the <see cref="CopilotManagedPolicySource"/> class, on the network.</summary>
    /// <param name="state">The policies of the host, where each provider's goes.</param>
    /// <param name="globalRoot">The global root of CodeAlta (<c>~/.alta</c>), which holds the sign-ins and the cache.</param>
    /// <param name="providers">Gives the providers configured now.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public CopilotManagedPolicySource(ManagedPolicyState state, string globalRoot, Func<IReadOnlyList<CodeAltaProviderDocument>> providers)
        : this(state, globalRoot, providers, preview: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CopilotManagedPolicySource"/> class, on the network, that takes a
    /// document of managed settings as the policy of the organization of every account: the check of the developer
    /// instance, without an enterprise (<see cref="CopilotManagedSettingsReader(string, string, string?)"/>).
    /// </summary>
    /// <param name="state">The policies of the host.</param>
    /// <param name="globalRoot">The global root of CodeAlta.</param>
    /// <param name="providers">Gives the providers configured now.</param>
    /// <param name="preview">The <c>managed-settings.json</c>; null to read the policies of the accounts.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public CopilotManagedPolicySource(ManagedPolicyState state, string globalRoot, Func<IReadOnlyList<CodeAltaProviderDocument>> providers, string? preview)
        : this(state, globalRoot, providers, new CopilotRuntimeInstaller(Path.Combine(globalRoot, "cache", "copilot-runtime")),
            (executable, home, host, tokens, cancellationToken) => new CopilotManagedSettingsReader(executable, home, preview).ReadAsync(host, tokens, cancellationToken), TimeProvider.System)
    {
        // What a check reads is not the policy of the accounts: the next start, of any instance, must not apply it.
        _keeps = string.IsNullOrWhiteSpace(preview);
    }

    /// <summary>Initializes a new instance of the <see cref="CopilotManagedPolicySource"/> class, for tests.</summary>
    /// <param name="state">The policies of the host.</param>
    /// <param name="globalRoot">The global root of CodeAlta.</param>
    /// <param name="providers">Gives the providers configured now.</param>
    /// <param name="installer">Downloads the runtime.</param>
    /// <param name="read">Reads settings for github.com only: the runtime entry point, its home, and the tokens.</param>
    /// <param name="time">The clock.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public CopilotManagedPolicySource(ManagedPolicyState state, string globalRoot, Func<IReadOnlyList<CodeAltaProviderDocument>> providers,
        CopilotRuntimeInstaller installer, Func<string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<CopilotManagedSettings>>> read, TimeProvider time)
        : this(state, globalRoot, providers, installer, (exe, home, host, tokens, ct) =>
            host == CopilotDirectAuthUtilities.PublicHost ? read(exe, home, tokens, ct)
            : throw new InvalidOperationException("This policy reader only supports github.com."), time)
    {
        ArgumentNullException.ThrowIfNull(read);
    }

    internal CopilotManagedPolicySource(ManagedPolicyState state, string globalRoot, Func<IReadOnlyList<CodeAltaProviderDocument>> providers,
        CopilotRuntimeInstaller installer, Func<string, string, string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<CopilotManagedSettings>>> read, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(globalRoot);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(time);
        _state = state;
        _globalRoot = Path.GetFullPath(globalRoot);
        _providers = providers;
        _installer = installer;
        _read = read;
        _time = time;
    }

    /// <summary>
    /// Starts the source of a host: the Copilot providers of its configuration, read again at each reading, a moment after
    /// the start so that the start-up does not wait for it.
    /// </summary>
    /// <param name="state">The policies of the host (<c>SessionRuntimeService.ManagedPolicies</c>).</param>
    /// <param name="globalRoot">The global root of CodeAlta.</param>
    /// <param name="store">The configuration store of that root.</param>
    /// <returns>The started source, which the host disposes.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public static CopilotManagedPolicySource Start(ManagedPolicyState state, string globalRoot, CodeAltaConfigStore store)
        => Start(state, globalRoot, store, preview: null);

    /// <summary>Starts the source of a host that stays off the network: the kept policies apply, nothing is read.</summary>
    /// <param name="state">The policies of the host.</param>
    /// <param name="globalRoot">The global root of CodeAlta.</param>
    /// <param name="store">The configuration store of that root.</param>
    /// <returns>The started source, which the host disposes.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public static CopilotManagedPolicySource StartOffline(ManagedPolicyState state, string globalRoot, CodeAltaConfigStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var source = new CopilotManagedPolicySource(state, globalRoot, () => ConfiguredProviders(store));
        source.StartWithoutReading();
        return source;
    }

    /// <summary>Starts the source of a host that takes a document of managed settings as the policy of every account.</summary>
    /// <param name="state">The policies of the host.</param>
    /// <param name="globalRoot">The global root of CodeAlta.</param>
    /// <param name="store">The configuration store of that root.</param>
    /// <param name="preview">The <c>managed-settings.json</c>; null to read the policies of the accounts.</param>
    /// <returns>The started source, which the host disposes.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is blank.</exception>
    public static CopilotManagedPolicySource Start(ManagedPolicyState state, string globalRoot, CodeAltaConfigStore store, string? preview)
    {
        ArgumentNullException.ThrowIfNull(store);
        var source = new CopilotManagedPolicySource(state, globalRoot, () => ConfiguredProviders(store), preview);
        source.Start(TimeSpan.FromSeconds(5));
        return source;
    }

    /// <summary>Raised when <see cref="Status"/> changed.</summary>
    public event Action<CopilotManagedPolicyStatus>? StatusChanged;

    /// <summary>Gets where the reading stands.</summary>
    public CopilotManagedPolicyStatus Status
    {
        get
        {
            lock (_statusGate) return _status;
        }
    }

    /// <summary>
    /// Applies the policies kept from the last start, then reads the settings in the background: after
    /// <paramref name="firstDelay"/>, then every <see cref="RefreshInterval"/> and after each <see cref="RefreshSoon"/>.
    /// </summary>
    /// <param name="firstDelay">How long after the start the first reading begins, off the start-up of the host.</param>
    /// <exception cref="InvalidOperationException">It was started already.</exception>
    public void Start(TimeSpan firstDelay)
    {
        if (_loop is not null) throw new InvalidOperationException("The source of the Copilot policies was started already.");
        ApplyKept();
        _loop = Task.Run(() => LoopAsync(firstDelay, _stop.Token));
    }

    /// <summary>
    /// Applies the policies kept from the last start and reads nothing, for a host that stays off the network: they
    /// hold, a policy that must be read again at each start included, which then lets no session send.
    /// </summary>
    /// <exception cref="InvalidOperationException">It was started already.</exception>
    public void StartWithoutReading()
    {
        if (_loop is not null) throw new InvalidOperationException("The source of the Copilot policies was started already.");
        ApplyKept();
        _loop = Task.CompletedTask;
    }

    /// <summary>Asks for a reading soon, as when a provider was added, signed in or removed.</summary>
    public void RefreshSoon() => Volatile.Read(ref _soon).TrySetResult();

    /// <summary>Reads the settings now, one reading at a time.</summary>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The status once it ended; a failure is in it, not thrown.</returns>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public async Task<CopilotManagedPolicyStatus> RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SetStatus(Status with { State = "failed", Message = Describe(exception), Received = null, Total = null, Snapshots = [] });
            MarkMissingFresh();
        }
        finally
        {
            _gate.Release();
        }

        return Status;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped with the host.
            }
        }

        _installer.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// Maps the settings of a provider's account to the policy CodeAlta enforces.
    /// </summary>
    /// <param name="settings">The settings the runtime resolved.</param>
    /// <param name="account">The provider, for people.</param>
    /// <param name="readAt">When they were read.</param>
    /// <returns>The policy; empty when the settings ask nothing CodeAlta enforces.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    public static ManagedPolicy Map(CopilotManagedSettings settings, string? account, DateTimeOffset readAt)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var policy = new ManagedPolicy
        {
            Source = SourceName,
            Account = account,
            BypassPermissionsDisabled = settings.BypassPermissionsDisabled,
            AssistedPermissionsDisabled = settings.AssistedPermissionsDisabled,
            DefaultPermissionMode = settings.DefaultMode switch
            {
                "assisted" when !settings.AssistedPermissionsDisabled => "assisted",
                "manual" or "assisted" => "default",
                "allow-all" when !settings.BypassPermissionsDisabled => "bypassPermissions",
                _ => null,
            },
            SandboxRequired = settings.SandboxEnabled,
            SandboxUnavailableBlocks = settings.SandboxEnabled && settings.SandboxFailIfUnavailable,
            RunOutsideSandboxDisallowed = !settings.SandboxBypassAllowed,
            SupportUrl = settings.SupportUrl,
            ManagedKeys = settings.ManagedKeys,
            ReadAt = readAt,
        };
        return policy.IsEmpty ? ManagedPolicy.None : policy;
    }

    private async Task LoopAsync(TimeSpan firstDelay, CancellationToken cancellationToken)
    {
        var wait = firstDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            var soon = Volatile.Read(ref _soon);
            await Task.WhenAny(Task.Delay(wait, _time, cancellationToken), soon.Task).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (soon.Task.IsCompleted) Interlocked.CompareExchange(ref _soon, new(TaskCreationOptions.RunContinuationsAsynchronously), soon);
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            wait = RefreshInterval;
        }
    }

    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        var providers = _providers().Where(IsCopilot).ToArray();
        var accounts = providers.Select(provider => (Provider: provider, Host: CopilotDirectAuthUtilities.TryNormalizeGitHubHost(provider.GitHubEnterpriseUrl))).ToArray();
        var configured = accounts.Where(a => a.Host is not null).Select(a => new Account(a.Provider.ProviderKey, a.Host!)).ToHashSet();
        var active = configured.Select(a => a.StateKey).ToHashSet(StringComparer.Ordinal);
        // On recovery, reinstate only matching policies before lifting the startup block.
        if (_state.Policies.ContainsKey(UnverifiedConfiguration)) ApplyKept(configured);
        foreach (var key in _state.Policies.Keys.Where(key => key.StartsWith(KeyPrefix, StringComparison.Ordinal) && !active.Contains(key))) _state.Remove(key);
        lock (_freshThisStart) _freshThisStart.IntersectWith(configured);
        ForgetRemoved(providers);

        if (providers.Length == 0)
        {
            SetStatus(CopilotManagedPolicyStatus.None);
            return;
        }

        var installation = await _installer.EnsureInstalledAsync(new Progress(this), cancellationToken).ConfigureAwait(false);
        SetStatus(Status with { State = "reading", Message = "Reading the policy of your organization…", Received = null, Total = null });
        var snapshots = new List<CopilotPolicySnapshot>();
        var diagnostics = new List<string>();
        var failed = false;
        foreach (var group in accounts.GroupBy(a => a.Host))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Key is not { } host)
            {
                failed = true;
                diagnostics.Add("A Copilot provider has an invalid GitHub origin.");
                continue;
            }
            try
            {
                // A failed connection or a timeout on one host must not prevent a refresh on another.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ReadTimeout);
                failed |= !await ReadHostAsync(installation.Executable, host, group.Select(a => a.Provider), diagnostics, snapshots, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failed = true;
                diagnostics.Add($"{host}: {Describe(ex)}");
            }
        }
        SetStatus(new CopilotManagedPolicyStatus(failed ? "failed" : "ready",
            diagnostics.Count == 0 ? null : string.Join(" ", diagnostics.Distinct(StringComparer.Ordinal)), ReadAt: _time.GetUtcNow()) { Snapshots = snapshots });
    }

    private async Task<bool> ReadHostAsync(string executable, string host, IEnumerable<CodeAltaProviderDocument> providers,
        List<string> diagnostics, List<CopilotPolicySnapshot> snapshots, CancellationToken cancellationToken)
    {
        var signedIn = new List<(Account Account, string Token)>();
        var device = new List<(Account Account, bool Unavailable)>();
        var success = true;
        foreach (var provider in providers)
        {
            var account = new Account(provider.ProviderKey, host);
            try
            {
                var token = await ConfiguredCopilotAccount.PolicyTokenAsync(provider, host, _globalRoot, cancellationToken).ConfigureAwait(false);
                if (token is not null) signedIn.Add((account, token));
                else device.Add((account, false));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                diagnostics.Add($"The GitHub sign-in for {provider.ProviderKey} on {host} could not be read. Check the credential and its host.");
                device.Add((account, true));
                success = false;
            }
        }

        var home = Path.Combine(_installer.Root, "home");
        if (signedIn.Count != 0)
        {
            var settings = await _read(executable, home, host, [.. signedIn.Select(item => item.Token)], cancellationToken).ConfigureAwait(false);
            if (settings.Count != signedIn.Count) throw new InvalidDataException("The Copilot runtime returned an unexpected number of account policies.");
            for (var i = 0; i < settings.Count; i++) ApplyResult(signedIn[i].Account, settings[i]);
        }
        if (device.Count != 0)
        {
            var settings = await _read(executable, home, host, [], cancellationToken).ConfigureAwait(false);
            if (settings.Count != 1) throw new InvalidDataException("The Copilot runtime did not return the computer policy.");
            foreach (var (account, unavailable) in device)
                ApplyResult(account, unavailable ? settings[0] with { FailClosed = true } : settings[0]);
        }
        return success;

        void ApplyResult(Account account, CopilotManagedSettings result)
        {
            diagnostics.AddRange(result.Diagnostics);
            success &= !result.FailClosed;
            var now = _time.GetUtcNow();
            var policy = Map(result, account.ProviderKey, now);
            Apply(account, result, policy);
            snapshots.Add(CopilotPolicySnapshot.Create(account.ProviderKey, account.Host, result, policy, now));
        }
    }

    private void Apply(Account account, CopilotManagedSettings settings, ManagedPolicy policy)
    {
        if (settings.FailClosed)
        {
            // An undetermined reading can only narrow what is in force. It is not a fresh policy.
            var held = _state.Policies.GetValueOrDefault(account.StateKey) ?? ManagedPolicy.None;
            _state.Set(account.StateKey, ManagedPolicy.Combine([held, policy]));
            return;
        }

        lock (_freshThisStart) _freshThisStart.Add(account);
        _state.Set(account.StateKey, policy);
        Keep(account, policy, settings.ForceRemoteSettingsRefresh);
    }

    internal static IReadOnlyList<CodeAltaProviderDocument> ConfiguredProviders(CodeAltaConfigStore store)
    {
        var providers = store.LoadGlobalProviderDefinitions(includeDisabled: true).Where(IsCopilot).ToList();
        foreach (var section in store.LoadGlobalExternalProviders().Where(static section => section.ProviderType == "copilot-sdk"))
        {
            providers.Add(ConfiguredCopilotAccount.DescribeSdk(section));
        }
        return providers;
    }

    private static bool IsCopilot(CodeAltaProviderDocument provider)
        => provider.ProviderType is "copilot" or "copilot-sdk" && !string.IsNullOrWhiteSpace(provider.ProviderKey);

    // The policies of the last start apply until a reading replaces them; one whose source requires a reading at each
    // start keeps sessions from sending until it is read again.
    private void ApplyKept()
    {
        if (!Directory.Exists(KeptFolder)) return;
        var configured = ConfiguredKeys();
        if (configured is not null) ApplyKept(configured);
        else if (Directory.EnumerateFiles(KeptFolder, "*.json").Any())
        {
            // Without configuration, none of the kept origins is verified. Block rather than applying
            // an unknown account's settings (its default permission mode could be less restrictive).
            _state.Set(UnverifiedConfiguration, new ManagedPolicy { Source = SourceName, FreshPolicyMissing = true });
        }
    }

    private void ApplyKept(HashSet<Account> configured)
    {
        if (!Directory.Exists(KeptFolder)) return;
        foreach (var path in Directory.EnumerateFiles(KeptFolder, "*.json"))
        {
            // The policy of a provider removed since is not applied again.
            if (ReadKept(path, configured) is not { } kept) continue;
            _state.Set(kept.Account.StateKey, kept.ForceRefresh ? kept.Policy with { FreshPolicyMissing = true } : kept.Policy);
        }
    }

    // After a failed reading, the policies that require a reading at each start and were not read since keep blocking.
    private void MarkMissingFresh()
    {
        var folder = KeptFolder;
        if (!Directory.Exists(folder)) return;
        var configured = ConfiguredKeys();
        if (configured is null) return; // Keep the state already in force; the cached origins cannot be verified.
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (ReadKept(path, configured) is not { ForceRefresh: true } kept) continue;
            lock (_freshThisStart)
            {
                if (_freshThisStart.Contains(kept.Account)) continue;
            }

            _state.Set(kept.Account.StateKey, kept.Policy with { FreshPolicyMissing = true });
        }
    }

    private string KeptFolder => Path.Combine(_globalRoot, "auth", "copilot-policy");

    // The accounts configured now; null when the configuration cannot be read.
    private HashSet<Account>? ConfiguredKeys()
    {
        try
        {
            return _providers().Where(IsCopilot)
                .Select(provider => CopilotDirectAuthUtilities.TryNormalizeGitHubHost(provider.GitHubEnterpriseUrl) is { } host
                    ? new Account(provider.ProviderKey, host) : null).OfType<Account>().ToHashSet();
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The kept policies of the providers that are no longer configured are removed.
    private void ForgetRemoved(IReadOnlyCollection<CodeAltaProviderDocument> providers)
    {
        if (!_keeps || !Directory.Exists(KeptFolder)) return;
        var configured = providers.Select(static provider => FileName(provider.ProviderKey)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(KeptFolder, "*.json"))
        {
            if (configured.Contains(Path.GetFileName(path))) continue;
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Held by the other instance for a moment: the next reading removes it.
            }
        }
    }

    private void Keep(Account account, ManagedPolicy policy, bool forceRefresh)
    {
        if (!_keeps) return;
        var path = Path.Combine(KeptFolder, FileName(account.ProviderKey));
        if (policy.IsEmpty && !forceRefresh)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Read by the other instance for a moment: the next reading removes it.
            }

            return;
        }

        Directory.CreateDirectory(KeptFolder);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("provider", account.ProviderKey);
            writer.WriteString("githubHost", account.Host);
            writer.WriteBoolean("forceRemoteSettingsRefresh", forceRefresh);
            writer.WriteBoolean("bypassPermissionsDisabled", policy.BypassPermissionsDisabled);
            writer.WriteBoolean("assistedPermissionsDisabled", policy.AssistedPermissionsDisabled);
            if (policy.DefaultPermissionMode is { } mode) writer.WriteString("defaultPermissionMode", mode);
            writer.WriteBoolean("sandboxRequired", policy.SandboxRequired);
            writer.WriteBoolean("sandboxUnavailableBlocks", policy.SandboxUnavailableBlocks);
            writer.WriteBoolean("runOutsideSandboxDisallowed", policy.RunOutsideSandboxDisallowed);
            if (policy.SupportUrl is { } url) writer.WriteString("supportUrl", url);
            writer.WriteStartArray("managedKeys");
            foreach (var key in policy.ManagedKeys) writer.WriteStringValue(key);
            writer.WriteEndArray();
            if (policy.ReadAt is { } at) writer.WriteString("readAt", at);
            writer.WriteEndObject();
        }

        // The other instance of CodeAlta reads and writes the same files: each is replaced whole, and read with sharing.
        SafeFile.WriteAllBytes(path, stream.ToArray());
    }

    private sealed record Account(string ProviderKey, string Host)
    {
        public string StateKey => $"{KeyPrefix}{Host}:{ProviderKey}";
    }

    private sealed record Kept(Account Account, bool ForceRefresh, ManagedPolicy Policy);

    private static Kept? ReadKept(string path, HashSet<Account> configured)
    {
        try
        {
            if (SafeFile.ReadAllBytes(path) is not { } bytes) return null;
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            string? String(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            bool Bool(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
            if (Text(String("provider")) is not { } provider) return null;
            if (Text(String("githubHost")) is not { } host)
            {
                // Before origin binding, even a public account's reader could inherit an ambient host.
                // Do not replay that policy or lift it silently while offline: require one fresh reading.
                var legacy = configured.FirstOrDefault(a => a.ProviderKey == provider);
                return legacy is null ? null : new Kept(legacy, true, new ManagedPolicy { Source = SourceName, Account = provider });
            }
            var account = new Account(provider, host);
            if (!configured.Contains(account)) return null;
            return new Kept(account, Bool("forceRemoteSettingsRefresh"), new ManagedPolicy
            {
                Source = SourceName,
                Account = provider,
                BypassPermissionsDisabled = Bool("bypassPermissionsDisabled"),
                AssistedPermissionsDisabled = Bool("assistedPermissionsDisabled"),
                DefaultPermissionMode = Text(String("defaultPermissionMode")),
                SandboxRequired = Bool("sandboxRequired"),
                SandboxUnavailableBlocks = Bool("sandboxUnavailableBlocks"),
                RunOutsideSandboxDisallowed = Bool("runOutsideSandboxDisallowed"),
                SupportUrl = Text(String("supportUrl")),
                ManagedKeys = root.TryGetProperty("managedKeys", out var keys) && keys.ValueKind == JsonValueKind.Array
                    ? [.. keys.EnumerateArray().Where(static key => key.ValueKind == JsonValueKind.String).Select(static key => key.GetString()!)]
                    : [],
                ReadAt = root.TryGetProperty("readAt", out var at) && at.TryGetDateTimeOffset(out var read) ? read : null,
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // A provider key may hold characters a file name cannot: they become '_'.
    private static string FileName(string providerKey)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(providerKey.Length + 5);
        foreach (var character in providerKey) builder.Append(Array.IndexOf(invalid, character) >= 0 ? '_' : character);
        return builder.Append(".json").ToString();
    }

    private void SetStatus(CopilotManagedPolicyStatus status)
    {
        lock (_statusGate)
        {
            if (_status == status) return;
            _status = status;
        }

        StatusChanged?.Invoke(status);
    }

    private static string Describe(Exception exception)
        => exception switch
        {
            CopilotRuntimeInstallException install => install.Message,
            OperationCanceledException => "The Copilot runtime did not answer in time.",
            _ => $"The policy of your organization could not be read: {exception.Message}",
        };

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class Progress(CopilotManagedPolicySource source) : IProgress<CopilotRuntimeInstallProgress>
    {
        public void Report(CopilotRuntimeInstallProgress value)
            => source.SetStatus(source.Status with { State = "installing", Message = value.Message, Received = value.Received, Total = value.Total });
    }
}
