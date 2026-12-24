using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class GlobalConfigRpcTests
{
    private const string Epoch = "epoch-1";

    [TestMethod]
    public void WithoutAnOwnedHost_EveryOperationIsUnavailableButValidationStillWorks()
    {
        var service = new GlobalConfigService();
        Assert.AreEqual("unavailable", service.Read(new(Epoch)).Status);
        Assert.AreEqual("unavailable", service.Save(new(Epoch, "", "revision", false)).Status);
        Assert.IsTrue(service.Validate(new(CodeAltaConfigStore.GetDefaultGlobalConfigContent())).Valid);
    }

    [TestMethod]
    public async Task Validate_KnowsTheProviderTypesOfTheRunningPlugins()
    {
        const string content = """
[providers.cursor]
type = "fake-agent"
command = "cursor-agent"

[providers.future]
type = "future-provider"
""";
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        types.Attach(static () => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
        }]);

        // The type a plugin adds is not one of a newer version: only the type nothing knows is warned about.
        var result = new GlobalConfigService { PluginProviderTypes = types }.Validate(new(content));
        Assert.IsTrue(result.Valid);
        StringAssert.Contains(result.Warning, "providers.future");
        Assert.IsFalse(result.Warning!.Contains("cursor", StringComparison.Ordinal), result.Warning);
        // Without the plugins, the type is unknown too.
        StringAssert.Contains(new GlobalConfigService().Validate(new(content)).Warning, "providers.cursor");
    }

    [TestMethod]
    public async Task PluginProviderSignIn_StreamsThePromptOpensTheBrowserAndEnds()
    {
        const string content = """
[providers.codex-work]
type = "fake-agent"
""";
        await using var fixture = new Fixture(content);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        var account = new PromptingAccount();
        types.Attach(() => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."), Account = account,
        }]);
        var opened = new List<Uri>();
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            PluginProviderTypes = types,
            OpenSignInBrowser = uri => { opened.Add(uri); return true; },
        };

        var events = new List<GlobalConfigPluginSignInEvent>();
        await foreach (var item in service.SignInAsync(new(Epoch, "codex-work", "device"), CancellationToken.None)) events.Add(item);

        CollectionAssert.AreEqual(new[] { "prompt", "completed" }, events.Select(static item => item.Kind).ToArray());
        Assert.AreEqual("https://auth.example.com/device", events[0].Url);
        Assert.AreEqual("ABCD-1234", events[0].UserCode);
        Assert.IsTrue(events[0].BrowserOpened);
        Assert.AreEqual("ok", events[1].Status);
        Assert.AreEqual(new Uri("https://auth.example.com/device"), opened.Single());

        account.Failure = "The sign-in to ChatGPT did not complete: denied";
        events.Clear();
        await foreach (var item in service.SignInAsync(new(Epoch, "codex-work", "device"), CancellationToken.None)) events.Add(item);
        Assert.AreEqual("failed", events[^1].Kind);
        Assert.AreEqual("failed", events[^1].Status);
        Assert.AreEqual(account.Failure, events[^1].Message);

        events.Clear();
        await foreach (var item in service.SignInAsync(new("another", "codex-work", "device"), CancellationToken.None)) events.Add(item);
        Assert.AreEqual("stale_epoch", events.Single().Status);
    }

    [TestMethod]
    [DoNotParallelize] // Captures the log of the process.
    public async Task APluginProviderLeftOutForALockedVault_IsRegisteredOnceItsSecretCanBeGiven_AndTheOthersStay()
    {
        const string content = """
[providers.agent-work]
type = "fake-agent"

[providers.agent-work.env]
AGENT_TOKEN = "${secret:VAULT_KEY}"

[providers.agent-home]
type = "fake-agent"
""";
        await using var fixture = new Fixture(content);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        new CodeAlta.Catalog.Secrets.LocalSecretStore(root).Bind("VAULT_KEY", "personal", "op://Private/Agent/credential", "Private › Agent › credential", "tests");
        var vault = new OneSecretVault();
        fixture.Registry.BoundSecrets = vault;
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        var contribution = new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
        };
        types.Attach(() => [contribution]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch) { PluginProviderTypes = types };
        string[] Registered() => [.. fixture.Registry.ListProviders(includeDisabled: true).Select(static provider => provider.ProviderId.Value).Order(StringComparer.Ordinal)];

        // A provider left out is written to the log, as the host has one.
        var capture = new DesktopLogCapture();
        var config = new XenoAtom.Logging.LogManagerConfig();
        config.RootLogger.MinimumLevel = XenoAtom.Logging.LogLevel.Debug;
        config.RootLogger.Writers.Add(new DesktopCaptureLogWriter(capture));
        XenoAtom.Logging.LogManager.Initialize(config);
        ModelProviderDescriptor home;
        try
        {
            types.RegisterOrReplace(fixture.Registry, fixture.Store, root, includeDisabled: false);
            CollectionAssert.AreEqual(new[] { "agent-home" }, Registered(), "the vault is locked: the provider that needs it is left out");
            home = fixture.Registry.ListProviders(includeDisabled: true).Single();

            await service.ApplySecretsChangedAsync(["VAULT_KEY"]);
            CollectionAssert.AreEqual(new[] { "agent-home" }, Registered(), "still locked");

            vault.Unlocked = true;
            await service.ApplySecretsChangedAsync(["VAULT_KEY"]);
        }
        finally
        {
            // The loggers keep the levels of the last configuration once the log ends: the tests that run after this one must find them off.
            config.RootLogger.MinimumLevel = XenoAtom.Logging.LogLevel.None;
            config.ApplyChanges();
            XenoAtom.Logging.LogManager.Shutdown();
        }

        StringAssert.Contains(string.Join("\n", capture.Snapshot().Rows.Select(static row => row.Text)), "Skipped model provider key=agent-work");
        Assert.IsFalse(capture.Snapshot().Rows.Any(static row => row.Text.Contains("agent-token-value", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(new[] { "agent-home", "agent-work" }, Registered());
        Assert.AreSame(home, fixture.Registry.ListProviders(includeDisabled: true).Single(static provider => provider.ProviderId.Value == "agent-home"), "a provider that runs is not replaced");
        CollectionAssert.AreEquivalent(new[] { "agent-home", "agent-work" }, types.GetProvidersOf([contribution]).ToArray(), "its plugin owns it, and stops it with itself");
        Assert.AreEqual("provider agent-work", vault.Uses[^1]);
    }

    [TestMethod]
    [DoNotParallelize] // Initializes and shuts down the log of the process.
    public async Task AProviderWaitingForALockedVault_IsReplacedOnceItsSecretCanBeGiven_AndItsRunsGoOn()
    {
        const string content = """
[providers.work]
type = "openai-responses"
api_url = "https://provider.invalid/v1"
api_key_secret = "VAULT_KEY"
""";
        await using var fixture = new Fixture(content);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        new CodeAlta.Catalog.Secrets.LocalSecretStore(root).Bind("VAULT_KEY", "personal", "op://Private/Work/credential", "Private › Work › credential", "tests");
        var vault = new OneSecretVault();
        fixture.Registry.BoundSecrets = vault;
        fixture.Registry.SecretWaiter = new UnlockingWaiter(vault);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch);

        // The provider left out for its secret is written to the log, as the host has one.
        var config = new XenoAtom.Logging.LogManagerConfig();
        XenoAtom.Logging.LogManager.Initialize(config);
        try
        {
            CodeAlta.Hosting.ConfiguredModelProviderRegistryBuilder.RegisterOrReplaceConfiguredProviders(fixture.Registry, fixture.Store.LoadGlobalProviderDefinitions(includeDisabled: false), root, null);
            Assert.IsTrue(fixture.Registry.TryGetProvider(new ModelProviderId("work"), out var waiting), "the provider is listed while its vault is locked");
            StringAssert.Contains(waiting.WaitsFor, "locked");

            var run = fixture.Registry.WaitForProviderAsync(new ModelProviderId("work"), CancellationToken.None);
            await service.ApplySecretsChangedAsync(["VAULT_KEY"]);
            await run.WithinAsync(TestTime.Seconds(10));
        }
        finally
        {
            config.RootLogger.MinimumLevel = XenoAtom.Logging.LogLevel.None;
            config.ApplyChanges();
            XenoAtom.Logging.LogManager.Shutdown();
        }

        Assert.IsTrue(fixture.Registry.TryGetProvider(new ModelProviderId("work"), out var running));
        Assert.IsNull(running.WaitsFor, "the provider runs with the key the vault gave");
        Assert.IsNotNull(await fixture.Registry.CreateRuntimeAsync(new ModelProviderId("work")));
    }

    // Unlocks the vault when a run asks for it, as a prompt the user answers.
    private sealed class UnlockingWaiter(OneSecretVault vault) : CodeAlta.Agent.Runtime.IProviderSecretWaiter
    {
        public string? WaitsFor(IReadOnlyCollection<string> names, string use) => vault.Unlocked ? null : "its secret is kept in 1Password, which is locked.";

        public Task<bool> WaitAsync(IReadOnlyCollection<string> names, string use, CancellationToken cancellationToken)
        {
            vault.Unlocked = true;
            return Task.FromResult(true);
        }
    }

    private sealed class OneSecretVault : CodeAlta.Agent.Runtime.IBoundSecretSource
    {
        public bool Unlocked { get; set; }

        public List<string?> Uses { get; } = [];

        public CodeAlta.Agent.Runtime.BoundSecretRead ReadBound(string name, string? use)
        {
            Uses.Add(use);
            return Unlocked ? CodeAlta.Agent.Runtime.BoundSecretRead.Of("agent-token-value") : CodeAlta.Agent.Runtime.BoundSecretRead.Unavailable($"{name} is kept in 1Password, which is locked.");
        }

        public string? AuthorizeUse(string name, string? use) => null;
    }

    [TestMethod]
    public async Task SavePluginProvider_SavesTheContextSize_AndKeepsTheOtherValues()
    {
        const string content = """
[providers.codex-work]
type = "fake-agent"
command = "codex"
""";
        await using var fixture = new Fixture(content);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        types.Attach(static () => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
        }]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch) { PluginProviderTypes = types };
        GlobalConfigProvider Listed() => service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "codex-work");
        Assert.IsNull(Listed().ContextSize);

        GlobalConfigSaveResponse Save(int? size) => service.SavePluginProvider(new(Epoch, service.Providers(new(Epoch)).Revision, "codex-work", "codex-work", "fake-agent", true,
            null, null, null, null, false) { ContextSize = size });

        Assert.IsTrue(Save(872_000).Status is "ok" or "apply_failed");
        Assert.AreEqual(872_000, Listed().ContextSize);
        var written = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(written, "context_size = 872000");
        StringAssert.Contains(written, "command = \"codex\"", "the other values of the section are kept");
        Assert.AreEqual(872_000L, fixture.Registry.ListProviders(includeDisabled: true).Single(static provider => provider.ProviderId.Value == "codex-work").DefaultContextSize);

        Assert.IsTrue(Save(null).Status is "ok" or "apply_failed");
        Assert.IsNull(Listed().ContextSize, "Default removes the size");
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("context_size", StringComparison.Ordinal));

        // The rules of its models: written beside its values, listed, and given to the provider it registers.
        var rules = service.SavePluginProvider(new(Epoch, service.Providers(new(Epoch)).Revision, "codex-work", "codex-work", "fake-agent", true,
            null, null, null, null, false) { ModelsHide = ["regex:^gpt-4"], ModelsShow = ["gpt-4.1"] });
        Assert.IsTrue(rules.Status is "ok" or "apply_failed", rules.Message);
        CollectionAssert.AreEqual(new[] { "regex:^gpt-4" }, Listed().ModelsHide!.ToArray());
        CollectionAssert.AreEqual(new[] { "gpt-4.1" }, Listed().ModelsShow!.ToArray());
        var visibility = fixture.Registry.ListProviders(includeDisabled: true).Single(static provider => provider.ProviderId.Value == "codex-work").ModelVisibility;
        Assert.IsFalse(visibility.Shows("gpt-4o"));
        Assert.IsTrue(visibility.Shows("GPT-4.1"));
        Assert.AreEqual("invalid", service.SavePluginProvider(new(Epoch, service.Providers(new(Epoch)).Revision, "codex-work", "codex-work", "fake-agent", true,
            null, null, null, null, false) { ModelsShow = ["regex:["] }).Status);
    }

    [TestMethod]
    public async Task PluginProviderSignIn_PreparesTheProviderAgain_BeforeItSaysCompleted()
    {
        // The state of the provider (its account, its models) is read again once signed in: sessions and the list of
        // models see it at once, without a restart. A failed sign-in changes nothing.
        const string content = """
[providers.codex-work]
type = "fake-agent"
""";
        await using var fixture = new Fixture(content);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        var account = new PromptingAccount();
        types.Attach(() => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."), Account = account,
        }]);
        var refreshed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var events = new List<GlobalConfigPluginSignInEvent>();
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            PluginProviderTypes = types,
            OpenSignInBrowser = static _ => true,
            RefreshProviderAfterSignIn = async (key, _) =>
            {
                // Slower than the page: "completed" must still wait for it.
                await Task.Delay(50);
                refreshed.Enqueue(key);
            },
        };

        await foreach (var item in service.SignInAsync(new(Epoch, "codex-work", "device"), CancellationToken.None))
        {
            if (item.Kind == "completed") Assert.HasCount(1, refreshed, "the provider is prepared before the sign-in says it completed");
            events.Add(item);
        }

        Assert.AreEqual("completed", events[^1].Kind);
        CollectionAssert.AreEqual(new[] { "codex-work" }, refreshed.ToArray());

        account.Failure = "denied";
        events.Clear();
        await foreach (var item in service.SignInAsync(new(Epoch, "codex-work", "device"), CancellationToken.None)) events.Add(item);
        Assert.AreEqual("failed", events[^1].Kind);
        Assert.HasCount(1, refreshed, "a failed sign-in does not prepare the provider again");

        // A preparation that fails does not turn a sign-in that completed into a failure.
        account.Failure = null;
        events.Clear();
        var failing = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            PluginProviderTypes = types,
            OpenSignInBrowser = static _ => true,
            RefreshProviderAfterSignIn = static (_, _) => Task.FromException(new InvalidOperationException("probe failed")),
        };
        await foreach (var item in failing.SignInAsync(new(Epoch, "codex-work", "device"), CancellationToken.None)) events.Add(item);
        Assert.AreEqual("completed", events[^1].Kind);
    }

    [TestMethod]
    public async Task PluginReload_ListsTheModelsOfTheNewVersionOfItsProviders()
    {
        // A plugin built again registers its providers again: their list of models is the one of the new version, without
        // a restart or a test of the provider (#296).
        const string content = """
[providers.agent-work]
type = "fake-agent"
""";
        await using var fixture = new Fixture(content);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        CodeAlta.Plugins.Abstractions.PluginModelProviderContribution Version(params string[] models) => new()
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent",
            CreateRuntime = context => new ListingRuntime(context.Descriptor, [.. models.Select(static id => new AgentModelInfo(id))]),
        };
        var running = Version("kept", "dropped");
        types.Attach(() => [running]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch) { PluginProviderTypes = types };
        var initialization = new ModelProviderInitializationService(fixture.Registry);
        await service.ApplyPluginProviderChangesAsync();
        var provider = new ModelProviderId("agent-work");
        CollectionAssert.AreEqual(new[] { "kept", "dropped" }, (await initialization.GetModelsAsync(provider)).Select(static model => model.Id).ToArray());

        running = Version("kept");
        await service.ApplyPluginProviderChangesAsync();

        CollectionAssert.AreEqual(new[] { "kept" }, (await initialization.GetModelsAsync(provider)).Select(static model => model.Id).ToArray());
        await initialization.DrainAsync();
    }

    // A provider runtime that lists models and runs nothing.
    private sealed class ListingRuntime(ModelProviderDescriptor descriptor, IReadOnlyList<AgentModelInfo> models) : IAgentModelProviderRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public CodeAlta.Agent.Runtime.ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "fake-agent", ProviderKey = descriptor.ProviderId.Value, DisplayName = descriptor.DisplayName,
            TransportKind = CodeAlta.Agent.Runtime.AgentTransportKind.OpenAIResponses,
        };
        public CodeAlta.Agent.Runtime.IModelProviderModelCatalog? ModelCatalog => null;
        public CodeAlta.Agent.Runtime.AgentRuntimeProviderRegistration CreateProviderRegistration() => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = descriptor.ProviderId, Availability = ModelProviderAvailability.Ready, Models = models });
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task InstallPluginProvider_ShowsTheMessage_AndLogsTheWholeFailure()
    {
        // The dialog shows the message of the catalog; the log keeps what it does not show: the causes and the stack.
        await using var fixture = new Fixture();
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        types.Attach(static () => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-agent", DisplayName = "Fake agent", CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."), Catalog = new FailingCatalog(),
        }]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch) { PluginProviderTypes = types };
        var events = new List<GlobalConfigPluginInstallEvent>();

        var capture = new DesktopLogCapture();
        var config = new XenoAtom.Logging.LogManagerConfig();
        config.RootLogger.MinimumLevel = XenoAtom.Logging.LogLevel.Debug;
        config.RootLogger.Writers.Add(new DesktopCaptureLogWriter(capture));
        XenoAtom.Logging.LogManager.Initialize(config);
        try
        {
            await foreach (var item in service.InstallAsync(new(Epoch, "fake-agent", "fake"), CancellationToken.None)) events.Add(item);
        }
        finally
        {
            // The loggers keep the levels of the last configuration once the log ends: the tests that run after this
            // one, without a log, must find them off.
            config.RootLogger.MinimumLevel = XenoAtom.Logging.LogLevel.None;
            config.ApplyChanges();
            XenoAtom.Logging.LogManager.Shutdown();
        }

        Assert.AreEqual("install_failed", events.Single().Status);
        Assert.AreEqual(FailingCatalog.Message, events.Single().Message);
        var row = capture.Snapshot().Rows.Single(static row => row.Text.Contains("Fake agent could not be added", StringComparison.Ordinal));
        Assert.AreEqual("Error", row.Level);
        StringAssert.Contains(row.Text, "the entry 'fake' of Fake catalog");
        StringAssert.Contains(row.Text, "System.IO.IOException: locked by another process", "the cause the dialog does not show");
        StringAssert.Contains(row.Text, nameof(FailingCatalog), "where it was thrown");
        Assert.IsFalse(File.Exists(fixture.ConfigPath), "a failed install writes no provider");
    }

    // A catalog whose installation fails on the disk.
    private sealed class FailingCatalog : CodeAlta.Plugins.Abstractions.IPluginProviderCatalog
    {
        public const string Message = "Fake could not be unpacked (IOException 0x80070020: locked by another process)";

        public string Title => "Fake catalog";

        public Task<CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot> ListAsync(bool refresh, CancellationToken cancellationToken)
            => throw new NotSupportedException("Not listed in this test.");

        public async Task<CodeAlta.Plugins.Abstractions.PluginProviderInstallResult> InstallAsync(string entryId,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
        {
            await Task.Yield();
            throw new InvalidOperationException(Message, new IOException("locked by another process"));
        }

        public Task<string?> GetUpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<IReadOnlyDictionary<string, object?>> UpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => throw new NotSupportedException("Not updated in this test.");
    }

    // A sign-in that shows a device code, then ends, or fails.
    private sealed class PromptingAccount : CodeAlta.Plugins.Abstractions.IPluginProviderAccount
    {
        public string? Failure { get; set; }

        public Task<IReadOnlyList<CodeAlta.Plugins.Abstractions.PluginProviderSignInMethod>> GetSignInMethodsAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CodeAlta.Plugins.Abstractions.PluginProviderSignInMethod>>([new("device", "Sign in with a device code", null)]);

        public Task SignInAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, string methodId, CancellationToken cancellationToken)
            => throw new NotSupportedException("The window calls the sign-in that shows a prompt.");

        public async Task SignInAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, string methodId,
            Func<CodeAlta.Plugins.Abstractions.PluginProviderSignInPrompt, CancellationToken, ValueTask> onPrompt, CancellationToken cancellationToken)
        {
            await onPrompt(new(new Uri("https://auth.example.com/device"), "ABCD-1234", DateTimeOffset.UtcNow.AddMinutes(15)), cancellationToken); // not a limit
            if (Failure is { } failure) throw new InvalidOperationException(failure);
        }
    }

    [TestMethod]
    public async Task Read_ReturnsTheTemplateForAMissingFileAndRefusesAnotherEpoch()
    {
        await using var fixture = new Fixture();
        var read = fixture.Service.Read(new(Epoch));
        Assert.AreEqual("ok", read.Status);
        Assert.AreEqual(CodeAltaConfigStore.GetDefaultGlobalConfigContent(), read.Content);
        Assert.AreEqual(CodeAltaConfigStore.GetGlobalConfigRevision(read.Content!), read.Revision);
        Assert.IsFalse(File.Exists(fixture.ConfigPath), "Reading must not create the file.");
        Assert.AreEqual("stale_epoch", fixture.Service.Read(new("another")).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.Read(new(null)).Status);
    }

    [TestMethod]
    public async Task Validate_ReportsTheFirstDiagnosticWithoutWriting()
    {
        await using var fixture = new Fixture();
        var invalid = fixture.Service.Validate(new("[chat\n"));
        Assert.IsFalse(invalid.Valid);
        Assert.IsFalse(string.IsNullOrWhiteSpace(invalid.Message));
        Assert.IsFalse(fixture.Service.Validate(new(null)).Valid);
        Assert.IsFalse(fixture.Service.Validate(new(new string('#', GlobalConfigService.MaximumContentLength + 1))).Valid);
        Assert.IsFalse(File.Exists(fixture.ConfigPath));
    }

    [TestMethod]
    public async Task Save_WritesValidContentOnlyForTheRevisionThatWasRead()
    {
        await using var fixture = new Fixture();
        var read = fixture.Service.Read(new(Epoch));
        var edited = read.Content + "\n# edited in the desktop\n";

        Assert.AreEqual("stale_epoch", fixture.Service.Save(new("another", edited, read.Revision, false)).Status);
        Assert.AreEqual("invalid", fixture.Service.Save(new(Epoch, "[chat\n", read.Revision, false)).Status);
        Assert.AreEqual("conflict", fixture.Service.Save(new(Epoch, edited, "not-the-revision", false)).Status);
        Assert.AreEqual("too_large", fixture.Service.Save(new(Epoch, new string('#', GlobalConfigService.MaximumContentLength + 1), read.Revision, false)).Status);
        Assert.IsFalse(File.Exists(fixture.ConfigPath), "Refused saves must not write.");

        var saved = fixture.Service.Save(new(Epoch, edited, read.Revision, false));
        Assert.AreEqual("ok", saved.Status);
        Assert.AreEqual(CodeAltaConfigStore.GetGlobalConfigRevision(edited), saved.Revision);
        Assert.AreEqual(0, saved.ProvidersApplied);
        Assert.AreEqual(edited, File.ReadAllText(fixture.ConfigPath));

        // The editor's revision is now stale: an external change (or a second save) is a conflict.
        Assert.AreEqual("conflict", fixture.Service.Save(new(Epoch, edited + "#", read.Revision, false)).Status);
        File.WriteAllText(fixture.ConfigPath, edited + "\n# changed elsewhere\n");
        Assert.AreEqual("conflict", fixture.Service.Save(new(Epoch, edited + "#", saved.Revision, false)).Status);
    }

    [TestMethod]
    public async Task FreeDisplayName_TellsAnAddedAgentApartFromAProviderOfTheSameName()
    {
        await using var fixture = new Fixture();
        fixture.Registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("copilot"), "Copilot", "copilot"),
            () => throw new AssertFailedException("Naming a provider must not create a runtime."));

        Assert.AreEqual("Copilot (ACP)", fixture.Service.FreeDisplayName("Copilot", "ACP"));
        Assert.AreEqual("copilot (ACP)", fixture.Service.FreeDisplayName("copilot", "ACP"), "Names are compared without case.");
        Assert.AreEqual("Cursor", fixture.Service.FreeDisplayName("Cursor", "ACP"));
        Assert.AreEqual("Copilot", fixture.Service.FreeDisplayName("Copilot", null), "A type without a tag keeps the name.");
    }

    [TestMethod]
    public async Task Save_CanApplyProvidersAndUnregistersTheOnesNoLongerConfigured()
    {
        await using var fixture = new Fixture();
        fixture.Registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("removed-provider"), "Removed", "openai-chat"),
            () => throw new AssertFailedException("Applying configuration must not create a runtime."));
        var read = fixture.Service.Read(new(Epoch));

        var saved = fixture.Service.Save(new(Epoch, read.Content, read.Revision, true));

        Assert.AreEqual("ok", saved.Status);
        var registered = fixture.Registry.ListProviders(includeDisabled: true);
        Assert.AreEqual(saved.ProvidersApplied, registered.Count);
        Assert.IsFalse(registered.Any(provider => provider.ProviderId.Value == "removed-provider"));
    }

    private const string ProvidersConfig = """
        [chat]
        default_provider = "local"

        [providers.local]
        display_name = "Local"
        type = "openai-chat"
        model = "model-a"
        api_key = "secret-value"
        api_url = "http://127.0.0.1:9999/v1"
        network_timeout_seconds = 77

        [providers.spare]
        enabled = false
        type = "anthropic"
        api_key_env = "SPARE_KEY"
        """;

    [TestMethod]
    public async Task Providers_ListsDefinitionsWithoutSecretsAndWithTheConfiguredDefault()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));

        Assert.AreEqual("ok", listed.Status);
        Assert.AreEqual("local", listed.DefaultProvider);
        Assert.AreEqual("local", listed.StartingProvider, "The configured default is enabled: a new session starts with it.");
        Assert.AreEqual(CodeAltaConfigStore.GetGlobalConfigRevision(File.ReadAllText(fixture.ConfigPath)), listed.Revision);
        var local = listed.Providers.Single(provider => provider.Key == "local");
        Assert.IsTrue(local.Enabled);
        Assert.IsTrue(local.HasApiKey);
        Assert.AreEqual("Local", local.DisplayName);
        Assert.AreEqual("model-a", local.Model);
        var spare = listed.Providers.Single(provider => provider.Key == "spare");
        Assert.IsFalse(spare.Enabled);
        Assert.IsFalse(spare.HasApiKey);
        Assert.IsNull(spare.DisplayName, "A value the file does not set stays unset.");
        Assert.AreEqual("anthropic", spare.Type);
        Assert.IsFalse(listed.ToString()!.Contains("secret-value", StringComparison.Ordinal));
        CollectionAssert.Contains(listed.ProviderTypes.ToArray(), "openai-chat");
        CollectionAssert.Contains(listed.ReasoningEfforts.ToArray(), "xhigh");
        Assert.AreEqual("stale_epoch", fixture.Service.Providers(new("another")).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().Providers(new(Epoch)).Status);
    }

    [TestMethod]
    public async Task SessionTitles_AreReadFromAndSavedToTheConfigurationFile()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        Assert.AreEqual(new GlobalConfigSessionTitlesResponse("ok", "model"), fixture.Service.SessionTitles(new(Epoch)));

        Assert.AreEqual(new GlobalConfigSessionTitlesResponse("ok", "last_message"), fixture.Service.SaveSessionTitles(new(Epoch, "last_message")));
        Assert.AreEqual(new GlobalConfigSessionTitlesResponse("ok", "last_message"), fixture.Service.SessionTitles(new(Epoch)));
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "[sessions]");
        StringAssert.Contains(text, "title = \"last_message\"");
        StringAssert.Contains(text, "sk-kept", "The other settings stay.");

        // The default is the absence of the setting.
        Assert.AreEqual("ok", fixture.Service.SaveSessionTitles(new(Epoch, "model")).Status);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("[sessions]", StringComparison.Ordinal));

        foreach (var mode in new[] { "summary", "", null })
            Assert.AreEqual(new GlobalConfigSessionTitlesResponse("invalid", null), fixture.Service.SaveSessionTitles(new(Epoch, mode)));
        Assert.AreEqual("stale_epoch", fixture.Service.SessionTitles(new("another")).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.SaveSessionTitles(new("another", "first_prompt")).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().SessionTitles(new(Epoch)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().SaveSessionTitles(new(Epoch, "first_prompt")).Status);
        Assert.AreEqual("model", fixture.Service.SessionTitles(new(Epoch)).Mode, "A refused save changes nothing.");
    }

    [TestMethod]
    public async Task ModelTiers_AreReadAndSavedWithTheModelEachGives()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        var empty = ReadTiers(fixture.Service, new(Epoch));
        Assert.AreEqual("ok", empty.Status);
        CollectionAssert.AreEqual(new[] { "complex", "standard", "quick" }, empty.Tiers.Select(static list => list.Tier).ToArray());
        Assert.IsTrue(empty.Tiers.All(static list => list.Targets.Count == 0 && list.Choice is null));
        Assert.AreEqual(new ModelFallbackSetting(false, true, true, false, 5), empty.Fallback);

        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            ProviderStates = () =>
            [
                new ModelProviderStateSnapshot
                {
                    Descriptor = new ModelProviderDescriptor(new ModelProviderId("codex"), "Codex"),
                    Availability = ModelProviderAvailability.Ready,
                    Models = [new AgentModelInfo("gpt-6.1", "GPT-6.1", SupportedReasoningEfforts: [AgentReasoningEffort.High, AgentReasoningEffort.XHigh])],
                },
            ],
        };
        var saved = SaveTiers(service, new(Epoch,
        [
            new("complex", [new("claude-code", "opus", ["High", "XHigh"]), new("codex", "gpt-6.1", ["XHigh"])]),
            new("quick", [new("claude-code", "haiku", [])]),
        ], new(true, true, false, true, 3)));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        Assert.AreEqual(new ModelFallbackSetting(true, true, false, true, 3), saved.Fallback, "The resume after a limit is saved with the fallback.");
        // Claude Code is not ready: the complex tier gives the next target.
        Assert.AreEqual(new ModelTierChoiceItem("codex", "gpt-6.1", "XHigh", "Codex", "GPT-6.1"), saved.Tiers[0].Choice);
        Assert.IsNull(saved.Tiers[2].Choice);
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "\"claude-code:opus@high,xhigh\"");
        StringAssert.Contains(text, "on = [\"quota\"]");
        StringAssert.Contains(text, "resume = true");
        StringAssert.Contains(text, "max_resumes = 3");
        StringAssert.Contains(text, "sk-kept", "The other settings stay.");
        CollectionAssert.AreEqual(new[] { "High", "XHigh" }, ReadTiers(service, new(Epoch)).Tiers[0].Targets[0].Reasoning.ToArray());

        // What is not a target is refused with what is wrong, and nothing is written.
        var refused = SaveTiers(service, new(Epoch, [new("quick", [new("claude-code", "haiku", ["Huge"])])], new(false, true, true, false, 5)));
        Assert.AreEqual(("invalid", "'Huge' is not a reasoning effort."), (refused.Status, refused.Message));
        Assert.AreEqual("invalid", SaveTiers(service, new(Epoch, [new("quick", [new("", "haiku", [])])], new(false, true, true, false, 5))).Status);
        Assert.AreEqual("invalid", SaveTiers(service, new(Epoch, [new("invalid_tier", [])], new(false, true, true, false, 5))).Status);
        StringAssert.Contains(SaveTiers(service, new(Epoch, [new("quick", [new("a", "m", []), new("A", "M", [])])], new(false, true, true, false, 5))).Message, "listed twice");
        Assert.AreEqual(text, File.ReadAllText(fixture.ConfigPath));

        // Tiers the file writes wrong are said, and shown as none.
        File.WriteAllText(fixture.ConfigPath, "[models.tiers]\nquick = [\"haiku\"]\n");
        var invalid = ReadTiers(service, new(Epoch));
        Assert.AreEqual("invalid", invalid.Status);
        StringAssert.Contains(invalid.Message, "models.tiers.quick[1]");
        Assert.IsTrue(invalid.Tiers.All(static list => list.Targets.Count == 0));

        // Saving the tiers repairs them, and keeps Adaptive, which could not be read while they were wrong.
        File.WriteAllText(fixture.ConfigPath, "[models.tiers]\nquick = [\"haiku\"]\n\n[models.adaptive]\nlevel = \"max\"\n\n[models.adaptive.medium]\nmodel = \"codex:gpt-6.1-sol@low\"\n");
        Assert.AreEqual("invalid", ReadTiers(service, new(Epoch)).Status);
        var repaired = SaveTiers(service, new(Epoch, [new("quick", [new("claude-code", "haiku", ["High"])])], new(false, true, true, false, 5)));
        Assert.AreEqual("ok", repaired.Status);
        Assert.AreEqual("haiku", repaired.Tiers.Single(static list => list.Tier == "quick").Targets.Single().ModelId);
        Assert.AreEqual("max", repaired.Adaptive!.Level);
        Assert.AreEqual("gpt-6.1-sol", repaired.Adaptive.Levels.Single().Model.ModelId);

        Assert.AreEqual("stale_epoch", ReadTiers(service, new("another")).Status);
        Assert.AreEqual("unavailable", ReadTiers(new GlobalConfigService(), new(Epoch)).Status);
    }

    [TestMethod]
    public async Task ModelTiers_ArePending_WhileAProviderOfTheirModelsIsStillPrepared()
    {
        // The providers are prepared once the window shows: its first reading finds them not ready yet (#367).
        await using var fixture = new Fixture("""
            [models.tiers]
            standard = ["custom:glm-5.3@high"]

            [models.adaptive]
            level = "medium"

            [models.adaptive.medium]
            model = "other:mimo@high"
            """);
        var states = new Dictionary<string, ModelProviderAvailability> { ["custom"] = ModelProviderAvailability.Probing, ["other"] = ModelProviderAvailability.Ready };
        ModelProviderStateSnapshot State(string key) => new()
        {
            Descriptor = new ModelProviderDescriptor(new ModelProviderId(key), key),
            Availability = states[key],
            Models = states[key] == ModelProviderAvailability.Ready ? [new AgentModelInfo("glm-5.3"), new AgentModelInfo("mimo")] : [],
        };
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            ProviderStates = () => [State("custom"), State("other")],
        };

        var starting = ReadTiers(service, new(Epoch));
        Assert.AreEqual("ok", starting.Status, starting.Message);
        Assert.IsNull(starting.Tiers[1].Choice);
        Assert.IsTrue(starting.Pending, "The standard tier can give a model once its provider is ready.");

        states["custom"] = ModelProviderAvailability.Ready;
        var ready = ReadTiers(service, new(Epoch));
        Assert.AreEqual("glm-5.3", ready.Tiers[1].Choice?.ModelId);
        Assert.IsFalse(ready.Pending);

        // The model of a level of Adaptive counts too; a provider that failed is not waited for.
        states["other"] = ModelProviderAvailability.Unknown;
        Assert.IsTrue(ReadTiers(service, new(Epoch)).Pending);
        states["other"] = ModelProviderAvailability.Failed;
        Assert.IsFalse(ReadTiers(service, new(Epoch)).Pending);

        // A provider that gets ready while a reply is made: the reply is read from one state of the providers, so a
        // tier without a model is always pending.
        states["custom"] = ModelProviderAvailability.Probing;
        var calls = 0;
        var racing = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            ProviderStates = () =>
            {
                if (calls++ == 1) states["custom"] = ModelProviderAvailability.Ready;
                return [State("custom"), State("other")];
            },
        };
        var raced = ReadTiers(racing, new(Epoch));
        Assert.IsTrue(raced.Tiers[1].Choice is not null || raced.Pending, "A tier without a model in a reply that is not pending is never read again.");
    }

    [TestMethod]
    public async Task Adaptive_IsSetUpWithItsLevelsAndTakenOut_ReadWithTheTiers_AndKeptWhenTheTiersAreSaved()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        var service = fixture.Service;
        var none = ReadTiers(service, new(Epoch));
        Assert.IsNull(none.Adaptive);
        Assert.IsFalse(none.AdaptiveReady);

        // Set up without a level: it is saved, and cannot be chosen yet.
        var empty = await service.SaveAdaptiveAsync(new(Epoch, new AdaptiveSetting("medium", [])), CancellationToken.None);
        Assert.AreEqual("ok", empty.Status, empty.Message);
        Assert.AreEqual(0, empty.Adaptive!.Levels.Count);
        Assert.IsFalse(empty.AdaptiveReady);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "[models.adaptive]");

        var medium = new AdaptiveLevelSetting("medium", new("codex", "gpt-6.1-sol", ["Low"]), [new("claude-code", "sonnet", ["High"])]);
        var set = await service.SaveAdaptiveAsync(new(Epoch, new AdaptiveSetting("max", [medium])), CancellationToken.None);
        Assert.AreEqual("ok", set.Status, set.Message);
        Assert.IsTrue(set.AdaptiveReady);
        Assert.AreEqual("max", set.Adaptive!.Level);
        var level = set.Adaptive.Levels.Single();
        Assert.AreEqual("medium", level.Level);
        Assert.AreEqual("gpt-6.1-sol", level.Model.ModelId);
        CollectionAssert.AreEqual(new[] { "Low" }, level.Model.Reasoning.ToArray());
        Assert.AreEqual("sonnet", level.Critics.Single().ModelId);
        var content = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(content, "[models.adaptive.medium]");
        StringAssert.Contains(content, "model = \"codex:gpt-6.1-sol@low\"");

        var tiers = SaveTiers(service, new(Epoch,
            [new("complex", [new("claude-code", "opus", ["XHigh"])]), new("quick", [new("claude-code", "haiku", ["High"])])],
            new(false, true, true, false, 5)));
        Assert.AreEqual("sonnet", tiers.Adaptive!.Levels.Single().Critics.Single().ModelId, "Saving the tiers keeps Adaptive.");

        // A model with two efforts, a level that is none, or too many critics is refused with what is wrong.
        var twoEfforts = await service.SaveAdaptiveAsync(new(Epoch, new AdaptiveSetting("medium",
            [medium with { Model = new("codex", "gpt-6.1-sol", ["Low", "High"]) }])), CancellationToken.None);
        Assert.AreEqual("invalid", twoEfforts.Status);
        StringAssert.Contains(twoEfforts.Message, "models.adaptive.medium.model");
        Assert.AreEqual("invalid", (await service.SaveAdaptiveAsync(new(Epoch, new AdaptiveSetting("medium", [medium with { Level = "huge" }])), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await service.SaveAdaptiveAsync(new(Epoch, new AdaptiveSetting("medium",
            [medium with { Critics = [.. Enumerable.Repeat(new ModelTierTargetItem("claude-code", "sonnet", []), 4)] }])), CancellationToken.None)).Status);

        var removed = await service.SaveAdaptiveAsync(new(Epoch, null), CancellationToken.None);
        Assert.IsNull(removed.Adaptive);
        Assert.DoesNotContain("adaptive", File.ReadAllText(fixture.ConfigPath));
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "claude-code:opus@xhigh", "Taking Adaptive out keeps the tiers.");
        Assert.AreEqual("stale_epoch", (await service.SaveAdaptiveAsync(new("another", null), CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task AdaptiveOfASpace_CanBeCustomizedAndReset_WithoutChangingItsTiersOrTheGlobalSettings()
    {
        await using var fixture = new Fixture("""
            [providers.codex]
            type = "codex"
            spaces = ["personal"]

            [models.adaptive.medium]
            model = "claude:sonnet"
            critics = ["codex:sol@high"]

            [models.adaptive.high]
            model = "codex:sol"
            """);
        var global = File.ReadAllText(fixture.ConfigPath);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        var spaces = new SpaceCatalog(new ProjectCatalog(new CatalogOptions { GlobalRoot = root }));
        Assert.IsTrue((await spaces.CreateAsync("Business")).Succeeded);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch)
        {
            Spaces = spaces,
            ProviderStates = () =>
            [
                new ModelProviderStateSnapshot
                {
                    Descriptor = new ModelProviderDescriptor(new ModelProviderId("claude"), "Claude") { ModelVisibility = ModelVisibility.Parse(["hidden"], null) },
                    Availability = ModelProviderAvailability.Ready,
                    Models = [new AgentModelInfo("sonnet"), new AgentModelInfo("opus")],
                },
                new ModelProviderStateSnapshot
                {
                    Descriptor = new ModelProviderDescriptor(new ModelProviderId("codex"), "Codex"),
                    Availability = ModelProviderAvailability.Ready,
                    Models = [new AgentModelInfo("sol"), new AgentModelInfo("gpt-6.2-sol")],
                },
            ],
            SessionSpace = (_, _) => Task.FromResult<SessionSpaceRecord?>(new("business", null)),
        };
        var session = new GlobalConfigModelTiersRequest(Epoch) { SessionId = "session" };
        var inherited = ReadTiers(service, session);
        Assert.AreEqual("global", inherited.AdaptiveSource);
        Assert.IsTrue(inherited.AdaptiveProposal!.All(level => level.Model.ProviderKey == "claude"
            && level.Critics.All(critic => critic.ProviderKey == "claude")));
        Assert.IsTrue(ReadTiers(service, new(Epoch)).AdaptiveProposal!.Any(level => level.Model.ProviderKey == "codex"));
        Assert.AreEqual(0, inherited.Adaptive!.Levels.Single().Critics.Count);
        Assert.AreEqual(2, ReadTiers(service, new(Epoch)).Adaptive!.Levels.Count);
        Task<GlobalConfigModelTiersResponse> Save(AdaptiveSetting? adaptive)
            => service.SaveAdaptiveAsync(new(Epoch, adaptive) { SpaceId = "business" }, CancellationToken.None);
        var max = new AdaptiveLevelSetting("max", new("claude", "opus", ["High"]), [new("claude", "sonnet", [])]);
        var own = await Save(new("max", [max]));
        Assert.AreEqual(("ok", "space", "global", true), (own.Status, own.AdaptiveSource, own.Source, own.AdaptiveReady));
        Assert.AreEqual("max", ReadTiers(service, session).Adaptive!.Level);
        Assert.AreEqual("invalid", (await Save(new("max", [max with { Critics = [new("codex", "sol", [])] }]))).Status);
        Assert.AreEqual("invalid", (await Save(new("max", [max with { Model = new("codex", "sol", []) }]))).Status);
        Assert.AreEqual("invalid", (await Save(new("max", [max with { Critics = [new("claude", "hidden", [])] }]))).Status);
        Assert.AreEqual("invalid", (await Save(new("max", [max with { Model = new("claude", "missing", []) }]))).Status);
        Assert.AreEqual("invalid", (await Save(new("max", [max, max]))).Status);
        var tiers = SaveTiers(service, new(Epoch, [new("quick", [new("claude", "sonnet", [])])], new(true, true, true, false, 5)) { SpaceId = "business" });
        Assert.AreEqual("opus", tiers.Adaptive!.Levels.Single().Model.ModelId);
        var empty = await Save(new("medium", []));
        Assert.AreEqual(("space", false), (empty.AdaptiveSource, empty.AdaptiveReady));
        Assert.IsFalse(ReadTiers(service, session).AdaptiveReady);
        var reset = await Save(null);
        Assert.AreEqual(("global", true, "space"), (reset.AdaptiveSource, reset.AdaptiveReady, reset.Source));
        Assert.IsTrue(reset.Fallback!.Enabled);
        Assert.DoesNotContain("adaptive:", File.ReadAllText(Path.Combine(root, "spaces", "business.md")));
        Assert.AreEqual(global, File.ReadAllText(fixture.ConfigPath));
        Assert.AreEqual("not_found", (await service.SaveAdaptiveAsync(new(Epoch, null) { SpaceId = "missing" }, default)).Status);
    }

    [TestMethod]
    public async Task ModelTiersOfASpace_ReplaceTheGlobalOnes_AndTakeOnlyTheProvidersOfTheSpace()
    {
        await using var fixture = new Fixture("""
            [providers.codex]
            type = "codex"
            spaces = ["personal"]

            [models.tiers]
            standard = ["codex:gpt-6.1@high", "claude-code:opus@medium"]

            [[models.custom_tiers]]
            name = "review"
            label = "Review"
            description = "Review the change"
            models = ["claude-code:haiku"]
            """);
        var spaces = new SpaceCatalog(new ProjectCatalog(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(fixture.ConfigPath)! }));
        Assert.IsTrue((await spaces.CreateAsync("Business")).Succeeded);
        Assert.IsTrue((await spaces.CreateAsync("Personal")).Succeeded);
        ModelProviderStateSnapshot Ready(string key, params string[] models) => new()
        {
            Descriptor = new ModelProviderDescriptor(new ModelProviderId(key), key),
            Availability = ModelProviderAvailability.Ready,
            Models = [.. models.Select(static model => new AgentModelInfo(model))],
        };
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch)
        {
            ProviderStates = () => [Ready("codex", "gpt-6.1"), Ready("claude-code", "opus", "haiku")],
            Spaces = spaces,
            SessionSpace = (sessionId, _) => Task.FromResult<SessionSpaceRecord?>(sessionId == "s1" ? new SessionSpaceRecord("business", null) : null),
        };

        // Codex is a provider of Personal only: Business takes the next target of the global tier.
        Assert.AreEqual("codex", ReadTiers(service, new(Epoch)).Tiers[1].Choice?.ProviderKey);
        var business = ReadTiers(service, new(Epoch) { SpaceId = "business" });
        Assert.AreEqual(("ok", "global", "business"), (business.Status, business.Source, business.SpaceId));
        Assert.AreEqual("claude-code", business.Tiers[1].Choice?.ProviderKey);
        Assert.AreEqual("claude-code", ReadTiers(service, new(Epoch) { SessionId = "s1" }).Tiers[1].Choice?.ProviderKey, "A session is read as its space.");
        Assert.AreEqual("codex", ReadTiers(service, new(Epoch) { SpaceId = "personal" }).Tiers[1].Choice?.ProviderKey);

        Assert.AreEqual(("review", "Review", "Review the change", false),
            (business.Tiers[3].Tier, business.Tiers[3].Label, business.Tiers[3].Description, business.Tiers[3].BuiltIn));
        Assert.IsTrue(business.Tiers[1].BuiltIn);

        // Tiers of its own, in the file of the space; the settings keep theirs.
        var global = File.ReadAllText(fixture.ConfigPath);
        var own = SaveTiers(service, new(Epoch,
            [new("quick", [new("claude-code", "haiku", ["Low"])]), new("work-review", []) { Label = "Work review" }],
            new(false, true, true, false, 5)) { SpaceId = "business" });
        Assert.AreEqual(("ok", "space"), (own.Status, own.Source), own.Message);
        Assert.AreEqual(0, own.Tiers[1].Targets.Count, "The tiers of a space replace the global ones, also where it sets none.");
        Assert.AreEqual("haiku", own.Tiers[2].Choice?.ModelId);
        Assert.AreEqual(("work-review", "Work review"), (own.Tiers[3].Tier, own.Tiers[3].Label));
        Assert.AreEqual(global, File.ReadAllText(fixture.ConfigPath));
        StringAssert.Contains(File.ReadAllText(Path.Combine(Path.GetDirectoryName(fixture.ConfigPath)!, "spaces", "business.md")), "claude-code:haiku@low");
        Assert.AreEqual("space", ReadTiers(service, new(Epoch) { SessionId = "s1" }).Source);

        // Back to the global tiers.
        var back = SaveTiers(service, new(Epoch, [], new(false, true, true, false, 5)) { SpaceId = "business", UseGlobal = true });
        Assert.AreEqual(("ok", "global"), (back.Status, back.Source));
        Assert.AreEqual("review", back.Tiers[3].Tier);
        Assert.IsFalse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(fixture.ConfigPath)!, "spaces", "business.md")).Contains("haiku", StringComparison.Ordinal));

        Assert.AreEqual("not_found", ReadTiers(service, new(Epoch) { SpaceId = "nowhere" }).Status);
        Assert.AreEqual("not_found", ReadTiers(service, new(Epoch) { SessionId = "unknown" }).Status);
        Assert.AreEqual("not_found", SaveTiers(service, new(Epoch, [new("quick", [])], new(false, true, true, false, 5)) { SpaceId = "nowhere" }).Status);
    }

    [TestMethod]
    public async Task FallbackOfASpace_IsSavedWithItsTiers_AndTheGlobalOneStaysUntilItIsChanged()
    {
        await using var fixture = new Fixture("""
            [providers.work-claude]
            type = "claude-code"
            spaces = ["business"]

            [models.tiers]
            standard = ["claude-code:opus@medium"]

            [models.fallback]
            enabled = true
            """);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        var spaces = new SpaceCatalog(new ProjectCatalog(new CatalogOptions { GlobalRoot = root }));
        Assert.IsTrue((await spaces.CreateAsync("Business")).Succeeded);
        var file = Path.Combine(root, "spaces", "business.md");
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch) { Spaces = spaces };
        var global = File.ReadAllText(fixture.ConfigPath);
        var usual = new ModelFallbackSetting(true, true, true, false, 5);
        Assert.AreEqual(usual, ReadTiers(service, new(Epoch) { SpaceId = "business" }).Fallback, "A space with the usual settings has the global fallback.");

        // Customizing with the global fallback writes tiers only: the space follows the global fallback.
        ModelTierList[] tiers = [new("standard", [new("work-claude", "opus", ["High"]), new("claude-code", "opus", ["High"])])];
        var own = SaveTiers(service, new(Epoch, tiers, usual) { SpaceId = "business" });
        Assert.AreEqual(("ok", "space"), (own.Status, own.Source), own.Message);
        Assert.AreEqual(usual, own.Fallback);
        Assert.IsFalse(File.ReadAllText(file).Contains("fallback", StringComparison.Ordinal));
        StringAssert.Contains(File.ReadAllText(file), "work-claude:opus@high");

        // Changed there, the space has its own fallback, kept once it is the same as the global one again.
        var quotaOnly = new ModelFallbackSetting(true, true, false, false, 5);
        Assert.AreEqual(quotaOnly, SaveTiers(service, new(Epoch, tiers, quotaOnly) { SpaceId = "business" }).Fallback);
        StringAssert.Contains(File.ReadAllText(file), "fallback:");
        Assert.AreEqual(quotaOnly, ReadTiers(service, new(Epoch) { SpaceId = "business" }).Fallback);
        Assert.AreEqual(usual, ReadTiers(service, new(Epoch)).Fallback, "The global fallback is the same.");
        Assert.AreEqual(global, File.ReadAllText(fixture.ConfigPath));
        Assert.AreEqual(usual, SaveTiers(service, new(Epoch, tiers, usual) { SpaceId = "business" }).Fallback);
        StringAssert.Contains(File.ReadAllText(file), "fallback:");
        Assert.AreEqual(usual with { Enabled = false }, SaveTiers(service, new(Epoch, tiers, usual with { Enabled = false }) { SpaceId = "business" }).Fallback);
        Assert.AreEqual(usual, ReadTiers(service, new(Epoch)).Fallback);

        // The usual settings again: neither tiers nor fallback stay in the file.
        var back = SaveTiers(service, new(Epoch, [], usual) { SpaceId = "business", UseGlobal = true });
        Assert.AreEqual(("ok", "global"), (back.Status, back.Source));
        Assert.AreEqual(usual, back.Fallback);
        Assert.IsFalse(File.ReadAllText(file).Contains("new_sessions", StringComparison.Ordinal));

        // A space file with one invalid custom tier keeps the valid ones, reports invalid, and repairs on save.
        File.WriteAllText(file, """
            ---
            name: Business
            order: 1
            new_sessions:
              custom_tiers:
                - name: work-review
                  label: Work review
                  models: ["work-claude:opus@high"]
                - name: -bad
                  models: ["not-a-target"]
            ---
            """);
        var invalidSpace = ReadTiers(service, new(Epoch) { SpaceId = "business" });
        Assert.AreEqual(("invalid", "space"), (invalidSpace.Status, invalidSpace.Source));
        StringAssert.Contains(invalidSpace.Message, "new_sessions.custom_tiers[2].name");
        Assert.IsTrue(invalidSpace.Tiers.Any(static list => list.Tier == "work-review" && list.Targets.Count == 1));
        var repairedSpace = SaveTiers(service, new(Epoch, [.. invalidSpace.Tiers], usual) { SpaceId = "business" });
        Assert.AreEqual(("ok", "space"), (repairedSpace.Status, repairedSpace.Source), repairedSpace.Message);
        Assert.IsNull(repairedSpace.Message);
        Assert.IsTrue(repairedSpace.Tiers.Any(static list => list.Tier == "work-review" && list.Targets.Count == 1));
    }

    [TestMethod]
    public async Task Providers_ReportWhatBlankFieldsFallBackTo()
    {
        await using var fixture = new Fixture("""
            [providers.anthropic]
            enabled = false
            type = "anthropic"

            [providers.codex]
            enabled = false
            type = "codex"
            model = "gpt-custom"

            [providers.openai]
            enabled = false
            type = "anthropic"

            [providers.local]
            enabled = false
            type = "openai-chat"
            """);
        var listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("ok", listed.Status);
        GlobalConfigProviderDefaults Defaults(string key) => listed.Providers.Single(provider => provider.Key == key).Defaults;

        // The built-in template entry with the same key and adapter type. Its model and reasoning effort are not
        // defaults: a provider left without a model starts with the first one it lists.
        Assert.AreEqual(new GlobalConfigProviderDefaults("Anthropic", null, null, null, "CODEALTA_ANTHROPIC_API_KEY"), Defaults("anthropic"));
        // The template, completed by what the type fills in; a written value does not change its default.
        Assert.AreEqual(new GlobalConfigProviderDefaults("Codex", null, null, "https://api.openai.com/v1", null), Defaults("codex"));
        Assert.AreEqual("gpt-custom", listed.Providers.Single(static provider => provider.Key == "codex").Model);
        // A template entry of another adapter type describes a different provider: only the key remains as the name.
        Assert.AreEqual(new GlobalConfigProviderDefaults("openai", null, null, null, null), Defaults("openai"));
        Assert.AreEqual(new GlobalConfigProviderDefaults("local", null, null, null, null), Defaults("local"));

        CollectionAssert.AreEqual(listed.ProviderTypes.ToArray(), listed.TypeDefaults.Select(static entry => entry.Type).ToArray());
        GlobalConfigProviderDefaults Type(string type) => listed.TypeDefaults.Single(entry => entry.Type == type).Defaults;
        Assert.AreEqual(new GlobalConfigProviderDefaults("Codex", null, null, "https://api.openai.com/v1", null), Type("codex"));
        Assert.AreEqual(new GlobalConfigProviderDefaults("Copilot", null, null, null, null), Type("copilot"));
        Assert.AreEqual(new GlobalConfigProviderDefaults("xAI Grok", null, null, null, null), Type("xai"));
        foreach (var type in new[] { "openai-chat", "openai-responses", "azure-openai", "anthropic", "google-genai", "vertex-ai", "mistral" })
            Assert.AreEqual(new GlobalConfigProviderDefaults(null, null, null, null, null), Type(type), type);

        Assert.AreEqual(0, fixture.Service.Providers(new("another")).TypeDefaults.Count);
        Assert.AreEqual(0, new GlobalConfigService().Providers(new(Epoch)).TypeDefaults.Count);
    }

    [TestMethod]
    public async Task BuiltInProviders_ThatTheConfigurationLacks_AreOfferedAndAddedAsCodeAltaShipsThem()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n\n[providers.Anthropic]\nenabled = false\ntype = \"anthropic\"\n");
        var listed = fixture.Service.Providers(new(Epoch));

        var offered = listed.BuiltIn.ToDictionary(static entry => entry.Key);
        Assert.IsFalse(offered.ContainsKey("openai") || offered.ContainsKey("anthropic"), "What the configuration has, whatever the case of its key, is not offered again.");
        Assert.AreEqual(new GlobalConfigBuiltInProvider("claude-code", "claude-code", "Claude Code"), offered["claude-code"]);
        Assert.AreEqual(("openai-chat", "DeepSeek"), (offered["deepseek"].Type, offered["deepseek"].Name));
        CollectionAssert.AreEqual(listed.BuiltIn.Select(static entry => entry.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(), listed.BuiltIn.Select(static entry => entry.Name).ToArray());
        Assert.AreEqual(0, fixture.Service.Providers(new("another")).BuiltIn.Count);

        Assert.AreEqual("conflict", fixture.Service.AddBuiltInProvider(new(Epoch, "stale", "deepseek")).Status);
        Assert.AreEqual("invalid", fixture.Service.AddBuiltInProvider(new(Epoch, listed.Revision, "no-such-provider")).Status);
        Assert.AreEqual("invalid", fixture.Service.AddBuiltInProvider(new(Epoch, listed.Revision, "OpenAI")).Status, "A provider that is there is not replaced.");
        Assert.AreEqual("invalid", fixture.Service.AddBuiltInProvider(new(Epoch, listed.Revision, " ")).Status);

        var added = fixture.Service.AddBuiltInProvider(new(Epoch, listed.Revision, "deepseek"));
        Assert.AreEqual("ok", added.Status, added.Message);
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "[providers.deepseek]");
        StringAssert.Contains(text, "api_key = \"sk-kept\"", "The other providers stay as they were.");
        var after = fixture.Service.Providers(new(Epoch));
        var deepseek = after.Providers.Single(static provider => provider.Key == "deepseek");
        var shipped = CodeAltaConfigStore.LoadDefaultProviderDefinitions().Single(static provider => provider.ProviderKey == "deepseek");
        Assert.AreEqual(("openai-chat", false, "DeepSeek", shipped.ApiUrl, shipped.ApiKeyEnv), (deepseek.Type, deepseek.Enabled, deepseek.EffectiveName, deepseek.EffectiveApiUrl, deepseek.ApiKeyEnv),
            "It is added with its endpoint and the variable of its key, disabled until the user gives it a credential.");
        Assert.IsFalse(after.BuiltIn.Any(static entry => entry.Key == "deepseek"));
    }

    [TestMethod]
    public async Task ProviderOfANewerVersion_IsReportedLeftOut_AndKeptWhenProvidersAreSaved()
    {
        // 1.2.0 with the file of 1.3.0: the type it did not know made it refuse the whole configuration.
        const string newer = ProvidersConfig + """

            [providers.future]
            type = "future-provider"
            launch_command = "future --serve"
            """;
        await using var fixture = new Fixture(newer);

        var validation = fixture.Service.Validate(new(newer));
        Assert.IsTrue(validation.Valid);
        StringAssert.Contains(validation.Warning, "providers.future");
        Assert.IsNull(fixture.Service.Validate(new(ProvidersConfig)).Warning);

        var listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEqual(new[] { new GlobalConfigUnsupportedProvider("future", "future-provider") }, listed.Unsupported.ToArray());
        CollectionAssert.AreEquivalent(new[] { "local", "spare" }, listed.Providers.Select(static provider => provider.Key).ToArray());

        // The providers this version knows are registered; the other is not, and nothing fails for it.
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "Local renamed", "model-b", "high", "http://127.0.0.1:9999/v1", null, null, false);
        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit, false, true));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        Assert.IsFalse(fixture.Registry.ListProviders(includeDisabled: true).Any(static provider => provider.ProviderId.Value == "future"));
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "[providers.future]");
        StringAssert.Contains(text, "type = \"future-provider\"");
        StringAssert.Contains(text, "launch_command = \"future --serve\"");
        StringAssert.Contains(text, "Local renamed");

        // Its key is taken: a provider added under it would be written into its section.
        var after = fixture.Service.Providers(new(Epoch));
        var taken = fixture.Service.SaveProvider(new(Epoch, after.Revision, null, edit with { Key = "future" }, false, false));
        Assert.AreEqual("invalid", taken.Status);
        StringAssert.Contains(taken.Message, "providers.future");
        Assert.AreEqual(text, File.ReadAllText(fixture.ConfigPath));
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheIconAndItsColor_AndLeavesThemOutWhenTheyFollowTheProvider()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        Assert.IsTrue(listed.Providers.All(static provider => provider.Icon is null && provider.Color is null));
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "Local", "model-a", null, "http://127.0.0.1:9999/v1", null, null, false);

        // What is not the name of an icon or a color is refused, and nothing is written.
        foreach (var refused in new[] { edit with { Icon = "two words" }, edit with { Icon = new string('a', 65) }, edit with { Color = "red" }, edit with { Color = "#12345" }, edit with { Color = "#gggggg" } })
            Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", refused, false, false)).Status, refused.Icon + refused.Color);
        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "Refused edits must not write.");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { Icon = " Flask-Conical ", Color = " #22B8CD " }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "icon = \"flask-conical\"");
        StringAssert.Contains(text, "color = \"#22B8CD\"");
        StringAssert.Contains(text, "secret-value", "The other settings of the provider are kept.");
        var after = fixture.Service.Providers(new(Epoch));
        var local = after.Providers.Single(static provider => provider.Key == "local");
        Assert.AreEqual(("flask-conical", "#22B8CD"), (local.Icon, local.Color));
        Assert.IsNull(after.Providers.Single(static provider => provider.Key == "spare").Icon);

        // An edit of something else keeps them only when it sends them: the form always does. Blank takes them out.
        var cleared = fixture.Service.SaveProvider(new(Epoch, after.Revision, "local", edit with { Icon = " ", Color = "" }, false, false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        text = File.ReadAllText(fixture.ConfigPath);
        Assert.IsFalse(text.Contains("icon =", StringComparison.Ordinal) || text.Contains("color =", StringComparison.Ordinal), text);
        // The short form of a color is one too.
        Assert.AreEqual("ok", fixture.Service.SaveProvider(new(Epoch, cleared.Revision, "local", edit with { Color = "#0af" }, false, false)).Status);
    }

    [TestMethod]
    public async Task CodeMode_IsOnByDefault_OffIsWritten_AndOnRemovesItsTable()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        var read = fixture.Service.CodeModeSettings(new(Epoch));
        Assert.AreEqual("ok", read.Status);
        Assert.AreEqual("on", read.Mode, "no setting is on");
        CollectionAssert.AreEqual(new[] { "off", "on", "only" }, read.Modes.ToArray());

        Assert.AreEqual("off", fixture.Service.SaveCodeModeSettings(new(Epoch, "off")).Mode);
        Assert.AreEqual("off", fixture.Service.CodeModeSettings(new(Epoch)).Mode);
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "mode = \"off\"");
        StringAssert.Contains(text, "sk-kept", "The other settings stay.");
        Assert.AreEqual("only", fixture.Service.SaveCodeModeSettings(new(Epoch, "only")).Mode);

        Assert.AreEqual("on", fixture.Service.SaveCodeModeSettings(new(Epoch, "on")).Mode);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("[code_mode]", StringComparison.Ordinal), "on is the absence of the setting");
        Assert.AreEqual("invalid", fixture.Service.SaveCodeModeSettings(new(Epoch, null)).Status);
        Assert.AreEqual("invalid", fixture.Service.SaveCodeModeSettings(new(Epoch, "sometimes")).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.CodeModeSettings(new("another")).Status);
    }

    [TestMethod]
    public async Task CodeMode_OfAProviderAndItsModels_IsSaved_AndListed()
    {
        await using var fixture = new Fixture("[providers.copilot]\nenabled = true\ntype = \"openai-responses\"\ndisplay_name = \"Copilot\"\napi_key = \"sk-kept\"\n");
        var first = fixture.Service.CodeModeProvider(new(Epoch, "copilot"));
        Assert.AreEqual(("ok", null, "on", 0), (first.Status, first.Provider, first.AllSessions, first.Models.Count), "a provider without a mode follows every session: on");

        Assert.AreEqual("ok", fixture.Service.SaveCodeModeScope(new(Epoch, "copilot", null, "only")).Status);
        Assert.AreEqual("ok", fixture.Service.SaveCodeModeScope(new(Epoch, "copilot", "claude-haiku-4.5", "off")).Status);
        Assert.AreEqual("off", fixture.Service.SaveCodeModeSettings(new(Epoch, "off")).Mode);
        var read = fixture.Service.CodeModeProvider(new(Epoch, "copilot"));
        Assert.AreEqual(("only", "off"), (read.Provider, read.AllSessions));
        CollectionAssert.AreEqual(new[] { "claude-haiku-4.5:off" }, read.Models.Select(static model => $"{model.ModelId}:{model.Mode}").ToArray());
        CollectionAssert.AreEqual(new[] { "copilot:Copilot:-:only", "copilot:Copilot:claude-haiku-4.5:off" },
            fixture.Service.CodeModeSettings(new(Epoch)).Scopes.Select(static scope => $"{scope.ProviderKey}:{scope.ProviderName}:{scope.ModelId ?? "-"}:{scope.Mode}").ToArray());
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "sk-kept", "nothing else of the provider changes");

        Assert.AreEqual("ok", fixture.Service.SaveCodeModeScope(new(Epoch, "copilot", "claude-haiku-4.5", null)).Status);
        Assert.AreEqual("ok", fixture.Service.SaveCodeModeScope(new(Epoch, "copilot", null, null)).Status);
        Assert.AreEqual(0, fixture.Service.CodeModeSettings(new(Epoch)).Scopes.Count);
        Assert.AreEqual("not_found", fixture.Service.SaveCodeModeScope(new(Epoch, "missing", null, "on")).Status);
        Assert.AreEqual("invalid", fixture.Service.SaveCodeModeScope(new(Epoch, "copilot", null, "sometimes")).Status);
        Assert.AreEqual("not_found", fixture.Service.CodeModeProvider(new(Epoch, "missing")).Status);
    }

    [TestMethod]
    public async Task PromptSuggestions_AreOnByDefault_AndSavedBesideTheTitleOfTheSessions()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        Assert.AreEqual(new GlobalConfigPromptSuggestionSettingsResponse("ok", true), fixture.Service.PromptSuggestionSettings(new(Epoch)));

        Assert.AreEqual("ok", fixture.Service.SaveSessionTitles(new(Epoch, "last_message")).Status);
        Assert.AreEqual(new GlobalConfigPromptSuggestionSettingsResponse("ok", false), fixture.Service.SavePromptSuggestionSettings(new(Epoch, false)));
        Assert.AreEqual(new GlobalConfigPromptSuggestionSettingsResponse("ok", false), fixture.Service.PromptSuggestionSettings(new(Epoch)));
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "prompt_suggestions = false");
        StringAssert.Contains(text, "title = \"last_message\"", "The two settings of the sessions share their table.");
        StringAssert.Contains(text, "sk-kept", "The other settings stay.");

        // Each keeps the other: the title back to its default leaves the suggestions off, and the reverse.
        Assert.AreEqual("ok", fixture.Service.SaveSessionTitles(new(Epoch, "model")).Status);
        Assert.IsFalse(fixture.Service.PromptSuggestionSettings(new(Epoch)).Enabled);
        Assert.AreEqual("ok", fixture.Service.SaveSessionTitles(new(Epoch, "first_prompt")).Status);
        Assert.AreEqual(new GlobalConfigPromptSuggestionSettingsResponse("ok", true), fixture.Service.SavePromptSuggestionSettings(new(Epoch, true)));
        Assert.AreEqual("first_prompt", fixture.Service.SessionTitles(new(Epoch)).Mode);

        // The default is the absence of the setting.
        Assert.AreEqual("ok", fixture.Service.SaveSessionTitles(new(Epoch, "model")).Status);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("[sessions]", StringComparison.Ordinal));

        Assert.AreEqual("stale_epoch", fixture.Service.PromptSuggestionSettings(new("another")).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.SavePromptSuggestionSettings(new("another", false)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().PromptSuggestionSettings(new(Epoch)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().SavePromptSuggestionSettings(new(Epoch, false)).Status);
        Assert.IsTrue(fixture.Service.PromptSuggestionSettings(new(Epoch)).Enabled, "A refused save changes nothing.");
    }

    [TestMethod]
    public async Task ClaudeCodeConversations_AreListedByDefault_TheChoiceIsSaved_AndOnlyOfferedWithAProviderThatSharesThem()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        // Without a provider that shares its conversations, the choice would change nothing: the page does not offer it.
        Assert.AreEqual(new GlobalConfigClaudeCodeConversationSettingsResponse("no_provider", true), fixture.Service.ClaudeCodeConversationSettings(new(Epoch)));
        fixture.Registry.RegisterOrReplace(new ModelProviderDescriptor(new("claude-fixture"), "Claude Code", "claude-code") { SharesConversations = true },
            static () => throw new InvalidOperationException("Not started."));
        Assert.AreEqual(new GlobalConfigClaudeCodeConversationSettingsResponse("ok", true), fixture.Service.ClaudeCodeConversationSettings(new(Epoch)));

        Assert.AreEqual(new GlobalConfigClaudeCodeConversationSettingsResponse("ok", false), fixture.Service.SaveClaudeCodeConversationSettings(new(Epoch, false)));
        Assert.IsFalse(fixture.Store.LoadGlobalClaudeCodeConversations());
        Assert.AreEqual(new GlobalConfigPromptSuggestionSettingsResponse("ok", false), fixture.Service.SavePromptSuggestionSettings(new(Epoch, false)));
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "claude_code_conversations = false");
        StringAssert.Contains(text, "prompt_suggestions = false", "The settings of the sessions share their table.");
        StringAssert.Contains(text, "sk-kept", "The other settings stay.");

        // The default is the absence of the setting.
        Assert.AreEqual(new GlobalConfigClaudeCodeConversationSettingsResponse("ok", true), fixture.Service.SaveClaudeCodeConversationSettings(new(Epoch, true)));
        Assert.AreEqual("ok", fixture.Service.SavePromptSuggestionSettings(new(Epoch, true)).Status);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("[sessions]", StringComparison.Ordinal));

        Assert.AreEqual("stale_epoch", fixture.Service.ClaudeCodeConversationSettings(new("another")).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.SaveClaudeCodeConversationSettings(new("another", false)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().ClaudeCodeConversationSettings(new(Epoch)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().SaveClaudeCodeConversationSettings(new(Epoch, false)).Status);
        Assert.IsTrue(fixture.Store.LoadGlobalClaudeCodeConversations(), "A refused save changes nothing.");
    }

    [TestMethod]
    public async Task SpaceAttribution_CopiesGlobalOnce_UpdatesOneFieldAtATime_AndCanInheritAgain()
    {
        await using var fixture = new Fixture("");
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        var spaces = new SpaceCatalog(new ProjectCatalog(new CatalogOptions { GlobalRoot = root }));
        Assert.IsTrue((await spaces.CreateAsync("Work")).Succeeded);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch) { Spaces = spaces };
        var global = new AttributionSettings(false, "Assisted-by: Global", true, "Sign this.");
        fixture.Store.SaveGlobalAttributionSettings(global);
        var read = new SpaceAttributionRequest(Epoch, "work");
        var copy = new SaveSpaceAttributionRequest(Epoch, "work", false, null, null, null, null);
        Task<SpaceAttributionResponse> Save(SaveSpaceAttributionRequest request) => service.SaveSpaceAttributionAsync(request, CancellationToken.None);

        Assert.AreEqual(SpaceAttributionResponse.Of(global, null), await service.SpaceAttributionAsync(read, CancellationToken.None));
        Assert.AreEqual(SpaceAttributionResponse.Of(global, global), await Save(copy));
        fixture.Store.SaveGlobalAttributionSettings(AttributionSettings.Default);
        Assert.AreEqual(SpaceAttributionResponse.Of(AttributionSettings.Default, global), await service.SpaceAttributionAsync(read, CancellationToken.None));
        Assert.AreEqual("ok", (await Save(copy with { CoAuthor = true, CoAuthorTrailer = "  Assisted-by: Work  " })).Status);
        var changed = await Save(copy with { ExternalWriting = false, ExternalWritingInstruction = "" });
        var custom = new AttributionSettings(true, "Assisted-by: Work", false, AttributionSettings.DefaultExternalWritingInstruction);
        Assert.AreEqual(SpaceAttributionResponse.Of(AttributionSettings.Default, custom), changed);

        Assert.AreEqual("invalid", (await Save(copy with { ExternalWritingInstruction = "two\nlines" })).Status);
        Assert.AreEqual("stale_epoch", (await Save(copy with { ExpectedEpoch = "old" })).Status);
        Assert.AreEqual("not_found", (await Save(copy with { SpaceId = "missing" })).Status);
        Assert.AreEqual(changed, await service.SpaceAttributionAsync(read, CancellationToken.None));
        Assert.AreEqual(AttributionSettings.Default, fixture.Store.LoadGlobalAttributionSettings());
        Assert.AreEqual(SpaceAttributionResponse.Of(AttributionSettings.Default, null), await Save(copy with { UseGlobal = true }));
        Assert.IsNull((await spaces.GetAsync("work"))!.Settings.Attribution);
    }

    [TestMethod]
    public async Task Attribution_SavesWhatTheRequestGives_KeepsTheRest_AndSaysWhyATextIsRefused()
    {
        await using var fixture = new Fixture("[providers.openai]\nenabled = true\ntype = \"openai-responses\"\napi_key = \"sk-kept\"\n");
        var read = fixture.Service.AttributionSettings(new(Epoch));
        Assert.AreEqual(GlobalConfigAttributionSettingsResponse.Of("ok", AttributionSettings.Default), read);
        Assert.AreEqual((AttributionSettings.DefaultCoAuthorTrailer, AttributionSettings.DefaultExternalWritingInstruction), (read.DefaultCoAuthorTrailer, read.DefaultExternalWritingInstruction));

        // One choice at a time: the others stay.
        const string trailer = "Assisted-by: Contoso Agent <agents@contoso.example>";
        Assert.AreEqual("ok", fixture.Service.SaveAttributionSettings(new(Epoch, null, trailer, null, null)).Status);
        var saved = fixture.Service.SaveAttributionSettings(new(Epoch, null, null, false, null));
        Assert.AreEqual(("ok", true, trailer, false, AttributionSettings.DefaultExternalWritingInstruction),
            (saved.Status, saved.CoAuthor, saved.CoAuthorTrailer, saved.ExternalWriting, saved.ExternalWritingInstruction));
        Assert.AreEqual(saved, fixture.Service.AttributionSettings(new(Epoch)));
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "sk-kept", "The other settings stay.");

        // A text that is refused leaves the file as it was, and the page is told why.
        var refused = fixture.Service.SaveAttributionSettings(new(Epoch, false, "two\nlines", null, null));
        Assert.AreEqual(("invalid", true, trailer), (refused.Status, refused.CoAuthor, refused.CoAuthorTrailer));
        StringAssert.Contains(refused.Message, "one line");

        // An empty text is the one of CodeAlta.
        Assert.AreEqual(GlobalConfigAttributionSettingsResponse.Of("ok", AttributionSettings.Default),
            fixture.Service.SaveAttributionSettings(new(Epoch, true, "", true, "")));
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("[commits]", StringComparison.Ordinal));

        Assert.AreEqual("stale_epoch", fixture.Service.SaveAttributionSettings(new("another", false, null, null, null)).Status);
        Assert.AreEqual("unavailable", new GlobalConfigService().AttributionSettings(new(Epoch)).Status);
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheChoiceForAnthropicApiKeyOfClaudeCode_AndOfNoOtherType()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("claude", "claude-code", true, null, null, null, null, null, null, true);

        Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { AnthropicApiKey = "ask" }, false, false)).Status);
        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "A refused edit must not write.");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { AnthropicApiKey = " ignore " }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "anthropic_api_key = \"ignore\"");
        var after = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("ignore", after.Providers.Single(static provider => provider.Key == "claude").AnthropicApiKey);
        Assert.IsNull(after.Providers.Single(static provider => provider.Key == "local").AnthropicApiKey);

        // Blank follows the answer Claude Code saved: the setting is taken out.
        var blank = fixture.Service.SaveProvider(new(Epoch, after.Revision, "claude", edit with { AnthropicApiKey = " " }, false, false));
        Assert.AreEqual("ok", blank.Status, blank.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("anthropic_api_key", StringComparison.Ordinal));

        // A type that does not run Claude Code does not keep it.
        var use = fixture.Service.SaveProvider(new(Epoch, blank.Revision, "claude", edit with { AnthropicApiKey = "use" }, false, false));
        Assert.AreEqual("ok", use.Status, use.Message);
        var retyped = fixture.Service.SaveProvider(new(Epoch, use.Revision, "claude",
            edit with { Type = "anthropic", ApiKeyEnv = "CODEALTA_ANTHROPIC_API_KEY", ClearApiKey = false, AnthropicApiKey = "use" }, false, false));
        Assert.AreEqual("ok", retyped.Status, retyped.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("anthropic_api_key", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_KeepsNativeSubagentsOfClaudeCode_AndOfNoOtherType()
    {
        await using var fixture = new Fixture("""
            [providers.claude]
            type = "claude-code"
            native_subagents = true
            """);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("claude", "claude-code", true, "Claude", null, null, null, null, null, true);

        var kept = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "claude", edit, false, false));
        Assert.AreEqual("ok", kept.Status, kept.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "native_subagents = true");

        var retyped = fixture.Service.SaveProvider(new(Epoch, kept.Revision, "claude",
            edit with { Type = "anthropic", ApiKeyEnv = "CODEALTA_ANTHROPIC_API_KEY", ClearApiKey = false }, false, false));
        Assert.AreEqual("ok", retyped.Status, retyped.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("native_subagents", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheConfigFolderOfClaudeCode_AndOfNoOtherType()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("claude", "claude-code", true, null, null, null, null, null, null, true);

        var relative = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { ConfigDir = "claude-business" }, false, false));
        Assert.AreEqual("invalid", relative.Status, "A relative folder would depend on the folder CodeAlta was started in.");
        StringAssert.Contains(relative.Message, "config_dir");
        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "A refused edit must not write.");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { ConfigDir = " ~/.claude-business " }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "config_dir = \"~/.claude-business\"");
        var after = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("~/.claude-business", after.Providers.Single(static provider => provider.Key == "claude").ConfigDir);
        Assert.IsNull(after.Providers.Single(static provider => provider.Key == "local").ConfigDir);

        // A type that does not run Claude Code does not keep it.
        var retyped = fixture.Service.SaveProvider(new(Epoch, after.Revision, "claude",
            edit with { Type = "anthropic", ApiKeyEnv = "CODEALTA_ANTHROPIC_API_KEY", ClearApiKey = false, ConfigDir = "~/.claude-business" }, false, false));
        Assert.AreEqual("ok", retyped.Status, retyped.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("config_dir", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheEnvironmentOfClaudeCode_AndADuplicateLeavesItBehind()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("claude", "claude-code", true, null, null, null, null, null, null, true);
        GlobalConfigPluginMapEntry[] token = [new(" CLAUDE_CODE_OAUTH_TOKEN ", "sk-ant-oat01-test"), new("", "a line without a name is left out")];

        foreach (var invalid in new[] { new GlobalConfigPluginMapEntry[] { new("NOT A NAME", "x") }, [new("1ST", "x")], [new("A", "1"), new("A", "2")] })
        {
            var refused = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { Environment = invalid }, false, false));
            Assert.AreEqual("invalid", refused.Status, invalid[0].Name);
        }

        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "A refused edit must not write.");
        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, edit with { Environment = token }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var after = fixture.Service.Providers(new(Epoch));
        var variable = after.Providers.Single(static provider => provider.Key == "claude").Environment!.Single();
        Assert.AreEqual(("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-oat01-test"), (variable.Name, variable.Value));
        Assert.IsNull(after.Providers.Single(static provider => provider.Key == "local").Environment);

        // A copy is another account: the token of this one is not copied, as its folder is not.
        var copied = fixture.Service.DuplicateProvider(new(Epoch, after.Revision, "claude"));
        Assert.AreEqual("ok", copied.Status, copied.Message);
        var withCopy = fixture.Service.Providers(new(Epoch));
        Assert.IsNull(withCopy.Providers.Single(static provider => provider.Key != "claude" && provider.Type == "claude-code").Environment);

        // An empty list removes the variables; another type keeps none.
        var emptied = fixture.Service.SaveProvider(new(Epoch, withCopy.Revision, "claude", edit with { Environment = [] }, false, false));
        Assert.AreEqual("ok", emptied.Status, emptied.Message);
        Assert.IsNull(fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "claude").Environment);
        var retyped = fixture.Service.SaveProvider(new(Epoch, emptied.Revision, "claude",
            edit with { Type = "anthropic", ApiKeyEnv = "CODEALTA_ANTHROPIC_API_KEY", ClearApiKey = false, Environment = token }, false, false));
        Assert.AreEqual("ok", retyped.Status, retyped.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_KeepsTheSpacesOfTheProvider_AlsoUnderANewKey()
    {
        await using var fixture = new Fixture("""
            [providers.claude-work]
            type = "claude-code"
            spaces = ["business"]
            """);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("claude-work", "claude-code", true, "Work", null, null, null, null, null, true);

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "claude-work", edit, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        CollectionAssert.AreEqual(new[] { "business" }, fixture.Store.LoadGlobalSpaceAssignments()
            .Of(SpaceResourceKind.Provider, "claude-work").ToArray(), "A save of the form leaves the spaces as they are.");

        var renamed = fixture.Service.SaveProvider(new(Epoch, saved.Revision, "claude-work", edit with { Key = "claude-business" }, false, false));
        Assert.AreEqual("ok", renamed.Status, renamed.Message);
        var assignments = fixture.Store.LoadGlobalSpaceAssignments();
        CollectionAssert.AreEqual(new[] { "business" }, assignments.Of(SpaceResourceKind.Provider, "claude-business").ToArray());
        Assert.AreEqual(0, assignments.Of(SpaceResourceKind.Provider, "claude-work").Count);
    }

    [TestMethod]
    public async Task DuplicateProvider_AddsANumberedCopyWithoutTheFolderOfTheAccount()
    {
        await using var fixture = new Fixture("""
            [providers.claude-code]
            type = "claude-code"
            config_dir = "~/.claude"
            args = ["--add-dir", "/data"]
            permission_mode = "plan"

            [providers.claude-code-2]
            type = "claude-code"
            display_name = "Claude Code 2"
            """);
        var listed = fixture.Service.Providers(new(Epoch));

        var first = fixture.Service.DuplicateProvider(new(Epoch, listed.Revision, "claude-code"));
        Assert.AreEqual("ok", first.Status, first.Message);
        Assert.AreEqual("claude-code-3", first.Key, "The first free number.");
        var second = fixture.Service.DuplicateProvider(new(Epoch, first.Revision, "claude-code-2"));
        Assert.AreEqual("claude-code-4", second.Key, "The copy of a numbered provider is the next number, not a number of it.");

        var providers = fixture.Service.Providers(new(Epoch)).Providers;
        var copy = providers.Single(static provider => provider.Key == "claude-code-3");
        Assert.AreEqual(("claude-code", "Claude Code 3", "plan", null), (copy.Type, copy.DisplayName, copy.PermissionMode, copy.ConfigDir));
        Assert.AreEqual("Claude Code 4", providers.Single(static provider => provider.Key == "claude-code-4").DisplayName);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "[providers.claude-code-3]");
        Assert.AreEqual(2, File.ReadAllText(fixture.ConfigPath).Split("--add-dir").Length - 1, "The settings the form does not show are copied too.");

        var stale = fixture.Service.DuplicateProvider(new(Epoch, listed.Revision, "claude-code"));
        Assert.AreEqual("conflict", stale.Status);
        Assert.IsNull(stale.Key);
        Assert.AreEqual("invalid", fixture.Service.DuplicateProvider(new(Epoch, second.Revision, "missing")).Status);
    }

    [TestMethod]
    public async Task SetCodexUsageProvider_PairsClearsAndIsOmittedWhenDuplicated()
    {
        await using var fixture = new Fixture("""
            [providers.codex]
            type = "codex"
            enabled = true

            [providers.codex-cli]
            type = "codex-cli"
            enabled = true
            """);
        var listed = fixture.Service.Providers(new(Epoch));
        Assert.IsNull(listed.Providers.Single(static provider => provider.Key == "codex").CodexCliProvider);

        var paired = fixture.Service.SetCodexUsageProvider(new(Epoch, listed.Revision, "codex", "codex-cli"));
        Assert.AreEqual("ok", paired.Status, paired.Message);
        var afterPair = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("codex-cli", afterPair.Providers.Single(static provider => provider.Key == "codex").CodexCliProvider);

        // Duplicating a paired Codex provider does not copy its pairing to the new account.
        var duplicated = fixture.Service.DuplicateProvider(new(Epoch, afterPair.Revision, "codex"));
        Assert.AreEqual("ok", duplicated.Status, duplicated.Message);
        var afterDuplicate = fixture.Service.Providers(new(Epoch));
        Assert.IsNull(afterDuplicate.Providers.Single(provider => provider.Key == duplicated.Key).CodexCliProvider);

        // Clearing returns the provider to automatic matching; missing targets are rejected.
        Assert.AreEqual("invalid", fixture.Service.SetCodexUsageProvider(new(Epoch, afterDuplicate.Revision, "codex", "missing-cli")).Status);
        var cleared = fixture.Service.SetCodexUsageProvider(new(Epoch, afterDuplicate.Revision, "codex", null));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        Assert.IsNull(fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "codex").CodexCliProvider);
    }

    [TestMethod]
    public async Task DuplicateProvider_DuplicatesPluginProviderWithoutSecretsOrSpaces_AndIsolatesAcpDataFolder()
    {
        await using var fixture = new Fixture("""
            [providers.antigravity-acp]
            type = "acp"
            display_name = "Google Antigravity"
            enabled = true
            agent = "antigravity-acp"
            agent_version = "1.5.24"
            command = "C:/cache/agy.exe"
            arguments = ["acp", "--gemini-dir", "C:/personal/.gemini", "--app-data-dir", "personal-cli", "--sandbox"]
            data_dir = "~/.alta/plugin-data/acp/personal"
            spaces = ["personal"]
            [providers.antigravity-acp.env]
            GEMINI_API_KEY = "secret-personal"

            [providers.other-key]
            type = "acp"
            display_name = "Google Antigravity 2"
            command = "other"
            """);
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        var stateRoot = Path.GetDirectoryName(fixture.ConfigPath)!;
        types.Attach(() => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "acp",
            DisplayName = "ACP agent",
            Tag = "ACP",
            Settings =
            [
                new("command", "Command", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Path),
                new("arguments", "Arguments", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.List),
                new("data_dir", "Data folder", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Path) { OmitOnDuplicate = true },
                new("env", "Environment", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Map) { OmitOnDuplicate = true },
            ],
            CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
            PrepareAdditionalInstance = (key, values) =>
            {
                var result = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["data_dir"] = Path.Combine(stateRoot, "plugin-data", "acp", key),
                };
                if (values.TryGetValue("arguments", out var raw) && raw is IEnumerable<object?> list)
                {
                    result["arguments"] = CodeAlta.Agent.AntigravityCli.StripProfileFlags(list.OfType<string>()).Cast<object?>().ToArray();
                }

                return result;
            },
        }]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, stateRoot, Epoch) { PluginProviderTypes = types };
        var listed = service.Providers(new(Epoch));

        var first = service.DuplicateProvider(new(Epoch, listed.Revision, "antigravity-acp"));
        Assert.AreEqual("ok", first.Status, first.Message);
        Assert.AreEqual("antigravity-acp-2", first.Key);

        var second = service.DuplicateProvider(new(Epoch, first.Revision, "antigravity-acp-2"));
        Assert.AreEqual("ok", second.Status, second.Message);
        Assert.AreEqual("antigravity-acp-3", second.Key, "Duplicating a numbered copy increments the number rather than chaining -2-2.");

        var external = fixture.Store.LoadGlobalExternalProviders();
        var copy2 = external.Single(static provider => provider.ProviderKey == "antigravity-acp-2");
        Assert.AreEqual("Google Antigravity 3", copy2.Values["display_name"], "Bumps past 'Google Antigravity 2' already used by another key.");
        Assert.AreEqual("C:/cache/agy.exe", copy2.Values["command"]);
        Assert.AreEqual("antigravity-acp", copy2.Values["agent"]);
        Assert.AreEqual(Path.Combine(stateRoot, "plugin-data", "acp", "antigravity-acp-2"), copy2.Values["data_dir"]);
        CollectionAssert.AreEqual(new[] { "acp", "--sandbox" }, ((IEnumerable<object?>)copy2.Values["arguments"]!).Cast<string>().ToArray(), "Explicit source profile flags are stripped on duplicate.");
        Assert.IsFalse(copy2.Values.ContainsKey("env"), "Account environment variables must not be copied.");
        Assert.IsFalse(copy2.Values.ContainsKey("spaces"), "Space assignments must not be copied.");

        var copy3 = external.Single(static provider => provider.ProviderKey == "antigravity-acp-3");
        Assert.AreEqual("Google Antigravity 4", copy3.Values["display_name"]);
        Assert.AreEqual(Path.Combine(stateRoot, "plugin-data", "acp", "antigravity-acp-3"), copy3.Values["data_dir"]);
    }

    [TestMethod]
    public async Task PluginProviderDetails_ResolvesSecretReferencesBeforeInvokingAccount()
    {
        await using var fixture = new Fixture("""
            [providers.secret-agent]
            type = "fake-acp"
            command = "agent"
            [providers.secret-agent.env]
            API_TOKEN = "${secret:MY_AGENT_TOKEN}"
            """);
        var stateRoot = Path.GetDirectoryName(fixture.ConfigPath)!;
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        string? observedToken = null;
        var account = new CapturingAccount(settings => observedToken = settings.GetMap("env").GetValueOrDefault("API_TOKEN"));
        types.Attach(() => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "fake-acp",
            DisplayName = "Fake ACP",
            CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
            Account = account,
        }]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, stateRoot, Epoch) { PluginProviderTypes = types };

        // Missing secret fails cleanly instead of handing literal "${secret:MY_AGENT_TOKEN}" to the account subprocess.
        var missing = await service.PluginProviderDetailsAsync(new(Epoch, "secret-agent", SignIn: true), CancellationToken.None);
        Assert.AreEqual("read_failed", missing.Status);
        Assert.IsNull(observedToken);

        // Once the secret exists, the account receives the resolved value for process launch, while any method whose
        // terminal environment includes a referenced/secret variable is omitted instead of offering an incomplete or protocol-only button.
        new CodeAlta.Catalog.Secrets.LocalSecretStore(stateRoot).SetSecret("MY_AGENT_TOKEN", "resolved-token-value", "test");
        var resolved = await service.PluginProviderDetailsAsync(new(Epoch, "secret-agent", SignIn: true), CancellationToken.None);
        Assert.AreEqual("ok", resolved.Status);
        Assert.AreEqual("resolved-token-value", observedToken);
        var safeMethod = resolved.SignInMethods.Single();
        Assert.AreEqual("safe-login", safeMethod.Id);
        CollectionAssert.AreEqual(new[] { "agent", "--login" }, safeMethod.TerminalCommand!.ToArray());
        Assert.AreEqual("SAFE_VAR", safeMethod.TerminalEnvironment!.Single().Name);
        Assert.AreEqual("ok-non-secret", safeMethod.TerminalEnvironment!.Single().Value);

        // An exception message containing any resolved ${secret:...} or ${env:...} value is masked before returning to the UI.
        var variable = "CODEALTA_TEST_ENV_CRED_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "resolved-env-credential");
        try
        {
            fixture.Store.SaveGlobalExternalProvider("secret-agent", "fake-acp", new Dictionary<string, object?>
            {
                ["command"] = "agent",
                ["env"] = new Dictionary<string, object?>
                {
                    ["API_TOKEN"] = "${secret:MY_AGENT_TOKEN}",
                    ["AUTH_HEADER"] = "Bearer ${env:" + variable + "}",
                },
            });
            var failingTypes = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
            failingTypes.Attach(() => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
            {
                ProviderType = "fake-acp",
                DisplayName = "Fake ACP",
                CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
                Account = new CapturingAccount(settings =>
                {
                    // Rotate the env var after resolution to prove the masker captured the exact value at resolution time.
                    Environment.SetEnvironmentVariable(variable, "rotated-new-credential");
                    throw new InvalidOperationException(
                        $"stderr leaked {settings.GetMap("env")["API_TOKEN"]} and {settings.GetMap("env")["AUTH_HEADER"].Replace("Bearer ", "", StringComparison.Ordinal)}");
                }),
            }]);
            var failingService = new GlobalConfigService(fixture.Store, fixture.Registry, stateRoot, Epoch) { PluginProviderTypes = failingTypes };
            var failed = await failingService.PluginProviderDetailsAsync(new(Epoch, "secret-agent", SignIn: true), CancellationToken.None);
            Assert.AreEqual("read_failed", failed.Status);
            Assert.IsFalse(failed.Detail!.Contains("resolved-token-value", StringComparison.Ordinal));
            Assert.IsFalse(failed.Detail!.Contains("resolved-env-credential", StringComparison.Ordinal));
            StringAssert.Contains(failed.Detail, "***");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    private sealed class CapturingAccount(Action<CodeAlta.Plugins.Abstractions.PluginProviderSettings> onRead) : CodeAlta.Plugins.Abstractions.IPluginProviderAccount
    {
        public Task<IReadOnlyList<CodeAlta.Plugins.Abstractions.PluginProviderSignInMethod>> GetSignInMethodsAsync(
            CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
        {
            onRead(settings);
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SAFE_VAR"] = "ok-non-secret" };
            foreach (var (name, value) in settings.GetMap("env"))
            {
                env[name] = value;
            }

            return Task.FromResult<IReadOnlyList<CodeAlta.Plugins.Abstractions.PluginProviderSignInMethod>>(
            [
                new("safe-login", "Safe log in", null)
                {
                    TerminalCommand = ["agent", "--login"],
                    TerminalEnvironment = new Dictionary<string, string>(StringComparer.Ordinal) { ["SAFE_VAR"] = "ok-non-secret" },
                },
                new("leaked-login", "Leaked log in", null)
                {
                    TerminalCommand = ["agent", "--login"],
                    TerminalEnvironment = env,
                },
            ]);
        }

        public Task SignInAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, string methodId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    [TestMethod]
    public async Task InstallPluginProvider_AllowsInstallingSameCatalogEntryMultipleTimes_WithIsolatedDataDirAndCounts()
    {
        await using var fixture = new Fixture();
        await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
        var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        types.Attach(static () => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "acp",
            DisplayName = "ACP agent",
            Tag = "ACP",
            Settings =
            [
                new("command", "Command", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Path),
                new("data_dir", "Data folder", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Path) { OmitOnDuplicate = true },
            ],
            CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
            Catalog = new MultiInstallCatalog(),
            PrepareAdditionalInstance = static (key, _) => new Dictionary<string, object?>(StringComparer.Ordinal) { ["data_dir"] = $"~/.alta/plugin-data/acp/{key}" },
        }]);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch) { PluginProviderTypes = types };

        // First install: uses agent default folder (no data_dir).
        var firstEvents = new List<GlobalConfigPluginInstallEvent>();
        await foreach (var item in service.InstallAsync(new(Epoch, "acp", "antigravity-acp"), CancellationToken.None)) firstEvents.Add(item);
        Assert.AreEqual("antigravity-acp", firstEvents.Single(static e => e.State == "done").Key);

        // Second install of the same entry: numbered key & display name, plus isolated data_dir.
        var secondEvents = new List<GlobalConfigPluginInstallEvent>();
        await foreach (var item in service.InstallAsync(new(Epoch, "acp", "antigravity-acp"), CancellationToken.None)) secondEvents.Add(item);
        Assert.AreEqual("antigravity-acp-2", secondEvents.Single(static e => e.State == "done").Key);

        var external = fixture.Store.LoadGlobalExternalProviders();
        var first = external.Single(static provider => provider.ProviderKey == "antigravity-acp");
        var second = external.Single(static provider => provider.ProviderKey == "antigravity-acp-2");
        Assert.AreEqual("Google Antigravity", first.Values["display_name"]);
        Assert.IsFalse(first.Values.ContainsKey("data_dir"), "The first install keeps the agent default profile.");
        Assert.AreEqual("Google Antigravity 2", second.Values["display_name"]);
        Assert.AreEqual("~/.alta/plugin-data/acp/antigravity-acp-2", second.Values["data_dir"]);

        var catalog = await service.PluginCatalogAsync(new(Epoch, "acp", false), CancellationToken.None);
        var entry = catalog.Entries.Single(static e => e.Id == "antigravity-acp");
        Assert.AreEqual("antigravity-acp", entry.InstalledKey);
        Assert.AreEqual(2, entry.InstalledCount);

        // Generic multi-entry catalogs without an "agent" field persist "catalog_entry" so reload & repeat install agree.
        var genericTypes = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
        genericTypes.Attach(static () => [new CodeAlta.Plugins.Abstractions.PluginModelProviderContribution
        {
            ProviderType = "custom-suite",
            DisplayName = "Custom Suite",
            Settings = [new("data_dir", "Data folder", CodeAlta.Plugins.Abstractions.PluginProviderSettingKind.Path) { OmitOnDuplicate = true }],
            CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
            Catalog = new GenericMultiEntryCatalog(),
            PrepareAdditionalInstance = static (key, _) => new Dictionary<string, object?>(StringComparer.Ordinal) { ["data_dir"] = $"~/suite/{key}" },
        }]);
        var genericService = new GlobalConfigService(fixture.Store, fixture.Registry, Path.GetDirectoryName(fixture.ConfigPath)!, Epoch) { PluginProviderTypes = genericTypes };
        await foreach (var _ in genericService.InstallAsync(new(Epoch, "custom-suite", "alpha"), CancellationToken.None)) { }
        await foreach (var _ in genericService.InstallAsync(new(Epoch, "custom-suite", "alpha"), CancellationToken.None)) { }
        var genericCatalog = await genericService.PluginCatalogAsync(new(Epoch, "custom-suite", false), CancellationToken.None);
        var alphaEntry = genericCatalog.Entries.Single(static e => e.Id == "alpha");
        var betaEntry = genericCatalog.Entries.Single(static e => e.Id == "beta");
        Assert.AreEqual(2, alphaEntry.InstalledCount);
        Assert.AreEqual(0, betaEntry.InstalledCount);
        var alpha2 = fixture.Store.LoadGlobalExternalProviders().Single(static p => p.ProviderKey == "alpha-tool-2");
        Assert.AreEqual("~/suite/alpha-tool-2", alpha2.Values["data_dir"]);
        Assert.AreEqual("alpha", alpha2.Values["catalog_entry"]);
    }

    private sealed class GenericMultiEntryCatalog : CodeAlta.Plugins.Abstractions.IPluginProviderCatalog
    {
        public string Title => "Suite catalog";

        public Task<CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot> ListAsync(bool refresh, CancellationToken cancellationToken)
            => Task.FromResult(new CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot(
                [new("alpha", "Alpha Tool", "1.0"), new("beta", "Beta Tool", "1.0")], DateTimeOffset.UtcNow));

        public Task<CodeAlta.Plugins.Abstractions.PluginProviderInstallResult> InstallAsync(string entryId,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => Task.FromResult(new CodeAlta.Plugins.Abstractions.PluginProviderInstallResult(
                $"{entryId}-tool", $"{entryId} Tool", new Dictionary<string, object?>(StringComparer.Ordinal)));

        public Task<string?> GetUpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<IReadOnlyDictionary<string, object?>> UpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
    }

    private sealed class MultiInstallCatalog : CodeAlta.Plugins.Abstractions.IPluginProviderCatalog
    {
        public string Title => "ACP registry";

        public Task<CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot> ListAsync(bool refresh, CancellationToken cancellationToken)
            => Task.FromResult(new CodeAlta.Plugins.Abstractions.PluginProviderCatalogSnapshot(
                [new("antigravity-acp", "Google Antigravity", "1.5.24")], DateTimeOffset.UtcNow));

        public Task<CodeAlta.Plugins.Abstractions.PluginProviderInstallResult> InstallAsync(string entryId,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => Task.FromResult(new CodeAlta.Plugins.Abstractions.PluginProviderInstallResult(
                "antigravity-acp", "Google Antigravity", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["agent"] = "antigravity-acp",
                    ["command"] = "agy",
                    ["arguments"] = new object?[] { "acp" },
                }));

        public Task<string?> GetUpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<IReadOnlyDictionary<string, object?>> UpdateAsync(CodeAlta.Plugins.Abstractions.PluginProviderSettings settings,
            IProgress<CodeAlta.Plugins.Abstractions.PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
    }

    [TestMethod]
    public async Task SaveProvider_WritesThePermissionModeOfACliProvider_AndTakesItForNoOtherType()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions" }, listed.PermissionModes.ToArray());
        Assert.IsTrue(listed.Providers.All(static provider => provider.PermissionMode is null));
        var cli = new GlobalConfigProviderEdit("claude", "claude-code", true, "Claude", null, null, null, null, null, true);

        // A mode the CLI does not have is refused, and nothing is written.
        foreach (var refused in new[] { cli with { PermissionMode = "whatever" }, cli with { PermissionMode = "Auto" } })
            Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, refused, false, false)).Status, refused.PermissionMode);
        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "Refused edits must not write.");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null, cli with { PermissionMode = " auto " }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "permission_mode = \"auto\"");
        var after = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("auto", after.Providers.Single(static provider => provider.Key == "claude").PermissionMode);
        Assert.IsNull(after.Providers.Single(static provider => provider.Key == "local").PermissionMode);

        // Blank leaves the mode to the settings of the CLI.
        var cleared = fixture.Service.SaveProvider(new(Epoch, after.Revision, "claude", cli with { PermissionMode = " " }, false, false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("permission_mode", StringComparison.Ordinal));

        // The configuration file takes the field for no other adapter type: a type changed away from the CLI
        // drops the mode instead of writing something the store would refuse to read back.
        var restored = fixture.Service.SaveProvider(new(Epoch, cleared.Revision, "claude", cli with { PermissionMode = "plan" }, false, false));
        Assert.AreEqual("ok", restored.Status, restored.Message);
        var moved = fixture.Service.SaveProvider(new(Epoch, restored.Revision, "claude",
            cli with { Type = "anthropic", ApiKeyEnv = "CLAUDE_KEY", PermissionMode = "plan" }, false, false));
        Assert.AreEqual("ok", moved.Status, moved.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("permission_mode", StringComparison.Ordinal));
        Assert.IsNull(fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "claude").PermissionMode);
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheRulesOfTheModels_KeepsThemWhenNotSent_AndRefusesOneThatDoesNotRead()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "Local", "model-a", null, "http://127.0.0.1:9999/v1", null, null, false);

        var refused = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { ModelsHide = ["regex:("] }, false, false));
        Assert.AreEqual("invalid", refused.Status);
        StringAssert.Contains(refused.Message, "not a valid regular expression");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { ModelsHide = ["regex:.*", " "], ModelsShow = [" model-a "] }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var provider = fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "local");
        CollectionAssert.AreEqual(new[] { "regex:.*" }, provider.ModelsHide!.ToArray());
        CollectionAssert.AreEqual(new[] { "model-a" }, provider.ModelsShow!.ToArray());

        // A long rule is listed whole, as it is saved back.
        var longRule = "regex:^" + new string('a', 900);
        var lengthy = fixture.Service.SaveProvider(new(Epoch, saved.Revision, "local", edit with { ModelsHide = [longRule] }, false, false));
        Assert.AreEqual("ok", lengthy.Status, lengthy.Message);
        Assert.AreEqual(longRule, fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "local").ModelsHide!.Single());
        saved = lengthy;

        // A client that does not send them leaves them as they are; an empty list removes them.
        var kept = fixture.Service.SaveProvider(new(Epoch, saved.Revision, "local", edit, false, false));
        Assert.AreEqual("ok", kept.Status, kept.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "models_hide");
        var cleared = fixture.Service.SaveProvider(new(Epoch, kept.Revision, "local", edit with { ModelsHide = [], ModelsShow = [] }, false, false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("models_", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_WritesTheModelsOrder_InPlaceOfTheOlderSortModels()
    {
        await using var fixture = new Fixture(ProvidersConfig.Replace("network_timeout_seconds = 77", "network_timeout_seconds = 77\nsort_models = true", StringComparison.Ordinal));
        var listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("name", listed.Providers.Single(static provider => provider.Key == "local").ModelsOrder, "sort_models = true is the order by name.");
        Assert.IsNull(listed.Providers.Single(static provider => provider.Key == "spare").ModelsOrder);
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "Local", "model-a", null, "http://127.0.0.1:9999/v1", null, null, false);

        Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { ModelsOrder = "newest" }, false, false)).Status);
        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { ModelsOrder = "Name_Version" }, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var written = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(written, "models_order = \"name_version\"");
        Assert.IsFalse(written.Contains("sort_models", StringComparison.Ordinal));
        Assert.AreEqual("name_version", fixture.Service.Providers(new(Epoch)).Providers.Single(static provider => provider.Key == "local").ModelsOrder);

        // Blank is the order of the type.
        var cleared = fixture.Service.SaveProvider(new(Epoch, saved.Revision, "local", edit, false, false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("models_order", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_UpdatesOnlyTheEditedFieldsAndKeepsTheStoredSecret()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "Local renamed", "model-b", "high", "http://127.0.0.1:9999/v1", null, null, false);

        Assert.AreEqual("conflict", fixture.Service.SaveProvider(new(Epoch, "stale", "local", edit, false, false)).Status);
        Assert.AreEqual("stale_epoch", fixture.Service.SaveProvider(new("another", listed.Revision, "local", edit, false, false)).Status);
        Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { Key = "bad key" }, false, false)).Status);
        Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit with { Key = "spare" }, false, false)).Status);
        Assert.AreEqual("invalid", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "missing", edit, false, false)).Status);
        Assert.AreEqual(ProvidersConfig, File.ReadAllText(fixture.ConfigPath), "Refused edits must not write.");

        var saved = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local", edit, false, false));
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "secret-value", "A null key keeps the stored secret.");
        StringAssert.Contains(text, "network_timeout_seconds = 77", "Settings the form does not show are preserved.");
        var after = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual(saved.Revision, after.Revision);
        var local = after.Providers.Single(provider => provider.Key == "local");
        Assert.AreEqual("Local renamed", local.DisplayName);
        Assert.AreEqual("model-b", local.Model);
        Assert.AreEqual("high", local.ReasoningEffort);
        Assert.IsTrue(local.HasApiKey);

        var cleared = fixture.Service.SaveProvider(new(Epoch, after.Revision, "local", edit with { ApiKeyEnv = "LOCAL_KEY", ClearApiKey = true }, false, false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("secret-value", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SaveProvider_TwoEditorsOnTheSameRevisionHaveOnlyOneWinner()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        var waitingOnLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = new GlobalConfigService(new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = root })
        {
            OnGlobalConfigLockContended = () => waitingOnLock.TrySetResult(),
        }, fixture.Registry, root, Epoch);
        var revision = fixture.Service.Providers(new(Epoch)).Revision;
        var edit = new GlobalConfigProviderEdit("local", "openai-chat", true, "First edit", "model-a", null, "http://127.0.0.1:9999/v1", null, null, false);
        Task<GlobalConfigSaveResponse> second;
        GlobalConfigSaveResponse first;
        // The competing editor has its own in-process gate. Make it reach the file lock before the first editor
        // writes: if the revision check happens before taking that lock, both editors accept the old revision.
        using (fixture.Store.LockGlobalConfig())
        {
            second = Task.Factory.StartNew(() =>
                competing.SaveProvider(new(Epoch, revision, "local", edit with { DisplayName = "Second edit" }, false, false)),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Wait synchronously on the same thread that owns the mutex so it stays held until the competing editor contends on it.
            waitingOnLock.Task.WithinAsync(TestTime.Seconds(5)).GetAwaiter().GetResult();
            first = fixture.Service.SaveProvider(new(Epoch, revision, "local", edit, false, false));
        }

        var refused = await second.WithinAsync(TestTime.Seconds(10));
        Assert.AreEqual(("ok", "conflict"), (first.Status, refused.Status));
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "display_name = \"First edit\"");
        Assert.AreEqual(first.Revision, competing.Read(new(Epoch)).Revision);
    }

    [TestMethod]
    public async Task SaveProvider_AddsEnablesAndMakesDefault_AndDeleteRemovesAndApplies()
    {
        await using var fixture = new Fixture(ProvidersConfig);
        var listed = fixture.Service.Providers(new(Epoch));
        var added = fixture.Service.SaveProvider(new(Epoch, listed.Revision, null,
            new("extra", "openai-chat", true, "Extra", "model-x", null, "http://127.0.0.1:9998/v1", null, "extra-secret", false), true, true));

        Assert.AreEqual("ok", added.Status, added.Message);
        var after = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual("extra", after.DefaultProvider);
        Assert.IsTrue(after.Providers.Single(provider => provider.Key == "extra").HasApiKey);
        var registered = fixture.Registry.ListProviders(includeDisabled: true).Select(provider => provider.ProviderId.Value).ToArray();
        CollectionAssert.Contains(registered, "extra");
        CollectionAssert.Contains(registered, "local");
        CollectionAssert.DoesNotContain(registered, "spare", "A disabled provider is not registered.");

        Assert.AreEqual("invalid", fixture.Service.DeleteProvider(new(Epoch, after.Revision, "missing", true)).Status);
        var deleted = fixture.Service.DeleteProvider(new(Epoch, after.Revision, "extra", true));
        Assert.AreEqual("ok", deleted.Status, deleted.Message);
        var final = fixture.Service.Providers(new(Epoch));
        Assert.IsFalse(final.Providers.Any(provider => provider.Key == "extra"));
        Assert.AreNotEqual("extra", final.DefaultProvider);
        CollectionAssert.DoesNotContain(fixture.Registry.ListProviders(includeDisabled: true).Select(provider => provider.ProviderId.Value).ToArray(), "extra");
    }

    [TestMethod]
    public async Task AProviderRemovedLeavesTheTiers_AndARenamedOneTakesItsTargetsAlong()
    {
        await using var fixture = new Fixture("""
            [providers.alpha]
            type = "openai-chat"
            api_url = "http://127.0.0.1:9999/v1"
            api_key_env = "ALPHA_KEY"

            [providers.bravo]
            type = "openai-chat"
            api_url = "http://127.0.0.1:9998/v1"
            api_key_env = "BRAVO_KEY"

            [models.tiers]
            standard = ["alpha:model-a@high", "bravo:model-b"]
            quick = ["alpha:model-q"]

            [models.fallback]
            enabled = true
            """);
        var root = Path.GetDirectoryName(fixture.ConfigPath)!;
        var spaces = new SpaceCatalog(new ProjectCatalog(new CatalogOptions { GlobalRoot = root }));
        Assert.IsTrue((await spaces.CreateAsync("Business")).Succeeded);
        Assert.IsTrue((await spaces.CreateAsync("Personal")).Succeeded);
        var service = new GlobalConfigService(fixture.Store, fixture.Registry, root, Epoch) { Spaces = spaces };
        // Business names only the provider that goes; Personal names both.
        Assert.AreEqual("ok", SaveTiers(service, new(Epoch, [new("standard", [new("alpha", "model-a", [])])], new(true, true, false, false, 5)) { SpaceId = "business" }).Status);
        Assert.AreEqual("ok", SaveTiers(service, new(Epoch, [new("quick", [new("bravo", "model-b", []), new("alpha", "model-q", [])])], new(true, true, true, false, 5)) { SpaceId = "personal" }).Status);

        var deleted = await service.DeleteProviderAsync(new(Epoch, service.Providers(new(Epoch)).Revision, "alpha", false), CancellationToken.None);
        Assert.AreEqual("ok", deleted.Status, deleted.Message);
        var models = fixture.Store.LoadGlobalModelSettings();
        CollectionAssert.AreEqual(new[] { "bravo:model-b" }, models.Tiers.Standard.Select(static target => target.Format()).ToArray());
        Assert.AreEqual(0, models.Tiers.Quick.Count);
        Assert.IsTrue(models.Fallback.Enabled, "The fallback stays as it was.");
        Assert.IsNull((await spaces.GetAsync("business"))!.Settings.NewSessions, "A space left without tiers takes the global ones, and their fallback.");
        CollectionAssert.AreEqual(new[] { "bravo:model-b" },
            (await spaces.GetAsync("personal"))!.Settings.NewSessions!.Tiers!.Quick.Select(static target => target.Format()).ToArray());

        var bravo = new GlobalConfigProviderEdit("charlie", "openai-chat", true, null, null, null, "http://127.0.0.1:9998/v1", "BRAVO_KEY", null, false);
        var renamed = await service.SaveProviderAsync(new(Epoch, service.Providers(new(Epoch)).Revision, "bravo", bravo, false, false), CancellationToken.None);
        Assert.AreEqual("ok", renamed.Status, renamed.Message);
        CollectionAssert.AreEqual(new[] { "charlie:model-b" }, fixture.Store.LoadGlobalModelSettings().Tiers.Standard.Select(static target => target.Format()).ToArray());
        CollectionAssert.AreEqual(new[] { "charlie:model-b" },
            (await spaces.GetAsync("personal"))!.Settings.NewSessions!.Tiers!.Quick.Select(static target => target.Format()).ToArray());
    }

    [TestMethod]
    public async Task TheProviderANewSessionStartsWith_IsNamed_AndADefaultThatIsUncheckedIsCleared()
    {
        const string Config = """
            [chat]
            default_provider = "zulu"

            [providers.zulu]
            type = "openai-chat"
            display_name = "Zulu"
            api_url = "http://127.0.0.1:9999/v1"
            api_key_env = "ZULU_KEY"

            [providers.bravo]
            type = "openai-chat"
            display_name = "Bravo"
            api_url = "http://127.0.0.1:9998/v1"
            api_key_env = "BRAVO_KEY"

            [providers.alpha]
            enabled = false
            type = "openai-chat"
            display_name = "Alpha"
            api_url = "http://127.0.0.1:9997/v1"
            api_key_env = "ALPHA_KEY"
            """;
        await using var fixture = new Fixture(Config);
        var listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual(("zulu", "zulu"), (listed.DefaultProvider, listed.StartingProvider));
        var zulu = new GlobalConfigProviderEdit("zulu", "openai-chat", true, "Zulu", null, null, "http://127.0.0.1:9999/v1", "ZULU_KEY", null, false);

        // The box is unchecked: the provider is no longer named as the default, and the first enabled one by name is.
        var cleared = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "zulu", zulu, MakeDefault: false, ApplyProviders: false));
        Assert.AreEqual("ok", cleared.Status, cleared.Message);
        listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual((null, "bravo"), (listed.DefaultProvider, listed.StartingProvider), "A disabled provider is never the one a session starts with.");
        Assert.IsNull(fixture.Store.GetEffectiveDefaultProvider());

        // Saving another provider leaves the default of the configuration alone.
        Assert.AreEqual("ok", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "zulu", zulu, MakeDefault: true, ApplyProviders: false)).Status);
        listed = fixture.Service.Providers(new(Epoch));
        var bravo = new GlobalConfigProviderEdit("bravo", "openai-chat", true, "Bravo", "model-b", null, "http://127.0.0.1:9998/v1", "BRAVO_KEY", null, false);
        Assert.AreEqual("ok", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "bravo", bravo, MakeDefault: false, ApplyProviders: false)).Status);
        listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual(("zulu", "zulu"), (listed.DefaultProvider, listed.StartingProvider));

        // A default that is disabled is no longer the default: the store gives the place to the first enabled provider.
        Assert.AreEqual("ok", fixture.Service.SaveProvider(new(Epoch, listed.Revision, "zulu", zulu with { Enabled = false }, MakeDefault: false, ApplyProviders: false)).Status);
        listed = fixture.Service.Providers(new(Epoch));
        Assert.AreEqual(("bravo", "bravo"), (listed.DefaultProvider, listed.StartingProvider));
    }

    // Settings the provider form never shows and the typed configuration document does not model.
    private const string UnmodeledSettings = """


        [plugins.mcp]
        enabled = false
        tool_timeout_ms = 1234

        [plugins.mcp.servers.files]
        enabled = false

        [future_section]
        answer = 42
        """;

    [TestMethod]
    public async Task SaveProviderAndDeleteProvider_KeepSettingsOutsideTheProviderForm()
    {
        await using var fixture = new Fixture(ProvidersConfig + UnmodeledSettings);
        void AssertKept(string step)
        {
            var text = File.ReadAllText(fixture.ConfigPath);
            StringAssert.Contains(text, "tool_timeout_ms = 1234", step);
            StringAssert.Contains(text, "[plugins.mcp.servers.files]", step);
            StringAssert.Contains(text, "[future_section]", step);
            StringAssert.Contains(text, "answer = 42", step);
            StringAssert.Contains(text, "network_timeout_seconds = 77", step);
            Assert.AreEqual(false, fixture.Store.LoadGlobal().Plugins!["mcp"].Enabled, step);
        }

        var listed = fixture.Service.Providers(new(Epoch));
        var edited = fixture.Service.SaveProvider(new(Epoch, listed.Revision, "local",
            new("local", "openai-chat", true, "Local renamed", "model-b", null, "http://127.0.0.1:9999/v1", null, null, false), false, false));
        Assert.AreEqual("ok", edited.Status, edited.Message);
        AssertKept("after editing a provider");

        var added = fixture.Service.SaveProvider(new(Epoch, edited.Revision, null,
            new("extra", "openai-chat", true, "Extra", "model-x", null, "http://127.0.0.1:9998/v1", null, "extra-secret", false), true, false));
        Assert.AreEqual("ok", added.Status, added.Message);
        Assert.AreEqual("extra", fixture.Service.Providers(new(Epoch)).DefaultProvider);
        AssertKept("after adding a default provider");

        var deleted = fixture.Service.DeleteProvider(new(Epoch, added.Revision, "extra", false));
        Assert.AreEqual("ok", deleted.Status, deleted.Message);
        Assert.IsFalse(fixture.Service.Providers(new(Epoch)).Providers.Any(provider => provider.Key == "extra"));
        AssertKept("after deleting a provider");
    }

    private static GlobalConfigModelTiersResponse ReadTiers(GlobalConfigService service, GlobalConfigModelTiersRequest request)
        => service.ModelTiersAsync(request, CancellationToken.None).GetAwaiter().GetResult();

    private static GlobalConfigModelTiersResponse SaveTiers(GlobalConfigService service, GlobalConfigSaveModelTiersRequest request)
        => service.SaveModelTiersAsync(request, CancellationToken.None).GetAwaiter().GetResult();

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "CodeAlta-global-config-" + Guid.NewGuid().ToString("N"));

        public Fixture(string? config = null)
        {
            Directory.CreateDirectory(_root);
            var options = new CatalogOptions { GlobalRoot = _root };
            ConfigPath = options.ConfigPath;
            if (config is not null) File.WriteAllText(ConfigPath, config);
            Store = new CodeAltaConfigStore(options);
            Service = new GlobalConfigService(Store, Registry, _root, Epoch);
        }

        public CodeAltaConfigStore Store { get; }
        public ModelProviderRegistry Registry { get; } = new();
        public GlobalConfigService Service { get; }
        public string ConfigPath { get; }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
