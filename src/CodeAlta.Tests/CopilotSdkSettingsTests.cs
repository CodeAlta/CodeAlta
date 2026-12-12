using CodeAlta.Agent.Copilot;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot;

#pragma warning disable MCPSDK001
namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotSdkSettingsTests
{
    [TestMethod]
    public void OtherTools_OnlyLocalAuthenticationCanShareTheResolvedUserFolder()
    {
        using var temp = TestTempDirectory.Create();
        var moved = Path.Combine(temp.Path, "moved");
        Assert.IsNotEmpty(CopilotSdkSettings.Validate(Provider(("copilot_home", moved)), () => moved));
        Assert.IsEmpty(CopilotSdkSettings.Validate(Provider(("copilot_home", "~/.copilot")), () => moved));
        Assert.IsEmpty(CopilotSdkSettings.Validate(Provider(("copilot_home", moved), ("auth_source", "copilot-cli")), () => moved));
    }

    [TestMethod]
    public void Plugin_ContributesAnInstallableProviderWithIsolatedDefaults()
    {
        var contribution = new CopilotSdkPlugin().GetModelProviders().Single();
        Assert.AreEqual(("copilot-sdk", "Copilot SDK", "Copilot"), (contribution.ProviderType, contribution.DisplayName, contribution.Tag));
        Assert.IsNull(contribution.CheckValid());
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "assisted", "bypassPermissions" }, contribution.PermissionModes.ToArray());
        var settings = new CopilotSdkSettings(Provider());
        Assert.AreEqual("github-device-flow", settings.AuthSource);
        Assert.AreEqual("GITHUB_TOKEN", settings.TokenVariable);
        Assert.AreEqual(Path.Combine("data", "plugin-data", "copilot-sdk", "test-account"), settings.ResolveHome("data"));
        Assert.IsNotNull(contribution.Catalog);
        Assert.IsNotNull(contribution.Account);
    }

    [TestMethod]
    [DataRow("auth_source", "wrong")]
    [DataRow("github_token_env", "TOKEN=secret")]
    [DataRow("github_enterprise_url", "http://company.ghe.com")]
    [DataRow("github_enterprise_url", "https://user:secret@company.ghe.com")]
    [DataRow("copilot_home", "~/.copilot/")]
    public void InvalidSettings_AreRejected(string name, string value) => Assert.IsNotEmpty(CopilotSdkSettings.Validate(Provider((name, value))));

    [TestMethod]
    public void ReservedEnvironmentAndLocalSignInHome_AreValidated()
    {
        var env = new Dictionary<string, object?> { ["CoPilot_Home"] = "wrong", ["copilot_cli_path"] = "wrong" };
        Assert.HasCount(2, CopilotSdkSettings.Validate(Provider(("env", env))));
        Assert.IsEmpty(CopilotSdkSettings.Validate(Provider(("copilot_home", "~/.copilot"), ("auth_source", "copilot-cli"))));
        Assert.IsEmpty(CopilotSdkSettings.Validate(Provider(("github_enterprise_url", "https://company.ghe.com"), ("auth_source", "github-token-env"))));
    }

    [TestMethod]
    public async Task DeviceCredentials_RefreshFromDisk_AndNeverCrossAccountsOrGitHubHosts()
    {
        using var temp = TestTempDirectory.Create();
        using var installer = new CopilotRuntimeInstaller(temp.Path);
        var options = new CopilotSdkRuntimeOptions(Provider(("github_enterprise_url", "https://company.ghe.com")), temp.Path, installer, new CopilotSdkClientFactory());
        var store = new CopilotDirectCredentialStore(temp.Path, "test-account");
        var get = options.SessionGitHub(CancellationToken.None).TokenProvider!;
        GitHubTokenProviderArgs Args(string host) => new() { Host = host, Reason = GitHubTokenRequestReason.Refresh };
        Assert.IsTrue((await get(Args("company.ghe.com"))).Cancelled);
        foreach (var token in new[] { "first", "replacement" })
        {
            await store.WriteAsync(new() { GitHubToken = token, EnterpriseDomain = "https://COMPANY.ghe.com:443/" }, CancellationToken.None);
            var result = await get(Args("company.ghe.com"));
            Assert.AreEqual(token, result.Token!.AccessToken);
            Assert.AreEqual(28800, result.Token.ExpiresIn);
            Assert.IsTrue((await get(Args("github.com"))).Cancelled);
        }
        await store.WriteAsync(new() { GitHubToken = "public-token" }, CancellationToken.None);
        Assert.IsNull(await options.TokenAsync(CancellationToken.None));
        Assert.IsTrue((await get(Args("company.ghe.com"))).Cancelled);
        var child = options.ChildEnvironment(sandboxEnvironment: new Dictionary<string, string>
        {
            ["COPILOT_DEBUG_GITHUB_API_URL"] = "https://somewhere.example", ["COPILOT_GH_HOST"] = "github.com",
        });
        Assert.AreEqual("company.ghe.com", child["COPILOT_GH_HOST"]);
        Assert.IsFalse(child.ContainsKey("COPILOT_DEBUG_GITHUB_API_URL"));
        var other = new CopilotSdkRuntimeOptions(new("other", "copilot-sdk", new Dictionary<string, object?>()), temp.Path, installer, new CopilotSdkClientFactory());
        Assert.IsNull(await other.TokenAsync(CancellationToken.None));
    }

    internal static PluginProviderSettings Provider(params (string Key, object? Value)[] settings)
        => new("test-account", "copilot-sdk", settings.ToDictionary(p => p.Key, p => p.Value));
}
