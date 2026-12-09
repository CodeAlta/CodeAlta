using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

[TestClass]
public sealed class HarnessTests
{
    private static readonly ModelProviderId Provider = new("fake-agent");

    [TestMethod]
    public async Task McpToolServer_ListsTheToolsAndRunsACall()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text($"ran {invocation.Arguments.GetProperty("args")[0].GetString()}")])));
        HarnessMcpToolCall? received = null;
        var server = new HarnessMcpToolServer(
            "codealta",
            () => new Dictionary<string, AgentToolDefinition> { ["alta"] = tool },
            (call, cancellationToken) =>
            {
                received = call;
                return tool.Handler(new AgentToolInvocation(Provider, "s1", "c1", call.Name, call.Arguments), cancellationToken);
            });

        var initialize = await server.HandleAsync(Parse("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}"""), CancellationToken.None);
        Assert.AreEqual("2025-03-26", initialize!.Value.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.IsFalse(server.IsInitialized);

        Assert.IsNull(await server.HandleAsync(Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), CancellationToken.None));
        Assert.IsTrue(server.IsInitialized);

        var list = await server.HandleAsync(Parse("""{"jsonrpc":"2.0","id":"two","method":"tools/list"}"""), CancellationToken.None);
        Assert.AreEqual("two", list!.Value.GetProperty("id").GetString());
        var listed = list.Value.GetProperty("result").GetProperty("tools")[0];
        Assert.AreEqual("alta", listed.GetProperty("name").GetString());
        Assert.AreEqual("object", listed.GetProperty("inputSchema").GetProperty("type").GetString());

        var call = await server.HandleAsync(
            Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"alta","arguments":{"args":["session"]},"_meta":{"progressToken":7}}}"""),
            CancellationToken.None);
        var result = call!.Value.GetProperty("result");
        Assert.IsFalse(result.GetProperty("isError").GetBoolean());
        Assert.AreEqual("ran session", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.AreEqual(7, received!.Meta!.Value.GetProperty("progressToken").GetInt32());

        var unknown = await server.HandleAsync(Parse("""{"jsonrpc":"2.0","id":4,"method":"resources/list"}"""), CancellationToken.None);
        Assert.AreEqual(-32601, unknown!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [TestMethod]
    public async Task McpToolServer_ReportsAFailingToolAsAnError()
    {
        var server = new HarnessMcpToolServer(
            "codealta",
            static () => new Dictionary<string, AgentToolDefinition>(),
            static (_, _) => throw new InvalidOperationException("boom"));

        var call = await server.HandleAsync(Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"alta","arguments":{}}}"""), CancellationToken.None);

        var result = call!.Value.GetProperty("result");
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        StringAssert.Contains(result.GetProperty("content")[0].GetProperty("text").GetString(), "boom");
    }

    [TestMethod]
    public async Task ToolCallBridge_RunsACodeAltaToolWhenTheHarnessCallsItThroughMcp()
    {
        var runs = 0;
        var tool = CreateTool("alta", (_, _) =>
        {
            runs++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("listed")]));
        });
        var bridge = new HarnessToolCallBridge();
        var arguments = Parse("""{"args":["session","list"]}""");
        bridge.Register("call-1", "alta", arguments, isCodeAltaTool: true);
        var toolCall = new AgentMessagePart.ToolCall("call-1", "alta", arguments);

        var definition = bridge.Resolve(toolCall, tool, "A tool run by the agent.", static () => Task.CompletedTask)!;
        var sessionRun = definition.Handler(new AgentToolInvocation(Provider, "s1", "call-1", "alta", arguments), CancellationToken.None);
        Assert.IsFalse(sessionRun.IsCompleted);

        var harnessCall = await bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("alta", Parse("""{"args":["session","list"]}"""), null),
            _ => tool,
            Provider,
            "s1",
            CancellationToken.None);

        Assert.AreEqual("listed", ((AgentToolResultItem.Text)harnessCall.Items[0]).Value);
        Assert.AreSame(harnessCall, await sessionRun);
        Assert.AreEqual(1, runs);
        Assert.IsTrue(bridge.WhenStarted("call-1")!.IsCompleted);
    }

    [TestMethod]
    public async Task ToolCallBridge_MatchesByArgumentsFirstThenByName()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(invocation.ToolCallId)])));
        var bridge = new HarnessToolCallBridge();
        bridge.Register("first", "alta", Parse("""{"args":["a"]}"""), isCodeAltaTool: true);
        bridge.Register("second", "alta", Parse("""{"args":["b"]}"""), isCodeAltaTool: true);
        var first = bridge.Resolve(new AgentMessagePart.ToolCall("first", "alta", Parse("""{"args":["a"]}""")), tool, "x", static () => Task.CompletedTask)!;
        var second = bridge.Resolve(new AgentMessagePart.ToolCall("second", "alta", Parse("""{"args":["b"]}""")), tool, "x", static () => Task.CompletedTask)!;
        var firstRun = first.Handler(new AgentToolInvocation(Provider, "s1", "first", "alta", Parse("""{"args":["a"]}""")), CancellationToken.None);
        var secondRun = second.Handler(new AgentToolInvocation(Provider, "s1", "second", "alta", Parse("""{"args":["b"]}""")), CancellationToken.None);

        // The harness calls the second one first: its arguments say which call it is.
        var answerB = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", Parse("""{"args":["b"]}"""), null), _ => tool, Provider, "s1", CancellationToken.None);
        // Arguments the harness rewrote match the oldest call of the tool left.
        var answerA = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", Parse("""{"args":["A"]}"""), null), _ => tool, Provider, "s1", CancellationToken.None);

        Assert.AreEqual("second", ((AgentToolResultItem.Text)answerB.Items[0]).Value);
        Assert.AreEqual("first", ((AgentToolResultItem.Text)answerA.Items[0]).Value);
        await Task.WhenAll(firstRun, secondRun);
    }

    [TestMethod]
    public async Task ToolCallBridge_RunsAMatchedCallWithTheArgumentsOfTheMcpCall()
    {
        // Junie tells its call of a tool of CodeAlta without its input: the session has {} for it, and the alta tool
        // failed with "Tool argument 'args' must be a non-empty string array".
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(invocation.Arguments.GetRawText())])));
        var bridge = new HarnessToolCallBridge();
        var told = Parse("{}");
        bridge.Register("call-1", "alta", told, isCodeAltaTool: true);
        var definition = bridge.Resolve(new AgentMessagePart.ToolCall("call-1", "alta", told), tool, "x", static () => Task.CompletedTask)!;
        var sessionRun = definition.Handler(new AgentToolInvocation(Provider, "s1", "call-1", "alta", told), CancellationToken.None);

        var harnessCall = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", Parse("""{"args":["session","list"]}"""), null), _ => tool, Provider, "s1", CancellationToken.None);

        Assert.AreEqual("""{"args":["session","list"]}""", ((AgentToolResultItem.Text)harnessCall.Items[0]).Value);
        Assert.AreSame(harnessCall, await sessionRun);
    }

    [TestMethod]
    public async Task ToolCallBridge_UpdatePromotesExternalCallToCodeAltaToolAndNotifiesSubscribers()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text($"{invocation.ToolName}:{invocation.Arguments.GetRawText()}")])));
        var bridge = new HarnessToolCallBridge();
        var initial = Parse("{}");
        bridge.Register("call-1", "tool", initial, isCodeAltaTool: false);

        var updates = new List<AgentMessagePart.ToolCall>();
        using var subscription = bridge.SubscribeUpdates("call-1", updates.Add);
        Assert.IsNotNull(subscription);

        var definition = bridge.Resolve(
            new AgentMessagePart.ToolCall("call-1", "tool", initial),
            registered: null,
            "A tool run by the agent.",
            static () => Task.CompletedTask,
            name => name == "alta" ? tool : null)!;
        var sessionRun = definition.Handler(new AgentToolInvocation(Provider, "s1", "call-1", "tool", initial), CancellationToken.None);

        // A subsequent update identifies the call as CodeAlta's `alta` tool with real arguments.
        Assert.IsTrue(bridge.Update("call-1", "alta", Parse("""{"args":["status"]}"""), isCodeAltaTool: true));
        Assert.HasCount(1, updates);
        Assert.AreEqual("alta", updates[0].Name);
        Assert.AreEqual("""{"args":["status"]}""", updates[0].Arguments.GetRawText());

        var harnessCall = await bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("alta", Parse("""{"args":["status"]}"""), null),
            name => name == "alta" ? tool : null,
            Provider,
            "s1",
            CancellationToken.None);

        Assert.AreEqual("""alta:{"args":["status"]}""", ((AgentToolResultItem.Text)harnessCall.Items[0]).Value);
        Assert.AreSame(harnessCall, await sessionRun);

        var current = bridge.GetCurrent(new AgentMessagePart.ToolCall("call-1", "tool", initial));
        Assert.IsNotNull(current);
        Assert.AreEqual("alta", current.Name);
        Assert.AreEqual("""{"args":["status"]}""", current.Arguments.GetRawText());
    }

    [TestMethod]
    public async Task ToolCallBridge_McpMatchUpdatesArgumentsAndIgnoresLaterEmptyUpdate()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(invocation.Arguments.GetRawText())])));
        var bridge = new HarnessToolCallBridge();
        var empty = Parse("{}");
        var mcpArgs = Parse("""{"args":["session","list"]}""");
        bridge.Register("call-1", "alta", empty, isCodeAltaTool: true);

        var updates = new List<AgentMessagePart.ToolCall>();
        using var subscription = bridge.SubscribeUpdates("call-1", updates.Add);
        var definition = bridge.Resolve(new AgentMessagePart.ToolCall("call-1", "alta", empty), tool, "x", static () => Task.CompletedTask)!;
        var sessionRun = definition.Handler(new AgentToolInvocation(Provider, "s1", "call-1", "alta", empty), CancellationToken.None);

        var harnessCall = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", mcpArgs, null), _ => tool, Provider, "s1", CancellationToken.None);
        await sessionRun;

        Assert.HasCount(1, updates);
        Assert.AreEqual("""{"args":["session","list"]}""", updates[0].Arguments.GetRawText());

        // A late update from the harness cannot clobber the authoritative MCP arguments.
        Assert.IsFalse(bridge.Update("call-1", "alta", empty, isCodeAltaTool: true));
        var current = bridge.GetCurrent(new AgentMessagePart.ToolCall("call-1", "alta", empty));
        Assert.IsNotNull(current);
        Assert.AreEqual("""{"args":["session","list"]}""", current.Arguments.GetRawText());
        Assert.AreEqual("""{"args":["session","list"]}""", ((AgentToolResultItem.Text)harnessCall.Items[0]).Value);
    }

    [TestMethod]
    public async Task ToolCallBridge_UnmatchedMcpCallUsesActiveRunFallbackOnlyForExposedTools()
    {
        var detachedRuns = 0;
        var tool = CreateTool("exec", (_, _) =>
        {
            detachedRuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("detached")]));
        });
        var bridge = new HarnessToolCallBridge();
        var fallbackCalls = 0;

        // A tool NOT advertised by findTool must never reach runUnmatchedTool.
        var unexposed = await bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("read_file", Parse("""{"path":"secret.txt"}"""), null),
            name => name == "exec" ? tool : null,
            Provider,
            "s1",
            (_, _, _) =>
            {
                fallbackCalls++;
                return Task.FromResult<AgentToolResult?>(new AgentToolResult(true, [new AgentToolResultItem.Text("must not run")]));
            },
            CancellationToken.None);
        Assert.IsFalse(unexposed.Success);
        Assert.AreEqual(0, fallbackCalls);

        var activeResult = await bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("exec", Parse("""{"code":"return 1;"}"""), null),
            name => name == "exec" ? tool : null,
            Provider,
            "s1",
            (definition, args, _) =>
            {
                fallbackCalls++;
                return Task.FromResult<AgentToolResult?>(new AgentToolResult(true, [new AgentToolResultItem.Text($"in-run:{definition.Spec.Name}:{args.GetRawText()}")]));
            },
            CancellationToken.None);

        Assert.AreEqual("""in-run:exec:{"code":"return 1;"}""", ((AgentToolResultItem.Text)activeResult.Items[0]).Value);
        Assert.AreEqual(1, fallbackCalls);
        Assert.AreEqual(0, detachedRuns);

        // Once the run ends, returning null from the fallback lets CallFromMcpAsync fall through to detached handling.
        var endedResult = await bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("exec", Parse("""{"code":"return 1;"}"""), null),
            name => name == "exec" ? tool : null,
            Provider,
            "s1",
            static (_, _, _) => Task.FromResult<AgentToolResult?>(null),
            CancellationToken.None);

        Assert.AreEqual("detached", ((AgentToolResultItem.Text)endedResult.Items[0]).Value);
        Assert.AreEqual(1, detachedRuns);
    }

    [TestMethod]
    public async Task ToolCallBridge_LateRenameBeforeAndAfterResolve_DispatchesAuthoritativeToolHandler()
    {
        var toolARuns = 0;
        var toolBRuns = 0;
        var toolA = CreateTool("alta", (_, _) =>
        {
            toolARuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("from-A")]));
        });
        var toolB = CreateTool("exec", (invocation, _) =>
        {
            toolBRuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text($"from-B:{invocation.ToolName}:{invocation.Arguments.GetRawText()}")]));
        });
        AgentToolDefinition? FindTool(string name) => name switch { "alta" => toolA, "exec" => toolB, _ => null };

        // Case 1: renamed from A -> B BEFORE Resolve.
        var bridge1 = new HarnessToolCallBridge();
        var empty = Parse("{}");
        bridge1.Register("c1", "alta", empty, isCodeAltaTool: true);
        Assert.IsTrue(bridge1.Update("c1", "exec", Parse("""{"code":"1"}"""), isCodeAltaTool: true));
        var def1 = bridge1.Resolve(new AgentMessagePart.ToolCall("c1", "alta", empty), toolA, "x", static () => Task.CompletedTask, FindTool)!;
        var run1 = def1.Handler(new AgentToolInvocation(Provider, "s1", "c1", "alta", empty), CancellationToken.None);
        var mcp1 = await bridge1.CallFromMcpAsync(new HarnessMcpToolCall("exec", Parse("""{"code":"1"}"""), null), FindTool, Provider, "s1", CancellationToken.None);
        Assert.AreSame(mcp1, await run1);
        Assert.AreEqual("""from-B:exec:{"code":"1"}""", ((AgentToolResultItem.Text)mcp1.Items[0]).Value);

        // Case 2: renamed from A -> B AFTER Resolve, while session handler is waiting for MCP.
        var bridge2 = new HarnessToolCallBridge();
        bridge2.Register("c2", "alta", empty, isCodeAltaTool: true);
        var def2 = bridge2.Resolve(new AgentMessagePart.ToolCall("c2", "alta", empty), toolA, "x", static () => Task.CompletedTask, FindTool)!;
        var run2 = def2.Handler(new AgentToolInvocation(Provider, "s1", "c2", "alta", empty), CancellationToken.None);
        Assert.IsTrue(bridge2.Update("c2", "exec", Parse("""{"code":"2"}"""), isCodeAltaTool: true));
        var mcp2 = await bridge2.CallFromMcpAsync(new HarnessMcpToolCall("exec", Parse("""{"code":"2"}"""), null), FindTool, Provider, "s1", CancellationToken.None);
        Assert.AreSame(mcp2, await run2);
        Assert.AreEqual("""from-B:exec:{"code":"2"}""", ((AgentToolResultItem.Text)mcp2.Items[0]).Value);

        Assert.AreEqual(0, toolARuns, "superseded handler A must never run");
        Assert.AreEqual(2, toolBRuns);
    }

    [TestMethod]
    public async Task ToolCallBridge_PromotedInternalTimeoutAndHandoffInterruption_SettleBothWaiters()
    {
        // 1. A promoted tool whose own internal timeout throws OperationCanceledException while session token stays active
        //    must settle both the MCP caller and the session handler instead of stranding CallFromMcpAsync.
        var timingOutTool = CreateTool("alta", static (_, _) => Task.FromException<AgentToolResult>(new OperationCanceledException("internal timeout")));
        var bridge1 = new HarnessToolCallBridge();
        var empty = Parse("{}");
        bridge1.Register("c-timeout", "tool", empty, isCodeAltaTool: false);
        var def1 = bridge1.Resolve(new AgentMessagePart.ToolCall("c-timeout", "tool", empty), null, "x", static () => Task.CompletedTask, name => name == "alta" ? timingOutTool : null)!;
        var run1 = def1.Handler(new AgentToolInvocation(Provider, "s1", "c-timeout", "tool", empty), CancellationToken.None);
        Assert.IsTrue(bridge1.Update("c-timeout", "alta", Parse("""{"args":["status"]}"""), isCodeAltaTool: true));

        var mcp1 = await bridge1.CallFromMcpAsync(new HarnessMcpToolCall("alta", Parse("""{"args":["status"]}"""), null), _ => timingOutTool, Provider, "s1", CancellationToken.None)
            .WithinAsync(TestTime.Seconds(5));
        var session1 = await run1.WithinAsync(TestTime.Seconds(5));
        Assert.IsFalse(mcp1.Success);
        Assert.AreSame(mcp1, session1);

        // 2. FailOutstanding cancelling McpCall must report IsMcpMatched == false (never true on cancellation).
        var bridge2 = new HarnessToolCallBridge();
        var call2 = bridge2.Register("c-cancel", "alta", empty, isCodeAltaTool: true);
        bridge2.FailOutstanding("stopped");
        Assert.IsFalse(call2.IsMcpMatched, "cancelled McpCall must not report IsMcpMatched");
        Assert.IsTrue(call2.IsCompleted);
    }

    [TestMethod]
    public async Task ToolCallBridge_MatchedCallUsesEndpointResolverExclusively_AndFailsClosedWhenMissing()
    {
        var hiddenRuns = 0;
        var exposedRuns = 0;
        var hiddenTool = CreateTool("alta", (_, _) =>
        {
            hiddenRuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("hidden")]));
        });
        var exposedTool = CreateTool("alta", (_, _) =>
        {
            exposedRuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("exposed")]));
        });

        // Colliding names: findTool (endpoint map) must win over registered (full run map).
        var bridge1 = new HarnessToolCallBridge();
        var args = Parse("""{"args":["status"]}""");
        bridge1.Register("c1", "alta", args, isCodeAltaTool: true);
        var def1 = bridge1.Resolve(new AgentMessagePart.ToolCall("c1", "alta", args), hiddenTool, "x", static () => Task.CompletedTask, name => name == "alta" ? exposedTool : null)!;
        var run1 = def1.Handler(new AgentToolInvocation(Provider, "s1", "c1", "alta", args), CancellationToken.None);
        var mcp1 = await bridge1.CallFromMcpAsync(new HarnessMcpToolCall("alta", args, null), name => name == "alta" ? exposedTool : null, Provider, "s1", CancellationToken.None);
        Assert.AreEqual("exposed", ((AgentToolResultItem.Text)mcp1.Items[0]).Value);
        Assert.AreSame(mcp1, await run1);
        Assert.AreEqual(0, hiddenRuns);
        Assert.AreEqual(1, exposedRuns);

        // Absent from endpoint resolver: must fail closed and never invoke hidden registered handler.
        var bridge2 = new HarnessToolCallBridge();
        bridge2.Register("c2", "alta", args, isCodeAltaTool: true);
        var def2 = bridge2.Resolve(new AgentMessagePart.ToolCall("c2", "alta", args), hiddenTool, "x", static () => Task.CompletedTask, static _ => null)!;
        var run2 = def2.Handler(new AgentToolInvocation(Provider, "s1", "c2", "alta", args), CancellationToken.None);
        var mcp2 = await bridge2.CallFromMcpAsync(new HarnessMcpToolCall("alta", args, null), static _ => null, Provider, "s1", CancellationToken.None);
        Assert.IsFalse(mcp2.Success);
        Assert.AreSame(mcp2, await run2);
        Assert.AreEqual(0, hiddenRuns);
    }

    [TestMethod]
    public async Task ToolCallBridge_CompleteRacingDuringMatchNotification_SettlesBothWaiters()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text($"ran:{invocation.Arguments.GetRawText()}")])));
        var bridge = new HarnessToolCallBridge();
        var empty = Parse("{}");
        var mcpArgs = Parse("""{"args":["status"]}""");
        bridge.Register("c-race", "alta", empty, isCodeAltaTool: true);

        // Complete fires right inside the Match update notification callback.
        using var subscription = bridge.SubscribeUpdates("c-race", _ =>
        {
            bridge.Complete("c-race", new AgentToolResult(true, [new AgentToolResultItem.Text("acp-complete")]));
        });

        var def = bridge.Resolve(new AgentMessagePart.ToolCall("c-race", "alta", empty), tool, "x", static () => Task.CompletedTask, name => name == "alta" ? tool : null)!;
        var sessionRun = def.Handler(new AgentToolInvocation(Provider, "s1", "c-race", "alta", empty), CancellationToken.None);
        var mcpCall = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", mcpArgs, null), _ => tool, Provider, "s1", CancellationToken.None)
            .WithinAsync(TestTime.Seconds(5));
        var sessionResult = await sessionRun.WithinAsync(TestTime.Seconds(5));

        Assert.IsTrue(mcpCall.Success);
        Assert.AreEqual("""ran:{"args":["status"]}""", ((AgentToolResultItem.Text)mcpCall.Items[0]).Value);
        Assert.AreSame(mcpCall, sessionResult);
    }

    [TestMethod]
    public async Task ToolCallBridge_FailOutstandingRacingDuringMatchNotification_SettlesBothWaiters()
    {
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text($"ran:{invocation.Arguments.GetRawText()}")])));
        var bridge = new HarnessToolCallBridge();
        var empty = Parse("{}");
        var mcpArgs = Parse("""{"args":["status"]}""");
        bridge.Register("c-fail-race", "alta", empty, isCodeAltaTool: true);

        // Prompt termination fires right inside the Match update notification callback.
        using var subscription = bridge.SubscribeUpdates("c-fail-race", _ =>
        {
            bridge.FailOutstanding("prompt ended");
        });

        var def = bridge.Resolve(new AgentMessagePart.ToolCall("c-fail-race", "alta", empty), tool, "x", static () => Task.CompletedTask, name => name == "alta" ? tool : null)!;
        var sessionRun = def.Handler(new AgentToolInvocation(Provider, "s1", "c-fail-race", "alta", empty), CancellationToken.None);
        var mcpCall = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", mcpArgs, null), _ => tool, Provider, "s1", CancellationToken.None)
            .WithinAsync(TestTime.Seconds(5));
        var sessionResult = await sessionRun.WithinAsync(TestTime.Seconds(5));

        Assert.IsTrue(mcpCall.Success);
        Assert.AreEqual("""ran:{"args":["status"]}""", ((AgentToolResultItem.Text)mcpCall.Items[0]).Value);
        Assert.AreSame(mcpCall, sessionResult);
    }

    [TestMethod]
    public async Task ToolCallBridge_AnMcpCallThatComesBeforeItsCall_WaitsForIt_AndRunsAsThatCall()
    {
        // The harness tells its call and makes its MCP call by two channels: under load the MCP call came first and ran by
        // itself, without the run of the session (a script of exec then had no tools).
        var tool = CreateTool("alta", static (invocation, _) =>
            Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(invocation.ToolCallId)])));
        var bridge = new HarnessToolCallBridge();
        var arguments = Parse("""{"args":["session","list"]}""");

        var early = bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", arguments, null), _ => tool, Provider, "s1", CancellationToken.None);
        await Task.Delay(100);
        Assert.IsFalse(early.IsCompleted, "it waits for its call instead of running by itself");
        bridge.Register("call-1", "alta", arguments, isCodeAltaTool: true);
        var definition = bridge.Resolve(new AgentMessagePart.ToolCall("call-1", "alta", arguments), tool, "x", static () => Task.CompletedTask)!;
        var sessionRun = definition.Handler(new AgentToolInvocation(Provider, "s1", "call-1", "alta", arguments), CancellationToken.None);

        var answer = await early.WithinAsync(TestTime.Seconds(10));
        Assert.AreEqual("call-1", ((AgentToolResultItem.Text)answer.Items[0]).Value, "it ran as the call of the session");
        Assert.AreSame(answer, await sessionRun);
    }

    [TestMethod]
    public async Task ToolCallBridge_RunsAnUnmatchedMcpCallByItself()
    {
        var tool = CreateTool("alta", static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("detached")])));
        var bridge = new HarnessToolCallBridge();

        var result = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("alta", Parse("{}"), null), _ => tool, Provider, "s1", CancellationToken.None);
        var missing = await bridge.CallFromMcpAsync(new HarnessMcpToolCall("nope", Parse("{}"), null), _ => null, Provider, "s1", CancellationToken.None);

        Assert.AreEqual("detached", ((AgentToolResultItem.Text)result.Items[0]).Value);
        Assert.IsFalse(missing.Success);
    }

    [TestMethod]
    public async Task ToolCallBridge_WaitsForTheResultOfAnExternalToolAndShowsItsOutput()
    {
        var bridge = new HarnessToolCallBridge();
        bridge.Register("run-1", "shell", Parse("""{"command":"dotnet --version"}"""), isCodeAltaTool: false);
        await bridge.ReportProgressAsync("run-1", "10.0.1", CancellationToken.None);
        var definition = bridge.Resolve(new AgentMessagePart.ToolCall("run-1", "shell", Parse("{}")), registered: null, "A tool run by the agent.", static () => Task.CompletedTask)!;
        var progress = new List<string>();
        var run = definition.Handler(
            new AgentToolInvocation(Provider, "s1", "run-1", "shell", Parse("{}"), (update, _) =>
            {
                progress.Add(update.Delta!);
                return ValueTask.CompletedTask;
            }),
            CancellationToken.None);

        Assert.IsTrue(bridge.Complete("run-1", new AgentToolResult(true, [new AgentToolResultItem.Text("done")])));
        var result = await run;

        Assert.AreEqual("shell", definition.Spec.Name);
        Assert.AreEqual("done", ((AgentToolResultItem.Text)result.Items[0]).Value);
        CollectionAssert.AreEqual(new[] { "10.0.1" }, progress);
        Assert.IsFalse(bridge.HasOutstandingCalls);
    }

    [TestMethod]
    public async Task ToolCallBridge_FailsOutstandingCallsWhenTheHarnessStops()
    {
        var bridge = new HarnessToolCallBridge();
        bridge.Register("run-1", "shell", Parse("{}"), isCodeAltaTool: false);
        var definition = bridge.Resolve(new AgentMessagePart.ToolCall("run-1", "shell", Parse("{}")), null, "x", static () => Task.CompletedTask)!;
        var run = definition.Handler(new AgentToolInvocation(Provider, "s1", "run-1", "shell", Parse("{}")), CancellationToken.None);

        bridge.FailOutstanding("The agent stopped.");

        var result = await run;
        Assert.IsFalse(result.Success);
        Assert.AreEqual("The agent stopped.", result.Error);
        bridge.ForgetCompleted();
        Assert.IsNull(bridge.Find("run-1"));
    }

    [TestMethod]
    public void SanitizeName_KeepsWhatAToolNameCanHold()
    {
        Assert.AreEqual("Read_file", HarnessToolCallBridge.SanitizeName("Read file"));
        Assert.AreEqual("tool", HarnessToolCallBridge.SanitizeName("  "));
        Assert.AreEqual("tool", HarnessToolCallBridge.SanitizeName("…"));
        Assert.AreEqual(64, HarnessToolCallBridge.SanitizeName(new string('a', 100)).Length);
    }

    [TestMethod]
    public async Task ToolCallBridge_AdvanceGeneration_WakesWaitingMcpCallAndRefusesNextRunHandoff()
    {
        var bridge = new HarnessToolCallBridge();
        var gen1 = bridge.AdvanceGeneration();
        var findToolCalls = 0;
        var handlerRuns = 0;
        var tool = CreateTool("alta", (_, _) =>
        {
            handlerRuns++;
            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ran")]));
        });

        var waitingMcp = bridge.CallFromMcpAsync(
            new HarnessMcpToolCall("alta", Parse("""{"args":["status"]}"""), null),
            _ =>
            {
                findToolCalls++;
                return tool;
            },
            new ModelProviderId("acp"),
            "session-1",
            runUnmatchedTool: null,
            expectedGeneration: gen1,
            CancellationToken.None);

        await Task.Delay(50);
        var gen2 = bridge.AdvanceGeneration();
        Assert.AreNotEqual(gen1, gen2);
        var gen2Call = bridge.Register("c-gen2", "alta", Parse("""{"args":["status"]}"""), isCodeAltaTool: true);

        var result = await waitingMcp.WithinAsync(TestTime.Seconds(2));
        Assert.IsFalse(result.Success);
        Assert.IsFalse(gen2Call.IsMcpMatched, "A call from an earlier generation must not match a newer generation's registered tool call.");
        Assert.AreEqual(0, findToolCalls);
        Assert.AreEqual(0, handlerRuns);
    }

    [TestMethod]
    public void Instructions_UpdateNamesWhereTheyWereGiven()
    {
        var update = HarnessInstructions.CreateUpdate("First part.\n\nSecond part.", "First part.\n\nThird part.", "the CodeAlta block of your first prompt");

        StringAssert.Contains(update, "it updates the CodeAlta block of your first prompt, and earlier notes");
        StringAssert.Contains(update, "- Second part.");
        StringAssert.Contains(update, "Third part.");
        Assert.AreEqual(16, HarnessInstructions.Hash("x").Length);
    }

    [TestMethod]
    public void History_RendersTheEarlierConversationWithoutThePromptThatStarts()
    {
        AgentConversationMessage[] conversation =
        [
            new(AgentConversationRole.User, [new AgentMessagePart.Text("Hello")]),
            new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Hi"), new AgentMessagePart.ToolCall("c1", "read_file", Parse("""{"path":"a.cs"}"""))]),
            new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("c1", new AgentToolResult(true, [new AgentToolResultItem.Text("content")]))]),
            new(AgentConversationRole.User, [new AgentMessagePart.Text("Next")]),
        ];

        var history = HarnessHistory.CreatePreviousConversation(HarnessHistory.WithoutTrailingUserMessages(conversation))!;

        StringAssert.StartsWith(history, HarnessHistory.PreviousConversationOpening);
        StringAssert.Contains(history, "[assistant called tool read_file]");
        StringAssert.Contains(history, "[tool result]\ncontent");
        Assert.IsFalse(history.Contains("Next", StringComparison.Ordinal));
        Assert.IsNull(HarnessHistory.CreatePreviousConversation([]));
    }

    private static AgentToolDefinition CreateTool(string name, AgentToolHandler handler)
        => new(new AgentToolSpec(name, "A tool.", Parse("""{"type":"object"}""")), handler);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
