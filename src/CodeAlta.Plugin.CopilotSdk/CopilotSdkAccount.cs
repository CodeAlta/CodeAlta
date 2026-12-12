using CodeAlta.Agent.Copilot;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed class CopilotSdkAccount(Func<string> dataDirectory, Func<string?>? resolveCopilotFolder = null) : IPluginProviderAccount
{
    public Task<IReadOnlyList<PluginProviderSignInMethod>> GetSignInMethodsAsync(PluginProviderSettings settings, CancellationToken cancellationToken)
    {
        var copilot = new CopilotSdkSettings(settings);
        return Task.FromResult<IReadOnlyList<PluginProviderSignInMethod>>(copilot.AuthSource switch
        {
            CopilotSdkSettings.DeviceFlow => [new(CopilotSdkSettings.DeviceFlow, "GitHub sign-in", "Enter a device code on GitHub.") { ShowsCode = true }],
            CopilotSdkSettings.TokenEnv => [new(CopilotSdkSettings.TokenEnv, "Environment variable", "Use a GitHub token.") { Variables = [new(copilot.TokenVariable, "GitHub token")], EnvironmentSetting = "env" }],
            _ => [], // The local CLI owns its sign-in.
        });
    }

    public Task SignInAsync(PluginProviderSettings settings, string methodId, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Open GitHub sign-in in the provider form to see the device code.");

    public async Task SignInAsync(PluginProviderSettings settings, string methodId, Func<PluginProviderSignInPrompt, CancellationToken, ValueTask> onPrompt, CancellationToken cancellationToken)
    {
        var copilot = new CopilotSdkSettings(settings);
        if (copilot.AuthSource != CopilotSdkSettings.DeviceFlow || methodId != copilot.AuthSource || CopilotSdkSettings.Validate(settings, resolveCopilotFolder).Count != 0) throw new InvalidOperationException("GitHub device sign-in is not configured for this provider.");
        using var http = new HttpClient();
        await new CopilotDirectLoginManager(http).LoginWithDeviceCodeAsync(new(settings.ProviderKey, dataDirectory(), EnterpriseDomain: copilot.EnterpriseUrl is null ? null : copilot.GitHubHost),
            (code, ct) => onPrompt(new(code.VerificationUri, code.UserCode, code.ExpiresAt), ct), cancellationToken).ConfigureAwait(false);
    }
}
