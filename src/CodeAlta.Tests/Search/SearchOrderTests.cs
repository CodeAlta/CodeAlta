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
    public async Task Recent_MovesTheNewConversationUp_AsFarAsItsAgeCounts_AndNeverMovesOtherKinds()
    {
        await using var fixture = await FixtureAsync();
        // The oldest two lose about a fifth of their score: they fall behind the newest, which matches worst, but keep their own order
        // (the plan of 300 days is not newer enough to pass the better match of 400 days).
        CollectionAssert.AreEqual(new[] { "doc:scroll.md", "plan:p/c", "plan:p/a", "plan:p/b" }, await RefsAsync(fixture, SearchOrder.Recent));
    }
}
