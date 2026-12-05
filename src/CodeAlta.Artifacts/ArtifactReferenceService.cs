using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>An artifact discovered across registered CodeAlta projects that can supply a protocol to a consumer slot.</summary>
/// <param name="Folder">The full path of the provider artifact folder.</param>
/// <param name="Id">The manifest UUID of the provider artifact.</param>
/// <param name="Title">The display title of the provider artifact.</param>
/// <param name="Description">Optional one-line description.</param>
/// <param name="Type">The provider's artifact type id.</param>
/// <param name="Key">The provider's key in its project map; null if undeclared.</param>
/// <param name="ProjectId">The id of the repository project holding the provider; null if unknown.</param>
/// <param name="ProjectSlug">The slug of the repository project holding the provider; null if unknown.</param>
/// <param name="ProjectName">The display name of the repository project holding the provider; null if unknown.</param>
/// <param name="ProjectPath">The folder of the repository project holding the provider; null if unknown.</param>
/// <param name="SameProject">Whether the provider lives in the same repository project as the consumer.</param>
/// <param name="OfferedProtocols">The versioned protocols the provider offers.</param>
/// <param name="Color">Optional card accent color.</param>
/// <param name="Icon">Optional card icon name.</param>
public sealed record ArtifactProviderCandidate(
    string Folder,
    string Id,
    string Title,
    string? Description,
    string Type,
    string? Key,
    string? ProjectId,
    string? ProjectSlug,
    string? ProjectName,
    string? ProjectPath,
    bool SameProject,
    IReadOnlyList<string> OfferedProtocols,
    string? Color = null,
    string? Icon = null);

/// <summary>How a pinned input binding compares to its upstream provider artifact right now.</summary>
public enum ArtifactInputBindingState
{
    /// <summary>The mounted files match the pinned lock digest and match the current upstream provider projection.</summary>
    Pinned,

    /// <summary>The mounted files match the pin, and the upstream provider now projects a different content digest.</summary>
    UpstreamChanged,

    /// <summary>The upstream provider artifact could not be located across registered projects; the pinned copy stays readable offline.</summary>
    ProviderMissing,

    /// <summary>Multiple artifacts share the recorded provider UUID and could not be disambiguated; the user should choose one.</summary>
    AmbiguousProvider,

    /// <summary>The pinned mount folder under <c>inputs/</c> is missing on disk.</summary>
    MissingMount,

    /// <summary>The pinned mount folder under <c>inputs/</c> was modified locally relative to <see cref="ArtifactInputLock.Digest"/>.</summary>
    DigestMismatch,
}

/// <summary>Resolved live status of one binding in a consumer artifact.</summary>
/// <param name="Binding">The manifest binding record.</param>
/// <param name="State">The computed state.</param>
/// <param name="UpstreamFolder">The resolved upstream provider folder, when found unambiguously.</param>
/// <param name="UpstreamDigest">The live content payload digest projected from the upstream provider, when available.</param>
/// <param name="ProviderTitle">The current title of the upstream provider, when found.</param>
/// <param name="ProviderProjectSlug">The project slug of the upstream provider, when found.</param>
/// <param name="ProviderKey">The map key of the upstream provider, when found.</param>
public sealed record ArtifactInputBindingStatus(
    ArtifactInputBinding Binding,
    ArtifactInputBindingState State,
    string? UpstreamFolder = null,
    string? UpstreamDigest = null,
    string? ProviderTitle = null,
    string? ProviderProjectSlug = null,
    string? ProviderKey = null)
{
    /// <summary>Gets whether the upstream provider has a newer content projection available to preview and update.</summary>
    public bool HasUpstreamUpdate => State == ArtifactInputBindingState.UpstreamChanged;
}

/// <summary>Status of one declared (or unbound legacy) input slot on a consumer artifact.</summary>
/// <param name="Slot">The slot name.</param>
/// <param name="DisplayName">Human-readable label for the slot.</param>
/// <param name="Description">Optional explanation of what the slot supplies.</param>
/// <param name="Required">Whether the slot must have at least one binding.</param>
/// <param name="MaxCount">Maximum bindings permitted in this slot.</param>
/// <param name="Accepts">Protocols accepted by this slot.</param>
/// <param name="Bindings">Current bindings and their live upstream status.</param>
public sealed record ArtifactInputSlotStatus(
    string Slot,
    string DisplayName,
    string? Description,
    bool Required,
    int MaxCount,
    IReadOnlyList<string> Accepts,
    IReadOnlyList<ArtifactInputBindingStatus> Bindings);

/// <summary>A consumer artifact that binds a given provider artifact.</summary>
/// <param name="Folder">The full path of the consumer artifact folder.</param>
/// <param name="Id">The UUID of the consumer artifact.</param>
/// <param name="Title">The display title of the consumer artifact.</param>
/// <param name="Type">The artifact type id of the consumer.</param>
/// <param name="Slot">The slot name where the provider is bound.</param>
/// <param name="Key">The mount key of the binding.</param>
/// <param name="PinnedDigest">The digest pinned by the consumer.</param>
/// <param name="ProjectSlug">The project slug of the consumer; null if unknown.</param>
public sealed record ArtifactDependentSummary(
    string Folder,
    string Id,
    string Title,
    string Type,
    string Slot,
    string Key,
    string? PinnedDigest,
    string? ProjectSlug);

/// <summary>Outcome of resolving an <see cref="ArtifactInputSource"/> across known project artifacts.</summary>
/// <param name="Provider">The uniquely resolved provider, or null when missing or ambiguous.</param>
/// <param name="AmbiguousCandidates">Matching candidates when more than one artifact matched the UUID without disambiguation.</param>
public sealed record ArtifactProviderResolution(
    ArtifactProviderCandidate? Provider,
    IReadOnlyList<ArtifactProviderCandidate> AmbiguousCandidates)
{
    /// <summary>Gets whether resolution matched a single provider.</summary>
    public bool Resolved => Provider is not null;

    /// <summary>Gets whether resolution failed because multiple copies share the same UUID.</summary>
    public bool Ambiguous => Provider is null && AmbiguousCandidates.Count > 1;
}

/// <summary>
/// Domain-agnostic artifact composition &amp; reference service: discovers provider artifacts across real CodeAlta
/// projects (prioritizing the consumer's own repository), resolves pinned <see cref="ArtifactInputSource"/> references
/// with duplicate-UUID disambiguation, checks upstream content payload drift without touching <c>review/</c>, updates
/// pins atomically, and computes reverse-usage counts (<c>Used by N artifacts</c>).
/// </summary>
public sealed class ArtifactReferenceService
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly ArtifactService _artifacts;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<ArtifactProviderCandidate>>> _discoverAll;

    /// <summary>Creates the service backed by a <see cref="ProjectCatalog"/>.</summary>
    /// <param name="artifacts">The artifact service.</param>
    /// <param name="catalog">The project catalog declaring repository artifacts.</param>
    public ArtifactReferenceService(ArtifactService artifacts, ProjectCatalog catalog)
        : this(artifacts, token => DiscoverFromCatalogAsync(artifacts, catalog, token))
    {
        ArgumentNullException.ThrowIfNull(catalog);
    }

    /// <summary>Creates the service with a custom artifact discovery callback (useful for tests or worktree-scoped callers).</summary>
    /// <param name="artifacts">The artifact service.</param>
    /// <param name="discoverAll">Returns all candidate project artifacts visible to this host.</param>
    public ArtifactReferenceService(ArtifactService artifacts, Func<CancellationToken, ValueTask<IReadOnlyList<ArtifactProviderCandidate>>> discoverAll)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(discoverAll);
        _artifacts = artifacts;
        _discoverAll = discoverAll;
    }

    /// <summary>
    /// Lists provider artifacts that offer at least one of <paramref name="acceptedProtocols"/>, sorted with
    /// same-project providers first, then by title and key.
    /// </summary>
    /// <param name="consumerProjectPath">The repository path of the consumer artifact (for same-project prioritization); null for none.</param>
    /// <param name="acceptedProtocols">Versioned protocol ids accepted by the target slot.</param>
    /// <param name="cancellationToken">A token to cancel discovery.</param>
    /// <returns>Compatible providers sorted with same-project matches first.</returns>
    public async ValueTask<IReadOnlyList<ArtifactProviderCandidate>> FindProvidersAsync(
        string? consumerProjectPath, IReadOnlyList<string> acceptedProtocols, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acceptedProtocols);
        if (acceptedProtocols.Count == 0) return [];
        var all = await _discoverAll(cancellationToken).ConfigureAwait(false);
        var normalizedConsumer = NormalizeFolder(consumerProjectPath);
        return
        [
            .. all
                .Where(candidate => candidate.OfferedProtocols.Any(offered => acceptedProtocols.Contains(offered, StringComparer.Ordinal)))
                .Select(candidate => candidate with { SameProject = IsSameProject(normalizedConsumer, candidate.ProjectPath) })
                .OrderBy(static candidate => candidate.SameProject ? 0 : 1)
                .ThenBy(static candidate => candidate.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static candidate => candidate.Key ?? string.Empty, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// Resolves a pinned <see cref="ArtifactInputSource"/> across registered project artifacts, prioritizing the
    /// consumer's own repository and disambiguating duplicate UUIDs (such as git worktrees or copies) via symbolic
    /// project slug/id and map key.
    /// </summary>
    /// <param name="source">The recorded provider source.</param>
    /// <param name="consumerProjectPath">The repository path of the consumer; null for none.</param>
    /// <param name="cancellationToken">A token to cancel discovery.</param>
    /// <returns>The resolution result.</returns>
    public async ValueTask<ArtifactProviderResolution> ResolveProviderAsync(
        ArtifactInputSource? source, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        if (source is null || string.IsNullOrWhiteSpace(source.Id)) return new(null, []);
        var all = await _discoverAll(cancellationToken).ConfigureAwait(false);
        var normalizedConsumer = NormalizeFolder(consumerProjectPath);
        var byId = all
            .Where(candidate => string.Equals(candidate.Id, source.Id, StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate with { SameProject = IsSameProject(normalizedConsumer, candidate.ProjectPath) })
            .ToArray();

        if (byId.Length == 0) return new(null, []);
        if (byId.Length == 1) return new(byId[0], []);

        // 1. Respect explicit recorded project / key selection hints first so a local copy never hijacks an explicitly bound remote provider.
        var hasProjectHint = !string.IsNullOrWhiteSpace(source.Project);
        var hasKeyHint = !string.IsNullOrWhiteSpace(source.Key);
        if (hasProjectHint || hasKeyHint)
        {
            var byHints = byId.Where(c =>
                (!hasProjectHint
                    || (string.Equals(source.Project, ".", StringComparison.Ordinal) ? c.SameProject
                        : string.Equals(c.ProjectSlug, source.Project, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(c.ProjectId, source.Project, StringComparison.OrdinalIgnoreCase)))
                && (!hasKeyHint || string.Equals(c.Key, source.Key, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (byHints.Length == 1) return new(byHints[0], []);
            if (byHints.Length > 1)
            {
                var hintSameProject = byHints.Where(static c => c.SameProject).ToArray();
                if (hintSameProject.Length == 1) return new(hintSameProject[0], []);
                return new(null, byHints);
            }
        }

        // 2. For unqualified references (no explicit project/key match), prefer a unique same-project match.
        var sameProject = byId.Where(static c => c.SameProject).ToArray();
        if (sameProject.Length == 1) return new(sameProject[0], []);

        return new(null, byId);
    }

    /// <summary>
    /// Evaluates every declared input slot (and any extra bound slot) of a consumer artifact, reporting mount health
    /// and whether any upstream provider's content projection has drifted from the pinned digest.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="consumerProjectPath">The repository path of the consumer; null for none.</param>
    /// <param name="cancellationToken">A token to cancel inspection.</param>
    /// <returns>Slot statuses in declaration order.</returns>
    public async ValueTask<IReadOnlyList<ArtifactInputSlotStatus>> GetInputStatusesAsync(
        string consumerFolder, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        var snapshot = _artifacts.Open(consumerFolder, consumerProjectPath);
        var manifest = snapshot.Manifest.Manifest;
        var declaredSlots = snapshot.Type?.Contribution.InputSlots ?? [];
        var uses = manifest?.Uses ?? [];

        var result = new List<ArtifactInputSlotStatus>(declaredSlots.Count);
        var seenSlots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in declaredSlots)
        {
            seenSlots.Add(slot.Slot);
            var bindings = uses.Where(b => string.Equals(b.Slot, slot.Slot, StringComparison.Ordinal)).ToArray();
            var statuses = new List<ArtifactInputBindingStatus>(bindings.Length);
            foreach (var binding in bindings)
            {
                statuses.Add(await EvaluateBindingAsync(consumerFolder, binding, consumerProjectPath, cancellationToken).ConfigureAwait(false));
            }

            result.Add(new(slot.Slot, slot.DisplayName, slot.Description, slot.Required, slot.MaxCount, slot.AcceptedProtocols, statuses));
        }

        // Preserve any extra bindings in manifest.Uses whose slot is not currently declared (for example from an unloaded plugin version).
        foreach (var extraGroup in uses.Where(b => b.Slot is not null && !seenSlots.Contains(b.Slot)).GroupBy(static b => b.Slot!, StringComparer.Ordinal))
        {
            var statuses = new List<ArtifactInputBindingStatus>();
            foreach (var binding in extraGroup)
            {
                statuses.Add(await EvaluateBindingAsync(consumerFolder, binding, consumerProjectPath, cancellationToken).ConfigureAwait(false));
            }

            result.Add(new(extraGroup.Key, extraGroup.Key, null, Required: false, MaxCount: Math.Max(1, statuses.Count), Accepts: [], Bindings: statuses));
        }

        return result;
    }

    /// <summary>
    /// Updates an existing pinned binding in <paramref name="consumerFolder"/> by re-projecting its resolved upstream
    /// provider atomically into <c>inputs/&lt;key&gt;/</c>.
    /// </summary>
    /// <param name="consumerFolder">The folder of the consumer artifact.</param>
    /// <param name="slot">The slot name.</param>
    /// <param name="key">Optional mount key for multi-instance slots.</param>
    /// <param name="expectedRevision">Optional consumer revision precondition.</param>
    /// <param name="consumerProjectPath">The repository path of the consumer; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the update.</param>
    /// <returns>The bind outcome with new revision and applied diff.</returns>
    public async ValueTask<ArtifactInputBindOutcome> UpdateInputAsync(
        string consumerFolder, string slot, string? key, string? expectedRevision, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(slot);
        var snapshot = _artifacts.Open(consumerFolder, consumerProjectPath);
        var uses = snapshot.Manifest.Manifest?.Uses ?? [];
        var matches = uses.Where(b => string.Equals(b.Slot, slot, StringComparison.Ordinal)
            && (key is null || string.Equals(b.EffectiveKey, key, StringComparison.Ordinal))).ToArray();
        if (matches.Length == 0)
            throw new KeyNotFoundException(key is null ? $"No input is bound in slot `{slot}`." : $"No input is bound in slot `{slot}` with key `{key}`.");
        if (matches.Length > 1)
            throw new ArgumentException($"Slot `{slot}` has {matches.Length} bindings: specify which key to update.", nameof(key));

        var binding = matches[0];
        var resolved = await ResolveProviderAsync(binding.Source, consumerProjectPath, cancellationToken).ConfigureAwait(false);
        if (resolved.Ambiguous)
            throw new ArtifactOperationException("inputAmbiguous", $"Multiple artifacts match provider `{binding.Source?.Id}`. Re-bind the slot with an explicit provider reference.");
        if (resolved.Provider is not { } provider)
            throw new DirectoryNotFoundException($"The upstream provider `{binding.Source?.Name ?? binding.Source?.Id}` was not found in registered projects. The pinned copy remains intact.");

        return await _artifacts.BindInputAsync(consumerFolder, new ArtifactInputBindingRequest
        {
            Slot = slot,
            Key = binding.Key,
            Protocol = binding.Protocol,
            ProviderFolder = provider.Folder,
            ProviderProject = provider.ProjectSlug ?? provider.ProjectId,
            ProviderKey = provider.Key,
            ProviderProjectPath = provider.ProjectPath,
        }, expectedRevision ?? snapshot.Revision, consumerProjectPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds all registered project artifacts that currently bind the specified provider artifact UUID (for showing
    /// <c>Used by N artifacts</c> in the catalog and before deleting a provider).
    /// </summary>
    /// <param name="providerId">The UUID of the provider artifact.</param>
    /// <param name="cancellationToken">A token to cancel discovery.</param>
    /// <returns>Dependent consumer summaries.</returns>
    public async ValueTask<IReadOnlyList<ArtifactDependentSummary>> FindDependentsAsync(string providerId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        var all = await _discoverAll(cancellationToken).ConfigureAwait(false);
        var dependents = new List<ArtifactDependentSummary>();
        foreach (var candidate in all)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = ArtifactService.ReadManifest(candidate.Folder);
            if (read.Manifest?.Uses is not { Count: > 0 } uses) continue;
            foreach (var binding in uses)
            {
                if (!string.Equals(binding.Source?.Id, providerId, StringComparison.OrdinalIgnoreCase)) continue;
                dependents.Add(new(
                    Folder: candidate.Folder,
                    Id: candidate.Id,
                    Title: candidate.Title,
                    Type: candidate.Type,
                    Slot: binding.Slot ?? string.Empty,
                    Key: binding.EffectiveKey,
                    PinnedDigest: binding.Lock?.Digest,
                    ProjectSlug: candidate.ProjectSlug));
            }
        }

        return dependents;
    }

    private async ValueTask<ArtifactInputBindingStatus> EvaluateBindingAsync(
        string consumerFolder, ArtifactInputBinding binding, string? consumerProjectPath, CancellationToken cancellationToken)
    {
        var mountPath = binding.Lock?.Path ?? $"{ArtifactPath.InputsFolder}/{binding.EffectiveKey}";
        var mountedDigest = ArtifactService.ComputeMountedDigest(consumerFolder, mountPath);
        if (mountedDigest is null)
            return new(binding, ArtifactInputBindingState.MissingMount);
        if (binding.Lock?.Digest is { } pinnedDigest && !string.Equals(mountedDigest, pinnedDigest, StringComparison.Ordinal))
            return new(binding, ArtifactInputBindingState.DigestMismatch);

        var resolved = await ResolveProviderAsync(binding.Source, consumerProjectPath, cancellationToken).ConfigureAwait(false);
        if (resolved.Ambiguous) return new(binding, ArtifactInputBindingState.AmbiguousProvider);
        if (resolved.Provider is not { } provider) return new(binding, ArtifactInputBindingState.ProviderMissing);

        string? upstreamDigest = null;
        if (binding.Protocol is { Length: > 0 } protocol)
        {
            try
            {
                (_, _, upstreamDigest) = await _artifacts.ProjectProviderAsync(provider.Folder, protocol, binding.EffectiveKey, provider.ProjectPath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or InvalidDataException or ArgumentException)
            {
                return new(binding, ArtifactInputBindingState.ProviderMissing, provider.Folder, null, provider.Title, provider.ProjectSlug, provider.Key);
            }
        }

        var state = upstreamDigest is not null && !string.Equals(upstreamDigest, binding.Lock?.Digest, StringComparison.Ordinal)
            ? ArtifactInputBindingState.UpstreamChanged
            : ArtifactInputBindingState.Pinned;
        return new(binding, state, provider.Folder, upstreamDigest, provider.Title, provider.ProjectSlug, provider.Key);
    }

    private static async ValueTask<IReadOnlyList<ArtifactProviderCandidate>> DiscoverFromCatalogAsync(
        ArtifactService artifacts, ProjectCatalog catalog, CancellationToken cancellationToken)
    {
        var projects = await catalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        var byId = new Dictionary<string, ProjectDescriptor>(StringComparer.Ordinal);
        foreach (var project in projects) byId.TryAdd(project.Id, project);

        var candidates = new List<ArtifactProviderCandidate>();
        var seen = new HashSet<string>(PathComparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Real CodeAlta projects only: ignore archived and external installed copies.
            if (project.Archived || project.Installed || project.Kind != ProjectKind.Artifact) continue;
            var folder = NormalizeFolder(project.ProjectPath);
            if (folder is null || !seen.Add(folder) || !Directory.Exists(folder)) continue;
            var read = ArtifactService.ReadManifest(folder);
            if (read.Manifest is not { Id: { Length: > 0 } id, Type: { Length: > 0 } typeId } manifest || read.State == ArtifactManifestState.Invalid) continue;
            var parent = project.ParentId is { } parentId ? byId.GetValueOrDefault(parentId) : null;
            var type = artifacts.GetTypes(parent?.ProjectPath ?? folder).FirstOrDefault(t => string.Equals(t.Contribution.Id, typeId, StringComparison.Ordinal));
            var offered = type?.Contribution.OfferedProtocols.Select(static p => p.Protocol).ToArray() ?? [];
            candidates.Add(new(
                Folder: folder,
                Id: id,
                Title: manifest.Card?.Title ?? project.DisplayName,
                Description: manifest.Card?.Description,
                Type: typeId,
                Key: project.DeclaredKey,
                ProjectId: parent?.Id,
                ProjectSlug: parent?.Slug,
                ProjectName: parent?.DisplayName,
                ProjectPath: parent?.ProjectPath,
                SameProject: false,
                OfferedProtocols: offered,
                Color: manifest.Card?.Color,
                Icon: manifest.Card?.Icon));
        }

        return candidates;
    }

    private static string? NormalizeFolder(string? folder)
        => string.IsNullOrWhiteSpace(folder) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private static bool IsSameProject(string? normalizedConsumerProject, string? providerProjectPath)
    {
        if (normalizedConsumerProject is null || NormalizeFolder(providerProjectPath) is not { } normalizedProvider) return false;
        return string.Equals(normalizedConsumerProject, normalizedProvider, PathComparison);
    }
}
