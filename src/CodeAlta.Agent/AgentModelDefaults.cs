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
    /// Resolves the reasoning effort a model starts with: the preferred effort when the model supports it or does
    /// not report what it supports, then <see cref="AgentReasoningEffort.None"/> for a model whose own default it is (a
    /// model that reasons only when asked), then <see cref="AgentReasoningEffort.High"/>, then the model's own default,
    /// then the first effort the model supports.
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

            return supportedReasoningEfforts[0];
        }

        return model?.DefaultReasoningEffort;
    }

    /// <summary>
    /// Resolves the closest reasoning effort supported by <paramref name="model"/> to <paramref name="requestedEffort"/>
    /// along the monotonic effort scale (<c>none &lt; minimal &lt; low &lt; medium &lt; high &lt; xhigh &lt; max</c>).
    /// </summary>
    /// <param name="model">The selected model, or <see langword="null"/> when it is not known.</param>
    /// <param name="requestedEffort">The requested reasoning effort.</param>
    /// <returns>
    /// The closest supported reasoning effort, <see langword="null"/> when the model declares a complete empty effort
    /// list (no reasoning effort supported), or <paramref name="requestedEffort"/> when the model does not report its
    /// supported efforts.
    /// </returns>
    public static AgentReasoningEffort? ResolveClosestReasoningEffort(AgentModelInfo? model, AgentReasoningEffort requestedEffort)
    {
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
        var best = supported[0];
        var bestDistance = Math.Abs(EffortRank(best) - requestedRank);
        var bestRank = EffortRank(best);
        for (var index = 1; index < supported.Count; index++)
        {
            var candidate = supported[index];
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
