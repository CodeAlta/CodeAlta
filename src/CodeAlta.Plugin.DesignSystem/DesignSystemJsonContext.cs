using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>AOT-safe source-generated JSON serializer context for <c>CodeAlta.Plugin.DesignSystem</c>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(DesignSystemResolverFile))]
[JsonSerializable(typeof(DesignSystemDeckPatterns))]
[JsonSerializable(typeof(DesignSystemComponentRecipe))]
[JsonSerializable(typeof(DesignSystemAssetCatalog))]
[JsonSerializable(typeof(DesignSystemReviewDecisionSet))]
[JsonSerializable(typeof(List<DesignSystemReviewDecision>))]
[JsonSerializable(typeof(DesignSystemBoardManifest))]
[JsonSerializable(typeof(DesignSystemPagesConfig))]
[JsonSerializable(typeof(DesignSystemDocEntry))]
[JsonSerializable(typeof(DesignSystemBuildReceipt))]
[JsonSerializable(typeof(DesignSystemAuditReport))]
[JsonSerializable(typeof(DesignSystemDriftReport))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>))]
internal sealed partial class DesignSystemJsonContext : JsonSerializerContext;
