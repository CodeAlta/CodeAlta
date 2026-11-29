using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotSdkLiveTests
{
    // Discovery only. Accounts need not be enrolled in either routing feature.
    [TestMethod]
    public async Task LocalCli_InspectsAdvertisedRoutingTiers()
    {
        if (Environment.GetEnvironmentVariable("CODEALTA_TEST_COPILOT_SDK_LIVE") != "1") Assert.Inconclusive("Set CODEALTA_TEST_COPILOT_SDK_LIVE=1 to use the local Copilot account.");
        using var temp = TestTempDirectory.Create();
        var settings = new PluginProviderSettings("copilot-live", CopilotSdkPlugin.PluginId, new Dictionary<string, object?>
        {
            ["auth_source"] = "copilot-cli", ["command"] = Environment.GetEnvironmentVariable("CODEALTA_TEST_COPILOT_COMMAND") ?? "/opt/homebrew/bin/copilot",
        });
        using var installer = new CopilotRuntimeInstaller(temp.Path);
        using var timeout = new CancellationTokenSource(TestTime.Minutes(2));
        var options = new CopilotSdkRuntimeOptions(settings, temp.Path, installer, new CopilotSdkClientFactory());
        await using var client = await options.StartAsync(temp.Path, timeout.Token);
        Assert.IsTrue((await client.AuthAsync(timeout.Token)).IsAuthenticated);
#pragma warning disable MCPSDK001 // Verify the server's experimental routing descriptors, not a hardcoded tier list.
        var list = await client.ModelsAsync(timeout.Token);
        var models = CopilotSdkModels.Present(list, null);
        Assert.IsNotEmpty(models);
        Console.WriteLine($"Listed {list.Models.Count} models; Auto default: {list.Auto?.DefaultTier ?? "(no metadata)"}.");
        foreach (var tier in list.Auto?.Tiers ?? [])
        {
            Console.WriteLine($"Tier {tier.Id}: type={tier.Type}, fusion={tier.FusionTier}, enabled={tier.Status.Enabled}, visible={tier.Status.PickerVisible != false}.");
            if (!tier.Status.Enabled || tier.Status.PickerVisible == false) continue;
            var fusion = (tier.FusionTier ?? (tier.Type == "fusion" ? tier.Id : null))?.ToLowerInvariant();
            if (fusion is "standard" or "high" or "max") Assert.Contains(fusion, ValuesOf("fusion"));
            if (tier.Type == "auto") Assert.Contains(tier.Id, ValuesOf("auto"));
        }
        foreach (var model in models.Where(m => m.Id is "fusion" or "auto"))
            Console.WriteLine($"{model.Id}: {string.Join(", ", ValuesOf(model.Id))}; {model.Description}");
        string[] ValuesOf(string modelId) => models.Single(m => m.Id == modelId).Options?.Single().Values.Select(v => v.Value).ToArray() ?? [];
#pragma warning restore MCPSDK001
    }

    // Opt-in: uses the local CLI sign-in and makes one billable model call. No tools are needed.
    [TestMethod]
    public async Task LocalCli_ProbesListsModelsAndRunsOneTurn()
    {
        if (Environment.GetEnvironmentVariable("CODEALTA_TEST_COPILOT_SDK_LIVE") != "1") Assert.Inconclusive("Set CODEALTA_TEST_COPILOT_SDK_LIVE=1 to use the local Copilot account.");
        using var temp = TestTempDirectory.Create();
        var key = new ModelProviderId("copilot-live");
        var settings = new PluginProviderSettings(key.Value, CopilotSdkPlugin.PluginId, new Dictionary<string, object?>
        {
            ["auth_source"] = "copilot-cli", ["command"] = Environment.GetEnvironmentVariable("CODEALTA_TEST_COPILOT_COMMAND") ?? "/opt/homebrew/bin/copilot",
        });
        using var installer = new CopilotRuntimeInstaller(temp.Path);
        using var timeout = new CancellationTokenSource(TestTime.Minutes(2));
        await using var runtime = new CopilotSdkModelProviderRuntime(new(key, "Copilot live", CopilotSdkPlugin.PluginId), new(settings, temp.Path, installer, new CopilotSdkClientFactory()));
        var probe = await runtime.ProbeAsync(timeout.Token);
        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability, probe.StatusMessage);
        Assert.IsNotEmpty(probe.Models);
        var model = Environment.GetEnvironmentVariable("CODEALTA_TEST_COPILOT_MODEL") ?? probe.Models.FirstOrDefault(m => m.Id.Contains("mini", StringComparison.OrdinalIgnoreCase))?.Id ?? probe.Models[0].Id;
        var response = await runtime.CreateTurnExecutor().ExecuteTurnAsync(new()
        {
            Provider = runtime.RuntimeDescriptor, ProviderId = key, ModelId = model, SessionId = "live", RunId = new("live-run"), WorkingDirectory = temp.Path,
            Conversation = [new(AgentConversationRole.User, [new AgentMessagePart.Text("Reply with the single word ready. Do not use tools.")])], Tools = [], State = new() { SessionId = "live", UpdatedAt = DateTimeOffset.UtcNow },
        }, static (_, _) => ValueTask.CompletedTask, timeout.Token);
        Assert.IsNotNull(response.ProviderSessionId);
        Assert.IsNotNull(response.ProviderState);
        var text = string.Concat(response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Select(p => p.Value));
        StringAssert.Contains(text.ToLowerInvariant(), "ready");
        Console.WriteLine($"Listed {probe.Models.Count} models; {model} completed a turn over spawned stdio.");
    }
}
