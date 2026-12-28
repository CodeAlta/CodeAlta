using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class WorkflowRunCallsTests
{
    [TestMethod]
    public void ProjectCalls_ExtractsNestedToolCallsWithSummariesAndOutputs()
    {
        var start = new DateTimeOffset(2026, 12, 25, 23, 0, 22, TimeSpan.Zero);
        ModelProviderId provider = new("codex");
        var runId = new AgentRunId("turn-1");
        var shellArgs1 = JsonSerializer.SerializeToElement(new
        {
            arguments = new { command = "blood show std.sys.Host | head -25", workdir = "/home/bh/dev/scratch" },
            script = new { stepId = "inspect" },
        });
        var shellArgs2 = JsonSerializer.SerializeToElement(new
        {
            arguments = new { command = "blood show std.sys.Clock | head -25" },
            script = new { },
        });
        var readArgs = JsonSerializer.SerializeToElement(new
        {
            arguments = new { path = "src/main.blood" },
        });
        var shellOutput1 = "exit_code: 0\nworking_directory: /home/bh/dev/scratch\nstdout:\n1 | namespace std;\n2 | pub layer Host\nstderr:\n(empty)";
        var shellOutput2 = "exit_code: 2\nworking_directory: /home/bh/dev/scratch\nstdout:\n(empty)\nstderr:\nnot found";

        var history = new AgentEvent[]
        {
            // Parent exec call itself must not be included as a child.
            new AgentActivityEvent(provider, "s1", start, runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "exec-1", null, "exec", null, null),
            // Nested call 1: completed shell_command
            new AgentActivityEvent(provider, "s1", start.AddMilliseconds(10), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "exec-1/1", "exec-1", "shell_command", null, shellArgs1),
            new AgentActivityEvent(provider, "s1", start.AddMilliseconds(639), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "exec-1/1", "exec-1", "shell_command", null, shellArgs1),
            new AgentContentCompletedEvent(provider, "s1", start.AddMilliseconds(639), runId, AgentContentKind.ToolOutput, "exec-1/1:output", "exec-1/1", shellOutput1, null),
            // Nested call 2: failed shell_command
            new AgentActivityEvent(provider, "s1", start.AddMilliseconds(640), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "exec-1/2", "exec-1", "shell_command", null, shellArgs2),
            new AgentActivityEvent(provider, "s1", start.AddMilliseconds(931), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Failed, "exec-1/2", "exec-1", "shell_command", "shell_command exited with code 2.", shellArgs2),
            new AgentContentCompletedEvent(provider, "s1", start.AddMilliseconds(931), runId, AgentContentKind.ToolOutput, "exec-1/2:output", "exec-1/2", shellOutput2, null),
            // Nested call belonging to a different parent exec call must be ignored.
            new AgentActivityEvent(provider, "s1", start.AddMilliseconds(950), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "exec-2/1", "exec-2", "read_file", null, readArgs),
        };

        var calls = WorkflowsService.ProjectCalls(history, "exec-1");

        Assert.AreEqual(2, calls.Count);
        Assert.AreEqual(("exec-1/1", "shell_command", "completed", "inspect"), (calls[0].ActivityId, calls[0].Name, calls[0].Phase, calls[0].StepId));
        Assert.AreEqual("blood show std.sys.Host | head -25", calls[0].Summary);
        Assert.IsTrue(calls[0].IsCommand);
        Assert.AreEqual("/home/bh/dev/scratch", calls[0].WorkingDirectory);
        Assert.AreEqual(0, calls[0].ExitCode);
        Assert.AreEqual(shellOutput1, calls[0].Output);
        Assert.AreEqual(start.AddMilliseconds(10), calls[0].StartedAt);
        Assert.AreEqual(start.AddMilliseconds(639), calls[0].EndedAt);

        Assert.AreEqual(("exec-1/2", "shell_command", "failed", (string?)null), (calls[1].ActivityId, calls[1].Name, calls[1].Phase, calls[1].StepId));
        Assert.AreEqual("blood show std.sys.Clock | head -25", calls[1].Summary);
        Assert.AreEqual(2, calls[1].ExitCode);
        Assert.AreEqual("shell_command exited with code 2.", calls[1].Error);
        Assert.AreEqual(shellOutput2, calls[1].Output);

        // Serializes cleanly through the AOT JSON context.
        var response = new WorkflowRunDetailResponse("ok", null, [], "return 1;", null, null, calls);
        var json = JsonSerializer.Serialize(response, DesktopJsonContext.Default.WorkflowRunDetailResponse);
        StringAssert.Contains(json, "blood show std.sys.Host | head -25");
        StringAssert.Contains(json, "\"exitCode\":2");
    }

    [TestMethod]
    public void ProjectCalls_ReturnsEmptyWhenCallIdIsMissing()
    {
        Assert.AreEqual(0, WorkflowsService.ProjectCalls([], null).Count);
        Assert.AreEqual(0, WorkflowsService.ProjectCalls([], "  ").Count);
    }

    [TestMethod]
    public void ProjectCalls_EnforcesCallCap_PayloadBudget_TruncationFlags_AndEllipsisBounds()
    {
        var start = new DateTimeOffset(2026, 12, 25, 23, 0, 0, TimeSpan.Zero);
        ModelProviderId provider = new("codex");
        var runId = new AgentRunId("turn-1");
        var events = new List<AgentEvent>();

        // 250 calls exceeds MaximumRunCalls (200); large outputs exhaust MaximumTotalCallCharacters (512 KiB).
        var hugeText = new string('a', 40_000);
        var longSummary = new string('s', 400);
        for (var i = 0; i < 250; i++)
        {
            var id = $"exec-1/{i}";
            var details = JsonSerializer.SerializeToElement(new { arguments = new { command = i == 0 ? longSummary : $"cmd-{i}" } });
            // Requested at t=0, Started at t=+5s, Completed at t=+6s -> StartedAt must prefer Started (+5s), not Requested.
            events.Add(new AgentActivityEvent(provider, "s1", start, runId, AgentActivityKind.ToolCall, AgentActivityPhase.Requested, id, "exec-1", "shell_command", null, details));
            events.Add(new AgentActivityEvent(provider, "s1", start.AddSeconds(5), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, id, "exec-1", "shell_command", null, details));
            events.Add(new AgentActivityEvent(provider, "s1", start.AddSeconds(6), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, id, "exec-1", "shell_command", null, details));
            events.Add(new AgentContentCompletedEvent(provider, "s1", start.AddSeconds(6), runId, AgentContentKind.ToolOutput, $"{id}:output", id, hugeText, null));
        }

        var calls = WorkflowsService.ProjectCalls(events, "exec-1", out var totalCallCount);

        Assert.AreEqual(WorkflowsService.MaximumRunCalls, calls.Count);
        Assert.AreEqual(250, totalCallCount, "total distinct nested calls must be reported even when capped");
        // Ellipsis must fit inside the 256-char summary bound and 32 KiB per-field bound.
        Assert.AreEqual(256, calls[0].Summary!.Length);
        Assert.IsTrue(calls[0].Summary!.EndsWith('…'));
        Assert.AreEqual(WorkflowsService.MaximumCallTextLength, calls[0].Output!.Length);
        Assert.IsTrue(calls[0].OutputTruncated);
        Assert.AreEqual(start.AddSeconds(5), calls[0].StartedAt, "StartedAt must use Started timestamp rather than Requested queuing time");
        Assert.AreEqual(start.AddSeconds(6), calls[0].EndedAt);

        // Once the aggregate payload budget is exhausted, later calls omit payloads and flag OutputTruncated = true.
        var last = calls[^1];
        Assert.IsNull(last.Output);
        Assert.IsTrue(last.OutputTruncated, "calls whose output was omitted due to aggregate budget must set OutputTruncated");
        Assert.IsNull(last.Arguments);
        Assert.IsTrue(last.ArgumentsTruncated, "calls whose arguments were omitted due to aggregate budget must set ArgumentsTruncated");
    }
}
