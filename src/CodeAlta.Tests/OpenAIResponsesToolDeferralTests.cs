#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Anthropic;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.Runtime;
using OpenAI;
using OpenAI.Responses;

namespace CodeAlta.Tests;

[TestClass]
public sealed class OpenAIResponsesToolDeferralTests
{
    private const string Search = """{"type":"tool_search_call","id":"ts_1","call_id":"s1","execution":"client","status":"completed","arguments":{"query":"slack"}}""";
    private const string EmptySearch = """{"type":"tool_search_call","id":"ts_2","call_id":"s2","execution":"client","status":"completed","arguments":"{\"query\":\"unknown\"}"}""";
    private const string Function = """{"type":"function_call","id":"fc_1","call_id":"f1","namespace":"mcp_slack","name":"slack_post","arguments":"{}","status":"completed"}""";
    private const string Message = """{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"OK","annotations":[]}]}""";

    [TestMethod]
    [DataRow("openai-responses", null, "gpt-5.4", null, true)]
    [DataRow("openai-responses", "https://api.openai.com/v1", "gpt-6.2", null, true)]
    [DataRow("openai-responses", null, "gpt-5.2", null, false)]
    [DataRow("openai-responses", null, "gpt-5.2", true, true)]
    [DataRow("openai-responses", null, "gpt-5.4", false, false)]
    [DataRow("openai-responses", "https://api.openai.com.example", "gpt-5.4", null, false)]
    [DataRow("openai-responses", "https://gateway.example", "other", true, true)]
    [DataRow("codex", "https://api.openai.com/v1", "gpt-6.2", true, false)]
    [DataRow("azure-openai", null, "gpt-6.2", null, false)]
    [DataRow("copilot", null, "gpt-6.2", null, false)]
    [DataRow("xai", null, "gpt-6.2", null, false)]
    [DataRow("mistral-responses", null, "gpt-6.2", null, false)]
    [DataRow("llama-cpp", null, "gpt-6.2", null, false)]
    [DataRow("openai-responses", "http://127.0.0.1:8080/v1", "gpt-6.2", null, false)]
    [DataRow("openai-responses", "https://api.githubcopilot.com", "gpt-6.2", null, false)]
    public async Task HostAndExecutorAgreeOnNativeSearch(string family, string? uri, string model, bool? enabled, bool expected)
    {
        var request = Request();
        var descriptor = request.Provider with
        {
            ProtocolFamily = family,
            BaseUri = uri is null ? null : new Uri(uri),
            Profile = new AgentProviderProfile { SupportsToolDeferral = enabled },
        };
        await using var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions { ProviderKey = "test", BaseUri = descriptor.BaseUri });
        Assert.AreEqual(expected, AgentToolDeferral.IsSupported(descriptor, model));
        Assert.AreEqual(expected, executor.DefersTools(request with { Provider = descriptor, ModelId = model }));
    }

    [TestMethod]
    public async Task ActualEndpointAndSubscriptionCannotBeMistakenForPlatformKeys()
    {
        var request = Request();
        var enabled = request with { Provider = request.Provider with { Profile = new AgentProviderProfile { SupportsToolDeferral = true } } };
        await using var codex = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions { ProviderKey = "codex", CodexSubscription = new() });
        await using var azure = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions { ProviderKey = "azure", IsAzureOpenAI = true });
        await using var inner = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions { ProviderKey = "copilot", BaseUri = new Uri("https://api.githubcopilot.com") });
        await using var optedOut = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai", Profile = new AgentProviderProfile { SupportsToolDeferral = false },
        });
        Assert.IsFalse(optedOut.DefersTools(request));
        Assert.IsFalse(codex.DefersTools(enabled));
        Assert.IsFalse(azure.DefersTools(enabled));
        Assert.IsFalse(inner.DefersTools(request));
        Assert.IsFalse(AgentToolDeferral.IsSupported(enabled.Provider with { TransportKind = AgentTransportKind.OpenAIChatCompletions }, enabled.ModelId));
    }

    [TestMethod]
    public async Task ToolsKeepFunctionsCustomAndHostedToolsBesideStableNamespacesAndClientSearch()
    {
        var wire = new RecordingHandler(Completed(), Completed());
        using var http = new HttpClient(wire);
        var provider = Provider(http);
        provider.ResponsesRequestCustomizer = static context => context.Options.Tools.Add(ResponseTool.CreateWebSearchTool());
        await using var executor = new OpenAIResponsesTurnExecutor(provider);
        var request = Request();
        var exec = AgentToolDeferralTests.Tool("exec");
        exec = exec with { Spec = exec.Spec with { FreeformInput = new AgentToolFreeformInput("input") } };
        request = request with { Tools = [exec, .. request.Tools] };
        await SendAsync(executor, request);
        await SendAsync(executor, request with { Tools = [.. request.Tools.Reverse()] });

        var tools = wire.Bodies[0].GetProperty("tools");
        Assert.AreEqual("alta", OfType(tools, "function").Single().GetProperty("name").GetString());
        Assert.AreEqual("exec", OfType(tools, "custom").Single().GetProperty("name").GetString());
        Assert.HasCount(1, OfType(tools, "web_search"));
        var search = OfType(tools, "tool_search").Single();
        Assert.AreEqual("client", search.GetProperty("execution").GetString());
        Assert.AreEqual(AgentToolSearch.Description, search.GetProperty("description").GetString());
        Assert.AreEqual("string", search.GetProperty("parameters").GetProperty("properties").GetProperty("query").GetProperty("type").GetString());
        var groups = OfType(tools, "namespace");
        CollectionAssert.AreEqual(new[] { "mcp_slack", "mcp_slack_2", "tools" }, groups.Select(Name).ToArray());
        Assert.AreEqual("Messaging and channels", groups[0].GetProperty("description").GetString());
        Assert.AreEqual("Tools of mcp_slack_2.", groups[1].GetProperty("description").GetString());
        Assert.AreEqual("Tools of tools.", groups[2].GetProperty("description").GetString());
        CollectionAssert.AreEqual(groups.Select(static group => group.GetRawText()).ToArray(),
            OfType(wire.Bodies[1].GetProperty("tools"), "namespace").Select(static group => group.GetRawText()).ToArray());
        CollectionAssert.AreEqual(new[] { "slack_post", "slack_read" }, groups[0].GetProperty("tools").EnumerateArray().Select(Name).ToArray());
        foreach (var group in groups)
        {
            Assert.IsFalse(string.IsNullOrEmpty(group.GetProperty("description").GetString()));
            foreach (var tool in group.GetProperty("tools").EnumerateArray())
            {
                Assert.AreEqual("function", tool.GetProperty("type").GetString());
                Assert.IsTrue(tool.GetProperty("defer_loading").GetBoolean());
                Assert.IsTrue(tool.GetProperty("strict").GetBoolean());
                Assert.IsFalse(tool.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
            }
        }
    }

    [TestMethod]
    [DataRow("added")]
    [DataRow("done")]
    public async Task InterruptedSearchIsDiscardedEvenIfOnlyTheAddedItemWasReceived(string phase)
    {
        var wire = new RecordingHandler(ItemEvent(phase, Search));
        using var http = new HttpClient(wire);
        await using var executor = new OpenAIResponsesTurnExecutor(Provider(http));
        var error = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => SendAsync(executor, Request()));
        var protocol = Assert.IsInstanceOfType<OpenAIResponsesProtocolException>(error.InnerException);
        Assert.AreEqual(OpenAIResponsesProtocolErrorCode.StreamClosedAfterToolCall, protocol.ErrorCode);
        Assert.HasCount(1, wire.Bodies);
    }

    [TestMethod]
    public async Task SearchAndFunctionSurviveStreamingJournalReplayAndRetry()
    {
        var wire = new RecordingHandler(
            ItemEvent("added", Search) + ItemEvent("done", Search) + Completed(Search + "," + EmptySearch),
            Event("""{"type":"error","sequence_number":0,"error":{"code":"rate_limit_exceeded","message":"Please retry after 0.01 seconds."}}"""),
            ItemEvent("done", Function) + Completed(""),
            Completed());
        using var http = new HttpClient(wire);
        var provider = Provider(http);
        CreateResponseOptions? captured = null;
        provider.ResponsesRequestCustomizer = context => captured = context.Options;
        await using var executor = new OpenAIResponsesTurnExecutor(provider);
        var request = Request();
        var first = await SendAsync(executor, request);
        var assistant = RoundTrip(first.AssistantMessage);
        var searches = assistant.Parts.Cast<AgentMessagePart.ToolCall>().ToArray();
        Assert.HasCount(2, searches);
        Assert.IsTrue(searches.All(static call => call.Name == AgentToolSearch.ToolName && call.IsToolSearch == true));
        Assert.AreEqual("slack", searches[0].Arguments.GetProperty("query").GetString());
        Assert.AreEqual("unknown", searches[1].Arguments.GetProperty("query").GetString());

        request = request with
        {
            Conversation = [.. request.Conversation, assistant, new AgentConversationMessage(AgentConversationRole.Tool,
                [Result("s2"), Result("s1", "slack_read", "slack_post", "slack_read", "removed", "calendar", "script", "alta")])],
            DisabledToolPatterns = ["script"],
        };
        var second = await SendAsync(executor, request);
        var function = RoundTrip(second.AssistantMessage);
        var call = function.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("slack_post", call.Name);
        Assert.AreEqual("mcp_slack", call.ToolNamespace);
        Assert.HasCount(3, wire.Bodies);
        Assert.IsTrue(JsonElement.DeepEquals(wire.Bodies[1], wire.Bodies[2]));
        var input = wire.Bodies[2].GetProperty("input");
        var replay = OfType(input, "tool_search_call");
        Assert.HasCount(2, replay);
        Assert.AreEqual("client", replay[0].GetProperty("execution").GetString());
        Assert.AreEqual("unknown", replay[1].GetProperty("arguments").GetProperty("query").GetString());
        var outputs = OfType(input, "tool_search_output").ToDictionary(static output => output.GetProperty("call_id").GetString()!);
        Assert.AreEqual(0, outputs["s2"].GetProperty("tools").GetArrayLength());
        Assert.AreEqual("client", outputs["s1"].GetProperty("execution").GetString());
        Assert.AreEqual("completed", outputs["s1"].GetProperty("status").GetString());
        var loaded = outputs["s1"].GetProperty("tools");
        CollectionAssert.AreEqual(new[] { "mcp_slack", "mcp_slack_2" }, loaded.EnumerateArray().Select(Name).ToArray());
        Assert.IsTrue(JsonElement.DeepEquals(loaded, JsonSerializer.SerializeToElement(OfType(wire.Bodies[2].GetProperty("tools"), "namespace"))));
        Assert.AreEqual(0, executor.LiveContinuationCount);

        await SendAsync(executor, request with
        {
            Conversation = [.. request.Conversation, function, new AgentConversationMessage(AgentConversationRole.Tool, [Result("f1")])],
        });
        var body = wire.Bodies[3];
        Assert.IsFalse(body.TryGetProperty("previous_response_id", out _));
        Assert.AreEqual("mcp_slack", OfType(body.GetProperty("input"), "function_call").Single().GetProperty("namespace").GetString());
        // Exercise the SDK's repeated writes and the continuation helper even though only Codex uses it live.
        Assert.IsNotNull(captured);
        var previous = OpenAIResponsesTurnExecutor.OpenAIResponsesLiveContinuation.Create(captured, [], "resp_first");
        captured.InputItems.Add(ResponseItem.CreateUserMessageItem("Next"));
        Assert.IsTrue(OpenAIResponsesTurnExecutor.TryCreateContinuationOptions(captured, previous, out var continuation));
        var clone = Serialize(continuation);
        Assert.AreEqual("resp_first", clone.GetProperty("previous_response_id").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(body.GetProperty("tools"), clone.GetProperty("tools")));
        Assert.AreEqual(1, clone.GetProperty("input").GetArrayLength());
        var repeatedInput = Serialize(captured).GetProperty("input");
        for (var index = 0; index < body.GetProperty("input").GetArrayLength(); index++)
        {
            Assert.IsTrue(JsonElement.DeepEquals(body.GetProperty("input")[index], repeatedInput[index]));
        }
    }

    [TestMethod]
    public async Task APartialHitKeepsOnlyTheMatchedFunctionAndUsesTheDeclaredNamespace()
    {
        var wire = new RecordingHandler(Completed());
        using var http = new HttpClient(wire);
        await using var executor = new OpenAIResponsesTurnExecutor(Provider(http));
        var request = WithHistory(native: true);
        await SendAsync(executor, request with { Provider = request.Provider with { Profile = null } });
        var body = wire.Bodies.Single();
        var output = OfType(body.GetProperty("input"), "tool_search_output").Single();
        var group = OfType(output.GetProperty("tools"), "namespace").Single();
        Assert.AreEqual("mcp_slack", Name(group));
        var function = OfType(group.GetProperty("tools"), "function").Single();
        Assert.AreEqual("slack_post", Name(function));
        Assert.IsFalse(function.GetProperty("strict").GetBoolean());
        Assert.IsTrue(function.GetProperty("defer_loading").GetBoolean());
    }

    [TestMethod]
    public async Task RemovedToolsLeaveAnEmptyOutputAndNoSearchDeclaration()
    {
        var wire = new RecordingHandler(Completed());
        using var http = new HttpClient(wire);
        await using var executor = new OpenAIResponsesTurnExecutor(Provider(http));
        var request = WithHistory(native: true) with { Tools = [AgentToolDeferralTests.Tool("alta")] };
        await SendAsync(executor, request);
        var body = wire.Bodies.Single();
        Assert.IsEmpty(OfType(body.GetProperty("tools"), "tool_search"));
        Assert.AreEqual(0, OfType(body.GetProperty("input"), "tool_search_output").Single().GetProperty("tools").GetArrayLength());
    }

    [TestMethod]
    public async Task OrdinarySearchFromMessagesReplaysAsAFunctionWhileNativeSearchReplaysAsToolUseOnClaude()
    {
        var wire = new RecordingHandler(Completed(), AnthropicStopReasonTests.Stream(
            AnthropicStopReasonTests.TextBlock(0, "OK"),
            """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}"""));
        using var http = new HttpClient(wire);
        await using var platform = new OpenAIResponsesTurnExecutor(Provider(http));
        await SendAsync(platform, WithHistory(native: false));
        AssertOrdinaryReplay(wire.Bodies[0]);

        var claude = AnthropicModelProviderRuntime.CreateTurnExecutor(new AnthropicProviderOptions { ProviderKey = "anthropic", ApiKey = "test", HttpClient = http });
        var request = WithHistory(native: true);
        request = request with
        {
            Provider = request.Provider with { ProtocolFamily = "anthropic-messages", TransportKind = AgentTransportKind.AnthropicMessages },
            ModelId = "claude-sonnet-4-5",
            MaxOutputTokens = 1024,
        };
        await claude.ExecuteTurnAsync(AgentToolDeferral.Apply(request, defers: true), static (_, _) => ValueTask.CompletedTask);
        var blocks = wire.Bodies[1].GetProperty("messages").EnumerateArray()
            .SelectMany(static message => message.GetProperty("content").ValueKind == JsonValueKind.Array
                ? message.GetProperty("content").EnumerateArray() : Enumerable.Empty<JsonElement>()).ToArray();
        Assert.AreEqual(AgentToolSearch.ToolName, Name(blocks.First(static block => block.GetProperty("type").GetString() == "tool_use")));
        var reference = blocks.First(static block => block.GetProperty("type").GetString() == "tool_result").GetProperty("content")[0];
        Assert.AreEqual("tool_reference", reference.GetProperty("type").GetString());
        Assert.AreEqual("slack_post", reference.GetProperty("tool_name").GetString());
    }

    [TestMethod]
    public async Task ChatCompletionsAndOlderResponsesUseOrdinaryCallsAndText()
    {
        var wire = new RecordingHandler(Completed(),
            """data: {"id":"c-1","object":"chat.completion.chunk","created":1744060801,"model":"gpt-5.2","choices":[{"index":0,"delta":{"content":"Done."},"finish_reason":"stop"}]}""" + "\n\ndata: [DONE]\n\n");
        using var http = new HttpClient(wire);
        var request = WithHistory(native: true) with { ModelId = "gpt-5.2" };
        await using var executor = new OpenAIResponsesTurnExecutor(Provider(http));
        await SendAsync(executor, request);
        AssertOrdinaryReplay(wire.Bodies[0]);
        var chat = new OpenAIChatTurnExecutor(Provider(http));
        request = request with { Provider = request.Provider with { ProtocolFamily = "openai-chat", TransportKind = AgentTransportKind.OpenAIChatCompletions } };
        await chat.ExecuteTurnAsync(AgentToolDeferral.Apply(request, defers: false), static (_, _) => ValueTask.CompletedTask);
        var messages = wire.Bodies[1].GetProperty("messages");
        Assert.AreEqual(AgentToolSearch.ToolName, Name(messages[1].GetProperty("tool_calls")[0].GetProperty("function")));
        StringAssert.Contains(messages[2].GetProperty("content").GetString()!, "Loaded tool: slack_post");
        Assert.DoesNotContain("tool_search_call", messages.GetRawText());
    }

    [TestMethod]
    public async Task CodexWebSocketFallbackReplaysOnlyOrdinaryCallsEvenWithAnOptIn()
    {
        var socket = new RejectedSocket();
        var wire = new RecordingHandler(Completed());
        using var http = new HttpClient(wire);
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(socket),
            ResponsesClientFactory = _ => new ResponsesClient(new ApiKeyCredential("test"), new ResponsesClientOptions { Transport = new HttpClientPipelineTransport(http) }),
        };
        var request = WithHistory(native: true);
        request = request with { Provider = request.Provider with { ProtocolFamily = "codex", Profile = new AgentProviderProfile { SupportsToolDeferral = true } } };
        await using var executor = new OpenAIResponsesTurnExecutor(provider);
        await SendAsync(executor, request);
        var body = wire.Bodies.Single();
        AssertOrdinaryReplay(body);
        Assert.IsTrue(JsonElement.DeepEquals(socket.Request.GetProperty("input"), body.GetProperty("input")));
        Assert.IsTrue(JsonElement.DeepEquals(socket.Request.GetProperty("tools"), body.GetProperty("tools")));
        Assert.IsEmpty(OfType(body.GetProperty("tools"), "namespace"));
        Assert.HasCount(1, OfType(body.GetProperty("tools"), "web_search"));
        Assert.AreEqual(request.SessionId, body.GetProperty("prompt_cache_key").GetString());
    }

    private static void AssertOrdinaryReplay(JsonElement body)
    {
        var input = body.GetProperty("input");
        Assert.IsEmpty(OfType(input, "tool_search_call"));
        Assert.IsEmpty(OfType(input, "tool_search_output"));
        var calls = OfType(input, "function_call");
        Assert.AreEqual(AgentToolSearch.ToolName, Name(calls[0]));
        Assert.IsFalse(calls[1].TryGetProperty("namespace", out _));
        StringAssert.Contains(OfType(input, "function_call_output")[0].GetProperty("output").GetString()!, "Loaded tool: slack_post");
    }

    private static AgentConversationMessage RoundTrip(AgentConversationMessage message)
    {
        var type = AgentJsonSerializerContext.Default.AgentConversationMessage;
        return JsonSerializer.Deserialize(JsonSerializer.Serialize(message, type), type)!;
    }

    private static AgentTurnRequest WithHistory(bool native)
    {
        var request = Request();
        return request with
        {
            Conversation =
            [
                .. request.Conversation,
                new AgentConversationMessage(AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("s1", AgentToolSearch.ToolName, JsonElement.Parse("""{"query":"slack"}""")) { IsToolSearch = native ? true : null }]),
                new AgentConversationMessage(AgentConversationRole.Tool, [Result("s1", "slack_post")]),
                new AgentConversationMessage(AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("f1", "slack_post", JsonElement.Parse("{}")) { ToolNamespace = native ? "mcp_slack" : null }]),
                new AgentConversationMessage(AgentConversationRole.Tool, [Result("f1")]),
            ],
        };
    }

    private static AgentMessagePart.ToolResult Result(string id, params string[] hits)
        => new(id, new AgentToolResult(true, [new AgentToolResultItem.Text("Result"), .. hits.Select(static name => new AgentToolResultItem.ToolReference(name))]));

    private static AgentToolDefinition Deferred(string name, string? group, string? description = null)
    {
        var tool = AgentToolDeferralTests.Tool(name, deferred: true);
        return tool with { Spec = tool.Spec with { Group = group, GroupDescription = description, InputSchema = JsonElement.Parse("""{"type":"object","properties":{},"additionalProperties":false}""") } };
    }

    private static AgentTurnRequest Request() => new()
    {
        Provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = "openai-responses", ProviderKey = "openai", DisplayName = "OpenAI", TransportKind = AgentTransportKind.OpenAIResponses,
            Profile = new AgentProviderProfile { SupportsStrictTools = true },
        },
        ProviderId = new ModelProviderId("openai"),
        SessionId = "session",
        RunId = new AgentRunId("run"),
        ModelId = "gpt-5.4",
        CanUseProviderContinuation = true,
        Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Post on slack")])],
        Tools =
        [
            AgentToolDeferralTests.Tool("alta"),
            AgentToolSearch.Create(static (_, _) => ValueTask.FromResult<IReadOnlyList<AgentToolSearchHit>>([])),
            Deferred("slack_read", "mcp slack", " "), Deferred("calendar", "mcp.slack", " "),
            Deferred("slack_post", "mcp slack", "Messaging and channels"), Deferred("script", null),
        ],
        State = new AgentSessionState { SessionId = "session", UpdatedAt = DateTimeOffset.UtcNow },
    };

    private static OpenAIProviderOptions Provider(HttpClient http)
        => new() { ProviderKey = "openai", ApiKey = "test", HttpClient = http, RetryDelayAsync = static (_, _) => Task.CompletedTask };

    private static Task<AgentTurnResponse> SendAsync(OpenAIResponsesTurnExecutor executor, AgentTurnRequest request)
        => executor.ExecuteTurnAsync(AgentToolDeferral.Apply(request, executor.DefersTools(request)), static (_, _) => ValueTask.CompletedTask);

    private static JsonElement[] OfType(JsonElement array, string type)
        => [.. array.EnumerateArray().Where(item => item.TryGetProperty("type", out var kind) && kind.GetString() == type)];

    private static string Name(JsonElement item) => item.GetProperty("name").GetString()!;

    private static JsonElement Serialize(CreateResponseOptions options)
        => JsonElement.Parse(ModelReaderWriter.Write(options, ModelReaderWriterOptions.Json, OpenAIContext.Default).ToMemory().Span);

    private static string Completed(string output = Message)
        => Event("""{"type":"response.completed","sequence_number":3,"response":{"id":"resp_1","object":"response","created_at":1744060801,"model":"gpt-5.4","status":"completed","output":[""" + output + "]}}");

    private static string ItemEvent(string phase, string item)
        => Event("{\"type\":\"response.output_item." + phase + "\",\"sequence_number\":1,\"output_index\":0,\"item\":" + item + "}");

    private static string Event(string json) => $"event: {JsonElement.Parse(json).GetProperty("type").GetString()}\ndata: {json}\n\n";

    private sealed class RecordingHandler(params string[] streams) : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(JsonElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(streams[Bodies.Count - 1], Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class RejectedSocket : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;
        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }
        public JsonElement Request { get; private set; }

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options, CreateResponseOptions? reconnectOptions = null, CancellationToken cancellationToken = default)
        {
            Request = Serialize(options);
            throw new HttpRequestException("Upgrade rejected", null, HttpStatusCode.UpgradeRequired);
        }

        public void Dispose() { }
    }
}
