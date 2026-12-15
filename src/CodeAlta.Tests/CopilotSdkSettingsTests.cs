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
    [DataRow("github_enterprise_url", "https://@company.ghe.com")]
    [DataRow("github_enterprise_url", "https://company.ghe.com/foo/..")]
    [DataRow("github_enterprise_url", "https://company.ghe.com:/")]
    [DataRow("github_enterprise_url", "https://company.ghe.com\uFF0Fevil")]
    [DataRow("github_enterprise_url", "https://127.0.0.1")]
    [DataRow("github_enterprise_url", "https://127.0.0.1.")]
    [DataRow("github_enterprise_url", "https://[::1]")]
    [DataRow("github_enterprise_url", "https://１２７.０.０.１")]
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
        Assert.IsTrue((await get(null!)).Cancelled);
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

    [TestMethod]
    [DataRow("github.com", true)]
    [DataRow("GITHUB.COM", true)]
    [DataRow("https://github.com", true)]
    [DataRow("https://github.com/", true)]
    [DataRow("HTTPS://GITHUB.COM/", true)]
    [DataRow("https://github.com:443", true)]
    [DataRow("https://github.com:443/", true)]
    [DataRow("github.com:443", true)]
    [DataRow("https://github.com:0443/", true)]
    [DataRow("", false)]
    [DataRow("   ", false)]
    [DataRow(null, false)]
    [DataRow("http://github.com", false)]
    [DataRow("https://github.com:8443", false)]
    [DataRow("github.com:8443", false)]
    [DataRow("github.com:", false)]
    [DataRow("https://github.com:/", false)]
    [DataRow("https://github.com\\", false)]
    [DataRow("https://github.com\\@evil.example", false)]
    [DataRow(" https://github.com", false)]
    [DataRow("https://github.com/\r\n", false)]
    [DataRow("https://git\thub.com", false)]
    [DataRow("https://git\u202Ehub.com", false)]
    [DataRow("https://git\u200Bhub.com", false)]
    [DataRow("https://github.com\uFF0Fevil", false)]
    [DataRow("https://g\u0456thub.com", false)]
    [DataRow("https://user:secret@github.com", false)]
    [DataRow("https://user@github.com", false)]
    [DataRow("https://@github.com", false)]
    [DataRow("@github.com", false)]
    [DataRow("https://github.com/api", false)]
    [DataRow("https://github.com/foo/..", false)]
    [DataRow("https://github.com/.", false)]
    [DataRow("https://github.com?", false)]
    [DataRow("https://github.com#", false)]
    [DataRow("https://github.com?x=1", false)]
    [DataRow("https://github.com#frag", false)]
    [DataRow("https://github.com.", false)]
    [DataRow("https://127.0.0.1", false)]
    [DataRow("company.ghe.com", false)]
    [DataRow("https://company.ghe.com", false)]
    [DataRow("https://github.com.evil.example", false)]
    public async Task TokenProvider_PublicGitHub_MatchesNormalizedHttpsOriginOnly(string? requestedHost, bool shouldProvideToken)
    {
        using var temp = TestTempDirectory.Create();
        using var installer = new CopilotRuntimeInstaller(temp.Path);
        var store = new CopilotDirectCredentialStore(temp.Path, "test-account");
        await store.WriteAsync(new() { GitHubToken = "public-token" }, CancellationToken.None);
        var options = new CopilotSdkRuntimeOptions(Provider(), temp.Path, installer, new CopilotSdkClientFactory());
        var get = options.SessionGitHub(CancellationToken.None).TokenProvider!;

        var result = await get(new() { Host = requestedHost!, Reason = GitHubTokenRequestReason.Initial });

        if (shouldProvideToken)
        {
            Assert.IsFalse(result.Cancelled);
            Assert.AreEqual("public-token", result.Token!.AccessToken);
            Assert.AreEqual(28800, result.Token.ExpiresIn);
        }
        else
        {
            Assert.IsTrue(result.Cancelled);
            Assert.IsNull(result.Token);
        }
    }

    [TestMethod]
    [DataRow("company.ghe.com", true)]
    [DataRow("COMPANY.GHE.COM", true)]
    [DataRow("https://company.ghe.com", true)]
    [DataRow("https://company.ghe.com/", true)]
    [DataRow("HTTPS://COMPANY.GHE.COM:443/", true)]
    [DataRow("company.ghe.com:443", true)]
    [DataRow("", false)]
    [DataRow("   ", false)]
    [DataRow(null, false)]
    [DataRow("github.com", false)]
    [DataRow("https://github.com", false)]
    [DataRow("http://company.ghe.com", false)]
    [DataRow("https://company.ghe.com:8443", false)]
    [DataRow("company.ghe.com:8443", false)]
    [DataRow("https://user:secret@company.ghe.com", false)]
    [DataRow("https://@company.ghe.com", false)]
    [DataRow("https://company.ghe.com/api", false)]
    [DataRow("https://company.ghe.com/foo/..", false)]
    [DataRow("https://other.ghe.com", false)]
    public async Task TokenProvider_EnterpriseHost_MatchesConfiguredOriginOnly(string? requestedHost, bool shouldProvideToken)
    {
        using var temp = TestTempDirectory.Create();
        using var installer = new CopilotRuntimeInstaller(temp.Path);
        var env = new Dictionary<string, object?> { ["GITHUB_TOKEN"] = "enterprise-token" };
        var options = new CopilotSdkRuntimeOptions(
            Provider(("github_enterprise_url", "https://COMPANY.ghe.com:443/"), ("auth_source", CopilotSdkSettings.TokenEnv), ("env", env)),
            temp.Path, installer, new CopilotSdkClientFactory());
        var get = options.SessionGitHub(CancellationToken.None).TokenProvider!;

        var result = await get(new() { Host = requestedHost!, Reason = GitHubTokenRequestReason.Initial });

        if (shouldProvideToken)
        {
            Assert.IsFalse(result.Cancelled);
            Assert.AreEqual("enterprise-token", result.Token!.AccessToken);
            Assert.AreEqual(28800, result.Token.ExpiresIn);
        }
        else
        {
            Assert.IsTrue(result.Cancelled);
            Assert.IsNull(result.Token);
        }
    }

    [TestMethod]
    [DataRow("https://bücher.example/", "xn--bcher-kva.example")]
    [DataRow("https://XN--BCHER-KVA.example", "xn--bcher-kva.example")]
    [DataRow("https://loopback", "loopback")]
    [DataRow("https://company.ghe.com.", "company.ghe.com.")]
    public void ExplicitHost_NormalizesIdnButPreservesDistinctDnsNames(string origin, string expected)
        => Assert.AreEqual(expected, CopilotDirectAuthUtilities.TryNormalizeExplicitGitHubHost(origin));

    internal static PluginProviderSettings Provider(params (string Key, object? Value)[] settings)
        => new("test-account", "copilot-sdk", settings.ToDictionary(p => p.Key, p => p.Value));
}
