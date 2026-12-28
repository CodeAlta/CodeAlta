using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;

namespace CodeAlta.Tests;

[TestClass]
public sealed class PluginEventOrderTests
{
    private static readonly TimeSpan Deadline = TestTime.Seconds(10);

    [TestMethod]
    public async Task Turn_WaitsForTheOneBeforeItOfTheSameSessionOnly()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var first = order.Take("session");
        var second = order.Take("SESSION");
        var other = order.Take("other");

        await first.WaitAsync().AsTask().WithinAsync(Deadline);
        await other.WaitAsync().AsTask().WithinAsync(Deadline);
        var waiting = second.WaitAsync().AsTask();
        await Task.Delay(50);
        Assert.IsFalse(waiting.IsCompleted);

        first.Finish();
        await waiting.WithinAsync(Deadline);
    }

    [TestMethod]
    public async Task Turn_StopsWaitingAfterThePatience_WithoutThrowing()
    {
        var order = new PluginEventOrder(TimeSpan.FromMilliseconds(50));
        var stuck = order.Take("session");
        var next = order.Take("session");

        await next.WaitAsync().AsTask().WithinAsync(Deadline);
        Assert.IsFalse(stuck.Finished.IsCompleted);
    }

    [TestMethod]
    public void Order_ForgetsASessionWhoseLastTurnFinished_InAnyOrder()
    {
        var order = new PluginEventOrder();
        var first = order.Take("session");
        var second = order.Take("session");
        Assert.AreEqual(1, order.ActiveSessions);

        second.Finish();
        Assert.AreEqual(0, order.ActiveSessions);
        var third = order.Take("session");
        first.Finish();
        Assert.AreEqual(1, order.ActiveSessions);
        third.Finish();
        Assert.AreEqual(0, order.ActiveSessions);
    }

    [TestMethod]
    public void Constructor_RejectsNegativeOrExcessivePatience()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PluginEventOrder(TimeSpan.FromMilliseconds(-1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PluginEventOrder(Timeout.InfiniteTimeSpan));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PluginEventOrder(TimeSpan.MaxValue));

        var zero = new PluginEventOrder(TimeSpan.Zero);
        Assert.AreEqual(0, zero.ActiveSessions);
    }

    [TestMethod]
    public async Task Turn_Skip_KeepsPreviousTurnAheadOfLaterTurnsAndCleansUp()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var first = order.Take("session");
        var second = order.Take("session");
        second.Skip();

        var third = order.Take("session");
        var waiting = third.WaitAsync().AsTask();
        await Task.Delay(50);
        Assert.IsFalse(waiting.IsCompleted);
        Assert.IsFalse(second.Finished.IsCompleted);

        first.Finish();
        await waiting.WithinAsync(Deadline);
        Assert.IsTrue(second.Finished.IsCompleted);
        third.Finish();
        Assert.AreEqual(0, order.ActiveSessions);

        // Skipping the last turn of a session still cleans up once the earlier turn finishes.
        var fourth = order.Take("session");
        var fifth = order.Take("session");
        fifth.Skip();
        Assert.AreEqual(1, order.ActiveSessions);

        fourth.Finish();
        await fifth.Finished.WithinAsync(Deadline);
        Assert.AreEqual(0, order.ActiveSessions);
    }

    [TestMethod]
    public async Task Publication_SkippedWhileEarlierEventIsInFlight_CompletesImmediatelyAndKeepsOrder()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPublication = new SessionRuntimeService.LiveEventPublication(new object()) { Order = order };
        var first = firstPublication.CompleteAsync(Publish(Envelope()), () => { },
            _ => { entered.TrySetResult(); return release.Task; },
            () => Task.CompletedTask, (_, _) => { });
        await entered.Task.WithinAsync(Deadline);

        var prerequisite = new SessionRuntimeService.LiveEventObservationPrerequisite(new object(), cleanupReleased: false, new IOException("not released"));
        var skippedPublication = new SessionRuntimeService.LiveEventPublication(new object()) { ObservationPrerequisite = prerequisite, Order = order };
        var skippedObserved = false;
        await skippedPublication.CompleteAsync(Publish(Envelope()), () => { },
            _ => { skippedObserved = true; return Task.CompletedTask; },
            () => Task.CompletedTask, (_, _) => { }).WithinAsync(Deadline);
        Assert.IsFalse(skippedObserved);
        Assert.IsFalse(first.IsCompleted);

        var thirdObserved = false;
        var third = Observe(order, () => thirdObserved = true);
        await Task.Delay(50);
        Assert.IsFalse(thirdObserved);
        Assert.IsFalse(third.IsCompleted);

        release.TrySetResult();
        await first.WithinAsync(Deadline);
        await third.WithinAsync(Deadline);
        Assert.IsTrue(thirdObserved);
        Assert.AreEqual(0, order.ActiveSessions);
    }

    [TestMethod]
    public async Task Publication_ThatMayNotObserve_DoesNotHoldTheNextEvent()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var prerequisite = new SessionRuntimeService.LiveEventObservationPrerequisite(new object(), cleanupReleased: false, new IOException("not released"));
        var skipped = new SessionRuntimeService.LiveEventPublication(new object()) { ObservationPrerequisite = prerequisite, Order = order };
        var observed = false;
        await skipped.CompleteAsync(Publish(Envelope()), () => { }, _ => { observed = true; return Task.CompletedTask; },
            () => Task.CompletedTask, (_, _) => { }).WithinAsync(Deadline);
        Assert.IsFalse(observed);

        await Observe(order, () => observed = true).WithinAsync(Deadline);
        Assert.IsTrue(observed);
        Assert.AreEqual(0, order.ActiveSessions);
    }

    [TestMethod]
    public async Task Publication_ObserverThatFails_DoesNotHoldTheNextEvent()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var failure = new InvalidOperationException("observer");
        var failing = new SessionRuntimeService.LiveEventPublication(new object()) { Order = order };
        var outcome = failing.CompleteAsync(Publish(Envelope()), () => { }, _ => Task.FromException(failure),
            () => Task.CompletedTask, (_, _) => { });
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => outcome.WithinAsync(Deadline)));

        var observed = false;
        await Observe(order, () => observed = true).WithinAsync(Deadline);
        Assert.IsTrue(observed);
    }

    [TestMethod]
    public async Task Publication_IndependentWorkOfAnEvent_DoesNotHoldTheNextEvent()
    {
        var order = new PluginEventOrder(Deadline * 6);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new SessionRuntimeService.LiveEventPublication(new object()) { Order = order };
        var first = held.CompleteAsync(Publish(Envelope()), () => { }, _ => Task.CompletedTask,
            () => { entered.TrySetResult(); return release.Task; }, (_, _) => { });
        await entered.Task.WithinAsync(Deadline);

        var observed = false;
        await Observe(order, () => observed = true).WithinAsync(Deadline);
        Assert.IsTrue(observed);
        Assert.IsFalse(first.IsCompleted);

        release.TrySetResult();
        await first.WithinAsync(Deadline);
    }

    private static Task Observe(PluginEventOrder order, Action observed)
    {
        var publication = new SessionRuntimeService.LiveEventPublication(new object()) { Order = order };
        return publication.CompleteAsync(Publish(Envelope()), () => { }, _ => { observed(); return Task.CompletedTask; },
            () => Task.CompletedTask, (_, _) => { });
    }

    private static Func<Action<RuntimePluginAgentEventEnvelope>, Task> Publish(RuntimePluginAgentEventEnvelope envelope)
        => mark => { mark(envelope); return Task.CompletedTask; };

    private static RuntimePluginAgentEventEnvelope Envelope()
        => new(new AgentSessionUpdateEvent(new ModelProviderId("provider"), "session", DateTimeOffset.UnixEpoch, null,
            AgentSessionUpdateKind.DiffUpdated, null), "session", null, null);
}
