using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// A session and the sessions it started settle only when nothing is left to do: the answer of a child told to its
/// parent, a queued prompt, are part of the run. An abort of the tree stops them all and records why.
/// </summary>
[TestClass]
public sealed class SessionSettlementTests
{
    private static readonly TimeSpan Hang = TestDeadlines.Hang;

    [TestMethod]
    public async Task WhenSettled_WaitsForTheChild_TheParentNotification_AndTheQueuedPrompt()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var childId = Guid.CreateVersion7().ToString();
        var childGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? childSend = null;
        provider.Script(parent.SessionId,
            ScriptedTurnProvider.DoThenReply(async () =>
            {
                // What `alta session create` and `alta session send` do from a turn of the parent.
                var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child",
                    parentSessionId: parent.SessionId, createdBy: null, worktreeDirectory: null, spaceId: null, sessionId: childId);
                childSend = host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("child work") });
                await host.RuntimeService.QueuePromptAsync(parent, "queued follow-up", "send", submittedBy: null);
            }, "Started the child."),
            ScriptedTurnProvider.Reply("Did the follow-up."),
            ScriptedTurnProvider.Reply("Read the child."));
        provider.Script(childId, ScriptedTurnProvider.WaitThenReply(childGate.Task, "Child result.", childStarted));

        await host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("start") });
        var settled = host.RuntimeService.WhenSettledAsync(parent.SessionId);
        await childStarted.Task.WithinAsync(Hang);
        await WaitUntilAsync(() => provider.RequestsOf(parent.SessionId).Length == 2 && settled.IsCompleted is false);
        CollectionAssert.AreEquivalent(new[] { parent.SessionId, childId }, host.RuntimeService.GetSessionTree(parent.SessionId).ToArray());

        // The parent answered twice, its queue is empty; its child still runs.
        await Task.WhenAny(settled, Task.Delay(TimeSpan.FromMilliseconds(250)));
        Assert.IsFalse(settled.IsCompleted, "The run is not over while a child it started runs.");

        childGate.SetResult();
        await settled.WithinAsync(Hang);

        Assert.IsNotNull(childSend);
        await childSend.WithinAsync(Hang);
        var parentRequests = provider.RequestsOf(parent.SessionId);
        Assert.AreEqual(3, parentRequests.Length, "The answer of the child started a third run of the parent before the tree settled.");
        StringAssert.Contains(TextOf(parentRequests[^1]), "Child result.");
        var history = await host.RuntimeService.TryReadStoredHistoryAsync(parent, null);
        Assert.AreEqual("Read the child.", history!.OfType<AgentContentCompletedEvent>().Last(static item => item.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task WhenSettled_OfAnIdleSession_CompletesAtOnce()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Idle");

        await host.RuntimeService.SendAsync(session, options, new AgentSendOptions { Input = AgentInput.Text("hello") });

        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(Guid.NewGuid().ToString()).WithinAsync(Hang);
    }

    [TestMethod]
    public async Task AbortTree_StopsTheRootAndItsChild_StartsNothingAfter_AndRecordsTheReason()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child", parent.SessionId, createdBy: null);
        var never = new TaskCompletionSource();
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(parent.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", parentStarted));
        provider.Script(child.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", childStarted));
        var parentSend = host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("work") });
        var childSend = host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("child work") });
        await Task.WhenAll(parentStarted.Task, childStarted.Task).WithinAsync(Hang);

        var tree = await host.RuntimeService.AbortTreeAsync(parent.SessionId, "timeout").WithinAsync(Hang);

        CollectionAssert.AreEquivalent(new[] { parent.SessionId, child.SessionId }, tree.ToArray());
        await Task.WhenAll(parentSend, childSend).ContinueWith(static _ => { }).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length, "The failure of the aborted child starts no run of its parent.");
        Assert.AreEqual("timeout", host.RuntimeService.GetAbortReason(parent.SessionId));
        foreach (var session in new[] { parent, child })
        {
            var history = await host.RuntimeService.TryReadStoredHistoryAsync(session, null);
            var record = history!.OfType<AgentSessionUpdateEvent>().LastOrDefault(static update => update.Details is { } details
                && details.TryGetProperty(SessionRuntimeService.AbortReasonDetail, out _));
            Assert.IsNotNull(record, "The journal of " + session.Title + " records the abort.");
            Assert.AreEqual("timeout", record.Details!.Value.GetProperty(SessionRuntimeService.AbortReasonDetail).GetString());
        }

        // A prompt sent again lifts the hold.
        await host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("again") });
        Assert.IsNull(host.RuntimeService.GetAbortReason(parent.SessionId));
    }

    [TestMethod]
    public async Task StopSubAgents_IdleParent_StopsChildrenAndGrandchildren_ClearsQueues_AndDoesNotWakeParent()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var completedChild = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Completed Child", parent.SessionId, createdBy: null);
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child", parent.SessionId, createdBy: null);
        var grandchild = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Grandchild", child.SessionId, createdBy: null);

        // Parent finishes its initial turn and is now IDLE. Completed child also finished earlier.
        provider.Script(parent.SessionId, ScriptedTurnProvider.Reply("Spawned sub-agents."), ScriptedTurnProvider.Reply("User follow-up answer."));
        provider.Script(completedChild.SessionId, ScriptedTurnProvider.Reply("Already done."));
        await host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("start") }).WithinAsync(Hang);
        await host.RuntimeService.SendAsync(completedChild, options, new AgentSendOptions { Input = AgentInput.Text("quick") }).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        var parentRequestsBefore = provider.RequestsOf(parent.SessionId).Length;

        var never = new TaskCompletionSource();
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grandchildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(child.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", childStarted), ScriptedTurnProvider.Reply("Revived child."));
        provider.Script(grandchild.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", grandchildStarted));

        var childSend = host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("child work") });
        var grandchildSend = host.RuntimeService.SendAsync(grandchild, options, new AgentSendOptions { Input = AgentInput.Text("grandchild work") });
        await Task.WhenAll(childStarted.Task, grandchildStarted.Task).WithinAsync(Hang);

        // Queue follow-up prompts on child and grandchild.
        await host.RuntimeService.QueuePromptAsync(child, "child queued work", "queue", submittedBy: null).WithinAsync(Hang);
        await host.RuntimeService.QueuePromptAsync(grandchild, "grandchild queued work", "queue", submittedBy: null).WithinAsync(Hang);

        var result = await host.RuntimeService.StopSubAgentsAsync(parent.SessionId, includeRoot: false).WithinAsync(Hang);

        await Task.WhenAll(childSend, grandchildSend).ContinueWith(static _ => { }).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        // Only active descendants were stopped (not the idle parent, not the already-completed child).
        CollectionAssert.AreEquivalent(new[] { child.SessionId, grandchild.SessionId }, result.Stopped.ToArray());
        Assert.IsTrue(result.ClearedQueuedPrompts >= 2, $"Expected queued prompts on descendants to be cleared; got {result.ClearedQueuedPrompts}.");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(child).WithinAsync(Hang)).Count);
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(grandchild).WithinAsync(Hang)).Count);

        // Hydra check: stopping sub-agents must NOT wake the idle parent or leave stale parent-notify prompts in its queue!
        Assert.AreEqual(parentRequestsBefore, provider.RequestsOf(parent.SessionId).Length, "Stopping sub-agents must not wake the idle parent.");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(parent).WithinAsync(Hang)).Count, "Parent must have no stale queued failure notifications.");
        Assert.IsNull(host.RuntimeService.GetAbortReason(parent.SessionId), "Idle parent must not be held by abort hold.");

        // Sending a new user prompt to the parent works cleanly and does not drain any stale child notification afterward.
        await host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("next user prompt") }).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);
        Assert.AreEqual(parentRequestsBefore + 1, provider.RequestsOf(parent.SessionId).Length);

        // Manually sending a new prompt to a previously stopped child lifts its suppression and works normally.
        await host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("resume child") }).WithinAsync(Hang);
        Assert.IsNull(host.RuntimeService.GetAbortReason(child.SessionId));
    }

    [TestMethod]
    public async Task StopSubAgents_RunningParent_IncludeRootTrue_StopsParentAndSubAgents_WithoutRespawn()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child", parent.SessionId, createdBy: null);

        var never = new TaskCompletionSource();
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(parent.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", parentStarted));
        provider.Script(child.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", childStarted));

        var parentSend = host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("parent work") });
        var childSend = host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("child work") });
        await Task.WhenAll(parentStarted.Task, childStarted.Task).WithinAsync(Hang);

        var result = await host.RuntimeService.StopSubAgentsAsync(parent.SessionId, includeRoot: true).WithinAsync(Hang);

        await Task.WhenAll(parentSend, childSend).ContinueWith(static _ => { }).WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        CollectionAssert.AreEquivalent(new[] { parent.SessionId, child.SessionId }, result.Stopped.ToArray());
        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length, "Parent must not start another turn after includeRoot stop.");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(parent).WithinAsync(Hang)).Count);
    }

    [TestMethod]
    public async Task StopSubAgents_RunningParent_IncludeRootFalse_StopsChild_WithoutSteeringParent()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Child", parent.SessionId, createdBy: null);

        var parentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(parent.SessionId, ScriptedTurnProvider.WaitThenReply(parentGate.Task, "Parent finished on its own.", parentStarted));
        provider.Script(child.SessionId, ScriptedTurnProvider.WaitThenReply(never.Task, "never", childStarted));

        var parentSend = host.RuntimeService.SendAsync(parent, options, new AgentSendOptions { Input = AgentInput.Text("parent work") });
        var childSend = host.RuntimeService.SendAsync(child, options, new AgentSendOptions { Input = AgentInput.Text("child work") });
        await Task.WhenAll(parentStarted.Task, childStarted.Task).WithinAsync(Hang);

        var result = await host.RuntimeService.StopSubAgentsAsync(parent.SessionId, includeRoot: false).WithinAsync(Hang);
        await childSend.ContinueWith(static _ => { }).WithinAsync(Hang);

        CollectionAssert.AreEquivalent(new[] { child.SessionId }, result.Stopped.ToArray());
        Assert.IsFalse(parentSend.IsCompleted, "Parent turn keeps running when includeRoot is false.");

        parentGate.SetResult();
        await parentSend.WithinAsync(Hang);
        await host.RuntimeService.WhenSettledAsync(parent.SessionId).WithinAsync(Hang);

        Assert.AreEqual(1, provider.RequestsOf(parent.SessionId).Length, "Suppressed child cancellation must not wake or steer parent.");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(parent).WithinAsync(Hang)).Count);
    }

    [TestMethod]
    public async Task StopSubAgents_CancelsPendingAsk_OnWaitingChild()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, enableOwnedAsks: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var parent = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Parent");
        var child = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Waiting Child", parent.SessionId, createdBy: null);

        // Queue a live ask on the child session (as a Code Mode script or elicitation would).
        var askTask = host.Commands.Asks.AskImmediateAsync(
            new OwnedAskHandle(Guid.NewGuid(), Guid.NewGuid(), 1, provider.ProviderId.Value, child.SessionId, "run-1", "", 0),
            new CodeAlta.LiveTool.AltaAskRequest
            {
                Questions =
                [
                    new CodeAlta.LiveTool.AltaAskQuestion
                    {
                        Title = "Proceed",
                        Question = "Proceed?",
                        Choices = [new CodeAlta.LiveTool.AltaAskChoice { Title = "Yes" }],
                    },
                ],
            },
            CancellationToken.None);

        CollectionAssert.Contains(host.Commands.Asks.ListWaitingSessions().ToArray(), child.SessionId);

        var result = await host.Commands.StopSubAgentsAsync(parent.SessionId, includeRoot: false).WithinAsync(Hang);

        CollectionAssert.AreEquivalent(new[] { child.SessionId }, result.Stopped.ToArray());
        CollectionAssert.DoesNotContain(host.Commands.Asks.ListWaitingSessions().ToArray(), child.SessionId);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => askTask.WithinAsync(Hang));
    }

    private static string TextOf(AgentTurnRequest request)
        => string.Join("\n", request.Conversation.SelectMany(static message => message.Parts).OfType<AgentMessagePart.Text>().Select(static part => part.Value));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + Hang;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline) Assert.Fail("The condition was never met.");
            await Task.Delay(20);
        }
    }
}
