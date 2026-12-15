using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentJournalToolActivityReaderTests
{
    private static readonly ModelProviderId Provider = new("test");

    [TestMethod]
    public async Task ReadSessionToolActivity_ExtractsLoadsToolReferencesDirectCallsExecCallsAndAltaToolCalls()
    {
        using var root = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(root.Path));
        const string sessionId = "0199a000-0000-7000-8000-000000000642";
        var now = DateTimeOffset.UtcNow;

        var summary = new AgentSessionSummary
        {
            SessionId = sessionId,
            ProviderId = Provider,
            ProtocolFamily = "test",
            ProviderKey = "test",
            WorkingDirectory = root.Path,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(new AgentSessionState
        {
            SessionId = sessionId,
            ProtocolFamily = "test",
            ProviderKey = "test",
            LoadedTools = ["mcp:docs"],
            UpdatedAt = now,
        });

        var toolSearchMessage = new AgentConversationMessage(AgentConversationRole.Tool,
        [
            new AgentMessagePart.ToolResult("call-search", new AgentToolResult(true,
            [
                new AgentToolResultItem.Text("Loaded tools"),
                new AgentToolResultItem.ToolReference("mcp__roslynk__find_dead_code"),
                new AgentToolResultItem.ToolReference("mcp__codealta__mcp__roslynk__change_signature"),
                new AgentToolResultItem.ToolReference("read_file"),
            ])),
        ]);

        var events = new List<AgentEvent>
        {
            // Explicit activation recorded in journal.
            new AgentRawEvent(Provider, sessionId, now, "local.toolLoad",
                JsonSerializer.SerializeToElement(new AgentToolLoadRecord(["mcp:git/log"]), AgentJsonSerializerContext.Default.AgentToolLoadRecord)),
            // Deferred tools loaded via tool_search / ToolSearch.
            new AgentRawEvent(Provider, sessionId, now, "local.toolMessage",
                JsonSerializer.SerializeToElement(toolSearchMessage, AgentJsonSerializerContext.Default.AgentConversationMessage)),
            // Direct / exec MCP tool call that succeeded.
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "call-1", "exec-1", "mcp__roslynk__apply_patch", null),
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "call-1", "exec-1", "mcp__roslynk__apply_patch", null),
            // Claude Code bridged MCP tool call that ran and returned an MCP error (Started + Failed).
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.McpToolCall, AgentActivityPhase.Started, "call-2", null, "mcp__codealta__mcp__roslynk__extract_method", null),
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.McpToolCall, AgentActivityPhase.Failed, "call-2", null, "mcp__codealta__mcp__roslynk__extract_method", "Symbol not found"),
            // Permission-denied MCP tool call (never Started) must NOT be counted as used.
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Requested, "call-denied", null, "mcp__roslynk__never_ran", null),
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Failed, "call-denied", null, "mcp__roslynk__never_ran", "Permission denied"),
            // Built-in CodeAlta gateway tools must NOT be counted as external MCP tools.
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "call-alta", null, "mcp__codealta__alta", null),
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "call-alta", null, "mcp__codealta__alta", null),
            new AgentContentCompletedEvent(Provider, sessionId, now, null, AgentContentKind.ToolOutput, "call-alta:output", "call-alta",
                """{"type":"alta.mcp.tool.call","version":1,"server":"roslynk","tool":"get_diagnostics","alias":"mcp__roslynk__get_diagnostics"}"""),
            // Unrelated tool output mentioning alta.mcp.tool.call in text must be ignored.
            new AgentActivityEvent(Provider, sessionId, now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "call-read", null, "read_file", null),
            new AgentContentCompletedEvent(Provider, sessionId, now, null, AgentContentKind.ToolOutput, "call-read:output", "call-read",
                """{"type":"alta.mcp.tool.call","version":1,"server":"fake","tool":"spoofed","alias":"mcp__fake__spoofed"}"""),
        };

        await store.AppendEventsAsync("test", "test", sessionId, events);

        var first = await store.ReadSessionToolActivityAsync(sessionId);
        CollectionAssert.AreEqual(new[] { "mcp:docs", "mcp:git/log" }, first.LoadedTools.ToArray());
        CollectionAssert.AreEqual(new[] { "mcp__roslynk__find_dead_code", "mcp__roslynk__change_signature" }, first.DeferredLoadedToolNames.ToArray());
        CollectionAssert.AreEqual(
            new[] { "mcp__roslynk__apply_patch", "mcp__roslynk__extract_method", "mcp:roslynk/get_diagnostics" },
            first.CalledToolNames.ToArray());

        // Second read hits the file-stamp cache; appending a new call invalidates it.
        var cached = await store.ReadSessionToolActivityAsync(sessionId);
        Assert.AreSame(first, cached);

        await store.AppendEventsAsync("test", "test", sessionId,
        [
            new AgentActivityEvent(Provider, sessionId, now.AddSeconds(1), null, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "call-3", null, "mcp__roslynk__rename_symbol", null),
        ]);

        var updated = await store.ReadSessionToolActivityAsync(sessionId);
        CollectionAssert.Contains(updated.CalledToolNames.ToArray(), "mcp__roslynk__rename_symbol");
    }

    [TestMethod]
    public async Task Journal_HandlesBomReorderedFieldsAndReusedCallIds()
    {
        const string journal = """
            {"$type":"activity","phase":"Completed","kind":"DynamicToolCall","name":"mcp__test__caf\u00e9","activityId":"id"}
            {"$type":"activity","kind":"ToolCall","phase":"Started","activityId":"again","name":"mcp__docs__read"}
            {"$type":"activity","kind":"ToolCall","phase":"Completed","activityId":"again","name":"mcp__docs__read"}
            {"$type":"activity","kind":"ToolCall","phase":"Requested","activityId":"again","name":"mcp__docs__blocked"}
            {"$type":"activity","kind":"ToolCall","phase":"Failed","activityId":"again","name":"mcp__docs__blocked"}
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("\uFEFF" + journal + "\n"));
        var result = await AgentJournalToolActivityReader.ReadAsync(stream, stream.Length, null, default);
        CollectionAssert.AreEqual(new[] { "mcp__test__café", "mcp__docs__read" }, result.CalledToolNames.ToArray());
    }

    [TestMethod]
    public async Task Journal_IgnoresIncompleteRecordsAndSkipsLargeDetailsAcrossReads()
    {
        const string activity = """{"$type":"activity","kind":"McpToolCall","phase":"Completed","activityId":"id","name":"mcp__test__用","details":""";
        var line = activity + "\"" + new string('x', 300_000) + "\"}";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(line + "\r\n"));
        var partial = await AgentJournalToolActivityReader.ReadAsync(stream, stream.Length - 1, null, default);
        Assert.IsEmpty(partial.CalledToolNames);
        var complete = await AgentJournalToolActivityReader.ReadAsync(stream, stream.Length, null, default);
        CollectionAssert.AreEqual(new[] { "mcp__test__用" }, complete.CalledToolNames.ToArray());
    }

    [TestMethod]
    public async Task Journal_AltaCallSurvivesLargeOrTruncatedResultContent()
    {
        var now = DateTimeOffset.UtcNow;
        const string prefix = """{"type":"alta.mcp.tool.call","server":"docs","tool":"fetch","contentText":""" + "\"";
        AgentEvent[] events =
        [
            new AgentActivityEvent(Provider, "session", now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "a", null, "alta", null),
            new AgentContentCompletedEvent(Provider, "session", now, null, AgentContentKind.ToolOutput, "a:output", "a",
                prefix + new string('x', 600_000) + "\"}"),
            new AgentActivityEvent(Provider, "session", now, null, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "b", null, "alta", null),
            new AgentContentCompletedEvent(Provider, "session", now, null, AgentContentKind.ToolOutput, "b:output", "b",
                prefix.Replace("fetch", "search", StringComparison.Ordinal) + "truncated"),
        ];
        using var stream = new MemoryStream();
        foreach (var item in events)
        {
            JsonSerializer.Serialize(stream, item, AgentJsonSerializerContext.Default.AgentEvent);
            stream.WriteByte((byte)'\n');
        }

        var result = await AgentJournalToolActivityReader.ReadAsync(stream, stream.Length, null, default);
        CollectionAssert.AreEqual(new[] { "mcp:docs/fetch", "mcp:docs/search" }, result.CalledToolNames.ToArray());
    }

    [TestMethod]
    public void ClaudeCode_ReadToolResult_PreservesToolReferenceBlocks()
    {
        using var document = JsonDocument.Parse("""
            {
              "type": "tool_result",
              "tool_use_id": "toolu_1",
              "content": [
                { "type": "tool_reference", "tool_name": "mcp__codealta__mcp__roslynk__apply_patch" },
                { "type": "tool_reference", "tool_name": "Read" }
              ]
            }
            """);

        var result = ClaudeCodeSession.ReadToolResult(document.RootElement);
        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(
            new[] { "mcp__roslynk__apply_patch", "Read" },
            result.Items.OfType<AgentToolResultItem.ToolReference>().Select(static item => item.ToolName).ToArray());
    }
}
