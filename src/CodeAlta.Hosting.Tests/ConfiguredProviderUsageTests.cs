using System.Net;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Secrets;

namespace CodeAlta.Hosting.Tests;

/// <summary>Which providers have a usage to read, and what is answered before any of them is asked.</summary>
[TestClass]
public sealed class ConfiguredProviderUsageTests
{
    [TestMethod]
    public void OnlyTheSubscriptionProviders_HaveAUsageToRead()
    {
        foreach (var type in new[] { "codex", "codex-cli", "copilot", "copilot-sdk", "claude-code", "acp" }) Assert.IsTrue(ConfiguredProviderUsage.Supports(type), type);
        foreach (var type in new[] { "xai", "openai-chat", "openai-responses", "anthropic", "", null }) Assert.IsFalse(ConfiguredProviderUsage.Supports(type), type);
    }

    [TestMethod]
    public async Task ACodexCliProvider_IsDescribedFromItsSection_AndWithoutItsAppServerSaysWhatIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("CodeAlta-provider-usage-").FullName;
        try
        {
            var provider = new CodeAltaExternalProvider("codex-work", "codex-cli", new Dictionary<string, object?>
            {
                ["codex_home"] = "~/codex-work", ["enabled"] = false, ["command"] = "  ",
            });
            var definition = ConfiguredProviderUsage.DescribePluginProvider(provider)!;
            Assert.AreEqual("codex-cli", definition.ProviderType);
            Assert.AreEqual("~/codex-work", definition.CodexHome);
            Assert.IsNull(definition.Command);
            Assert.IsFalse(definition.Enabled);
            Assert.IsNull(ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("cursor", "acp", new Dictionary<string, object?>())));

            // The pinned app-server was never downloaded: nothing is started.
            using var http = new HttpClient(new Refusing());
            var reading = await ConfiguredProviderUsage.ReadAsync(definition, root, http, default);
            Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing, reading.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AnAcpProvider_HasAUsageWhenItRunsTheAntigravityCli_WhichIsAskedForIt()
    {
        var root = Directory.CreateTempSubdirectory("CodeAlta-provider-usage-").FullName;
        try
        {
            var missing = Path.Combine(root, "agy.exe");
            var provider = new CodeAltaExternalProvider("antigravity-acp", "acp", new Dictionary<string, object?>
            {
                ["agent"] = "antigravity-acp", ["command"] = missing, ["arguments"] = new object?[] { "acp" }, ["enabled"] = true,
                ["data_dir"] = "~/antigravity-work",
                ["env"] = new Dictionary<string, object?> { ["GOOGLE_CLOUD_PROJECT"] = "work-project" },
            });
            var definition = ConfiguredProviderUsage.DescribePluginProvider(provider)!;
            Assert.AreEqual("acp", definition.ProviderType);
            Assert.AreEqual(missing, definition.Command);
            Assert.AreEqual("~/antigravity-work", definition.ConfigDir);
            Assert.AreEqual("work-project", definition.Env!["GOOGLE_CLOUD_PROJECT"]);
            Assert.IsTrue(definition.Enabled);

            // A missing secret referenced by env fails without leaking raw text.
            var withMissingSecret = ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("antigravity-secret", "acp", new Dictionary<string, object?>
            {
                ["agent"] = "antigravity-acp", ["command"] = missing, ["arguments"] = new object?[] { "acp" },
                ["env"] = new Dictionary<string, object?> { ["GEMINI_API_KEY"] = "private-${secret:NOT_SET}" },
            }))!;
            using var refusing = new HttpClient(new Refusing());
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ConfiguredProviderUsage.ReadAsync(withMissingSecret, root, refusing, default));
            Assert.IsFalse(error.Message.Contains("private-", StringComparison.Ordinal));

            // Another agent, and the server of the registry, which has no usage to ask for.
            Assert.IsNull(ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("copilot-acp", "acp", new Dictionary<string, object?>
            {
                ["command"] = "npx", ["arguments"] = new object?[] { "--yes", "@github/copilot", "--acp" },
            })));
            Assert.IsNull(ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("antigravity-acp", "acp", new Dictionary<string, object?>
            {
                ["agent"] = "antigravity-acp", ["command"] = Path.Combine(root, "agy_acp_server.exe"), ["arguments"] = Array.Empty<object?>(),
            })));
            Assert.IsNull(ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("agy", "acp", new Dictionary<string, object?> { ["command"] = "agy" })), "not its ACP server");

            // The CLI is not there: nothing is started.
            using var http = new HttpClient(new Refusing());
            var reading = await ConfiguredProviderUsage.ReadAsync(definition, root, http, default);
            Assert.AreEqual(AgentSubscriptionUsageReading.ToolMissing, reading.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CopilotSdkDeviceSignIn_ReadsOnlyTheAccountOfItsKeyAndHost()
    {
        var root = Directory.CreateTempSubdirectory("CodeAlta-provider-usage-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "auth", "copilot")).FullName;
            File.WriteAllText(Path.Combine(folder, "work.json"), """{"github_token":"device-token"}""");
            var definition = Sdk(new());
            Assert.AreEqual(CopilotDirectAuthSources.GitHubDeviceFlow, definition.AuthSource);
            Assert.AreEqual("GITHUB_TOKEN", definition.GitHubTokenEnv);
            using var http = new HttpClient(new Entitlement("api.github.com", "device-token"));
            Assert.AreEqual(AgentSubscriptionUsageReading.Ok, (await ConfiguredProviderUsage.ReadAsync(definition, root, http, default)).Status);

            using var refusing = new HttpClient(new Refusing());
            definition.GitHubEnterpriseUrl = "https://company.ghe.com";
            Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, (await ConfiguredProviderUsage.ReadAsync(definition, root, refusing, default)).Status);

            var cli = Sdk(new() { ["auth_source"] = "copilot-cli" });
            Assert.AreEqual("copilot-cli", cli.AuthSource);
            Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, (await ConfiguredProviderUsage.ReadAsync(cli, root, refusing, default)).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task CopilotSdkTokenSignIn_PrefersTheProviderEnvironment_AndNeverFallsBackToAnotherCredential()
    {
        var root = Directory.CreateTempSubdirectory("CodeAlta-provider-usage-").FullName;
        var variable = "CODEALTA_TEST_TOKEN_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(variable, "process-token");
            new LocalSecretStore(root).SetSecret("WORK_TOKEN", "provider-token", "test");
            var definition = Sdk(new()
            {
                ["enabled"] = false, ["auth_source"] = "github-token-env", ["github_token_env"] = variable,
                ["github_enterprise_url"] = "https://company.ghe.com", ["env"] = new Dictionary<string, object?> { [variable] = "${secret:WORK_TOKEN}" },
            });
            Assert.IsFalse(definition.Enabled);
            Assert.AreEqual(CopilotDirectAuthSources.GitHubTokenEnvironment, definition.AuthSource);
            using var provider = new HttpClient(new Entitlement("api.company.ghe.com", "provider-token"));
            Assert.AreEqual(AgentSubscriptionUsageReading.Ok, (await ConfiguredProviderUsage.ReadAsync(definition, root, provider, default)).Status);

            using var refusing = new HttpClient(new Refusing());
            definition.Env![variable] = "private-detail-${secret:NOT_SET}";
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ConfiguredProviderUsage.ReadAsync(definition, root, refusing, default));
            Assert.IsFalse(error.Message.Contains("private-detail", StringComparison.Ordinal));

            definition.Env.Clear();
            using var process = new HttpClient(new Entitlement("api.company.ghe.com", "process-token"));
            Assert.AreEqual(AgentSubscriptionUsageReading.Ok, (await ConfiguredProviderUsage.ReadAsync(definition, root, process, default)).Status);
            Environment.SetEnvironmentVariable(variable, null);
            var folder = Directory.CreateDirectory(Path.Combine(root, "auth", "copilot")).FullName;
            File.WriteAllText(Path.Combine(folder, "work.json"), """{"github_token":"previous-device-login","enterprise_domain":"company.ghe.com"}""");
            Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, (await ConfiguredProviderUsage.ReadAsync(definition, root, refusing, default)).Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Directory.Delete(root, recursive: true);
        }
    }

    private static CodeAltaProviderDocument Sdk(Dictionary<string, object?> settings)
        => ConfiguredProviderUsage.DescribePluginProvider(new CodeAltaExternalProvider("work", "copilot-sdk", settings))!;

    private sealed class Entitlement(string host, string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual($"https://{host}/copilot_internal/user", request.RequestUri?.AbsoluteUri);
            Assert.AreEqual($"Bearer {token}", request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"quota_snapshots":{"chat":{"unlimited":true}}}"""),
            });
        }
    }

    [TestMethod]
    public async Task AProviderWithoutASignIn_IsNotAsked()
    {
        var root = Directory.CreateTempSubdirectory("CodeAlta-provider-usage-").FullName;
        try
        {
            using var http = new HttpClient(new Refusing());

            var codex = await ConfiguredProviderUsage.ReadAsync(new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex" }, root, http, default);
            Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, codex.Status);
            var copilot = await ConfiguredProviderUsage.ReadAsync(new CodeAltaProviderDocument { ProviderKey = "copilot", ProviderType = "copilot" }, root, http, default);
            Assert.AreEqual(AgentSubscriptionUsageReading.SignedOut, copilot.Status);
            // A Copilot token of the environment has no GitHub account to ask the quotas of.
            var token = await ConfiguredProviderUsage.ReadAsync(
                new CodeAltaProviderDocument { ProviderKey = "copilot", ProviderType = "copilot", AuthSource = "copilot_token_env" }, root, http, default);
            Assert.AreEqual(AgentSubscriptionUsageReading.Unavailable, token.Status);

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => ConfiguredProviderUsage.ReadAsync(
                new CodeAltaProviderDocument { ProviderKey = "xai", ProviderType = "xai" }, root, http, default));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => ConfiguredProviderUsage.ReadAsync(
                new CodeAltaProviderDocument { ProviderKey = "codex", ProviderType = "codex" }, " ", http, default));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new AssertFailedException("No provider is asked: " + request.RequestUri + " " + HttpStatusCode.OK);
    }
}
