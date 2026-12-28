using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Hosting.Tests;

[TestClass]
public sealed class PluginModelProviderTypesTests
{
    private const string Config = """
[chat]
default_provider = "agent-one"

[providers.codex]
type = "codex"
enabled = false

[providers.agent-one]
type = "fake-agent"
display_name = "Agent One"
model = "fast"
reasoning_effort = "high"
context_size = 872000
permission_mode = "acceptEdits"
command = "agent-one"

[providers.agent-off]
type = "fake-agent"
enabled = false

[providers.agent-broken]
type = "fake-agent"
command = ""

[providers.future]
type = "future-provider"
""";

    [TestMethod]
    public async Task RegisterOrReplace_RegistersTheProvidersOfAContributedType()
    {
        using var root = new TempRoot(Config);
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        PluginModelProviderContext? created = null;
        var contribution = CreateContribution(context =>
        {
            created = context;
            return new FakeRuntime(context.Descriptor);
        });
        types.Attach(() => [contribution]);
        var registry = new ModelProviderRegistry();

        var registered = types.RegisterOrReplace(registry, root.Store, root.Path, includeDisabled: false);

        var descriptor = registered.Single();
        Assert.AreEqual("agent-one", descriptor.ProviderId.Value);
        Assert.AreEqual("Agent One", descriptor.DisplayName);
        Assert.AreEqual("fake-agent", descriptor.ProviderType);
        Assert.IsTrue(descriptor.IsDefault);
        Assert.AreEqual("fast", descriptor.DefaultModelId);
        Assert.AreEqual(AgentReasoningEffort.High, descriptor.DefaultReasoningEffort);
        Assert.AreEqual(872_000L, descriptor.DefaultContextSize, "the size of the sessions whose model has it");
        Assert.AreEqual("acceptEdits", descriptor.DefaultPermissionMode);
        Assert.AreEqual(types.Signature, types.RegisteredSignature);
        Assert.IsNull(created, "the runtime is created at its first use");

        var runtime = await registry.GetOrCreateRuntimeAsync(descriptor.ProviderId);
        Assert.IsInstanceOfType<FakeRuntime>(runtime);
        Assert.AreEqual("agent-one", created!.Settings.GetString("command"));
        Assert.AreSame(endpoints, created.ToolEndpoints);
        Assert.AreEqual(root.Path, created.StateRootPath);

        var withDisabled = types.RegisterOrReplace(new ModelProviderRegistry(), root.Store, root.Path, includeDisabled: true);
        CollectionAssert.AreEquivalent(new[] { "agent-one", "agent-off" }, withDisabled.Select(static provider => provider.ProviderId.Value).ToArray());
        Assert.IsFalse(withDisabled.Single(static provider => provider.ProviderId.Value == "agent-off").IsEnabled);
    }

    [TestMethod]
    [DataRow(ModelOrder.Provider)]
    [DataRow(ModelOrder.NameVersion)]
    public async Task RegisterOrReplace_OrdersTheModelsAsTheTypeSays_UnlessTheProviderSaysOtherwise(ModelOrder typeOrder)
    {
        using var root = new TempRoot("""
[providers.unset]
type = "fake-agent"
command = "agent"

[providers.by-name]
type = "fake-agent"
command = "agent"
models_order = "Name"

[providers.unsorted]
type = "fake-agent"
command = "agent"
sort_models = false

[providers.sorted]
type = "fake-agent"
command = "agent"
sort_models = true

[providers.both]
type = "fake-agent"
command = "agent"
sort_models = false
models_order = "name_version"

[providers.future]
type = "fake-agent"
command = "agent"
models_order = "release_date"
""");
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var contribution = CreateContribution(static context => new FakeRuntime(context.Descriptor)) with { ModelOrder = typeOrder };
        types.Attach(() => [contribution]);

        var registered = types.RegisterOrReplace(new ModelProviderRegistry(), root.Store, root.Path, includeDisabled: false)
            .ToDictionary(static descriptor => descriptor.ProviderId.Value, static descriptor => descriptor.ModelOrder);

        Assert.AreEqual(typeOrder, registered["unset"]);
        Assert.AreEqual(ModelOrder.Name, registered["by-name"]);
        Assert.AreEqual(ModelOrder.Provider, registered["unsorted"]);
        Assert.AreEqual(ModelOrder.Name, registered["sorted"], "sort_models = true sorts by name, as it always did.");
        Assert.AreEqual(ModelOrder.NameVersion, registered["both"], "models_order comes first.");
        Assert.AreEqual(typeOrder, registered["future"], "An order this version does not know is left to the type.");
    }

    [TestMethod]
    public async Task Builder_RegistersPluginProvidersAfterTheBuiltInOnes_AndNothingWithoutThePlugin()
    {
        using var root = new TempRoot(Config);
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);

        Assert.AreEqual(0, ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(new ModelProviderRegistry(), root.Store, root.Path, null, types).Count);

        var contribution = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.Attach(() => [contribution]);
        var registered = ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(new ModelProviderRegistry(), root.Store, root.Path, null, types);

        CollectionAssert.AreEqual(new[] { "agent-one" }, registered.Select(static provider => provider.ProviderId.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, ConfiguredModelProviderRegistryBuilder.GetPermissionModes("FAKE-AGENT ", types).ToArray());
        Assert.AreEqual(0, ConfiguredModelProviderRegistryBuilder.GetPermissionModes("future-provider", types).Count);
    }

    [TestMethod]
    public async Task ApplyingPluginChangesKeepsUnchangedRuntimesAndUnregistersStoppedProviders()
    {
        using var root = new TempRoot(Config);
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        var registry = new ModelProviderRegistry();
        var owner = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        var key = new ModelProviderId("agent-one");
        types.Attach(() => [owner]);
        types.ApplyPluginChanges(registry, root.Store, root.Path);
        var first = registry.GetRegistrationVersion(key);
        Assert.AreNotEqual(0L, first);
        types.ApplyPluginChanges(registry, root.Store, root.Path);
        Assert.AreEqual(first, registry.GetRegistrationVersion(key));
        owner = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.ApplyPluginChanges(registry, root.Store, root.Path);
        Assert.AreNotEqual(first, registry.GetRegistrationVersion(key));
        types.Attach(static () => []);
        types.ApplyPluginChanges(registry, root.Store, root.Path);
        Assert.AreEqual(0L, registry.GetRegistrationVersion(key));
        Assert.IsEmpty(types.GetStoppingProviders());
    }

    [TestMethod]
    public void StoppingProviders_AreThoseOfAPluginThatStopsOrIsBuiltAgain()
    {
        using var root = new TempRoot(Config);
        var types = new PluginModelProviderTypes(new LoopbackHarnessToolEndpoints());
        var running = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.Attach(() => [running]);
        Assert.AreEqual(0, types.GetStoppingProviders().Count, "Nothing is registered yet.");
        types.RegisterOrReplace(new ModelProviderRegistry(), root.Store, root.Path, includeDisabled: false);

        // The providers a plugin gives, the ones its sessions run with.
        CollectionAssert.AreEqual(new[] { "agent-one" }, types.GetProvidersOf([running]).ToArray());
        Assert.AreEqual(0, types.GetProvidersOf([CreateContribution(static context => new FakeRuntime(context.Descriptor))]).Count);
        Assert.AreEqual(0, types.GetStoppingProviders().Count, "The plugin runs on.");

        // Built again: another contribution of the same type replaces the runtimes of its providers.
        var rebuilt = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.Attach(() => [rebuilt]);
        CollectionAssert.AreEqual(new[] { "agent-one" }, types.GetStoppingProviders().ToArray());
        types.RegisterOrReplace(new ModelProviderRegistry(), root.Store, root.Path, includeDisabled: false);
        Assert.AreEqual(0, types.GetStoppingProviders().Count);

        // Stopped: its providers go.
        types.Attach(static () => []);
        CollectionAssert.AreEqual(new[] { "agent-one" }, types.GetStoppingProviders().ToArray());
        types.RegisterOrReplace(new ModelProviderRegistry(), root.Store, root.Path, includeDisabled: false);
        Assert.AreEqual(0, types.GetStoppingProviders().Count);
        Assert.AreEqual(0, types.GetProvidersOf([running]).Count);
    }

    // The environment of a provider of a plugin names secrets of the machine (${secret:NAME}), as the CLI providers do: the runtime is
    // given their values, each told to the masking of the host first, while the settings written keep the reference.
    [TestMethod]
    public async Task TheRuntime_IsGivenTheValuesOfTheSecretsItsEnvironmentNames_AndAProviderWithoutThemIsLeftOut()
    {
        using var root = new TempRoot("""
[providers.agent-one]
type = "fake-agent"
command = "agent-one"
env = { OPENAI_API_KEY = "${secret:AGENT_KEY}", MODE = "fast" }

[providers.agent-two]
type = "fake-agent"
command = "agent-two"
env = { OPENAI_API_KEY = "${secret:MISSING_KEY}" }
""");
        new CodeAlta.Catalog.Secrets.LocalSecretStore(root.Path).SetSecret("AGENT_KEY", "sk-agent-123", "test");
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        PluginModelProviderContext? created = null;
        types.Attach(() => [CreateContribution(context => { created = context; return new FakeRuntime(context.Descriptor); })]);
        var told = new List<string>();
        var registry = new ModelProviderRegistry { SecretIssued = told.Add };

        var registered = types.RegisterOrReplace(registry, root.Store, root.Path, includeDisabled: false);

        CollectionAssert.AreEqual(new[] { "agent-one" }, registered.Select(static provider => provider.ProviderId.Value).ToArray(), "a secret that is not set leaves its provider out");
        _ = await registry.GetOrCreateRuntimeAsync(registered.Single().ProviderId);
        Assert.AreEqual("sk-agent-123", created!.Settings.GetMap("env")["OPENAI_API_KEY"]);
        Assert.AreEqual("fast", created.Settings.GetMap("env")["MODE"]);
        CollectionAssert.Contains(told, "sk-agent-123", "masked before the provider gets it");
        Assert.AreEqual("${secret:AGENT_KEY}", PluginModelProviderTypes.CreateSettings(root.Store.LoadGlobalExternalProviders()[0], null).GetMap("env")["OPENAI_API_KEY"],
            "the settings of the forms keep the reference");
    }

    [TestMethod]
    public void Signature_ChangesWithAnotherContribution()
    {
        var types = new PluginModelProviderTypes(new LoopbackHarnessToolEndpoints());
        var first = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.Attach(() => [first]);
        var before = types.Signature;
        types.Attach(() => [first]);
        Assert.AreEqual(before, types.Signature);
        var second = CreateContribution(static context => new FakeRuntime(context.Descriptor));
        types.Attach(() => [second]);
        Assert.AreNotEqual(before, types.Signature);
        Assert.AreSame(second, types.Find("Fake-Agent"));
        Assert.IsNull(types.Find("other"));
    }

    private static PluginModelProviderContribution CreateContribution(Func<PluginModelProviderContext, IAgentModelProviderRuntime> create)
        => new()
        {
            ProviderType = "fake-agent",
            DisplayName = "Fake agent",
            PermissionModes = ["default", "acceptEdits", "bypassPermissions"],
            Settings = [new PluginProviderSetting("command", "Command", PluginProviderSettingKind.Text)],
            Validate = static settings => settings.Values.ContainsKey("command") && settings.GetString("command") is null ? ["The command is empty."] : [],
            CreateRuntime = create,
        };

    // altacli registers its providers from the configuration file: one whose key a vault cannot give yet was left out there,
    // and the command line said the provider was not configured.
    [TestMethod]
    public async Task ProvidersOfTheConfigurationFile_WhoseSecretCannotBeGivenYet_AreRegisteredWaiting_WhereTheRegistryHasAWaiter()
    {
        using var root = new TempRoot("[providers.fixture]\ntype = \"anthropic\"\napi_key_secret = \"VAULT_KEY\"\n");
        await using var plain = new ModelProviderRegistry();
        Assert.AreEqual(0, ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(plain, root.Store, root.Path, null, null).Count);
        Assert.IsFalse(plain.TryGetProvider(new ModelProviderId("fixture"), out _), "without a waiter the provider is left out");

        await using var registry = new ModelProviderRegistry { SecretWaiter = new LockedVault() };
        Assert.AreEqual(0, ConfiguredModelProviderRegistryBuilder.RegisterConfiguredProviders(registry, root.Store, root.Path, null, null).Count, "a waiting provider does not run");
        Assert.IsTrue(registry.TryGetProvider(new ModelProviderId("fixture"), out var waiting));
        Assert.AreEqual("The provider fixture waits: its secret VAULT_KEY is kept in a vault, which is locked.", waiting.WaitsFor);
        var refused = await Assert.ThrowsExactlyAsync<ModelProviderWaitingException>(() => registry.WaitForProviderAsync(new ModelProviderId("fixture"), CancellationToken.None));
        Assert.AreEqual(waiting.WaitsFor, refused.Message, "what uses the provider is told why it is not ready");
    }

    private sealed class LockedVault : IProviderSecretWaiter
    {
        public string? WaitsFor(IReadOnlyCollection<string> names, string use) => $"its secret {names.First()} is kept in a vault, which is locked.";

        public Task<bool> WaitAsync(IReadOnlyCollection<string> names, string use, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot(string config)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), nameof(PluginModelProviderTypesTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            var options = new CatalogOptions { GlobalRoot = Path };
            File.WriteAllText(options.ConfigPath, config);
            Store = new CodeAltaConfigStore(options);
        }

        public string Path { get; }

        public CodeAltaConfigStore Store { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class FakeRuntime(ModelProviderDescriptor descriptor) : IAgentModelProviderRuntime
    {
        public ModelProviderDescriptor Descriptor { get; } = descriptor;

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "fake-agent",
            ProviderKey = descriptor.ProviderId.Value,
            DisplayName = descriptor.DisplayName,
            TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => throw new NotSupportedException();

        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new NotSupportedException();

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId });

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
