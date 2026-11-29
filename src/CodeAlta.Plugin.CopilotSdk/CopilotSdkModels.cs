using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Plugin.CopilotSdk;

internal static class CopilotSdkModels
{
    public static IReadOnlyList<AgentModelInfo> Present(ModelList list, IPluginModelCatalog? catalog)
        => [.. list.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id)).Select(m => Present(m, catalog))];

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
        var info = new AgentModelInfo(model.Id, string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
            model.Billing?.Multiplier is { } multiplier ? $"{multiplier:G}× premium request multiplier" : null, Provider: "github-copilot",
            DefaultReasoningEffort: ParseEffort(model.DefaultReasoningEffort), SupportedReasoningEfforts: efforts, Capabilities: capabilities) { ContextSizes = sizes };
        return catalog?.Describe(info, null, "github-copilot") ?? info;
    }

    private static AgentReasoningEffort? ParseEffort(string? effort) => Enum.TryParse<AgentReasoningEffort>(effort, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
}
