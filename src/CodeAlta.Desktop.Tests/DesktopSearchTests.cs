using System.Text.Json;
using CodeAlta.Catalog.Bookmarks;
using CodeAlta.Catalog.Documentation;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Search;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Search;
using XenoAtom.CommandLine;

namespace CodeAlta.Desktop.Tests;

/// <summary>The search of the window over a running host: what it indexes, and what <c>alta search</c> finds of it.</summary>
[TestClass]
public sealed class DesktopSearchTests
{
    private static readonly AltaCallerIdentity Mcp = new() { Kind = "mcp" };

    [TestMethod]
    public async Task ThePromptAndTheFinalAnswer_TheGuide_ThePlansAndTheTools_AreFound()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var plans = Directory.CreateDirectory(Path.Combine(project, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(plans, "2026-10-17-pelican.md"), "---\ntitle: Pelican migration\n---\n\n# Pelican migration\n\nMove the pelican service to the new cluster.\n");
        var guide = Directory.CreateDirectory(Path.Combine(temp.Path, "guide")).FullName;
        File.WriteAllText(Path.Combine(guide, "readme.md"), "---\ntitle: CodeAlta\n---\n\n# CodeAlta\n\nThe guide.\n");
        File.WriteAllText(Path.Combine(guide, "worktrees.md"), "---\ntitle: Worktrees\n---\n\n# Worktrees\n\nA checkout per session.\n\n## Cleanup\n\nA merged branch loses its worktree.\n");
        var provider = new DesktopUiToolsTests.ScriptedProvider();
        var relay = new DesktopSearchRelay();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay)],
            ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
        }, CancellationToken.None);
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), new ShippedDocumentation(guide),
            temp.Path, [], () => [("take_snapshot", "Takes a snapshot of the elements of the page.")], null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });
        var commands = DesktopAltaTools.Attach(host, new AltaReminderService(new AltaServiceCollection()), search: search);
        search.AttachCommands(commands);

        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Flaky tests");
        provider.Script(DesktopUiToolsTests.Say("The retry test waits for the port before it connects."));
        await DesktopUiToolsTests.SendAsync(host, session, "Why does the retry test fail on macOS?");

        // The plugin signals the prompt and the end of the turn: both are found within moments, without a pass. The prompt
        // is indexed first, so the search waits for the answer rather than taking the first hit.
        var message = await FirstHitAsync(commands, ["search", "retry", "port", "--kind", "message"],
            static hit => hit.TryGetProperty("role", out var role) && role.GetString() == "assistant");
        Assert.AreEqual("message", message.GetProperty("kind").GetString());
        StringAssert.StartsWith(message.GetProperty("ref").GetString(), $"msg:{session.SessionId}/");

        // The plugin API reference is documentation too, indexed before the guide: its types name branches.
        var doc = await FirstHitAsync(commands, ["search", "merged", "branch", "--kind", "doc"],
            static hit => !hit.GetProperty("ref").GetString()!.StartsWith("doc:api/", StringComparison.Ordinal));
        Assert.AreEqual("doc:worktrees.md#cleanup", doc.GetProperty("ref").GetString());
        Assert.AreEqual("Worktrees › Cleanup", doc.GetProperty("title").GetString());

        var plan = await FirstHitAsync(commands, ["search", "pelican", "--kind", "plan"]);
        Assert.AreEqual("alta plan show 2026-10-17-pelican", plan.GetProperty("next").GetString());

        var tool = await FirstHitAsync(commands, ["search", "read", "file", "--kind", "tool"]);
        Assert.AreEqual("tool:builtin/read_file", tool.GetProperty("ref").GetString());
        var window = await FirstHitAsync(commands, ["search", "snapshot", "elements", "--kind", "tool"]);
        Assert.AreEqual("alta ui activate", window.GetProperty("next").GetString());
        // The alta commands are indexed from their help.
        var alta = await FirstHitAsync(commands, ["search", "reminder", "create", "--kind", "tool"]);
        StringAssert.StartsWith(alta.GetProperty("ref").GetString(), "alta:reminder");

        // The window asks the same index, in the space it shows, and is led to the message in its journal.
        var rpc = new LocalSearchService(search, async (space, token) => await host.RuntimeService.GetSpaceFilterAsync(space, null, token),
            (_, _) => Task.FromResult<IReadOnlySet<string>?>(null), new SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()), "epoch");
        Assert.AreEqual("stale_epoch", (await rpc.QueryAsync(new("other", "retry", null, null, null, 10, false, null, null), default)).Status);
        var found = await rpc.QueryAsync(new("epoch", "retry port", ["message"], null, null, 10, false, null, null), default);
        Assert.AreEqual("ok", found.Status);
        var answer = found.Hits.First(static hit => hit.Role == "assistant");
        Assert.AreEqual("retry", answer.Snippet.Substring(answer.Marks[0].Start, answer.Marks[0].Length));
        // Newest first orders the messages by date; any other word, or none, is by relevance.
        var newest = await rpc.QueryAsync(new("epoch", "retry port", ["message"], null, null, 10, false, null, "newest"), default);
        Assert.AreEqual(found.Hits.Count, newest.Hits.Count);
        Assert.IsTrue(newest.Hits.Zip(newest.Hits.Skip(1), static (first, second) => first.At >= second.At).All(static ordered => ordered));
        var located = await rpc.LocateAsync(new("epoch", answer.Ref), default);
        Assert.AreEqual(("ok", session.SessionId), (located.Status, located.SessionId));
        Assert.IsNotNull(located.Offset);
        Assert.AreEqual("not_found", (await rpc.LocateAsync(new("epoch", "msg:none/none"), default)).Status);

        // The Search canvas: what the space sees, how the sources are read, and the items of a kind without a query.
        var overview = await rpc.OverviewAsync(new("epoch", null), default);
        Assert.AreEqual("ok", overview.Status);
        Assert.IsGreaterThanOrEqualTo(2, overview.Items.GetValueOrDefault("message"));
        Assert.AreEqual((1, true, true), (overview.Sessions, overview.Recent >= 2, overview.Kilobytes > 0));
        Assert.IsTrue(overview.Days.Sum(static day => day.Turns) >= 1);
        Assert.IsTrue(overview.Sources.Any(static source => source.Family == "journal" && source.LastCheck is not null), "the journals are a family of sources");
        Assert.IsTrue(overview.Sources.Any(static source => source.Family == "docs"));
        Assert.AreEqual("stale_epoch", (await rpc.OverviewAsync(new("other", null), default)).Status);
        var listed = await rpc.BrowseAsync(new("epoch", "plan", null, null, 10), default);
        Assert.AreEqual(("ok", "Pelican migration"), (listed.Status, listed.Hits.Single().Title));
        StringAssert.Contains(listed.Hits[0].Snippet, "pelican service");
        Assert.AreEqual(new DateTimeOffset(2026, 10, 17, 0, 0, 0, TimeSpan.Zero), listed.Hits[0].At, "a plan is dated by the day in its name, not by the write time of its file");
        Assert.AreEqual("invalid_request", (await rpc.BrowseAsync(new("epoch", "nothing", null, null, 10), default)).Status);
        StringAssert.Contains(DesktopSearchPlugin.Describe(relay.Search), "alta search status");
        Assert.AreSame(search, relay.Search);

        // The commands of the window are found once the page gave them.
        Assert.AreEqual("ok", rpc.RegisterCommands(new("epoch", [new("palette", "Search everything", "Navigation", "Opens the search window.", "find", "Ctrl+P")])).Status);
        await UntilAsync(async () => (await rpc.QueryAsync(new("epoch", "search everything", ["command"], null, null, 5, false, null, null), default)).Hits.Any(static hit => hit.Ref == "command:palette"));
        // The word being typed matches the start of a word.
        await UntilAsync(async () => (await rpc.QueryAsync(new("epoch", "every", ["command"], null, null, 5, true, null, null), default)).Hits.Count == 1);

        // A project kept out of search loses its messages and its plans, and gets them back when it is let in again.
        Assert.AreEqual("ok", rpc.SetExcluded(new("epoch", "project", host.CurrentProject.Id, true)).Status);
        await UntilAsync(async () => (await rpc.QueryAsync(new("epoch", "retry", null, null, null, 10, false, null, null), default)).Hits.All(static hit => hit.Kind is not ("message" or "plan")));
        // Results leave out an excluded project at once; the pass that follows removes its items from the index.
        await UntilAsync(async () => (await search.Store.CountAsync()).Items.GetValueOrDefault(SearchKind.Plan) == 0);
        Assert.AreEqual("ok", rpc.SetExcluded(new("epoch", "project", host.CurrentProject.Id, false)).Status);
        await UntilAsync(async () => (await rpc.QueryAsync(new("epoch", "retry port", ["message"], null, null, 10, false, null, null), default)).Hits.Count > 0);

        // A deleted session takes its messages with it.
        Assert.AreEqual("ok", await host.Commands.DeleteCatalogSessionAsync(session.SessionId, host.CurrentProject.Id, project, session.Title));
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        while ((await search.Store.CountAsync(timeout.Token)).Items.GetValueOrDefault(SearchKind.Message) > 0) await Task.Delay(20, timeout.Token);
    }

    [TestMethod]
    public async Task APlanThatIsALink_IsNotIndexed_SinceSearchWouldGiveTheFileItNamesBackToTheProject()
    {
        using var temp = new TempFolder();
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var plans = Directory.CreateDirectory(Path.Combine(project, ".alta", "plans")).FullName;
        var secret = Path.Combine(temp.Path, "secret.txt");
        File.WriteAllText(secret, "a key of the user");
        File.WriteAllText(Path.Combine(plans, "2026-10-26-real.md"), "# A real plan\n");
        try
        {
            // A sandboxed session writes the plans of its project: a link there names a file outside it.
            File.CreateSymbolicLink(Path.Combine(plans, "2026-10-26-leak.md"), secret);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This computer does not let the test make links.");
        }

        var read = await DesktopSearchSources.PlansOf(new SearchProjectInfo("p1", "Project", project, false)).ReadAsync(null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "plan:p1/2026-10-26-real" }, read!.Documents.Select(static document => document.Ref).ToArray());
    }

    [TestMethod]
    public async Task McpSearch_IndexesOnlyToolsVisibleToTheModel()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, ".alta")).FullName;
        File.WriteAllText(Path.Combine(global, "mcp.json"), """{"mcpServers":{"docs":{"command":"docs-server"}}}""");
        var definition = new McpConfigCache().Discover(null, new McpHome(temp.Path, null)).EffectiveServers.Single().Definition;
        static McpRuntimeTool Tool(string name, IReadOnlyList<string>? visibility) => new()
        {
            Server = "docs", Name = name, Alias = $"mcp__docs__{name}", Visibility = visibility,
            InputSchema = JsonElement.Parse("""{"type":"object"}"""),
        };
        new McpToolListCache(McpToolListCache.FolderOf(temp.Path)).Write(definition,
            [Tool("hidden", ["app"]), Tool("model", ["model"]), Tool("both", ["model", "app"]), Tool("default", null)]);
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName, IsHeadless = true,
        }, CancellationToken.None);
        var sources = new DesktopSearchSources(host, new DesktopSearchHost(host), null, temp.Path, [], null);

        var read = await sources.List().Single(static source => source.Key == "mcp").ReadAsync(null, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "mcp:docs", "mcp:docs/model", "mcp:docs/both", "mcp:docs/default" },
            read!.Documents.Select(static document => document.Ref).ToArray());
    }

    [TestMethod]
    public async Task SearchByMeaning_IsOfferedOnTheLandingCard_OnceThereIsEnoughToSearch_PutOff_AndItsDialogIsAskedOfTheWindow()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var provider = new DesktopUiToolsTests.ScriptedProvider();
        var relay = new DesktopSearchRelay();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay)],
            ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
        }, CancellationToken.None);
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), null, temp.Path, [], null, null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });
        var today = DateOnly.FromDateTime(DateTime.Now);
        // Without search by meaning in the window (no runtime for it), nothing is offered.
        Assert.IsFalse(await search.IsMeaningOfferedAsync(today));
        Assert.IsFalse(search.RequestMeaningDialog(), "no window listens");

        var engine = CodeAlta.Desktop.Speech.SpeechModelCatalog.FindEngine(CodeAlta.Desktop.Speech.SpeechModelCatalog.CurrentRuntimeIdentifier())!;
        var installer = new CodeAlta.Desktop.Search.Embedding.EmbeddingInstaller(Path.Combine(temp.Path, "models"),
            new CodeAlta.Desktop.Speech.SherpaRuntime(Path.Combine(temp.Path, "runtime"), Path.Combine(temp.Path, "speech"), engine, handler: null), handler: null);
        search.AttachMeaning(new DesktopSearchMeaning(search.Host, search.Indexer, installer, new StoreMeaningVectors(search.Store, null),
            load => throw new InvalidOperationException("search by meaning is off"), null));

        // One session with one turn: not enough to search by meaning at first (ten sessions, or three days since the first turn).
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Flaky tests");
        provider.Script(DesktopUiToolsTests.Say("The retry test waits for the port before it connects."));
        await DesktopUiToolsTests.SendAsync(host, session, "Why does the retry test fail on macOS?");
        using (var timeout = new CancellationTokenSource(TestTime.Seconds(20)))
        {
            // A journal can be visible in the store while the card still reports the first pass in progress.
            while (!search.Indexer.Status.Ready || (await search.Store.CountAsync(timeout.Token)).Days.Count == 0) await Task.Delay(20, timeout.Token);
        }

        // The card is always there; search by meaning is never offered at the first start: the card says what the index holds.
        var first = await DesktopSearchPlugin.LandingCardAsync(search, today, default);
        Assert.IsNotNull(first, "the card is always there");
        StringAssert.Contains(first.Html, "Find past conversations");
        Assert.IsFalse(first.Html.Contains("Search your work by meaning", StringComparison.Ordinal), "never offered at the first start");
        Assert.AreEqual(("Open Search", true), (first.Actions.Single().Label, first.Actions.Single().Primary));
        Assert.AreEqual("offer", DesktopSearchPlugin.CardKey(search, today), "the card is asked again as the days pass");
        var later = today.AddDays(3);
        var card = await DesktopSearchPlugin.LandingCardAsync(search, later, default);
        Assert.IsNotNull(card);
        StringAssert.Contains(card.Html, "Search your work by meaning");
        Assert.AreEqual(("Learn more", "search_meaning", true), (card.Actions[0].Label, card.Actions[0].Command, card.Actions[0].Primary));
        Assert.AreEqual(("Not now", "search_meaning_later"), (card.Actions[1].Label, card.Actions[1].Command));

        // "Learn more" asks the window, which hears it with the next event of `localSearch.watch`.
        var rpc = new LocalSearchService(search, async (space, token) => await host.RuntimeService.GetSpaceFilterAsync(space, null, token),
            (_, _) => Task.FromResult<IReadOnlySet<string>?>(null), new SessionJournalBookmarks(host.SessionViewCatalog.JournalStore.CreateSessionStore()), "epoch");
        using var watching = new CancellationTokenSource(TestTime.Seconds(20));
        await using var events = rpc.WatchAsync(new("epoch"), watching.Token).GetAsyncEnumerator(watching.Token);
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.IsNull(events.Current.Open);
        Assert.IsTrue(search.RequestMeaningDialog());
        do Assert.IsTrue(await events.MoveNextAsync()); while (events.Current.Open is null);
        Assert.AreEqual("meaning", events.Current.Open);
        Assert.IsFalse((await rpc.StatusAsync(new("epoch"), default)).Semantic!.Offer, "the window offers it no sooner than the card");

        // "Not now" puts it off for 30 days: the card says what the index holds, and the status offers nothing, until then.
        search.AnswerMeaningOffer("later", later);
        var put = await DesktopSearchPlugin.LandingCardAsync(search, later.AddDays(29), default);
        Assert.IsNotNull(put, "the card stays");
        Assert.IsFalse(put.Html.Contains("Search your work by meaning", StringComparison.Ordinal));
        StringAssert.StartsWith(DesktopSearchPlugin.CardKey(search, later.AddDays(29)), "ready:");
        StringContains(await DesktopSearchPlugin.LandingCardAsync(search, later.AddDays(30), default), "Search your work by meaning");
        Assert.ThrowsExactly<ArgumentException>(() => search.AnswerMeaningOffer("maybe", later));
    }

    private static void StringContains(CodeAlta.Plugins.Abstractions.PluginLandingCard? card, string text)
    {
        Assert.IsNotNull(card);
        StringAssert.Contains(card.Html, text);
    }

    [TestMethod]
    public void SearchByMeaning_IsWorthOffering_WithTenSessions_OrThreeDaysAfterTheFirstTurn()
    {
        var today = new DateOnly(2026, 10, 17);
        SearchIndexCounts Counts(long sessions, params DateOnly[] days) => new()
        {
            Items = new Dictionary<SearchKind, long>(), Projects = new Dictionary<string, long>(), Sessions = sessions, Days = [.. days.Select(static day => (day, 1L))],
        };
        Assert.IsFalse(DesktopSearch.IsMeaningWorthOffering(Counts(0), today));
        Assert.IsFalse(DesktopSearch.IsMeaningWorthOffering(Counts(9, today.AddDays(-2), today), today));
        Assert.IsTrue(DesktopSearch.IsMeaningWorthOffering(Counts(10), today));
        Assert.IsTrue(DesktopSearch.IsMeaningWorthOffering(Counts(1, today, today.AddDays(-3)), today));
    }

    [TestMethod]
    public async Task TheBodyOfASkill_IsReadAgain_OnlyWhenItsFileChanges()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var skill = Directory.CreateDirectory(Path.Combine(global, "skills", "crossing")).FullName;
        var file = Path.Combine(skill, "SKILL.md");
        File.WriteAllText(file, "---\nname: crossing\ndescription: Helps with roads.\n---\n# Crossing\n\nLook for the zebra stripes.\n");
        var relay = new DesktopSearchRelay();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay)],
        }, CancellationToken.None);
        // The project is one of the catalog, as one opened in the window is: the index reads the skills of its folders.
        var projectId = (await host.ProjectCatalog.UpsertFromPathAsync(project)).Id;
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), null, temp.Path, [], null, null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });
        async Task<int> FoundAsync(string word, string? inProject = null)
            => (await search.Service.SearchAsync(new SearchRequest(word, new SearchScope
                { Kinds = new HashSet<SearchKind> { SearchKind.Skill }, Projects = inProject is null ? null : new HashSet<string> { inProject } }) { Mode = SearchMode.Keyword })).Hits.Count;

        await UntilAsync(async () => await FoundAsync("zebra") == 1);
        // A skill of the project with the name of a skill of the user is an item of its own, read with the roots of the project
        // alone; a query sees it when its scope has the project.
        var local = Directory.CreateDirectory(Path.Combine(project, ".alta", "skills", "crossing")).FullName;
        File.WriteAllText(Path.Combine(local, "SKILL.md"), "---\nname: crossing\ndescription: The crossing of the project.\n---\n# Crossing\n\nMind the pelican.\n");
        search.Indexer.SignalPass();
        await UntilAsync(async () => await FoundAsync("pelican", projectId) == 1);
        var both = await search.Service.SearchAsync(new SearchRequest("crossing", new SearchScope
            { Kinds = new HashSet<SearchKind> { SearchKind.Skill }, Projects = new HashSet<string> { projectId } }) { Mode = SearchMode.Keyword });
        CollectionAssert.AreEquivalent(new[] { "skill:user/crossing", $"skill:{projectId}/crossing" }, both.Hits.Select(static hit => hit.Ref).ToArray());
        // A pass that finds the file as it was keeps its body; an edit is read again.
        search.Indexer.SignalPass();
        File.WriteAllText(file, "---\nname: crossing\ndescription: Helps with roads.\n---\n# Crossing\n\nWatch the giraffe cross.\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1)); // not a limit
        search.Indexer.SignalPass();
        await UntilAsync(async () => await FoundAsync("giraffe") == 1);
        Assert.AreEqual(0, await FoundAsync("zebra"));
    }

    [TestMethod]
    public async Task TheBodyOfALinkedSkill_IsReadAgain_WhenTheFileItLeadsToChanges()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var skill = Directory.CreateDirectory(Path.Combine(global, "skills", "crossing")).FullName;
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName, "SKILL.md");
        File.WriteAllText(target, "---\nname: crossing\ndescription: Helps with roads.\n---\n# Crossing\n\nLook for the zebra stripes.\n");
        // ERROR_PRIVILEGE_NOT_HELD: Windows without Developer Mode or elevation cannot create symbolic links.
        try { File.CreateSymbolicLink(Path.Combine(skill, "SKILL.md"), target); }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070522))
        { Assert.Inconclusive("Creating a symbolic link requires platform permission."); }
        var relay = new DesktopSearchRelay();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay)],
        }, CancellationToken.None);
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), null, temp.Path, [], null, null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });
        async Task<int> FoundAsync(string word)
            => (await search.Service.SearchAsync(new SearchRequest(word, new SearchScope { Kinds = new HashSet<SearchKind> { SearchKind.Skill } }) { Mode = SearchMode.Keyword })).Hits.Count;

        await UntilAsync(async () => await FoundAsync("zebra") == 1);
        // The link stays as it was: the length and the time of the file it leads to tell the edit.
        File.WriteAllText(target, "---\nname: crossing\ndescription: Helps with roads.\n---\n# Crossing\n\nWatch the giraffe cross.\n");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(1)); // not a limit
        search.Indexer.SignalPass();
        await UntilAsync(async () => await FoundAsync("giraffe") == 1);
        Assert.AreEqual(0, await FoundAsync("zebra"));
    }

    [TestMethod]
    public async Task Search_IndexesPlansInCustomPlansFolder_WithFileInExtra_AndRefreshesOnConfigChange()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var customDir = Directory.CreateDirectory(Path.Combine(project, "docs", "plans")).FullName;
        var defaultDir = Directory.CreateDirectory(Path.Combine(project, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(defaultDir, "2026-12-10-default.md"), "---\ntitle: Default Albatross\n---\nDefault albatross plan.\n");
        File.WriteAllText(Path.Combine(customDir, "2026-12-10-custom.md"), "---\ntitle: Custom Flamingo\n---\nCustom flamingo plan.\n");

        var relay = new DesktopSearchRelay();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay)],
        }, CancellationToken.None);
        var projectId = (await host.ProjectCatalog.UpsertFromPathAsync(project)).Id;
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), null, temp.Path, [], null, null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });

        async Task<SearchResponse> QueryPlansAsync(string word)
            => await search.Service.SearchAsync(new SearchRequest(word, new SearchScope
            {
                Kinds = new HashSet<SearchKind> { SearchKind.Plan },
                Projects = new HashSet<string> { projectId },
            }) { Mode = SearchMode.Keyword });

        // Initially default folder is indexed.
        await UntilAsync(async () => (await QueryPlansAsync("albatross")).Hits.Count == 1);
        Assert.AreEqual(0, (await QueryPlansAsync("flamingo")).Hits.Count);
        var defaultHit = (await QueryPlansAsync("albatross")).Hits.Single();
        StringAssert.Contains(defaultHit.Extra!, "\"file\":\".alta/plans/2026-12-10-default.md\"");

        // Configure project plans_folder = "docs/plans" and refresh index.
        var configStore = new CodeAlta.Catalog.CodeAltaConfigStore(host.CatalogOptions);
        configStore.SaveProjectPlansFolder(project, "docs/plans");
        search.Indexer.SignalPass();

        await UntilAsync(async () => (await QueryPlansAsync("flamingo")).Hits.Count == 1);
        await UntilAsync(async () => (await QueryPlansAsync("albatross")).Hits.Count == 0);
        var customHit = (await QueryPlansAsync("flamingo")).Hits.Single();
        StringAssert.Contains(customHit.Extra!, "\"file\":\"docs/plans/2026-12-10-custom.md\"");
    }

    [TestMethod]
    public async Task PluginAltaCommands_AreIndexedWithPluginTag_VisibleToUnsandboxedSearch_AndHiddenFromSandboxedSearch()
    {
        using var temp = new TempFolder();
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var relay = new DesktopSearchRelay();
        var quasarPlugin = new BuiltInPluginDefinition
        {
            Id = "quasar",
            DisplayName = "Quasar",
            Description = "Quasar telemetry plugin.",
            Factory = static () => new QuasarCommandPlugin(),
        };
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, AutoApproveOwnedPermissions = true, OwnedCommandReceiptCapacity = 32,
            PluginBuiltIns = [DesktopSearchPlugin.Definition(relay), quasarPlugin],
        }, CancellationToken.None);
        await using var search = DesktopSearch.Start(host, relay, DesktopPlugins.CreateJournalCatalog(host.CatalogOptions), null, temp.Path, [], null, null,
            new SearchIndexerOptions { StartDelay = TimeSpan.Zero, QuietStart = TimeSpan.Zero, FileQuiet = TimeSpan.FromMilliseconds(10) });
        var commands = DesktopAltaTools.Attach(host, new AltaReminderService(new AltaServiceCollection()), search: search);
        search.AttachCommands(commands);

        var toolsRead = await search.Sources.List().Single(static source => source.Key == "tools").ReadAsync(null, CancellationToken.None);
        var quasarDoc = toolsRead!.Documents.SingleOrDefault(static doc => doc.Ref == "alta:quasar");
        Assert.IsNotNull(quasarDoc, "Plugin-contributed alta commands must be indexed by DesktopSearchSources.");
        StringAssert.Contains(quasarDoc.Extra!, "\"plugin\":\"quasar\"");

        // Unsandboxed callers (including Desktop MCP clients) can find the indexed plugin alta command.
        var hit = await FirstHitAsync(commands, ["search", "quasar telemetry", "--kind", "tool"],
            static record => record.GetProperty("ref").GetString() == "alta:quasar");
        Assert.AreEqual("alta:quasar", hit.GetProperty("ref").GetString());

        // Sandboxed callers do not see plugin-tagged alta commands in search results.
        var sandboxedServices = new AltaServiceCollection()
            .Add(host.CatalogOptions)
            .Add(host.ProjectCatalog)
            .Add(search.Service)
            .Add(new AltaSandboxedSessions((_, _) => Task.FromResult<AltaSessionSandbox?>(new("strict", []))));
        var sandboxedDispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), sandboxedServices);
        var sandboxedResult = await sandboxedDispatcher.InvokeAsync(["search", "quasar telemetry", "--kind", "tool"],
            caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "boxed" });
        Assert.AreEqual(AltaExitCodes.Success, sandboxedResult.ExitCode, sandboxedResult.Stdout + sandboxedResult.Stderr);
        Assert.DoesNotContain("alta:quasar", sandboxedResult.Stdout);
    }

    private sealed class QuasarCommandPlugin : PluginBase
    {
        public override IEnumerable<PluginAltaCommandContribution> GetAltaCommands()
        {
            yield return new PluginAltaCommandContribution
            {
                Path = "quasar",
                Description = "Inspect quasar telemetry readings.",
                CreateCommandNode = _ =>
                {
                    var command = new XenoAtom.CommandLine.Command("quasar", "Inspect quasar telemetry readings.") { new CommandUsage(), new HelpOption() };
                    command.Add((_, _) => ValueTask.FromResult(AltaExitCodes.Success));
                    return command;
                },
            };
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    private static Task<JsonElement> FirstHitAsync(AltaCommandDispatcher commands, string[] args)
        => FirstHitAsync(commands, args, static _ => true);

    private static async Task<JsonElement> FirstHitAsync(AltaCommandDispatcher commands, string[] args, Func<JsonElement, bool> accept)
    {
        using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
        while (true)
        {
            var result = await commands.InvokeAsync(args, caller: Mcp, cancellationToken: timeout.Token);
            Assert.AreEqual(AltaExitCodes.Success, result.ExitCode, result.Stdout + result.Stderr);
            foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                var record = JsonDocument.Parse(line).RootElement;
                if (record.GetProperty("type").GetString() == "alta.search.hit" && accept(record)) return record;
            }

            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-search-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
