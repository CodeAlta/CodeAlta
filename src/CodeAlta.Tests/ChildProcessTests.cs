using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CodeAlta.Core.Processes;
using static CodeAlta.Tests.ProcessTestSupport;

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
    public async Task Start_GivesAProcessNothingToReadWhereAsked()
    {
        // `sort` reads its input to the end: with the null device it ends at once, without a pipe to close.
        var start = new ProcessStartInfo("sort");
        using var process = ChildProcess.Start(start, ChildProcessStreams.Output, ChildProcessStreams.Input | ChildProcessStreams.Error);

        Assert.AreEqual(string.Empty, await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(30)));
        Assert.AreEqual(0, await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30)));
        Assert.IsFalse(start.RedirectStandardInput || start.RedirectStandardError);
        Assert.IsNull(start.StandardInputHandle, "The handle of the null device is closed once the process has it.");
        Assert.ThrowsExactly<ArgumentException>(() => ChildProcess.Start(new ProcessStartInfo("sort"), ChildProcessStreams.Input, ChildProcessStreams.Input));
    }

    [TestMethod]
    public async Task Start_ClearsEncodingsOnStreamsThatAreNotRedirected()
    {
        var start = new ProcessStartInfo("sort")
        {
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = ChildProcess.Start(start, ChildProcessStreams.Output, ChildProcessStreams.Input | ChildProcessStreams.Error);

        Assert.IsNull(start.StandardInputEncoding);
        Assert.IsNotNull(start.StandardOutputEncoding);
        Assert.IsNull(start.StandardErrorEncoding);
        Assert.AreEqual(string.Empty, await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(30)));
        Assert.AreEqual(0, await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30)));
    }

    [TestMethod]
    public async Task Dispose_IgnoresAnInputWhoseBaseStreamWasDisposedEarly()
    {
        var process = ChildProcess.Start(new ProcessStartInfo("sort"), ChildProcessStreams.All);
        await process.StandardInput.WriteAsync("line\n");
        process.StandardInput.BaseStream.Dispose();
        Assert.AreEqual("line", (await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(30))).Trim());
        Assert.AreEqual(0, await process.WaitForExitAsync(default).WithinAsync(TestTime.Seconds(30)));

        process.Dispose();
    }

    [TestMethod]
    public async Task ReadAllLines_GivesTheLinesOfBothOutputs()
    {
        using var process = ChildProcess.Start(Shell("echo written& echo failed 1>&2", "echo written; echo failed 1>&2"), ChildProcessStreams.Output | ChildProcessStreams.Error,
            ChildProcessStreams.Input);
        var lines = new List<(string Content, bool Error)>();

        await foreach (var line in process.ReadAllLinesAsync(TestContext.CancellationToken)) lines.Add((line.Content.Trim(), line.StandardError));

        CollectionAssert.AreEquivalent(new[] { ("written", false), ("failed", true) }, lines);
    }

    [TestMethod]
    public async Task Stop_LetsAProcessEndByItself_ThenEndsOneThatDoesNot()
    {
        using var ending = ChildProcess.Start(new ProcessStartInfo("sort"), ChildProcessStreams.All);
        ending.CloseInput();
        ending.CloseInput();
        Assert.IsTrue(await ending.StopAsync(TestTime.Seconds(30), TestTime.Seconds(30)));
        Assert.AreEqual(0, ending.ExitCode, "It ended by itself: it was not ended.");

        using var staying = ChildProcess.Start(Shell("ping -n 600 127.0.0.1", "sleep 600"), ChildProcessStreams.None, ChildProcessStreams.All);
        Assert.IsNull(staying.ExitCode);
        Assert.IsTrue(await staying.KillAsync(TestTime.Seconds(30)));
        Assert.IsTrue(staying.HasExited);
        Assert.AreNotEqual(0, staying.ExitCode);
        Assert.IsTrue(await staying.KillAsync(TimeSpan.Zero), "One that ended is left alone.");
    }

    [TestMethod]
    public async Task Stop_HonorsCallerCancellation()
    {
        using var staying = ChildProcess.Start(Shell("ping -n 600 127.0.0.1", "sleep 600"), ChildProcessStreams.None, ChildProcessStreams.All);
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)); // not a limit: the moment the caller stops
            await Assert.ThrowsAsync<OperationCanceledException>(() => staying.StopAsync(TestTime.Seconds(30), TestTime.Seconds(30), cancel.Token).WithinAsync(TestTime.Seconds(10)));
        }
        finally
        {
            Assert.IsTrue(await staying.KillAsync(TestTime.Seconds(30)));
        }
    }

    [TestMethod]
    public void Attach_TakesAProcessThatAlreadyRuns()
    {
        using var process = ChildProcess.Attach(Process.GetCurrentProcess());

        Assert.AreEqual(Environment.ProcessId, process.Id);
        Assert.IsFalse(process.HasExited);
        Assert.IsNull(process.ExitCode);
    }

    [TestMethod]
    public async Task HasExited_AndExitCode_HoldWhileAnotherThreadDisposesTheProcess()
    {
        // The reader of an agent asks how it ended while its owner disposes it. The process asked is this one, which
        // runs on: it has no exit code, before its disposal or after.
        for (var round = 0; round < 2000; round++)
        {
            var process = ChildProcess.Attach(Process.GetProcessById(Environment.ProcessId));
            _ = process.Process.SafeHandle; // Open, as the one of a process that was started.
            using var together = new Barrier(2);
            var state = Task.Run(() =>
            {
                together.SignalAndWait();
                for (var time = 0; time < 20; time++)
                {
                    _ = process.HasExited;
                    Assert.IsNull(process.ExitCode);
                }
            });
            together.SignalAndWait();
            process.Dispose();
            await state.WithinAsync(TestTime.Seconds(30));

            Assert.IsTrue(process.HasExited, "One that can no longer be asked has ended.");
            Assert.IsNull(process.ExitCode);
        }
    }

    public TestContext TestContext { get; set; } = null!;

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
}
