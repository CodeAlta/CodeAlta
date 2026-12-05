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

    [TestMethod]
    public void RoutingCatalog_PreservesServerOrderAndOpaqueIds_AndFiltersUnavailableChoices()
    {
        var list = RoutingCatalog();
        list.Models = [new() { Id = "FUSION", Name = "Internal name" }, new() { Id = "auto", Name = "Automatic", Billing = new() { Multiplier = 1, DiscountPercent = 12 } }, new() { Id = "fusion" }];
        var models = CopilotSdkModels.Present(list, null, new Dictionary<string, string> { ["fusion_tier"] = "retired", ["auto_tier"] = "hidden" });
        CollectionAssert.AreEqual(new[] { "fusion", "auto" }, models.Select(m => m.Id).ToArray());
        var fusion = models[0];
        Assert.AreEqual("Copilot Fusion", fusion.DisplayName);
        var tier = fusion.Options!.Single();
        Assert.AreEqual(("fusion_tier", "Tier", "standard"), (tier.Id, tier.Name, tier.Value));
        CollectionAssert.AreEqual(new AgentModelOptionValue[] { new("high", "Fusion High"), new("standard", "Standard"), new("max", "Max") }, tier.Values.ToArray());
        var auto = models[1];
        Assert.AreEqual("Automatic", auto.DisplayName);
        StringAssert.Contains(auto.Description, "12% discount");
        StringAssert.Contains(auto.Description, "1×");
        var routing = auto.Options!.Single();
        Assert.AreEqual(("auto_tier", "Routing", "default"), (routing.Id, routing.Name, routing.Value));
        CollectionAssert.AreEqual(new AgentModelOptionValue[] { new("default", "Default"), new("balanced", "Standard"), new("fast", "Quickest"), new("new-ID", "new-ID") }, routing.Values.ToArray());

        list.Models.Clear();
        list.Auto!.DefaultTier = "fast";
        models = CopilotSdkModels.Present(list, null);
        Assert.AreEqual("high", models.Single(m => m.Id == "fusion").Options!.Single().Value);
        Assert.AreEqual("default", models.Single(m => m.Id == "auto").Options!.Single().Value);
        foreach (var descriptor in list.Auto.Tiers) descriptor.Status.Enabled = false;
        Assert.IsEmpty(CopilotSdkModels.Present(list, null));
        list.Models.Add(new() { Id = "auto" });
        Assert.IsNull(CopilotSdkModels.Present(list, null).Single().Options);
    }

    internal static ModelList RoutingCatalog() => new()
    {
        Auto = new() { DefaultTier = "balanced", Tiers =
        [
            new() { Type = "multi", FusionTier = "High", Id = "critic", DisplayName = "Fusion High", Status = new() { Enabled = true } },
            new() { Type = "auto", FusionTier = "standard", Id = "balanced", DisplayName = "Standard", Status = new() { Enabled = true } },
            new() { Type = "fusion", Id = "max", DisplayName = "Max", Status = new() { Enabled = true } },
            new() { Type = "fusion", Id = "max", DisplayName = "Duplicate", Status = new() { Enabled = true } },
            new() { Type = "fusion", Id = "disabled" },
            new() { Type = "fusion", Id = "opaque-unsupported", Status = new() { Enabled = true } },
            new() { Type = "auto", Id = "fast", DisplayName = "Quickest", Status = new() { Enabled = true } },
            new() { Type = "auto", Id = "hidden", Status = new() { Enabled = true, PickerVisible = false } },
            new() { Type = "auto", Id = "new-ID", Status = new() { Enabled = true } },
            new() { Type = "auto", Id = "disabled" },
            new() { Type = "future", Id = "unknown", Status = new() { Enabled = true } },
        ] },
    };
}
