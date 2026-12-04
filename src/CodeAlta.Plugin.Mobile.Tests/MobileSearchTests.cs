using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Mobile.Tests;

[TestClass]
public sealed class MobileSearchTests
{
    [TestMethod]
    public void Rank_PutsTheWholeTitleFirst_ThenItsStart_ThenAWord_ThenAnywhere_TheLatestFirstAmongAsGood()
    {
        var items = new[]
        {
            FakeAlta.Session("anywhere", "p1", "work", "2026-10-24T12:00:00Z", "Run the unparser"),
            FakeAlta.Session("word-old", "p1", "work", "2026-10-20T10:00:00Z", "Fix the parser"),
            FakeAlta.Session("word-new", "p1", "work", "2026-10-24T11:00:00Z", "Speed up parser"),
            FakeAlta.Session("start", "p1", "work", "2026-10-01T10:00:00Z", "Parser errors"),
            FakeAlta.Session("whole", "p1", "work", "2026-09-01T10:00:00Z", "Parser"),
            FakeAlta.Session("other", "p1", "work", "2026-10-24T12:00:00Z", "Something else"),
        };

        var ranked = MobileSearch.Rank(items, MobileSearch.Words("PARSER"), new Dictionary<string, string>());

        CollectionAssert.AreEqual(new[] { "whole", "start", "word-new", "word-old", "anywhere" }, ranked.Select(static item => (string)item["sessionId"]!).ToArray());
    }

    [TestMethod]
    public void Rank_FindsEveryWord_InTheTitleOrTheProject()
    {
        var items = new[]
        {
            FakeAlta.Session("both", "p1", "work", "2026-10-24T10:00:00Z", "Fix the tests"),
            FakeAlta.Session("title-only", "p2", "work", "2026-10-24T11:00:00Z", "Fix the tests"),
        };

        var ranked = MobileSearch.Rank(items, MobileSearch.Words("tests alpha"), new Dictionary<string, string> { ["p1"] = "Alpha", ["p2"] = "Beta" });

        CollectionAssert.AreEqual(new[] { "both" }, ranked.Select(static item => (string)item["sessionId"]!).ToArray());
    }

    [TestMethod]
    public async Task Search_GivesTheSessionsAndMessagesOfTheSpacesOfThePhone_TheArchivedApart()
    {
        var alta = new FakeAlta()
            .Answer("project list", FakeAlta.Project("p1", "Alpha", @"C:\alpha"))
            .Answer("session list",
                FakeAlta.Session("mine", "p1", "personal", "2026-10-24T10:00:00Z", "Parser rewrite"),
                FakeAlta.Session("theirs", "p1", "work", "2026-10-24T11:00:00Z", "Parser at work"),
                FakeAlta.Session("old", "p1", "personal", "2026-10-01T10:00:00Z", "Parser of old", state: "archived"),
                FakeAlta.Session("quiet", "p1", "personal", "2026-10-02T10:00:00Z", "Something else"))
            .Answer("search", Hit("quiet", "The **parser** is **fast** now"), Hit("theirs", "the **parser** at work"), Hit("old", "an archived **parser**"),
                new JsonObject { ["type"] = "alta.search.summary", ["count"] = 3 });
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces("personal"), new MobileLive()));

        var found = await search.SearchAsync("  parser ", null, default);

        Assert.AreEqual("parser", (string?)found["query"]);
        CollectionAssert.AreEqual(new[] { "mine" }, Ids(found["sessions"]), "A session of another space is not found.");
        Assert.AreEqual("Alpha", (string?)found["sessions"]![0]!["project"], "A session found is described as the list describes it.");
        CollectionAssert.AreEqual(new[] { "old" }, Ids(found["archived"]));
        var message = (JsonObject)found["messages"]!.AsArray().Single()!;
        Assert.AreEqual(("quiet", "Something else", "The parser is fast now", "Alpha"),
            ((string?)message["sessionId"], (string?)message["title"], (string?)message["snippet"], (string?)message["project"]),
            "Only the messages of the sessions the phone opens, without the marks of alta.");
        Assert.IsFalse((bool)found["searchOff"]!);
        Assert.IsNull((string?)found["error"]);
        CollectionAssert.AreEqual(new[] { "search", "parser", "--kind", "message", "--prefix", "--limit", "50" }, alta.CallsOf("search")[0]);
        CollectionAssert.AreEqual(new[] { "session", "list", "--state", "all", "--limit", "5000" }, alta.CallsOf("session list")[0]);

        await search.SearchAsync("parser rewrite", null, default);
        Assert.AreEqual(1, alta.CallsOf("session list").Length, "The sessions are read once for a few seconds of typing.");
    }

    [TestMethod]
    public async Task Search_KeepsToTheProjectsOfThePhone()
    {
        var alta = new FakeAlta()
            .Answer("project list", FakeAlta.Project("p1", "Alpha", @"C:\alpha"), FakeAlta.Project("p2", "Beta", @"C:\beta"), FakeAlta.Project("p3", "Gamma", @"C:\gamma"))
            .Answer("session list",
                FakeAlta.Session("a", "p1", "work", "2026-10-24T10:00:00Z", "Parser in alpha"),
                FakeAlta.Session("b", "p2", "work", "2026-10-24T10:00:00Z", "Parser in beta"),
                FakeAlta.Session("c", "p3", "work", "2026-10-24T10:00:00Z", "Parser in gamma"))
            .Answer("search", Hit("a", "**parser**"), Hit("b", "**parser**"), Hit("c", "**parser**"));
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));

        var one = await search.SearchAsync("parser", ["p2"], default);
        CollectionAssert.AreEqual(new[] { "b" }, Ids(one["sessions"]));
        CollectionAssert.AreEqual(new[] { "b" }, one["messages"]!.AsArray().Select(static item => (string)item!["sessionId"]!).ToArray());
        CollectionAssert.Contains(alta.CallsOf("search")[0], "--project", "One project is searched by the index itself.");

        var two = await search.SearchAsync("parser", ["p1", "p3"], default);
        CollectionAssert.AreEqual(new[] { "a", "c" }, Ids(two["sessions"]));
        CollectionAssert.AreEqual(new[] { "a", "c" }, two["messages"]!.AsArray().Select(static item => (string)item!["sessionId"]!).ToArray());
        CollectionAssert.DoesNotContain(alta.CallsOf("search")[1], "--project", "Several projects are one search, whose hits are kept to them.");
    }

    [TestMethod]
    public async Task Search_SaysWhenSearchIsOff_AndStillFindsTitles()
    {
        var alta = new FakeAlta()
            .Answer("session list", FakeAlta.Session("a", "p1", "work", "2026-10-24T10:00:00Z", "Parser"))
            .Answer("search", new JsonObject { ["type"] = "alta.search.summary", ["count"] = 0 })
            .Answer("search status", new JsonObject { ["type"] = "alta.search.status", ["enabled"] = false });
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));

        var found = await search.SearchAsync("parser", null, default);

        Assert.IsTrue((bool)found["searchOff"]!);
        CollectionAssert.AreEqual(new[] { "a" }, Ids(found["sessions"]));

        alta.Answer("search status", new JsonObject { ["type"] = "alta.search.status", ["enabled"] = true });
        Assert.IsFalse((bool)(await search.SearchAsync("parser", null, default))["searchOff"]!, "An index that is on and finds nothing is not off.");
    }

    [TestMethod]
    public async Task Search_ReadsTheWordsTypedAsWords_NeverAsAFormOfTheCommand()
    {
        var alta = new FakeAlta().Answer("search", new JsonObject { ["type"] = "alta.search.summary", ["count"] = 0 });
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));

        await search.SearchAsync("reindex", null, default);
        await search.SearchAsync("--kind doc", null, default);
        await search.SearchAsync("show msg:a/b", null, default);
        await search.SearchAsync("p", null, default);

        var queries = alta.CallsOf("search ").Where(static args => args[1] != "status").Select(static args => args[1]).ToArray();
        CollectionAssert.AreEqual(new[] { "\"reindex\"", "\"--kind doc\"", "show msg:a/b" }, queries, "One character searches nothing.");
    }

    private static JsonObject Hit(string sessionId, string snippet) => new()
    {
        ["type"] = "alta.search.hit", ["kind"] = "message", ["sessionId"] = sessionId, ["title"] = "Title of the index", ["snippet"] = snippet,
        ["at"] = "2026-10-24T10:00:00Z", ["role"] = "assistant",
    };

    private static string[] Ids(JsonNode? sessions) => [.. sessions!.AsArray().Select(static item => (string)item!["id"]!)];
}
