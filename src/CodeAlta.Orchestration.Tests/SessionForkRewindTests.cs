using System.Collections.Concurrent;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// A session is forked at a turn and rewound to one through the runtime, and what its provider is sent afterwards is
/// what the kept turns sent: the same conversation, the same instructions and the same prompt-cache key.
/// </summary>
[TestClass]
public sealed class SessionForkRewindTests
{
    [TestMethod]
    public async Task SideFork_SameRequestPrefix_HiddenUntilShown_ResumesWithoutResending()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider { ProviderType = "openai-responses" };
        string sourceId;
        string? forkId = null;
        await using (var host = await CreateHostAsync(temp, provider))
        {
            var runtime = host.RuntimeService;
            using var schema = System.Text.Json.JsonDocument.Parse("""{"type":"object"}""");
            host.Commands.SessionTools = _ => [new AgentToolDefinition(new AgentToolSpec("write_file", "Write.", schema.RootElement),
                static (_, _) => throw new AssertFailedException("A read-only call reached its handler."))];
            var source = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Review");
            sourceId = source.SessionId;
            var receipt = host.Commands.AdmitSend(new OwnedTextSendRequest("source-send", sourceId, "one")).Receipt!;
            var sent = await receipt.Completion.WithinAsync(TestDeadlines.Hang);
            await runtime.WhenSettledAsync(sourceId).WithinAsync(TestDeadlines.Hang);
            Assert.IsNotNull(sent.RunId, sent.Message ?? sent.Code);
            var second = host.Commands.AdmitSend(new OwnedTextSendRequest("second-send", sourceId, "two")).Receipt!;
            var completed = await second.Completion.WithinAsync(TestDeadlines.Hang);
            await runtime.WhenSettledAsync(sourceId).WithinAsync(TestDeadlines.Hang);
            Assert.IsNotNull(completed.RunId, completed.Message ?? completed.Code);
            var last = provider.Requests.Last(request => request.SessionId == sourceId);
            Assert.IsTrue(last.Conversation.Count >= 3);
            var answer = await host.Commands.AskSideQuestionAsync(sourceId, null, [], "why?",
                (id, _) => { forkId = id; return ValueTask.CompletedTask; }, static (_, _) => ValueTask.CompletedTask, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
            Assert.AreEqual("answer", answer);
            Assert.IsNotNull(forkId);
            var request = provider.Requests.Last(item => item.SessionId == forkId);
            Assert.AreEqual(last.PromptCacheKey ?? last.SessionId, request.PromptCacheKey);
            Assert.AreEqual(last.SystemMessage, request.SystemMessage);
            Assert.AreEqual(last.DeveloperInstructions, request.DeveloperInstructions);
            Assert.AreEqual(last.SessionInstructions, request.SessionInstructions);
            Assert.IsTrue(request.Tools.Any(tool => tool.Spec.Name == "write_file"));
            static string[] Tools(AgentTurnRequest turn) => turn.Tools.Select(tool => $"{tool.Spec.Name}\n{tool.Spec.Description}\n{tool.Spec.InputSchema.GetRawText()}").ToArray();
            CollectionAssert.AreEqual(Tools(last), Tools(request));
            CollectionAssert.AreEqual(last.Conversation.Select(message => message.ToJson()).ToArray(),
                request.Conversation.Take(last.Conversation.Count).Select(message => message.ToJson()).ToArray());
            Assert.IsTrue(request.ToolInterceptor?.IsReadOnly);
            StringAssert.Contains(UserTexts(request).Last(), "read-only");
            var fork = await runtime.TryGetResumableSessionAsync(forkId);
            Assert.IsTrue(fork!.Hidden);
            Assert.IsNull(fork.ParentSessionId);
            await foreach (var row in runtime.ListRecoverableSessionsAsync()) Assert.AreNotEqual(forkId, row.SessionId);
            await foreach (var row in host.AgentSessionCatalog.ListSessionsAsync()) Assert.AreNotEqual(forkId, row.SessionId);
            await host.Commands.AskSideQuestionAsync(sourceId, forkId, [], "follow up", static (_, _) => ValueTask.CompletedTask,
                static (_, _) => ValueTask.CompletedTask, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
            Assert.AreEqual(forkId, provider.Requests.Last().SessionId);
        }

        await using var reopened = await CreateHostAsync(temp, provider);
        var service = reopened.RuntimeService;
        var thread = (await service.ReadSideThreadsAsync(sourceId)).Single();
        Assert.AreEqual(forkId, thread.ForkId);
        CollectionAssert.AreEqual(new[] { "why?", "follow up" }, thread.Turns.Select(turn => turn.Question).ToArray());
        Assert.IsTrue(thread.Turns.All(turn => turn.Answer == "answer"));
        var before = provider.Requests.Count;
        Assert.AreEqual(forkId, await service.ShowSideForkAsync(sourceId, forkId, []));
        Assert.AreEqual(before, provider.Requests.Count);
        Assert.AreEqual(0L, (await ListedAsync(reopened, forkId)).SideForkOpened);
        Assert.AreEqual(0, (await service.ReadSideThreadsAsync(sourceId)).Count);
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() => service.DeleteSideForkAsync(sourceId, forkId));
        await service.MakeSideForkIndependentAsync(sourceId, forkId);
        var independent = await ListedAsync(reopened, forkId);
        Assert.IsNull(independent.SideForkOpened);
        Assert.AreEqual(sourceId, independent.ForkedFrom!.SessionId);
        await SendAsync(reopened, independent, Options(temp, provider), "ordinary");
        Assert.IsFalse(provider.Requests.Last().ToolInterceptor?.IsReadOnly == true);
    }

    [TestMethod]
    public async Task SideFork_TheOriginalHistorySurvivesSourceRewindAndCompaction()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var runtime = host.RuntimeService;
        var options = Options(temp, provider);
        var source = await runtime.CreateProjectSessionAsync(host.CurrentProject, options, "Source");
        foreach (var text in new[] { "one", "two", "three" }) await SendAsync(host, source, options, text);
        var (side, prompt) = await runtime.PrepareSideForkAsync(source, null, "why?", CancellationToken.None);
        await SendAsync(host, side, options, prompt);
        var turns = await runtime.ReadSessionTurnsAsync(source.SessionId);
        var rewind = await runtime.RewindSessionAsync(new SessionRewindRequest { SessionId = source.SessionId, BeforeRunId = turns!.Turns.Turns[2].RunId });
        Assert.AreEqual("ok", rewind.Status);
        await runtime.CompactAsync(rewind.Session!, options).WithinAsync(TestDeadlines.Hang);
        await SendAsync(host, side, options, "more");
        CollectionAssert.AreEqual(new[] { "one", "two", "three", prompt, "more" }, UserTexts(provider.Requests.Last(item => item.SessionId == side.SessionId)));
        Assert.AreEqual(2, (await runtime.ReadSideThreadsAsync(source.SessionId)).Single().Turns.Count);
    }

    [TestMethod]
    public async Task SideFork_DeleteRemovesOnlyTheNewProviderConversation()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider { ProviderType = "claude-code", Conversation = Guid.NewGuid() };
        await using var host = await CreateHostAsync(temp, provider);
        var runtime = host.RuntimeService;
        var source = await runtime.CreateProjectSessionAsync(host.CurrentProject, Options(temp, provider), "Source");
        await SendAsync(host, source, Options(temp, provider), "one");
        var pending = await runtime.PrepareSideForkAsync(source, null, "question", CancellationToken.None);
        await runtime.DeleteSideForkAsync(source.SessionId, pending.Fork.SessionId);
        Assert.IsNull(provider.Removed, "A pending branch still names the source conversation.");

        var side = await runtime.PrepareSideForkAsync(source, null, "question", CancellationToken.None);
        provider.Conversation = Guid.NewGuid();
        await SendAsync(host, side.Fork, Options(temp, provider), side.Prompt);
        await runtime.DeleteSideForkAsync(source.SessionId, side.Fork.SessionId);
        Assert.AreEqual(provider.Conversation, provider.Removed);
    }

    [TestMethod]
    public async Task SideFork_StartupRemovesAHiddenForkWhoseSourceDisappeared()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        string forkId;
        await using (var host = await CreateHostAsync(temp, provider))
        {
            var runtime = host.RuntimeService;
            var source = await runtime.CreateProjectSessionAsync(host.CurrentProject, Options(temp, provider), "Source");
            await SendAsync(host, source, Options(temp, provider), "one");
            forkId = (await runtime.PrepareSideForkAsync(source, null, "question", CancellationToken.None)).Fork.SessionId;
            await runtime.DetachRuntimeSessionAsync(source.SessionId);
            // Simulate a crash after the source journal was deleted, before cleanup.
            Assert.IsTrue(await host.AgentSessionCatalog.DeleteSessionAsync(source.SessionId));
            Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(forkId));
        }
        await using var reopened = await CreateHostAsync(temp, provider);
        Assert.IsNull(await reopened.RuntimeService.TryGetResumableSessionAsync(forkId));
    }

    [TestMethod]
    public async Task SideFork_GenericRetentionLeavesHiddenJournalsToProviderAwareCleanup()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows exact-file retirement.");
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var runtime = host.RuntimeService;
        var source = await runtime.CreateProjectSessionAsync(host.CurrentProject, Options(temp, provider), "Source");
        await SendAsync(host, source, Options(temp, provider), "one");
        var (side, _) = await runtime.PrepareSideForkAsync(source, null, "question", CancellationToken.None);
        await runtime.DetachRuntimeSessionAsync(source.SessionId);
        var now = DateTimeOffset.UtcNow;
        foreach (var session in new[] { source, side })
            File.SetLastWriteTimeUtc(new AgentRuntimePathLayout(temp.GlobalRoot).GetSessionFilePath(session.SessionId, session.CreatedAt), now.AddMonths(-2).UtcDateTime);
        var protection = new SessionRetentionProtection();
        protection.SealParticipants(["window"]);
        protection.Publish("window", [], true);
        var pass = new SessionRetentionService(host.Commands, runtime, protection, null);
        var result = await pass.RunOnceAsync(now, now.AddMonths(-1));
        Assert.AreEqual("completed", result.State, result.Reason);
        Assert.AreEqual(0, result.Deleted);
        Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(side.SessionId));
        Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(source.SessionId));
    }

    [TestMethod]
    public async Task SideFork_DeletionExpiryAndArchiveAreScopedToHiddenThreads()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var runtime = host.RuntimeService;
        var source = await runtime.CreateProjectSessionAsync(host.CurrentProject, Options(temp, provider), "Source");
        await SendAsync(host, source, Options(temp, provider), "one");
        async Task<string> New() => (await runtime.PrepareSideForkAsync(source, null, "question", CancellationToken.None)).Fork.SessionId;
        var deleted = await New();
        await runtime.DeleteSideForkAsync(source.SessionId, deleted);
        Assert.IsNull(await runtime.TryGetResumableSessionAsync(deleted));
        var expired = await New();
        var shown = await runtime.ShowSideForkAsync(source.SessionId, await New(), []);
        await runtime.CleanSideForksAsync(DateTimeOffset.UtcNow.AddDays(6));
        Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(expired));
        await runtime.CleanSideForksAsync(DateTimeOffset.UtcNow.AddDays(8));
        Assert.IsNull(await runtime.TryGetResumableSessionAsync(expired));
        var hidden = await New();
        Assert.AreEqual("ok", (await runtime.SetSessionArchivedAsync(source.SessionId, true, false)).Status);
        Assert.IsNull(await runtime.TryGetResumableSessionAsync(hidden));
        Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(shown));
        Assert.AreEqual("ok", (await runtime.SetSessionArchivedAsync(source.SessionId, false, false)).Status);
        var another = await New();
        await runtime.DetachRuntimeSessionAsync(source.SessionId);
        Assert.IsTrue(await runtime.DeleteSessionAsync(source));
        Assert.IsNull(await runtime.TryGetResumableSessionAsync(another));
        Assert.IsNotNull(await runtime.TryGetResumableSessionAsync(shown));
    }

    [TestMethod]
    public async Task Fork_ContinuesFromThePoint_WithTheRequestOfItsSource()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var options = Options(temp, provider);
        var source = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Review", CancellationToken.None);
        foreach (var prompt in new[] { "one", "two", "three" }) await SendAsync(host, source, options, prompt);
        var sourceRequest = provider.Requests.Last(request => request.SessionId == source.SessionId);

        var turns = await host.RuntimeService.ReadSessionTurnsAsync(source.SessionId);
        Assert.IsNotNull(turns);
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, turns.Turns.Turns.Select(static turn => turn.PromptPreview).ToArray());
        Assert.IsNull(turns.ActiveRunId);

        var outcome = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId, BeforeRunId = turns.Turns.Turns[2].RunId });

        Assert.AreEqual("ok", outcome.Status);
        var fork = outcome.Session!;
        Assert.AreNotEqual(source.SessionId, fork.SessionId);
        Assert.AreEqual("Review (fork)", fork.Title);
        Assert.AreEqual(2, outcome.KeptTurnCount);
        Assert.AreEqual("three", outcome.NextTurn!.PromptPreview);
        Assert.IsNull(fork.ParentSessionId, "A fork is not a sub-agent of its source.");
        Assert.AreEqual(source.SessionId, fork.ForkedFrom!.SessionId);
        Assert.AreEqual(source.SessionId, fork.ForkedFrom.RootSessionId);
        Assert.AreEqual(AgentSessionForkKind.Fork, fork.ForkedFrom.Kind);
        Assert.AreEqual(2, fork.ForkedFrom.TurnCount);

        // The fork is a stored session like another: listed, and attached when it is first used.
        var listed = await ListedAsync(host, fork.SessionId);
        Assert.AreEqual("Review (fork)", listed.Title);
        Assert.AreEqual(source.SessionId, listed.ForkedFrom!.SessionId);
        Assert.AreEqual(source.ProjectRef, listed.ProjectRef);
        await SendAsync(host, listed, options, "four");

        var forkRequest = provider.Requests.Last(request => request.SessionId == fork.SessionId);
        CollectionAssert.AreEqual(new[] { "one", "two", "four" }, UserTexts(forkRequest));
        Assert.AreEqual(source.SessionId, forkRequest.PromptCacheKey, "The fork reads the prompt cache of its source.");
        Assert.AreEqual(sourceRequest.SystemMessage, forkRequest.SystemMessage);
        Assert.AreEqual(sourceRequest.DeveloperInstructions, forkRequest.DeveloperInstructions, "The instructions are the same text, scratchpad file included.");
        CollectionAssert.AreEqual(sourceRequest.Tools.Select(static tool => tool.Spec.Name).ToArray(), forkRequest.Tools.Select(static tool => tool.Spec.Name).ToArray());
        // What the two requests start with is the same, message for message: that is what a provider caches.
        CollectionAssert.AreEqual(
            sourceRequest.Conversation.Take(4).Select(static message => message.ToJson()).ToArray(),
            forkRequest.Conversation.Take(4).Select(static message => message.ToJson()).ToArray());

        // The source goes on as it was.
        await SendAsync(host, source, options, "five");
        var after = provider.Requests.Last(request => request.SessionId == source.SessionId);
        CollectionAssert.AreEqual(new[] { "one", "two", "three", "five" }, UserTexts(after));
        Assert.IsNull(after.PromptCacheKey);

        // A second fork of the same session is told apart from the first.
        var sibling = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId });
        Assert.AreEqual("Review (fork 2)", sibling.Session!.Title);

        // A fork of the fork keeps the key of the first session, and is named after the fork.
        var second = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = fork.SessionId });
        Assert.AreEqual("ok", second.Status);
        Assert.AreEqual("Review (fork 3)", second.Session!.Title);
        Assert.AreEqual(fork.SessionId, second.Session.ForkedFrom!.SessionId);
        Assert.AreEqual(source.SessionId, second.Session.ForkedFrom.RootSessionId);
        Assert.AreEqual(3, second.KeptTurnCount);
        await SendAsync(host, await ListedAsync(host, second.Session.SessionId), options, "six");
        var secondRequest = provider.Requests.Last(request => request.SessionId == second.Session.SessionId);
        CollectionAssert.AreEqual(new[] { "one", "two", "four", "six" }, UserTexts(secondRequest));
        Assert.AreEqual(source.SessionId, secondRequest.PromptCacheKey);
        Assert.AreEqual(sourceRequest.DeveloperInstructions, secondRequest.DeveloperInstructions);
    }

    [TestMethod]
    public async Task Fork_OfASessionThatRuns_LeavesOutTheTurnInProgress()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider, asks: true);
        var options = Options(temp, provider);
        var source = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Long work", CancellationToken.None);
        await SendAsync(host, source, options, "one");
        provider.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = host.RuntimeService.SendAsync(source, options, new AgentSendOptions { Input = AgentInput.Text("two") }, CancellationToken.None);
        try
        {
            await provider.Started.Task.WithinAsync(TestDeadlines.Hang);

            var turns = await host.RuntimeService.ReadSessionTurnsAsync(source.SessionId);
            Assert.AreEqual(2, turns!.Turns.Turns.Count);
            Assert.AreEqual(turns.Turns.Turns[1].RunId, turns.ActiveRunId);
            var asks = host.Commands.Asks;
            var execution = asks.CreateExecution(Guid.NewGuid(), source.SessionId, default);
            execution.Bind(Guid.NewGuid(), 1, provider.Descriptor.ProviderId);
            await execution.StartedAsync(new(turns.ActiveRunId!), default);
            var permission = await host.RuntimeService.Permissions.RegisterAsync(source.SessionId, new AgentCommandPermissionRequest(
                provider.Descriptor.ProviderId, source.SessionId, DateTimeOffset.UtcNow, new(turns.ActiveRunId!), "command", null,
                "git status", temp.ProjectRoot, null, "Check the worktree", null, null, null), false, default);
            try
            {
                Assert.IsNotNull(asks.QueueFromSession(source.SessionId, new() { Questions = [new() { Title = "Decision", Question = "Which file?", Freeform = new() }] }));
                var side = await host.RuntimeService.PrepareSideForkAsync(source, null, "what?", CancellationToken.None);
                StringAssert.Contains(side.Prompt, "Turn in progress:");
                StringAssert.Contains(side.Prompt, "two");
                StringAssert.Contains(side.Prompt, "Which file?");
                StringAssert.Contains(side.Prompt, "git status");
                StringAssert.EndsWith(side.Prompt, "what?");
                Assert.IsTrue(permission.IsPending);
                Assert.IsNotNull(asks.List(source.SessionId).Head);
            }
            finally
            {
                execution.Close();
                await host.RuntimeService.Permissions.ResolveAsync(permission.Snapshot.Handle, AgentPermissionDecisionKind.Deny);
            }
            var fork = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId });
            var rewind = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = source.SessionId, BeforeRunId = turns.Turns.Turns[1].RunId });
            var later = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId, BeforeRunId = "no-such-run" });

            Assert.AreEqual("ok", fork.Status);
            Assert.AreEqual(1, fork.KeptTurnCount);
            Assert.AreEqual("session_in_use", rewind.Status, "A session that runs is not rewound.");
            Assert.AreEqual("turn_not_found", later.Status);
            provider.Hold.TrySetResult();
            await running;
            await WaitIdleAsync(host, source);
            await SendAsync(host, await ListedAsync(host, fork.Session!.SessionId), options, "three");
            CollectionAssert.AreEqual(new[] { "one", "three" }, UserTexts(provider.Requests.Last(request => request.SessionId == fork.Session.SessionId)));
        }
        finally
        {
            provider.Hold.TrySetResult();
        }
    }

    [TestMethod]
    public async Task Rewind_RemovesTheTurnAndWhatFollows_AndKeepsThemInASessionOfTheirOwn()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Refactoring", CancellationToken.None);
        foreach (var prompt in new[] { "one", "two", "three" }) await SendAsync(host, session, options, prompt);
        var turns = await host.RuntimeService.ReadSessionTurnsAsync(session.SessionId);
        Assert.IsFalse(host.RuntimeService.Display.GetSnapshot().Sessions.Single(value => value.SessionId == session.SessionId).Text.IsEmpty);

        var outcome = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = session.SessionId, BeforeRunId = turns!.Turns.Turns[1].RunId });

        Assert.AreEqual("ok", outcome.Status);
        Assert.AreEqual(1, outcome.KeptTurnCount);
        // A view shows a live text until the journal holds it: those of the removed turns would never leave it.
        var live = host.RuntimeService.Display.GetSnapshot().Sessions.Single(value => value.SessionId == session.SessionId);
        Assert.IsTrue(live.Text.IsEmpty && live.ToolActivities.IsEmpty, "The live window of a rewound session holds nothing of what was removed.");
        Assert.AreEqual("two", outcome.NextTurn!.PromptPreview, "The prompt of the first removed turn is what a frontend puts back in the composer.");
        Assert.AreEqual(session.SessionId, outcome.Session!.SessionId);
        Assert.AreEqual("Refactoring", outcome.Session.Title);
        Assert.AreEqual(1, outcome.Session.RewindCount);
        CollectionAssert.AreEqual(new[] { "one" }, (await host.RuntimeService.ReadSessionTurnsAsync(session.SessionId))!.Turns.Turns.Select(static turn => turn.PromptPreview).ToArray());

        // What was removed is a session of its own, with every turn; its own records are those of the removed turns.
        var kept = outcome.RemovedTurns!;
        Assert.AreEqual("Refactoring (before rewind)", kept.Title);
        Assert.AreEqual(AgentSessionForkKind.Rewind, kept.ForkedFrom!.Kind);
        Assert.AreEqual(session.SessionId, kept.ForkedFrom.SessionId);
        Assert.AreEqual(turns.Turns.Turns[1].StartedAt, kept.ForkedFrom.CountedFrom);
        CollectionAssert.AreEqual(new[] { "one", "two", "three" },
            (await host.RuntimeService.ReadSessionTurnsAsync(kept.SessionId))!.Turns.Turns.Select(static turn => turn.PromptPreview).ToArray());

        // The next prompt starts from the shortened conversation, under the key the session always had.
        await SendAsync(host, await ListedAsync(host, session.SessionId), options, "four");
        var request = provider.Requests.Last(value => value.SessionId == session.SessionId);
        CollectionAssert.AreEqual(new[] { "one", "four" }, UserTexts(request));
        Assert.IsNull(request.PromptCacheKey);
        // The provider is told once that the session continues from an earlier point: its first answer ends that.
        Assert.AreEqual(new AgentProviderBranch(AgentProviderBranchKind.Rewind, AtEnd: false), request.State.ProviderBranch);
        await SendAsync(host, await ListedAsync(host, session.SessionId), options, "four again");
        Assert.IsNull(provider.Requests.Last(value => value.SessionId == session.SessionId).State.ProviderBranch);
        await SendAsync(host, await ListedAsync(host, kept.SessionId), options, "five");
        CollectionAssert.AreEqual(new[] { "one", "two", "three", "five" }, UserTexts(provider.Requests.Last(value => value.SessionId == kept.SessionId)));

        // Without keeping them, the removed turns are gone.
        turns = await host.RuntimeService.ReadSessionTurnsAsync(session.SessionId);
        var discarded = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest
        {
            SessionId = session.SessionId,
            BeforeRunId = turns!.Turns.Turns[0].RunId,
            KeepRemovedTurns = false,
        });
        Assert.AreEqual("ok", discarded.Status);
        Assert.IsNull(discarded.RemovedTurns);
        Assert.AreEqual(0, discarded.KeptTurnCount);
        Assert.AreEqual(2, discarded.Session!.RewindCount);
        await SendAsync(host, await ListedAsync(host, session.SessionId), options, "six");
        CollectionAssert.AreEqual(new[] { "six" }, UserTexts(provider.Requests.Last(value => value.SessionId == session.SessionId)));
        Assert.AreEqual("session_missing", (await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = "no-such-session", BeforeRunId = "run" })).Status);
    }

    [TestMethod]
    public async Task ForkAnAgentCreates_IsNotASubAgentOfThatAgent_UnlessItIsGivenAParent()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var options = Options(temp, provider);
        var agent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Coordinator", CancellationToken.None);
        var source = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Review", CancellationToken.None);
        await SendAsync(host, source, options, "one");
        var by = new AltaActorProvenance { Kind = "agent", SourceSessionId = agent.SessionId };

        var alone = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId, CreatedBy = by });
        var child = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId, CreatedBy = by, ParentSessionId = agent.SessionId });

        // A session an agent creates is its sub-agent; a fork continues another session and reports to none.
        var listedAlone = await ListedAsync(host, alone.Session!.SessionId);
        Assert.IsNull(listedAlone.ParentSessionId);
        Assert.AreEqual(agent.SessionId, listedAlone.CreatedBy?.SourceSessionId, "Who made the fork is still recorded.");
        Assert.AreEqual(agent.SessionId, (await ListedAsync(host, child.Session!.SessionId)).ParentSessionId);

        // Its instructions are those of its source: no parent to report to, and the prompt cache is read.
        var sourceRequest = provider.Requests.Last(request => request.SessionId == source.SessionId);
        await SendAsync(host, listedAlone, options, "two");
        var aloneRequest = provider.Requests.Last(request => request.SessionId == alone.Session.SessionId);
        Assert.AreEqual(AgentInstructionText.Compose(sourceRequest), AgentInstructionText.Compose(aloneRequest));
        await SendAsync(host, await ListedAsync(host, child.Session.SessionId), options, "two");
        var childRequest = provider.Requests.Last(request => request.SessionId == child.Session.SessionId);
        Assert.AreNotEqual(AgentInstructionText.Compose(sourceRequest), AgentInstructionText.Compose(childRequest), "A fork with a parent is told about it.");
        // In the instructions of the session alone: what comes before them stays the one of its source.
        StringAssert.Contains(childRequest.SessionInstructions, agent.SessionId);
        Assert.AreEqual(sourceRequest.DeveloperInstructions, childRequest.DeveloperInstructions);
        Assert.IsTrue(childRequest.IsChildSession, "An agent-created sub-agent fork is a child session at the provider layer.");

        // A user-created child fork nests under its source without agent-delegation instructions or automatic parent notifications.
        var userChild = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest
        {
            SessionId = source.SessionId,
            ParentSessionId = source.SessionId,
            CreatedBy = new AltaActorProvenance { Kind = AltaActorProvenance.UserKind, CreatedAt = DateTimeOffset.UtcNow },
        });
        Assert.AreEqual("ok", userChild.Status);
        var listedUserChild = await ListedAsync(host, userChild.Session!.SessionId);
        Assert.AreEqual(source.SessionId, listedUserChild.ParentSessionId);
        Assert.IsFalse(SessionRuntimeService.CanNotifyParent(listedUserChild));
        Assert.IsFalse(SessionRuntimeService.IsNonUserDrivenSession(listedUserChild));
        await SendAsync(host, listedUserChild, options, "two");
        var userChildRequest = provider.Requests.Last(request => request.SessionId == userChild.Session.SessionId);
        Assert.IsFalse(userChildRequest.IsChildSession, "A user-created child fork keeps interactive provider turn behavior.");
        Assert.AreEqual(AgentInstructionText.Compose(sourceRequest), AgentInstructionText.Compose(userChildRequest),
            "A user-created child fork keeps the instructions of its source.");
        var memoryEligible = await host.RuntimeService.ListRecentRootSessionsForMemoryAsync(CancellationToken.None);
        Assert.IsTrue(memoryEligible.Any(item => item.Session.SessionId == userChild.Session.SessionId));
        Assert.IsFalse(memoryEligible.Any(item => item.Session.SessionId == child.Session.SessionId));
    }

    [TestMethod]
    public async Task RewindOfAFork_ToBeforeThePointItWasForkedAt_KeepsOnlyItsOwnTurnsAsItsOwn()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var options = Options(temp, provider);
        var source = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Review", CancellationToken.None);
        foreach (var prompt in new[] { "one", "two" }) await SendAsync(host, source, options, prompt);
        var fork = (await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId })).Session!;
        await SendAsync(host, await ListedAsync(host, fork.SessionId), options, "three");
        var turns = (await host.RuntimeService.ReadSessionTurnsAsync(fork.SessionId))!.Turns.Turns;

        // The fork is rewound to before a turn it inherited from its source.
        var outcome = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = fork.SessionId, BeforeRunId = turns[1].RunId });

        Assert.AreEqual("ok", outcome.Status);
        var kept = outcome.RemovedTurns!.ForkedFrom!;
        // The inherited turn is counted in the first session, not in the fork and not in what its rewind keeps.
        Assert.AreEqual(fork.ForkedFrom!.CountedFrom, kept.CountedFrom);
        Assert.IsTrue(kept.CountedFrom > turns[1].StartedAt);
        Assert.AreEqual(source.SessionId, kept.RootSessionId);
        Assert.AreEqual(fork.SessionId, kept.SessionId);
    }

    [TestMethod]
    public async Task TheSpaceOfASession_IsRecordedAtItsCreation_KeptByItsForksAndRewinds_AndNamedInItsInstructions()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business", "Projects of the Contoso contract.\nNo personal work.")).Succeeded);
        var options = Options(temp, provider);
        var chatOptions = new SessionExecutionOptions
        {
            ProviderId = options.ProviderId,
            ProviderKey = options.ProviderKey,
            WorkingDirectory = temp.GlobalRoot,
            Model = options.Model,
            OnPermissionRequest = options.OnPermissionRequest,
        };
        var source = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Review", null, null, null, "business", CancellationToken.None);
        var chat = await host.RuntimeService.CreateGlobalSessionAsync(chatOptions, "Chat", null, null, "business", CancellationToken.None);
        var older = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Older", CancellationToken.None);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => host.RuntimeService.CreateGlobalSessionAsync(chatOptions, "Wrong", null, null, "Not a space", CancellationToken.None));
        foreach (var session in new[] { source, chat, older }) await SendAsync(host, session, session == chat ? chatOptions : options, "one");

        Assert.AreEqual("business", source.SpaceId);
        Assert.AreEqual("business", (await host.SessionViewCatalog.JournalStore.ReadHeaderAsync(source.SessionId, source.CreatedAt))!.SpaceId);
        Assert.AreEqual("business", (await ListedAsync(host, source.SessionId)).SpaceId);
        Assert.AreEqual("business", (await ListedAsync(host, chat.SessionId)).SpaceId);
        Assert.IsNull((await ListedAsync(host, older.SessionId)).SpaceId, "A session created without a space records none.");
        Assert.AreEqual(new SessionSpaceRecord("business", null), await host.RuntimeService.GetSessionSpaceAsync(chat.SessionId));
        Assert.AreEqual(new SessionSpaceRecord(null, host.CurrentProject.Id), await host.RuntimeService.GetSessionSpaceAsync(older.SessionId));
        Assert.IsNull(await host.RuntimeService.GetSessionSpaceAsync("no-such-session"));
        Assert.AreEqual("business", host.RuntimeService.ListOverview().Single(overview => overview.SessionId == source.SessionId).SpaceId);

        // The agent is told the space it works in, what it is for on the same line; one in the default space too.
        var request = provider.Requests.Last(value => value.SessionId == source.SessionId);
        StringAssert.Contains(request.DeveloperInstructions + request.SystemMessage, "- Space: Business (business): Projects of the Contoso contract. No personal work.");
        var olderRequest = provider.Requests.Last(value => value.SessionId == older.SessionId);
        StringAssert.Contains(olderRequest.DeveloperInstructions + olderRequest.SystemMessage, "- Space: Default (default)");

        // A fork and what a rewind keeps are in the space of the session they come from.
        var fork = await host.RuntimeService.ForkSessionAsync(new SessionForkRequest { SessionId = source.SessionId });
        Assert.AreEqual("business", fork.Session!.SpaceId);
        Assert.AreEqual("business", (await ListedAsync(host, fork.Session.SessionId)).SpaceId);
        await SendAsync(host, source, options, "two");
        var turns = (await host.RuntimeService.ReadSessionTurnsAsync(source.SessionId))!.Turns.Turns;
        var rewind = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest { SessionId = source.SessionId, BeforeRunId = turns[1].RunId });
        Assert.AreEqual("ok", rewind.Status);
        Assert.AreEqual("business", (await ListedAsync(host, source.SessionId)).SpaceId);
        Assert.AreEqual("business", (await ListedAsync(host, rewind.RemovedTurns!.SessionId)).SpaceId);
    }

    [TestMethod]
    public async Task ASessionMovesToAnotherSpace_WithTheSessionsItStarted_OnlyWhenIdle_AndTheChatsOfADeletedSpaceGoToTheDefaultOne()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        await host.SpaceCatalog.CreateAsync("Business");
        await host.SpaceCatalog.CreateAsync("Personal");
        // Attached as the window attaches them, with the handlers of the host: a move leaves alone what another caller configured.
        var permissions = host.RuntimeService.Permissions;
        var options = new SessionExecutionOptions
        {
            ProviderId = provider.Descriptor.ProviderId, ProviderKey = provider.Descriptor.ProviderId.Value, WorkingDirectory = temp.ProjectRoot,
            ProjectRoots = [temp.ProjectRoot], Model = "fake-model",
            OnPermissionRequest = permissions.OwnedDefaultPermissionHandler, OnUserInputRequest = permissions.OwnedDefaultUserInputHandler,
        };
        var chatOptions = new SessionExecutionOptions
        {
            ProviderId = options.ProviderId, ProviderKey = options.ProviderKey, WorkingDirectory = temp.GlobalRoot, Model = options.Model,
            OnPermissionRequest = options.OnPermissionRequest, OnUserInputRequest = options.OnUserInputRequest,
        };
        var chat = await host.RuntimeService.CreateGlobalSessionAsync(chatOptions, "Chat", null, null, "business", CancellationToken.None);
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child", chat.SessionId, null, null, "business", CancellationToken.None);
        var other = await host.RuntimeService.CreateGlobalSessionAsync(chatOptions, "Other", null, null, "business", CancellationToken.None);
        var moved = await host.Commands.MoveSessionToSpaceAsync(chat.SessionId, "personal");

        Assert.AreEqual("ok", moved.Status, string.Join("; ", moved.Warnings));
        CollectionAssert.AreEquivalent(new[] { chat.SessionId, child.SessionId }, moved.Moved.ToArray(), "The session it started goes with it.");
        Assert.AreEqual("personal", (await host.SessionViewCatalog.JournalStore.ReadHeaderAsync(chat.SessionId, chat.CreatedAt))!.SpaceId);
        Assert.AreEqual("personal", (await ListedAsync(host, chat.SessionId)).SpaceId);
        Assert.AreEqual("personal", (await ListedAsync(host, child.SessionId)).SpaceId);
        Assert.AreEqual(host.CurrentProject.Id, (await ListedAsync(host, child.SessionId)).ProjectRef, "Only its space changes.");
        Assert.AreEqual("business", (await ListedAsync(host, other.SessionId)).SpaceId);

        // Its next turn is in its new space: it goes on with its conversation, and its agent is told the space.
        await SendAsync(host, await ListedAsync(host, chat.SessionId), chatOptions, "two");
        var request = provider.Requests.Last(value => value.SessionId == chat.SessionId);
        CollectionAssert.AreEqual(new[] { "two" }, UserTexts(request));
        StringAssert.Contains(request.DeveloperInstructions + request.SystemMessage, "- Space: Personal (personal)");

        // A session at work stays where it is.
        provider.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = host.RuntimeService.SendAsync(other, chatOptions, new AgentSendOptions { Input = AgentInput.Text("busy") }, CancellationToken.None);
        await provider.Started.Task.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual("session_in_use", (await host.Commands.MoveSessionToSpaceAsync(other.SessionId, "personal")).Status);
        provider.Hold.TrySetResult();
        await running;
        await WaitIdleAsync(host, other);

        // The chats of a deleted space go to the default one; a project session is not a chat of the space.
        await host.SpaceCatalog.DeleteAsync("business");
        var chats = await host.Commands.MoveSpaceChatsAsync("business", "default");
        Assert.AreEqual("ok", chats.Status);
        CollectionAssert.AreEqual(new[] { other.SessionId }, chats.Moved.ToArray());
        Assert.AreEqual("default", (await ListedAsync(host, other.SessionId)).SpaceId);
        Assert.AreEqual("personal", (await ListedAsync(host, chat.SessionId)).SpaceId);
        Assert.AreEqual("session_missing", (await host.Commands.MoveSessionToSpaceAsync("no-such-session", "personal")).Status);
        Assert.ThrowsExactly<ArgumentException>(() => host.Commands.MoveSessionToSpaceAsync(chat.SessionId, "Not A Space"));
    }

    [TestMethod]
    public async Task TheSessionsOfAProjectInASpace_MoveToAnotherSpace_ExceptTheOnesAtWork_AndThoseOfAnotherSpaceStay()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        await host.SpaceCatalog.CreateAsync("Business");
        await host.SpaceCatalog.CreateAsync("Personal");
        await host.SpaceCatalog.CreateAsync("Gone");
        // Attached as the window attaches them, with the handlers of the host: a move leaves alone what another caller configured.
        var permissions = host.RuntimeService.Permissions;
        var options = new SessionExecutionOptions
        {
            ProviderId = provider.Descriptor.ProviderId, ProviderKey = provider.Descriptor.ProviderId.Value, WorkingDirectory = temp.ProjectRoot,
            ProjectRoots = [temp.ProjectRoot], Model = "fake-model",
            OnPermissionRequest = permissions.OwnedDefaultPermissionHandler, OnUserInputRequest = permissions.OwnedDefaultUserInputHandler,
        };
        var chatOptions = new SessionExecutionOptions
        {
            ProviderId = options.ProviderId, ProviderKey = options.ProviderKey, WorkingDirectory = temp.GlobalRoot, Model = options.Model,
            OnPermissionRequest = options.OnPermissionRequest, OnUserInputRequest = options.OnUserInputRequest,
        };
        var project = host.CurrentProject;
        var work = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Work", null, null, null, "default", CancellationToken.None);
        var started = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Started", work.SessionId, null, null, "default", CancellationToken.None);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Parent", null, null, null, "default", CancellationToken.None);
        var busy = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Busy", parent.SessionId, null, null, "default", CancellationToken.None);
        var orphan = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Orphan", null, null, null, "gone", CancellationToken.None);
        var split = await host.RuntimeService.CreateProjectSessionAsync(project, options, "Split", null, null, null, "personal", CancellationToken.None);
        var chat = await host.RuntimeService.CreateGlobalSessionAsync(chatOptions, "Chat", null, null, "default", CancellationToken.None);
        await host.SpaceCatalog.DeleteAsync("gone");
        await host.SpaceCatalog.AssignAsync(project.Id, ["business"], null);

        // A session at work stays, with the session that started it: they work together, in one space.
        provider.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = host.RuntimeService.SendAsync(busy, options, new AgentSendOptions { Input = AgentInput.Text("busy") }, CancellationToken.None);
        await provider.Started.Task.WithinAsync(TestDeadlines.Hang);
        var moved = await host.Commands.MoveProjectSessionsAsync(project.Id, "default", "business");
        provider.Hold.TrySetResult();
        await running;
        await WaitIdleAsync(host, busy);

        Assert.AreEqual("ok", moved.Status, string.Join("; ", moved.Warnings));
        CollectionAssert.AreEquivalent(new[] { work.SessionId, started.SessionId, orphan.SessionId }, moved.Moved.ToArray(),
            "The sessions in the default space move, one whose space was deleted too.");
        CollectionAssert.AreEquivalent(new[] { parent.SessionId, busy.SessionId }, moved.Skipped.ToArray());
        Assert.AreEqual("Busy", moved.Titles[busy.SessionId], "The window names the sessions that stayed.");
        Assert.AreEqual("business", (await ListedAsync(host, work.SessionId)).SpaceId);
        Assert.AreEqual("business", (await ListedAsync(host, started.SessionId)).SpaceId);
        Assert.AreEqual("default", (await ListedAsync(host, busy.SessionId)).SpaceId);
        Assert.AreEqual("personal", (await ListedAsync(host, split.SessionId)).SpaceId, "A deliberate split survives.");
        Assert.AreEqual("default", (await ListedAsync(host, chat.SessionId)).SpaceId, "A chat is not a session of the project.");

        // From a space to another, only the sessions of the first one move; back to the default space likewise.
        var again = await host.Commands.MoveProjectSessionsAsync(project.Id, "business", "personal");
        CollectionAssert.AreEquivalent(new[] { work.SessionId, started.SessionId, orphan.SessionId }, again.Moved.ToArray());
        Assert.AreEqual(0, again.Skipped.Count);
        var back = await host.Commands.MoveProjectSessionsAsync(project.Id, "personal", "default");
        CollectionAssert.AreEquivalent(new[] { work.SessionId, started.SessionId, orphan.SessionId, split.SessionId }, back.Moved.ToArray());
        Assert.AreEqual("default", (await ListedAsync(host, split.SessionId)).SpaceId);
        Assert.AreEqual(0, (await host.Commands.MoveProjectSessionsAsync(project.Id, "business", "personal")).Moved.Count);
        Assert.ThrowsExactly<ArgumentException>(() => host.Commands.MoveProjectSessionsAsync(project.Id, "Not A Space", "personal"));
        Assert.ThrowsExactly<ArgumentException>(() => host.Commands.MoveProjectSessionsAsync(" ", "default", "personal"));
    }

    [TestMethod]
    public void ASessionWithoutASpace_IsInTheDefaultSpaceForAProjectMove_OnlyWhenTheProjectWasInNoOtherSpace()
    {
        SpaceDescriptor[] spaces = [SpaceDescriptor.CreateDefault(), new() { Id = "business", Name = "Business" }, new() { Id = "personal", Name = "Personal" }];
        var joined = new ProjectDescriptor { Id = "p", Spaces = ["business"] };
        var both = new ProjectDescriptor { Id = "p", Spaces = ["business", "personal"] };
        Assert.IsTrue(SessionRuntimeService.IsInSpaceForProjectMove(null, joined, spaces, "default", "business"), "It was listed in the default space.");
        Assert.IsFalse(SessionRuntimeService.IsInSpaceForProjectMove(null, both, spaces, "default", "business"), "It was listed in Personal.");
        Assert.IsFalse(SessionRuntimeService.IsInSpaceForProjectMove(null, joined, spaces, "personal", "business"), "It follows the spaces of its project.");
        Assert.IsTrue(SessionRuntimeService.IsInSpaceForProjectMove("deleted", both, spaces, "default", "business"), "A space that is gone reads as the default one.");
        Assert.IsTrue(SessionRuntimeService.IsInSpaceForProjectMove("personal", both, spaces, "personal", "default"));
        Assert.IsFalse(SessionRuntimeService.IsInSpaceForProjectMove("personal", both, spaces, "default", "business"));
    }

    [TestMethod]
    public async Task ArtifactPromptsAreScopedFromTheDraftThroughThePersistedSessionAndFirstTurn()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        var drafts = (await host.Commands.GetDraftPromptsAsync(null, null, "artifact/page"))!;
        CollectionAssert.AreEqual(new[] { "artifact-page" }, drafts.Prompts.Select(p => p.Id).ToArray());
        Assert.IsEmpty((await host.Commands.GetDraftPromptsAsync(null, null, "artifact/acme.board"))!.Prompts);
        Assert.IsFalse((await host.Commands.GetDraftPromptsAsync(null, null))!.Prompts.Any(p => p.Id is "core" or "artifact" or "artifact-page"));
        var options = Options(temp, provider);
        SessionExecutionOptions For(string? id) => new() { ProviderId = options.ProviderId, ProviderKey = options.ProviderKey,
            WorkingDirectory = options.WorkingDirectory, ProjectRoots = options.ProjectRoots, OnPermissionRequest = options.OnPermissionRequest,
            Model = options.Model, AgentPromptId = id, SessionKind = "artifact/page" };
        foreach (var invalid in new[] { "artifact", "default" })
            await Assert.ThrowsExactlyAsync<AgentPromptSelectionException>(() => host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, For(invalid), null));
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, For(null), null);
        Assert.AreEqual("artifact-page", session.AgentPromptId);
        Assert.AreEqual("artifact/page", (await host.RuntimeService.ResolveOwnedSessionAsync(session.SessionId, default))!.SessionKind);
        CollectionAssert.AreEqual(new[] { "artifact-page" }, (await host.Commands.GetSelectionChoicesAsync(session.SessionId))!.Prompts.Select(p => p.Id).ToArray());
        await Assert.ThrowsExactlyAsync<AgentPromptSelectionException>(() => host.RuntimeService.SetActiveSessionAgentPromptIdAsync(session.SessionId, "core"));
        await Assert.ThrowsExactlyAsync<AgentPromptSelectionException>(() => host.RuntimeService.SetActiveSessionAgentPromptIdAsync(session.SessionId, "plan"));
        await SendAsync(host, session, For(null), "one");
        var first = provider.Requests.Last(r => r.SessionId == session.SessionId).DeveloperInstructions!;
        StringAssert.Contains(first, "<skill_content name=\"artifact-page\"");
        StringAssert.Contains(first, "Never leave a finished card");
        Assert.DoesNotContain("<skill name=\"artifact-page\"", first);
        Assert.DoesNotContain("# Agent Prompts", first);
        Assert.DoesNotContain("## Git branches", first);
    }

    [TestMethod]
    public async Task ASession_IsOfferedTheAgentPromptsAndSkillsOfItsOwnSpace()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business")).Succeeded);
        Assert.AreEqual(SpaceChangeStatus.Ok, (await host.SpaceCatalog.UpdateSettingsAsync("business", settings => settings with { NewSessions = new SpaceNewSessions("plan") })).Status);
        File.WriteAllText(Path.Combine(temp.GlobalRoot, "config.toml"), "[prompts.spaces]\nplan = [\"business\"]\n\n[skills.spaces]\nterraform = [\"business\"]\n");
        foreach (var name in new[] { "terraform", "notes" })
        {
            Directory.CreateDirectory(Path.Combine(temp.GlobalRoot, "skills", name));
            File.WriteAllText(Path.Combine(temp.GlobalRoot, "skills", name, "SKILL.md"), $"---\nname: {name}\ndescription: The {name} skill.\n---\n# {name}\n");
        }

        var options = Options(temp, provider);
        var business = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Business", null, null, null, "business", CancellationToken.None);
        var inDefault = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Default", null, null, null, "default", CancellationToken.None);
        await SendAsync(host, business, options, "one");
        await SendAsync(host, inDefault, options, "one");

        // The instructions list what the space has.
        var businessRequest = provider.Requests.Last(value => value.SessionId == business.SessionId);
        var defaultRequest = provider.Requests.Last(value => value.SessionId == inDefault.SessionId);
        StringAssert.Contains(businessRequest.DeveloperInstructions + businessRequest.SystemMessage, "<skill name=\"terraform\"");
        StringAssert.Contains(businessRequest.DeveloperInstructions + businessRequest.SystemMessage, "`plan`");
        Assert.IsFalse((defaultRequest.DeveloperInstructions + defaultRequest.SystemMessage).Contains("<skill name=\"terraform\"", StringComparison.Ordinal));
        StringAssert.Contains(defaultRequest.DeveloperInstructions + defaultRequest.SystemMessage, "<skill name=\"notes\"");
        Assert.IsFalse((defaultRequest.DeveloperInstructions + defaultRequest.SystemMessage).Contains("`plan`", StringComparison.Ordinal));

        // The composer offers the prompts of the session's own space, whatever the window shows.
        CollectionAssert.Contains((await host.Commands.GetSelectionChoicesAsync(business.SessionId))!.Prompts.Select(static prompt => prompt.Id).ToArray(), "plan");
        CollectionAssert.DoesNotContain((await host.Commands.GetSelectionChoicesAsync(inDefault.SessionId))!.Prompts.Select(static prompt => prompt.Id).ToArray(), "plan");

        // A new session starts with the agent of its space.
        var scope = new OwnedProjectReferenceScope(host.CurrentProject.Id, host.CurrentProject.ProjectPath);
        var businessDrafts = (await host.Commands.GetDraftPromptsAsync(scope, "business"))!;
        Assert.AreEqual("plan", businessDrafts.DefaultPromptId);
        Assert.AreEqual("business", businessDrafts.SpaceId);
        var defaultDrafts = (await host.Commands.GetDraftPromptsAsync(scope, null))!;
        Assert.AreEqual("default", defaultDrafts.DefaultPromptId);
        CollectionAssert.DoesNotContain(defaultDrafts.Prompts.Select(static prompt => prompt.Id).ToArray(), "plan");
    }

    [TestMethod]
    public async Task ASession_WorksUnderTheIdentityOfItsSpace_AndKeepsItUntilItAttachesAgain()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider, identities: true);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business")).Succeeded);
        static SpaceSettings Identity(SpaceSettings settings, string email)
            => settings with { Identity = new SpaceIdentity(new SpaceGitIdentity("A. Mutel", email, SignOff: true), new SpaceGitHubIdentity("~/.config/gh-contoso")) };
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("business", settings => Identity(settings, "alex@contoso.example"))).Succeeded);
        var options = Options(temp, provider);
        var business = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Review", null, null, null, "business", CancellationToken.None);
        var usual = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Usual", CancellationToken.None);
        await SendAsync(host, business, options, "one");
        await SendAsync(host, usual, options, "one");

        var request = provider.Requests.Last(value => value.SessionId == business.SessionId);
        Assert.AreEqual("alex@contoso.example", request.Environment!.Get("GIT_COMMITTER_EMAIL"));
        Assert.AreEqual(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/gh-contoso"), request.Environment.Get("GH_CONFIG_DIR"));
        StringAssert.Contains(request.DeveloperInstructions + request.SystemMessage, "- Commit with `git commit --signoff`: Signed-off-by: A. Mutel <alex@contoso.example>");
        var usualRequest = provider.Requests.Last(value => value.SessionId == usual.SessionId);
        // A session of a space without identity keeps the usual settings: its programs are only told which session they run for.
        CollectionAssert.AreEquivalent(
            new[] { SessionProcessEnvironment.AgentVariable, SessionProcessEnvironment.ModelVariable, SessionProcessEnvironment.SessionIdVariable },
            usualRequest.Environment!.Variables.Select(static variable => variable.Key).ToArray());
        Assert.IsFalse((usualRequest.DeveloperInstructions + usualRequest.SystemMessage).Contains("--signoff", StringComparison.Ordinal));

        // A session that runs keeps the identity it attached with, whatever is changed in its space meanwhile.
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("business", settings => Identity(settings, "a.mutel@contoso.example"))).Succeeded);
        await SendAsync(host, business, options, "two");
        Assert.AreEqual("alex@contoso.example", provider.Requests.Last(value => value.SessionId == business.SessionId).Environment!.Get("GIT_AUTHOR_EMAIL"));
        Assert.AreEqual("alex@contoso.example", (await host.RuntimeService.GetSessionIdentityAsync(business.SessionId)).Environment.Get("GIT_AUTHOR_EMAIL"));

        // Attached again, it takes the identity its space has now.
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(business.SessionId));
        Assert.AreEqual("a.mutel@contoso.example", (await host.RuntimeService.GetSessionIdentityAsync(business.SessionId)).Environment.Get("GIT_AUTHOR_EMAIL"));
        await SendAsync(host, business, options, "three");
        Assert.AreEqual("a.mutel@contoso.example", provider.Requests.Last(value => value.SessionId == business.SessionId).Environment!.Get("GIT_AUTHOR_EMAIL"));
    }

    [TestMethod]
    public async Task StoppingASession_WhoseShellWaitsForASecret_EndsTheWaitAtOnce_AndItsShellStartsWithoutIt()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        var use = $"shell of the session {session.SessionId}";
        await GiveTheSecretAsync(host, session.SessionId);

        // A send prepares the attachment before it returns: it runs beside the test.
        var sending = Task.Run(() => host.RuntimeService.SendAsync(session, options, new AgentSendOptions { Input = AgentInput.Text("one") }, CancellationToken.None));
        await AwaitedAsync(host, use);
        var aborting = host.RuntimeService.AbortAsync(session.SessionId);

        // The wait lasts 2 minutes: stopping the session ends it at once.
        await AttachedAsync(host, session.SessionId).WithinAsync(TestTime.Seconds(30));
        await Task.WhenAll(Quietly(sending), Quietly(aborting)).WithinAsync(TestTime.Seconds(30));
        var identity = await host.RuntimeService.GetSessionIdentityAsync(session.SessionId);
        Assert.IsNull(identity.Environment.Get("DEPLOY_TOKEN"), "nothing is given without a confirmation");
        StringAssert.Contains(identity.SecretProblems.Single(), "the session was stopped before its use was confirmed");
        Assert.IsFalse(host.Credentials!.ListPending().Any(pending => pending.Use == use), "a session that was stopped leaves no use waiting");
        Assert.IsFalse(provider.Requests.Any(request => request.Environment?.Get("DEPLOY_TOKEN") is not null));
    }

    [TestMethod]
    public async Task StoppingASendWhosePreparationWaitsForASecret_EndsTheWaitAtOnce()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        var use = $"shell of the session {session.SessionId}";
        await GiveTheSecretAsync(host, session.SessionId);

        var admitting = Task.Run(() => host.Commands.AdmitSend(new OwnedTextSendRequest("send-1", session.SessionId, "one")));
        await AwaitedAsync(host, use);
        var send = await admitting.WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send.Kind);
        var abort = host.Commands.AdmitAbort(new OwnedAbortRequest("abort-1", send.Receipt!.OperationId));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, abort.Kind);

        // The abort waits for the preparation, which no longer waits for the user.
        await abort.Receipt!.Completion.WithinAsync(TestTime.Seconds(30));
        await send.Receipt.Completion.WithinAsync(TestTime.Seconds(30));
        Assert.IsFalse(host.Credentials!.ListPending().Any(pending => pending.Use == use), "a send that was stopped leaves no use waiting");
        Assert.IsFalse(provider.Requests.Any(request => request.Environment?.Get("DEPLOY_TOKEN") is not null), "nothing is given without a confirmation");
    }

    [TestMethod]
    public async Task ASessionAnAutomationStarted_StartsAtOnce_WithoutASecretThatAsksBeforeUse_AndSoDoesWhatItStarts()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Nightly", null,
            new AltaActorProvenance { Kind = AltaActorProvenance.AutomationKind, AutomationId = "nightly" }, null, "business", CancellationToken.None);
        await GiveTheSecretAsync(host, session.SessionId);

        // The wait for the user lasts 2 minutes: nobody is in front of a run of an automation, so nobody is asked.
        await SendAsync(host, session, options, "one").WithinAsync(TestTime.Seconds(30));

        var identity = await host.RuntimeService.GetSessionIdentityAsync(session.SessionId);
        Assert.IsNull(identity.Environment.Get("DEPLOY_TOKEN"));
        StringAssert.Contains(identity.SecretProblems.Single(), "nobody is asked for a session that an automation started");
        Assert.IsEmpty(host.Credentials!.ListPending(), "no use waits for a user who is not there");

        // A session it starts is not attended either.
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Part", session.SessionId, null, null, "business", CancellationToken.None);
        await SendAsync(host, child, options, "one").WithinAsync(TestTime.Seconds(30));
        Assert.IsEmpty(host.Credentials!.ListPending());

        // Nor is one it creates under a parent that somebody attends, once the session of the automation is no longer attached:
        // the parent a session names never hides who created it.
        var attended = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Attended", null, null, null, null, CancellationToken.None);
        var renamed = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Renamed", attended.SessionId,
            new AltaActorProvenance { Kind = "agent", SourceSessionId = session.SessionId }, null, "business", CancellationToken.None);
        await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId);
        await host.RuntimeService.DetachRuntimeSessionAsync(renamed.SessionId);
        await SendAsync(host, renamed, options, "one").WithinAsync(TestTime.Seconds(30));
        StringAssert.Contains((await host.RuntimeService.GetSessionIdentityAsync(renamed.SessionId)).SecretProblems.Single(),
            "nobody is asked for a session that an automation started");
        Assert.IsEmpty(host.Credentials!.ListPending());
        Assert.IsFalse(provider.Requests.Any(request => request.Environment?.Get("DEPLOY_TOKEN") is not null), "nothing is given without a confirmation");
    }

    [TestMethod]
    public async Task ASessionAnotherSessionStarted_TakesTheSecretThatSessionWasGiven_AndTheUserIsNotAskedAgain()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        var verifier = new AvailableVerifier { Answer = CodeAlta.Credentials.UserPresenceResult.Verified };
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider, verifier);
        var options = Options(temp, provider);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        var use = $"shell of the session {parent.SessionId}";
        await GiveTheSecretAsync(host, parent.SessionId);
        var sending = Task.Run(() => SendAsync(host, parent, options, "one"));
        await AwaitedAsync(host, use);
        Assert.AreEqual(CodeAlta.Credentials.UserPresenceResult.Verified, await host.Credentials!.ConfirmAsync("DEPLOY", use));
        await sending.WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual("local-deploy-value-1", provider.Requests.Last(request => request.SessionId == parent.SessionId).Environment!.Get("DEPLOY_TOKEN"));

        // The session the first one creates, as the host records who created it.
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Part", parent.SessionId,
            new AltaActorProvenance { Kind = "agent", SourceSessionId = parent.SessionId }, null, "business", CancellationToken.None);
        await SendAsync(host, child, options, "one").WithinAsync(TestTime.Seconds(30));

        Assert.AreEqual("local-deploy-value-1", provider.Requests.Last(request => request.SessionId == child.SessionId).Environment!.Get("DEPLOY_TOKEN"),
            "the session that started it has the secret");
        Assert.AreEqual(1, Volatile.Read(ref verifier.Asked), "the user was verified once, for the first session");
        Assert.IsEmpty(host.Credentials.ListPending());
    }

    [TestMethod]
    public async Task ASessionThatNamesAParentItWasNotCreatedBy_DoesNotTakeTheSecretOfThatParent()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        var verifier = new AvailableVerifier { Answer = CodeAlta.Credentials.UserPresenceResult.Verified };
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider, verifier);
        var options = Options(temp, provider);
        var holder = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        var other = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Other", null, null, null, null, CancellationToken.None);
        await GiveTheSecretAsync(host, holder.SessionId);
        var sending = Task.Run(() => SendAsync(host, holder, options, "one"));
        await AwaitedAsync(host, $"shell of the session {holder.SessionId}");
        Assert.AreEqual(CodeAlta.Credentials.UserPresenceResult.Verified, await host.Credentials!.ConfirmAsync("DEPLOY", $"shell of the session {holder.SessionId}"));
        await sending.WithinAsync(TestTime.Seconds(30));

        // An agent chooses the parent of the session it creates: naming a session that has the secret gives nothing.
        // The session that created it was never given the secret, and answers for it: it starts without, and nobody is asked.
        var claiming = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Claim", holder.SessionId,
            new AltaActorProvenance { Kind = "agent", SourceSessionId = other.SessionId }, null, "business", CancellationToken.None).WithinAsync(TestTime.Seconds(30));
        await SendAsync(host, claiming, options, "one").WithinAsync(TestTime.Seconds(30));

        Assert.IsNull(provider.Requests.Last(request => request.SessionId == claiming.SessionId).Environment!.Get("DEPLOY_TOKEN"),
            "the secret of the parent it names is not given");
        StringAssert.Contains((await host.RuntimeService.GetSessionIdentityAsync(claiming.SessionId)).SecretProblems.Single(),
            "its use was not confirmed for the session that started this one");
        Assert.IsEmpty(host.Credentials.ListPending());
        Assert.AreEqual(1, Volatile.Read(ref verifier.Asked), "the user was verified once, for the session that holds the secret");
    }

    [TestMethod]
    public async Task ASession_WorksUnderSpaceAndProjectCliProfiles_WithTheProjectEnvironmentOnTop()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider, identities: true);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business")).Succeeded);
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("business", settings => settings with
        {
            Identity = new SpaceIdentity(Cli:
            [
                new("azure", [new("AZURE_CONFIG_DIR", "/srv/azure-contoso")]),
                new("kubectl", [new("KUBECONFIG", "/srv/kube/contoso"), new("KUBE_EDITOR", "vim"), new("KUBE_CACHE", "/srv/cache")]),
            ]),
        })).Succeeded);
        // The project targets another cluster than the rest of its space.
        Directory.CreateDirectory(Path.Combine(host.CurrentProject.ProjectPath, ".alta"));
        await File.WriteAllTextAsync(Path.Combine(host.CurrentProject.ProjectPath, ".alta", "config.toml"), """
            [identity.cli.kubectl.env]
            KUBECONFIG = "/srv/kube/contoso-prod-readonly"
            KUBE_CACHE = "/srv/prod-cache"

            [env]
            KUBECONFIG = "~/.kube/acme"
            KUBE_CACHE = "${var:TEST_MISSING_KUBE_CACHE}"
            GRAFANA_URL = "${var:TEST_GRAFANA_URL}/dashboards"
            """);
        new CodeAlta.Catalog.Secrets.LocalSecretStore(temp.GlobalRoot).SetVariable("TEST_GRAFANA_URL", "https://grafana.example", "test");
        var options = Options(temp, provider);
        var business = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Infra", null, null, null, "business", CancellationToken.None);
        await SendAsync(host, business, options, "one");

        var environment = provider.Requests.Last(value => value.SessionId == business.SessionId).Environment!;
        Assert.AreEqual("/srv/azure-contoso", environment.Get("AZURE_CONFIG_DIR"));
        Assert.AreEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\') + "/.kube/acme",
            environment.Get("KUBECONFIG"), "[env] wins over the project's CLI profile and expands ~.");
        Assert.AreEqual("https://grafana.example/dashboards", environment.Get("GRAFANA_URL"));
        Assert.IsNull(environment.Get("KUBE_CACHE"), "An unavailable [env] value does not fall back to a CLI profile.");
        Assert.AreEqual("vim", environment.Get("KUBE_EDITOR"), "The variables the project does not name stay the space's.");
        var identity = await host.RuntimeService.GetSessionIdentityAsync(business.SessionId);
        CollectionAssert.AreEqual(new[] { "kubectl" }, identity.ProjectProfiles.ToArray());
        CollectionAssert.AreEquivalent(new[] { "KUBECONFIG", "KUBE_CACHE", "GRAFANA_URL" }, identity.ProjectEnvironmentNames.ToArray());
        StringAssert.Contains(identity.SecretProblems.Single(), "KUBE_CACHE was left out: The variable TEST_MISSING_KUBE_CACHE is not set");
        Assert.IsFalse(identity.IsUsual);
    }

    [TestMethod]
    public async Task ASessionsProjectEnvironment_AsksBeforeUseEvenWithoutASpaceIdentity()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider,
            new AvailableVerifier { Answer = CodeAlta.Credentials.UserPresenceResult.Verified });
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(temp.ProjectRoot, ".alta"));
        await File.WriteAllTextAsync(Path.Combine(temp.ProjectRoot, ".alta", "config.toml"), """
            [env]
            DEPLOY_TOKEN = "${secret:DEPLOY}"
            """);
        await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId);
        var sending = Task.Run(() => SendAsync(host, session, options, "one"));
        var use = $"shell of the session {session.SessionId}";
        await AwaitedAsync(host, use);
        Assert.AreEqual(CodeAlta.Credentials.UserPresenceResult.Verified, await host.Credentials!.ConfirmAsync("DEPLOY", use));
        await sending.WithinAsync(TestTime.Seconds(30));
        var identity = await host.RuntimeService.GetSessionIdentityAsync(session.SessionId);
        Assert.IsTrue(identity.SecretAnswers["DEPLOY"]);
        Assert.IsEmpty(identity.SecretProblems);
        Assert.AreEqual("local-deploy-value-1", provider.Requests.Last(value => value.SessionId == session.SessionId).Environment!.Get("DEPLOY_TOKEN"));
    }

    [TestMethod]
    public async Task RestrictedSecretsAreRefusedInAnotherProjectsEnvironmentAndSpaceProfileBeforeAsking()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostWithAskingSecretAsync(temp, provider);
        var allowed = await host.ProjectCatalog.GetOrAddTransientAsync(Path.Combine(temp.GlobalRoot, "allowed"));
        new CodeAlta.Catalog.Secrets.LocalSecretStore(temp.GlobalRoot).Bindings.SetProjects("DEPLOY", [new(allowed.Id, allowed.Slug)]);
        Directory.CreateDirectory(Path.Combine(temp.ProjectRoot, ".alta"));
        await File.WriteAllTextAsync(Path.Combine(temp.ProjectRoot, ".alta", "config.toml"), """
            [env]
            DEPLOY_TOKEN = "${secret:DEPLOY}"
            """);
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("business", settings => settings with
        {
            Identity = new SpaceIdentity(Cli: [new("deploy", [new("DEPLOY_CLI", "${secret:DEPLOY}")])]),
        })).Succeeded);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Deploy", null, null, null, "business", CancellationToken.None);
        await SendAsync(host, session, options, "one");

        var identity = await host.RuntimeService.GetSessionIdentityAsync(session.SessionId);
        Assert.IsNull(identity.Environment.Get("DEPLOY_TOKEN"));
        Assert.IsNull(identity.Environment.Get("DEPLOY_CLI"));
        StringAssert.Contains(identity.SecretProblems.Single(), $"DEPLOY is limited to the projects {allowed.Slug}");
        Assert.IsEmpty(host.Credentials!.ListPending());
        Assert.IsTrue(host.Credentials.ListUses().Any(use => use.Name == "DEPLOY" && use.Outcome == "restricted" &&
            use.Use == $"shell of the session {session.SessionId}"));
    }

    [TestMethod]
    public async Task ASandboxedSession_GetsTheSecretsLimitedToItsProject_InAHomeOfItsProject_AndNoOtherSecretItsRepositoryNames()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        var sandbox = new RefusingSandbox();
        await File.WriteAllTextAsync(Path.Combine(temp.GlobalRoot, "config.toml"), "[sandbox]\nall_sessions = \"workspace\"\n");
        await using var host = await CreateHostAsync(temp, provider, identities: true, sandbox);
        var store = new CodeAlta.Catalog.Secrets.LocalSecretStore(temp.GlobalRoot);
        store.SetSecret("ACME_GH_TOKEN", "acme-token-value", "test");
        store.Bindings.SetProjects("ACME_GH_TOKEN", [new(host.CurrentProject.Id, host.CurrentProject.Slug)]);
        store.SetSecret("SHARED_TOKEN", "shared-token-value", "test");
        store.SetVariable("REGISTRY_HOST", "registry.example", "test");
        Directory.CreateDirectory(Path.Combine(temp.ProjectRoot, ".alta"));
        var config = Path.Combine(temp.ProjectRoot, ".alta", "config.toml");
        await File.WriteAllTextAsync(config, """
            [env]
            GH_TOKEN = "${secret:ACME_GH_TOKEN}"
            NPM_TOKEN = "${secret:SHARED_TOKEN}"
            REGISTRY_URL = "https://ci:${secret:ACME_GH_TOKEN}@${var:REGISTRY_HOST}"
            DEPLOY_AUTH = "${secret:SHARED_TOKEN}"
            BOTH = "${secret:ACME_GH_TOKEN}:${secret:SHARED_TOKEN}"
            WITH_PATH = "${env:PATH}:${secret:ACME_GH_TOKEN}"
            NODE_ENV = "development"
            """);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Release", CancellationToken.None);
        await SendAsync(host, session, options, "one");

        var identity = await host.RuntimeService.GetSessionIdentityAsync(session.SessionId);
        Assert.IsEmpty(identity.SecretProblems);
        CollectionAssert.AreEquivalent(new[] { "GH_TOKEN", "REGISTRY_URL" }, identity.ProjectSecretVariables.ToArray(), "the variables whose secrets are all limited to the project");
        CollectionAssert.AreEquivalent(new[] { "NPM_TOKEN", "DEPLOY_AUTH", "BOTH", "WITH_PATH" }, identity.SharedSecretVariables.ToArray(),
            "one that holds a secret every project gets, or a variable of the application beside a secret, is not");
        Assert.AreEqual("shared-token-value", provider.Requests.Last(value => value.SessionId == session.SessionId).Environment!.Get("DEPLOY_AUTH"),
            "outside a sandbox, the session gets them all");

        // The worker of the session is started with its policy: the sandbox of the test records it and starts nothing.
        async Task<CodeAlta.Sandbox.SandboxPolicy> PolicyAsync()
        {
            sandbox.Policies.Clear();
            var (starter, _, refusal) = await host.RuntimeService.GetJobStarterAsync(session.SessionId);
            Assert.IsNull(starter);
            Assert.Contains("refused by the test", refusal!);
            return sandbox.Policies.Single();
        }

        var policy = await PolicyAsync();
        Assert.AreEqual("acme-token-value", policy.Environment["GH_TOKEN"]);
        Assert.AreEqual("https://ci:acme-token-value@registry.example", policy.Environment["REGISTRY_URL"]);
        Assert.AreEqual("development", policy.Environment["NODE_ENV"]);
        Assert.IsFalse(policy.Environment.ContainsKey("NPM_TOKEN"), "a secret every project gets does not enter the sandbox because a repository names it");
        Assert.IsFalse(policy.Environment.Values.Any(static value => value.Contains("shared-token-value", StringComparison.Ordinal)), "whatever the name of its variable");
        Assert.IsFalse(policy.Environment.ContainsKey("WITH_PATH"));
        var projectHome = Path.Combine("profiles", "workspace", "projects", host.CurrentProject.Id, "home");
        Assert.IsTrue(policy.Home.EndsWith(projectHome, StringComparison.OrdinalIgnoreCase), policy.Home);

        // Without a secret of its project, the session is in the home of its profile, as the sessions of the other projects are.
        await File.WriteAllTextAsync(config, "[env]\nNODE_ENV = \"development\"\nDEPLOY_AUTH = \"${secret:SHARED_TOKEN}\"\n");
        await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId);
        await SendAsync(host, session, options, "two");
        policy = await PolicyAsync();
        Assert.IsTrue(policy.Home.EndsWith(Path.Combine("profiles", "workspace", "home"), StringComparison.OrdinalIgnoreCase), policy.Home);
        Assert.IsFalse(policy.Environment.ContainsKey("GH_TOKEN"));
        Assert.IsFalse(policy.Environment.ContainsKey("DEPLOY_AUTH"));
        Assert.AreEqual("development", policy.Environment["NODE_ENV"]);
    }

    // A sandbox that can run, records the policy of each start and starts nothing.
    private sealed class RefusingSandbox : CodeAlta.Sandbox.ISandboxBackend
    {
        public ConcurrentQueue<CodeAlta.Sandbox.SandboxPolicy> Policies { get; } = new();

        public CodeAlta.Sandbox.SandboxAvailability GetAvailability() => new(true, "test", null, null,
            new HashSet<CodeAlta.Sandbox.SandboxNetwork> { CodeAlta.Sandbox.SandboxNetwork.Off, CodeAlta.Sandbox.SandboxNetwork.Hosts, CodeAlta.Sandbox.SandboxNetwork.On });

        public Task<CodeAlta.Sandbox.ISandboxProcess> StartAsync(CodeAlta.Sandbox.SandboxPolicy policy, string commandLine, string? proxyEndpoint, CancellationToken cancellationToken)
        {
            Policies.Enqueue(policy);
            throw new CodeAlta.Sandbox.SandboxUnavailableException("refused by the test.");
        }
    }

    [TestMethod]
    public async Task AHostThatDoesNotApplyIdentities_KeepsTheUsualSettingsForEverySession()
    {
        // The terminal application shows no spaces: its sessions keep the user's usual Git and GitHub settings.
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("default",
            settings => settings with { Identity = new SpaceIdentity(new SpaceGitIdentity("A. Mutel", "alex@contoso.example", SignOff: true)) })).Succeeded);
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Usual", CancellationToken.None);
        await SendAsync(host, session, options, "one");

        var request = provider.Requests.Last(value => value.SessionId == session.SessionId);
        Assert.IsNull(request.Environment!.Get("GIT_AUTHOR_EMAIL"), "Only the variables of the session are set, not those of the space.");
        Assert.AreEqual(session.SessionId, request.Environment.Get(SessionProcessEnvironment.SessionIdVariable));
        Assert.IsFalse((request.DeveloperInstructions + request.SystemMessage).Contains("--signoff", StringComparison.Ordinal));
        Assert.AreSame(SessionIdentity.Usual, await host.RuntimeService.GetSessionIdentityAsync(session.SessionId));
    }

    [TestMethod]
    public async Task ASession_DoesWithoutTheToolsOfTheUserItsSpaceAndItsAgentPrompt_AndNamesNone()
    {
        using var temp = TempDirectory.Create();
        var provider = new RecordingProvider();
        await using var host = await CreateHostAsync(temp, provider);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business")).Succeeded);
        Assert.AreEqual(SpaceChangeStatus.Ok, (await host.SpaceCatalog.UpdateSettingsAsync("business", settings => settings with { Tools = new SpaceTools(["webget"]) })).Status);
        var prompts = Path.Combine(temp.GlobalRoot, "prompts", "agents");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "reader.prompt.md"), "---\nname: Reader\ndisabled_tools: [write_file]\n---\nRead only.\n");
        var options = Options(temp, provider);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Business", null, null, null, "business", CancellationToken.None);
        await SendAsync(host, session, options, "one");

        string[] Tools() => [.. provider.Requests.Last(value => value.SessionId == session.SessionId).Tools.Select(static tool => tool.Spec.Name)];
        string Instructions() { var request = provider.Requests.Last(value => value.SessionId == session.SessionId); return request.SystemMessage + request.DeveloperInstructions; }
        CollectionAssert.Contains(Tools(), "shell_command");
        CollectionAssert.DoesNotContain(Tools(), "webget", "The space does without it.");
        Assert.IsNull(provider.Requests.Last(value => value.SessionId == session.SessionId).WriteGuard, "A session with the shell could change anything with it.");
        // The shell the commands run in: on Windows, Windows PowerShell where PATH has no pwsh.
        StringAssert.Contains(Instructions(), "Default shell for shell commands: " + (OperatingSystem.IsWindows()
            ? CodeAlta.Agent.Runtime.Tools.AgentBuiltInToolFactory.GetWindowsShellFileNameForCurrentProcess()
            : Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } shell ? shell.Trim() : "/bin/sh"));
        StringAssert.Contains(Instructions(), "Background jobs");
        Assert.IsFalse(Instructions().Contains("<!-- if-tool", StringComparison.Ordinal), "The markers of the prompt files are never sent.");

        // The user turns the shell off for every session: the next turn runs without it, and is not told about it.
        File.WriteAllText(Path.Combine(temp.GlobalRoot, "config.toml"), "[tools]\ndisabled = [\"shell_command\"]\n");
        await SendAsync(host, session, options, "two");
        CollectionAssert.DoesNotContain(Tools(), "shell_command");
        CollectionAssert.DoesNotContain(Tools(), "webget");
        Assert.IsFalse(Instructions().Contains("Default shell", StringComparison.Ordinal));
        Assert.IsFalse(Instructions().Contains("Background jobs", StringComparison.Ordinal));
        Assert.IsFalse(Instructions().Contains("use shell for builds", StringComparison.Ordinal));
        StringAssert.Contains(Instructions(), "Set one reminder first", "What is said without the shell takes its place.");
        Assert.IsTrue(provider.Requests.Last(value => value.SessionId == session.SessionId).DisabledTools!.SetEquals(["shell_command", "webget"]));
        // Its file tools write in its project and its scratchpad, not what would run a command or give the shell back.
        var guard = provider.Requests.Last(value => value.SessionId == session.SessionId).WriteGuard!;
        Assert.IsNull(guard.Check(Path.Combine(host.CurrentProject.ProjectPath, "src", "a.cs")));
        Assert.IsNotNull(guard.Check(Path.Combine(host.CurrentProject.ProjectPath, ".alta", "plugins", "x", "plugin.cs")));
        Assert.IsNotNull(guard.Check(Path.Combine(temp.GlobalRoot, "config.toml")));
        CollectionAssert.AreEquivalent(new[] { "shell_command", "webget" }, (await host.RuntimeService.GetDisabledToolsAsync(session.SessionId)).ToArray());

        // An agent prompt adds its own.
        var reader = new SessionExecutionOptions
        {
            ProviderId = options.ProviderId, ProviderKey = options.ProviderKey, WorkingDirectory = options.WorkingDirectory, ProjectRoots = options.ProjectRoots,
            Model = options.Model, OnPermissionRequest = options.OnPermissionRequest, AgentPromptId = "reader",
        };
        await host.RuntimeService.SendAsync(session, reader, new AgentSendOptions { Input = AgentInput.Text("three") }, CancellationToken.None);
        await WaitIdleAsync(host, session);
        CollectionAssert.DoesNotContain(Tools(), "write_file");
        CollectionAssert.Contains(Tools(), "read_file");

        // Given another agent for its next turn, the session does without what both say while the one it runs keeps
        // its tools; handed a prompt now, it may have only what both leave it.
        await host.RuntimeService.SetActiveSessionAgentPromptIdAsync(session.SessionId, "default", CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "shell_command", "webget", "write_file" }, (await host.RuntimeService.GetDisabledToolsAsync(session.SessionId)).ToArray());
        CollectionAssert.AreEquivalent(new[] { "shell_command", "webget" }, (await host.RuntimeService.GetFewestDisabledToolsAsync(session, null)).ToArray());
        CollectionAssert.AreEquivalent(new[] { "shell_command", "webget" }, (await host.RuntimeService.GetFewestDisabledToolsAsync(session, "reader")).ToArray());
    }

    [TestMethod]
    public void BranchTitle_CountsTheForksOfAFork()
    {
        Assert.AreEqual("Review (fork)", SessionRuntimeService.BranchTitle("Review", "fork"));
        Assert.AreEqual("Review (fork 2)", SessionRuntimeService.BranchTitle("Review (fork)", "fork"));
        Assert.AreEqual("Review (fork 3)", SessionRuntimeService.BranchTitle(" Review (fork 2) ", "fork"));
        Assert.AreEqual("Review (forked) (fork)", SessionRuntimeService.BranchTitle("Review (forked)", "fork"));
        Assert.AreEqual("Review (fork) (before rewind)", SessionRuntimeService.BranchTitle("Review (fork)", "before rewind"));
    }

    private static string[] UserTexts(AgentTurnRequest request)
        => request.Conversation.Where(static message => message.Role == AgentConversationRole.User)
            .Select(static message => string.Concat(message.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value))).ToArray();

    private static async Task SendAsync(CodeAltaHost host, SessionViewDescriptor session, SessionExecutionOptions options, string prompt)
    {
        await host.RuntimeService.SendAsync(session, options, new AgentSendOptions { Input = AgentInput.Text(prompt) }, CancellationToken.None);
        await WaitIdleAsync(host, session);
    }

    private static async Task WaitIdleAsync(CodeAltaHost host, SessionViewDescriptor session)
    {
        var deadline = DateTimeOffset.UtcNow + TestTime.Seconds(10);
        while (await host.RuntimeService.HasActiveRunAsync(session, CancellationToken.None))
        {
            Assert.IsTrue(DateTimeOffset.UtcNow < deadline, "The run did not end.");
            await Task.Delay(10);
        }
    }

    private static async Task<SessionViewDescriptor> ListedAsync(CodeAltaHost host, string sessionId)
    {
        await foreach (var session in host.RuntimeService.ListRecoverableSessionsAsync())
        {
            if (session.SessionId == sessionId) return session;
        }

        Assert.Fail($"Session {sessionId} is not listed.");
        return null!;
    }

    private static SessionExecutionOptions Options(TempDirectory temp, RecordingProvider provider) => new()
    {
        ProviderId = provider.Descriptor.ProviderId,
        ProviderKey = provider.Descriptor.ProviderId.Value,
        WorkingDirectory = temp.ProjectRoot,
        ProjectRoots = [temp.ProjectRoot],
        Model = "fake-model",
        OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
    };

    // A host of CodeAlta Desktop whose space gives its sessions the secret DEPLOY, which asks before use.
    private static Task<CodeAltaHost> CreateHostWithAskingSecretAsync(TempDirectory temp, RecordingProvider provider)
        => CreateHostWithAskingSecretAsync(temp, provider, new AvailableVerifier());

    private static async Task<CodeAltaHost> CreateHostWithAskingSecretAsync(TempDirectory temp, RecordingProvider provider, AvailableVerifier verifier)
    {
        var store = new CodeAlta.Catalog.Secrets.LocalSecretStore(temp.GlobalRoot);
        store.SetSecret("DEPLOY", "local-deploy-value-1", "alice");
        store.Bindings.SetAskBeforeUse("DEPLOY", CodeAlta.Catalog.Secrets.SecretAskDurations.FifteenMinutes);
        var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = temp.GlobalRoot,
                CurrentProjectPath = temp.ProjectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                AppliesSpaceIdentities = true,
                CredentialPrompts = true,
                UserPresenceVerifier = verifier,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            },
            CancellationToken.None);
        Assert.IsTrue((await host.SpaceCatalog.CreateAsync("Business")).Succeeded);
        return host;
    }

    // The space gives its sessions DEPLOY from now on: the session attaches again, for its next send, with it.
    private static async Task GiveTheSecretAsync(CodeAltaHost host, string sessionId)
    {
        Assert.IsTrue((await host.SpaceCatalog.UpdateSettingsAsync("business", settings => settings with
        {
            Identity = new SpaceIdentity(Cli: [new("deploy", [new("DEPLOY_TOKEN", "${secret:DEPLOY}")])]),
        })).Succeeded);
        await host.RuntimeService.DetachRuntimeSessionAsync(sessionId);
    }

    // The use once the shell of a session that attaches waits for its answer.
    private static async Task AwaitedAsync(CodeAltaHost host, string use)
    {
        var deadline = DateTimeOffset.UtcNow + TestTime.Seconds(30);
        while (host.Credentials!.ListPending().All(pending => pending.Use != use || pending.AwaitedUntil is null))
        {
            Assert.IsTrue(DateTimeOffset.UtcNow < deadline, $"Nothing waited for the use '{use}': "
                + string.Join(" | ", host.Credentials!.ListPending().Select(static pending => $"{pending.Name} {pending.Use} {pending.AwaitedUntil}"))
                + $" now {DateTimeOffset.UtcNow:HH:mm:ss.fff} uses: " + string.Join(" | ", host.Credentials!.ListUses().Select(static used => $"{used.Name} {used.Outcome} {used.At:HH:mm:ss.fff}")));
            await Task.Delay(10);
        }
    }

    private static async Task AttachedAsync(CodeAltaHost host, string sessionId)
    {
        while ((await host.RuntimeService.GetSessionIdentityAsync(sessionId)).SecretProblems.Count == 0) await Task.Delay(10);
    }

    // A send that the abort ended, or an abort that found the run already over: what matters is that both end.
    private static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private static Task<CodeAltaHost> CreateHostAsync(TempDirectory temp, RecordingProvider provider, bool identities = false, CodeAlta.Sandbox.ISandboxBackend? sandbox = null, bool asks = false)
        => CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = temp.GlobalRoot,
                CurrentProjectPath = temp.ProjectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                EnableOwnedAsks = asks,
                AppliesSpaceIdentities = identities,
                SandboxBackend = sandbox,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            },
            CancellationToken.None);

    private sealed class AvailableVerifier : CodeAlta.Credentials.IUserPresenceVerifier
    {
        public ValueTask<CodeAlta.Credentials.UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(new CodeAlta.Credentials.UserPresenceAvailability(true, null));

        public CodeAlta.Credentials.UserPresenceResult Answer { get; init; } = CodeAlta.Credentials.UserPresenceResult.Canceled;

        public int Asked;

        public ValueTask<CodeAlta.Credentials.UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Asked);
            return ValueTask.FromResult(Answer);
        }
    }

    // Answers every prompt and keeps the requests it was sent.
    private sealed class RecordingProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor, IAgentSideForkStorage
    {
        public Guid? Conversation { get; set; }
        public Guid? Removed { get; private set; }

        public void DeleteSideFork(Guid conversation, string workingDirectory) => Removed = conversation;

        public ConcurrentQueue<AgentTurnRequest> Requests { get; } = new();

        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ProviderType { get; init; } = "fake-branch";
        public ModelProviderDescriptor Descriptor => new(new ModelProviderId("fake-branch"), "Fake Branch", ProviderType) { DefaultModelId = "fake-model" };

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "fake-branch",
            ProviderKey = "fake-branch",
            DisplayName = "Fake Branch",
            TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };

        public IModelProviderTurnExecutor CreateTurnExecutor() => this;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Ready,
                Models = [new AgentModelInfo("fake-model", DisplayName: "Fake Model")],
                SelectedModelId = "fake-model",
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            var contentId = "content-" + Guid.NewGuid().ToString("N");
            await onUpdate(new AgentTurnDelta { Kind = AgentContentKind.Assistant, ContentId = contentId, Text = "answer" }, cancellationToken).ConfigureAwait(false);
            if (Hold is { } hold)
            {
                Started.TrySetResult();
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("answer")]),
                AssistantPartContentIds = [contentId],
                ProviderSessionId = Conversation?.ToString("D") ?? "response-" + Requests.Count,
            };
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string root)
        {
            Root = root;
            GlobalRoot = Path.Combine(root, "global");
            ProjectRoot = Path.Combine(root, "project");
            Directory.CreateDirectory(GlobalRoot);
            Directory.CreateDirectory(ProjectRoot);
        }

        public string Root { get; }

        public string GlobalRoot { get; }

        public string ProjectRoot { get; }

        public static TempDirectory Create()
            => new(Path.Combine(Path.GetTempPath(), $"CodeAlta.ForkRewind.{Guid.NewGuid():N}"));

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
