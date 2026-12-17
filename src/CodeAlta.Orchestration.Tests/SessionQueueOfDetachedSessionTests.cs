using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// A prompt queued for a session that is idle is sent at once, also when the runtime detached it (a session nobody shows
/// is detached once it has had nothing to do for a while): the owner attaches it again with what it runs with, and its
/// turn starts without waiting for another event of the session.
/// </summary>
[TestClass]
public sealed class SessionQueueOfDetachedSessionTests
{
    private static readonly TimeSpan Hang = TestDeadlines.Hang;

    [TestMethod]
    public async Task APromptQueuedForAnIdleDetachedSession_StartsItsTurnAtOnce()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var session = await DetachedAfterOneTurnAsync(host, provider);

        await host.RuntimeService.QueuePromptAsync(session, "queued follow-up", "queue", submittedBy: null);

        await WaitUntilAsync(() => provider.RequestsOf(session.SessionId).Length == 2);
        StringAssert.Contains(LastPrompt(provider.RequestsOf(session.SessionId)[1]), "queued follow-up");
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(session)).Count, "nothing waits in the queue any more");
    }

    // The answer of a child for a parent nobody shows: it is queued, as for any idle parent, and the parent takes it at once.
    [TestMethod]
    public async Task TheAnswerOfAChild_ForAnIdleDetachedParent_StartsItsTurnAtOnce()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var parent = await DetachedAfterOneTurnAsync(host, provider);

        Assert.IsTrue(await host.RuntimeService.DeliverRemoteChildNotificationAsync(new RemoteChildNotification("child-1", null, "mac", parent.SessionId,
            "answer", "The iOS tests pass.", null, "content-1")).WithinAsync(Hang));

        await WaitUntilAsync(() => provider.RequestsOf(parent.SessionId).Length == 2);
        StringAssert.Contains(LastPrompt(provider.RequestsOf(parent.SessionId)[1]), "The iOS tests pass.");
    }

    // Settlement waits for a queued prompt on an idle detached session from the moment QueuePromptAsync returns,
    // without racing the background attach/drain task.
    [TestMethod]
    public async Task WhenSettledAsync_RightAfterQueueingForAnIdleDetachedSession_WaitsForItsTurnToFinish()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var session = await DetachedAfterOneTurnAsync(host, provider);
        provider.Script(session.SessionId, async (_, ct) =>
        {
            await Task.Delay(150, ct);
            return ScriptedTurnProvider.Answer("Settled.");
        });

        await host.RuntimeService.QueuePromptAsync(session, "settled queued follow-up", "queue", submittedBy: null);
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);

        Assert.AreEqual(2, provider.RequestsOf(session.SessionId).Length, "settlement waited for the detached queued turn");
        StringAssert.Contains(LastPrompt(provider.RequestsOf(session.SessionId)[1]), "settled queued follow-up");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(session)).Count);
    }

    // A host that opted out of detached-session queue draining leaves prompts queued for an idle detached session pending.
    [TestMethod]
    public async Task AHostWithDetachedQueuesDisabled_LeavesQueuedPromptsPending()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, runsQueuesOfDetachedSessions: false);
        var session = await DetachedAfterOneTurnAsync(host, provider);

        await host.RuntimeService.QueuePromptAsync(session, "stays queued", "queue", submittedBy: null);
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);

        Assert.AreEqual(1, provider.RequestsOf(session.SessionId).Length, "no turn started while detached queue draining is off");
        Assert.AreEqual(1, (await host.RuntimeService.GetQueuedPromptsAsync(session)).Count);
    }

    // A managed-policy send refusal stops a queued prompt on an idle detached session before the provider is called.
    [TestMethod]
    public async Task AManagedPolicyRefusal_FailsQueuedPromptOfDetachedSession_WithoutCallingProvider()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var session = await DetachedAfterOneTurnAsync(host, provider);
        host.RuntimeService.ManagedPolicies.Set("org:policy", new ManagedPolicy { Source = "Org", FreshPolicyMissing = true });

        await host.RuntimeService.QueuePromptAsync(session, "blocked by policy", "queue", submittedBy: null);
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);

        Assert.AreEqual(1, provider.RequestsOf(session.SessionId).Length, "provider was not called under a managed-policy refusal");
        Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(session)).Count, "the refused item was marked failed and removed from pending");
    }

    // Aborting a parent tree while a detached child is mid-attachment prevents the queued prompt from starting a turn.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AbortingAParentWhileDetachedChildAttachesForQueue_StopsChildFromRunning(bool subAgentsOnly)
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var parent = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Parent");
        var child = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Child",
            createdBy: null, worktreeDirectory: null, spaceId: null, permissionMode: null, sessionId: null, parentSessionId: parent.SessionId);
        var first = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), child.SessionId, "first")).Receipt;
        Assert.IsNotNull(first);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await first.Completion.WithinAsync(Hang)).Outcome);
        await host.RuntimeService.WhenSettledAsync(child.SessionId).WithinAsync(Hang);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(child.SessionId).WithinAsync(Hang));
        var detachedChild = (await host.RuntimeService.ResolveOwnedSessionAsync(child.SessionId, CancellationToken.None))!;

        var originalAttach = host.RuntimeService.AttachForQueue!;
        var attachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RuntimeService.AttachForQueue = async id =>
        {
            if (string.Equals(id, child.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                attachEntered.TrySetResult();
                await releaseAttach.Task.ConfigureAwait(false);
            }
            return await originalAttach(id).ConfigureAwait(false);
        };

        try
        {
            await host.RuntimeService.QueuePromptAsync(detachedChild, "must not run after parent abort", "queue", submittedBy: null);
            await attachEntered.Task.WithinAsync(Hang);
            if (subAgentsOnly)
            {
                var result = await host.Commands.StopSubAgentsAsync(parent.SessionId).WithinAsync(Hang);
                CollectionAssert.AreEquivalent(new[] { child.SessionId }, result.Stopped.ToArray());
                Assert.AreEqual(1, result.ClearedQueuedPrompts);
                Assert.AreEqual(0, (await host.RuntimeService.GetQueuedPromptsAsync(detachedChild)).Count);
                Assert.IsNull(host.RuntimeService.GetAbortReason(parent.SessionId));
                // A fresh direct send can finish before the stale attachment attempt returns.
                await host.RuntimeService.SendAsync(detachedChild, HeadlessTestRoot.Options(provider, root.ProjectRoot),
                    new AgentSendOptions { Input = AgentInput.Text("explicit continuation") }).WithinAsync(Hang);
            }
            else await host.RuntimeService.AbortTreeAsync(parent.SessionId, "cancelled").WithinAsync(Hang);
        }
        finally
        {
            releaseAttach.TrySetResult();
            host.RuntimeService.AttachForQueue = originalAttach;
        }

        await host.RuntimeService.WhenSettledAsync(child.SessionId).WithinAsync(Hang);
        Assert.AreEqual(subAgentsOnly ? 2 : 1, provider.RequestsOf(child.SessionId).Length, "the cancelled item must not invoke the provider");
        if (subAgentsOnly) Assert.IsNull(host.RuntimeService.GetAbortReason(child.SessionId), "the old drain must not restore the hold");
    }

    // Reattaching a detached session for its queue passes the resolved space filter and refreshed session options to SessionTools.
    [TestMethod]
    public async Task ReattachingForQueue_AppliesSpaceToolFilterAndRefreshedOptions()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: false);
        var createdSpace = await host.SpaceCatalog.CreateAsync("Work");
        Assert.AreEqual(SpaceChangeStatus.Ok, createdSpace.Status);
        var spaceId = createdSpace.Space!.Id;

        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Work session",
            createdBy: null, worktreeDirectory: null, spaceId: spaceId);
        var first = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), session.SessionId, "first")).Receipt;
        Assert.IsNotNull(first);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await first.Completion.WithinAsync(Hang)).Outcome);
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(session.SessionId).WithinAsync(Hang));

        var updated = await host.Commands.SetSessionOptionsAsync(session.SessionId, new AgentSessionOptions { Private = true });
        Assert.AreEqual("ok", updated.Status);

        var captured = new List<OwnedSessionToolRequest>();
        host.Commands.SessionTools = request =>
        {
            lock (captured) captured.Add(request);
            return [];
        };

        var detached = (await host.RuntimeService.ResolveOwnedSessionAsync(session.SessionId, CancellationToken.None))!;
        await host.RuntimeService.QueuePromptAsync(detached, "queued with options", "queue", submittedBy: null);
        await host.RuntimeService.WhenSettledAsync(session.SessionId).WithinAsync(Hang);

        Assert.AreEqual(2, provider.RequestsOf(session.SessionId).Length);
        OwnedSessionToolRequest last;
        lock (captured)
        {
            Assert.IsTrue(captured.Count > 0, "SessionTools was invoked on reattachment");
            last = captured[^1];
        }
        Assert.IsNotNull(last.Spaces, "space filter was resolved for the reattached session");
        Assert.AreEqual(spaceId, last.Spaces.SpaceId);
        Assert.IsTrue(last.Options.Private, "refreshed session options were passed to SessionTools");
    }

    // Disposing the host right as a queued prompt enters pre-run admission must never leak a handle use or hang disposal.
    [TestMethod]
    public async Task DisposingHostDuringQueuedPromptAdmission_NeverHangs()
    {
        for (var iteration = 0; iteration < 5; iteration++)
        {
            await using var root = new HeadlessTestRoot();
            var provider = new ScriptedTurnProvider();
            var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
            var created = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Dispose race");
            var first = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), created.SessionId, "first")).Receipt;
            Assert.IsNotNull(first);
            Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await first.Completion.WithinAsync(Hang)).Outcome);
            await host.RuntimeService.WhenSettledAsync(created.SessionId).WithinAsync(Hang);
            var session = (await host.RuntimeService.ResolveOwnedSessionAsync(created.SessionId, CancellationToken.None))!;

            await host.RuntimeService.QueuePromptAsync(session, "queued right before dispose", "queue", submittedBy: null);
            await host.DisposeAsync().AsTask().WithinAsync(Hang);
        }
    }

    // A session that ran one turn through the owner, then was detached as a session nobody shows is once idle.
    private static async Task<SessionViewDescriptor> DetachedAfterOneTurnAsync(CodeAltaHost host, ScriptedTurnProvider provider)
    {
        var created = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Session");
        var receipt = host.Commands.AdmitSend(new(Guid.NewGuid().ToString("N"), created.SessionId, "first")).Receipt;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await receipt.Completion.WithinAsync(Hang)).Outcome);
        await host.RuntimeService.WhenSettledAsync(created.SessionId).WithinAsync(Hang);
        Assert.IsTrue(await host.RuntimeService.DetachRuntimeSessionAsync(created.SessionId).WithinAsync(Hang), "the session was attached");
        return (await host.RuntimeService.ResolveOwnedSessionAsync(created.SessionId, CancellationToken.None))!;
    }

    private static string LastPrompt(AgentTurnRequest request)
        => request.Conversation.LastOrDefault(static message => message.Role == AgentConversationRole.User) is { } user
            ? string.Join("\n", user.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value)) : string.Empty;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Hang;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("It did not get there in time.");
            await Task.Delay(20);
        }
    }
}
