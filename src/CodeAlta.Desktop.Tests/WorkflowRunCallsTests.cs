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
}
