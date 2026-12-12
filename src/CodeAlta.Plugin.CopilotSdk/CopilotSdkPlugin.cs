using CodeAlta.Agent.Copilot;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.CopilotSdk;

/// <summary>The built-in model provider for the GitHub Copilot coding agent over spawned stdio.</summary>
[Plugin(PluginId, DisplayName = "Copilot SDK", Description = "Runs the GitHub Copilot coding agent through its native SDK.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class CopilotSdkPlugin : PluginBase
{
    /// <summary>The plugin id and model provider type.</summary>
    public const string PluginId = "copilot-sdk";
    /// <summary>Gets the user's discovery folder, independently of this provider's account and MCP switch.</summary>
    public Func<string?>? ResolveCopilotFolder { get; init; }

    private CopilotRuntimeInstaller? _installer;
    private CopilotRuntimeInstaller Installer => _installer ??= new(Path.Combine(Context.Host.UserDataDirectory, "cache", "copilot-runtime"));

    /// <inheritdoc />
    public override IEnumerable<PluginModelProviderContribution> GetModelProviders()
    {
        yield return new()
        {
            ProviderType = PluginId, DisplayName = "Copilot SDK", Tag = "Copilot", PermissionModes = CopilotSdkSession.PermissionModes,
            Settings = [
                new("auth_source", "Authentication", PluginProviderSettingKind.Text) { Placeholder = CopilotSdkSettings.DeviceFlow, Description = "github-device-flow (GitHub sign-in), copilot-cli (local Copilot CLI sign-in), or github-token-env (environment variable).", OmitOnDuplicate = true },
                new("github_token_env", "GitHub token variable", PluginProviderSettingKind.Text) { Advanced = true, Placeholder = "GITHUB_TOKEN", OmitOnDuplicate = true },
                new("github_enterprise_url", "GitHub Enterprise URL", PluginProviderSettingKind.Text) { Advanced = true, Placeholder = "https://company.ghe.com" },
                new("command", "Command", PluginProviderSettingKind.Path) { Advanced = true, Description = $"Leave empty to download Copilot {CopilotPinnedRuntime.Version}." },
                new("copilot_home", "Copilot home", PluginProviderSettingKind.Path) { Advanced = true, Placeholder = "~/.alta/plugin-data/copilot-sdk/<provider key>", OmitOnDuplicate = true },
                new("env", "Environment", PluginProviderSettingKind.Map) { Advanced = true, OmitOnDuplicate = true },
            ],
            Validate = settings => CopilotSdkSettings.Validate(settings, ResolveCopilotFolder),
            Account = new CopilotSdkAccount(() => Context.Host.UserDataDirectory, ResolveCopilotFolder), Catalog = new CopilotSdkCatalog(() => Installer),
            CreateRuntime = context => new CopilotSdkModelProviderRuntime(context.Descriptor, new(context.Settings, Context.Host.UserDataDirectory, Installer, new CopilotSdkClientFactory(), context.ModelCatalog, ResolveCopilotFolder)),
        };
    }

    /// <inheritdoc />
    public override ValueTask OnDeactivatingAsync(CancellationToken cancellationToken = default)
    {
        _installer?.Dispose();
        _installer = null;
        return ValueTask.CompletedTask;
    }
}
