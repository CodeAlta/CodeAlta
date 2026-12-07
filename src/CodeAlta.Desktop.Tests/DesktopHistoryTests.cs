using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

/// <summary>Literal callbacks and DTOs only; never constructs the service or a store.</summary>
[TestClass]
public sealed class DesktopHistoryTests
{
    [TestMethod]
    [DataRow("", 0, 0)]
    [DataRow("\r\n\r", 0, 2)]
    [DataRow("\né\r\n\r", 2, 5)]
    [DataRow("😀", 1, 4)]
    public void ToolProjection_CountsEmptyAndUnicodeOutput(string output, int lines, int bytes)
    {
        var summary = HistoryToolProjection.ProjectOutput(output, 4096, out _);
        Assert.AreEqual(lines, summary!.OutputLines);
        Assert.AreEqual(bytes, summary.OutputBytes);
    }

    [TestMethod]
    public void ToolProjection_DoesNotInventMissingOutputTotals()
    {
        var activity = new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentActivityKind.ToolCall, AgentActivityPhase.Started, "activity", null, "alta", "Starting tool");
        Assert.IsNull(HistoryToolProjection.Project(activity).OutputBytes);
    }

    [TestMethod]
    [DataRow("shell_command")]
    [DataRow("alta")]
    [DataRow("apply_patch")]
    public void ToolProjection_CountsNormalizedUtf8BeforeTruncation(string name)
    {
        var output = "é\r\n" + new string('x', 9000) + "\r\n\r\n";
        var activity = new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "activity", null, name, null,
            JsonSerializer.SerializeToElement(new { result = new { content = output } }));
        var row = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(0, activity)], null, false)).Entries.Single();
        Assert.AreEqual(2, row.Tool!.OutputLines);
        Assert.AreEqual(9005, row.Tool.OutputBytes);
        Assert.IsTrue(row.Tool.Fields.Single().Truncated);
    }

    [TestMethod]
    public void ToolProjection_ProjectsCompletedOutputBeforeTextTruncation()
    {
        var completed = new AgentContentCompletedEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentContentKind.ToolOutput, "content", "activity", "é\r\n" + new string('x', 40000));
        var row = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(0, completed)], null, false)).Entries.Single();
        Assert.IsTrue(row.TextTruncated);
        Assert.AreEqual(2, row.Tool!.OutputLines);
        Assert.AreEqual(40003, row.Tool.OutputBytes);
    }

    [TestMethod]
    public void UserMessage_CarriesWhatTheHostSaidOfMemory_AndNeverTheRecalledContent()
    {
        var input = new AgentInput(
        [
            new AgentInputItem.Text("Reset the staging database."),
            new AgentInputItem.HostContext(PromptMemoryHistory.ModeKind, "<codealta-context>Memory mode: read_only. You may inspect memories.</codealta-context>"),
            new AgentInputItem.HostContext(PromptMemoryHistory.RecallKind,
                "<codealta-context>Recalled relevant memories:\n- `feedback-seed-a1b2` (project/feedback) — Seed: RECALLED-BODY\n</codealta-context>"),
        ]);
        using var details = JsonDocument.Parse(input.ToJson());
        var prompt = new AgentContentCompletedEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentContentKind.User, "content", null, "Reset the staging database.", details.RootElement.Clone());
        var plain = prompt with { Details = null };

        var projected = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(0, prompt), new AgentSessionHistoryEntry(1, plain)], null, false));
        var rows = projected.Entries;

        Assert.AreEqual(new HistoryMemoryNote("read_only", 1), rows[0].Memory);
        Assert.IsNull(rows[1].Memory);
        // Recalled memory text must never appear anywhere in the serialized history response (neither Memory nor Details).
        var fullWireJson = JsonSerializer.Serialize(projected);
        Assert.IsFalse(fullWireJson.Contains("RECALLED-BODY", StringComparison.Ordinal));
        Assert.IsFalse(fullWireJson.Contains("Memory mode: read_only", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ToolProjection_CountsTheLinesOfAnEdit_AndGivesItsDiffFirst()
    {
        const string diff = "diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1,2 +1,3 @@\n one\n-two\n+TWO\n+three\n";
        var details = JsonSerializer.SerializeToElement(new { toolName = "apply_patch", arguments = new { input = "*** Begin Patch" }, diff, result = new { content = "Patch applied:" } });
        var activity = new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "activity", null, "apply_patch", null, details);

        var projected = HistoryToolProjection.Project(activity);

        Assert.AreEqual((2, 1), (projected.Added, projected.Removed));
        Assert.AreEqual(new HistoryToolField("diff", diff, false), projected.Fields[0]);
        CollectionAssert.AreEqual(new[] { "diff", "arguments", "result.content" }, projected.Fields.Select(static field => field.Path).ToArray());

        // A long diff is counted whole and shown up to the end of a line.
        var lines = string.Concat(Enumerable.Range(0, 4000).Select(static index => $"+line {index}\n"));
        var large = HistoryToolProjection.Project(activity with { Details = JsonSerializer.SerializeToElement(new { diff = "@@ -0,0 +1,4000 @@\n" + lines }) });
        Assert.AreEqual((4000, 0), (large.Added, large.Removed));
        Assert.IsTrue(large.Fields[0].Truncated);
        Assert.IsTrue(large.Fields[0].Text.Length <= HistoryToolProjection.MaximumDiffLength && large.Fields[0].Text.EndsWith('\n'));

        // A call without a diff, or with one that changes no line, has no counts and no diff field.
        var read = HistoryToolProjection.Project(activity with { Details = JsonSerializer.SerializeToElement(new { arguments = new { path = "a.txt" }, diff = "" }) });
        Assert.AreEqual((null, null), (read.Added, read.Removed));
        Assert.IsFalse(read.Fields.Any(static field => field.Path == "diff"));
    }

    [TestMethod]
    public void ToolProjection_ReadsJsonEncodedArgumentsAndLiteralOutput()
    {
        var details = JsonSerializer.SerializeToElement(new { arguments = "{\"command\":\"dotnet test -c Release\"}", result = "first\nsecond" });
        var activity = new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "activity", null, "shell_command", null, details);
        var projected = HistoryToolProjection.Project(activity);
        Assert.AreEqual("dotnet test -c Release", projected.Primary);
        Assert.AreEqual("first", projected.Output);
        Assert.AreEqual(2, projected.OutputLines);
    }

    [TestMethod]
    public void ToolProjection_KeepsCommandAndOutputSummaryBeforeRawTruncation()
    {
        var details = JsonSerializer.SerializeToElement(new { arguments = new { command = "git diff --stat" },
            result = new { content = "first line\n" + new string('x', 9000) + "\n" } });
        var activity = new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "activity", null, "shell_command", null, details);
        var projected = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(0, activity)], null, false));
        var row = projected.Entries.Single();
        Assert.IsTrue(row.DetailsTruncated);
        Assert.AreEqual("git diff --stat", row.Tool!.Primary);
        Assert.AreEqual("first line", row.Tool.Output);
        Assert.AreEqual(2, row.Tool.OutputLines);
        Assert.AreEqual("arguments", row.Tool.Fields[0].Path);
        StringAssert.Contains(row.Tool.Fields[0].Text, "git diff --stat");
        Assert.IsFalse(row.Tool.Fields[0].Truncated);
        Assert.IsTrue(row.Tool.Fields[1].Truncated);
        Assert.IsTrue(row.Tool.Fields[1].Text.Length > 4000);
    }

    [TestMethod]
    public void FileProjection_PreservesLaterPathsBeforeRawDetailsTruncation()
    {
        var diff = "diff --git a/large.cs b/large.cs\n--- a/large.cs\n+++ b/large.cs\n@@ -0,0 +1,1 @@\n+"
            + new string('x', 9000) + "\ndiff --git a/last.cs b/last.cs\n--- a/last.cs\n+++ b/last.cs\n@@ -1 +1 @@\n-old\n+new\n";
        var result = HistoryFileProjection.Project(JsonSerializer.Serialize(new { diff }), 16000, out var cost);
        Assert.IsNotNull(result);
        Assert.AreEqual(2, result.Rows.Length);
        Assert.AreEqual("last.cs", result.Rows[1].Path);
        Assert.IsNull(result.Rows[0].Diff);
        Assert.AreEqual(1, result.Rows[0].Added);
        Assert.AreEqual(0, result.Rows[0].Removed);
        StringAssert.Contains(result.Rows[1].Diff!, "+new");
        Assert.IsTrue(result.Partial);
        Assert.IsTrue(cost <= 16000);
    }

    [TestMethod]
    public async Task Read_UsesMandatoryCallbackAndPreservesCancellation()
    {
        var calls = 0;
        var request = new HistoryRequest("selected", null);
        var result = await WorkspaceService.ReadHistoryAsync(request, (id, cursor, token) =>
        {
            calls++;
            Assert.AreEqual("selected", id);
            Assert.IsNull(cursor);
            Assert.AreEqual(CancellationToken.None, token);
            return Task.FromResult(new AgentSessionHistoryPage([], null, false));
        }, CancellationToken.None);
        Assert.AreEqual(1, calls);
        Assert.AreEqual("ok", result.Status);
        var cancellation = new OperationCanceledException("literal callback cancellation");
        var actual = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => WorkspaceService.ReadHistoryAsync(request,
            (_, _, _) => Task.FromException<AgentSessionHistoryPage>(cancellation), CancellationToken.None));
        Assert.AreSame(cancellation, actual);
        var canceled = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => WorkspaceService.ReadHistoryAsync(request,
            (_, _, _) => Task.FromCanceled<AgentSessionHistoryPage>(canceled), canceled));
        Assert.AreEqual("unconfigured", (await WorkspaceService.ReadHistoryAsync(request, null, CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task Read_ValidatesRequestBeforeStorage()
    {
        foreach (var request in new[]
        {
            new HistoryRequest("", null), new HistoryRequest(new string('x', 257), null),
            new HistoryRequest("s", new(2, "s", "10", "7", "2")),
            new HistoryRequest("s", new(1, "other", "10", "7", "2")),
            new HistoryRequest("s", new(1, "s", "10", "7", "0")),
            new HistoryRequest("s", new(1, "s", "10", "7", "1.5")),
            new HistoryRequest("s", new(1, "s", "10", "7", "9223372036854775808"))
        })
        {
            var result = await WorkspaceService.ReadHistoryAsync(request, (_, _, _) =>
                throw new AssertFailedException("Invalid input reached storage."), CancellationToken.None);
            Assert.AreEqual("invalid_cursor", result.Status);
        }
        var valid = new HistoryRequest("s", new(1, "s", "9007199254740993", "7", "9007199254740992"));
        await WorkspaceService.ReadHistoryAsync(valid, (_, cursor, _) =>
        {
            Assert.AreEqual(9007199254740993L, cursor!.Length);
            Assert.AreEqual(9007199254740992L, cursor.Offset);
            return Task.FromResult(new AgentSessionHistoryPage([], null, false));
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task Read_MapsExpectedFailuresWithoutInfrastructureDetails()
    {
        foreach (var code in new[] { "history_changed", "missing_session", "outside_root", "unsupported_format", "record_too_large", "corrupt_record" })
        {
            var response = await WorkspaceService.ReadHistoryAsync(new("s", null), (_, _, _) =>
                Task.FromException<AgentSessionHistoryPage>(new AgentSessionHistoryException(code)), CancellationToken.None);
            Assert.AreEqual(code, response.Status);
            Assert.AreEqual(0, response.Entries.Length);
            Assert.IsNull(response.Next);
        }
        var failure = await WorkspaceService.ReadHistoryAsync(new("s", null), (_, _, _) =>
            Task.FromException<AgentSessionHistoryPage>(new IOException("private/cache/credentials")), CancellationToken.None);
        Assert.AreEqual("read_failed", failure.Status);
        Assert.IsFalse(JsonSerializer.Serialize(failure, DesktopJsonContext.Default.HistoryResponse).Contains("private", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ReadTail_UsesSeparateVersionedCursorAndPreservesWireAndFailureGuards()
    {
        var request = new HistoryRequest("selected", null);
        var page = await WorkspaceService.ReadHistoryTailAsync(request, (id, cursor, _) =>
        {
            Assert.AreEqual("selected", id);
            Assert.IsNull(cursor);
            return Task.FromResult(new AgentSessionHistoryPage([], new("selected", 400, 7, 200), false));
        }, CancellationToken.None);
        Assert.AreEqual(2, page.Next!.Version);
        var continued = new HistoryRequest("selected", page.Next);
        var result = await WorkspaceService.ReadHistoryTailAsync(continued, (_, cursor, _) =>
        {
            Assert.AreEqual(200L, cursor!.Offset);
            return Task.FromResult(new AgentSessionHistoryPage([], null, false));
        }, CancellationToken.None);
        Assert.AreEqual("ok", result.Status);
        Assert.AreEqual("invalid_cursor", (await WorkspaceService.ReadHistoryAsync(continued, (_, _, _) =>
            throw new AssertFailedException("Tail cursor reached forward reader."), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_cursor", (await WorkspaceService.ReadHistoryTailAsync(new("selected", page.Next with { Version = 1 }),
            (_, _, _) => throw new AssertFailedException("Forward cursor reached tail reader."), CancellationToken.None)).Status);
        Assert.AreEqual("unconfigured", (await WorkspaceService.ReadHistoryTailAsync(request, null, CancellationToken.None)).Status);
        Assert.AreEqual("history_changed", (await WorkspaceService.ReadHistoryTailAsync(continued,
            (_, _, _) => Task.FromException<AgentSessionHistoryPage>(new AgentSessionHistoryException("history_changed")), CancellationToken.None)).Status);
        Assert.AreEqual("wire_limit", (await WorkspaceService.ReadHistoryTailAsync(request,
            (_, _, _) => Task.FromResult(new AgentSessionHistoryPage(Enumerable.Range(0, 101)
                .Select(i => new AgentSessionHistoryEntry(i, new AgentErrorEvent(new("p"), "runtime", DateTimeOffset.UnixEpoch, "error"))).ToArray(),
                new("selected", 400, 7, 200), false)), CancellationToken.None)).Status);
    }

    [TestMethod]
    public void Projection_PreservesPersistedEventMeaning()
    {
        var events = new AgentEvent[]
        {
            new AgentContentDeltaEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, new("run"), AgentContentKind.Reasoning, "content", "parent", "delta"),
            new AgentContentCompletedEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, new("run"), AgentContentKind.Assistant, "content", "parent", "final"),
            new AgentActivityEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "activity", "parent", "tool", "message"),
            new AgentRawEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, "provider.raw", JsonSerializer.SerializeToElement(new { secret = "omitted" })),
            new AgentNotesEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, null, AgentNotesUpdateKind.Cleared, ""),
            new AgentErrorEvent(new("provider"), "runtime-session", DateTimeOffset.UnixEpoch, "persisted error")
        };
        var result = WorkspaceService.ProjectHistory(new(events.Select((value, i) => new AgentSessionHistoryEntry(i, value)).ToArray(), null, true));
        CollectionAssert.AreEqual(new[] { "contentDelta", "contentCompleted", "activity", "raw", "notes", "error" }, result.Entries.Select(value => value.EventType).ToArray());
        Assert.AreEqual("runtime-session", result.Entries[0].SessionId);
        Assert.AreEqual("run", result.Entries[0].RunId);
        Assert.AreEqual("Reasoning", result.Entries[0].Kind);
        Assert.AreEqual("Started", result.Entries[2].Phase);
        Assert.AreEqual("tool", result.Entries[2].Name);
        Assert.IsTrue(result.Entries[3].BodyOmitted);
        Assert.IsNull(result.Entries[3].Text);
        Assert.AreEqual("Cleared", result.Entries[4].Kind);
        Assert.AreEqual("", result.Entries[4].Text);
        Assert.AreEqual("persisted error", result.Entries[5].Text);
        Assert.IsFalse(JsonSerializer.Serialize(result, DesktopJsonContext.Default.HistoryResponse).Contains("secret", StringComparison.Ordinal));
        Assert.IsTrue(result.TailOmitted);
    }

    [TestMethod]
    public void Projection_MarksTheErrorOfAMissingClaudeCodeCli()
    {
        var missing = new AgentExceptionInfo(CodeAlta.Agent.Claude.ClaudeCodeInstalledCli.NotFoundExceptionType, "Claude Code was not found.");
        var events = new AgentEvent[]
        {
            new AgentErrorEvent(new("claude-code"), "runtime-session", DateTimeOffset.UnixEpoch, "Claude Code was not found.") { ExceptionInfo = missing },
            new AgentErrorEvent(new("claude-code"), "runtime-session", DateTimeOffset.UnixEpoch, "wrapped")
            {
                ExceptionInfo = new AgentExceptionInfo(typeof(InvalidOperationException).FullName!, "wrapped", InnerException: missing),
            },
            new AgentErrorEvent(new("claude-code"), "runtime-session", DateTimeOffset.UnixEpoch, "other")
            {
                ExceptionInfo = new AgentExceptionInfo(typeof(InvalidOperationException).FullName!, "other"),
            },
        };

        var result = WorkspaceService.ProjectHistory(new(events.Select((value, i) => new AgentSessionHistoryEntry(i, value)).ToArray(), null, false));

        CollectionAssert.AreEqual(new[] { "claude-code-not-found", "claude-code-not-found", null }, result.Entries.Select(static value => value.Kind).ToArray());
    }

    [TestMethod]
    public void Projection_ShowsWhatTheProviderSaidOfAnError()
    {
        var provider = new AgentExceptionInfo(typeof(HttpRequestException).FullName!, "The stream reported an error.")
        {
            Data = new Dictionary<string, string>
            {
                [AgentErrorData.Code] = "server_error",
                [AgentErrorData.Payload] = """{"type":"error","error":{"code":"server_error"}}""",
                [AgentErrorData.RequestId] = "req_1",
            },
        };
        var events = new AgentEvent[]
        {
            new AgentErrorEvent(new("codex"), "runtime-session", DateTimeOffset.UnixEpoch, "The run failed.")
            {
                ExceptionInfo = new AgentExceptionInfo("CodeAlta.Agent.Runtime.AgentTurnExecutionException", "The run failed.", InnerException: provider),
                Failure = new AgentFailureInfo(AgentFailureKind.Unavailable),
            },
        };

        var result = WorkspaceService.ProjectHistory(new(events.Select((value, i) => new AgentSessionHistoryEntry(i, value)).ToArray(), null, false));

        using var details = JsonDocument.Parse(result.Entries[0].Details!);
        Assert.AreEqual("CodeAlta.Agent.Runtime.AgentTurnExecutionException: The run failed.", details.RootElement.GetProperty("exception").GetString());
        Assert.AreEqual("Unavailable", details.RootElement.GetProperty("failure").GetString());
        Assert.AreEqual("System.Net.Http.HttpRequestException: The stream reported an error.", details.RootElement.GetProperty("causes")[0].GetString());
        var data = details.RootElement.GetProperty("data");
        Assert.AreEqual("server_error", data.GetProperty("code").GetString());
        Assert.AreEqual("req_1", data.GetProperty("requestId").GetString());
        // The payload comes last: a row cut by its budget keeps the fields before it.
        Assert.AreEqual("payload", data.EnumerateObject().Last().Name);
    }

    [TestMethod]
    public void Projection_NamesTheErrorOfARunWhoseConversationChangedWhileItWaited()
    {
        var events = new AgentEvent[]
        {
            new AgentErrorEvent(new("provider"), "s", DateTimeOffset.UnixEpoch, "Turns were added.", new AgentConversationChangedException("Turns were added."), new AgentRunId("run")),
            new AgentErrorEvent(new("provider"), "s", DateTimeOffset.UnixEpoch, "Other.", new InvalidOperationException("Other."), new AgentRunId("run2")),
            new AgentErrorEvent(new("provider"), "s", DateTimeOffset.UnixEpoch, "None."),
        };
        // As the journal keeps it, the error names the type of its exception (its exception info), not the exception.
        var stored = events.Select(static value => ((AgentErrorEvent)value) with { Exception = null }).ToArray();
        var result = WorkspaceService.ProjectHistory(new(stored.Select((value, i) => new AgentSessionHistoryEntry(i, value)).ToArray(), null, true));
        CollectionAssert.AreEqual(new[] { "ConversationChangedWhileWaiting", null, null }, result.Entries.Select(value => value.Kind).ToArray());
        Assert.AreEqual("run", result.Entries[0].RunId);
    }

    [TestMethod]
    public void Projection_RejectsMissingRequiredEventIdentities()
    {
        foreach (var value in new AgentEvent[]
        {
            new AgentErrorEvent(default, "runtime", DateTimeOffset.UnixEpoch, "error"),
            new AgentErrorEvent(new("p"), null!, DateTimeOffset.UnixEpoch, "error"),
            new AgentErrorEvent(new("p"), "", DateTimeOffset.UnixEpoch, "error"),
            new AgentErrorEvent(new("p"), " ", DateTimeOffset.UnixEpoch, "error"),
        })
        {
            // Missing JSON constructor arguments can yield these values despite nonnullable annotations.
            Assert.ThrowsExactly<InvalidDataException>(() => WorkspaceService.ProjectHistory(
                new AgentSessionHistoryPage([new AgentSessionHistoryEntry(0, value)], null, false)));
        }
    }

    [TestMethod]
    public void Projection_CompactsLongProviderItemIdentitiesLikeTheLiveDisplay()
    {
        // Copilot Responses item identities are opaque strings of more than 400 characters.
        var item = string.Concat(Enumerable.Repeat("NuHTmBgxX3nr1Gz6Ku93OtX7zZl7o0Bq/6z6+", 12));
        var run = new AgentRunId("run");
        var page = new AgentSessionHistoryPage([
            new(0, new AgentContentCompletedEvent(new("copilot"), "session", DateTimeOffset.UnixEpoch, run,
                AgentContentKind.Reasoning, item, null, "thinking")),
            new(10, new AgentActivityEvent(new("copilot"), "session", DateTimeOffset.UnixEpoch, run,
                AgentActivityKind.ToolCall, AgentActivityPhase.Started, item, item, "alta", null)),
        ], null, false);

        var response = WorkspaceService.ProjectHistory(page, 2);

        Assert.AreEqual("ok", response.Status);
        var compact = RuntimeDisplayProjection.CompactIdentifier(item);
        Assert.IsTrue(compact.Length <= RuntimeDisplayProjection.MaxIdentifierCharacters);
        Assert.AreEqual(compact, response.Entries[0].ContentId);
        Assert.AreEqual(compact, response.Entries[1].ActivityId);
        Assert.AreEqual(compact, response.Entries[1].ParentActivityId);
        var display = new RuntimeDisplayProjection();
        display.Commit(new SessionAgentEvent("session", page.Entries[0].Event));
        display.Commit(new SessionAgentEvent("session", page.Entries[1].Event));
        var live = display.GetSnapshot().Sessions.Single();
        Assert.AreEqual(compact, live.Text.Single().ContentId);
        Assert.AreEqual(compact, live.ToolActivities.Single().ActivityId);
        Assert.ThrowsExactly<InvalidDataException>(() => WorkspaceService.ProjectHistory(new([
            new(0, new AgentContentCompletedEvent(new("copilot"), "session", DateTimeOffset.UnixEpoch, run,
                AgentContentKind.Assistant, item + "\ud800", null, "text"))], null, false)));
    }

    [TestMethod]
    public void Projection_BoundsGeneratedJsonAndMarksOmissions()
    {
        var text = new string('\u0001', 120_000) + "😀";
        var entries = Enumerable.Range(0, 100).Select(i => new AgentSessionHistoryEntry(i,
            new AgentContentCompletedEvent(new("p"), "runtime", DateTimeOffset.UnixEpoch, null,
                AgentContentKind.Assistant, "content", null, text))).ToArray();
        var response = WorkspaceService.ProjectHistory(new(entries, new("selected", 9007199254740993L, 7, 9007199254740992L), false));
        Assert.AreEqual("ok", response.Status);
        Assert.AreEqual(100, response.Entries.Length);
        Assert.IsTrue(response.Entries.All(value => value.TextTruncated));
        Assert.IsTrue(response.Entries.All(value => value.Text!.Length > 512));
        Assert.AreEqual("9007199254740992", response.Next!.Offset);
        Assert.IsTrue(JsonSerializer.SerializeToUtf8Bytes(response, DesktopJsonContext.Default.HistoryResponse).Length < 768 * 1024);
        var surrogate = WorkspaceService.ProjectHistory(new([new(0,
            new AgentContentCompletedEvent(new("p"), "runtime", DateTimeOffset.UnixEpoch, null,
                AgentContentKind.Assistant, "content", null, new string('a', 32_767) + "😀z"))], null, false));
        Assert.AreEqual(32_767, surrogate.Entries.Single().Text!.Length);
        Assert.IsTrue(surrogate.Entries.Single().TextTruncated);
    }

    [TestMethod]
    public void Projection_PreservesUsefulMarkdownWithinTheBoundedResponse()
    {
        var markdown = "# Result\n\n" + string.Join('\n', Enumerable.Range(0, 400).Select(index => $"- item {index}"));
        var response = WorkspaceService.ProjectHistory(new([new(0,
            new AgentContentCompletedEvent(new("p"), "runtime", DateTimeOffset.UnixEpoch, null,
                AgentContentKind.Assistant, "content", null, markdown))], null, false));

        Assert.AreEqual("ok", response.Status);
        Assert.AreEqual(markdown, response.Entries.Single().Text);
        Assert.IsFalse(response.Entries.Single().TextTruncated);
        Assert.IsTrue(JsonSerializer.SerializeToUtf8Bytes(response, DesktopJsonContext.Default.HistoryResponse).Length < 768 * 1024);
    }

    [TestMethod]
    public void Projection_ProvidesDetailedTimelinePayloads()
    {
        var prompt = new AgentSystemPromptEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
            "session_start", "sha256:abc", "default", "System text", "Developer text",
            new("native-system-and-developer", true, false), JsonSerializer.SerializeToElement(new { tools = 3 }),
            new(3, 4, 7, 11, 14), new("initial", ["system"], [], []),
            new("default", "Default", ".alta/prompts/agents/default.prompt.md"));
        var usage = new AgentSessionUsage(
            new(6400, 128000, 12),
            new("model-1", InputTokens: 100, OutputTokens: 25, CacheWriteTokens: 300, ReasoningTokens: 8, Cost: .01, DurationMs: 1234, ReasoningEffort: "high", CostUnit: "AI credits"),
            Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage,
            PromptCacheExpiresAt: new DateTimeOffset(2026, 10, 15, 13, 37, 0, TimeSpan.Zero));
        var events = new AgentEvent[]
        {
            prompt,
            new AgentPlanSnapshotEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
                new(AgentPlanChangeKind.Updated, "Implementation plan", [new("Inspect", AgentPlanStepStatus.Completed), new("Build", AgentPlanStepStatus.InProgress)])),
            new AgentSessionUpdateEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
                AgentSessionUpdateKind.UsageUpdated, "Usage refreshed", JsonSerializer.SerializeToElement(new { source = "provider" }), usage),
            new AgentActivityEvent(new("provider"), "session", DateTimeOffset.UnixEpoch, new("run"),
                AgentActivityKind.FileChange, AgentActivityPhase.Completed, "activity", null, "Update files", "Changed 2 files",
                JsonSerializer.SerializeToElement(new { files = new[] { "a.cs", "b.cs" } })),
        };

        var response = WorkspaceService.ProjectHistory(new(events.Select((value, index) => new AgentSessionHistoryEntry(index, value)).ToArray(), null, false));

        Assert.AreEqual("Default", response.Entries[0].Name);
        // The row of a prompt says what it is; its texts are read by its window, and its manifest is not sent.
        Assert.AreEqual(new HistoryPromptSummary(false, "sha256:abc", ".alta/prompts/agents/default.prompt.md", 7, 3, 4, true, false, null, null), response.Entries[0].Prompt);
        Assert.IsNull(response.Entries[0].Text);
        Assert.IsNull(response.Entries[0].Details);
        StringAssert.Contains(response.Entries[1].Text, "- [x] Inspect");
        StringAssert.Contains(response.Entries[1].Text, "in progress");
        StringAssert.Contains(response.Entries[2].Text, "6400 / 128000 tokens");
        StringAssert.Contains(response.Entries[2].Text, "Reasoning tokens");
        StringAssert.Contains(response.Entries[2].Text, "**Cache write tokens:** 300");
        StringAssert.Contains(response.Entries[2].Text, "**Cost:** 0.01 AI credits");
        // The page reads the expiry of the prompt cache from the saved usage after a restart.
        StringAssert.Contains(response.Entries[2].Text, "\n**Prompt cache expires:** 2026-10-15T13:37:00.0000000+00:00" + Environment.NewLine);
        StringAssert.Contains(response.Entries[3].Details, "a.cs");
        Assert.IsFalse(response.Entries.Any(static value => value.BodyOmitted));
    }
}
