using CodeAlta.Agent.Copilot;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed record CopilotSdkSettings(PluginProviderSettings Provider)
{
    public const string DeviceFlow = "github-device-flow", LocalCli = "copilot-cli", TokenEnv = "github-token-env";
    public string AuthSource => Provider.GetString("auth_source") ?? DeviceFlow;
    public string TokenVariable => Provider.GetString("github_token_env") ?? "GITHUB_TOKEN";
    public string? EnterpriseUrl => Provider.GetString("github_enterprise_url");
    public string GitHubHost => CopilotDirectAuthUtilities.NormalizeGitHubHost(EnterpriseUrl);
    public string? Command => Provider.GetString("command");
    public IReadOnlyDictionary<string, string> Environment => Provider.GetMap("env");
    private static string UserHome => System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
    public string ResolveHome(string dataDirectory) => Provider.GetString("copilot_home") is { } path ? Expand(path)
        : Path.Combine(dataDirectory, "plugin-data", CopilotSdkPlugin.PluginId, Path.GetFileName(Provider.ProviderKey));

    internal static string Expand(string path) => Agent.ConfigurationFolder.ExpandConfigDirectory(path, UserHome) ?? throw new ArgumentException("Expected a path.", nameof(path));

    public static IReadOnlyList<string> Validate(PluginProviderSettings provider, Func<string?>? resolveCopilotFolder = null)
    {
        var settings = new CopilotSdkSettings(provider);
        var errors = new List<string>();
        if (settings.AuthSource is not (DeviceFlow or LocalCli or TokenEnv)) errors.Add("auth_source must be github-device-flow, copilot-cli, or github-token-env.");
        if (settings.EnterpriseUrl is { } url && (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || CopilotDirectAuthUtilities.TryNormalizeGitHubHost(url) is null))
            errors.Add("github_enterprise_url must be an HTTPS GitHub Enterprise origin, without a path or credentials.");
        if (settings.TokenVariable.IndexOfAny(['=', '\0']) >= 0) errors.Add("github_token_env must name an environment variable.");
        foreach (var key in settings.Environment.Keys)
            if (key.Equals("COPILOT_HOME", StringComparison.OrdinalIgnoreCase) || key.Equals("COPILOT_CLI_PATH", StringComparison.OrdinalIgnoreCase)) errors.Add($"{key} is set by CodeAlta.");
        if (provider.ProviderKey is "." or ".." || Path.GetFileName(provider.ProviderKey) != provider.ProviderKey) errors.Add("Invalid provider key.");
        if (provider.GetString("copilot_home") is { } home)
        {
            try
            {
                var userFolder = resolveCopilotFolder is null
                    ? Agent.OtherToolFolders.Resolve(UserHome, environment: Agent.OtherToolEnvironment.Process).Copilot.Folder
                    : resolveCopilotFolder();
                if (settings.AuthSource != LocalCli && userFolder is not null &&
                    PhysicalPath.Canonical(Expand(home)).Equals(PhysicalPath.Canonical(userFolder), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    errors.Add("Only copilot-cli authentication may use the user's Copilot folder.");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { errors.Add("Invalid copilot_home path."); }
        }
        return errors;
    }
}
