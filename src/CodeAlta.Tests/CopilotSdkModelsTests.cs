using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot.Rpc;

#pragma warning disable MCPSDK001
namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotSdkModelsTests
{
    [TestMethod]
    public void ConcreteModel_PreservesItsLimitsAndBillingTiers_AndUsesGitHubCatalog()
    {
        var list = new ModelList { Models = [new()
        {
            Id = "model", Name = "Model 1", Billing = new() { Multiplier = 2, TokenPrices = new() { MaxPromptTokens = 128000, LongContext = new() { MaxPromptTokens = 1000000 } } },
            SupportedReasoningEfforts = ["low", "high", "unknown-effort"], DefaultReasoningEffort = "high",
            Capabilities = new() { Supports = new() { Vision = true, ReasoningEffort = true }, Limits = new() { MaxContextWindowTokens = 900000, MaxPromptTokens = 800000, MaxOutputTokens = 100000 } },
        }] };
        var info = CopilotSdkModels.Present(list, new Catalog()).Single();
        Assert.AreEqual("model", info.Id);
        Assert.AreEqual("Model 1", info.DisplayName);
        StringAssert.Contains(info.Description, "2×");
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low, AgentReasoningEffort.High }, info.SupportedReasoningEfforts!.ToArray());
        Assert.AreEqual(AgentReasoningEffort.High, info.DefaultReasoningEffort);
        CollectionAssert.AreEqual(new long[] { 128000, 800000 }, info.ContextSizes!.ToArray());
        Assert.AreEqual(true, info.Capabilities![AgentReasoningEffortCapability.CompleteListKey]);
        Assert.AreEqual(true, info.Capabilities["supportsReasoning"]);
        Assert.AreEqual(true, info.Capabilities["supportsVision"]);
        Assert.AreEqual(900000L, info.Capabilities["contextWindow"]);
        Assert.AreEqual(128000L, info.Capabilities["inputTokenLimit"]);
        Assert.AreEqual(100000L, info.Capabilities["outputTokenLimit"]);
    }

    private sealed class Catalog : IPluginModelCatalog
    {
        public AgentModelInfo Describe(AgentModelInfo model, string? catalogModelId, string? catalogProviderId)
        {
            Assert.AreEqual("github-copilot", catalogProviderId);
            Assert.IsNull(catalogModelId);
            return model;
        }
    }
}
