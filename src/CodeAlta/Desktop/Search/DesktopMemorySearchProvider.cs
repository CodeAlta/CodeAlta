using System.Collections.Frozen;
using System.Text.Json;
using CodeAlta.Catalog.Memory;
using CodeAlta.Orchestration.Runtime.Memory;
using CodeAlta.Search;

namespace CodeAlta.Desktop.Search;

/// <summary>
/// Desktop implementation of <see cref="IMemorySearchProvider"/> backed by <see cref="SearchService"/> (FTS5 +
/// local embeddings), enforcing <see cref="MemoryPrincipal.AuthorizedReadScopeKeys"/> on every query.
/// </summary>
internal sealed class DesktopMemorySearchProvider : IMemorySearchProvider
{
    private static readonly FrozenSet<SearchKind> MemoryKinds = new[] { SearchKind.Memory }.ToFrozenSet();
    private readonly SearchService _search;
    private readonly MemoryStore _store;

    public DesktopMemorySearchProvider(SearchService search, MemoryStore store)
    {
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<IReadOnlyList<MemorySearchHit>> SearchAsync(
        MemoryPrincipal principal,
        string query,
        MemoryScope? scopeFilter = null,
        MemoryType? typeFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.EffectiveMode == MemoryMode.Off || string.IsNullOrWhiteSpace(query)) return [];

        var authorized = principal.AuthorizedReadScopeKeys();
        if (authorized.Count == 0) return [];

        IReadOnlySet<string> effectiveKeys = authorized;
        if (scopeFilter is { } filter)
        {
            var filtered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in authorized)
            {
                var matches = filter switch
                {
                    MemoryScope.User => key == "user",
                    MemoryScope.Space => key.StartsWith("space:", StringComparison.Ordinal),
                    MemoryScope.Project => key.StartsWith("project:", StringComparison.Ordinal),
                    _ => false,
                };
                if (matches) filtered.Add(key);
            }

            if (filtered.Count == 0) return [];
            effectiveKeys = filtered;
        }

        var scope = new SearchScope
        {
            Kinds = MemoryKinds,
            AuthorizedMemoryScopeKeys = effectiveKeys,
        };

        var fetchLimit = typeFilter is null ? Math.Clamp(limit, 1, 50) : Math.Min(50, Math.Clamp(limit, 1, 50) * 3);
        var response = await _search.SearchAsync(new SearchRequest(query, scope)
        {
            Limit = fetchLimit,
            Mode = SearchMode.Auto,
            Origin = principal.IsPerson ? "window" : "agent",
            OriginSessionId = principal.SessionId,
        }, cancellationToken).ConfigureAwait(false);

        if (!response.Enabled || response.Hits.Count == 0) return [];

        var results = new List<MemorySearchHit>(Math.Min(limit, response.Hits.Count));
        foreach (var hit in response.Hits)
        {
            if (results.Count >= limit) break;
            var scopeKey = MemoryTaxonomy.TryExtractScopeKeyFromRef(hit.Ref);
            if (scopeKey is null || !effectiveKeys.Contains(scopeKey)) continue;

            var extra = ParseExtra(hit.Extra);
            var id = extra.TryGetValue("id", out var extraId) && !string.IsNullOrWhiteSpace(extraId)
                ? extraId
                : hit.Ref[(hit.Ref.LastIndexOf('/') + 1)..];
            var memScope = extra.TryGetValue("scope", out var scopeVal) && MemoryTaxonomy.ParseScope(scopeVal) is { } parsedScope
                ? parsedScope
                : InferScopeFromKey(scopeKey);
            // Re-validate candidate hit against the live active store & current secret scanner so deleted or
            // newly-quarantined memories can never leak through cached index snippets.
            var live = await _store.ReadAsync(principal, id, memScope, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
            if (live is null) continue;
            if (typeFilter is { } wantedType && live.Type != wantedType) continue;

            var snippet = live.Body.Length <= 240 ? live.Body : live.Body[..237].TrimEnd() + "...";
            results.Add(new MemorySearchHit(live.Id, live.ScopeKey, live.Scope, live.Type, live.Origin, live.Name, live.Description, snippet, hit.Score));
        }

        return results;
    }

    private static MemoryScope InferScopeFromKey(string scopeKey)
        => scopeKey == "user" ? MemoryScope.User
            : scopeKey.StartsWith("space:", StringComparison.Ordinal) ? MemoryScope.Space
            : MemoryScope.Project;

    private static Dictionary<string, string> ParseExtra(string? extra)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(extra)) return values;
        try
        {
            using var document = JsonDocument.Parse(extra);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return values;
            foreach (var prop in document.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String) values[prop.Name] = prop.Value.GetString()!;
            }
        }
        catch (JsonException)
        {
        }

        return values;
    }
}
