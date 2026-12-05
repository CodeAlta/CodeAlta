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
        Assert.AreEqual("assistant:answer", (string?)message["contentId"], "The index hit names the exact message to open.");
        Assert.AreEqual(("quiet", "Something else", "The parser is fast now", "Alpha"),
            ((string?)message["sessionId"], (string?)message["title"], (string?)message["snippet"], (string?)message["project"]),
            "Only the messages of the sessions the phone opens, without the marks of alta.");
        Assert.IsFalse((bool)found["searchOff"]!);
        Assert.IsNull((string?)found["error"]);
        var call = alta.Calls.Single(static call => call.Args[0] == "search");
        CollectionAssert.AreEqual(new[] { "search", "--stdin", "--kind", "message", "--prefix", "--mode", "keyword", "--limit", "50", "--space", "personal", "--space", "default" }, call.Args);
        Assert.AreEqual("parser", call.Stdin);
        CollectionAssert.AreEqual(new[] { "session", "list", "--state", "all", "--space", "personal", "--limit", "5000" }, alta.CallsOf("session list")[0]);

        await search.SearchAsync("parser rewrite", null, default);
        Assert.AreEqual(1, alta.CallsOf("session list").Count(static args => args[^1] == "5000"), "The full title listing is read once for a few seconds of typing.");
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
        CollectionAssert.AreEqual(new[] { "--project", "p1", "--project", "p3" }, alta.CallsOf("search")[1][^4..],
            "The index applies every project filter before ranking and limiting its results.");
    }

    [TestMethod]
    public async Task Search_ChecksCurrentAccessBeforeReturningCachedMatchesOrAnIndexHit()
    {
        var child = FakeAlta.Session("child", "p1", "work", "2026-10-24T11:00:00Z", "Parser child");
        child["parentSessionId"] = "parent";
        var parent = FakeAlta.Session("parent", "p1", "private", "2026-10-24T10:00:00Z", "Private planning");
        var moved = FakeAlta.Session("moved", "p1", "work", "2026-10-24T09:00:00Z", "Parser moved");
        var older = FakeAlta.Session("older", "p1", "work", "2026-01-01T10:00:00Z", "Earlier work");
        var alta = new FakeAlta().Answer("session list", child, parent, moved)
            .Answer("session list --state all --space work --id", child, parent, moved, older)
            .Answer("search", Hit("moved", "Parser"), Hit("older", "Earlier parser"));
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces("work"), new MobileLive()));

        var first = await search.SearchAsync("parser", null, default);
        CollectionAssert.AreEqual(new[] { "child", "moved" }, Ids(first["sessions"]));
        Assert.IsNull(first["sessions"]![0]!["parentTitle"], "A search cannot name a parent in a private space.");
        CollectionAssert.AreEqual(new[] { "moved", "older" }, first["messages"]!.AsArray().Select(static item => (string)item!["sessionId"]!).ToArray(),
            "An older conversation can be found even if it is outside the cached title catalogue.");

        moved["spaceId"] = "private";
        older["state"] = "archived";
        var second = await search.SearchAsync("parser", null, default);
        CollectionAssert.AreEqual(new[] { "child" }, Ids(second["sessions"]));
        Assert.IsEmpty(second["messages"]!.AsArray(), "A move or archive takes effect even when the title catalogue is still cached.");
        Assert.AreEqual(1, alta.CallsOf("session list").Count(static args => args[^1] == "5000"));
    }

    [TestMethod]
    public async Task Search_UsesCatalogueSpaceMembershipForSessionsWithNoRecordedSpace()
    {
        var legacy = FakeAlta.Session("legacy", "p1", "work", "2026-10-24T11:00:00Z", "Parser notes");
        legacy.Remove("spaceId");
        var alta = new FakeAlta().Answer("session list", legacy)
            .Answer("session list --state all --space personal --space friends")
            .Answer("search", Hit("legacy", "Parser"));
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces("personal", "friends"), new MobileLive()));
        var found = await search.SearchAsync("parser", null, default);
        Assert.IsEmpty(found["sessions"]!.AsArray());
        Assert.IsEmpty(found["messages"]!.AsArray());
        Assert.AreEqual(2, alta.CallsOf("session list --state all --space personal --space friends").Length);
    }

    [TestMethod]
    [DataRow("Read this. Attached file (notes.txt): C:\\sessions\\old.attachments\\notes.txt")]
    [DataRow("… C:\\sessions\\old.attachments\\notes.txt")]
    [DataRow("… /Users/demo/session/path/to the copied file …")]
    public async Task APreview_DoesNotDiscloseAPromptAttachmentPath(string preview)
    {
        var hit = Hit("old", preview);
        hit["role"] = "user";
        var alta = new FakeAlta().Answer("session list", FakeAlta.Session("old", "p1", "work", "2026-10-24T11:00:00Z", "Notes"))
            .Answer("search", hit);
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));

        var found = await search.SearchAsync("notes", null, default);
        Assert.AreEqual("", (string?)found["messages"]![0]!["snippet"]);
        Assert.AreEqual("assistant:answer", (string?)found["messages"]![0]!["contentId"], "The prompt can still be opened.");
    }

    [TestMethod]
    public async Task Search_SaysWhenSearchIsOff_AndStillFindsTitles()
    {
        var alta = new FakeAlta()
            .Answer("session list", FakeAlta.Session("a", "p1", "work", "2026-10-24T10:00:00Z", "Parser"))
            .Answer("search", new JsonObject { ["type"] = "alta.search.summary", ["count"] = 0, ["enabled"] = false });
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));

        var found = await search.SearchAsync("parser", null, default);

        Assert.IsTrue((bool)found["searchOff"]!);
        CollectionAssert.AreEqual(new[] { "a" }, Ids(found["sessions"]));

        alta.Answer("search", new JsonObject { ["type"] = "alta.search.summary", ["count"] = 0, ["enabled"] = true });
        Assert.IsFalse((bool)(await search.SearchAsync("parser", null, default))["searchOff"]!, "An index that is on and finds nothing is not off.");
        Assert.AreEqual(0, alta.CallsOf("search status").Length, "A query with no results does not run a separate status command.");
    }

    [TestMethod]
    public async Task Search_OnAHeadlessHostWithNoSearchCommand_StillFindsTitles()
    {
        var alta = new FakeAlta().Answer("session list", FakeAlta.Session("old", "p1", "work", "2026-10-24T11:00:00Z", "Parser notes"))
            .Answer("search", new JsonObject { ["type"] = "alta.error", ["code"] = "usage.invalid",
                ["message"] = "Unknown command or option `search`." });
        var search = new MobileSearch(alta, new MobileSessions(alta, new FakeSpaces(), new MobileLive()));
        var found = await search.SearchAsync("parser", null, default);
        Assert.IsTrue((bool)found["searchOff"]!);
        Assert.IsNull(found["error"]);
        CollectionAssert.AreEqual(new[] { "old" }, Ids(found["sessions"]));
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

        var searches = alta.Calls.Where(static call => call.Args[0] == "search").ToArray();
        Assert.IsTrue(searches.All(static call => call.Args[1] == "--stdin"));
        CollectionAssert.AreEqual(new[] { "reindex", "--kind doc", "show msg:a/b" }, searches.Select(static call => call.Stdin).ToArray(), "One character searches nothing.");
    }

    private static JsonObject Hit(string sessionId, string snippet) => new()
    {
        ["type"] = "alta.search.hit", ["kind"] = "message", ["sessionId"] = sessionId, ["ref"] = $"msg:{sessionId}/assistant:answer",
        ["title"] = "Title of the index", ["snippet"] = snippet,
        ["at"] = "2026-10-24T10:00:00Z", ["role"] = "assistant",
    };

    private static string[] Ids(JsonNode? sessions) => [.. sessions!.AsArray().Select(static item => (string)item!["id"]!)];
}
