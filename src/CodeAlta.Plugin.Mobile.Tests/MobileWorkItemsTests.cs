using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Mobile.Tests;

/// <summary>The work items of the phone: the tasks and the plans of the projects of the spaces of the plugin, through <c>alta task</c> and <c>alta plan</c>.</summary>
[TestClass]
public sealed class MobileWorkItemsTests
{
    private const string Parser = "2026-11-08-fix-the-parser-p53b";

    [TestMethod]
    public async Task TheList_HoldsTheItemsOfTheProjectsThePhoneSees_WithWhatTellsThemApart()
    {
        var alta = Alta()
            .Answer("task list --project p1", Task(Parser, "p1", tags: ["parser", "bug"]), Task("2026-11-02-cache-the-tokens-w7c1", "p1", status: "in-progress", session: "runner"),
                Task("2026-11-03-orphan-x1y2", "p1", status: "in-progress", session: "deleted"), Task("2026-11-04-elsewhere-q1q1", "p1", status: "in-progress", session: "theirs"),
                // What a command answers for another project is not the phone's.
                Task("2026-11-05-stray-a1a1", "other"))
            .Answer("plan list --project p1", Plan("2026-11-20-speed-up", "p1", "approved"), Plan("2026-11-21-rework", "p1", "in-progress"))
            .Answer("task list --project p2", Task("2026-10-01-tidy-k2m4", "p2", status: "later", kind: "improvement"))
            .Answer("session status runner", FakeAlta.Status("runner", "p1", "personal"))
            .Answer("session status theirs", FakeAlta.Status("theirs", "p1", "work"));
        var api = Api(alta);

        var page = await api.WorkItemsAsync(null, default);

        Assert.IsNull((string?)page["error"]);
        var items = page["items"]!.AsArray().ToDictionary(static item => (string)item!["id"]!, static item => item!.AsObject());
        CollectionAssert.AreEquivalent(new[] { Parser, "2026-11-02-cache-the-tokens-w7c1", "2026-11-03-orphan-x1y2", "2026-11-04-elsewhere-q1q1", "2026-11-20-speed-up", "2026-11-21-rework", "2026-10-01-tidy-k2m4" },
            items.Keys.ToArray());
        var parser = items[Parser];
        Assert.AreEqual(("p1", "Parser", "task", "p53b", "problem", "pending", "todo"),
            ((string?)parser["projectId"], (string?)parser["project"], (string?)parser["kind"], (string?)parser["shortId"], (string?)parser["category"], (string?)parser["status"], (string?)parser["stage"]));
        CollectionAssert.AreEqual(new[] { "parser", "bug" }, parser["tags"]!.AsArray().Select(static tag => (string?)tag).ToArray());
        // The session that carries a task out, when the phone sees it; one of another space carries it out all the same, unnamed.
        var running = items["2026-11-02-cache-the-tokens-w7c1"];
        Assert.AreEqual(("pending", "running", "runner", "Title of runner"), ((string?)running["status"], (string?)running["stage"], (string?)running["session"]!["id"], (string?)running["session"]!["title"]));
        Assert.AreEqual(("running", true), ((string?)items["2026-11-04-elsewhere-q1q1"]["stage"], items["2026-11-04-elsewhere-q1q1"]["session"] is null));
        // The link to a session that was deleted says nothing: the task waits again, as on the desktop.
        Assert.AreEqual(("todo", true), ((string?)items["2026-11-03-orphan-x1y2"]["stage"], items["2026-11-03-orphan-x1y2"]["session"] is null));
        Assert.AreEqual(("plan", "approved", "todo", true), ((string?)items["2026-11-20-speed-up"]["kind"], (string?)items["2026-11-20-speed-up"]["status"], (string?)items["2026-11-20-speed-up"]["stage"], items["2026-11-20-speed-up"]["category"] is null));
        Assert.AreEqual("running", (string?)items["2026-11-21-rework"]["stage"], "a plan whose file says it is in progress is, whoever carries it out");
        Assert.AreEqual(("later", "later", "improvement", "Site"), ((string?)items["2026-10-01-tidy-k2m4"]["status"], (string?)items["2026-10-01-tidy-k2m4"]["stage"], (string?)items["2026-10-01-tidy-k2m4"]["category"], (string?)items["2026-10-01-tidy-k2m4"]["project"]));

        // The projects the phone keeps to; one it does not see is asked nothing.
        var calls = alta.Calls.Count;
        var kept = await api.WorkItemsAsync(["p2", "hidden", "--all"], default);
        CollectionAssert.AreEqual(new[] { "2026-10-01-tidy-k2m4" }, kept["items"]!.AsArray().Select(static item => (string?)item!["id"]).ToArray());
        Assert.AreEqual((0, 0, 1, 0), ((int)kept["counts"]!["todo"]!, (int)kept["counts"]!["running"]!, (int)kept["counts"]!["later"]!, (int)kept["counts"]!["closed"]!));
        var asked = alta.Calls.Skip(calls).Select(static call => string.Join(' ', call.Args)).Where(static line => line.StartsWith("task", StringComparison.Ordinal) || line.StartsWith("plan", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(new[] { "task list --project p2 --status all", "plan list --project p2 --status all" }, asked);
    }

    [TestMethod]
    public async Task TheList_SplitsOpenAndClosedItems_WithCountsForEveryStage()
    {
        var alta = Alta()
            .Answer("task list --project p1",
                Task(Parser, "p1"),
                Task("2026-11-02-cache-the-tokens-w7c1", "p1", status: "in-progress", session: "runner"),
                Task("2026-11-03-orphan-x1y2", "p1", status: "in-progress", session: "deleted"),
                Task("2026-10-01-tidy-k2m4", "p1", status: "later"),
                Task("2026-09-01-done-task-a1b2", "p1", status: "done", session: "closed-runner"),
                Task("2026-09-02-dismissed-task-c3d4", "p1", status: "dismissed"))
            .Answer("plan list --project p1",
                Plan("2026-11-20-speed-up", "p1", "approved"),
                Plan("2026-10-15-done-plan", "p1", "done"))
            .Answer("session status runner", FakeAlta.Status("runner", "p1", "personal"));
        var api = Api(alta);

        var open = await api.WorkItemsAsync(["p1"], closed: false, default);
        CollectionAssert.AreEquivalent(
            new[] { Parser, "2026-11-02-cache-the-tokens-w7c1", "2026-11-03-orphan-x1y2", "2026-10-01-tidy-k2m4", "2026-11-20-speed-up" },
            open["items"]!.AsArray().Select(static item => (string)item!["id"]!).ToArray());
        Assert.AreEqual((3, 1, 1, 3),
            ((int)open["counts"]!["todo"]!, (int)open["counts"]!["running"]!, (int)open["counts"]!["later"]!, (int)open["counts"]!["closed"]!));
        Assert.IsFalse(alta.Calls.Any(static call => call.Args.Contains("closed-runner")), "listing open items never asks about closed items' runners");

        var closed = await api.WorkItemsAsync(["p1"], closed: true, default);
        var closedById = closed["items"]!.AsArray().ToDictionary(static item => (string)item!["id"]!, static item => item!.AsObject());
        CollectionAssert.AreEquivalent(new[] { "2026-09-01-done-task-a1b2", "2026-09-02-dismissed-task-c3d4", "2026-10-15-done-plan" }, closedById.Keys.ToArray());
        Assert.AreEqual(("done", "closed"), ((string?)closedById["2026-09-01-done-task-a1b2"]["status"], (string?)closedById["2026-09-01-done-task-a1b2"]["stage"]));
        Assert.AreEqual(("dismissed", "closed"), ((string?)closedById["2026-09-02-dismissed-task-c3d4"]["status"], (string?)closedById["2026-09-02-dismissed-task-c3d4"]["stage"]));
        Assert.AreEqual(("plan", "done", "closed"), ((string?)closedById["2026-10-15-done-plan"]["kind"], (string?)closedById["2026-10-15-done-plan"]["status"], (string?)closedById["2026-10-15-done-plan"]["stage"]));
        Assert.AreEqual((3, 1, 1, 3),
            ((int)closed["counts"]!["todo"]!, (int)closed["counts"]!["running"]!, (int)closed["counts"]!["later"]!, (int)closed["counts"]!["closed"]!),
            "opening directly on Closed still reports accurate counts for the open stages");
    }

    [TestMethod]
    public async Task TheList_CapsOpenAndClosedSeparately_NewestFirst()
    {
        var openTasks = Enumerable.Range(0, 2).Select(static i => Task($"2026-11-1{i}-open-{i}-a00{i}", "p1")).ToArray();
        var closedTasks = Enumerable.Range(0, MobileApi.MaximumWorkItems + 10)
            .Select(static i =>
            {
                var record = Task($"2026-01-01-closed-{i:000}-c{i:000}", "p1", status: "done");
                record["created"] = new DateOnly(2025, 1, 1).AddDays(i).ToString("yyyy-MM-dd");
                return record;
            }).ToArray();
        var alta = Alta().Answer("task list --project p1", [.. closedTasks, .. openTasks]);
        var api = Api(alta);

        // Even hundreds of closed items never push open items out of the 500-item cap or mark the open list truncated.
        var open = await api.WorkItemsAsync(["p1"], closed: false, default);
        Assert.AreEqual(2, open["items"]!.AsArray().Count);
        Assert.IsFalse((bool)open["truncated"]!);
        Assert.AreEqual((2, 0, 0, MobileApi.MaximumWorkItems + 10),
            ((int)open["counts"]!["todo"]!, (int)open["counts"]!["running"]!, (int)open["counts"]!["later"]!, (int)open["counts"]!["closed"]!));

        // The closed list caps at 500 newest-first while still reporting the full closed count.
        var closed = await api.WorkItemsAsync(["p1"], closed: true, default);
        var closedIds = closed["items"]!.AsArray().Select(static item => (string)item!["id"]!).ToArray();
        Assert.AreEqual(MobileApi.MaximumWorkItems, closedIds.Length);
        Assert.IsTrue((bool)closed["truncated"]!);
        Assert.AreEqual(MobileApi.MaximumWorkItems + 10, (int)closed["counts"]!["closed"]!);
        Assert.AreEqual((string)closedTasks[^1]["id"]!, closedIds[0], "newest closed item is kept first");
        Assert.IsFalse(closedIds.Contains((string)closedTasks[0]["id"]!), "oldest closed items are the ones dropped");
    }

    [TestMethod]
    public async Task TheList_ReturnsEffectivePlansFolders_EvenWithoutOpenPlans()
    {
        var alta = Alta()
            .Answer("plan list --project p1", new JsonObject { ["type"] = "alta.plan.summary", ["count"] = 0, ["truncated"] = false, ["plansFolder"] = "design/plans" })
            .Answer("plan list --project p2", new JsonObject { ["type"] = "alta.plan.summary", ["count"] = 0, ["truncated"] = false, ["plansFolder"] = ".alta/plans" });
        var api = Api(alta);

        var page = await api.WorkItemsAsync(null, default);

        Assert.AreEqual(0, page["items"]!.AsArray().Count);
        Assert.AreEqual("design/plans", (string?)page["plansFolders"]!["p1"]);
        Assert.AreEqual(".alta/plans", (string?)page["plansFolders"]!["p2"]);
    }

    [TestMethod]
    public async Task EveryTaskOfTheList_IsWhereItIsWhenOpened_HoweverManySessionsCarriedTasksOut()
    {
        // Forty tasks, each left by a session that was deleted since: none is in progress, in the list as when it is opened.
        var tasks = Enumerable.Range(0, 40).Select(static index => Task($"2026-11-08-task-{index:00}-ab{index:00}", "p1", status: "in-progress", session: $"gone-{index}")).ToArray();
        var alta = Alta().Answer("task list --project p1", tasks).Answer($"task show {tasks[39]["id"]} --project p1", tasks[39]);
        var api = Api(alta);

        var listed = (await api.WorkItemsAsync(["p1"], default))["items"]!.AsArray();
        Assert.AreEqual(40, listed.Count);
        Assert.IsTrue(listed.All(static item => (string?)item!["stage"] == "todo"), "the link to a session that is gone says nothing, for every task");
        Assert.AreEqual("todo", (string?)(await api.WorkItemAsync("p1", "task", (string)tasks[39]["id"]!, default))!["item"]!["stage"]);
    }

    [TestMethod]
    public async Task AnItem_IsReadWithItsText_AndOneOfAProjectThePhoneDoesNotSeeIsUnknown()
    {
        var alta = Alta().Answer($"task show {Parser} --project p1", Task(Parser, "p1", markdown: "## Why\n\nIt fails."))
            .Answer("plan show big --project p1", Plan("big", "p1", "draft", markdown: "# Big", truncated: true));
        var api = Api(alta);

        var task = await api.WorkItemAsync("P1", "task", Parser, default);
        Assert.AreEqual((Parser, "## Why\n\nIt fails.", false), ((string?)task!["item"]!["id"], (string?)task["markdown"], (bool)task["truncated"]!));
        var plan = await api.WorkItemAsync("p1", "plan", "big", default);
        Assert.AreEqual(("draft", "todo", true), ((string?)plan!["item"]!["status"], (string?)plan["item"]!["stage"], (bool)plan["truncated"]!));

        // The phone names an item by its id: an answer for another id (what a short id or the name of a file names, for an
        // agent) is not the item, and nothing is done to it.
        alta.Answer("task show p53b --project p1", Task(Parser, "p1")).Answer("plan show release.md --project p1", Plan("release", "p1", "approved"));
        Assert.IsNull(await api.WorkItemAsync("p1", "task", "p53b", default));
        Assert.IsNull(await api.ActOnWorkItemAsync("p1", "task", "p53b", new JsonObject { ["action"] = "dismiss" }, default));
        Assert.IsNull(await api.StartWorkItemAsync("p1", "plan", "release.md", new JsonObject(), default));
        Assert.AreEqual(0, alta.CallsOf("task dismiss").Length + alta.CallsOf("session create").Length);

        Assert.IsNull(await api.WorkItemAsync("hidden", "task", Parser, default), "a project of another space");
        Assert.IsNull(await api.WorkItemAsync("p1", "task", "missing", default), "no such task");
        Assert.IsNull(await api.WorkItemAsync("p1", "issue", Parser, default));
        Assert.IsNull(await api.WorkItemAsync("p1", "task", "../" + Parser, default), "an id is the name of a file, never a path");
        Assert.IsNull(await api.WorkItemAsync("p1", "task", "--help", default));
        Assert.IsFalse(alta.Calls.Any(static call => call.Args.Contains("hidden") || call.Args.Contains("--help") || call.Args.Any(static arg => arg.Contains("..", StringComparison.Ordinal))),
            "nothing is asked of alta for what the phone may not name");
    }

    [TestMethod]
    public async Task AnAction_IsTheCommandOfTheDesktop_AndAnswersTheItemAsItIsAfter()
    {
        var later = false;
        var alta = Alta()
            .Answer($"task show {Parser} --project p1", (_, _) => FakeAlta.Transcript(0, Task(Parser, "p1", status: later ? "later" : "pending")))
            .Answer($"task later {Parser}", (_, _) => { later = true; return FakeAlta.Transcript(0); })
            .Answer("plan show ready --project p1", Plan("ready", "p1", "draft"))
            .Answer("task show gone --project p1", Task("gone", "p1"));
        var api = Api(alta);

        var moved = await api.ActOnWorkItemAsync("p1", "task", Parser, new JsonObject { ["action"] = "later" }, default);
        Assert.AreEqual((true, "later", "later"), ((bool)moved!["ok"]!, (string?)moved["item"]!["status"], (string?)moved["item"]!["stage"]));
        CollectionAssert.AreEqual(new[] { "task", "later", Parser, "--project", "p1" }, alta.CallsOf("task later").Single());

        await api.ActOnWorkItemAsync("p1", "plan", "ready", new JsonObject { ["action"] = "ready" }, default);
        await api.ActOnWorkItemAsync("p1", "plan", "ready", new JsonObject { ["action"] = "complete" }, default);
        CollectionAssert.AreEqual(new[] { "plan status ready approved --project p1", "plan status ready done --project p1" }, alta.CallsOf("plan status").Select(static args => string.Join(' ', args)).ToArray());

        // A task that is dismissed is deleted unless the settings keep it: there is no item any more.
        alta.Answer("task dismiss gone", (_, _) => { alta.Answer("task show gone --project p1", (_, _) => FakeAlta.Transcript(0)); return FakeAlta.Transcript(0); });
        var dismissed = await api.ActOnWorkItemAsync("p1", "task", "gone", new JsonObject { ["action"] = "dismiss" }, default);
        Assert.AreEqual((true, true), ((bool)dismissed!["ok"]!, dismissed["item"] is null));

        // The file of an item is gone, and its id now names another item by the name of its file (`notes.md` is the file of the
        // task `notes`): the item is gone all the same, and the phone is not handed the other one.
        var deleted = false;
        alta.Answer("task show notes.md --project p1", (_, _) => FakeAlta.Transcript(0, Task(deleted ? "notes" : "notes.md", "p1")))
            .Answer("task dismiss notes.md", (_, _) => { deleted = true; return FakeAlta.Transcript(0); });
        var other = await api.ActOnWorkItemAsync("p1", "task", "notes.md", new JsonObject { ["action"] = "dismiss" }, default);
        Assert.AreEqual((true, true), ((bool)other!["ok"]!, other["item"] is null), "never another item in the place of the one that went");

        // What alta refuses is said; what is no action of the kind, or names an item the phone does not see, runs nothing.
        alta.Answer($"task complete {Parser}", (_, _) => FakeAlta.Transcript(1, new JsonObject { ["type"] = "alta.error", ["message"] = "The file of the task could not be changed." }));
        var failed = await api.ActOnWorkItemAsync("p1", "task", Parser, new JsonObject { ["action"] = "complete" }, default);
        Assert.AreEqual((false, "The file of the task could not be changed."), ((bool)failed!["ok"]!, (string?)failed["error"]));
        var calls = alta.Calls.Count(static call => call.Args[0] is "task" or "plan" && call.Args[1] is not "show");
        Assert.IsFalse((bool)(await api.ActOnWorkItemAsync("p1", "task", Parser, new JsonObject { ["action"] = "remove" }, default))!["ok"]!);
        Assert.IsFalse((bool)(await api.ActOnWorkItemAsync("p1", "plan", "ready", new JsonObject { ["action"] = "dismiss" }, default))!["ok"]!);
        Assert.IsNull(await api.ActOnWorkItemAsync("hidden", "task", Parser, new JsonObject { ["action"] = "dismiss" }, default));
        Assert.AreEqual(calls, alta.Calls.Count(static call => call.Args[0] is "task" or "plan" && call.Args[1] is not "show"));
    }

    [TestMethod]
    public async Task AStart_CreatesASessionInASpaceOfThePlugin_ThenGivesItTheItem()
    {
        var alta = Alta()
            .Answer($"task show {Parser} --project p1", Task(Parser, "p1"))
            .Answer("task show doing --project p1", Task("doing", "p1", status: "in-progress", session: "runner"))
            .Answer("task show closed --project p1", Task("closed", "p1", status: "done"))
            .Answer("session status runner", FakeAlta.Status("runner", "p1", "personal"))
            .Answer("session create", new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-1" })
            .Answer("task give", new JsonObject { ["type"] = "alta.task.given", ["id"] = Parser, ["sessionId"] = "new-1" });
        var api = Api(alta);

        var started = await api.StartWorkItemAsync("p1", "task", Parser,
            new JsonObject { ["provider"] = "codex", ["model"] = "gpt-6.1", ["reasoning"] = "high", ["prompt"] = "default", ["permissionMode"] = "acceptEdits", ["worktree"] = true }, default);

        Assert.AreEqual(("new-1", true, true), ((string?)started!["id"], started["sendError"] is null, started["error"] is null));
        CollectionAssert.AreEqual(new[] { "session", "create", "--project", "p1", "--space", "personal", "--provider", "codex", "--model", "gpt-6.1", "--reasoning", "high", "--prompt-id", "default",
            "--permission-mode", "acceptEdits", "--worktree" }, alta.CallsOf("session create").Single(), "as a new session of the phone: in a space the phone sees");
        CollectionAssert.AreEqual(new[] { "task", "give", Parser, "--project", "p1", "--session", "new-1" }, alta.CallsOf("task give").Single());
        Assert.IsEmpty(alta.CallsOf("session send"), "the prompt is the one alta writes for the item, never one of the phone");

        // A tier gives the model; what alta refuses of the item is said beside the session that was created.
        alta.Answer("task give", (_, _) => FakeAlta.Transcript(1, new JsonObject { ["type"] = "alta.error", ["message"] = "The project has no task." }));
        var refused = await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject { ["tier"] = "review" }, default);
        Assert.AreEqual(("new-1", "The project has no task."), ((string?)refused!["id"], (string?)refused["sendError"]));
        CollectionAssert.AreEqual(new[] { "session", "create", "--project", "p1", "--space", "personal", "--tier", "review" }, alta.CallsOf("session create").Last());

        // The session has the item, but its file could not be written: what alta says of it is passed on.
        alta.Answer("task give", new JsonObject { ["type"] = "alta.task.given", ["id"] = Parser, ["sessionId"] = "new-1", ["warning"] = "The file could not be written." });
        var warned = await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default);
        Assert.AreEqual(("new-1", null, "The file could not be written."), ((string?)warned!["id"], (string?)warned["sendError"], (string?)warned["warning"]));

        // Everything is checked before a session is created.
        var created = alta.CallsOf("session create").Length;
        Assert.AreEqual("Invalid tier name.", (string?)(await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject { ["tier"] = "bad_tier" }, default))!["error"]);
        Assert.AreEqual("A session already carries it out.", (string?)(await api.StartWorkItemAsync("p1", "task", "doing", new JsonObject(), default))!["error"]);
        Assert.AreEqual("It is closed: reopen it first.", (string?)(await api.StartWorkItemAsync("p1", "task", "closed", new JsonObject(), default))!["error"]);
        Assert.IsNull(await api.StartWorkItemAsync("hidden", "task", Parser, new JsonObject(), default));
        Assert.IsNull(await api.StartWorkItemAsync("p1", "task", "missing", new JsonObject(), default));
        Assert.AreEqual(created, alta.CallsOf("session create").Length);
    }

    [TestMethod]
    public async Task AnItem_IsStartedOnceAtATime_UntilItsStartSucceededOrFailed_HoweverLongThatTakes()
    {
        var clock = new ManualClock();
        var given = false;
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var giving = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var alta = Alta()
            .Answer($"task show {Parser} --project p1", (_, _) => FakeAlta.Transcript(0, Task(Parser, "p1", status: given ? "in-progress" : "pending", session: given ? "new-1" : null)))
            .Answer("session status new-1", FakeAlta.Status("new-1", "p1", "personal"))
            // The session takes its time to be created, then the item to be given to it.
            .Answer("session create", (_, _) => { creating.TrySetResult(); return created.Task; })
            .Answer("task give", (_, _) => giving.Task);
        var starts = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var api = new MobileApi(alta, new MobileSessions(alta, new FakeSpaces("personal"), new MobileLive()), clock: clock, promptPatience: TimeSpan.FromSeconds(50), workStarts: starts);
        async Task<string?> RefusalAsync(string id) => (string?)(await api.StartWorkItemAsync("p1", "task", id, new JsonObject(), default).WithinAsync(TestTime.Seconds(20)))!["error"];

        var first = api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default);
        await creating.Task.WithinAsync(TestTime.Seconds(20));
        // While its session is created: another start is told so at once.
        Assert.AreEqual("It is being started.", await RefusalAsync(Parser));
        created.SetResult(FakeAlta.Transcript(0, new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-1" }));

        // The phone stops waiting for the item to be given, and the start goes on: the item stays being started.
        await clock.TimerCreated.Task.WithinAsync(TestTime.Seconds(20));
        clock.Advance(TimeSpan.FromSeconds(50));
        var pending = await first.WithinAsync(TestTime.Seconds(20));
        Assert.AreEqual(("new-1", true), ((string?)pending!["id"], (bool?)pending["pending"]));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual("It is being started.", await RefusalAsync(Parser), "no timer ends the start of an item");
        // Nor does a server that starts again, which is given the starts under way: the plugin keeps them, not its server.
        var restarted = new MobileApi(alta, new MobileSessions(alta, new FakeSpaces("personal"), new MobileLive()), workStarts: starts);
        Assert.AreEqual("It is being started.", (string?)(await restarted.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default))!["error"]);
        Assert.AreEqual(1, alta.CallsOf("session create").Length);

        // Given: the next start finds the item with its session.
        given = true;
        giving.SetResult(FakeAlta.Transcript(0, new JsonObject { ["type"] = "alta.task.given", ["id"] = Parser, ["sessionId"] = "new-1" }));
        Assert.AreEqual("A session already carries it out.", await AfterTheStartAsync(() => RefusalAsync(Parser)));
        Assert.AreEqual(1, alta.CallsOf("session create").Length);
        Assert.AreEqual(1, alta.CallsOf("task give").Length);

        // A start that failed lets the item be started again: nothing was given.
        given = false;
        alta.Answer("session create", new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-2" })
            .Answer("task give", (_, _) => FakeAlta.Transcript(1, new JsonObject { ["type"] = "alta.error", ["message"] = "The session takes no prompt." }));
        var failed = await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default).WithinAsync(TestTime.Seconds(20));
        Assert.AreEqual(("new-2", "The session takes no prompt."), ((string?)failed!["id"], (string?)failed["sendError"]));
        var again = await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default).WithinAsync(TestTime.Seconds(20));
        Assert.AreEqual("The session takes no prompt.", (string?)again!["sendError"], "started again, not told that it is being started");
        // A refusal before anything is created ends the start as well.
        Assert.AreEqual("Invalid tier name.", (string?)(await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject { ["tier"] = "bad_tier" }, default))!["error"]);
        alta.Answer("session create", (_, _) => FakeAlta.Transcript(1, new JsonObject { ["type"] = "alta.error", ["message"] = "No model provider is enabled." }));
        Assert.AreEqual("No model provider is enabled.", await RefusalAsync(Parser));
        Assert.AreEqual("No model provider is enabled.", await RefusalAsync(Parser));

        // The end of the command releases the item just after the command answered: asked until the answer is another one.
        static async Task<string?> AfterTheStartAsync(Func<Task<string?>> ask)
        {
            using var limit = new CancellationTokenSource(TestTime.Seconds(20));
            while (true)
            {
                if (await ask() is not "It is being started." and var answer) return answer;
                await System.Threading.Tasks.Task.Delay(10, limit.Token);
            }
        }
    }

    // The projects of the space of the plugin: p1 and p2. A project `hidden` is of another space, which the plugin does not list.
    private static FakeAlta Alta() => new FakeAlta()
        .Answer("project list --detailed --space personal", FakeAlta.Project("p1", "Parser", "C:\\code\\parser", "personal"), FakeAlta.Project("p2", "Site", "C:\\code\\site", "personal"));

    private static MobileApi Api(FakeAlta alta) => new(alta, new MobileSessions(alta, new FakeSpaces("personal"), new MobileLive()));

    private static JsonObject Task(string id, string projectId, string status = "pending", string kind = "problem", string? session = null, string[]? tags = null, string? markdown = null)
    {
        var record = new JsonObject
        {
            ["type"] = "alta.task", ["id"] = id, ["shortId"] = id[^4..], ["projectId"] = projectId, ["project"] = projectId, ["title"] = "Title of " + id, ["kind"] = kind, ["status"] = status,
            ["summary"] = "Summary of " + id, ["created"] = "2026-11-08", ["file"] = $".alta/tasks/{id}.md",
        };
        if (session is not null) record["sessionId"] = session;
        if (tags is not null) record["tags"] = new JsonArray([.. tags.Select(static tag => (JsonNode)tag)]);
        if (markdown is not null) record["markdown"] = markdown;
        return record;
    }

    private static JsonObject Plan(string id, string projectId, string status, string? markdown = null, bool truncated = false)
    {
        var record = new JsonObject
        {
            ["type"] = "alta.plan", ["id"] = id, ["projectId"] = projectId, ["project"] = projectId, ["title"] = "Title of " + id, ["status"] = status, ["created"] = "2026-11-20",
            ["file"] = $".alta/plans/{id}.md",
        };
        if (markdown is not null) record["markdown"] = markdown;
        if (truncated) record["truncated"] = true;
        return record;
    }
}
