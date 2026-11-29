using CodeAlta.Agent.Copilot;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;

namespace CodeAlta.Hosting;

// The host reads usage and organization policy for the same account that the provider uses.
internal static class ConfiguredCopilotAccount
{
    internal static CodeAltaProviderDocument DescribeSdk(CodeAltaExternalProvider section)
    {
        var settings = PluginModelProviderTypes.CreateSettings(section, null);
        return new()
        {
            ProviderType = section.ProviderType,
            ProviderKey = section.ProviderKey,
            Enabled = settings.GetBoolean("enabled"),
            AuthSource = settings.GetString("auth_source") switch
            {
                null or "github-device-flow" => CopilotDirectAuthSources.GitHubDeviceFlow,
                "github-token-env" => CopilotDirectAuthSources.GitHubTokenEnvironment,
                _ => "copilot-cli", // No host-owned sign-in.
            },
            GitHubTokenEnv = settings.GetString("github_token_env") ?? "GITHUB_TOKEN",
            GitHubEnterpriseUrl = settings.GetString("github_enterprise_url"),
            Env = new(settings.GetMap("env")),
        };
    }

    internal static async Task<string?> PolicyTokenAsync(CodeAltaProviderDocument provider, string host, string stateRootPath, CancellationToken cancellationToken)
    {
        switch (provider.AuthSource?.Trim())
        {
            case "copilot-cli" or CopilotDirectAuthSources.CopilotTokenEnvironment:
                return null; // No host-owned GitHub sign-in.
            case CopilotDirectAuthSources.GitHubTokenEnvironment:
                return EnvironmentToken(provider, stateRootPath) is { Length: > 0 } token ? token
                    : throw new InvalidOperationException("The configured GitHub token is unavailable.");
            case null or "" or CopilotDirectAuthSources.GitHubDeviceFlow:
                var cache = await new CopilotDirectCredentialStore(stateRootPath, provider.ProviderKey).ReadForPolicyAsync(cancellationToken).ConfigureAwait(false);
                if (cache is null) return null;
                if (!cache.IsForHost(host))
                    throw new InvalidOperationException("The cached GitHub sign-in is for a different origin.");
                return cache.GitHubToken?.Trim() is { Length: > 0 } cached ? cached
                    : throw new InvalidOperationException("The cached GitHub sign-in has no token.");
            default:
                throw new InvalidOperationException("Unknown Copilot authentication source.");
        }
    }

    internal static string? EnvironmentToken(CodeAltaProviderDocument provider, string stateRootPath)
    {
        var variable = provider.GitHubTokenEnv?.Trim();
        if (string.IsNullOrEmpty(variable)) return null;
        if (provider.ProviderType == "copilot-sdk" && provider.Env?.GetValueOrDefault(variable) is { } value)
        {
            // An unresolved reference must not silently select another account from the process environment.
            if (!SecretReferenceResolver.ForMachine(stateRootPath).TryResolve(value, out var resolved, out _))
                throw new InvalidOperationException("The configured GitHub token could not be resolved.");
            return resolved?.Trim();
        }
        return Environment.GetEnvironmentVariable(variable)?.Trim();
    }
}
