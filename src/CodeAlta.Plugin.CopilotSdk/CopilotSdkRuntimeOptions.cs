using System.Collections;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Telemetry;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed class CopilotSdkRuntimeOptions(PluginProviderSettings provider, string dataDirectory, CopilotRuntimeInstaller installer, ICopilotSdkClientFactory factory, IPluginModelCatalog? catalog = null, Func<string?>? resolveCopilotFolder = null)
{
    public CopilotSdkSettings Settings { get; } = new(provider);
    public string ProviderName => provider.DisplayName;
    public IPluginModelCatalog? Catalog => catalog;
    public string ProbeDirectory => Path.Combine(dataDirectory, "cache", "copilot-runtime", "probe");
    public string Home => Settings.ResolveHome(dataDirectory);
    private CopilotSdkModelOptionsStore? _modelOptions;
    public CopilotSdkModelOptionsStore ModelOptions => LazyInitializer.EnsureInitialized(ref _modelOptions,
        () => new(Path.Combine(Home, $"model-options.{Path.GetFileName(provider.ProviderKey)}.json")));

    public async Task<string?> TokenAsync(CancellationToken ct)
    {
        if (Settings.AuthSource == CopilotSdkSettings.LocalCli) return null;
        if (Settings.AuthSource == CopilotSdkSettings.TokenEnv) return Settings.Environment.GetValueOrDefault(Settings.TokenVariable) ?? Environment.GetEnvironmentVariable(Settings.TokenVariable);
        var cache = await new CopilotDirectCredentialStore(dataDirectory, provider.ProviderKey).ReadAsync(ct).ConfigureAwait(false);
        return cache is not null && cache.IsForHost(Settings.GitHubHost) ? cache.GitHubToken : null;
    }

    public SessionGitHubOptions SessionGitHub(CancellationToken ct) => new()
    {
        TelemetryEnabled = false,
        TokenProvider = Settings.AuthSource == CopilotSdkSettings.LocalCli ? null : async args =>
            string.Equals(CopilotDirectAuthUtilities.TryNormalizeExplicitGitHubHost(args?.Host), Settings.GitHubHost, StringComparison.Ordinal)
                && await TokenAsync(ct).ConfigureAwait(false) is { Length: > 0 } token
                ? GitHubTokenProviderResult.FromToken(new() { AccessToken = token, ExpiresIn = 8 * 60 * 60 }) : GitHubTokenProviderResult.Cancel(),
    };

    public async Task<ICopilotSdkClient> StartAsync(string cwd, CancellationToken ct, AgentProcessEnvironment? environment = null, IReadOnlyDictionary<string, string>? sandboxEnvironment = null)
    {
        if (CopilotSdkSettings.Validate(provider, resolveCopilotFolder) is { Count: > 0 } problems) throw new InvalidOperationException(string.Join(" ", problems));
        var path = Settings.Command is { } command ? CopilotSdkSettings.Expand(command) : (await installer.EnsureInstalledAsync(null, ct).ConfigureAwait(false)).Executable;
        if (!File.Exists(path)) throw new FileNotFoundException($"Copilot executable not found: {path}");
        var token = await TokenAsync(ct).ConfigureAwait(false);
        var local = Settings.AuthSource == CopilotSdkSettings.LocalCli;
        if (!local && string.IsNullOrWhiteSpace(token)) throw new CopilotSdkSignedOutException();
        var home = Directory.CreateDirectory(Home).FullName;
        return await factory.StartAsync(new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            GitHub = new() { Token = token, UseLoggedInUser = local },
            Runtime = RuntimeConnection.ForSpawnedStdio(path, environment: ChildEnvironment(environment, sandboxEnvironment), workingDirectory: cwd, baseDirectory: home),
        }, ct).ConfigureAwait(false);
    }

    internal Dictionary<string, string> ChildEnvironment(AgentProcessEnvironment? environment = null, IReadOnlyDictionary<string, string>? sandboxEnvironment = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var overrides = new Dictionary<string, string?>(comparer);
        OpenTelemetryEnvironment.HideFromAgent(overrides);
        var result = new Dictionary<string, string>(comparer);
        if (sandboxEnvironment is not null)
        {
            foreach (var (key, value) in sandboxEnvironment) result[key] = value;
        }
        else
        {
            foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
            {
                var name = (string)pair.Key;
                if (name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)
                    || name is "OPENAI_API_KEY" or "ANTHROPIC_API_KEY" or "COPILOT_API_URL" or "COPILOT_DEBUG_GITHUB_API_URL" || overrides.ContainsKey(name)) continue;
                result[name] = (string)pair.Value!;
            }
            foreach (var (key, value) in Settings.Environment) result[key] = value;
            if (environment is not null)
                foreach (var (key, value) in environment.Variables) result[key] = value;
        }
        // The SDK, not a second credential from the ambient or configured environment, selects the account.
        foreach (var reserved in (string[])["COPILOT_CLI_PATH", "COPILOT_SDK_AUTH_TOKEN", "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"]) result.Remove(reserved);
        if (Settings.AuthSource == CopilotSdkSettings.TokenEnv) result.Remove(Settings.TokenVariable);
        if (Settings.EnterpriseUrl is not null || Settings.AuthSource != CopilotSdkSettings.LocalCli)
        {
            result.Remove("COPILOT_DEBUG_GITHUB_API_URL");
            result["COPILOT_GH_HOST"] = Settings.GitHubHost;
        }
        result["COPILOT_TELEMETRY_DISABLED"] = "true";
        return result;
    }
}

internal sealed class CopilotSdkSignedOutException() : InvalidOperationException("Copilot is not signed in. Check the provider's authentication settings.");
