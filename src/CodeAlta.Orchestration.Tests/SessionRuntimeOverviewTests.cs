using CodeAlta.Agent;
using CodeAlta.CodeMode;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionRuntimeForwardingLifetimeTests
{
    [TestMethod]
    public Task Overview_CountsBackgroundScriptsThroughResultDelivery() => Fixture.Run(async f =>
    {
        await f.Wait(f.Runtime.EnsureCoordinatorSessionAsync(f.Session, f.Options));
        var id = f.Session.SessionId;
        SessionRuntimeOverview Overview() => f.Runtime.ListOverview().Single(session => session.SessionId == id);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scripts = new CodeModeRunRegistry((_, _, _) =>
        {
            delivering.SetResult();
            return release.Task;
        });
        f.Runtime.ScriptRuns = scripts;
        var script = scripts.TryStart(id, "Background exec", 100, async (_, token) =>
        {
            await finish.Task.WaitAsync(token);
            return new CodeModeRunResult(CodeModeRunStatus.Completed, TimeSpan.Zero);
        }, out _)!;
        try
        {
            Assert.AreEqual(0, Overview().BackgroundTasks, "An exec the turn still awaits is not background work.");
            await scripts.BackgroundAsync(script);
            Assert.AreEqual(1, Overview().BackgroundTasks);
            Assert.IsFalse(Overview().Running, "A script is not a turn.");
            finish.SetResult();
            await f.Ready(delivering.Task);
            Assert.IsFalse(script.Running);
            var handoff = Overview();
            Assert.AreEqual(0, handoff.BackgroundTasks);
            Assert.IsTrue(handoff.Busy, "No idle reading while the result prompt is in flight.");
        }
        finally
        {
            release.TrySetResult();
        }
        await f.Wait(script.Finalized);
        Assert.IsFalse(Overview().Busy, "Recent scripts do not keep the session busy.");
    });

    [TestMethod]
    public Task Overview_StaysBusyWhileAResultIsQueuedBehindThePreviousSend() => Fixture.Run(async f =>
    {
        await f.Wait(f.Runtime.EnsureOwnedCoordinatorSessionAsync(f.Session, f.OptionsFor("fixture-model", ownedDefaults: true)));
        var id = f.Session.SessionId;
        SessionRuntimeOverview Overview() => f.Runtime.ListOverview().Single(session => session.SessionId == id);
        f.Runtime.OwnedSendActive = _ => true;
        Assert.AreEqual("queued", await f.Wait(f.Runtime.DeliverHostPromptAsync(id, "Result", SessionRuntimeService.JobPromptKind)));
        Assert.IsTrue(Overview().PendingTurn, "The result is queued but the previous send still holds the drain.");
        f.Runtime.OwnedSendActive = _ => false;
        f.Runtime.OnOwnedSendReleased(id);
        await f.Ready(f.Provider.SendStarted.Task);
        Assert.IsTrue(Overview().Running);
        f.Provider.ReleaseSend.SetResult();
        await f.Wait(f.Runtime.WhenSettledAsync(id));
        Assert.IsFalse(Overview().Busy);
    });

    [TestMethod]
    public Task Overview_CoversTheHandoffFromChildToParent() => Fixture.Run(async f =>
    {
        var parent = f.NewSession();
        await f.Persist(parent);
        f.Session.ParentSessionId = parent.SessionId;
        await f.Persist(f.Session);
        await f.Wait(f.Runtime.EnsureCoordinatorSessionAsync(parent, f.Options));
        await f.Wait(f.Runtime.EnsureCoordinatorSessionAsync(f.Session, f.Options));

        // Read after projection, before the independent effect that sends the answer to the parent.
        var projected = new TaskCompletionSource<SessionRuntimeOverview>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Runtime.RunEventObserver += envelope =>
        {
            if (envelope.SessionId == f.Session.SessionId && envelope.Event is AgentContentCompletedEvent)
                projected.TrySetResult(f.Runtime.ListOverview().Single(session => session.SessionId == f.Session.SessionId));
        };
        f.Provider.Latest.EmitNotification("Answer");
        Assert.IsTrue((await f.Wait(projected.Task)).PendingTurn);
        await f.Ready(f.Provider.SendStarted.Task);
        Assert.IsTrue(f.Runtime.ListOverview().Single(session => session.SessionId == parent.SessionId).Running);
        f.Provider.ReleaseSend.SetResult();
        await f.Wait(f.Runtime.WhenSettledAsync(parent.SessionId));
        Assert.IsFalse(f.Runtime.ListOverview().Any(session => session.Busy));
    });

    [TestMethod]
    public Task Overview_NamesTheSessionThatCreatedOne() => Fixture.Run(async f =>
    {
        var parent = f.NewSession();
        await f.Persist(parent);
        f.Session.ParentSessionId = parent.SessionId;
        await f.Persist(f.Session);
        await f.Wait(f.Runtime.EnsureCoordinatorSessionAsync(f.Session, f.Options));

        var overview = f.Runtime.ListOverview().Single(overview => overview.SessionId == f.Session.SessionId);
        Assert.AreEqual(parent.SessionId, overview.ParentSessionId);
    });
}
