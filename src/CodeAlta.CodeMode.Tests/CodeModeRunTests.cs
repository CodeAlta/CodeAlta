using System.Globalization;
using System.Text.Json;
using CodeAlta.CodeMode;

namespace CodeAlta.CodeMode.Tests;

[TestClass]
public sealed class CodeModeRunTests
{
    private static readonly CodeModeApi Api = new(
    [
        new CodeModeFunction("tools.echo"),
        new CodeModeFunction("tools.slow"),
        new CodeModeFunction("tools.fail"),
        new CodeModeFunction("tools.write") { Parallel = false },
        new CodeModeFunction("alta.session.list"),
    ]);

    private static async Task<CodeModeRunResult> RunAsync(string code, DelegateHandler? handler = null, CodeModeRunOptions? options = null, CancellationToken cancellationToken = default, ICodeModeRunObserver? observer = null)
    {
        var host = new CodeModeHost(Api, new CodeModeScriptCache());
        return await host.RunAsync(CodeModeSource.Prepare(code), handler ?? Handler(), options, observer, cancellationToken);
    }

    private static DelegateHandler Handler(int slowMilliseconds = 300) => new DelegateHandler()
        .On("tools.echo", args => args)
        .On("alta.session.list", _ => new Dictionary<string, object> { ["count"] = 2 })
        .On("tools.slow", async (_, cancellationToken) =>
        {
            await Task.Delay(slowMilliseconds, cancellationToken);
            return CodeModeCallResult.Text("slow");
        })
        .On("tools.fail", (_, _) => throw new InvalidOperationException("host bug"))
        .On("tools.write", async (call, cancellationToken) =>
        {
            await Task.Delay(50, cancellationToken);
            return CodeModeCallResult.Text(call.ArgumentsJson);
        });

    [TestMethod]
    public async Task ReturnedValue_IsTheResult()
    {
        var result = await RunAsync("const x = 20;\nreturn x + 22;");

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("42", result.ValueJson);
    }

    [TestMethod]
    public async Task AGuessedFunction_FailsWithWhatItsNamespaceHas()
    {
        var result = await RunAsync("""
            const errors = [];
            for (const call of [() => tools.read_file({ path: "a" }), () => mcp.tiny.echo({}), () => alta.sesion.list({})]) {
              try { await call(); } catch (e) { errors.push(`${e.name}: ${e.message}`); }
            }
            return { errors, mcp: typeof mcp, echo: await tools.echo({ text: "still works" }) };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        var errors = value.RootElement.GetProperty("errors").EnumerateArray().Select(static error => error.GetString()!).ToArray();
        StringAssert.StartsWith(errors[0], "TypeError: tools.read_file is not a function of this script. tools has: echo, slow, fail, write.");
        StringAssert.Contains(errors[1], "mcp.tiny.echo is not a function", "mcp exists even without an MCP tool");
        StringAssert.Contains(errors[1], "from the next exec");
        StringAssert.Contains(errors[2], "alta has: session");
        Assert.AreEqual("object", value.RootElement.GetProperty("mcp").GetString());
        Assert.AreEqual("still works", value.RootElement.GetProperty("echo").GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task ParallelAndPipeline_KeepTheOrder_AndTurnAFailureIntoNull()
    {
        var result = await RunAsync("""
            phase("Fan out");
            const fanned = await parallel([1, 2, 3, 4].map((n) => () => n === 3 ? tools.fail({}) : tools.echo({ n })), { limit: 2 });
            const piped = await pipeline([1, 2, 3], (n) => tools.echo({ n }), (r) => r.n === 2 ? Promise.reject(new Error("two")) : r.n * 10);
            return { fanned: fanned.map((r) => r && r.n), piped };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("""{"fanned":[1,2,null,4],"piped":[10,null,30]}""", result.ValueJson);
        Assert.AreEqual("## Fan out", result.Output[0].Text);
        Assert.IsTrue(result.Output.Any(static entry => entry.Kind == CodeModeOutputKind.Warning && entry.Text.StartsWith("parallel: item 2 failed", StringComparison.Ordinal)));
        Assert.IsTrue(result.Output.Any(static entry => entry.Kind == CodeModeOutputKind.Warning && entry.Text.Contains("item 1 failed at stage 2: two", StringComparison.Ordinal)));

        // The limit of parallel alone: the pipeline above has none, and its three calls overlap on a loaded machine.
        var limited = await RunAsync("""return await parallel([1, 2, 3, 4, 5, 6].map((n) => () => tools.slow({ n })), { limit: 2 });""");
        Assert.AreEqual(CodeModeRunStatus.Completed, limited.Status, limited.Error?.Message);
        Assert.IsLessThanOrEqualTo(2, limited.MaxCallsAtOnce, "the limit holds");
    }

    [TestMethod]
    public async Task FinalExpression_IsReturned()
    {
        var result = await RunAsync("const items = [1, 2, 3];\nitems.map(x => x * 2)");

        Assert.AreEqual("[2,4,6]", result.ValueJson);
    }

    [TestMethod]
    public async Task Calls_ReachTheHandler_AndResolveWithTheirValue()
    {
        var result = await RunAsync("""
            const a = await tools.echo({ path: "src/app.ts", n: 1 });
            const s = await alta.session.list();
            return { path: a.path, count: s.count };
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("""{"path":"src/app.ts","count":2}""", result.ValueJson);
        Assert.HasCount(2, result.Calls);
        Assert.AreEqual(new CodeModeSourceLocation(1, 17), result.Calls[0].Location);
    }

    // No call can finish until all have entered the handler, however long scheduling them takes.
    private static DelegateHandler WaitForCalls(int count)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allStarted = started.Task.WithinAsync(TestTime.Seconds(10));
        return new DelegateHandler().On("tools.slow", async (_, token) =>
        {
            if (Interlocked.Decrement(ref count) == 0) started.SetResult();
            await allStarted.WaitAsync(token);
            return CodeModeCallResult.Text("slow");
        });
    }

    [TestMethod]
    public async Task PromiseAll_RunsHostCallsAtOnce()
    {
        var result = await RunAsync("return await Promise.all([tools.slow(), tools.slow(), tools.slow()]);", WaitForCalls(3));

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("""["slow","slow","slow"]""", result.ValueJson);
        Assert.AreEqual(3, result.MaxCallsAtOnce);
    }

    [TestMethod]
    public async Task FunctionsThatAreNotParallel_RunOneAtATime()
    {
        var result = await RunAsync("return await Promise.all([1, 2, 3].map(i => tools.write({ i })));");

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual(1, result.MaxCallsAtOnce);
    }

    [TestMethod]
    public async Task AnAwaitLongerThanJintsDefaultPromiseTimeout_Succeeds()
    {
        // Jint 4.17 fails any await longer than 10 s unless the run lifts its promise timeout.
        var result = await RunAsync("return await tools.slow();", Handler(slowMilliseconds: 11_000));

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("\"slow\"", result.ValueJson);
    }

    [TestMethod]
    public async Task Calls_BelongToTheirStep_AcrossAwaitsAndParallelBranches()
    {
        var handler = Handler(slowMilliseconds: 50);
        var result = await RunAsync("""
            async function inner(n) { await tools.echo({ n }); await null; return tools.echo({ n: n + 10 }); }
            await Promise.all([
              step("a", async () => { await tools.echo({ n: 1 }); await inner(2); }),
              step("b", async () => { await tools.slow(); await tools.echo({ n: 4 }); }),
            ]);
            await tools.echo({ n: 99 });
            """, handler);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        string? StepOf(int n) => handler.Calls.Single(call => call.Path == "tools.echo" && JsonDocument.Parse(call.ArgumentsJson).RootElement.GetProperty("n").GetInt32() == n).StepId;
        Assert.AreEqual("a", StepOf(1));
        Assert.AreEqual("a", StepOf(2));
        Assert.AreEqual("a", StepOf(12));
        Assert.AreEqual("b", StepOf(4));
        Assert.IsNull(StepOf(99));
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, result.Steps.Select(step => step.StepId).ToArray());
        Assert.IsTrue(result.Steps.All(step => step.Succeeded));
    }

    [TestMethod]
    public async Task AnExceptionOfTheHost_IsAnErrorTheScriptCanCatch()
    {
        var result = await RunAsync("""
            try { await tools.fail(); } catch (e) { return `${e.name}: ${e.message}`; }
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("\"ToolError: host bug\"", result.ValueJson);
        Assert.AreEqual(CodeModeCallStatus.Failed, result.Calls.Single().Status);
    }

    [TestMethod]
    public async Task AFailedCall_GivesItsNameAndCode()
    {
        var handler = new DelegateHandler().On("tools.echo", (_, _) => Task.FromResult(CodeModeCallResult.Failure(new("AltaError", "no such session") { Code = "session.notFound" })));
        var result = await RunAsync("try { await tools.echo({}); } catch (e) { return [e.name, e.code, e instanceof Error]; }", handler);

        Assert.AreEqual("""["AltaError","session.notFound",true]""", result.ValueJson);
    }

    [TestMethod]
    public async Task TheBridge_CannotBePatched()
    {
        var result = await RunAsync("""
            const failures = [];
            try { tools = null; } catch (e) { failures.push(e.name); }
            try { tools.echo = null; } catch (e) { failures.push(e.name); }
            try { console.log = null; } catch (e) { failures.push(e.name); }
            return [failures, typeof __host];
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("""[["TypeError","TypeError","TypeError"],"undefined"]""", result.ValueJson);
    }

    [TestMethod]
    public async Task TheEngine_ReachesNeitherNetNorFilesNorNetwork()
    {
        var result = await RunAsync("""
            let required;
            try { required = require("fs"); } catch (e) { required = e.name; }
            return [typeof fetch, required, typeof setTimeout, typeof process, typeof System, typeof importNamespace];
            """);

        // require exists only to fail with what a script uses instead.
        Assert.AreEqual("""["undefined","TypeError","undefined","undefined","undefined","undefined"]""", result.ValueJson);
    }

    [TestMethod]
    public async Task StringCompilation_IsOff()
    {
        var result = await RunAsync("""
            const out = [];
            try { eval("1 + 1"); out.push("eval ran"); } catch (e) { out.push(e.name); }
            try { new Function("return 1")(); out.push("Function ran"); } catch (e) { out.push(e.name); }
            return out;
            """);

        CollectionAssert.DoesNotContain(JsonSerializer.Deserialize(result.ValueJson!, TestJsonContext.Default.JsonElement).EnumerateArray().Select(e => e.GetString()).ToArray(), "eval ran");
    }

    [TestMethod]
    public async Task DeepRecursion_EndsTheRun_NotTheProcess()
    {
        var options = new CodeModeRunOptions { Limits = CodeModeLimits.Default with { MaxRecursionDepth = 10_000_000 } };
        var result = await RunAsync("function f(n) { return f(n + 1) + 1; }\nreturn f(0);", options: options);

        Assert.AreEqual(CodeModeRunStatus.Failed, result.Status);
        Assert.AreEqual(CodeModeErrorKind.Recursion, result.Error!.Kind, result.Error.Message);
    }

    [TestMethod]
    public async Task RecursionLimit_EndsTheRun()
    {
        var result = await RunAsync("function f(n) { return f(n + 1); }\nreturn f(0);");

        Assert.AreEqual(CodeModeErrorKind.Recursion, result.Error?.Kind);
    }

    [TestMethod]
    public async Task ABusyLoop_EndsWithTheCpuLimit_ButAwaitedTimeDoesNotCount()
    {
        // Each await is longer than the limit, and the work between them takes a few milliseconds: a loaded machine (the
        // limit is elapsed time) has room before it, where a loop of 200,000 iterations once failed under the 300 ms of before.
        var limits = CodeModeLimits.Default with { CpuTimePerSlice = TimeSpan.FromSeconds(1) };
        var busy = await RunAsync("for (;;) {}", options: new() { Limits = limits });
        var waiting = await RunAsync("await tools.slow(); return 1;", Handler(slowMilliseconds: 1200), new() { Limits = limits });

        Assert.AreEqual(CodeModeErrorKind.CpuTime, busy.Error?.Kind);
        Assert.AreEqual(CodeModeRunStatus.Completed, waiting.Status, waiting.Error?.Message);

        // Work right after a long await is a new slice: the wait never counts, whatever statement the clock is read at.
        var resumed = await RunAsync("await tools.slow(); let s = 0; for (let i = 0; i < 20000; i++) s += i % 7; await tools.slow(); return s;",
            Handler(slowMilliseconds: 1200), new() { Limits = limits });
        Assert.AreEqual(CodeModeRunStatus.Completed, resumed.Status, resumed.Error?.Message);
    }

    [TestMethod]
    public async Task StatementAndMemoryLimits_EndTheRun()
    {
        var statements = await RunAsync("let i = 0; for (;;) { i++; }", options: new() { Limits = CodeModeLimits.Default with { MaxStatements = 1_000 } });
        var memory = await RunAsync("const a = []; for (;;) a.push({ x: 'abc' + a.length });", options: new() { Limits = CodeModeLimits.Default with { MemoryBytes = 5_000_000 } });

        Assert.AreEqual(CodeModeErrorKind.Statements, statements.Error?.Kind);
        Assert.AreEqual(CodeModeErrorKind.Memory, memory.Error?.Kind);
    }

    [TestMethod]
    public async Task WhatOtherCodeAllocatesWhileTheScriptAwaits_IsNotTheScripts()
    {
        // The script resumes after an await on a thread of the pool, which ran other code meanwhile: here calls that
        // allocate, as the sessions a script awaits do. A thread's allocation counter counts that code too.
        var limits = CodeModeLimits.Default with { MemoryBytes = 2_000_000 };
        var handler = Handler().On("tools.slow", (_, _) =>
        {
            for (var allocated = 0L; allocated < 3 * limits.MemoryBytes; allocated += 64 * 1024)
            {
                GC.KeepAlive(new byte[64 * 1024]);
            }

            return Task.FromResult(CodeModeCallResult.Text("settled"));
        });

        // The thread the script resumes on is the pool's choice: many awaits make it meet the thread it last started on.
        var result = await RunAsync("let s = 0; for (let n = 0; n < 300; n++) { await tools.slow(); s += n; } return s;", handler, new() { Limits = limits });

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual("44850", result.ValueJson);
    }

    [TestMethod]
    public async Task TheMemoryLimit_CountsEachSliceAlone()
    {
        // Each slice allocates less than the limit, all of them together much more.
        var limits = CodeModeLimits.Default with { MemoryBytes = 16_000_000 };
        var slices = await RunAsync("""
            let kept = 0;
            for (let n = 0; n < 12; n++) {
              await tools.echo({ n });
              const a = [];
              for (let i = 0; i < 10000; i++) a.push({ x: 'abc' + i });
              kept += a.length;
            }
            return kept;
            """, options: new() { Limits = limits });
        var greedy = await RunAsync("await tools.echo({}); const a = []; for (;;) a.push({ x: 'abc' + a.length });", options: new() { Limits = limits });

        Assert.AreEqual(CodeModeRunStatus.Completed, slices.Status, slices.Error?.Message);
        Assert.AreEqual("120000", slices.ValueJson);
        Assert.AreEqual(CodeModeErrorKind.Memory, greedy.Error?.Kind, "A slice after an await still has its limit.");
    }

    [TestMethod]
    public async Task ASlowRegularExpression_EndsWithItsOwnMessage()
    {
        var result = await RunAsync("return /(a+)+$/.test('a'.repeat(40) + '!');", options: new() { Limits = CodeModeLimits.Default with { RegexTimeout = TimeSpan.FromMilliseconds(100) } });

        Assert.AreEqual(CodeModeErrorKind.Regex, result.Error?.Kind, result.Error?.Message);
    }

    [TestMethod]
    public async Task AScriptWaitingOnNothing_FailsAsStalled()
    {
        var result = await RunAsync("await new Promise(() => {});\nreturn 1;").WithinAsync(TestTime.Seconds(5));

        Assert.AreEqual(CodeModeErrorKind.Stalled, result.Error?.Kind);
    }

    [TestMethod]
    public async Task CallsNotAwaited_AreCancelledAndListed()
    {
        var result = await RunAsync("tools.slow();\nreturn 'done';", Handler(slowMilliseconds: 10_000));
        var text = CodeModeResultFormatter.Format(result);

        Assert.AreEqual("\"done\"", result.ValueJson);
        Assert.AreEqual(CodeModeCallStatus.Cancelled, result.Calls.Single().Status);
        StringAssert.Contains(text, "Not awaited, cancelled when the script ended: tools.slow ⊘");
    }

    [TestMethod]
    public async Task Cancellation_StopsTheRunAndItsCalls()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler().On("tools.slow", async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return CodeModeCallResult.Text("slow");
        });
        var run = RunAsync("return await tools.slow();", handler, cancellationToken: cancellation.Token);
        try { await started.Task.WithinAsync(TestTime.Seconds(10)); }
        finally { cancellation.Cancel(); }
        var result = await run.WithinAsync(TestTime.Seconds(10));

        Assert.AreEqual(CodeModeRunStatus.Cancelled, result.Status);
        Assert.AreEqual(CodeModeCallStatus.Cancelled, result.Calls.Single().Status);
    }

    [TestMethod]
    public async Task TheWallTime_EndsTheRun()
    {
        var result = await RunAsync("return await tools.slow();", Handler(slowMilliseconds: 30_000), new() { Limits = CodeModeLimits.Default with { Timeout = TimeSpan.FromMilliseconds(300) } });

        Assert.AreEqual(CodeModeErrorKind.Timeout, result.Error?.Kind);
    }

    [TestMethod]
    public async Task ARun_HasNoLimitOfTimeOrOfCalls_UnlessItIsGivenOne()
    {
        // Research over many topics or several days: neither a wall time nor a count of calls cuts it (they were 1 hour and
        // 5,000 calls); what is left protects the process, a slice at a time.
        Assert.AreEqual(Timeout.InfiniteTimeSpan, CodeModeLimits.Default.Timeout);
        Assert.AreEqual(int.MaxValue, CodeModeLimits.Default.MaxCalls);
        Assert.IsGreaterThanOrEqualTo(16, CodeModeLimits.Default.MaxCallsInFlight, "sessions at work hold a slot each: the other calls keep room beside them");

        var result = await RunAsync("""
            let total = 0;
            for (let i = 0; i < 6000; i++) total += (await tools.echo({ i })).i;
            return total;
            """);

        Assert.IsNull(result.Error, result.Error?.Message);
        Assert.AreEqual("17997000", result.ValueJson);
    }

    [TestMethod]
    public async Task CallsBeyondTheLimit_AreRefused()
    {
        var result = await RunAsync("""
            let refused = 0;
            for (let i = 0; i < 5; i++) { try { await tools.echo({ i }); } catch (e) { if (e.code === "codemode.callLimit") refused++; } }
            return refused;
            """, options: new() { Limits = CodeModeLimits.Default with { MaxCalls = 3 } });

        Assert.AreEqual("2", result.ValueJson);
        Assert.AreEqual(2, result.Calls.Count(call => call.Status == CodeModeCallStatus.Refused));
    }

    [TestMethod]
    public async Task Output_IsKeptInOrder_AndBounded()
    {
        var observer = new RecordingObserver();
        var result = await RunAsync("""
            console.log("a", { b: 1 });
            text("for the model");
            console.warn("careful");
            for (let i = 0; i < 100; i++) log("x".repeat(100));
            """, options: new() { Limits = CodeModeLimits.Default with { MaxLogCharacters = 1_000 } }, observer: observer);

        Assert.AreEqual("a {\"b\":1}", result.Output[0].Text);
        Assert.AreEqual(CodeModeOutputKind.Text, result.Output[1].Kind);
        Assert.AreEqual(CodeModeOutputKind.Warning, result.Output[2].Kind);
        Assert.IsGreaterThan(0, result.DroppedOutputCharacters);
        Assert.IsTrue(observer.Events.Contains("output for the model"));
    }

    [TestMethod]
    public async Task Image_RecordsAPictureForTheResult_FromTheWorkingFolder()
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "codemode-images"));
        var full = Path.Combine(folder, "full.png");
        var result = await RunAsync($$"""
            image("out/chart.png", { title: "Chart" });
            await step("map", async () => image({{JsonSerializer.Serialize(full)}}));
            return "done";
            """, options: new() { WorkingDirectory = folder });

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        Assert.AreEqual(new CodeModeImage(Path.Combine(folder, "out", "chart.png"), "Chart", null), result.Images[0]);
        Assert.AreEqual(new CodeModeImage(full, null, "map"), result.Images[1]);
        Assert.HasCount(2, result.Images);
    }

    [TestMethod]
    public async Task Present_ShowsPartsInTheirOrder_WithTheirStep_AsTheyCome()
    {
        var observer = new RecordingObserver();
        var result = await RunAsync("""
            present("## Started");
            await step("scan", async () => { present("- found **2**"); await tools.echo({}); });
            present("");
            return { files: 2 };
            """, observer: observer);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        CollectionAssert.AreEqual(new[] { new CodeModePresentation("## Started", null), new CodeModePresentation("- found **2**", "scan") }, result.Presented.ToArray());
        CollectionAssert.AreEqual(new[] { "present ## Started", "step scan", "present - found **2**", "call tools.echo" },
            observer.Events.Where(static e => e.StartsWith("present", StringComparison.Ordinal) || e.StartsWith("step", StringComparison.Ordinal) || e.StartsWith("call", StringComparison.Ordinal)).ToArray());
        Assert.AreEqual("""{"files":2}""", result.ValueJson, "the value stays the model's");
    }

    [TestMethod]
    public async Task Present_WithoutAText_IsATypeError()
    {
        var result = await RunAsync("""
            const errors = [];
            for (const call of [() => present(), () => present(42), () => present({ markdown: "x" })]) {
              try { call(); } catch (e) { errors.push(`${e.name}: ${e.message}`); }
            }
            return errors;
            """);

        using var errors = JsonDocument.Parse(result.ValueJson!);
        Assert.AreEqual(3, errors.RootElement.GetArrayLength());
        foreach (var error in errors.RootElement.EnumerateArray())
        {
            StringAssert.StartsWith(error.GetString(), "TypeError: present(markdown):");
        }

        Assert.IsEmpty(result.Presented);
    }

    [TestMethod]
    public async Task Present_BeyondItsLimits_KeepsTheStart_AndWarns()
    {
        // The warnings go to the model: their numbers do not take the culture of the computer.
        var previousCulture = CultureInfo.CurrentCulture;
        CodeModeRunResult result;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-AT");
            result = await RunAsync($$"""
                present("x".repeat({{CodeModePresentation.MaxCharacters + 10}}));
                for (let i = 0; i < {{CodeModePresentation.MaxPerRun + 2}}; i++) present(`part ${i}`);
                """);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }

        Assert.HasCount(CodeModePresentation.MaxPerRun, result.Presented);
        Assert.AreEqual(CodeModePresentation.MaxCharacters, result.Presented[0].Markdown.Length);
        var warnings = result.Output.Where(static entry => entry.Kind == CodeModeOutputKind.Warning).Select(static entry => entry.Text).ToArray();
        Assert.HasCount(4, warnings);
        Assert.AreEqual("present: a part has 32,000 characters at most; 10 were left out.", warnings[0]);
        StringAssert.StartsWith(warnings[1], "present: the part is not shown: a run presents 64 parts");
    }

    [TestMethod]
    public async Task Present_InAScriptWorkflowRuns_IsAPartOfTheRunThatStartedIt()
    {
        var observer = new RecordingObserver();
        var nested = CodeModeSource.Prepare("""present("from the library"); return 1;""", "lib.js");
        var result = await RunAsync("""
            present("before");
            const value = await workflow("lib", {});
            present("after");
            return value;
            """, options: new() { ResolveScript = (_, _) => ValueTask.FromResult(nested) }, observer: observer);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        CollectionAssert.AreEqual(new[] { "before", "from the library", "after" }, result.Presented.Select(static part => part.Markdown).ToArray());
        Assert.AreEqual(3, observer.Events.Count(static e => e.StartsWith("present ", StringComparison.Ordinal)), "each part is seen once");
    }

    [TestMethod]
    public async Task Image_WithoutAPathString_IsATypeError()
    {
        var result = await RunAsync("""
            const errors = [];
            for (const call of [() => image(), () => image(42), () => image("a.png", "title")]) {
              try { call(); } catch (e) { errors.push(`${e.name}: ${e.message}`); }
            }
            return errors;
            """);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var errors = JsonDocument.Parse(result.ValueJson!);
        Assert.AreEqual(3, errors.RootElement.GetArrayLength());
        foreach (var error in errors.RootElement.EnumerateArray())
        {
            StringAssert.StartsWith(error.GetString(), "TypeError: image(path, { title }):");
        }

        Assert.IsEmpty(result.Images);
    }

    [TestMethod]
    public async Task Image_BeyondTheMostOfARun_IsAWarning()
    {
        var result = await RunAsync("""
            for (let i = 0; i < 10; i++) image(`/pictures/${i}.png`);
            """);

        Assert.HasCount(CodeModeImage.MaxPerRun, result.Images);
        Assert.AreEqual("/pictures/7.png", result.Images[^1].Path);
        var warnings = result.Output.Where(static entry => entry.Kind == CodeModeOutputKind.Warning).ToArray();
        Assert.HasCount(2, warnings);
        Assert.AreEqual("image: /pictures/8.png is not attached: a result has 8 pictures at most.", warnings[0].Text);
    }

    [TestMethod]
    public async Task ArgsClockAndRandom_ComeFromTheRun()
    {
        var options = new CodeModeRunOptions
        {
            ArgumentsJson = """{"pr":231}""",
            Clock = () => new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero),
            Random = () => 0.25,
        };
        var result = await RunAsync("return [args.pr, new Date().toISOString(), Date.now(), Math.random()];", options: options);

        Assert.AreEqual("""[231,"2026-10-26T12:00:00.000Z",1793016000000,0.25]""", result.ValueJson);
    }

    [TestMethod]
    public async Task ARuntimeError_PointsAtItsLine()
    {
        var result = await RunAsync("const x = {};\nconst y = 1;\nreturn x.a.b;");
        var text = CodeModeResultFormatter.Format(result);

        Assert.AreEqual(CodeModeErrorKind.Script, result.Error?.Kind);
        Assert.AreEqual("TypeError", result.Error!.Name);
        Assert.AreEqual(3, result.Error.Location?.Line);
        StringAssert.StartsWith(text, "Script failed at line 3:");
        StringAssert.Contains(text, "   3 | return x.a.b;");
    }

    [TestMethod]
    public async Task AnErrorOnTheFirstLine_HasTheColumnOfTheSource()
    {
        var result = await RunAsync("null.f();");

        Assert.AreEqual(1, result.Error?.Location?.Line);
        Assert.IsLessThanOrEqualTo("null.f();".Length, result.Error!.Location!.Value.Column);
    }

    [TestMethod]
    public async Task AFailure_ListsTheCallsAlreadyMade()
    {
        var result = await RunAsync("await tools.echo({});\nawait tools.echo({});\nthrow new Error('stop');");
        var text = CodeModeResultFormatter.Format(result);

        StringAssert.Contains(text, "Error: stop");
        StringAssert.Contains(text, "Calls made before the failure (not undone): tools.echo ✓ ×2");
    }

    [TestMethod]
    public async Task Workflow_RunsAnotherScriptWithItsArguments_AndGivesItsValueOrItsError()
    {
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["double.js"] = "log('doubling');\nreturn { n: args.n * 2, echoed: (await tools.echo({ v: 1 })).v };",
            ["broken.js"] = "const x = {};\nreturn x.a.b;",
        };
        var options = new CodeModeRunOptions
        {
            ResolveScript = (reference, _) => scripts.TryGetValue(reference.ScriptPath ?? string.Empty, out var code)
                ? ValueTask.FromResult(CodeModeSource.Prepare(code, reference.ScriptPath!))
                : throw new FileNotFoundException($"No script {reference.ScriptPath}."),
        };

        var result = await RunAsync("""
            const doubled = await workflow({ scriptPath: "double.js" }, { n: 21 });
            let failure = null, missing = null;
            try { await workflow({ scriptPath: "broken.js" }); } catch (e) { failure = e.message; }
            try { await workflow({ scriptPath: "nope.js" }); } catch (e) { missing = e.code; }
            return { doubled, failure, missing };
            """, options: options);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        Assert.AreEqual(42, value.RootElement.GetProperty("doubled").GetProperty("n").GetInt32());
        Assert.AreEqual(1, value.RootElement.GetProperty("doubled").GetProperty("echoed").GetInt32());
        StringAssert.StartsWith(value.RootElement.GetProperty("failure").GetString(), "broken.js (line 2):");
        Assert.AreEqual("codemode.workflowNotFound", value.RootElement.GetProperty("missing").GetString());
        Assert.IsTrue(result.Output.Any(static entry => entry.Text == "doubling"), "the output of the nested script joins the run's");
    }

    [TestMethod]
    public async Task Require_FailsWithWhatAScriptUsesInstead()
    {
        var result = await RunAsync("const fs = require('fs');\nreturn fs.readFileSync('a.txt', 'utf8');");

        Assert.AreEqual(CodeModeRunStatus.Failed, result.Status);
        StringAssert.Contains(result.Error!.Message, "require(\"fs\") is not available: scripts are not Node.js");
        StringAssert.Contains(result.Error.Message, "tools.read_file");
    }

    [TestMethod]
    public async Task Workflow_TakesTheArgumentsModelsPutInTheFirstObject_ButNotTwice()
    {
        var options = new CodeModeRunOptions
        {
            ResolveScript = (reference, _) => ValueTask.FromResult(CodeModeSource.Prepare("return args.n * 2;", reference.ScriptPath!)),
        };

        var result = await RunAsync("""
            const inside = await workflow({ scriptPath: "double.js", args: { n: 21 } });
            let twice = null;
            try { await workflow({ scriptPath: "double.js", args: { n: 1 } }, { n: 2 }); } catch (e) { twice = e.message; }
            return { inside, twice };
            """, options: options);

        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var value = JsonDocument.Parse(result.ValueJson!);
        Assert.AreEqual(42, value.RootElement.GetProperty("inside").GetInt32());
        StringAssert.Contains(value.RootElement.GetProperty("twice").GetString(), "give the arguments once");
    }

    [TestMethod]
    public async Task Workflow_IsBoundedInDepth_AndAbsentWithoutAResolver()
    {
        var options = new CodeModeRunOptions
        {
            MaxWorkflowDepth = 2,
            ResolveScript = (_, _) => ValueTask.FromResult(CodeModeSource.Prepare("return await workflow({ scriptPath: 'self.js' });", "self.js")),
        };

        var deep = await RunAsync("return await workflow({ scriptPath: 'self.js' });", options: options);
        var absent = await RunAsync("try { await workflow({ scriptPath: 'x.js' }); } catch (e) { return e.message; }");

        Assert.AreEqual(CodeModeRunStatus.Failed, deep.Status);
        StringAssert.Contains(deep.Error!.Message, "2 levels deep at most");
        StringAssert.Contains(absent.ValueJson, "not available");
    }

    [TestMethod]
    public async Task RunsOfManySessions_RunAtTheSameTime()
    {
        var cache = new CodeModeScriptCache();
        const int sessions = 40;
        var handler = WaitForCalls(sessions);
        var runs = Enumerable.Range(0, sessions).Select(i =>
            new CodeModeHost(Api, cache).RunAsync(CodeModeSource.Prepare($"await tools.slow();\nreturn {i};"), handler));
        var results = await Task.WhenAll(runs);

        foreach (var result in results) Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
    }
}
