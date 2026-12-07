using CodeAlta.Catalog.Memory;

namespace CodeAlta.Orchestration.Runtime.Memory;

/// <summary>A single memory hit returned by hybrid search or direct store fallback.</summary>
public sealed record MemorySearchHit(
    string Id,
    string ScopeKey,
    MemoryScope Scope,
    MemoryType Type,
    MemoryOrigin Origin,
    string Name,
    string Description,
    string Snippet,
    double Score);

/// <summary>
/// Narrow search seam owned by Orchestration and implemented by Desktop (backed by <c>CodeAlta.Search</c> FTS5 +
/// local embeddings). Hosts without Search (TUI, CLI, Node) or when Search is disabled fall back cleanly to
/// <see cref="MemoryStore.SearchFallbackAsync"/>.
/// </summary>
public interface IMemorySearchProvider
{
    /// <summary>Searches authorized memory scopes for <paramref name="query"/>.</summary>
    Task<IReadOnlyList<MemorySearchHit>> SearchAsync(
        MemoryPrincipal principal,
        string query,
        MemoryScope? scopeFilter = null,
        MemoryType? typeFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default);
}
