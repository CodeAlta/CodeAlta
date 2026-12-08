using System.Diagnostics;
using CodeAlta.Core.Processes;
using static CodeAlta.Tests.ProcessTestSupport;

namespace CodeAlta.Tests;

/// <summary>The system shell, which ends at once: nothing is opened on the desktop of the machine that runs the tests.</summary>
[TestClass]
public sealed class ProcessLauncherTests
{
    [TestMethod]
    public void TryStart_StartsAProgramWithNoHandleOfThisProcess()
    {
        var start = EndsAtOnce();

        Assert.IsTrue(ProcessLauncher.TryStart(start));

        Assert.IsEmpty(start.InheritedHandles!);
    }

    [TestMethod]
    public void TryStart_SaysThatAProgramIsNotThere_AndStartThrows()
    {
        Assert.IsFalse(ProcessLauncher.TryStart(new ProcessStartInfo("codealta-no-such-program")));
        Assert.ThrowsExactly<System.ComponentModel.Win32Exception>(() => ProcessLauncher.Start(new ProcessStartInfo("codealta-no-such-program")));
    }

    [TestMethod]
    public void Start_RefusesAProgramWhoseStreamsWouldBeRead()
    {
        // Nobody reads what a launched program writes: one that is read is a ChildProcess.
        var start = EndsAtOnce();
        start.RedirectStandardOutput = true;

        Assert.ThrowsExactly<InvalidOperationException>(() => ProcessLauncher.Start(start));
        Assert.IsFalse(ProcessLauncher.TryStart(start));
    }

    [TestMethod]
    public void TryOpen_RefusesNoAddress()
        => Assert.ThrowsExactly<ArgumentException>(() => ProcessLauncher.TryOpen(" "));

    [TestMethod]
    [DoNotParallelize] // It counts the handles of the process, which every test running meanwhile changes.
    public void TryStart_KeepsNoHandleOfWhatItStarted()
    {
        Assert.IsTrue(ProcessLauncher.TryStart(EndsAtOnce())); // What the first start loads stays open.

        const int starts = 40;
        var before = OpenHandles();
        for (var start = 0; start < starts; start++) Assert.IsTrue(ProcessLauncher.TryStart(EndsAtOnce()));

        Assert.IsLessThan(starts / 2, OpenHandles() - before, $"Handles kept for {starts} programs.");
    }

    private static ProcessStartInfo EndsAtOnce() => Shell("exit 0", "exit 0");
}
