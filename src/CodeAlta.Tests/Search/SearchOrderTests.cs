using CodeAlta.Search;

namespace CodeAlta.Tests.Search;

/// <summary>The conversations a query finds are ordered by how well they match, with a little more for the newer, or newest first.</summary>
[TestClass]
public sealed class SearchOrderTests
{
    // "scroll" is in A three times, in B twice and in C once, and the texts are as long: by words, A matches best and C worst.
    // A is the oldest, C the newest. The guide page matches best of all and is very old: no order moves it.
    private static async Task<SearchFixture> FixtureAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var fixture = new SearchFixture();
        await fixture.Store.ApplyAsync(new SearchSourceUpdate(new SearchSourceState("plans", "1", null, null, 0, null, now),
        [
            new SearchDocument("plan:p/a", SearchKind.Plan, "Alpha", "scroll scroll scroll jump", now.AddDays(-400)),
            new SearchDocument("plan:p/b", SearchKind.Plan, "Beta", "scroll scroll jump jump", now.AddDays(-300)),
            new SearchDocument("plan:p/c", SearchKind.Plan, "Gamma", "scroll jump jump jump", now.AddDays(-1)),
            new SearchDocument("doc:scroll.md", SearchKind.Doc, "Timeline", "scroll scroll scroll scroll scroll scroll jump", DateTimeOffset.UnixEpoch),
        ]) { Complete = true });
        return fixture;
    }

    private static async Task<string[]> RefsAsync(SearchFixture fixture, SearchOrder order)
        => [.. (await fixture.Service.SearchAsync(new SearchRequest("scroll", new SearchScope()) { Mode = SearchMode.Keyword, Limit = 10, Order = order })).Hits.Select(static hit => hit.Ref)];

    [TestMethod]
    public async Task ByRelevance_TheBestMatchIsFirst_WhateverItsAge()
    {
        await using var fixture = await FixtureAsync();
        CollectionAssert.AreEqual(new[] { "doc:scroll.md", "plan:p/a", "plan:p/b", "plan:p/c" }, await RefsAsync(fixture, SearchOrder.Relevance));
    }

    [TestMethod]
    public async Task Newest_PutsTheNewestConversationFirst_AndLeavesOtherKindsWhereTheyWere()
    {
        await using var fixture = await FixtureAsync();
        CollectionAssert.AreEqual(new[] { "doc:scroll.md", "plan:p/c", "plan:p/b", "plan:p/a" }, await RefsAsync(fixture, SearchOrder.Newest));
    }

    [TestMethod]
    public async Task Newest_FindsTheNewestMatch_EvenWhenMoreOldChunksMatchBetterThanTheCandidatesOfARelevanceSearch()
    {
        // Far more old plans than the candidates of a search by relevance (100), all matching better than the newest, which has the word once.
        var now = DateTimeOffset.UtcNow;
        await using var fixture = new SearchFixture();
        var documents = Enumerable.Range(0, 300)
            .Select(index => new SearchDocument($"plan:p/old{index}", SearchKind.Plan, $"Old {index}", "scroll scroll scroll jump", now.AddDays(-100 - index)))
            .Append(new SearchDocument("plan:p/new", SearchKind.Plan, "New", "scroll jump jump jump jump jump", now.AddMinutes(-1)))
            .ToArray();
        await fixture.Store.ApplyAsync(new SearchSourceUpdate(new SearchSourceState("plans", "1", null, null, 0, null, now), documents) { Complete = true });

        Assert.IsFalse((await RefsAsync(fixture, SearchOrder.Relevance)).Contains("plan:p/new"), "by relevance, the newest is not among the best matches");
        var newest = await RefsAsync(fixture, SearchOrder.Newest);
        Assert.AreEqual("plan:p/new", newest[0]);
        Assert.AreEqual("plan:p/old0", newest[1]);
    }

    [TestMethod]
    public async Task Recent_MovesTheNewConversationUp_AsFarAsItsAgeCounts_AndNeverMovesOtherKinds()
    {
        await using var fixture = await FixtureAsync();
        // The oldest two lose about a fifth of their score: they fall behind the newest, which matches worst, but keep their own order
        // (the plan of 300 days is not newer enough to pass the better match of 400 days).
        CollectionAssert.AreEqual(new[] { "doc:scroll.md", "plan:p/c", "plan:p/a", "plan:p/b" }, await RefsAsync(fixture, SearchOrder.Recent));
    }

    [TestMethod]
    public async Task Newest_AppliesBeforePerSessionAndLimitCutoffs()
    {
        var now = DateTimeOffset.UtcNow;
        await using var fixture = new SearchFixture();
        await fixture.Store.ApplyAsync(new SearchSourceUpdate(new SearchSourceState("journal:s1", "1", null, null, 0, null, now),
        [
            new SearchDocument("msg:s1/1", SearchKind.Message, "Session", "scroll scroll scroll scroll jump", now.AddDays(-40)) { SessionId = "s1", Role = SearchRole.User },
            new SearchDocument("msg:s1/2", SearchKind.Message, "Session", "scroll scroll scroll jump jump", now.AddDays(-30)) { SessionId = "s1", Role = SearchRole.User },
            new SearchDocument("msg:s1/3", SearchKind.Message, "Session", "scroll scroll jump jump jump", now.AddDays(-20)) { SessionId = "s1", Role = SearchRole.User },
            new SearchDocument("msg:s1/4", SearchKind.Message, "Session", "scroll jump jump jump jump", now.AddDays(-1)) { SessionId = "s1", Role = SearchRole.User },
        ]) { Complete = true });

        // Four messages in one session: HitsPerSession is 3, and msg:s1/4 matches worst by words but is newest.
        var bySessionCap = await fixture.Service.SearchAsync(new SearchRequest("scroll", new SearchScope()) { Mode = SearchMode.Keyword, Limit = 10, Order = SearchOrder.Newest });
        CollectionAssert.AreEqual(new[] { "msg:s1/4", "msg:s1/3", "msg:s1/2" }, bySessionCap.Hits.Select(static hit => hit.Ref).ToArray());

        // With Limit = 1, the newest match still wins over older higher-scoring matches.
        var byLimit = await fixture.Service.SearchAsync(new SearchRequest("scroll", new SearchScope()) { Mode = SearchMode.Keyword, Limit = 1, Order = SearchOrder.Newest });
        CollectionAssert.AreEqual(new[] { "msg:s1/4" }, byLimit.Hits.Select(static hit => hit.Ref).ToArray());
    }

    [TestMethod]
    public async Task Recent_AppliesToSessionHits()
    {
        var now = DateTimeOffset.UtcNow;
        await using var fixture = new SearchFixture();
        await fixture.Store.ApplyAsync(new SearchSourceUpdate(new SearchSourceState("sessions", "1", null, null, 0, null, now),
        [
            new SearchDocument("session:old", SearchKind.Session, "Old", "scroll scroll scroll jump", now.AddDays(-400)) { SessionId = "old" },
            new SearchDocument("session:new", SearchKind.Session, "New", "scroll jump jump jump", now.AddDays(-1)) { SessionId = "new" },
        ]) { Complete = true });

        var scope = new SearchScope { Kinds = new HashSet<SearchKind> { SearchKind.Session } };
        var byRelevance = await fixture.Service.SearchAsync(new SearchRequest("scroll", scope) { Mode = SearchMode.Keyword, Limit = 10, Order = SearchOrder.Relevance });
        var byRecent = await fixture.Service.SearchAsync(new SearchRequest("scroll", scope) { Mode = SearchMode.Keyword, Limit = 10, Order = SearchOrder.Recent });
        CollectionAssert.AreEqual(new[] { "session:old", "session:new" }, byRelevance.Hits.Select(static hit => hit.Ref).ToArray());
        CollectionAssert.AreEqual(new[] { "session:new", "session:old" }, byRecent.Hits.Select(static hit => hit.Ref).ToArray());
    }
}
