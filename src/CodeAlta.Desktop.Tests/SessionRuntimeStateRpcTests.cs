using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

// Literal transport inputs only; runtime state transitions are tested against the isolated actual runtime.
[TestClass]
public sealed class SessionRuntimeStateRpcTests
{
    private const string Epoch = "00000000-0000-0000-0000-000000000001";

    [TestMethod]
    public async Task BackgroundTasksAreListedWithinTheWire_AndWhatDoesNotFitIsLeftOutOrCut()
    {
        var started = DateTimeOffset.Parse("2026-01-01T12:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture);
        var longCall = "toolu_" + new string('x', 400);
        var entry = new SessionRuntimeCurrentEntry(1, false, false, null, false, "fake", "fake", null, null, null, null)
        {
            BackgroundTasks =
            [
                new("b1", "command", "Run   the\ntests", "toolu_1", started, null),
                // What the provider says of itself is cut; a tool call is named as the timeline names it.
                new("b2", new string('k', 40), new string('d', 300), longCall, started, null),
                new("b3", "agent", null, null, null, CodeAlta.Agent.AgentBackgroundTaskOutcome.Failed),
                new("b4", "command", "  ", "toolu_4", null, CodeAlta.Agent.AgentBackgroundTaskOutcome.Stopped),
                // An identity that does not fit the wire leaves its task out, and only it.
                new(new string('i', 65), "command", "Too long an identity", null, started, null),
                new(" padded", "command", null, null, started, null),
                new("b5", "", null, null, started, null),
            ],
        };
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);

        var value = await service.CurrentAsync(new(Epoch, "session"), default);

        Assert.AreEqual("ok", value.Status);
        var tasks = value.Entry!.BackgroundTasks;
        CollectionAssert.AreEqual(new[] { "b1", "b2", "b3", "b4" }, tasks.Select(static task => task.TaskId).ToArray());
        Assert.AreEqual(("command", "Run the tests", "toolu_1", "running"), (tasks[0].Kind, tasks[0].Description, tasks[0].ToolCallId, tasks[0].State));
        StringAssert.EndsWith(tasks[0].StartedAt!, "+02:00");
        Assert.AreEqual(32, tasks[1].Kind.Length);
        Assert.AreEqual(160, tasks[1].Description!.Length);
        StringAssert.EndsWith(tasks[1].Description!, "…");
        Assert.AreEqual(CodeAlta.Orchestration.Runtime.RuntimeDisplayProjection.CompactIdentifier(longCall), tasks[1].ToolCallId);
        Assert.AreNotEqual(longCall, tasks[1].ToolCallId);
        Assert.AreEqual(("agent", null, null, null, "failed"), (tasks[2].Kind, tasks[2].Description, tasks[2].ToolCallId, tasks[2].StartedAt, tasks[2].State));
        Assert.AreEqual((null, "toolu_4", "stopped"), (tasks[3].Description, tasks[3].ToolCallId, tasks[3].State));
        Assert.IsTrue(tasks.All(static task => !task.IsJob && task.ExitCode is null && task.EndedAt is null), "A task of a provider is not a job.");

        // A background job of the host says what it is, and how its command ended: one that succeeded is still listed.
        var ended = started.AddMinutes(3);
        state = state with
        {
            Entry = entry with
            {
                BackgroundTasks =
                [
                    new("job-1a2b3c4d", "command", "CI of the pull request", null, started, null) { IsJob = true },
                    new("job-5e6f7a8b", "command", "dotnet test", null, started, CodeAlta.Agent.AgentBackgroundTaskOutcome.Completed) { IsJob = true, ExitCode = 0, EndedAt = ended },
                    new("job-9c0d1e2f", "command", "npm run build", null, started, CodeAlta.Agent.AgentBackgroundTaskOutcome.Failed) { IsJob = true, ExitCode = 2, EndedAt = ended },
                ],
            },
        };
        var jobs = (await service.CurrentAsync(new(Epoch, "session"), default)).Entry!.BackgroundTasks;
        Assert.AreEqual(("job-1a2b3c4d", "running", true, null, null), (jobs[0].TaskId, jobs[0].State, jobs[0].IsJob, jobs[0].ExitCode, jobs[0].EndedAt));
        Assert.AreEqual(("completed", true, 0), (jobs[1].State, jobs[1].IsJob, jobs[1].ExitCode));
        StringAssert.EndsWith(jobs[1].EndedAt!, "+02:00");
        Assert.AreEqual(("failed", 2), (jobs[2].State, jobs[2].ExitCode));

        // No more tasks than the page shows, however many the provider lists: the answer stays within the wire.
        state = state with { Entry = entry with { BackgroundTasks = [.. Enumerable.Range(0, 40).Select(index => new SessionRuntimeBackgroundTask($"t{index}", "command", new string('\u00e9', 300), "toolu_" + index, started, null))] } };
        var many = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual("ok", many.Status);
        Assert.HasCount(24, many.Entry!.BackgroundTasks);
        Assert.IsTrue(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(many, DesktopJsonContext.Default.SessionRuntimeStateResponse).Length < 32 * 1024);
        // An attachment whose provider has no such tasks lists none.
        state = state with { Entry = entry with { BackgroundTasks = [] } };
        Assert.IsEmpty((await service.CurrentAsync(new(Epoch, "session"), default)).Entry!.BackgroundTasks);
    }

    [TestMethod]
    public async Task BackgroundTasksIncludeAllProviderTasksAndHostJobsWhileATurnRuns()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, "run", false, "fake", "fake", null, null, null, null)
        {
            BackgroundTasks =
            [
                .. Enumerable.Range(0, 16).Select(index => new SessionRuntimeBackgroundTask($"provider-{index}", "command", null, null, null, null)),
                .. Enumerable.Range(0, 8).Select(index => new SessionRuntimeBackgroundTask($"job-{index}", "command", null, null, null, null) { IsJob = true }),
            ],
        };
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);

        var response = await service.CurrentAsync(new(Epoch, "session"), default);

        Assert.AreEqual("ok", response.Status);
        Assert.AreEqual("run", response.Entry!.ActiveRunId);
        Assert.HasCount(24, response.Entry.BackgroundTasks);
        Assert.HasCount(8, response.Entry.BackgroundTasks.Where(static task => task.IsJob));
        Assert.IsTrue(response.Entry.BackgroundTasks.All(static task => task.State == "running"));
        CollectionAssert.AreEqual(entry.BackgroundTasks.Select(static task => task.TaskId).ToArray(), response.Entry.BackgroundTasks.Select(static task => task.TaskId).ToArray());
    }

    [TestMethod]
    public async Task PromptSuggestionIsSentAsItIsOrNotAtAll()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, null, false, "fake", "fake", null, null, null, null);
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);
        Assert.IsNull((await service.CurrentAsync(new(Epoch, "session"), default)).Entry!.PromptSuggestion);

        state = state with { Entry = entry with { PromptSuggestion = "go ahead with rope" } };
        Assert.AreEqual("go ahead with rope", (await service.CurrentAsync(new(Epoch, "session"), default)).Entry!.PromptSuggestion);

        // One that does not fit the wire is left out, never cut: the rest of the state is still read.
        foreach (var unfit in new[] { "", new string('x', 257), "half \ud83d" })
        {
            state = state with { Entry = entry with { PromptSuggestion = unfit } };
            var value = await service.CurrentAsync(new(Epoch, "session"), default);
            Assert.AreEqual("ok", value.Status);
            Assert.IsNull(value.Entry!.PromptSuggestion);
        }
    }

    [TestMethod]
    public async Task PromptSuggestionNamesItsRun_AndOneOfASessionWithoutEntryIsSentToo()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, null, false, "fake", "fake", null, null, null, null)
            { PromptSuggestion = "commit it", PromptSuggestionRunId = "run-1" };
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);
        var attached = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual(("commit it", "run-1"), (attached.Entry!.PromptSuggestion, attached.Entry.PromptSuggestionRunId));
        Assert.IsNull(attached.PromptSuggestion, "An attached session says it in its entry.");

        // A run that is no identity is left out; the suggestion is still sent.
        state = state with { Entry = entry with { PromptSuggestionRunId = " padded" } };
        var unnamed = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual(("commit it", null), (unnamed.Entry!.PromptSuggestion, unnamed.Entry.PromptSuggestionRunId));

        // A session without an entry sends the suggestion its journal keeps, checked as the one of an entry.
        state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, null) { PromptSuggestion = "commit it", PromptSuggestionRunId = "run-1" };
        var detached = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual("ok", detached.Status);
        Assert.IsNull(detached.Entry);
        Assert.AreEqual(("commit it", "run-1"), (detached.PromptSuggestion, detached.PromptSuggestionRunId));
        foreach (var unfit in new[] { "", new string('x', 257), "half \ud83d" })
        {
            state = state with { PromptSuggestion = unfit };
            var value = await service.CurrentAsync(new(Epoch, "session"), default);
            Assert.AreEqual("ok", value.Status);
            Assert.AreEqual((null, null), (value.PromptSuggestion, value.PromptSuggestionRunId));
        }

        state = state with { PromptSuggestion = null, PromptSuggestionRunId = null };
        Assert.DoesNotContain("promptSuggestion", JsonSerializer.Serialize(await service.CurrentAsync(new(Epoch, "session"), default),
            DesktopJsonContext.Default.SessionRuntimeStateResponse), "Nothing is written of a suggestion there is not.");
    }

    [TestMethod]
    public async Task ReportedFastModeIsSentOnceAResponseSaidIt()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, null, false, "fake", "fake", null, null, null, null);
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);
        var none = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.IsNull(none.Entry!.ReportedFastMode);
        Assert.DoesNotContain("reportedFastMode", JsonSerializer.Serialize(none, DesktopJsonContext.Default.SessionRuntimeStateResponse));

        foreach (var reported in new[] { true, false })
        {
            state = state with { Entry = entry with { ReportedFastMode = reported } };
            Assert.AreEqual(reported, (await service.CurrentAsync(new(Epoch, "session"), default)).Entry!.ReportedFastMode);
        }
    }

    [TestMethod]
    public async Task ActivityProjectionPreservesOffsetAndExactCountsAndRejectsInvalidTime()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, null, false, "fake", "fake", null, null, null, null)
        { Activity = new(DateTimeOffset.Parse("2026-01-01T12:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture), long.MaxValue, 2) };
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(state), Epoch);
        var value = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual("9223372036854775807", value.Entry!.Activity!.AdmittedEvents);
        Assert.AreEqual("2", value.Entry.Activity.OmittedEvents);
        StringAssert.EndsWith(value.Entry.Activity.Timestamp!, "+02:00");
        Assert.AreEqual("admitted_agent_event", value.Entry.Activity.Source);
        state = state with { Entry = entry with { Activity = new(DateTimeOffset.MinValue, 1, 0) } };
        Assert.AreEqual("wire_limit", (await service.CurrentAsync(new(Epoch, "session"), default)).Status);
        foreach (var invalid in new[] { new SessionRuntimeActivity(null, 1, 0), new(null, -1, 0), new(null, 0, -1), new(entry.Activity.Timestamp, 0, 0) })
        {
            state = state with { Entry = entry with { Activity = invalid } };
            Assert.AreEqual("wire_limit", (await service.CurrentAsync(new(Epoch, "session"), default)).Status);
        }
    }

    [TestMethod]
    public async Task ScopedObservationBindsIdentityScopeAndEpochWithBoundedProjection()
    {
        var count = 0;
        var state = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", true,
            new(9, false, true, "run", true, "fake", "fake", null, null, null, null));
        var service = new SessionRuntimeStateService((id, date, scope, project, path, token) =>
        {
            count++; Assert.AreEqual("session", id); Assert.AreEqual("global", scope);
            Assert.IsNull(project); Assert.IsNull(path);
            return Task.FromResult(new OwnedRuntimeObservation("ok", state));
        }, Epoch);
        var request = new SessionRuntimeScopedRequest(Epoch, "session", DateTimeOffset.UnixEpoch.ToString("O"), "global", null, null);
        Assert.AreEqual("invalid_request", (await service.ObserveAsync(request with { SessionId = "../session" }, default)).Status);
        Assert.AreEqual("invalid_request", (await service.ObserveAsync(request with { Scope = "project" }, default)).Status);
        Assert.AreEqual("stale_epoch", (await service.ObserveAsync(request with { ExpectedHostEpoch = "old" }, default)).Status);
        Assert.AreEqual(0, count);
        var response = await service.ObserveAsync(request, default);
        Assert.AreEqual("ok", response.Status);
        Assert.AreEqual("global", response.Scope);
        Assert.IsTrue(response.Observation!.CoordinatorTransitionInProgress);
        Assert.IsTrue(response.Observation.Entry!.IsRetiring);
        Assert.AreEqual("9", response.Observation.Entry.AttachmentGeneration);
        Assert.IsTrue(JsonSerializer.SerializeToUtf8Bytes(response, DesktopJsonContext.Default.SessionRuntimeScopedResponse).Length < 64 * 1024);
        state = state with { Entry = null, CoordinatorTransitionInProgress = false };
        Assert.IsNull((await service.ObserveAsync(request, default)).Observation!.Entry);
        state = state with { SessionId = "other" };
        Assert.AreEqual("wire_limit", (await service.ObserveAsync(request, default)).Status);
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.ObserveAsync(request, new CancellationToken(true)));
        foreach (var (exception, status) in new (Exception, string)[] {
            (new ObjectDisposedException("private"), "closed"), (new IOException("private"), "read_failed") })
        {
            var failed = new SessionRuntimeStateService((_, _, _, _, _, _) => Task.FromException<OwnedRuntimeObservation>(exception), Epoch);
            var refusal = await failed.ObserveAsync(request, default);
            Assert.AreEqual(status, refusal.Status);
            Assert.IsNull(refusal.Observation);
        }
    }

    [TestMethod]
    public async Task ScopedResponseIsMeasuredOnlyBeyondItsBound_AndRefusedOverTheWireAsBefore()
    {
        var started = DateTimeOffset.Parse("2026-01-01T12:00:00+02:00", System.Globalization.CultureInfo.InvariantCulture);
        // Every string as long as the projection lets it be, in a unit of the given escaping.
        SessionRuntimeCurrentState State(char unit, int tasks, bool remote)
        {
            string Text(int length) => new(unit, length);
            return new(Guid.NewGuid(), "session", true, new SessionRuntimeCurrentEntry(long.MaxValue, false, false, Text(256), true,
                Text(256), Text(256), Text(256), AgentReasoningEffort.High, Text(256), Text(256))
            {
                PromptSuggestionRunId = Text(256),
                Activity = new(started, long.MaxValue, long.MaxValue),
                BackgroundTasks = [.. Enumerable.Range(0, tasks).Select(index => new SessionRuntimeBackgroundTask($"{index:D2}" + Text(62), Text(32), Text(160), "t" + Text(255),
                    started, AgentBackgroundTaskOutcome.Failed) { IsJob = true, ExitCode = int.MinValue, EndedAt = started })],
                RemoteControl = remote ? new(AgentRemoteControlStatus.Failed, "https://claude.ai/" + new string('x', 494), Text(512)) : AgentRemoteControl.Off,
                PromptSuggestion = Text(256),
                ReportedFastMode = true,
            })
            // A state has a stored suggestion only without an entry: both are counted all the same.
            { PromptSuggestion = Text(256), PromptSuggestionRunId = Text(256) };
        }
        var observed = State('x', 0, false);
        var service = new SessionRuntimeStateService((_, _, _, _, _, _) => Task.FromResult(new OwnedRuntimeObservation("ok", observed)), Epoch);
        // A fully qualified path of the longest length on this system: `/` alone is relative to the current drive on Windows.
        var root = OperatingSystem.IsWindows() ? @"Q:\" : "/";
        var path = root + new string('é', 4096 - root.Length);
        var request = new SessionRuntimeScopedRequest(Epoch, "session", DateTimeOffset.UnixEpoch.ToString("O"), "project", Guid.NewGuid().ToString("D"), path);
        var outcomes = new HashSet<string>();
        foreach (var unit in new[] { 'x', 'é', '"', '\0' })
        foreach (var tasks in new[] { 0, 1, 24 })
        foreach (var remote in new[] { false, true })
        {
            observed = State(unit, tasks, remote);
            var response = await service.ObserveAsync(request, default);
            // The answer the projection makes, measured here whatever the service answered.
            var projected = await new SessionRuntimeStateService((_, _) => Task.FromResult(observed), Epoch).CurrentAsync(new(Epoch, "session"), default);
            Assert.AreEqual("ok", projected.Status);
            var ok = response with { Status = "ok", Observation = projected };
            var size = JsonSerializer.SerializeToUtf8Bytes(ok, DesktopJsonContext.Default.SessionRuntimeScopedResponse).Length;
            var bound = SessionRuntimeStateService.UpperBoundBytes(ok);
            var what = $"unit U+{(int)unit:X4}, {tasks} tasks, remote control {remote}: {size} bytes, bound {bound}";
            Assert.IsTrue(bound >= size, what);
            // The answer is the one the measure gives, whether or not the bound certified it.
            Assert.AreEqual(size <= SessionRuntimeStateService.MaximumScopedResponseBytes ? "ok" : "wire_limit", response.Status, what);
            outcomes.Add(response.Status + (bound > SessionRuntimeStateService.MaximumScopedResponseBytes ? " measured" : " certified"));
        }
        CollectionAssert.IsSubsetOf(new[] { "ok certified", "ok measured", "wire_limit measured" }, outcomes.ToArray());
        // The usual answer, a few tasks of a session in a project, is certified without being measured.
        var usualState = State('x', 0, false);
        observed = usualState with { Entry = usualState.Entry! with { BackgroundTasks = [new("b1", "command", "Run the tests", "toolu_1", started, null)] } };
        var usual = await service.ObserveAsync(request with { ProjectPath = OperatingSystem.IsWindows() ? @"Q:\code\project" : "/Users/someone/code/project" }, default);
        Assert.AreEqual("ok", usual.Status);
        Assert.IsTrue(SessionRuntimeStateService.UpperBoundBytes(usual) <= SessionRuntimeStateService.MaximumScopedResponseBytes);
    }

    [TestMethod]
    public void ScopedResponseBound_CountsEveryPropertyOfItsRecords()
    {
        // UpperBoundBytes counts these properties: a property added to one of these records must be counted there too.
        var expected = new Dictionary<Type, string[]>
        {
            [typeof(SessionRuntimeScopedResponse)] = ["HostEpoch", "Observation", "ProjectId", "ProjectPath", "Scope", "SessionId", "Status"],
            [typeof(SessionRuntimeStateResponse)] = ["BackgroundTasks", "CoordinatorTransitionInProgress", "Entry", "HostEpoch", "PromptSuggestion", "PromptSuggestionRunId",
                "RuntimeInstanceId", "SessionId", "Status"],
            [typeof(SessionRuntimeStateEntry)] = ["Activity", "ActiveRunId", "AgentPromptId", "AttachmentGeneration", "BackgroundTasks", "IsRetiring", "IsTerminated",
                "ModelId", "PendingAgentPromptId", "PromptSuggestion", "PromptSuggestionRunId", "ProviderId", "ProviderKey", "QueueDrainInProgress", "ReasoningEffort",
                "RemoteControl", "ReportedFastMode"],
            [typeof(SessionRuntimeActivityResponse)] = ["AdmittedEvents", "OmittedEvents", "Source", "Timestamp"],
            [typeof(SessionRuntimeBackgroundTaskResponse)] = ["EndedAt", "ExitCode", "IsJob", "Kind", "StartedAt", "State", "TaskId", "ToolCallId", "Description"],
            [typeof(SessionRemoteControlResponse)] = ["Error", "SessionUrl", "Status"],
        };
        foreach (var (type, names) in expected)
        {
            var actual = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(static property => property.Name != "EqualityContract").Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(names.Order(StringComparer.Ordinal).ToArray(), actual, type.Name);
        }
    }

    [TestMethod]
    public async Task InvalidIdentityEpochAndPreCancellation_DoNotInvokeRuntime()
    {
        var service = new SessionRuntimeStateService((_, _) => throw new AssertFailedException("Query forbidden."), Epoch);
        foreach (var request in new SessionRuntimeStateRequest?[] { null, new(Epoch, ""), new(Epoch, " padded "),
            new(Epoch, new string('x', 257)), new(Epoch, "\ud800"), new(Epoch, "\udc00") })
            Assert.AreEqual("invalid_request", (await service.CurrentAsync(request!, default)).Status);
        Assert.AreEqual("stale_epoch", (await service.CurrentAsync(new("old", "session"), default)).Status);
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CurrentAsync(new(Epoch, "session"), new CancellationToken(true)));
    }

    [TestMethod]
    public async Task SelectedSnapshotAndFailures_AreExplicitAndDoNotLeakExceptions()
    {
        var snapshot = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", true, null);
        var service = new SessionRuntimeStateService((id, _) => { Assert.AreEqual("session", id); return Task.FromResult(snapshot); }, Epoch);
        var result = await service.CurrentAsync(new(Epoch, "session"), default);
        Assert.AreEqual("ok", result.Status);
        Assert.IsNull(result.Entry);
        Assert.IsTrue(result.CoordinatorTransitionInProgress);
        Assert.AreEqual(snapshot.RuntimeInstanceId.ToString("D"), result.RuntimeInstanceId);
        foreach (var (exception, status) in new (Exception, string)[] {
            (new ObjectDisposedException("private"), "closed"), (new IOException("private"), "read_failed") })
        {
            var failing = new SessionRuntimeStateService((_, _) => Task.FromException<SessionRuntimeCurrentState>(exception), Epoch);
            var error = await failing.CurrentAsync(new(Epoch, "session"), default);
            Assert.AreEqual(status, error.Status);
            Assert.IsNull(error.RuntimeInstanceId);
            Assert.IsNull(error.CoordinatorTransitionInProgress);
            Assert.IsNull(error.Entry);
            Assert.IsFalse(JsonSerializer.Serialize(error, DesktopJsonContext.Default.SessionRuntimeStateResponse).Contains("private", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task CallerCancellationDuringQuery_IsForwardedWithoutBecomingAbsentState()
    {
        using var cancellation = new CancellationTokenSource();
        var service = new SessionRuntimeStateService((_, token) =>
        {
            Assert.AreEqual(cancellation.Token, token);
            cancellation.Cancel();
            return Task.FromCanceled<SessionRuntimeCurrentState>(token);
        }, Epoch);
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CurrentAsync(new(Epoch, "session"), cancellation.Token));
    }

    [TestMethod]
    public async Task MalformedAndOversizedOutput_IsRefusedWithoutTruncation()
    {
        var entry = new SessionRuntimeCurrentEntry(1, false, false, "run", false, "fake", "key", "model", null, "default", null);
        var good = new SessionRuntimeCurrentState(Guid.NewGuid(), "session", false, entry);
        foreach (var bad in new[] { good with { SessionId = "other" }, good with { RuntimeInstanceId = Guid.Empty },
            good with { Entry = entry with { AttachmentGeneration = 0 } },
            good with { Entry = entry with { ActiveRunId = "\ud800" } },
            good with { Entry = entry with { ActiveRunId = " padded " } },
            good with { Entry = entry with { ProviderId = new string('x', 257) } },
            good with { Entry = entry with { ProviderKey = "\udc00" } },
            good with { Entry = entry with { ModelId = new string('x', 257) } },
            good with { Entry = entry with { ReasoningEffort = (AgentReasoningEffort)int.MaxValue } },
            good with { Entry = entry with { AgentPromptId = "\ud800" } },
            good with { Entry = entry with { PendingAgentPromptId = new string('x', 257) } } })
        {
            var service = new SessionRuntimeStateService((_, _) => Task.FromResult(bad), Epoch);
            var result = await service.CurrentAsync(new(Epoch, "session"), default);
            Assert.AreEqual("wire_limit", result.Status);
            Assert.IsNull(result.Entry);
            Assert.IsNull(result.CoordinatorTransitionInProgress);
        }
    }

    [TestMethod]
    public async Task MaximumEscapingFitsBudget_AndGenerationIsAnExactDecimalString()
    {
        var id = new string('"', 256);
        var text = new string('\0', 256);
        var snapshot = new SessionRuntimeCurrentState(Guid.NewGuid(), id, true,
            new(long.MaxValue, true, true, text, true, text, text, text, AgentReasoningEffort.High, text, text));
        var service = new SessionRuntimeStateService((_, _) => Task.FromResult(snapshot), Epoch);
        var response = await service.CurrentAsync(new(Epoch, id), default);
        Assert.AreEqual("ok", response.Status);
        var json = JsonSerializer.SerializeToUtf8Bytes(response, DesktopJsonContext.Default.SessionRuntimeStateResponse);
        Console.WriteLine($"Escaped current-state response: {json.Length}; with framing allowance: {json.Length + 4096}; budget: {SessionRuntimeStateService.MaximumResponseBytes}.");
        Assert.IsTrue(json.Length + 4096 < SessionRuntimeStateService.MaximumResponseBytes);
        using var parsed = JsonDocument.Parse(json);
        var generation = parsed.RootElement.GetProperty("entry").GetProperty("attachmentGeneration");
        Assert.AreEqual(JsonValueKind.String, generation.ValueKind);
        Assert.AreEqual("9223372036854775807", generation.GetString());
        Assert.AreEqual(text, response.Entry!.PendingAgentPromptId);
    }
}
