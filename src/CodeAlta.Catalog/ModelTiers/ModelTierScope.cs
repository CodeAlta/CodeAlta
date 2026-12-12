using CodeAlta.Agent;

namespace CodeAlta.Catalog.ModelTiers;

/// <summary>
/// The tiers of models and the fallback a session of a space uses: the space's own when its file sets tiers, the
/// global ones otherwise; a target whose provider is not available in the space is never taken.
/// </summary>
/// <param name="Tiers">The tiers.</param>
/// <param name="FromSpace">Whether the tiers are the space's own.</param>
/// <param name="SpaceId">The space; <see langword="null"/> for the default space.</param>
/// <param name="Assignments">The spaces of the providers.</param>
public sealed record ModelTierScope(ModelTierSettings Tiers, bool FromSpace, string? SpaceId, SpaceAssignments Assignments)
{
    /// <summary>Gets a scope with no tier.</summary>
    public static ModelTierScope None { get; } = new(ModelTierSettings.Empty, false, null, SpaceAssignments.Empty);

    /// <summary>
    /// Gets when a session goes on with the next target of its tier: the space's own fallback when it has tiers and a
    /// fallback of its own, the global one otherwise.
    /// </summary>
    public ModelFallbackSettings Fallback { get; init; } = ModelFallbackSettings.Default;

    /// <summary>Gets whether the fallback is the space's own.</summary>
    public bool FallbackFromSpace { get; init; }

    /// <summary>Gets the levels and critics available in the space, or null when Adaptive is not set up.</summary>
    public AdaptiveModelSettings? Adaptive { get; init; }

    /// <summary>Gets whether Adaptive is the space's own, even when it has no levels.</summary>
    public bool AdaptiveFromSpace { get; init; }

    /// <summary>Gets whether a session of this scope can be put on Adaptive: it is set up with a level.</summary>
    public bool IsAdaptiveReady => Adaptive?.IsReady == true;

    /// <summary>Gets whether a provider is available in the space.</summary>
    /// <param name="providerKey">The key of the provider.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public bool IsProviderAvailable(string providerKey)
        => !string.IsNullOrWhiteSpace(providerKey) && Assignments.IsAvailable(SpaceResourceKind.Provider, providerKey, SpaceId);

    /// <summary>
    /// Works out the tiers and the fallback of a space from the global ones and its settings. The global ones are the
    /// usual settings: those of every space without tiers of its own, the default space included. A space with tiers
    /// of its own takes its own fallback too, or the global one while its file sets none. Adaptive is independent:
    /// the levels of the space replace the global ones even when the tiers are global.
    /// </summary>
    /// <param name="global">The global tiers and fallback.</param>
    /// <param name="space">The space, or <see langword="null"/> when the host keeps none.</param>
    /// <param name="assignments">The spaces of the providers.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="global"/> or <paramref name="assignments"/> is null.</exception>
    public static ModelTierScope Of(ModelSettings global, SpaceDescriptor? space, SpaceAssignments assignments)
        => Of(global, space, assignments, null);

    /// <summary>Resolves the scope with the configured providers and the models they offer for Adaptive.</summary>
    /// <param name="global">The global settings.</param>
    /// <param name="space">The space, or null for the default space.</param>
    /// <param name="assignments">The spaces of the providers.</param>
    /// <param name="providers">The provider catalog, or null to check assignments alone.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="global"/> or <paramref name="assignments"/> is null.</exception>
    public static ModelTierScope Of(ModelSettings global, SpaceDescriptor? space, SpaceAssignments assignments, IReadOnlyList<ModelProviderStateSnapshot>? providers)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(assignments);
        var sessions = space?.Settings.NewSessions;
        var tiers = sessions?.Tiers is { IsEmpty: false } own ? own.ToTierSettings() : null;
        var fallback = tiers is null ? null : sessions?.Fallback;
        return new ModelTierScope(tiers ?? global.Tiers, tiers is not null, space?.Id, assignments)
        {
            Fallback = fallback ?? global.Fallback,
            FallbackFromSpace = fallback is not null,
            Adaptive = (sessions?.Adaptive ?? global.Adaptive)?.ForSpace(assignments, space?.Id, providers),
            AdaptiveFromSpace = sessions?.Adaptive is not null,
        };
    }

    /// <summary>
    /// Reads the tiers of the space of a session: the space it records, else the one of its project, else the default
    /// space. A file that cannot be read gives the global tiers, or none.
    /// </summary>
    /// <param name="store">The configuration store.</param>
    /// <param name="spaces">The spaces, or <see langword="null"/> when the host keeps none.</param>
    /// <param name="recordedSpaceId">The space the session records, or <see langword="null"/>.</param>
    /// <param name="projectId">The project of the session, or <see langword="null"/> for a chat.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    public static async Task<ModelTierScope> LoadAsync(CodeAltaConfigStore store, SpaceCatalog? spaces, string? recordedSpaceId, string? projectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ModelSettings global;
        SpaceAssignments assignments;
        try
        {
            global = store.LoadGlobalModelSettings();
            assignments = store.LoadGlobalSpaceAssignments();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return None;
        }

        SpaceDescriptor? space = null;
        if (spaces is not null)
        {
            try { space = await spaces.ResolveSessionSpaceAsync(recordedSpaceId, projectId, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException) { }
        }

        return Of(global, space, assignments);
    }
}
