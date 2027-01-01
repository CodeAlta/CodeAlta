using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Settings;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop.Tests;

/// <summary>Tests of the registry of the settings: the catalog, the bindings of the host, the settings the page keeps, and who may change what.</summary>
[TestClass]
public sealed class DesktopSettingsTests
{
    private static readonly AltaSettingOrigin Agent = new(AltaSettingOrigins.Agent, "session-1", null);

    [TestMethod]
    public void OtherTools_FolderBindingCanOverrideAndClearTheEnvironment()
    {
        using var fixture = Fixture.Create();
        var home = Path.GetDirectoryName(fixture.ConfigPath)!;
        var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = home, OtherToolEnvironment = new("~/account", null) });
        var service = new SettingsService(fixture.Settings, "host") { ResolveOtherTools = () => config.LoadOtherTools(home) };
        SettingsToolFolder Claude() => service.OtherTools(new("host")).Folders.Single(folder => folder.Id == "claude");
        Assert.AreEqual("Variable", Claude().Origin);
        var binding = fixture.Bindings["other_tools.claude.folder"];
        binding.Write!(SettingValues.Of("~/custom"));
        Assert.AreEqual("Setting", Claude().Origin);
        Assert.AreEqual(Path.Combine(home, "custom"), Claude().Folder);
        Assert.IsFalse(Claude().Exists);
        binding.Write!(SettingValues.Of("relative"));
        Assert.IsNotNull(Claude().Error);
        binding.Write!(SettingValues.Of(""));
        Assert.AreEqual("Variable", Claude().Origin);
        Assert.IsNull(config.LoadGlobal().OtherTools?.Claude?.Folder);
    }

    [TestMethod]
    public void OtherTools_MigratesTheLegacySwitch_AndKeepsTheExplicitChoice()
    {
        foreach (var explicitChoice in new[] { false, true })
        {
            using var fixture = Fixture.Create("[instructions]\ninclude_claude_user_file = false\n"
                + (explicitChoice ? "[other_tools.claude]\ninstructions = true\n" : ""));
            var binding = fixture.Bindings["other_tools.claude.instructions"];
            Assert.AreEqual(explicitChoice, binding.Read().GetBoolean());
            fixture.Bindings["other_tools.copilot.mcp"].Write!(SettingValues.Of(false));
            Assert.AreEqual(explicitChoice, binding.Read().GetBoolean());
            var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(fixture.ConfigPath)! });
            Assert.AreEqual(explicitChoice, store.LoadGlobal().OtherTools!.Claude!.Instructions);
            Assert.AreEqual(explicitChoice, store.LoadGlobalInstructionSettings().IncludeClaudeUserFile);
            Assert.IsFalse(store.LoadGlobal().OtherTools!.Copilot!.Mcp);
            Assert.IsFalse(File.ReadAllText(fixture.ConfigPath).Contains("include_claude_user_file", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Catalog_IsEmbedded_WithUniqueIds_OnKnownPages()
    {
        var catalog = DesktopSettingsCatalog.Load();
        Assert.IsTrue(catalog.Settings.Count > 50);
        Assert.AreEqual(catalog.Settings.Count, catalog.Settings.Select(static setting => setting.Id).Distinct(StringComparer.Ordinal).Count());
        foreach (var setting in catalog.Settings)
        {
            Assert.IsTrue(catalog.Pages.ContainsKey(setting.Page), $"{setting.Id} is on {setting.Page}");
            Assert.IsTrue(setting.Agents is AltaSettingAccess.ReadWrite or AltaSettingAccess.Read, setting.Id);
        }

        var adaptive = catalog.Find("spaces.adaptive")!;
        Assert.AreEqual(("spaces", AltaSettingKinds.Complex, AltaSettingAccess.Read, false),
            (adaptive.Page, adaptive.Kind, adaptive.Agents, adaptive.Writable));
        Assert.AreEqual("Agent & models › Sessions", catalog.Find("sessions.title")!.PagePath);
    }

    [TestMethod]
    public void MobileOwnAddress_IsDiscoverableOnItsSettingsPageWithoutExposingItsValue()
    {
        var settings = DesktopPluginSettings.BuiltInCanvasSettings("builtin:mobile", "mobile", "Mobile").ToArray();
        var own = settings.Single(static setting => setting.Id == "plugins.mobile.own_address");
        Assert.AreEqual(("Your HTTPS address", "plugin/builtin:mobile/mobile-settings", "Connection", AltaSettingKinds.Complex),
            (own.Label, own.Page, own.Section, own.Kind));
        Assert.AreEqual(AltaSettingAccess.Read, own.Agents);
        Assert.IsFalse(own.Writable);
        Assert.IsNull(own.Default);
        CollectionAssert.Contains(own.Keywords.ToArray(), "reverse proxy");
    }

    [TestMethod]
    public void EverySettingTheHostKeeps_HasABinding_AndEveryBindingASetting()
    {
        using var fixture = Fixture.Create();
        var hostKept = fixture.Catalog.Settings.Where(static setting => setting.Owner == "host" && setting.Kind != AltaSettingKinds.Collection).ToArray();
        foreach (var setting in hostKept.Where(static setting => setting.Kind != AltaSettingKinds.Complex))
            Assert.IsTrue(fixture.Bindings.ContainsKey(setting.Id), $"{setting.Id} has no binding");
        foreach (var id in fixture.Bindings.Keys)
            Assert.IsTrue(hostKept.Any(setting => setting.Id == id), $"the binding {id} has no setting the host keeps");
        // A binding that writes is for a setting that is written outside its page.
        foreach (var setting in hostKept.Where(setting => fixture.Bindings.TryGetValue(setting.Id, out var binding) && binding.Write is not null))
            Assert.IsTrue(setting.Writable, $"{setting.Id} is written by its binding, yet changed on its page alone");
    }

    [TestMethod]
    public void OnAnEmptyProfile_EachBindingReadsTheDefaultOfTheCatalog()
    {
        using var fixture = Fixture.Create();
        var checkedCount = 0;
        foreach (var setting in fixture.Catalog.Settings)
        {
            if (setting.Default is not { } expected || !fixture.Bindings.TryGetValue(setting.Id, out var binding)) continue;
            if (binding.Available is { } available && !available()) continue;
            var value = binding.Read();
            Assert.IsTrue(JsonElement.DeepEquals(expected, value), $"{setting.Id}: the catalog says {expected.GetRawText()}, the store reads {value.GetRawText()}");
            checkedCount++;
        }

        Assert.IsTrue(checkedCount > 25, $"only {checkedCount} defaults were checked");
    }

    [TestMethod]
    public async Task Set_WritesTheConfiguration_KeepsWhatItDoesNotModel_AndReadsBack()
    {
        // The save of the page: a typed save keeps the keys it does not model and the comments at the end of a line.
        using var fixture = Fixture.Create("[sessions]\nprompt_suggestions = false # mine\n\n[custom]\nkeep = 1\n");
        var write = await fixture.Settings.SetAsync("sessions.title", Value("\"first_prompt\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, write.Status, write.Message);
        Assert.AreEqual("model", write.Previous!.Value.GetString());
        var text = File.ReadAllText(fixture.ConfigPath);
        StringAssert.Contains(text, "# mine");
        StringAssert.Contains(text, "keep = 1");
        StringAssert.Contains(text, "title = \"first_prompt\"");
        var read = await fixture.Settings.GetAsync("sessions.title", null, CancellationToken.None);
        Assert.AreEqual(("first_prompt", "user"), (read.Value!.Value.GetString(), read.Source));

        var reset = await fixture.Settings.SetAsync("sessions.title", null, null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, reset.Status, reset.Message);
        Assert.AreEqual("default", (await fixture.Settings.GetAsync("sessions.title", null, CancellationToken.None)).Source);
    }

    [TestMethod]
    public async Task PlansFolder_Setting_ReadsWritesValidatesAndResets()
    {
        using var fixture = Fixture.Create();
        var initial = await fixture.Settings.GetAsync("work_items.plans_folder", null, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, ".alta/plans", "default"), (initial.Status, initial.Value!.Value.GetString(), initial.Source));

        var invalid = await fixture.Settings.SetAsync("work_items.plans_folder", Value("\"../escape\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, invalid.Status);
        var protectedAlta = await fixture.Settings.SetAsync("work_items.plans_folder", Value("\".alta/skills\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, protectedAlta.Status);

        var written = await fixture.Settings.SetAsync("work_items.plans_folder", Value("\"docs/plans/\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, "docs/plans"), (written.Status, written.Value!.Value.GetString()));
        var after = await fixture.Settings.GetAsync("work_items.plans_folder", null, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, "docs/plans", "user"), (after.Status, after.Value!.Value.GetString(), after.Source));

        var reset = await fixture.Settings.SetAsync("work_items.plans_folder", null, null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, ".alta/plans"), (reset.Status, reset.Value!.Value.GetString()));
    }

    [TestMethod]
    public async Task Set_KeepsTheCommentsOfTheUser_OnLinesOfTheirOwn()
    {
        using var fixture = Fixture.Create("""
            # My CodeAlta configuration
            # kept by hand

            # How sessions behave
            [sessions]
            # The title of a new session
            title = "model"
            prompt_suggestions = true # suggest

            # Fallback when a provider is out of quota
            [models.fallback]
            # resume once the quota resets
            resume = true

            # Things I keep
            [custom]
            keep = 1
            # the end
            """);
        foreach (var (id, value) in new[] { ("sessions.prompt_suggestions", "false"), ("models.fallback.resume", "false"), ("sessions.title", "\"first_prompt\"") })
        {
            var write = await fixture.Settings.SetAsync(id, Value(value), null, AltaSettingOrigin.Window, CancellationToken.None);
            Assert.AreEqual(AltaSettingStatus.Ok, write.Status, $"{id}: {write.Message}");
        }

        var text = File.ReadAllText(fixture.ConfigPath);
        foreach (var comment in new[] { "# My CodeAlta configuration", "# kept by hand", "# How sessions behave", "# The title of a new session", "# suggest",
            "# Fallback when a provider is out of quota", "# resume once the quota resets", "# Things I keep", "# the end" })
            StringAssert.Contains(text, comment, $"the comment is kept:\n{text}");
        StringAssert.Contains(text, "keep = 1");
        // The values are the ones set; a value back to its default (resume is off by default) leaves the file, not its comment.
        foreach (var (id, value) in new[] { ("sessions.prompt_suggestions", "false"), ("models.fallback.resume", "false"), ("sessions.title", "\"first_prompt\"") })
            Assert.AreEqual(value, (await fixture.Settings.GetAsync(id, null, CancellationToken.None)).Value!.Value.GetRawText(), id);
    }
    [TestMethod]
    public async Task Values_AreCheckedAgainstTheirSetting()
    {
        using var fixture = Fixture.Create();
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("sessions.title", Value("\"sometimes\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("models.fallback.max_resumes", Value("500"), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("sessions.prompt_suggestions", Value("\"yes\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("worktrees.location", Value("\"custom\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status,
            "a folder of the user's own needs a folder");
        Assert.AreEqual(AltaSettingStatus.NotFound, (await fixture.Settings.SetAsync("nothing.here", Value("1"), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Managed, (await fixture.Settings.GetAsync("mcp.servers", null, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Complex, (await fixture.Settings.SetAsync("models.tiers", Value("{}"), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);

        File.WriteAllText(fixture.ConfigPath, """
            [models.tiers]
            standard = ["codex:gpt-6.1@medium"]

            [[models.custom_tiers]]
            name = "review"
            label = "Review"
            description = "Check changes."
            models = ["codex:gpt-6.1@high"]
            """);
        var tiersValue = (await fixture.Settings.GetAsync("models.tiers", null, CancellationToken.None)).Value!.Value;
        Assert.AreEqual("codex:gpt-6.1@medium", tiersValue.GetProperty("standard")[0].GetString());
        var customTier = tiersValue.GetProperty("custom_tiers")[0];
        Assert.AreEqual(("review", "Review", "Check changes.", "codex:gpt-6.1@high"),
            (customTier.GetProperty("name").GetString(), customTier.GetProperty("label").GetString(),
                customTier.GetProperty("description").GetString(), customTier.GetProperty("models")[0].GetString()));
    }

    [TestMethod]
    public void AChangeOfAListOfItems_MadeByACommandOfItsOwn_IsToldToTheWindow()
    {
        using var fixture = Fixture.Create();
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        var policies = fixture.Catalog.Find("sessions.archive_policies")!;
        Assert.AreEqual((AltaSettingKinds.Collection, AltaSettingAccess.ReadWrite, "alta session archive-policy", "storage"), (policies.Kind, policies.Agents, policies.ManagedBy, policies.Page));

        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["audit"]}]"""), Value("[]"), Agent);
        var told = events.Single();
        Assert.AreEqual(("changed", "sessions.archive_policies", """[{"labels":["audit"]}]""", "[]", "agent", "session-1"), (told.Kind, told.Id, told.Value, told.Previous, told.Origin, told.SessionId));

        // Nothing changed, an unknown list, or a change of the window itself: the window is not told.
        fixture.Settings.Announce("sessions.archive_policies", Value("[]"), Value("[]"), Agent);
        fixture.Settings.Announce("no.such_list", Value("[1]"), Value("[]"), Agent);
        fixture.Settings.Announce("sessions.archive_policies", Value("[1]"), Value("[]"), AltaSettingOrigin.Window);
        Assert.HasCount(1, events);
    }

    [TestMethod]
    public async Task AChangeMadeWhileNoPageOfTheMainWindowListens_IsToldToTheNextOneThatDoes_Once()
    {
        using var fixture = Fixture.Create();
        // The window starts or reloads: no page watches yet.
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["audit"]}]"""), Value("[]"), Agent);
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("commits.co_author", Value("false"), null, Agent, CancellationToken.None)).Status);

        // Another window is not the one that tells the user.
        var secondary = new List<SettingsEvent>();
        using (fixture.Settings.Watch("window-2", secondary.Add)) Assert.HasCount(0, secondary);

        // A page watches and goes away before it reads what it was given, as an effect React runs twice does: nothing is lost.
        var gone = new List<SettingsEvent>();
        using (fixture.Settings.Watch(null, gone.Add)) Assert.HasCount(2, gone);
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        CollectionAssert.AreEqual(new[] { ("changed", "sessions.archive_policies"), ("changed", "commits.co_author") }, events.Select(static told => (told.Kind, told.Id!)).ToArray());
        CollectionAssert.AreEqual(gone.Select(static told => told.Change).ToArray(), events.Select(static told => told.Change).ToArray(), "A change keeps its id, by which a page shows it once.");
        Assert.IsTrue(events.All(static told => told.Change is { Length: > 0 }) && events[0].Change != events[1].Change);

        // A change a page was given while it watched is kept as well, until a page says it showed it.
        Assert.IsTrue(fixture.Settings.Told(events[0].Change!));
        Assert.IsFalse(fixture.Settings.Told(events[0].Change!), "Told once.");
        var later = new List<SettingsEvent>();
        using (fixture.Settings.Watch(null, later.Add))
            CollectionAssert.AreEqual(new[] { events[1].Change }, later.Select(static told => told.Change).ToArray(), "What was shown is not given again.");
        fixture.Settings.Told(events[1].Change!);
        var last = new List<SettingsEvent>();
        using var again = fixture.Settings.Watch(null, last.Add);
        Assert.HasCount(0, last);
    }

    [TestMethod]
    public void ChangesOfOneSettingNotShownYet_AreOneChange_FromWhatTheUserKnewToWhatItIsNow()
    {
        using var fixture = Fixture.Create();
        // Twenty changes follow each other while the window reloads: none is lost to a limit.
        var lists = Enumerable.Range(0, 21).Select(static count => Value("[" + string.Join(",", Enumerable.Range(0, count).Select(static index => $$"""{"labels":["l{{index}}"]}""")) + "]")).ToArray();
        for (var index = 1; index < lists.Length; index++) fixture.Settings.Announce("sessions.archive_policies", lists[index], lists[index - 1], Agent);

        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        var kept = events.Single();
        Assert.AreEqual(("sessions.archive_policies", "[]", lists[^1].GetRawText()), (kept.Id, kept.Previous, kept.Value), "Undo gives back what the user knew.");

        // A change that follows one a page was given takes its place, with an id of its own: the page shows it in its place.
        fixture.Settings.Announce("sessions.archive_policies", lists[3], lists[^1], Agent);
        Assert.HasCount(2, events);
        Assert.AreEqual(("[]", lists[3].GetRawText()), (events[1].Previous, events[1].Value));
        Assert.AreNotEqual(kept.Change, events[1].Change);
        Assert.IsFalse(fixture.Settings.Told(kept.Change!), "The change it replaced is no longer kept.");

        // Once shown, the next change starts from the value the user was shown.
        Assert.IsTrue(fixture.Settings.Told(events[1].Change!));
        fixture.Settings.Announce("sessions.archive_policies", lists[4], lists[3], Agent);
        Assert.AreEqual((lists[3].GetRawText(), lists[4].GetRawText()), (events[2].Previous, events[2].Value));

        // A change that does not start where the one kept ended follows a change the user made in the window: it is not
        // joined to the one kept, whose Undo would take back what the user did, and it takes its place.
        fixture.Settings.Announce("sessions.archive_policies", lists[9], lists[8], Agent);
        Assert.AreEqual((lists[8].GetRawText(), lists[9].GetRawText()), (events[3].Previous, events[3].Value));
        var stillKept = new List<SettingsEvent>();
        using (fixture.Settings.Watch(null, stillKept.Add)) Assert.AreEqual(events[3].Change, stillKept.Single().Change);
    }

    [TestMethod]
    public void ChangesOfTwoCallersToldAsOne_NameNoOne()
    {
        using var fixture = Fixture.Create();
        var other = new AltaSettingOrigin(AltaSettingOrigins.Agent, "session-2", null);
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);

        // One session adds a policy, then another adds one and removes it: what is left is the work of the first alone.
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["x"]}]"""), Value("[]"), Agent);
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["x"]},{"labels":["y"]}]"""), Value("""[{"labels":["x"]}]"""), other);
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["x"]}]"""), Value("""[{"labels":["x"]},{"labels":["y"]}]"""), other);
        Assert.AreEqual("session-1", events[0].SessionId);
        Assert.AreEqual(("[]", """[{"labels":["x"]}]""", (string?)null), (events[2].Previous, events[2].Value, events[2].SessionId), "The second session did not add x.");

        // The changes of one session told as one are told of that session.
        fixture.Settings.Told(events[2].Change!);
        fixture.Settings.Announce("sessions.archive_policies", Value("[]"), Value("""[{"labels":["x"]}]"""), other);
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["z"]}]"""), Value("[]"), other);
        Assert.AreEqual(("""[{"labels":["x"]}]""", """[{"labels":["z"]}]""", "session-2"), (events[4].Previous, events[4].Value, events[4].SessionId));
    }

    [TestMethod]
    public async Task APageThatStartsWatching_IsGivenEveryChangeTheHostKeeps()
    {
        using var fixture = Fixture.Create();
        // More settings changed than a page was once given at a time.
        var ids = fixture.Catalog.Settings.Select(static setting => setting.Id).Take(100).ToArray();
        Assert.IsTrue(ids.Length > 40, "More than the 32 events a page was given room for.");
        foreach (var id in ids) fixture.Settings.Announce(id, Value("1"), Value("0"), Agent);

        var service = new SettingsService(fixture.Settings, "host");
        using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
        await using var stream = service.WatchAsync(new("host"), null, timeout.Token).GetAsyncEnumerator();
        var given = new List<string>();
        for (var index = 0; index < ids.Length; index++)
        {
            Assert.IsTrue(await stream.MoveNextAsync());
            given.Add(stream.Current.Id!);
        }

        CollectionAssert.AreEqual(ids, given);
    }

    [TestMethod]
    public async Task ThePage_SaysItShowedAChange_ThroughItsService_AndAStreamThatEndsUnreadLosesNothing()
    {
        using var fixture = Fixture.Create();
        var service = new SettingsService(fixture.Settings, "host");
        fixture.Settings.Announce("sessions.archive_policies", Value("""[{"labels":["audit"]}]"""), Value("[]"), Agent);

        // A first stream gives the change to the bridge of a page that goes away: the page never showed it.
        using (var left = new CancellationTokenSource())
        {
            await using var stream = service.WatchAsync(new("host"), null, left.Token).GetAsyncEnumerator();
            Assert.IsTrue(await stream.MoveNextAsync());
            await left.CancelAsync();
        }

        using var timeout = new CancellationTokenSource(TestTime.Seconds(30));
        string change;
        await using (var stream = service.WatchAsync(new("host"), null, timeout.Token).GetAsyncEnumerator())
        {
            Assert.IsTrue(await stream.MoveNextAsync());
            Assert.AreEqual(("changed", "sessions.archive_policies"), (stream.Current.Kind, stream.Current.Id));
            change = stream.Current.Change!;
        }

        Assert.AreEqual("stale_epoch", service.Told(new("old", change)).Status);
        Assert.AreEqual("invalid_request", service.Told(new("host", null)).Status);
        Assert.AreEqual("ok", service.Told(new("host", change)).Status);
        // What was shown is not given again: the next page reads what comes after.
        await using var next = service.WatchAsync(new("host"), null, timeout.Token).GetAsyncEnumerator();
        var first = next.MoveNextAsync().AsTask();
        fixture.Settings.Open("storage", null, null);
        Assert.IsTrue(await first.WithinAsync(TestTime.Seconds(30)));
        Assert.AreEqual("show", next.Current.Kind);
    }

    [TestMethod]
    public async Task Agents_ChangePreferences_ButNeverWhatProtectsTheUser_AndEachChangeIsTold()
    {
        using var fixture = Fixture.Create();
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        var refused = await fixture.Settings.SetAsync("review.before_commit", Value("false"), null, Agent, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.ReadOnly, refused.Status);
        Assert.AreEqual(AltaSettingStatus.ReadOnly, (await fixture.Settings.SetAsync("storage.session_retention.amount", Value("1"), null, Agent, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.PageOnly, (await fixture.Settings.SetAsync("speech.model", Value("\"other\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(0, events.Count);

        var changed = await fixture.Settings.SetAsync("commits.co_author", Value("false"), null, Agent, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, changed.Status, changed.Message);
        var told = events.Single();
        Assert.AreEqual(("changed", "commits.co_author", "false", "true", "agent", "session-1"), (told.Kind, told.Id, told.Value, told.Previous, told.Origin, told.SessionId));

        // The window changes what protects the user, and is not told of its own change.
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("review.before_commit", Value("true"), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(1, events.Count);
    }

    [TestMethod]
    public async Task TheAttributionTexts_AreCheckedByTheStore_ResetToTheTextsOfCodeAlta_AndTheExternalOnesAreTheUsers()
    {
        using var fixture = Fixture.Create();
        const string trailer = "Assisted-by: Contoso Agent <agents@contoso.example>";
        var set = await fixture.Settings.SetAsync("commits.co_author_trailer", Value($"\"{trailer}\""), null, Agent, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, set.Status, set.Message);
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), $"co_author_trailer = \"{trailer}\"");
        Assert.AreEqual((trailer, "user"), await Read("commits.co_author_trailer"));

        // The store refuses what is not a trailer, and says why.
        var refused = await fixture.Settings.SetAsync("commits.co_author_trailer", Value("\"CodeAlta helped\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, refused.Status);
        StringAssert.Contains(refused.Message, "Git trailer");
        Assert.AreEqual((trailer, "user"), await Read("commits.co_author_trailer"));

        // No value, or an empty one, is the trailer of CodeAlta.
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("commits.co_author_trailer", null, null, Agent, CancellationToken.None)).Status);
        Assert.AreEqual((AttributionSettings.DefaultCoAuthorTrailer, "default"), await Read("commits.co_author_trailer"));
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("commits.co_author_trailer", Value("\"\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual((AttributionSettings.DefaultCoAuthorTrailer, "default"), await Read("commits.co_author_trailer"));

        // The space card, including a reset to global, is not a back door to the user's external-writing settings.
        Assert.AreEqual(AltaSettingStatus.Complex, (await fixture.Settings.SetAsync("spaces.attribution", Value("""{"externalWriting":false}"""), null, Agent, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Complex, (await fixture.Settings.SetAsync("spaces.attribution", null, null, Agent, CancellationToken.None)).Status);

        Assert.AreEqual(AltaSettingStatus.ReadOnly, (await fixture.Settings.SetAsync("general.deep_links", Value("true"), null, Agent, CancellationToken.None)).Status);
        // What readers are told about a text written for the user is the user's own choice.
        Assert.AreEqual(AltaSettingStatus.ReadOnly, (await fixture.Settings.SetAsync("external_writing.attribution", Value("false"), null, Agent, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.ReadOnly, (await fixture.Settings.SetAsync("external_writing.instruction", Value("\"Sign nothing.\""), null, Agent, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("external_writing.instruction", Value("\"End it with _Posted by an agent._\""), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(AltaSettingStatus.Ok, (await fixture.Settings.SetAsync("external_writing.attribution", Value("false"), null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual(new AttributionSettings(true, AttributionSettings.DefaultCoAuthorTrailer, false, "End it with _Posted by an agent._"), new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(fixture.ConfigPath)! }).LoadGlobalAttributionSettings());

        async Task<(string?, string?)> Read(string id)
        {
            var read = await fixture.Settings.GetAsync(id, null, CancellationToken.None);
            return (read.Value?.GetString(), read.Source);
        }
    }

    [TestMethod]
    public async Task TheInstanceId_IsMadeUpOnFirstRead_ChangedByTheUserAlone_AndCheckedWithItsReason()
    {
        using var fixture = Fixture.Create();
        var made = (await fixture.Settings.GetAsync("instance.id", null, CancellationToken.None)).Value!.Value.GetString()!;
        StringAssert.StartsWith(made, InstanceIds.GeneratedPrefix);
        Assert.AreEqual(made, (await fixture.Settings.GetAsync("instance.id", null, CancellationToken.None)).Value!.Value.GetString());
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), $"id = \"{made}\"");

        // It is public in the repositories it works in: agents read it, only the user changes it.
        Assert.AreEqual(AltaSettingStatus.ReadOnly, (await fixture.Settings.SetAsync("instance.id", Value("\"agent-pick\""), null, Agent, CancellationToken.None)).Status);
        var set = await fixture.Settings.SetAsync("instance.id", Value("\" Lab-Mac \""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, set.Status, set.Message);
        Assert.AreEqual("lab-mac", (await fixture.Settings.GetAsync("instance.id", null, CancellationToken.None)).Value!.Value.GetString());

        var refused = await fixture.Settings.SetAsync("instance.id", Value("\"lab mac\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, refused.Status);
        StringAssert.Contains(refused.Message, "only the letters a to z");
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("instance.id", null, null, AltaSettingOrigin.Window, CancellationToken.None)).Status);
        Assert.AreEqual("lab-mac", new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(fixture.ConfigPath)! }).LoadGlobalInstanceId());
    }

    [TestMethod]
    public async Task AnInstanceIdThatIsNotValid_ReadsAsWritten_AndAValidOneReplacesIt()
    {
        using var fixture = Fixture.Create();
        File.WriteAllText(fixture.ConfigPath, "[instance]\nid = \"not valid!\"\n");
        var read = await fixture.Settings.GetAsync("instance.id", null, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, read.Status, read.Message);
        Assert.AreEqual("not valid!", read.Value!.Value.GetString());
        StringAssert.Contains(File.ReadAllText(fixture.ConfigPath), "not valid!", "Reading it replaces nothing.");

        var set = await fixture.Settings.SetAsync("instance.id", Value("\"lab-mac\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, set.Status, set.Message);
        Assert.AreEqual("lab-mac", (await fixture.Settings.GetAsync("instance.id", null, CancellationToken.None)).Value!.Value.GetString());
    }

    [TestMethod]
    public async Task ASettingThePageKeeps_IsReadFromWhatThePageReported_AndChangedByThePage()
    {
        using var fixture = Fixture.Create();
        Assert.AreEqual(AltaSettingStatus.Unavailable, (await fixture.Settings.GetAsync("appearance.theme", null, CancellationToken.None)).Status, "until the page reports it");
        Assert.AreEqual(AltaSettingStatus.Unavailable, (await fixture.Settings.SetAsync("appearance.theme", Value("\"light\""), null, Agent, CancellationToken.None)).Status, "no page to ask");

        fixture.Settings.ReportWindow([("appearance.theme", Value("\"dark\""), null)], null, null);
        var read = await fixture.Settings.GetAsync("appearance.theme", null, CancellationToken.None);
        Assert.AreEqual(("dark", "default"), (read.Value!.Value.GetString(), read.Source));

        // The page applies the change it is asked for, and answers with the value it took.
        using var page = fixture.Settings.Watch(null, value =>
        {
            if (value.Kind == "write") _ = Task.Run(() => fixture.Settings.ReportWindow([(value.Id!, Value(value.Value!), null)], value.RequestId, null));
        });
        var write = await fixture.Settings.SetAsync("appearance.theme", Value("\"light\""), null, Agent, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, write.Status, write.Message);
        Assert.AreEqual(("light", "dark"), (write.Value!.Value.GetString(), write.Previous!.Value.GetString()));
        Assert.AreEqual("window", (await fixture.Settings.GetAsync("appearance.theme", null, CancellationToken.None)).Source);
        Assert.AreEqual(AltaSettingStatus.Invalid, (await fixture.Settings.SetAsync("appearance.theme", Value("\"pink\""), null, Agent, CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task AWriteThePageIsAskedFor_ExpiresBeforeTheHostStopsWaiting()
    {
        using var fixture = Fixture.Create();
        fixture.Settings.ReportWindow([("appearance.theme", Value("\"dark\""), null)], null, null);
        SettingsEvent? asked = null;
        using var page = fixture.Settings.Watch(null, value =>
        {
            if (value.Kind != "write") return;
            asked = value;
            _ = Task.Run(() => fixture.Settings.ReportWindow([], value.RequestId, "The change came too late and was not made."));
        });
        var sent = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var write = await fixture.Settings.SetAsync("appearance.theme", Value("\"light\""), null, Agent, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, write.Status, "a page that did not make the change says so");
        var expires = long.Parse(asked!.Expires!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.IsTrue(expires > sent && expires - sent <= 3000, $"the page applies it within the wait of the host: {expires - sent} ms");
    }

    [TestMethod]
    public async Task ChangesOfTwoFieldsOfOneTable_AtOnce_KeepBoth()
    {
        using var fixture = Fixture.Create();
        var changes = Enumerable.Range(0, 8).Select(index => fixture.Settings.SetAsync(index % 2 == 0 ? "models.fallback.resume" : "models.fallback.on_quota",
            Value("false"), null, AltaSettingOrigin.Window, CancellationToken.None).AsTask());
        foreach (var write in await Task.WhenAll(changes)) Assert.AreEqual(AltaSettingStatus.Ok, write.Status, write.Message);
        var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.GetDirectoryName(fixture.ConfigPath)! });
        var fallback = config.LoadGlobalModelSettings().Fallback;
        Assert.AreEqual((false, false), (fallback.Resume, fallback.OnQuota));
    }

    [TestMethod]
    public async Task ASettingWithoutDefault_IsRead_AndComparedWithoutFailing()
    {
        using var fixture = Fixture.Create();
        fixture.Settings.ReportWindow([("appearance.entry_appearance", Value("{\"enabled\":false,\"types\":[]}"), null)], null, null);
        var read = await fixture.Settings.GetAsync("appearance.entry_appearance", null, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, read.Status, read.Message);
        Assert.AreEqual("window", read.Source);
        Assert.IsFalse(read.Value!.Value.GetProperty("enabled").GetBoolean());

        Assert.IsTrue(SettingValues.Same(null, null));
        Assert.IsTrue(SettingValues.Same(null, Value("null")));
        Assert.IsFalse(SettingValues.Same(Value("{}"), null), "a value against no default");
        Assert.IsFalse(SettingValues.Same(null, Value("true")));
        Assert.IsTrue(SettingValues.Same(Value("[1, 2]"), Value("[1,2]")));
    }

    [TestMethod]
    public void Open_TellsThePageOfTheMainWindow()
    {
        using var fixture = Fixture.Create();
        Assert.IsFalse(fixture.Settings.Open(null, "sessions.title", null), "no page watches");
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        Assert.IsTrue(fixture.Settings.Open(null, "sessions.title", null));
        Assert.IsTrue(fixture.Settings.Open("providers", null, null));
        CollectionAssert.AreEqual(new[] { ("show", "sessions", (string?)"sessions.title"), ("show", "providers", null) }, events.Select(static e => (e.Kind, e.Page!, e.Id)).ToArray());
    }

    [TestMethod]
    public async Task SecretsAndEnvironment_IsOnePage_WhoseTabsAreFoundAndOpenedByTheirSettings()
    {
        using var fixture = Fixture.Create();
        Assert.AreEqual("Agent & models › Secrets and environment", fixture.Catalog.PathOf("secrets"));
        foreach (var id in new[] { "secrets.list", "secrets.variables", "secrets.environment", "secrets.vaults", "secrets.sign_ins", "secrets.activity" })
        {
            var setting = fixture.Catalog.Find(id);
            Assert.IsNotNull(setting, id);
            Assert.AreEqual(("secrets", AltaSettingKinds.Collection, AltaSettingAccess.Read), (setting!.Page, setting.Kind, setting.Agents), id);
            Assert.AreEqual("Agent & models › Secrets and environment", setting.PagePath, id);
            // A list of the page: an agent is told where it is changed, and is given no way to write it.
            Assert.AreEqual(AltaSettingStatus.Managed, (await fixture.Settings.SetAsync(id, Value("true"), null, Agent, CancellationToken.None)).Status, id);
        }

        // The words a user types to find where the environment variables of the sessions are set.
        var environment = fixture.Catalog.Find("secrets.environment")!;
        CollectionAssert.IsSubsetOf(new[] { "environment variable", "env" }, environment.Keywords.ToArray());
        Assert.AreEqual("Environment", environment.Section);

        // `alta settings open secrets.environment` shows the page with that setting, which the page opens its tab for.
        var events = new List<SettingsEvent>();
        using var watch = fixture.Settings.Watch(null, events.Add);
        Assert.IsTrue(fixture.Settings.Open(null, "secrets.environment", null));
        CollectionAssert.AreEqual(new[] { ("show", "secrets", (string?)"secrets.environment") }, events.Select(static e => (e.Kind, e.Page!, e.Id)).ToArray());
    }

    [TestMethod]
    public async Task LoggingFeatureLevels_ReadDefault_WriteOverride_AndResetToDefault()
    {
        using var fixture = Fixture.Create();
        var initial = await fixture.Settings.GetAsync("logging.features.git", null, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, "default", "default"), (initial.Status, initial.Value?.GetString(), initial.Source));

        var write = await fixture.Settings.SetAsync("logging.features.git", Value("\"debug\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, write.Status, write.Message);
        Assert.AreEqual("default", write.Previous?.GetString());
        Assert.AreEqual(("debug", "user"), (
            (await fixture.Settings.GetAsync("logging.features.git", null, CancellationToken.None)).Value?.GetString(),
            (await fixture.Settings.GetAsync("logging.features.git", null, CancellationToken.None)).Source));

        // Resetting to "default" removes the per-feature override.
        var reset = await fixture.Settings.SetAsync("logging.features.git", Value("\"default\""), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Ok, reset.Status, reset.Message);
        var afterReset = await fixture.Settings.GetAsync("logging.features.git", null, CancellationToken.None);
        Assert.AreEqual(("default", "default"), (afterReset.Value?.GetString(), afterReset.Source));
    }

    [TestMethod]
    public void FleetPages_AreIndexedInCatalog_WithExpectedPaths()
    {
        var catalog = DesktopSettingsCatalog.Load();
        foreach (var (page, settingId) in new[]
        {
            ("fleet", "fleet.overview"),
            ("machines", "machines.receive_moves"),
            ("modelServers", "model_servers.servers"),
            ("fleetServer", "fleet_server.links"),
            ("fleetSecrets", "fleet_secrets.values"),
            ("fleetBudgets", "fleet_budgets.definitions"),
            ("fleetAccess", "fleet_access.people"),
            ("fleetAudit", "fleet_audit.log"),
            ("fleetPolicies", "fleet_policies.kill_switch"),
        })
        {
            var setting = catalog.Find(settingId);
            Assert.IsNotNull(setting, settingId);
            Assert.AreEqual(page, setting!.Page, settingId);
            StringAssert.StartsWith(setting.PagePath, "Fleet › ", settingId);
        }
    }

    [TestMethod]
    public async Task PromptPopupDelay_PersistsValidatesAndBroadcasts()
    {
        using var fixture = Fixture.Create();
        Assert.AreEqual(0, DesktopPreferences.Default.PromptPopupDelay);
        Assert.AreEqual(0, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        Assert.IsTrue((DesktopPreferences.Default with { PromptPopupDelay = 250 }).Save(fixture.Root));
        Assert.AreEqual(250, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        // Out-of-range or malformed values in preferences.json fall back safely to 0.
        File.WriteAllText(Path.Combine(fixture.Root, "preferences.json"), "{\"onClose\":\"ask\",\"promptPopupDelay\":-5}");
        Assert.AreEqual(0, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        File.WriteAllText(Path.Combine(fixture.Root, "preferences.json"), "{\"onClose\":\"ask\",\"promptPopupDelay\":5000}");
        Assert.AreEqual(0, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        File.WriteAllText(Path.Combine(fixture.Root, "preferences.json"), "{\"onClose\":\"ask\",\"promptPopupDelay\":\"fast\"}");
        Assert.AreEqual(0, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        // Resetting back to default omits the key on disk.
        Assert.IsTrue(DesktopPreferences.Default.Save(fixture.Root));
        Assert.IsFalse(File.ReadAllText(Path.Combine(fixture.Root, "preferences.json")).Contains("promptPopupDelay", StringComparison.Ordinal));

        var shell = new DesktopShell(fixture.Root);
        var events = new List<DesktopShellEvent>();
        using var watcher = shell.Watch("main", events.Add);
        var rpc = new DesktopShellService(shell);
        Assert.AreEqual(0, rpc.Preferences(new()).PromptPopupDelay);
        Assert.AreEqual(350, rpc.SetPromptPopupDelay(new(350)).PromptPopupDelay);
        Assert.AreEqual(350, DesktopPreferences.Load(fixture.Root).PromptPopupDelay);
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(("prompt-popup-delay", 350), (events[0].Kind, events[0].PromptPopupDelay));
        // Out-of-range RPC values leave the current value unchanged.
        Assert.AreEqual(350, rpc.SetPromptPopupDelay(new(-1)).PromptPopupDelay);
        Assert.AreEqual(350, rpc.SetPromptPopupDelay(new(2500)).PromptPopupDelay);

        var options = new CatalogOptions { GlobalRoot = fixture.Root };
        var bindings = DesktopSettingBindings.Create(new DesktopSettingSources { Config = new CodeAltaConfigStore(options), Shell = shell });
        var settings = new DesktopSettings(DesktopSettingsCatalog.Load(), bindings);
        var read = await settings.GetAsync("general.prompt_popup_delay", null, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, 350, "user"), (read.Status, read.Value!.Value.GetInt32(), read.Source));

        var tooLow = await settings.SetAsync("general.prompt_popup_delay", Value("-1"), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, tooLow.Status);
        var tooHigh = await settings.SetAsync("general.prompt_popup_delay", Value("2001"), null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual(AltaSettingStatus.Invalid, tooHigh.Status);

        var updated = await settings.SetAsync("general.prompt_popup_delay", Value("150"), null, Agent, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, 150, 350), (updated.Status, updated.Value!.Value.GetInt32(), updated.Previous!.Value.GetInt32()));
        Assert.AreEqual(150, shell.PromptPopupDelay);

        var reset = await settings.SetAsync("general.prompt_popup_delay", null, null, AltaSettingOrigin.Window, CancellationToken.None);
        Assert.AreEqual((AltaSettingStatus.Ok, 0), (reset.Status, reset.Value!.Value.GetInt32()));
        Assert.AreEqual("default", (await settings.GetAsync("general.prompt_popup_delay", null, CancellationToken.None)).Source);
    }

    [TestMethod]
    public async Task GpuRendering_RoundTrips_AndIsOfferedOnLinuxOnly()
    {
        using var fixture = Fixture.Create();
        var shell = new DesktopShell(fixture.Root);
        Assert.AreEqual("auto", shell.GpuRendering);
        Assert.IsFalse(shell.SetGpuRendering("maybe"));
        Assert.IsFalse(shell.SetGpuRendering(null));
        foreach (var mode in new[] { "on", "off", "auto" })
        {
            Assert.IsTrue(shell.SetGpuRendering(mode));
            Assert.AreEqual((mode, mode), (shell.GpuRendering, DesktopPreferences.Load(fixture.Root).GpuRendering));
        }

        // A stored value that is not one of them falls back to the default.
        foreach (var stored in new[] { "\"maybe\"", "1", "null" })
        {
            File.WriteAllText(Path.Combine(fixture.Root, "preferences.json"), "{\"onClose\":\"ask\",\"gpuRendering\":" + stored + "}");
            Assert.AreEqual("auto", DesktopPreferences.Load(fixture.Root).GpuRendering, stored);
        }

        var bindings = DesktopSettingBindings.Create(new DesktopSettingSources { Config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = fixture.Root }), Shell = shell });
        var settings = new DesktopSettings(DesktopSettingsCatalog.Load(), bindings);
        var set = await settings.SetAsync("general.gpu_rendering", Value("\"on\""), null, Agent, CancellationToken.None);
        if (!OperatingSystem.IsLinux())
        {
            Assert.AreNotEqual(AltaSettingStatus.Ok, set.Status);
            return;
        }

        Assert.AreEqual((AltaSettingStatus.Ok, "on", "on"), (set.Status, set.Value!.Value.GetString(), shell.GpuRendering));
        Assert.AreEqual(AltaSettingStatus.Invalid, (await settings.SetAsync("general.gpu_rendering", Value("\"maybe\""), null, Agent, CancellationToken.None)).Status);
    }

    private static JsonElement Value(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(string root, DesktopSettingsCatalog catalog, System.Collections.Frozen.FrozenDictionary<string, DesktopSettingBinding> bindings, string configPath)
        {
            Root = root;
            Catalog = catalog;
            Bindings = bindings;
            ConfigPath = configPath;
            Settings = new DesktopSettings(catalog, bindings);
        }

        public string Root { get; }

        public string ConfigPath { get; }

        public DesktopSettingsCatalog Catalog { get; }

        public System.Collections.Frozen.FrozenDictionary<string, DesktopSettingBinding> Bindings { get; }

        public DesktopSettings Settings { get; }

        public static Fixture Create(string? config = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "CodeAlta.DesktopSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var options = new CatalogOptions { GlobalRoot = root };
            if (config is not null) File.WriteAllText(options.ConfigPath, config);
            var store = new CodeAltaConfigStore(options);
            var bindings = DesktopSettingBindings.Create(new DesktopSettingSources
            {
                Config = store, WorkItems = new WorkItemService(new CodeAltaConfigStore(options), Path.Combine(root, "state")),
                Instance = new InstanceIdentity(new CodeAltaConfigStore(options)),
            });
            return new Fixture(root, DesktopSettingsCatalog.Load(), bindings, options.ConfigPath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The temporary folder is removed later.
            }
        }
    }
}
