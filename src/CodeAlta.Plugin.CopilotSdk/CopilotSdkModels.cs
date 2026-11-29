using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Plugin.CopilotSdk;

internal static class CopilotSdkModels
{
    public const string FusionOption = "fusion_tier", AutoOption = "auto_tier";
    public static bool IsFusion(string? model) => string.Equals(model, "fusion", StringComparison.OrdinalIgnoreCase);
    public static bool IsAuto(string? model) => string.Equals(model, "auto", StringComparison.OrdinalIgnoreCase);

    // Auto ids are opaque and extensible. The pinned runtime accepts only these names for fusionTier.
    public static FusionTier? ParseFusionTier(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "standard" => FusionTier.Standard,
        "high" => FusionTier.High,
        "max" => FusionTier.Max,
        _ => null,
    };

    public static IReadOnlyList<AgentModelInfo> Present(ModelList list, IPluginModelCatalog? catalog, IReadOnlyDictionary<string, string>? choices = null)
    {
        var virtualIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var models = list.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id) && (!(IsFusion(m.Id) || IsAuto(m.Id)) || virtualIds.Add(m.Id)))
            .Select(m => Present(m, catalog)).ToList();
        List<AgentModelOptionValue> fusion = [], auto = [new("default", "Default")];
        string? defaultFusion = null;
        foreach (var tier in list.Auto?.Tiers ?? [])
        {
            if (!tier.Status.Enabled || tier.Status.PickerVisible == false || string.IsNullOrWhiteSpace(tier.Id)) continue;
            if (ParseFusionTier(!string.IsNullOrWhiteSpace(tier.FusionTier) ? tier.FusionTier : IsFusion(tier.Type) ? tier.Id : null) is { } fusionTier)
            {
                var key = fusionTier.Value;
                Add(fusion, key, tier.DisplayName);
                if (list.Auto!.DefaultTier == tier.Id || string.Equals(list.Auto.DefaultTier, key, StringComparison.OrdinalIgnoreCase)) defaultFusion = key;
            }
            if (IsAuto(tier.Type)) Add(auto, tier.Id, tier.DisplayName);
        }

        if (fusion.Count > 0) Offer("fusion", "Copilot Fusion", new(FusionOption, "Tier", fusion, defaultFusion ?? fusion[0].Value));
        if (auto.Count > 1) Offer("auto", "Auto", new(AutoOption, "Routing", auto, "default"));
        return models;

        static void Add(List<AgentModelOptionValue> values, string id, string name)
        {
            if (!values.Any(v => v.Value == id)) values.Add(new(id, string.IsNullOrWhiteSpace(name) ? id : name));
        }

        void Offer(string id, string name, AgentModelOption option)
        {
            if (choices?.GetValueOrDefault(option.Id) is { } saved && option.Values.Any(v => v.Value == saved))
                option = option with { Value = saved };
            var index = models.FindIndex(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var model = index >= 0 ? models[index] : Present(new Model { Id = id, Name = name }, catalog);
            model = model with { Id = id, DisplayName = IsFusion(id) ? name : model.DisplayName, Options = [option] };
            if (index >= 0) models[index] = model;
            else models.Add(model);
        }
    }

    private static AgentModelInfo Present(Model model, IPluginModelCatalog? catalog)
    {
        var limits = model.Capabilities.Limits;
        var prices = model.Billing?.TokenPrices;
        var max = prices?.LongContext?.MaxPromptTokens ?? limits?.MaxPromptTokens;
        if (max > limits?.MaxPromptTokens) max = limits.MaxPromptTokens;
        long[]? sizes = prices?.MaxPromptTokens is > 0 and var standard && prices.LongContext is not null && max > standard ? [standard, max.Value] : null;
        var efforts = model.SupportedReasoningEfforts?.Select(ParseEffort).OfType<AgentReasoningEffort>().Distinct().ToArray();
        var capabilities = new Dictionary<string, object?>
        {
            [AgentReasoningEffortCapability.CompleteListKey] = model.SupportedReasoningEfforts is not null,
            ["contextWindow"] = limits?.MaxContextWindowTokens, ["inputTokenLimit"] = sizes?[0] ?? limits?.MaxPromptTokens,
            ["outputTokenLimit"] = limits?.MaxOutputTokens, ["supportsVision"] = model.Capabilities.Supports?.Vision,
            ["supportsReasoning"] = efforts?.Length > 0 || model.Capabilities.Supports?.Thinking == true || model.Capabilities.Supports?.ReasoningEffort == true,
        };
        var description = model.Billing?.Multiplier is { } multiplier ? $"{multiplier:G}× premium request multiplier" : null;
        if (IsAuto(model.Id) && model.Billing?.DiscountPercent is > 0 and var discount)
            description = (description is null ? "" : description + "; ") + $"{discount:G}% discount";
        var info = new AgentModelInfo(model.Id, IsFusion(model.Id) ? "Copilot Fusion" : string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
            description, Provider: "github-copilot",
            DefaultReasoningEffort: ParseEffort(model.DefaultReasoningEffort), SupportedReasoningEfforts: efforts, Capabilities: capabilities) { ContextSizes = sizes };
        return catalog?.Describe(info, null, "github-copilot") ?? info;
    }

    private static AgentReasoningEffort? ParseEffort(string? effort) => Enum.TryParse<AgentReasoningEffort>(effort, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
}
