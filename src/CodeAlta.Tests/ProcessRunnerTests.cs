using System.Diagnostics;
using System.Text;
using CodeAlta.Core.Processes;
using static CodeAlta.Tests.ProcessTestSupport;

namespace CodeAlta.Tests;

/// <summary>Real commands of the system shell (<c>cmd</c> on Windows, <c>sh</c> elsewhere) and <c>sort</c>, which both have.</summary>
[TestClass]
public sealed class ProcessRunnerTests
{
    // Longer than the buffer of a pipe: a command that writes it waits until it is read.
    private const int Lines = 5000;
    private const string Line = "0123456789012345678901234567890123456789012345678";

    [TestMethod]
    public async Task Run_ReturnsTheExitCodeAndTheTextOfBothOutputs()
    {
        var result = await ProcessRunner.RunAsync(Shell("echo written& echo failed 1>&2& exit /b 3", "echo written; echo failed 1>&2; exit 3"), TestTime.Seconds(30), default);

        Assert.AreEqual(ProcessRunStatus.Exited, result.Status);
        Assert.AreEqual(3, result.ExitCode);
        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual("written", result.StandardOutput.Trim());
        Assert.AreEqual("failed", result.StandardError.Trim());
        Assert.IsNull(result.StartFailure);
    }

    [TestMethod]
    public async Task Run_StartsACommandWithoutAShellOrAWindow_AndWithNoHandleOfThisProcess()
    {
        // A host without a console (the desktop) must not get a console window for each command it runs.
        var start = Shell("echo written", "echo written");
        start.CreateNoWindow = false;

        Assert.IsTrue((await ProcessRunner.RunAsync(start, TestTime.Seconds(30), default)).Succeeded);

        Assert.IsFalse(start.UseShellExecute);
        Assert.IsTrue(start.CreateNoWindow);
        Assert.IsEmpty(start.InheritedHandles!);
        Assert.IsNull(start.StandardInputHandle, "The null device given as input is closed once the command has it.");
    }

    [TestMethod]
    public void Run_BlocksUntilTheCommandEnded()
    {
        var start = new ProcessStartInfo("sort");
        var result = ProcessRunner.Run(start, TestTime.Seconds(30), "second\nfirst\n");

        Assert.IsTrue(result.Succeeded, result.StandardError);
        Assert.IsNull(start.StandardInputHandle, "No disposed input handle is left on the start info.");
        CollectionAssert.AreEqual(new[] { "first", "second" }, result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [TestMethod]
    public void RunSync_EndsACommandWhoseTimeRanOut_WithWhatItStarted_AndKeepsWhatItWrote()
    {
        var start = Shell("echo before& ping -n 600 127.0.0.1", "echo before; sleep 600");
        var result = ProcessRunner.Run(start, TestTime.Seconds(2));

        Assert.AreEqual(ProcessRunStatus.TimedOut, result.Status);
        Assert.AreEqual(-1, result.ExitCode);
        Assert.IsNull(start.StandardInputHandle, "No disposed input handle is left on the start info.");
        StringAssert.StartsWith(result.StandardOutput, "before");
    }

    [TestMethod]
    public async Task Run_GivesACommandNothingToRead()
    {
        // `sort` reads its input to the end: with the input of this process it would wait for it.
        var start = new ProcessStartInfo("sort") { StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) };
        var result = await ProcessRunner.RunAsync(start, TestTime.Seconds(30), default);

        Assert.IsTrue(result.Succeeded, result.StandardError);
        Assert.AreEqual(string.Empty, result.StandardOutput);
    }

    [TestMethod]
    public async Task Run_RejectsANegativeOrOversizedTimeout()
    {
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => ProcessRunner.RunAsync(new ProcessStartInfo("sort"), TimeSpan.FromSeconds(-2), default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => ProcessRunner.RunAsync(Shell("ping -n 600 127.0.0.1", "sleep 600"), TimeSpan.FromDays(60), default));
    }

    [TestMethod]
    public async Task Run_StopsVerboseCommandWhenTheReaderFaults()
    {
        // A verbose child that would block on a full pipe if left running when the reader faults with no timeout.
        var command = Shell(
            $"for /L %i in (1,1,{Lines}) do @echo {Line}",
            $"i=0; while [ $i -lt {Lines} ]; do echo {Line}; i=$((i+1)); done");

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ProcessRunner.RunAsync<string>(
            command,
            Timeout.InfiniteTimeSpan,
            input: null,
            read: async (process, token) =>
            {
                _ = await process.StandardOutput.ReadLineAsync(token);
                throw new InvalidOperationException("reader failed");
            },
            default).WithinAsync(TestTime.Seconds(30)));

        Assert.AreEqual("reader failed", error.Message);
    }

    [TestMethod]
    public async Task Run_StopsAndWaitsForTheReaderWhenWritingInputThrows()
    {
        var readerCompleted = false;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ProcessRunner.RunAsync(
            Shell("ping -n 600 127.0.0.1", "sleep 600"),
            TestTime.Seconds(30),
            writeInput: static (_, _) => Task.FromException(new InvalidOperationException("input failed")),
            read: async (process, token) =>
            {
                try
                {
                    await process.Process.ReadAllTextAsync(token);
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    readerCompleted = true;
                }

                return string.Empty;
            },
            default).WithinAsync(TestTime.Seconds(30)));

        Assert.IsTrue(readerCompleted, "The reader must finish before the process and its streams are disposed.");
    }

    [TestMethod]
    public async Task Run_WritesTheInputAndClosesIt()
    {
        var result = await ProcessRunner.RunAsync(new ProcessStartInfo("sort"), TestTime.Seconds(30), "second\nfirst\n", default);

        Assert.IsTrue(result.Succeeded, result.StandardError);
        CollectionAssert.AreEqual(new[] { "first", "second" }, result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [TestMethod]
    public async Task Run_ReadsBothOutputsTogether()
    {
        // The error output is filled first: read after the output, the command would wait forever on it.
        var result = await ProcessRunner.RunAsync(
            Shell($"(for /L %i in (1,1,{Lines}) do @echo {Line} 1>&2) & (for /L %i in (1,1,{Lines}) do @echo {Line})",
                $"i=0; while [ $i -lt {Lines} ]; do echo {Line} 1>&2; i=$((i+1)); done; i=0; while [ $i -lt {Lines} ]; do echo {Line}; i=$((i+1)); done"),
            TestTime.Seconds(60), default);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(Lines, result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.AreEqual(Lines, result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [TestMethod]
    public async Task Run_GivesWhatTheReaderMakesOfTheOutputs()
    {
        var result = await ProcessRunner.RunAsync(Shell("echo written", "echo written"), TestTime.Seconds(30), input: null,
            static async (process, token) => (await process.Process.ReadAllBytesAsync(token)).StandardOutput.Length, default);

        Assert.IsTrue(result.Succeeded);
        Assert.IsGreaterThanOrEqualTo("written".Length + 1, result.Output);
    }

    [TestMethod]
    public async Task Run_SaysThatAProgramDidNotStart()
    {
        var result = await ProcessRunner.RunAsync(new ProcessStartInfo("codealta-no-such-program"), TestTime.Seconds(30), default);

        Assert.AreEqual(ProcessRunStatus.NotStarted, result.Status);
        Assert.AreEqual(-1, result.ExitCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.StartFailure));
        Assert.AreEqual(string.Empty, result.StandardOutput);
    }

    [TestMethod]
    public async Task Run_EndsACommandWhoseTimeRanOut_WithWhatItStarted_AndKeepsWhatItWrote()
    {
        // The program the shell starts holds the output of the shell: it is read to its end only once that program ended too.
        var run = ProcessRunner.RunAsync(Shell("echo before& ping -n 600 127.0.0.1", "echo before; sleep 600"), TestTime.Seconds(2), default);

        var result = await run.WithinAsync(TestTime.Seconds(30));

        Assert.AreEqual(ProcessRunStatus.TimedOut, result.Status);
        Assert.AreEqual(-1, result.ExitCode);
        StringAssert.StartsWith(result.StandardOutput, "before");
    }

    [TestMethod]
    public async Task Run_EndsACanceledCommandAndThrows()
    {
        using var cancel = new CancellationTokenSource();
        // The reader is called once the command started: the cancellation finds it running.
        var run = ProcessRunner.RunAsync(Shell("ping -n 600 127.0.0.1", "sleep 600"), Timeout.InfiniteTimeSpan, input: null, async (process, token) =>
        {
            cancel.Cancel();
            return await process.Process.ReadAllTextAsync(token);
        }, cancel.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WithinAsync(TestTime.Seconds(30)));
    }

    [TestMethod]
    [DoNotParallelize] // It counts the handles of the process, which every test running meanwhile changes.
    public async Task Run_LeavesNoHandleOpen()
    {
        // The status of each project runs git again and again for as long as the application runs: two pipes left
        // open by each command were tens of thousands of handles in a day.
        static Task<ProcessRunResult> Run() => ProcessRunner.RunAsync(Shell("echo written& echo failed 1>&2", "echo written; echo failed 1>&2"), TestTime.Seconds(30), default);
        await Run(); // What the first run loads stays open.

        const int runs = 40;
        var before = OpenHandles();
        for (var run = 0; run < runs; run++) Assert.IsTrue((await Run()).Succeeded);

        // A pipe that was read asynchronously and that nothing closed is never released, a collection included, so one
        // takes nothing away from a leak; the thread pool only moves the count by a few.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.IsLessThan(runs / 2, OpenHandles() - before, $"Handles left open by {runs} commands.");
    }
}
