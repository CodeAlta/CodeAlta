using CodeAlta.Desktop;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopPageRecoveryTests
{
    [TestMethod]
    public void PageWhoseWebProcessEndedIsLoadedAgain()
    {
        var reloads = 0;
        var recovery = new DesktopPageRecovery(() => reloads++, new Clock());

        Assert.IsTrue(recovery.Recover(Failure()));
        Assert.AreEqual(1, reloads);
    }

    [TestMethod]
    [DataRow(NeoProcessFailureKind.WebProcessExited, NeoProcessRecoveryAction.None, DisplayName = "A renderer of subframes")]
    [DataRow(NeoProcessFailureKind.Unknown, NeoProcessRecoveryAction.None, DisplayName = "A helper process")]
    [DataRow(NeoProcessFailureKind.ProcessUnresponsive, NeoProcessRecoveryAction.RecreateView, DisplayName = "A page that is slow to answer")]
    [DataRow(NeoProcessFailureKind.BrowserProcessExited, NeoProcessRecoveryAction.RestartApplication, DisplayName = "The browser itself")]
    public void OtherFailuresLeaveThePageAlone(NeoProcessFailureKind kind, NeoProcessRecoveryAction action)
    {
        var reloads = 0;
        var recovery = new DesktopPageRecovery(() => reloads++, new Clock());

        Assert.IsFalse(recovery.Recover(Failure(kind, action)));
        Assert.AreEqual(0, reloads);
    }

    [TestMethod]
    public void PageThatKeepsEndingIsLeftAloneUntilThePeriodIsOver()
    {
        var reloads = 0;
        var clock = new Clock();
        var recovery = new DesktopPageRecovery(() => reloads++, clock);

        for (var i = 0; i < DesktopPageRecovery.MaximumReloads; i++) Assert.IsTrue(recovery.Recover(Failure()));
        Assert.IsFalse(recovery.Recover(Failure()));
        Assert.AreEqual(DesktopPageRecovery.MaximumReloads, reloads);

        clock.Advance(DesktopPageRecovery.Period);
        Assert.IsTrue(recovery.Recover(Failure()), "a page that ran for a while is loaded again");
    }

    [TestMethod]
    public void FailureThatComesAgainIsToldOnceAPeriod()
    {
        var clock = new Clock();
        var recovery = new DesktopPageRecovery(() => { }, clock);

        Assert.IsTrue(recovery.IsNews(NeoProcessFailureKind.ProcessUnresponsive));
        Assert.IsFalse(recovery.IsNews(NeoProcessFailureKind.ProcessUnresponsive));
        Assert.IsTrue(recovery.IsNews(NeoProcessFailureKind.BrowserProcessExited), "another kind is another failure");
        clock.Advance(DesktopPageRecovery.Period);
        Assert.IsTrue(recovery.IsNews(NeoProcessFailureKind.ProcessUnresponsive));
    }

    [TestMethod]
    public void ViewThatIsGoneIsNotAFailure()
    {
        var recovery = new DesktopPageRecovery(() => throw new ObjectDisposedException("view"), new Clock());

        Assert.IsFalse(recovery.Recover(Failure()));
    }

    [TestMethod]
    [DataRow("app://codealta/index.html", "app://codealta/index.html", DisplayName = "The application")]
    [DataRow("app://codealta/splash.html", "app://codealta/splash.html", DisplayName = "The start-up screen, while the host starts")]
    [DataRow("about:blank", "app://codealta/index.html", DisplayName = "A blank page")]
    [DataRow(null, "app://codealta/index.html", DisplayName = "No page")]
    public void ViewGetsTheDocumentItShowed(string? shown, string expected)
        => Assert.AreEqual(new Uri(expected), DesktopPageRecovery.DocumentOf(shown is null ? null : new Uri(shown)));

    private static NeoProcessFailedEventArgs Failure(
        NeoProcessFailureKind kind = NeoProcessFailureKind.WebProcessExited,
        NeoProcessRecoveryAction action = NeoProcessRecoveryAction.RecreateView)
        => new(kind, isCrash: false, action, nativeCode: 0, processDescription: null);

    private sealed class Clock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
