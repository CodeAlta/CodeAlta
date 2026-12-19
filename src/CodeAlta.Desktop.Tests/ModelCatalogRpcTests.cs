using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class ModelCatalogRpcTests
{
    [TestMethod]
    public async Task StartupInitializesProvidersOnceWithoutInventoryReadsLaunchingWork()
    {
        await using var registry = new ModelProviderRegistry();
        var probes = 0;
        var descriptor = new ModelProviderDescriptor(new("ready"), "Ready");
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => { probes++; return [new AgentModelInfo("model")]; }));
        var initialization = new ModelProviderInitializationService(registry);
        var service = new ModelCatalogService(registry, initialization, "epoch");
        Assert.AreEqual("Unknown", service.Providers(new("epoch")).Providers[0].Availability);
        Assert.AreEqual(0, probes);
        await service.StartInitialization();
        await service.StartInitialization();
        Assert.AreEqual(1, probes);
        Assert.AreEqual("Ready", service.Providers(new("epoch")).Providers[0].Availability);
        await service.DrainAsync();
        Assert.AreEqual("closed", service.Providers(new("epoch")).Status);
    }

    [TestMethod]
    public async Task RevalidateReadsTheModelsAgainOnlyWhenOlderThanAsked()
    {
        await using var registry = new ModelProviderRegistry();
        var probes = 0;
        string[] listed = ["glm-exl3"];
        var descriptor = new ModelProviderDescriptor(new("endpoint"), "Endpoint");
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => { probes++; return [.. listed.Select(static id => new AgentModelInfo(id))]; }));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        await service.Models(new("epoch", "endpoint"), CancellationToken.None);
        Assert.AreEqual(1, probes);

        Assert.AreEqual("stale_epoch", (await service.Revalidate(new("other", "endpoint", 0), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_request", (await service.Revalidate(new("epoch", "endpoint", -1), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_request", (await service.Revalidate(new("epoch", "endpoint", ModelCatalogService.MaximumRevalidateAgeSeconds + 1), CancellationToken.None)).Status);
        Assert.AreEqual("not_found", (await service.Revalidate(new("epoch", "missing", 0), CancellationToken.None)).Status);

        var fresh = await service.Revalidate(new("epoch", "endpoint", 3600), CancellationToken.None);
        Assert.AreEqual("ok", fresh.Status);
        Assert.IsTrue(fresh.Current, "read a moment ago");
        Assert.AreEqual(1, probes, "models read a moment ago are not read again");

        listed = ["glm"];
        var read = await service.Revalidate(new("epoch", "endpoint", 0), CancellationToken.None);
        Assert.AreEqual("ok", read.Status);
        Assert.AreEqual("Ready", read.Availability);
        Assert.IsTrue(read.Current);
        Assert.AreEqual(2, probes);
        CollectionAssert.AreEqual(new[] { "glm" }, (await service.Models(new("epoch", "endpoint"), CancellationToken.None)).Models.Select(static model => model.Id).ToArray());
    }

    [TestMethod]
    public async Task ShutdownJoinsARevalidationThePageStoppedWaitingFor()
    {
        await using var registry = new ModelProviderRegistry();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var descriptor = new ModelProviderDescriptor(new("held"), "Held");
        registry.RegisterOrReplace(descriptor, () => new GatedRuntime(descriptor, entered, release, () => Interlocked.Increment(ref count)));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        using var page = new CancellationTokenSource();

        try
        {
            var asked = service.Revalidate(new("epoch", "held", 0), page.Token);
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            await page.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await asked);
            var draining = service.DrainAsync();
            Assert.IsFalse(draining.IsCompleted, "the read the page stopped waiting for still runs");
            release.TrySetResult();
            await draining.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("closed", (await service.Revalidate(new("epoch", "held", 0), CancellationToken.None)).Status);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExplicitProviderReadProjectsOnlyReportedModelsAndKnownMetadata(bool? fastMode)
    {
        await using var registry = new ModelProviderRegistry();
        var id = new ModelProviderId("literal-provider");
        var descriptor = new ModelProviderDescriptor(id, new string('P', 300)) { DefaultModelId = "not-a-reported-model" };
        var model = new AgentModelInfo("real-model", "Real model", new string('D', 1200), DefaultReasoningEffort: AgentReasoningEffort.Medium,
            SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium],
            Capabilities: new Dictionary<string, object?> { ["contextWindow"] = 128_000L, ["inputTokenLimit"] = JsonDocument.Parse("64000").RootElement.Clone(),
                ["outputTokenLimit"] = -1, ["supportsToolCall"] = true, ["supportsStructuredOutput"] = false,
                ["inputModalities"] = new[] { "text", "image" },
                [AgentReasoningEffortCapability.CompleteListKey] = JsonDocument.Parse("true").RootElement.Clone() }) { FastMode = fastMode };
        var probes = 0;
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => { probes++; return [model]; }));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch-1");
        var providers = service.Providers(new("epoch-1"));
        Assert.AreEqual("ok", providers.Status);
        Assert.HasCount(1, providers.Providers);
        Assert.AreEqual("Unknown", providers.Providers[0].Availability);
        Assert.AreEqual(256, providers.Providers[0].Name.Length);
        Assert.AreEqual(0, probes, "Provider list must not start a provider or infer a default model.");
        Assert.AreEqual("stale_epoch", service.Providers(new("other")).Status);
        Assert.AreEqual("stale_epoch", (await service.Models(new("other", id.Value), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_request", (await service.Models(new("epoch-1", " bad "), CancellationToken.None)).Status);
        Assert.AreEqual("not_found", (await service.Models(new("epoch-1", "missing"), CancellationToken.None)).Status);
        Assert.AreEqual(0, probes);
        var result = await service.Models(new("epoch-1", id.Value), CancellationToken.None);
        Assert.AreEqual("ok", result.Status);
        Assert.AreEqual("epoch-1", result.Epoch);
        Assert.AreEqual("provider", result.ModelsOrder, "the models are in the order of the provider, which the composer keeps");
        Assert.HasCount(1, result.Models);
        Assert.AreEqual(1, probes);
        var actual = result.Models[0];
        Assert.AreEqual("real-model", actual.Id);
        Assert.AreEqual(1024, actual.Description!.Length);
        Assert.AreEqual(128_000, actual.ContextTokens);
        Assert.AreEqual(64_000, actual.InputTokens);
        Assert.IsNull(actual.OutputTokens, "Invalid capabilities are unknown, not fabricated limits.");
        Assert.AreEqual(true, actual.Reasoning);
        Assert.AreEqual(true, actual.Tools);
        Assert.AreEqual(false, actual.StructuredOutput);
        Assert.AreEqual(true, actual.ImageInput);
        CollectionAssert.AreEqual(new[] { "Low", "Medium" }, actual.Efforts.ToArray());
        Assert.AreEqual("Medium", actual.DefaultEffort);
        // The provider says these efforts are all the model has: the page shows no other one as possible.
        Assert.AreEqual(true, actual.EffortsComplete);
        Assert.AreEqual(fastMode, actual.FastMode, "New-chat choices preserve both fast-mode support and its provider default.");
        Assert.IsNull(actual.Deprecated, "A model with no status is not marked.");
    }

    [TestMethod]
    public async Task TheRulesOfTheForm_AreMatchedOnTheHost_AmongEveryModelTheProviderReported()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("cursor"), "Cursor") { ModelVisibility = ModelVisibility.Parse(["grok-4"], null) };
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () =>
            [new AgentModelInfo("grok-4"), new AgentModelInfo("composer-1"), new AgentModelInfo("claude-opus-5"), new AgentModelInfo("gpt-5.4")]));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        Assert.AreEqual("unavailable", service.Visibility(new("epoch", "cursor", ["regex:.*"], null)).Status, "a provider is never prepared for a preview");

        var listed = await service.Models(new("epoch", "cursor"), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "grok-4" }, listed.Hidden!.Select(static model => model.Id).ToArray(), "the saved rules hide grok-4");

        // The rules of the form, not saved yet: .NET reads them, also what JavaScript would not (an inline option, \A).
        var preview = service.Visibility(new("epoch", "cursor", ["regex:.*"], ["regex:(?i:^COMPOSER)", @"regex:\Aclaude-"]));
        Assert.AreEqual(("ok", 4, 2, true), (preview.Status, preview.Total, preview.HiddenCount, preview.Complete));
        CollectionAssert.AreEquivalent(new[] { "grok-4", "gpt-5.4" }, preview.Hidden.Select(static model => model.Id).ToArray(), "the models hidden by the saved rules count too");

        var invalid = service.Visibility(new("epoch", "cursor", ["regex:("], null));
        Assert.AreEqual("invalid", invalid.Status);
        StringAssert.Contains(invalid.Problem, "not a valid regular expression");
        Assert.AreEqual("stale_epoch", service.Visibility(new("other", "cursor", null, null)).Status);
        Assert.AreEqual("invalid_request", service.Visibility(new("epoch", "cursor", [new string('a', 1025)], null)).Status);
    }

    [TestMethod]
    public async Task ADeprecatedModelIsMarked_WithTheDateItRetires()
    {
        await using var registry = new ModelProviderRegistry();
        var id = new ModelProviderId("anthropic");
        var descriptor = new ModelProviderDescriptor(id, "Anthropic");
        var retiresAt = DateTimeOffset.Parse("2027-03-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var models = new[]
        {
            new AgentModelInfo("old-model", Capabilities: new Dictionary<string, object?> { ["status"] = "deprecated", ["retiresAt"] = retiresAt }),
            // models.dev writes the status as text, and a saved list gives it back as JSON.
            new AgentModelInfo("listed-model", Capabilities: new Dictionary<string, object?> { ["status"] = JsonDocument.Parse("\"deprecated\"").RootElement.Clone() }),
            new AgentModelInfo("beta-model", Capabilities: new Dictionary<string, object?> { ["status"] = "beta" }),
        };
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => models));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");

        var result = await service.Models(new("epoch", id.Value), CancellationToken.None);

        Assert.AreEqual(true, result.Models[0].Deprecated);
        Assert.AreEqual(retiresAt, result.Models[0].RetiresAt);
        Assert.AreEqual(true, result.Models[1].Deprecated);
        Assert.IsNull(result.Models[1].RetiresAt);
        Assert.IsNull(result.Models[2].Deprecated);
    }

    [TestMethod]
    public async Task DisabledFailedAndUnconfiguredRemainExplicitWithoutDefaultInventory()
    {
        await using var registry = new ModelProviderRegistry();
        var disabled = new ModelProviderDescriptor(new("disabled"), "Disabled") { IsEnabled = false, DefaultModelId = "placeholder" };
        registry.RegisterOrReplace(disabled, () => throw new AssertFailedException("Disabled provider must never start."));
        var failed = new ModelProviderDescriptor(new("failure"), "Failure");
        registry.RegisterOrReplace(failed, () => new LiteralRuntime(failed, () => throw new InvalidOperationException("private provider diagnostic")));
        var initialization = new ModelProviderInitializationService(registry);
        var service = new ModelCatalogService(registry, initialization, "epoch");
        var off = await service.Models(new("epoch", "disabled"), CancellationToken.None);
        Assert.AreEqual("unavailable", off.Status);
        Assert.AreEqual("Disabled", off.Availability);
        Assert.IsEmpty(off.Models);
        var testedOff = await service.Probe(new("epoch", "disabled"), CancellationToken.None);
        Assert.AreEqual("ok", testedOff.Status);
        Assert.AreEqual("Disabled", testedOff.Availability);
        var error = await service.Models(new("epoch", "failure"), CancellationToken.None);
        Assert.AreEqual("unavailable", error.Status);
        Assert.AreEqual("Failed", error.Availability);
        Assert.IsEmpty(error.Models);
        Assert.IsFalse(JsonSerializer.Serialize(error).Contains("private provider diagnostic", StringComparison.Ordinal));
        var catalogOnly = new ModelCatalogService();
        Assert.AreEqual("unconfigured", catalogOnly.Providers(new("epoch")).Status);
        Assert.AreEqual("unconfigured", (await catalogOnly.Models(new("epoch", "failure"), CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task BoundProviderAndModelWindowsReportOmissions()
    {
        await using var registry = new ModelProviderRegistry();
        var models = Enumerable.Range(0, ModelCatalogService.MaximumModels + 7).Select(index => new AgentModelInfo($"model-{index:D4}")).ToArray();
        for (var index = 0; index < 33; index++)
        {
            var descriptor = new ModelProviderDescriptor(new($"provider-{index:D2}"), $"Provider {index:D2}");
            registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => models));
        }
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        var providers = service.Providers(new("epoch"));
        Assert.HasCount(32, providers.Providers);
        Assert.IsTrue(providers.Truncated);
        var result = await service.Models(new("epoch", "provider-00"), CancellationToken.None);
        Assert.HasCount(ModelCatalogService.MaximumModels, result.Models);
        Assert.IsTrue(result.Truncated);
        Assert.AreEqual($"model-{ModelCatalogService.MaximumModels - 1:D4}", result.Models[^1].Id);
    }

    [TestMethod]
    public async Task LargeProviderInventoryIsSentWhole()
    {
        // Azure OpenAI lists 475 models in one page; the ones after the 128th were once left out of every list.
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("azure-openai"), "Azure OpenAI", "openai-responses");
        var models = Enumerable.Range(0, 475).Select(index => new AgentModelInfo($"model-{index:D3}", $"Model {index}",
            "A model of a large inventory.", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High],
            Capabilities: new Dictionary<string, object?> { ["contextWindow"] = 400_000L, ["supportsToolCall"] = true })).ToArray();
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => models));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        var result = await service.Models(new("epoch", descriptor.ProviderId.Value), CancellationToken.None);
        Assert.AreEqual("ok", result.Status);
        Assert.IsFalse(result.Truncated);
        CollectionAssert.AreEqual(models.Select(static model => model.Id).ToArray(), result.Models.Select(static model => model.Id).ToArray());
        Assert.AreEqual(400_000, result.Models[424].ContextTokens);
    }

    [TestMethod]
    public async Task EscapedWorstCaseModelPayloadIsTruncatedBeforeTheBridgeLimit()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("literal-provider"), "Literal provider");
        var models = Enumerable.Range(0, ModelCatalogService.MaximumModels).Select(index => new AgentModelInfo($"model-{index:D4}",
            new string('\u0001', 256), new string('\u0001', 1024))).ToArray();
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => models));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        var result = await service.Models(new("epoch", descriptor.ProviderId.Value), CancellationToken.None);
        Assert.AreEqual("ok", result.Status);
        Assert.IsTrue(result.Truncated);
        Assert.IsTrue(result.Models.Count > 0 && result.Models.Count < ModelCatalogService.MaximumModels);
        var wireBytes = JsonSerializer.SerializeToUtf8Bytes(result, DesktopJsonContext.Default.ModelCatalogModelsResponse).Length;
        Assert.IsTrue(wireBytes <= ModelCatalogService.MaximumModelsResponseBytes, $"Model response exceeded its bound: {wireBytes} bytes.");
        Assert.AreEqual($"model-{result.Models.Count - 1:D4}", result.Models[^1].Id);
    }

    [TestMethod]
    public async Task RefreshReplacesAProvidersCachedModels_ForTheInventoryAndSessionChoices()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("selected"), "Selected");
        IReadOnlyList<AgentModelInfo> offered = [new("retired")];
        var probes = 0;
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () => { probes++; return offered; }));
        var other = new ModelProviderDescriptor(new("other"), "Other");
        registry.RegisterOrReplace(other, () => throw new AssertFailedException("Refresh only the chosen provider."));
        var initialization = new ModelProviderInitializationService(registry);
        var service = new ModelCatalogService(registry, initialization, "epoch");
        Assert.AreEqual("retired", (await service.Models(new("epoch", "selected"), default)).Models.Single().Id);

        offered = [new("new-model")];
        Assert.AreEqual("retired", (await service.Models(new("epoch", "selected"), default)).Models.Single().Id, "an ordinary read uses the cache");
        Assert.AreEqual("ok", (await service.Probe(new("epoch", "selected"), default)).Status);

        Assert.AreEqual("new-model", (await service.Models(new("epoch", "selected"), default)).Models.Single().Id);
        Assert.AreEqual("new-model", (await initialization.GetModelsAsync(descriptor.ProviderId)).Single().Id, "session choices read the same refreshed inventory");
        Assert.AreEqual(2, probes, "the original provider runtime is probed again");
    }

    [TestMethod]
    public async Task ExplicitProbeRetainsWorkAcrossCallerCancellationAndHostDrain()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("selected"), "Selected", "literal-type")
        { IsDefault = true, DefaultModelId = "configured-not-inventory", DefaultReasoningEffort = AgentReasoningEffort.XHigh };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        registry.RegisterOrReplace(descriptor, () => new GatedRuntime(descriptor, entered, release, () => Interlocked.Increment(ref count)));
        var other = new ModelProviderDescriptor(new("other"), "Other");
        registry.RegisterOrReplace(other, () => throw new AssertFailedException("Do not probe other providers."));
        var initialization = new ModelProviderInitializationService(registry);
        var service = new ModelCatalogService(registry, initialization, "epoch");
        var list = service.Providers(new("epoch"));
        Assert.HasCount(2, list.Providers);
        var selected = list.Providers.Single(value => value.Id == "selected");
        var plain = list.Providers.Single(value => value.Id == "other");
        Assert.AreEqual("Unknown", selected.Availability);
        Assert.AreEqual("literal-type", selected.Type);
        Assert.AreEqual("configured-not-inventory", selected.DefaultModel);
        Assert.AreEqual("XHigh", selected.DefaultReasoningEffort);
        Assert.IsNull(plain.DefaultReasoningEffort);
        Assert.IsTrue(selected.IsDefault);
        Assert.IsNull(selected.ObservedAt);
        Assert.AreEqual(0, count);
        Assert.AreEqual("stale_epoch", (await service.Probe(new("stale", "selected"), default)).Status);
        Assert.AreEqual("not_found", (await service.Probe(new("epoch", "missing"), default)).Status);
        Assert.AreEqual(0, count);
        using var canceled = new CancellationTokenSource();
        var probe = service.Probe(new("epoch", "selected"), canceled.Token);
        try
        {
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("busy", (await service.Probe(new("epoch", "other"), default)).Status);
            canceled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await probe);
            service.CloseAdmission();
            Assert.AreEqual("closed", (await service.Probe(new("epoch", "selected"), default)).Status);
            var drain = service.DrainAsync();
            Assert.IsFalse(drain.IsCompleted);
            release.TrySetResult();
            await drain.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual(1, count);
            Assert.AreEqual("closed", service.Providers(new("epoch")).Status);
            Assert.AreEqual(ModelProviderAvailability.Ready, initialization.CurrentStates.Single(value => value.ProviderId == descriptor.ProviderId).Availability);
        }
        finally { release.TrySetResult(); await service.DrainAsync().WithinAsync(TestTime.Seconds(5)); }
    }

    [TestMethod]
    public async Task FailedProbeDoesNotDiscloseProviderDiagnostics()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("failure"), "Failure");
        registry.RegisterOrReplace(descriptor, () => new LiteralRuntime(descriptor, () =>
            throw new InvalidOperationException("https://private.example/token?secret=never-expose")));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        var result = await service.Probe(new("epoch", "failure"), default);
        Assert.AreEqual("ok", result.Status);
        Assert.AreEqual("Failed", result.Availability);
        Assert.IsNull(result.Reason, "A failure the page has no text for gives no reason.");
        Assert.IsFalse(JsonSerializer.Serialize(result).Contains("private.example", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(service.Providers(new("epoch"))).Contains("private.example", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("claude-code-signed-out")]
    [DataRow("copilot-sdk-signed-out")]
    [DataRow("copilot-sdk-not-found")]
    [DataRow("copilot-sdk-unavailable")]
    public async Task FailedProbeNamesAKnownReasonWithoutItsMessage(string category)
    {
        await using var registry = new ModelProviderRegistry();
        var signedOut = new ModelProviderDescriptor(new("signed-out"), "Signed out");
        registry.RegisterOrReplace(signedOut, () => new ResultRuntime(signedOut, new ModelProviderProbeResult
        {
            ProviderId = signedOut.ProviderId, Availability = ModelProviderAvailability.Failed,
            StatusMessage = "private provider diagnostic", ErrorCategory = category,
        }));
        var other = new ModelProviderDescriptor(new("other"), "Other");
        registry.RegisterOrReplace(other, () => new ResultRuntime(other, new ModelProviderProbeResult
        {
            ProviderId = other.ProviderId, Availability = ModelProviderAvailability.Failed,
            StatusMessage = "private provider diagnostic", ErrorCategory = "https://private.example/unknown-category",
        }));
        var ready = new ModelProviderDescriptor(new("ready"), "Ready");
        registry.RegisterOrReplace(ready, () => new ResultRuntime(ready, new ModelProviderProbeResult
        {
            ProviderId = ready.ProviderId, Availability = ModelProviderAvailability.Ready, ErrorCategory = category,
        }));
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");

        var result = await service.Probe(new("epoch", "signed-out"), default);
        Assert.AreEqual("Failed", result.Availability);
        Assert.AreEqual(category, result.Reason);
        Assert.IsFalse(JsonSerializer.Serialize(result).Contains("private", StringComparison.Ordinal));

        var unknown = await service.Probe(new("epoch", "other"), default);
        Assert.AreEqual("Failed", unknown.Availability);
        Assert.IsNull(unknown.Reason);
        Assert.IsFalse(JsonSerializer.Serialize(unknown).Contains("private", StringComparison.Ordinal));
        Assert.IsNull((await service.Probe(new("epoch", "ready"), default)).Reason, "A provider that is ready has no reason to give.");

        // The list of the providers and the models of one say it too: a signed-out provider is shown as such, not as failed.
        var listed = service.Providers(new("epoch")).Providers.ToDictionary(static provider => provider.Id, static provider => provider.Reason);
        Assert.AreEqual(category, listed["signed-out"]);
        Assert.IsNull(listed["other"]);
        Assert.IsNull(listed["ready"]);
        var models = await service.Models(new("epoch", "signed-out"), default);
        Assert.AreEqual(("unavailable", category), (models.Status, models.Reason));
        Assert.IsFalse(JsonSerializer.Serialize(service.Providers(new("epoch"))).Contains("private", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ProviderProjectionBoundsConfiguredFieldsAndWireWithoutProbing()
    {
        await using var registry = new ModelProviderRegistry();
        for (var index = 0; index < 33; index++)
        {
            var descriptor = new ModelProviderDescriptor(new($"literal-{index:D2}"), new string('\u0001', 1024), new string('\u0001', 1024))
            { DefaultModelId = new string('\u0001', 1024) };
            registry.RegisterOrReplace(descriptor, () => throw new AssertFailedException("Listing must not instantiate a runtime."));
        }
        var service = new ModelCatalogService(registry, new ModelProviderInitializationService(registry), "epoch");
        var result = service.Providers(new("epoch"));
        Assert.HasCount(32, result.Providers);
        Assert.IsTrue(result.Truncated);
        Assert.IsTrue(result.Providers.All(value => value.Name.Length == 256 && value.Type.Length == 256 && value.DefaultModel!.Length == 256));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, DesktopJsonContext.Default.ModelCatalogProvidersResponse).Length;
        Assert.IsTrue(bytes < 256 * 1024, $"Provider projection exceeded its bounded wire: {bytes} bytes.");
        Assert.AreEqual("not_found", (await service.Probe(new("epoch", "literal-32"), default)).Status);
    }

    [TestMethod]
    public async Task DrainAsync_CancelsCooperativeStartupProbeImmediately()
    {
        await using var registry = new ModelProviderRegistry();
        var descriptor = new ModelProviderDescriptor(new("slow-cooperative"), "Slow Cooperative");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.RegisterOrReplace(descriptor, () => new CooperativeRuntime(descriptor, entered, canceled));
        var initialization = new ModelProviderInitializationService(
            registry,
            new ModelProviderInitializationOptions { DefaultProbeTimeout = TimeSpan.FromSeconds(30) }); // not a limit
        var service = new ModelCatalogService(registry, initialization, "epoch");

        _ = service.StartInitialization(Task.CompletedTask);
        await entered.Task.WithinAsync(TestTime.Seconds(5));

        await service.DrainAsync().WithinAsync(TestTime.Seconds(5));
        Assert.IsTrue(canceled.Task.IsCompletedSuccessfully, "Desktop provider drain should cancel cooperative startup probes immediately.");
        await initialization.DrainAsync().WithinAsync(TestTime.Seconds(5));
    }

    private sealed class CooperativeRuntime(ModelProviderDescriptor descriptor, TaskCompletionSource entered, TaskCompletionSource canceled) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token = default) => Task.CompletedTask;
        public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken token = default)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }

            return new ModelProviderProbeResult { ProviderId = descriptor.ProviderId };
        }
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new AssertFailedException("No turns.");
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public Task<IAgentSession> ResumeSessionAsync(string id, AgentSessionResumeOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GatedRuntime(ModelProviderDescriptor descriptor, TaskCompletionSource entered,
        TaskCompletionSource release, Action count) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token = default) => Task.CompletedTask;
        public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken token = default)
        {
            count(); entered.TrySetResult(); await release.Task;
            return new ModelProviderProbeResult { ProviderId = descriptor.ProviderId };
        }
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new AssertFailedException("No turns.");
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public Task<IAgentSession> ResumeSessionAsync(string id, AgentSessionResumeOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ResultRuntime(ModelProviderDescriptor descriptor, ModelProviderProbeResult result) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken token = default) => Task.FromResult(result);
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new AssertFailedException("No turns.");
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public Task<IAgentSession> ResumeSessionAsync(string id, AgentSessionResumeOptions options, CancellationToken token = default) => throw new AssertFailedException("No sessions.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LiteralRuntime(ModelProviderDescriptor descriptor, Func<IReadOnlyList<AgentModelInfo>> models) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;
        public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken token = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = descriptor.ProviderId, Models = models() });
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new AssertFailedException("No turn execution in model catalog tests.");
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken token = default)
            => throw new AssertFailedException("No session creation in model catalog tests.");
        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken token = default)
            => throw new AssertFailedException("No session resume in model catalog tests.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
