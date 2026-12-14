using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using Microsoft.Extensions.AI;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ChatClientTurnExecutorTests
{
    [TestMethod]
    public async Task ExecuteTurnAsync_MapsStreamingResponseToLocalAssistantMessage()
    {
        var client = new RecordingChatClient
        {
            Updates =
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("plan carefully")])
                {
                    MessageId = "message-1",
                    ResponseId = "response-1",
                    ConversationId = "conversation-1",
                    ModelId = "claude-test",
                },
                new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Done.")])
                {
                    MessageId = "message-1",
                    ResponseId = "response-1",
                    ConversationId = "conversation-1",
                    ModelId = "claude-test",
                },
                new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("tool-1", "read_file", new Dictionary<string, object?> { ["path"] = "readme.md" })])
                {
                    MessageId = "message-1",
                    ResponseId = "response-1",
                    ConversationId = "conversation-1",
                    ModelId = "claude-test",
                },
                new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails
                {
                    InputTokenCount = 12,
                    OutputTokenCount = 8,
                    CachedInputTokenCount = 3,
                    ReasoningTokenCount = 2,
                    TotalTokenCount = 20,
                })])
                {
                    MessageId = "message-1",
                    ResponseId = "response-1",
                    ConversationId = "conversation-1",
                    ModelId = "claude-test",
                },
            ],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var deltas = new List<AgentTurnDelta>();

        var response = await executor.ExecuteTurnAsync(
                CreateTurnRequest(),
                (delta, _) =>
                {
                    deltas.Add(delta);
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.AreEqual("conversation-1", response.ProviderSessionId);
        Assert.AreEqual("Done.", Assert.IsInstanceOfType<AgentMessagePart.Text>(response.AssistantMessage.Parts[1]).Value);
        var reasoning = Assert.IsInstanceOfType<AgentMessagePart.Reasoning>(response.AssistantMessage.Parts[0]);
        Assert.AreEqual("plan carefully", reasoning.Value);
        var toolCall = Assert.IsInstanceOfType<AgentMessagePart.ToolCall>(response.AssistantMessage.Parts[2]);
        Assert.AreEqual("tool-1", toolCall.CallId);
        Assert.AreEqual("read_file", toolCall.Name);
        Assert.AreEqual(2, deltas.Count);
        Assert.AreEqual(AgentContentKind.Reasoning, deltas[0].Kind);
        Assert.AreEqual("plan carefully", deltas[0].Text);
        Assert.AreEqual(AgentContentKind.Assistant, deltas[1].Kind);
        Assert.AreEqual("Done.", deltas[1].Text);
        CollectionAssert.AreEqual(
            new string?[] { "message-1", "message-1", null },
            response.AssistantPartContentIds?.ToArray());
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(12L, response.Usage.LastOperation?.InputTokens);
        Assert.AreEqual(8L, response.Usage.LastOperation?.OutputTokens);
        Assert.AreEqual(20L, response.Usage.CurrentTokens);
        Assert.AreEqual(200000L, response.Usage.TokenLimit);
        Assert.AreEqual(AgentUsageScope.CurrentWindow, response.Usage.Scope);
        Assert.AreEqual(AgentUsageSource.ProviderUsage, response.Usage.Source);
        Assert.IsNull(response.Usage.PromptCacheExpiresAt, "A provider that names no cache lifetime gives no expiry, even when it read the cache.");
        Assert.IsNotNull(response.ProviderState);
        Assert.AreEqual("response-1", response.ProviderState.Value.GetProperty("responseId").GetString());
        Assert.AreEqual("conversation-1", response.ProviderState.Value.GetProperty("conversationId").GetString());
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_MapsConversationAndOptionsIntoChatClientRequest()
    {
        var client = new RecordingChatClient
        {
            Updates =
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])
                {
                    MessageId = "message-2",
                    ResponseId = "response-2",
                },
            ],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var request = CreateTurnRequest(
            conversation:
            [
                new AgentConversationMessage(
                    AgentConversationRole.System,
                    [new AgentMessagePart.Text("compacted summary")]),
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("inspect the file")]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [new AgentMessagePart.ToolResult(
                        "tool-1",
                        new AgentToolResult(true, [new AgentToolResultItem.Text("file contents")]))]),
            ]);

        _ = await executor.ExecuteTurnAsync(
                request,
                static (_, _) => ValueTask.CompletedTask,
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(client.LastMessages);
        Assert.AreEqual(3, client.LastMessages.Count);
        Assert.AreEqual(ChatRole.System, client.LastMessages[0].Role);
        Assert.AreEqual("compacted summary", client.LastMessages[0].Text);
        Assert.AreEqual(ChatRole.User, client.LastMessages[1].Role);
        Assert.AreEqual("inspect the file", client.LastMessages[1].Text);
        Assert.AreEqual(ChatRole.Tool, client.LastMessages[2].Role);
        var functionResult = Assert.IsInstanceOfType<FunctionResultContent>(client.LastMessages[2].Contents.Single());
        Assert.AreEqual("tool-1", functionResult.CallId);
        Assert.AreEqual("file contents", functionResult.Result);
        Assert.IsNotNull(client.LastOptions);
        Assert.AreEqual("claude-test", client.LastOptions.ModelId);
        Assert.AreEqual(ChatToolMode.Auto, client.LastOptions.ToolMode);
        Assert.AreEqual(1, client.LastOptions.Tools?.Count);
        StringAssert.Contains(client.LastOptions.Instructions, "System instructions");
        StringAssert.Contains(client.LastOptions.Instructions, "<developer_instructions>");
        Assert.IsNotNull(client.LastOptions.Reasoning);
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_DeclaresAFreeformTool_WithItsSchema_AndReplaysARawTextCall_AsAnOrdinaryCall()
    {
        const string patch = "*** Begin Patch\n*** Add File: a.txt\n+say \"hi\"\n*** End Patch\n";
        var client = new RecordingChatClient { Updates = [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])] };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var request = CreateTurnRequest(
            conversation:
            [
                new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("edit")]),
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("call-1", "apply_patch", AgentToolFreeformInput.CreateArguments("input", patch)) { Freeform = true }]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("applied")]))]),
            ]) with
        {
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "apply_patch",
                        "Edit files.",
                        JsonDocument.Parse("""{"type":"object","properties":{"input":{"type":"string"}},"required":["input"]}""").RootElement.Clone())
                    {
                        FreeformInput = new AgentToolFreeformInput("input", AgentToolFreeformSyntax.Lark, "start: /.+/") { Description = "Send the patch, not JSON." },
                    },
                    (_, _) => Task.FromResult(new AgentToolResult(true, []))),
            ],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(false);

        // The Anthropic Messages API has no raw-text input: the tool is a function with its JSON schema.
        var declared = Assert.IsInstanceOfType<AIFunctionDeclaration>(client.LastOptions!.Tools!.Single());
        Assert.AreEqual("Edit files.", declared.Description);
        Assert.IsTrue(declared.JsonSchema.GetProperty("properties").TryGetProperty("input", out _));
        var call = client.LastMessages!.SelectMany(static message => message.Contents).OfType<FunctionCallContent>().Single();
        Assert.AreEqual("call-1", call.CallId);
        Assert.AreEqual(patch, call.Arguments!["input"]?.ToString());
    }

    // The way of the skills a prompt names as `/name` to Anthropic, Gemini, Mistral and xAI: the session turns the notes of
    // the host into text parts of the user message, and the chat client receives each of them before the typed text.
    [TestMethod]
    public async Task SendAsync_SkillNotesOfAPrompt_ReachTheChatClient_BeforeTheTypedText()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = "anthropic-messages",
            ProviderKey = "anthropic",
            DisplayName = "Anthropic",
            TransportKind = AgentTransportKind.AnthropicMessages,
        };
        var summary = new AgentSessionSummary
        {
            SessionId = "session-skills",
            ProviderId = ModelProviderIds.AnthropicMessages,
            ProtocolFamily = "anthropic-messages",
            ProviderKey = "anthropic",
            ModelId = "claude-test",
            WorkingDirectory = temp.Path,
            CreatedAt = DateTimeOffset.Parse("2026-11-19T10:00:00+00:00"),
            UpdatedAt = DateTimeOffset.Parse("2026-11-19T10:00:00+00:00"),
        };
        var state = new AgentSessionState { SessionId = "session-skills", ProtocolFamily = "anthropic-messages", ProviderKey = "anthropic", UpdatedAt = summary.UpdatedAt };
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var client = new RecordingChatClient
        {
            Updates = [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("grill-me, tdd")]) { MessageId = "message-skills", ResponseId = "response-skills" }],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        const string typed = "/grill-me the plan, then /tdd";
        const string grilling = "The user activated the CodeAlta skill 'grill-me'.\n\n<skill_content name=\"grill-me\">\nAsk questions.\n</skill_content>";
        const string tdd = "The user activated the CodeAlta skill 'tdd'.\n\n<skill_content name=\"tdd\">\nWrite the test first.\n</skill_content>";
        await using var session = new AgentSession(ModelProviderIds.AnthropicMessages, provider, summary, state, [], store, executor,
            new AgentSessionCreateOptions
            {
                ProviderKey = "anthropic",
                Model = "claude-test",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput(
            [
                new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, grilling),
                new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, tdd),
                new AgentInputItem.Text(typed),
            ]),
        }).ConfigureAwait(false);

        Assert.IsNotNull(client.LastMessages);
        var user = client.LastMessages.Last(static message => message.Role == ChatRole.User);
        CollectionAssert.AreEqual(new[] { grilling, tdd, typed }, user.Contents.Select(static content => Assert.IsInstanceOfType<TextContent>(content).Text).ToArray(),
            "each skill is a text block of the user message, in the order of the prompt, before what was typed");
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_MapsInlineImageDataWithMediaTypeIntoChatClientRequest()
    {
        var imageBytes = new byte[] { 1, 2, 3 };
        var client = new RecordingChatClient
        {
            Updates =
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])
                {
                    MessageId = "message-3",
                    ResponseId = "response-3",
                },
            ],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var request = CreateTurnRequest(
            conversation:
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [
                        new AgentMessagePart.Text("inspect the image"),
                        new AgentMessagePart.Data(Convert.ToBase64String(imageBytes), " image/png ", "image.png"),
                    ]),
            ]);

        _ = await executor.ExecuteTurnAsync(
                request,
                static (_, _) => ValueTask.CompletedTask,
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(client.LastMessages);
        Assert.AreEqual(ChatRole.User, client.LastMessages[0].Role);
        Assert.AreEqual(2, client.LastMessages[0].Contents.Count);
        var dataContent = Assert.IsInstanceOfType<DataContent>(client.LastMessages[0].Contents[1]);
        Assert.AreEqual("image/png", dataContent.MediaType);
        Assert.AreEqual("image.png", dataContent.Name);
        CollectionAssert.AreEqual(imageBytes, dataContent.Data.ToArray());
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_InfersBlankInlineImageMediaTypeFromName()
    {
        var imageBytes = new byte[] { 4, 5, 6 };
        var client = new RecordingChatClient
        {
            Updates =
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])
                {
                    MessageId = "message-4",
                    ResponseId = "response-4",
                },
            ],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var request = CreateTurnRequest(
            conversation:
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Data(Convert.ToBase64String(imageBytes), " ", "photo.jpeg")]),
            ]);

        _ = await executor.ExecuteTurnAsync(
                request,
                static (_, _) => ValueTask.CompletedTask,
                CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(client.LastMessages);
        var dataContent = Assert.IsInstanceOfType<DataContent>(client.LastMessages[0].Contents.Single());
        Assert.AreEqual("image/jpeg", dataContent.MediaType);
        CollectionAssert.AreEqual(imageBytes, dataContent.Data.ToArray());
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_AttachesAToolResultImageToAUserMessage()
    {
        var client = new RecordingChatClient
        {
            Updates = [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Seen.")]) { MessageId = "message-1" }],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));
        var imageBytes = new byte[] { 1, 2, 3 };
        var request = CreateTurnRequest(
        [
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Look at the screenshot.")]),
            new AgentConversationMessage(
                AgentConversationRole.Assistant,
                [new AgentMessagePart.ToolCall("call-view", "view_image", JsonDocument.Parse("""{"path":"shot.png"}""").RootElement.Clone())]),
            new AgentConversationMessage(
                AgentConversationRole.Tool,
                [
                    new AgentMessagePart.ToolResult("call-view", new AgentToolResult(true,
                    [
                        new AgentToolResultItem.Text("Viewed image shot.png."),
                        new AgentToolResultItem.Image(Convert.ToBase64String(imageBytes), "image/png", "shot.png"),
                    ])),
                ]),
        ]);

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(false);

        Assert.IsNotNull(client.LastMessages);
        Assert.AreEqual(4, client.LastMessages.Count);
        Assert.AreEqual(ChatRole.Tool, client.LastMessages[2].Role);
        var result = Assert.IsInstanceOfType<FunctionResultContent>(client.LastMessages[2].Contents.Single());
        var resultParts = Assert.IsInstanceOfType<List<AIContent>>(result.Result);
        Assert.IsTrue(resultParts.All(static part => part is TextContent), "The tool result is text.");
        StringAssert.Contains(((TextContent)resultParts[1]).Text, "The image is attached to the message that follows the tool results.");
        Assert.AreEqual(ChatRole.User, client.LastMessages[3].Role);
        var attached = Assert.IsInstanceOfType<DataContent>(client.LastMessages[3].Contents.Single(static content => content is DataContent));
        Assert.AreEqual("image/png", attached.MediaType);
        CollectionAssert.AreEqual(imageBytes, attached.Data.ToArray());
    }

    [TestMethod]
    public async Task Persistent_DoesNotDisableThinkingOnGenericChatClients()
    {
        var client = new RecordingChatClient
        {
            Updates = [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")]) { MessageId = "message-1" }],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));

        _ = await executor.ExecuteTurnAsync(CreateTurnRequest() with { ReasoningEffort = AgentReasoningEffort.Persistent },
            static (_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(false);

        Assert.IsNotNull(client.LastOptions);
        Assert.IsNull(client.LastOptions.Reasoning);
    }

    [TestMethod]
    public void Persistent_RequiresAnExplicitOfferAndFallsBackToTheModelDefault()
    {
        var model = new AgentModelInfo("other", DefaultReasoningEffort: AgentReasoningEffort.Low,
            SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High]);
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveReasoningEffort(model, AgentReasoningEffort.Persistent));
        Assert.AreEqual(AgentReasoningEffort.High, AgentModelDefaults.ResolveReasoningEffort(model, null));
        Assert.IsNull(AgentModelDefaults.ResolveReasoningEffort(new AgentModelInfo("unknown"), AgentReasoningEffort.Persistent));
        Assert.IsNull(AgentModelDefaults.ResolveReasoningEffort(null, AgentReasoningEffort.Persistent));
        var persistentFirst = new AgentModelInfo("astra", SupportedReasoningEfforts: [AgentReasoningEffort.Persistent, AgentReasoningEffort.Low]);
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveReasoningEffort(persistentFirst, null));
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveReasoningEffort(persistentFirst, AgentReasoningEffort.Medium));
        Assert.IsNull(AgentModelDefaults.ResolveReasoningEffort(new AgentModelInfo("only-p", SupportedReasoningEfforts: [AgentReasoningEffort.Persistent]), null));
    }

    [TestMethod]
    public void Persistent_IsNotAnApproximationOfAnOrdinaryEffort()
    {
        var model = new AgentModelInfo("astra", SupportedReasoningEfforts: [AgentReasoningEffort.Persistent, AgentReasoningEffort.High]);
        Assert.AreEqual(AgentReasoningEffort.High, AgentModelDefaults.ResolveClosestReasoningEffort(model, AgentReasoningEffort.Medium));
        Assert.AreEqual(AgentReasoningEffort.Persistent, AgentModelDefaults.ResolveClosestReasoningEffort(model, AgentReasoningEffort.Persistent));
        Assert.IsNull(AgentModelDefaults.ResolveClosestReasoningEffort(null, AgentReasoningEffort.Persistent));
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_TheMaxEffort_IsSentAsTheHighestEffort_ToAModelWithoutEffortMetadata()
    {
        var client = new RecordingChatClient
        {
            Updates = [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")]) { MessageId = "message-1" }],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest() with { ReasoningEffort = AgentReasoningEffort.Max },
            static (_, _) => ValueTask.CompletedTask,
            CancellationToken.None).ConfigureAwait(false);

        // Not a null effort, which a client reads as no thinking at all.
        Assert.AreEqual(ReasoningEffort.ExtraHigh, client.LastOptions?.Reasoning?.Effort);
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_AResponseStoppedByTheContentFilter_FailsTheTurn()
    {
        var client = new RecordingChatClient
        {
            Updates =
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Half an ans")]) { MessageId = "message-1" },
                new ChatResponseUpdate(ChatRole.Assistant, []) { MessageId = "message-1", FinishReason = ChatFinishReason.ContentFilter },
            ],
        };
        var executor = new ChatClientTurnExecutor(
            (_, _) => ValueTask.FromResult<IChatClient>(client),
            static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]));

        var failure = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => executor.ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask, CancellationToken.None)).ConfigureAwait(false);

        StringAssert.Contains(failure.Message, "content filter");
        Assert.AreEqual(AgentFailureKind.Other, failure.Failure.Failure?.Kind);
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_AnOutageInTheMiddleOfTheStream_AsksAgainOnce_AndDiscardsTheDraft()
    {
        var client = new FailingOnceChatClient(
            first: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Half an ")]) { MessageId = "message-1" }],
            failure: new IOException("overloaded_error: Overloaded"),
            second: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Whole answer.")]) { MessageId = "message-2" }]);
        var executor = CreateRetryingExecutor(client, AgentFailureKind.Unavailable);
        var deltas = new List<AgentTurnDelta>();
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            (delta, _) => { deltas.Add(delta); return ValueTask.CompletedTask; },
            (update, _) => { updates.Add(update); return ValueTask.CompletedTask; },
            CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(2, client.Calls);
        Assert.AreEqual("Whole answer.", Assert.IsInstanceOfType<AgentMessagePart.Text>(response.AssistantMessage.Parts.Single()).Value);
        var reconnect = updates.Single(static update => update.Kind == AgentSessionUpdateKind.Reconnecting);
        // The text of the first attempt is a draft the session discards.
        Assert.AreEqual(deltas[0].AttemptId, reconnect.Details!.Value.GetProperty("draftAttemptId").GetString());
        Assert.IsTrue(reconnect.Details!.Value.GetProperty("discardDraft").GetBoolean());
        Assert.AreNotEqual(deltas[0].AttemptId, deltas[^1].AttemptId);
    }

    [TestMethod]
    public async Task ExecuteTurnAsync_DoesNotAskAgain_AfterAToolCall_OrForAFailureThatIsNotAnOutage_OrTwice()
    {
        // A tool call was emitted: asking again could run it twice.
        var afterToolCall = new FailingOnceChatClient(
            first: [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "read_file", new Dictionary<string, object?> { ["path"] = "a" })])],
            failure: new IOException("overloaded_error"),
            second: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])]);
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => CreateRetryingExecutor(afterToolCall, AgentFailureKind.Unavailable)
            .ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask, CancellationToken.None)).ConfigureAwait(false);
        Assert.AreEqual(1, afterToolCall.Calls);

        var notAnOutage = new FailingOnceChatClient(
            first: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Half")])],
            failure: new InvalidOperationException("invalid_request_error"),
            second: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("ok")])]);
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => CreateRetryingExecutor(notAnOutage, AgentFailureKind.Other)
            .ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask, CancellationToken.None)).ConfigureAwait(false);
        Assert.AreEqual(1, notAnOutage.Calls);

        var twice = new FailingOnceChatClient(
            first: [new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("Half")])],
            failure: new IOException("overloaded_error"),
            second: null);
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => CreateRetryingExecutor(twice, AgentFailureKind.Unavailable)
            .ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask, CancellationToken.None)).ConfigureAwait(false);
        Assert.AreEqual(2, twice.Calls);
    }

    private static ChatClientTurnExecutor CreateRetryingExecutor(IChatClient client, AgentFailureKind kind)
        => new((_, _) => ValueTask.FromResult(client), static (_, _) => Task.FromResult<IReadOnlyList<AgentModelInfo>>([]),
            classifyFailure: _ => new AgentFailureInfo(kind))
        {
            MidStreamRetryDelay = TimeSpan.Zero,
        };

    // Streams its first updates then fails; streams the second ones on the next request, or fails again when there are none.
    private sealed class FailingOnceChatClient(IReadOnlyList<ChatResponseUpdate> first, Exception failure, IReadOnlyList<ChatResponseUpdate>? second) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            var updates = Calls == 1 || second is null ? first : second;
            foreach (var update in updates)
            {
                yield return update.Clone();
                await Task.Yield();
            }

            if (Calls == 1 || second is null)
            {
                throw failure;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static AgentTurnRequest CreateTurnRequest(IReadOnlyList<AgentConversationMessage>? conversation = null)
        => new()
        {
            Provider = new ModelProviderRuntimeDescriptor
            {
                ProtocolFamily = "anthropic-messages",
                ProviderKey = "anthropic",
                DisplayName = "Anthropic",
                TransportKind = AgentTransportKind.AnthropicMessages,
            },
            ProviderId = ModelProviderIds.AnthropicMessages,
            SessionId = "session-1",
            RunId = new AgentRunId("run-1"),
            ModelId = "claude-test",
            ModelInfo = new AgentModelInfo(
                "claude-test",
                DisplayName: "Claude Test",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["maxInputTokens"] = 200000L,
                }),
            SystemMessage = "System instructions",
            DeveloperInstructions = "Developer instructions",
            ReasoningEffort = AgentReasoningEffort.High,
            Conversation = conversation ??
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("hello")]),
            ],
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "read_file",
                        "Read a file.",
                        JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
                    (_, _) => Task.FromResult(new AgentToolResult(true, []))),
            ],
            State = new AgentSessionState
            {
                SessionId = "session-1",
                ProtocolFamily = "anthropic-messages",
                ProviderKey = "anthropic",
                UpdatedAt = DateTimeOffset.UtcNow,
            },
        };

    private sealed class RecordingChatClient : IChatClient
    {
        public IReadOnlyList<ChatResponseUpdate> Updates { get; init; } = [];

        public List<ChatMessage>? LastMessages { get; private set; }

        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Updates.ToChatResponse());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastMessages = messages.Select(static message => message.Clone()).ToList();
            LastOptions = options?.Clone();

            foreach (var update in Updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return update.Clone();
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
