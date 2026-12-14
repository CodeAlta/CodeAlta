using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.WorkItems;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime.Prompts;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The tasks and the plans as the application has them: the `alta task` and `alta plan` commands of a session,
/// and the service the page lists, reads and decides them through, over the same files.
/// </summary>
[TestClass]
public sealed class WorkItemHostTests
{
    private const string Epoch = "8f2f3b3c-0f6e-4d0b-9c1e-2f1d5f6f7a10";
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    [TestMethod]
    public async Task ASandboxedSession_ReachesTheTasksAndPlansOfItsOwnProjectAlone()
    {
        await using var fixture = await Fixture.CreateAsync(sandboxed: true);
        Assert.AreEqual(AltaExitCodes.Success, (await fixture.Run(["task", "list"])).Code, "its own project");
        foreach (var arguments in new[] { new[] { "task", "list", "--project", fixture.Other.Id }, ["plan", "list", "--all"], ["plan", "show", "x", "--project", fixture.Other.Id] })
        {
            var (code, records, text) = await fixture.Run(arguments);
            Assert.AreEqual(AltaExitCodes.PolicyDenied, code, text);
            Assert.AreEqual("sandbox.projectDenied", records.First(static record => record.GetProperty("type").GetString() == "alta.error").GetProperty("code").GetString(), text);
        }
    }

    [TestMethod]
    public async Task ASession_ProposesATask_AndThePageShowsItToThatSession()
    {
        await using var fixture = await Fixture.CreateAsync();
        var notices = 0;
        fixture.Items.Changed += () => notices++;

        var created = await fixture.One("alta.task.created", ["task", "create", "--title", "Report why a probe failed", "--kind", "gap", "--summary", "The page says nothing.", "--stdin"],
            "## Why\nNothing is shown.\n");

        var id = Text(created, "id")!;
        Assert.AreEqual(("pending", "gap", fixture.Project.Id), (Text(created, "status"), Text(created, "kind"), Text(created, "projectId")));
        Assert.AreEqual(".alta/tasks/" + id + ".md", Text(created, "file"));
        StringAssert.Contains(Text(created, "nextStep"), "Do not start it yourself");
        Assert.AreEqual(1, notices, "The page is told at once.");

        var listed = await fixture.Rpc.ListAsync(new(Epoch), default);
        var project = listed.Projects.Single();
        Assert.AreEqual(("ok", fixture.Project.Id), (listed.Status, project.ProjectId));
        var row = project.Tasks.Single();
        Assert.AreEqual((id, "task", "Report why a probe failed", "The page says nothing.", "gap", "pending", "session-of-the-user"),
            (row.Id, row.Kind, row.Title, row.Summary, row.Category, row.Status, row.ProposedBy));
        Assert.IsFalse(row.Acknowledged);
        // When its file was last written: the `#` picker of a prompt lists the most recent first.
        var written = File.GetLastWriteTimeUtc(Path.Combine(fixture.Project.ProjectPath, row.File));
        Assert.AreEqual(new DateTimeOffset(written, TimeSpan.Zero), row.Updated);
        Assert.AreEqual(("delete", "worktree", true), (listed.Settings!.CompletedTasks, listed.Settings.Start, listed.Settings.Propose));

        var text = await fixture.Rpc.ReadAsync(new(Epoch, fixture.Project.Id, "task", id), default);
        Assert.AreEqual(("ok", "## Why\nNothing is shown.\n", false), (text.Status, text.Markdown, text.Truncated));

        // The other project has nothing, and a request for it says so without reading this one.
        Assert.IsEmpty((await fixture.Rpc.ListAsync(new(Epoch, [fixture.Other.Id]), default)).Projects);
        Assert.HasCount(1, (await fixture.Rpc.ListAsync(new(Epoch, [fixture.Other.Id, fixture.Project.Id, "unknown"]), default)).Projects);
    }

    [TestMethod]
    public async Task ThePage_GetsEveryOpenItem_WhenNewerClosedOnesPassTheLimit()
    {
        await using var fixture = await Fixture.CreateAsync();
        var tasks = Path.Combine(fixture.Project.ProjectPath, ".alta", "tasks");
        var plans = Path.Combine(fixture.Project.ProjectPath, ".alta", "plans");
        Directory.CreateDirectory(tasks);
        Directory.CreateDirectory(plans);
        // The open items are the oldest: the list is the newest first, and the closed ones fill its start.
        File.WriteAllText(Path.Combine(tasks, "2026-01-01-pending-aaaa.md"), WorkItemFiles.SerializeTask("Pending", "gap", WorkTaskStatus.Pending, "2026-01-01", null, "Body."));
        File.WriteAllText(Path.Combine(tasks, "2026-01-01-later-bbbb.md"), WorkItemFiles.SerializeTask("Later", "gap", WorkTaskStatus.Later, "2026-01-01", null, "Body."));
        File.WriteAllText(Path.Combine(plans, "2026-01-01-ready.md"), "---\ntitle: Ready\nstatus: approved\n---\n\nBody.\n");
        var closed = WorkItemsService.MaximumClosedRows + 5;
        for (var i = 0; i < closed; i++)
        {
            var status = i % 2 == 0 ? WorkTaskStatus.Done : WorkTaskStatus.Dismissed;
            File.WriteAllText(Path.Combine(tasks, $"2026-02-01-closed-{i:D3}-cc{i % 10}c.md"), WorkItemFiles.SerializeTask("Closed", "gap", status, "2026-02-01", null, "Body."));
            File.WriteAllText(Path.Combine(plans, $"2026-02-01-done-{i:D3}.md"), "---\ntitle: Done\nstatus: done\n---\n\nBody.\n");
        }

        var project = (await fixture.Rpc.ListAsync(new(Epoch, [fixture.Project.Id]), default)).Projects.Single();
        CollectionAssert.AreEquivalent(new[] { "2026-01-01-pending-aaaa", "2026-01-01-later-bbbb" },
            project.Tasks.Where(static row => row.Status is "pending" or "later").Select(static row => row.Id).ToArray());
        Assert.AreEqual(WorkItemsService.MaximumClosedRows, project.Tasks.Count(static row => row.Status is "done" or "dismissed"));
        Assert.AreEqual("2026-01-01-ready", project.Plans.Single(static row => row.Status != "done").Id);
        Assert.AreEqual(WorkItemsService.MaximumClosedRows, project.Plans.Count(static row => row.Status == "done"));
        Assert.IsTrue(project.Truncated, "Closed items were left out.");
    }

    [TestMethod]
    public async Task Tags_AreTheUsers_AndAgentsApplyThemToTasks()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (items, project) = (fixture.Items, fixture.Project);
        Assert.AreEqual("0", Text(await fixture.One("alta.tag.summary", ["tag", "list"]), "count"));
        var (refused, _, why) = await fixture.Run(["task", "create", "--title", "Untagged", "--tag", "mobile", "--content", "Body."]);
        Assert.AreEqual(AltaExitCodes.Usage, refused, "A task cannot have a tag the project does not have.");
        StringAssert.Contains(why, "Only the user creates tags");

        Assert.AreEqual(WorkTagChange.Done, items.SetTag(project, "mobile", "The phone app."));
        Assert.AreEqual(WorkTagChange.Done, items.SetTag(project, "CI", null));
        var tagged = await fixture.One("alta.task.created", ["task", "create", "--title", "Tagged", "--tag", "mobile", "--tag", "ci", "--content", "Body."]);
        var shortId = Text(tagged, "shortId")!;
        Assert.AreEqual("[\"mobile\",\"ci\"]", Text(tagged, "tags"));
        var plain = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "Plain", "--content", "Body."]), "id")!;
        (refused, _, why) = await fixture.Run(["task", "create", "--title", "Unknown", "--tag", "desktop", "--content", "Body."]);
        Assert.AreEqual(AltaExitCodes.Usage, refused);
        StringAssert.Contains(why, "Its tags are: ci, mobile");

        var (_, listed, _) = await fixture.Run(["tag", "list"]);
        CollectionAssert.AreEqual(new[] { "mobile:The phone app.:1", "ci::1" },
            Of(listed, "alta.tag").Select(static tag => $"{Text(tag, "name")}:{Text(tag, "description")}:{Text(tag, "openTasks")}").ToArray());
        var (_, filtered, _) = await fixture.Run(["task", "list", "--tag", "#Mobile"]);
        Assert.AreEqual(shortId, Text(Of(filtered, "alta.task").Single(), "shortId"));

        Assert.AreEqual("[\"ci\",\"mobile\"]", Text(await fixture.One("alta.task.tagged", ["task", "tag", plain[^4..], "--add", "ci", "--add", "mobile", "--remove", "none"]), "tags"));
        Assert.AreEqual("[\"ci\"]", Text(await fixture.One("alta.task.tagged", ["task", "tag", plain[^4..], "--remove", "mobile"]), "tags"));
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["task", "tag", plain[^4..], "--add", "desktop"])).Code);

        // Renaming and deleting change the tags file and every task that has the tag.
        Assert.AreEqual(WorkTagChange.Exists, items.RenameTag(project, "mobile", "ci"));
        Assert.AreEqual(WorkTagChange.NotFound, items.RenameTag(project, "desktop", "web"));
        Assert.AreEqual(WorkTagChange.Done, items.RenameTag(project, "mobile", "phone"));
        Assert.AreEqual(WorkTagChange.Done, items.DeleteTag(project, "ci"));
        CollectionAssert.AreEqual(new[] { "phone" }, items.FindTasks(project, shortId).Single().Tags.ToArray());
        Assert.AreEqual(0, items.FindTasks(project, plain[^4..]).Single().Tags.Count);
        var file = File.ReadAllText(Path.Combine(project.ProjectPath, ".alta", "tags.yaml"));
        StringAssert.Contains(file, "  phone: \"The phone app.\"\n");
        Assert.IsFalse(file.Contains("ci:", StringComparison.Ordinal), file);

        // A tag written on a task by hand is a tag of the project, not listed in its file until the user describes it.
        Assert.IsTrue(items.SetTaskTags(project, plain, ["handmade"]));
        Assert.IsFalse(items.ListTags(project).Tags.Single(tag => tag.Name == "handmade").Listed);
        Assert.AreEqual(WorkTagChange.Done, items.SetTag(project, "handmade", "Written by hand."));
        Assert.IsTrue(items.ListTags(project).Tags.Single(tag => tag.Name == "handmade").Listed);

        Assert.AreEqual(WorkTagChange.Done, items.SetTagDeclined(project, "ci-noise", declined: true));
        Assert.AreEqual("[\"ci-noise\"]", Text(await fixture.One("alta.tag.summary", ["tag", "list"]), "declined"));
        Assert.AreEqual(WorkTagChange.Done, items.SetTag(project, "ci-noise", null));
        Assert.AreEqual(0, items.ListTags(project).Declined.Count, "A declined name the user creates is no longer declined.");

        // A tags file that cannot be read is not written over.
        File.WriteAllText(Path.Combine(project.ProjectPath, ".alta", "tags.yaml"), "tags: [unclosed\n  - : :");
        Assert.AreEqual(WorkTagChange.Failed, items.SetTag(project, "new", null));
        Assert.AreEqual("tags: [unclosed\n  - : :", File.ReadAllText(Path.Combine(project.ProjectPath, ".alta", "tags.yaml")));
    }

    [TestMethod]
    public async Task TagProposals_WaitForTheUser_WhoAppliesOrDismissesThem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (items, project) = (fixture.Items, fixture.Project);
        var ids = new List<string>();
        foreach (var title in new[] { "One", "Two", "Three", "Four" })
        {
            ids.Add(Text(await fixture.One("alta.task.created", ["task", "create", "--title", title, "--content", "Body."]), "id")!);
        }

        var shortIds = ids.Select(static id => id[^4..]).ToArray();
        Assert.AreEqual(WorkTagChange.Done, items.SetTag(project, "mobile", "The phone app."));
        Assert.IsTrue(items.SetTaskTags(project, ids[3], ["mobile"]));

        // A session found the tasks a tag fits: the ones that have it already are left out, and nothing is tagged yet.
        var found = await fixture.One("alta.tag.matches", ["tag", "matches", "mobile", "--stdin"], $"{shortIds[0]} the phone app\n- {shortIds[1]}: its server\n{shortIds[3]} already");
        Assert.AreEqual($"[\"{ids[0]}\",\"{ids[1]}\"]", Text(found, "tasks"));
        Assert.AreEqual(0, items.GetTask(project, ids[0])!.Tags.Count);
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["tag", "matches", "desktop", "--task", shortIds[0]])).Code, "only an existing tag");
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["tag", "matches", "mobile", "--task", "zzzz"])).Code, "only open tasks");
        // Every task named has the tag already: nothing is given to the user, and the proposal that waits stays as it is.
        var (allTagged, _, allTaggedWhy) = await fixture.Run(["tag", "matches", "mobile", "--task", shortIds[3]]);
        Assert.AreEqual(AltaExitCodes.Usage, allTagged);
        StringAssert.Contains(allTaggedWhy, "already has the tag 'mobile'");
        CollectionAssert.AreEqual(new[] { ids[0], ids[1] }, items.ListTagProposals(project.Id).Single().Tasks.Select(static match => match.TaskId).ToArray());

        // The page lists the proposal and applies it to the tasks the user kept.
        var listed = (await fixture.Rpc.ListAsync(new(Epoch, [project.Id]), default)).Projects.Single().TagProposals!.Single();
        Assert.AreEqual(("mobile", false, "the phone app"), (listed.Name, listed.NewTag, listed.Tasks[0].Reason));
        Assert.AreEqual("ok", (await fixture.Rpc.TagAsync(new(Epoch, project.Id, "apply", "mobile", null, [ids[1]]), default)).Status);
        CollectionAssert.AreEqual(new[] { "mobile" }, items.GetTask(project, ids[1])!.Tags.ToArray());
        Assert.AreEqual(0, items.GetTask(project, ids[0])!.Tags.Count, "a task the user unticked is not tagged");
        Assert.AreEqual(0, items.ListTagProposals(project.Id).Count);

        // A new tag needs three open tasks, and is not a tag before the user creates it.
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["tag", "propose", "--name", "parser", "--description", "The parser.", "--task", shortIds[0], "--task", shortIds[1]])).Code);
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["tag", "propose", "--name", "mobile", "--description", "Again.", "--task", shortIds[0]])).Code, "an existing tag is given, not proposed");
        var proposed = await fixture.One("alta.tag.proposed", ["tag", "propose", "--name", "parser", "--description", "The parser of the files.", "--task", shortIds[0], "--task", shortIds[1], "--task", shortIds[2]]);
        Assert.AreEqual("parser", Text(proposed, "name"));
        Assert.IsTrue(items.ListTags(project).Tags.All(static tag => tag.Name != "parser"));
        Assert.AreEqual(AltaExitCodes.PolicyDenied, (await fixture.Run(["tag", "propose", "--name", "lexer", "--description", "The lexer.", "--task", shortIds[0], "--task", shortIds[1], "--task", shortIds[2]])).Code,
            "one new tag of a session waits at a time");

        // Applied: the tag is created with the description the user left, and given to the tasks kept.
        Assert.AreEqual("ok", (await fixture.Rpc.TagAsync(new(Epoch, project.Id, "apply", "parser", "Parsing files.", [ids[0], ids[2]]), default)).Status);
        Assert.AreEqual("Parsing files.", items.ListTags(project).Tags.Single(static tag => tag.Name == "parser").Description);
        CollectionAssert.AreEqual(new[] { "parser" }, items.GetTask(project, ids[2])!.Tags.ToArray());

        // Dismissed: a new tag is declined, and no agent proposes it again.
        await fixture.One("alta.tag.proposed", ["tag", "propose", "--name", "lexer", "--description", "The lexer.", "--task", shortIds[0], "--task", shortIds[1], "--task", shortIds[2]]);
        Assert.AreEqual("ok", (await fixture.Rpc.TagAsync(new(Epoch, project.Id, "dismiss", "lexer"), default)).Status);
        CollectionAssert.Contains(items.ListTags(project).Declined.ToArray(), "lexer");
        Assert.AreEqual(AltaExitCodes.PolicyDenied, (await fixture.Run(["tag", "propose", "--name", "lexer", "--description", "The lexer.", "--task", shortIds[0], "--task", shortIds[1], "--task", shortIds[2]])).Code);

        // Finding the tasks of a tag starts a session with what the tag is for.
        var find = await fixture.Rpc.TagAsync(new(Epoch, project.Id, "find", "mobile"), default);
        Assert.AreEqual(("ok", "finder-session"), (find.Status, find.SessionId));
        Assert.AreEqual(("mobile", "The phone app."), fixture.Runner.Finds.Single());
        Assert.AreEqual("not_found", (await fixture.Rpc.TagAsync(new(Epoch, project.Id, "find", "desktop"), default)).Status);
        StringAssert.Contains(WorkItemPrompts.ForTagMatches("mobile", "The phone app."), "alta tag matches mobile --stdin");
        // Without a description the session goes by the name, and finds nothing when the name is not clear.
        StringAssert.Contains(WorkItemPrompts.ForTagMatches("v2", null), "go by its name. When the name does not say clearly what the tag covers, say so and run nothing.");
    }

    [TestMethod]
    public async Task TaskCommands_ListStartCompleteAndSetAside()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "First", "--content", "Body one."]), "id")!;
        var second = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "Second", "--kind", "problem", "--content", "Body two."]), "id")!;

        var (_, listed, _) = await fixture.Run(["task", "list"]);
        CollectionAssert.AreEquivalent(new[] { first, second }, Of(listed, "alta.task").Select(static record => Text(record, "id")).ToArray());
        Assert.AreEqual("2", Text(Of(listed, "alta.task.summary").Single(), "count"));

        var shown = await fixture.One("alta.task", ["task", "show", first + ".md"]);
        Assert.AreEqual("Body one.", Text(shown, "markdown"));

        // Each task is listed with its short id, which the commands take in place of its id.
        var shortId = first[^4..];
        Assert.AreEqual(shortId, Text(Of(listed, "alta.task").Single(record => Text(record, "id") == first), "shortId"));
        Assert.AreEqual(first, Text(await fixture.One("alta.task", ["task", "show", shortId]), "id"));
        File.Copy(Path.Combine(fixture.Project.ProjectPath, ".alta", "tasks", first + ".md"), Path.Combine(fixture.Project.ProjectPath, ".alta", "tasks", "2026-01-01-twin-" + shortId + ".md"));
        var (ambiguous, _, why) = await fixture.Run(["task", "start", shortId]);
        Assert.AreEqual(AltaExitCodes.Usage, ambiguous, "A short id that two tasks share names neither.");
        StringAssert.Contains(why, "2026-01-01-twin-" + shortId);
        File.Delete(Path.Combine(fixture.Project.ProjectPath, ".alta", "tasks", "2026-01-01-twin-" + shortId + ".md"));

        Assert.AreEqual("in-progress", Text(await fixture.One("alta.task.changed", ["task", "start", first]), "status"));
        Assert.AreEqual("session-of-the-user", fixture.Items.GetLink(fixture.Project.Id, "task", first)!.Runner);
        Assert.AreEqual("in-progress", Text(await fixture.One("alta.task", ["task", "show", first]), "status"));
        // The session that proposed the task started it: its card stays, saying so, until the user puts it away.
        Assert.IsFalse(fixture.Items.GetLink(fixture.Project.Id, "task", first)!.Acknowledged);
        // Another session that starts a task puts its card away: the session that proposed it no longer offers it.
        Assert.AreEqual(AltaExitCodes.Success, (await fixture.Run(["task", "start", second],
            caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "another-session", SourceProjectId = fixture.Project.Id })).Code);
        Assert.IsTrue(fixture.Items.GetLink(fixture.Project.Id, "task", second)!.Acknowledged);

        Assert.AreEqual("later", Text(await fixture.One("alta.task.changed", ["task", "later", second]), "status"));
        var (_, later, _) = await fixture.Run(["task", "list", "--status", "later"]);
        Assert.AreEqual(second, Text(Of(later, "alta.task").Single(), "id"));
        Assert.AreEqual("pending", Text(await fixture.One("alta.task.changed", ["task", "reopen", second]), "status"));

        var completed = await fixture.One("alta.task.changed", ["task", "complete", first]);
        Assert.AreEqual(("done", "False"), (Text(completed, "status"), Text(completed, "kept")));
        Assert.IsNull(fixture.Items.GetTask(fixture.Project, first));
        Assert.AreEqual("removed", Text(await fixture.One("alta.task.changed", ["task", "dismiss", second]), "status"));

        // What is wrong is said, with what to do.
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["task", "complete", first])).Code);
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["task", "create", "--title", "No description"])).Code);
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["task", "create", "--title", "Wrong kind", "--kind", "feature", "--content", "Body."])).Code);
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["task", "list", "--status", "someday"])).Code);
        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["task", "start", "x"], caller: new AltaCallerIdentity { Kind = "mcp", SourceProjectId = fixture.Project.Id })).Code);
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["task", "list", "--project", "no-such-project"])).Code);
    }

    [TestMethod]
    public async Task ASession_IsToldWhenItMayNotPropose()
    {
        await using var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < WorkItemService.MaximumProposals; index++) await fixture.One("alta.task.created", ["task", "create", "--title", "Task " + index, "--content", "Body."]);

        var (code, _, text) = await fixture.Run(["task", "create", "--title", "One too many", "--content", "Body."]);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, code);
        StringAssert.Contains(text, "task.tooManyProposals");

        fixture.Items.SaveSettings(WorkItemSettings.Default with { Propose = false });
        var (denied, _, why) = await fixture.Run(["task", "create", "--title", "Not now", "--content", "Body."], caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "another-session", SourceProjectId = fixture.Project.Id });
        Assert.AreEqual(AltaExitCodes.PolicyDenied, denied);
        StringAssert.Contains(why, "task.proposalsDisabled");
        StringAssert.Contains(why, "mention the finding in your answer");
    }

    [TestMethod]
    public async Task PlanCommands_ListReadAndApprove_AndTheApprovedPlanIsShownToItsSession()
    {
        await using var fixture = await Fixture.CreateAsync();
        var plans = Directory.CreateDirectory(Path.Combine(fixture.Project.ProjectPath, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(plans, "2026-06-03-old.md"), "# Old plan\n\n- Status: Completed\n- Created: 2026-06-03\n");
        File.WriteAllText(Path.Combine(plans, "2026-10-07-new.md"), "---\ntitle: New plan\nstatus: draft\ncreated: 2026-10-07\nsummary: What it does.\n---\n\n# New plan\n\nText.\n");

        var (_, open, _) = await fixture.Run(["plan", "list"]);
        Assert.AreEqual("2026-10-07-new", Text(Of(open, "alta.plan").Single(), "id"), "A plan that is done is not one to list by default.");
        var (_, all, _) = await fixture.Run(["plan", "list", "--status", "all"]);
        Assert.HasCount(2, Of(all, "alta.plan"));

        var shown = await fixture.One("alta.plan", ["plan", "show", "2026-10-07-new"]);
        Assert.AreEqual(("New plan", "draft", "# New plan\n\nText.\n"), (Text(shown, "title"), Text(shown, "status"), Text(shown, "markdown")));

        var approved = await fixture.One("alta.plan.changed", ["plan", "status", "2026-10-07-new", "approved"]);
        Assert.AreEqual("approved", Text(approved, "status"));
        StringAssert.Contains(Text(approved, "nextStep"), "Do not start the work");
        StringAssert.Contains(File.ReadAllText(Path.Combine(plans, "2026-10-07-new.md")), "status: approved");

        var row = (await fixture.Rpc.ListAsync(new(Epoch), default)).Projects.Single().Plans.First();
        Assert.AreEqual(("2026-10-07-new", "plan", "approved", "session-of-the-user"), (row.Id, row.Kind, row.Status, row.ProposedBy));
        var old = (await fixture.Rpc.ListAsync(new(Epoch), default)).Projects.Single().Plans.Last();
        Assert.AreEqual(("Old plan", "done", (string?)null), (old.Title, old.Status, old.StatusText));

        await fixture.One("alta.plan.changed", ["plan", "status", "2026-10-07-new", "in-progress"]);
        Assert.AreEqual("session-of-the-user", fixture.Items.GetLink(fixture.Project.Id, "plan", "2026-10-07-new")!.Runner);
        await fixture.One("alta.plan.changed", ["plan", "status", "2026-10-07-new", "done"]);
        Assert.IsNull(fixture.Items.GetLink(fixture.Project.Id, "plan", "2026-10-07-new")!.Runner);

        Assert.AreEqual(AltaExitCodes.Usage, (await fixture.Run(["plan", "status", "2026-10-07-new", "finished"])).Code);
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["plan", "show", "missing"])).Code);
        await fixture.One("alta.plan.removed", ["plan", "remove", "2026-06-03-old"]);
        Assert.IsFalse(File.Exists(Path.Combine(plans, "2026-06-03-old.md")));

        // A user who does not keep completed plans: the plan that is done goes, and the agent is told.
        fixture.Items.SaveSettings(WorkItemSettings.Default with { CompletedPlans = WorkItemClosing.Delete });
        Assert.IsTrue(fixture.Items.SetPlanStatus(fixture.Project, "2026-10-07-new", WorkPlanStatus.InProgress));
        var gone = await fixture.One("alta.plan.removed", ["plan", "status", "2026-10-07-new", "done"]);
        Assert.AreEqual("done", Text(gone, "status"));
        StringAssert.Contains(Text(gone, "message"), "Its file was deleted");
        Assert.IsFalse(File.Exists(Path.Combine(plans, "2026-10-07-new.md")));
    }

    [TestMethod]
    public async Task ThePage_SeesWhatAnItemRunsWith_AndStartsItWithWhatTheUserChose()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = fixture.Items.CreateTask(fixture.Project, new WorkTaskDraft("A task", null, null, "Body."), "session-of-the-user", new WorkItemSelection("codex", "gpt-a", "high")).Task!.Id;
        var plain = fixture.Items.CreateTask(fixture.Project, new WorkTaskDraft("Another task", null, null, "Body."), null).Task!.Id;

        var rows = (await fixture.Rpc.ListAsync(new(Epoch), default)).Projects.Single().Tasks;
        Assert.AreEqual(new WorkItemRunsWith("codex", "gpt-a", "high"), rows.Single(row => row.Id == id).RunsWith);
        Assert.IsNull(rows.Single(row => row.Id == plain).RunsWith, "Nothing is known: the page proposes the default.");

        Task<WorkItemActionResponse> Start(string? provider, string? model = null, string? effort = null)
            => fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", ProviderId: provider, ModelId: model, ReasoningEffort: effort), default);

        // Nothing chosen: the runner takes what is recorded with the item, then the defaults.
        Assert.AreEqual("ok", (await Start(null)).Status);
        Assert.IsNull(fixture.Runner.Asked.Single());
        Assert.AreEqual("ok", (await Start("anthropic", "claude", "low")).Status);
        Assert.AreEqual(new WorkItemSelection("anthropic", "claude", "low"), fixture.Runner.Asked[^1]);
        Assert.AreEqual("ok", (await Start("anthropic")).Status);
        Assert.AreEqual(new WorkItemSelection("anthropic"), fixture.Runner.Asked[^1]);

        // A model is of a provider, an effort of a model, and none of them is a control character away from another.
        Assert.AreEqual("invalid_request", (await Start(null, "claude")).Status);
        Assert.AreEqual("invalid_request", (await Start("anthropic", null, "low")).Status);
        Assert.AreEqual("invalid_request", (await Start("anthro\npic")).Status);
        Assert.HasCount(3, fixture.Runner.Asked);
        Assert.IsTrue(fixture.Runner.Settings.All(static settings => settings is null), "Nothing chosen besides the model: the defaults.");

        // The permission mode, the review and the sandbox of the form of the Agent chip go with the start.
        Assert.AreEqual("ok", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", AgentPromptId: "plan", PermissionMode: "acceptEdits",
            ReviewBeforeCommit: true, Sandbox: "off"), default)).Status);
        Assert.AreEqual(new SessionStartSettings("plan", "acceptEdits", true, "off"), fixture.Runner.Settings[^1]);
        Assert.AreEqual("invalid_request", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", Sandbox: "of\nf"), default)).Status);

        // A tier, or Adaptive at a level, gives the model, with the agent the user chose.
        Assert.AreEqual("ok", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_worktree", AgentPromptId: "orchestrator", Tier: "complex"), default)).Status);
        Assert.AreEqual(new SessionStartSettings("orchestrator", null, null, null) { Tier = new(ModelTier.Complex, false, null) }, fixture.Runner.Settings[^1]);
        Assert.IsNull(fixture.Runner.Asked[^1]);
        Assert.AreEqual("ok", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", Tier: "adaptive:high"), default)).Status);
        Assert.AreEqual(new SessionStartSettings(null, null, null, null) { Tier = new(null, true, AdaptiveLevel.High) }, fixture.Runner.Settings[^1]);
        Assert.AreEqual("ok", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", Tier: "Adaptive"), default)).Status);
        Assert.AreEqual(new SessionStartTier(null, true, null), fixture.Runner.Settings[^1]!.Tier);
        Assert.AreEqual("ok", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", Tier: "review"), default)).Status);
        Assert.AreEqual("review", fixture.Runner.Settings[^1]!.Tier?.Name);
        // The form rejects a conflicting model choice or a malformed tier name.
        Assert.AreEqual("invalid_request", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", ProviderId: "anthropic", Tier: "quick"), default)).Status);
        foreach (var invalid in new[] { "bad_tier", "adaptive:extreme", "adaptive:", "" })
            Assert.AreEqual("invalid_request", (await fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", id, "start_session", Tier: invalid), default)).Status, invalid);
    }

    [TestMethod]
    public async Task TheRunner_GivesTheStarter_WhatTheUserChoseAndWhatIsRecordedWithTheItem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = fixture.Items.CreateTask(fixture.Project, new WorkTaskDraft("A task", null, null, "Body."), "session-of-the-user", new WorkItemSelection("codex", "gpt-a", "high")).Task!.Id;
        var starter = new RecordingStarter();
        var runner = new WorkItemRunner(starter, fixture.Items);

        Assert.AreEqual("new-session", (await runner.StartAsync(fixture.Project, "task", id, worktree: false, likeSessionId: "session-1", asked: null, settings: null)).SessionId);
        Assert.AreEqual(("session-1", null, new WorkItemSelection("codex", "gpt-a", "high")), (starter.Like, starter.Model!.Asked, starter.Model.Recorded));
        Assert.AreEqual((null, null, null), (starter.Model.PermissionMode, starter.Model.ReviewBeforeCommit, starter.Model.Sandbox));
        Assert.AreEqual("new-session", fixture.Items.GetLink(fixture.Project.Id, "task", id)!.Runner);

        await runner.StartAsync(fixture.Project, "task", id, worktree: true, likeSessionId: null, asked: new("anthropic", "claude"), settings: new("reviewer", "plan", false, "strict"));
        Assert.AreEqual((null, new WorkItemSelection("anthropic", "claude"), new WorkItemSelection("codex", "gpt-a", "high")), (starter.Like, starter.Model!.Asked, starter.Model.Recorded));
        Assert.AreEqual(("reviewer", "plan", (bool?)false, "strict"), (starter.Model.AgentPromptId, starter.Model.PermissionMode, starter.Model.ReviewBeforeCommit, starter.Model.Sandbox));
        Assert.IsNull(starter.Model.Tier);

        // A tier the user chose goes to the starter, which takes the model from it.
        await runner.StartAsync(fixture.Project, "task", id, worktree: true, likeSessionId: "session-1", asked: null,
            settings: new("orchestrator", null, null, null) { Tier = new(ModelTier.Quick, false, null) });
        Assert.AreEqual(("orchestrator", new SessionStartTier(ModelTier.Quick, false, null)), (starter.Model!.AgentPromptId, starter.Model.Tier));
    }

    [TestMethod]
    public async Task ATaskSetAside_IsInProgressOnceItsWorkStarts_FromTheTabAndInItsSession()
    {
        await using var fixture = await Fixture.CreateAsync();
        var starter = new RecordingStarter();
        // The page's service over the runner of the application, with a starter that creates no real session.
        var rpc = new WorkItemsService(fixture.Items, fixture.Projects, new WorkItemRunner(starter, fixture.Items), Epoch);
        string Later(string title)
        {
            var id = fixture.Items.CreateTask(fixture.Project, new WorkTaskDraft(title, null, null, "Body."), proposedBy: null).Task!.Id;
            Assert.IsTrue(fixture.Items.SetTaskStatus(fixture.Project, id, WorkTaskStatus.Later));
            return id;
        }

        async Task<WorkItemRow> RowAsync(string id) => (await rpc.ListAsync(new(Epoch), default)).Projects.Single().Tasks.Single(row => row.Id == id);
        var (inTab, here, refused) = (Later("Started from the tab"), Later("Done in its session"), Later("Not started"));

        // Start in a new session, from the tab: the task leaves the backlog at once, with its session, and is not offered again
        // while the agent has not yet said that it does it.
        var started = await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", inTab, "start_session"), default);
        Assert.AreEqual(("ok", "new-session"), (started.Status, started.SessionId));
        Assert.AreEqual(("pending", "new-session"), ((await RowAsync(inTab)).Status, (await RowAsync(inTab)).Runner));

        // Do it in this session: the page gets the prompt and sends it, and the session may refuse it, so only the session is
        // recorded. A refusal releases it, and the task is where it was.
        Assert.AreEqual("ok", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", here, "start_here", SessionId: "session-of-the-user"), default)).Status);
        Assert.AreEqual(("later", "session-of-the-user"), ((await RowAsync(here)).Status, (await RowAsync(here)).Runner));
        Assert.AreEqual("ok", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", here, "release"), default)).Status);
        Assert.AreEqual(("later", (string?)null), ((await RowAsync(here)).Status, (await RowAsync(here)).Runner), "a refused prompt leaves the task in the backlog");
        // Taken, the page says that the work started: the same as in a new session.
        Assert.AreEqual("ok", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", here, "start_here", SessionId: "session-of-the-user"), default)).Status);
        Assert.AreEqual("invalid_request", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", here, "started"), default)).Status);
        Assert.AreEqual("ok", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", here, "started", SessionId: "session-of-the-user"), default)).Status);
        Assert.AreEqual(("pending", "session-of-the-user"), ((await RowAsync(here)).Status, (await RowAsync(here)).Runner));

        // A start that was refused starts nothing: the task stays where it was.
        starter.Problem = "No model provider is enabled.";
        Assert.AreEqual("refused", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", refused, "start_session"), default)).Status);
        Assert.AreEqual(("later", (string?)null), ((await RowAsync(refused)).Status, (await RowAsync(refused)).Runner));

        // A task whose file cannot be written still says that it is set aside: its session has it, and the user is told, since
        // it is then still offered to start.
        var stuck = Later("Cannot be written");
        var file = fixture.Items.GetTask(fixture.Project, stuck)!.Path;
        var folder = Path.GetDirectoryName(file)!;
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(folder);
        if (OperatingSystem.IsWindows()) File.SetAttributes(file, FileAttributes.ReadOnly);
        else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Where nothing keeps the file from being replaced (an administrator), there is nothing to check.
            if (!fixture.Items.SetTaskStatus(fixture.Project, stuck, WorkTaskStatus.Later) || fixture.Items.SetTaskStatus(fixture.Project, stuck, WorkTaskStatus.Pending))
            {
                Assert.Inconclusive("The file of the task could be written although it was protected.");
            }

            starter.Problem = null;
            var told = await rpc.ActAsync(new(Epoch, fixture.Project.Id, "task", stuck, "start_session"), default);
            Assert.AreEqual(("refused", "new-session"), (told.Status, told.SessionId));
            StringAssert.Contains(told.Message, "could not be written");
            Assert.AreEqual(("later", "new-session"), ((await RowAsync(stuck)).Status, (await RowAsync(stuck)).Runner));
        }
        finally
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(file, FileAttributes.Normal);
            else File.SetUnixFileMode(folder, mode);
        }

        // A plan keeps the status its file says: its session alone says that it is carried out.
        starter.Problem = null;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(WorkItemFiles.PlansDirectory(fixture.Project.ProjectPath)).FullName, "a-plan.md"), "---\ntitle: A plan\nstatus: approved\n---\n# A plan\n");
        Assert.AreEqual("ok", (await rpc.ActAsync(new(Epoch, fixture.Project.Id, "plan", "a-plan", "start_session"), default)).Status);
        var plan = (await rpc.ListAsync(new(Epoch), default)).Projects.Single().Plans.Single();
        Assert.AreEqual(("approved", "new-session"), (plan.Status, plan.Runner));
    }

    private sealed class RecordingStarter : ISessionStarter
    {
        internal string? Like { get; private set; }

        internal SessionStartModel? Model { get; private set; }

        /// <summary>Why the next starts are refused; null when they create their session.</summary>
        internal string? Problem { get; set; }

        public Task<SessionStartResult> StartAsync(ProjectDescriptor project, string title, Func<string, string> prompt, bool worktree, string? likeSessionId, string origin, SessionStartModel? model)
        {
            (Like, Model) = (likeSessionId, model);
            return Task.FromResult(Problem is null ? new SessionStartResult("new-session", null) : new SessionStartResult(null, Problem));
        }
    }

    [TestMethod]
    public async Task ThePage_DecidesAnItem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "A task", "--content", "Body."]), "id")!;
        Task<WorkItemActionResponse> Act(string action, string? value = null, string? session = null, string kind = "task", string? item = null)
            => fixture.Rpc.ActAsync(new(Epoch, fixture.Project.Id, kind, item ?? id, action, value, session, fixture.Project.ProjectPath), default);

        Assert.AreEqual("ok", (await Act("acknowledge")).Status);
        Assert.IsTrue((await fixture.Rpc.ListAsync(new(Epoch), default)).Projects.Single().Tasks.Single().Acknowledged);
        Assert.AreEqual("ok", (await Act("later")).Status);
        Assert.AreEqual("later", (await fixture.Rpc.ListAsync(new(Epoch), default)).Projects.Single().Tasks.Single().Status);
        Assert.AreEqual("ok", (await Act("reopen")).Status);

        // Started in the session that shows it: the page gets the prompt and sends it as the user would.
        var here = await Act("start_here", session: "session-of-the-user");
        Assert.AreEqual(("ok", "session-of-the-user", (string?)null), (here.Status, here.SessionId, here.AgentPromptId));
        StringAssert.Contains(here.Prompt, "# A task\n\nBody.");
        Assert.AreEqual("session-of-the-user", fixture.Items.GetLink(fixture.Project.Id, "task", id)!.Runner);
        Assert.AreEqual("ok", (await Act("release")).Status);
        Assert.IsNull(fixture.Items.GetLink(fixture.Project.Id, "task", id)!.Runner);
        Assert.AreEqual("invalid_request", (await Act("start_here")).Status, "Without a session there is nowhere to send the prompt.");

        // Started in a new session: the host creates it, with the model of the session that showed the item.
        var started = await Act("start_worktree", session: "session-of-the-user");
        Assert.AreEqual(("ok", "new-session"), (started.Status, started.SessionId));
        Assert.AreEqual((fixture.Project.Id, "task", id, true, "session-of-the-user"), fixture.Runner.Starts.Single());
        fixture.Runner.Problem = ("The worktree could not be created.", "worktree_not_repository");
        var refused = await Act("start_session");
        Assert.AreEqual(("refused", "The worktree could not be created.", "worktree_not_repository"), (refused.Status, refused.Message, refused.Reason));

        Assert.AreEqual("ok", (await Act("dismiss")).Status);
        Assert.AreEqual("not_found", (await Act("later")).Status);

        // A plan is carried out by the default agent, whatever its session was planning with.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.Project.ProjectPath, ".alta", "plans")).FullName, "plan.md"), "---\nstatus: approved\n---\n# Plan\n");
        var plan = await Act("start_here", session: "session-of-the-user", kind: "plan", item: "plan");
        Assert.AreEqual(("ok", "default"), (plan.Status, plan.AgentPromptId));
        StringAssert.StartsWith(plan.Prompt, "Execute the approved plan at `.alta/plans/plan.md`.");
        Assert.AreEqual("ok", (await Act("status", "done", kind: "plan", item: "plan")).Status);
        Assert.AreEqual("invalid_request", (await Act("status", "finished", kind: "plan", item: "plan")).Status);
        Assert.AreEqual("invalid_request", (await Act("later", kind: "plan", item: "plan")).Status, "Later is the status of a task.");
        Assert.AreEqual("ok", (await Act("remove", kind: "plan", item: "plan")).Status);

        Assert.AreEqual("invalid_request", (await Act("later", item: "../escape")).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Rpc.ActAsync(new("another", fixture.Project.Id, "task", id, "later"), default)).Status);
        Assert.AreEqual("unavailable", (await new WorkItemsService().ListAsync(new(Epoch), default)).Status);
    }

    [TestMethod]
    public async Task ThePage_SavesTheSettings_AndIsToldOfEveryChange()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var stop = new CancellationTokenSource();
        var events = fixture.Rpc.WatchAsync(new(Epoch), stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.IsTrue(await events.MoveNextAsync().AsTask().WithinAsync(Patience));
        Assert.AreEqual(0, events.Current.Revision);

        var saved = await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(false, false, "keep", "keep_for_days", "delete", "here", 7)), default);

        Assert.AreEqual(("ok", new WorkItemsSettings(false, false, "keep", "keep_for_days", "delete", "here", 7)), (saved.Status, saved.Settings));
        Assert.AreEqual(new WorkItemSettings(false, false, WorkItemClosing.Keep, WorkItemClosing.KeepForDays, WorkItemClosing.Delete, WorkItemStart.Here) { ClosedTaskDays = 7 }, fixture.Items.Settings);
        Assert.IsTrue(await events.MoveNextAsync().AsTask().WithinAsync(Patience));
        Assert.AreEqual(1, events.Current.Revision);
        Assert.AreEqual("invalid_request", (await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(true, true, "archive", "delete", "keep", "here", 14)), default)).Status);
        Assert.AreEqual("invalid_request", (await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(true, true, "keep", "delete", "keep_for_days", "here", 14)), default)).Status, "A plan is not kept for some days.");
        Assert.AreEqual("invalid_request", (await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(true, true, "keep_for_days", "delete", "keep", "here", 0)), default)).Status);

        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await events.MoveNextAsync());
        StringAssert.Contains(JsonSerializer.Serialize(saved, DesktopJsonContext.Default.WorkItemsSettingsResponse), "\"start\":\"here\"");
    }

    [TestMethod]
    public async Task ThePage_WaitsAfterASettingsChange_BeforeExpiringClosedTasks()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        await using var fixture = await Fixture.CreateAsync(time: time);
        var tasksDir = Directory.CreateDirectory(WorkItemFiles.TasksDirectory(fixture.Project.ProjectPath)).FullName;
        var path = Path.Combine(tasksDir, "2026-11-20-kept-task-aaaa.md");
        File.WriteAllText(path, "---\ntitle: Kept task\nkind: gap\nstatus: done\nclosed: 2026-11-20\ncreated: 2026-11-20\n---\n\nBody.\n");

        // Switching to keep_for_days triggers a refresh immediately with the default 14 days: the 20-day-old task stays
        // while the user edits the days, instead of vanishing before the number field can be changed.
        Assert.AreEqual("ok", (await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(true, true, "keep_for_days", "delete", "keep", "worktree", 14)), default)).Status);
        var immediate = await fixture.Rpc.ListAsync(new(Epoch, [fixture.Project.Id]), default);
        Assert.AreEqual("2026-11-20-kept-task-aaaa", immediate.Projects.Single().Tasks.Single().Id);
        Assert.IsTrue(File.Exists(path));

        // Raising the days to 30 keeps the 20-day-old task once the grace window ends; 11 days later it expires.
        Assert.AreEqual("ok", (await fixture.Rpc.SaveSettingsAsync(new(Epoch, new WorkItemsSettings(true, true, "keep_for_days", "delete", "keep", "worktree", 30)), default)).Status);
        time.Now += WorkItemsService.ExpireGraceAfterSettingsChange + TimeSpan.FromSeconds(1);
        Assert.HasCount(1, (await fixture.Rpc.ListAsync(new(Epoch, [fixture.Project.Id]), default)).Projects.Single().Tasks);

        time.Now = time.Now.AddDays(11);
        Assert.IsEmpty((await fixture.Rpc.ListAsync(new(Epoch, [fixture.Project.Id]), default)).Projects);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task GivingATaskOrAPlan_SendsTheSessionThePromptOfAStart_NamesIt_AndRecordsWhoCarriesItOut()
    {
        var root = Directory.CreateTempSubdirectory("codealta-work-item-give-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var provider = new DesktopUiToolsTests.ScriptedProvider();
            await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName, CurrentProjectPath = folder, IsHeadless = true, AutoApproveOwnedPermissions = true,
                OwnedCommandReceiptCapacity = 32, ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            }, CancellationToken.None);
            var items = new WorkItemService(new CodeAltaConfigStore(host.CatalogOptions), host.CatalogOptions.StateRoot);
            var commands = DesktopAltaTools.Attach(host, new AltaReminderService(new AltaServiceCollection()), workItems: items);
            var project = host.CurrentProject!;
            var task = items.CreateTask(project, new WorkTaskDraft("Fix the parser", "problem", null, "## Why\n\nIt fails."), proposedBy: null).Task!;
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(WorkItemFiles.PlansDirectory(folder)).FullName, "2026-11-20-speed-up.md"),
                "---\ntitle: Speed up the list\nstatus: approved\n---\n\n# Speed up the list\n\n- [ ] Measure\n");
            var plan = items.GetPlan(project, "2026-11-20-speed-up")!;

            // What the session was asked: the model records the last prompt of each of its turns.
            var asked = new List<string>();
            Func<AgentTurnRequest, AgentTurnResponse> Answer() => request =>
            {
                lock (asked) asked.Add(string.Concat(request.Conversation.Last(static message => message.Role == AgentConversationRole.User).Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value)));
                return DesktopUiToolsTests.Say("On it.")(request);
            };
            async Task IdleAsync(SessionViewDescriptor session, int turns)
            {
                using var timeout = new CancellationTokenSource(Patience);
                while (asked.Count < turns || await host.RuntimeService.HasActiveRunAsync(session, timeout.Token)) await Task.Delay(20, timeout.Token);
            }

            // A task, by its short id, to a session nobody named: the prompt of a start from the Work items tab, and its title.
            var unnamed = await host.Commands.CreateDraftSessionAsync(project, provider.Descriptor, null);
            provider.Script(Answer());
            var given = await commands.InvokeAsync(["task", "give", task.ShortId!, "--session", unnamed.SessionId, "--project", project.Id], caller: AltaCallerIdentity.Cli);
            Assert.AreEqual(AltaExitCodes.Success, given.ExitCode, given.Transcript);
            StringAssert.Contains(given.Transcript, "\"alta.task.given\"");
            StringAssert.Contains(given.Transcript, $"\"sessionId\":\"{unnamed.SessionId}\"");
            await IdleAsync(unnamed, 1);
            Assert.AreEqual(WorkItemPrompts.ForTask(task), asked[0]);
            Assert.AreEqual(unnamed.SessionId, items.GetLink(project.Id, WorkItemKinds.Task, task.Id)?.Runner);
            var title = await host.RuntimeService.GetSessionTitleAsync(unnamed.SessionId);
            Assert.AreEqual(("Fix the parser", AgentSessionTitleSource.User), (title?.Title, title?.Source));

            // A plan to a session the user named: its prompt for the folder the session works in, and the title stays.
            var named = await host.Commands.CreateDraftSessionAsync(project, provider.Descriptor, "Mine");
            provider.Script(Answer());
            var planGiven = await commands.InvokeAsync(["plan", "give", plan.Id + ".md", "--session", named.SessionId, "--project", project.Id], caller: AltaCallerIdentity.Cli);
            Assert.AreEqual(AltaExitCodes.Success, planGiven.ExitCode, planGiven.Transcript);
            StringAssert.Contains(planGiven.Transcript, "\"alta.plan.given\"");
            await IdleAsync(named, 2);
            Assert.AreEqual(WorkItemPrompts.ForPlan(plan, project.ProjectPath, project.ProjectPath), asked[1]);
            Assert.AreEqual(named.SessionId, items.GetLink(project.Id, WorkItemKinds.Plan, plan.Id)?.Runner);
            Assert.AreEqual("Mine", (await host.RuntimeService.GetSessionTitleAsync(named.SessionId))?.Title);

            // A task that was set aside is in progress once given, as after `alta task start`: nothing offers to start it again
            // before its session says it does it.
            var aside = items.CreateTask(project, new WorkTaskDraft("Set aside", null, null, "Body."), proposedBy: null).Task!;
            Assert.IsTrue(items.SetTaskStatus(project, aside.Id, WorkTaskStatus.Later));
            provider.Script(Answer());
            var asideGiven = await commands.InvokeAsync(["task", "give", aside.Id, "--session", named.SessionId, "--project", project.Id], caller: AltaCallerIdentity.Cli);
            Assert.AreEqual(AltaExitCodes.Success, asideGiven.ExitCode, asideGiven.Transcript);
            await IdleAsync(named, 3);
            Assert.AreEqual((WorkTaskStatus.Pending, named.SessionId), (items.GetTask(project, aside.Id)!.Status, items.GetLink(project.Id, WorkItemKinds.Task, aside.Id)?.Runner));

            // What cannot carry the item out is refused before anything is sent, and nobody is recorded for it.
            var other = items.CreateTask(project, new WorkTaskDraft("Another one", null, null, "Body."), proposedBy: null).Task!;
            var chat = await host.Commands.CreateDraftSessionAsync(null, provider.Descriptor, "A chat");
            async Task RefusedAsync(int exitCode, string code, params string[] arguments)
            {
                var refused = await commands.InvokeAsync(arguments, caller: AltaCallerIdentity.Cli);
                Assert.AreEqual(exitCode, refused.ExitCode, refused.Transcript);
                StringAssert.Contains(refused.Transcript + refused.Stderr, code);
            }

            await RefusedAsync(AltaExitCodes.Usage, "usage.missingSession", "task", "give", other.Id, "--project", project.Id);
            await RefusedAsync(AltaExitCodes.Usage, "usage.otherProject", "task", "give", other.Id, "--session", chat.SessionId, "--project", project.Id);
            await RefusedAsync(AltaExitCodes.NotFound, "task.notFound", "task", "give", "zzzz", "--session", named.SessionId, "--project", project.Id);
            await RefusedAsync(AltaExitCodes.NotFound, "plan.notFound", "plan", "give", "missing", "--session", named.SessionId, "--project", project.Id);
            var unknown = await commands.InvokeAsync(["task", "give", other.Id, "--session", "no-such-session", "--project", project.Id], caller: AltaCallerIdentity.Cli);
            Assert.AreNotEqual(AltaExitCodes.Success, unknown.ExitCode, unknown.Transcript);
            Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, other.Id)?.Runner);

            // A session that may not be sent the item keeps its name: an agent of one space gives nothing to a session of another.
            await host.SpaceCatalog.CreateAsync("Other");
            var elsewhere = await host.Commands.CreateDraftSessionAsync(project, provider.Descriptor, null, spaceId: "other");
            var before = await host.RuntimeService.GetSessionTitleAsync(elsewhere.SessionId);
            var agent = new AltaCallerIdentity { Kind = "agent", SourceSessionId = unnamed.SessionId, SourceProjectId = project.Id };
            var denied = await commands.InvokeAsync(["task", "give", other.Id, "--session", elsewhere.SessionId, "--project", project.Id], caller: agent);
            Assert.AreNotEqual(AltaExitCodes.Success, denied.ExitCode, denied.Transcript);
            Assert.AreEqual(before, await host.RuntimeService.GetSessionTitleAsync(elsewhere.SessionId), "a refused send names nothing");
            Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, other.Id)?.Runner);
            Assert.AreEqual(3, asked.Count, "nothing more was sent");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task ACommand_ActsOnTheItemItsReferenceNames_AlsoWhenAnIdEndsWithMd()
    {
        await using var fixture = await Fixture.CreateAsync();
        var plans = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(fixture.Project.ProjectPath)).FullName;
        var tasks = Directory.CreateDirectory(WorkItemFiles.TasksDirectory(fixture.Project.ProjectPath)).FullName;
        // Two plans and two tasks: the id of one is the name of the file of the other.
        File.WriteAllText(Path.Combine(plans, "release.md"), "---\ntitle: The release\nstatus: draft\n---\n# The release\n");
        File.WriteAllText(Path.Combine(plans, "release.md.md"), "---\ntitle: The notes\nstatus: draft\n---\n# The notes\n");
        File.WriteAllText(Path.Combine(tasks, "2026-11-08-fix.md"), "---\ntitle: Fix\nkind: problem\nstatus: pending\n---\nBody.\n");
        File.WriteAllText(Path.Combine(tasks, "2026-11-08-fix.md.md"), "---\ntitle: Fix the notes\nkind: problem\nstatus: pending\n---\nBody.\n");

        // Each id of the list names its own item, in every command.
        CollectionAssert.AreEquivalent(new[] { "release", "release.md" }, Of((await fixture.Run(["plan", "list"])).Records, "alta.plan").Select(static record => Text(record, "id")).ToArray());
        Assert.AreEqual("The release", Text(await fixture.One("alta.plan", ["plan", "show", "release"]), "title"));
        Assert.AreEqual("The notes", Text(await fixture.One("alta.plan", ["plan", "show", "release.md"]), "title"));
        Assert.AreEqual("release.md", Text(await fixture.One("alta.plan.changed", ["plan", "status", "release.md", "approved"]), "id"));
        Assert.AreEqual((WorkPlanStatus.Draft, WorkPlanStatus.Approved), (fixture.Items.GetPlan(fixture.Project, "release")!.Status, fixture.Items.GetPlan(fixture.Project, "release.md")!.Status));
        Assert.AreEqual("Fix the notes", Text(await fixture.One("alta.task", ["task", "show", "2026-11-08-fix.md"]), "title"));
        Assert.AreEqual("2026-11-08-fix.md", Text(await fixture.One("alta.task.changed", ["task", "later", "2026-11-08-fix.md"]), "id"));
        Assert.AreEqual((WorkTaskStatus.Pending, WorkTaskStatus.Later), (fixture.Items.GetTask(fixture.Project, "2026-11-08-fix")!.Status, fixture.Items.GetTask(fixture.Project, "2026-11-08-fix.md")!.Status));

        // Removed by its id: the other one stays, and its file name names it again.
        Assert.AreEqual("release.md", Text(await fixture.One("alta.plan.removed", ["plan", "remove", "release.md"]), "id"));
        Assert.IsTrue(File.Exists(Path.Combine(plans, "release.md")));
        Assert.IsFalse(File.Exists(Path.Combine(plans, "release.md.md")));
        Assert.AreEqual("The release", Text(await fixture.One("alta.plan", ["plan", "show", "release.md"]), "title"));
        Assert.AreEqual("release", Text(await fixture.One("alta.plan", ["plan", "show", ".alta/plans/release.md"]), "id"));
        Assert.AreEqual("2026-11-08-fix.md", Text(await fixture.One("alta.task.changed", ["task", "remove", "2026-11-08-fix.md"]), "id"));
        Assert.AreEqual("Fix", Text(await fixture.One("alta.task", ["task", "show", ".alta/tasks/2026-11-08-fix.md"]), "title"));
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["plan", "show", "missing.md"])).Code);
    }

    [TestMethod]
    public async Task ThePhone_ReachesTheTasksAndThePlansOfTheProjectsOfItsSpacesAlone()
    {
        await using var fixture = await Fixture.CreateAsync();
        var spaces = new SpaceCatalog(fixture.Projects);
        await spaces.CreateAsync("Personal");
        await spaces.AssignAsync(fixture.Project.Id, ["personal"], null);
        File.WriteAllText(Path.Combine(fixture.Options.GlobalRoot!, "config.toml"), "[plugins.mobile]\nspaces = [\"personal\"]\n");
        var mine = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "Mine", "--content", "Body."]), "id")!;
        var theirs = Text(await fixture.One("alta.task.created", ["task", "create", "--title", "Theirs", "--content", "Body.", "--project", fixture.Other.Id]), "id")!;
        var phone = new AltaCallerIdentity { Kind = "plugin", PluginRuntimeKey = PluginPermissionServiceBridge.MobileRuntimeKey, OnBehalfOfUser = true };

        // Its own project: listed, read and changed.
        var (listed, records, text) = await fixture.Run(["task", "list", "--project", fixture.Project.Id], caller: phone);
        Assert.AreEqual(AltaExitCodes.Success, listed, text);
        CollectionAssert.AreEqual(new[] { mine }, Of(records, "alta.task").Select(static record => Text(record, "id")).ToArray());
        Assert.AreEqual(AltaExitCodes.Success, (await fixture.Run(["task", "later", mine, "--project", fixture.Project.Id], caller: phone)).Code);

        // By the id of its list alone, at any time after: what an agent writes in its place (a short id, the name or the path
        // of the file, another case) names nothing for the phone, which would act on whatever such a reference names by then.
        foreach (var reference in (string[])[mine[^4..], mine + ".md", $".alta/tasks/{mine}.md", mine.ToUpperInvariant()])
        {
            Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["task", "show", reference, "--project", fixture.Project.Id], caller: phone)).Code, reference);
            Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["task", "dismiss", reference, "--project", fixture.Project.Id], caller: phone)).Code, reference);
        }

        File.WriteAllText(Path.Combine(Directory.CreateDirectory(WorkItemFiles.PlansDirectory(fixture.Project.ProjectPath)).FullName, "release.md"), "---\ntitle: The release\nstatus: draft\n---\n# The release\n");
        Assert.AreEqual(AltaExitCodes.Success, (await fixture.Run(["plan", "show", "release", "--project", fixture.Project.Id], caller: phone)).Code);
        Assert.AreEqual(AltaExitCodes.NotFound, (await fixture.Run(["plan", "status", "release.md", "done", "--project", fixture.Project.Id], caller: phone)).Code);
        Assert.AreEqual(WorkPlanStatus.Draft, fixture.Items.GetPlan(fixture.Project, "release")!.Status);
        Assert.IsNotNull(fixture.Items.GetTask(fixture.Project, mine));
        // An agent of the project still names the task as it likes.
        Assert.AreEqual(mine, Text(await fixture.One("alta.task", ["task", "show", mine[^4..]]), "id"));

        // A project of no space of the plugin: every command says so, whatever it would do, and nothing changes.
        foreach (var command in (string[][])[["task", "list"], ["task", "show", theirs], ["task", "dismiss", theirs], ["task", "give", theirs, "--session", "s"], ["plan", "list"], ["plan", "status", "x", "done"]])
        {
            var (code, _, why) = await fixture.Run([.. command, "--project", fixture.Other.Id], caller: phone);
            Assert.AreEqual(AltaExitCodes.Unsupported, code, why);
            StringAssert.Contains(why, "space.notAssignedToMobile");
        }

        Assert.IsNotNull(fixture.Items.GetTask(fixture.Other, theirs));
        // Every project, for the phone, is every project of its spaces.
        var (_, all, _) = await fixture.Run(["task", "list", "--all", "--status", "all"], caller: phone);
        CollectionAssert.AreEqual(new[] { mine }, Of(all, "alta.task").Select(static record => Text(record, "id")).ToArray());
        // The user and their agents reach both, as before.
        var (_, everything, _) = await fixture.Run(["task", "list", "--all", "--status", "all"], caller: AltaCallerIdentity.Cli);
        CollectionAssert.AreEquivalent(new[] { mine, theirs }, Of(everything, "alta.task").Select(static record => Text(record, "id")).ToArray());

        // Every project is in the default space: a plugin assigned to it reaches them all, as `alta project list --space default` lists them.
        File.WriteAllText(Path.Combine(fixture.Options.GlobalRoot!, "config.toml"), "[plugins.mobile]\nspaces = [\"default\"]\n");
        Assert.AreEqual(AltaExitCodes.Success, (await fixture.Run(["task", "show", theirs, "--project", fixture.Other.Id], caller: phone)).Code);
        var (_, inDefault, _) = await fixture.Run(["task", "list", "--all", "--status", "all"], caller: phone);
        CollectionAssert.AreEquivalent(new[] { mine, theirs }, Of(inDefault, "alta.task").Select(static record => Text(record, "id")).ToArray());
    }

    [TestMethod]
    public async Task CustomPlansFolder_WorksThroughRpcSettingsProjectOverrideAndAltaCommands()
    {
        await using var fixture = await Fixture.CreateAsync();

        // Global save via RPC rejects invalid paths and persists valid ones.
        var badGlobal = await fixture.Rpc.SaveSettingsAsync(new(Epoch, new(true, true, "delete", "delete", "keep", "worktree", 14, "../escape")), default);
        Assert.AreEqual("invalid_request", badGlobal.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(badGlobal.Message));

        var savedGlobal = await fixture.Rpc.SaveSettingsAsync(new(Epoch, new(true, true, "delete", "delete", "keep", "worktree", 14, "docs/plans")), default);
        Assert.AreEqual(("ok", "docs/plans"), (savedGlobal.Status, savedGlobal.Settings?.PlansFolder));

        // Project settings RPC shows inherited global value and allows per-project override.
        var inherited = await fixture.Rpc.ProjectSettingsAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual(("ok", "docs/plans", (string?)null, "docs/plans", "global"), (inherited.Status, inherited.Effective, inherited.Own, inherited.Inherited, inherited.Source));

        var badProject = await fixture.Rpc.SaveProjectSettingsAsync(new(Epoch, fixture.Project.Id, ".alta/skills"), default);
        Assert.AreEqual("invalid_request", badProject.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(badProject.Message));

        var overridden = await fixture.Rpc.SaveProjectSettingsAsync(new(Epoch, fixture.Project.Id, "design/plans"), default);
        Assert.AreEqual(("ok", "design/plans", "design/plans", "docs/plans", "project"), (overridden.Status, overridden.Effective, overridden.Own, overridden.Inherited, overridden.Source));

        // Plan created in custom folder appears in RPC list and alta plan list/show with custom relative file path.
        var dir = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(fixture.Project.ProjectPath, "design/plans")).FullName;
        File.WriteAllText(Path.Combine(dir, "2026-12-10-custom.md"), "---\ntitle: Custom plan\nstatus: draft\n---\n# Custom plan\nBody.\n");
        var listed = await fixture.Rpc.ListAsync(new(Epoch, [fixture.Project.Id]), default);
        Assert.AreEqual("ok", listed.Status);
        Assert.AreEqual("design/plans", listed.PlansFolders!.Single(p => p.ProjectId == fixture.Project.Id).PlansFolder);
        Assert.AreEqual("design/plans/2026-12-10-custom.md", listed.Projects.Single().Plans.Single().File);

        var shown = await fixture.One("alta.plan", ["plan", "show", "2026-12-10-custom"]);
        Assert.AreEqual("design/plans/2026-12-10-custom.md", Text(shown, "file"));

        // `alta plan list` reports plansFolder on the summary record even when there are no open plans.
        var emptySummary = await fixture.One("alta.plan.summary", ["plan", "list", "--project", fixture.Other.Id]);
        Assert.AreEqual("docs/plans", Text(emptySummary, "plansFolder"));

        // Clearing project override falls back to global.
        var cleared = await fixture.Rpc.SaveProjectSettingsAsync(new(Epoch, fixture.Project.Id, ""), default);
        Assert.AreEqual(("ok", "docs/plans", (string?)null, "docs/plans", "global", false),
            (cleared.Status, cleared.Effective, cleared.Own, cleared.Inherited, cleared.Source, cleared.SharesGlobalConfig));

        // A project sharing the global config directory reports SharesGlobalConfig and rejects project-scoped saves.
        var homeParent = Path.GetDirectoryName(fixture.Options.GlobalRoot)!;
        var homeGlobalRoot = Path.Combine(homeParent, ".alta");
        Directory.CreateDirectory(homeGlobalRoot);
        var homeOptions = new CatalogOptions { GlobalRoot = homeGlobalRoot };
        var homeProjects = new ProjectCatalog(homeOptions);
        var homeProject = await homeProjects.UpsertFromPathAsync(homeParent);
        var homeItems = new WorkItemService(new CodeAltaConfigStore(homeOptions), Path.Combine(homeParent, "home-state"));
        var homeRpc = new WorkItemsService(homeItems, homeProjects, fixture.Runner, Epoch);
        var homeSettings = await homeRpc.ProjectSettingsAsync(new(Epoch, homeProject.Id), default);
        Assert.IsTrue(homeSettings.SharesGlobalConfig);
        var homeSave = await homeRpc.SaveProjectSettingsAsync(new(Epoch, homeProject.Id, "docs/plans"), default);
        Assert.AreEqual("invalid_request", homeSave.Status);
    }

    private static string? Text(JsonElement record, string name) => record.TryGetProperty(name, out var value) ? value.ToString() : null;

    private static JsonElement[] Of(List<JsonElement> records, string type) => [.. records.Where(record => Text(record, "type") == type)];

    private sealed class FakeRunner : IWorkItemRunner
    {
        internal List<(string ProjectId, string Kind, string Id, bool Worktree, string? Like)> Starts { get; } = [];

        internal List<WorkItemSelection?> Asked { get; } = [];

        internal List<SessionStartSettings?> Settings { get; } = [];

        internal (string Message, string Reason)? Problem { get; set; }

        internal List<(string Name, string? Description)> Finds { get; } = [];

        public Task<WorkItemStartResult> FindTagTasksAsync(ProjectDescriptor project, string name, string? description)
        {
            Finds.Add((name, description));
            return Task.FromResult(new WorkItemStartResult("finder-session", null));
        }

        public Task<WorkItemStartResult> StartAsync(ProjectDescriptor project, string kind, string id, bool worktree, string? likeSessionId, WorkItemSelection? asked,
            SessionStartSettings? settings)
        {
            if (Problem is { } problem) return Task.FromResult(new WorkItemStartResult(null, problem.Message, problem.Reason));
            Starts.Add((project.Id, kind, id, worktree, likeSessionId));
            Asked.Add(asked);
            Settings.Add(settings);
            return Task.FromResult(new WorkItemStartResult("new-session", null));
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // The work items of an application over a real project catalog: the page's service and the alta commands on the same files.
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root;

        private Fixture(string root, CatalogOptions options, ProjectCatalog projects, ProjectDescriptor project, ProjectDescriptor other, bool sandboxed, TimeProvider? time)
        {
            (_root, Options, Projects, Project, Other) = (root, options, projects, project, other);
            Items = new WorkItemService(new CodeAltaConfigStore(options), Path.Combine(root, "state"), time);
            Rpc = new WorkItemsService(Items, projects, Runner, Epoch);
            var services = new AltaServiceCollection().Add(options).Add(projects).Add(Items);
            if (sandboxed) services.Add(new AltaSandboxedSessions((id, _) => Task.FromResult(id == "session-of-the-user" ? new AltaSessionSandbox("strict", []) : null)));
            var registry = new AltaCommandRegistry();
            Alta = new AltaCommandDispatcher(registry, services);
            services.Add(registry).Add(Alta);
            Session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-of-the-user", SourceProjectId = project.Id };
        }

        public CatalogOptions Options { get; }
        public ProjectCatalog Projects { get; }
        public ProjectDescriptor Project { get; }
        public ProjectDescriptor Other { get; }
        public WorkItemService Items { get; }
        public FakeRunner Runner { get; } = new();
        public WorkItemsService Rpc { get; }
        public AltaCommandDispatcher Alta { get; }
        public AltaCallerIdentity Session { get; }

        public static async Task<Fixture> CreateAsync(bool sandboxed = false, TimeProvider? time = null)
        {
            var root = Directory.CreateTempSubdirectory("codealta-work-item-host-").FullName;
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName };
            var projects = new ProjectCatalog(options);
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "app")).FullName);
            var other = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "other")).FullName);
            return new Fixture(root, options, projects, project, other, sandboxed, time);
        }

        public async Task<(int Code, List<JsonElement> Records, string Text)> Run(string[] arguments, string? stdin = null, AltaCallerIdentity? caller = null)
        {
            var result = await Alta.InvokeAsync(arguments, stdin, caller ?? Session, Project.ProjectPath).AsTask().WithinAsync(Patience);
            var records = new List<JsonElement>();
            foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var document = JsonDocument.Parse(line);
                records.Add(document.RootElement.Clone());
            }

            return (result.ExitCode, records, result.Stdout + result.Stderr);
        }

        public async Task<JsonElement> One(string type, string[] arguments, string? stdin = null)
        {
            var (code, records, text) = await Run(arguments, stdin);
            Assert.AreEqual(AltaExitCodes.Success, code, text);
            return records.Single(record => record.GetProperty("type").GetString() == type);
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }
}
