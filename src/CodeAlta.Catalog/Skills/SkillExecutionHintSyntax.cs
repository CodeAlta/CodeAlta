using CodeAlta.Agent;
using CodeAlta.Catalog.ModelTiers;

namespace CodeAlta.Catalog.Skills;

/// <summary>
/// Kind of model entry declared in skill frontmatter.
/// </summary>
public enum SkillModelCandidateKind
{
    /// <summary>Explicitly keeps the active session's model (<c>inherit</c>).</summary>
    Inherit = 0,

    /// <summary>Selects a model from a CodeAlta model tier (<c>tier:complex</c>, <c>tier:standard</c>, <c>tier:quick</c>, or <c>tier:&lt;custom&gt;</c>).</summary>
    Tier = 1,

    /// <summary>Selects a model by provider ref (<c>provider:model[@effort]</c>), bare model id, or family alias.</summary>
    Model = 2,
}

/// <summary>
/// Parsed model entry from a skill's <c>model</c> or <c>tier</c> frontmatter.
/// </summary>
/// <param name="Kind">What kind of target this candidate represents.</param>
/// <param name="RawValue">The original trimmed frontmatter text.</param>
/// <param name="Tier">The parsed tier when <paramref name="Kind"/> is <see cref="SkillModelCandidateKind.Tier"/>.</param>
/// <param name="ModelSpec">The model specification without any trailing <c>@effort</c> when <paramref name="Kind"/> is <see cref="SkillModelCandidateKind.Model"/>.</param>
/// <param name="Effort">Optional reasoning effort attached via <c>@effort</c>.</param>
public sealed record SkillModelCandidate(
    SkillModelCandidateKind Kind,
    string RawValue,
    ModelTier? Tier = null,
    string? ModelSpec = null,
    AgentReasoningEffort? Effort = null);

/// <summary>
/// Parses and validates <c>model</c>, <c>tier</c>, and <c>effort</c> (<c>reasoning-effort</c> / <c>reasoning_effort</c>)
/// hints from skill frontmatter.
/// </summary>
public static class SkillExecutionHintSyntax
{
    /// <summary>Sentinel value that explicitly preserves the session's own model, tier, or effort.</summary>
    public const string InheritValue = "inherit";

    private const string TierPrefix = "tier:";

    /// <summary>
    /// Parses a reasoning effort hint (<c>none</c>, <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>,
    /// <c>xhigh</c>, <c>max</c>, or <c>inherit</c>).
    /// </summary>
    /// <param name="value">Frontmatter effort value.</param>
    /// <param name="effort">Parsed reasoning effort, or <see langword="null"/> when <paramref name="isInherit"/> is <see langword="true"/>.</param>
    /// <param name="isInherit">Set to <see langword="true"/> when <paramref name="value"/> is <c>inherit</c>.</param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is a recognized effort or <c>inherit</c>.</returns>
    public static bool TryParseEffort(string? value, out AgentReasoningEffort? effort, out bool isInherit)
    {
        effort = null;
        isInherit = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToLowerInvariant();
        if (string.Equals(normalized, InheritValue, StringComparison.Ordinal))
        {
            isInherit = true;
            return true;
        }

        effort = normalized switch
        {
            "none" => AgentReasoningEffort.None,
            "minimal" => AgentReasoningEffort.Minimal,
            "low" => AgentReasoningEffort.Low,
            "medium" => AgentReasoningEffort.Medium,
            "high" => AgentReasoningEffort.High,
            "xhigh" => AgentReasoningEffort.XHigh,
            "max" => AgentReasoningEffort.Max,
            "persistent" => AgentReasoningEffort.Persistent,
            _ => null,
        };
        return effort is not null;
    }

    /// <summary>
    /// Parses a model tier hint (<c>complex</c>, <c>standard</c>, <c>quick</c>, a custom tier name, or <c>inherit</c>).
    /// </summary>
    /// <param name="value">Frontmatter tier value.</param>
    /// <param name="tier">Parsed model tier, or <see langword="null"/> when <paramref name="isInherit"/> is <see langword="true"/>.</param>
    /// <param name="isInherit">Set to <see langword="true"/> when <paramref name="value"/> is <c>inherit</c>.</param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is a recognized tier or <c>inherit</c>.</returns>
    public static bool TryParseTier(string? value, out ModelTier? tier, out bool isInherit)
    {
        tier = null;
        isInherit = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, InheritValue, StringComparison.OrdinalIgnoreCase))
        {
            isInherit = true;
            return true;
        }

        tier = ModelTier.TryParse(trimmed, out var parsed) ? parsed : null;
        return tier is not null;
    }

    /// <summary>
    /// Parses one entry from a skill's <c>model</c> frontmatter field.
    /// </summary>
    /// <param name="value">Frontmatter model entry.</param>
    /// <param name="candidate">Parsed candidate when valid.</param>
    /// <param name="error">Validation message when invalid.</param>
    /// <returns><see langword="true"/> when the entry is syntactically valid.</returns>
    public static bool TryParseModelCandidate(string? value, out SkillModelCandidate candidate, out string? error)
    {
        candidate = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Model entry must not be empty.";
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, InheritValue, StringComparison.OrdinalIgnoreCase))
        {
            candidate = new SkillModelCandidate(SkillModelCandidateKind.Inherit, trimmed);
            return true;
        }

        if (trimmed.StartsWith(TierPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var tierPart = trimmed[TierPrefix.Length..].Trim();
            AgentReasoningEffort? tierEffort = null;
            var tierAt = tierPart.LastIndexOf('@');
            if (tierAt >= 0)
            {
                var suffix = tierPart[(tierAt + 1)..].Trim();
                if (!TryParseEffort(suffix, out var parsedEffort, out var isInherit) || isInherit || parsedEffort is null)
                {
                    error = $"Model entry '{trimmed}' has unrecognized reasoning effort '{suffix}'. Use none, minimal, low, medium, high, xhigh, max, or persistent.";
                    return false;
                }

                tierEffort = parsedEffort;
                tierPart = tierPart[..tierAt].Trim();
            }

            if (!ModelTier.TryParse(tierPart, out var parsedTier))
            {
                error = $"Model entry '{trimmed}' has unrecognized tier '{tierPart}'. Use complex, standard, quick or a tier of your own.";
                return false;
            }

            candidate = new SkillModelCandidate(SkillModelCandidateKind.Tier, trimmed, Tier: parsedTier, Effort: tierEffort);
            return true;
        }

        var spec = trimmed;
        AgentReasoningEffort? effort = null;
        var at = trimmed.LastIndexOf('@');
        if (at >= 0)
        {
            var suffix = trimmed[(at + 1)..].Trim();
            if (suffix.Length == 0)
            {
                error = $"Model entry '{trimmed}' must not end with '@'.";
                return false;
            }

            if (TryParseEffort(suffix, out var parsedEffort, out var isInherit) && !isInherit && parsedEffort is not null)
            {
                spec = trimmed[..at].Trim();
                if (spec.Length == 0)
                {
                    error = $"Model entry '{trimmed}' must include a model before '@'.";
                    return false;
                }

                effort = parsedEffort;
            }
        }

        if (spec.StartsWith(':') || spec.EndsWith(':'))
        {
            error = $"Model entry '{trimmed}' must include both a provider and a model around ':'.";
            return false;
        }

        candidate = new SkillModelCandidate(SkillModelCandidateKind.Model, trimmed, ModelSpec: spec, Effort: effort);
        return true;
    }
}
