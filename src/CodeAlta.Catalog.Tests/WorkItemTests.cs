using CodeAlta.Catalog.WorkItems;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class WorkItemTests
{
    [TestMethod]
    public void Plan_WrittenBeforeTheFrontMatter_IsReadFromItsTitleAndItsStatusLine()
    {
        const string Text = """
            # MCP OpenAI strict schema rejection

            - Status: Implemented (automated verification passed; live Atlassian manual check not run)
            - Plan file: `.alta/plans/2026-06-17-mcp-openai-strict-schema.md`
            - Created: 2026-06-17
            - Task: Investigate and fix MCP direct tools whose JSON schemas are rejected.

            ## Objective
            """;

        var plan = WorkItemFiles.ParsePlan(Path.Combine("plans", "2026-06-17-mcp-openai-strict-schema.md"), Text);

        Assert.AreEqual("2026-06-17-mcp-openai-strict-schema", plan.Id);
        Assert.AreEqual("MCP OpenAI strict schema rejection", plan.Title);
        Assert.AreEqual(WorkPlanStatus.Done, plan.Status);
        Assert.AreEqual("Implemented (automated verification passed; live Atlassian manual check not run)", plan.StatusText, "What the file says is kept when it is more than a status.");
        Assert.AreEqual("2026-06-17", plan.Created);
        Assert.AreEqual("Investigate and fix MCP direct tools whose JSON schemas are rejected.", plan.Summary);
        Assert.IsFalse(plan.HasFrontMatter);
    }

    [TestMethod]
    public void Task_Tags_AreReadFromAFlowOrABlockList_AndWhatIsNotATagIsLeftOut()
    {
        var flow = WorkItemFiles.ParseTask("2026-11-10-a-task-p53b.md", "---\ntitle: A task\ntags: [mobile, Flaky-Tests, not a tag, mobile]\n---\n\nBody.\n");
        var block = WorkItemFiles.ParseTask("2026-11-10-a-task-p53b.md", "---\ntitle: A task\ntags:\n  - mobile\n  - \"#ci\"\nstatus: later\n---\n\nBody.\n");
        var none = WorkItemFiles.ParseTask("2026-11-10-a-task-p53b.md", "---\ntitle: A task\n---\n\nBody.\n");

        CollectionAssert.AreEqual(new[] { "mobile", "flaky-tests" }, flow.Tags.ToArray(), "Case is folded and a tag is kept once.");
        CollectionAssert.AreEqual(new[] { "mobile", "ci" }, block.Tags.ToArray());
        Assert.AreEqual(WorkTaskStatus.Later, block.Status, "The line after a block list is read.");
        Assert.AreEqual(0, none.Tags.Count);
    }

    [TestMethod]
    public void Task_WithTags_ChangesTheTagsLineAlone()
    {
        const string Text = "---\r\ntitle: A task\r\nkind: gap\r\nstatus: pending\r\nsummary: \"Why.\"\r\n---\r\n\r\nBody.\r\n";

        var tagged = WorkItemFiles.WithTags(Text, ["mobile", "ci"]);
        var retagged = WorkItemFiles.WithTags(tagged, ["ci"]);
        var fromBlock = WorkItemFiles.WithTags("---\ntitle: A task\ntags:\n  - mobile\n  - ci\nstatus: later\n---\n\nBody.\n", ["phone"]);

        Assert.AreEqual("---\r\ntitle: A task\r\nkind: gap\r\nstatus: pending\r\nsummary: \"Why.\"\r\ntags: [mobile, ci]\r\n---\r\n\r\nBody.\r\n", tagged, "The line is added at the end of the front matter, in the file's line endings.");
        Assert.AreEqual(Text.Replace("---\r\n\r\n", "tags: [ci]\r\n---\r\n\r\n", StringComparison.Ordinal), retagged);
        Assert.AreEqual(Text, WorkItemFiles.WithTags(retagged, []), "No tags removes the line.");
        Assert.AreEqual("---\ntitle: A task\ntags: [phone]\nstatus: later\n---\n\nBody.\n", fromBlock, "A block list is replaced whole.");
        Assert.AreEqual("---\ntags: [ci]\n---\n\n# A task\n", WorkItemFiles.WithTags("# A task\n", ["ci"]), "A file without a front matter gets one.");
        Assert.ThrowsExactly<ArgumentException>(() => WorkItemFiles.WithTags(Text, ["Not a tag"]));
    }

    [TestMethod]
    public void Task_SerializedWithTags_IsReadBackWithThem()
    {
        var text = WorkItemFiles.SerializeTask("A task", "gap", WorkTaskStatus.Pending, "2026-11-10", "Why.", "## Why\nBecause.", ["mobile", "flaky-tests"]);

        var task = WorkItemFiles.ParseTask("2026-11-10-a-task-p53b.md", text);

        StringAssert.Contains(text, "\ntags: [mobile, flaky-tests]\n");
        CollectionAssert.AreEqual(new[] { "mobile", "flaky-tests" }, task.Tags.ToArray());
        Assert.IsFalse(WorkItemFiles.SerializeTask("A task", "gap", WorkTaskStatus.Pending, "2026-11-10", null, "Body.").Contains("tags:", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TagNames_AreLowerCaseWordsJoinedBySingleHyphens()
    {
        foreach (var name in new[] { "mobile", "flaky-tests", "ci2", "a-b-c" })
        {
            Assert.IsTrue(WorkItemFiles.IsTagName(name), name);
        }

        foreach (var name in new[] { "", "Mobile", "-ci", "ci-", "flaky--tests", "flaky tests", "café", new string('a', WorkItemFiles.MaximumTagName + 1) })
        {
            Assert.IsFalse(WorkItemFiles.IsTagName(name), name);
        }

        Assert.AreEqual("flaky-tests", WorkItemFiles.TagNameOf("  #Flaky-Tests "));
    }

    [TestMethod]
    public void TagsFile_WrittenOrByHand_IsReadWithItsDescriptionsAndDeclinedNames()
    {
        const string ByHand = """
            # Our tags
            tags:
              mobile: The phone app and the Mobile server.
              Flaky-Tests: "A test that fails at random"
              ci:
              not a tag: Left out.
            declined: [ci-noise, ci-noise]
            """;

        Assert.IsTrue(WorkItemFiles.TryParseTagsFile(ByHand, out var tags, out var declined));
        CollectionAssert.AreEqual(new[] { "mobile", "flaky-tests", "ci" }, tags.Select(static tag => tag.Key).ToArray());
        CollectionAssert.AreEqual(new[] { "The phone app and the Mobile server.", "A test that fails at random", null }, tags.Select(static tag => tag.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "ci-noise" }, declined.ToArray());

        var written = WorkItemFiles.SerializeTagsFile(tags, declined);
        Assert.IsTrue(WorkItemFiles.TryParseTagsFile(written, out var again, out var declinedAgain), written);
        CollectionAssert.AreEqual(tags.ToArray(), again.ToArray());
        CollectionAssert.AreEqual(declined.ToArray(), declinedAgain.ToArray());

        Assert.IsTrue(WorkItemFiles.TryParseTagsFile(WorkItemFiles.SerializeTagsFile([], []), out var empty, out _));
        Assert.AreEqual(0, empty.Count);
        Assert.IsFalse(WorkItemFiles.TryParseTagsFile("tags: [unclosed\n  - : :", out _, out _), "A file that is not a tags file is not read as no tags.");
    }

    [TestMethod]
    public void Plan_WithAFrontMatter_IsReadFromIt()
    {
        const string Text = "---\ntitle: \"Filter the task list by kind\"\nstatus: approved\ncreated: 2026-10-07\nsummary: Adds a --kind option.\n---\n\n# Another heading\n\nBody.\n";

        var plan = WorkItemFiles.ParsePlan("2026-10-07-kind-filter.md", Text);

        Assert.AreEqual(("Filter the task list by kind", WorkPlanStatus.Approved, "2026-10-07", "Adds a --kind option."), (plan.Title, plan.Status, plan.Created, plan.Summary));
        Assert.IsNull(plan.StatusText);
        Assert.IsTrue(plan.HasFrontMatter);
        Assert.AreEqual("# Another heading\n\nBody.\n", WorkItemFiles.Body(Text));
    }

    [TestMethod]
    [DataRow("Draft", WorkPlanStatus.Draft)]
    [DataRow("Approved", WorkPlanStatus.Approved)]
    [DataRow("ready", WorkPlanStatus.Approved)]
    [DataRow("In progress", WorkPlanStatus.InProgress)]
    [DataRow("in-progress", WorkPlanStatus.InProgress)]
    [DataRow("Functional-first execution resumed on 2026-09-22.", WorkPlanStatus.InProgress)]
    [DataRow("Completed", WorkPlanStatus.Done)]
    [DataRow("Complete — implemented and verified on `main`.", WorkPlanStatus.Done)]
    [DataRow("Done", WorkPlanStatus.Done)]
    [DataRow("Blocked", WorkPlanStatus.Blocked)]
    [DataRow("something nobody wrote before", WorkPlanStatus.Draft)]
    [DataRow(null, WorkPlanStatus.Draft)]
    public void PlanStatus_IsReadFromWhatPeopleAndOlderPromptsWrote(string? text, WorkPlanStatus expected)
        => Assert.AreEqual(expected, WorkItemFiles.ParsePlanStatus(text));

    [TestMethod]
    public void Status_IsChangedInPlace_WhateverTheFileLooksLike()
    {
        // A front matter that has a status, one that has none, a list under the title, and nothing at all.
        Assert.AreEqual("---\r\ntitle: A\r\nstatus: done\r\n---\r\n\r\nBody\r\n", WorkItemFiles.WithStatus("---\r\ntitle: A\r\nstatus: draft\r\n---\r\n\r\nBody\r\n", "done"));
        Assert.AreEqual("---\ntitle: A\nstatus: approved\n---\nBody", WorkItemFiles.WithStatus("---\ntitle: A\n---\nBody", "approved"));
        Assert.AreEqual("# Title\n\n- Status: In progress\n- Created: 2026-06-17\n", WorkItemFiles.WithStatus("# Title\n\n- Status: Approved (by the user)\n- Created: 2026-06-17\n", "in-progress"));
        Assert.AreEqual("---\nstatus: done\n---\n\n# Title\n\nBody\n", WorkItemFiles.WithStatus("# Title\n\nBody\n", "done"));

        Assert.AreEqual(WorkPlanStatus.InProgress, WorkItemFiles.ParsePlan("p.md", WorkItemFiles.WithStatus("# Title\n\n- Status: Approved\n", "in-progress")).Status);
    }

    [TestMethod]
    public void Task_IsWrittenAndReadBack()
    {
        var text = WorkItemFiles.SerializeTask("Report the \"why\" of a failed probe", "gap", WorkTaskStatus.Pending, "2026-10-07", "One line: with a colon.", "## Why\r\n\r\nBecause.\r\n");

        var task = WorkItemFiles.ParseTask(Path.Combine("tasks", "2026-10-07-report-the-why.md"), text);

        Assert.AreEqual("2026-10-07-report-the-why", task.Id);
        Assert.AreEqual("Report the \"why\" of a failed probe", task.Title);
        Assert.AreEqual(("gap", WorkTaskStatus.Pending, "2026-10-07", "One line: with a colon."), (task.Kind, task.Status, task.Created, task.Summary));
        Assert.AreEqual("## Why\n\nBecause.", task.Body);
        StringAssert.StartsWith(text, "---\ntitle: ");
    }

    [TestMethod]
    public void Task_WrittenByHand_IsAPendingImprovementNamedAfterItsHeading()
    {
        var task = WorkItemFiles.ParseTask("2026-10-01-by-hand.md", "# Tidy the build script\n\nIt repeats itself.\n");

        Assert.AreEqual(("Tidy the build script", "improvement", WorkTaskStatus.Pending, "2026-10-01"), (task.Title, task.Kind, task.Status, task.Created));
        Assert.IsNull(task.Summary);
    }

    [TestMethod]
    public void Ids_AreFileNamesWithoutAFolder()
    {
        Assert.AreEqual("2026-10-07-fix-the-cafe-test-on-windows", WorkItemFiles.NewId(new DateOnly(2026, 10, 7), "  Fix the café test (on Windows)! "));
        Assert.AreEqual("2026-10-07-task", WorkItemFiles.NewId(new DateOnly(2026, 10, 7), "???"));
        Assert.IsTrue(WorkItemFiles.NewId(new DateOnly(2026, 10, 7), new string('a', 300)).Length <= 80);
        foreach (var id in new[] { "2026-06-17-mcp-openai-strict-schema", "Plan_2.v1", "a" }) Assert.IsTrue(WorkItemFiles.IsValidId(id), id);
        foreach (var id in new[] { "", "..", "../secret", "a/b", "a\\b", ".hidden", "name.", "with space", new string('a', 161), null }) Assert.IsFalse(WorkItemFiles.IsValidId(id), id);
    }

    [TestMethod]
    public void ShortId_IsTheRandomEndOfTheId()
    {
        Assert.AreEqual("p53b", WorkItemFiles.ShortIdOf("2026-11-08-fix-the-parser-p53b"));
        Assert.AreEqual("2x9z", WorkItemFiles.ShortIdOf("a-2x9z"));
        // An id written before ids had a random end has none: a last word is not one, even of four letters.
        foreach (var id in new[] { "2026-10-26-leak", "2026-10-26-html", "2026-10-26-sync", "2026-10-26-p53b2", "2026-10-26-P53B", "p53b", "", null })
        {
            Assert.IsNull(WorkItemFiles.ShortIdOf(id), id);
        }

        Assert.IsTrue(WorkItemFiles.IsShortId("mwf9"));
        foreach (var text in new[] { "mwf", "mwf9x", "MWF9", "a2b3", "mw 9", "mw-9" }) Assert.IsFalse(WorkItemFiles.IsShortId(text), text);
    }

    [TestMethod]
    public async Task Tasks_AreFoundByTheirIdOrTheirShortId()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var task = items.CreateTask(project, new WorkTaskDraft("Report why a probe failed", "gap", null, "Body."), null).Task!;
        var shortId = task.ShortId!;
        Assert.AreEqual(task.Id[^4..], shortId, "Every new task has a short id.");

        Assert.AreEqual(task.Id, items.FindTasks(project, task.Id).Single().Id);
        Assert.AreEqual(task.Id, items.FindTasks(project, shortId).Single().Id);
        Assert.AreEqual(task.Id, items.FindTasks(project, " " + shortId.ToUpperInvariant() + " ").Single().Id, "What a person types is taken as it is meant.");
        Assert.AreEqual(task.Id, items.FindTasks(project, shortId + ".md").Single().Id, "A short id written as the name of a file names its task too.");
        Assert.IsEmpty(items.FindTasks(project, shortId == "2222" ? "3333" : "2222"));
        Assert.IsEmpty(items.FindTasks(project, "../" + task.Id));

        // Two checkouts that each wrote a task with the same short id: it names both, and the full ids stay apart.
        File.Copy(task.Path, Path.Combine(Path.GetDirectoryName(task.Path)!, "2026-10-01-another-task-" + shortId + ".md"));
        Assert.HasCount(2, items.FindTasks(project, shortId));
        Assert.AreEqual(task.Id, items.FindTasks(project, task.Id).Single().Id);
    }

    [TestMethod]
    public async Task Tasks_AreCreatedListedAndClosed_AsTheSettingsSay()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var changes = 0;
        items.Changed += () => changes++;

        var first = items.CreateTask(project, new WorkTaskDraft("Report why a probe failed", "gap", "The page says nothing.", "## Why\nNothing is shown."), "session-1").Task!;
        var second = items.CreateTask(project, new WorkTaskDraft("Report why a probe failed", null, null, "Again."), null).Task!;

        Assert.AreEqual(2, changes);
        Assert.AreNotEqual(first.Id, second.Id, "Two tasks of a day with one title have two files.");
        // An id is the day, the title and a short random end, which keeps two checkouts of a project from creating one file.
        foreach (var id in new[] { first.Id, second.Id })
        {
            StringAssert.Matches(id, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d{2}-\d{2}-report-why-a-probe-failed-[23456789bcdfghjkmnpqrstvwxz]{4}$"));
            Assert.IsTrue(WorkItemFiles.IsValidId(id));
        }
        Assert.IsTrue(File.Exists(Path.Combine(project.ProjectPath, ".alta", "tasks", first.Id + ".md")));
        CollectionAssert.AreEquivalent(new[] { first.Id, second.Id }, items.ListTasks(project).Select(static task => task.Id).ToArray());
        Assert.AreEqual("session-1", items.GetLink(project.Id, WorkItemKinds.Task, first.Id)!.ProposedBy);
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, second.Id), "A task nobody proposed from a session has no link.");

        // Later and back: the file keeps everything else.
        Assert.IsTrue(items.SetTaskStatus(project, first.Id, WorkTaskStatus.Later));
        Assert.AreEqual((WorkTaskStatus.Later, "The page says nothing."), (items.GetTask(project, first.Id)!.Status, items.GetTask(project, first.Id)!.Summary));
        Assert.IsTrue(items.SetTaskStatus(project, first.Id, WorkTaskStatus.Pending));

        // Completed and dismissed tasks are deleted unless the user keeps them.
        items.SetRunner(project.Id, WorkItemKinds.Task, first.Id, "session-2");
        Assert.IsTrue(items.CompleteTask(project, first.Id));
        Assert.IsNull(items.GetTask(project, first.Id));
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, first.Id));
        Assert.IsFalse(items.CompleteTask(project, first.Id));

        items.SaveSettings(WorkItemSettings.Default with { CompletedTasks = WorkItemClosing.Keep, DismissedTasks = WorkItemClosing.Keep });
        var kept = items.CreateTask(project, new WorkTaskDraft("Keep me", "problem", null, "Body."), "session-1").Task!;
        items.SetRunner(project.Id, WorkItemKinds.Task, kept.Id, "session-2");
        Assert.IsTrue(items.CompleteTask(project, kept.Id));
        Assert.AreEqual(WorkTaskStatus.Done, items.GetTask(project, kept.Id)!.Status);
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, kept.Id)!.Runner, "No session carries out a task that is done.");
        Assert.IsTrue(items.DismissTask(project, second.Id));
        Assert.AreEqual(WorkTaskStatus.Dismissed, items.GetTask(project, second.Id)!.Status);
        Assert.IsTrue(items.RemoveTask(project, second.Id), "Removing deletes the file whatever the settings say.");
        Assert.IsNull(items.GetTask(project, second.Id));
    }

    [TestMethod]
    public async Task ClosedTasks_KeptForDays_AreDeletedOnceTheirDaysAreOver()
    {
        using var root = new TempRoot();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var (items, project) = await root.CreateAsync(time);
        items.SaveSettings(WorkItemSettings.Default with { CompletedTasks = WorkItemClosing.KeepForDays, DismissedTasks = WorkItemClosing.Keep, ClosedTaskDays = 3 });
        var draft = new WorkTaskDraft("A task", null, null, "Body.");
        var done = items.CreateTask(project, draft, "session-1").Task!;
        var dismissed = items.CreateTask(project, draft, "session-1").Task!;
        var open = items.CreateTask(project, draft, "session-1").Task!;
        Assert.IsTrue(items.CompleteTask(project, done.Id));
        Assert.IsTrue(items.DismissTask(project, dismissed.Id));
        Assert.AreEqual("2026-12-01", items.GetTask(project, done.Id)!.Closed, "The file says when the task was closed.");

        time.Now = time.Now.AddDays(2);
        Assert.HasCount(3, items.ExpireClosedTasks(project, items.ListTasks(project)));

        time.Now = time.Now.AddDays(1);
        var left = items.ExpireClosedTasks(project, items.ListTasks(project));
        CollectionAssert.AreEquivalent(new[] { dismissed.Id, open.Id }, left.Select(static task => task.Id).ToArray(), "A dismissed task is kept for good here.");
        Assert.IsNull(items.GetTask(project, done.Id));
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, done.Id));

        // Reopened, a task no longer says when it was closed.
        Assert.IsTrue(items.SetTaskStatus(project, dismissed.Id, WorkTaskStatus.Pending));
        Assert.IsNull(items.GetTask(project, dismissed.Id)!.Closed);

        // A file that does not say is given today, whatever the time of the file: its days start now.
        var old = Path.Combine(WorkItemFiles.TasksDirectory(project.ProjectPath), "2026-11-01-old-done-bbbb.md");
        File.WriteAllText(old, WorkItemFiles.SerializeTask("Old", "gap", WorkTaskStatus.Done, "2026-11-01", null, "Body."));
        File.SetLastWriteTime(old, new DateTime(2026, 11, 1));
        Assert.IsNotNull(items.CreateTask(project, draft, null).Task, "Creating a task makes room first.");
        Assert.AreEqual("2026-12-04", items.GetTask(project, "2026-11-01-old-done-bbbb")!.Closed);
        time.Now = time.Now.AddDays(3);
        items.ExpireClosedTasks(project, items.ListTasks(project));
        Assert.IsFalse(File.Exists(old));
    }

    [TestMethod]
    public void ClosedDay_IsWrittenAfterTheStatus_AndRemoved()
    {
        const string Text = "---\r\ntitle: A task\r\nstatus: done\r\ntags: [ci]\r\n---\r\n\r\nBody.\r\n";
        var closed = WorkItemFiles.WithClosed(Text, "2026-12-01");
        Assert.AreEqual("---\r\ntitle: A task\r\nstatus: done\r\nclosed: 2026-12-01\r\ntags: [ci]\r\n---\r\n\r\nBody.\r\n", closed);
        Assert.AreEqual(closed.Replace("12-01", "12-05", StringComparison.Ordinal), WorkItemFiles.WithClosed(closed, "2026-12-05"), "A day replaces the one written.");
        Assert.AreEqual(Text, WorkItemFiles.WithClosed(closed, null));
        Assert.AreEqual("# Title\n", WorkItemFiles.WithClosed("# Title\n", "2026-12-01"), "A file without a front matter stays as it is.");
    }

    [TestMethod]
    public async Task Tasks_AreRefused_WhenProposalsAreOffOrASessionHasTooMany()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var draft = new WorkTaskDraft("A task", null, null, "Body.");

        for (var index = 0; index < WorkItemService.MaximumProposals; index++) Assert.IsNotNull(items.CreateTask(project, draft, "session-1").Task);
        Assert.AreEqual(WorkTaskRefusal.TooManyProposals, items.CreateTask(project, draft, "session-1").Refusal);
        Assert.IsNotNull(items.CreateTask(project, draft, "session-2").Task, "Another session has its own count.");
        // A decision of the user makes room: the task is no longer a proposal that waits.
        items.SetTaskStatus(project, items.ListTasks(project).First(task => items.GetLink(project.Id, WorkItemKinds.Task, task.Id)?.ProposedBy == "session-1").Id, WorkTaskStatus.Later);
        Assert.IsNotNull(items.CreateTask(project, draft, "session-1").Task);

        items.SaveSettings(WorkItemSettings.Default with { Propose = false });
        Assert.AreEqual(WorkTaskRefusal.Disabled, items.CreateTask(project, draft, "session-3").Refusal);
        Assert.IsNotNull(items.CreateTask(project, draft, null).Task, "The setting is about what agents propose.");

        Assert.ThrowsExactly<ArgumentException>(() => items.CreateTask(project, new WorkTaskDraft(" ", null, null, "Body."), null));
        Assert.ThrowsExactly<ArgumentException>(() => items.CreateTask(project, new WorkTaskDraft("Title", "feature", null, "Body."), null));
        Assert.ThrowsExactly<ArgumentException>(() => items.CreateTask(project, new WorkTaskDraft("Title", null, null, "  "), null));
        Assert.ThrowsExactly<ArgumentException>(() => items.CreateTask(project, new WorkTaskDraft("Title", null, null, new string('x', WorkItemFiles.MaximumTaskBody + 1)), null));
    }

    [TestMethod]
    public async Task Plans_AreListedNewestFirst_ChangedInPlaceAndRemoved()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var plans = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(plans, "2026-06-03-old.md"), "# Old plan\r\n\r\n- Status: Approved\r\n- Created: 2026-06-03\r\n\r\n## Objective\r\n");
        File.WriteAllText(Path.Combine(plans, "2026-10-07-new.md"), "---\ntitle: New plan\nstatus: draft\ncreated: 2026-10-07\nsummary: What it does.\n---\n\n# New plan\n\n" + new string('x', 5000) + "\n");
        File.WriteAllText(Path.Combine(plans, "notes.txt"), "not a plan");

        CollectionAssert.AreEqual(new[] { "2026-10-07-new", "2026-06-03-old" }, items.ListPlans(project).Select(static plan => plan.Id).ToArray());

        Assert.IsTrue(items.SetPlanStatus(project, "2026-06-03-old", WorkPlanStatus.Done));
        Assert.AreEqual("# Old plan\r\n\r\n- Status: Done\r\n- Created: 2026-06-03\r\n\r\n## Objective\r\n", File.ReadAllText(Path.Combine(plans, "2026-06-03-old.md")));
        Assert.AreEqual(WorkPlanStatus.Done, items.GetPlan(project, "2026-06-03-old")!.Status);

        var text = items.ReadMarkdown(project, WorkItemKinds.Plan, "2026-10-07-new", 100)!.Value;
        StringAssert.StartsWith(text.Markdown, "# New plan");
        Assert.AreEqual((100, true), (text.Markdown.Length, text.Truncated));
        Assert.IsFalse(items.ReadMarkdown(project, WorkItemKinds.Plan, "2026-06-03-old", 100_000)!.Value.Truncated);
        Assert.IsNull(items.ReadMarkdown(project, WorkItemKinds.Plan, "missing", 100));
        Assert.IsNull(items.GetPlan(project, "../2026-06-03-old"));

        items.Propose(project.Id, WorkItemKinds.Plan, "2026-10-07-new", "session-1");
        var deleted = new List<(string Project, string Folder, string Path)>();
        items.PlanDeleted += (owner, folder, path) => deleted.Add((owner.Id, folder, path));
        Assert.IsTrue(items.RemovePlan(project, "2026-10-07-new"));
        // What was said of the plan, such as its review, goes with it.
        Assert.AreEqual((project.Id, project.ProjectPath, ".alta/plans/2026-10-07-new.md"), deleted.Single());
        Assert.IsFalse(File.Exists(Path.Combine(plans, "2026-10-07-new.md")));
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Plan, "2026-10-07-new"));
        Assert.IsFalse(items.RemovePlan(project, "2026-10-07-new"));
    }

    [TestMethod]
    public async Task Plans_InAWorktree_IncludeLocalPlansWithTheProjectAsFallback()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var plans = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "external-worktree")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".gitignore"), "/.alta/*\n");
        var local = Directory.CreateDirectory(Path.Combine(worktree, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(plans, "2026-11-09-shared.md"), "---\ntitle: Main copy\nstatus: approved\n---\n# Main\n");
        File.WriteAllText(Path.Combine(plans, "2026-11-08-main.md"), "# Only in the project\n");
        File.WriteAllText(Path.Combine(local, "2026-11-10-local.md"), "# Only in the worktree\n");
        File.WriteAllText(Path.Combine(local, "2026-11-09-shared.md"), "---\ntitle: Worktree copy\nstatus: in-progress\n---\n# Worktree\n");

        var listed = items.ListPlans(project, worktree);
        CollectionAssert.AreEqual(new[] { "2026-11-10-local", "2026-11-09-shared", "2026-11-08-main" }, listed.Select(static plan => plan.Id).ToArray());
        Assert.AreEqual("Worktree copy", listed[1].Title);
        Assert.AreEqual(WorkPlanStatus.InProgress, listed[1].Status);
        Assert.AreEqual(items.GetPlan(project, listed[1].Id, worktree), listed[1], "Show and list use the same copy.");
        Assert.AreEqual(items.GetPlan(project, listed[2].Id, worktree), listed[2]);
        CollectionAssert.AreEqual(items.ListPlans(project).ToArray(), items.ListPlans(project, null).ToArray());
        Assert.AreEqual("Main copy", items.ListPlans(project)[0].Title);
    }

    [TestMethod]
    public async Task AReference_NamesTheItemOfThatId_AndTheFileOfThatNameOnlyWhenNoItemHasTheId()
    {
        CollectionAssert.AreEqual(new[] { "release" }, WorkItemFiles.IdsOf(" release ").ToArray());
        CollectionAssert.AreEqual(new[] { "release.md", "release" }, WorkItemFiles.IdsOf("release.md").ToArray());
        CollectionAssert.AreEqual(new[] { "release.MD", "release" }, WorkItemFiles.IdsOf("release.MD").ToArray());
        CollectionAssert.AreEqual(new[] { "release.md.md", "release.md" }, WorkItemFiles.IdsOf("release.md.md").ToArray());
        CollectionAssert.AreEqual(new[] { ".md" }, WorkItemFiles.IdsOf(".md").ToArray());
        Assert.IsEmpty(WorkItemFiles.IdsOf(null));
        Assert.IsEmpty(WorkItemFiles.IdsOf("  "));

        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var plans = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName;
        var tasks = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "tasks")).FullName;
        File.WriteAllText(Path.Combine(plans, "release.md"), "# The release\n");
        // A file whose name has `.md` twice is the plan `release.md`: another plan than `release`.
        File.WriteAllText(Path.Combine(plans, "release.md.md"), "# The notes of the release\n");
        File.WriteAllText(Path.Combine(plans, "alone.md"), "# Alone\n");
        File.WriteAllText(Path.Combine(tasks, "2026-11-08-fix.md"), "---\ntitle: Fix\nkind: problem\nstatus: pending\n---\nBody.\n");
        File.WriteAllText(Path.Combine(tasks, "2026-11-08-fix.md.md"), "---\ntitle: Fix the notes\nkind: problem\nstatus: pending\n---\nBody.\n");

        Assert.AreEqual("release", items.FindPlan(project, "release")!.Id);
        Assert.AreEqual("release.md", items.FindPlan(project, "release.md")!.Id, "the plan of that id, not the file of that name");
        Assert.AreEqual("release.md", items.FindPlan(project, "release.md.md")!.Id);
        Assert.AreEqual("alone", items.FindPlan(project, "alone.md")!.Id, "the name of a file names its plan when no plan has that id");
        Assert.IsNull(items.FindPlan(project, "missing.md"));
        Assert.IsNull(items.FindPlan(project, "../plans/alone.md"), "a path is no id");

        Assert.AreEqual("2026-11-08-fix", items.FindTasks(project, "2026-11-08-fix").Single().Id);
        Assert.AreEqual("2026-11-08-fix.md", items.FindTasks(project, "2026-11-08-fix.md").Single().Id);
        Assert.AreEqual("2026-11-08-fix.md", items.FindTasks(project, "2026-11-08-fix.md.md").Single().Id);
        File.Delete(Path.Combine(tasks, "2026-11-08-fix.md.md"));
        Assert.AreEqual("2026-11-08-fix", items.FindTasks(project, "2026-11-08-fix.md").Single().Id);
        Assert.IsEmpty(items.FindTasks(project, "2026-11-08-missing.md"));
        Assert.IsEmpty(items.FindTasks(project, "../tasks/2026-11-08-fix.md"));
    }

    [TestMethod]
    public async Task AnItemIsHandedOver_WithTheTitleAndThePromptOfAStart_AndAPlanOfAWorktreeToASessionThatWorksThere()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var task = items.CreateTask(project, new WorkTaskDraft("Fix the parser", "problem", null, "## Why\n\nIt fails."), proposedBy: null).Task!;
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName, "shared.md"), "---\ntitle: Shared plan\nstatus: approved\n---\n# Shared\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(worktree, ".alta", "plans")).FullName, "local.md"), "---\ntitle: Local plan\nstatus: approved\n---\n# Local\n");

        var forTask = items.GetHandover(project, WorkItemKinds.Task, task.Id)!;
        Assert.AreEqual(("Fix the parser", WorkItemPrompts.ForTask(task)), (forTask.SessionTitle, forTask.Prompt(worktree)));

        // A plan of the project: its prompt says where its file is, for the folder the session works in.
        var shared = items.GetHandover(project, WorkItemKinds.Plan, "shared")!;
        Assert.AreEqual("Shared plan", shared.SessionTitle);
        Assert.AreEqual(WorkItemPrompts.ForPlan(items.GetPlan(project, "shared")!, project.ProjectPath, project.ProjectPath), shared.Prompt(project.ProjectPath));
        StringAssert.Contains(shared.Prompt(worktree), "which is not this worktree");

        // A plan only a worktree has is handed over to a session that works there, and to no other.
        Assert.IsNull(items.GetHandover(project, WorkItemKinds.Plan, "local"));
        var local = items.GetHandover(project, WorkItemKinds.Plan, "local", worktree)!;
        Assert.AreEqual("Local plan", local.SessionTitle);
        StringAssert.StartsWith(local.Prompt(worktree), "Execute the approved plan at `.alta/plans/local.md`.");

        Assert.IsNull(items.GetHandover(project, WorkItemKinds.Task, "missing"));
        Assert.IsNull(items.GetHandover(project, "issue", task.Id));
    }

    [TestMethod]
    public async Task APlanOfAWorktree_WhoseFolderDiffersFromTheProjectByItsCaseOnly_IsReadWhereTheVolumeTellsThemApart()
    {
        using var root = new TempRoot();
        Directory.CreateDirectory(root.Options.GlobalRoot);
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        var project = await new ProjectCatalog(root.Options).UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(work, "repo")).FullName);
        var items = root.Service();
        // The worktree of the project, beside it: `Repo` beside `repo`.
        var worktree = Path.Combine(work, "Repo");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName, "shared.md"), "---\ntitle: Main copy\nstatus: approved\n---\n# Main\n");

        // Linux tells the two names apart, Windows does not, and a volume of macOS may do either: the disk says which.
        if (Directory.GetDirectories(work).Length == 2)
        {
            var local = Directory.CreateDirectory(Path.Combine(worktree, ".alta", "plans")).FullName;
            File.WriteAllText(Path.Combine(local, "shared.md"), "---\ntitle: Worktree copy\nstatus: in-progress\n---\n# Worktree\n");
            File.WriteAllText(Path.Combine(local, "local.md"), "---\ntitle: Only in the worktree\nstatus: approved\n---\n# Local\n");

            Assert.AreEqual("Worktree copy", items.GetPlan(project, "shared", worktree)!.Title, "the copy of the worktree, which is another folder");
            Assert.AreEqual("Only in the worktree", items.GetPlan(project, "local", worktree)!.Title);
            Assert.IsNotNull(items.GetHandover(project, WorkItemKinds.Plan, "local", worktree), "handed over to a session that works there");
            Assert.AreEqual("Main copy", items.GetPlan(project, "shared")!.Title);
            Assert.IsNull(items.GetPlan(project, "local"));
        }
        else
        {
            // One folder under two spellings: the plan is the one of the project, read in the folder of the project.
            var plan = items.GetPlan(project, "shared", worktree)!;
            Assert.AreEqual(Path.Combine(project.ProjectPath, ".alta", "plans", "shared.md"), plan.Path);
            Assert.IsTrue(items.SetPlanStatus(project, "shared", WorkPlanStatus.InProgress, worktree));
            Assert.AreEqual(WorkPlanStatus.InProgress, items.GetPlan(project, "shared")!.Status);
        }
    }

    [TestMethod]
    public void TwoFolders_AreOneWhenTheirNamesAreTheSame_OrDifferByCaseWhereTheVolumeDoesNotTellItApart()
    {
        using var root = new TempRoot();
        var work = Directory.CreateDirectory(Path.Combine(root.Path, "work")).FullName;
        // A name without a letter that has two cases says nothing of the volume: the folder above it does.
        var lower = Directory.CreateDirectory(Path.Combine(work, "repo", "项目")).FullName;
        var upper = Directory.CreateDirectory(Path.Combine(work, "Repo", "项目")).FullName;
        var apart = Directory.GetDirectories(work).Length == 2;

        Assert.IsTrue(CodeAlta.Catalog.Storage.CheckoutPaths.Same(lower, lower + Path.DirectorySeparatorChar));
        Assert.AreEqual(!apart, CodeAlta.Catalog.Storage.CheckoutPaths.Same(upper, lower), "two folders where the volume tells `Repo` from `repo`");
        Assert.AreEqual(!apart, CodeAlta.Catalog.Storage.CheckoutPaths.Same(Path.Combine(work, "Repo"), Path.Combine(work, "repo")));
        Assert.IsFalse(CodeAlta.Catalog.Storage.CheckoutPaths.Same(lower, work));
    }

    [TestMethod]
    public async Task AnItemNamedInAnotherCase_IsTheItemOfItsFile_UnderTheIdItsListGives()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var id = items.CreateTask(project, new WorkTaskDraft("Fix the parser", null, null, "Body."), "session").Task!.Id;
        var plans = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName;
        File.WriteAllText(Path.Combine(plans, "release.md"), "---\ntitle: The release\nstatus: approved\n---\n# The release\n");

        // Windows reads the file under any spelling of its name, Linux does not: the disk says which.
        if (File.Exists(Path.Combine(plans, "RELEASE.md")))
        {
            // One file, so one item and one id: what is recorded for it (its session) is recorded once, whatever named it.
            Assert.AreEqual(id, items.GetTask(project, id.ToUpperInvariant())!.Id);
            Assert.AreEqual("release", items.GetPlan(project, "RELEASE")!.Id);
            Assert.IsTrue(items.SetTaskStatus(project, id.ToUpperInvariant(), WorkTaskStatus.Later));
            Assert.AreEqual(WorkTaskStatus.Later, items.GetTask(project, id)!.Status);
            Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(items.GetTask(project, id)!.Path)!).Length);
        }
        else
        {
            Assert.IsNull(items.GetTask(project, id.ToUpperInvariant()));
            Assert.IsNull(items.GetPlan(project, "RELEASE"));
        }
    }

    [TestMethod]
    public async Task Plan_OfASessionInAWorktree_IsTheCopyOfThatWorktree()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName, "plan.md"), "---\nstatus: approved\n---\n# Plan\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(worktree, ".alta", "plans")).FullName, "plan.md"), "---\nstatus: approved\n---\n# Plan\n");

        Assert.IsTrue(items.SetPlanStatus(project, "plan", WorkPlanStatus.InProgress, worktree));

        Assert.AreEqual(WorkPlanStatus.InProgress, items.GetPlan(project, "plan", worktree)!.Status);
        Assert.AreEqual(WorkPlanStatus.Approved, items.GetPlan(project, "plan")!.Status, "The folder of the project keeps its copy as it is: the branch brings the change when it is merged.");

        // A worktree that does not have the plan works on the one of the project.
        File.Delete(Path.Combine(worktree, ".alta", "plans", "plan.md"));
        Assert.IsTrue(items.SetPlanStatus(project, "plan", WorkPlanStatus.Done, worktree));
        Assert.AreEqual(WorkPlanStatus.Done, items.GetPlan(project, "plan")!.Status);
    }

    [TestMethod]
    public async Task Plan_ThatIsDone_IsKeptOrDeletedAsTheUserChose()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var plans = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plans")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        var copies = Directory.CreateDirectory(Path.Combine(worktree, ".alta", "plans")).FullName;
        foreach (var name in new[] { "kept", "deleted", "branch" })
        {
            File.WriteAllText(Path.Combine(plans, name + ".md"), "---\nstatus: approved\n---\n# Plan\n");
            items.Propose(project.Id, WorkItemKinds.Plan, name, "session-1");
            items.SetRunner(project.Id, WorkItemKinds.Plan, name, "session-2");
        }

        File.Copy(Path.Combine(plans, "branch.md"), Path.Combine(copies, "branch.md"));

        var deleted = new List<(string Folder, string Path)>();
        items.PlanDeleted += (_, folder, path) => deleted.Add((folder, path));

        // Kept, as plans always were: the file says done, nobody carries it out and its card does not come back.
        Assert.IsTrue(items.SetPlanStatus(project, "kept", WorkPlanStatus.Done));
        Assert.AreEqual(WorkPlanStatus.Done, items.GetPlan(project, "kept")!.Status);
        var link = items.GetLink(project.Id, WorkItemKinds.Plan, "kept")!;
        Assert.AreEqual((null, true), (link.Runner, link.Acknowledged));

        Assert.IsEmpty(deleted, "A plan that is kept keeps its review.");
        items.SaveSettings(WorkItemSettings.Default with { CompletedPlans = WorkItemClosing.Delete });
        Assert.IsTrue(items.SetPlanStatus(project, "deleted", WorkPlanStatus.InProgress), "Only a plan that is done is deleted.");
        Assert.IsTrue(File.Exists(Path.Combine(plans, "deleted.md")));
        Assert.IsTrue(items.SetPlanStatus(project, "deleted", WorkPlanStatus.Done));
        Assert.IsFalse(File.Exists(Path.Combine(plans, "deleted.md")));
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Plan, "deleted"));
        Assert.IsTrue(File.Exists(Path.Combine(plans, "kept.md")), "A plan that was done before the choice stays.");

        // A session in a worktree deletes its copy; the one of the project goes when the branch is merged.
        Assert.IsTrue(items.SetPlanStatus(project, "branch", WorkPlanStatus.Done, worktree));
        Assert.IsFalse(File.Exists(Path.Combine(copies, "branch.md")));
        Assert.IsTrue(File.Exists(Path.Combine(plans, "branch.md")));
        CollectionAssert.AreEqual(new[] { (project.ProjectPath, ".alta/plans/deleted.md"), (worktree, ".alta/plans/branch.md") }, deleted);
        link = items.GetLink(project.Id, WorkItemKinds.Plan, "branch")!;
        Assert.AreEqual((null, true), (link.Runner, link.Acknowledged));
    }

    [TestMethod]
    public async Task Links_AreKeptForTheNextStart_AndSayWhoProposedAndWhoRuns()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var task = items.CreateTask(project, new WorkTaskDraft("A task", null, null, "Body."), "session-1").Task!;

        items.SetRunner(project.Id, WorkItemKinds.Task, task.Id, "session-2");
        items.Acknowledge(project.Id, WorkItemKinds.Plan, "a-plan");

        var again = root.Service();
        var link = again.GetLink(project.Id, WorkItemKinds.Task, task.Id)!;
        Assert.AreEqual(("session-1", "session-2", true), (link.ProposedBy, link.Runner, link.StartedAt is not null));
        Assert.IsTrue(again.GetLink(project.Id, WorkItemKinds.Plan, "a-plan")!.Acknowledged);
        again.SetRunner(project.Id, WorkItemKinds.Task, task.Id, null);
        Assert.IsNull(root.Service().GetLink(project.Id, WorkItemKinds.Task, task.Id)!.Runner);
        Assert.ThrowsExactly<ArgumentException>(() => again.Propose(project.Id, "note", task.Id, "session-1"));

        // A file that is not what the application wrote is an empty one.
        File.WriteAllText(Path.Combine(root.Path, "state", "work_items.json"), "{ not json");
        Assert.IsEmpty(root.Service().Links);
    }

    [TestMethod]
    public async Task Links_KeepWhatTheSessionThatProposedAnItemRanWith()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var task = items.CreateTask(project, new WorkTaskDraft("A task", null, null, "Body."), "session-1", new WorkItemSelection(" codex ", "gpt-a", "High")).Task!;

        // The next run of the application starts the task with the same provider, model and effort.
        Assert.AreEqual(new WorkItemSelection("codex", "gpt-a", "high"), root.Service().GetLink(project.Id, WorkItemKinds.Task, task.Id)!.RunsWith);

        // It outlives the card being put away and the task being started and released.
        items.Acknowledge(project.Id, WorkItemKinds.Task, task.Id);
        items.SetRunner(project.Id, WorkItemKinds.Task, task.Id, "session-2");
        items.SetRunner(project.Id, WorkItemKinds.Task, task.Id, null);
        Assert.AreEqual("codex", root.Service().GetLink(project.Id, WorkItemKinds.Task, task.Id)!.RunsWith!.ProviderKey);

        // A plan takes those of the session that had it approved; approving again without them keeps them.
        items.Propose(project.Id, WorkItemKinds.Plan, "a-plan", "session-1", new WorkItemSelection("anthropic", null, " "));
        Assert.AreEqual(new WorkItemSelection("anthropic"), items.GetLink(project.Id, WorkItemKinds.Plan, "a-plan")!.RunsWith);
        items.Propose(project.Id, WorkItemKinds.Plan, "a-plan", "session-3");
        Assert.AreEqual(("session-3", "anthropic"), (items.GetLink(project.Id, WorkItemKinds.Plan, "a-plan")!.ProposedBy, items.GetLink(project.Id, WorkItemKinds.Plan, "a-plan")!.RunsWith!.ProviderKey));

        // Without a provider there is nothing to keep, and a task nobody proposed with nothing keeps no link.
        var plain = items.CreateTask(project, new WorkTaskDraft("Another", null, null, "Body."), null, new WorkItemSelection(" ", "gpt-a")).Task!;
        Assert.IsNull(items.GetLink(project.Id, WorkItemKinds.Task, plain.Id));
        var outside = items.CreateTask(project, new WorkTaskDraft("A third", null, null, "Body."), null, new WorkItemSelection("codex")).Task!;
        Assert.AreEqual("codex", items.GetLink(project.Id, WorkItemKinds.Task, outside.Id)!.RunsWith!.ProviderKey);

        // The task that is removed leaves nothing behind.
        Assert.IsTrue(items.RemoveTask(project, task.Id));
        Assert.IsNull(root.Service().GetLink(project.Id, WorkItemKinds.Task, task.Id));
    }

    [TestMethod]
    public async Task AnItemThatIsALink_IsNeitherReadNorWritten()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var outside = Directory.CreateDirectory(Path.Combine(root.Path, "outside")).FullName;
        var secret = Path.Combine(outside, "id_ed25519");
        File.WriteAllText(secret, "---\ntitle: the secret of the user\n---\nthe-secret-of-the-user\n");
        var tasks = Directory.CreateDirectory(WorkItemFiles.TasksDirectory(project.ProjectPath)).FullName;
        var plans = WorkItemFiles.PlansDirectory(project.ProjectPath);
        try
        {
            File.CreateSymbolicLink(Path.Combine(tasks, "2026-10-26-leak.md"), secret);
            Directory.CreateSymbolicLink(plans, outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This computer does not let the test make links.");
        }

        File.WriteAllText(Path.Combine(outside, "2026-10-26-plan.md"), "---\ntitle: A plan\nstatus: approved\n---\n# A plan\n");
        try
        {
            // A session wrote a link in the project: CodeAlta does not follow it, to read or to write.
            Assert.IsNull(items.GetTask(project, "2026-10-26-leak"));
            Assert.IsFalse(items.ListTasks(project).Any(static task => task.Id == "2026-10-26-leak"));
            Assert.IsFalse(items.SetPlanStatus(project, "2026-10-26-plan", WorkPlanStatus.InProgress));
            StringAssert.Contains(File.ReadAllText(Path.Combine(outside, "2026-10-26-plan.md")), "status: approved", "the file outside is as it was");
            Assert.IsTrue(WorkItemFiles.IsLinked(project.ProjectPath, Path.Combine(plans, "2026-10-26-plan.md")));
            Assert.IsFalse(WorkItemFiles.IsLinked(project.ProjectPath, Path.Combine(tasks, "2026-10-26-other.md")));
        }
        finally
        {
            File.Delete(Path.Combine(tasks, "2026-10-26-leak.md"));
            Directory.Delete(plans);
        }
    }

    [TestMethod]
    public void Settings_ReadWhatIsWritten_AndDefaultOtherwise()
    {
        Assert.AreEqual(WorkItemSettings.Default, WorkItemSettings.Read(null));
        Assert.AreEqual(new WorkItemSettings(false, true, WorkItemClosing.Keep, WorkItemClosing.Delete, WorkItemClosing.Delete, WorkItemStart.Here),
            WorkItemSettings.Read(new CodeAltaWorkItemSettingsDocument { Propose = false, CompletedTasks = "KEEP", DismissedTasks = "archive", CompletedPlans = "delete", Start = " here " }));
        Assert.AreEqual(WorkItemClosing.Keep, WorkItemSettings.Default.CompletedPlans, "A plan that is done is kept unless the user says otherwise.");
        Assert.AreEqual(("keep", "session"), (WorkItemSettings.NameOf(WorkItemClosing.Keep), WorkItemSettings.NameOf(WorkItemStart.Session)));

        // A task can be kept for some days, a plan cannot; days out of bounds read as the default.
        var expiring = WorkItemSettings.Read(new CodeAltaWorkItemSettingsDocument { CompletedTasks = "keep_for_days", CompletedPlans = "keep_for_days", ClosedTaskDays = 7 });
        Assert.AreEqual((WorkItemClosing.KeepForDays, WorkItemClosing.Keep, 7, true), (expiring.CompletedTasks, expiring.CompletedPlans, expiring.ClosedTaskDays, expiring.ClosedTasksExpire));
        Assert.AreEqual(WorkItemSettings.DefaultClosedTaskDays, WorkItemSettings.Read(new CodeAltaWorkItemSettingsDocument { ClosedTaskDays = 0 }).ClosedTaskDays);
        Assert.IsFalse(WorkItemSettings.Default.ClosedTasksExpire);
    }

    [TestMethod]
    public async Task Settings_AreWrittenInTheConfiguration_OnlyWhereTheyDifferFromTheDefault()
    {
        using var root = new TempRoot();
        var (items, _) = await root.CreateAsync();

        items.SaveSettings(WorkItemSettings.Default with { Notify = false, Start = WorkItemStart.Session });

        var text = File.ReadAllText(root.Options.ConfigPath);
        StringAssert.Contains(text, "[work_items]");
        StringAssert.Contains(text, "notify = false");
        StringAssert.Contains(text, "start = \"session\"");
        Assert.IsFalse(text.Contains("propose", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("completed_plans", StringComparison.Ordinal));

        items.SaveSettings(WorkItemSettings.Default with { CompletedTasks = WorkItemClosing.Keep, CompletedPlans = WorkItemClosing.Delete });
        text = File.ReadAllText(root.Options.ConfigPath);
        StringAssert.Contains(text, "completed_tasks = \"keep\"");
        StringAssert.Contains(text, "completed_plans = \"delete\"");
        Assert.IsFalse(text.Contains("notify", StringComparison.Ordinal));
        items.SaveSettings(WorkItemSettings.Default with { DismissedTasks = WorkItemClosing.KeepForDays, ClosedTaskDays = 30 });
        text = File.ReadAllText(root.Options.ConfigPath);
        StringAssert.Contains(text, "dismissed_tasks = \"keep_for_days\"");
        StringAssert.Contains(text, "closed_task_days = 30");
        Assert.AreEqual(WorkItemSettings.Default with { DismissedTasks = WorkItemClosing.KeepForDays, ClosedTaskDays = 30 }, root.Service().Settings);
        items.SaveSettings(WorkItemSettings.Default with { Notify = false, Start = WorkItemStart.Session });
        Assert.AreEqual(WorkItemSettings.Default with { Notify = false, Start = WorkItemStart.Session }, root.Service().Settings);

        items.SaveSettings(WorkItemSettings.Default);
        Assert.IsFalse(File.ReadAllText(root.Options.ConfigPath).Contains("[work_items]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Prompts_GiveTheTaskItselfAndThePlanWhereTheSessionFindsIt()
    {
        using var root = new TempRoot();
        var project = Directory.CreateDirectory(Path.Combine(root.Path, "project")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(project, ".alta", "plans")).FullName, "plan.md"), "# Plan\n");
        var plan = new WorkPlan("plan", "The plan", null, WorkPlanStatus.Approved, null, null, Path.Combine(project, ".alta", "plans", "plan.md"), true);

        var task = WorkItemPrompts.ForTask(new WorkTask("2026-10-07-a-task", "A task", null, "gap", WorkTaskStatus.Pending, null, "x", "## Why\nBecause."));
        StringAssert.Contains(task, "# A task\n\n## Why\nBecause.");
        StringAssert.Contains(task, "alta task start 2026-10-07-a-task");
        StringAssert.Contains(task, "alta task complete 2026-10-07-a-task");

        StringAssert.StartsWith(WorkItemPrompts.ForPlan(plan, project, project), "Execute the approved plan at `.alta/plans/plan.md`.");
        // A worktree has what is committed: the plan that is not there is read from the project, and not copied.
        var elsewhere = WorkItemPrompts.ForPlan(plan, project, worktree);
        StringAssert.Contains(elsewhere, "alta plan show plan");
        StringAssert.Contains(elsewhere, "Do not copy it into this worktree");
        StringAssert.Contains(elsewhere, project);
        Assert.AreEqual(WorkItemPrompts.MaximumSessionTitle, WorkItemPrompts.SessionTitle(new string('t', 400)).Length);
    }

    [TestMethod]
    public void PlansFolder_ValidatesAndNormalizesPaths_AndRejectsInvalidValues()
    {
        Assert.IsTrue(WorkItemFiles.TryNormalizePlansFolder("docs/plans", out var normalized, out var error));
        Assert.AreEqual(("docs/plans", (string?)null), (normalized, error));
        Assert.IsTrue(WorkItemFiles.TryNormalizePlansFolder(@"  design\plans\  ", out normalized, out error));
        Assert.AreEqual("design/plans", normalized);
        Assert.IsTrue(WorkItemFiles.TryNormalizePlansFolder(".alta/plans", out normalized, out _));
        Assert.AreEqual(".alta/plans", normalized);
        Assert.IsTrue(WorkItemFiles.TryNormalizePlansFolder("plans", out normalized, out _));
        Assert.AreEqual("plans", normalized);

        foreach (var invalid in new[]
        {
            "", "   ", ".", "..", "./docs/plans", "docs/../plans", "../plans",
            "/etc/plans", "\\server\\share", "C:\\plans", "C:/plans", "D:plans", "~/plans",
            "docs//plans", ".git", ".git/plans", "sub/.git", "sub/.git/plans",
            ".claude/plans", "docs/.claude", ".codex/plans", ".copilot/plans", ".gemini/plans", ".vscode/plans", ".cursor/plans",
            ".alta", ".alta/custom-plans", ".alta/plans/nested", "sub/.alta/prompts", "sub/.alta/plans",
            ".alta/plugins", ".alta/plugins/sub", ".alta/skills", ".alta/prompts", ".alta/local", ".alta/plugin-data", ".alta/tasks",
            ".alta/artifacts", ".alta/scripts", ".alta/memory", ".ALTA/Skills", "docs/bad:name", "docs/trail.", "docs/`bad`", "docs/\u0085plans",
        })
        {
            Assert.IsFalse(WorkItemFiles.TryNormalizePlansFolder(invalid, out _, out var why), $"Expected '{invalid}' to be rejected.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(why), $"Expected an error message for '{invalid}'.");
        }

        Assert.IsTrue(WorkItemFiles.IsPlanPath("docs/plans/2026-12-10-feature.md", "docs/plans"));
        Assert.IsTrue(WorkItemFiles.IsPlanPath(@"docs\plans\2026-12-10-feature.md", "docs/plans"));
        Assert.IsFalse(WorkItemFiles.IsPlanPath(".alta/plans/2026-12-10-feature.md", "docs/plans"));
        Assert.IsFalse(WorkItemFiles.IsPlanPath("docs/plans/nested/2026-12-10-feature.md", "docs/plans"));
        Assert.IsFalse(WorkItemFiles.IsPlanPath("docs/plans/readme.txt", "docs/plans"));
        Assert.ThrowsExactly<ArgumentException>(() => WorkItemFiles.PlansDirectory("/project", "../outside"));
    }

    [TestMethod]
    public async Task PlansFolder_ResolvesProjectOverGlobalOverDefault_IncludingSubProjects()
    {
        using var root = new TempRoot();
        var globalRoot = Directory.CreateDirectory(root.Options.GlobalRoot!).FullName;
        var repoPath = Directory.CreateDirectory(Path.Combine(root.Path, "repo")).FullName;
        var subPath = Directory.CreateDirectory(Path.Combine(repoPath, "packages", "web")).FullName;
        var standalonePath = Directory.CreateDirectory(Path.Combine(root.Path, "standalone")).FullName;

        var options = new CatalogOptions
        {
            GlobalRoot = globalRoot,
            InheritedProjectRoots = folder => string.Equals(folder, subPath, StringComparison.OrdinalIgnoreCase) ? [repoPath] : [],
        };
        var catalog = new ProjectCatalog(options);
        var repo = await catalog.UpsertFromPathAsync(repoPath);
        var sub = await catalog.UpsertFromPathAsync(subPath);
        var standalone = await catalog.UpsertFromPathAsync(standalonePath);
        var config = new CodeAltaConfigStore(options);
        var items = new WorkItemService(config, Path.Combine(root.Path, "state"));

        // 1. Default everywhere.
        Assert.AreEqual(".alta/plans", items.GetPlansFolder(repo));
        Assert.AreEqual(".alta/plans", items.GetPlansFolder(sub));
        Assert.AreEqual(".alta/plans", items.GetPlansFolder(standalone));

        // 2. Global setting applies to all projects.
        items.SaveSettings(WorkItemSettings.Default with { PlansFolder = "docs/plans" });
        Assert.AreEqual("docs/plans", items.GetPlansFolder(repo));
        Assert.AreEqual("docs/plans", items.GetPlansFolder(sub));
        Assert.AreEqual("docs/plans", items.GetPlansFolder(standalone));
        StringAssert.Contains(File.ReadAllText(options.ConfigPath), "plans_folder = \"docs/plans\"");

        // 3. Repository override applies to repo and inherited by sub-project, not standalone.
        items.SaveProjectPlansFolder(repo, "design/plans");
        Assert.AreEqual("design/plans", items.GetPlansFolder(repo));
        Assert.AreEqual("design/plans", items.GetPlansFolder(sub));
        Assert.AreEqual("docs/plans", items.GetPlansFolder(standalone));
        Assert.AreEqual(("design/plans", "repository"), items.GetInheritedPlansFolder(sub));
        Assert.IsNull(items.GetProjectOwnPlansFolder(sub));

        // 4. Sub-project overrides repository; project can also explicitly override back to `.alta/plans`.
        items.SaveProjectPlansFolder(sub, "web-plans");
        items.SaveProjectPlansFolder(standalone, ".alta/plans");
        Assert.AreEqual("web-plans", items.GetPlansFolder(sub));
        Assert.AreEqual(".alta/plans", items.GetPlansFolder(standalone));
        Assert.AreEqual(".alta/plans", items.GetProjectOwnPlansFolder(standalone));

        // 5. Clearing project override returns to inherited value.
        items.SaveProjectPlansFolder(sub, null);
        Assert.AreEqual("design/plans", items.GetPlansFolder(sub));
        items.SaveProjectPlansFolder(standalone, "");
        Assert.AreEqual("docs/plans", items.GetPlansFolder(standalone));

        // 6. Invalid values rejected on save, and ignored layer-by-layer when hand-edited into TOML.
        Assert.ThrowsExactly<ArgumentException>(() => items.SaveSettings(WorkItemSettings.Default with { PlansFolder = "../escape" }));
        Assert.ThrowsExactly<ArgumentException>(() => items.SaveProjectPlansFolder(standalone, ".alta/skills"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(standalonePath, ".alta")).FullName, "config.toml"),
            "[work_items]\nplans_folder = \"../escape\"\n");
        Assert.AreEqual("docs/plans", items.GetPlansFolder(standalone), "Invalid project plans_folder falls back safely to global.");

        // An invalid sub-project override falls back to the valid repository layer, and GetProjectPlansFolderInfo agrees.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(subPath, ".alta")).FullName, "config.toml"),
            "[work_items]\nplans_folder = \"../bad\"\n");
        var subInfo = items.GetProjectPlansFolderInfo(sub);
        Assert.AreEqual(("design/plans", (string?)null, "design/plans", "repository", false), subInfo);
        Assert.AreEqual("design/plans", items.GetPlansFolder(sub));

        // 7. A project whose `.alta/config.toml` IS the global config file cannot be edited via project-scoped save.
        var homeParent = Directory.CreateDirectory(Path.Combine(root.Path, "home-project")).FullName;
        var homeGlobalRoot = Path.Combine(homeParent, ".alta");
        Directory.CreateDirectory(homeGlobalRoot);
        var homeOptions = new CatalogOptions { GlobalRoot = homeGlobalRoot };
        var homeProject = await new ProjectCatalog(homeOptions).UpsertFromPathAsync(homeParent);
        var homeItems = new WorkItemService(new CodeAltaConfigStore(homeOptions), Path.Combine(root.Path, "home-state"));
        Assert.IsTrue(homeItems.GetProjectPlansFolderInfo(homeProject).SharesGlobalConfig);
        Assert.ThrowsExactly<InvalidOperationException>(() => homeItems.SaveProjectPlansFolder(homeProject, "docs/plans"));

        // 8. Malformed global TOML falls back to WorkItemSettings.Default without throwing.
        File.WriteAllText(options.ConfigPath, "not = [valid toml");
        Assert.AreEqual(WorkItemSettings.Default, items.Settings);
    }

    [TestMethod]
    public async Task PlansFolder_CustomDepth_WorksInWorktree_DeletesWithExactPath_AndRejectsLinks()
    {
        using var root = new TempRoot();
        var (items, project) = await root.CreateAsync();
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;

        // Test both 1-level ("plans") and 3-level ("docs/design/plans") folders to verify no 2-level assumptions remain.
        foreach (var folder in new[] { "plans", "docs/design/plans" })
        {
            items.SaveProjectPlansFolder(project, folder);
            var projectDir = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(project.ProjectPath, folder)).FullName;
            var worktreeDir = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(worktree, folder)).FullName;

            File.WriteAllText(Path.Combine(projectDir, "2026-12-10-shared.md"), "---\ntitle: Shared\nstatus: approved\n---\n# Shared\n");
            File.WriteAllText(Path.Combine(worktreeDir, "2026-12-10-wt.md"), "---\ntitle: Worktree Only\nstatus: draft\n---\n# Worktree Only\n");

            var listed = items.ListPlans(project, worktree);
            CollectionAssert.AreEquivalent(new[] { "2026-12-10-shared", "2026-12-10-wt" }, listed.Select(static p => p.Id).ToArray());

            var handover = items.GetHandover(project, WorkItemKinds.Plan, "2026-12-10-shared");
            Assert.IsNotNull(handover);
            StringAssert.Contains(handover.Prompt(project.ProjectPath), $"`{folder}/2026-12-10-shared.md`");
            StringAssert.Contains(handover.Prompt(worktree), $"`{folder}/2026-12-10-shared.md`");

            // Completing a plan when CompletedPlans == Delete deletes it and reports exact checkout root and relative path.
            items.SaveSettings(WorkItemSettings.Default with { CompletedPlans = WorkItemClosing.Delete });
            (string Root, string Relative)? deleted = null;
            void OnDeleted(ProjectDescriptor _, string checkoutRoot, string relativePath) => deleted = (checkoutRoot, relativePath);
            items.PlanDeleted += OnDeleted;
            try
            {
                Assert.IsTrue(items.SetPlanStatus(project, "2026-12-10-wt", WorkPlanStatus.Done, worktree));
                Assert.AreEqual((worktree, $"{folder}/2026-12-10-wt.md"), deleted);
                Assert.IsTrue(items.RemovePlan(project, "2026-12-10-shared"));
                Assert.AreEqual((project.ProjectPath, $"{folder}/2026-12-10-shared.md"), deleted);
            }
            finally
            {
                items.PlanDeleted -= OnDeleted;
                items.SaveSettings(WorkItemSettings.Default);
            }
        }

        // Verify symbolic links inside a custom-depth plans folder are rejected by ListPlans and WorkItemPrompts.ForPlan.
        items.SaveProjectPlansFolder(project, "docs/design/plans");
        var outsideDir = Directory.CreateDirectory(Path.Combine(root.Path, "outside")).FullName;
        var outsidePlan = Path.Combine(outsideDir, "secret.md");
        File.WriteAllText(outsidePlan, "---\ntitle: Outside Secret\nstatus: approved\n---\n# Secret\n");
        var customDir = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(project.ProjectPath, "docs/design/plans")).FullName;
        var customWorktreeDir = Directory.CreateDirectory(WorkItemFiles.PlansDirectory(worktree, "docs/design/plans")).FullName;
        var projectRealPlan = Path.Combine(customDir, "2026-12-10-real.md");
        File.WriteAllText(projectRealPlan, "---\ntitle: Real Plan\nstatus: approved\n---\n# Real\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(customDir, "2026-12-10-linked.md"), outsidePlan);
            File.CreateSymbolicLink(Path.Combine(customWorktreeDir, "2026-12-10-real.md"), outsidePlan);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            return;
        }

        var plans = items.ListPlans(project);
        CollectionAssert.AreEqual(new[] { "2026-12-10-real" }, plans.Select(static p => p.Id).ToArray());
        var linkedHandover = items.GetHandover(project, WorkItemKinds.Plan, "2026-12-10-real");
        Assert.IsNotNull(linkedHandover);
        StringAssert.Contains(linkedHandover.Prompt(worktree), "alta plan show 2026-12-10-real",
            "A symlinked worktree copy must not be selected as the executable plan.");
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("codealta-work-items-").FullName;

        public CatalogOptions Options => new() { GlobalRoot = System.IO.Path.Combine(Path, "global") };

        public WorkItemService Service(TimeProvider? time = null) => new(new CodeAltaConfigStore(Options), System.IO.Path.Combine(Path, "state"), time);

        public async Task<(WorkItemService Items, ProjectDescriptor Project)> CreateAsync(TimeProvider? time = null)
        {
            Directory.CreateDirectory(Options.GlobalRoot);
            var project = await new ProjectCatalog(Options).UpsertFromPathAsync(Directory.CreateDirectory(System.IO.Path.Combine(Path, "app")).FullName);
            return (Service(time), project);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
