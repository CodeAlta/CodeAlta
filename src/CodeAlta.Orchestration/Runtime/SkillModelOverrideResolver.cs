using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// Context used to resolve a skill's <c>model</c>, <c>tier</c>, and <c>effort</c> frontmatter overrides
/// for a single run of a session.
/// </summary>
internal sealed record SkillModelResolutionContext(
    string SessionProviderKey,
    ModelProviderDescriptor? SessionProvider,
    IReadOnlyList<AgentModelInfo> SessionModels,
    IReadOnlyList<ModelProviderDescriptor> AllProviders,
    IReadOnlyList<ModelProviderStateSnapshot> ProviderStates,
    ModelTierScope? TierScope,
    string? SessionModelId,
    AgentReasoningEffort? SessionReasoningEffort,
    bool RequiresImageInput = false);

/// <summary>
/// Per-run model, reasoning effort, and context-size override resolved from one or more activated skills.
/// </summary>
/// <param name="ModelId">Overridden model id for this run, or <see langword="null"/> to keep the session model.</param>
/// <param name="ReasoningEffort">Overridden reasoning effort for this run when <paramref name="HasReasoningEffortOverride"/> is <see langword="true"/>.</param>
/// <param name="HasReasoningEffortOverride">Whether the reasoning effort was explicitly overridden (including cleared to <see langword="null"/>).</param>
/// <param name="Warnings">Non-blocking warnings explaining any skill hints that could not be resolved.</param>
/// <param name="ContextSize">Optional context size override (in tokens), for example when <c>opus[1m]</c> selects a 1M context window.</param>
/// <param name="ResolvedModelInfo">Resolved metadata of the overridden model when available, used for attachment/plugin preparation.</param>
internal sealed record SkillModelOverrideResult(
    string? ModelId,
    AgentReasoningEffort? ReasoningEffort,
    bool HasReasoningEffortOverride,
    IReadOnlyList<string> Warnings,
    long? ContextSize = null,
    AgentModelInfo? ResolvedModelInfo = null)
{
    public static SkillModelOverrideResult None { get; } = new(null, null, false, []);

    public bool HasOverride => !string.IsNullOrWhiteSpace(ModelId) || HasReasoningEffortOverride || ContextSize is not null;
}

/// <summary>
/// Resolves multi-provider skill execution hints (<c>model</c>, <c>tier</c>, and <c>effort</c>) into per-run
/// overrides without mutating session state.
/// </summary>
internal static class SkillModelOverrideResolver
{
    private const long ExtendedContextThreshold = 1_000_000;

    private static readonly FrozenSet<string> KnownProviderTypes = new[]
    {
        "claude-code",
        "anthropic",
        "copilot",
        "codex",
        "openai",
        "openai-chat",
        "openai-responses",
        "azure-openai",
        "google-genai",
        "vertex-ai",
        "mistral",
        "mistral-vibe",
        "xai",
        "llama-cpp",
        "openrouter",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ClaudeAliases = new[]
    {
        "opus",
        "sonnet",
        "haiku",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves per-run overrides for a single activated skill.
    /// </summary>
    public static SkillModelOverrideResult Resolve(SkillDescriptor skill, SkillModelResolutionContext context)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(context);
        return Resolve([skill], context);
    }

    /// <summary>
    /// Resolves per-run overrides across one or more skills activated together (for example, <c>/skill</c> mentions
    /// in a single prompt). In mention order, the first skill declaring a model or tier controls model selection,
    /// and the first skill declaring an effort supplies the skill-level effort.
    /// </summary>
    public static SkillModelOverrideResult Resolve(IReadOnlyList<SkillDescriptor> skills, SkillModelResolutionContext context)
    {
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(context);
        if (skills.Count == 0)
        {
            return SkillModelOverrideResult.None;
        }

        var modelOwner = skills.FirstOrDefault(static skill =>
            skill.Frontmatter.Models.Count > 0 || !string.IsNullOrWhiteSpace(skill.Frontmatter.Tier));
        var effortOwner = skills.FirstOrDefault(static skill => !string.IsNullOrWhiteSpace(skill.Frontmatter.Effort));

        if (modelOwner is null && effortOwner is null)
        {
            return SkillModelOverrideResult.None;
        }

        var warnings = new List<string>();

        // 1. Parse skill-level effort (from effort / reasoning-effort / reasoning_effort), keeping explicit `inherit`
        //    distinct from an omitted field so `effort: inherit` suppresses a tier target's default effort.
        AgentReasoningEffort? frontmatterEffort = null;
        var explicitInheritEffort = false;
        if (effortOwner is not null && !string.IsNullOrWhiteSpace(effortOwner.Frontmatter.Effort))
        {
            if (SkillExecutionHintSyntax.TryParseEffort(effortOwner.Frontmatter.Effort, out var parsedEffort, out var isInherit))
            {
                if (isInherit)
                {
                    explicitInheritEffort = true;
                }
                else
                {
                    frontmatterEffort = parsedEffort;
                }
            }
            else
            {
                warnings.Add($"Skill '{effortOwner.Name}' declares unrecognized effort '{effortOwner.Frontmatter.Effort}'; keeping the session effort.");
            }
        }

        // 2. Resolve ordered model / tier candidates, if any.
        string? overriddenModelId = null;
        AgentModelInfo? overriddenModelInfo = null;
        long? overriddenContextSize = null;
        AgentReasoningEffort? candidateEffort = null;
        AgentReasoningEffort? tierPreferredEffort = null;

        if (modelOwner is not null)
        {
            var candidates = CollectCandidates(modelOwner.Frontmatter, out var syntaxErrors);
            if (candidates.Count == 0 && syntaxErrors.Count > 0)
            {
                warnings.Add($"Skill '{modelOwner.Name}' could not resolve its model override ({string.Join("; ", syntaxErrors)}); keeping the session model.");
            }
            else if (candidates.Count > 0)
            {
                var failureReasons = new List<string>(syntaxErrors);
                var resolved = false;
                foreach (var candidate in candidates)
                {
                    var outcome = TryResolveCandidateOnSessionProvider(candidate, context);
                    if (outcome.Matched)
                    {
                        overriddenModelId = outcome.ModelId;
                        overriddenModelInfo = outcome.ModelInfo;
                        overriddenContextSize = outcome.ContextSize;
                        candidateEffort = outcome.CandidateEffort;
                        tierPreferredEffort = outcome.TierPreferredEffort;
                        resolved = true;
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(outcome.FailureReason))
                    {
                        failureReasons.Add(outcome.FailureReason);
                    }
                }

                if (!resolved)
                {
                    var reason = failureReasons.Count == 0
                        ? "no matching model is available"
                        : string.Join("; ", failureReasons.Distinct(StringComparer.Ordinal));
                    warnings.Add($"Skill '{modelOwner.Name}' could not apply its model override ({reason}); running on the session model.");
                }
            }
        }

        // 3. Resolve final reasoning effort against the effective model (overridden model or session model).
        var modelChanged = overriddenModelId is not null &&
                           !string.Equals(overriddenModelId, context.SessionModelId, StringComparison.OrdinalIgnoreCase);
        var effectiveModelInfo = overriddenModelId is not null
            ? overriddenModelInfo ?? FindExactOrIdentityMatch(context.SessionModels, overriddenModelId)
            : FindExactOrIdentityMatch(context.SessionModels, context.SessionModelId);

        // Precedence: per-entry @effort > explicit skill effort: (or explicit inherit) > tier target default effort.
        var desiredEffort = candidateEffort ?? (explicitInheritEffort ? null : frontmatterEffort ?? tierPreferredEffort);
        AgentReasoningEffort? finalEffort = null;
        var hasEffortOverride = false;

        if (desiredEffort is { } requested)
        {
            finalEffort = AgentModelDefaults.ResolveClosestReasoningEffort(effectiveModelInfo, requested);
            hasEffortOverride = true;
        }
        else if (modelChanged && effectiveModelInfo is not null)
        {
            // When switching models without an explicit effort hint (or with `effort: inherit`), adapt the session
            // effort so we never send an unsupported effort (e.g. switching from opus@high to haiku).
            if (context.SessionReasoningEffort is { } inherited)
            {
                var adapted = AgentModelDefaults.ResolveClosestReasoningEffort(effectiveModelInfo, inherited);
                if (adapted != inherited)
                {
                    finalEffort = adapted;
                    hasEffortOverride = true;
                }
            }
            else if (AgentReasoningEffortCapability.IsListComplete(effectiveModelInfo) &&
                     (effectiveModelInfo.SupportedReasoningEfforts is null || effectiveModelInfo.SupportedReasoningEfforts.Count == 0))
            {
                finalEffort = null;
                hasEffortOverride = true;
            }
        }

        return new SkillModelOverrideResult(
            overriddenModelId,
            finalEffort,
            hasEffortOverride,
            warnings,
            overriddenContextSize,
            overriddenModelId is not null ? effectiveModelInfo : null);
    }

    /// <summary>
    /// Evaluates runtime diagnostics for <c>alta skill show</c>: reports warnings when a skill's declared
    /// <c>model</c> or <c>tier</c> cannot be resolved against the active session's provider (when invoked from
    /// a session) or against any configured ready provider (when invoked outside a session).
    /// </summary>
    public static IReadOnlyList<SkillValidationDiagnostic> DiagnoseForShow(
        SkillDescriptor skill,
        SkillModelResolutionContext? sessionContext,
        IReadOnlyList<ModelProviderDescriptor> allProviders,
        IReadOnlyList<ModelProviderStateSnapshot> providerStates,
        ModelTierScope? tierScope)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(allProviders);
        ArgumentNullException.ThrowIfNull(providerStates);

        var frontmatter = skill.Frontmatter;
        if (frontmatter.Models.Count == 0 && string.IsNullOrWhiteSpace(frontmatter.Tier))
        {
            return [];
        }

        // Inside a session, evaluate against that session's provider and models directly.
        if (sessionContext is not null)
        {
            var resolution = Resolve(skill, sessionContext);
            return
            [
                .. resolution.Warnings
                    .Where(static warning => !warning.Contains("unrecognized effort", StringComparison.OrdinalIgnoreCase))
                    .Select(warning => new SkillValidationDiagnostic
                    {
                        Severity = SkillValidationSeverity.Warning,
                        Code = "model-unresolved",
                        Message = warning,
                        FieldName = frontmatter.Models.Count > 0 ? "model" : "tier",
                        Path = skill.SkillFilePath,
                    }),
            ];
        }

        // Outside a session, check whether at least one enabled, ready provider in scope can satisfy the skill.
        var candidates = CollectCandidates(frontmatter, out var syntaxErrors);
        if (candidates.Count == 0)
        {
            return [];
        }

        var enabledProviders = allProviders
            .Where(provider => provider.IsEnabled && (tierScope is null || tierScope.IsProviderAvailable(provider.ProviderId.Value)))
            .ToArray();
        var failureReasons = new List<string>(syntaxErrors);

        foreach (var candidate in candidates)
        {
            if (candidate.Kind == SkillModelCandidateKind.Inherit)
            {
                return [];
            }

            if (candidate.Kind == SkillModelCandidateKind.Tier && candidate.Tier is { } tier)
            {
                if (tierScope is not null && CanResolveTierAcrossProviders(tierScope, tier, enabledProviders, providerStates))
                {
                    return [];
                }

                failureReasons.Add(tierScope?.Tiers.Contains(tier) != true
                    ? $"model tier '{tier.Name}' is not configured"
                    : $"model tier '{tier.Name}' has no ready target");
                continue;
            }

            if (candidate.Kind == SkillModelCandidateKind.Model && candidate.ModelSpec is { } spec)
            {
                var resolvedAny = false;
                string? specificFailure = null;
                foreach (var provider in enabledProviders)
                {
                    var state = FindProviderState(provider.ProviderId.Value, providerStates);
                    if (state is { Availability: not ModelProviderAvailability.Ready })
                    {
                        continue;
                    }

                    var probeContext = new SkillModelResolutionContext(
                        provider.ProviderId.Value,
                        provider,
                        state?.Models ?? [],
                        allProviders,
                        providerStates,
                        tierScope,
                        SessionModelId: null,
                        SessionReasoningEffort: null);
                    var outcome = TryResolveModelSpecOnSessionProvider(spec, candidate.Effort, probeContext);
                    if (outcome.Matched)
                    {
                        resolvedAny = true;
                        break;
                    }

                    if (specificFailure is null && !string.IsNullOrWhiteSpace(outcome.FailureReason) &&
                        !outcome.FailureReason.Contains("while this session runs on", StringComparison.Ordinal))
                    {
                        specificFailure = outcome.FailureReason;
                    }
                }

                if (resolvedAny)
                {
                    return [];
                }

                failureReasons.Add(specificFailure ?? $"model '{spec}' did not match any configured ready provider");
            }
        }

        var message = failureReasons.Count == 0
            ? $"Skill '{skill.Name}' model hint cannot be resolved with the current providers."
            : $"Skill '{skill.Name}' model hint cannot be resolved: {string.Join("; ", failureReasons.Distinct(StringComparer.Ordinal))}.";
        return
        [
            new SkillValidationDiagnostic
            {
                Severity = SkillValidationSeverity.Warning,
                Code = "model-unresolved",
                Message = message,
                FieldName = frontmatter.Models.Count > 0 ? "model" : "tier",
                Path = skill.SkillFilePath,
            },
        ];
    }

    private static List<SkillModelCandidate> CollectCandidates(SkillFrontmatter frontmatter, out List<string> syntaxErrors)
    {
        var candidates = new List<SkillModelCandidate>();
        syntaxErrors = [];

        foreach (var entry in frontmatter.Models)
        {
            if (SkillExecutionHintSyntax.TryParseModelCandidate(entry, out var candidate, out var error))
            {
                candidates.Add(candidate);
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                syntaxErrors.Add(error);
            }
        }

        if (!string.IsNullOrWhiteSpace(frontmatter.Tier))
        {
            if (SkillExecutionHintSyntax.TryParseTier(frontmatter.Tier, out var tier, out var isInherit))
            {
                if (isInherit)
                {
                    if (candidates.Count == 0)
                    {
                        candidates.Add(new SkillModelCandidate(SkillModelCandidateKind.Inherit, frontmatter.Tier.Trim()));
                    }
                }
                else if (tier is { } parsedTier)
                {
                    candidates.Add(new SkillModelCandidate(SkillModelCandidateKind.Tier, $"tier:{parsedTier.Name}", Tier: parsedTier));
                }
            }
            else
            {
                syntaxErrors.Add($"unrecognized tier '{frontmatter.Tier}'");
            }
        }

        return candidates;
    }

    private static CandidateOutcome TryResolveCandidateOnSessionProvider(
        SkillModelCandidate candidate,
        SkillModelResolutionContext context)
    {
        return candidate.Kind switch
        {
            SkillModelCandidateKind.Inherit => CandidateOutcome.MatchedInherit(),
            SkillModelCandidateKind.Tier when candidate.Tier is { } tier => TryResolveTierOnSessionProvider(tier, candidate.Effort, context),
            SkillModelCandidateKind.Model when !string.IsNullOrWhiteSpace(candidate.ModelSpec) => TryResolveModelSpecOnSessionProvider(candidate.ModelSpec, candidate.Effort, context),
            _ => CandidateOutcome.Failed($"invalid model entry '{candidate.RawValue}'"),
        };
    }

    private static CandidateOutcome TryResolveTierOnSessionProvider(
        ModelTier tier,
        AgentReasoningEffort? candidateEffort,
        SkillModelResolutionContext context)
    {
        var tierName = tier.Name;
        if (context.TierScope is null || !context.TierScope.Tiers.Contains(tier))
        {
            return CandidateOutcome.Failed($"model tier '{tierName}' is not configured");
        }

        var targets = context.TierScope.Tiers.Get(tier);
        if (targets.Count == 0)
        {
            return CandidateOutcome.Failed($"model tier '{tierName}' has no configured models");
        }

        var sessionState = FindProviderState(context.SessionProviderKey, context.ProviderStates);
        if (!IsProviderUsable(sessionState))
        {
            return CandidateOutcome.Failed($"provider '{context.SessionProviderKey}' is not ready");
        }

        var hasOtherProviderTarget = false;
        var rejectedForImage = false;
        foreach (var target in targets)
        {
            if (!context.TierScope.IsProviderAvailable(target.ProviderKey))
            {
                continue;
            }

            if (!string.Equals(target.ProviderKey, context.SessionProviderKey, StringComparison.OrdinalIgnoreCase))
            {
                hasOtherProviderTarget = true;
                continue;
            }

            var matchedModel = FindExactOrIdentityMatch(context.SessionModels, target.ModelId);
            if (context.SessionModels.Count > 0 && matchedModel is null)
            {
                continue;
            }

            if (context.SessionModels.Count == 0 && !IsCataloglessTargetAllowed(target.ModelId, context))
            {
                continue;
            }

            if (context.RequiresImageInput && AgentImageInputCapability.Read(matchedModel) != true)
            {
                rejectedForImage = true;
                continue;
            }

            // Follow ModelTierResolver's ordered effort preference: first configured effort supported by the model.
            var preferredTierEffort = SelectTierPreferredReasoning(target, matchedModel);
            return CandidateOutcome.MatchedModel(
                matchedModel?.Id ?? target.ModelId,
                matchedModel,
                candidateEffort,
                preferredTierEffort);
        }

        if (rejectedForImage)
        {
            return CandidateOutcome.Failed($"model tier '{tierName}' has no image-capable model on provider '{context.SessionProviderKey}'");
        }

        return hasOtherProviderTarget
            ? CandidateOutcome.Failed($"model tier '{tierName}' has no target for provider '{context.SessionProviderKey}'")
            : CandidateOutcome.Failed($"no ready model in tier '{tierName}' matches provider '{context.SessionProviderKey}'");
    }

    private static AgentReasoningEffort? SelectTierPreferredReasoning(ModelTierTarget target, AgentModelInfo? model)
    {
        if (target.Reasoning.Count == 0)
        {
            return null;
        }

        var supported = model?.SupportedReasoningEfforts;
        if (supported is { Count: > 0 })
        {
            foreach (var candidate in target.Reasoning)
            {
                if (supported.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        return target.Reasoning[0];
    }

    private static bool CanResolveTierAcrossProviders(
        ModelTierScope tierScope,
        ModelTier tier,
        IReadOnlyList<ModelProviderDescriptor> enabledProviders,
        IReadOnlyList<ModelProviderStateSnapshot> providerStates)
    {
        var targets = tierScope.Tiers.Get(tier);
        foreach (var target in targets)
        {
            if (!tierScope.IsProviderAvailable(target.ProviderKey))
            {
                continue;
            }

            var provider = enabledProviders.FirstOrDefault(candidate =>
                string.Equals(candidate.ProviderId.Value, target.ProviderKey, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                continue;
            }

            var state = FindProviderState(provider.ProviderId.Value, providerStates);
            if (state is not { Availability: ModelProviderAvailability.Ready })
            {
                continue;
            }

            if (state.Models.Count > 0)
            {
                if (FindExactOrIdentityMatch(state.Models, target.ModelId) is null)
                {
                    continue;
                }
            }
            else if (!IsCataloglessTargetAllowed(target.ModelId, provider, provider.ProviderId.Value))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static CandidateOutcome TryResolveModelSpecOnSessionProvider(
        string spec,
        AgentReasoningEffort? candidateEffort,
        SkillModelResolutionContext context)
    {
        var sessionState = FindProviderState(context.SessionProviderKey, context.ProviderStates);

        // 1. Exact ID match on the session provider first (handles model ids containing colons, such as Ollama
        //    `qwen3:32b`, without letting fuzzy normalization match `anthropic:claude-...` to `anthropic/claude-...`).
        if (FindExactIdMatch(context.SessionModels, spec) is { } directMatch)
        {
            if (!IsProviderUsable(sessionState))
            {
                return CandidateOutcome.Failed($"provider '{context.SessionProviderKey}' is not ready");
            }

            return CheckImageAndAccept(directMatch.Id, directMatch, candidateEffort, contextSize: null, context);
        }

        // 2. Check for `<provider>:<model>` syntax before any fuzzy matching.
        var modelQuery = spec;
        var colon = spec.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var prefix = spec[..colon].Trim();
            var remainder = spec[(colon + 1)..].Trim();
            if (MatchesSessionProvider(prefix, context))
            {
                if (!IsProviderUsable(sessionState))
                {
                    return CandidateOutcome.Failed($"provider '{context.SessionProviderKey}' is not ready");
                }

                modelQuery = remainder;
            }
            else if (IsKnownOrConfiguredProvider(prefix, context.AllProviders))
            {
                var targetProvider = context.AllProviders.FirstOrDefault(provider =>
                    string.Equals(provider.ProviderId.Value, prefix, StringComparison.OrdinalIgnoreCase));
                if (targetProvider is not null)
                {
                    var targetState = FindProviderState(targetProvider.ProviderId.Value, context.ProviderStates);
                    if (!targetProvider.IsEnabled || !IsProviderUsable(targetState))
                    {
                        return CandidateOutcome.Failed($"provider '{prefix}' is not ready");
                    }
                }

                return CandidateOutcome.Failed($"model '{spec}' targets provider '{prefix}', while this session runs on '{context.SessionProviderKey}'");
            }
        }

        if (!IsProviderUsable(sessionState))
        {
            return CandidateOutcome.Failed($"provider '{context.SessionProviderKey}' is not ready");
        }

        // 3. Match on the session provider's model catalog (exact, identity-normalized, or Claude family alias).
        if (FindExactOrIdentityMatch(context.SessionModels, modelQuery) is { } listedMatch)
        {
            return CheckImageAndAccept(listedMatch.Id, listedMatch, candidateEffort, contextSize: null, context);
        }

        if (TryParseClaudeAlias(modelQuery, out var alias, out var wantsExtended))
        {
            if (FindClaudeAliasMatch(context.SessionModels, alias, wantsExtended, out var resolvedContextSize) is { } aliasMatch)
            {
                return CheckImageAndAccept(aliasMatch.Id, aliasMatch, candidateEffort, resolvedContextSize, context);
            }

            // Claude Code CLI natively understands `opus`, `sonnet`, and `haiku` (and `[1m]` variants) even before its catalog is probed.
            if (context.SessionModels.Count == 0 && IsClaudeCodeProvider(context.SessionProvider, context.SessionProviderKey))
            {
                var resolvedAlias = wantsExtended ? alias + "[1m]" : alias;
                var contextSize = wantsExtended ? ExtendedContextThreshold : (long?)null;
                return CheckImageAndAccept(resolvedAlias, modelInfo: null, candidateEffort, contextSize, context);
            }

            return wantsExtended
                ? CandidateOutcome.Failed($"model '{modelQuery}' requires 1M context, which is not available on provider '{context.SessionProviderKey}'")
                : CandidateOutcome.Failed($"model '{modelQuery}' is not available on provider '{context.SessionProviderKey}'");
        }

        // 4. When the provider has no listed models (unprobed or probe failed), do not blindly accept arbitrary
        //    unverified model ids (which would swallow fallbacks or send typos). Accept only an explicit match to the
        //    provider's configured default/single model.
        if (context.SessionModels.Count == 0)
        {
            if (IsCataloglessTargetAllowed(modelQuery, context))
            {
                if (context.RequiresImageInput)
                {
                    return CandidateOutcome.Failed($"image capability for model '{modelQuery}' on provider '{context.SessionProviderKey}' is unknown");
                }

                return CandidateOutcome.MatchedModel(modelQuery, modelInfo: null, candidateEffort, tierPreferredEffort: null);
            }

            return CandidateOutcome.Failed($"provider '{context.SessionProviderKey}' has no verified model catalog; cannot confirm model '{modelQuery}'");
        }

        return CandidateOutcome.Failed($"model '{modelQuery}' is not available on provider '{context.SessionProviderKey}'");
    }

    private static bool IsCataloglessTargetAllowed(string modelQuery, SkillModelResolutionContext context)
        => IsCataloglessTargetAllowed(modelQuery, context.SessionProvider, context.SessionProviderKey);

    private static bool IsCataloglessTargetAllowed(string modelQuery, ModelProviderDescriptor? provider, string providerKey)
    {
        if (TryParseClaudeAlias(modelQuery, out _, out _) && IsClaudeCodeProvider(provider, providerKey))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(provider?.DefaultModelId) &&
               string.Equals(provider.DefaultModelId, modelQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static CandidateOutcome CheckImageAndAccept(
        string modelId,
        AgentModelInfo? modelInfo,
        AgentReasoningEffort? candidateEffort,
        long? contextSize,
        SkillModelResolutionContext context)
    {
        if (context.RequiresImageInput && AgentImageInputCapability.Read(modelInfo) != true)
        {
            return CandidateOutcome.Failed($"model '{modelId}' does not support image inputs");
        }

        return CandidateOutcome.MatchedModel(modelId, modelInfo, candidateEffort, tierPreferredEffort: null, contextSize);
    }

    private static bool MatchesSessionProvider(string prefix, SkillModelResolutionContext context)
    {
        if (string.Equals(prefix, context.SessionProviderKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var providerType = context.SessionProvider?.ProviderType;
        if (!string.IsNullOrWhiteSpace(providerType) &&
            string.Equals(prefix, providerType, StringComparison.OrdinalIgnoreCase))
        {
            // Only fall back to matching by provider type if no other configured provider owns that exact key.
            var exactOwner = context.AllProviders.FirstOrDefault(provider =>
                string.Equals(provider.ProviderId.Value, prefix, StringComparison.OrdinalIgnoreCase));
            return exactOwner is null || string.Equals(exactOwner.ProviderId.Value, context.SessionProviderKey, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsKnownOrConfiguredProvider(string prefix, IReadOnlyList<ModelProviderDescriptor> allProviders)
        => KnownProviderTypes.Contains(prefix) ||
           allProviders.Any(provider =>
               string.Equals(provider.ProviderId.Value, prefix, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(provider.ProviderType, prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsClaudeCodeProvider(ModelProviderDescriptor? descriptor, string providerKey)
        => string.Equals(descriptor?.ProviderType, "claude-code", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(providerKey, "claude-code", StringComparison.OrdinalIgnoreCase);

    private static bool IsProviderUsable(ModelProviderStateSnapshot? state)
        => state is null || state.Availability is ModelProviderAvailability.Ready or ModelProviderAvailability.Unknown or ModelProviderAvailability.Probing;

    private static ModelProviderStateSnapshot? FindProviderState(string providerKey, IReadOnlyList<ModelProviderStateSnapshot> states)
        => states.FirstOrDefault(state => string.Equals(state.ProviderId.Value, providerKey, StringComparison.OrdinalIgnoreCase));

    private static AgentModelInfo? FindExactIdMatch(IReadOnlyList<AgentModelInfo> models, string? modelId)
    {
        if (models.Count == 0 || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        return models.FirstOrDefault(model => string.Equals(model.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static AgentModelInfo? FindExactOrIdentityMatch(IReadOnlyList<AgentModelInfo> models, string? modelId)
    {
        if (models.Count == 0 || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return AgentModelIdentity.FindBestMatch(models, modelId.Trim());
    }

    private static bool TryParseClaudeAlias(string value, out string alias, out bool wantsExtendedContext)
    {
        alias = string.Empty;
        wantsExtendedContext = false;
        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.EndsWith("[1m]", StringComparison.Ordinal))
        {
            wantsExtendedContext = true;
            trimmed = trimmed[..^4];
        }

        if (!ClaudeAliases.Contains(trimmed))
        {
            return false;
        }

        alias = trimmed;
        return true;
    }

    private static AgentModelInfo? FindClaudeAliasMatch(
        IReadOnlyList<AgentModelInfo> models,
        string alias,
        bool wantsExtendedContext,
        out long? resolvedContextSize)
    {
        resolvedContextSize = null;
        if (models.Count == 0)
        {
            return null;
        }

        // Exact alias match (e.g. Claude Code CLI exposes `opus`, `sonnet`, `haiku`, or `opus[1m]` directly).
        var expectedId = wantsExtendedContext ? alias + "[1m]" : alias;
        var exact = models.FirstOrDefault(model => string.Equals(model.Id, expectedId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        AgentModelInfo? best = null;
        long? bestContextSize = null;
        (int NonDeprecated, int ExactSuffixMatch, int Major, int Minor, int Patch, int NegativeIndex) bestScore = default;

        for (var index = 0; index < models.Count; index++)
        {
            var model = models[index];
            if (!MatchesClaudeFamily(model, alias))
            {
                continue;
            }

            var hasExtendedSuffix = model.Id.Contains("[1m]", StringComparison.OrdinalIgnoreCase);
            long? selectedExtendedSize = null;
            if (wantsExtendedContext)
            {
                // Require demonstrated 1M+ context capability (either an explicit `[1m]` model entry or selectable/native >= 1M context).
                if (!hasExtendedSuffix)
                {
                    if (model.ContextSizes?.FirstOrDefault(static size => size >= ExtendedContextThreshold) is > 0 and var selectableSize)
                    {
                        selectedExtendedSize = selectableSize;
                    }
                    else if (model.GetContextSize() is >= ExtendedContextThreshold)
                    {
                        selectedExtendedSize = null;
                    }
                    else
                    {
                        continue;
                    }
                }
            }

            var isDeprecated = IsDeprecated(model);
            var version = ExtractVersion(GetResolvedModelName(model));
            var score = (
                NonDeprecated: isDeprecated ? 0 : 1,
                ExactSuffixMatch: hasExtendedSuffix == wantsExtendedContext ? 1 : 0,
                version.Major,
                version.Minor,
                version.Patch,
                NegativeIndex: -index);

            if (best is null || score.CompareTo(bestScore) > 0)
            {
                best = model;
                bestContextSize = selectedExtendedSize;
                bestScore = score;
            }
        }

        resolvedContextSize = bestContextSize;
        return best;
    }

    private static bool MatchesClaudeFamily(AgentModelInfo model, string alias)
    {
        var target = GetResolvedModelName(model);
        if (ContainsClaudeAlias(target, alias))
        {
            return true;
        }

        if (model.Capabilities is { } capabilities &&
            capabilities.TryGetValue("family", out var familyValue) &&
            ReadCapabilityString(familyValue) is { } family &&
            ContainsClaudeAlias(family, alias))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsClaudeAlias(string text, string alias)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!text.Contains("claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var searchFrom = 0;
        while (searchFrom < text.Length)
        {
            var found = text.IndexOf(alias, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var beforeOk = found == 0 || !char.IsLetter(text[found - 1]);
            var afterIndex = found + alias.Length;
            var afterOk = afterIndex == text.Length || !char.IsLetter(text[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            searchFrom = found + 1;
        }

        return false;
    }

    private static string GetResolvedModelName(AgentModelInfo model)
    {
        if (model.Capabilities is { } capabilities &&
            capabilities.TryGetValue("resolvedModel", out var resolved) &&
            ReadCapabilityString(resolved) is { Length: > 0 } resolvedName)
        {
            return resolvedName;
        }

        return model.Id;
    }

    private static bool IsDeprecated(AgentModelInfo model)
        => model.Capabilities is { } capabilities &&
           capabilities.TryGetValue("status", out var status) &&
           string.Equals(ReadCapabilityString(status), "deprecated", StringComparison.OrdinalIgnoreCase);

    private static string? ReadCapabilityString(object? value)
        => value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };

    // Extracts version numbers from Claude model ids like `claude-opus-4-6`, `claude-opus-4.6`,
    // `anthropic/claude-sonnet-4-5-20250929`, or `claude-3-5-sonnet-20241022` (ignoring 8-digit dates).
    private static (int Major, int Minor, int Patch) ExtractVersion(string modelId)
    {
        var numbers = new List<int>(3);
        var span = modelId.AsSpan();
        var i = 0;
        while (i < span.Length && numbers.Count < 3)
        {
            if (!char.IsAsciiDigit(span[i]))
            {
                i++;
                continue;
            }

            // Skip `[1m]` context suffix digits.
            if (i > 0 && span[i - 1] == '[')
            {
                while (i < span.Length && span[i] != ']') i++;
                continue;
            }

            var start = i;
            while (i < span.Length && char.IsAsciiDigit(span[i])) i++;
            var length = i - start;
            // Ignore 8-digit release dates (e.g. 20251001) and 4-digit years.
            if (length >= 4)
            {
                continue;
            }

            if (int.TryParse(span[start..i], NumberStyles.None, CultureInfo.InvariantCulture, out var part))
            {
                numbers.Add(part);
            }
        }

        return (
            numbers.Count > 0 ? numbers[0] : 0,
            numbers.Count > 1 ? numbers[1] : 0,
            numbers.Count > 2 ? numbers[2] : 0);
    }

    private readonly record struct CandidateOutcome(
        bool Matched,
        string? ModelId,
        AgentModelInfo? ModelInfo,
        AgentReasoningEffort? CandidateEffort,
        AgentReasoningEffort? TierPreferredEffort,
        long? ContextSize,
        string? FailureReason)
    {
        public static CandidateOutcome MatchedInherit() => new(true, null, null, null, null, null, null);

        public static CandidateOutcome MatchedModel(
            string modelId,
            AgentModelInfo? modelInfo,
            AgentReasoningEffort? candidateEffort,
            AgentReasoningEffort? tierPreferredEffort,
            long? contextSize = null)
            => new(true, modelId, modelInfo, candidateEffort, tierPreferredEffort, contextSize, null);

        public static CandidateOutcome Failed(string reason) => new(false, null, null, null, null, null, reason);
    }
}
