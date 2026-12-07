using CodeAlta.Agent;
using CodeAlta.Catalog.Memory;
using CodeAlta.Search;

namespace CodeAlta.Tests;

[TestClass]
public sealed class MemorySearchAuthorizationTests
{
    [TestMethod]
    public async Task SearchIndexStore_FtsAndVectorAndShow_StrictlyIsolateForeignSpaceAndProjectMemories()
    {
        using var temp = TestTempDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "search.sqlite3");
        await using var store = new SearchIndexStore(dbPath);
        await store.OpenAsync(CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        var docs = new List<SearchDocument>
        {
            new("memory:user/u1", SearchKind.Memory, "Global editor preference", "Prefer concise diff reviews with banana-marker.", now)
            {
                Extra = """{"id":"u1","scope":"user","scopeKey":"user","memoryType":"user","origin":"user"}""",
            },
            new("memory:space:work/sw1", SearchKind.Memory, "Work Space secret release", "Work space banana-marker deployment freeze.", now)
            {
                SpaceId = "work",
                Extra = """{"id":"sw1","scope":"space","scopeKey":"space:work","memoryType":"project","origin":"user"}""",
            },
            new("memory:space:personal/sp1", SearchKind.Memory, "Personal Space note", "Personal space banana-marker hobby tracker.", now)
            {
                SpaceId = "personal",
                Extra = """{"id":"sp1","scope":"space","scopeKey":"space:personal","memoryType":"project","origin":"user"}""",
            },
            new("memory:project:repo-a/pa1", SearchKind.Memory, "Repo A build rule", "Repo A banana-marker debug build rule.", now)
            {
                Extra = """{"id":"pa1","scope":"project","scopeKey":"project:repo-a","memoryType":"feedback","origin":"agent"}""",
            },
            new("memory:project:repo-b/pb1", SearchKind.Memory, "Repo B secret rule", "Repo B banana-marker private note.", now)
            {
                Extra = """{"id":"pb1","scope":"project","scopeKey":"project:repo-b","memoryType":"feedback","origin":"agent"}""",
            },
        };

        await store.ApplyAsync(new SearchSourceUpdate(
            new SearchSourceState("memory:test", "stamp-1", null, null, 0, null, now),
            docs), CancellationToken.None);

        var host = new StubSearchHost();
        var journals = new StubJournalCatalog();
        await using var indexer = new SearchIndexer(store, journals, host, static () => [], TimeProvider.System);
        var service = new SearchService(store, indexer, host, journals);

        // 1. Fail-closed: null AuthorizedMemoryScopeKeys returns ZERO memory hits!
        var noneScope = new SearchScope { Kinds = new HashSet<SearchKind> { SearchKind.Memory }, AuthorizedMemoryScopeKeys = null };
        var noneResp = await service.SearchAsync(new SearchRequest("banana-marker", noneScope) { Limit = 20, Mode = SearchMode.Keyword }, CancellationToken.None);
        Assert.AreEqual(0, noneResp.Hits.Count, "Memory hits must fail closed when AuthorizedMemoryScopeKeys is null.");

        // 2. Session in Space 'personal' + Repo 'repo-a' sees ONLY user + space:personal + project:repo-a.
        var authorized = new HashSet<string>(StringComparer.Ordinal) { "user", "space:personal", "project:repo-a" };
        var scoped = new SearchScope { Kinds = new HashSet<SearchKind> { SearchKind.Memory }, AuthorizedMemoryScopeKeys = authorized };
        var resp = await service.SearchAsync(new SearchRequest("banana-marker", scoped) { Limit = 20, Mode = SearchMode.Keyword }, CancellationToken.None);
        var refs = resp.Hits.Select(static h => h.Ref).ToHashSet(StringComparer.Ordinal);

        Assert.AreEqual(3, refs.Count);
        Assert.IsTrue(refs.Contains("memory:user/u1"));
        Assert.IsTrue(refs.Contains("memory:space:personal/sp1"));
        Assert.IsTrue(refs.Contains("memory:project:repo-a/pa1"));
        Assert.IsFalse(refs.Contains("memory:space:work/sw1"), "Foreign Space memory leaked into FTS5 results.");
        Assert.IsFalse(refs.Contains("memory:project:repo-b/pb1"), "Foreign Project memory leaked into FTS5 results.");

        // 3. Vector index filters BEFORE top-K scoring: foreign memory with identical 1.0 cosine similarity is excluded!
        var vecIndex = new SearchVectorIndex(dimensions: 4);
        var queryVec = new float[] { 1f, 0f, 0f, 0f };
        vecIndex.Add(1, queryVec, new SearchVectorRowInfo(SearchKind.Memory, SearchRole.None, now, null, null, null, "space:work"));
        vecIndex.Add(2, queryVec, new SearchVectorRowInfo(SearchKind.Memory, SearchRole.None, now, null, null, null, "project:repo-b"));
        vecIndex.Add(3, new float[] { 0.8f, 0.6f, 0f, 0f }, new SearchVectorRowInfo(SearchKind.Memory, SearchRole.None, now, null, null, null, "project:repo-a"));

        var vecNoAuth = vecIndex.Search(queryVec, noneScope, count: 5);
        Assert.AreEqual(0, vecNoAuth.Count, "Vector search must fail closed when AuthorizedMemoryScopeKeys is null.");

        var vecScoped = vecIndex.Search(queryVec, scoped, count: 5);
        Assert.AreEqual(1, vecScoped.Count);
        Assert.AreEqual(3, vecScoped[0].ChunkId);
    }

    [TestMethod]
    public async Task SearchService_ShowAsync_RefusesUnauthorizedMemoryRefEvenWhenCallerKnowsExactRef()
    {
        using var temp = TestTempDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "search.sqlite3");
        await using var store = new SearchIndexStore(dbPath);
        await store.OpenAsync(CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        await store.ApplyAsync(new SearchSourceUpdate(
            new SearchSourceState("memory:space:work", "s1", null, null, 0, null, now),
            [new SearchDocument("memory:space:work/secret_item", SearchKind.Memory, "Work Confidential", "Top secret work details.", now)]), CancellationToken.None);

        var host = new StubSearchHost();
        var journals = new StubJournalCatalog();
        await using var indexer = new SearchIndexer(store, journals, host, static () => [], TimeProvider.System);
        var service = new SearchService(store, indexer, host, journals);

        // Unauthorized caller passing exact ref gets null (fail-closed).
        Assert.IsNull(await service.ShowAsync("memory:space:work/secret_item", 0, false, authorizedMemoryScopeKeys: null, CancellationToken.None));
        Assert.IsNull(await service.ShowAsync("memory:space:work/secret_item", 0, false,
            authorizedMemoryScopeKeys: new HashSet<string>(StringComparer.Ordinal) { "user", "space:personal" }, CancellationToken.None));

        // Authorized caller gets the item.
        var shown = await service.ShowAsync("memory:space:work/secret_item", 0, false,
            authorizedMemoryScopeKeys: new HashSet<string>(StringComparer.Ordinal) { "space:work" }, CancellationToken.None);
        Assert.IsNotNull(shown);
        Assert.AreEqual("Work Confidential", shown.Hit.Title);
    }

    private sealed class StubSearchHost : ISearchHost
    {
        public CodeAlta.Catalog.Search.SearchSettings GetSettings() => CodeAlta.Catalog.Search.SearchSettings.Default;
        public ValueTask<IReadOnlyList<SearchProjectInfo>> GetProjectsAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<SearchProjectInfo>>([]);
        public ValueTask<IReadOnlyDictionary<string, SearchSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyDictionary<string, SearchSessionInfo>>(new Dictionary<string, SearchSessionInfo>());
        public bool IsProjectExcludedByItself(SearchProjectInfo project) => false;
    }

    private sealed class StubJournalCatalog : ISessionJournalCatalog
    {
        public async IAsyncEnumerable<SessionJournalFile> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask<SessionJournalFile?> GetAsync(string sessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<SessionJournalFile?>(null);

        public ValueTask<Stream?> OpenAsync(string sessionId, long offset = 0, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<Stream?>(null);
    }
}
