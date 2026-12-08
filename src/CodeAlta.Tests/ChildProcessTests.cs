using System.ComponentModel;
using System.Diagnostics;
using CodeAlta.Core.Processes;

namespace CodeAlta.Tests;

/// <summary>Real programs of the system: <c>sort</c>, which both Windows and the others have, and the system shell.</summary>
[TestClass]
public sealed class ChildProcessTests
{
    [TestMethod]
    public async Task Start_GivesTheOwnerTheStreamsItAskedFor()
    {
        var start = new ProcessStartInfo("sort") { RedirectStandardOutput = false, UseShellExecute = true };
        using var process = ChildProcess.Start(start, ChildProcessStreams.All);

        Assert.IsFalse(start.UseShellExecute);
        Assert.IsTrue(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
        Assert.IsEmpty(start.InheritedHandles!);
        await process.StandardInput.WriteAsync("second\nfirst\n");
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual(0, await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30)));

        CollectionAssert.AreEqual(new[] { "first", "second" }, output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.IsTrue(process.HasExited);
    }

    [TestMethod]
    public async Task Kill_EndsTheProcess_AndOneThatEndedIsLeftAlone()
    {
        using var process = ChildProcess.Start(Shell("ping -n 600 127.0.0.1", "sleep 600"), ChildProcessStreams.Output | ChildProcessStreams.Error);
        Assert.IsFalse(process.HasExited);

        process.Kill();
        await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30));
        process.Kill();

        Assert.IsTrue(process.HasExited);
    }

    [TestMethod]
    public void Start_ThrowsForAProgramThatIsNotThere()
        => Assert.ThrowsExactly<Win32Exception>(() => ChildProcess.Start(new ProcessStartInfo("codealta-no-such-program"), ChildProcessStreams.All));

    [TestMethod]
    [DoNotParallelize] // It counts the handles of the process, which every test running meanwhile changes.
    public async Task Dispose_ClosesTheStreamsTheOwnerRead()
    {
        // An agent, a worker or a command of a session is read asynchronously for as long as it runs: its pipes are
        // released by nothing but the disposal of the process.
        static async Task RunAsync()
        {
            using var process = ChildProcess.Start(Shell("echo written& echo failed 1>&2", "echo written; echo failed 1>&2"), ChildProcessStreams.All);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            Assert.AreEqual(0, await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30)));
            StringAssert.StartsWith(await output.WithinAsync(TestTime.Seconds(30)), "written");
            StringAssert.StartsWith(await error.WithinAsync(TestTime.Seconds(30)), "failed");
        }

        await RunAsync(); // What the first run loads stays open.
        const int runs = 40;
        var before = OpenHandles();
        for (var run = 0; run < runs; run++) await RunAsync();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.IsLessThan(runs / 2, OpenHandles() - before, $"Handles left open by {runs} processes.");
    }

    private static ProcessStartInfo Shell(string windows, string unix)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { CreateNoWindow = true };
        foreach (var argument in OperatingSystem.IsWindows() ? (ReadOnlySpan<string>)["/d", "/c", windows] : ["-c", unix]) start.ArgumentList.Add(argument);
        return start;
    }

    // The handles (Windows) or file descriptors (elsewhere) this process holds.
    private static int OpenHandles()
    {
        if (!OperatingSystem.IsWindows()) return Directory.GetFileSystemEntries(OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd").Length;
        using var process = Process.GetCurrentProcess();
        return process.HandleCount;
    }
}
