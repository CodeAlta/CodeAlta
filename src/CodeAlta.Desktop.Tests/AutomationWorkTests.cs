using System.Diagnostics;
using CodeAlta.Agent;
using CodeAlta.Automations;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Desktop.Tests;

/// <summary>The <c>issue@ready</c> triggers: workers that take issues of GitHub, one per free place, until they end them.</summary>
[TestClass]
public sealed class AutomationWorkTests
{
    private const string Id = "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d77";
    private const string Ready = "ready-for-agent";

    [TestMethod]
    public async Task TwoWorkers_LookingAtOnce_TakeAnIssueOnce()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var first = await Worker.CreateAsync(hub, "w1");
        await using var second = await Worker.CreateAsync(hub, "w2");

        await Task.WhenAll(first.Service.LookAsync(default), second.Service.LookAsync(default));

        Assert.AreEqual(1, first.Service.Runs(Id, 10).Count + second.Service.Runs(Id, 10).Count);
        var winner = first.Service.Runs(Id, 10).Count == 1 ? "w1" : "w2";
        CollectionAssert.AreEquivalent(new[] { AutomationService.WorkingLabel, "alta-" + winner }, hub.Labels(1));
    }

    [TestMethod]
    public async Task AnOldList_StartsNothing_AndLeavesNoClaim()
    {
        var hub = new FakeGitHub();
        // Another worker finished the issue after this list was read.
        hub.Add(1, AutomationService.DoneLabel);
        hub.List = [hub.Issues[1] with { Labels = [Ready] }];
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);

        Assert.AreEqual(0, worker.Service.Runs(Id, 10).Count);
        Assert.AreEqual(0, hub.Refs.Count);
        CollectionAssert.AreEqual(new[] { AutomationService.DoneLabel }, hub.Labels(1));
    }

    [TestMethod]
    public async Task ARun_HoldsItsPlacePastItsTurn_UntilItIsCompletedOnce()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready, AutomationService.FailedLabel);
        hub.Add(2, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        StringAssert.Contains(start.Prompt, "issue #1 is ready for an agent");
        Assert.IsTrue(start.HoldsIssue);
        CollectionAssert.AreEquivalent(new[] { AutomationService.WorkingLabel, "alta-w1" }, hub.Labels(1), "ready and the old result go");

        // The end of its turn does not end the run: max_runs = 1 keeps the second issue waiting.
        start.Complete(new(AutomationRun.Completed));
        await worker.UntilAsync(() => worker.Service.Run(start.RunId)!.Message?.Contains("Its turn ended") == true);
        await worker.Service.LookAsync(default);
        Assert.AreEqual(AutomationRun.Running, worker.Service.Run(start.RunId)!.Status);
        Assert.AreEqual(1, worker.Runner.Starts.Count);

        Assert.AreEqual(("ok", (string?)null), await worker.Service.FinishWorkAsync(start.RunId, succeeded: true));
        CollectionAssert.AreEqual(new[] { AutomationService.DoneLabel }, hub.Labels(1));
        Assert.IsFalse(hub.Refs.ContainsKey(1));
        Assert.AreEqual(AutomationRun.Completed, worker.Service.Run(start.RunId)!.Status);
        Assert.AreEqual(0, worker.Service.HeldWork, "ended after its turn, it is forgotten");
        Assert.AreEqual("refused", (await worker.Service.FinishWorkAsync(start.RunId, succeeded: false)).Status, "a run is ended once");

        await worker.Service.LookAsync(default);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #2");
    }

    [TestMethod]
    public async Task AFailedRun_SaysSo_AndFreesItsPlace()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();

        Assert.AreEqual("ok", (await worker.Service.FinishWorkAsync(start.RunId, succeeded: false)).Status);

        CollectionAssert.AreEqual(new[] { AutomationService.FailedLabel }, hub.Labels(1));
        Assert.IsFalse(worker.Service.IsRunning(Id));
        // The end of its turn afterward keeps its usage only, and the run is forgotten then.
        start.Complete(new(AutomationRun.Completed) { Usage = new(120, 30, 0.5, "USD") });
        await worker.UntilAsync(() => worker.Service.HeldWork == 0 && worker.Service.Run(start.RunId)!.Cost == 0.5);
        Assert.AreEqual((AutomationRun.Failed, (long?)120, (long?)30, "USD"), worker.Service.Run(start.RunId) is { } run ? (run.Status, run.InputTokens, run.OutputTokens, run.CostUnit) : default);
    }

    [TestMethod]
    public async Task ARunThatIsRefusedOrFailsToStart_FailsItsIssueUnderItsClaim_AndTheNextLooksTakeNewerOnes()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        worker.Runner.Refuse = "No model provider is enabled.";

        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 1).FirstOrDefault()?.Status == AutomationRun.Failed);

        Assert.AreEqual("No model provider is enabled.", worker.Service.Runs(Id, 1)[0].Message);
        CollectionAssert.AreEqual(new[] { AutomationService.FailedLabel }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);
        Assert.AreEqual("release", hub.Calls[^1], "the claim goes last");
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, worker.Service.HeldWork);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #1");

        // The second look does not take #1 again: a newer issue whose start throws fails the same way.
        hub.Add(2, Ready);
        (worker.Runner.Refuse, worker.Runner.Fault) = (null, new InvalidOperationException("The provider could not be read."));
        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 10).Count(static run => run.Status == AutomationRun.Failed) == 2);
        // The clock of the test is fixed: the runs are found by what they say, not by their order.
        Assert.IsTrue(worker.Service.Runs(Id, 10).Any(static run => run.Message == "The provider could not be read."));
        CollectionAssert.AreEqual(new[] { AutomationService.FailedLabel }, hub.Labels(2));
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #2");

        // The third look starts the next newer one, and claims nothing it failed before.
        hub.Add(3, Ready);
        worker.Runner.Fault = null;
        await worker.Service.LookAsync(default);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #3");
        Assert.AreEqual(3, hub.Calls.Count(static call => call == "claim"));
        CollectionAssert.AreEquivalent(new[] { AutomationService.WorkingLabel, "alta-w1" }, hub.Labels(3));
    }

    [TestMethod]
    public async Task ARunCancelledOrRefusedForNowOrPausedWhileItStarts_PutsItsIssueBack_WithoutFailingIt()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        worker.Runner.Fault = new OperationCanceledException();

        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 1).FirstOrDefault()?.EndedAt is not null);
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);

        // The runner caught the cancellation itself and answered with a start that says so.
        (worker.Runner.Fault, worker.Runner.Refuse, worker.Runner.Transient) = (null, "The run was cancelled before it started.", true);
        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 10).Count(static run => run.EndedAt is not null) == 2);
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);

        // Refused for good, but because the user paused while it started: the refusal says nothing of the issue.
        (worker.Runner.Refuse, worker.Runner.Transient, worker.Runner.BeforeStart) = ("No model provider is enabled.", false, () => worker.Service.Paused = true);
        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 10).Count(static run => run.EndedAt is not null) == 3);
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);
        Assert.IsFalse(hub.Calls.Contains("+" + AutomationService.FailedLabel));
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, worker.Service.HeldWork);
    }

    [TestMethod]
    public async Task AnAutomationDisabledWhileAnIssueIsClaimed_PutsItBack_AndGivesItsPlaceBack()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        // Disabled while GitHub answers: the place is given back, and the issue waits again.
        hub.BeforeClaim = () => worker.DisableAsync();
        await worker.Service.LookAsync(default);
        Assert.AreEqual(0, worker.Service.Runs(Id, 10).Count);
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);
        Assert.AreEqual("release", hub.Calls[^1], "the claim goes last");
        Assert.IsFalse(worker.Service.IsRunning(Id));
    }

    [TestMethod]
    public async Task AnEndWhoseFirstReadFails_ChangesNothing_AndEndsOnceWhenAskedAgain()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        var before = hub.Calls.Count;

        foreach (var answer in new[] { IssueWorkOutcome.Failed, IssueWorkOutcome.Unclear })
        {
            hub.OwnerAnswer = answer;
            var (status, message) = await worker.Service.FinishWorkAsync(start.RunId, succeeded: true);
            Assert.AreEqual("failed", status);
            StringAssert.Contains(message, $"`alta automation work complete {start.RunId}` again");
            Assert.AreEqual(AutomationRun.Running, worker.Service.Run(start.RunId)!.Status, "the run goes on");
            Assert.IsTrue(worker.Service.IsRunning(Id), "and keeps its place");
            Assert.AreEqual(1, worker.Service.HeldWork);
        }

        CollectionAssert.AreEqual(new[] { "check", "check" }, hub.Calls.Skip(before).ToArray(), "nothing was written");

        // The next end reads while its turn ends and a second end is asked: that one is refused, and the run ends once.
        hub.OwnerAnswer = null;
        (string Status, string? Message) parallel = default;
        hub.BeforeCheck = async () =>
        {
            hub.BeforeCheck = null;
            start.Complete(new(AutomationRun.Completed) { Usage = new(120, 30, 0.5, "USD") });
            parallel = await worker.Service.FinishWorkAsync(start.RunId, succeeded: false);
        };
        Assert.AreEqual(("ok", (string?)null), await worker.Service.FinishWorkAsync(start.RunId, succeeded: true));
        Assert.AreEqual("refused", parallel.Status);
        CollectionAssert.AreEqual(new[] { AutomationService.DoneLabel }, hub.Labels(1));
        Assert.AreEqual(1, hub.Calls.Count(static call => call == "+" + AutomationService.DoneLabel));
        Assert.IsFalse(hub.Calls.Contains("+" + AutomationService.FailedLabel));
        Assert.IsFalse(hub.Refs.ContainsKey(1));
        await worker.UntilAsync(() => worker.Service.HeldWork == 0 && worker.Service.Run(start.RunId)!.Cost == 0.5);
        Assert.AreEqual(AutomationRun.Completed, worker.Service.Run(start.RunId)!.Status);
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual("refused", (await worker.Service.FinishWorkAsync(start.RunId, succeeded: true)).Status);
    }

    [TestMethod]
    public async Task AnEndWhoseClaimIsAnothersNow_EndsTheRun_AndIsNotAskedAgain()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        hub.Refs[1] = "another";

        var (status, message) = await worker.Service.FinishWorkAsync(start.RunId, succeeded: true);

        Assert.AreEqual("failed", status);
        StringAssert.Contains(message, "no longer this run's");
        Assert.AreEqual(AutomationRun.Failed, worker.Service.Run(start.RunId)!.Status);
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual("refused", (await worker.Service.FinishWorkAsync(start.RunId, succeeded: true)).Status);
    }

    [TestMethod]
    public async Task AFaultBeforeARunStarts_GivesItsPlaceBackOnce()
    {
        var hub = new FakeGitHub();
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.RunAsync(Id, default);
        var held = await worker.Runner.NextAsync();
        var fault = true;
        worker.Service.Changed += () =>
        {
            if (!fault) return;
            fault = false;
            throw new InvalidOperationException("The state could not be written.");
        };

        // The second run by hand faults once it is recorded, before it starts: it ends, and only its own place is given back.
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.Service.RunAsync(Id, default));
        Assert.IsTrue(worker.Service.Runs(Id, 10).Any(static run => run is { Status: AutomationRun.Failed, Message: "The state could not be written.", EndedAt: not null }));
        Assert.IsTrue(worker.Service.IsRunning(Id), "the place of the first run stays taken");
        held.Complete(new(AutomationRun.Completed));
        await worker.UntilAsync(() => !worker.Service.IsRunning(Id));

        // The place is free: the ready trigger (max_runs = 1) takes an issue.
        hub.Add(1, Ready);
        await worker.Service.LookAsync(default);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #1");
    }

    [TestMethod]
    public async Task AFaultOfAReadyRunBeforeItStarts_EndsItsRunAndFailsItsIssueOnce_AndFreesItsPlace()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        var fault = true;
        worker.Service.Changed += () =>
        {
            // Once the run of the issue is recorded, before its session exists.
            if (!fault || worker.Service.Runs(Id, 10).SingleOrDefault() is not { EndedAt: null, SessionId: null }) return;
            fault = false;
            throw new InvalidOperationException("The state could not be written.");
        };

        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 10).SingleOrDefault()?.EndedAt is not null);

        var run = worker.Service.Runs(Id, 10).Single();
        Assert.AreEqual((AutomationRun.Failed, "The state could not be written."), (run.Status, run.Message));
        CollectionAssert.AreEqual(new[] { AutomationService.FailedLabel }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count, "its claim went");
        Assert.AreEqual(1, hub.Calls.Count(static call => call == "+" + AutomationService.FailedLabel));
        Assert.AreEqual(0, worker.Service.HeldWork);
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.IsTrue(worker.Runner.Starts.IsEmpty, "its runner was never asked");

        // The place was given back once: the next look takes a newer issue and holds it.
        hub.Add(2, Ready);
        await worker.Service.LookAsync(default);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #2");
        Assert.IsTrue(worker.Service.IsRunning(Id));
    }

    [TestMethod]
    public async Task AReadyRunWhoseStartCannotBeTold_IsStillObserved_AndFreesItsPlaceWhenEnded()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        var fault = true;
        worker.Service.Changed += () =>
        {
            // Once the run of the issue has its session, while its start is told.
            if (!fault || worker.Service.Runs(Id, 10).SingleOrDefault() is not { EndedAt: null, SessionId: not null }) return;
            fault = false;
            throw new InvalidOperationException("The state could not be written.");
        };

        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        await worker.UntilAsync(() => !fault);

        // Its observer sees the end of its turn, and the run holds its issue until it is completed.
        start.Complete(new(AutomationRun.Completed));
        await worker.UntilAsync(() => worker.Service.Run(start.RunId)!.Message?.Contains("Its turn ended") == true);
        Assert.IsTrue(worker.Service.IsRunning(Id));
        Assert.AreEqual(("ok", (string?)null), await worker.Service.FinishWorkAsync(start.RunId, succeeded: true));
        CollectionAssert.AreEqual(new[] { AutomationService.DoneLabel }, hub.Labels(1));
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, worker.Service.HeldWork);
    }

    [TestMethod]
    public async Task AnUnclearAnswer_IsNotSentAgain_AndLeavesTheClaimForAPerson()
    {
        var hub = new FakeGitHub { ClaimAnswer = IssueWorkOutcome.Unclear };
        hub.Add(1, Ready);
        hub.Add(2, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);
        StringAssert.Contains(worker.Service.WatchProblem(Id), "did not confirm the claim of #1");

        // An unclear mark is not undone blindly: #1 keeps its claim, and the next look takes #2.
        (hub.ClaimAnswer, hub.Unclear) = (null, "+" + AutomationService.WorkingLabel);
        await worker.Service.LookAsync(default);
        StringAssert.Contains(worker.Service.WatchProblem(Id), "#1 keeps the claim");
        Assert.IsTrue(hub.Refs.ContainsKey(1));
        Assert.IsFalse(hub.Calls.Contains("release"));
        hub.Unclear = null;
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        hub.Unclear = "-" + AutomationService.WorkingLabel;

        var (status, message) = await worker.Service.FinishWorkAsync(start.RunId, succeeded: true);

        Assert.AreEqual("failed", status);
        StringAssert.Contains(message, "#2 keeps the claim of this run for a person");
        Assert.IsTrue(hub.Refs.ContainsKey(2), "the claim stays");
        Assert.AreEqual(AutomationRun.Failed, worker.Service.Run(start.RunId)!.Status, "not shown as completed");
        Assert.AreEqual(1, hub.Calls.Count(static call => call == "-" + AutomationService.WorkingLabel), "not sent again");
        Assert.IsFalse(worker.Service.IsRunning(Id), "the place is free");
    }

    [TestMethod]
    public async Task AProjectOfASelfManagedGitLab_IsTakenTheSameWay_AndTheMessagesNameGitLab()
    {
        var hub = new FakeGitHub { Repository = GitRepositoryReference.GitLab("code.example.com", "team/sub", "app"), ClaimAnswer = IssueWorkOutcome.Unclear };
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);
        StringAssert.Contains(worker.Service.WatchProblem(Id), "GitLab did not confirm the claim of #1");

        hub.ClaimAnswer = null;
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        StringAssert.Contains(start.Prompt, "the GitLab repository team/sub/app: issue #1 is ready");
        CollectionAssert.AreEquivalent(new[] { AutomationService.WorkingLabel, "alta-w1" }, hub.Labels(1));

        hub.Unclear = "-" + AutomationService.WorkingLabel;
        var (status, message) = await worker.Service.FinishWorkAsync(start.RunId, succeeded: false);
        Assert.AreEqual("failed", status);
        StringAssert.Contains(message, "GitLab did not confirm a change");
        Assert.IsTrue(hub.Refs.ContainsKey(1), "the claim stays for a person");
    }

    [TestMethod]
    public async Task AWorkItemOfAzureDevOps_IsTakenTheSameWay_AndTheMessagesNameAzureDevOps()
    {
        var hub = new FakeGitHub { Repository = GitRepositoryReference.AzureDevOps("fabrikam", "Project One", "app"), ClaimAnswer = IssueWorkOutcome.Unclear };
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);
        StringAssert.Contains(worker.Service.WatchProblem(Id), "Azure DevOps did not confirm the claim of #1");

        hub.ClaimAnswer = null;
        await worker.Service.LookAsync(default);
        var start = await worker.Runner.NextAsync();
        CollectionAssert.AreEquivalent(new[] { AutomationService.WorkingLabel, "alta-w1" }, hub.Labels(1));

        hub.Unclear = "-" + AutomationService.WorkingLabel;
        var (status, message) = await worker.Service.FinishWorkAsync(start.RunId, succeeded: true);
        Assert.AreEqual("failed", status);
        StringAssert.Contains(message, "Azure DevOps did not confirm a change");
        Assert.IsTrue(hub.Refs.ContainsKey(1), "the claim stays for a person");
    }

    [TestMethod]
    public async Task ARemoteOfAzureDevOpsServices_IsRecognized_AndOpensTheAzureDevOpsAdapter()
    {
        var directory = Directory.CreateTempSubdirectory("CodeAlta.AutomationWorkTests.");
        try
        {
            if (!Git(directory.FullName, "init", "-q") || !Git(directory.FullName, "remote", "add", "origin", "https://dev.azure.com/fabrikam/Project%20One/_git/app"))
                Assert.Inconclusive("git is not available.");
            using var source = new RepositoryAutomationWork(static () => "w1", static (_, _) => Task.FromResult(AgentProcessEnvironment.Empty));
            var entry = new AutomationEntry(new AutomationDefinition(Id, "Worker"), new AutomationSource(string.Empty, null, null), null, directory.FullName, null);
            // Opened only: nothing is sent.
            var (issues, repository, problem) = await source.OpenAsync(entry, CancellationToken.None);
            Assert.IsNull(problem);
            Assert.AreEqual((GitRemoteProvider.AzureDevOps, "fabrikam/Project One/app"), (repository?.Provider, repository?.FullName));
            Assert.IsInstanceOfType<AzureDevOpsIssueWork>(issues);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task AStrangersOrAnAssignedIssue_IsNotTaken_UnlessAnyoneMayAsk()
    {
        var hub = new FakeGitHub();
        hub.Issues[1] = hub.Add(1, Ready) with { AuthorTrusted = false };
        hub.Issues[2] = hub.Add(2, Ready) with { Assignees = ["someone"] };
        await using var trusted = await Worker.CreateAsync(hub);

        await trusted.Service.LookAsync(default);
        Assert.AreEqual(0, hub.Calls.Count(static call => call == "claim"));

        await using var anyone = await Worker.CreateAsync(hub, "w2", """{ type = "issue", event = "ready", authors = "anyone" }""");
        await anyone.Service.LookAsync(default);
        StringAssert.Contains((await anyone.Runner.NextAsync()).Prompt, "issue #1");
        Assert.IsFalse(hub.Refs.ContainsKey(2));
    }

    [TestMethod]
    public async Task FinishWork_WhileARunIsStillStarting_IsRefusedWithoutDoubleSettlingOrSlotCorruption()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        (string Status, string? Message) early = default;
        worker.Runner.Refuse = "No model provider is enabled.";
        worker.Runner.BeforeStartAsync = async runId => early = await worker.Service.FinishWorkAsync(runId, succeeded: true);

        await worker.Service.LookAsync(default);
        await worker.UntilAsync(() => worker.Service.Runs(Id, 1).FirstOrDefault()?.EndedAt is not null);

        Assert.AreEqual("refused", early.Status);
        StringAssert.Contains(early.Message, "still starting");
        CollectionAssert.AreEqual(new[] { AutomationService.FailedLabel }, hub.Labels(1));
        Assert.AreEqual(0, hub.Refs.Count);
        Assert.AreEqual(0, hub.Calls.Count(static call => call == "+" + AutomationService.DoneLabel), "early finish wrote nothing");
        Assert.AreEqual(1, hub.Calls.Count(static call => call == "+" + AutomationService.FailedLabel), "refused start settled once");
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, worker.Service.HeldWork);
    }

    [TestMethod]
    public async Task CancelAfterClaim_ReleasesItWithoutChangingTheIssue()
    {
        using var cancel = new CancellationTokenSource();
        var hub = new FakeGitHub { BeforeClaim = cancel.CancelAsync };
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(cancel.Token);
        Assert.IsTrue(worker.Runner.Starts.IsEmpty);
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, hub.Refs.Count);
        CollectionAssert.AreEqual(new[] { "claim", "release" }, hub.Calls);
    }

    [TestMethod]
    public async Task APauseAfterRecordingTheRun_ReturnsTheIssueBeforeAskingTheRunner()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        worker.Service.Changed += () =>
        {
            if (worker.Service.Runs(Id, 1).FirstOrDefault() is { SessionId: null }) worker.Service.Paused = true;
        };

        await worker.Service.LookAsync(default);

        Assert.IsTrue(worker.Runner.Starts.IsEmpty);
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, hub.Refs.Count);
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1));
    }

    [TestMethod]
    public async Task AFailedOwnerRead_CanBeRetriedWithoutGivingUpEitherPlace()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        hub.Add(2, Ready);
        hub.Add(3, Ready);
        await using var worker = await Worker.CreateAsync(hub, maxRuns: 2);
        await Task.WhenAll(worker.Service.LookAsync(default), worker.Service.LookAsync(default));
        Assert.AreEqual(2, worker.Runner.Starts.Count);
        var first = await worker.Runner.NextAsync();
        hub.BeforeCheck = () => throw new IOException("unavailable");
        Assert.AreEqual("failed", (await worker.Service.FinishWorkAsync(first.RunId, true)).Status);
        hub.BeforeCheck = null;
        await worker.Service.LookAsync(default);
        Assert.AreEqual(2, worker.Runner.Starts.Count);

        Assert.AreEqual("ok", (await worker.Service.FinishWorkAsync(first.RunId, true)).Status);
        await worker.Service.LookAsync(default);
        Assert.AreEqual(3, worker.Runner.Starts.Count);
        Assert.AreEqual(2, hub.Refs.Count);
    }

    [TestMethod]
    public async Task AFinishNotificationFault_DoesNotKeepTheRunAfterItsTurn()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(default);
        var run = await worker.Runner.NextAsync();
        run.Complete(new(AutomationRun.Completed));
        await worker.UntilAsync(() => worker.Service.Run(run.RunId)!.Message?.Contains("Its turn ended") == true);
        worker.Service.Changed += () => throw new InvalidOperationException("notification failed");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => worker.Service.FinishWorkAsync(run.RunId, true));
        Assert.IsFalse(worker.Service.IsRunning(Id));
        Assert.AreEqual(0, worker.Service.HeldWork);
        Assert.AreEqual(0, hub.Refs.Count);
    }

    [TestMethod]
    public async Task Shutdown_DropsLocalHandles_AndRefusesLateCompletion()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);
        await worker.Service.LookAsync(default);
        var run = await worker.Runner.NextAsync();
        await worker.Service.DisposeAsync();

        Assert.AreEqual("refused", (await worker.Service.FinishWorkAsync(run.RunId, true)).Status);
        Assert.AreEqual(0, worker.Service.HeldWork);
        Assert.AreEqual(1, hub.Refs.Count, "A shutdown never releases the claim of a session that may still be running.");
    }

    [TestMethod]
    public async Task AFirstLabelRefusal_ReleasesTheClaimDirectlyWithoutTouchingLabels()
    {
        var hub = new FakeGitHub { FailedLabel = "+" + AutomationService.WorkingLabel };
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub);

        await worker.Service.LookAsync(default);

        StringAssert.Contains(worker.Service.WatchProblem(Id), "#1 could not be marked as taken");
        Assert.IsFalse(worker.Service.WatchProblem(Id)!.Contains("keeps the claim", StringComparison.Ordinal));
        Assert.AreEqual(0, hub.Refs.Count, "the claim is released even when label writes are refused");
        CollectionAssert.AreEqual(new[] { Ready }, hub.Labels(1), "labels stayed untouched");
        Assert.IsFalse(hub.Calls.Contains("+" + Ready), "no redundant label write was attempted");
        Assert.IsFalse(worker.Service.IsRunning(Id));
    }

    [TestMethod]
    public async Task AReadyTrigger_WorksWithoutAnEventFeed_AndIsRejectedWithDirectScriptMode()
    {
        var hub = new FakeGitHub();
        hub.Add(1, Ready);
        await using var worker = await Worker.CreateAsync(hub, withFeed: false);

        await worker.Service.LookAsync(default);
        StringAssert.Contains((await worker.Runner.NextAsync()).Prompt, "issue #1");

        var direct = new AutomationDefinition(AutomationDefinition.NewId(), "Direct worker")
        {
            Script = "triage",
            ScriptMode = AutomationDefinition.DirectMode,
            Triggers = [new AutomationTrigger(AutomationTriggerKind.Issue) { Event = "ready" }],
        };
        var problem = AutomationConfig.Validate(direct);
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, "session");
    }

    private static bool Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            return process.WaitForExit(TestTime.Seconds(10)) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // One instance of CodeAlta with an automation of one ready trigger in a project of github.com/org/repo.
    private sealed class Worker : IAsyncDisposable
    {
        private readonly AutomationTempRoot _root = new();
        private readonly string _config;

        private Worker(FakeGitHub hub, string holder, string trigger, bool withFeed, int maxRuns)
        {
            var project = new ProjectDescriptor { Id = "id-p", Slug = "p", Name = "p", DisplayName = "p", ProjectPath = Directory.CreateDirectory(Path.Combine(_root.Path, "p")).FullName };
            var config = _config = Path.Combine(_root.Path, "config.toml");
            File.WriteAllText(config, $"[automations.{Id}]\nname = \"Work\"\nprompt = \"Do it.\"\nproject = '{project.ProjectPath}'\nmax_runs = {maxRuns}\ntriggers = [{trigger}]\n");
            Service = new AutomationService(config, _ => Task.FromResult<IReadOnlyList<ProjectDescriptor>>([project]), new AutomationStateStore(Path.Combine(_root.Path, "state.json"), false),
                Runner, new AutomationClock { Now = DateTimeOffset.UtcNow }, TimeZoneInfo.Utc, withFeed ? new FakeAutomationFeed() : null) { Work = new Source(holder, hub) };
        }

        internal FakeAutomationRunner Runner { get; } = new();

        internal AutomationService Service { get; }

        internal static async Task<Worker> CreateAsync(FakeGitHub hub, string holder = "w1", string trigger = """{ type = "issue", event = "ready" }""", bool withFeed = true, int maxRuns = 1)
        {
            var worker = new Worker(hub, holder, trigger, withFeed, maxRuns);
            await worker.Service.RefreshAsync();
            Assert.IsNull(worker.Service.Snapshot.Find(Id)?.Problem, "the automation is read");
            return worker;
        }

        internal Task DisableAsync()
        {
            File.AppendAllText(_config, "enabled = false\n");
            return Service.RefreshAsync();
        }

        internal async Task UntilAsync(Func<bool> condition)
        {
            for (var attempt = 0; attempt < 500 && !condition(); attempt++) await Task.Delay(10);
            Assert.IsTrue(condition());
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            _root.Dispose();
        }

        private sealed class Source(string holder, FakeGitHub hub) : IAutomationWorkSource
        {
            public string Holder => holder;

            public ValueTask<(IIssueWork? Issues, GitRepositoryReference? Repository, string? Problem)> OpenAsync(AutomationEntry entry, CancellationToken cancellationToken)
                => new((hub, hub.Repository, null));
        }
    }

    // The issues and claims of one repository, shared by the workers, as GitHub keeps them: one claim ref per issue.
    private sealed class FakeGitHub : IIssueWork
    {
        private readonly Lock _gate = new();
        private int _blobs;

        internal Dictionary<int, WorkIssue> Issues { get; } = [];

        // The repository of the project: the worker is the same for every provider, only its messages name it.
        internal GitRepositoryReference Repository { get; init; } = GitRepositoryReference.GitHub("org", "repo");

        internal Dictionary<int, string> Refs { get; } = [];

        internal List<string> Calls { get; } = [];

        // What the list answers in place of the issues as they are.
        internal IReadOnlyList<WorkIssue>? List { get; set; }

        internal IssueWorkOutcome? ClaimAnswer { get; set; }

        // What happens while a claim is being made, such as the user disabling the automation.
        internal Func<Task>? BeforeClaim { get; set; }

        // What reading the owner of a claim answers in place of the claim as it is.
        internal IssueWorkOutcome? OwnerAnswer { get; set; }

        // What happens while the owner of a claim is read, such as a second end of the run or the end of its turn.
        internal Func<Task>? BeforeCheck { get; set; }

        // The label change (+name, -name) whose answer does not confirm it, or is refused.
        internal string? Unclear { get; set; }
        internal string? FailedLabel { get; set; }

        internal WorkIssue Add(int number, params string[] labels)
            => Issues[number] = new(number, "Issue " + number, $"https://github.com/org/repo/issues/{number}", "maintainer", true, DateTimeOffset.UnixEpoch.AddDays(number), true, labels, []);

        internal string[] Labels(int number) => [.. Issues[number].Labels];

        public async ValueTask<IssueWorkResult<IReadOnlyList<WorkIssue>>> ListAsync(string label, int maximum, CancellationToken cancellationToken)
        {
            await Task.Yield();
            lock (_gate) return new(IssueWorkOutcome.Done, List ?? [.. Issues.Values.Where(issue => issue.Labels.Contains(label)).OrderBy(static issue => issue.Number)]);
        }

        public ValueTask<IssueWorkResult<WorkIssue>> ReadAsync(int number, CancellationToken cancellationToken)
        {
            lock (_gate) return new(Issues.TryGetValue(number, out var issue) ? new IssueWorkResult<WorkIssue>(IssueWorkOutcome.Done, issue) : new(IssueWorkOutcome.Gone, null));
        }

        public ValueTask<IssueWorkResult> AddLabelsAsync(int number, IReadOnlyList<string> labels, CancellationToken cancellationToken)
            => Label(number, labels.Select(static label => "+" + label).ToArray());

        public ValueTask<IssueWorkResult> RemoveLabelAsync(int number, string label, CancellationToken cancellationToken) => Label(number, ["-" + label]);

        public async ValueTask<IssueWorkResult<IssueClaim>> ClaimAsync(int number, string holder, string runId, CancellationToken cancellationToken)
        {
            if (BeforeClaim is { } before) await before();
            await Task.Yield();
            lock (_gate)
            {
                Calls.Add("claim");
                if (ClaimAnswer is { } answer) return new(answer, null, "GitHub answered 502.");
                if (Refs.ContainsKey(number)) return new(IssueWorkOutcome.Taken, null);
                var sha = "sha" + ++_blobs;
                Refs[number] = sha;
                return new(IssueWorkOutcome.Done, new(number, holder, runId, sha));
            }
        }

        public async ValueTask<IssueWorkResult> CheckOwnerAsync(IssueClaim claim, CancellationToken cancellationToken)
        {
            if (BeforeCheck is { } before) await before();
            lock (_gate)
            {
                Calls.Add("check");
                return OwnerAnswer is { } answer ? new(answer, "GitHub answered 429.") : Owner(claim);
            }
        }

        public ValueTask<IssueWorkResult> ReleaseAsync(IssueClaim claim, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Calls.Add("release");
                var owner = Owner(claim);
                if (owner.Outcome == IssueWorkOutcome.Done) Refs.Remove(claim.Number);
                return new(owner);
            }
        }

        private IssueWorkResult Owner(IssueClaim claim)
            => !Refs.TryGetValue(claim.Number, out var sha) ? new(IssueWorkOutcome.Gone) : sha == claim.Token ? IssueWorkResult.Done : new(IssueWorkOutcome.Taken);

        private ValueTask<IssueWorkResult> Label(int number, string[] changes)
        {
            lock (_gate)
            {
                Calls.AddRange(changes);
                if (changes.Contains(FailedLabel)) return new(new IssueWorkResult(IssueWorkOutcome.Failed, "GitHub answered 403."));
                if (changes.Contains(Unclear)) return new(new IssueWorkResult(IssueWorkOutcome.Unclear, "GitHub answered 502."));
                var labels = Issues[number].Labels.ToList();
                foreach (var change in changes)
                {
                    labels.RemoveAll(label => label == change[1..]);
                    if (change[0] == '+') labels.Add(change[1..]);
                }

                Issues[number] = Issues[number] with { Labels = labels };
                return new(IssueWorkResult.Done);
            }
        }
    }
}
