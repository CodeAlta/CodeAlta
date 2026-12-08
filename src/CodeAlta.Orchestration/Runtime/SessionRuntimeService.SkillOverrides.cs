using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Optional provider model catalog lookup wired by the host (<see cref="Hosting.CodeAltaHost"/>).
    /// When <see langword="null"/>, falls back to <see cref="AgentHub.ListProviderModelsAsync"/>.
    /// </summary>
    internal Func<ModelProviderId, CancellationToken, Task<IReadOnlyList<AgentModelInfo>>>? ProviderModels { get; set; }

    /// <summary>
    /// Optional provider state snapshot source wired by the host (<see cref="Hosting.CodeAltaHost"/>).
    /// </summary>
    internal Func<IReadOnlyList<ModelProviderStateSnapshot>>? ProviderStates { get; set; }

    /// <summary>
    /// Resolves per-run model and reasoning effort overrides from one or more activated skills without mutating
    /// session state.
    /// </summary>
    internal async Task<SkillModelOverrideResult> ResolveSkillOverridesAsync(
        SessionViewDescriptor session,
        IReadOnlyList<SkillDescriptor> skills,
        string? effectiveModelId,
        AgentReasoningEffort? effectiveEffort,
        bool requiresImageInput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(skills);

        if (skills.Count == 0 || !skills.Any(HasExecutionHints))
        {
            return SkillModelOverrideResult.None;
        }

        var providerKey = session.ResolvedProviderKey;
        var allProviders = _agentHub.SelectionProviders;
        var sessionProvider = SelectionProviderOf(providerKey);
        var initialStates = ProviderStates?.Invoke() ?? [];
        var sessionModels = await ReadModelsForSkillOverrideAsync(providerKey, initialStates, cancellationToken).ConfigureAwait(false);
        // Re-read provider states after the lookup so readiness reflects any probe completed by ReadModelsForSkillOverrideAsync.
        var providerStates = ProviderStates?.Invoke() ?? initialStates;
        ModelTierScope? tierScope = null;
        try
        {
            tierScope = await LoadModelTierScopeAsync(session.SpaceId, session.ProjectRef, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Unreadable tier config must never block skill activation.
        }

        var context = new SkillModelResolutionContext(
            providerKey,
            sessionProvider,
            sessionModels,
            allProviders,
            providerStates,
            tierScope,
            effectiveModelId ?? session.ModelId,
            effectiveEffort ?? session.ReasoningEffort,
            requiresImageInput);

        return SkillModelOverrideResolver.Resolve(skills, context);
    }

    /// <summary>
    /// Appends non-blocking warning events to a session when a skill's model, tier, or effort hint could not be resolved.
    /// </summary>
    internal async Task AppendSkillOverrideWarningsAsync(
        SessionViewDescriptor session,
        IReadOnlyList<string> warnings,
        CancellationToken cancellationToken)
    {
        if (warnings.Count == 0 || string.IsNullOrWhiteSpace(session.SessionId))
        {
            return;
        }

        foreach (var warning in warnings)
        {
            try
            {
                await AppendSessionEventAsync(
                    session,
                    new AgentSessionUpdateEvent(
                        new ModelProviderId(session.ResolvedProviderKey),
                        session.SessionId,
                        DateTimeOffset.UtcNow,
                        null,
                        AgentSessionUpdateKind.Warning,
                        warning),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && !OwnedProviderEventForwarding.HasRetention(exception))
            {
                // Warning persistence must never block skill activation, while retention failures propagate.
            }
        }
    }

    /// <summary>
    /// Evaluates runtime diagnostics for a skill's <c>model</c>, <c>tier</c>, and <c>effort</c> frontmatter fields
    /// against the configured providers and (when invoked inside a session) the active session's provider.
    /// </summary>
    /// <param name="skill">The skill descriptor to inspect.</param>
    /// <param name="sessionId">Optional calling session identifier, or <see langword="null"/> outside a session.</param>
    /// <param name="projectId">Optional project identifier used to resolve space-scoped model tiers.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Zero or more warning diagnostics for hints that cannot currently be resolved.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="skill"/> is <see langword="null"/>.</exception>
    public async Task<IReadOnlyList<SkillValidationDiagnostic>> DiagnoseSkillExecutionHintsAsync(
        SkillDescriptor skill,
        string? sessionId = null,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (!HasExecutionHints(skill))
        {
            return [];
        }

        var allProviders = _agentHub.SelectionProviders;
        var initialStates = ProviderStates?.Invoke() ?? [];
        SessionViewDescriptor? session = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                session = await TryGetRecoverableSessionAsync(sessionId.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && !OwnedProviderEventForwarding.HasRetention(exception))
            {
                session = null;
            }
        }

        ModelTierScope? tierScope = null;
        try
        {
            tierScope = await LoadModelTierScopeAsync(session?.SpaceId, session?.ProjectRef ?? projectId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Unreadable tier config must never fail `alta skill show`.
        }

        SkillModelResolutionContext? sessionContext = null;
        var providerStates = initialStates;
        if (session is not null)
        {
            var providerKey = session.ResolvedProviderKey;
            var sessionModels = await ReadModelsForSkillOverrideAsync(providerKey, initialStates, cancellationToken).ConfigureAwait(false);
            providerStates = ProviderStates?.Invoke() ?? initialStates;
            sessionContext = new SkillModelResolutionContext(
                providerKey,
                SelectionProviderOf(providerKey),
                sessionModels,
                allProviders,
                providerStates,
                tierScope,
                session.ModelId,
                session.ReasoningEffort);
        }

        return SkillModelOverrideResolver.DiagnoseForShow(skill, sessionContext, allProviders, providerStates, tierScope);
    }

    internal static bool HasExecutionHints(SkillDescriptor skill)
        => skill.Frontmatter.Models.Count > 0 ||
           !string.IsNullOrWhiteSpace(skill.Frontmatter.Tier) ||
           !string.IsNullOrWhiteSpace(skill.Frontmatter.Effort);

    private async Task<IReadOnlyList<AgentModelInfo>> ReadModelsForSkillOverrideAsync(
        string providerKey,
        IReadOnlyList<ModelProviderStateSnapshot> providerStates,
        CancellationToken cancellationToken)
    {
        var state = providerStates.FirstOrDefault(candidate =>
            string.Equals(candidate.ProviderId.Value, providerKey, StringComparison.OrdinalIgnoreCase));
        if (state is { Models.Count: > 0 })
        {
            return state.Models;
        }

        if (state is not null && state.Availability is not (ModelProviderAvailability.Ready or ModelProviderAvailability.Unknown or ModelProviderAvailability.Probing))
        {
            return [];
        }

        var providerId = new ModelProviderId(providerKey);
        if (ProviderModels is { } lookup)
        {
            try
            {
                return await lookup(providerId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && !OwnedProviderEventForwarding.HasRetention(exception))
            {
                return [];
            }
        }

        return await _agentHub.ListProviderModelsAsync(providerId, cancellationToken).ConfigureAwait(false);
    }
}
