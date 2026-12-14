namespace CodeAlta.Agent;

/// <summary>
/// Picks the model and the reasoning effort a session starts with among what its provider reports.
/// </summary>
public static class AgentModelDefaults
{
    /// <summary>
    /// Resolves the model a session starts with: the preferred model when the provider lists it, otherwise the
    /// first model the provider lists.
    /// </summary>
    /// <param name="models">The models the provider reports.</param>
    /// <param name="preferredModelId">The preferred model identifier, such as the provider's configured default.</param>
    /// <returns>A listed model identifier, or <see langword="null"/> when the provider lists no model.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="models"/> is null.</exception>
    public static string? ResolveModelId(IReadOnlyList<AgentModelInfo> models, string? preferredModelId)
    {
        ArgumentNullException.ThrowIfNull(models);

        if (models.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredModelId) &&
            models.Any(model => string.Equals(model.Id, preferredModelId, StringComparison.Ordinal)))
        {
            return preferredModelId;
        }

        return models[0].Id;
    }

    /// <summary>
    /// Keeps a saved selection when possible, using the configured effort for an ordinary unavailable level.
    /// A model without a list may take an ordinary effort but never an unadvertised mode.
    /// </summary>
    public static AgentReasoningEffort? ResolveSavedEffort(AgentModelInfo? model, AgentReasoningEffort? saved, AgentReasoningEffort? configured)
    {
        if (saved == AgentReasoningEffort.Persistent) return ResolveReasoningEffort(model, saved);
        if (model?.SupportedReasoningEfforts is not { Count: > 0 } supported) return saved;
        return ResolveReasoningEffort(model, saved is { } effort && supported.Contains(effort) ? saved : configured);
    }

    /// <summary>
    /// Resolves the reasoning effort a model starts with: the preferred effort when the model supports it or does
    /// not report what it supports, then <see cref="AgentReasoningEffort.None"/> for a model whose own default it is (a
    /// model that reasons only when asked), then <see cref="AgentReasoningEffort.High"/>, then the model's own default,
    /// then the first effort the model supports. Persistent requires an explicit offer and falls back
    /// to the model's own default before High.
    /// </summary>
    /// <param name="model">The selected model, or <see langword="null"/> when it is not known.</param>
    /// <param name="preferredReasoningEffort">The preferred reasoning effort.</param>
    /// <returns>
    /// The reasoning effort to use, or <see langword="null"/> when nothing is preferred and the model reports none.
    /// </returns>
    public static AgentReasoningEffort? ResolveReasoningEffort(AgentModelInfo? model, AgentReasoningEffort? preferredReasoningEffort)
    {
        var supportedReasoningEfforts = model?.SupportedReasoningEfforts?
            .Distinct()
            .ToArray();
        if (preferredReasoningEffort == AgentReasoningEffort.Persistent &&
            supportedReasoningEfforts?.Contains(AgentReasoningEffort.Persistent) != true)
        {
            preferredReasoningEffort = model?.DefaultReasoningEffort is { } fallback && fallback != AgentReasoningEffort.Persistent
                ? fallback : null;
        }

        if (preferredReasoningEffort is { } requestedEffort &&
            (supportedReasoningEfforts is null || supportedReasoningEfforts.Contains(requestedEffort)))
        {
            return requestedEffort;
        }

        if (supportedReasoningEfforts is { Length: > 0 })
        {
            if (model?.DefaultReasoningEffort == AgentReasoningEffort.None && supportedReasoningEfforts.Contains(AgentReasoningEffort.None))
            {
                return AgentReasoningEffort.None;
            }

            if (supportedReasoningEfforts.Contains(AgentReasoningEffort.High))
            {
                return AgentReasoningEffort.High;
            }

            if (model?.DefaultReasoningEffort is { } defaultEffort && supportedReasoningEfforts.Contains(defaultEffort))
            {
                return defaultEffort;
            }

            foreach (var candidate in supportedReasoningEfforts)
            {
                if (candidate != AgentReasoningEffort.Persistent)
                {
                    return candidate;
                }
            }

            return null;
        }

        return model?.DefaultReasoningEffort is AgentReasoningEffort.Persistent ? null : model?.DefaultReasoningEffort;
    }

    /// <summary>
    /// Resolves the closest reasoning effort supported by <paramref name="model"/> to <paramref name="requestedEffort"/>
    /// along the monotonic effort scale (<c>none &lt; minimal &lt; low &lt; medium &lt; high &lt; xhigh &lt; max</c>).
    /// </summary>
    /// <param name="model">The selected model, or <see langword="null"/> when it is not known.</param>
    /// <param name="requestedEffort">The requested reasoning effort.</param>
    /// <returns>
    /// The closest supported reasoning effort, <see langword="null"/> when the model declares a complete empty effort
    /// list (no reasoning effort supported), or the requested ordinary effort when the list is unknown.
    /// Persistent is a mode, not a step on the scale. It requires an explicit offer.
    /// </returns>
    public static AgentReasoningEffort? ResolveClosestReasoningEffort(AgentModelInfo? model, AgentReasoningEffort requestedEffort)
    {
        if (requestedEffort == AgentReasoningEffort.Persistent)
        {
            return ResolveReasoningEffort(model, requestedEffort);
        }

        var supported = model?.SupportedReasoningEfforts;
        if (supported is null || supported.Count == 0)
        {
            return AgentReasoningEffortCapability.IsListComplete(model) ? null : requestedEffort;
        }

        if (supported.Contains(requestedEffort))
        {
            return requestedEffort;
        }

        var requestedRank = EffortRank(requestedEffort);
        AgentReasoningEffort? best = null;
        var bestDistance = int.MaxValue;
        var bestRank = 0;
        for (var index = 0; index < supported.Count; index++)
        {
            var candidate = supported[index];
            if (candidate == AgentReasoningEffort.Persistent) continue;
            var candidateRank = EffortRank(candidate);
            var distance = Math.Abs(candidateRank - requestedRank);
            if (distance < bestDistance ||
                (distance == bestDistance && (requestedEffort == AgentReasoningEffort.None ? candidateRank < bestRank : candidateRank > bestRank)))
            {
                best = candidate;
                bestDistance = distance;
                bestRank = candidateRank;
            }
        }

        return best;
    }

    private static int EffortRank(AgentReasoningEffort effort)
        => effort switch
        {
            AgentReasoningEffort.None => 0,
            AgentReasoningEffort.Minimal => 1,
            AgentReasoningEffort.Low => 2,
            AgentReasoningEffort.Medium => 3,
            AgentReasoningEffort.High => 4,
            AgentReasoningEffort.XHigh => 5,
            AgentReasoningEffort.Max => 6,
            _ => 3,
        };
}
