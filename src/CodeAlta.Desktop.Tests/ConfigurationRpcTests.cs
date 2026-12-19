using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugins;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class ConfigurationRpcTests
{
    [TestMethod]
    public async Task Snapshot_NeverTruncatesProviderIdentityAndRemainsBoundedWithoutFactories()
    {
        await using var providers = new ModelProviderRegistry();
        providers.RegisterOrReplace(new(new(new string('x', 257)), "First"),
            () => throw new AssertFailedException("Inventory cannot create a runtime."));
        for (var index = 0; index < 35; index++)
            providers.RegisterOrReplace(new(new($"provider-{index:00}"), $"Provider {index:00}"),
                () => throw new AssertFailedException("Inventory cannot create a runtime."));
        var result = new ConfigurationService(providers).Snapshot(new());
        Assert.IsTrue(result.ProvidersTruncated);
        Assert.HasCount(31, result.Providers);
        Assert.IsFalse(result.Providers.Any(provider => provider.Id == new string('x', 256)));
        Assert.IsTrue(result.Providers.All(provider => providers.ListProviders().Any(value => value.ProviderId.Value == provider.Id)));
    }

    [TestMethod]
    public async Task Snapshot_ProjectsConfiguredProvidersWithoutStartingThem()
    {
        await using var providers = new ModelProviderRegistry();
        providers.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("zeta"), "Zeta", "openai-chat")
        {
            IsEnabled = false,
            DefaultModelId = "zeta-1",
        }, static () => throw new AssertFailedException("Snapshot must not start a provider runtime."));
        providers.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("alpha"), "Alpha", "anthropic")
        {
            IsDefault = true,
            DefaultReasoningEffort = AgentReasoningEffort.High,
        }, static () => throw new AssertFailedException("Snapshot must not start a provider runtime."));
        await using var plugins = new PluginRuntimeManager();

        var result = new ConfigurationService(providers, plugins).Snapshot(new ConfigurationRequest());

        Assert.IsTrue(result.ProviderRuntimeAvailable);
        Assert.IsTrue(result.PluginRuntimeAvailable);
        Assert.HasCount(2, result.Providers);
        Assert.AreEqual("alpha", result.Providers[0].Id);
        Assert.AreEqual("anthropic", result.Providers[0].Type);
        Assert.IsTrue(result.Providers[0].IsDefault);
        Assert.AreEqual("High", result.Providers[0].DefaultReasoning);
        Assert.AreEqual("zeta-1", result.Providers[1].DefaultModel);
        Assert.IsFalse(result.Providers[1].Enabled);
        Assert.IsEmpty(result.Plugins);
        Assert.IsFalse(result.ProvidersTruncated);
        Assert.IsFalse(result.PluginsTruncated);
    }

    [TestMethod]
    public void Snapshot_ReportsUnavailableCatalogOnlyServices()
    {
        var result = new ConfigurationService().Snapshot(new ConfigurationRequest());

        Assert.IsFalse(result.ProviderRuntimeAvailable);
        Assert.IsFalse(result.PluginRuntimeAvailable);
        Assert.IsEmpty(result.Providers);
        Assert.IsEmpty(result.Plugins);
        Assert.IsFalse(result.ProvidersTruncated);
        Assert.IsFalse(result.PluginsTruncated);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("relative")]
    public void Snapshot_CatalogRootRequiresAnAbsoluteDirectory(string root) =>
        Assert.ThrowsExactly<ArgumentException>(() => new ConfigurationService(root));

    [TestMethod]
    public void Snapshot_ReadsCatalogConfigurationWithoutStartingProvidersOrPlugins()
    {
        var root = Path.Combine(Path.GetTempPath(), $"CodeAlta-desktop-configuration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "config.toml"), """
                [chat]
                default_provider = "alpha"

                [providers.alpha]
                type = "openai"
                display_name = "Alpha"
                model = "alpha-1"
                reasoning_effort = "high"

                [providers.off]
                type = "anthropic"
                enabled = false
                icon = " Flask-Conical "
                color = "#22B8CD"

                [plugins.mcp]
                enabled = true
                """);

            var result = new ConfigurationService(root).Snapshot(new ConfigurationRequest());

            // What every provider of the file is shown with, the disabled one included: its sessions keep its icon.
            CollectionAssert.AreEquivalent(
                new[] { new ConfigurationProviderBrand("alpha", "openai-chat", "Alpha", null, null), new ConfigurationProviderBrand("off", "anthropic", "off", "flask-conical", "#22B8CD") },
                result.ProviderBrands.ToArray());

            Assert.IsFalse(result.ProviderRuntimeAvailable);
            Assert.IsFalse(result.PluginRuntimeAvailable);
            Assert.HasCount(2, result.Providers);
            Assert.AreEqual("alpha", result.Providers[0].Id);
            Assert.AreEqual("alpha-1", result.Providers[0].DefaultModel);
            Assert.IsTrue(result.Providers[0].IsDefault);
            Assert.IsFalse(result.Providers[1].Enabled);
            Assert.HasCount(1, result.Plugins);
            Assert.AreEqual("mcp", result.Plugins[0].Id);
            Assert.AreEqual("Configured", result.Plugins[0].State);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Snapshot_MarksPluginProvidersWithCatalogs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"CodeAlta-desktop-configuration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "config.toml"), """
                [providers.with-catalog]
                type = "catalog-agent"

                [providers.disabled-agent]
                type = "catalog-agent"
                enabled = false

                [providers.no-catalog]
                type = "plain-agent"
                """);
            await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
            var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
            types.Attach(() =>
            [
                new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
                {
                    ProviderType = "catalog-agent",
                    DisplayName = "Catalog agent",
                    Catalog = new StubCatalog(),
                    CreateRuntime = static _ => throw new AssertFailedException("Snapshot must not start a provider runtime."),
                },
                new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
                {
                    ProviderType = "plain-agent",
                    DisplayName = "Plain agent",
                    CreateRuntime = static _ => throw new AssertFailedException("Snapshot must not start a provider runtime."),
                },
            ]);

            var result = new ConfigurationService(root) { PluginProviderTypes = types }.Snapshot(new ConfigurationRequest());

            Assert.IsTrue(result.ProviderBrands.Single(brand => brand.Key == "with-catalog").HasCatalog);
            Assert.IsFalse(result.ProviderBrands.Single(brand => brand.Key == "no-catalog").HasCatalog);
            Assert.IsFalse(result.ProviderBrands.Single(brand => brand.Key == "disabled-agent").HasCatalog);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubCatalog : CodeAlta.Plugins.Abstractions.IPluginProviderCatalog
    {
        public string Title => "Stub";
        public Task<CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot> ListAsync(bool refresh, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<CodeAlta.Plugins.Abstractions.PluginProviderInstallResult> InstallAsync(string entryId, IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string?> GetUpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, object?>> UpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
