using System.Diagnostics;
using CodeAlta.Core.Processes;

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
        using var process = Process.GetCurrentProcess();
        var before = process.HandleCount;
        for (var start = 0; start < starts; start++) Assert.IsTrue(ProcessLauncher.TryStart(EndsAtOnce()));

        process.Refresh();
        if (OperatingSystem.IsWindows()) Assert.IsLessThan(starts / 2, process.HandleCount - before, $"Handles kept for {starts} programs.");
    }

    private static ProcessStartInfo EndsAtOnce()
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { CreateNoWindow = true };
        foreach (var argument in OperatingSystem.IsWindows() ? (ReadOnlySpan<string>)["/d", "/c", "exit 0"] : ["-c", "exit 0"]) start.ArgumentList.Add(argument);
        return start;
    }
}
