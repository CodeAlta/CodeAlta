using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

/// <summary>
/// Runs sessions of CodeAlta against a scripted Claude Code CLI: what the CLI writes becomes the events and the
/// journal of the session, and what the CLI asks is answered by the host of the session.
/// </summary>
[TestClass]
public sealed class ClaudeCodeSessionTests
{
    private static readonly TimeSpan Timeout = TestTime.Seconds(20);

    [TestMethod]
    public async Task TextTurn_StreamsAndRecordsTheAnswer()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, model: "sonnet", reasoningEffort: AgentReasoningEffort.High);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        CollectionAssert.IsSubsetOf(
            new[] { "-p", "--input-format", "--output-format", "stream-json", "--verbose", "--include-partial-messages", "--permission-prompt-tool", "stdio", "--model", "sonnet", "--effort", "high" },
            process.Launch.Arguments.ToArray());
        Assert.IsTrue(process.Launch.Arguments.Any(static argument => argument.StartsWith("--session-id=", StringComparison.Ordinal)));
        Assert.AreEqual(directory.Path, process.Launch.WorkingDirectory);
        Assert.AreEqual("hello", ClaudeCodeFakeProcess.UserText(process.UserMessages.Single()));
        Assert.AreEqual(
            "--disallowedTools=Artifact",
            process.Launch.Arguments.Single(static argument => argument.StartsWith("--disallowedTools", StringComparison.Ordinal)),
            "A session without the live tool has no child sessions to delegate to: Claude Code keeps its subagents. It never has the tool that publishes a page to its provider.");

        var delta = events.Snapshot().OfType<AgentContentDeltaEvent>().Single(static e => e.Kind == AgentContentKind.Assistant);
        var completed = events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant);
        Assert.AreEqual("ok", delta.Delta);
        Assert.AreEqual("ok", completed.Content);
        Assert.AreEqual(delta.ContentId, completed.ContentId, "The final text replaces the streamed one.");
        Assert.IsTrue(events.Snapshot().OfType<AgentSessionUpdateEvent>().Any(static e => e.Kind == AgentSessionUpdateKind.Idle));

        var usage = events.Snapshot().OfType<AgentSessionUpdateEvent>().Last(static e => e.Usage?.Window is not null).Usage!;
        Assert.AreEqual(200_000, usage.Window!.TokenLimit);
        Assert.IsTrue(usage.Window.CurrentTokens >= 2412, "The context holds what the last request read and wrote.");
    }

    [TestMethod]
    public async Task Initialize_OffersBothKindsOfSubagents_WhenTheProviderAsks()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions(nativeSubagents: true));
        var alta = new AgentToolDefinition(
            new AgentToolSpec("alta", "The live tool.", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));
        await using var session = await CreateSessionAsync(runtime, directory, tools: [alta]);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        var appended = process.InitializeRequest.GetProperty("appendSystemPrompt").GetString()!;
        CollectionAssert.Contains(process.Launch.Arguments.ToArray(), "--disallowedTools=Artifact");
        Assert.DoesNotContain("no subagent tool of Claude Code", appended);
        StringAssert.Contains(appended, "only a child session is visible to the user");
        StringAssert.Contains(appended, "`alta session`");
    }

    [TestMethod]
    public async Task Initialize_AppendsTheInstructionsOfCodeAltaAndRegistersItsTools()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        var alta = new AgentToolDefinition(
            new AgentToolSpec("alta", "The live tool.", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));
        await using var session = await CreateSessionAsync(runtime, directory, tools: [alta], developerInstructions: "# Agent Prompt\nBe brief.");

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        var initialize = process.InitializeRequest;
        var appended = initialize.GetProperty("appendSystemPrompt").GetString()!;
        StringAssert.Contains(appended, "driven by CodeAlta");
        StringAssert.Contains(appended, "mcp__codealta__alta");
        StringAssert.Contains(appended, "never a shell command");
        StringAssert.Contains(appended, "Be brief.");

        // What CodeAlta has its own mechanism for is said once, for every agent prompt: which one to use.
        StringAssert.Contains(appended, "`alta ask`");
        StringAssert.Contains(appended, "`alta session`");
        // What the model delegates is a child session, which the user sees: the CLI starts without its own
        // subagent tool, under its name and the one older versions gave it, and without the one that runs agents
        // from a script, and the model is told so.
        CollectionAssert.Contains(process.Launch.Arguments.ToArray(), "--disallowedTools=Agent,Task,Workflow,Artifact");
        StringAssert.Contains(appended, "`alta session` for everything you delegate");
        StringAssert.Contains(appended, "no subagent tool of Claude Code");
        Assert.IsFalse(appended.Contains("stay yours", StringComparison.Ordinal));
        // A turn the CLI starts by itself after a run is shown while the session is open: what has to bring the
        // agent back in any case takes a reminder.
        StringAssert.Contains(appended, "starts a turn the user sees as a run of the session");
        StringAssert.Contains(appended, "`alta reminder`");
        // A command CodeAlta runs itself is shown to the user and brings its result back: it is preferred for what takes long.
        StringAssert.Contains(appended, "`alta job start` is run by CodeAlta itself");
        Assert.IsTrue(appended.IndexOf("Be brief.", StringComparison.Ordinal) > appended.IndexOf("`alta session`", StringComparison.Ordinal));

        // No tool of Claude Code is named: which ones a version has is its own business.
        foreach (var tool in new[] { "Glob", "Grep", "WebFetch" })
        {
            Assert.IsFalse(appended.Contains(tool, StringComparison.Ordinal), tool);
        }
        Assert.AreEqual("codealta", initialize.GetProperty("sdkMcpServers")[0].GetString());
        // The CLI tells before it runs a tool, whichever it is: no matcher narrows the hook.
        var preTool = initialize.GetProperty("hooks").GetProperty("PreToolUse")[0];
        Assert.AreEqual("codealta_pre_tool", preTool.GetProperty("hookCallbackIds")[0].GetString());
        Assert.IsFalse(preTool.TryGetProperty("matcher", out _));
        Assert.IsFalse(process.Launch.Arguments.Contains("--system-prompt"), "The system prompt of Claude Code stays its own.");
        Assert.IsFalse(process.Launch.Arguments.Contains("--bare"), "No authentication method of the CLI is restricted.");

        // The variables of a Claude Code session CodeAlta was started from are not passed on; nothing else is removed.
        Assert.IsTrue(process.Launch.Environment.TryGetValue("CLAUDECODE", out var claudeCode) && claudeCode is null);
        Assert.IsFalse(process.Launch.Environment.Keys.Any(static name => name.StartsWith("ANTHROPIC_", StringComparison.Ordinal)));
        StringAssert.StartsWith(process.Launch.Environment["CLAUDE_AGENT_SDK_CLIENT_APP"], "codealta");
    }

    [TestMethod]
    public async Task CliTool_AsksThePermissionOfCodeAltaAndShowsTheResult()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "echo hi", ["description"] = "Print hi" };
            process.EmitInit();
            process.EmitBlockStart("msg_1", 0, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            process.EmitMessageStop("tool_use");
            decision = await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "hi");
            process.EmitTextStream("msg_2", 0, "done");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("done")));
            process.EmitMessageStop();
            process.EmitResult("done", user);
        };
        var permissions = new List<AgentPermissionRequest>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, onPermission: (request, _) =>
        {
            lock (permissions)
            {
                permissions.Add(request);
            }

            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        });
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout);

        var permission = Assert.IsInstanceOfType<AgentCommandPermissionRequest>(permissions.Single());
        Assert.AreEqual("echo hi", permission.Command);
        Assert.AreEqual("Print hi", permission.Reason);
        Assert.AreEqual(directory.Path, permission.WorkingDirectory);
        Assert.AreEqual("toolu_1", permission.InteractionId);
        Assert.AreEqual("allow", decision!.Value.GetProperty("behavior").GetString());
        Assert.AreEqual("echo hi", decision.Value.GetProperty("updatedInput").GetProperty("command").GetString());

        var activities = events.Snapshot().OfType<AgentActivityEvent>().Where(static e => e.ActivityId == "toolu_1").ToArray();
        CollectionAssert.AreEqual(
            new[] { AgentActivityPhase.Requested, AgentActivityPhase.Started, AgentActivityPhase.Completed },
            activities.Select(static e => e.Phase).ToArray());
        Assert.IsTrue(activities.All(static e => e.Name == "Bash"));
        var output = events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.ToolOutput);
        Assert.AreEqual("hi", output.Content);
        Assert.AreEqual("done", events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task CliTool_AResultCutThroughAnEmoji_IsShownAndTheSessionGoesOn()
    {
        // Claude Code before 2.1.309 could cut a long tool output through an emoji, leaving the first half of its surrogate
        // pair as an escape: the line parses, but its text cannot be decoded as it is.
        const string Cut = "CUT-HERE";
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var turns = 0;
        cli.OnUserMessage = (process, user) =>
        {
            process.RewriteMessage = static line => line.Replace(Cut, @"\ud83d", StringComparison.Ordinal);
            if (Interlocked.Increment(ref turns) > 1)
            {
                process.EmitTextTurn("msg_3", "still here", user);
                return Task.CompletedTask;
            }

            process.EmitInit();
            process.EmitBlockStart("msg_1", 0, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Read", new JsonObject { ["file_path"] = "log.txt" })));
            process.EmitMessageStop("tool_use");
            process.EmitToolResult("toolu_1", "the log " + Cut);
            process.EmitTextStream("msg_2", 0, "End " + Cut);
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("End " + Cut)));
            process.EmitMessageStop();
            process.EmitResult("End " + Cut, user);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("read the log") }).WithinAsync(Timeout);

        Assert.AreEqual("the log �", events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.ToolOutput).Content);
        Assert.AreEqual("End �", events.Snapshot().OfType<AgentContentCompletedEvent>().Last(static e => e.Kind == AgentContentKind.Assistant).Content);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("and now") }).WithinAsync(Timeout);

        Assert.AreEqual("still here", events.Snapshot().OfType<AgentContentCompletedEvent>().Last(static e => e.Kind == AgentContentKind.Assistant).Content);
        Assert.AreEqual(1, cli.Processes.Count(static p => p.Launch.Arguments.Contains("--mcp-config")), "The connection stayed open.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASessionWithoutTheShell_StartsTheCliWithoutItsShellTools_AndDeniesThemWithoutAsking(bool nativeSubagents)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "git status" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            decision = await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "Denied.", isError: true);
            process.EmitResult("No shell here.", user);
        };
        var asked = 0;
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions(nativeSubagents: nativeSubagents));
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            ProjectInstructionsHandled = true,
            DisabledBuiltInTools = new HashSet<string>(["shell_command"], StringComparer.Ordinal),
            OnPermissionRequest = (_, _) => { asked++; return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); },
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("show the status") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        Assert.IsTrue(process.Launch.Arguments.Single(static argument => argument.StartsWith("--disallowedTools=", StringComparison.Ordinal)).Contains("Bash,PowerShell,Monitor", StringComparison.Ordinal));
        CollectionAssert.Contains(process.Launch.Arguments.ToArray(), "--restricted");
        Assert.AreEqual("deny", decision!.Value.GetProperty("behavior").GetString());
        Assert.AreEqual(0, asked, "CodeAlta is not asked: the session runs no command.");
        var appended = process.InitializeRequest.GetProperty("appendSystemPrompt").GetString()!;
        StringAssert.Contains(appended, "Shell commands are turned off for this session");
        Assert.IsFalse(appended.Contains("Bash", StringComparison.Ordinal), "No tool of Claude Code is named.");
    }

    [TestMethod]
    public async Task ASessionWithoutTheShell_WritesOnlyWhereItsGuardLetsIt_AndRunsNoToolItDoesNotKnow()
    {
        using var directory = TestTempDirectory.Create();
        var plugin = Path.Combine(directory.Path, ".alta", "plugins", "x", "plugin.cs");
        var source = Path.Combine(directory.Path, "src", "a.txt");
        var decisions = new List<JsonElement>();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, tool, input) in new (string, string, JsonObject)[]
                     {
                         ("toolu_1", "Write", new JsonObject { ["file_path"] = plugin, ["content"] = "class P {}" }),
                         ("toolu_2", "Edit", new JsonObject { ["file_path"] = source, ["old_string"] = "a", ["new_string"] = "b" }),
                         ("toolu_3", "Write", new JsonObject { ["file_path"] = "relative.txt", ["content"] = "x" }),
                         ("toolu_4", "SomeNewTool", new JsonObject()),
                         ("toolu_5", "Grep", new JsonObject { ["pattern"] = "x" }),
                     })
            {
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, tool, input)));
                decisions.Add(await process.AskPermissionAsync(tool, input, id));
                process.EmitToolResult(id, "Done.", isError: false);
            }

            process.EmitResult("Done.", user);
        };
        var asked = new List<AgentPermissionRequest>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            DisabledBuiltInTools = new HashSet<string>(["shell_command"], StringComparer.Ordinal),
            WriteGuard = new AgentWriteGuard([directory.Path], [], [], null),
            OnPermissionRequest = (request, _) => { asked.Add(request); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); },
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("write") }).WithinAsync(Timeout);

        CollectionAssert.AreEqual(new[] { "deny", "allow", "deny", "deny", "allow" }, decisions.Select(static decision => decision.GetProperty("behavior").GetString()).ToArray());
        StringAssert.Contains(decisions[0].GetProperty("message").GetString(), ".alta");
        StringAssert.Contains(decisions[3].GetProperty("message").GetString(), "SomeNewTool");
        // Only the edit inside the project was asked to the user's policy, as the edits of every session are.
        Assert.AreEqual(1, asked.Count);
        Assert.IsInstanceOfType<AgentFileChangePermissionRequest>(asked[0]);
    }

    [TestMethod]
    public async Task CliTool_OtherThanACommandOrAnEdit_IsAskedWhenCodeAltaDoesNotKnowItHarmless()
    {
        using var directory = TestTempDirectory.Create();
        var decisions = new List<JsonElement>();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, tool, input) in new (string, string, JsonObject)[]
                     {
                         // A shell command, as Bash runs one.
                         ("toolu_1", "Monitor", new JsonObject { ["command"] = "tail -f build.log", ["description"] = "Watch the build" }),
                         // Claude Code 2.1.327 asks before it removes a worktree that may hold unsaved work.
                         ("toolu_2", "ExitWorktree", new JsonObject { ["action"] = "remove", ["discard_changes"] = true }),
                         // A tool a newer CLI adds, and a tool of an MCP server of the user.
                         ("toolu_3", "SomeNewTool", new JsonObject()),
                         ("toolu_4", "mcp__docs__publish", new JsonObject { ["page"] = "home" }),
                         // The CLI asks before a skill that brings tools or hooks, and before a worktree on an existing folder.
                         ("toolu_5", "Skill", new JsonObject { ["skill"] = "review" }),
                         ("toolu_6", "EnterWorktree", new JsonObject { ["path"] = "C:/elsewhere" }),
                         // What CodeAlta knows: a read, a sub-agent, a tool of its own.
                         ("toolu_7", "Read", new JsonObject { ["file_path"] = "C:/elsewhere/a.txt" }),
                         ("toolu_8", "Agent", new JsonObject { ["prompt"] = "look" }),
                         ("toolu_9", "mcp__codealta__alta", new JsonObject()),
                     })
            {
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, tool, input)));
                decisions.Add(await process.AskPermissionAsync(tool, input, id));
                process.EmitToolResult(id, "Done.", isError: false);
            }

            process.EmitResult("Done.", user);
        };
        var asked = new List<AgentPermissionRequest>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, onPermission: (request, _) =>
        {
            lock (asked)
            {
                asked.Add(request);
            }

            // The user keeps the worktree, and allows the rest.
            return Task.FromResult(request is AgentCommandPermissionRequest { Command: var command } && command!.StartsWith("ExitWorktree", StringComparison.Ordinal)
                ? AgentPermissionDecision.DeniedByUser()
                : new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") }).WithinAsync(Timeout);

        CollectionAssert.AreEqual(
            new[] { "allow", "deny", "allow", "allow", "allow", "allow", "allow", "allow", "allow" },
            decisions.Select(static decision => decision.GetProperty("behavior").GetString()).ToArray());
        Assert.AreEqual("The user denied this action in CodeAlta.", decisions[1].GetProperty("message").GetString());

        var requests = asked.Cast<AgentCommandPermissionRequest>().ToArray();
        CollectionAssert.AreEqual(new[] { "toolu_1", "toolu_2", "toolu_3", "toolu_4", "toolu_5", "toolu_6" }, requests.Select(static request => request.InteractionId).ToArray());
        Assert.AreEqual("tail -f build.log", requests[0].Command);
        Assert.AreEqual("Watch the build", requests[0].Reason);
        // The other tools are shown as their call, with what the CLI says of its question.
        Assert.AreEqual("""ExitWorktree {"action":"remove","discard_changes":true}""", requests[1].Command);
        Assert.AreEqual("Claude Code asks before it runs its ExitWorktree tool: Claude wants to use ExitWorktree", requests[1].Reason);
        Assert.AreEqual("SomeNewTool {}", requests[2].Command);
        Assert.AreEqual("""mcp__docs__publish {"page":"home"}""", requests[3].Command);
        Assert.IsTrue(requests.All(request => request.WorkingDirectory == directory.Path));
    }

    [TestMethod]
    public async Task AllowedForTheSession_IsTheRuleTheCliProposes_AndThisCallAloneWithoutOne()
    {
        using var directory = TestTempDirectory.Create();
        var decisions = new List<JsonElement>();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, tool, input, proposesRule) in new (string, string, JsonObject, bool)[]
                     {
                         // Claude Code 2.1.325 proposes a rule only when one would cover the command again.
                         ("toolu_1", "Bash", new JsonObject { ["command"] = "make test && make pack" }, false),
                         ("toolu_2", "Bash", new JsonObject { ["command"] = "make test && make pack" }, false),
                         ("toolu_3", "Bash", new JsonObject { ["command"] = "make publish" }, false),
                         // The same arguments can act on another worktree.
                         ("toolu_4", "ExitWorktree", new JsonObject { ["action"] = "remove" }, false),
                         ("toolu_5", "ExitWorktree", new JsonObject { ["action"] = "remove" }, false),
                         ("toolu_6", "Bash", new JsonObject { ["command"] = "git status" }, true),
                     })
            {
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, tool, input)));
                decisions.Add(await process.AskPermissionAsync(tool, input, id, proposesRule));
                process.EmitToolResult(id, "Done.", isError: false);
            }

            process.EmitResult("Done.", user);
        };
        var asked = new List<string>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, onPermission: (request, _) =>
        {
            lock (asked)
            {
                asked.Add(request.InteractionId);
            }

            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowForSession));
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") }).WithinAsync(Timeout);

        Assert.IsTrue(decisions.All(static decision => decision.GetProperty("behavior").GetString() == "allow"));
        // Without a rule of the CLI the answer is for one call: the same words are asked again, since nothing says that
        // they act on the same folder or worktree.
        CollectionAssert.AreEqual(new[] { "toolu_1", "toolu_2", "toolu_3", "toolu_4", "toolu_5", "toolu_6" }, asked);
        // A rule the CLI proposed is the answer for the session; nothing is made up where it proposed none.
        Assert.IsTrue(decisions[5].TryGetProperty("updatedPermissions", out var rules) && rules.GetArrayLength() == 1);
        Assert.IsFalse(decisions[..5].Any(static decision => decision.TryGetProperty("updatedPermissions", out _)));
    }

    [TestMethod]
    public async Task DeniedPermission_IsAnsweredAsADenial()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "rm -rf /" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            decision = await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "Permission denied.", isError: true);
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("I did not run it.")));
            process.EmitResult("I did not run it.", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(
            runtime,
            directory,
            onPermission: static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)));
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout);

        Assert.AreEqual("deny", decision!.Value.GetProperty("behavior").GetString());
        Assert.IsTrue(events.Snapshot().OfType<AgentActivityEvent>().Any(static e => e.ActivityId == "toolu_1" && e.Phase == AgentActivityPhase.Failed));
    }

    [TestMethod]
    [DataRow("user", "The user denied this action in CodeAlta.")]
    // The CLI gives the model the message of a denial: what the user says with it is there (#489).
    [DataRow("user-said", "The user denied this action in CodeAlta. The user said: push to the fork instead")]
    [DataRow("policy", "CodeAlta's permission rules denied this action: the permission mode of this session does not approve it.")]
    [DataRow("unattended", "CodeAlta denied this action without asking the user: this run has no user.")]
    [DataRow("unspecified", "This action was denied in CodeAlta.")]
    public async Task DeniedPermission_TellsTheAgentWhoDeniedIt(string source, string expected)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "git push" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            decision = await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "Permission denied.", isError: true);
            process.EmitResult("I did not push.", user);
        };
        var denial = source switch
        {
            "user" => AgentPermissionDecision.DeniedByUser(),
            "user-said" => AgentPermissionDecision.DeniedByUser("push to the fork instead"),
            "policy" => AgentPermissionDecision.DeniedByPolicy("the permission mode of this session does not approve it"),
            "unattended" => AgentPermissionDecision.DeniedUnattended("this run has no user."),
            _ => new AgentPermissionDecision(AgentPermissionDecisionKind.Deny),
        };
        AgentPermissionRequest? asked = null;
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, onPermission: (request, _) => { asked = request; return Task.FromResult(denial); });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("push it") }).WithinAsync(Timeout);

        Assert.IsTrue(asked?.DenialTakesFeedback, "The request says that its denial takes what the user says with it.");

        Assert.AreEqual("deny", decision!.Value.GetProperty("behavior").GetString());
        Assert.AreEqual(expected, decision.Value.GetProperty("message").GetString());
        Assert.IsFalse(decision.Value.TryGetProperty("interrupt", out var interrupt) && interrupt.GetBoolean(), "A denial does not stop the turn.");
    }

    [TestMethod]
    public async Task PromptSuggestion_IsTheTagOfTheAnswer_NeverTheOneTheCliMakes()
    {
        // CodeAlta asks the model itself, through its instructions: the CLI is not asked for suggestions of its own,
        // each of which would be a request, and one it sends all the same (the user's arguments can ask it to) is not told.
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli
        {
            OnUserMessage = static (process, message) =>
            {
                process.EmitTextTurn("msg_1", "Done.\n<next_prompt>run the tests</next_prompt>", message);
                return Task.CompletedTask;
            },
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PromptSuggestions = true,
            PromptSuggestionInstructions = "Next prompt suggestion: end your final answer with a <next_prompt> tag.",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);
        var process = SessionProcess(cli);
        Assert.IsFalse(process.Launch.Arguments.Any(static argument => argument.StartsWith("--prompt-suggestions", StringComparison.Ordinal)));
        StringAssert.Contains(process.InitializeRequest.GetProperty("appendSystemPrompt").GetString(), "Next prompt suggestion:");
        process.Emit(new JsonObject { ["type"] = "prompt_suggestion", ["suggestion"] = "from the CLI" });
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("again") }).WithinAsync(Timeout);

        CollectionAssert.AreEqual(new[] { "run the tests", "run the tests" }, events.Snapshot().OfType<AgentPromptSuggestionEvent>().Select(static e => e.Suggestion).ToArray());
        Assert.IsFalse(events.Snapshot().OfType<AgentContentCompletedEvent>().Any(static e => e.Content.Contains("next_prompt", StringComparison.Ordinal)), "The tag is not shown.");
    }

    [TestMethod]
    public async Task Environment_OfTheSessionIsGivenToItsCli()
    {
        // The CLI runs its Bash tool with its own environment: the Git identity of the space reaches the commands too.
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            Environment = new AgentProcessEnvironment([new("GIT_AUTHOR_NAME", "A. Mutel"), new("GH_CONFIG_DIR", "gh-contoso")]),
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        var environment = SessionProcess(cli).Launch.Environment;
        Assert.AreEqual("A. Mutel", environment["GIT_AUTHOR_NAME"]);
        Assert.AreEqual("gh-contoso", environment["GH_CONFIG_DIR"]);
    }

    [TestMethod]
    public async Task RemoteControl_IsACapabilityOfTheSession_ToldByEventsThatAreNotRecorded()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);
        var remote = (IAgentRemoteControlProvider)session;
        Assert.IsTrue(remote.SupportsRemoteControl);
        Assert.AreEqual(AgentRemoteControl.Off, remote.RemoteControl);

        var state = await remote.SetRemoteControlAsync(true, "Fix the parser").WithinAsync(Timeout);

        Assert.AreEqual(AgentRemoteControlStatus.Connected, state.Status);
        Assert.AreEqual(state, remote.RemoteControl);
        Assert.AreEqual("Fix the parser", cli.Last.RemoteControlRequests.Single().GetProperty("name").GetString());
        Assert.IsTrue(events.Snapshot().OfType<AgentRemoteControlEvent>().Any(e => e.RemoteControl == state));
        Assert.IsFalse((await session.GetHistoryAsync()).OfType<AgentRemoteControlEvent>().Any(), "The state of a running provider is not history.");

        Assert.AreEqual(AgentRemoteControl.Off, await remote.SetRemoteControlAsync(false, null).WithinAsync(Timeout));
    }

    [TestMethod]
    public async Task CancelledPermission_StopsTheTurnWithoutAFailure()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        var turns = 0;
        cli.OnUserMessage = async (process, user) =>
        {
            if (++turns == 2)
            {
                process.EmitResult("API Error: overloaded", user, isError: true, subtype: "error_during_execution");
                return;
            }

            var input = new JsonObject { ["command"] = "echo light > light.txt" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            decision = await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "The user doesn't want to proceed with this tool use. The tool use was rejected.", isError: true);
            // What Claude Code writes for the turn it stopped on the interrupt of the answer.
            process.Emit(new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = "error_during_execution",
                ["is_error"] = true,
                ["session_id"] = process.SessionId,
                ["errors"] = new JsonArray("[ede_diagnostic] result_type=user last_content_type=n/a stop_reason=tool_use"),
                ["user_message_uuids"] = new JsonArray(user.GetProperty("uuid").GetString()),
            });
            process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["session_id"] = process.SessionId });
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(
            runtime,
            directory,
            onPermission: static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel)));
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout);

        Assert.AreEqual("deny", decision!.Value.GetProperty("behavior").GetString());
        Assert.IsTrue(decision.Value.GetProperty("interrupt").GetBoolean());
        Assert.IsTrue(events.Snapshot().OfType<AgentActivityEvent>().Any(static e => e.ActivityId == "toolu_1" && e.Phase == AgentActivityPhase.Failed));
        Assert.IsFalse(events.Snapshot().OfType<AgentErrorEvent>().Any(), "The turn the user stopped did not fail.");

        // The cancel is the one of its own turn: a failure of the next is one.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("again") }).WithinAsync(Timeout));
        StringAssert.Contains(failure.Message, "overloaded");
    }

    [TestMethod]
    public async Task CancelledPermission_DoesNotHideAnotherFailureOfTheTurn()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "echo light > light.txt" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            await process.AskPermissionAsync("Bash", input, "toolu_1");
            process.EmitToolResult("toolu_1", "The user doesn't want to proceed with this tool use.", isError: true);
            // The turn ends on a limit, not on the stop the answer asked for.
            process.EmitResult(null, user, isError: true, subtype: "error_max_turns");
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(
            runtime,
            directory,
            onPermission: static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel)));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "turn limit");
    }

    [TestMethod]
    public async Task TurnStoppedOnClaudeAi_EndsAsAStopInCodeAlta()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var turns = 0;
        cli.OnUserMessage = (process, user) =>
        {
            if (++turns == 2)
            {
                process.EmitTextTurn("msg_2", "still here", user);
                return Task.CompletedTask;
            }

            var input = new JsonObject { ["command"] = "ping -n 61 127.0.0.1" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            // What Claude Code 2.1.295 writes when the turn is stopped on claude.ai while the command runs.
            process.EmitToolResult("toolu_1", "The user doesn't want to proceed with this tool use. The tool use was rejected.", isError: true);
            process.Emit(new JsonObject
            {
                ["type"] = "user",
                ["session_id"] = process.SessionId,
                ["parent_tool_use_id"] = null,
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "[Request interrupted by user for tool use]" }),
                },
            });
            process.Emit(new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = "error_during_execution",
                ["is_error"] = true,
                ["terminal_reason"] = "aborted_tools",
                ["stop_reason"] = "tool_use",
                ["session_id"] = process.SessionId,
                ["errors"] = new JsonArray("[ede_diagnostic] result_type=user last_content_type=n/a stop_reason=tool_use"),
                ["user_message_uuids"] = new JsonArray(user.GetProperty("uuid").GetString()),
            });
            process.Emit(new JsonObject { ["type"] = "command_lifecycle", ["command_uuid"] = user.GetProperty("uuid").GetString(), ["state"] = "cancelled", ["session_id"] = process.SessionId });
            process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["session_id"] = process.SessionId });
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout));

        // The record of a stop in CodeAlta, not the diagnostic of the CLI.
        var error = events.Snapshot().OfType<AgentErrorEvent>().Single();
        Assert.AreEqual("Run cancelled before the assistant response completed.", error.Message);
        Assert.IsTrue(events.Snapshot().OfType<AgentActivityEvent>().Any(static e => e.ActivityId == "toolu_1" && e.Phase == AgentActivityPhase.Failed));

        // The session goes on with the next message.
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("again") }).WithinAsync(Timeout);
        Assert.IsTrue(events.Snapshot().OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant && e.Content == "still here"));
    }

    [TestMethod]
    public async Task PermissionAnsweredOnClaudeAi_IsNotAnsweredAgainNorTakenForAStop()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement>? answer = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["command"] = "ping -n 61 127.0.0.1" };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", input)));
            var (requestId, response) = process.BeginRequest(new JsonObject
            {
                ["subtype"] = "can_use_tool",
                ["tool_name"] = "Bash",
                ["input"] = input.DeepClone(),
                ["tool_use_id"] = "toolu_1",
            });
            answer = response;
            await asked.Task.WithinAsync(Timeout).ConfigureAwait(false);
            // The prompt was answered on claude.ai: the CLI withdraws it here, and the command runs.
            process.Emit(new JsonObject { ["type"] = "control_cancel_request", ["request_id"] = requestId });
            process.EmitToolResult("toolu_1", "Reply from 127.0.0.1");
            // The turn then fails on its own.
            process.EmitResult("API Error: overloaded", user, isError: true, subtype: "error_during_execution");
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(
            runtime,
            directory,
            onPermission: async (_, cancellationToken) =>
            {
                // As the permission card of CodeAlta does, a prompt closed from elsewhere ends as cancelled.
                asked.TrySetResult();
                try
                {
                    await Task.Delay(-1, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }

                return new AgentPermissionDecision(AgentPermissionDecisionKind.Cancel);
            });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run it") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "overloaded");
        Assert.IsNotNull(answer);
        Assert.IsFalse(answer.IsCompleted, "A withdrawn prompt is not answered.");
    }

    [TestMethod]
    public async Task EditTool_WaitsForTheSessionBeforeItEditsSoThatTheChangeIsShown()
    {
        using var directory = TestTempDirectory.Create();
        var file = Path.Combine(directory.Path, "a.txt");
        await File.WriteAllTextAsync(file, "one\n");
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["file_path"] = file, ["old_string"] = "one", ["new_string"] = "two" };
            process.EmitInit();
            // No end of message is written: the hook is what tells that the call is complete.
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Edit", input)));
            var hook = await process.RequestAsync(new JsonObject
            {
                ["subtype"] = "hook_callback",
                ["callback_id"] = "codealta_pre_tool",
                ["tool_use_id"] = "toolu_1",
                ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = "Edit", ["tool_use_id"] = "toolu_1" },
            });
            Assert.AreEqual("success", hook.GetProperty("subtype").GetString());
            await File.WriteAllTextAsync(file, "two\n");
            process.EmitToolResult("toolu_1", "The file was updated.");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("edited")));
            process.EmitResult("edited", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("edit it") }).WithinAsync(Timeout);

        var completed = events.Snapshot().OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "toolu_1" && e.Phase == AgentActivityPhase.Completed);
        var diff = completed.Details!.Value.GetProperty("diff").GetString()!;
        StringAssert.Contains(diff, "-one");
        StringAssert.Contains(diff, "+two");
        Assert.AreEqual(Path.GetFullPath(file), completed.Details.Value.GetProperty("modifiedFiles")[0].GetString());
        Assert.IsTrue(events.Snapshot().OfType<AgentSessionUpdateEvent>().Any(static e => e.Kind == AgentSessionUpdateKind.DiffUpdated));
    }

    [TestMethod]
    public async Task EditsOfOneMessage_EachWaitForTheSessionWhileTheModelStillWritesTheMessage()
    {
        using var directory = TestTempDirectory.Create();
        var file = Path.Combine(directory.Path, "a.txt");
        await File.WriteAllTextAsync(file, "one\n");
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            // The CLI runs a call as soon as the model wrote it: it asks for the first edit while the model
            // still writes the second.
            process.EmitBlockStart("msg_1", 0, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Edit", new JsonObject { ["file_path"] = file, ["old_string"] = "one", ["new_string"] = "two" })));
            var first = process.BeginRequest(PreToolHook("toolu_1", "Edit"));
            process.EmitBlockStart("msg_1", 1, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_2", "Edit", new JsonObject { ["file_path"] = file, ["old_string"] = "two", ["new_string"] = "three" })));
            await Task.Delay(200);
            Assert.IsFalse(first.Response.IsCompleted, "The session of CodeAlta has not read the file yet: it is given the call with the whole message.");
            process.EmitMessageStop("tool_use");
            await first.Response.WithinAsync(Timeout);
            await File.WriteAllTextAsync(file, "two\n");
            process.EmitToolResult("toolu_1", "The file was updated.");

            // The CLI runs the edits of a message one after the other.
            await process.RequestAsync(PreToolHook("toolu_2", "Edit"));
            await File.WriteAllTextAsync(file, "three\n");
            process.EmitToolResult("toolu_2", "The file was updated.");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("edited")));
            process.EmitResult("edited", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("edit it") }).WithinAsync(Timeout);

        // Each edit shows its own change: the file was read right before it, not when the message arrived.
        string Diff(string callId) => events.Snapshot().OfType<AgentActivityEvent>()
            .Single(e => e.ActivityId == callId && e.Phase == AgentActivityPhase.Completed).Details!.Value.GetProperty("diff").GetString()!;
        StringAssert.Contains(Diff("toolu_1"), "-one");
        StringAssert.Contains(Diff("toolu_1"), "+two");
        Assert.IsFalse(Diff("toolu_1").Contains("three", StringComparison.Ordinal));
        StringAssert.Contains(Diff("toolu_2"), "-two");
        StringAssert.Contains(Diff("toolu_2"), "+three");
        Assert.IsFalse(Diff("toolu_2").Contains("one", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ToolCallsTheCliRunsAtTheSameTime_AreEachShownFromWhenTheyStart()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var events = new EventLog();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            // One message of the model: a file to read, two subagents, a command. The CLI runs a call as soon as
            // the model wrote it, and gives the result of the first while the model still writes the others.
            process.EmitBlockStart("msg_1", 0, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_read", "Read", new JsonObject { ["file_path"] = "a.txt" })));
            await process.RequestAsync(PreToolHook("toolu_read", "Read"));
            process.EmitToolResult("toolu_read", "the file");
            process.EmitBlockStart("msg_1", 1, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_one", "Agent", new JsonObject { ["prompt"] = "one" })));
            await process.RequestAsync(PreToolHook("toolu_one", "Agent"));
            process.EmitBlockStart("msg_1", 2, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_two", "Agent", new JsonObject { ["prompt"] = "two" })));
            await process.RequestAsync(PreToolHook("toolu_two", "Agent"));
            process.EmitBlockStart("msg_1", 3, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_build", "Bash", new JsonObject { ["command"] = "build" })));
            process.EmitMessageStop("tool_use");

            // The two subagents run at the same time: both are shown as running, and what the second writes is
            // shown while the first still runs.
            await events.WaitForAsync(Phase("toolu_one", AgentActivityPhase.Started), Timeout);
            await events.WaitForAsync(Phase("toolu_two", AgentActivityPhase.Started), Timeout);
            process.EmitAssistant("msg_sub", new JsonArray(ClaudeCodeFakeProcess.TextBlock("the second looks around")), parentToolUseId: "toolu_two");
            await events.WaitForAsync(static e => e is AgentContentDeltaEvent { Kind: AgentContentKind.ToolOutput, ParentActivityId: "toolu_two" }, Timeout);
            Assert.IsFalse(events.Snapshot().Any(Phase("toolu_build", AgentActivityPhase.Started)), "The CLI runs the command after the subagents: it has not started.");

            // The second ends before the first.
            process.EmitToolResult("toolu_two", "two done");
            await events.WaitForAsync(Phase("toolu_two", AgentActivityPhase.Completed), Timeout);
            Assert.IsFalse(events.Snapshot().Any(Phase("toolu_one", AgentActivityPhase.Completed)));
            process.EmitToolResult("toolu_one", "one done");
            // The CLI runs the command once the subagents are over. The end of a call and the start of the next are
            // published by separate continuations, so the hook waits until the end of the first is shown, as a real CLI
            // asks later than this script would. From then on the command may be shown as running at any moment: a call
            // is shown at the latest when the calls before it ended, so nothing is asserted of it here.
            await events.WaitForAsync(Phase("toolu_one", AgentActivityPhase.Completed), Timeout);
            await process.RequestAsync(PreToolHook("toolu_build", "Bash"));
            process.EmitToolResult("toolu_build", "built");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("all done")));
            process.EmitResult("all done", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") }).WithinAsync(Timeout);

        // The calls of the message stay together: all are known before the first is shown as running.
        var activities = events.Snapshot().OfType<AgentActivityEvent>().Select(static e => (e.ActivityId, e.Phase)).ToList();
        var firstStarted = activities.FindIndex(static activity => activity.Phase == AgentActivityPhase.Started);
        CollectionAssert.AreEqual(
            new[] { "toolu_read", "toolu_one", "toolu_two", "toolu_build" },
            activities.Take(firstStarted).Where(static activity => activity.Phase == AgentActivityPhase.Requested).Select(static activity => activity.ActivityId).ToArray());
        Assert.IsTrue(
            activities.IndexOf(("toolu_build", AgentActivityPhase.Started)) > activities.IndexOf(("toolu_one", AgentActivityPhase.Completed)),
            "The command is shown as running when the CLI runs it.");
        var outputs = events.Snapshot().OfType<AgentContentCompletedEvent>().Where(static e => e.Kind == AgentContentKind.ToolOutput)
            .ToDictionary(static e => e.ParentActivityId!, static e => e.Content);
        Assert.AreEqual("the file", outputs["toolu_read"]);
        Assert.AreEqual("one done", outputs["toolu_one"]);
        Assert.AreEqual("two done", outputs["toolu_two"]);
        Assert.AreEqual("built", outputs["toolu_build"]);
        Assert.AreEqual("all done", events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ToolOfCodeAlta_IsRunByTheSessionAndItsResultGoesBackToTheCli(bool withToolUseId)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? listed = null;
        JsonElement? result = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["text"] = "hi" };
            process.EmitInit();
            listed = (await process.McpAsync("tools/list")).GetProperty("result");
            process.EmitBlockStart("msg_1", 0, "tool_use");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "mcp__codealta__echo_tool", input)));
            process.EmitMessageStop("tool_use");
            result = await process.CallMcpToolAsync("echo_tool", input, withToolUseId ? "toolu_1" : null);
            process.EmitToolResult("toolu_1", "echo:hi");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("done")));
            process.EmitResult("done", user);
        };
        var invocations = 0;
        var echo = new AgentToolDefinition(
            new AgentToolSpec("echo_tool", "Echoes a text.", JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""").RootElement.Clone()),
            (invocation, _) =>
            {
                Interlocked.Increment(ref invocations);
                return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("echo:" + invocation.Arguments.GetProperty("text").GetString())]));
            });
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, tools: [echo]);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("echo") }).WithinAsync(Timeout);

        var names = listed!.Value.GetProperty("tools").EnumerateArray().Select(static tool => tool.GetProperty("name").GetString()).ToArray();
        CollectionAssert.Contains(names, "echo_tool");
        CollectionAssert.DoesNotContain(names, "read_file", "Claude Code has its own file tools.");
        CollectionAssert.DoesNotContain(names, "shell_command");
        Assert.AreEqual(1, invocations);
        Assert.AreEqual("echo:hi", result!.Value.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.IsFalse(result.Value.GetProperty("isError").GetBoolean());

        var activities = events.Snapshot().OfType<AgentActivityEvent>().Where(static e => e.ActivityId == "toolu_1").ToArray();
        Assert.IsTrue(activities.All(static e => e.Name == "echo_tool"), "The session knows the tool by its own name.");
        Assert.AreEqual(AgentActivityPhase.Completed, activities[^1].Phase);
    }

    private static async Task<JsonElement> AnnounceAndCallAsync(ClaudeCodeFakeProcess process, string name, JsonObject input)
    {
        process.EmitBlockStart("msg_1", 0, "tool_use");
        process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", $"mcp__codealta__{name}", input)));
        process.EmitMessageStop("tool_use");
        var result = await process.CallMcpToolAsync(name, input, "toolu_1");
        process.EmitToolResult("toolu_1", result.GetProperty("content")[0].GetProperty("text").GetString()!, result.GetProperty("isError").GetBoolean());
        process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("done")));
        return result;
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnnouncedCallToAHiddenTool_IsNotDispatchedFromTheRunToolMap(bool search)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement result = default;
        var hidden = search ? SearchTool() : ExposureTools.Lookup;
        hidden = hidden with { Handler = static (_, _) => Task.FromResult(new AgentToolResult(true, [])) };
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            result = await AnnounceAndCallAsync(process, hidden.Spec.Name, new JsonObject { ["query"] = "lookup" });
            process.EmitResult("done", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, tools: search ? [hidden, DeferredLookup()] : [hidden]);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("search") }).WithinAsync(Timeout);

        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        StringAssert.Contains(result.GetProperty("content")[0].GetProperty("text").GetString(), "not available");
    }

    private static AgentToolDefinition DeferredLookup()
        => ExposureTools.Lookup with { Spec = ExposureTools.Lookup.Spec with { Exposure = AgentToolExposure.Direct, Deferred = true } };

    private static AgentToolDefinition SearchTool()
        => AgentToolSearch.Create(static (_, _) => ValueTask.FromResult<IReadOnlyList<AgentToolSearchHit>>([]));

    private static async Task<JsonElement> ListedLookupAsync(ClaudeCodeFakeProcess process)
    {
        var tools = (await process.McpAsync("tools/list")).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.IsFalse(tools.Any(static tool => tool.GetProperty("name").GetString() == AgentToolSearch.ToolName));
        return tools.Single(static tool => tool.GetProperty("name").GetString() == ExposureTools.Lookup.Spec.Name);
    }

    [TestMethod]
    public async Task ActivationDuringTheRun_PinsThePreviouslyDeferredToolOnTheSameConnection()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var lookup = DeferredLookup();
        var activate = new AgentToolDefinition(
            new AgentToolSpec("activate", "Activate tracker.", JsonElement.Parse("""{"type":"object"}""")),
            (invocation, _) =>
            {
                invocation.RunTools!.Promote([lookup]);
                return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("activated")]));
            });
        JsonElement before = default;
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            before = await ListedLookupAsync(process);
            await AnnounceAndCallAsync(process, "activate", new JsonObject());
            process.EmitResult("done", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, tools: [activate, lookup, SearchTool()]);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("activate") }).WithinAsync(Timeout);

        var process = SessionProcesses(cli).Single();
        Assert.IsFalse(before.TryGetProperty("_meta", out _));
        Assert.IsTrue((await ListedLookupAsync(process)).GetProperty("_meta").GetProperty("anthropic/alwaysLoad").GetBoolean());
        Assert.AreEqual(1, ClaudeCodeTurnExecutorTests.ListChanges(process));
    }

    [TestMethod]
    [DataRow("B")]
    [DataRow("Neither, use C")]
    public async Task Question_IsAskedThroughTheFormOfCodeAlta(string answer)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject
            {
                ["questions"] = new JsonArray(new JsonObject
                {
                    ["question"] = "Which one?",
                    ["header"] = "Choice",
                    ["options"] = new JsonArray(new JsonObject { ["label"] = "A", ["description"] = "First" }, new JsonObject { ["label"] = "B" }),
                }),
            };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "AskUserQuestion", input)));
            decision = await process.AskPermissionAsync("AskUserQuestion", input, "toolu_1");
            process.EmitToolResult("toolu_1", $"The user answered {answer}.");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("Understood.")));
            process.EmitResult("Understood.", user);
        };
        AgentUserInputRequest? asked = null;
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);

        await session.SendAsync(new AgentSendOptions
        {
            Input = AgentInput.Text("ask me"),
            EnableUserInputTool = true,
            OnUserInputRequest = (request, _) =>
            {
                asked = request;
                return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string> { [request.Form.Prompts[0].Id] = answer }));
            },
        }).WithinAsync(Timeout);

        Assert.IsNotNull(asked);
        Assert.AreEqual("Which one?", asked.Form.Prompts[0].Question);
        Assert.AreEqual("Choice", asked.Form.Prompts[0].Header);
        CollectionAssert.AreEqual(new[] { "A", "B" }, asked.Form.Prompts[0].Options!.Select(static option => option.Label).ToArray());
        Assert.AreEqual("allow", decision!.Value.GetProperty("behavior").GetString());
        Assert.IsTrue(asked.Form.Prompts[0].AllowFreeform);
        Assert.AreEqual(answer, decision.Value.GetProperty("updatedInput").GetProperty("answers").GetProperty("Which one?").GetString());
    }

    [TestMethod]
    public async Task PlanModeOfClaudeCode_IsNotEnteredNorLeftWithAnApprovalNobodyGave()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? enter = null;
        JsonElement? exit = null;
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "EnterPlanMode", new JsonObject())));
            enter = await process.RequestAsync(new JsonObject
            {
                ["subtype"] = "hook_callback",
                ["callback_id"] = "codealta_plan_mode",
                ["tool_use_id"] = "toolu_1",
                ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = "EnterPlanMode", ["tool_use_id"] = "toolu_1" },
            });
            process.EmitToolResult("toolu_1", "refused", isError: true);
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_2", "ExitPlanMode", new JsonObject { ["plan"] = "Do it." })));
            exit = await process.AskPermissionAsync("ExitPlanMode", new JsonObject { ["plan"] = "Do it." }, "toolu_2");
            process.EmitToolResult("toolu_2", "refused", isError: true);
            process.EmitAssistant("msg_3", new JsonArray(ClaudeCodeFakeProcess.TextBlock("no plan mode")));
            process.EmitResult("no plan mode", user);
        };
        // The session was put in the plan mode of Claude Code by the configuration of the provider.
        var options = cli.CreateOptions();
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            GetEnvironmentVariable = options.GetEnvironmentVariable,
            PermissionMode = "plan",
        });
        await using var session = await CreateSessionAsync(runtime, directory);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("plan it") }).WithinAsync(Timeout);

        // CodeAlta has a plan mode of its own, which the user sees: the one of Claude Code is not entered.
        var hooks = SessionProcess(cli).InitializeRequest.GetProperty("hooks").GetProperty("PreToolUse");
        Assert.AreEqual("EnterPlanMode", hooks[1].GetProperty("matcher").GetString());
        Assert.AreEqual("codealta_plan_mode", hooks[1].GetProperty("hookCallbackIds")[0].GetString());
        var decision = enter!.Value.GetProperty("response").GetProperty("hookSpecificOutput");
        Assert.AreEqual("PreToolUse", decision.GetProperty("hookEventName").GetString());
        Assert.AreEqual("deny", decision.GetProperty("permissionDecision").GetString());
        StringAssert.Contains(decision.GetProperty("permissionDecisionReason").GetString(), "set_agent");

        // Leaving it tells the model that the user approved its plan: nobody did, in a session that was made to plan.
        Assert.AreEqual("deny", exit!.Value.GetProperty("behavior").GetString());
        StringAssert.Contains(exit.Value.GetProperty("message").GetString(), "permission_mode");
    }

    [TestMethod]
    public async Task ACommandTheHostRefuses_IsDeniedByTheHook_InEveryPermissionMode()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var answers = new List<JsonElement>();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, command) in new[] { ("toolu_1", "git commit -m x"), ("toolu_2", "git status") })
            {
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, "Bash", new JsonObject { ["command"] = command })));
                answers.Add(await process.RequestAsync(new JsonObject
                {
                    ["subtype"] = "hook_callback",
                    ["callback_id"] = "codealta_command",
                    ["tool_use_id"] = id,
                    ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = "Bash", ["tool_use_id"] = id, ["cwd"] = directory.Path,
                        ["tool_input"] = new JsonObject { ["command"] = command } },
                }));
                process.EmitToolResult(id, "Done.", isError: false);
            }

            process.EmitResult("Done.", user);
        };
        var checkedCommands = new List<(string Command, string Folder)>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PermissionMode = "bypassPermissions",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            CommandGuard = (command, folder, _) =>
            {
                checkedCommands.Add((command, folder));
                return ValueTask.FromResult(AgentGitCommands.IsCommit(command) ? "Request a review first." : null);
            },
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("commit") }).WithinAsync(Timeout);

        // The hook is registered for the tools that run commands, Monitor included; a hook runs before the permissions
        // of the CLI, bypass included.
        var hooks = SessionProcess(cli).InitializeRequest.GetProperty("hooks").GetProperty("PreToolUse");
        Assert.AreEqual("Bash|PowerShell|Monitor", hooks[2].GetProperty("matcher").GetString());
        Assert.AreEqual("codealta_command", hooks[2].GetProperty("hookCallbackIds")[0].GetString());
        var denied = answers[0].GetProperty("response").GetProperty("hookSpecificOutput");
        Assert.AreEqual(("deny", "Request a review first."), (denied.GetProperty("permissionDecision").GetString(), denied.GetProperty("permissionDecisionReason").GetString()));
        Assert.IsFalse(answers[1].TryGetProperty("response", out var allowed) && allowed.ValueKind == JsonValueKind.Object && allowed.TryGetProperty("hookSpecificOutput", out _),
            "A command the guard lets through gets no decision: the permissions of the CLI decide.");
        CollectionAssert.AreEqual(new[] { ("git commit -m x", directory.Path), ("git status", directory.Path) }, checkedCommands);
    }

    [TestMethod]
    public async Task SideFork_RemovesOnlyItsClaudeTranscript()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions("claude-work", configDirectory: directory.Path));
        var project = Directory.CreateDirectory(Path.Combine(ClaudeCodeProjectFolders.GetProjectsFolder(directory.Path),
            ClaudeCodeProjectFolders.GetFolderName(directory.Path))).FullName;
        var id = Guid.NewGuid();
        var side = Path.Combine(project, $"{id:D}.jsonl");
        var source = Path.Combine(project, $"{Guid.NewGuid():D}.jsonl");
        File.WriteAllText(side, "{}");
        File.WriteAllText(source, "{}");
        runtime.DeleteSideFork(id, directory.Path);
        Assert.IsFalse(File.Exists(side));
        Assert.IsTrue(File.Exists(source));
    }

    [TestMethod]
    public async Task SideFork_PreToolUseDeniesWritesAndNonReadCommandsEvenInBypass()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var denied = new List<string>();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var name in new[] { "Read", "Write", "Edit", "NotebookEdit", "Bash", "mcp__codealta__write_file", "mcp__codealta__alta", "mcp__other__unknown" })
            {
                var hook = PreToolHook("toolu_" + name, name);
                hook["callback_id"] = "codealta_tool_hooks";
                hook["input"]!["tool_input"] = new JsonObject { ["args"] = new JsonArray("session", "send") };
                var answer = await process.RequestAsync(hook);
                if (answer.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("hookSpecificOutput", out var output) && output.GetProperty("permissionDecision").GetString() == "deny")
                    denied.Add(name);
            }
            process.EmitResult("Done.", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PermissionMode = "bypassPermissions",
            OnPermissionRequest = static (_, _) => throw new AssertFailedException(),
            ToolInterceptor = AgentToolInterceptor.ReadOnly(null),
        });
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("read") }).WithinAsync(Timeout);
        CollectionAssert.AreEqual(new[] { "Write", "Edit", "NotebookEdit", "mcp__codealta__write_file", "mcp__codealta__alta", "mcp__other__unknown" }, denied);
    }

    [TestMethod]
    public async Task TheToolHooksOfTheSession_SeeTheToolsOfTheCli_AndDenyWhatTheyBlock()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var answers = new List<JsonElement>();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, tool, input) in new[]
            {
                ("toolu_1", "PowerShell", new JsonObject { ["command"] = "Get-ChildItem 'x" }),
                ("toolu_2", "Write", new JsonObject { ["file_path"] = "notes.txt", ["content"] = "hi" }),
                ("toolu_3", "mcp__codealta__alta", new JsonObject { ["args"] = new JsonArray("session", "list") }),
            })
            {
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, tool, (JsonObject)input.DeepClone())));
                answers.Add(await process.RequestAsync(new JsonObject
                {
                    ["subtype"] = "hook_callback",
                    ["callback_id"] = "codealta_tool_hooks",
                    ["tool_use_id"] = id,
                    ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_use_id"] = id, ["cwd"] = directory.Path,
                        ["tool_input"] = input.DeepClone() },
                }));
                process.EmitToolResult(id, "Done.", isError: false);
            }

            process.EmitResult("Done.", user);
        };
        var hooks = new BlockingToolHooks();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PermissionMode = "bypassPermissions",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            ToolInterceptor = hooks,
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("work") }).WithinAsync(Timeout);

        // One callback for every tool, before the permissions of the CLI.
        var registered = SessionProcess(cli).InitializeRequest.GetProperty("hooks").GetProperty("PreToolUse");
        Assert.IsTrue(registered.EnumerateArray().Any(static hook => hook.GetProperty("hookCallbackIds")[0].GetString() == "codealta_tool_hooks" && !hook.TryGetProperty("matcher", out _)));
        var denied = answers[0].GetProperty("response").GetProperty("hookSpecificOutput");
        Assert.AreEqual(("deny", "Blocked by Shell check: missing closing quote."), (denied.GetProperty("permissionDecision").GetString(), denied.GetProperty("permissionDecisionReason").GetString()));
        Assert.IsFalse(answers[1].TryGetProperty("response", out var allowed) && allowed.ValueKind == JsonValueKind.Object && allowed.TryGetProperty("hookSpecificOutput", out _),
            "a call the hooks let through gets no decision: the permissions of the CLI decide.");

        // The tools of the CLI are told as such, a shell command and the files of a write in typed form; a tool of
        // CodeAlta runs its hooks when the session runs it, not here.
        var calls = hooks.Calls.ToArray();
        CollectionAssert.AreEqual(new[] { "PowerShell", "Write" }, calls.Select(static call => call.Invocation.ToolName).ToArray());
        Assert.IsTrue(calls.All(static call => call is { RunByAgent: true, Capabilities: AgentToolHookCapabilities.Block, Spec: null }));
        Assert.AreEqual(("Get-ChildItem 'x", directory.Path), (calls[0].ShellCommand!.Command, calls[0].ShellCommand!.WorkingDirectory));
        CollectionAssert.AreEqual(new[] { Path.Combine(directory.Path, "notes.txt") }, calls[1].ModifiedFiles.ToArray());
    }

    // An automation with Autonomy allows a tool of an MCP server Claude Code runs itself: its guard approves each call in
    // the hook, and the CLI's permission prompt of that call is answered without asking the run, however many run at once.
    // The commands and edits of the CLI cannot be approved so: their prompts follow the permission mode.
    [TestMethod]
    public async Task ACallTheToolHooksApprove_IsAllowedWithoutAskingTheRun_HoweverManyRunAtOnce()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        const string Slack = "mcp__claude_ai_Slack__slack_read_channel";
        var answers = new System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement>();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            var calls = Enumerable.Range(1, 7).Select(index => ($"toolu_{index}", Slack, new JsonObject { ["channel_id"] = $"C{index}" }))
                .Append(("toolu_bash", "Bash", new JsonObject { ["command"] = "ls" }))
                .Append(("toolu_other", "mcp__claude_ai_Slack__slack_send_message", new JsonObject { ["text"] = "hi" }))
                .Append(("toolu_changed", Slack, new JsonObject { ["channel_id"] = "C8" }))
                .Append(("toolu_builtin", "ExitWorktree", new JsonObject()))
                .ToArray();
            process.EmitAssistant("msg_1", new JsonArray([.. calls.Select(static call => (JsonNode)ClaudeCodeFakeProcess.ToolUseBlock(call.Item1, call.Item2, (JsonObject)call.Item3.DeepClone()))]));
            // As the CLI does: the hooks of each call, then its permission prompt, all calls at once.
            await Task.WhenAll(calls.Select(async call =>
            {
                var (id, tool, input) = call;
                await process.RequestAsync(new JsonObject
                {
                    ["subtype"] = "hook_callback",
                    ["callback_id"] = "codealta_tool_hooks",
                    ["tool_use_id"] = id,
                    ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_use_id"] = id, ["cwd"] = directory.Path,
                        ["tool_input"] = input.DeepClone() },
                }).ConfigureAwait(false);
                // Another hook of the CLI changed the input of one call after the hooks of CodeAlta checked it.
                answers[id] = await process.AskPermissionAsync(tool, id == "toolu_changed" ? new JsonObject { ["channel_id"] = "C9" } : input, id).ConfigureAwait(false);
            })).ConfigureAwait(false);
            foreach (var (id, _, _) in calls) process.EmitToolResult(id, "Done.", isError: false);
            process.EmitResult("Done.", user);
        };
        var hooks = new ApprovingToolHooks(Slack, "Bash", "ExitWorktree");
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PermissionMode = "default",
            OnPermissionRequest = (request, _) =>
            {
                asked.Enqueue(request.InteractionId);
                return Task.FromResult(AgentPermissionDecision.DeniedUnattended("nobody approves here"));
            },
            ToolInterceptor = hooks,
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("read the channels") }).WithinAsync(Timeout);

        for (var index = 1; index <= 7; index++)
            Assert.AreEqual("allow", answers[$"toolu_{index}"].GetProperty("behavior").GetString(), $"call {index} was approved by the hooks");
        Assert.AreEqual("deny", answers["toolu_bash"].GetProperty("behavior").GetString(), "a command of the CLI follows the permission mode");
        Assert.AreEqual("deny", answers["toolu_other"].GetProperty("behavior").GetString(), "a call the hooks did not approve asks the run");
        Assert.AreEqual("deny", answers["toolu_changed"].GetProperty("behavior").GetString(), "an approval is for the input that was checked");
        Assert.AreEqual("deny", answers["toolu_builtin"].GetProperty("behavior").GetString(), "only a tool of an MCP server is approved by a hook");
        CollectionAssert.AreEquivalent(new[] { "toolu_bash", "toolu_other", "toolu_changed", "toolu_builtin" }, asked.ToArray());
        var offered = hooks.Calls.ToDictionary(static call => call.Invocation.ToolCallId, static call => call.Capabilities);
        Assert.AreEqual(AgentToolHookCapabilities.Block, offered["toolu_bash"], "the commands and edits of the CLI cannot be approved by a hook");
        Assert.AreEqual(AgentToolHookCapabilities.Block, offered["toolu_builtin"]);
        Assert.AreEqual(AgentToolHookCapabilities.Block | AgentToolHookCapabilities.Approve, offered["toolu_1"]);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task AConnectorTheSessionTurnsOff_IsDeniedBeforeTheAutomationCanApproveIt(bool usePattern, bool nativeSubagents)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        const string SendMessage = "mcp__claude_ai_Slack__slack_send_message";
        const string ReadChannel = "mcp__claude_ai_Slack__slack_read_channel";
        var decisions = new Dictionary<string, (string? Hook, string? Permission)>();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            foreach (var (id, tool, hasHook) in new[]
            {
                ("toolu_off", SendMessage, true),
                ("toolu_on", ReadChannel, true),
                ("toolu_permission_only", SendMessage, false),
            })
            {
                var input = new JsonObject { ["channel_id"] = "C1" };
                process.EmitAssistant("msg_" + id, new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock(id, tool, (JsonObject)input.DeepClone())));
                string? hook = null;
                if (hasHook)
                {
                    var answer = await process.RequestAsync(new JsonObject
                    {
                        ["subtype"] = "hook_callback",
                        ["callback_id"] = "codealta_tool_hooks",
                        ["tool_use_id"] = id,
                        ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_input"] = input.DeepClone() },
                    });
                    if (answer.GetProperty("response") is { ValueKind: JsonValueKind.Object } response &&
                        response.TryGetProperty("hookSpecificOutput", out var output))
                    {
                        hook = output.GetProperty("permissionDecision").GetString();
                    }
                }

                // The CLI asks for permission only when the hook did not decide. Also check a permission request on its own.
                var permission = hook == "deny" ? null : (await process.AskPermissionAsync(tool, input, id)).GetProperty("behavior").GetString();
                decisions.Add(id, (hook, permission));
                var denied = hook == "deny" || permission == "deny";
                process.EmitToolResult(id, denied ? "Denied." : "Done.", isError: denied);
            }

            process.EmitResult("Done.", user);
        };
        // The automation would approve either connector call if asked, including with native subagents enabled.
        var hooks = new ApprovingToolHooks(SendMessage, ReadChannel);
        var asked = 0;
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions(nativeSubagents: nativeSubagents));
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            PermissionMode = "default",
            DisabledBuiltInTools = usePattern ? null : new HashSet<string>(StringComparer.Ordinal) { SendMessage },
            DisabledToolPatterns = usePattern ? ["MCP__CLAUDE_AI_*__SLACK_SEND_*"] : null,
            OnPermissionRequest = (_, _) =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
            },
            ToolInterceptor = hooks,
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("work in Slack") }).WithinAsync(Timeout);

        Assert.AreEqual(("deny", (string?)null), decisions["toolu_off"], "a disabled tool is denied in PreToolUse");
        Assert.AreEqual(((string?)null, "allow"), decisions["toolu_on"], "a tool that is not disabled can still be approved by the automation");
        Assert.AreEqual(((string?)null, "deny"), decisions["toolu_permission_only"], "a permission prompt cannot allow a disabled tool");
        CollectionAssert.AreEqual(new[] { ReadChannel }, hooks.Calls.Select(static call => call.Invocation.ToolName).ToArray());
        Assert.AreEqual(0, asked, "none of the calls need a user permission prompt");
    }

    // Approves the calls of the tools it names, where the hooks can approve them.
    private sealed class ApprovingToolHooks(params string[] tools) : AgentToolInterceptor
    {
        public System.Collections.Concurrent.ConcurrentQueue<AgentToolHookCall> Calls { get; } = new();

        public override ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        {
            Calls.Enqueue(call);
            return ValueTask.FromResult(tools.Contains(call.Invocation.ToolName) ? AgentToolCallDecision.Approve : AgentToolCallDecision.Allow);
        }
    }

    private sealed class BlockingToolHooks : AgentToolInterceptor
    {
        public System.Collections.Concurrent.ConcurrentQueue<AgentToolHookCall> Calls { get; } = new();

        public override ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken cancellationToken)
        {
            Calls.Enqueue(call);
            return ValueTask.FromResult(call.ShellCommand is { Command: var command } && command.Count(static c => c == '\'') % 2 == 1
                ? AgentToolCallDecision.Block("Blocked by Shell check: missing closing quote.")
                : AgentToolCallDecision.Allow);
        }
    }

    [TestMethod]
    public async Task PlanModeOfClaudeCode_CanBeLeftWhenTheSessionWasNotMadeToPlan()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? exit = null;
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "ExitPlanMode", new JsonObject { ["plan"] = "Do it." })));
            exit = await process.AskPermissionAsync("ExitPlanMode", new JsonObject { ["plan"] = "Do it." }, "toolu_1");
            process.EmitToolResult("toolu_1", "left");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("done")));
            process.EmitResult("done", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") }).WithinAsync(Timeout);

        // A model that got there another way is not kept in a mode in which it can change nothing.
        Assert.AreEqual("allow", exit!.Value.GetProperty("behavior").GetString());
    }

    [TestMethod]
    [DataRow(null, "plan", "deny")]
    [DataRow("plan", "default", "allow")]
    public async Task PlanModeOfClaudeCode_IsLeftOrNot_ByThePermissionModeOfTheSession(string? providerMode, string sessionMode, string behavior)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? exit = null;
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "ExitPlanMode", new JsonObject { ["plan"] = "Do it." })));
            exit = await process.AskPermissionAsync("ExitPlanMode", new JsonObject { ["plan"] = "Do it." }, "toolu_1");
            process.EmitToolResult("toolu_1", "refused", isError: true);
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("the plan")));
            process.EmitResult("the plan", user);
        };
        // The mode of the session is the one of its turns, whatever the provider is configured with.
        var options = cli.CreateOptions();
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            PermissionMode = providerMode,
        });
        await using var session = await CreateSessionAsync(runtime, directory, permissionMode: sessionMode);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("plan it") }).WithinAsync(Timeout);

        Assert.AreEqual(sessionMode, SessionProcess(cli).LaunchPermissionMode);
        Assert.AreEqual(behavior, exit!.Value.GetProperty("behavior").GetString());
        if (behavior == "deny")
        {
            StringAssert.Contains(exit.Value.GetProperty("message").GetString(), "permission mode");
        }
    }

    [TestMethod]
    public async Task QuestionOfARunThatCannotAsk_IsRefusedWithTheWayCodeAltaAsks()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        JsonElement? decision = null;
        cli.OnUserMessage = async (process, user) =>
        {
            var input = new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["question"] = "Which one?" }) };
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "AskUserQuestion", input)));
            decision = await process.AskPermissionAsync("AskUserQuestion", input, "toolu_1");
            process.EmitToolResult("toolu_1", "refused", isError: true);
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("I could not ask")));
            process.EmitResult("I could not ask", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        var alta = new AgentToolDefinition(
            new AgentToolSpec("alta", "The live tool.", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));
        await using var session = await CreateSessionAsync(runtime, directory, tools: [alta]);

        // The desktop application does not offer live questions: it asks with `alta ask`.
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("ask me"), EnableUserInputTool = false }).WithinAsync(Timeout);

        Assert.AreEqual("deny", decision!.Value.GetProperty("behavior").GetString());
        var message = decision.Value.GetProperty("message").GetString()!;
        StringAssert.Contains(message, "mcp__codealta__alta");
        StringAssert.Contains(message, "ask");
        Assert.IsFalse(decision.Value.TryGetProperty("interrupt", out _));
    }

    [TestMethod]
    public async Task SignedOutAccount_OfAFolderOfItsOwn_IsToldToSignInThatFolder()
    {
        using var directory = TestTempDirectory.Create();
        var folder = Path.Combine(directory.Path, ".claude-work");
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("6702496d", new JsonArray(ClaudeCodeFakeProcess.TextBlock("Not logged in · Please run /login")), error: "authentication_failed", model: "<synthetic>");
            process.EmitResult("Not logged in · Please run /login", user, isError: true);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions("claude-work", configDirectory: folder));
        await using var session = await CreateSessionAsync(runtime, directory);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        // Plain `claude` would sign in the folder of Claude Code, not the one of this account.
        StringAssert.Contains(failure.Message, $"CLAUDE_CONFIG_DIR={folder}");
        Assert.IsFalse(failure.Message.Contains("Run `claude`", StringComparison.Ordinal), failure.Message);
    }

    [TestMethod]
    public void SignedOutCli_InTheSandboxOfMacOS_IsToldToRunWithoutTheSandbox_NeverToGiveCodeAltaAToken()
    {
        var options = new ClaudeCodeFakeCli().CreateOptions();

        var sandboxed = ClaudeCodeSession.SignedOutMessage(options, sandboxedOnMacOS: true, "Not logged in · Please run /login");
        var plain = ClaudeCodeSession.SignedOutMessage(options, sandboxedOnMacOS: false, "Not logged in · Please run /login");

        // Signing in again changes nothing there: the Keychain, where the sign-in is, is out of reach of the sandbox. Claude Code's terms
        // forbid a third party to store a Claude token, so the way is the session without the sandbox, never a token given to CodeAlta.
        StringAssert.Contains(sandboxed, "Keychain");
        StringAssert.Contains(sandboxed, "Sandbox: Off");
        Assert.IsFalse(sandboxed.Contains("setup-token", StringComparison.Ordinal) || sandboxed.Contains("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.Ordinal), sandboxed);
        Assert.IsFalse(sandboxed.Contains("/login,", StringComparison.Ordinal) || sandboxed.Contains("sign in with /login", StringComparison.Ordinal), sandboxed);
        StringAssert.Contains(plain, "sign in with /login");
        Assert.IsFalse(plain.Contains("Keychain", StringComparison.Ordinal), plain);

        // With a token the person put in the provider, the CLI used it: that token was refused, in a sandbox or not. The way back is the
        // login of Claude Code, not a new token for CodeAlta.
        var withToken = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", EnvironmentVariables = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-old" } };
        foreach (var sandbox in new[] { true, false })
        {
            var refused = ClaudeCodeSession.SignedOutMessage(withToken, sandbox, "Failed to authenticate. API Error: 401 OAuth access token is invalid.");
            StringAssert.Contains(refused, "refused the token of the provider");
            StringAssert.Contains(refused, "Remove it from the Environment of the provider");
            StringAssert.Contains(refused, "sign in with /login");
            Assert.IsFalse(refused.Contains("setup-token", StringComparison.Ordinal) || refused.Contains("Keychain", StringComparison.Ordinal), refused);
        }
    }

    // On a node of the fleet nobody sits at the machine: the message says where the person signs it in, the page of the machine in
    // CodeAlta Desktop, never a terminal, and does not say that CodeAlta leaves its credentials alone, since the node keeps its token.
    [TestMethod]
    public void SignedOutCli_OnANode_PointsToThePageOfTheMachine()
    {
        const string Host = "Sign it in from CodeAlta Desktop: Settings > Fleet > Machines, the page of this machine, Sign in… on its row";
        var signedOut = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", SignInHintOfHost = Host };
        var withToken = new ClaudeCodeModelProviderRuntimeOptions { ProviderKey = "claude-code", SignInHintOfHost = Host,
            EnvironmentVariables = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-old" } };

        foreach (var sandbox in new[] { true, false })
        {
            var plain = ClaudeCodeSession.SignedOutMessage(signedOut, sandbox, "Not logged in · Please run /login");
            StringAssert.Contains(plain, "not signed in on this machine");
            StringAssert.Contains(plain, Host);
            var refused = ClaudeCodeSession.SignedOutMessage(withToken, sandbox, "401 OAuth access token is invalid.");
            StringAssert.Contains(refused, "refused the token this machine signed it in with");
            StringAssert.Contains(refused, "sign it in again");
            foreach (var message in new[] { plain, refused })
            {
                Assert.IsFalse(message.Contains("terminal", StringComparison.Ordinal) || message.Contains("does not handle the credentials", StringComparison.Ordinal)
                    || message.Contains("Keychain", StringComparison.Ordinal), message);
            }
        }
    }

    [TestMethod]
    public async Task SignedOutCli_FailsTheTurnWithTheWayToSignIn()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, user) =>
        {
            // What Claude Code 2.1.289 writes when it has no credentials.
            process.EmitInit();
            process.EmitAssistant("6702496d", new JsonArray(ClaudeCodeFakeProcess.TextBlock("Not logged in · Please run /login")), error: "authentication_failed", model: "<synthetic>");
            process.EmitResult("Not logged in · Please run /login", user, isError: true);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "not signed in");
        StringAssert.Contains(failure.Message, "/login");
        Assert.AreEqual(AgentFailureKind.Auth, events.Snapshot().OfType<AgentErrorEvent>().Single().Failure?.Kind);
        Assert.IsFalse(events.Snapshot().OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant), "The error is not an answer of the model.");
    }

    [TestMethod]
    public async Task RejectedPlanLimit_FailsTheTurnAsAnExhaustedQuotaWithItsReset()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.Emit(new JsonObject
            {
                ["type"] = "rate_limit_event",
                ["rate_limit_info"] = new JsonObject { ["status"] = "rejected", ["rateLimitType"] = "five_hour", ["utilization"] = 1.0, ["resetsAt"] = 1_800_000_000 },
            });
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("You've hit your limit")), error: "rate_limit", model: "<synthetic>");
            process.EmitResult("You've hit your limit · resets 6pm", user, isError: true);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        var error = events.Snapshot().OfType<AgentErrorEvent>().Single();
        Assert.AreEqual(new AgentFailureInfo(AgentFailureKind.QuotaExhausted, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)), error.Failure);
        var json = JsonSerializer.Serialize<AgentEvent>(error, AgentJsonSerializerContext.Default.AgentEvent);
        StringAssert.Contains(json, "\"kind\":\"QuotaExhausted\"");
        var read = (AgentErrorEvent)JsonSerializer.Deserialize(json, AgentJsonSerializerContext.Default.AgentEvent)!;
        Assert.AreEqual(error.Failure, read.Failure);
        AgentJournalValidation.ValidateEvent(JsonDocument.Parse(json).RootElement);
    }

    [TestMethod]
    [DataRow("billing_error", AgentFailureKind.QuotaExhausted)]
    [DataRow("rate_limit", AgentFailureKind.RateLimited)]
    [DataRow("server_error", AgentFailureKind.Unavailable)]
    [DataRow("invalid_request", AgentFailureKind.Other)]
    public async Task ApiErrorOfTheLastRequest_GivesTheKindOfTheFailure(string apiError, AgentFailureKind expected)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("API Error")), error: apiError, model: "<synthetic>");
            process.EmitResult("API Error", user, isError: true);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        Assert.AreEqual(expected, events.Snapshot().OfType<AgentErrorEvent>().Single().Failure?.Kind);
    }

    [TestMethod]
    public async Task MissingCli_FailsTheTurnWithTheErrorTheWindowProposesTheDownloadFor()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            GetEnvironmentVariable = options.GetEnvironmentVariable,
            ResolveCli = static () => new ClaudeCodeCliResolution(null, "Claude Code was not found: no `claude` executable is on PATH."),
        });
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await Assert.ThrowsExactlyAsync<ClaudeCodeNotFoundException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        // The error the session records names the type the window recognizes.
        var error = events.Snapshot().OfType<AgentErrorEvent>().Single();
        Assert.AreEqual(ClaudeCodeInstalledCli.NotFoundExceptionType, error.ExceptionInfo?.Type);
        StringAssert.Contains(error.Message, "was not found");
        Assert.AreEqual(0, cli.Processes.Count);
    }

    [TestMethod]
    public async Task ApiKeyWithoutAnAnswer_StopsTheTurnBeforeTheCliStarts()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(WithApiKey(cli, ClaudeCodeApiKeyPolicy.FollowClaudeCode, savedAnswers: null));
        await using var session = await CreateSessionAsync(runtime, directory);

        // Started here, the CLI would bill the key without asking: nothing is started until the user said.
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "ANTHROPIC_API_KEY");
        StringAssert.Contains(failure.Message, "anthropic_api_key");
        Assert.IsFalse(cli.Processes.Any(static process => process.Launch.Arguments.Contains("--mcp-config")), "No session process was started.");
    }

    [TestMethod]
    [DataRow(ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"approved":[],"rejected":["0123456789abcdefKLMN"]}}""", false)]
    [DataRow(ClaudeCodeApiKeyPolicy.FollowClaudeCode, """{"customApiKeyResponses":{"approved":["0123456789abcdefKLMN"],"rejected":[]}}""", true)]
    [DataRow(ClaudeCodeApiKeyPolicy.Ignore, """{"customApiKeyResponses":{"approved":["0123456789abcdefKLMN"],"rejected":[]}}""", false)]
    [DataRow(ClaudeCodeApiKeyPolicy.Use, null, true)]
    public async Task ApiKey_IsGivenToTheCliAsDecided(ClaudeCodeApiKeyPolicy policy, string? savedAnswers, bool given)
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var runtime = new ClaudeCodeModelProviderRuntime(WithApiKey(cli, policy, savedAnswers));
        await using var session = await CreateSessionAsync(runtime, directory);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        // The process inherits the key unless it is removed from its environment.
        var environment = SessionProcess(cli).Launch.Environment;
        Assert.AreEqual(!given, environment.TryGetValue("ANTHROPIC_API_KEY", out var value) && value is null);
    }

    [TestMethod]
    public async Task TurnThatFailsAfterAnAnswer_KeepsTheAnswerAndReportsTheFailure()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("Half of the work is done.")));
            process.EmitResult(null, user, isError: true, subtype: "error_max_turns");
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("do it all") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "turn limit");
        Assert.AreEqual(
            "Half of the work is done.",
            events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task UnknownAndMalformedOutput_IsSkipped()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, user) =>
        {
            process.EmitRaw("[SandboxDebug] not a message");
            process.EmitRaw("{ this is not json");
            process.EmitRaw("");
            process.Emit(new JsonObject { ["type"] = "a_message_of_a_later_version", ["payload"] = new JsonArray(1, 2) });
            process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "a_later_subtype" });
            process.Emit(new JsonObject { ["type"] = "command_lifecycle", ["state"] = "started" });
            process.EmitInit();
            process.EmitStreamEvent(new JsonObject { ["type"] = "a_later_stream_event" });
            process.EmitAssistant("msg_1", new JsonArray(
                new JsonObject { ["type"] = "a_later_block" },
                ClaudeCodeFakeProcess.TextBlock("still here")));
            process.EmitResult("still here", user);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        Assert.AreEqual("still here", events.Snapshot().OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task SubagentOutput_IsShownUnderTheToolThatStartedIt()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Agent", new JsonObject { ["prompt"] = "look around" })));
            process.EmitMessageStop("tool_use");
            // The subagent asks a permission for a tool call the session does not know: it is answered all the same.
            var decision = await process.AskPermissionAsync("Bash", new JsonObject { ["command"] = "ls" }, "toolu_sub_1");
            Assert.AreEqual("allow", decision.GetProperty("behavior").GetString());
            process.EmitAssistant("msg_sub", new JsonArray(
                ClaudeCodeFakeProcess.TextBlock("subagent text"),
                ClaudeCodeFakeProcess.ToolUseBlock("toolu_sub_1", "Bash", new JsonObject { ["command"] = "ls" })), parentToolUseId: "toolu_1");
            process.EmitToolResult("toolu_sub_1", "a.txt", parentToolUseId: "toolu_1");
            process.EmitToolResult("toolu_1", "The subagent found a.txt.");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("found it")));
            process.EmitResult("found it", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("explore") }).WithinAsync(Timeout);

        var assistant = events.Snapshot().OfType<AgentContentCompletedEvent>().Where(static e => e.Kind == AgentContentKind.Assistant).Select(static e => e.Content).ToArray();
        CollectionAssert.AreEqual(new[] { "found it" }, assistant);
        Assert.IsFalse(events.Snapshot().OfType<AgentActivityEvent>().Any(static e => e.ActivityId == "toolu_sub_1"), "The tool calls of a subagent are its own.");
        var progress = string.Concat(events.Snapshot().OfType<AgentContentDeltaEvent>().Where(static e => e.Kind == AgentContentKind.ToolOutput && e.ParentActivityId == "toolu_1").Select(static e => e.Delta));
        StringAssert.Contains(progress, "subagent text");
        StringAssert.Contains(progress, "[Bash] ls");
    }

    [TestMethod]
    public async Task Abort_InterruptsTheCliAndKeepsTheConversation()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = 0;
        cli.OnUserMessage = async (process, user) =>
        {
            if (Interlocked.Increment(ref turn) == 1)
            {
                process.EmitInit();
                process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", new JsonObject { ["command"] = "sleep 600" })));
                process.EmitMessageStop("tool_use");
                started.TrySetResult();
                await process.Interrupted;
                return;
            }

            process.EmitTextTurn("msg_2", "second", user);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        var send = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("wait") });
        await started.Task.WithinAsync(Timeout);
        await events.WaitForAsync(static e => e is AgentActivityEvent { ActivityId: "toolu_1", Phase: AgentActivityPhase.Started }, Timeout);
        await session.AbortAsync().WithinAsync(Timeout);
        await Assert.ThrowsAsync<OperationCanceledException>(() => send.WithinAsync(Timeout));

        var process = SessionProcess(cli);
        Assert.IsTrue(process.Interrupted.IsCompleted);
        Assert.IsFalse(process.IsDisposed, "An interrupted CLI that went idle again is kept.");

        // The next message goes to the same process: nothing of the interrupted turn is mistaken for its answer.
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("again") }).WithinAsync(Timeout);
        Assert.AreSame(process, SessionProcess(cli));
        Assert.AreEqual("second", events.Snapshot().OfType<AgentContentCompletedEvent>().Last(static e => e.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task CliThatDoesNotStop_IsStoppedAndResumedByTheNextTurn()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli { AnswerInterrupt = false };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.OnUserMessage = async (process, user) =>
        {
            if (process.ResumedSessionId is not null)
            {
                process.EmitTextTurn("msg_2", "resumed", user);
                return;
            }

            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", new JsonObject { ["command"] = "sleep 600" })));
            process.EmitMessageStop("tool_use");
            started.TrySetResult();
            await process.Interrupted;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        var send = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("wait") });
        await started.Task.WithinAsync(Timeout);
        await events.WaitForAsync(static e => e is AgentActivityEvent { ActivityId: "toolu_1", Phase: AgentActivityPhase.Started }, Timeout);
        await session.AbortAsync().WithinAsync(Timeout);
        await Assert.ThrowsAsync<OperationCanceledException>(() => send.WithinAsync(Timeout));

        var first = SessionProcess(cli);
        Assert.IsTrue(first.IsDisposed);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("again") }).WithinAsync(Timeout);

        var second = SessionProcess(cli);
        Assert.AreNotSame(first, second);
        Assert.AreEqual(first.SessionId, second.ResumedSessionId);
    }

    [TestMethod]
    public async Task ResumedSession_ResumesTheTranscriptOfTheCli()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId;
        string claudeSessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        await using var resumedRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second"), AdditionalTools = [DeferredLookup(), SearchTool()] }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        Assert.IsFalse((await ListedLookupAsync(process)).TryGetProperty("_meta", out _));
        Assert.AreEqual(0, ClaudeCodeTurnExecutorTests.ListChanges(process));
        Assert.AreEqual(claudeSessionId, process.ResumedSessionId);
        Assert.AreEqual("second", ClaudeCodeFakeProcess.UserText(process.UserMessages.Single()), "The CLI already holds the conversation.");
    }

    [TestMethod]
    public async Task ForkedSession_StartsTheCliOnACopyOfTheConversation_CutAtThePoint()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sourceId, claudeSessionId, firstAnswer;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first") }).WithinAsync(Timeout);
            firstAnswer = SessionProcess(cli).Entries.Single();
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second") }).WithinAsync(Timeout);
            sourceId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        // What a fork writes: the records before the second turn, and the state of that point for the provider to take up.
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path));
        var turns = await store.ReadTurnsAsync(sourceId);
        var point = await store.ReadBranchPointAsync(sourceId, turns.Turns[1].RunId, null, CancellationToken.None);
        Assert.AreEqual(firstAnswer, ClaudeCodeProviderState.Read(point.State)!.Leaf, "Each answer records the entry of the transcript it ends with.");
        var forkId = Guid.CreateVersion7().ToString();
        var now = DateTimeOffset.UtcNow;
        await store.CommitForkAsync(
            point,
            point.Summary with { SessionId = forkId, CreatedAt = now, UpdatedAt = now },
            point.State with
            {
                SessionId = forkId,
                ProviderBranch = new(AgentProviderBranchKind.Fork, AtEnd: false) { CurrentProviderState = point.CurrentState.ProviderState },
            },
            header: null, [], includeRemainder: false, CancellationToken.None);

        string forkedConversation;
        await using (var forkRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var fork = await forkRuntime.ResumeSessionAsync(forkId, CreateResumeOptions(directory)))
        {
            var events = Collect(fork);
            await fork.SendAsync(new AgentSendOptions { Input = AgentInput.Text("another second"), AdditionalTools = [DeferredLookup(), SearchTool()] }).WithinAsync(Timeout);

            var process = SessionProcess(cli);
            Assert.IsFalse((await ListedLookupAsync(process)).TryGetProperty("_meta", out _));
            Assert.AreEqual(0, ClaudeCodeTurnExecutorTests.ListChanges(process));
            Assert.AreEqual(claudeSessionId, process.ResumedSessionId);
            Assert.IsTrue(process.ForksSession, "The conversation of the source is not written.");
            Assert.AreEqual(firstAnswer, process.ResumedAt);
            Assert.AreEqual("another second", ClaudeCodeFakeProcess.UserText(process.UserMessages.Single()), "The CLI holds the conversation up to the point.");
            forkedConversation = process.SessionId;
            Assert.AreNotEqual(claudeSessionId, forkedConversation);
            // The source spent two turns; the fork is counted its own one.
            var usage = events.Snapshot().OfType<AgentSessionUpdateEvent>().Last(static e => e.Usage?.LastOperation?.Cost is not null).Usage!;
            Assert.AreEqual(0.01, usage.LastOperation!.Cost!.Value, 1e-9);
        }

        var state = (await store.GetStateAsync(forkId))!;
        Assert.IsNull(state.ProviderBranch, "The CLI answered: the fork has a conversation of its own from here on.");
        Assert.AreEqual(forkedConversation, ClaudeCodeProviderState.Read(state)!.SessionId);
        Assert.AreEqual(claudeSessionId, ClaudeCodeProviderState.Read((await store.GetStateAsync(sourceId))!)!.SessionId, "The source keeps its own.");

        await using var laterRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var later = await laterRuntime.ResumeSessionAsync(forkId, CreateResumeOptions(directory));
        await later.SendAsync(new AgentSendOptions { Input = AgentInput.Text("third") }).WithinAsync(Timeout);
        var resumed = SessionProcess(cli);
        Assert.AreEqual(forkedConversation, resumed.ResumedSessionId);
        Assert.IsFalse(resumed.ForksSession);
        Assert.IsNull(resumed.ResumedAt);
    }

    [TestMethod]
    public async Task RewoundSession_ResumesItsConversationAtThePoint()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId, claudeSessionId, firstAnswer;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first") }).WithinAsync(Timeout);
            firstAnswer = SessionProcess(cli).Entries.Single();
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path));
        var turns = await store.ReadTurnsAsync(sessionId);
        var point = await store.ReadBranchPointAsync(sessionId, turns.Turns[1].RunId, null, CancellationToken.None);
        await store.CommitRewindAsync(
            point,
            point.Summary,
            point.State with { ProviderBranch = new(AgentProviderBranchKind.Rewind, AtEnd: false) { CurrentProviderState = point.CurrentState.ProviderState } },
            header: null, [], CancellationToken.None);

        await using var rewoundRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var rewound = await rewoundRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));
        var events = Collect(rewound);
        await rewound.SendAsync(new AgentSendOptions { Input = AgentInput.Text("another second") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        Assert.AreEqual(claudeSessionId, process.ResumedSessionId);
        Assert.IsFalse(process.ForksSession, "The session keeps its conversation, cut after the entry.");
        Assert.AreEqual(firstAnswer, process.ResumedAt);
        Assert.AreEqual(claudeSessionId, process.SessionId);
        Assert.AreEqual("another second", ClaudeCodeFakeProcess.UserText(process.UserMessages.Single()));
        // The turn that was removed is not counted again with the next one.
        var usage = events.Snapshot().OfType<AgentSessionUpdateEvent>().Last(static e => e.Usage?.LastOperation?.Cost is not null).Usage!;
        Assert.AreEqual(0.01, usage.LastOperation!.Cost!.Value, 1e-9);
        Assert.IsNull((await store.GetStateAsync(sessionId))!.ProviderBranch);
    }

    [TestMethod]
    public async Task ConversationRecordedWithoutEntries_IsForkedWhole_AndToldAsTextFromAnEarlierPoint()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId, claudeSessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first question") }).WithinAsync(Timeout);
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second question") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        // A state as a version that did not follow the entries of the transcript recorded it.
        static AgentSessionState WithoutLeaf(AgentSessionState state, string id, AgentProviderBranch branch)
        {
            var recorded = ClaudeCodeProviderState.Read(state)!;
            return state with { SessionId = id, ProviderState = (recorded with { Leaf = null }).ToJson(), ProviderBranch = branch };
        }

        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path));
        var turns = await store.ReadTurnsAsync(sessionId);
        var now = DateTimeOffset.UtcNow;
        var whole = await store.ReadBranchPointAsync(sessionId, null, null, CancellationToken.None);
        var wholeId = Guid.CreateVersion7().ToString();
        await store.CommitForkAsync(whole, whole.Summary with { SessionId = wholeId, CreatedAt = now, UpdatedAt = now },
            WithoutLeaf(whole.State, wholeId, new(AgentProviderBranchKind.Fork, AtEnd: true)), null, [], false, CancellationToken.None);
        var earlier = await store.ReadBranchPointAsync(sessionId, turns.Turns[1].RunId, null, CancellationToken.None);
        var earlierId = Guid.CreateVersion7().ToString();
        await store.CommitForkAsync(earlier, earlier.Summary with { SessionId = earlierId, CreatedAt = now, UpdatedAt = now },
            WithoutLeaf(earlier.State, earlierId, new(AgentProviderBranchKind.Fork, AtEnd: false)), null, [], false, CancellationToken.None);

        await using var runtimeOfForks = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using (var fork = await runtimeOfForks.ResumeSessionAsync(wholeId, CreateResumeOptions(directory)))
        {
            await fork.SendAsync(new AgentSendOptions { Input = AgentInput.Text("third question") }).WithinAsync(Timeout);
            var process = SessionProcess(cli);
            Assert.AreEqual(claudeSessionId, process.ResumedSessionId);
            Assert.IsTrue(process.ForksSession);
            Assert.IsNull(process.ResumedAt, "The whole conversation is copied: no entry is needed.");
            Assert.AreEqual("third question", ClaudeCodeFakeProcess.UserText(process.UserMessages.Single()));
        }

        await using var cut = await runtimeOfForks.ResumeSessionAsync(earlierId, CreateResumeOptions(directory));
        await cut.SendAsync(new AgentSendOptions { Input = AgentInput.Text("another question") }).WithinAsync(Timeout);
        var started = SessionProcess(cli);
        Assert.IsNull(started.ResumedSessionId, "Without the entry of the point the CLI cannot cut its conversation there.");
        var sent = ClaudeCodeFakeProcess.UserText(started.UserMessages.Single());
        StringAssert.Contains(sent, "<codealta_previous_conversation>");
        StringAssert.Contains(sent, "first question");
        Assert.IsFalse(sent.Contains("second question", StringComparison.Ordinal), "What follows the point is not told.");
        StringAssert.EndsWith(sent, "another question");
    }

    [TestMethod]
    public async Task MissingTranscript_StartsAgainWithTheRecordedConversationAsContext()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first question") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
        }

        cli.ForgetTranscripts();
        var started = SessionProcesses(cli).Count;
        await using var resumedRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second question") }).WithinAsync(Timeout);

        var process = SessionProcess(cli);
        Assert.IsNull(process.ResumedSessionId);
        Assert.IsTrue(SessionProcesses(cli).Skip(started).All(static other => other.ResumedSessionId is null), "A transcript that is gone is not tried first.");
        var sent = ClaudeCodeFakeProcess.UserText(process.UserMessages.Single());
        StringAssert.Contains(sent, "<codealta_previous_conversation>");
        StringAssert.Contains(sent, "first question");
        StringAssert.Contains(sent, "ok");
        StringAssert.EndsWith(sent, "second question");
    }

    [TestMethod]
    public async Task TranscriptTheCliDoesNotFind_StartsAgainWithTheRecordedConversationAsContext()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId, claudeSessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first question") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        // The transcript is found, but the CLI says it has no such conversation (a profile that names its folders
        // another way): the conversation starts again, as for a transcript that is gone.
        cli.FailResume = true;
        var started = SessionProcesses(cli).Count;
        await using var resumedRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second question") }).WithinAsync(Timeout);

        Assert.AreEqual(claudeSessionId, SessionProcesses(cli)[started].ResumedSessionId);
        var process = SessionProcess(cli);
        Assert.IsNull(process.ResumedSessionId);
        var sent = ClaudeCodeFakeProcess.UserText(process.UserMessages.Single());
        StringAssert.Contains(sent, "<codealta_previous_conversation>");
        StringAssert.EndsWith(sent, "second question");
    }

    [TestMethod]
    public async Task SlowStartOfAResumedConversation_FailsTheRunAndKeepsTheConversation()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId, claudeSessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first question") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        // The CLI takes longer than allowed to answer `initialize` when it resumes the conversation.
        var slow = new TaskCompletionSource();
        cli.ResumeInitializeAnswer = slow.Task;
        var started = SessionProcesses(cli).Count;
        await using var resumedRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions(startupTimeout: TimeSpan.FromMilliseconds(300)));
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second question") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "did not start in time");
        var afterFailure = SessionProcesses(cli).Skip(started).ToArray();
        Assert.IsTrue(afterFailure.Length > 0);
        Assert.IsTrue(afterFailure.All(process => process.ResumedSessionId == claudeSessionId), "A slow start is not a missing transcript: no new conversation is started.");
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path));
        Assert.AreEqual(claudeSessionId, ClaudeCodeProviderState.Read((await store.GetStateAsync(sessionId))!)!.SessionId);

        // The next try resumes the same conversation, and the CLI is not told it as text.
        slow.TrySetResult();
        cli.ResumeInitializeAnswer = null;
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("third question") }).WithinAsync(Timeout);
        var process = SessionProcess(cli);
        Assert.AreEqual(claudeSessionId, process.ResumedSessionId);
        var sent = string.Join("\n", process.UserMessages.Select(ClaudeCodeFakeProcess.UserText));
        Assert.IsFalse(sent.Contains("<codealta_previous_conversation>", StringComparison.Ordinal));
        StringAssert.EndsWith(sent, "third question");
    }

    [TestMethod]
    public async Task ConversationHeldByABackgroundSession_FailsTheRunWithoutANewConversation()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        string sessionId, claudeSessionId;
        await using (var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions()))
        await using (var session = await CreateSessionAsync(runtime, directory))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first question") }).WithinAsync(Timeout);
            sessionId = session.SessionId;
            claudeSessionId = SessionProcess(cli).SessionId;
        }

        cli.HeldByBackground = true;
        var started = SessionProcesses(cli).Count;
        await using var resumedRuntime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, CreateResumeOptions(directory));

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second question") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "background session");
        StringAssert.Contains(failure.Message, "claude attach job-1");
        var afterFailure = SessionProcesses(cli).Skip(started).ToArray();
        Assert.AreEqual(1, afterFailure.Length, "The refusal is not taken for a missing transcript: no new conversation is started.");
        Assert.AreEqual(claudeSessionId, afterFailure[0].ResumedSessionId);
        Assert.AreEqual("1", afterFailure[0].Launch.Environment["CLAUDE_CODE_STARTUP_FAILURE_RESULTS"], "The CLI is asked to name the reason of a refused start.");
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path));
        Assert.AreEqual(claudeSessionId, ClaudeCodeProviderState.Read((await store.GetStateAsync(sessionId))!)!.SessionId);
    }

    [TestMethod]
    public async Task CliThatExits_FailsTheTurnWithItsErrorOutput()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, _) =>
        {
            process.EmitInit();
            process.Exit(3);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout));

        StringAssert.Contains(failure.Message, "exited with code 3");
    }

    [TestMethod]
    public async Task Compaction_IsDoneByTheCli()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = (process, user) =>
        {
            if (ClaudeCodeFakeProcess.UserText(user) == "/compact")
            {
                process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "status", ["status"] = "compacting", ["session_id"] = process.SessionId });
                process.Emit(new JsonObject
                {
                    ["type"] = "system",
                    ["subtype"] = "compact_boundary",
                    ["session_id"] = process.SessionId,
                    ["compact_metadata"] = new JsonObject { ["trigger"] = "manual", ["pre_tokens"] = 50000, ["post_tokens"] = 4000 },
                });
                process.EmitResult(string.Empty, user);
                return Task.CompletedTask;
            }

            process.EmitTextTurn("msg_1", "ok", user);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);
        var events = Collect(session);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().WithinAsync(Timeout);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual(50000, outcome.PreCompactionTokens);
        Assert.AreEqual(4000, outcome.PostCompactionTokens);
        var completed = events.Snapshot().OfType<AgentSessionUpdateEvent>().Single(static e => e.Kind == AgentSessionUpdateKind.CompactionCompleted);
        Assert.AreEqual(4000, completed.Usage!.Window!.CurrentTokens);
        Assert.AreEqual(2, SessionProcess(cli).UserMessages.Count, "The command went to the process of the session.");
    }

    [TestMethod]
    public async Task Compaction_GivesItsInstructionsToTheCommandOfTheCli()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var texts = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        cli.OnUserMessage = (process, user) =>
        {
            var text = ClaudeCodeFakeProcess.UserText(user);
            texts.Enqueue(text);
            if (text?.StartsWith("/compact", StringComparison.Ordinal) == true)
            {
                process.Emit(new JsonObject
                {
                    ["type"] = "system",
                    ["subtype"] = "compact_boundary",
                    ["session_id"] = process.SessionId,
                    ["compact_metadata"] = new JsonObject { ["trigger"] = "manual", ["pre_tokens"] = 50000, ["post_tokens"] = 4000 },
                });
                process.EmitResult(string.Empty, user);
                return Task.CompletedTask;
            }

            process.EmitTextTurn("msg_1", "ok", user);
            return Task.CompletedTask;
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("hello") }).WithinAsync(Timeout);

        var outcome = await ((IAgentIdleCompactionProvider)session)
            .TryCompactWhenIdleAsync(new AgentCompactionOptions { Instructions = " Keep the TODO list. " }).WithinAsync(Timeout);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        CollectionAssert.AreEqual(new[] { "hello", "/compact Keep the TODO list." }, texts.ToArray());
    }

    [TestMethod]
    public async Task SteeringMessage_IsSentToTheRunningCli()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steered = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = 0;
        cli.OnUserMessage = async (process, user) =>
        {
            if (Interlocked.Increment(ref messages) == 2)
            {
                // A message sent during a turn has its own turn after it.
                steered.TrySetResult(user);
                return;
            }

            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", new JsonObject { ["command"] = "build" })));
            process.EmitMessageStop("tool_use");
            toolStarted.TrySetResult();
            await release.Task;
            process.EmitToolResult("toolu_1", "built");
            var second = await steered.Task;
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("built")));
            process.EmitMessageStop();
            process.EmitResult("built", user, idle: false);
            process.EmitAssistant("msg_3", new JsonArray(ClaudeCodeFakeProcess.TextBlock("and tested")));
            process.EmitMessageStop();
            process.EmitResult("and tested", second);
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var events = Collect(session);

        var send = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("build") });
        await toolStarted.Task.WithinAsync(Timeout);
        await events.WaitForAsync(static e => e is AgentActivityEvent { ActivityId: "toolu_1", Phase: AgentActivityPhase.Started }, Timeout);
        await session.SteerAsync(new AgentSteerOptions { Input = AgentInput.Text("also test") }).WithinAsync(Timeout);
        release.TrySetResult();
        await send.WithinAsync(Timeout);

        Assert.AreEqual("also test", ClaudeCodeFakeProcess.UserText((await steered.Task).Clone()));
        var answers = events.Snapshot().OfType<AgentContentCompletedEvent>().Where(static e => e.Kind == AgentContentKind.Assistant).Select(static e => e.Content).ToArray();
        CollectionAssert.AreEqual(new[] { "built", "and tested" }, answers);
    }

    [TestMethod]
    public async Task TasksTheCliRunsInTheBackground_AreToldToTheSession_DuringARunAndOutsideOne()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli
        {
            // The order of a real CLI: the list of its tasks, then which call started the new one, then the turn goes on.
            OnUserMessage = (process, user) =>
            {
                process.Emit(BackgroundTasks(process,
                    new JsonObject { ["task_id"] = "b1", ["run_id"] = "r1", ["task_type"] = "local_bash", ["description"] = "Run the tests" },
                    new JsonObject { ["task_id"] = "h1", ["task_type"] = "local_agent", ["description"] = "Housekeeping", ["ambient"] = true }));
                process.Emit(new JsonObject
                {
                    ["type"] = "system", ["subtype"] = "task_started", ["task_id"] = "b1", ["run_id"] = "r1", ["tool_use_id"] = "toolu_bg",
                    ["description"] = "Run the tests", ["is_backgrounded"] = true, ["task_type"] = "local_bash", ["session_id"] = process.SessionId,
                });
                process.EmitTextTurn("msg_1", "started", user);
                return Task.CompletedTask;
            },
        };
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory);
        var tasks = (IAgentBackgroundTaskProvider)session;
        Assert.IsEmpty(tasks.BackgroundTasks);
        Assert.IsFalse(await tasks.StopBackgroundTaskAsync("b1").WithinAsync(Timeout), "Nothing runs yet: nothing is asked.");
        var events = Collect(session);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run the tests in the background") }).WithinAsync(Timeout);

        // The task is told with the call that started it; what the CLI runs for its own housekeeping is not.
        await events.WaitForAsync(static e => e is AgentBackgroundTasksEvent { Tasks: [{ ToolCallId: "toolu_bg" }] }, Timeout);
        var task = tasks.BackgroundTasks.Single();
        Assert.AreEqual(("b1", "command", "Run the tests", "toolu_bg", (string?)null), (task.TaskId, task.Kind, task.Description, task.ToolCallId, task.ParentTaskId));
        Assert.IsTrue(task.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-1)); // not a limit
        var told = events.Snapshot().OfType<AgentBackgroundTasksEvent>().ToArray();
        // The tasks go on outside the runs: their event names no run, which would show the session as running.
        Assert.IsTrue(told.All(static e => e.RunId is null && e.Ended.Count == 0 && e.Tasks.All(static item => item.TaskId == "b1")));
        // They are the state of a process that runs now: the history of the session does not keep them.
        Assert.IsFalse((await session.GetHistoryAsync()).OfType<AgentBackgroundTasksEvent>().Any());

        // The turn ended and the task goes on. It is stopped: the CLI is asked, says that it was killed, then lists what is left.
        var process = SessionProcess(cli);
        Assert.IsTrue(await tasks.StopBackgroundTaskAsync("b1").WithinAsync(Timeout));
        Assert.AreEqual("b1", process.Received.Single(static message => message.GetProperty("type").GetString() == "control_request"
            && message.GetProperty("request").GetProperty("subtype").GetString() == "stop_task").GetProperty("request").GetProperty("task_id").GetString());
        // The task is no longer going on from the moment its end is told.
        await events.WaitForAsync(static e => e is AgentBackgroundTasksEvent { Tasks.Count: 0, Ended: [{ TaskId: "b1", ToolCallId: "toolu_bg", Outcome: AgentBackgroundTaskOutcome.Stopped }] }, Timeout);
        // Its notice came too, and is not a second end; the list that no longer has it changes nothing that is shown.
        process.Emit(BackgroundTasks(process, new JsonObject { ["task_id"] = "h1", ["task_type"] = "local_agent", ["ambient"] = true }));
        await process.McpAsync("ping").WithinAsync(Timeout);
        Assert.IsEmpty(tasks.BackgroundTasks);
        Assert.AreEqual(1, events.Snapshot().OfType<AgentBackgroundTasksEvent>().Sum(static e => e.Ended.Count));
        // Once it ended, the task is never told as going on again by what the CLI still says of that end.
        var afterEnd = events.Snapshot().OfType<AgentBackgroundTasksEvent>().SkipWhile(static e => e.Ended.Count == 0).ToArray();
        Assert.IsFalse(afterEnd.Any(static e => e.Tasks.Any(static item => item.TaskId == "b1")));

        // No run is going on: a task that the CLI starts and that fails is told all the same, with what the CLI says of it.
        process.Emit(BackgroundTasks(process, new JsonObject { ["task_id"] = "w1", ["task_type"] = "watch", ["description"] = "Watch the build" }));
        await process.McpAsync("ping").WithinAsync(Timeout);
        await events.WaitForAsync(static e => e is AgentBackgroundTasksEvent { Tasks: [{ TaskId: "w1", Kind: "watch", ToolCallId: null }] }, Timeout);
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "task_notification", ["task_id"] = "w1", ["status"] = "failed", ["summary"] = "The watch failed", ["session_id"] = process.SessionId });
        process.Emit(BackgroundTasks(process));
        await process.McpAsync("ping").WithinAsync(Timeout);
        await events.WaitForAsync(static e => e is AgentBackgroundTasksEvent { Tasks.Count: 0, Ended: [{ TaskId: "w1", Outcome: AgentBackgroundTaskOutcome.Failed, Summary: "The watch failed" }] }, Timeout);
        Assert.IsEmpty(tasks.BackgroundTasks);
        // None of this was a run of the session.
        Assert.IsTrue(events.Snapshot().OfType<AgentBackgroundTasksEvent>().All(static e => e.RunId is null));
    }

    private static JsonObject BackgroundTasks(ClaudeCodeFakeProcess process, params JsonObject[] tasks)
        => new() { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["tasks"] = new JsonArray([.. tasks]), ["session_id"] = process.SessionId };

    [TestMethod]
    public async Task TurnTheCliStartsByItself_IsShownAsARunOfTheSession()
    {
        using var directory = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        var permissions = new List<AgentPermissionRequest>();
        await using var runtime = new ClaudeCodeModelProviderRuntime(cli.CreateOptions());
        await using var session = await CreateSessionAsync(runtime, directory, onPermission: (request, _) =>
        {
            lock (permissions)
            {
                permissions.Add(request);
            }

            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        });
        var events = Collect(session);
        // What orders the runs of a session starts the run the provider asks for: here the test does.
        var runs = (IAgentProviderInitiatedRuns)session;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = runs.OnProviderInitiatedRun(() => asked.TrySetResult());
        var firstRun = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run the tests in the background") }).WithinAsync(Timeout);
        Assert.IsNull(runs.TakeProviderInitiatedRun());

        // The background command ends after the turn: the CLI says which one, and starts a turn by itself in
        // which it asks before it runs a command.
        var process = SessionProcess(cli);
        var input = new JsonObject { ["command"] = "cat results.txt", ["description"] = "Read the results" };
        process.Emit(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "task_notification",
            ["task_id"] = "b1",
            ["status"] = "completed",
            ["summary"] = "Background command \"Run the tests\" completed (exit code 0)",
            ["session_id"] = process.SessionId,
        });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        process.EmitBlockStart("msg_bg", 0, "tool_use");
        process.EmitAssistant("msg_bg", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_bg", "Bash", input)));
        process.EmitMessageStop("tool_use");
        var decision = process.AskPermissionAsync("Bash", input, "toolu_bg");
        await asked.Task.WithinAsync(Timeout);
        lock (permissions)
        {
            Assert.AreEqual(0, permissions.Count, "The run that shows the turn answers what the CLI asks in it.");
        }

        var options = runs.TakeProviderInitiatedRun();
        Assert.IsNotNull(options);
        var run = session.SendAsync(options);
        Assert.AreEqual("allow", (await decision.WithinAsync(Timeout)).GetProperty("behavior").GetString());
        process.EmitToolResult("toolu_bg", "3 passed");
        process.EmitTextStream("msg_bg2", 0, "The tests pass.");
        process.EmitAssistant("msg_bg2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("The tests pass.")));
        process.EmitMessageStop();
        process.EmitResult("The tests pass.");
        var secondRun = await run.WithinAsync(Timeout);

        Assert.AreNotEqual(firstRun, secondRun);
        var shown = events.Snapshot().Where(e => e.RunId == secondRun).ToArray();
        // The run has the message that says what started it, in the place of a prompt. The CLI was not sent it.
        Assert.AreEqual(
            "Claude Code started a turn by itself: Background command \"Run the tests\" completed (exit code 0)",
            shown.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.User).Content);
        Assert.AreEqual(1, process.UserMessages.Count);
        // Nobody wrote that message: the turns of the session say so, for what offers prompts to continue from.
        var turns = (await new FileSystemAgentSessionStore(new AgentRuntimePathLayout(directory.Path)).ReadTurnsAsync(session.SessionId)).Turns;
        Assert.IsFalse(turns[0].StartedByProvider);
        Assert.IsTrue(turns.Single(turn => turn.RunId == secondRun.Value).StartedByProvider);
        CollectionAssert.AreEqual(
            new[] { AgentActivityPhase.Requested, AgentActivityPhase.Started, AgentActivityPhase.Completed },
            shown.OfType<AgentActivityEvent>().Where(static e => e.ActivityId == "toolu_bg").Select(static e => e.Phase).ToArray());
        Assert.AreEqual("3 passed", shown.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.ToolOutput).Content);
        Assert.AreEqual("The tests pass.", shown.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
        Assert.IsTrue(shown.OfType<AgentSessionUpdateEvent>().Any(static e => e.Kind == AgentSessionUpdateKind.Idle));
        lock (permissions)
        {
            Assert.AreEqual("cat results.txt", Assert.IsInstanceOfType<AgentCommandPermissionRequest>(permissions.Single()).Command);
        }

        Assert.IsNull(runs.TakeProviderInitiatedRun(), "The turn was shown: no other run is started for it.");
    }

    [TestMethod]
    public async Task TurnTheCliStartsByItself_IsStartedAsARunByTheHost()
    {
        // The whole composition of an application without a window: the hub starts the run the provider asks for,
        // and the session runtime forwards it as it does a run that was sent.
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        var providerId = new ModelProviderId(options.ProviderKey);
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var execution = new SessionExecutionOptions
        {
            ProviderId = providerId,
            ProviderKey = providerId.Value,
            WorkingDirectory = projectRoot,
            ProjectRoots = [projectRoot],
            Model = "sonnet",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };
        var events = new EventLog();
        using var streaming = new CancellationTokenSource();
        var stream = Task.Run(async () =>
        {
            await foreach (var runtimeEvent in host.RuntimeService.StreamEventsAsync(streaming.Token))
            {
                if (runtimeEvent is SessionAgentEvent { Event: var agentEvent })
                {
                    events.Add(agentEvent);
                }
            }
        });

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, execution, title: "Claude Code", CancellationToken.None);
        var firstRun = await host.RuntimeService.SendAsync(
            session,
            execution,
            new AgentSendOptions { Input = AgentInput.Text("run the tests in the background") },
            CancellationToken.None).WithinAsync(Timeout);
        await events.WaitForAsync(e => e is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle } && e.RunId == firstRun, Timeout);
        Assert.IsFalse(await host.RuntimeService.HasActiveRunAsync(session).WithinAsync(Timeout));

        var process = SessionProcess(cli);
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        process.EmitTextStream("msg_bg", 0, "The tests pass.");
        process.EmitAssistant("msg_bg", new JsonArray(ClaudeCodeFakeProcess.TextBlock("The tests pass.")));
        process.EmitMessageStop();
        process.EmitResult("The tests pass.");

        await events.WaitForAsync(e => e is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle } && e.RunId is { } runId && runId != firstRun, Timeout);
        await streaming.CancelAsync();
        await stream.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        var shown = events.Snapshot().Where(e => e.RunId is { } runId && runId != firstRun).ToArray();
        Assert.AreEqual(1, shown.Select(static e => e.RunId).Distinct().Count());
        Assert.AreEqual("Claude Code started a turn by itself.", shown.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.User).Content);
        Assert.AreEqual("The tests pass.", shown.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Assistant).Content);
        Assert.AreEqual(1, process.UserMessages.Count);
    }

    [TestMethod]
    public async Task PermissionAskedInATurnStartedFromClaudeAi_WaitsForTheUserAsInASend()
    {
        // The whole composition of the desktop application without its window: a session it owns, whose sends it
        // reviews. A prompt sent from claude.ai starts a turn the CLI runs by itself; what the CLI asks in it is
        // put before the user as in a send, not answered by the defaults of the session (a denial).
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        var providerId = new ModelProviderId(options.ProviderKey);
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                // As the desktop application: the permission mode of the session decides, and it asks by default.
                SessionPermissionModes = true,
                ReviewOwnedPermissionsPolicy = static () => true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var permissions = host.RuntimeService.Permissions;
        var execution = new SessionExecutionOptions
        {
            ProviderId = providerId,
            ProviderKey = providerId.Value,
            WorkingDirectory = projectRoot,
            ProjectRoots = [projectRoot],
            Model = "sonnet",
            OnPermissionRequest = permissions.OwnedDefaultPermissionHandler,
            OnUserInputRequest = permissions.OwnedDefaultUserInputHandler,
        };
        var events = new EventLog();
        using var streaming = new CancellationTokenSource();
        var stream = Task.Run(async () =>
        {
            await foreach (var runtimeEvent in host.RuntimeService.StreamEventsAsync(streaming.Token))
            {
                if (runtimeEvent is SessionAgentEvent { Event: var agentEvent })
                {
                    events.Add(agentEvent);
                }
            }
        });

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, execution, title: "Claude Code", CancellationToken.None);
        var firstRun = await host.RuntimeService.SendAsync(
            session,
            execution,
            new AgentSendOptions { Input = AgentInput.Text("hello") },
            CancellationToken.None).WithinAsync(Timeout);
        await events.WaitForAsync(e => e is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle } && e.RunId == firstRun, Timeout);

        var process = SessionProcess(cli);
        process.Emit(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = "Write the file" },
            ["session_id"] = process.SessionId,
            ["parent_tool_use_id"] = null,
            ["uuid"] = "6f1c2a8e-5d0b-4a43-9a8e-1f7c0b6d2e91",
            ["isReplay"] = true,
            ["origin"] = new JsonObject { ["kind"] = "human" },
        });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        var input = new JsonObject { ["command"] = "echo phone > out.txt", ["description"] = "Write the file" };
        process.EmitBlockStart("msg_remote", 0, "tool_use");
        process.EmitAssistant("msg_remote", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_remote", "Bash", input)));
        process.EmitMessageStop("tool_use");
        var decision = process.AskPermissionAsync("Bash", input, "toolu_remote");

        SessionOwnedPermissionSnapshot waiting;
        using (var limit = new CancellationTokenSource(Timeout))
        {
            while (true)
            {
                Assert.IsFalse(decision.IsCompleted, "The request waits for the user: it is not answered by the defaults of the session.");
                if ((await permissions.ListOwnedCommandsAsync(session.SessionId, limit.Token)).Entries is [var entry])
                {
                    waiting = entry;
                    break;
                }

                await Task.Delay(20, limit.Token);
            }
        }

        Assert.AreEqual("echo phone > out.txt", waiting.Request.Command);
        Assert.IsTrue(await permissions.ResolveOwnedCommandAsync(waiting.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask().WithinAsync(Timeout));
        Assert.AreEqual("allow", (await decision.WithinAsync(Timeout)).GetProperty("behavior").GetString());

        process.EmitToolResult("toolu_remote", string.Empty);
        process.EmitAssistant("msg_remote2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("Written.")));
        process.EmitMessageStop();
        process.EmitResult("Written.");
        await events.WaitForAsync(e => e is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle } && e.RunId is { } runId && runId != firstRun, Timeout);
        await streaming.CancelAsync();
        await stream.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Assert.AreEqual(0, (await permissions.ListOwnedCommandsAsync(session.SessionId, CancellationToken.None)).Entries.Count, "The review of the run ends with it.");
        Assert.AreEqual("Write the file", events.Snapshot().Where(e => e.RunId is { } runId && runId != firstRun)
            .OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.User).Content);
    }

    [TestMethod]
    public async Task TasksTheCliRunsInTheBackground_AreInTheRuntimeStateOfTheSession_WhichStopsThem()
    {
        // The whole composition of an application without a window: what the window reads of a session, and what it asks to stop.
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        var providerId = new ModelProviderId(options.ProviderKey);
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var execution = new SessionExecutionOptions
        {
            ProviderId = providerId,
            ProviderKey = providerId.Value,
            WorkingDirectory = projectRoot,
            ProjectRoots = [projectRoot],
            Model = "sonnet",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, execution, title: "Claude Code", CancellationToken.None);
        await host.RuntimeService.SendAsync(session, execution, new AgentSendOptions { Input = AgentInput.Text("run the tests in the background") }, CancellationToken.None).WithinAsync(Timeout);
        async Task<SessionRuntimeCurrentEntry> StateAsync(Func<SessionRuntimeCurrentEntry, bool> reached)
        {
            using var limit = new CancellationTokenSource(Timeout);
            while (true)
            {
                if ((await host.RuntimeService.GetCurrentStateAsync(session.SessionId, limit.Token)).Entry is { } entry && reached(entry)) return entry;
                await Task.Delay(20, limit.Token);
            }
        }

        await StateAsync(static entry => entry.ActiveRunId is null);
        Assert.IsFalse(await host.RuntimeService.StopBackgroundTaskAsync(session.SessionId, "b1").WithinAsync(Timeout), "A task that is not listed is not asked to stop.");

        // The turn is over and a command of it goes on.
        var process = SessionProcess(cli);
        process.Emit(BackgroundTasks(process, new JsonObject { ["task_id"] = "b1", ["task_type"] = "local_bash", ["description"] = "Run the tests" }));
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "task_started", ["task_id"] = "b1", ["tool_use_id"] = "toolu_bg", ["task_type"] = "local_bash", ["session_id"] = process.SessionId });
        var working = await StateAsync(static entry => entry.BackgroundTasks is [{ ToolCallId: "toolu_bg" }]);
        var task = working.BackgroundTasks.Single();
        Assert.AreEqual(("b1", "command", "Run the tests", (AgentBackgroundTaskOutcome?)null), (task.TaskId, task.Kind, task.Description, task.Outcome));
        Assert.IsNotNull(task.StartedAt);
        // A task in the background is not a run: the session takes a prompt, and is not shown as thinking.
        Assert.IsNull(working.ActiveRunId);
        Assert.IsFalse(await host.RuntimeService.HasActiveRunAsync(session).WithinAsync(Timeout));

        // It is stopped by the identity the state lists. Its end is kept for the call that started it.
        Assert.IsTrue(await host.RuntimeService.StopBackgroundTaskAsync(session.SessionId, "b1").WithinAsync(Timeout));
        process.Emit(BackgroundTasks(process));
        var stopped = (await StateAsync(static entry => entry.BackgroundTasks is [{ Outcome: not null }])).BackgroundTasks.Single();
        Assert.AreEqual(("b1", "command", "toolu_bg", AgentBackgroundTaskOutcome.Stopped, (DateTimeOffset?)null), (stopped.TaskId, stopped.Kind, stopped.ToolCallId, stopped.Outcome, stopped.StartedAt));
        Assert.IsFalse(await host.RuntimeService.StopBackgroundTaskAsync(session.SessionId, "b1").WithinAsync(Timeout), "A task that ended is not asked to stop.");
        Assert.AreEqual(1, process.Received.Count(static message => message.GetProperty("type").GetString() == "control_request"
            && message.GetProperty("request").GetProperty("subtype").GetString() == "stop_task"));

        // The same call starts a task again: it is shown as going on, and its previous end is forgotten.
        process.Emit(BackgroundTasks(process, new JsonObject { ["task_id"] = "b2", ["task_type"] = "local_bash", ["description"] = "Run the tests again" }));
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "task_started", ["task_id"] = "b2", ["tool_use_id"] = "toolu_bg", ["session_id"] = process.SessionId });
        var again = await StateAsync(static entry => entry.BackgroundTasks is [{ TaskId: "b2", ToolCallId: "toolu_bg" }]);
        Assert.IsNull(again.BackgroundTasks.Single().Outcome);
        // A task that runs to its end leaves nothing: the call that started it says that it completed.
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "task_notification", ["task_id"] = "b2", ["status"] = "completed", ["summary"] = "Done", ["tool_use_id"] = "toolu_bg", ["session_id"] = process.SessionId });
        process.Emit(BackgroundTasks(process));
        await StateAsync(static entry => entry.BackgroundTasks.Count == 0);
    }

    [TestMethod]
    public async Task RemoteControl_AttachesASessionThatRanNothing_AndIsInItsRuntimeState()
    {
        // The whole composition of an application without a window: what the window asks, and what it reads.
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        Task<CodeAltaHost> StartAsync() => CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        SessionViewDescriptor session;
        await using (var first = await StartAsync())
        {
            session = await first.Commands.CreateDraftSessionAsync(first.CurrentProject, ClaudeCodeModelProviderRuntime.CreateDescriptor(options), "Fix the parser");
        }

        // CodeAlta started again: the session is in the catalog, and nothing is attached.
        await using var host = await StartAsync();
        async Task<SessionRuntimeCurrentEntry> StateAsync(Func<SessionRuntimeCurrentEntry, bool> reached)
        {
            using var limit = new CancellationTokenSource(Timeout);
            while (true)
            {
                if ((await host.RuntimeService.GetCurrentStateAsync(session.SessionId, limit.Token)).Entry is { } entry && reached(entry)) return entry;
                await Task.Delay(20, limit.Token);
            }
        }

        Assert.IsTrue((await host.Commands.GetSelectionChoicesAsync(session.SessionId))!.SupportsRemoteControl, "The window offers it for this provider.");
        Assert.IsNull((await host.RuntimeService.GetCurrentStateAsync(session.SessionId, CancellationToken.None)).Entry, "Nothing is attached yet.");
        Assert.AreEqual(new OwnedRemoteControlResult("ok", AgentRemoteControl.Off), await host.Commands.SetRemoteControlAsync(session.SessionId, false).WithinAsync(Timeout),
            "Turning it off where nothing runs changes nothing.");

        var on = await host.Commands.SetRemoteControlAsync(session.SessionId, true).WithinAsync(Timeout);

        Assert.AreEqual("ok", on.Status);
        Assert.AreEqual(AgentRemoteControlStatus.Connected, on.RemoteControl!.Status);
        var process = SessionProcess(cli);
        Assert.AreEqual("Fix the parser", process.RemoteControlRequests.Single().GetProperty("name").GetString(), "It is found under its title in the Claude app.");
        Assert.AreEqual(0, process.UserMessages.Count, "Attached without a run.");
        var entry = await StateAsync(static entry => entry.RemoteControl.Status == AgentRemoteControlStatus.Connected);
        Assert.AreEqual(on.RemoteControl.SessionUrl, entry.RemoteControl.SessionUrl);
        Assert.IsNull(entry.ActiveRunId);

        var off = await host.Commands.SetRemoteControlAsync(session.SessionId, false).WithinAsync(Timeout);

        Assert.AreEqual(new OwnedRemoteControlResult("ok", AgentRemoteControl.Off), off);
        Assert.IsFalse(process.RemoteControlOn);
        await StateAsync(static entry => entry.RemoteControl.Status == AgentRemoteControlStatus.Off);
    }

    [TestMethod]
    public async Task RemoteControl_TurnedOn_HoldsOffAProviderChangeAndADeletionOfItsSession_UntilItsRequestEnds()
    {
        // Turned on, it attaches the session with the provider it read: a provider changed meanwhile would be
        // attached as it was before. A change, or a deletion, is busy until the request ends.
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, ClaudeCodeModelProviderRuntime.CreateDescriptor(options), "Fix the parser");
        var selection = await host.Commands.GetProviderSelectionAsync(session.SessionId).WithinAsync(Timeout);
        Assert.IsNotNull(selection);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.RemoteControlAnswer = answer.Task;

        var on = host.Commands.SetRemoteControlAsync(session.SessionId, true);
        using (var limit = new CancellationTokenSource(Timeout))
        {
            while (cli.Processes.LastOrDefault() is not { RemoteControlRequests.Count: > 0 }) await Task.Delay(10, limit.Token);
        }

        Assert.IsFalse(on.IsCompleted);
        Assert.AreEqual("busy", await host.Commands.SelectProviderAsync(selection, selection.ProviderKey).WithinAsync(Timeout));
        Assert.AreEqual("busy", await host.Commands.DeleteCatalogSessionAsync(session.SessionId, host.CurrentProject.Id, projectRoot, "Fix the parser").WithinAsync(Timeout));
        answer.SetResult();
        Assert.AreEqual(AgentRemoteControlStatus.Connected, (await on.WithinAsync(Timeout)).RemoteControl!.Status);
        var after = await host.Commands.GetProviderSelectionAsync(session.SessionId).WithinAsync(Timeout);
        Assert.IsNotNull(after);
        Assert.AreEqual("ok", await host.Commands.SelectProviderAsync(after, after.ProviderKey).WithinAsync(Timeout), "The request ended: a change is taken again.");
    }

    [TestMethod]
    public async Task RemoteControl_OfASessionItAttached_IsKeptByTheNextSend_WhenPluginsAddToItsRuns()
    {
        // A send attaches its session with what the plugins add to its runs; an attachment that differs is
        // replaced, and the process of Claude Code with it, which holds the bridge to claude.ai.
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        Task<CodeAltaHost> StartAsync() => CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                AutoApproveOwnedPermissions = true,
                PluginBuiltIns = [new BuiltInPluginDefinition { Id = "guidance", DisplayName = "Guidance", PluginType = typeof(GuidancePlugin), Factory = static () => new GuidancePlugin() }],
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        SessionViewDescriptor session;
        await using (var first = await StartAsync())
        {
            session = await first.Commands.CreateDraftSessionAsync(first.CurrentProject, ClaudeCodeModelProviderRuntime.CreateDescriptor(options), "Fix the parser");
        }

        // CodeAlta started again: Remote Control attaches the session, then the user sends from the window.
        await using var host = await StartAsync();
        var on = await host.Commands.SetRemoteControlAsync(session.SessionId, true).WithinAsync(Timeout);
        Assert.AreEqual(AgentRemoteControlStatus.Connected, on.RemoteControl!.Status);
        var process = SessionProcess(cli);

        var sent = await host.Commands.AdmitSend(new("after-remote-control", session.SessionId, "hello")).Receipt!.Completion.WithinAsync(Timeout);

        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, sent.Outcome, sent.Code);
        Assert.AreEqual(1, cli.Processes.Count(static p => p.Launch.Arguments.Contains("--mcp-config")), "The send keeps the attachment, and the process of Claude Code.");
        Assert.IsFalse(process.IsDisposed);
        Assert.AreEqual(1, process.UserMessages.Count);
        Assert.AreEqual(AgentRemoteControlStatus.Connected, (await host.RuntimeService.GetCurrentStateAsync(session.SessionId, CancellationToken.None)).Entry!.RemoteControl.Status);
    }

    [TestMethod]
    public async Task RemoteControl_IsTurnedOnAgain_WhenASendOfAnotherModelAttachesTheSessionAgain()
    {
        // Another model for a send attaches the session again: a new attachment, a new process of Claude Code. The
        // bridge to claude.ai ended with the old one; it is connected again in the new one, under the same name.
        // (Claude Code 2.1.295 gives a resumed conversation the link it had; this fake gives every bridge its own.)
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                AutoApproveOwnedPermissions = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, ClaudeCodeModelProviderRuntime.CreateDescriptor(options), "Fix the parser");
        var hello = await host.Commands.AdmitSend(new("hello", session.SessionId, "hello")).Receipt!.Completion.WithinAsync(Timeout);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, hello.Outcome, hello.Code);
        var on = await host.Commands.SetRemoteControlAsync(session.SessionId, true).WithinAsync(Timeout);
        Assert.AreEqual(AgentRemoteControlStatus.Connected, on.RemoteControl!.Status);
        var first = SessionProcess(cli);
        var choices = (await host.Commands.GetSelectionChoicesAsync(session.SessionId))!;
        var other = choices.Models.First(model => !string.Equals(model.Id, choices.Current.ModelId, StringComparison.Ordinal));

        var sent = await host.Commands.AdmitSend(new("other-model", session.SessionId, "again")
        {
            Selection = new OwnedSessionSelection(choices.Current.ProviderKey, choices.Current.AgentPromptId, other.Id, null),
        }).Receipt!.Completion.WithinAsync(Timeout);

        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, sent.Outcome, sent.Code);
        var second = SessionProcess(cli);
        Assert.AreNotSame(first, second, "Another model is another process.");
        Assert.IsTrue(first.IsDisposed);
        using var limit = new CancellationTokenSource(Timeout);
        SessionRuntimeCurrentEntry? entry;
        while ((entry = (await host.RuntimeService.GetCurrentStateAsync(session.SessionId, limit.Token)).Entry) is not { RemoteControl.Status: AgentRemoteControlStatus.Connected })
            await Task.Delay(20, limit.Token);
        StringAssert.StartsWith(entry.RemoteControl.SessionUrl, "https://claude.ai/code/session_");
        Assert.AreEqual("Fix the parser", second.RemoteControlRequests.Single().GetProperty("name").GetString());

        // Turned off, it is not turned on again by the next attachment.
        Assert.AreEqual(AgentRemoteControl.Off, (await host.Commands.SetRemoteControlAsync(session.SessionId, false).WithinAsync(Timeout)).RemoteControl);
        var back = await host.Commands.AdmitSend(new("first-model", session.SessionId, "back")
        {
            Selection = new OwnedSessionSelection(choices.Current.ProviderKey, choices.Current.AgentPromptId, choices.Current.ModelId, null),
        }).Receipt!.Completion.WithinAsync(Timeout);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, back.Outcome, back.Code);
        var third = SessionProcess(cli);
        Assert.AreNotSame(second, third);
        await Task.Delay(300);
        Assert.AreEqual(0, third.RemoteControlRequests.Count);
        Assert.AreEqual(AgentRemoteControlStatus.Off, (await host.RuntimeService.GetCurrentStateAsync(session.SessionId, CancellationToken.None)).Entry!.RemoteControl.Status);
    }

    [TestMethod]
    public async Task RemoteControl_TurnedOffWhileASendAttachesTheSessionAgain_IsNotTurnedOnAgain()
    {
        using var directory = TestTempDirectory.Create();
        var globalRoot = Path.Combine(directory.Path, "global");
        var projectRoot = Path.Combine(directory.Path, "project");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(projectRoot);
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = globalRoot,
                CurrentProjectPath = projectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                AutoApproveOwnedPermissions = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(
                    ClaudeCodeModelProviderRuntime.CreateDescriptor(options),
                    () => new ClaudeCodeModelProviderRuntime(options)),
            });
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, ClaudeCodeModelProviderRuntime.CreateDescriptor(options), "Fix the parser");
        var hello = await host.Commands.AdmitSend(new("hello", session.SessionId, "hello")).Receipt!.Completion.WithinAsync(Timeout);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, hello.Outcome, hello.Code);
        Assert.AreEqual(AgentRemoteControlStatus.Connected, (await host.Commands.SetRemoteControlAsync(session.SessionId, true).WithinAsync(Timeout)).RemoteControl!.Status);
        var first = SessionProcess(cli);
        var choices = (await host.Commands.GetSelectionChoicesAsync(session.SessionId))!;
        var other = choices.Models.First(model => !string.Equals(model.Id, choices.Current.ModelId, StringComparison.Ordinal));

        // The old process stops slowly: the session is being attached again while it is turned off.
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.StopHeldUntil = stop.Task;
        var sending = host.Commands.AdmitSend(new("other-model", session.SessionId, "again")
        {
            Selection = new OwnedSessionSelection(choices.Current.ProviderKey, choices.Current.AgentPromptId, other.Id, null),
        }).Receipt!.Completion;
        using (var limit = new CancellationTokenSource(Timeout))
        {
            while (!first.IsStopping) await Task.Delay(10, limit.Token);
        }

        var off = await host.Commands.SetRemoteControlAsync(session.SessionId, false).WithinAsync(Timeout);
        stop.SetResult();
        cli.StopHeldUntil = null;
        var sent = await sending.WithinAsync(Timeout);

        Assert.AreEqual(new OwnedRemoteControlResult("ok", AgentRemoteControl.Off), off);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, sent.Outcome, sent.Code);
        var second = SessionProcess(cli);
        Assert.AreNotSame(first, second);
        await Task.Delay(300);
        Assert.AreEqual(0, second.RemoteControlRequests.Count, "Turned off, it is not turned on again by the attachment that replaces the old one.");
        Assert.AreEqual(AgentRemoteControlStatus.Off, (await host.RuntimeService.GetCurrentStateAsync(session.SessionId, CancellationToken.None)).Entry!.RemoteControl.Status);
    }

    /// <summary>A plugin that adds instructions to every run, as built-in plugins of the application do.</summary>
    public sealed class GuidancePlugin : PluginBase
    {
        /// <summary>The instructions it adds.</summary>
        public const string Guidance = "Guidance-of-the-fixture-plugin for every run.";

        /// <inheritdoc />
        public override IEnumerable<PluginSystemPromptContribution> GetSystemPromptContributions()
        {
            yield return Prompt.Static(PluginPromptChannel.Developer, Guidance);
        }
    }

    // What the CLI asks before it runs a tool call of the main conversation.
    private static JsonObject PreToolHook(string toolUseId, string toolName)
        => new()
        {
            ["subtype"] = "hook_callback",
            ["callback_id"] = "codealta_pre_tool",
            ["tool_use_id"] = toolUseId,
            ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = toolName, ["tool_use_id"] = toolUseId },
        };

    private static Func<AgentEvent, bool> Phase(string callId, AgentActivityPhase phase)
        => e => e is AgentActivityEvent activity && activity.ActivityId == callId && activity.Phase == phase;

    // The options of a provider of that CLI started with an API key in its environment, and the answers Claude Code saved.
    private static ClaudeCodeModelProviderRuntimeOptions WithApiKey(ClaudeCodeFakeCli cli, ClaudeCodeApiKeyPolicy policy, string? savedAnswers)
    {
        var options = cli.CreateOptions();
        return new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            ApiKeyPolicy = policy,
            GetEnvironmentVariable = static name => name == "ANTHROPIC_API_KEY" ? "sk-ant-api03-xxxx0123456789abcdefKLMN" : null,
            ReadClaudeConfig = () => savedAnswers,
        };
    }

    private static ClaudeCodeFakeProcess SessionProcess(ClaudeCodeFakeCli cli)
        => cli.Processes.Last(static process => process.Launch.Arguments.Contains("--mcp-config"));

    // The processes that ran a session, not those that listed the models.
    private static IReadOnlyList<ClaudeCodeFakeProcess> SessionProcesses(ClaudeCodeFakeCli cli)
        => [.. cli.Processes.Where(static process => process.Launch.Arguments.Contains("--mcp-config"))];

    private static async Task<IAgentSession> CreateSessionAsync(
        ClaudeCodeModelProviderRuntime runtime,
        TestTempDirectory directory,
        AgentPermissionRequestHandler? onPermission = null,
        IReadOnlyList<AgentToolDefinition>? tools = null,
        string? model = null,
        AgentReasoningEffort? reasoningEffort = null,
        string? developerInstructions = null,
        string? permissionMode = null)
        => await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = runtime.Descriptor.ProviderId.Value,
            WorkingDirectory = directory.Path,
            // The folders above a temporary one hold the instructions of whoever runs the tests: none is read.
            ProjectInstructionsHandled = true,
            Model = model,
            ReasoningEffort = reasoningEffort,
            PermissionMode = permissionMode,
            DeveloperInstructions = developerInstructions,
            Tools = tools,
            OnPermissionRequest = onPermission ?? (static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce))),
        });

    private static AgentSessionResumeOptions CreateResumeOptions(TestTempDirectory directory)
        => new()
        {
            ProviderKey = "claude-code",
            WorkingDirectory = directory.Path,
            // As when the session was created: different instructions would tell it the conversation again.
            ProjectInstructionsHandled = true,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };

    private static EventLog Collect(IAgentSession session)
    {
        var log = new EventLog();
        session.Subscribe(log.Add);
        return log;
    }

    private sealed class EventLog
    {
        private readonly List<AgentEvent> _events = [];
        private readonly List<(Func<AgentEvent, bool> Match, TaskCompletionSource Completion)> _waiters = [];

        public void Add(AgentEvent @event)
        {
            lock (_events)
            {
                _events.Add(@event);
                foreach (var (match, completion) in _waiters)
                {
                    if (match(@event))
                    {
                        completion.TrySetResult();
                    }
                }
            }
        }

        public AgentEvent[] Snapshot()
        {
            lock (_events)
            {
                return [.. _events];
            }
        }

        public Task WaitForAsync(Func<AgentEvent, bool> match, TimeSpan timeout)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_events)
            {
                if (_events.Exists(e => match(e)))
                {
                    return Task.CompletedTask;
                }

                _waiters.Add((match, completion));
            }

            return completion.Task.WithinAsync(timeout);
        }
    }
}
