using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;

namespace CodeAlta.Agent.OpenAI.Codex;

internal static class CodexSubscriptionStaticModelCatalog
{
    private const long DefaultOutputTokenLimit = 128_000;

    // Context windows are input limits, as in discovery. Only the models with a larger maximum offer a second size.
    private static readonly CodexStaticModel[] Models =
    [
        new("gpt-6.3-astra", "GPT-6.3 Astra", 272_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6.2-sol", "GPT-6.2 Sol", 500_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6.2-astra", "GPT-6.2 Astra", 272_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6.1-sol", "GPT-6.1 Sol", 500_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6.1-terra", "GPT-6.1 Terra", 500_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6-astra", "GPT-6 Astra", 272_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6-sol", "GPT-6 Sol", 272_000, 872_000, AgentReasoningEffort.Medium, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-6-luna", "GPT-6 Luna", 272_000, 872_000, AgentReasoningEffort.Medium, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-5.6-sol", "GPT-5.6 Sol", 272_000, 872_000, AgentReasoningEffort.Low, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-5.6-terra", "GPT-5.6 Terra", 272_000, 872_000, AgentReasoningEffort.Medium, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-5.6-luna", "GPT-5.6 Luna", 272_000, 872_000, AgentReasoningEffort.Medium, SupportsMaxReasoningEffort: true, UseResponsesLite: true, WebSearchSupportsImage: true),
        new("gpt-5.5", "GPT-5.5", 272_000, 272_000, AgentReasoningEffort.Medium, WebSearchSupportsImage: true),
        new("gpt-5.4", "GPT-5.4", 272_000, 1_000_000, AgentReasoningEffort.Medium, WebSearchSupportsImage: true),
        new("gpt-5.4-mini", "GPT-5.4 mini", 272_000, 272_000, AgentReasoningEffort.Medium, WebSearchSupportsImage: true, DefaultTextVerbosity: "medium"),
        new("gpt-5.3-codex", "GPT-5.3 Codex", 272_000, 272_000, AgentReasoningEffort.High),
        new("gpt-5.2", "GPT-5.2", 272_000, 272_000, AgentReasoningEffort.Medium, SupportsImageDetailOriginal: false),
    ];

    public static IReadOnlyList<AgentModelInfo> List(ModelProviderRuntimeDescriptor providerDescriptor)
        => List(providerDescriptor, isFallback: false);

    public static IReadOnlyList<AgentModelInfo> List(ModelProviderRuntimeDescriptor providerDescriptor, bool isFallback)
    {
        ArgumentNullException.ThrowIfNull(providerDescriptor);

        return Models
            .Select(model => CreateModelInfo(model, providerDescriptor, isFallback))
            .ToArray();
    }

    public static bool Contains(string modelId)
        => Models.Any(model => string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));

    private static AgentModelInfo CreateModelInfo(
        CodexStaticModel model,
        ModelProviderRuntimeDescriptor providerDescriptor,
        bool isFallback)
    {
        var capabilities = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = "codex-static-fallback",
            ["supportedInApi"] = true,
            ["hidden"] = false,
            ["listable"] = true,
            ["supportsReasoningSummary"] = true,
            ["supportsReasoningSummaries"] = true,
            ["supportsEncryptedReasoning"] = true,
            ["supportsTextVerbosity"] = true,
            ["supportVerbosity"] = true,
            ["supportsTools"] = true,
            ["supportsImageInput"] = true,
            ["supportsAudioInput"] = false,
            ["inputModalities"] = new[] { "text", "image" },
            ["webSearchToolType"] = model.WebSearchSupportsImage ? "text_and_image" : "text",
            ["supportsParallelToolCalls"] = !model.UseResponsesLite,
            ["supportsImageDetailOriginal"] = model.SupportsImageDetailOriginal,
            ["useResponsesLite"] = model.UseResponsesLite,
            ["defaultTextVerbosity"] = model.DefaultTextVerbosity,
            ["requiresWebSocket"] = false,
            ["contextWindow"] = model.ContextWindow,
            ["contextWindowTokens"] = model.ContextWindow,
            ["inputTokenLimit"] = model.ContextWindow,
            ["maxInputTokens"] = model.ContextWindow,
            ["outputTokenLimit"] = DefaultOutputTokenLimit,
            ["maxTokens"] = DefaultOutputTokenLimit,
            [AgentTokenBudgetResolver.CompactionRatioCapabilityKey] = OpenAIKnownModelLimits.CodexCompactionRatio,
        };
        if (isFallback)
        {
            capabilities[AgentModelInfo.CatalogFallbackKey] = true;
        }

        return new(
            model.Id,
            DisplayName: model.DisplayName,
            Provider: providerDescriptor.ProviderKey,
            DefaultReasoningEffort: model.DefaultReasoningEffort,
            SupportedReasoningEfforts: CreateSupportedReasoningEfforts(model),
            Capabilities: capabilities)
        {
            ContextSizes = model.MaxContextWindow > model.ContextWindow ? [model.ContextWindow, model.MaxContextWindow] : null,
        };
    }

    private static IReadOnlyList<AgentReasoningEffort> CreateSupportedReasoningEfforts(CodexStaticModel model)
    {
        var efforts = new List<AgentReasoningEffort>
        {
            AgentReasoningEffort.Low,
            AgentReasoningEffort.Medium,
            AgentReasoningEffort.High,
            AgentReasoningEffort.XHigh,
        };
        if (model.SupportsMaxReasoningEffort)
        {
            efforts.Add(AgentReasoningEffort.Max);
        }

        return efforts;
    }

    private sealed record CodexStaticModel(
        string Id,
        string DisplayName,
        long ContextWindow,
        long MaxContextWindow,
        AgentReasoningEffort DefaultReasoningEffort,
        bool SupportsMaxReasoningEffort = false,
        bool UseResponsesLite = false,
        bool WebSearchSupportsImage = false,
        bool SupportsImageDetailOriginal = true,
        string DefaultTextVerbosity = "low");
}
