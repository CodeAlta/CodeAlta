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
        var asked = alta.Calls.Skip(calls).Select(static call => string.Join(' ', call.Args)).Where(static line => line.StartsWith("task", StringComparison.Ordinal) || line.StartsWith("plan", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(new[] { "task list --project p2", "plan list --project p2" }, asked);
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

        // `show` reads a name without its `.md`, which is another plan: the phone is given the item it asked for, or none.
        alta.Answer("plan show release.md --project p1", Plan("release", "p1", "approved"));
        Assert.IsNull(await api.WorkItemAsync("p1", "plan", "release.md", default), "never another item than the one named");
        Assert.IsNull(await api.ActOnWorkItemAsync("p1", "plan", "release.md", new JsonObject { ["action"] = "complete" }, default));
        Assert.IsEmpty(alta.CallsOf("plan status"));
        // A task is also named by its short id.
        alta.Answer("task show p53b --project p1", Task(Parser, "p1"));
        Assert.AreEqual(Parser, (string?)(await api.WorkItemAsync("p1", "task", "p53b", default))!["item"]!["id"]);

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
        var refused = await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject { ["tier"] = "quick" }, default);
        Assert.AreEqual(("new-1", "The project has no task."), ((string?)refused!["id"], (string?)refused["sendError"]));
        CollectionAssert.AreEqual(new[] { "session", "create", "--project", "p1", "--space", "personal", "--tier", "quick" }, alta.CallsOf("session create").Last());

        // Everything is checked before a session is created.
        var created = alta.CallsOf("session create").Length;
        Assert.AreEqual("Unknown tier.", (string?)(await api.StartWorkItemAsync("p1", "task", Parser, new JsonObject { ["tier"] = "huge" }, default))!["error"]);
        Assert.AreEqual("A session already carries it out.", (string?)(await api.StartWorkItemAsync("p1", "task", "doing", new JsonObject(), default))!["error"]);
        Assert.AreEqual("It is closed: reopen it first.", (string?)(await api.StartWorkItemAsync("p1", "task", "closed", new JsonObject(), default))!["error"]);
        Assert.IsNull(await api.StartWorkItemAsync("hidden", "task", Parser, new JsonObject(), default));
        Assert.IsNull(await api.StartWorkItemAsync("p1", "task", "missing", new JsonObject(), default));
        Assert.AreEqual(created, alta.CallsOf("session create").Length);
    }

    [TestMethod]
    public async Task TwoStartsOfAnItem_StartItOnce()
    {
        var given = false;
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var alta = Alta()
            .Answer($"task show {Parser} --project p1", (_, _) => FakeAlta.Transcript(0, Task(Parser, "p1", status: given ? "in-progress" : "pending", session: given ? "new-1" : null)))
            .Answer("session status new-1", FakeAlta.Status("new-1", "p1", "personal"))
            // The session takes its time to be created: the second start arrives meanwhile.
            .Answer("session create", (_, _) => { creating.TrySetResult(); return created.Task; })
            .Answer("task give", (_, _) => { given = true; return FakeAlta.Transcript(0); });
        var api = Api(alta);

        var first = api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default);
        await creating.Task.WithinAsync(TestTime.Seconds(20));
        var second = api.StartWorkItemAsync("p1", "task", Parser, new JsonObject(), default);
        created.SetResult(FakeAlta.Transcript(0, new JsonObject { ["type"] = "alta.session.created", ["sessionId"] = "new-1" }));

        Assert.AreEqual("new-1", (string?)(await first.WithinAsync(TestTime.Seconds(20)))!["id"]);
        Assert.AreEqual("A session already carries it out.", (string?)(await second.WithinAsync(TestTime.Seconds(20)))!["error"]);
        Assert.AreEqual(1, alta.CallsOf("session create").Length);
        Assert.AreEqual(1, alta.CallsOf("task give").Length);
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
