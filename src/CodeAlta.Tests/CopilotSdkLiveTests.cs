using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotSdkLiveTests
{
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
