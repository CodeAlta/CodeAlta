using System.Globalization;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.OpenAI.Codex;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;
using CodeAlta.CodexAppServer;

namespace CodeAlta.Hosting;

/// <summary>
/// Reads the usage of the subscription behind a configured provider, for a frontend that does not name the provider
/// packages: the windows of a ChatGPT plan for Codex, the quotas of GitHub Copilot, the limits of a Claude plan for
/// Claude Code, the windows of a Google AI plan for Antigravity. Each provider is asked in its own way, and none of
/// them is sent a model turn.
/// </summary>
public static class ConfiguredProviderUsage
{
    /// <summary>Gets whether a provider type is a subscription whose usage can be read.</summary>
    /// <param name="providerType">The provider type of a definition.</param>
    /// <returns>
    /// True for Codex, Codex CLI, Copilot, Copilot SDK and Claude Code, and for an ACP agent, of which only the Antigravity CLI is
    /// described as a definition (<see cref="DescribePluginProvider"/>).
    /// </returns>
    public static bool Supports(string? providerType) => providerType is "codex" or "codex-cli" or "copilot" or "copilot-sdk" or "claude-code" or AcpType;

    private const string AcpType = "acp";

    /// <summary>
    /// Describes a provider of a type of a built-in plugin whose usage can be read as a definition, from the settings
    /// of its section: Codex CLI, Copilot SDK, or an ACP agent that runs the Antigravity CLI
    /// (<c>acp</c> with <c>agy acp</c>); null for any other provider of a plugin.
    /// </summary>
    /// <param name="provider">The section of the provider.</param>
    /// <returns>The definition, or <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is null.</exception>
    public static CodeAltaProviderDocument? DescribePluginProvider(CodeAltaExternalProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.ProviderType == "copilot-sdk") return ConfiguredCopilotAccount.DescribeSdk(provider);
        string? Value(string name) => provider.Values.TryGetValue(name, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        if (string.Equals(provider.ProviderType, AcpType, StringComparison.Ordinal))
        {
            var arguments = provider.Values.TryGetValue("arguments", out var list) && list is System.Collections.IEnumerable items and not string
                ? items.OfType<string>().ToList()
                : [];
            return Value("command") is { } agent && AntigravityCli.IsAcpServer(agent, arguments)
                ? new CodeAltaProviderDocument
                {
                    ProviderKey = provider.ProviderKey,
                    ProviderType = provider.ProviderType,
                    Enabled = provider.Values.TryGetValue("enabled", out var on) && on is bool value ? value : null,
                    Command = agent,
                    Arguments = arguments,
                    ConfigDir = Value("data_dir"),
                    Env = ReadEnvironment(provider),
                }
                : null;
        }

        if (!string.Equals(provider.ProviderType, "codex-cli", StringComparison.Ordinal))
        {
            return null;
        }

        return new CodeAltaProviderDocument
        {
            ProviderKey = provider.ProviderKey,
            ProviderType = provider.ProviderType,
            Enabled = provider.Values.TryGetValue("enabled", out var enabled) && enabled is bool flag ? flag : null,
            Command = Value("command"),
            CodexHome = Value("codex_home"),
        };
    }

    /// <summary>Gets the cache folder shared by the pinned Codex app-server.</summary>
    internal static string GetCodexCliCacheRoot(string stateRootPath)
        => Path.Combine(stateRootPath, "cache", "codex-cli");

    /// <summary>Asks the provider of a definition for the usage of its subscription.</summary>
    /// <param name="definition">The type-completed provider definition.</param>
    /// <param name="stateRootPath">The global state root that holds provider credentials.</param>
    /// <param name="httpClient">The client that sends the requests of the providers that are asked over HTTP.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>
    /// The usage, or why there is none: no account signed in, or an account that gives no usage. Codex, Claude Code
    /// and Antigravity are read by asking their own CLI; when <c>codex</c> is not on the machine, Codex downloads
    /// the pinned <c>codex-app-server</c> into the cache automatically. For Codex it must be signed in with the same
    /// account as CodeAlta, whose own sign-in is not given the usage of the plan.
    /// </returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">The root is blank, or the provider type is not one whose usage can be read.</exception>
    /// <exception cref="IOException">Provider state cannot be read.</exception>
    /// <exception cref="HttpRequestException">A provider could not be reached or answered with an error.</exception>
    /// <exception cref="System.Text.Json.JsonException">A provider answered with something else than its usage.</exception>
    /// <exception cref="InvalidOperationException">The CLI of Codex, of Claude Code or of Antigravity did not answer, or the pinned Codex app-server could not be installed.</exception>
    /// <exception cref="OperationCanceledException">The reading was canceled.</exception>
    public static Task<AgentSubscriptionUsageReading> ReadAsync(
        CodeAltaProviderDocument definition, string stateRootPath, HttpClient httpClient, CancellationToken cancellationToken)
        => ReadAsync(definition, stateRootPath, httpClient, secretIssued: null, boundSecrets: null, cancellationToken);

    /// <summary>Asks the provider of a definition for the usage of its subscription, resolving vault secrets when provided.</summary>
    public static Task<AgentSubscriptionUsageReading> ReadAsync(
        CodeAltaProviderDocument definition,
        string stateRootPath,
        HttpClient httpClient,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        CancellationToken cancellationToken)
        => ReadAsync(
            definition,
            stateRootPath,
            httpClient,
            secretIssued,
            boundSecrets,
            codexInstaller: null,
            resolveCodexCliOnPath: null,
            readCodexUsage: null,
            cancellationToken);

    internal static async Task<AgentSubscriptionUsageReading> ReadAsync(
        CodeAltaProviderDocument definition,
        string stateRootPath,
        HttpClient httpClient,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        CodexAppServerInstaller? codexInstaller,
        Func<string?>? resolveCodexCliOnPath,
        Func<string?, string?, CancellationToken, string?, Task<AgentSubscriptionUsageReading>>? readCodexUsage,
        CancellationToken cancellationToken)
        => (await ReadWithSourceAsync(
            definition,
            stateRootPath,
            httpClient,
            secretIssued,
            boundSecrets,
            codexCliProviders: null,
            codexInstaller,
            resolveCodexCliOnPath,
            readCodexUsage,
            directoryExists: null,
            cancellationToken).ConfigureAwait(false)).Reading;

    internal static async Task<ConfiguredProviderUsageResult> ReadWithSourceAsync(
        CodeAltaProviderDocument definition,
        string stateRootPath,
        HttpClient httpClient,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        IReadOnlyList<CodeAltaProviderDocument>? codexCliProviders,
        CodexAppServerInstaller? codexInstaller,
        Func<string?>? resolveCodexCliOnPath,
        Func<string?, string?, CancellationToken, string?, Task<AgentSubscriptionUsageReading>>? readCodexUsage,
        Func<string, bool>? directoryExists,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        ArgumentNullException.ThrowIfNull(httpClient);
        var secrets = secretIssued is null && boundSecrets is null ? null : new ProviderSecretAccess(secretIssued, boundSecrets);
        var readCodex = readCodexUsage ?? CodexAccountUsage.ReadAsync;
        switch (definition.ProviderType)
        {
            case "codex":
                return await ReadDirectCodexAsync(
                    definition,
                    stateRootPath,
                    codexCliProviders,
                    codexInstaller,
                    resolveCodexCliOnPath ?? ResolveCodexCliOnPath,
                    readCodex,
                    directoryExists ?? Directory.Exists,
                    cancellationToken).ConfigureAwait(false);
            case "codex-cli":
                // The app-server of the provider, in its own CODEX_HOME: the pinned one CodeAlta downloaded, else the
                // command its settings name. Its sign-in is the one of that home, so any account of it is shown.
                var command = ResolveCodexCliCommand(definition, stateRootPath, codexInstaller);
                return new(command is null
                    ? AgentSubscriptionUsageReading.NoTool
                    : await readCodex(null, CodexAppServerHome.Resolve(Text(definition.CodexHome), stateRootPath, definition.ProviderKey), cancellationToken, command)
                        .ConfigureAwait(false));
            case "copilot":
            case "copilot-sdk":
                var domain = CopilotDirectAuthUtilities.NormalizeGitHubHost(definition.GitHubEnterpriseUrl);
                return new(Text(definition.AuthSource) switch
                {
                    null or CopilotDirectAuthSources.GitHubDeviceFlow => await CopilotAccountUsage.ReadAsync(
                        httpClient, stateRootPath, definition.ProviderKey, domain, null, cancellationToken).ConfigureAwait(false),
                    CopilotDirectAuthSources.GitHubTokenEnvironment => await CopilotAccountUsage.ReadWithTokenAsync(
                        httpClient, domain, ConfiguredCopilotAccount.EnvironmentToken(definition, stateRootPath), cancellationToken).ConfigureAwait(false),
                    _ => AgentSubscriptionUsageReading.NotAvailable, // No host-owned GitHub account.
                });
            case "claude-code":
                return new(await ClaudeCodeAccountUsage.ReadAsync(
                    new ClaudeCodeModelProviderRuntimeOptions
                    {
                        ProviderKey = definition.ProviderKey,
                        Command = Text(definition.Command),
                        ConfigDirectory = Text(definition.ConfigDir),
                        EnvironmentVariables = definition.Env is { Count: > 0 } variables ? new Dictionary<string, string>(variables, StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal),
                        PinnedCliRoot = new CatalogOptions { GlobalRoot = stateRootPath }.ClaudeCodeRoot,
                        ExtraArguments = definition.Arguments is { Count: > 0 } arguments ? [.. arguments] : [],
                        ApiKeyPolicy = ClaudeCodeModelProviderRuntimeOptions.ParseApiKeyPolicy(definition.AnthropicApiKey),
                    },
                    cancellationToken).ConfigureAwait(false));
            case AcpType:
                // The Antigravity CLI the provider runs as its agent: its sign-in and profile are the ones of the provider.
                return new(Text(definition.Command) is { } agy
                    ? await AntigravityAccountUsage.ReadAsync(
                        agy,
                        Text(definition.ConfigDir),
                        definition.Arguments,
                        ResolveEnvironment(definition.Env, stateRootPath, definition.ProviderKey, secrets),
                        cancellationToken).ConfigureAwait(false)
                    : AgentSubscriptionUsageReading.NoTool);
            default:
                throw new ArgumentException($"The provider type '{definition.ProviderType}' has no usage to read.", nameof(definition));
        }
    }

    private static async Task<ConfiguredProviderUsageResult> ReadDirectCodexAsync(
        CodeAltaProviderDocument definition,
        string stateRootPath,
        IReadOnlyList<CodeAltaProviderDocument>? codexCliProviders,
        CodexAppServerInstaller? codexInstaller,
        Func<string?> resolveCliOnPath,
        Func<string?, string?, CancellationToken, string?, Task<AgentSubscriptionUsageReading>> readCodex,
        Func<string, bool> directoryExists,
        CancellationToken cancellationToken)
    {
        var credential = await new FileOpenAICodexSubscriptionCredentialStore(stateRootPath)
            .LoadAsync(definition.ProviderKey, cancellationToken).ConfigureAwait(false);
        if (!OpenAICodexSubscriptionLoginManager.IsRegistration(credential) || string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            return new(AgentSubscriptionUsageReading.NotSignedIn);
        }

        var expectedAccount = credential.Email ?? credential.AccountLabel;
        if (Text(definition.CodexHome) is { } explicitHome)
        {
            var explicitCommand = await ResolveDirectCodexCommandAsync(
                stateRootPath,
                codexInstaller,
                resolveCliOnPath,
                allowInstall: true,
                preferPinned: false,
                cancellationToken).ConfigureAwait(false);
            return new(explicitCommand is null
                ? AgentSubscriptionUsageReading.NoTool
                : await readCodex(expectedAccount, explicitHome, cancellationToken, explicitCommand).ConfigureAwait(false));
        }

        var cliProviders = codexCliProviders is { Count: > 0 }
            ? codexCliProviders.Where(static item => item is not null && string.Equals(item.ProviderType, "codex-cli", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(item.ProviderKey)).ToArray()
            : [];

        // Explicit pairing: ask only the paired codex-cli provider so accounts that share an e-mail never collide.
        if (Text(definition.CodexCliProvider) is { } linkedKey &&
            cliProviders.FirstOrDefault(item => string.Equals(item.ProviderKey, linkedKey, StringComparison.OrdinalIgnoreCase)) is { } linked)
        {
            var linkedCommand = Text(linked.Command) is { } named
                ? CodexAppServerCommand.FromUserCommand(named)?.FileName
                : await ResolveDirectCodexCommandAsync(
                    stateRootPath,
                    codexInstaller,
                    resolveCliOnPath,
                    allowInstall: true,
                    preferPinned: true,
                    cancellationToken).ConfigureAwait(false);
            if (linkedCommand is null)
            {
                return new(AgentSubscriptionUsageReading.NoTool, linked.ProviderKey);
            }

            var linkedHome = CodexAppServerHome.Resolve(Text(linked.CodexHome), stateRootPath, linked.ProviderKey);
            if (!directoryExists(linkedHome))
            {
                return new(AgentSubscriptionUsageReading.ToolNotSignedIn, linked.ProviderKey);
            }

            var linkedReading = await readCodex(expectedAccount, linkedHome, cancellationToken, linkedCommand).ConfigureAwait(false);
            return new(linkedReading, linked.ProviderKey);
        }

        // Automatic matching: probe configured codex-cli providers first (preferring matching key suffix and enabled ones),
        // then fall back to the default ~/.codex home. Without a codex-cli provider or PATH CLI, do not silently download
        // the ~160 MB pinned package into an unsigned-in home: let the UI guide the user to add/sign in to Codex CLI.
        var ordered = cliProviders
            .OrderBy(item => CodexCliAffinity(definition.ProviderKey, item.ProviderKey))
            .ThenBy(static item => item.Enabled == false ? 1 : 0)
            .ThenBy(static item => item.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hasConfiguredCli = ordered.Length > 0;
        var sharedCommand = await ResolveDirectCodexCommandAsync(
            stateRootPath,
            codexInstaller,
            resolveCliOnPath,
            allowInstall: hasConfiguredCli && ordered.Any(static item => Text(item.Command) is null),
            preferPinned: hasConfiguredCli,
            cancellationToken).ConfigureAwait(false);

        ConfiguredProviderUsageResult? unavailableMatch = null;
        var hasAnyCommand = sharedCommand is not null;
        var probedHomes = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var cli in ordered)
        {
            var cliCommand = Text(cli.Command) is { } named
                ? CodexAppServerCommand.FromUserCommand(named)?.FileName
                : sharedCommand;
            if (cliCommand is null)
            {
                continue;
            }

            hasAnyCommand = true;
            var home = CodexAppServerHome.Resolve(Text(cli.CodexHome), stateRootPath, cli.ProviderKey);
            if (!probedHomes.Add(home) || !directoryExists(home))
            {
                continue;
            }

            var reading = await readCodex(expectedAccount, home, cancellationToken, cliCommand).ConfigureAwait(false);
            if (reading.Status == AgentSubscriptionUsageReading.Ok)
            {
                return new(reading, cli.ProviderKey);
            }

            if (reading.Status == AgentSubscriptionUsageReading.Unavailable)
            {
                unavailableMatch ??= new(reading, cli.ProviderKey);
            }
        }

        if (sharedCommand is not null)
        {
            var defaultReading = await readCodex(expectedAccount, null, cancellationToken, sharedCommand).ConfigureAwait(false);
            if (defaultReading.Status == AgentSubscriptionUsageReading.Ok)
            {
                return new(defaultReading);
            }

            return unavailableMatch ?? new(defaultReading);
        }

        return unavailableMatch ?? new(hasAnyCommand ? AgentSubscriptionUsageReading.ToolNotSignedIn : AgentSubscriptionUsageReading.NoTool);
    }

    // Pairs codex -> codex-cli and codex-business -> codex-cli-business before probing other codex-cli homes.
    internal static int CodexCliAffinity(string? directKey, string? cliKey)
    {
        if (TryCodexSuffix(directKey, "codex", out var directSuffix) &&
            TryCodexSuffix(cliKey, "codex-cli", out var cliSuffix) &&
            string.Equals(directSuffix, cliSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return 1;
    }

    private static bool TryCodexSuffix(string? key, string prefix, out string suffix)
    {
        suffix = string.Empty;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var trimmed = key.Trim();
        if (string.Equals(trimmed, prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))
        {
            suffix = trimmed[(prefix.Length + 1)..];
            return true;
        }

        return false;
    }

    private static Dictionary<string, string>? ReadEnvironment(CodeAltaExternalProvider provider)
    {
        if (!provider.Values.TryGetValue("env", out var raw) || raw is not IReadOnlyDictionary<string, object?> table || table.Count == 0)
        {
            return null;
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, item) in table)
        {
            if (item is null or IReadOnlyDictionary<string, object?> || (item is not string && item is System.Collections.IEnumerable))
            {
                continue;
            }

            environment[name] = Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        return environment.Count == 0 ? null : environment;
    }

    private static IReadOnlyDictionary<string, string>? ResolveEnvironment(
        IReadOnlyDictionary<string, string>? environment,
        string stateRootPath,
        string providerKey,
        ProviderSecretAccess? secrets)
    {
        if (environment is not { Count: > 0 })
        {
            return null;
        }

        SecretReferenceResolver? resolver = null;
        Dictionary<string, string>? resolved = null;
        foreach (var (name, value) in environment)
        {
            if (!value.Contains("${", StringComparison.Ordinal))
            {
                continue;
            }

            resolver ??= ProviderSecretAccess.Resolver(secrets, stateRootPath, providerKey, tellIssued: true);
            if (!resolver.TryResolve(value, out var expanded, out var missing))
            {
                throw new InvalidOperationException($"The environment variable '{name}' refers to a missing value: {missing}");
            }

            resolved ??= new Dictionary<string, string>(environment, StringComparer.Ordinal);
            resolved[name] = expanded;
        }

        return resolved ?? environment;
    }

    internal static async Task<string?> ResolveDirectCodexCommandAsync(
        string stateRootPath,
        CodexAppServerInstaller? codexInstaller,
        Func<string?> resolveCliOnPath,
        bool allowInstall,
        bool preferPinned,
        CancellationToken cancellationToken)
    {
        if (!preferPinned && resolveCliOnPath() is { } onPathFirst)
        {
            return onPathFirst;
        }

        CodexAppServerInstaller? owned = null;
        try
        {
            var installer = codexInstaller ?? (owned = new CodexAppServerInstaller(GetCodexCliCacheRoot(stateRootPath)));
            if (installer.Installed is { } installed)
            {
                return installed.Executable;
            }

            if (preferPinned && resolveCliOnPath() is { } onPathFallback)
            {
                return onPathFallback;
            }

            if (!allowInstall)
            {
                return null;
            }

            return (await installer.EnsureInstalledAsync(progress: null, cancellationToken).ConfigureAwait(false)).Executable;
        }
        catch (CodexInstallException exception) when (exception.Code == "unsupported_platform")
        {
            return null;
        }
        catch (CodexInstallException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static string? ResolveCodexCliCommand(CodeAltaProviderDocument definition, string stateRootPath, CodexAppServerInstaller? codexInstaller)
    {
        if (Text(definition.Command) is { } named)
        {
            return CodexAppServerCommand.FromUserCommand(named)?.FileName;
        }

        if (codexInstaller is not null)
        {
            return codexInstaller.Installed?.Executable;
        }

        using var owned = new CodexAppServerInstaller(GetCodexCliCacheRoot(stateRootPath));
        return owned.Installed?.Executable;
    }

    internal static string? ResolveCodexCliOnPath() => CodexAccountUsage.ResolveCli(command: null);

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>The result of reading subscription usage for a configured provider, plus the companion provider that answered when one was used.</summary>
/// <param name="Reading">The subscription usage reading.</param>
/// <param name="SourceProviderKey">The key of the <c>codex-cli</c> provider that answered for a direct <c>codex</c> provider, or <see langword="null"/>.</param>
public sealed record ConfiguredProviderUsageResult(AgentSubscriptionUsageReading Reading, string? SourceProviderKey = null);

/// <summary>
/// Long-lived reader for <see cref="ConfiguredProviderUsage"/> that reuses one <see cref="CodexAppServerInstaller"/>
/// so concurrent reads share the in-process download gate and never leak installer resources.
/// </summary>
public sealed class ConfiguredProviderUsageReader : IDisposable
{
    private readonly string _stateRootPath;
    private readonly CodexAppServerInstaller _codexInstaller;
    private readonly Func<string?> _resolveCodexCliOnPath;

    /// <summary>Creates a reader rooted at the global state folder of CodeAlta.</summary>
    /// <param name="stateRootPath">The global state root that holds provider credentials and caches.</param>
    /// <exception cref="ArgumentException"><paramref name="stateRootPath"/> is null or blank.</exception>
    public ConfiguredProviderUsageReader(string stateRootPath)
        : this(
            stateRootPath,
            new CodexAppServerInstaller(ConfiguredProviderUsage.GetCodexCliCacheRoot(ValidateStateRoot(stateRootPath))),
            ConfiguredProviderUsage.ResolveCodexCliOnPath)
    {
    }

    internal ConfiguredProviderUsageReader(string stateRootPath, CodexAppServerInstaller codexInstaller, Func<string?> resolveCodexCliOnPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        ArgumentNullException.ThrowIfNull(codexInstaller);
        ArgumentNullException.ThrowIfNull(resolveCodexCliOnPath);
        _stateRootPath = stateRootPath;
        _codexInstaller = codexInstaller;
        _resolveCodexCliOnPath = resolveCodexCliOnPath;
    }

    /// <summary>
    /// Returns whether reading the usage of <paramref name="definition"/> may need to download the pinned Codex app-server first.
    /// </summary>
    /// <param name="definition">The type-completed provider definition.</param>
    /// <returns><see langword="true"/> when <paramref name="definition"/> is a direct Codex provider with an explicit <c>codex_home</c> and neither <c>codex</c> on <c>PATH</c> nor the pinned cache is present.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public bool MayInstallTool(CodeAltaProviderDocument definition)
        => MayInstallTool(definition, codexCliProviders: null);

    /// <summary>
    /// Returns whether reading the usage of <paramref name="definition"/> may need to download the pinned Codex app-server first,
    /// taking configured <c>codex-cli</c> providers into account.
    /// </summary>
    /// <param name="definition">The type-completed provider definition.</param>
    /// <param name="codexCliProviders">Configured <c>codex-cli</c> providers, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when reading usage may download the pinned Codex app-server.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    public bool MayInstallTool(CodeAltaProviderDocument definition, IReadOnlyList<CodeAltaProviderDocument>? codexCliProviders)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!string.Equals(definition.ProviderType, "codex", StringComparison.Ordinal) ||
            _codexInstaller.Installed is not null ||
            _resolveCodexCliOnPath() is not null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(definition.CodexHome))
        {
            return true;
        }

        return codexCliProviders is { Count: > 0 } &&
               codexCliProviders.Any(static item => item is not null &&
                   string.Equals(item.ProviderType, "codex-cli", StringComparison.Ordinal) &&
                   string.IsNullOrWhiteSpace(item.Command));
    }

    /// <summary>Asks the provider of a definition for the usage of its subscription, resolving vault secrets when provided.</summary>
    /// <param name="definition">The type-completed provider definition.</param>
    /// <param name="httpClient">The client that sends the requests of the providers that are asked over HTTP.</param>
    /// <param name="secretIssued">Callback invoked when a secret is resolved, or <see langword="null"/>.</param>
    /// <param name="boundSecrets">Session-bound secret source, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The usage reading.</returns>
    public Task<AgentSubscriptionUsageReading> ReadAsync(
        CodeAltaProviderDocument definition,
        HttpClient httpClient,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        CancellationToken cancellationToken)
        => ConfiguredProviderUsage.ReadAsync(
            definition,
            _stateRootPath,
            httpClient,
            secretIssued,
            boundSecrets,
            _codexInstaller,
            _resolveCodexCliOnPath,
            readCodexUsage: null,
            cancellationToken);

    /// <summary>
    /// Asks the provider of a definition for the usage of its subscription, reusing configured <c>codex-cli</c> providers
    /// when applicable and returning which companion provider answered.
    /// </summary>
    /// <param name="definition">The type-completed provider definition.</param>
    /// <param name="codexCliProviders">Configured <c>codex-cli</c> providers available for pairing.</param>
    /// <param name="httpClient">The client that sends the requests of the providers that are asked over HTTP.</param>
    /// <param name="secretIssued">Callback invoked when a secret is resolved, or <see langword="null"/>.</param>
    /// <param name="boundSecrets">Session-bound secret source, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The usage reading and optional companion provider key.</returns>
    public Task<ConfiguredProviderUsageResult> ReadWithSourceAsync(
        CodeAltaProviderDocument definition,
        IReadOnlyList<CodeAltaProviderDocument>? codexCliProviders,
        HttpClient httpClient,
        Action<string>? secretIssued,
        CodeAlta.Agent.Runtime.IBoundSecretSource? boundSecrets,
        CancellationToken cancellationToken)
        => ConfiguredProviderUsage.ReadWithSourceAsync(
            definition,
            _stateRootPath,
            httpClient,
            secretIssued,
            boundSecrets,
            codexCliProviders,
            _codexInstaller,
            _resolveCodexCliOnPath,
            readCodexUsage: null,
            directoryExists: null,
            cancellationToken);

    /// <inheritdoc />
    public void Dispose() => _codexInstaller.Dispose();

    private static string ValidateStateRoot(string stateRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRootPath);
        return stateRootPath;
    }
}
