using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopClosingTests
{
    [TestMethod]
    public void AHostThatDoesNotClose_SaysNothing_AndCannotBeForced()
    {
        var closing = new DesktopClosing(new Clock());
        Assert.IsFalse(closing.IsClosing);
        Assert.IsFalse(closing.CanForceExit);
        Assert.IsNull(closing.Snapshot());
        Assert.IsNull(new BootService("00000000-0000-0000-0000-000000000001") { Closing = closing }.Status(new()).Closing);
    }

    [TestMethod]
    public void AClose_SaysTheStepItWaitsFor_AndOffersTheForceExitAfterItsDelay()
    {
        var clock = new Clock();
        var closing = new DesktopClosing(clock);
        closing.Begin();
        Assert.AreEqual(new BootClosing(null, 0, false), closing.Snapshot());
        closing.Step("sessions");
        clock.Now += TimeSpan.FromSeconds(4);
        Assert.AreEqual(new BootClosing("sessions", 4, false), closing.Snapshot());
        Assert.IsFalse(closing.CanForceExit);
        // A second request keeps the time of the first.
        closing.Begin();
        clock.Now += DesktopClosing.ForceExitDelay;
        Assert.IsTrue(closing.CanForceExit);
        Assert.AreEqual(new BootClosing("sessions", 14, true),
            new BootService("00000000-0000-0000-0000-000000000001") { Closing = closing }.Status(new()).Closing);
    }

    [TestMethod]
    public void AFailedClose_MarksFailedAndAllowsImmediateForceExit()
    {
        var clock = new Clock();
        var closing = new DesktopClosing(clock);
        closing.Begin();
        closing.Step("host: plugins");
        Assert.IsFalse(closing.CanForceExit);
        Assert.IsFalse(closing.IsFailed);

        closing.Fail();
        Assert.IsTrue(closing.IsFailed);
        Assert.IsTrue(closing.CanForceExit);
        Assert.AreEqual(new BootClosing("host: plugins", 0, true) { Failed = true },
            new BootService("00000000-0000-0000-0000-000000000001") { Closing = closing }.Status(new()).Closing);

        closing.Fail("native resources");
        Assert.AreEqual(new BootClosing("native resources", 0, true) { Failed = true }, closing.Snapshot());
    }

    [TestMethod]
    public void ForceExit_IsUnavailableWithoutAHost_AndRefusedWhenTheHostDoesNotAllowIt()
    {
        Assert.AreEqual("unavailable", new DesktopShellService().ForceExit(new()).Status);
        var asked = 0;
        Assert.AreEqual("refused", new DesktopShellService { ForceExitHost = () => { asked++; return false; } }.ForceExit(new()).Status);
        Assert.AreEqual(1, asked);
    }

    [TestMethod]
    public void NativeCloseFallback_AllowsForceExitOnlyWhenShutdownIsUnconfirmedWithoutWorkspaceBridge()
    {
        Assert.IsFalse(DesktopApplication.ShouldNativeCloseForceExit(shutdownUnconfirmed: false, hasWorkspaceBridge: true));
        Assert.IsFalse(DesktopApplication.ShouldNativeCloseForceExit(shutdownUnconfirmed: false, hasWorkspaceBridge: false));
        Assert.IsFalse(DesktopApplication.ShouldNativeCloseForceExit(shutdownUnconfirmed: true, hasWorkspaceBridge: true));
        Assert.IsTrue(DesktopApplication.ShouldNativeCloseForceExit(shutdownUnconfirmed: true, hasWorkspaceBridge: false));
    }

    [TestMethod]
    public void NativeTrayExitFallback_RunsOnSecondExitAfterUnconfirmedShutdownFailure()
    {
        var gate = new Lock();
        var exiting = false;
        var shutdownUnconfirmed = false;
        var hasWorkspaceBridge = false;
        var ordinaryExits = 0;
        var forcedExits = 0;
        bool Fallback()
        {
            if (!DesktopApplication.ShouldNativeCloseForceExit(shutdownUnconfirmed, hasWorkspaceBridge)) return false;
            forcedExits++;
            return true;
        }

        // First tray exit triggers ordinary shutdown once.
        Assert.IsTrue(DesktopShell.TryDispatchExit(gate, ref exiting, Fallback, () => ordinaryExits++));
        Assert.AreEqual(1, ordinaryExits);
        Assert.AreEqual(0, forcedExits);

        // Ordinary shutdown fails without a workspace bridge: a second tray exit must bypass the one-shot _exiting guard.
        shutdownUnconfirmed = true;
        Assert.IsTrue(DesktopShell.TryDispatchExit(gate, ref exiting, Fallback, () => ordinaryExits++));
        Assert.AreEqual(1, ordinaryExits);
        Assert.AreEqual(1, forcedExits);
    }

    [TestMethod]
    public async Task LogWhilePendingAsync_ContinuesAwaitingOriginalWorkWhenDiagnosticsThrow()
    {
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnosticsCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = DesktopApplication.LogWhilePendingAsync(
            work.Task,
            "the host",
            () =>
            {
                diagnosticsCalled.TrySetResult();
                throw new ObjectDisposedException("SemaphoreSlim");
            },
            interval: TimeSpan.FromMilliseconds(20)); // not a limit

        await diagnosticsCalled.Task.WithinAsync(TestTime.Seconds(5));
        Assert.IsFalse(pending.IsCompleted, "A diagnostic callback exception must not abandon awaiting the original shutdown work.");

        work.TrySetResult();
        await pending.WithinAsync(TestTime.Seconds(5));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 10, 19, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
