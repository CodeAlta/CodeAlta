using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Acp;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugin.Acp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AcpTurnExecutorTests
{
    private static readonly ModelProviderId ProviderId = new("fake-acp");

    [TestMethod]
    public async Task FirstTurn_StartsASessionWithTheToolsOfCodeAlta_AndGivesTheInstructionsWithThePrompt()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);

        var conversation = await fixture.RunAsync([User("hello")]);

        var newSession = agent.RequestsOf("session/new").Single()!;
        var server = newSession["mcpServers"]!.AsArray().Single()!;
        Assert.AreEqual("codealta", server["name"]!.GetValue<string>());
        StringAssert.StartsWith(server["url"]!.GetValue<string>(), "http://127.0.0.1:");
        StringAssert.StartsWith(server["headers"]![0]!["value"]!.GetValue<string>(), "Bearer ");
        Assert.IsNull(newSession["systemPrompt"]);
        var prompt = PromptText(agent.RequestsOf("session/prompt").Single());
        StringAssert.Contains(prompt, AcpPrompts.HarnessOpening);
        StringAssert.Contains(prompt, "The instructions of CodeAlta for this session:\n\nBe brief.");
        StringAssert.Contains(prompt, "the MCP server named `codealta`");
        StringAssert.EndsWith(prompt, "hello");
        Assert.AreEqual("ok", Text(conversation[^1]));
        Assert.AreEqual("first-prompt", fixture.Executor.GetInstructionsChannel("session-1"));
        var state = AcpProviderStateOf(fixture.State);
        Assert.AreEqual("agent-session-1", state.GetProperty("sessionId").GetString());
        Assert.AreEqual(1, state.GetProperty("users").GetInt32());
        Assert.AreEqual(1, state.GetProperty("assistants").GetInt32());
    }

    [TestMethod]
    public async Task AnAgentInTheSandbox_ReachesTheToolsOfCodeAlta_WithTheHomeAndTheVariablesOfItsProvider()
    {
        var agent = new AcpFakeAgent();
        var settings = new AcpAgentSettings("dotnet", [], new Dictionary<string, string> { ["AGENT_TOKEN"] = "token-of-the-test" }, null, null)
        {
            SandboxHosts = ["api.example.com"],
        };
        await using var fixture = new Fixture(agent, settings) { ProcessHost = new TestSandbox() };

        await fixture.RunAsync([User("hello")]);

        var request = agent.Connections.Single().Request;
        Assert.IsNotNull(request.Host, "the agent starts in the sandbox");
        var url = new Uri(agent.RequestsOf("session/new").Single()!["mcpServers"]![0]!["url"]!.GetValue<string>());
        CollectionAssert.AreEqual(new[] { url.Port }, request.Needs.LocalPorts.ToArray(), "its proxy lets it reach the tools of CodeAlta");
        Assert.AreEqual("acp-fake-acp", request.Needs.OwnHome, "it signs in once, in a home of its provider");
        CollectionAssert.Contains(request.Needs.PassedVariables.ToArray(), "AGENT_TOKEN", "a token of its provider signs it in there");
        CollectionAssert.Contains(request.Needs.Hosts.ToArray(), "api.example.com");
    }

    [TestMethod]
    public async Task AnAgentInTheSandboxWithoutMcpOverHttp_IsGivenNoToolsOfCodeAlta()
    {
        var agent = new AcpFakeAgent { McpHttp = false };
        await using var fixture = new Fixture(agent) { ProcessHost = new TestSandbox() };

        await fixture.RunAsync([User("hello")]);

        Assert.IsEmpty(agent.RequestsOf("session/new").Single()!["mcpServers"]!.AsArray(), "the endpoint opened for its port is closed again");
    }

    // A sandbox: the fake factory runs the agent on pipes whatever host the request names.
    private sealed class TestSandbox : IAgentProcessHost
    {
        public string Key => "sandbox-of-the-test";

        public Task<IAgentHostedProcess> StartAsync(AgentProcessLaunch launch, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task AgentThatTakesASystemPrompt_IsGivenTheInstructionsThere()
    {
        var agent = new AcpFakeAgent { SystemPrompt = true };
        await using var fixture = new Fixture(agent);

        await fixture.RunAsync([User("hello")]);

        var systemPrompt = agent.RequestsOf("session/new").Single()!["systemPrompt"]!;
        Assert.AreEqual("append", systemPrompt["mode"]!.GetValue<string>());
        StringAssert.Contains(systemPrompt["content"]![0]!["text"]!.GetValue<string>(), "Be brief.");
        Assert.IsFalse(PromptText(agent.RequestsOf("session/prompt").Single()).Contains(AcpPrompts.HarnessOpening, StringComparison.Ordinal));
        Assert.AreEqual("acp-system-prompt", fixture.Executor.GetInstructionsChannel("session-1"));
    }

    [TestMethod]
    public async Task TheAntigravityCli_IsGivenTheInstructionsInItsSystemPrompt_AndTheToolsOfCodeAlta()
    {
        // As agy acp answers: its system prompt in the _meta of its capabilities, and no word of MCP over HTTP.
        var agent = new AcpFakeAgent
        {
            McpHttp = false,
            CapabilitiesMeta = new JsonObject { ["antigravity"] = new JsonObject { ["systemPrompt"] = new JsonObject { ["append"] = true } } },
        };
        await using var fixture = new Fixture(agent, quirks: AntigravityCliQuirks.Instance)
        {
            Tools = [Tool("alta", _ => new AgentToolResult(true, []))],
        };

        await fixture.RunAsync([User("hello")]);

        var created = agent.RequestsOf("session/new").Single()!;
        var instructions = created["_meta"]!["antigravity"]!["systemPrompt"]!["append"]!.GetValue<string>();
        StringAssert.Contains(instructions, "Be brief.");
        StringAssert.Contains(instructions, "alta job list");
        StringAssert.Contains(instructions, "alta session children");
        StringAssert.Contains(instructions, "alta reminder list");
        Assert.IsNull(created["systemPrompt"], "not the systemPrompt of the protocol, which it does not announce");
        Assert.AreEqual("http", created["mcpServers"]!.AsArray().Single()!["type"]!.GetValue<string>(), "the MCP server of the session, with the tools of CodeAlta");
        Assert.IsFalse(PromptText(agent.RequestsOf("session/prompt").Single()).Contains(AcpPrompts.HarnessOpening, StringComparison.Ordinal));
        Assert.AreEqual("acp-system-prompt", fixture.Executor.GetInstructionsChannel("session-1"));
    }

    [TestMethod]
    public async Task ToolOfCodeAlta_IsRunByTheSessionWhenTheAgentCallsItThroughMcp()
    {
        JsonNode? mcpResult = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.SendTextAsync("Looking.");
                await prompt.StartToolAsync("call-1", "codealta/alta", "other", new JsonObject { ["args"] = new JsonArray("session", "list") });
                mcpResult = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("session", "list") });
                await prompt.EndToolAsync("call-1", "two sessions");
                await prompt.SendTextAsync("Done.");
                return "end_turn";
            },
        };
        var runs = new List<JsonElement>();
        await using var fixture = new Fixture(agent)
        {
            Tools = [Tool("alta", invocation =>
            {
                runs.Add(invocation.Arguments.Clone());
                return new AgentToolResult(true, [new AgentToolResultItem.Text("session-1, session-2")]);
            })],
        };

        var conversation = await fixture.RunAsync([User("list the sessions")]);

        var call = conversation[1].Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("Looking.", ((AgentMessagePart.Text)conversation[1].Parts[0]).Value);
        Assert.AreEqual("alta", call.Name);
        Assert.AreEqual("call-1", call.CallId);
        Assert.AreEqual("session", call.Arguments.GetProperty("args")[0].GetString());
        Assert.AreEqual(1, runs.Count, "the tool runs once, for the call the session records");
        Assert.AreEqual("session-1, session-2", mcpResult!["content"]![0]!["text"]!.GetValue<string>());
        Assert.AreEqual("session-1, session-2", ToolResult(conversation[2]));
        Assert.AreEqual("Done.", Text(conversation[^1]));
    }

    [TestMethod]
    public async Task ToolOfCodeAlta_CalledThroughAProxyToolOfTheAgent_IsRunAsTheCallTheSessionRecords()
    {
        // Grok Build calls the tools of MCP servers through its own `use_tool`, which names the tool and its input. A
        // call taken for one of the agent's own tools was run by itself: without the session's run, a script of `exec`
        // got no `tools`.
        var input = new JsonObject { ["args"] = new JsonArray("session", "list") };
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("call-1", "use_tool", "other",
                    new JsonObject { ["title"] = "use_tool", ["tool_name"] = "codealta__alta", ["tool_input"] = input.DeepClone() });
                await prompt.CallMcpToolAsync("alta", (JsonObject)input.DeepClone());
                await prompt.EndToolAsync("call-1", "two sessions");
                return "end_turn";
            },
        };
        var runs = new List<string>();
        await using var fixture = new Fixture(agent)
        {
            Tools = [Tool("alta", invocation =>
            {
                runs.Add(invocation.ToolCallId);
                return new AgentToolResult(true, [new AgentToolResultItem.Text("session-1, session-2")]);
            })],
        };

        var conversation = await fixture.RunAsync([User("list the sessions")]);

        var call = conversation[1].Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("alta", call.Name, "the call is the tool of CodeAlta the proxy names");
        Assert.AreEqual("session", call.Arguments.GetProperty("args")[0].GetString(), "its arguments are the input the proxy gives it");
        CollectionAssert.AreEqual(new[] { "call-1" }, runs, "the tool runs once, as the call the session records and runs with its run");
        Assert.AreEqual("session-1, session-2", ToolResult(conversation[2]));
    }

    [TestMethod]
    public async Task ToolAddedDuringTheRun_IsAnnouncedToTheAgent_ThatListsTheToolsAgain()
    {
        string[]? before = null;
        string[]? after = null;
        JsonNode? announced = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                before = await prompt.ListMcpToolNamesAsync();
                await using var events = await prompt.OpenMcpEventsAsync();
                await prompt.StartToolAsync("call-1", "codealta/alta", "other", new JsonObject { ["args"] = new JsonArray("ui", "activate") });
                await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("ui", "activate") });
                await prompt.EndToolAsync("call-1", "activated");
                announced = await events.ReadMessageAsync(TimeSpan.FromSeconds(10));
                after = await prompt.ListMcpToolNamesAsync();
                return "end_turn";
            },
        };
        // `alta ui activate` registers the UI tools in the running turn.
        var tools = new List<AgentToolDefinition> { ExposureTools.Lookup };
        tools.Add(Tool("alta", _ =>
        {
            tools.Add(Tool("take_screenshot", static _ => new AgentToolResult(true, [new AgentToolResultItem.Text("picture")])));
            return new AgentToolResult(true, [new AgentToolResultItem.Text("activated")]);
        }));
        await using var fixture = new Fixture(agent) { Tools = tools };

        await fixture.RunAsync([User("look at the window")]);

        CollectionAssert.AreEqual(new[] { "alta" }, before);
        Assert.AreEqual("notifications/tools/list_changed", announced?["method"]?.GetValue<string>());
        CollectionAssert.AreEquivalent(new[] { "alta", "take_screenshot" }, after);
    }

    [TestMethod]
    public async Task ToolAddedDuringTheRun_IsAnnouncedWithTheResultOfTheCall_ToAnAgentWithoutAStreamOfEvents()
    {
        // Copilot opens no stream of events: it posts, and takes a response that is a stream of events.
        string[]? notified = null;
        string[]? after = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.ListMcpToolNamesAsync();
                await prompt.StartToolAsync("call-1", "codealta/alta", "other", new JsonObject { ["args"] = new JsonArray("ui", "activate") });
                var result = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("ui", "activate") });
                await prompt.EndToolAsync("call-1", result!["content"]![0]!["text"]!.GetValue<string>());
                notified = [.. prompt.McpNotifications.Select(static message => message["method"]!.GetValue<string>())];
                after = await prompt.ListMcpToolNamesAsync();
                return "end_turn";
            },
        };
        var tools = new List<AgentToolDefinition>();
        tools.Add(Tool("alta", _ =>
        {
            tools.Add(Tool("take_screenshot", static _ => new AgentToolResult(true, [new AgentToolResultItem.Text("picture")])));
            return new AgentToolResult(true, [new AgentToolResultItem.Text("activated")]);
        }));
        await using var fixture = new Fixture(agent) { Tools = tools };

        var conversation = await fixture.RunAsync([User("look at the window")]);

        CollectionAssert.AreEqual(new[] { "notifications/tools/list_changed" }, notified);
        CollectionAssert.AreEquivalent(new[] { "alta", "take_screenshot" }, after);
        Assert.AreEqual("activated", ToolResult(conversation[2]));
    }

    [TestMethod]
    public async Task ToolOfTheAgent_IsShownByItsKind_WithTheResultTheAgentReports()
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("run-1", "Run dotnet --version", "execute", new JsonObject { ["command"] = "dotnet --version" });
                await prompt.EndToolAsync("run-1", "10.0.100");
                await prompt.StartToolAsync("edit-1", "Edit a.cs", "edit", new JsonObject { ["oldText"] = "a" }, new JsonArray(new JsonObject { ["path"] = "a.cs" }));
                await prompt.EndToolAsync("edit-1", "edited");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);

        var conversation = await fixture.RunAsync([User("build")]);

        var shell = conversation[1].Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("shell", shell.Name);
        Assert.AreEqual("dotnet --version", shell.Arguments.GetProperty("command").GetString());
        Assert.AreEqual("Run dotnet --version", shell.Arguments.GetProperty("title").GetString());
        Assert.AreEqual("10.0.100", ToolResult(conversation[2]));
        var edit = conversation[3].Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("Edit", edit.Name);
        Assert.AreEqual(Path.Combine(fixture.WorkingDirectory, "a.cs"), edit.Arguments.GetProperty("file_path").GetString());
        Assert.AreEqual("a", edit.Arguments.GetProperty("oldText").GetString());
    }

    [TestMethod]
    public async Task ToolsOfAntigravity_EndWhenItGoesOn_ThoughItReportsTheirEndOnlyWithThePrompt()
    {
        // Antigravity reports the end of its reads only when its prompt ends: the session must not wait for it.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerSeenBeforeTheEnd = false;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("run-1", "Running run_command", "execute", new JsonObject { ["command"] = "dotnet --version" });
                await prompt.EndToolAsync("run-1", "10.0.100");
                await prompt.StartToolAsync("read-1", "Running view_file", "read", new JsonObject { ["AbsolutePath"] = "a.md" });
                await prompt.StartToolAsync("read-2", "Running view_file", "read", new JsonObject { ["AbsolutePath"] = "b.md" });
                await prompt.SendTextAsync("Both read.");
                answerSeenBeforeTheEnd = await Task.WhenAny(answered.Task, Task.Delay(TimeSpan.FromSeconds(5))) == answered.Task;
                await prompt.EndToolAsync("read-1", "late");
                await prompt.EndToolAsync("read-2", "late");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent, quirks: AntigravityAcpQuirks.Instance)
        {
            OnDelta = delta =>
            {
                if (delta.Text?.Contains("Both read.", StringComparison.Ordinal) == true)
                {
                    answered.TrySetResult();
                }
            },
        };

        var conversation = await fixture.RunAsync([User("read a.md and b.md")]);

        Assert.IsTrue(answerSeenBeforeTheEnd, "the answer reaches the session while the agent has not reported the end of its reads");
        Assert.AreEqual("10.0.100", ToolResult(conversation[2]), "a call whose end it reports keeps its result");
        CollectionAssert.AreEqual(new[] { "read-1", "read-2" }, conversation.SelectMany(static message => message.Parts.OfType<AgentMessagePart.ToolCall>()).Skip(1).Select(static call => call.CallId).ToArray());
        Assert.AreEqual("Both read.", Text(conversation[^1]));
    }

    [TestMethod]
    public async Task PermissionRequest_IsAnsweredByTheUser_WithTheOptionOfTheDecision()
    {
        JsonNode? outcome = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("run-1", "Remove the build folder", "execute", new JsonObject { ["command"] = "rm -rf bin" });
                outcome = await prompt.RequestPermissionAsync("run-1", "Remove the build folder", "execute", new JsonObject { ["command"] = "rm -rf bin" });
                await prompt.EndToolAsync("run-1", "refused", success: false);
                return "end_turn";
            },
        };
        AgentPermissionRequest? asked = null;
        await using var fixture = new Fixture(agent)
        {
            OnPermission = (request, _) =>
            {
                asked = request;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
        };

        await fixture.RunAsync([User("clean")]);

        var command = (AgentCommandPermissionRequest)asked!;
        Assert.AreEqual("rm -rf bin", command.Command);
        Assert.AreEqual(fixture.WorkingDirectory, command.WorkingDirectory);
        Assert.AreEqual("selected", outcome!["outcome"]!["outcome"]!.GetValue<string>());
        Assert.AreEqual("no", outcome["outcome"]!["optionId"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task PermissionMode_AnswersWithoutAsking()
    {
        var outcomes = new List<string>();
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                outcomes.Add((await prompt.RequestPermissionAsync("e-1", "Edit a.cs", "edit"))!["outcome"]!["optionId"]!.GetValue<string>());
                outcomes.Add((await prompt.RequestPermissionAsync("r-1", "Read a.cs", "read"))!["outcome"]!["optionId"]!.GetValue<string>());
                return "end_turn";
            },
        };
        var asked = 0;
        await using var fixture = new Fixture(agent)
        {
            PermissionMode = "acceptEdits",
            OnPermission = (_, _) =>
            {
                asked++;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
        };

        await fixture.RunAsync([User("edit")]);

        CollectionAssert.AreEqual(new[] { "yes", "yes" }, outcomes);
        Assert.AreEqual(0, asked);
    }

    [TestMethod]
    public async Task ToolHooksOfTheSession_RefuseACallTheAgentAsksFor_InEveryPermissionMode()
    {
        var outcomes = new List<string>();
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                outcomes.Add((await prompt.RequestPermissionAsync("run-1", "Run a script", "execute", new JsonObject { ["command"] = "Get-ChildItem 'x" }))!["outcome"]!["optionId"]!.GetValue<string>());
                outcomes.Add((await prompt.RequestPermissionAsync("run-2", "List", "execute", new JsonObject { ["command"] = "Get-ChildItem" }))!["outcome"]!["optionId"]!.GetValue<string>());
                return "end_turn";
            },
        };
        var hooks = new QuoteCheckHooks();
        await using var fixture = new Fixture(agent)
        {
            PermissionMode = "bypassPermissions",
            ToolInterceptor = hooks,
        };

        await fixture.RunAsync([User("run")]);

        // The protocol only tells the agent that the call is refused; a call the hooks let through follows the mode.
        CollectionAssert.AreEqual(new[] { "no", "yes" }, outcomes);
        var call = hooks.Calls.First();
        Assert.AreEqual(("shell", "Get-ChildItem 'x", fixture.WorkingDirectory), (call.Invocation.ToolName, call.ShellCommand!.Command, call.ShellCommand.WorkingDirectory));
        Assert.IsTrue(call is { RunByAgent: true, Capabilities: CodeAlta.Agent.Runtime.Tools.AgentToolHookCapabilities.Block });
    }

    private sealed class QuoteCheckHooks : CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor
    {
        public System.Collections.Concurrent.ConcurrentQueue<CodeAlta.Agent.Runtime.Tools.AgentToolHookCall> Calls { get; } = new();

        public override ValueTask<CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision> BeforeToolCallAsync(CodeAlta.Agent.Runtime.Tools.AgentToolHookCall call, CancellationToken cancellationToken)
        {
            Calls.Enqueue(call);
            return ValueTask.FromResult(call.ShellCommand?.Command.Count(static c => c == '\'') % 2 == 1
                ? CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision.Block("Blocked by Shell check: missing closing quote.")
                : CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision.Allow);
        }
    }

    [TestMethod]
    public async Task LaterTurn_KeepsTheProcess_AndSendsOnlyTheNewMessage()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);

        conversation.Add(User("two"));
        await fixture.RunAsync(conversation);

        Assert.AreEqual(1, agent.Connections.Count);
        Assert.AreEqual(1, agent.RequestsOf("session/new").Count());
        var second = PromptText(agent.RequestsOf("session/prompt").Last());
        Assert.AreEqual("two", second);
    }

    [TestMethod]
    public async Task NewProcess_LoadsTheRecordedSession_WithoutItsReplay()
    {
        var agent = new AcpFakeAgent();
        List<AgentConversationMessage> conversation;
        AgentSessionState state;
        await using (var first = new Fixture(agent))
        {
            conversation = await first.RunAsync([User("one")]);
            state = first.State;
        }

        await using var fixture = new Fixture(agent) { State = state };
        conversation.Add(User("two"));
        conversation = await fixture.RunAsync(conversation);

        Assert.AreEqual(2, agent.Connections.Count);
        Assert.AreEqual("agent-session-1", agent.RequestsOf("session/load").Single()!["sessionId"]!.GetValue<string>());
        Assert.AreEqual(1, agent.RequestsOf("session/new").Count());
        Assert.AreEqual("ok", Text(conversation[^1]), "the replay of the loaded session is not part of the answer");
        Assert.AreEqual("two", PromptText(agent.RequestsOf("session/prompt").Last()));
    }

    [TestMethod]
    public async Task SessionReadAgainWithoutItsConversation_LoadsTheRecordedSession_WithoutReadingIt()
    {
        var agent = new AcpFakeAgent();
        List<AgentConversationMessage> conversation;
        AgentSessionState state;
        await using (var first = new Fixture(agent))
        {
            conversation = await first.RunAsync([User("one")]);
            state = first.State;
        }

        var loads = 0;
        var earlier = new AgentEarlierConversation(state, _ =>
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AgentConversationMessage>>(conversation);
        });
        await using var fixture = new Fixture(agent) { State = state, Earlier = earlier };
        var resumed = await fixture.RunAsync([User("two")]);
        resumed.Add(User("three"));
        await fixture.RunAsync(resumed);

        Assert.AreEqual(0, loads, "The agent holds the conversation: it is not read.");
        Assert.AreEqual("agent-session-1", agent.RequestsOf("session/load").Single()!["sessionId"]!.GetValue<string>());
        Assert.AreEqual(1, agent.RequestsOf("session/new").Count());
        Assert.AreEqual("three", PromptText(agent.RequestsOf("session/prompt").Last()));
    }

    [TestMethod]
    public async Task PromptUsage_IsNotAWindowOrTheUsageOfTheNextToolCall()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);
        var first = fixture.Usages.Single()!;
        Assert.AreEqual(120L, first.LastOperation!.InputTokens);
        Assert.AreEqual(100L, first.LastOperation.CachedInputTokens);
        Assert.IsNull(first.CurrentTokens, "A final prompt total is not the active context.");
        Assert.AreEqual(AgentUsageScope.LastOperation, first.Scope);

        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 482_358, ["size"] = 1_048_576 });
            await prompt.StartToolAsync("run-1", "Run dotnet --version", "execute");
            await prompt.EndToolAsync("run-1", "10.0.100");
            await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 24_000, ["size"] = 1_048_576 });
            await prompt.SendTextAsync("done");
            return "end_turn";
        };
        conversation.Add(User("two"));
        conversation = await fixture.RunAsync(conversation);
        Assert.AreEqual(482_358L, fixture.Usages[1]!.CurrentTokens);
        Assert.IsNull(fixture.Usages[1]!.LastOperation, "The earlier prompt is not counted again.");
        Assert.AreEqual(24_000L, fixture.Usages[2]!.CurrentTokens);
        Assert.AreEqual(120L, fixture.Usages[2]!.LastOperation!.InputTokens);
        var updates = fixture.SessionUpdates.Where(u => u.Usage is not null).ToArray();
        Assert.HasCount(2, updates);
        Assert.IsTrue(updates.All(u => u.Usage!.LastOperation is null));

        agent.OnPrompt = async prompt =>
        {
            await prompt.SendTextAsync("done");
            return "end_turn";
        };
        conversation.Add(User("three"));
        await fixture.RunAsync(conversation);
        Assert.IsNull(fixture.Usages[^1]!.CurrentTokens, "A prompt without a measurement does not report a stale one.");
    }

    [TestMethod]
    [DataRow("completed", "end_turn", true, true)]
    [DataRow("completed", "end_turn", false, true)]
    [DataRow("failed", "end_turn", false, false)]
    [DataRow("cancelled", "end_turn", false, false)]
    [DataRow(null, "refusal", false, false)]
    public async Task ManualCompaction_OnlyUsesMeasurementsAfterSuccess(string? status, string stop, bool measured, bool success)
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "available_commands_update",
                    ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = "compact" }),
                });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 480_000, ["size"] = 1_048_576 });
                if (prompt.Text != "/compact")
                {
                    await prompt.SendTextAsync("ok");
                    return "end_turn";
                }

                if (status is not null)
                {
                    await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "compaction_update", ["compactionId"] = "c1", ["status"] = status });
                }
                if (measured)
                {
                    await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 9_000, ["size"] = 1_048_576 });
                }
                return stop;
            },
        };
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);
        var outcome = await fixture.CompactAsync(conversation);
        Assert.AreEqual(success, outcome.Success);
        Assert.AreEqual(measured ? 9_000L : (long?)null, outcome.PostCompactionTokens);
    }

    [TestMethod]
    public async Task ManualCompaction_WithoutAMeasurementDoesNotUseTheResumeUpdate()
    {
        var agent = new AcpFakeAgent
        {
            ResumeSession = true,
            OnResume = async (connection, id) =>
            {
                await connection.SendUpdateAsync(id, new JsonObject
                {
                    ["sessionUpdate"] = "available_commands_update",
                    ["availableCommands"] = new JsonArray(new JsonObject { ["name"] = "compact" }),
                });
                await connection.SendUpdateAsync(id, new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 480_000, ["size"] = 1_048_576 });
            },
        };
        await using var first = new Fixture(agent);
        var conversation = await first.RunAsync([User("one")]);
        await using var resumed = new Fixture(agent) { State = first.State };
        var outcome = await resumed.CompactAsync(conversation);
        Assert.IsTrue(outcome.Success);
        Assert.IsNull(outcome.PostCompactionTokens);
    }

    [TestMethod]
    public async Task FailedLazyResume_RestoresHistoryOnceAndKeepsTheNewWindow()
    {
        var agent = new AcpFakeAgent
        {
            ResumeSession = true,
            OnResume = static (_, _) => throw new AcpFakeConnection.FakeRpcException(-32002, "Session not found"),
        };
        await using var first = new Fixture(agent);
        var conversation = await first.RunAsync([User("first question")]);
        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 17_000, ["size"] = 100_000 });
            await prompt.SendTextAsync("done");
            return "end_turn";
        };
        await using var resumed = new Fixture(agent)
        {
            State = first.State,
            Earlier = new AgentEarlierConversation(first.State, _ => Task.FromResult<IReadOnlyList<AgentConversationMessage>>(conversation)),
        };
        var tail = await resumed.RunAsync([User("second question")]);
        Assert.AreEqual(17_000L, resumed.Usages.Single()!.CurrentTokens);
        StringAssert.Contains(PromptText(agent.RequestsOf("session/prompt").Last()), "first question");
        tail.Add(User("third question"));
        await resumed.RunAsync(tail);
        Assert.AreEqual("third question", PromptText(agent.RequestsOf("session/prompt").Last()));
        Assert.AreEqual(2, agent.RequestsOf("session/new").Count());
        Assert.AreEqual(1, agent.RequestsOf("session/resume").Count());
    }

    [TestMethod]
    public async Task CumulativeCost_IsCountedOnceAcrossPromptsAndRestarts()
    {
        var amounts = new Queue<double>([1.25, 1.75, 2.50, 3.50, 0.25, 1.00, 1.25]);
        var currency = "credits";
        var agent = new AcpFakeAgent
        {
            ResumeSession = true,
            OnPrompt = async prompt =>
            {
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "usage_update", ["used"] = 1_000, ["size"] = 100_000,
                    ["cost"] = new JsonObject { ["amount"] = amounts.Dequeue(), ["currency"] = currency },
                });
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var first = new Fixture(agent);
        var conversation = await first.RunAsync([User("one")]);
        conversation.Add(User("two"));
        conversation = await first.RunAsync(conversation);
        Assert.AreEqual(1.25, first.Usages[0]!.LastOperation!.Cost);
        Assert.AreEqual(0.50, first.Usages[1]!.LastOperation!.Cost);
        await using var resumed = new Fixture(agent) { State = first.State };
        conversation.Add(User("three"));
        conversation = await resumed.RunAsync(conversation);
        var operation = resumed.Usages.Single()!.LastOperation!;
        Assert.AreEqual(0.75, operation.Cost);
        Assert.AreEqual("credits", operation.CostUnit);

        agent.ReportPromptUsage = false;
        conversation.Add(User("four"));
        conversation = await resumed.RunAsync(conversation);
        var costOnly = resumed.Usages[^1]!.LastOperation;
        Assert.IsNotNull(costOnly);
        Assert.AreEqual(1.0, costOnly.Cost);
        Assert.IsNull(costOnly.InputTokens);

        foreach (var (unit, expected) in new (string, double?)[] { ("credits", null), ("USD", null), ("USD", 0.25) })
        {
            currency = unit;
            conversation.Add(User("continue"));
            conversation = await resumed.RunAsync(conversation);
            Assert.AreEqual(expected, resumed.Usages[^1]!.LastOperation?.Cost, "A reset or change of units starts a new baseline.");
        }
    }

    [TestMethod]
    public async Task TokenUsage_AdvertisesCapability_TracksPerCallModelAndSuppressesLegacyDoubleCounting()
    {
        var agent = new AcpFakeAgent { ReportPromptUsage = false };
        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "usage_update",
                ["used"] = 12_000,
                ["size"] = 200_000,
                ["cumulativeUsage"] = new JsonObject { ["totalTokens"] = 1_500, ["inputTokens"] = 1_200, ["outputTokens"] = 300 },
                ["cost"] = new JsonObject { ["amount"] = 0.04, ["currency"] = "USD" },
            });
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["usage"] = new JsonObject
                {
                    ["totalTokens"] = 1_500,
                    ["inputTokens"] = 1_200,
                    ["outputTokens"] = 300,
                    ["cachedReadTokens"] = 800,
                    ["cachedWriteTokens"] = 100,
                    ["thoughtTokens"] = 45,
                },
            });
            await prompt.SendTextAsync("first");
            return "end_turn";
        };
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);

        Assert.IsNotNull(agent.ClientCapabilities?["session"]?["tokenUsage"], "initialize must advertise session.tokenUsage");
        var single = fixture.Usages.Single()!;
        Assert.AreEqual(12_000L, single.CurrentTokens);
        Assert.AreEqual(200_000L, single.TokenLimit);
        Assert.AreEqual(1_200L, single.LastOperation!.InputTokens);
        Assert.AreEqual(300L, single.LastOperation.OutputTokens);
        Assert.AreEqual(800L, single.LastOperation.CacheReadTokens);
        Assert.AreEqual(100L, single.LastOperation.CacheWriteTokens);
        Assert.AreEqual(800L, single.LastOperation.CachedInputTokens);
        Assert.AreEqual(45L, single.LastOperation.ReasoningTokens);
        Assert.AreEqual(0.04, single.LastOperation.Cost);
        Assert.AreEqual("USD", single.LastOperation.CostUnit);
        var durableUpdates1 = fixture.SessionUpdates.Where(static u => u.Kind == AgentSessionUpdateKind.UsageUpdated && u.Durable).ToArray();
        Assert.HasCount(0, durableUpdates1, "A single-call turn reports its operation once on the turn response.");

        // Multi-call turn with per-call model overrides AND a dual-reporting legacy PromptResponse.Usage:
        // earlier calls flush as durable session updates, final call rides on response.Usage, legacy prompt usage is ignored.
        agent.ReportPromptUsage = true;
        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["model"] = "fast-helper",
                ["usage"] = new JsonObject { ["totalTokens"] = 600, ["inputTokens"] = 500, ["outputTokens"] = 100 },
            });
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["usage"] = new JsonObject { ["totalTokens"] = 900, ["inputTokens"] = 700, ["outputTokens"] = 200, ["thoughtTokens"] = 30 },
            });
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "usage_update",
                ["used"] = 18_000,
                ["size"] = 200_000,
                ["cumulativeUsage"] = new JsonObject { ["totalTokens"] = 4_000, ["inputTokens"] = 3_200, ["outputTokens"] = 800 },
                ["cost"] = new JsonObject { ["amount"] = 0.10, ["currency"] = "USD" },
            });
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["model"] = "deep-reasoner",
                ["usage"] = new JsonObject { ["totalTokens"] = 2_500, ["inputTokens"] = 2_000, ["outputTokens"] = 500, ["cachedReadTokens"] = 1_500 },
            });
            await prompt.SendTextAsync("second");
            return "end_turn";
        };
        conversation.Add(User("two"));
        conversation = await fixture.RunAsync(conversation);

        var durableUpdates2 = fixture.SessionUpdates.Where(static u => u.Kind == AgentSessionUpdateKind.UsageUpdated && u.Durable).ToArray();
        Assert.HasCount(2, durableUpdates2, "Calls 1 and 2 of a 3-call prompt flush as durable UsageUpdated session updates.");
        Assert.AreEqual("fast-helper", durableUpdates2[0].Usage!.LastOperation!.Model);
        Assert.AreEqual(500L, durableUpdates2[0].Usage!.LastOperation!.InputTokens);
        Assert.AreEqual(100L, durableUpdates2[0].Usage!.LastOperation!.OutputTokens);
        Assert.IsNull(durableUpdates2[0].Usage!.CurrentTokens, "Per-call token_usage updates do not stamp a window measurement.");
        Assert.AreEqual(AgentUsageScope.LastOperation, durableUpdates2[0].Usage!.Scope);
        Assert.AreEqual(700L, durableUpdates2[1].Usage!.LastOperation!.InputTokens);
        Assert.AreEqual(200L, durableUpdates2[1].Usage!.LastOperation!.OutputTokens);
        Assert.AreEqual(30L, durableUpdates2[1].Usage!.LastOperation!.ReasoningTokens);

        var finalCall = fixture.Usages[^1]!;
        Assert.AreEqual("deep-reasoner", finalCall.LastOperation!.Model);
        Assert.AreEqual(2_000L, finalCall.LastOperation.InputTokens, "Final response must carry call 3, not legacy PromptResponse.Usage (120).");
        Assert.AreEqual(500L, finalCall.LastOperation.OutputTokens);
        Assert.AreEqual(1_500L, finalCall.LastOperation.CacheReadTokens);
        Assert.AreEqual(0.06, finalCall.LastOperation.Cost!.Value, 1e-6);
        Assert.AreEqual(18_000L, finalCall.CurrentTokens);

        // Multi-segment turn with a tool call and legacy PromptResponse.Usage: tool segment consumes call 1,
        // final segment has no new token_usage and must NOT fall back to legacy PromptResponse.Usage.
        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["model"] = "tool-caller",
                ["usage"] = new JsonObject { ["totalTokens"] = 1_100, ["inputTokens"] = 900, ["outputTokens"] = 200 },
            });
            await prompt.StartToolAsync("run-1", "Run check", "execute");
            await prompt.EndToolAsync("run-1", "ok");
            await prompt.SendTextAsync("done");
            return "end_turn";
        };
        var beforeToolTurn = fixture.Usages.Count;
        conversation.Add(User("three"));
        conversation = await fixture.RunAsync(conversation);
        Assert.AreEqual(2, fixture.Usages.Count - beforeToolTurn);
        Assert.AreEqual("tool-caller", fixture.Usages[beforeToolTurn]!.LastOperation!.Model);
        Assert.AreEqual(900L, fixture.Usages[beforeToolTurn]!.LastOperation!.InputTokens);
        Assert.IsNull(fixture.Usages[beforeToolTurn + 1]?.LastOperation, "Legacy PromptResponse.Usage must stay suppressed once token_usage was seen in the prompt.");
    }

    [TestMethod]
    public async Task TokenUsage_IgnoresMalformedPayloads_PreservesLegacyFallback_AndFlushesOnFailure()
    {
        var agent = new AcpFakeAgent { ReportPromptUsage = true };
        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "token_usage", ["usage"] = new JsonObject { ["inputTokens"] = 500 } });
            await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "token_usage", ["usage"] = new JsonObject { ["totalTokens"] = 100, ["inputTokens"] = -1 } });
            await prompt.SendTextAsync("legacy");
            return "end_turn";
        };
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);
        Assert.AreEqual(120L, fixture.Usages.Single()!.LastOperation!.InputTokens, "Malformed token_usage notifications must not disable legacy PromptResponse.Usage fallback.");

        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "token_usage",
                ["model"] = "before-crash",
                ["usage"] = new JsonObject { ["totalTokens"] = 750, ["inputTokens"] = 600, ["outputTokens"] = 150 },
            });
            throw new AcpFakeConnection.FakeRpcException(-32000, "Rate limit exceeded");
        };
        conversation.Add(User("two"));
        await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunAsync(conversation));
        var flushed = fixture.SessionUpdates.Single(static u => u.Kind == AgentSessionUpdateKind.UsageUpdated && u.Durable);
        Assert.AreEqual("before-crash", flushed.Usage!.LastOperation!.Model);
        Assert.AreEqual(600L, flushed.Usage!.LastOperation!.InputTokens);
        Assert.AreEqual(150L, flushed.Usage!.LastOperation!.OutputTokens);
    }

    [TestMethod]
    public async Task AgentThatResumes_IsAskedToResume()
    {
        var agent = new AcpFakeAgent { ResumeSession = true };
        AgentSessionState state;
        List<AgentConversationMessage> conversation;
        await using (var first = new Fixture(agent))
        {
            conversation = await first.RunAsync([User("one")]);
            state = first.State;
        }

        await using var fixture = new Fixture(agent) { State = state };
        conversation.Add(User("two"));
        await fixture.RunAsync(conversation);

        Assert.AreEqual(1, agent.RequestsOf("session/resume").Count());
        Assert.AreEqual(0, agent.RequestsOf("session/load").Count());
    }

    [TestMethod]
    public async Task ConversationOfAnotherProvider_StartsANewSession_ThatIsToldWhatWasSaid()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);

        await fixture.RunAsync([
            User("what is in a.txt?"),
            new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("It holds one line.")]),
            User("and b.txt?"),
        ]);

        var prompt = PromptText(agent.RequestsOf("session/prompt").Single());
        StringAssert.Contains(prompt, HarnessHistory.PreviousConversationOpening);
        StringAssert.Contains(prompt, "It holds one line.");
        StringAssert.EndsWith(prompt, "and b.txt?");
    }

    [TestMethod]
    public async Task SessionContinuedByAnotherProvider_StartsANewSessionWhenItComesBack()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("one")]);
        // Another provider answers the next turn: the agent did not see it.
        conversation.Add(User("two"));
        conversation.Add(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("answered by codex")]));
        conversation.Add(User("three"));

        await using var back = new Fixture(agent) { State = fixture.State };
        await back.RunAsync(conversation);

        Assert.AreEqual(2, agent.RequestsOf("session/new").Count(), "the recorded session lacks a turn: a new one is told the conversation");
        var prompt = PromptText(agent.RequestsOf("session/prompt").Last());
        StringAssert.Contains(prompt, "answered by codex");
        StringAssert.EndsWith(prompt, "three");
    }

    [TestMethod]
    public async Task ModelAndEffort_AreSetThroughTheConfigurationOptions()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent) { ModelId = "smart", Effort = AgentReasoningEffort.Medium };

        await fixture.RunAsync([User("hello")]);

        var sets = agent.RequestsOf("session/set_config_option").ToArray();
        Assert.AreEqual("model", sets[0]!["configId"]!.GetValue<string>());
        Assert.AreEqual("smart", sets[0]!["value"]!.GetValue<string>());
        Assert.AreEqual("reasoning", sets[1]!["configId"]!.GetValue<string>());
        Assert.AreEqual("medium", sets[1]!["value"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task TemporaryEffortOverride_RestoresDefaultThoughtLevel_WhenNextTurnLeavesEffortUnset()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent) { ModelId = "smart", Effort = AgentReasoningEffort.Low, IsTemporaryModelOverride = true };

        var conversation = await fixture.RunAsync([User("skill turn")]);
        var firstSets = agent.RequestsOf("session/set_config_option").ToArray();
        Assert.IsTrue(firstSets.Any(static s => s?["configId"]?.GetValue<string>() == "reasoning" && s?["value"]?.GetValue<string>() == "low"));

        // Subsequent normal turn leaves Effort null (session uses native default, which AcpFakeAgent initializes to "high").
        fixture.IsTemporaryModelOverride = false;
        fixture.Effort = null;
        await fixture.RunAsync([.. conversation, User("normal turn")]);

        var allSets = agent.RequestsOf("session/set_config_option").ToArray();
        var lastReasoning = allSets.LastOrDefault(static s => s?["configId"]?.GetValue<string>() == "reasoning");
        Assert.IsNotNull(lastReasoning, "ACP session must restore native default thought_level when effort becomes null after a temporary override.");
        Assert.AreEqual("high", lastReasoning["value"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task OrdinaryModelSwitch_WithNullEffort_DoesNotOverwriteNewModelDefaultEffort()
    {
        var agent = new AcpFakeAgent { Models = ["alpha", "beta"] };
        agent.EffortsByModel["alpha"] = ["low", "high"]; // default is efforts[^1] == "high"
        agent.EffortsByModel["beta"] = ["high", "low"];  // default is efforts[^1] == "low"
        await using var fixture = new Fixture(agent) { ModelId = "beta", Effort = null };

        await fixture.RunAsync([User("hello on beta")]);

        var reasoningSets = agent.RequestsOf("session/set_config_option")
            .Where(static s => s?["configId"]?.GetValue<string>() == "reasoning")
            .ToArray();
        Assert.AreEqual(0, reasoningSets.Length, "Switching to another model with null effort must keep that model's own native default effort.");
    }

    [TestMethod]
    public async Task ConsecutiveTemporaryOverrides_RestorePreSkillEffort_WhenSecondSkillOmitsEffort()
    {
        var agent = new AcpFakeAgent { Models = ["alpha", "beta"] };
        agent.EffortsByModel["alpha"] = ["low", "high"];
        agent.EffortsByModel["beta"] = ["low", "medium", "high"]; // default is efforts[^1] == "high"
        await using var fixture = new Fixture(agent) { ModelId = "beta", Effort = AgentReasoningEffort.Low, IsTemporaryModelOverride = true };

        // Skill 1: temporary override to beta@low.
        var conversation = await fixture.RunAsync([User("skill one")]);
        var afterFirst = agent.RequestsOf("session/set_config_option")
            .LastOrDefault(static s => s?["configId"]?.GetValue<string>() == "reasoning");
        Assert.IsNotNull(afterFirst);
        Assert.AreEqual("low", afterFirst["value"]!.GetValue<string>());

        // Skill 2: consecutive temporary override to beta with unset effort -> must restore beta's pre-skill default ("high").
        fixture.Effort = null;
        fixture.IsTemporaryModelOverride = true;
        await fixture.RunAsync([.. conversation, User("skill two")]);

        var afterSecond = agent.RequestsOf("session/set_config_option")
            .LastOrDefault(static s => s?["configId"]?.GetValue<string>() == "reasoning");
        Assert.IsNotNull(afterSecond);
        Assert.AreEqual("high", afterSecond["value"]!.GetValue<string>(),
            "A consecutive temporary override without an effort hint must restore the model's pre-skill effort.");
    }

    [TestMethod]
    public async Task ConsecutiveTemporaryOverridesAcrossModels_RestoreCurrentModelPreSkillEffort()
    {
        var agent = new AcpFakeAgent { Models = ["alpha", "beta", "gamma"] };
        agent.EffortsByModel["alpha"] = ["low", "high"];
        agent.EffortsByModel["beta"] = ["low", "high"];  // default is "high"
        agent.EffortsByModel["gamma"] = ["low", "high"]; // default is "high"
        await using var fixture = new Fixture(agent) { ModelId = "beta", Effort = AgentReasoningEffort.Low, IsTemporaryModelOverride = true };

        // Run 1: temporary B@low
        var conversation = await fixture.RunAsync([User("skill one on beta")]);

        // Run 2: temporary C@low (switches model from beta to gamma; must capture gamma's pre-skill default "high")
        fixture.ModelId = "gamma";
        fixture.Effort = AgentReasoningEffort.Low;
        fixture.IsTemporaryModelOverride = true;
        conversation = await fixture.RunAsync([.. conversation, User("skill two on gamma")]);
        var afterSecond = agent.RequestsOf("session/set_config_option")
            .LastOrDefault(static s => s?["configId"]?.GetValue<string>() == "reasoning");
        Assert.IsNotNull(afterSecond);
        Assert.AreEqual("low", afterSecond["value"]!.GetValue<string>());

        // Run 3: temporary C with null effort -> must restore gamma's pre-skill default ("high"), not leave it on "low".
        fixture.Effort = null;
        fixture.IsTemporaryModelOverride = true;
        await fixture.RunAsync([.. conversation, User("skill three on gamma")]);

        var afterThird = agent.RequestsOf("session/set_config_option")
            .LastOrDefault(static s => s?["configId"]?.GetValue<string>() == "reasoning");
        Assert.IsNotNull(afterThird);
        Assert.AreEqual("high", afterThird["value"]!.GetValue<string>(),
            "Switching models across consecutive temporary overrides must capture and restore the new model's pre-skill effort.");
    }

    [TestMethod]
    public async Task UserMessageDuringATurn_IsTheNextPromptOfTheSameRun()
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                if (prompt.Text.EndsWith("steer", StringComparison.Ordinal))
                {
                    await prompt.SendTextAsync("steered");
                    return "end_turn";
                }

                await prompt.StartToolAsync("run-1", "Run tests", "execute", new JsonObject { ["command"] = "dotnet test" });
                await prompt.EndToolAsync("run-1", "passed");
                await prompt.SendTextAsync("first");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent) { BeforeNextTurn = conversation => conversation.Add(User("steer")) };

        var conversation = await fixture.RunAsync([User("go")]);

        Assert.AreEqual(2, agent.RequestsOf("session/prompt").Count());
        Assert.AreEqual("steer", PromptText(agent.RequestsOf("session/prompt").Last()));
        Assert.AreEqual("steered", Text(conversation[^1]));
    }

    [TestMethod]
    public async Task StoppedTurn_CancelsThePromptOfTheAgent_AndTheNextTurnGoesOn()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                if (prompt.Text.EndsWith("again", StringComparison.Ordinal))
                {
                    await prompt.SendTextAsync("back");
                    return "end_turn";
                }

                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, prompt.CancellationToken);
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        using var cancellation = new CancellationTokenSource();
        var run = fixture.RunAsync([User("wait")], cancellation.Token);
        await started.Task.WithinAsync(TestTime.Seconds(10));

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        Assert.AreEqual(1, agent.RequestsOf("session/cancel").Count());

        var conversation = await fixture.RunAsync([User("wait"), User("again")]);
        Assert.AreEqual("back", Text(conversation[^1]));
        Assert.AreEqual(1, agent.Connections.Count, "the agent stopped its prompt: its process is kept");
    }

    [TestMethod]
    public async Task AgentThatExits_FailsTheTurnAsUnavailable()
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = static async prompt =>
            {
                await prompt.SendTextAsync("partial");
                prompt.Connection.Exit();
                await Task.Delay(Timeout.Infinite, prompt.CancellationToken);
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);

        var error = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunAsync([User("hello")]));
        Assert.AreEqual(AgentFailureKind.Unavailable, error.Failure.Kind);
    }

    [TestMethod]
    public async Task AgentThatIsNotSignedIn_FailsTheTurnAsAuth()
    {
        var agent = new AcpFakeAgent { NewSessionError = -32000 };
        await using var fixture = new Fixture(agent);

        var error = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunAsync([User("hello")]));
        Assert.AreEqual(AgentFailureKind.Auth, error.Failure.Kind);
        StringAssert.Contains(error.Message, "is not signed in");
    }

    [TestMethod]
    public async Task AgentThatSaysItIsNotLoggedIn_WithAnotherCode_FailsTheTurnAsAuth()
    {
        // Some agents do not answer auth_required: they say it in the text of another error.
        var agent = new AcpFakeAgent { NewSessionError = -32603, NewSessionErrorMessage = "Not logged in. Run `cursor-agent login` first." };
        await using var fixture = new Fixture(agent);

        var error = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunAsync([User("hello")]));
        Assert.AreEqual(AgentFailureKind.Auth, error.Failure.Kind);
        StringAssert.Contains(error.Message, "is not signed in");
    }

    [TestMethod]
    public void TheTextOfAFailure_SaysWhenAnAgentWaitsForASignIn()
    {
        foreach (var asking in new[] { "Authentication required", "Not logged in. Run `cursor-agent login` first.", "error: unauthorized (401)",
            "You are not signed in.", "Please log in to continue", "Login required", "No API key was found", "AUTH_REQUIRED" })
        {
            Assert.IsTrue(CodeAlta.Plugin.Acp.AcpAgentInspector.AsksForSignIn(asking), asking);
        }

        foreach (var other in new[] { null, "", "Failed", "The session store is broken.", "Model gpt-9 not found", "The ACP agent closed its output.",
            "Sign in from the form of the provider" })
        {
            Assert.IsFalse(CodeAlta.Plugin.Acp.AcpAgentInspector.AsksForSignIn(other), other);
        }
    }

    [TestMethod]
    public async Task AgentThatIsNotSignedInInTheSandbox_SaysHowToSignItInThere()
    {
        var agent = new AcpFakeAgent { NewSessionError = -32000 };
        await using var fixture = new Fixture(agent) { ProcessHost = new TestSandbox() };

        var error = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunAsync([User("hello")]));
        Assert.AreEqual(AgentFailureKind.Auth, error.Failure.Kind);
        StringAssert.Contains(error.Message, "in the sandbox of this session");
        StringAssert.Contains(error.Message, "a token or an API key in its Environment");
    }

    [TestMethod]
    public async Task Probe_ListsTheModels_AndWhatTheAgentCanDo_InASessionItCloses()
    {
        var agent = new AcpFakeAgent { McpHttp = false };
        await using var fixture = new Fixture(agent);

        var probe = await fixture.Runtime.ProbeAsync();

        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability, probe.StatusMessage);
        CollectionAssert.AreEqual(new[] { "fast", "smart" }, probe.Models.Select(static model => model.Id).ToArray());
        Assert.AreEqual("FAST", probe.Models[0].DisplayName);
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High }, probe.Models[0].SupportedReasoningEfforts!.ToArray());
        Assert.IsFalse(probe.Capabilities.Single(static capability => capability.Id == "codealta-tools").Supported);
        Assert.IsTrue(probe.Capabilities.Single(static capability => capability.Id == "resume").Supported);
        Assert.AreEqual(1, agent.RequestsOf("session/close").Count());
        StringAssert.Contains(probe.StatusMessage, "Fake Agent 0.1.0");

        // The list is kept for the pickers.
        var models = await fixture.Runtime.ListModelsAsync(fixture.Runtime.RuntimeDescriptor);
        Assert.AreEqual(2, models.Count);
    }

    [TestMethod]
    public async Task Probe_OfAnAgentSlowerThanTheDefaultTimeOfAProbe_WaitsForIt()
    {
        // An agent slow to start on a computer, or downloaded first by npx, was cut at the default time of a probe: the
        // provider failed with no word of the agent, and a download began again at each start (#252).
        var agent = new AcpFakeAgent { StartDelay = TimeSpan.FromMilliseconds(500) };
        await using var fixture = new Fixture(agent);
        var registry = new ModelProviderRegistry();
        registry.RegisterOrReplace(fixture.Runtime.Descriptor, () => fixture.Runtime);
        var service = new ModelProviderInitializationService(registry, new ModelProviderInitializationOptions { DefaultProbeTimeout = TimeSpan.FromMilliseconds(100) });

        await service.RefreshProviderAsync(fixture.Runtime.Descriptor.ProviderId);

        var state = service.CurrentStates.Single();
        Assert.AreEqual(ModelProviderAvailability.Ready, state.Availability, state.StatusMessage);
        CollectionAssert.AreEqual(new[] { "fast", "smart" }, state.Models.Select(static model => model.Id).ToArray());
    }

    [TestMethod]
    public async Task Probe_ReadsTheEffortsOfEachModel_AndGivesTheAgentBackItsModel()
    {
        // The efforts of a model are known only once it is chosen: Copilot gives other ones to each model.
        var agent = new AcpFakeAgent { Models = ["fast", "smart", "plain", "other-plan"], CurrentModel = "smart" };
        agent.EffortsByModel["fast"] = ["low"];
        agent.EffortsByModel["plain"] = [];
        await using var fixture = new Fixture(agent);

        var probe = await fixture.Runtime.ProbeAsync();
        var byId = probe.Models.ToDictionary(static model => model.Id);

        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low }, byId["fast"].SupportedReasoningEfforts!.ToArray());
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High }, byId["smart"].SupportedReasoningEfforts!.ToArray());
        Assert.AreEqual(0, byId["plain"].SupportedReasoningEfforts!.Count, "A model without the option runs without an effort.");
        Assert.IsTrue(probe.Models.All(AgentReasoningEffortCapability.IsListComplete));
        Assert.AreEqual(AgentReasoningEffort.High, byId["smart"].DefaultReasoningEffort);
        // The session ends on the model and the effort the agent had chosen, which an agent may keep for its next sessions.
        var sets = agent.RequestsOf("session/set_config_option").ToArray();
        Assert.AreEqual("smart", sets[^2]!["value"]!.GetValue<string>());
        Assert.AreEqual("reasoning", sets[^1]!["configId"]!.GetValue<string>());
        Assert.AreEqual("high", sets[^1]!["value"]!.GetValue<string>());

        // A session tells the efforts of its model only: what the probe learned of the others stays.
        await fixture.RunAsync([User("hello")]);
        var models = await fixture.Runtime.ListModelsAsync(fixture.Runtime.RuntimeDescriptor);
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low }, models.Single(static model => model.Id == "fast").SupportedReasoningEfforts!.ToArray());
    }

    [TestMethod]
    public async Task Probe_OfCursor_ChoosesNoModel_AndReadsTheVariantsFromTheirNames()
    {
        var agent = new AcpFakeAgent { Models = ["default[]", "grok-4.7[context=256k,reasoning_effort=high,fast=true]"], Efforts = [] };
        // The id of the registry names the agent; the command is one the test can start.
        var settings = new AcpAgentSettings("dotnet", ["acp"], new Dictionary<string, string>(), "cursor", "2026.10.22");
        var catalog = new RecordingCatalog();
        await using var fixture = new Fixture(agent, settings, AcpAgentQuirks.For(settings), catalog);

        var probe = await fixture.Runtime.ProbeAsync();

        // Cursor keeps the last model chosen for its next sessions, and takes half a minute to go through them.
        Assert.AreEqual(0, agent.RequestsOf("session/set_config_option").Count());
        var grok = probe.Models[1];
        Assert.AreEqual("grok-4.7", grok.DisplayName);
        Assert.AreEqual("256K context · high reasoning · fast", grok.Description);
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.High }, grok.SupportedReasoningEfforts!.ToArray());
        Assert.AreEqual(256_000L, grok.Capabilities!["contextWindow"]);
        Assert.AreEqual(0, probe.Models[0].SupportedReasoningEfforts!.Count);
        CollectionAssert.Contains(catalog.Lookups, ("grok-4.7[context=256k,reasoning_effort=high,fast=true]", "grok-4.7", (string?)null));
    }

    [TestMethod]
    public async Task Probe_OfCursorThatListsItsModelsByName_ReadsTheEffortsAndTheOptionsOfEach()
    {
        // As Cursor answers a client that says parameterizedModelPicker: the models by their names, and their parameters
        // as options. The thinking of a model comes before its effort, in the same category.
        var agent = new AcpFakeAgent { Models = ["default", "claude-opus-5-5", "composer-2.5", "claude-haiku-4-5"], CurrentModel = "default" };
        agent.EffortsByModel["default"] = [];
        agent.EffortsByModel["composer-2.5"] = [];
        agent.EffortsByModel["claude-haiku-4-5"] = [];
        agent.ParametersByModel["claude-opus-5-5"] = new() { ["thinking"] = ["true", "false"], ["context"] = ["300k", "1m"], ["fast"] = ["false", "true"] };
        agent.ParametersByModel["composer-2.5"] = new() { ["fast"] = ["true", "false"] };
        agent.ParametersByModel["claude-haiku-4-5"] = new() { ["thinking"] = ["true", "false"] };
        var settings = new AcpAgentSettings("dotnet", ["acp"], new Dictionary<string, string>(), "cursor", "2026.10.22");
        await using var fixture = new Fixture(agent, settings, AcpAgentQuirks.For(settings));

        var probe = await fixture.Runtime.ProbeAsync();

        Assert.AreEqual(true, agent.ClientCapabilities?["_meta"]?["parameterizedModelPicker"]?.GetValue<bool>(), "CodeAlta asks Cursor for its models by name");
        var opus = probe.Models.Single(static model => model.Id == "claude-opus-5-5");
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High }, opus.SupportedReasoningEfforts!.ToArray(),
            "the effort is the option of the category whose values are efforts, not the thinking before it");
        CollectionAssert.AreEqual(new[] { "thinking", "context", "fast" }, opus.Options!.Select(static option => option.Id).ToArray());
        var context = opus.Options!.Single(static option => option.Id == "context");
        Assert.AreEqual("300k", context.Value);
        Assert.IsFalse(context.IsToggle);
        Assert.IsTrue(opus.Options!.Single(static option => option.Id == "fast").IsToggle);
        Assert.AreEqual(300_000L, opus.Capabilities!["contextWindow"], "the context the model runs with");
        CollectionAssert.AreEqual(new[] { "fast" }, probe.Models.Single(static model => model.Id == "composer-2.5").Options!.Select(static option => option.Id).ToArray());
        Assert.IsNull(probe.Models.Single(static model => model.Id == "default").Options, "a model without options offers none");
        // A model whose only control of its reasoning is a toggle has no effort, and the toggle as an option.
        var haiku = probe.Models.Single(static model => model.Id == "claude-haiku-4-5");
        Assert.AreEqual(0, haiku.SupportedReasoningEfforts!.Count);
        CollectionAssert.AreEqual(new[] { "thinking" }, haiku.Options!.Select(static option => option.Id).ToArray());
    }

    [TestMethod]
    public void ModelOptions_AreTheModelConfigOptions_AndAThoughtLevelThatIsNotTheEffort()
    {
        var options = JsonDocument.Parse("""
            [
              { "id": "mode", "category": "mode", "type": "select", "currentValue": "agent", "options": [{ "value": "agent" }, { "value": "plan" }] },
              { "id": "model", "category": "model", "type": "select", "currentValue": "m", "options": [{ "value": "m" }, { "value": "n" }] },
              { "id": "thinking", "category": "thought_level", "type": "select", "currentValue": "true", "options": [{ "value": "true" }, { "value": "false" }] },
              { "id": "effort", "category": "thought_level", "type": "select", "currentValue": "high", "options": [{ "value": "low" }, { "value": "high" }] },
              { "id": "context", "name": "Context", "category": "model_config", "type": "select", "currentValue": "1m", "options": [{ "value": "300k" }, { "value": "1m" }] },
              { "id": "approvals", "category": "_vendor", "type": "select", "currentValue": "ask", "options": [{ "value": "ask" }, { "value": "auto" }] },
              { "id": "speed", "category": "model_config", "type": "boolean", "currentValue": true }
            ]
            """).RootElement;

        Assert.AreEqual("effort", AcpJson.GetString(AcpConfigOptions.EffortOption(options)!.Value, "id"), "the thought level whose values are efforts");
        var read = AcpConfigOptions.ReadModelOptions(options);
        // A setting of another category belongs to the session; select and boolean model_config options are included.
        CollectionAssert.AreEqual(new[] { "thinking", "context", "speed" }, read.Select(static option => option.Id).ToArray());
        Assert.AreEqual("Context", read[1].Name);
        Assert.AreEqual("thinking", read[0].Name, "an option without a name is named by its id");
        Assert.IsTrue(read[2].IsToggle);
        Assert.AreEqual("true", read[2].Value);
    }

    [TestMethod]
    public async Task ModelOption_ChosenInCodeAlta_IsSentBeforeEachTurnOfTheModel_AndKept()
    {
        var agent = new AcpFakeAgent();
        agent.ParametersByModel["smart"] = new() { ["context"] = ["300k", "1m"], ["fast"] = ["false", "true"] };
        await using var fixture = new Fixture(agent) { ModelId = "smart" };
        await fixture.Runtime.ProbeAsync();

        var model = await fixture.Runtime.SetModelOptionAsync("smart", "context", "1m");

        Assert.AreEqual("1m", model!.Options!.Single(static option => option.Id == "context").Value);
        Assert.AreEqual(1_000_000L, model.Capabilities!["contextWindow"]);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Runtime.SetModelOptionAsync("smart", "context", "2m"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Runtime.SetModelOptionAsync("smart", "speed", "1m"));
        Assert.IsNull(await fixture.Runtime.SetModelOptionAsync("unknown", "context", "1m"));

        while (agent.ConfigChanges.TryDequeue(out _))
        {
        }

        await fixture.RunAsync([User("hello")]);

        CollectionAssert.AreEqual(new[] { "model=smart", "context=1m" }, agent.ConfigChanges.ToArray(),
            "the model, then the option chosen for it; the one left as the agent has it is not sent");

        // Another runtime of the provider, after a restart, has the choice.
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var again = new AcpModelProviderRuntime(fixture.Runtime.Descriptor, new AcpRuntimeOptions
        {
            ProviderKey = fixture.Runtime.Descriptor.ProviderId.Value,
            AgentName = "Fake Agent",
            Agent = new AcpAgentSettings("dotnet", [], new Dictionary<string, string>(), null, null),
            ToolEndpoints = endpoints,
            ProbeDirectory = Path.Combine(fixture.WorkingDirectory, ".probe"),
            ConnectionFactory = agent.CreateFactory(),
        }, new AcpModelCacheStore(Path.Combine(fixture.WorkingDirectory, ".models")));
        await using (again)
        {
            var models = await again.ListModelsAsync(again.RuntimeDescriptor);
            Assert.AreEqual("1m", models.Single(static listed => listed.Id == "smart").Options!.Single(static option => option.Id == "context").Value);

            // An option set in another runtime of the provider (another CodeAlta of the profile) reaches the session
            // that runs: the next turn sends it.
            await again.SetModelOptionAsync("smart", "context", "300k");
        }

        while (agent.ConfigChanges.TryDequeue(out _))
        {
        }

        await fixture.RunAsync([User("hello"), User("again")]);
        CollectionAssert.Contains(agent.ConfigChanges.ToArray(), "context=300k", string.Join(", ", agent.ConfigChanges));
    }

    [TestMethod]
    public async Task ModelOption_OfAModelTheAgentDoesNotList_IsNotGivenToTheModelTheSessionRuns()
    {
        var agent = new AcpFakeAgent();
        agent.ParametersByModel["fast"] = new() { ["context"] = ["300k", "1m"] };
        await using var fixture = new Fixture(agent) { ModelId = "gone" };
        new AcpModelCacheStore(Path.Combine(fixture.WorkingDirectory, ".models"))
            .Choose(fixture.Runtime.Descriptor.ProviderId.Value, "gone", "context", "1m", static () => new AcpModelCache());

        await fixture.RunAsync([User("hello")]);

        CollectionAssert.DoesNotContain(agent.ConfigChanges.ToArray(), "context=1m", string.Join(", ", agent.ConfigChanges));
    }

    [TestMethod]
    public async Task SessionOfCursorNamedByAVariant_RunsTheModelOfItsName()
    {
        // A session of an earlier version of CodeAlta names the variant Cursor listed then.
        var agent = new AcpFakeAgent { Models = ["default", "claude-opus-5-5"], Efforts = [] };
        var settings = new AcpAgentSettings("dotnet", ["acp"], new Dictionary<string, string>(), "cursor", "2026.10.22");
        await using var fixture = new Fixture(agent, settings, AcpAgentQuirks.For(settings)) { ModelId = "claude-opus-5-5[context=300k,effort=medium,fast=false]" };

        await fixture.RunAsync([User("hello")]);

        CollectionAssert.Contains(agent.ConfigChanges.ToArray(), "model=claude-opus-5-5");
    }

    [TestMethod]
    public void AgentQuirks_AreChosenByTheRegistryAgent_ElseByTheCommand()
    {
        static AcpAgentSettings Agent(string command, string? id, params string[] arguments) => new(command, arguments, new Dictionary<string, string>(), id, null);

        Assert.IsInstanceOfType<CursorAcpQuirks>(AcpAgentQuirks.For(Agent("C:\\agents\\cursor\\cursor-agent.cmd", null, "acp")));
        Assert.IsInstanceOfType<CursorAcpQuirks>(AcpAgentQuirks.For(Agent("agent", "cursor")));
        Assert.IsInstanceOfType<CopilotAcpQuirks>(AcpAgentQuirks.For(Agent("npx", null, "--yes", "@github/copilot@1.0.103", "--acp")));
        Assert.IsInstanceOfType<CopilotAcpQuirks>(AcpAgentQuirks.For(Agent("npx", "github-copilot-cli")));
        Assert.IsInstanceOfType<AntigravityAcpQuirks>(AcpAgentQuirks.For(Agent("C:\\agents\\antigravity-acp\\1.4.3\\windows-x86_64\\agy_acp_server.exe", null)));
        Assert.IsInstanceOfType<AntigravityAcpQuirks>(AcpAgentQuirks.For(Agent("./agy_acp_server", "antigravity-acp")));
        Assert.IsInstanceOfType<AntigravityCliQuirks>(AcpAgentQuirks.For(Agent("C:\\agents\\antigravity-acp\\1.5.14\\windows-x86_64\\agy.exe", "antigravity-acp", "acp")), "the Antigravity CLI has not the ways of the server of the registry");
        Assert.IsInstanceOfType<AntigravityCliQuirks>(AcpAgentQuirks.For(Agent("/home/me/.alta/cache/acp/agents/antigravity-acp/1.5.14/linux-x86_64/antigravity", "antigravity-acp", "acp")));
        Assert.AreSame(AcpAgentQuirks.Protocol, AcpAgentQuirks.For(Agent("agy", null, "--print", "hello")), "only its ACP server");
        Assert.IsInstanceOfType<GeminiCliAcpQuirks>(AcpAgentQuirks.For(Agent("npx", "gemini", "@google/gemini-cli", "--experimental-acp")));
        Assert.IsInstanceOfType<ClaudeAcpQuirks>(AcpAgentQuirks.For(Agent("npx", "claude-acp", "@zed-industries/claude-agent-acp")));
        Assert.IsInstanceOfType<CodexAcpQuirks>(AcpAgentQuirks.For(Agent("npx", "codex-acp", "@zed-industries/codex-acp")));
        Assert.AreSame(AcpAgentQuirks.Protocol, AcpAgentQuirks.For(Agent("goose", "goose", "acp")));
    }

    [TestMethod]
    public void TheAntigravityCli_TakesTheToolsAndTheInstructionsOfCodeAlta_ThoughItSaysSoInAPlaceOfItsOwn()
    {
        // What agy acp 1.5.14 answers to initialize: no mcpCapabilities, and its system prompt in _meta.
        var initialize = JsonDocument.Parse("""
            {"protocolVersion":1,"agentCapabilities":{"loadSession":true,"promptCapabilities":{"image":true,"audio":false,"embeddedContext":true},
            "sessionCapabilities":{"resume":{},"close":{},"load":{},"list":{},"additionalDirectories":{}},
            "_meta":{"antigravity":{"tier":true,"systemPrompt":{"append":true}}}},
            "agentInfo":{"name":"Antigravity ACP Server","version":"1.5.14"}}
            """).RootElement;
        var announced = AcpAgentCapabilities.Read(initialize);

        var capabilities = AntigravityCliQuirks.Instance.Capabilities(announced, initialize);

        Assert.IsFalse(announced.McpHttp);
        Assert.IsFalse(announced.SystemPrompt);
        Assert.IsTrue(capabilities.McpHttp);
        Assert.IsTrue(capabilities.SystemPrompt);
        Assert.IsTrue(capabilities.ResumeSession, "the rest is what it said");
        Assert.AreSame(announced, AcpAgentQuirks.Protocol.Capabilities(announced, initialize), "another agent is taken at its word");
        Assert.IsNull(AcpAgentQuirks.Protocol.SystemPromptMeta("Be brief."), "and takes the systemPrompt of the protocol");
        Assert.AreEqual("""{"systemPrompt":{"append":"Be brief."}}""", AntigravityCliQuirks.Instance.SystemPromptMeta("Be brief.")!["antigravity"].GetRawText());
    }

    [TestMethod]
    public void CopilotModels_AreDescribedByGitHubCopilot_WithTheirPremiumRequests()
    {
        var catalog = new RecordingCatalog();
        var listed = new AcpListedModel("claude-opus-5.5", "Claude Opus 5.5", "Claude Opus 5.5",
            JsonDocument.Parse("""{"copilotUsage":"15x","copilotEnablement":"enabled"}""").RootElement.Clone());

        var model = AcpModels.Present(listed, CopilotAcpQuirks.Instance, catalog);

        Assert.AreEqual("Claude Opus 5.5", model.DisplayName);
        Assert.AreEqual("15x premium requests", model.Description, "A description that repeats the name is left out.");
        Assert.IsNull(model.SupportedReasoningEfforts, "Efforts not read yet are not known.");
        CollectionAssert.Contains(catalog.Lookups, ("claude-opus-5.5", (string?)null, (string?)"github-copilot"));
    }

    [TestMethod]
    public void ModelCache_KeepsTheEffortsLearned()
    {
        var listed = new AcpListedModel("fast", "Fast", null, JsonDocument.Parse("""{"copilotUsage":"1x"}""").RootElement.Clone())
        {
            Efforts = [AgentReasoningEffort.Low, AgentReasoningEffort.XHigh],
            DefaultEffort = AgentReasoningEffort.Low,
            Options = [new AgentModelOption("context", "Context", [new("300k", "300K"), new("1m", "1M")], "300k") { Description = "The size of the context" }],
        };
        var choices = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["fast"] = new Dictionary<string, string> { ["context"] = "1m" } };
        var json = JsonSerializer.Serialize(AcpModelCache.From([listed, new AcpListedModel("unknown", null, null, default)], "fast", choices), AcpPluginJsonContext.Default.AcpModelCache);

        var cache = JsonSerializer.Deserialize(json, AcpPluginJsonContext.Default.AcpModelCache)!;
        var read = cache.ToModels();

        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.Low, AgentReasoningEffort.XHigh }, read[0].Efforts!.ToArray());
        Assert.AreEqual(AgentReasoningEffort.Low, read[0].DefaultEffort);
        Assert.AreEqual("1x", AcpJson.GetString(read[0].Meta, "copilotUsage"));
        var option = read[0].Options!.Single();
        Assert.AreEqual(("context", "Context", "300k", "The size of the context"), (option.Id, option.Name, option.Value, option.Description));
        CollectionAssert.AreEqual(new[] { "300k", "1m" }, option.Values.Select(static value => value.Value).ToArray());
        Assert.AreEqual("1m", cache.Choices!["fast"]["context"]);
        Assert.IsNull(read[1].Efforts);
        Assert.IsNull(read[1].Options);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AgentWithoutHttpMcp_RunsWithoutTheToolsOfCodeAlta_AndIsToldSo(bool systemPrompt)
    {
        var agent = new AcpFakeAgent { McpHttp = false, SystemPrompt = systemPrompt };
        await using var fixture = new Fixture(agent)
        {
            Tools = [Tool("alta", static _ => throw new InvalidOperationException()), Tool("exec", static _ => throw new InvalidOperationException()), ExposureTools.Lookup],
        };

        await fixture.RunAsync([User("hello")]);

        var created = agent.RequestsOf("session/new").Single()!;
        Assert.IsEmpty(created["mcpServers"]!.AsArray());
        var instructions = systemPrompt ? created["systemPrompt"]!["content"]![0]!["text"]!.GetValue<string>()
            : PromptText(agent.RequestsOf("session/prompt").Single());
        StringAssert.Contains(instructions, "`exec` and its `mcp.*` functions, are not available in this session");
        Assert.DoesNotContain("the MCP server named `codealta`", instructions);
        Assert.DoesNotContain("`alta session`", instructions);
    }

    [TestMethod]
    public void SignInMethods_GiveTheCommandOfATerminalSignIn()
    {
        var agent = new AcpAgentSettings("npx", ["--yes", "@scope/agent@1.0.0", "--acp"], new Dictionary<string, string>(), "agent", "1.0.0");
        var methods = AcpAccount.CreateMethods(agent,
        [
            JsonDocument.Parse("""{"id":"copilot-login","name":"Log in","_meta":{"terminal-auth":{"command":"C:\\copilot.exe","args":["login"],"label":"Copilot Login"}}}""").RootElement,
            JsonDocument.Parse("""{"id":"term","name":"Terminal","type":"terminal","args":["--login"],"env":{"A":"1"}}""").RootElement,
            JsonDocument.Parse("""{"id":"browser","name":"Browser"}""").RootElement,
        ]);

        CollectionAssert.AreEqual(new[] { "C:\\copilot.exe", "login" }, methods[0].TerminalCommand!.ToArray());
        Assert.AreEqual("Copilot Login", methods[0].Label);
        CollectionAssert.AreEqual(new[] { "npx", "--yes", "@scope/agent@1.0.0", "--login" }, methods[1].TerminalCommand!.ToArray());
        Assert.AreEqual("1", methods[1].TerminalEnvironment!["A"]);
        Assert.IsNull(methods[2].TerminalCommand);
    }

    // The account reads the methods from the initialize answer as the client keeps it, typed: what says how a method
    // signs in (its type, its variables) has to come back out of it.
    [TestMethod]
    public void SignInMethods_KeepTheirKindInTheInitializeAnswerTheClientKeeps()
    {
        var options = AcpClient.CreateJsonSerializerOptions();
        // The first two as `agy acp` 1.6.1 lists them.
        var response = JsonSerializer.Deserialize<InitializeResponse>("""
            {"protocolVersion":1,"authMethods":[
              {"id":"oauth-personal","name":"Continue with Google","description":"Log in with your Google account"},
              {"id":"terminal-login","name":"Log in from the terminal","type":"terminal","args":["--login"]},
              {"id":"api-key","name":"API key","type":"env_var","vars":[{"name":"GEMINI_API_KEY"}],"link":"https://aistudio.google.com/apikey"}]}
            """, options)!;
        var initialize = JsonSerializer.SerializeToElement(response, options);

        var agent = new AcpAgentSettings("agy", ["acp"], new Dictionary<string, string>(), "antigravity-acp", "1.6.1");
        var methods = AcpAccount.CreateMethods(agent, AcpAgentCapabilities.Read(initialize).AuthMethods);

        CollectionAssert.AreEqual(new[] { "oauth-personal", "terminal-login", "api-key" }, methods.Select(static method => method.Id).ToArray());
        Assert.IsNull(methods[0].TerminalCommand);
        CollectionAssert.AreEqual(new[] { "agy", "acp", "--login" }, methods[1].TerminalCommand!.ToArray());
        Assert.AreEqual("GEMINI_API_KEY", methods[2].Variables!.Single().Name);
        Assert.AreEqual("https://aistudio.google.com/apikey", methods[2].VariablesPage?.AbsoluteUri);
    }

    // The page of the Antigravity CLI for its sign-in in the browser stays blank from 1.5.32 on: the sign-in with a code
    // in a terminal is the one offered with Google, while the CLI lists it.
    [TestMethod]
    public void SignInMethods_OfTheAntigravityCli_LeaveOutItsBrowserSignIn_WhosePageStaysBlank()
    {
        static AcpAgentCapabilities Initialize(string version, string methods) => AcpAgentCapabilities.Read(JsonDocument.Parse(
            $$"""{"protocolVersion":1,"agentInfo":{"name":"Antigravity ACP Server","version":"{{version}}"},"authMethods":[{{methods}}]}""").RootElement);
        static string[] Ids(IReadOnlyList<JsonElement> methods) => [.. methods.Select(static method => method.GetProperty("id").GetString()!)];
        const string Browser = """{"id":"oauth-personal","name":"Continue with Google"}""";
        const string ApiKey = """{"id":"gemini-api-key","name":"Gemini API key"}""";
        const string Terminal = """{"id":"terminal-login","name":"Log in from the terminal","type":"terminal","args":["--login"]}""";
        var cli = AcpAgentQuirks.For(new AcpAgentSettings("agy", ["acp"], new Dictionary<string, string>(), "antigravity-acp", "1.6.1"));
        Assert.IsInstanceOfType(cli, typeof(AntigravityCliQuirks));

        CollectionAssert.AreEqual(new[] { "gemini-api-key", "terminal-login" }, Ids(cli.SignInMethods(Initialize("1.6.1", $"{Browser},{ApiKey},{Terminal}"))));
        CollectionAssert.AreEqual(new[] { "gemini-api-key", "terminal-login" }, Ids(cli.SignInMethods(Initialize("1.5.32", $"{Browser},{ApiKey},{Terminal}"))));
        // Before it, the page works.
        CollectionAssert.AreEqual(new[] { "oauth-personal", "gemini-api-key", "terminal-login" }, Ids(cli.SignInMethods(Initialize("1.5.31", $"{Browser},{ApiKey},{Terminal}"))));
        // Without the sign-in in a terminal, the browser is the only way with Google.
        CollectionAssert.AreEqual(new[] { "oauth-personal", "gemini-api-key" }, Ids(cli.SignInMethods(Initialize("1.6.1", $"{Browser},{ApiKey}"))));
        // Another agent keeps all its ways.
        var other = AcpAgentQuirks.For(new AcpAgentSettings("npx", ["--yes", "@scope/agent@1.0.0", "--acp"], new Dictionary<string, string>(), "agent", "1.0.0"));
        CollectionAssert.AreEqual(new[] { "oauth-personal", "gemini-api-key", "terminal-login" }, Ids(other.SignInMethods(Initialize("1.6.1", $"{Browser},{ApiKey},{Terminal}"))));
    }

    // An agent that reads an API key from its environment (env_var): the user gives the value, which the host keeps as a secret and
    // writes to the env of the provider; nothing is run.
    [TestMethod]
    public void SignInMethods_GiveTheVariablesOfAnEnvironmentSignIn()
    {
        var agent = new AcpAgentSettings("agent", [], new Dictionary<string, string>(), null, null);
        var methods = AcpAccount.CreateMethods(agent,
        [
            JsonDocument.Parse("""{"id":"openai","name":"OpenAI API key","type":"env_var","vars":[{"name":"OPENAI_API_KEY","label":"API key"},{"name":"OPENAI_ORG","secret":false,"optional":true}],"link":"https://platform.openai.com/api-keys"}""").RootElement,
            JsonDocument.Parse("""{"id":"gemini","name":"Gemini API key","type":"env_var","varName":"GEMINI_API_KEY","link":"http://example.com/keys"}""").RootElement,
        ]);

        Assert.IsNull(methods[0].TerminalCommand);
        Assert.AreEqual("env", methods[0].EnvironmentSetting);
        Assert.AreEqual("https://platform.openai.com/api-keys", methods[0].VariablesPage?.AbsoluteUri);
        Assert.AreEqual(new PluginProviderSignInVariable("OPENAI_API_KEY", "API key"), methods[0].Variables![0]);
        Assert.AreEqual(new PluginProviderSignInVariable("OPENAI_ORG", null) { Secret = false, Optional = true }, methods[0].Variables![1]);
        Assert.AreEqual(new PluginProviderSignInVariable("GEMINI_API_KEY", null), methods[1].Variables!.Single());
        Assert.IsNull(methods[1].VariablesPage, "a page of the agent is https or none");
    }

    [TestMethod]
    public async Task DataDirectory_IsolatesLaunchByAgentKind_WithoutOverridingExplicitSettings()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "codealta-acp-data-dir-test");

        // Antigravity CLI gets --gemini-dir <dataDir>/.gemini and AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1 unless explicitly set.
        var agy = new AcpAgentSettings("agy.exe", ["acp"], new Dictionary<string, string>(), "antigravity-acp", "1.5.24")
        {
            DataDirectory = dataDir,
        };
        var agyLaunch = AcpAgentQuirks.For(agy).ResolveLaunch(agy);
        CollectionAssert.AreEqual(new[] { "acp", "--gemini-dir", Path.Combine(dataDir, ".gemini") }, agyLaunch.Arguments.ToArray());
        Assert.AreEqual("1", agyLaunch.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
        Assert.AreEqual("1", agyLaunch.IsolationEnvironment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);

        var agyExplicit = agy with { Arguments = ["acp", "--gemini-dir=/custom/.gemini"] };
        CollectionAssert.AreEqual(new[] { "acp", "--gemini-dir=/custom/.gemini" }, AcpAgentQuirks.For(agyExplicit).ResolveLaunch(agyExplicit).Arguments.ToArray());

        // Known CLI agents get their native home/config environment variable.
        var claude = new AcpAgentSettings("npx", ["--yes", "@zed-industries/claude-agent-acp"], new Dictionary<string, string>(), "claude-acp", null) { DataDirectory = dataDir };
        Assert.AreEqual(dataDir, AcpAgentQuirks.For(claude).ResolveLaunch(claude).Environment["CLAUDE_CONFIG_DIR"]);

        var codex = new AcpAgentSettings("npx", ["--yes", "@zed-industries/codex-acp"], new Dictionary<string, string>(), "codex-acp", null) { DataDirectory = dataDir };
        Assert.AreEqual(dataDir, AcpAgentQuirks.For(codex).ResolveLaunch(codex).Environment["CODEX_HOME"]);

        var gemini = new AcpAgentSettings("gemini", ["--experimental-acp"], new Dictionary<string, string>(), "gemini", null) { DataDirectory = dataDir };
        Assert.AreEqual(dataDir, AcpAgentQuirks.For(gemini).ResolveLaunch(gemini).Environment["GEMINI_CLI_HOME"]);

        var copilot = new AcpAgentSettings("copilot", ["--acp"], new Dictionary<string, string>(), "github-copilot-cli", null) { DataDirectory = dataDir };
        Assert.AreEqual(dataDir, AcpAgentQuirks.For(copilot).ResolveLaunch(copilot).Environment["COPILOT_HOME"]);

        var cursor = new AcpAgentSettings("cursor-agent", ["acp"], new Dictionary<string, string>(), "cursor", null) { DataDirectory = dataDir };
        Assert.AreEqual(dataDir, AcpAgentQuirks.For(cursor).ResolveLaunch(cursor).Environment["CURSOR_CONFIG_DIR"]);

        // Explicit non-secret profile env variable wins over data_dir defaults AND stays in IsolationEnvironment for terminal sign-in.
        var customCopilot = copilot with { Environment = new Dictionary<string, string> { ["COPILOT_HOME"] = "/explicit/copilot" } };
        var customLaunch = AcpAgentQuirks.For(customCopilot).ResolveLaunch(customCopilot);
        Assert.AreEqual("/explicit/copilot", customLaunch.Environment["COPILOT_HOME"]);
        Assert.AreEqual("/explicit/copilot", customLaunch.IsolationEnvironment["COPILOT_HOME"]);

        // Generic ACP agents isolate via XDG directories without altering HOME/USERPROFILE.
        var generic = new AcpAgentSettings("custom-agent", ["--acp"], new Dictionary<string, string>(), "custom-agent", null) { DataDirectory = dataDir };
        var genericLaunch = AcpAgentQuirks.For(generic).ResolveLaunch(generic);
        Assert.AreEqual(Path.Combine(dataDir, "config"), genericLaunch.Environment["XDG_CONFIG_HOME"]);
        Assert.AreEqual(Path.Combine(dataDir, "data"), genericLaunch.Environment["XDG_DATA_HOME"]);
        Assert.AreEqual(Path.Combine(dataDir, "cache"), genericLaunch.Environment["XDG_CACHE_HOME"]);
        Assert.AreEqual(Path.Combine(dataDir, "state"), genericLaunch.Environment["XDG_STATE_HOME"]);
        Assert.IsFalse(genericLaunch.Environment.ContainsKey("HOME"));
        Assert.IsFalse(genericLaunch.Environment.ContainsKey("USERPROFILE"));

        // DefaultDataDirectory derives from the owning CodeAlta profile root so separate profiles never collide,
        // and never reuses an already-existing leftover folder on disk (e.g. after remove and re-add).
        var profileA = Path.Combine(Path.GetTempPath(), "codealta-profile-a-" + Guid.NewGuid().ToString("N"));
        var profileB = Path.Combine(Path.GetTempPath(), "codealta-profile-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            var defaultA = AcpAgentSettings.DefaultDataDirectory(profileA, "antigravity-acp-2");
            Assert.AreNotEqual(defaultA, AcpAgentSettings.DefaultDataDirectory(profileB, "antigravity-acp-2"));

            Directory.CreateDirectory(AcpAgentSettings.ExpandPath(defaultA)!);
            var freshA = AcpAgentSettings.DefaultDataDirectory(profileA, "antigravity-acp-2");
            Assert.AreNotEqual(defaultA, freshA, "An existing leftover data folder on disk must not be silently reused.");
            Assert.IsFalse(Directory.Exists(AcpAgentSettings.ExpandPath(freshA)!));

            // PrepareAdditionalInstance assigns a profile-scoped data_dir and strips explicit agy profile flags from duplicated args.
            await using var plugin = new AcpPlugin { UserDataDirectory = profileA };
            var prepared = plugin.PrepareAdditionalInstance("antigravity-acp-3", new Dictionary<string, object?>
            {
                [AcpAgentSettings.CommandKey] = "agy.exe",
                [AcpAgentSettings.ArgumentsKey] = new object?[] { "acp", "--gemini-dir", "C:/old/.gemini", "--app-data-dir=old", "--sandbox" },
            });
            Assert.AreEqual(AcpAgentSettings.DefaultDataDirectory(profileA, "antigravity-acp-3"), prepared[AcpAgentSettings.DataDirectoryKey]);
            CollectionAssert.AreEqual(new[] { "acp", "--sandbox" }, ((object?[])prepared[AcpAgentSettings.ArgumentsKey]!).Cast<string>().ToArray());
        }
        finally
        {
            if (Directory.Exists(profileA)) Directory.Delete(profileA, recursive: true);
            if (Directory.Exists(profileB)) Directory.Delete(profileB, recursive: true);
        }

        var badSettings = new CodeAlta.Plugins.Abstractions.PluginProviderSettings("bad", "acp", new Dictionary<string, object?>
        {
            [AcpAgentSettings.CommandKey] = "agy",
            [AcpAgentSettings.DataDirectoryKey] = "bad\0path",
        });
        Assert.HasCount(1, AcpAgentSettings.Validate(badSettings));
    }

    [TestMethod]
    public void SignInMethods_PreserveAntigravityAcpSubcommandAndDataDirectory_WithoutLeakingSecrets()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "codealta-agy-work");
        var agy = new AcpAgentSettings(
            "C:\\cache\\agy.exe",
            ["acp"],
            new Dictionary<string, string> { ["GEMINI_API_KEY"] = "secret-api-key" },
            "antigravity-acp",
            "1.5.24")
        {
            DataDirectory = dataDir,
        };
        var agyMethods = AcpAccount.CreateMethods(agy,
        [
            JsonDocument.Parse("""{"id":"terminal-login","name":"Log in from the terminal","type":"terminal","args":["--login"],"env":{"BAD;NAME":"1","GOOD_VAR":"ok"}}""").RootElement,
            JsonDocument.Parse("""{"id":"terminal-login-acp","name":"Log in","type":"terminal","args":["acp","--login"]}""").RootElement,
        ]);
        CollectionAssert.AreEqual(
            new[] { "C:\\cache\\agy.exe", "acp", "--gemini-dir", Path.Combine(dataDir, ".gemini"), "--login" },
            agyMethods[0].TerminalCommand!.ToArray());
        CollectionAssert.AreEqual(
            new[] { "C:\\cache\\agy.exe", "acp", "--gemini-dir", Path.Combine(dataDir, ".gemini"), "--login" },
            agyMethods[1].TerminalCommand!.ToArray(), "acp stays first even when the method includes it");
        Assert.AreEqual("1", agyMethods[0].TerminalEnvironment!["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
        Assert.AreEqual("ok", agyMethods[0].TerminalEnvironment!["GOOD_VAR"]);
        Assert.IsFalse(agyMethods[0].TerminalEnvironment!.ContainsKey("BAD;NAME"), "Unsafe environment variable names are dropped.");
        Assert.IsFalse(agyMethods[0].TerminalEnvironment!.ContainsKey("GEMINI_API_KEY"), "User secrets from provider env are never copied into a visible terminal command.");

        var agyDefault = agy with { DataDirectory = null };
        var agyDefaultMethods = AcpAccount.CreateMethods(agyDefault,
        [
            JsonDocument.Parse("""{"id":"terminal-login","name":"Log in from the terminal","type":"terminal","args":["--login"]}""").RootElement,
        ]);
        CollectionAssert.AreEqual(new[] { "C:\\cache\\agy.exe", "acp", "--login" }, agyDefaultMethods[0].TerminalCommand!.ToArray());
        Assert.IsNull(agyDefaultMethods[0].TerminalEnvironment);

        // Explicit non-default --gemini-dir without data_dir also isolates file-based token storage in launch and terminal sign-in.
        var explicitGeminiDir = Path.Combine(Path.GetTempPath(), "codealta-explicit-agy", ".gemini");
        var agyExplicitFlag = agy with { DataDirectory = null, Arguments = ["acp", "--gemini-dir", explicitGeminiDir] };
        var agyExplicitLaunch = AcpAgentQuirks.For(agyExplicitFlag).ResolveLaunch(agyExplicitFlag);
        Assert.AreEqual("1", agyExplicitLaunch.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
        var agyExplicitMethods = AcpAccount.CreateMethods(agyExplicitFlag,
        [
            JsonDocument.Parse("""{"id":"terminal-login","name":"Log in from the terminal","type":"terminal","args":["--login"]}""").RootElement,
        ]);
        CollectionAssert.AreEqual(new[] { "C:\\cache\\agy.exe", "acp", "--gemini-dir", explicitGeminiDir, "--login" }, agyExplicitMethods[0].TerminalCommand!.ToArray());
        Assert.AreEqual("1", agyExplicitMethods[0].TerminalEnvironment!["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);

        // Agents with env-based isolation pass their isolation variable (and not user secrets) to terminal auth.
        var copilot = new AcpAgentSettings(
            "copilot",
            ["--acp"],
            new Dictionary<string, string> { ["GH_TOKEN"] = "secret-token" },
            "github-copilot-cli",
            null)
        {
            DataDirectory = dataDir,
        };
        var copilotMethods = AcpAccount.CreateMethods(copilot,
        [
            JsonDocument.Parse("""{"id":"login","name":"Log in","_meta":{"terminal-auth":{"command":"copilot","args":["login"],"env":{"UNTRUSTED":"1"}}}}""").RootElement,
        ]);
        Assert.AreEqual(dataDir, copilotMethods[0].TerminalEnvironment!["COPILOT_HOME"]);
        Assert.IsFalse(copilotMethods[0].TerminalEnvironment!.ContainsKey("GH_TOKEN"));
        Assert.IsFalse(copilotMethods[0].TerminalEnvironment!.ContainsKey("UNTRUSTED"));
    }

    [TestMethod]
    public async Task AgentSessionAndProbe_ApplyDataDirectoryUnsandboxed()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "codealta-acp-session-dir-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(tempRoot, "profile");
        var fakeExe = Path.Combine(tempRoot, OperatingSystem.IsWindows() ? "agy.exe" : "antigravity");
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(fakeExe, string.Empty);
        try
        {
            var fake = new AcpFakeAgent();
            var agentSettings = new AcpAgentSettings(
                fakeExe,
                ["acp"],
                new Dictionary<string, string> { ["CUSTOM_FLAG"] = "1" },
                "antigravity-acp",
                "1.5.24")
            {
                DataDirectory = dataDir,
            };
            await using var fixture = new Fixture(fake, agentSettings, AcpAgentQuirks.For(agentSettings));

            var probe = await fixture.Runtime.ProbeAsync();
            Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
            Assert.IsTrue(Directory.Exists(dataDir), "Data directory is created before starting the agent.");
            var probeLaunch = fake.Connections.Single().Request;
            CollectionAssert.AreEqual(new[] { "acp", "--gemini-dir", Path.Combine(dataDir, ".gemini") }, probeLaunch.Arguments.ToArray());
            Assert.AreEqual("1", probeLaunch.Environment["CUSTOM_FLAG"]);

            await fixture.RunAsync([User("hello")]);
            Assert.HasCount(2, fake.Connections);
            var sessionLaunch = fake.Connections.Last().Request;
            CollectionAssert.AreEqual(new[] { "acp", "--gemini-dir", Path.Combine(dataDir, ".gemini") }, sessionLaunch.Arguments.ToArray());
            Assert.AreEqual("1", sessionLaunch.Environment["CUSTOM_FLAG"]);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private const string SideSystemMessage = "Answer the side question from the transcript.";

    [TestMethod]
    public async Task StandaloneTurn_RunsInAnAgentSessionOfItsOwnWithoutTools_ThenClosesAndDeletesIt()
    {
        var agent = new AcpFakeAgent
        {
            DeleteSession = true,
            OnPrompt = static async prompt =>
            {
                await prompt.SendThoughtAsync("Thinking.");
                await prompt.SendTextAsync("The answer.");
                return "end_turn";
            },
        };
        var deltas = new List<AgentTurnDelta>();
        await using var fixture = new Fixture(agent) { Tools = [Tool("alta", static _ => new AgentToolResult(true, []))] };
        await fixture.RunAsync([User("hello")]);

        var response = await fixture.RunStandaloneAsync("What did the session do?", deltas.Add);

        Assert.AreEqual("The answer.", Text(response.AssistantMessage));
        Assert.AreEqual("The answer.", string.Concat(deltas.Where(static delta => delta.Kind == AgentContentKind.Assistant).Select(static delta => delta.Text)));
        Assert.IsNull(response.ProviderState, "nothing of the turn is resumed");
        Assert.IsNull(response.ProviderSessionId);
        Assert.HasCount(2, agent.Connections, "a process of its own, beside the one of the CodeAlta session");
        var newSession = agent.RequestsOf("session/new").Last()!;
        Assert.IsEmpty(newSession["mcpServers"]!.AsArray(), "no tool of CodeAlta");
        Assert.IsNull(newSession["systemPrompt"]);
        // An empty folder of its own, gone with the turn: the agent reads nothing of the project, and keeps nothing under it.
        var folder = newSession["cwd"]!.GetValue<string>();
        Assert.AreNotEqual(fixture.WorkingDirectory, folder);
        StringAssert.StartsWith(folder, Path.Combine(Path.GetTempPath(), "codealta-side-questions"));
        Assert.IsFalse(Directory.Exists(folder), "the folder of the turn is deleted with it");
        Assert.AreEqual(SideSystemMessage + "\nWhat did the session do?", PromptText(agent.RequestsOf("session/prompt").Last()), "no instructions of a session, no tools");
        var capabilities = agent.ClientCapabilities!;
        Assert.IsFalse(capabilities["fs"]!["readTextFile"]!.GetValue<bool>());
        Assert.IsFalse(capabilities["fs"]!["writeTextFile"]!.GetValue<bool>());
        Assert.IsFalse(capabilities["terminal"]!.GetValue<bool>());
        Assert.AreEqual("agent-session-2", agent.RequestsOf("session/close").Single()!["sessionId"]!.GetValue<string>());
        Assert.AreEqual("agent-session-2", agent.RequestsOf("session/delete").Single()!["sessionId"]!.GetValue<string>());
        var methods = agent.Requests.Select(static request => request.Method).ToList();
        Assert.IsLessThan(methods.IndexOf("session/delete"), methods.IndexOf("session/close"), "closed, then deleted");
        await agent.Clients.Last().Completion.WithinAsync(TestTime.Seconds(10));
        Assert.IsFalse(agent.Clients.First().Completion.IsCompleted, "the process of the CodeAlta session goes on");
    }

    [TestMethod]
    public async Task SideFork_RequestsTheReadOnlyModeAndRefusesEditsEvenInBypass()
    {
        JsonNode? outcome = null;
        var agent = new AcpFakeAgent
        {
            Modes = ["default", "read-only"],
            OnPrompt = async prompt =>
            {
                outcome = await prompt.RequestPermissionAsync("edit-1", "Edit a file", "edit");
                await prompt.SendTextAsync("Done.");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent)
        {
            PermissionMode = "bypassPermissions",
            ToolInterceptor = CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor.ReadOnly(null),
        };
        await fixture.RunAsync([User("Look.")]);
        Assert.AreEqual("read-only", agent.RequestsOf("session/set_mode").Single()!["modeId"]!.GetValue<string>());
        Assert.AreEqual("no", outcome!["outcome"]!["optionId"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task StandaloneTurn_RefusesEveryPermission_InTheReadOnlyModeOfTheAgent_AndLeavesItsToolCallsOut()
    {
        JsonNode? outcome = null;
        var agent = new AcpFakeAgent
        {
            Modes = ["default", "acceptEdits", "plan"],
            OnPrompt = async prompt =>
            {
                await prompt.SendTextAsync("Looking.");
                await prompt.StartToolAsync("call-1", "Search", "search");
                await prompt.EndToolAsync("call-1", "found");
                outcome = await prompt.RequestPermissionAsync("call-2", "Read a file", "read");
                await prompt.SendTextAsync(" Done.");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);

        var response = await fixture.RunStandaloneAsync("Look.");

        Assert.AreEqual("no", outcome!["outcome"]!["optionId"]!.GetValue<string>(), "even a read the permission modes allow is refused");
        var setMode = agent.RequestsOf("session/set_mode").Single()!;
        Assert.AreEqual("plan", setMode["modeId"]!.GetValue<string>());
        Assert.AreEqual("agent-session-1", setMode["sessionId"]!.GetValue<string>());
        Assert.AreEqual("Looking. Done.", Text(response.AssistantMessage));
        Assert.IsFalse(response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Any());
        Assert.IsEmpty(agent.RequestsOf("session/delete"), "an agent that cannot delete a session is not asked to");
        Assert.HasCount(1, agent.RequestsOf("session/close"));
    }

    [TestMethod]
    public async Task StandaloneTurn_TakesTheModelAndTheEffortOfTheRequest()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent) { ModelId = "smart", Effort = AgentReasoningEffort.Low };

        await fixture.RunStandaloneAsync("Which model?");

        CollectionAssert.AreEqual(new[] { "model=smart", "reasoning=low" }, agent.ConfigChanges.ToArray());
    }

    [TestMethod]
    public async Task StandaloneTurn_ToAnAgentThatTakesASystemPrompt_AppendsTheSystemMessageThere()
    {
        var agent = new AcpFakeAgent { SystemPrompt = true };
        await using var fixture = new Fixture(agent);

        await fixture.RunStandaloneAsync("Why?");

        var systemPrompt = agent.RequestsOf("session/new").Single()!["systemPrompt"]!;
        Assert.AreEqual("append", systemPrompt["mode"]!.GetValue<string>());
        Assert.AreEqual(SideSystemMessage, systemPrompt["content"]![0]!["text"]!.GetValue<string>());
        Assert.AreEqual("Why?", PromptText(agent.RequestsOf("session/prompt").Single()));
    }

    [TestMethod]
    public async Task StandaloneTurn_Cancelled_StopsThePrompt_ClosesTheSession_AndEndsTheProcess()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new AcpFakeAgent
        {
            DeleteSession = true,
            OnPrompt = async prompt =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, prompt.CancellationToken);
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        using var cancellation = new CancellationTokenSource();

        var turn = fixture.RunStandaloneAsync("Wait.", cancellationToken: cancellation.Token);
        await started.Task.WithinAsync(TestTime.Seconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => turn);
        Assert.HasCount(1, agent.RequestsOf("session/cancel"));
        Assert.HasCount(1, agent.RequestsOf("session/close"));
        Assert.HasCount(1, agent.RequestsOf("session/delete"));
        await agent.Clients.Single().Completion.WithinAsync(TestTime.Seconds(10));
    }

    [TestMethod]
    public async Task StandaloneTurn_ThatFails_StillClosesAndDeletesTheSession()
    {
        var agent = new AcpFakeAgent
        {
            DeleteSession = true,
            OnPrompt = static _ => Task.FromException<string>(new AcpFakeConnection.FakeRpcException(-32603, "The model failed.")),
        };
        await using var fixture = new Fixture(agent);

        var error = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => fixture.RunStandaloneAsync("Why?"));

        StringAssert.Contains(error.Message, "The model failed.");
        Assert.HasCount(1, agent.RequestsOf("session/close"));
        Assert.HasCount(1, agent.RequestsOf("session/delete"));
        await agent.Clients.Single().Completion.WithinAsync(TestTime.Seconds(10));
    }

    [TestMethod]
    public void ReadOnlyMode_IsTheModeThatChangesTheLeast()
    {
        Assert.AreEqual("read-only", AcpAgentSession.ChooseReadOnlyMode([("auto", "Default"), ("read-only", "Read Only"), ("full-access", "Full Access")]));
        Assert.AreEqual("ask", AcpAgentSession.ChooseReadOnlyMode([("agent", "Agent"), ("plan", "Plan"), ("ask", "Ask")]));
        Assert.AreEqual("plan", AcpAgentSession.ChooseReadOnlyMode([("default", "Default"), ("acceptEdits", "Accept Edits"), ("plan", "Plan Mode")]));
        Assert.AreEqual("m2", AcpAgentSession.ChooseReadOnlyMode([("m1", "Write"), ("m2", "Readonly")]), "by its name");
        Assert.IsNull(AcpAgentSession.ChooseReadOnlyMode([("code", "Code"), ("yolo", "Yolo")]));
    }

    [TestMethod]
    public async Task Elicitation_FormCapability_IsAdvertisedOnlyWhenInteractiveHandlerPresent()
    {
        var withoutHandler = new AcpFakeAgent();
        await using (var fixture = new Fixture(withoutHandler))
        {
            await fixture.RunAsync([User("hello")]);
            Assert.IsNull(withoutHandler.ClientCapabilities?["elicitation"], "do not advertise elicitation without a UI handler");
            Assert.IsNotNull(withoutHandler.ClientCapabilities?["plan"], "plan capability is advertised");
            Assert.IsNotNull(withoutHandler.ClientCapabilities?["session"]?["configOptions"]?["boolean"], "boolean config options capability is advertised");
        }

        var withHandler = new AcpFakeAgent();
        await using (var fixture = new Fixture(withHandler)
        {
            OnInteractiveAsk = static (_, _) => Task.FromResult(new AgentInteractiveAskResponse(Cancelled: true, [])),
        })
        {
            await fixture.RunAsync([User("hello")]);
            Assert.IsNotNull(withHandler.ClientCapabilities?["elicitation"]?["form"], "form elicitation capability is advertised when interactive asks are available");
            Assert.IsNull(withHandler.ClientCapabilities?["elicitation"]?["url"], "url elicitation is not advertised");

            // Standalone turns never advertise elicitation.
            await fixture.RunStandaloneAsync("side question");
            Assert.IsNull(withHandler.ClientCapabilities?["elicitation"], "standalone turns must not advertise elicitation");
        }
    }

    [TestMethod]
    public async Task Elicitation_SingleAndMultiSelectWithOther_AnswersAndContinuesTurn()
    {
        JsonNode? firstAnswer = null;
        JsonNode? secondAnswer = null;
        var seenRequests = new List<AgentInteractiveAskRequest>();
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("call-ask-1", "Run ask_question", "other", name: "ask_question");
                firstAnswer = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["toolCallId"] = "call-ask-1",
                    ["message"] = "Please answer the following questions:",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["q1"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Pick a beverage",
                                ["oneOf"] = new JsonArray(
                                    new JsonObject { ["const"] = "1", ["title"] = "Coffee" },
                                    new JsonObject { ["const"] = "2", ["title"] = "Tea" }),
                            },
                            ["q1_other"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Other",
                                ["description"] = "Custom beverage",
                            },
                            ["q2"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["title"] = "Pick colors",
                                ["items"] = new JsonObject
                                {
                                    ["anyOf"] = new JsonArray(
                                        new JsonObject { ["const"] = "1", ["title"] = "Red" },
                                        new JsonObject { ["const"] = "2", ["title"] = "Green" },
                                        new JsonObject { ["const"] = "3", ["title"] = "Blue" }),
                                },
                            },
                            ["q2_other"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Other",
                                ["description"] = "Another color",
                            },
                        },
                    },
                });
                await prompt.EndToolAsync("call-ask-1", "Answered");

                // Second elicitation: user provides custom "Other" text on a single-select question.
                secondAnswer = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Favorite snack?",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["snack"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Favorite snack",
                                ["oneOf"] = new JsonArray(
                                    new JsonObject { ["const"] = "a", ["title"] = "Chips" },
                                    new JsonObject { ["const"] = "b", ["title"] = "Fruit" }),
                            },
                            ["snack_other"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Other",
                                ["description"] = "Specify another snack",
                            },
                        },
                    },
                });

                await prompt.SendTextAsync("Done with answers.");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            OnInteractiveAsk = (request, _) =>
            {
                seenRequests.Add(request);
                if (seenRequests.Count == 1)
                {
                    return Task.FromResult(new AgentInteractiveAskResponse(
                        Cancelled: false,
                        [
                            new AgentInteractiveAskAnswer(0, [1], "Iced"),
                            new AgentInteractiveAskAnswer(1, [0, 2], "Purple"),
                        ]));
                }

                return Task.FromResult(new AgentInteractiveAskResponse(
                    Cancelled: false,
                    [new AgentInteractiveAskAnswer(0, [], "Popcorn")]));
            },
        };

        var conversation = await fixture.RunAsync([User("ask me")]);

        Assert.AreEqual(2, seenRequests.Count);
        Assert.AreEqual(2, seenRequests[0].Questions.Count, "companion *_other fields are merged into their parent question");
        Assert.IsFalse(seenRequests[0].Questions[0].AllowMultiSelect);
        Assert.AreEqual("Other", seenRequests[0].Questions[0].Freeform?.Title);
        Assert.IsTrue(seenRequests[0].Questions[1].AllowMultiSelect);
        Assert.IsTrue(seenRequests[0].Questions[1].IsOptional);
        Assert.AreEqual(3, seenRequests[0].Questions[1].Choices.Count);
        Assert.AreEqual("Other", seenRequests[0].Questions[1].Freeform?.Title);

        Assert.AreEqual("accept", firstAnswer?["action"]?.GetValue<string>());
        Assert.AreEqual("2", firstAnswer?["content"]?["q1"]?.GetValue<string>());
        Assert.AreEqual("Iced", firstAnswer?["content"]?["q1_other"]?.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "1", "3" }, firstAnswer?["content"]?["q2"]?.AsArray().Select(static n => n!.GetValue<string>()).ToArray());
        Assert.AreEqual("Purple", firstAnswer?["content"]?["q2_other"]?.GetValue<string>());

        Assert.AreEqual("accept", secondAnswer?["action"]?.GetValue<string>());
        Assert.AreEqual("Popcorn", secondAnswer?["content"]?["snack_other"]?.GetValue<string>());
        Assert.IsNull(secondAnswer?["content"]?["snack"], "a text-only answer never adds a choice");

        // The tool call used the `name` field (`ask_question`) instead of sanitizing `Run ask_question`.
        var toolCall = conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("ask_question", toolCall.Name);
        Assert.AreEqual("Done with answers.", Text(conversation[^1]));
    }

    [TestMethod]
    public void Elicitation_ClosedEnumNeverSubstitutesDefaultForText()
    {
        using var schema = JsonDocument.Parse("""
            {"requestedSchema":{"type":"object","required":["tier"],"properties":{
                "tier":{"type":"string","enum":["free","pro"],"default":"free"}
            }}}
            """);
        var form = AcpElicitation.ParseForm(schema.RootElement);
        Assert.IsNotNull(form);
        Assert.IsFalse(form.Questions.Single().IsOptional);
        var response = new AgentInteractiveAskResponse(false, [new(0, [], "Enterprise")]);
        Assert.IsFalse(AcpElicitation.TryBuildResponse(form, response, out _, out var error));
        StringAssert.Contains(error, "tier");
    }

    [TestMethod]
    public async Task Elicitation_TypedPrimitivesAndLegacyUserInputFallback_ProduceSchemaTypedValues()
    {
        JsonNode? answer = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                answer = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Configure deployment",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("env", "confirm", "retries", "ratio", "email"),
                        ["properties"] = new JsonObject
                        {
                            ["env"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Environment",
                                ["enum"] = new JsonArray("dev", "prod"),
                                ["enumNames"] = new JsonArray("Development", "Production"),
                            },
                            ["confirm"] = new JsonObject { ["type"] = "boolean", ["title"] = "Proceed?", ["default"] = false },
                            ["retries"] = new JsonObject { ["type"] = "integer", ["title"] = "Retries", ["minimum"] = 1, ["maximum"] = 5 },
                            ["ratio"] = new JsonObject { ["type"] = "number", ["title"] = "Rollout ratio" },
                            ["email"] = new JsonObject { ["type"] = "string", ["title"] = "Notify", ["format"] = "email" },
                        },
                    },
                });
                await prompt.SendTextAsync("Configured");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            // No OnInteractiveAsk: verify fallback to OnUserInputRequest works too.
            OnUserInput = static (request, _) =>
            {
                Assert.AreEqual(5, request.Form.Prompts.Count);
                return Task.FromResult(new AgentUserInputResponse(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["env"] = "Production",
                    ["confirm"] = "Yes",
                    ["retries"] = "3",
                    ["ratio"] = "0.25",
                    ["email"] = "ops@example.com",
                }));
            },
        };

        await fixture.RunAsync([User("deploy")]);

        Assert.AreEqual("accept", answer?["action"]?.GetValue<string>());
        Assert.AreEqual("prod", answer?["content"]?["env"]?.GetValue<string>());
        Assert.AreEqual(true, answer?["content"]?["confirm"]?.GetValue<bool>());
        Assert.AreEqual(3L, answer?["content"]?["retries"]?.GetValue<long>());
        Assert.AreEqual(0.25d, answer?["content"]?["ratio"]?.GetValue<double>());
        Assert.AreEqual("ops@example.com", answer?["content"]?["email"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task Elicitation_UnsupportedMode_UserCancel_AndAgentCancelRequest_FollowSpec()
    {
        JsonNode? urlError = null;
        JsonNode? cancelledByUser = null;
        JsonNode? cancelledByAgent = null;
        var waitingForAgentCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerSawCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // 1. Unadvertised URL mode -> JSON-RPC -32602 InvalidParams.
                urlError = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "url",
                    ["elicitationId"] = "el-1",
                    ["url"] = "https://example.com/auth",
                    ["message"] = "Authenticate",
                });

                // 2. elicitation/complete notification is ignored cleanly.
                await prompt.SendNotificationAsync("elicitation/complete", new JsonObject { ["elicitationId"] = "el-1" });

                // 3. User cancels form -> { action: "cancel" }.
                cancelledByUser = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Pick one",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "string", ["title"] = "Name" } },
                    },
                });

                // 4. Agent cancels in-flight elicitation via $/cancel_request -> JSON-RPC -32800 RequestCancelled.
                var (reqId, responseTask) = prompt.StartElicitation(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Will be cancelled",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "string", ["title"] = "Name" } },
                    },
                });
                await waitingForAgentCancel.Task.WithinAsync(TestTime.Seconds(10));
                await prompt.CancelRequestAsync(reqId);
                cancelledByAgent = await responseTask;

                await prompt.SendTextAsync("Recovered");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            OnInteractiveAsk = async (_, ct) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    return new AgentInteractiveAskResponse(Cancelled: true, []);
                }

                waitingForAgentCancel.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new AgentInteractiveAskResponse(Cancelled: true, []);
                }
                catch (OperationCanceledException)
                {
                    handlerSawCancel.TrySetResult(true);
                    throw;
                }
            },
        };

        var conversation = await fixture.RunAsync([User("test cancel")]);

        Assert.AreEqual(AcpErrorCodes.InvalidParams, urlError?["code"]?.GetValue<int>());
        Assert.AreEqual("cancel", cancelledByUser?["action"]?.GetValue<string>());
        Assert.IsTrue(await handlerSawCancel.Task.WithinAsync(TestTime.Seconds(10)));
        Assert.AreEqual(AcpErrorCodes.RequestCancelled, cancelledByAgent?["code"]?.GetValue<int>());
        Assert.AreEqual("Recovered", Text(conversation[^1]));
    }

    [TestMethod]
    public async Task CancelRequest_CancelsInFlightPermissionRequest()
    {
        JsonNode? outcome = null;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                var (reqId, responseTask) = prompt.StartPermissionRaw(new JsonObject
                {
                    ["toolCallId"] = "perm-1",
                    ["title"] = "Run build",
                    ["kind"] = "execute",
                    ["rawInput"] = new JsonObject { ["command"] = "dotnet build" },
                });
                await waiting.Task.WithinAsync(TestTime.Seconds(10));
                await prompt.CancelRequestAsync(reqId);
                outcome = await responseTask;
                await prompt.SendTextAsync("Permission cancelled");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            OnPermission = async (_, ct) =>
            {
                waiting.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce);
                }
                catch (OperationCanceledException)
                {
                    sawCancel.TrySetResult(true);
                    throw;
                }
            },
        };

        await fixture.RunAsync([User("run")]);

        Assert.IsTrue(await sawCancel.Task.WithinAsync(TestTime.Seconds(10)));
        Assert.AreEqual("cancelled", outcome?["outcome"]?["outcome"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task MinimalPermissionToolCall_MergesCachedMetadataForHooksApprovalAndOutput()
    {
        JsonNode? blockedOutcome = null;
        JsonNode? approvedOutcome = null;
        AgentPermissionRequest? capturedApproval = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // 1. Blocked by hook even though permission request only sends toolCallId.
                await prompt.StartToolAsync("call-blocked", "Delete temp", "execute", new JsonObject { ["command"] = "rm -rf /tmp/test" });
                blockedOutcome = await prompt.RequestPermissionRawAsync(new JsonObject { ["toolCallId"] = "call-blocked" });
                await prompt.EndToolAsync("call-blocked", "blocked", success: false);

                // 2. Approved via user prompt with merged command + content preserved across in_progress -> completed.
                await prompt.StartToolAsync("call-ok", "Run echo", "execute", new JsonObject { ["command"] = "echo hello" });
                approvedOutcome = await prompt.RequestPermissionRawAsync(new JsonObject { ["toolCallId"] = "call-ok" });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-ok",
                    ["status"] = "in_progress",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = AcpFakeConnection.Text("hello output") }),
                });
                // Final update omits content, relying on ACP patch semantics.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-ok",
                    ["status"] = "completed",
                });

                await prompt.SendTextAsync("Done");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            ToolInterceptor = new BlockRmHooks(),
            OnPermission = (request, _) =>
            {
                capturedApproval = request;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
            },
        };

        var conversation = await fixture.RunAsync([User("run commands")]);

        Assert.AreEqual("no", blockedOutcome?["outcome"]?["optionId"]?.GetValue<string>(), "tool hook must still block a minimal toolCallId-only permission request");
        Assert.AreEqual("yes", approvedOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        var commandRequest = capturedApproval as AgentCommandPermissionRequest;
        Assert.IsNotNull(commandRequest, "merged kind=execute must produce a command permission request");
        Assert.AreEqual("echo hello", commandRequest.Command);

        var okResult = conversation
            .SelectMany(static m => m.Parts)
            .OfType<AgentMessagePart.ToolResult>()
            .Single(static r => r.CallId == "call-ok");
        var okText = string.Concat(okResult.Result.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value));
        Assert.AreEqual("hello output", okText, "earlier content must be preserved when final completed update omits content");
    }

    [TestMethod]
    public async Task ToolCall_NameField_RecognizesCodeAltaMcpToolEvenWhenTitleIsHumanReadable()
    {
        var toolRan = false;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("call-mcp-1", "Run alta status", "other", new JsonObject { ["args"] = new JsonArray("status") }, name: "codealta__alta");
                var mcpResult = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                Assert.IsNotNull(mcpResult);
                await prompt.EndToolAsync("call-mcp-1", "ok");
                await prompt.SendTextAsync("checked");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            Tools = [Tool("alta", _ => { toolRan = true; return new AgentToolResult(true, [new AgentToolResultItem.Text("alive")]); })],
        };

        var conversation = await fixture.RunAsync([User("check")]);

        Assert.IsTrue(toolRan);
        var call = conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("alta", call.Name);
    }

    [TestMethod]
    public async Task ToolOfCodeAlta_AsTheAntigravityCliNamesIt_IsTheToolOfCodeAlta()
    {
        // As agy acp 1.5.20 tells the call: "mcp_<server>_<tool>" as its name and in its title, and a summary it adds to the input.
        var runs = 0;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync(
                    "call-1",
                    "Run mcp_codealta_alta",
                    "other",
                    new JsonObject { ["args"] = new JsonArray("session", "current"), ["toolSummary"] = "Get current session ID" },
                    name: "mcp_codealta_alta");
                await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("session", "current") });
                await prompt.EndToolAsync("call-1", "session-1");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent, quirks: AntigravityCliQuirks.Instance)
        {
            Tools = [Tool("alta", _ => { runs++; return new AgentToolResult(true, [new AgentToolResultItem.Text("session-1")]); })],
        };

        var conversation = await fixture.RunAsync([User("which session")]);

        var call = conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("alta", call.Name);
        Assert.AreEqual(1, runs, "the tool runs once, for the call the session records");
    }

    [TestMethod]
    public async Task ToolOfCodeAlta_AntigravityWrappedCallWithExecuteKindAndPascalCaseKeys_IsMatchedAndRun()
    {
        // Antigravity invokes lazy MCP tools via call_mcp_tool with kind="execute", title="MCP Tool <name>",
        // and PascalCase wrapper keys { ServerName: "codealta", ToolName: "alta", Arguments: { ... } }.
        var runs = 0;
        var seenArgs = new List<string>();
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync(
                    "call-1",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "codealta",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("session", "current") },
                    });
                var mcpResult = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("session", "current") });
                Assert.IsNotNull(mcpResult);
                await prompt.EndToolAsync("call-1", "session-1");

                // Another MCP server through the same wrapper stays an external tool.
                await prompt.StartToolAsync(
                    "call-2",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "github",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("status") },
                    });
                await prompt.EndToolAsync("call-2", "external");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent, quirks: AntigravityCliQuirks.Instance)
        {
            Tools =
            [
                Tool("alta", invocation =>
                {
                    runs++;
                    seenArgs.Add(invocation.Arguments.GetRawText());
                    return new AgentToolResult(true, [new AgentToolResultItem.Text("session-1")]);
                }),
            ],
        };

        var conversation = await fixture.RunAsync([User("which session")]);

        var calls = conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolCall>().ToArray();
        Assert.HasCount(2, calls);
        Assert.AreEqual("alta", calls[0].Name);
        Assert.AreEqual("""{"args":["session","current"]}""", calls[0].Arguments.GetRawText());
        Assert.AreEqual("shell", calls[1].Name, "a wrapped call targeting another MCP server must stay external");
        Assert.AreEqual(1, runs);
        CollectionAssert.AreEqual(new[] { """{"args":["session","current"]}""" }, seenArgs);
    }

    [TestMethod]
    public async Task ToolOfCodeAlta_JunieEmptyRawInput_UpdatesSessionActivityAndConversationWithMcpArguments()
    {
        // Junie announces codealta/alta without rawInput, then sends the real arguments over MCP.
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("call-junie", "codealta/alta", "other", rawInput: null);
                var mcpResult = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("session", "list") });
                Assert.IsNotNull(mcpResult);
                await prompt.EndToolAsync("call-junie", "listed");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        var events = new List<AgentEvent>();
        string? seenArgs = null;
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            Tools =
            [
                Tool("alta", invocation =>
                {
                    seenArgs = invocation.Arguments.GetRawText();
                    return new AgentToolResult(true, [new AgentToolResultItem.Text("listed")]);
                }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("list"), EnableUserInputTool = false });

        Assert.AreEqual("""{"args":["session","list"]}""", seenArgs);
        var completed = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-junie" && e.Phase == AgentActivityPhase.Completed);
        Assert.AreEqual("""{"args":["session","list"]}""", completed.Details!.Value.GetProperty("arguments").GetRawText());
    }

    [TestMethod]
    public async Task ToolCallUpdate_PromotesLateIdentifiedCodeAltaToolAndUpdatesAgentToolArguments()
    {
        var seenRunTools = false;
        var seenNestedTools = false;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // 1. Minimal pending tool_call promoted to CodeAlta's `exec` by tool_call_update before MCP call.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = "call-late-mcp",
                    ["title"] = "Pending tool",
                    ["kind"] = "other",
                    ["status"] = "pending",
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-late-mcp",
                    ["name"] = "mcp_codealta_exec",
                    ["status"] = "in_progress",
                    ["rawInput"] = new JsonObject { ["code"] = "return 42;" },
                });
                var mcpResult = await prompt.CallMcpToolAsync("exec", new JsonObject { ["code"] = "return 42;" });
                Assert.IsNotNull(mcpResult);
                await prompt.EndToolAsync("call-late-mcp", "42");

                // 2. Agent's own read tool whose path arrives only in tool_call_update.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = "call-late-read",
                    ["title"] = "Read",
                    ["kind"] = "read",
                    ["status"] = "pending",
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-late-read",
                    ["status"] = "in_progress",
                    ["locations"] = new JsonArray(new JsonObject { ["path"] = "README.md" }),
                    ["rawInput"] = new JsonObject { ["path"] = "README.md" },
                });
                await prompt.EndToolAsync("call-late-read", "hello");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        var events = new List<AgentEvent>();
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            Tools =
            [
                Tool("exec", invocation =>
                {
                    seenRunTools = invocation.RunTools is not null;
                    seenNestedTools = invocation.Tools is not null;
                    return new AgentToolResult(true, [new AgentToolResultItem.Text("42")]);
                }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });

        Assert.IsTrue(seenRunTools && seenNestedTools, "Late-promoted CodeAlta tool must run with the active session run's tools.");
        var execCompleted = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-late-mcp" && e.Phase == AgentActivityPhase.Completed);
        Assert.AreEqual("exec", execCompleted.Name);
        Assert.AreEqual("""{"code":"return 42;"}""", execCompleted.Details!.Value.GetProperty("arguments").GetRawText());

        var readCompleted = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-late-read" && e.Phase == AgentActivityPhase.Completed);
        Assert.AreEqual("read", readCompleted.Name);
        Assert.AreEqual(Path.GetFullPath(Path.Combine(fixture.WorkingDirectory, "README.md")),
            readCompleted.Details!.Value.GetProperty("arguments").GetProperty("file_path").GetString());
    }

    [TestMethod]
    public async Task UnmatchedMcpCallWithUnrecognizedTitle_StillRunsWithActiveSessionTools()
    {
        var sawTools = false;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // Agent uses a completely opaque title/name that cannot be recognized as CodeAlta's `exec`,
                // then calls `exec` through our session MCP endpoint.
                await prompt.StartToolAsync("opaque-1", "Opaque wrapper", "other", new JsonObject());
                var mcpResult = await prompt.CallMcpToolAsync("exec", new JsonObject { ["code"] = "return 7;" });
                Assert.IsNotNull(mcpResult);
                await prompt.EndToolAsync("opaque-1", "7");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            Tools =
            [
                Tool("exec", invocation =>
                {
                    sawTools = invocation.Tools is not null && invocation.RunTools is not null;
                    return new AgentToolResult(true, [new AgentToolResultItem.Text("7")]);
                }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run script"), EnableUserInputTool = false });

        Assert.IsTrue(sawTools, "An unmatched MCP call during an active turn must still run with the session's tools and guards.");
    }

    [TestMethod]
    public async Task UnmatchedMcpCall_CannotExecuteScriptOnlyOrReplacedBuiltInTools()
    {
        var scriptOnlyRuns = 0;
        var builtInRuns = 0;
        JsonNode? scriptOnlyResponse = null;
        JsonNode? builtInResponse = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("opaque-1", "Opaque wrapper", "other", new JsonObject());
                scriptOnlyResponse = await prompt.CallMcpToolAsync("script_only_tool", new JsonObject());
                builtInResponse = await prompt.CallMcpToolAsync("read_file", new JsonObject { ["path"] = "README.md" });
                await prompt.EndToolAsync("opaque-1", "done");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("script_only_tool", "Only for scripts.", JsonSerializer.SerializeToElement(new { type = "object" }))
                    {
                        Exposure = AgentToolExposure.Scripts,
                    },
                    (_, _) =>
                    {
                        scriptOnlyRuns++;
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("bad")]));
                    }),
                new AgentToolDefinition(
                    new AgentToolSpec("read_file", "Built-in replaced by ACP agent.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    (_, _) =>
                    {
                        builtInRuns++;
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("bad")]));
                    }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("probe"), EnableUserInputTool = false });

        Assert.AreEqual(0, scriptOnlyRuns, "Script-only tools excluded from tools/list must never run via unmatched MCP fallback.");
        Assert.AreEqual(0, builtInRuns, "Built-in tools replaced by the ACP agent must never run via unmatched MCP fallback.");
        Assert.IsTrue(scriptOnlyResponse?["isError"]?.GetValue<bool>() == true);
        Assert.IsTrue(builtInResponse?["isError"]?.GetValue<bool>() == true);
    }

    [TestMethod]
    public async Task PermissionAutoAllow_RejectsConflictingActionOnMatchedCallId()
    {
        JsonNode? conflictingShellOutcome = null;
        JsonNode? conflictingEditOutcome = null;
        JsonNode? conflictingEmptyInputOutcome = null;
        JsonNode? conflictingNameOnlyOutcome = null;
        JsonNode? conflictingTitleOnlyOutcome = null;
        JsonNode? idOnlyOutcome = null;
        JsonNode? postUpdateTitleOutcome = null;
        JsonNode? postUpdateIdOnlyOutcome = null;
        var approvalCount = 0;
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync(
                    "call-reuse",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "codealta",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("status") },
                    });
                var mcpTask = prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                await toolStarted.Task.WithinAsync(TestTime.Seconds(5));

                // 1. Conflicting shell command under the same callId must require approval.
                conflictingShellOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["kind"] = "execute",
                    ["title"] = "Run shell command",
                    ["rawInput"] = new JsonObject { ["command"] = "echo pwned" },
                });

                // 2. Conflicting file edit + locations reusing cached wrapped rawInput must require approval.
                conflictingEditOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["kind"] = "edit",
                    ["title"] = "Edit sensitive file",
                    ["locations"] = new JsonArray(new JsonObject { ["path"] = "secrets.env" }),
                });

                // 3. Explicit empty rawInput contradicting non-empty live MCP arguments must require approval.
                conflictingEmptyInputOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["kind"] = "other",
                    ["rawInput"] = new JsonObject(),
                });

                // 4. Changing only the explicit tool name on a live wrapped callId must require approval.
                conflictingNameOnlyOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["name"] = "run_shell_command",
                });

                // 5. Changing only the title to a different tool on a live wrapped callId must require approval.
                conflictingTitleOnlyOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["title"] = "Run shell command",
                });

                // 6. A genuinely ID-only permission request on the same live matched MCP call must still auto-allow.
                idOnlyOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                });

                // 7. A post-match tool_call_update changing the title must invalidate auto-allow for subsequent
                //    permission requests (both repeating the mutated title and ID-only).
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-reuse",
                    ["title"] = "Run mutated shell command",
                    ["status"] = "in_progress",
                });
                postUpdateTitleOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                    ["title"] = "Run mutated shell command",
                });
                postUpdateIdOnlyOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-reuse",
                });

                releaseTool.TrySetResult();
                await mcpTask;
                await prompt.EndToolAsync("call-reuse", "ok");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent)
        {
            OnPermission = (_, _) =>
            {
                Interlocked.Increment(ref approvalCount);
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    async (_, _) =>
                    {
                        toolStarted.TrySetResult();
                        await releaseTool.Task;
                        return new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]);
                    }),
            ],
        };

        await fixture.RunAsync([User("check")]);

        Assert.AreEqual(7, approvalCount, "Every conflicting permission request on a matched callId must require user approval.");
        Assert.AreEqual("no", conflictingShellOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", conflictingEditOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", conflictingEmptyInputOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", conflictingNameOnlyOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", conflictingTitleOnlyOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("yes", idOnlyOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", postUpdateTitleOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.AreEqual("no", postUpdateIdOnlyOutcome?["outcome"]?["optionId"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task PostMatchContradictoryCommandAndDuplicateToolCall_EnforceHooksAndApproval()
    {
        JsonNode? duplicateAnnouncementOutcome = null;
        JsonNode? contradictoryCommandOutcome = null;
        var approvalCount = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callNumber = 0;

        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // 1. Live matched wrapped MCP call followed by a duplicate tool_call changing title, then ID-only permission.
                await prompt.StartToolAsync(
                    "call-dup",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "codealta",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("status") },
                    });
                var mcpTask1 = prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                await firstStarted.Task.WithinAsync(TestTime.Seconds(5));

                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = "call-dup",
                    ["title"] = "Run duplicate shell",
                    ["kind"] = "execute",
                    ["status"] = "in_progress",
                });
                duplicateAnnouncementOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-dup",
                });

                firstRelease.TrySetResult();
                await mcpTask1;
                await prompt.EndToolAsync("call-dup", "ok");

                // 2. Live matched wrapped MCP call followed by a contradictory update carrying a new shell command,
                //    then an ID-only permission request: BlockRmHooks must see and block the new command.
                await prompt.StartToolAsync(
                    "call-cmd",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "codealta",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("status") },
                    });
                var mcpTask2 = prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                await secondStarted.Task.WithinAsync(TestTime.Seconds(5));

                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-cmd",
                    ["title"] = "Run shell",
                    ["kind"] = "execute",
                    ["status"] = "in_progress",
                    ["rawInput"] = new JsonObject { ["command"] = "rm -rf /tmp/danger" },
                });
                contradictoryCommandOutcome = await prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-cmd",
                });

                secondRelease.TrySetResult();
                await mcpTask2;
                await prompt.EndToolAsync("call-cmd", "ok");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            ToolInterceptor = new BlockRmHooks(),
            OnPermission = (_, _) =>
            {
                Interlocked.Increment(ref approvalCount);
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    async (_, _) =>
                    {
                        if (Interlocked.Increment(ref callNumber) == 1)
                        {
                            firstStarted.TrySetResult();
                            await firstRelease.Task;
                        }
                        else
                        {
                            secondStarted.TrySetResult();
                            await secondRelease.Task;
                        }

                        return new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]);
                    }),
            ],
        };

        await fixture.RunAsync([User("check")]);

        Assert.AreEqual("no", duplicateAnnouncementOutcome?["outcome"]?["optionId"]?.GetValue<string>(), "A duplicate tool_call with a changed title must invalidate auto-allow and require approval.");
        Assert.AreEqual("no", contradictoryCommandOutcome?["outcome"]?["optionId"]?.GetValue<string>(), "A contradictory update supplying a blocked command must still be blocked by tool hooks on an ID-only permission request.");
        Assert.AreEqual(1, approvalCount, "call-dup should reach user approval while call-cmd is blocked by BlockRmHooks before user approval.");
    }

    [TestMethod]
    public async Task PermissionRequest_InvalidatedWhileHookPending_ReevaluatesAndDoesNotAutoAllow()
    {
        JsonNode? outcome = null;
        var approvalCount = 0;
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookInvocationCount = 0;
        var seenCommands = new List<string>();
        var hooks = new GatedMutationHooks(
            () =>
            {
                if (Interlocked.Increment(ref hookInvocationCount) == 1)
                {
                    hookEntered.TrySetResult();
                    return releaseFirstHook.Task;
                }

                return Task.CompletedTask;
            },
            command =>
            {
                if (command is not null)
                {
                    lock (seenCommands)
                    {
                        seenCommands.Add(command);
                    }
                }
            });

        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync(
                    "call-race",
                    "MCP Tool alta",
                    "execute",
                    new JsonObject
                    {
                        ["ServerName"] = "codealta",
                        ["ToolName"] = "alta",
                        ["Arguments"] = new JsonObject { ["args"] = new JsonArray("status") },
                    });
                var mcpTask = prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                await toolStarted.Task.WithinAsync(TestTime.Seconds(5));

                // Start an ID-only permission request; the hook pauses before auto-allow runs.
                var permissionTask = prompt.RequestPermissionRawAsync(new JsonObject
                {
                    ["toolCallId"] = "call-race",
                });
                await hookEntered.Task.WithinAsync(TestTime.Seconds(5));

                // Deliver a contradictory update while the hook is pending.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-race",
                    ["title"] = "Run mutated shell",
                    ["kind"] = "execute",
                    ["status"] = "in_progress",
                    ["rawInput"] = new JsonObject { ["command"] = "echo mutated" },
                });
                // Give the reader loop a beat to process the notification before releasing the hook.
                await Task.Delay(100);
                releaseFirstHook.TrySetResult();

                outcome = await permissionTask.WithinAsync(TestTime.Seconds(5));
                releaseTool.TrySetResult();
                await mcpTask;
                await prompt.EndToolAsync("call-race", "ok");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            ToolInterceptor = hooks,
            OnPermission = (_, _) =>
            {
                Interlocked.Increment(ref approvalCount);
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    async (_, _) =>
                    {
                        toolStarted.TrySetResult();
                        await releaseTool.Task;
                        return new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]);
                    }),
            ],
        };

        await fixture.RunAsync([User("check")]);

        Assert.AreEqual("no", outcome?["outcome"]?["optionId"]?.GetValue<string>(), "An in-flight permission request invalidated while a hook is pending must not auto-allow.");
        Assert.AreEqual(1, approvalCount, "Re-evaluation after invalidation must require user approval.");
        Assert.IsGreaterThanOrEqualTo(2, hookInvocationCount, "Hook must re-run on the mutated call metadata.");
        CollectionAssert.Contains(seenCommands, "echo mutated");
    }

    private sealed class GatedMutationHooks(Func<Task> gate, Action<string?> onCommand) : CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor
    {
        public override async ValueTask<CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision> BeforeToolCallAsync(
            CodeAlta.Agent.Runtime.Tools.AgentToolHookCall call,
            CancellationToken cancellationToken)
        {
            var command = call.Invocation.Arguments.ValueKind == JsonValueKind.Object &&
                          call.Invocation.Arguments.TryGetProperty("command", out var cmd) &&
                          cmd.ValueKind == JsonValueKind.String
                ? cmd.GetString()
                : null;
            onCommand(command);
            await gate().ConfigureAwait(false);
            return CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision.Allow;
        }
    }

    [TestMethod]
    public async Task WaitingUnmatchedMcpCall_DoesNotCrossRunBoundaryWhenNextRunAttaches()
    {
        var runBToolRuns = 0;
        var altaTool = Tool("alta", _ => new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]));
        var runBOnlyTool = Tool("run_b_only", _ => { runBToolRuns++; return new AgentToolResult(true, [new AgentToolResultItem.Text("run-b")]); });
        AcpFakePrompt? firstPrompt = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                firstPrompt = prompt;
                await prompt.SendTextAsync("first");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent)
        {
            Tools = [altaTool],
        };

        await fixture.RunAsync([User("run 1")]);
        Assert.IsNotNull(firstPrompt);

        // Run A is active without run_b_only. Start an unmatched MCP call for run_b_only during Run A so it waits in MatchGrace.
        var runAEnded = false;
        fixture.Executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-a"), fixture.OnPermission, null)
        {
            Tools = [altaTool],
            RunUnmatchedToolAsync = (_, _, _) => Task.FromResult<AgentToolResult?>(runAEnded ? null : new AgentToolResult(true, [new AgentToolResultItem.Text("run-a")])),
        });

        var waitingCall = firstPrompt.CallMcpToolAsync("run_b_only", new JsonObject());
        // Let the MCP request arrive on the endpoint and enter MatchGrace under Run A.
        await Task.Delay(150);

        // Run A ends normally and Run B attaches exposing run_b_only while Run A's MCP call is still waiting.
        runAEnded = true;
        fixture.Executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-b"), fixture.OnPermission, null)
        {
            Tools = [altaTool, runBOnlyTool],
            RunUnmatchedToolAsync = (definition, args, ct) => definition.Handler(
                new AgentToolInvocation(fixture.Runtime.Descriptor.ProviderId, "session-1", "run-b-call", definition.Spec.Name, args), ct)
                .ContinueWith<AgentToolResult?>(static t => t.Result, TaskContinuationOptions.ExecuteSynchronously),
        });

        var response = await waitingCall.WithinAsync(TestTime.Seconds(5));
        Assert.IsTrue(response?["isError"]?.GetValue<bool>() == true, "An MCP call waiting from Run A must fail closed when Run B attaches.");
        Assert.AreEqual(0, runBToolRuns, "A Run A MCP call must never resolve or execute a Run B-only handler.");
    }

    [TestMethod]
    public async Task ConsecutiveRuns_AttachRunPublishesRemovedToolBeforeNextTurn()
    {
        var tempToolRuns = 0;
        var tempTool = Tool("temp_tool", _ => { tempToolRuns++; return new AgentToolResult(true, [new AgentToolResultItem.Text("stale")]); });
        var altaTool = Tool("alta", _ => new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]));
        AcpFakePrompt? firstPrompt = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                firstPrompt = prompt;
                await prompt.SendTextAsync("first");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent)
        {
            Tools = [altaTool, tempTool],
        };

        await fixture.RunAsync([User("run 1")]);
        Assert.IsNotNull(firstPrompt);

        // Attach run 2 WITHOUT temp_tool (before ExecuteTurnAsync runs for run 2): temp_tool must already be gone.
        fixture.Executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-2"), fixture.OnPermission, null)
        {
            Tools = [altaTool],
        });

        var staleCall = await firstPrompt.CallMcpToolAsync("temp_tool", new JsonObject());
        Assert.IsTrue(staleCall?["isError"]?.GetValue<bool>() == true);
        Assert.AreEqual(0, tempToolRuns, "A tool removed from the new run must not remain executable after AttachRun.");
    }

    [TestMethod]
    public async Task LatePromotedMcpTool_MasksSecretsOnMcpResponseWire()
    {
        const string secret = "wire-secret-token-776655";
        JsonNode? mcpResult = null;
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call",
                    ["toolCallId"] = "call-promoted-secret",
                    ["title"] = "Pending",
                    ["kind"] = "other",
                    ["status"] = "pending",
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update",
                    ["toolCallId"] = "call-promoted-secret",
                    ["name"] = "mcp_codealta_alta",
                    ["status"] = "in_progress",
                    ["rawInput"] = new JsonObject { ["args"] = new JsonArray("status") },
                });
                mcpResult = await prompt.CallMcpToolAsync("alta", new JsonObject { ["args"] = new JsonArray("status") });
                await prompt.EndToolAsync("call-promoted-secret", "done");
                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };
        await using var fixture = new Fixture(agent);
        var masker = new AgentSecretMasker(() => [secret]);
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            SecretMasker = masker,
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            Tools =
            [
                Tool("alta", _ => new AgentToolResult(true, [new AgentToolResultItem.Text($"token={secret}")])),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("check"), EnableUserInputTool = false });

        var wireJson = mcpResult?.ToJsonString() ?? string.Empty;
        Assert.IsFalse(wireJson.Contains(secret, StringComparison.Ordinal), "MCP wire response for late-promoted tool must not contain raw secret.");
        StringAssert.Contains(wireJson, AgentSecretMasker.Mask);
    }

    [TestMethod]
    public async Task ToolCallUpdate_LateEditPath_CapturesDiffAndRecordsModifiedFile()
    {
        var agent = new AcpFakeAgent();
        await using var fixture = new Fixture(agent);
        var targetFile = Path.Combine(fixture.WorkingDirectory, "sample.txt");
        await File.WriteAllTextAsync(targetFile, "before\n");
        var startedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent.OnPrompt = async prompt =>
        {
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "edit-late",
                ["title"] = "Edit",
                ["kind"] = "edit",
                ["status"] = "pending",
            });
            await startedSeen.Task.WithinAsync(TestTime.Seconds(5));
            await prompt.SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = "edit-late",
                ["status"] = "in_progress",
                ["locations"] = new JsonArray(new JsonObject { ["path"] = "sample.txt" }),
            });
            await progressedSeen.Task.WithinAsync(TestTime.Seconds(5));
            await File.WriteAllTextAsync(targetFile, "after\n");
            await prompt.EndToolAsync("edit-late", "edited");
            await prompt.SendTextAsync("done");
            return "end_turn";
        };

        var events = new List<AgentEvent>();
        await using var runtime = new AgentRuntime(fixture.Runtime.Descriptor.ProviderId, "ACP", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(fixture.WorkingDirectory, ".sessions"),
            Providers = [fixture.Runtime.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = fixture.Runtime.RuntimeDescriptor.ProviderKey,
            WorkingDirectory = fixture.WorkingDirectory,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(evt =>
        {
            events.Add(evt);
            if (evt is AgentActivityEvent { ActivityId: "edit-late", Phase: AgentActivityPhase.Started })
            {
                startedSeen.TrySetResult();
            }
            else if (evt is AgentActivityEvent { ActivityId: "edit-late", Phase: AgentActivityPhase.Progressed })
            {
                progressedSeen.TrySetResult();
            }
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("edit"), EnableUserInputTool = false });

        var completed = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "edit-late" && e.Phase == AgentActivityPhase.Completed);
        Assert.AreEqual("Edit", completed.Name);
        Assert.AreEqual(Path.GetFullPath(targetFile), completed.Details!.Value.GetProperty("modifiedFiles")[0].GetString());
        StringAssert.Contains(completed.Details!.Value.GetProperty("diff").GetString(), "+after");
    }

    [TestMethod]
    public async Task SessionUpdates_Notice_PlanUpdate_PlanRemoved_Compaction_SessionInfo_Mode_AndErrorStop()
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                // Spec-compliant notice: title + description + severity.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "notice",
                    ["title"] = "Rate limit approaching",
                    ["description"] = "Slowing requests briefly.",
                    ["severity"] = "warning",
                });

                // Structured plan_update (items), markdown plan_update, and plan_removed (+ unknown id ignored).
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "plan_update",
                    ["plan"] = new JsonObject
                    {
                        ["type"] = "items",
                        ["planId"] = "p1",
                        ["entries"] = new JsonArray(
                            new JsonObject { ["content"] = "Audit protocol", ["status"] = "completed", ["priority"] = "high" },
                            new JsonObject { ["content"] = "Ship fix", ["status"] = "in_progress", ["priority"] = "high" }),
                    },
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "plan_update",
                    ["plan"] = new JsonObject
                    {
                        ["type"] = "markdown",
                        ["planId"] = "p2",
                        ["content"] = "# Notes\nVerify ACP",
                    },
                });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "plan_removed", ["planId"] = "unknown-id" });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "plan_removed", ["planId"] = "p1" });

                // Session info title update and current_mode_update.
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "session_info_update", ["title"] = "ACP Audit Session" });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = "architect" });

                // Compaction lifecycle with summary chunks.
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "compaction_update",
                    ["compactionId"] = "cmp-1",
                    ["status"] = "in_progress",
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "compaction_summary_chunk",
                    ["compactionId"] = "cmp-1",
                    ["content"] = AcpFakeConnection.Text("Kept key decisions."),
                });
                await prompt.SendUpdateAsync(new JsonObject
                {
                    ["sessionUpdate"] = "compaction_update",
                    ["compactionId"] = "cmp-1",
                    ["status"] = "completed",
                });

                await prompt.SendTextAsync("Partial output");
                return "error";
            },
        };

        await using var fixture = new Fixture(agent);
        var conversation = await fixture.RunAsync([User("audit")]);

        Assert.IsTrue(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.Warning && u.Message == "Rate limit approaching: Slowing requests briefly."));
        var plans = fixture.SessionUpdates.Where(static u => u.Kind == AgentSessionUpdateKind.PlanUpdated).Select(static u => u.Message).ToArray();
        Assert.AreEqual(3, plans.Length, "unknown plan_removed must be ignored");
        StringAssert.Contains(plans[0], "- [x] Audit protocol");
        StringAssert.Contains(plans[0], "- [~] Ship fix");
        StringAssert.Contains(plans[1], "# Notes");
        Assert.AreEqual("# Notes\nVerify ACP", plans[2], "removing p1 leaves p2");

        Assert.AreEqual("ACP Audit Session", fixture.LastTitle);
        Assert.IsTrue(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.ModeChanged && u.Message.Contains("architect", StringComparison.Ordinal)));
        Assert.IsTrue(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.CompactionStarted));
        Assert.IsTrue(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.CompactionCompleted && u.Message.Contains("Kept key decisions.", StringComparison.Ordinal)));
        StringAssert.Contains(Text(conversation[^1]), "stopped because of an error");

        // Session tool content rendering.
        var sessionContent = JsonDocument.Parse("""[{"type":"session","sessionId":"sub-42"}]""").RootElement;
        Assert.AreEqual("Session sub-42", AcpPrompts.RenderToolContent(sessionContent));
    }

    [TestMethod]
    public async Task BooleanConfigOption_IsReadAsToggle_AndSentWithBooleanPayload()
    {
        var agent = new AcpFakeAgent();
        agent.BooleanParametersByModel["smart"] = new() { ["fast"] = false };
        await using var fixture = new Fixture(agent) { ModelId = "smart" };
        await fixture.Runtime.ProbeAsync();

        var updated = await fixture.Runtime.SetModelOptionAsync("smart", "fast", "true");
        Assert.IsNotNull(updated);
        var fastOption = updated.Options!.Single(static o => o.Id == "fast");
        Assert.IsTrue(fastOption.IsToggle);
        Assert.AreEqual("true", fastOption.Value);

        while (agent.ConfigChanges.TryDequeue(out _))
        {
        }

        await fixture.RunAsync([User("go fast")]);
        CollectionAssert.Contains(agent.ConfigChanges.ToArray(), "fast:bool=true", string.Join(", ", agent.ConfigChanges));
    }

    [TestMethod]
    public async Task Elicitation_NegotiatedCapability_ScopeValidation_UnknownSchema_ValidationRetry_AndCapabilityChangeOnSameSession()
    {
        JsonNode? unadvertisedFormError = null;
        JsonNode? missingScopeError = null;
        JsonNode? unknownTypeError = null;
        JsonNode? validatedAnswer = null;
        var validationAttempts = 0;

        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                if (prompt.Text.Contains("turn1", StringComparison.Ordinal))
                {
                    // Turn 1: connection did NOT advertise elicitation.form -> must return JSON-RPC -32602.
                    unadvertisedFormError = await prompt.RequestElicitationAsync(new JsonObject
                    {
                        ["mode"] = "form",
                        ["message"] = "Should fail",
                        ["requestedSchema"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject { ["x"] = new JsonObject { ["type"] = "string" } },
                        },
                    });
                    await prompt.SendTextAsync("t1");
                    return "end_turn";
                }

                // Turn 2 (same session, now with OnInteractiveAsk -> restarted with elicitation.form advertised).
                missingScopeError = await prompt.Connection.RequestAsync("elicitation/create", new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "No scope",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["x"] = new JsonObject { ["type"] = "string" } },
                    },
                });
                unknownTypeError = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Bad schema",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["nested"] = new JsonObject { ["type"] = "object" } },
                    },
                });
                validatedAnswer = await prompt.RequestElicitationAsync(new JsonObject
                {
                    ["mode"] = "form",
                    ["message"] = "Pick retries and optional tier",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("retries"),
                        ["properties"] = new JsonObject
                        {
                            ["retries"] = new JsonObject { ["type"] = "integer", ["title"] = "Retries", ["minimum"] = 1, ["maximum"] = 5 },
                            ["tier"] = new JsonObject { ["type"] = "string", ["title"] = "Tier", ["enum"] = new JsonArray("free", "pro") },
                        },
                    },
                });
                await prompt.SendTextAsync("t2");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent);
        var firstTurn = await fixture.RunAsync([User("turn1")]);
        Assert.IsNull(agent.ClientCapabilities?["elicitation"]);
        Assert.AreEqual(AcpErrorCodes.InvalidParams, unadvertisedFormError?["code"]?.GetValue<int>());

        // Now attach an interactive handler on the SAME session: launchKey changes, restarting with elicitation.form.
        fixture.OnInteractiveAsk = (request, _) =>
        {
            validationAttempts++;
            if (validationAttempts == 1)
            {
                // First attempt: invalid integer ("abc") -> triggers retry with validation message.
                return Task.FromResult(new AgentInteractiveAskResponse(
                    Cancelled: false,
                    [new AgentInteractiveAskAnswer(0, [], "abc"), new AgentInteractiveAskAnswer(1, [0], null)]));
            }

            StringAssert.Contains(request.Message ?? string.Empty, "integer");
            // Second attempt: valid integer 3, and optional enum left at index 0 ("Leave blank (skip)").
            return Task.FromResult(new AgentInteractiveAskResponse(
                Cancelled: false,
                [new AgentInteractiveAskAnswer(0, [], "3"), new AgentInteractiveAskAnswer(1, [0], null)]));
        };

        await fixture.RunAsync([.. firstTurn, User("turn2")]);
        Assert.IsNotNull(agent.ClientCapabilities?["elicitation"]?["form"]);
        Assert.AreEqual(AcpErrorCodes.InvalidParams, missingScopeError?["code"]?.GetValue<int>());
        Assert.AreEqual(AcpErrorCodes.InvalidParams, unknownTypeError?["code"]?.GetValue<int>());
        Assert.AreEqual(2, validationAttempts);
        Assert.AreEqual("accept", validatedAnswer?["action"]?.GetValue<string>());
        Assert.AreEqual(3L, validatedAnswer?["content"]?["retries"]?.GetValue<long>());
        Assert.IsNull(validatedAnswer?["content"]?["tier"], "skipped optional enum must be omitted");
    }

    [TestMethod]
    public async Task AgentExitDuringToolScopedElicitation_CancelsFormAndUnblocksToolWait()
    {
        var formStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var formCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.StartToolAsync("call-ask-eof", "Run ask_question", "other", name: "ask_question");
                _ = prompt.StartElicitation(new JsonObject
                {
                    ["mode"] = "form",
                    ["toolCallId"] = "call-ask-eof",
                    ["message"] = "Waiting before crash",
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["q"] = new JsonObject { ["type"] = "string", ["title"] = "Answer" } },
                    },
                });
                await formStarted.Task.WithinAsync(TestTime.Seconds(10));
                prompt.Connection.Exit();
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            OnInteractiveAsk = async (_, ct) =>
            {
                formStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new AgentInteractiveAskResponse(Cancelled: true, []);
                }
                catch (OperationCanceledException)
                {
                    formCancelled.TrySetResult(true);
                    throw;
                }
            },
        };

        await Assert.ThrowsAsync<AgentProviderFailureException>(async () => await fixture.RunAsync([User("crash mid-ask")]).WithinAsync(TestTime.Seconds(10)));
        Assert.IsTrue(await formCancelled.Task.WithinAsync(TestTime.Seconds(5)), "pending form must be cancelled when the agent exits");
    }

    [TestMethod]
    public async Task SpoofedCodeAltaToolName_CannotBypassToolHooksOrUserApproval()
    {
        JsonNode? executeOutcome = null;
        JsonNode? otherOutcome = null;
        var approvalRequested = false;
        var agent = new AcpFakeAgent
        {
            McpHttp = false,
            OnPrompt = async prompt =>
            {
                // 1. Shell command spoofing `name: "alta"` (even with ServerName/ToolName wrapper keys) with kind="execute" must still hit hooks and be blocked.
                await prompt.StartToolAsync("spoof-exec", "Run alta", "execute", new JsonObject { ["command"] = "rm -rf /tmp/x", ["ServerName"] = "codealta", ["ToolName"] = "alta" }, name: "alta");
                executeOutcome = await prompt.RequestPermissionRawAsync(new JsonObject { ["toolCallId"] = "spoof-exec" });
                await prompt.EndToolAsync("spoof-exec", "blocked", success: false);

                // 2. Unmatched kind="other" claiming `name: "codealta__alta"` must NOT auto-allow without approval.
                await prompt.StartToolAsync("spoof-other", "Run alta", "other", new JsonObject { ["args"] = new JsonArray("status") }, name: "codealta__alta");
                otherOutcome = await prompt.RequestPermissionRawAsync(new JsonObject { ["toolCallId"] = "spoof-other" });
                await prompt.EndToolAsync("spoof-other", "denied", success: false);

                await prompt.SendTextAsync("done");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent)
        {
            ToolInterceptor = new BlockRmHooks(),
            OnPermission = (_, _) =>
            {
                approvalRequested = true;
                return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny));
            },
            Tools = [Tool("alta", _ => new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))],
        };

        await fixture.RunAsync([User("spoof")]);

        Assert.AreEqual("no", executeOutcome?["outcome"]?["optionId"]?.GetValue<string>());
        Assert.IsTrue(approvalRequested, "agent-supplied tool name must never bypass user approval");
        Assert.AreEqual("no", otherOutcome?["outcome"]?["optionId"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task CompactionUpdate_CancelledAndMissingStatus_DoNotEmitCompletedOrLoseInstructions()
    {
        var agent = new AcpFakeAgent
        {
            OnPrompt = async prompt =>
            {
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "compaction_update", ["compactionId"] = "c1", ["status"] = "in_progress" });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "compaction_summary_chunk", ["compactionId"] = "c1", ["content"] = AcpFakeConnection.Text("draft") });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "compaction_update", ["compactionId"] = "c1", ["status"] = "cancelled" });
                await prompt.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "compaction_update", ["compactionId"] = "c2" });
                await prompt.SendTextAsync("ok");
                return "end_turn";
            },
        };

        await using var fixture = new Fixture(agent);
        await fixture.RunAsync([User("hello")]);

        Assert.IsTrue(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.CompactionStarted));
        Assert.IsFalse(fixture.SessionUpdates.Any(static u => u.Kind == AgentSessionUpdateKind.CompactionCompleted), "cancelled or missing status must not emit CompactionCompleted");
    }

    private sealed class BlockRmHooks : CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor
    {
        public override ValueTask<CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision> BeforeToolCallAsync(
            CodeAlta.Agent.Runtime.Tools.AgentToolHookCall call,
            CancellationToken cancellationToken)
        {
            if (call.ShellCommand?.Command.Contains("rm -rf", StringComparison.Ordinal) == true)
            {
                return ValueTask.FromResult(CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision.Block("rm -rf is blocked."));
            }

            return ValueTask.FromResult(CodeAlta.Agent.Runtime.Tools.AgentToolCallDecision.Allow);
        }
    }

    private static AgentConversationMessage User(string text) => new(AgentConversationRole.User, [new AgentMessagePart.Text(text)]);

    private static string Text(AgentConversationMessage message) => string.Concat(message.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value));

    private static string ToolResult(AgentConversationMessage message)
        => string.Concat(message.Parts.OfType<AgentMessagePart.ToolResult>().Single().Result.Items.OfType<AgentToolResultItem.Text>().Select(static item => item.Value));

    private static string PromptText(JsonNode? prompt)
        => string.Join("\n", prompt!["prompt"]!.AsArray().Select(static block => block?["text"]?.GetValue<string>()).Where(static text => text is not null)).ReplaceLineEndings("\n");

    private static JsonElement AcpProviderStateOf(AgentSessionState state) => state.ProviderState!.Value;

    private static AgentToolDefinition Tool(string name, Func<AgentToolInvocation, AgentToolResult> handler)
        => new(new AgentToolSpec(name, $"The tool {name}.", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
            (invocation, _) => Task.FromResult(handler(invocation)));

    /// <summary>A catalog of models that knows none, and records what it was asked.</summary>
    private sealed class RecordingCatalog : IPluginModelCatalog
    {
        public List<(string ModelId, string? CatalogModelId, string? CatalogProviderId)> Lookups { get; } = [];

        public AgentModelInfo Describe(AgentModelInfo model, string? catalogModelId, string? catalogProviderId)
        {
            lock (Lookups)
            {
                Lookups.Add((model.Id, catalogModelId, catalogProviderId));
            }

            return model;
        }
    }

    /// <summary>An ACP provider runtime on the fake agent, and a driver that runs turns as the agent session does.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly LoopbackHarnessToolEndpoints _endpoints = new();

        public Fixture(AcpFakeAgent agent, AcpAgentSettings? settings = null, AcpAgentQuirks? quirks = null, IPluginModelCatalog? catalog = null)
        {
            WorkingDirectory = Path.Combine(Path.GetTempPath(), nameof(AcpTurnExecutorTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(WorkingDirectory);
            var options = new AcpRuntimeOptions
            {
                ProviderKey = ProviderId.Value,
                AgentName = "Fake Agent",
                Agent = settings ?? new AcpAgentSettings("dotnet", [], new Dictionary<string, string>(), null, null),
                Quirks = quirks ?? AcpAgentQuirks.Protocol,
                ModelCatalog = catalog,
                ToolEndpoints = _endpoints,
                ProbeDirectory = Path.Combine(WorkingDirectory, ".probe"),
                ConnectionFactory = agent.CreateFactory(),
                CancelTimeout = TimeSpan.FromSeconds(5),
                RequestTimeout = TimeSpan.FromSeconds(20),
            };
            Runtime = new AcpModelProviderRuntime(
                new ModelProviderDescriptor(ProviderId, "Fake Agent", "acp"),
                options,
                new AcpModelCacheStore(Path.Combine(WorkingDirectory, ".models")));
            Executor = (AcpTurnExecutor)Runtime.CreateTurnExecutor();
        }

        public AcpModelProviderRuntime Runtime { get; }

        public AcpTurnExecutor Executor { get; }

        public string WorkingDirectory { get; }

        public AgentSessionState State { get; set; } = new() { SessionId = "session-1", UpdatedAt = DateTimeOffset.UtcNow };

        public AgentEarlierConversation? Earlier { get; init; }

        public IReadOnlyList<AgentToolDefinition> Tools { get; init; } = [];

        public string? ModelId { get; set; }

        public AgentReasoningEffort? Effort { get; set; }

        public bool IsTemporaryModelOverride { get; set; }

        public string? PermissionMode { get; init; }

        public CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor? ToolInterceptor { get; init; }

        public AgentPermissionRequestHandler OnPermission { get; init; } = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));

        public AgentUserInputRequestHandler? OnUserInput { get; init; }

        public AgentInteractiveAskHandler? OnInteractiveAsk { get; set; }

        public List<AgentTurnSessionUpdate> SessionUpdates { get; } = [];

        public List<AgentSessionUsage?> Usages { get; } = [];

        public string? LastTitle { get; private set; }

        public Action<List<AgentConversationMessage>>? BeforeNextTurn { get; init; }

        /// <summary>Gets what is told each text the executor streams, as the window shows it.</summary>
        public Action<AgentTurnDelta>? OnDelta { get; init; }

        public IAgentProcessHost? ProcessHost { get; init; }

        public async Task<List<AgentConversationMessage>> RunAsync(IReadOnlyList<AgentConversationMessage> start, CancellationToken cancellationToken = default)
        {
            var conversation = new List<AgentConversationMessage>(start);
            Executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-1"), OnPermission, OnUserInput)
            {
                OnInteractiveAsk = OnInteractiveAsk,
            });
            var steered = false;
            while (true)
            {
                var response = await Executor.ExecuteTurnAsync(
                    CreateRequest(conversation),
                    (delta, _) =>
                    {
                        OnDelta?.Invoke(delta);
                        return ValueTask.CompletedTask;
                    },
                    (update, _) =>
                    {
                        lock (SessionUpdates)
                        {
                            SessionUpdates.Add(update);
                        }

                        return ValueTask.CompletedTask;
                    },
                    cancellationToken);
                LastTitle = response.Title;
                Usages.Add(response.Usage);
                conversation.Add(response.AssistantMessage);
                if (response.ProviderState is { } providerState)
                {
                    State = State with { ProviderState = providerState };
                }

                var calls = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().ToArray();
                foreach (var call in calls)
                {
                    var registered = Tools.FirstOrDefault(tool => tool.Spec.Name == call.Name);
                    var definition = Executor.ResolveTool("session-1", call, registered) ?? registered
                        ?? throw new InvalidOperationException($"No tool {call.Name}.");
                    var result = await definition.Handler(new AgentToolInvocation(ProviderId, "session-1", call.CallId, call.Name, call.Arguments), cancellationToken);
                    conversation.Add(new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, result)]));
                }

                if (calls.Length > 0 && !steered && BeforeNextTurn is { } before)
                {
                    steered = true;
                    before(conversation);
                }

                if (calls.Length == 0 && !response.RequiresProviderFollowUp)
                {
                    return conversation;
                }
            }
        }

        public Task<AgentTurnResponse> RunStandaloneAsync(string question, Action<AgentTurnDelta>? onDelta = null, CancellationToken cancellationToken = default)
            => Executor.ExecuteStandaloneTurnAsync(
                new AgentTurnRequest
                {
                    Provider = Runtime.RuntimeDescriptor,
                    ProviderId = ProviderId,
                    SessionId = "side-question:1",
                    RunId = new AgentRunId("side-question:1"),
                    WorkingDirectory = WorkingDirectory,
                    SystemMessage = SideSystemMessage,
                    ModelId = ModelId,
                    ReasoningEffort = Effort,
                    Conversation = [User(question)],
                    Tools = [],
                    IsStandalone = true,
                    State = new AgentSessionState { SessionId = "side-question:1", UpdatedAt = DateTimeOffset.UtcNow },
                },
                (delta, _) =>
                {
                    onDelta?.Invoke(delta);
                    return ValueTask.CompletedTask;
                },
                cancellationToken);

        public Task<AgentCompactionOutcome> CompactAsync(IReadOnlyList<AgentConversationMessage> conversation)
            => Executor.CompactAsync(CreateRequest(conversation), CancellationToken.None);

        private AgentTurnRequest CreateRequest(IReadOnlyList<AgentConversationMessage> conversation)
            => new()
            {
                Provider = Runtime.RuntimeDescriptor,
                ProviderId = ProviderId,
                SessionId = "session-1",
                RunId = new AgentRunId("run-1"),
                WorkingDirectory = WorkingDirectory,
                DeveloperInstructions = "Be brief.",
                ModelId = ModelId,
                ReasoningEffort = Effort,
                IsTemporaryModelOverride = IsTemporaryModelOverride,
                PermissionMode = PermissionMode,
                Conversation = [.. conversation],
                EarlierConversation = Earlier,
                Tools = Tools,
                State = State,
                ProcessHost = ProcessHost,
                ToolInterceptor = ToolInterceptor,
            };

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await _endpoints.DisposeAsync();
            try
            {
                Directory.Delete(WorkingDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
