using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.CodeMode;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Orchestration.Tests;

/// <summary>The sessions scripts start, and scripts as background work of their session, on a host with a scripted provider.</summary>
[TestClass]
public sealed class CodeModeAgentsTests
{
    private static readonly TimeSpan Hang = TestDeadlines.Hang;

    private static async Task<(HeadlessTestRoot Root, ScriptedTurnProvider Provider, CodeAltaHost Host, HeadlessSessionDriver Driver, HeadlessSession Parent)> CreateAsync()
    {
        var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, fullTrust: true, headlessInstructions: true);
        var driver = new HeadlessSessionDriver(host);
        var opened = await driver.OpenAsync(new HeadlessSessionRequest { ProjectFolder = root.ProjectRoot, ModelRef = "scripted:scripted-model" });
        Assert.AreEqual(HeadlessOpenStatus.Created, opened.Status, opened.Message);
        var parent = opened.Session!;
        provider.Script(parent.SessionId, ScriptedTurnProvider.Reply("Parent ready."));
        Assert.AreEqual(HeadlessRunStatus.Completed, (await driver.RunAsync(parent, new HeadlessPrompt("start")).WithinAsync(Hang)).Status);
        return (root, provider, host, driver, parent);
    }

    [TestMethod]
    public async Task AChildAnswersOnlyTheScript_AndIsRecordedAsCreatedByAWorkflow()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Child answer."));
        var parentRequests = provider.RequestsOf(parent.SessionId).Length;

        var result = await host.CodeModeAgents.RunAsync(parent.SessionId,
            new CodeModeAgentRequest("Review the parser.") { RunId = "run-1", StepId = "review", Title = "Review" }, CancellationToken.None).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        Assert.IsTrue(result.Succeeded, result.Failure);
        Assert.AreEqual("Child answer.", result.Answer);
        var child = await host.RuntimeService.TryGetResumableSessionAsync(result.SessionId!, CancellationToken.None);
        Assert.AreEqual(parent.SessionId, child!.ParentSessionId);
        Assert.AreEqual(AltaActorProvenance.WorkflowKind, child.CreatedBy?.Kind);
        Assert.AreEqual("workflow:run-1/review", child.CreatedBy?.CorrelationId);
        Assert.AreEqual(parentRequests, provider.RequestsOf(parent.SessionId).Length, "the answer of the child is not a prompt of its parent");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADirectPromptAfterTheScript_ReportsProgressAndTheAnswerToTheParent(bool human)
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("<notify-parent>Private progress.</notify-parent>Private answer."));
        var result = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Start.") { RunId = "direct" }, default).WithinAsync(Hang);
        Assert.IsTrue(result.Succeeded, result.Failure);
        var runtime = host.RuntimeService;
        var child = (await runtime.TryGetResumableSessionAsync(result.SessionId!))!;
        provider.Script(child.SessionId, ScriptedTurnProvider.Reply("<notify-parent>Public progress.</notify-parent>Public answer."));
        await runtime.SendAsync(child, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions
        {
            Input = AgentInput.Text("Continue."),
            SourceSessionId = human ? null : parent.SessionId,
            Provenance = human ? null : AgentPromptProvenance.AgentSession,
        }).WithinAsync(Hang);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        var messages = JsonSerializer.Serialize(provider.RequestsOf(parent.SessionId).Last().Conversation);
        StringAssert.Contains(messages, "Public progress.");
        StringAssert.Contains(messages, "Public answer.");
        Assert.IsFalse(messages.Contains("Private", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AQueuedContinuationAfterCancellation_RunsAndReportsItsOwnFailure()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Turns.Enqueue(ScriptedTurnProvider.WaitThenReply(new TaskCompletionSource().Task, "Never.", entered));
        var pending = host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Start.") { RunId = "cancel" }, cancel.Token);
        await entered.Task.WithinAsync(Hang);
        await cancel.CancelAsync();
        var result = await pending.WithinAsync(Hang);
        Assert.AreEqual("aborted", result.Status);
        var runtime = host.RuntimeService;
        var child = (await runtime.TryGetResumableSessionAsync(result.SessionId!))!;
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length);
        provider.Script(child.SessionId, ScriptedTurnProvider.Fail(AgentFailureKind.Other, "Follow-up failed."));
        await runtime.QueuePromptAsync(child, "Continue.", "queue", new AltaActorProvenance { Kind = "agent", SourceSessionId = parent.SessionId });
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(2, provider.RequestsOf(child.SessionId).Length);
        var messages = provider.RequestsOf(parent.SessionId);
        Assert.AreEqual(2, messages.Length);
        StringAssert.Contains(JsonSerializer.Serialize(messages.Last().Conversation), "Follow-up failed.");
    }

    [TestMethod]
    public async Task AKeptChildAndItsNestedWork_SwitchRecipientOnlyOnTheFirstDirectTurn()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        var runtime = host.RuntimeService;
        var agents = (CodeModeAgents)host.CodeModeAgents;
        var opened = await agents.OpenAsync(parent.SessionId, new CodeModeAgentRequest("") { RunId = "nested" }, default).WithinAsync(Hang);
        var id = opened.SessionId!;
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        async Task DelegateAsync()
        {
            var grandchild = await runtime.CreateProjectSessionAsync(host.CurrentProject, options, "Grandchild", id, null, null, null, Guid.CreateVersion7().ToString());
            provider.Script(grandchild.SessionId, ScriptedTurnProvider.Reply("Grandchild result."));
            _ = runtime.SendAsync(grandchild, options, new AgentSendOptions { Input = AgentInput.Text("Investigate.") });
        }

        provider.Script(id, ScriptedTurnProvider.DoThenReply(DelegateAsync, "Checking."), ScriptedTurnProvider.Reply("Private conclusion."));
        var answer = await agents.AskAsync("nested", id, "Start.", null, null, default).WithinAsync(Hang);
        Assert.AreEqual("Private conclusion.", answer.Answer, answer.Failure);
        Assert.IsTrue(runtime.IsScriptChildBusy(id), "The script still keeps this idle child.");
        await agents.ForgetRunAsync("nested");
        Assert.IsFalse(runtime.IsScriptChildBusy(id));

        // No driver remains, but a delayed host prompt still belongs to the script's work.
        provider.Script(id, ScriptedTurnProvider.Reply("Private reminder."));
        await runtime.DeliverHostPromptAsync(id, "Reminder.", SessionPromptProvenance.ReminderPromptKind);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(id, ScriptedTurnProvider.WaitThenReply(release.Task, "Private job result.", entered));
        var job = runtime.DeliverHostPromptAsync(id, "Job done.", SessionRuntimeService.JobPromptKind);
        try
        {
            await entered.Task.WithinAsync(Hang);
            var active = (await runtime.TryGetResumableSessionAsync(id))!;
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SteerAsync(active, options, new AgentSteerOptions
            {
                Input = AgentInput.Text("Too soon."), SourceSessionId = parent.SessionId, Provenance = AgentPromptProvenance.AgentSession,
            }));
        }
        finally { release.TrySetResult(); }
        await job.WithinAsync(Hang);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length);
        Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(id).WithinAsync(Hang));

        var child = (await runtime.TryGetResumableSessionAsync(id))!;
        provider.Script(id, ScriptedTurnProvider.DoThenReply(DelegateAsync, "Checking again."), ScriptedTurnProvider.Reply("Public conclusion."));
        await runtime.QueuePromptAsync(child, "Continue.", "message", new AltaActorProvenance { Kind = "agent", SourceSessionId = parent.SessionId });
        await runtime.WhenSettledAsync(id).WithinAsync(Hang);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        StringAssert.Contains(JsonSerializer.Serialize(provider.RequestsOf(parent.SessionId).Last().Conversation), "Public conclusion.");
        Assert.IsTrue(await runtime.DetachRuntimeSessionAsync(id).WithinAsync(Hang));

        // A continuation that reattaches for the result of a job or reminder must not revert to script delivery.
        provider.Script(id, ScriptedTurnProvider.Reply("Public job result."), ScriptedTurnProvider.Reply("Public reminder."));
        await runtime.DeliverHostPromptAsync(id, "Later job.", SessionRuntimeService.JobPromptKind);
        await runtime.WhenSettledAsync(id).WithinAsync(Hang);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        await runtime.DeliverHostPromptAsync(id, "Reminder.", SessionPromptProvenance.ReminderPromptKind);
        await runtime.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        var messages = JsonSerializer.Serialize(provider.RequestsOf(parent.SessionId).Last().Conversation);
        StringAssert.Contains(messages, "Public job result.");
        StringAssert.Contains(messages, "Public reminder.");
        Assert.IsFalse(messages.Contains("Private", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AStopThatOutlivesTheDriversGrace_StillGuardsTheChild()
    {
        var (root, _, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        var runtime = host.RuntimeService;
        var agents = (CodeModeAgents)host.CodeModeAgents;
        var id = (await agents.OpenAsync(parent.SessionId, new CodeModeAgentRequest("") { RunId = "stop" }, default)).SessionId!;
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = runtime.CancelOwnedSend;
        runtime.CancelOwnedSend = sessionId => sessionId == id ? stop.Task : cancel?.Invoke(sessionId);
        using var grace = new CancellationTokenSource();
        try
        {
            var abort = runtime.AbortTreeAsync(id, "timeout", grace.Token);
            await grace.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => abort.WithinAsync(Hang));
            await agents.ForgetRunAsync("stop");
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, host.Commands.AdmitSend(new("early", id, "Continue.")).Kind);
        }
        finally
        {
            runtime.CancelOwnedSend = cancel;
            stop.TrySetResult();
        }
    }

    [TestMethod]
    public async Task ClosingAKeptSessionDuringAnAsk_DoesNotReleaseItUntilTheAskStops()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        var agents = (CodeModeAgents)host.CodeModeAgents;
        var id = (await agents.OpenAsync(parent.SessionId, new CodeModeAgentRequest("") { RunId = "closing" }, default)).SessionId!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        provider.Script(id, ScriptedTurnProvider.WaitThenReply(new TaskCompletionSource().Task, "Never.", entered));
        var pending = agents.AskAsync("closing", id, "Start.", null, null, cancel.Token);
        await entered.Task.WithinAsync(Hang);
        await agents.ForgetRunAsync("closing");
        Assert.IsTrue(host.RuntimeService.IsScriptChildBusy(id));
        await cancel.CancelAsync();
        Assert.AreEqual("aborted", (await pending.WithinAsync(Hang)).Status);
        Assert.IsFalse(host.RuntimeService.IsScriptChildBusy(id));
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length);
    }

    [TestMethod]
    public async Task AChild_IsCreatedInTheSpaceOfItsParent()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, fullTrust: true, headlessInstructions: true);
        await using var driver = new HeadlessSessionDriver(host);
        var space = (await host.SpaceCatalog.CreateAsync("Business")).Space!;
        var parent = (await driver.OpenAsync(new HeadlessSessionRequest { ProjectFolder = root.ProjectRoot, ModelRef = "scripted:scripted-model" })).Session!;
        var moved = await host.Commands.MoveSessionToSpaceAsync(parent.SessionId, space.Id);
        Assert.AreEqual("ok", moved.Status, string.Join(" ", moved.Warnings));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Child answer."));

        var result = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Look.") { RunId = "run-s" }, CancellationToken.None).WithinAsync(Hang);

        Assert.IsTrue(result.Succeeded, result.Failure);
        var child = await host.RuntimeService.TryGetResumableSessionAsync(result.SessionId!, CancellationToken.None);
        Assert.AreEqual(space.Id, child!.SpaceId, "the child is listed under its parent, not in the other spaces of its project");
    }

    [TestMethod]
    public async Task ARun_WritesItsRecordsInTheJournalOfItsSession_InOrder_BeforeItsResult()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Child answer."));

        var run = host.CodeModeRuns.TryStart(parent.SessionId, "Fan out", 1000, "call-9", async (observer, token) =>
        {
            var runId = ((CodeModeRunHandle)observer).Id;
            await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Look.") { RunId = runId, StepId = "look" }, token);
            return new CodeModeRunResult(CodeModeRunStatus.Completed, TimeSpan.FromMilliseconds(5));
        }, out var refusal);
        Assert.IsNotNull(run, refusal);
        await run!.Completion.WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        var descriptor = await host.RuntimeService.TryGetResumableSessionAsync(parent.SessionId, CancellationToken.None);
        var history = await host.RuntimeService.TryReadStoredHistoryAsync(descriptor!, CancellationToken.None);
        var records = history!.OfType<AgentWorkflowEvent>().Where(record => record.WorkflowRunId == run.Id).ToArray();
        CollectionAssert.AreEqual(new[] { AgentWorkflowEventKind.RunStarted, AgentWorkflowEventKind.SessionStarted, AgentWorkflowEventKind.SessionEnded, AgentWorkflowEventKind.RunEnded },
            records.Select(static record => record.Kind).ToArray());
        Assert.IsTrue(records.All(static record => record.RunId is null && record.CallId == "call-9"), "a run's records belong to no turn, and name the call that runs it");
        Assert.AreEqual("Fan out", records[0].Title);
        Assert.AreEqual("look", records[1].StepId);
        Assert.IsFalse(string.IsNullOrEmpty(records[1].ProviderKey), "the start of a session names its provider");
        Assert.IsFalse(string.IsNullOrEmpty(records[1].ModelId), "and its model");
        Assert.AreEqual("completed", records[2].Status);
        Assert.AreEqual("completed", records[3].Status);
    }

    [TestMethod]
    public async Task AChildAskedForAWorktree_WorksInANewWorktreeOfTheProject_OnABranchOfItsOwn()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        if (!Git(root.ProjectRoot, "init", "-q", "-b", "main")) Assert.Inconclusive("git is not installed.");
        foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.invalid"), ("commit.gpgsign", "false") }) Git(root.ProjectRoot, "config", name, value);
        File.WriteAllText(Path.Combine(root.ProjectRoot, "a.txt"), "one\n");
        Git(root.ProjectRoot, "add", "-A");
        Assert.IsTrue(Git(root.ProjectRoot, "commit", "-q", "-m", "one"));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("First."));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Second."));

        // Two children that change files at the same time, each in a worktree of its own.
        var results = await Task.WhenAll(
            host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Try one way.") { RunId = "run-w", Worktree = true }, CancellationToken.None),
            host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Try another.") { RunId = "run-w", Worktree = true }, CancellationToken.None)).WithinAsync(Hang);

        foreach (var result in results)
        {
            Assert.IsTrue(result.Succeeded, result.Failure);
            Assert.IsTrue(File.Exists(Path.Combine(result.WorktreeFolder!, "a.txt")), "the worktree is a checkout of the project");
            StringAssert.StartsWith(result.WorktreeBranch, "alta/");
            var child = await host.RuntimeService.TryGetResumableSessionAsync(result.SessionId!, CancellationToken.None);
            Assert.AreEqual(Path.GetFullPath(result.WorktreeFolder!), Path.GetFullPath(child!.WorktreeDirectory!), true, "the child works in its worktree");
            Assert.AreEqual(parent.Descriptor.ProjectRef, child.ProjectRef, "of the project of its parent");
        }

        Assert.AreNotEqual(results[0].WorktreeBranch, results[1].WorktreeBranch);
        Assert.IsTrue(Directory.Exists(results[0].WorktreeFolder), "the worktree stays when its session closes, with the work to merge");
    }

    [TestMethod]
    public async Task AChild_DoesWithoutTheToolsOfItsParent_AndOneThatWouldHaveAToolItsParentDoesWithoutIsRefused()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        var prompts = Directory.CreateDirectory(Path.Combine(root.GlobalRoot, "prompts", "agents")).FullName;
        File.WriteAllText(Path.Combine(prompts, "reader.prompt.md"), "---\nname: Reader\ndisabled_tools: [shell_command]\n---\nRead only.\n");

        // A session of `altacli run --disable-tools web`: its children do without the web tools too.
        var narrow = (await driver.OpenAsync(new HeadlessSessionRequest { ProjectFolder = root.ProjectRoot, ModelRef = "scripted:scripted-model", DisabledToolPatterns = ["web"] })).Session!;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Child answer."));
        var child = await host.CodeModeAgents.RunAsync(narrow.SessionId, new CodeModeAgentRequest("Look.") { RunId = "run-t" }, CancellationToken.None).WithinAsync(Hang);
        Assert.IsTrue(child.Succeeded, child.Failure);
        var disabled = await host.RuntimeService.GetDisabledToolsAsync(child.SessionId!);
        foreach (var tool in new[] { "webget", "web_search", "web_fetch" }) Assert.IsTrue(disabled.Contains(tool), tool);

        // A session whose agent prompt does without the shell gives it to no child under another prompt.
        var reader = (await driver.OpenAsync(new HeadlessSessionRequest { ProjectFolder = root.ProjectRoot, ModelRef = "scripted:scripted-model", AgentPromptId = "reader" })).Session!;
        provider.Script(reader.SessionId, ScriptedTurnProvider.Reply("Reader ready."));
        Assert.AreEqual(HeadlessRunStatus.Completed, (await driver.RunAsync(reader, new HeadlessPrompt("start")).WithinAsync(Hang)).Status);
        Assert.IsTrue((await host.RuntimeService.GetDisabledToolsAsync(reader.SessionId)).Contains("shell_command"), "the reader does without the shell");
        var wider = await host.CodeModeAgents.RunAsync(reader.SessionId, new CodeModeAgentRequest("Run it.") { RunId = "run-t" }, CancellationToken.None).WithinAsync(Hang);
        Assert.AreEqual("refused", wider.Status);
        Assert.IsNull(wider.SessionId, "no session is created");
        StringAssert.Contains(wider.Failure, "`shell_command`");
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Read."));
        var same = await host.CodeModeAgents.RunAsync(reader.SessionId, new CodeModeAgentRequest("Read it.") { RunId = "run-t", AgentPromptId = "reader" }, CancellationToken.None).WithinAsync(Hang);
        Assert.IsTrue(same.Succeeded, same.Failure);
    }

    [TestMethod]
    public async Task AWorktree_IsRefusedToTheScriptOfASessionWithoutAGitProject()
    {
        var (root, _, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;

        var result = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Change it.") { RunId = "run-nw", Worktree = true }, CancellationToken.None).WithinAsync(Hang);
        var badBase = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Change it.") { RunId = "run-nw", Worktree = true, WorktreeBase = "--force" }, CancellationToken.None).WithinAsync(Hang);

        Assert.AreEqual("refused", result.Status);
        StringAssert.Contains(result.Failure, "worktree");
        Assert.IsNull(result.SessionId, "no session is created without its worktree");
        Assert.AreEqual("refused", badBase.Status);
        StringAssert.Contains(badBase.Failure, "`base`");
    }

    private static bool Git(string folder, params string[] arguments)
    {
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle nullHandle = File.OpenNullHandle();
            var start = new System.Diagnostics.ProcessStartInfo("git", arguments) { WorkingDirectory = folder, StandardInputHandle = nullHandle, StandardOutputHandle = nullHandle, StandardErrorHandle = nullHandle, InheritedHandles = [] };
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(folder, "..", "no-global-config");
            return System.Diagnostics.Process.Run(start).ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [TestMethod]
    public async Task AFailingChild_IsAFailedResult_AndItsParentIsStillNotTold()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Fail(AgentFailureKind.Other, "the child broke"));
        var parentRequests = provider.RequestsOf(parent.SessionId).Length;

        var result = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("Do it.") { RunId = "run-2" }, CancellationToken.None).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Failure, "the child broke");
        Assert.AreEqual(parentRequests, provider.RequestsOf(parent.SessionId).Length, "an error of the child is not sent to its parent either");
    }

    [TestMethod]
    public async Task AnAnswerWithASchema_IsTheCheckedValue_AfterOneCorrection_AndASecondMissFails()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        using var schema = System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"]}""");
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("There are three."));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("""{"count": 3}"""));

        var corrected = await host.CodeModeAgents.RunAsync(parent.SessionId,
            new CodeModeAgentRequest("Count them.") { RunId = "run-s", Schema = schema.RootElement.Clone() }, CancellationToken.None).WithinAsync(Hang);

        Assert.IsTrue(corrected.Succeeded, corrected.Failure);
        Assert.AreEqual("""{"count": 3}""", corrected.Value);
        var requests = provider.RequestsOf(corrected.SessionId!);
        Assert.AreEqual(2, requests.Length, "one corrective prompt");
        StringAssert.Contains(JsonSerializer.Serialize(requests[0].Conversation), "only one JSON value");

        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Three."));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Still three."));
        var missed = await host.CodeModeAgents.RunAsync(parent.SessionId,
            new CodeModeAgentRequest("Count them.") { RunId = "run-s", Schema = schema.RootElement.Clone() }, CancellationToken.None).WithinAsync(Hang);

        Assert.IsFalse(missed.Succeeded);
        StringAssert.Contains(missed.Failure, "does not match the schema");
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length, "Neither the first answers nor the schema retries went to the parent.");
    }

    [TestMethod]
    public async Task AKeptSession_TakesSeveralPrompts_AndNoneAfterItIsClosed()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("First."));
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Second."));
        var agents = (CodeModeAgents)host.CodeModeAgents;

        var opened = await agents.OpenAsync(parent.SessionId, new CodeModeAgentRequest(string.Empty) { RunId = "run-k", Title = "Kept" }, CancellationToken.None).WithinAsync(Hang);
        var first = await agents.AskAsync("run-k", opened.SessionId!, "one", null, null, CancellationToken.None).WithinAsync(Hang);
        var second = await agents.AskAsync("run-k", opened.SessionId!, "two", null, null, CancellationToken.None).WithinAsync(Hang);
        await agents.CloseAsync("run-k", opened.SessionId!);
        var after = await agents.AskAsync("run-k", opened.SessionId!, "three", null, null, CancellationToken.None);

        Assert.AreEqual("opened", opened.Status, opened.Failure);
        Assert.AreEqual(("First.", "Second."), (first.Answer, second.Answer));
        Assert.AreEqual(2, provider.RequestsOf(opened.SessionId!).Length, "the same session took both prompts");
        Assert.AreEqual("refused", after.Status);
    }

    [TestMethod]
    public async Task ASpentBudget_StartsNoMoreSessions()
    {
        var (root, provider, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        provider.Turns.Enqueue(ScriptedTurnProvider.Reply("Done once."));

        // A scripted turn reports 100 input and 20 output tokens.
        var first = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("one") { RunId = "run-b", BudgetTokens = 100 }, CancellationToken.None).WithinAsync(Hang);
        var second = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("two") { RunId = "run-b", BudgetTokens = 100 }, CancellationToken.None).WithinAsync(Hang);

        Assert.IsTrue(first.Succeeded, first.Failure);
        Assert.AreEqual("refused", second.Status);
        StringAssert.Contains(second.Failure, "budget of this script is spent");
    }

    [TestMethod]
    public async Task ARequestOutsideTheLimits_IsRefusedWithTheReason()
    {
        var (root, _, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;

        var tier = await host.CodeModeAgents.RunAsync(parent.SessionId, new CodeModeAgentRequest("x") { RunId = "run-3", Tier = "bad_tier" }, CancellationToken.None);
        var unknown = await host.CodeModeAgents.RunAsync(Guid.NewGuid().ToString(), new CodeModeAgentRequest("x") { RunId = "run-3" }, CancellationToken.None);

        Assert.AreEqual("refused", tier.Status);
        StringAssert.Contains(tier.Failure, "is not a tier");
        Assert.AreEqual("refused", unknown.Status);
    }

    [TestMethod]
    public async Task AScriptHoldsItsSession_UntilItsResultIsGiven_AndAnAbortOfTheTreeStopsIt()
    {
        var (root, _, host, driver, parent) = await CreateAsync();
        await using var scope = root;
        await using var closing = driver;
        var release = new TaskCompletionSource();

        var run = host.CodeModeRuns.TryStart(parent.SessionId, "slow", 1000, async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return new CodeModeRunResult(CodeModeRunStatus.Completed, TimeSpan.Zero);
        }, out var refusal);
        Assert.IsNotNull(run, refusal);

        var settled = host.RuntimeService.WhenSettledAsync(parent.SessionId);
        await Task.Delay(200);
        Assert.IsFalse(settled.IsCompleted, "a session whose script runs is not settled");
        CollectionAssert.Contains(host.CodeModeRuns.ListSessionsWithRunningScripts().ToArray(), parent.SessionId);
        Assert.AreEqual(1, host.RuntimeService.CountSessionsAtWork(), "a script is work CodeAlta asks about before exiting");

        await host.RuntimeService.AbortTreeAsync(parent.SessionId, "test").WithinAsync(Hang);
        var result = await run!.Completion.WithinAsync(Hang);
        await settled.WithinAsync(Hang);

        Assert.AreEqual(CodeModeRunStatus.Cancelled, result.Status, "the abort of its tree stops the script");
    }
}
