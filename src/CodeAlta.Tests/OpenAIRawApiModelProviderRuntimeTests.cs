#pragma warning disable OPENAI001

using System.ClientModel;
#pragma warning disable SCME0001
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeAlta.Hosting;
using CodeAlta.Agent;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.OpenAI.Codex;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace CodeAlta.Tests;

[TestClass]
public sealed class OpenAIRawApiModelProviderRuntimeTests
{
    [TestMethod]
    public void OpenAIAudio_OnlyPlatformTransportsOptIn()
    {
        var platform = new OpenAIProviderOptions { ProviderKey = "openai", Profile = new AgentProviderProfile() };
        var subscription = new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            Profile = new AgentProviderProfile { SupportsAudioInput = true },
            CodexSubscription = new OpenAICodexSubscriptionOptions(),
        };
        Assert.IsTrue(OpenAIModelProviderRuntimeFactory.CreateResponsesProviderRuntime(new() { Providers = { platform } }).RuntimeDescriptor.Profile!.SupportsAudioInput);
        Assert.IsTrue(OpenAIModelProviderRuntimeFactory.CreateChatProviderRuntime(new() { Providers = { platform } }).RuntimeDescriptor.Profile!.SupportsAudioInput);
        Assert.IsFalse(OpenAIModelProviderRuntimeFactory.CreateResponsesProviderRuntime(new() { Providers = { subscription } }).RuntimeDescriptor.Profile!.SupportsAudioInput);
    }

    [TestMethod]
    public async Task OpenAIResponsesAudio_UsesOnlyTheCanonicalDataUrl_InJsonWireAndLite()
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("audio", "gpt-test", "OK")]]);
        var request = CreateTurnRequest() with
        {
            Conversation = [new(AgentConversationRole.User, [new AgentMessagePart.Data("+/8=", "audio/x-wav")])],
        };
        await CreateApiKeyExecutor(client).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);

        var options = client.Requests.Single().Options;
        var part = options.InputItems.OfType<MessageResponseItem>().Single().Content.Single();
        foreach (var format in new[] { "J", "W" })
        {
            using var json = JsonDocument.Parse(ModelReaderWriter.Write(part, new ModelReaderWriterOptions(format), OpenAIContext.Default));
            AssertAudio(json.RootElement);
        }

        // Test the structural transformations independently, without sending audio over token sharing.
        CodexResponsesLiteRequestBuilder.Apply(options, null);
        var lite = ModelReaderWriter.Write(options, new ModelReaderWriterOptions("J"), OpenAIContext.Default);
        foreach (var payload in new[] { lite, ChatGptPlanRequestNormalizer.Normalize(lite, isHttp: true) })
        {
            using var json = JsonDocument.Parse(payload);
            AssertAudio(json.RootElement.GetProperty("input").EnumerateArray().Last().GetProperty("content")[0]);
        }

        static void AssertAudio(JsonElement part)
        {
            Assert.AreEqual(2, part.EnumerateObject().Count(), part.GetRawText());
            Assert.AreEqual("input_audio", part.GetProperty("type").GetString());
            Assert.AreEqual("data:audio/wav;base64,+/8=", part.GetProperty("audio_url").GetString());
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesAudio_SubscriptionNeverSendsRecordingsEvenOnDirectCalls()
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("audio", "gpt-test", "OK")]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => client,
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http" },
        });
        var request = CreateCodexTurnRequest() with
        {
            Conversation = [new(AgentConversationRole.User, [new AgentMessagePart.Data("AQID", "audio/wav")])],
        };
        await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);

        var body = client.Requests.Single().SerializedOptions;
        StringAssert.Contains(body, "does not accept audio input");
        Assert.IsFalse(body.Contains("AQID", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesAudio_OmitsOversizedDataBeforeDecoding()
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("audio", "gpt-test", "OK")]]);
        var request = CreateTurnRequest() with
        {
            Conversation = [new(AgentConversationRole.User, [new AgentMessagePart.Data(new string('!', (int)AgentAudioInputs.MaximumInlineDataUrlBytes), "audio/wav")])],
        };
        await CreateApiKeyExecutor(client).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        StringAssert.Contains(client.Requests.Single().SerializedOptions, "50 MiB");
    }

    [TestMethod]
    public async Task OpenAIChatAudio_SendsWavAndMp3AndExplainsUnsupportedFormats()
    {
        var client = new RecordingOpenAIChatClient([OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chat-audio", contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")], model: "gpt-test")]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions { ProviderKey = "openai", ChatClientFactory = _ => client });
        var request = CreateChatTurnRequest() with
        {
            Conversation = [new(AgentConversationRole.User,
            [
                new AgentMessagePart.Data("AQID", "audio/wav"),
                new AgentMessagePart.Data("BAUG", "audio/mpeg"),
                new AgentMessagePart.Data("invalid", "audio/ogg"),
                new AgentMessagePart.Data("invalid", "audio/flac"),
            ])],
        };
        await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);

        var parts = client.Requests.Single().Messages.OfType<UserChatMessage>().Single().Content;
        Assert.AreEqual(ChatInputAudioFormat.Wav, parts[0].InputAudioFormat);
        Assert.AreEqual(ChatInputAudioFormat.Mp3, parts[1].InputAudioFormat);
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, parts[1].InputAudioBytes.ToArray());
        Assert.AreEqual("[Audio attachment omitted: Chat Completions supports only WAV and MP3 audio.]", parts[2].Text);
        Assert.AreEqual(parts[2].Text, parts[3].Text);
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_MapsMaxInferenceEffort()
    {
        Assert.AreEqual(
            new ResponseReasoningEffortLevel("max"),
            OpenAIResponsesTurnExecutor.MapReasoningEffortLevel(AgentReasoningEffort.Max));
    }

    // The skills a prompt names as `/name`: the notes of the host reach the Responses API as input text parts of the user
    // message, each before what was typed.
    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_SkillNotesOfAPrompt_AreInputTextPartsBeforeTheTypedText()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
            [[CreateAssistantResponseUpdate(responseId: "response-skills", modelId: "gpt-test", text: "grill-me, tdd", reasoningText: "", encryptedReasoning: null)]]);
        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("gpt-test", DisplayName: "GPT Test")]),
                },
            },
        });
        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-test",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);
        const string typed = "/grill-me the plan, then /tdd";
        const string grilling = "The user activated the CodeAlta skill 'grill-me'.\n\n<skill_content name=\"grill-me\">\nAsk questions.\n</skill_content>";
        const string tdd = "The user activated the CodeAlta skill 'tdd'.\n\n<skill_content name=\"tdd\">\nWrite the test first.\n</skill_content>";

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput(
            [
                new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, grilling),
                new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, tdd),
                new AgentInputItem.Text(typed),
            ]),
        }).ConfigureAwait(false);

        var user = responsesClient.Requests.Single().InputItems.OfType<MessageResponseItem>().Last(static item => item.Role == MessageRole.User);
        CollectionAssert.AreEqual(new[] { grilling, tdd, typed }, user.Content.Select(static part => part.Text).ToArray(),
            "each skill is an input text part of the user message, in the order of the prompt, before what was typed");
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_UsesLocalReplayAndDoesNotSetPreviousResponseId()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
            [
                [
                    CreateToolCallResponseUpdate(
                        responseId: "response-1",
                        modelId: "gpt-test",
                        callId: "call-1",
                        toolName: "inspect_file",
                        arguments: """{"path":"README.md"}""",
                        summaryText: "Need to inspect a file."),
                ],
                [
                    CreateAssistantResponseUpdate(
                        responseId: "response-2",
                        modelId: "gpt-test",
                        text: "Inspection complete.",
                        reasoningText: "Looked at the file.",
                        encryptedReasoning: "sig-1",
                        inputTokens: 33,
                        outputTokens: 0),
                ],
            ]);

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo(
                            "gpt-test",
                            DisplayName: "GPT Test",
                            SupportedReasoningEfforts: [AgentReasoningEffort.Max],
                            Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["inputTokenLimit"] = 200000L,
                            }),
                    ]),
                },
            },
        });

        var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);
        Assert.AreEqual(1, models.Count);
        Assert.AreEqual("gpt-test", models[0].Id);

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-test",
            WorkingDirectory = temp.Path,
            SystemMessage = "System instructions",
            DeveloperInstructions = "Developer instructions",
            ReasoningEffort = AgentReasoningEffort.Max,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("README contents")]))),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Inspect README")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        StringAssert.StartsWith(responsesClient.Requests[0].Options.Instructions, "System instructions");
        StringAssert.Contains(responsesClient.Requests[0].Options.Instructions, "<developer_instructions>");
        Assert.IsNull(responsesClient.Requests[0].Options.PreviousResponseId);
        Assert.IsNull(responsesClient.Requests[1].Options.PreviousResponseId);
        Assert.IsNotNull(responsesClient.Requests[0].Options.ReasoningOptions);
        Assert.AreEqual(new ResponseReasoningEffortLevel("max"), responsesClient.Requests[0].Options.ReasoningOptions!.ReasoningEffortLevel);
        Assert.AreEqual(ResponseReasoningSummaryVerbosity.Auto, responsesClient.Requests[0].Options.ReasoningOptions.ReasoningSummaryVerbosity);
        Assert.IsTrue(responsesClient.Requests[0].Options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));
        Assert.IsTrue(
            responsesClient.Requests[1].InputItems.OfType<FunctionCallOutputResponseItem>()
                .Any(static item => item.CallId == "call-1" && item.FunctionOutput == "README contents"));

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.ToolOutput && e.Content == "README contents"));
        var completedReasoning = history.OfType<AgentContentCompletedEvent>().Single(static e =>
            e.Kind == AgentContentKind.Reasoning && e.Content == "Looked at the file.");
        Assert.AreEqual(
            "Looked at the file.",
            completedReasoning.Details!.Value.GetProperty("summaryParts")[0].GetString());
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant && e.Content == "Inspection complete."));
        var usageEvent = history.OfType<AgentSessionUpdateEvent>().Last(static e => e.Kind == AgentSessionUpdateKind.UsageUpdated);
        Assert.IsNotNull(usageEvent.Usage);
        // The request carried the whole conversation: its count is the size of the context, below the local estimate.
        Assert.AreEqual(33L, usageEvent.Usage.CurrentTokens);
        Assert.AreEqual(33L, usageEvent.Usage.LastOperation?.InputTokens + usageEvent.Usage.LastOperation?.OutputTokens);
        Assert.AreEqual(200000L, usageEvent.Usage.TokenLimit);
        Assert.AreEqual(4, usageEvent.Usage.MessageCount);

        var metadata = (await CreateSessionStore(temp.Path).ListSessionsAsync().ToArrayAsync().ConfigureAwait(false)).Single();
        var details = Assert.IsInstanceOfType<RawApiSessionMetadataDetails>(metadata.Details);
        Assert.AreEqual("response-2", details.ProviderSessionId);
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_MergesDeveloperInstructionsWhenProfileDisablesDeveloperRole()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = new RecordingOpenAIChatClient(
            [
                OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                    completionId: "chatcmpl-1",
                    contentUpdate: [ChatMessageContentPart.CreateTextPart("OpenAI chat answer.")],
                    model: "gpt-chat-test",
                    usage: OpenAIChatModelFactory.ChatTokenUsage(
                        outputTokenCount: 7,
                        inputTokenCount: 11,
                        totalTokenCount: 18,
                        outputTokenDetails: OpenAIChatModelFactory.ChatOutputTokenUsageDetails(reasoningTokenCount: 2),
                        inputTokenDetails: OpenAIChatModelFactory.ChatInputTokenUsageDetails(cachedTokenCount: 3))),
            ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "compat-provider",
                    IsDefault = true,
                    Profile = new AgentProviderProfile
                    {
                        SupportsDeveloperRole = false,
                        SupportsReasoningEffort = true,
                        SupportsStore = false,
                        StreamsUsage = true,
                    },
                    ChatClientFactory = _ => chatClient,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo(
                            "gpt-chat-test",
                            DisplayName: "GPT Chat Test",
                            Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["contextWindowTokens"] = 128000L,
                            }),
                    ]),
                },
            },
        });

        _ = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-chat-test",
            WorkingDirectory = temp.Path,
            SystemMessage = "System instructions",
            DeveloperInstructions = "Developer instructions",
            ReasoningEffort = AgentReasoningEffort.High,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Hello")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(1, chatClient.Requests.Count);
        Assert.AreEqual(2, chatClient.Requests[0].Messages.Count);
        var systemMessage = Assert.IsInstanceOfType<SystemChatMessage>(chatClient.Requests[0].Messages[0]);
        var systemText = string.Concat(systemMessage.Content.Select(static part => part.Text));
        StringAssert.Contains(systemText, "System instructions");
        StringAssert.Contains(systemText, "Developer instructions");
        Assert.IsFalse(chatClient.Requests[0].Messages.Any(static message => message.GetType().Name.Contains("Developer", StringComparison.Ordinal)));
        Assert.IsNotNull(chatClient.Requests[0].Options);
        Assert.AreEqual(ChatReasoningEffortLevel.High, chatClient.Requests[0].Options!.ReasoningEffortLevel);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant && e.Content == "OpenAI chat answer."));
        var usageEvent = history.OfType<AgentSessionUpdateEvent>().Single(static e => e.Kind == AgentSessionUpdateKind.UsageUpdated);
        Assert.IsNotNull(usageEvent.Usage);
        Assert.AreEqual(18L, usageEvent.Usage.CurrentTokens);
        Assert.AreEqual(18L, usageEvent.Usage.LastOperation?.InputTokens + usageEvent.Usage.LastOperation?.OutputTokens);
        Assert.AreEqual(128000L, usageEvent.Usage.TokenLimit);
        Assert.AreEqual(2, usageEvent.Usage.MessageCount);

        var metadata = (await CreateSessionStore(temp.Path).ListSessionsAsync().ToArrayAsync().ConfigureAwait(false)).Single();
        var details = Assert.IsInstanceOfType<RawApiSessionMetadataDetails>(metadata.Details);
        Assert.AreEqual("chatcmpl-1", details.ProviderSessionId);
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_OmitsReasoningEffortWhenSetToNone()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = new RecordingOpenAIChatClient(
            [
                OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                    completionId: "chatcmpl-1",
                    contentUpdate: [ChatMessageContentPart.CreateTextPart("OpenAI chat answer.")],
                    model: "gpt-chat-test"),
            ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "compat-provider",
                    IsDefault = true,
                    Profile = new AgentProviderProfile
                    {
                        SupportsDeveloperRole = true,
                        SupportsReasoningEffort = true,
                        SupportsStore = false,
                        StreamsUsage = true,
                    },
                    ChatClientFactory = _ => chatClient,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo("gpt-chat-test", DisplayName: "GPT Chat Test"),
                    ]),
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-chat-test",
            WorkingDirectory = temp.Path,
            ReasoningEffort = AgentReasoningEffort.None,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Hello")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(1, chatClient.Requests.Count);
        Assert.IsNotNull(chatClient.Requests[0].Options);
        Assert.IsNull(chatClient.Requests[0].Options!.ReasoningEffortLevel);
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_UsesConfiguredMaxTokenFieldAndOmitsUnsupportedParallelToolCalls()
    {
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-compat",
                contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")],
                model: "qwen-test"),
        ]);
        var profile = new AgentProviderProfile
        {
            SupportsStore = false,
            SupportsParallelToolCalls = false,
            MaxTokensFieldName = "max_tokens",
        };
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "alibaba",
            Profile = profile,
            ChatClientFactory = _ => chatClient,
        };
        var executor = new OpenAIChatTurnExecutor(provider);

        _ = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "openai",
                        ProviderKey = "alibaba",
                        DisplayName = "Alibaba",
                        TransportKind = AgentTransportKind.OpenAIChatCompletions,
                        Profile = profile,
                    },
                    ProviderId = new ModelProviderId("alibaba"),
                    SessionId = "session-1",
                    RunId = new AgentRunId("run-1"),
                    ModelId = "qwen-test",
                    MaxOutputTokens = 1234,
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("Hello")]),
                    ],
                    Tools =
                    [
                        new AgentToolDefinition(
                            new AgentToolSpec(
                                "inspect_file",
                                "Inspect a file.",
                                JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                            static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
                    ],
                    State = new AgentSessionState
                    {
                        SessionId = "session-1",
                        ProtocolFamily = "openai",
                        ProviderKey = "alibaba",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(1, chatClient.Requests.Count);
        var options = chatClient.Requests[0].Options;
        Assert.IsNotNull(options);
        Assert.IsNull(options!.MaxOutputTokenCount);
        Assert.IsNull(options.AllowParallelToolCalls);
        Assert.IsTrue(options.Patch.TryGetValue("$.max_tokens"u8, out int maxTokens));
        Assert.AreEqual(1234, maxTokens);
    }

    // A reasoning the configuration sets in the body (OpenRouter's reasoning.max_tokens) is the one sent: an effort the
    // endpoint lists for the model is not added beside it, which OpenRouter would refuse (#430).
    [TestMethod]
    [DataRow(false, "high")]
    [DataRow(true, null)]
    public async Task OpenAIChatTurnExecutor_LeavesTheReasoningToTheBodyTheConfigurationSets(bool configured, string? expected)
    {
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(completionId: "chatcmpl-reasoning", contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")], model: "opus"),
        ]);
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "openrouter",
            ChatClientFactory = _ => chatClient,
            ExtraBody = configured ? new Dictionary<string, object?> { ["reasoning"] = new Dictionary<string, object?> { ["max_tokens"] = 8192 } } : null,
        };
        var model = new AgentModelInfo("anthropic/claude-opus-4.6", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High],
            Capabilities: new Dictionary<string, object?> { [AgentReasoningEffortCapability.CompleteListKey] = true });

        _ = await new OpenAIChatTurnExecutor(provider).ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "openai", ProviderKey = "openrouter", DisplayName = "OpenRouter", TransportKind = AgentTransportKind.OpenAIChatCompletions,
                    },
                    ProviderId = new ModelProviderId("openrouter"),
                    SessionId = "session-1",
                    RunId = new AgentRunId("run-1"),
                    ModelId = model.Id,
                    ModelInfo = model,
                    ReasoningEffort = AgentReasoningEffort.High,
                    Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Hello")])],
                    Tools = [],
                    State = new AgentSessionState { SessionId = "session-1", ProtocolFamily = "openai", ProviderKey = "openrouter", UpdatedAt = DateTimeOffset.UtcNow },
                },
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        var options = chatClient.Requests.Single().Options!;
        Assert.AreEqual(expected, options.ReasoningEffortLevel?.ToString());
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_EnablesParallelToolCallsByDefaultWhenToolsAreAvailable()
    {
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-tools",
                contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")],
                model: "gpt-test"),
        ]);
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ChatClientFactory = _ => chatClient,
        };
        var executor = new OpenAIChatTurnExecutor(provider);

        _ = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "openai",
                        ProviderKey = "openai",
                        DisplayName = "OpenAI",
                        TransportKind = AgentTransportKind.OpenAIChatCompletions,
                    },
                    ProviderId = new ModelProviderId("openai"),
                    SessionId = "session-1",
                    RunId = new AgentRunId("run-1"),
                    ModelId = "gpt-test",
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("Inspect README")]),
                    ],
                    Tools =
                    [
                        new AgentToolDefinition(
                            new AgentToolSpec(
                                "inspect_file",
                                "Inspect a file.",
                                JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                            static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
                    ],
                    State = new AgentSessionState
                    {
                        SessionId = "session-1",
                        ProtocolFamily = "openai",
                        ProviderKey = "openai",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(1, chatClient.Requests.Count);
        Assert.AreEqual(true, chatClient.Requests[0].Options!.AllowParallelToolCalls);
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_OmitsStrictToolSchemaWhenProfileDisablesStrictTools()
    {
        using var temp = TestTempDirectory.Create();
        var handler = new StaticHttpMessageHandler(CreateChatStreamingResponse("chatcmpl-nonstrict", "OK"));
        var profile = new AgentProviderProfile
        {
            SupportsDeveloperRole = true,
            SupportsStore = false,
            SupportsParallelToolCalls = false,
            SupportsStrictTools = false,
            SupportsReasoningEffort = true,
            StreamsUsage = true,
            MaxTokensFieldName = "max_tokens",
            ReasoningFieldNames = ["reasoning_content"],
        };

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "xiaomi",
                    IsDefault = true,
                    ApiKey = "test-key",
                    BaseUri = new Uri("https://token-plan-ams.xiaomimimo.com/v1"),
                    HttpClient = new HttpClient(handler),
                    Profile = profile,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo("mimo-v2.5-pro", DisplayName: "MiMo Test"),
                    ]),
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "mimo-v2.5-pro",
            WorkingDirectory = temp.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse(
                            """
                            {
                              "type": "object",
                              "properties": {
                                "path": { "type": "string", "minLength": 1 },
                                "recursive": { "type": "boolean" }
                              },
                              "required": ["path"]
                            }
                            """).RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Hello")]),
        }).ConfigureAwait(false);

        var body = handler.RequestBodies.Single();
        using var requestDocument = JsonDocument.Parse(body);
        var inspectTool = requestDocument.RootElement.GetProperty("tools").EnumerateArray()
            .Select(static tool => tool.GetProperty("function"))
            .Single(static function => function.GetProperty("name").GetString() == "inspect_file");
        Assert.IsFalse(inspectTool.TryGetProperty("strict", out _), "Non-strict providers must omit the OpenAI strict tool flag.");
        var parameters = inspectTool.GetProperty("parameters");
        Assert.AreEqual(1, parameters.GetProperty("properties").GetProperty("path").GetProperty("minLength").GetInt32());
        CollectionAssert.AreEqual(
            new[] { "path" },
            parameters.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).ToArray());
        Assert.IsFalse(parameters.TryGetProperty("additionalProperties", out _), "Non-strict providers must keep the original schema instead of strict-normalizing it.");
    }

    // An MCP tool with an allOf (#324) and a simple tool, for the requests of the tool schemas below.
    private static AgentToolDefinition[] CreateToolsOfOneMcpServer()
        =>
        [
            new AgentToolDefinition(
                new AgentToolSpec("mcp__vercel__aggregate_events", "Aggregates events.", JsonDocument.Parse(AgentToolsTests.VercelAggregateEventsSchema).RootElement.Clone()),
                static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
            new AgentToolDefinition(
                new AgentToolSpec(
                    "inspect_file",
                    "Inspect a file.",
                    JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"},"limit":{"type":"integer"}},"required":["path"]}""").RootElement.Clone()),
                static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
        ];

    [TestMethod]
    [DataRow(false, DisplayName = "Default profile")]
    [DataRow(true, DisplayName = "Strict tools allowed")]
    public async Task OpenAIResponsesTurnExecutor_SendsAToolSchemaStrictModeRefusesWithoutStrictMode(bool allowStrictTools)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateAssistantResponseUpdate(responseId: "response-tools", modelId: "gpt-test", text: "Answer.", reasoningText: "Thinking.", encryptedReasoning: null)],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            Profile = allowStrictTools ? new AgentProviderProfile { SupportsStrictTools = true } : null,
        });

        _ = await executor.ExecuteTurnAsync(CreateTurnRequest() with { Tools = CreateToolsOfOneMcpServer() }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var body = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var tools = body.RootElement.GetProperty("tools").EnumerateArray().ToDictionary(static tool => tool.GetProperty("name").GetString()!);
        // The Responses API makes a function strict when the flag is absent.
        var aggregate = tools["mcp__vercel__aggregate_events"];
        Assert.IsFalse(aggregate.GetProperty("strict").GetBoolean());
        using (var original = JsonDocument.Parse(AgentToolsTests.VercelAggregateEventsSchema))
        {
            Assert.AreEqual(JsonSerializer.Serialize(original.RootElement), JsonSerializer.Serialize(aggregate.GetProperty("parameters")));
        }

        var inspect = tools["inspect_file"];
        Assert.AreEqual(allowStrictTools, inspect.GetProperty("strict").GetBoolean());
        var limit = inspect.GetProperty("parameters").GetProperty("properties").GetProperty("limit");
        // Strict mode makes an optional argument nullable; without it, the schema is the tool's own.
        Assert.AreEqual(allowStrictTools ? "[\"integer\",\"null\"]" : "\"integer\"", limit.GetProperty("type").GetRawText());
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Default profile")]
    [DataRow(true, DisplayName = "Strict tools allowed")]
    public async Task OpenAIChatTurnExecutor_SendsAToolSchemaStrictModeRefusesWithoutStrictMode(bool allowStrictTools)
    {
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-tools",
                contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")],
                model: "gpt-test"),
        ]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ChatClientFactory = _ => chatClient,
            Profile = allowStrictTools ? new AgentProviderProfile { SupportsStrictTools = true } : null,
        });

        _ = await executor.ExecuteTurnAsync(CreateChatTurnRequest() with { Tools = CreateToolsOfOneMcpServer() }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var tools = chatClient.Requests.Single().Options!.Tools.ToDictionary(static tool => tool.FunctionName);
        var aggregate = tools["mcp__vercel__aggregate_events"];
        Assert.IsNull(aggregate.FunctionSchemaIsStrict);
        using (var original = JsonDocument.Parse(AgentToolsTests.VercelAggregateEventsSchema))
        using (var sent = JsonDocument.Parse(aggregate.FunctionParameters.ToString()))
        {
            Assert.AreEqual(JsonSerializer.Serialize(original.RootElement), JsonSerializer.Serialize(sent.RootElement));
        }

        var inspect = tools["inspect_file"];
        Assert.AreEqual(allowStrictTools ? true : null, inspect.FunctionSchemaIsStrict);
        using var inspectSchema = JsonDocument.Parse(inspect.FunctionParameters.ToString());
        Assert.AreEqual(
            allowStrictTools ? "[\"integer\",\"null\"]" : "\"integer\"",
            inspectSchema.RootElement.GetProperty("properties").GetProperty("limit").GetProperty("type").GetRawText());
    }

    // OpenRouter reports a failure after the start of the stream inside it, after HTTP 200: the turn fails with the kind
    // of its code instead of ending as an answer cut short, once a throttle or an outage was asked again in vain.
    [TestMethod]
    [DataRow("""data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","error":{"code":429,"message":"Rate limit exceeded upstream."},"choices":[]}""", AgentFailureKind.RateLimited, 6)]
    [DataRow("""data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","error":{"code":402,"message":"Insufficient credits."},"choices":[]}""", AgentFailureKind.QuotaExhausted, 1)]
    [DataRow("""data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","error":{"code":"server_error","message":"Provider returned error"},"choices":[]}""", AgentFailureKind.Unavailable, 6)]
    [DataRow("""data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","error":{"code":502,"message":"Provider returned error"},"choices":[{"index":0,"delta":{"content":""},"finish_reason":"error"}]}""", AgentFailureKind.Unavailable, 6)]
    [DataRow("""data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"insufficient_system_resource"}]}""", AgentFailureKind.Unavailable, 6)]
    public async Task OpenAIChatTurnExecutor_AnErrorInTheStream_EndsTheTurnWithItsKind(string errorChunk, AgentFailureKind expected, int requests)
    {
        var handler = new SequenceHttpMessageHandler(Enumerable.Range(0, 6).Select(_ => (Func<HttpResponseMessage>)(() => CreateSseResponse(
            $$"""
            data: {"id":"gen-1","object":"chat.completion.chunk","created":1744060800,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"Partial"},"finish_reason":null}]}

            {{errorChunk}}

            data: [DONE]

            """))).ToArray());
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openrouter",
            ApiKey = "test-key",
            BaseUri = new Uri("https://openrouter.ai/api/v1/"),
            HttpClient = new HttpClient(handler),
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateChatTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(expected, exception.Failure.Failure?.Kind, exception.Failure.Message);
        Assert.AreEqual(requests, handler.Requests);
    }

    // DeepSeek cut a response after HTTP 200, in the middle of its reasoning: the answer is asked again, and what the
    // first attempt streamed is a draft the session discards.
    [TestMethod]
    public async Task OpenAIChatTurnExecutor_AResponseCutInTheMiddle_IsAskedAgain_AndItsDraftDiscarded()
    {
        var handler = new SequenceHttpMessageHandler(
            () => CreateSseResponse(
                """
                data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"role":"assistant","content":null,"reasoning_content":"Let me think"},"finish_reason":null}]}

                data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"content":"Half an "},"finish_reason":null}]}


                """,
                CreatePrematureResponseEndException()),
            () => CreateSseResponse(
                """
                data: {"id":"c-2","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"role":"assistant","content":null,"reasoning_content":"Thought again"},"finish_reason":null}]}

                data: {"id":"c-2","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"content":"Whole answer."},"finish_reason":"stop"}]}

                data: [DONE]

                """));
        var delays = new List<TimeSpan>();
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "deepseek",
            ApiKey = "test-key",
            BaseUri = new Uri("https://api.deepseek.com/"),
            HttpClient = new HttpClient(handler),
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });
        var deltas = new List<AgentTurnDelta>();
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateChatTurnRequest(),
            (delta, _) => { deltas.Add(delta); return ValueTask.CompletedTask; },
            (update, _) => { updates.Add(update); return ValueTask.CompletedTask; }).ConfigureAwait(false);

        Assert.AreEqual(2, handler.Requests);
        Assert.AreEqual("Whole answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.AreEqual("Thought again", response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single().Value);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1) }, delays);
        var reconnect = updates.Single();
        Assert.AreEqual(AgentSessionUpdateKind.Reconnecting, reconnect.Kind);
        Assert.AreEqual("The response of the provider was cut off: asking again in 1 s... 1/5", reconnect.Message);
        Assert.AreEqual(deltas[0].AttemptId, reconnect.Details!.Value.GetProperty("draftAttemptId").GetString());
        Assert.IsTrue(reconnect.Details!.Value.GetProperty("discardDraft").GetBoolean());
        Assert.AreEqual("deepseek", reconnect.Details!.Value.GetProperty("provider").GetString());
        Assert.AreNotEqual(deltas[0].AttemptId, deltas[^1].AttemptId);
        // The second attempt streams into contents of its own.
        var first = deltas.Where(delta => delta.AttemptId == deltas[0].AttemptId).Select(static delta => delta.ContentId).ToHashSet();
        Assert.IsFalse(deltas.Where(delta => delta.AttemptId == deltas[^1].AttemptId).Any(delta => first.Contains(delta.ContentId)));
    }

    // A tool call that a cut stream left unfinished never ran: tools run once the response is complete. The answer is
    // asked again, and only the tool call of the complete one is kept.
    [TestMethod]
    public async Task OpenAIChatTurnExecutor_AResponseCutInAToolCall_IsAskedAgain()
    {
        var handler = new SequenceHttpMessageHandler(
            () => CreateSseResponse(
                """
                data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"read_file","arguments":"{\"pa"}}]},"finish_reason":null}]}


                """,
                new IOException("Unable to read data from the transport connection: An existing connection was forcibly closed by the remote host.",
                    new SocketException((int)SocketError.ConnectionReset))),
            () => CreateSseResponse(
                """
                data: {"id":"c-2","object":"chat.completion.chunk","created":1744060800,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call-2","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                data: [DONE]

                """));
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ApiKey = "test-key",
            BaseUri = new Uri("https://example.test/v1/"),
            HttpClient = new HttpClient(handler),
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var response = await executor.ExecuteTurnAsync(CreateChatTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, handler.Requests);
        var toolCall = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("call-2", toolCall.CallId);
        Assert.AreEqual("a.txt", toolCall.Arguments.GetProperty("path").GetString());
    }

    // DeepSeek streams its reasoning in small chunks, some of them only a space or a newline. Each one is kept, and the
    // reasoning goes back exactly as the model wrote it: the provider's cache matches the next request only up to the
    // first byte that differs, and the model reads its own reasoning with its line breaks.
    [TestMethod]
    public async Task OpenAIChatTurnExecutor_KeepsReasoningChunksOfWhitespace_AndReplaysTheReasoningExactly()
    {
        static StreamingChatCompletionUpdate Reasoning(string text)
            => DeserializeStreamingChatCompletionUpdate(
                """{"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"reasoning_content":"""
                + JsonSerializer.Serialize(text) + "}}]}");
        var chatClient = RecordingOpenAIChatClient.ForBatches(
        [
            [
                Reasoning("Look"), Reasoning("\n"), Reasoning("at"), Reasoning(" "), Reasoning("the file."),
                DeserializeStreamingChatCompletionUpdate(
                    """{"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.txt\"}"}}]},"finish_reason":"tool_calls"}]}"""),
            ],
            [
                DeserializeStreamingChatCompletionUpdate(
                    """{"id":"c-2","object":"chat.completion.chunk","created":1744060801,"model":"deepseek-flash","choices":[{"index":0,"delta":{"content":"Done."},"finish_reason":"stop"}]}"""),
            ],
        ]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "deepseek",
            ChatClientFactory = _ => chatClient,
        });
        var request = CreateChatTurnRequest();
        request = request with
        {
            Provider = request.Provider with
            {
                Profile = new AgentProviderProfile { ReasoningFieldNames = ["reasoning_content"], ReasoningInputFieldName = "reasoning_content" },
            },
        };
        var reasoningDeltas = new List<string>();

        var first = await executor.ExecuteTurnAsync(
            request,
            (delta, _) =>
            {
                if (delta.Kind == AgentContentKind.Reasoning)
                {
                    reasoningDeltas.Add(delta.Text);
                }

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual("Look\nat the file.", first.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single().Value);
        CollectionAssert.AreEqual(new[] { "Look", "\n", "at", " ", "the file." }, reasoningDeltas);

        _ = await executor.ExecuteTurnAsync(
            request with
            {
                Conversation =
                [
                    .. request.Conversation,
                    first.AssistantMessage,
                    new AgentConversationMessage(
                        AgentConversationRole.Tool,
                        [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("text")]))]),
                ],
            },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var replayed = chatClient.Requests[1].Messages.OfType<AssistantChatMessage>().Single();
        Assert.IsTrue(replayed.Patch.TryGetValue("$.reasoning_content"u8, out string? replayedReasoning));
        Assert.AreEqual("Look\nat the file.", replayedReasoning);
    }

    // A degraded DeepSeek ends a stream cleanly, without an error nor a finish reason, after the reasoning or inside the
    // arguments of a tool call: the answer is asked again, as for a connection cut in the middle.
    [TestMethod]
    [DataRow("""data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"reasoning_content":"Let me look"}}]}""")]
    [DataRow("""data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"read_file","arguments":"{\"pa"}}]}}]}""")]
    [DataRow("")]
    public async Task OpenAIChatTurnExecutor_AStreamThatEndsEarlyWithoutAnError_IsAskedAgain(string cutStream)
    {
        var handler = new SequenceHttpMessageHandler(
            () => CreateSseResponse(cutStream + "\n\n"),
            () => CreateSseResponse(
                """
                data: {"id":"c-2","object":"chat.completion.chunk","created":1744060800,"model":"deepseek-flash","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call-2","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                data: [DONE]

                """));
        var updates = new List<AgentTurnSessionUpdate>();
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "deepseek",
            ApiKey = "test-key",
            BaseUri = new Uri("https://api.deepseek.com/"),
            HttpClient = new HttpClient(handler),
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var response = await executor.ExecuteTurnAsync(
            CreateChatTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) => { updates.Add(update); return ValueTask.CompletedTask; }).ConfigureAwait(false);

        Assert.AreEqual(2, handler.Requests);
        Assert.AreEqual("call-2", response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single().CallId);
        Assert.AreEqual("The response of the provider was incomplete: asking again in 1 s... 1/5", updates.Single().Message);
    }

    [TestMethod]
    [DataRow("openai", false)]
    [DataRow("codex", false)]
    [DataRow("codex", true)]
    [DataRow("compatible", false)]
    public async Task OpenAIResponsesTurnExecutor_ReplaysAssistantPhases_OnMessagesOnly(string endpoint, bool lite)
    {
        var update = DeserializeStreamingResponseUpdate("""
            {"type":"response.completed","sequence_number":1,"response":{
              "id":"resp_phases","object":"response","created_at":1793273560,"model":"gpt-5.5","status":"completed","output":[
                {"type":"message","role":"assistant","phase":"commentary","content":[{"type":"output_text","text":"Checking.","annotations":[]}]},
                {"type":"function_call","call_id":"call-view","name":"view_image","arguments":"{}"},
                {"type":"message","role":"assistant","phase":"partial_answer","content":[{"type":"output_text","text":"One result.","annotations":[]}]},
                {"type":"message","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"Done.","annotations":[]}]}
              ]}}
            """);
        var client = new RecordingOpenAIResponseClient([[update], [CreateTextOnlyAssistantResponseUpdate("resp_next", "gpt-5.5", "OK")]]);
        var provider = CreateFreeformTestProvider(endpoint, client);
        var executor = new OpenAIResponsesTurnExecutor(provider);
        var request = endpoint == "codex" ? CreateCodexTurnRequest() : CreateTurnRequest();
        var model = lite ? "gpt-6.3-astra" : "gpt-5.5";
        request = request with
        {
            ModelId = model,
            ModelInfo = new AgentModelInfo(model, Capabilities: new Dictionary<string, object?> { ["useResponsesLite"] = lite }),
        };
        var first = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        var parts = first.AssistantMessage.Parts;
        CollectionAssert.AreEqual(new[] { "commentary", "partial_answer", "final_answer" },
            parts.OfType<AgentMessagePart.Text>().Select(part => part.Phase).ToArray());
        Assert.AreEqual("Done.", first.Summary);
        var replay = first.AssistantMessage with
        {
            Parts = [.. parts, new AgentMessagePart.Text("More.") { Phase = "final_answer" }, new AgentMessagePart.Text("Legacy.")],
        };
        await executor.ExecuteTurnAsync(request with
        {
            Conversation =
            [
                new(AgentConversationRole.User, [new AgentMessagePart.Text("Hello") { Phase = "commentary" }]),
                replay,
                new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("call-view", new AgentToolResult(true, [new AgentToolResultItem.Text("OK")]))]),
            ],
        }, static (_, _) => ValueTask.CompletedTask);

        AssertResponsePayloads(client.Requests.Last(), endpoint == "codex", AssertReplay);

        void AssertReplay(BinaryData payload)
        {
            using var json = JsonDocument.Parse(payload);
            var input = json.RootElement.GetProperty("input").EnumerateArray().ToArray();
            if (endpoint == "compatible")
            {
                Assert.IsFalse(input.Any(item => item.TryGetProperty("phase", out _)));
                return;
            }

            var items = input.SkipWhile(item => !item.TryGetProperty("role", out var role) || !role.ValueEquals("user")).ToArray();
            Assert.AreEqual(7, items.Length);
            Assert.IsFalse(items[0].TryGetProperty("phase", out _));
            Assert.AreEqual("commentary", items[1].GetProperty("phase").GetString());
            Assert.AreEqual("function_call", items[2].GetProperty("type").GetString());
            Assert.IsFalse(items[2].TryGetProperty("phase", out _));
            Assert.AreEqual("partial_answer", items[3].GetProperty("phase").GetString());
            Assert.AreEqual("final_answer", items[4].GetProperty("phase").GetString());
            Assert.AreEqual(2, items[4].GetProperty("content").GetArrayLength());
            Assert.IsFalse(items[5].TryGetProperty("phase", out _));
            Assert.AreEqual("Legacy.", items[5].GetProperty("content")[0].GetProperty("text").GetString());
            Assert.AreEqual("function_call_output", items[6].GetProperty("type").GetString());
            foreach (var message in items.Where(item => item.TryGetProperty("phase", out _)))
            {
                Assert.AreEqual("assistant", message.GetProperty("role").GetString());
                Assert.AreEqual(1, message.EnumerateObject().Count(field => field.NameEquals("phase")));
                Assert.IsFalse(message.GetProperty("content")[0].TryGetProperty("phase", out _));
            }
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_NormalizesOnlyRecognizedAssistantPhases()
    {
        var update = DeserializeStreamingResponseUpdate("""
            {"type":"response.completed","sequence_number":1,"response":{
              "id":"resp_phases","object":"response","created_at":1793273560,"model":"gpt-test","status":"completed","output":[
                {"type":"message","role":"assistant","phase":"  commentary ","content":[{"type":"output_text","text":"A","annotations":[]}]},
                {"type":"message","role":"assistant","phase":"  ","content":[{"type":"output_text","text":"B","annotations":[]}]},
                {"type":"message","role":"assistant","phase":null,"content":[{"type":"output_text","text":"C","annotations":[]}]},
                {"type":"message","role":"assistant","phase":42,"content":[{"type":"output_text","text":"D","annotations":[]}]},
                {"type":"message","role":"assistant","phase":"unknown","content":[{"type":"output_text","text":"E","annotations":[]}]},
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"F","annotations":[]}]}
              ]}}
            """);
        var response = await CreateApiKeyExecutor(new RecordingOpenAIResponseClient([[update]]))
            .ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask);
        CollectionAssert.AreEqual(new string?[] { "commentary", null, null, null, null, null },
            response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Select(part => part.Phase).ToArray());
        Assert.AreEqual("A", response.Summary);
    }

    // A message of the Responses API whose text comes in several parts keeps the parts of only whitespace between them.
    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_KeepsTheTextPartsOfWhitespace_OfAMessage()
    {
        var response = new ResponseResult
        {
            Id = "response-parts",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-test",
        };
        response.OutputItems.Add(ResponseItem.CreateAssistantMessageItem(
        [
            ResponseContentPart.CreateOutputTextPart("Hello", []),
            ResponseContentPart.CreateOutputTextPart("\n\n", []),
            ResponseContentPart.CreateOutputTextPart("world", []),
        ]));
        var client = new RecordingOpenAIResponseClient([[CreateCompletedUpdate(response)]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => client,
        });

        var result = await executor.ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual("Hello\n\nworld", result.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    // A failure that asking again cannot fix (a request the endpoint refuses) ends the turn at once, and a stream that
    // keeps breaking ends it after five more requests, with the error of the last one.
    [TestMethod]
    public async Task OpenAIChatTurnExecutor_DoesNotAskAgainARefusedRequest_NorMoreThanFiveTimes()
    {
        var refused = new SequenceHttpMessageHandler(
            () => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Invalid request","type":"invalid_request_error"}}""", Encoding.UTF8, "application/json"),
            },
            () => CreateSseResponse("data: [DONE]\n\n"));
        var refusedExecutor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ApiKey = "test-key",
            BaseUri = new Uri("https://example.test/v1/"),
            HttpClient = new HttpClient(refused),
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });
        await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => refusedExecutor.ExecuteTurnAsync(CreateChatTurnRequest(), static (_, _) => ValueTask.CompletedTask)).ConfigureAwait(false);
        Assert.AreEqual(1, refused.Requests);

        var broken = new SequenceHttpMessageHandler(Enumerable.Range(0, 7).Select(_ => (Func<HttpResponseMessage>)(() => CreateSseResponse(
            """
            data: {"id":"c-1","object":"chat.completion.chunk","created":1744060800,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"Half"},"finish_reason":null}]}


            """,
            CreatePrematureResponseEndException()))).ToArray());
        var delays = new List<TimeSpan>();
        var brokenExecutor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ApiKey = "test-key",
            BaseUri = new Uri("https://example.test/v1/"),
            HttpClient = new HttpClient(broken),
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });
        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => brokenExecutor.ExecuteTurnAsync(CreateChatTurnRequest(), static (_, _) => ValueTask.CompletedTask)).ConfigureAwait(false);
        Assert.AreEqual(6, broken.Requests);
        CollectionAssert.AreEqual(new[] { 1, 2, 4, 8, 15 }.Select(static seconds => TimeSpan.FromSeconds(seconds)).ToArray(), delays);
        Assert.AreEqual(AgentFailureKind.Unavailable, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_RejectsEmptyStreamWithTypedProtocolError()
    {
        var chatClient = new RecordingOpenAIChatClient([]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ChatClientFactory = _ => chatClient,
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateChatTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        var protocolException = Assert.IsInstanceOfType<OpenAIChatProtocolException>(exception.InnerException);
        Assert.AreEqual(OpenAIChatProtocolErrorCode.StreamCompletedWithoutAssistantContent, protocolException.ErrorCode);
        // An empty stream is asked again, five times, before the turn fails.
        Assert.AreEqual(6, chatClient.Requests.Count);
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_RejectsMalformedToolArgumentsAndTracesDiagnostic()
    {
        using var temp = TestTempDirectory.Create();
        IReadOnlyList<StreamingChatCompletionUpdate> malformed =
        [
            DeserializeStreamingChatCompletionUpdate(
                """
                {
                  "id": "chatcmpl-bad-tool",
                  "object": "chat.completion.chunk",
                  "created": 1744060800,
                  "model": "gpt-test",
                  "choices": [
                    {
                      "index": 0,
                      "delta": {
                        "tool_calls": [
                          {
                            "index": 0,
                            "id": "call-bad",
                            "type": "function",
                            "function": {
                              "name": "inspect_file",
                              "arguments": "<tool name=\"inspect_file\"><path>README.md</path></tool>"
                            }
                          }
                        ]
                      }
                    }
                  ]
                }
                """),
        ];
        // The stream is asked again, and gives the same malformed arguments each time.
        var chatClient = RecordingOpenAIChatClient.ForBatches(Enumerable.Repeat(malformed, 6).ToArray());
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ChatClientFactory = _ => chatClient,
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
            ProtocolTracing = new OpenAIProtocolTraceOptions
            {
                Enabled = true,
                StateRootPath = temp.Path,
            },
        };
        var executor = new OpenAIChatTurnExecutor(provider);
        var request = CreateChatTurnRequest() with
        {
            SessionId = "session-malformed-tool",
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
            ],
        };

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    request,
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        var protocolException = Assert.IsInstanceOfType<OpenAIChatProtocolException>(exception.InnerException);
        Assert.AreEqual(OpenAIChatProtocolErrorCode.InvalidToolCallArguments, protocolException.ErrorCode);
        var tracePath = new AgentRuntimePathLayout(temp.Path).GetSessionTraceFilePath(request.SessionId);
        var trace = File.ReadAllText(tracePath);
        StringAssert.Contains(trace, "!!! Malformed OpenAI chat tool-call arguments");
        StringAssert.Contains(trace, "call=call-bad");
        StringAssert.Contains(trace, "\\u003Ctool");
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_ProtocolTracing_WritesSessionTrace()
    {
        using var temp = TestTempDirectory.Create();
        var handler = new StaticHttpMessageHandler(CreateChatStreamingResponse("chatcmpl-trace", "Trace answer."));

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ApiKey = "test-key",
                    BaseUri = new Uri("https://api.openai.test/v1"),
                    HttpClient = new HttpClient(handler),
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo("gpt-chat-test", DisplayName: "GPT Chat Test"),
                    ]),
                    ProtocolTracing = new OpenAIProtocolTraceOptions
                    {
                        Enabled = true,
                    },
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-chat-test",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Trace this")]),
        }).ConfigureAwait(false);

        var tracePath = new AgentRuntimePathLayout(temp.Path).GetSessionTraceFilePath(session.SessionId);
        Assert.IsTrue(File.Exists(tracePath));
        var trace = File.ReadAllText(tracePath);
        StringAssert.Contains(trace, "### turn start provider=openai");
        StringAssert.Contains(trace, "<<< body: <streaming raw SSE lines>");
        StringAssert.Contains(trace, "<<< sse: data: {");
        StringAssert.Contains(trace, "Trace answer.");
        StringAssert.Contains(trace, "<<< sse: data: [DONE]");
        Assert.IsFalse(trace.Contains("sdk model JSON", StringComparison.Ordinal));
        StringAssert.Contains(trace, "### turn end provider=openai");
        StringAssert.Contains(trace, "completion=chatcmpl-trace");
    }

    [TestMethod]
    public void RawApiProviderDefaultsCatalog_AppliesXiaomiOpenAIChatCompatibilityProfile()
    {
        var profile = RawApiProviderDefaultsCatalog.ApplyProfileDefaults(
            AgentTransportKind.OpenAIChatCompletions,
            "xiaomi",
            new Uri("https://token-plan-ams.xiaomimimo.com/v1"),
            new AgentProviderProfile
            {
                SupportsDeveloperRole = true,
                SupportsStore = true,
                SupportsReasoningEffort = true,
                SupportsParallelToolCalls = true,
                SupportsStrictTools = true,
                MaxTokensFieldName = "max_completion_tokens",
            });

        Assert.IsFalse(profile.SupportsDeveloperRole);
        Assert.IsFalse(profile.SupportsStore);
        Assert.IsFalse(profile.SupportsReasoningEffort);
        Assert.IsFalse(profile.SupportsParallelToolCalls);
        Assert.IsFalse(profile.SupportsStrictTools);
        Assert.AreEqual("max_tokens", profile.MaxTokensFieldName);
    }

    [TestMethod]
    [DataRow("custom-glm", "https://open.bigmodel.cn/api/paas/v4")]
    [DataRow("zai", "https://api.z.ai/api/coding/paas/v4")]
    [DataRow("custom-glm", "https://api.z.ai/api/paas/v4")]
    public void RawApiProviderDefaultsCatalog_AppliesZaiOpenAIChatCompatibilityProfile(string providerKey, string apiUrl)
    {
        var profile = RawApiProviderDefaultsCatalog.ApplyProfileDefaults(
            AgentTransportKind.OpenAIChatCompletions,
            providerKey,
            new Uri(apiUrl),
            new AgentProviderProfile
            {
                SupportsDeveloperRole = true,
                SupportsStore = true,
                SupportsReasoningEffort = true,
                ReasoningFieldNames = ["reasoning_content", "reasoning"],
            });

        Assert.AreEqual("reasoning_content", profile.ReasoningInputFieldName);
        // GLM-5.3-Flash and GLM-5.3-FlashX reject a developer message with error 1214 "Incorrect role information" (#275).
        Assert.IsFalse(profile.SupportsDeveloperRole);
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_MapsRefusalUpdatesToAssistantContent()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-refusal",
                refusalUpdate: "I can't help with that request.",
                model: "gpt-chat-test"),
        ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ChatClientFactory = _ => chatClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-chat-test",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Refuse this")]),
        }).ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e =>
            e.Kind == AgentContentKind.Assistant &&
            e.Content == "I can't help with that request."));
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_MapsReasoningDeltasFromPatch()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = new RecordingOpenAIChatClient(
        [
            DeserializeStreamingChatCompletionUpdate(
                """
                {
                  "id": "chatcmpl-reasoning",
                  "object": "chat.completion.chunk",
                  "created": 1744060800,
                  "model": "gpt-chat-test",
                  "choices": [
                    {
                      "index": 0,
                      "delta": {
                        "reasoning_content": "Thinking through the repository layout."
                      },
                      "finish_reason": "stop"
                    }
                  ]
                }
                """),
        ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ChatClientFactory = _ => chatClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-chat-test",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Think")]),
        }).ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e =>
            e.Kind == AgentContentKind.Reasoning &&
            e.Content == "Thinking through the repository layout."));
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_ReplaysConfiguredReasoningInputFieldForToolCalls()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = RecordingOpenAIChatClient.ForBatches(
        [
            [
                DeserializeStreamingChatCompletionUpdate(
                    """
                    {
                      "id": "chatcmpl-deepseek-1",
                      "object": "chat.completion.chunk",
                      "created": 1744060800,
                      "model": "deepseek-v4-pro",
                      "choices": [
                        {
                          "index": 0,
                          "delta": {
                            "reasoning_content": "I need to inspect the requested file before answering.",
                            "tool_calls": [
                              {
                                "index": 0,
                                "id": "call-inspect",
                                "type": "function",
                                "function": {
                                  "name": "inspect_file",
                                  "arguments": "{\"path\":\"README.md\"}"
                                }
                              }
                            ]
                          }
                        }
                      ]
                    }
                    """),
            ],
            [
                DeserializeStreamingChatCompletionUpdate(
                    """
                    {
                      "id": "chatcmpl-deepseek-2",
                      "object": "chat.completion.chunk",
                      "created": 1744060801,
                      "model": "deepseek-v4-pro",
                      "choices": [
                        {
                          "index": 0,
                          "delta": {
                            "tool_calls": [
                              {
                                "index": 0,
                                "id": "call-read",
                                "type": "function",
                                "function": {
                                  "name": "inspect_file",
                                  "arguments": "{\"path\":\"src/CodeAlta.csproj\"}"
                                }
                              }
                            ]
                          }
                        }
                      ]
                    }
                    """),
            ],
            [
                DeserializeStreamingChatCompletionUpdate(
                    """
                    {
                      "id": "chatcmpl-deepseek-3",
                      "object": "chat.completion.chunk",
                      "created": 1744060802,
                      "model": "deepseek-v4-pro",
                      "choices": [
                        {
                          "index": 0,
                          "delta": {
                            "content": "Done."
                          }
                        }
                      ]
                    }
                    """),
            ],
        ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "deepseek",
                    IsDefault = true,
                    Profile = new AgentProviderProfile
                    {
                        SupportsDeveloperRole = true,
                        SupportsReasoningEffort = true,
                        SupportsStore = false,
                        StreamsUsage = true,
                        ReasoningFieldNames = ["reasoning_content"],
                        ReasoningInputFieldName = "reasoning_content",
                    },
                    ChatClientFactory = _ => chatClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "deepseek-v4-pro",
            WorkingDirectory = temp.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("README contents")]))),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Inspect README")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(3, chatClient.Requests.Count);
        var replayedAssistant = chatClient.Requests[1].Messages.OfType<AssistantChatMessage>().Single();
        Assert.IsTrue(replayedAssistant.Patch.TryGetValue("$.reasoning_content"u8, out string? replayedReasoning));
        Assert.AreEqual("I need to inspect the requested file before answering.", replayedReasoning);
        Assert.AreEqual(1, replayedAssistant.ToolCalls.Count);
        Assert.IsFalse(
            replayedAssistant.Content.Any(static part =>
                part.Text.Contains("<assistant_reasoning>", StringComparison.Ordinal)));

        var replayedAssistants = chatClient.Requests[2].Messages.OfType<AssistantChatMessage>().ToArray();
        Assert.AreEqual(2, replayedAssistants.Length);
        Assert.IsTrue(replayedAssistants[0].Patch.TryGetValue("$.reasoning_content"u8, out string? priorReasoning));
        Assert.AreEqual("I need to inspect the requested file before answering.", priorReasoning);
        Assert.IsTrue(replayedAssistants[1].Patch.TryGetValue("$.reasoning_content"u8, out string? emptyReasoning));
        Assert.AreEqual(string.Empty, emptyReasoning);
        Assert.AreEqual(1, replayedAssistants[1].ToolCalls.Count);

        foreach (var assistant in replayedAssistants)
        {
            _ = SerializeModel(assistant);
        }
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_ReplaysUnconfiguredReasoningAsPlainTextWithoutTags()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = RecordingOpenAIChatClient.ForBatches(
        [
            [
                DeserializeStreamingChatCompletionUpdate(
                    """
                    {
                      "id": "chatcmpl-glm-1",
                      "object": "chat.completion.chunk",
                      "created": 1744060800,
                      "model": "glm-4.7",
                      "choices": [
                        {
                          "index": 0,
                          "delta": {
                            "reasoning_content": "Prior thinking.",
                            "content": "First answer."
                          }
                        }
                      ]
                    }
                    """),
            ],
            [
                DeserializeStreamingChatCompletionUpdate(
                    """
                    {
                      "id": "chatcmpl-glm-2",
                      "object": "chat.completion.chunk",
                      "created": 1744060801,
                      "model": "glm-4.7",
                      "choices": [
                        {
                          "index": 0,
                          "delta": {
                            "content": "Second answer."
                          }
                        }
                      ]
                    }
                    """),
            ],
        ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "glm",
                    IsDefault = true,
                    Profile = new AgentProviderProfile
                    {
                        SupportsDeveloperRole = true,
                        SupportsReasoningEffort = true,
                        SupportsStore = false,
                        StreamsUsage = true,
                        ReasoningFieldNames = ["reasoning_content"],
                    },
                    ChatClientFactory = _ => chatClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "glm-4.7",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("First")]),
        }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Second")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(2, chatClient.Requests.Count);
        var replayedAssistant = chatClient.Requests[1].Messages.OfType<AssistantChatMessage>().Single();
        Assert.IsFalse(replayedAssistant.Patch.TryGetValue("$.reasoning_content"u8, out string? replayedReasoning));
        Assert.IsNull(replayedReasoning);
        var replayedText = string.Concat(replayedAssistant.Content.Select(static part => part.Text));
        StringAssert.Contains(replayedText, "First answer.");
        StringAssert.Contains(replayedText, "Assistant reasoning:\nPrior thinking.");
        Assert.IsFalse(replayedText.Contains("<assistant_reasoning", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIChatModelProviderRuntime_AppliesExtraBodyAndParsesCumulativeReasoningDetails()
    {
        using var temp = TestTempDirectory.Create();
        var chatClient = new RecordingOpenAIChatClient(
        [
            DeserializeStreamingChatCompletionUpdate(
                """
                {
                  "id": "chatcmpl-minimax-1",
                  "object": "chat.completion.chunk",
                  "created": 1744060800,
                  "model": "MiniMax-M2.7",
                  "choices": [
                    {
                      "index": 0,
                      "delta": {
                        "reasoning_details": [
                          { "text": "Thinking" }
                        ]
                      }
                    }
                  ]
                }
                """),
            DeserializeStreamingChatCompletionUpdate(
                """
                {
                  "id": "chatcmpl-minimax-1",
                  "object": "chat.completion.chunk",
                  "created": 1744060801,
                  "model": "MiniMax-M2.7",
                  "choices": [
                    {
                      "index": 0,
                      "delta": {
                        "reasoning_details": [
                          { "text": "Thinking through the repository layout." }
                        ]
                      }
                    }
                  ]
                }
                """),
            DeserializeStreamingChatCompletionUpdate(
                """
                {
                  "id": "chatcmpl-minimax-1",
                  "object": "chat.completion.chunk",
                  "created": 1744060802,
                  "model": "MiniMax-M2.7",
                  "choices": [
                    {
                      "index": 0,
                      "delta": {
                        "content": "Done."
                      }
                    }
                  ]
                }
                """),
        ]);

        await using var providerRuntime = new OpenAIChatModelProviderRuntime(new OpenAIChatModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "minimax",
                    IsDefault = true,
                    Profile = new AgentProviderProfile
                    {
                        SupportsDeveloperRole = false,
                        SupportsReasoningEffort = true,
                        SupportsStore = false,
                        StreamsUsage = true,
                        ReasoningFieldNames = ["reasoning_details[0].text"],
                    },
                    ExtraBody = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["reasoning_split"] = true,
                    },
                    ChatClientFactory = _ => chatClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "MiniMax-M2.7",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Think")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(1, chatClient.Requests.Count);
        Assert.IsTrue(chatClient.Requests[0].Options!.Patch.TryGetValue("$.reasoning_split"u8, out bool reasoningSplit));
        Assert.IsTrue(reasoningSplit);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e =>
            e.Kind == AgentContentKind.Reasoning &&
            e.Content == "Thinking through the repository layout."));
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e =>
            e.Kind == AgentContentKind.Assistant &&
            e.Content == "Done."));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReconstructsResponseWhenStreamEndsWithoutCompletedPayload()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCreatedResponseUpdate(
                    responseId: "response-recovered",
                    modelId: "gpt-test"),
                CreateOutputItemDoneUpdate(
                    outputIndex: 0,
                    item: ResponseItem.CreateAssistantMessageItem("Recovered answer.", [])),
            ],
        ]);

        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Recovered answer.", text);
        Assert.AreEqual("response-recovered", response.ProviderSessionId);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ToleratesUnknownResponsePropertiesWithoutCodexDebug()
    {
        // Neuralwatt adds "output_text" to the response, which the OpenAI client cannot serialize again (#103).
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCreatedResponseUpdate(
                    responseId: "response-neuralwatt",
                    modelId: "gpt-test"),
                DeserializeStreamingResponseUpdate(
                    """
                    {
                      "type": "response.completed",
                      "sequence_number": 1,
                      "response": {
                        "id": "response-neuralwatt",
                        "object": "response",
                        "created_at": 1744060800,
                        "model": "gpt-test",
                        "status": "completed",
                        "output_text": "Neuralwatt answer.",
                        "output": [
                          {
                            "type": "message",
                            "id": "msg-neuralwatt",
                            "role": "assistant",
                            "status": "completed",
                            "content": [
                              { "type": "output_text", "text": "Neuralwatt answer.", "annotations": [] }
                            ]
                          }
                        ]
                      }
                    }
                    """),
            ],
        ]);

        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "neuralwatt",
            ResponsesClientFactory = _ => responsesClient,
        });

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Neuralwatt answer.", text);
        Assert.AreEqual("response-neuralwatt", response.ProviderSessionId);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RejectsGenericEofAfterToolCall()
    {
        var toolCall = ResponseItem.CreateFunctionCallItem(
            "call-unterminated",
            "inspect_file",
            BinaryData.FromString("""{"path":"README.md"}"""));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCreatedResponseUpdate("response-unterminated-tool", "gpt-test"),
                CreateOutputItemDoneUpdate(0, toolCall),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => executor.ExecuteTurnAsync(
                CreateTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)).ConfigureAwait(false);

        var protocolException = Assert.IsInstanceOfType<OpenAIResponsesProtocolException>(exception.InnerException);
        Assert.AreEqual(OpenAIResponsesProtocolErrorCode.StreamClosedAfterToolCall, protocolException.ErrorCode);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexStopsAtFirstCompletedEventWithoutWaitingForTransportEof()
    {
        var terminal = new ResponseResult
        {
            Id = "response-first-terminal",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        terminal.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Completed promptly.", []));
        var responsesClient = new PendingAfterFirstUpdateResponseClient(CreateCompletedUpdate(terminal));
        var executor = CreateCodexExecutor(responsesClient);

        var executeTask = executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask);
        var response = await executeTask.WithinAsync(TestTime.Seconds(2)).ConfigureAwait(false);

        Assert.AreEqual("Completed promptly.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexFirstTerminalEventWins()
    {
        var completed = new ResponseResult
        {
            Id = "response-completed-first",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        completed.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("First terminal wins.", []));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCompletedUpdate(completed),
                CreateFailedResponseUpdate("response-late-failure", "gpt-5.3-codex", "bio_policy", "Must not be observed."),
            ],
        ]);
        var response = await CreateCodexExecutor(responsesClient).ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual("First terminal wins.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexBioPolicyFailure()
    {
        var responsesClient = new PendingAfterFirstUpdateResponseClient(
            CreateFailedResponseUpdate("response-bio-policy", "gpt-5.3-codex", "bio_policy", "Biological policy rejected the request."));

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => CreateCodexExecutor(responsesClient).ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)).ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
        StringAssert.Contains(exception.Failure.Message, "bio_policy");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexIncompleteFailsImmediatelyWithoutWaitingForTransportEof()
    {
        var incomplete = new ResponseResult
        {
            Id = "response-incomplete-pending",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Incomplete,
        };
        var completed = new ResponseResult
        {
            Id = "response-after-incomplete",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        completed.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Retried after incomplete.", []));
        var responsesClient = new SequentialPendingAfterFirstUpdateResponseClient(
            [CreateIncompleteUpdate(incomplete), CreateCompletedUpdate(completed)]);

        var response = await CreateCodexExecutor(responsesClient).ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .WithinAsync(TestTime.Seconds(2))
            .ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual("Retried after incomplete.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_UsesIndexedDoneItemsAsAuthoritativeTerminalOutput()
    {
        var terminal = new ResponseResult
        {
            Id = "response-merged",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        terminal.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Stale terminal zero.", []));
        terminal.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Terminal-only one.", []));
        terminal.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Terminal-only two.", []));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateOutputItemDoneUpdate(0, ResponseItem.CreateAssistantMessageItem("Older streamed zero.", [])),
                CreateOutputItemDoneUpdate(0, ResponseItem.CreateAssistantMessageItem("Authoritative streamed zero.", [])),
                CreateOutputItemDoneUpdate(1, ResponseItem.CreateAssistantMessageItem("Authoritative streamed one.", [])),
                CreateCompletedUpdate(terminal),
            ],
        ]);

        var response = await CreateCodexExecutor(responsesClient).ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        CollectionAssert.AreEqual(
            new[] { "Authoritative streamed zero.", "Authoritative streamed one.", "Terminal-only two." },
            response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value).ToArray());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexRejectsStreamWithoutCompletedPayload()
    {
        var partialUpdates = new StreamingResponseUpdate[]
        {
            CreateCreatedResponseUpdate(
                responseId: "response-started-without-terminal",
                modelId: "gpt-5.3-codex"),
            CreateOutputItemDoneUpdate(
                outputIndex: 0,
                item: ResponseItem.CreateAssistantMessageItem("Partial answer.", [])),
        };
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            partialUpdates,
            partialUpdates,
            partialUpdates,
            partialUpdates,
            partialUpdates,
            partialUpdates,
            partialUpdates,
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        // The first request and the six retries of a stream cut before its response.
        Assert.AreEqual(7, responsesClient.Requests.Count);
        var translatedException = Assert.IsInstanceOfType<InvalidOperationException>(exception.InnerException);
        var protocolException = Assert.IsInstanceOfType<OpenAIResponsesProtocolException>(translatedException.InnerException);
        Assert.AreEqual(OpenAIResponsesProtocolErrorCode.StreamClosedBeforeTerminalResponse, protocolException.ErrorCode);
    }

    // A model that has nothing more to say ends its turn with its reasoning alone: asked again twice, since some of
    // these answers are slips, the turn then ends as the model ended it.
    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ACodexResponseOfReasoningAlone_EndsTheTurnAfterTwoRetries()
    {
        var responsesClient = new RecordingOpenAIResponseClient([.. Enumerable.Repeat(CreateReasoningOnlyBatch(), 6)]);
        var executor = new OpenAIResponsesTurnExecutor(CreateCodexHttpOptions(responsesClient));
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.HasCount(3, responsesClient.Requests);
        Assert.AreEqual("Still thinking.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single().Value);
        Assert.IsFalse(response.RequiresProviderFollowUp);
        Assert.AreEqual(AgentSessionUpdateKind.Warning, sessionUpdates[^1].Kind);
    }

    // A compaction or a side question needs the text it asks for.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpenAIResponsesTurnExecutor_CodexRejectsAStandaloneOrEmptyResponseWithoutAnswer(bool standalone)
    {
        var batch = standalone ? CreateReasoningOnlyBatch() : [CreateCompletedUpdate(CreateCompletedCodexResponse())];
        var responsesClient = new RecordingOpenAIResponseClient([.. Enumerable.Repeat(batch, 6)]);
        var executor = new OpenAIResponsesTurnExecutor(CreateCodexHttpOptions(responsesClient));

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest() with { IsStandalone = standalone },
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(6, responsesClient.Requests.Count);
        var translatedException = Assert.IsInstanceOfType<InvalidOperationException>(exception.InnerException);
        var protocolException = Assert.IsInstanceOfType<OpenAIResponsesProtocolException>(translatedException.InnerException);
        Assert.AreEqual(OpenAIResponsesProtocolErrorCode.TerminalResponseWithoutAssistantOutput, protocolException.ErrorCode);
    }

    private static IReadOnlyList<StreamingResponseUpdate> CreateReasoningOnlyBatch()
    {
        var response = CreateCompletedCodexResponse();
        response.OutputItems.Add(new ReasoningResponseItem("Still thinking."));
        return [CreateCompletedUpdate(response)];
    }

    private static ResponseResult CreateCompletedCodexResponse()
        => new()
        {
            Id = "response-without-answer",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_NormalizesRotatingCopilotDeltaItemIds()
    {
        var streamMessageItem = ResponseItem.CreateAssistantMessageItem(string.Empty, []);
        streamMessageItem.Id = "msg_stream";
        var streamReasoningItem = new ReasoningResponseItem(string.Empty)
        {
            Id = "rs_stream",
        };
        var messageItem = ResponseItem.CreateAssistantMessageItem("Hello world.", []);
        messageItem.Id = "msg_final";
        var reasoningItem = new ReasoningResponseItem("Thinking done.")
        {
            Id = "rs_final",
        };
        var completedResponse = new ResponseResult
        {
            Id = "response-copilot",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.5",
            Status = ResponseStatus.Completed,
        };
        completedResponse.OutputItems.Add(messageItem);
        completedResponse.OutputItems.Add(reasoningItem);
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateOutputItemAddedUpdate(0, streamMessageItem),
                CreateOutputTextDeltaUpdate("rotating-message-1", "Hello ", outputIndex: 0),
                CreateOutputTextDeltaUpdate("rotating-message-2", "world.", outputIndex: 0),
                CreateOutputItemAddedUpdate(1, streamReasoningItem),
                CreateReasoningSummaryTextDeltaUpdate("rotating-reasoning-1", "Thinking ", summaryIndex: 0),
                CreateReasoningSummaryTextDeltaUpdate("rotating-reasoning-2", "done.", summaryIndex: 1),
                CreateCompletedUpdate(completedResponse),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "copilot",
            ResponsesClientFactory = _ => responsesClient,
        });
        var deltas = new List<AgentTurnDelta>();
        var request = CreateTurnRequest();

        var response = await executor.ExecuteTurnAsync(
            request with
            {
                Provider = request.Provider with
                {
                    ProtocolFamily = "copilot",
                },
            },
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        CollectionAssert.AreEqual(
            new[] { "msg_stream", "msg_stream" },
            deltas.Where(static delta => delta.Kind == AgentContentKind.Assistant).Select(static delta => delta.ContentId).ToArray());
        CollectionAssert.AreEqual(
            new[] { "rs_stream", "rs_stream" },
            deltas.Where(static delta => delta.Kind == AgentContentKind.Reasoning).Select(static delta => delta.ContentId).ToArray());
        CollectionAssert.AreEqual(
            new[] { 0, 1 },
            deltas
                .Where(static delta => delta.Kind == AgentContentKind.Reasoning)
                .Select(static delta => delta.Details!.Value.GetProperty("summaryIndex").GetInt32())
                .ToArray());
        CollectionAssert.AreEqual(
            new[] { "msg_stream", "rs_stream" },
            response.AssistantPartContentIds!.ToArray());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_PreservesCompletedReasoningSummaryParts()
    {
        var completedResponse = new ResponseResult
        {
            Id = "response-summary-parts",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.6-sol",
            Status = ResponseStatus.Completed,
        };
        completedResponse.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Done.", []));
        completedResponse.OutputItems.Add(
            new ReasoningResponseItem(
            [
                ReasoningSummaryPart.CreateTextPart("**Planning**\n\nInspect the repository."),
                ReasoningSummaryPart.CreateTextPart("**Checking tests**\n\n<!-- -->"),
            ]));
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([[CreateCompletedUpdate(completedResponse)]]),
        });

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var reasoning = response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single();
        Assert.AreEqual(
            "**Planning**\n\nInspect the repository.**Checking tests**\n\n<!-- -->",
            reasoning.Value);
        CollectionAssert.AreEqual(
            new[]
            {
                "**Planning**\n\nInspect the repository.",
                "**Checking tests**\n\n<!-- -->",
            },
            reasoning.SummaryParts!.ToArray());
    }

    [TestMethod]
    [DataRow("openai", true, false, true)]
    [DataRow("codex", true, false, true)]
    [DataRow("codex", true, true, false)]
    [DataRow("codex", false, false, false)]
    [DataRow("openai", null, false, false)]
    [DataRow("compatible", true, false, false)]
    [DataRow("azure", true, false, false)]
    public async Task OpenAIResponsesTurnExecutor_OriginalImageDetail_RequiresModelAndEndpointSupport(
        string endpoint, bool? supported, bool lite, bool expected)
    {
        var model = lite ? "gpt-6.3-astra" : supported == false ? "gpt-5.2" : "gpt-5.5";
        var capabilities = new Dictionary<string, object?> { ["useResponsesLite"] = lite };
        if (supported is { } flag) capabilities["supportsImageDetailOriginal"] = JsonSerializer.SerializeToElement(flag);
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("image", model, "OK")]]);
        var provider = CreateFreeformTestProvider(endpoint, client);
        provider.IsAzureOpenAI = endpoint == "azure";
        var executor = new OpenAIResponsesTurnExecutor(provider);
        var conversation = CreateToolImageConversation();
        var result = (AgentMessagePart.ToolResult)conversation[2].Parts.Single();
        var request = endpoint == "codex" ? CreateCodexTurnRequest() : CreateTurnRequest();
        await executor.ExecuteTurnAsync(request with
        {
            ModelId = model,
            ModelInfo = new AgentModelInfo(model, Capabilities: capabilities),
            Provider = request.Provider with { Profile = new AgentProviderProfile { SupportsToolResultImages = true } },
            Tools = [CreateFreeformTestTool()],
            Conversation =
            [
                new(AgentConversationRole.User,
                    [new AgentMessagePart.Data("AQID", "image/png"), new AgentMessagePart.Uri("https://example.test/shot.png", "image/png")]),
                conversation[1], conversation[2],
                new(AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("custom", "apply_text", AgentToolFreeformInput.CreateArguments("input", "test")) { Freeform = true }]),
                new(AgentConversationRole.Tool, [result with { CallId = "custom" }]),
            ],
        }, static (_, _) => ValueTask.CompletedTask);

        var sent = client.Requests.Single();
        AssertResponsePayloads(sent, endpoint == "codex", payload => AssertImages(payload, expected));

        if (expected)
        {
            // A customizer can supply detail even for Lite. All three kinds of input must lose it.
            CodexResponsesLiteRequestBuilder.Apply(sent.Options, null);
            AssertImages(ModelReaderWriter.Write(sent.Options, new ModelReaderWriterOptions("J"), OpenAIContext.Default), false);
        }

        void AssertImages(BinaryData payload, bool original)
        {
            using var json = JsonDocument.Parse(payload);
            var input = json.RootElement.GetProperty("input").EnumerateArray().ToArray();
            var content = input.Single(item => item.TryGetProperty("role", out var role) && role.ValueEquals("user")).GetProperty("content");
            AssertImage(content[0], "data:image/png;base64,AQID");
            AssertImage(content[1], "https://example.test/shot.png");
            var outputs = input.Where(item => item.GetProperty("type").GetString() is "function_call_output" or "custom_tool_call_output").ToArray();
            Assert.AreEqual(2, outputs.Length);
            Assert.AreEqual("function_call_output", outputs[0].GetProperty("type").GetString());
            if (endpoint is "openai" or "codex") Assert.AreEqual("custom_tool_call_output", outputs[1].GetProperty("type").GetString());
            foreach (var output in outputs) AssertImage(output.GetProperty("output")[1], "data:image/png;base64,AQID");

            void AssertImage(JsonElement image, string url)
            {
                Assert.AreEqual(original ? 3 : 2, image.EnumerateObject().Count(), image.GetRawText());
                Assert.AreEqual("input_image", image.GetProperty("type").GetString());
                Assert.AreEqual(url, image.GetProperty("image_url").GetString());
                Assert.AreEqual(original, image.TryGetProperty("detail", out var detail));
                if (original) Assert.AreEqual("original", detail.GetString());
            }
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_SendsInlineImagesWithMediaType()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-image",
                    modelId: "gpt-test",
                    text: "Image received.",
                    reasoningText: string.Empty,
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var imageBytes = new byte[] { 1, 2, 3 };
        var request = CreateTurnRequest() with
        {
            Conversation =
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [
                        new AgentMessagePart.Text("Describe this image."),
                        new AgentMessagePart.Data(Convert.ToBase64String(imageBytes), "image/png", "image.png"),
                    ]),
            ],
        };

        var response = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Image received.", text);
        var message = Assert.IsInstanceOfType<MessageResponseItem>(responsesClient.Requests[0].InputItems.Single());
        var imagePart = message.Content.Single(static part => part.Kind == ResponseContentPartKind.InputImage);
        Assert.AreEqual("data:image/png;base64,AQID", imagePart.InputImageUri);
        Assert.IsNull(imagePart.InputImageDetailLevel);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_SendsAToolResultImageInsideTheFunctionOutput()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-tool-image", "gpt-test", "Seen.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest() with { Conversation = CreateToolImageConversation() },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var inputItems = responsesClient.Requests.Single().InputItems;
        Assert.AreEqual(3, inputItems.Count, "No message is added: the image is part of the function output.");
        var output = Assert.IsInstanceOfType<FunctionCallOutputResponseItem>(inputItems[2]);
        using var json = JsonDocument.Parse(ModelReaderWriter.Write(output).ToMemory());
        Assert.AreEqual("call-view", json.RootElement.GetProperty("call_id").GetString());
        var parts = json.RootElement.GetProperty("output");
        Assert.AreEqual(JsonValueKind.Array, parts.ValueKind);
        Assert.AreEqual(2, parts.GetArrayLength());
        Assert.AreEqual("input_text", parts[0].GetProperty("type").GetString());
        Assert.AreEqual("Viewed image shot.png.", parts[0].GetProperty("text").GetString());
        Assert.AreEqual("input_image", parts[1].GetProperty("type").GetString());
        Assert.AreEqual("data:image/png;base64,AQID", parts[1].GetProperty("image_url").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AttachesAToolResultImageToAUserMessageForAnotherEndpoint()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-tool-image-1", "gpt-test", "Seen.")],
            [CreateTextOnlyAssistantResponseUpdate("response-tool-image-2", "gpt-test", "Seen.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "gateway",
            BaseUri = new Uri("https://gateway.example/v1"),
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with { Conversation = CreateToolImageConversation() };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var inputItems = responsesClient.Requests[0].InputItems;
        Assert.AreEqual(4, inputItems.Count);
        var output = Assert.IsInstanceOfType<FunctionCallOutputResponseItem>(inputItems[2]);
        using (var json = JsonDocument.Parse(ModelReaderWriter.Write(output).ToMemory()))
        {
            var text = json.RootElement.GetProperty("output").GetString();
            StringAssert.Contains(text, "Viewed image shot.png.");
            StringAssert.Contains(text, "[Image: shot.png (image/png)] The image is attached to the message that follows the tool results.");
        }

        var attached = Assert.IsInstanceOfType<MessageResponseItem>(inputItems[3]);
        Assert.AreEqual(MessageRole.User, attached.Role);
        Assert.AreEqual("Images returned by the tool calls above:", attached.Content[0].Text);
        Assert.AreEqual("[Image: shot.png (image/png)] from view_image:", attached.Content[1].Text);
        Assert.AreEqual("data:image/png;base64,AQID", attached.Content.Single(static part => part.Kind == ResponseContentPartKind.InputImage).InputImageUri);

        // The profile of the provider says that its tool results take images.
        _ = await executor.ExecuteTurnAsync(
            request with { Provider = request.Provider with { Profile = new AgentProviderProfile { SupportsToolResultImages = true } } },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(3, responsesClient.Requests[1].InputItems.Count);
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_AttachesAToolResultImageToAUserMessage()
    {
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-tool-image",
                contentUpdate: [ChatMessageContentPart.CreateTextPart("Seen.")],
                model: "gpt-test"),
        ]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ChatClientFactory = _ => chatClient,
        });

        _ = await executor.ExecuteTurnAsync(
            CreateChatTurnRequest() with { Conversation = CreateToolImageConversation() },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var messages = chatClient.Requests.Single().Messages.Where(static message => message is not SystemChatMessage and not DeveloperChatMessage).ToArray();
        Assert.AreEqual(4, messages.Length);
        var tool = Assert.IsInstanceOfType<ToolChatMessage>(messages[2]);
        Assert.AreEqual("call-view", tool.ToolCallId);
        var toolText = string.Concat(tool.Content.Select(static part => part.Text));
        StringAssert.Contains(toolText, "Viewed image shot.png.");
        StringAssert.Contains(toolText, "The image is attached to the message that follows the tool results.");
        Assert.IsFalse(tool.Content.Any(static part => part.Kind == ChatMessageContentPartKind.Image));
        var attached = Assert.IsInstanceOfType<UserChatMessage>(messages[3]);
        Assert.AreEqual("Images returned by the tool calls above:", attached.Content[0].Text);
        var image = attached.Content.Single(static part => part.Kind == ChatMessageContentPartKind.Image);
        Assert.AreEqual("image/png", image.ImageBytesMediaType);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, image.ImageBytes.ToArray());
    }

    private static void AssertResponsePayloads(ResponseRequestRecord request, bool subscription, Action<BinaryData> check)
    {
        var json = BinaryData.FromString(request.SerializedOptions);
        check(json);
        // Only ordinary requests keep typed input items. Lite's one-shot array patch is tested with fresh
        // options for each format in ResponsesRequest_HasMatchingHttpAndWebSocketPayloadProperties.
        if (request.InputItems.Count > 0)
        {
            check(ModelReaderWriter.Write(request.Options, new ModelReaderWriterOptions("W"), OpenAIContext.Default));
        }

        if (subscription)
        {
            check(ChatGptPlanRequestNormalizer.Normalize(json, isHttp: true));
            check(ChatGptPlanRequestNormalizer.Normalize(json, isHttp: false));
        }
    }

    private static AgentConversationMessage[] CreateToolImageConversation()
        =>
        [
            new AgentConversationMessage(
                AgentConversationRole.User,
                [new AgentMessagePart.Text("Look at the screenshot.")]),
            new AgentConversationMessage(
                AgentConversationRole.Assistant,
                [new AgentMessagePart.ToolCall("call-view", "view_image", JsonDocument.Parse("""{"path":"shot.png"}""").RootElement.Clone())]),
            new AgentConversationMessage(
                AgentConversationRole.Tool,
                [
                    new AgentMessagePart.ToolResult("call-view", new AgentToolResult(true,
                    [
                        new AgentToolResultItem.Text("Viewed image shot.png."),
                        new AgentToolResultItem.Image(Convert.ToBase64String(new byte[] { 1, 2, 3 }), "image/png", "shot.png"),
                    ])),
                ]),
        ];

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_UsesStreamedOutputItemsWhenCompletedPayloadOmitsOutput()
    {
        var completedResponse = new ResponseResult
        {
            Id = "response-empty-terminal",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-test",
            Status = ResponseStatus.Completed,
        };
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCreatedResponseUpdate(
                    responseId: "response-empty-terminal",
                    modelId: "gpt-test"),
                CreateOutputItemDoneUpdate(
                    outputIndex: 0,
                    item: ResponseItem.CreateFunctionCallItem(
                        "call-read",
                        "read_file",
                        BinaryData.FromString("""{"path":"readme.md","offset":1,"limit":120}"""))),
                CreateCompletedUpdate(completedResponse),
            ],
        ]);

        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var toolCall = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("call-read", toolCall.CallId);
        Assert.AreEqual("read_file", toolCall.Name);
        Assert.AreEqual("response-empty-terminal", response.ProviderSessionId);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReplaysReasoningMessagesAndToolCallsInOriginalOrder()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-ordered-replay", "gpt-test", "Done.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var provenance = new AgentReasoningProvenance(
            "openai-responses",
            "openai",
            AgentTransportKind.OpenAIResponses,
            "gpt-test");
        var request = CreateTurnRequest() with
        {
            Conversation =
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("Inspect the file.")]),
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [
                        new AgentMessagePart.Reasoning(
                            "Checking the file.",
                            "encrypted-reasoning",
                            provenance,
                            ["Checking the file."]),
                        new AgentMessagePart.Text("I’ll inspect it now."),
                        new AgentMessagePart.ToolCall(
                            "call-read",
                            "inspect_file",
                            JsonDocument.Parse("""{"path":"README.md"}""").RootElement.Clone()),
                    ]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [new AgentMessagePart.ToolResult("call-read", new AgentToolResult(true, [new AgentToolResultItem.Text("contents")]))]),
            ],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var inputItems = responsesClient.Requests.Single().InputItems;
        Assert.IsInstanceOfType<MessageResponseItem>(inputItems[0]);
        var reasoning = Assert.IsInstanceOfType<ReasoningResponseItem>(inputItems[1]);
        Assert.AreEqual("encrypted-reasoning", reasoning.EncryptedContent);
        Assert.IsInstanceOfType<MessageResponseItem>(inputItems[2]);
        Assert.IsInstanceOfType<FunctionCallResponseItem>(inputItems[3]);
        Assert.IsInstanceOfType<FunctionCallOutputResponseItem>(inputItems[4]);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_KeepsTheReasoningTextOfAReasoningItemWithoutSummary_AndReplaysItAsText()
    {
        // llama.cpp, like the open-weight models, sends the reasoning as reasoning_text content, with an empty summary.
        const string reasoningItem = """{"id":"rs_text","summary":[],"type":"reasoning","content":[{"text":"Thinking it through.","type":"reasoning_text"}],"encrypted_content":""}""";
        const string messageItem = """{"type":"message","status":"completed","id":"msg_text","content":[{"type":"output_text","annotations":[],"logprobs":[],"text":"Hi there!"}],"role":"assistant"}""";
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                DeserializeStreamingResponseUpdate("""{"type":"response.output_item.added","output_index":0,"item":{"id":"rs_text","summary":[],"type":"reasoning","content":[],"encrypted_content":"","status":"in_progress"}}"""),
                DeserializeStreamingResponseUpdate("""{"type":"response.reasoning_text.delta","output_index":0,"content_index":0,"delta":"Thinking it through.","item_id":"rs_text"}"""),
                DeserializeStreamingResponseUpdate($$"""{"type":"response.output_item.done","output_index":0,"item":{{reasoningItem}}}"""),
                DeserializeStreamingResponseUpdate("""{"type":"response.output_item.added","output_index":1,"item":{"content":[],"id":"msg_text","role":"assistant","status":"in_progress","type":"message"}}"""),
                DeserializeStreamingResponseUpdate("""{"type":"response.output_text.delta","item_id":"msg_text","output_index":1,"content_index":0,"delta":"Hi there!"}"""),
                DeserializeStreamingResponseUpdate($$"""{"type":"response.output_item.done","output_index":1,"item":{{messageItem}}}"""),
                DeserializeStreamingResponseUpdate($$$"""{"type":"response.completed","response":{"id":"resp_text","object":"response","created_at":1793273560,"status":"completed","model":"gpt-test","output":[{{{reasoningItem}}},{{{messageItem}}}]}}"""),
            ],
            [CreateTextOnlyAssistantResponseUpdate("response-next", "gpt-test", "Done.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var deltas = new List<AgentTurnDelta>();
        var request = CreateTurnRequest();

        var response = await executor.ExecuteTurnAsync(
            request,
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        // The completed reasoning keeps the text and the id it streamed with: it replaces the streamed one and is kept.
        var parts = response.AssistantMessage.Parts.ToList();
        var reasoningIndex = parts.FindIndex(static part => part is AgentMessagePart.Reasoning);
        var reasoning = (AgentMessagePart.Reasoning)parts[reasoningIndex];
        Assert.AreEqual(("Thinking it through.", true), (reasoning.Value, reasoning.RawText));
        Assert.IsNull(reasoning.SummaryParts);
        Assert.AreEqual(
            deltas.Single(static delta => delta.Kind == AgentContentKind.Reasoning).ContentId,
            response.AssistantPartContentIds![reasoningIndex]);
        Assert.AreEqual("rs_text", response.AssistantPartContentIds[reasoningIndex]);

        // The next turn sends it back as it came: as text, which llama.cpp requires, not as a summary.
        _ = await executor.ExecuteTurnAsync(
            request with
            {
                Conversation =
                [
                    .. request.Conversation,
                    response.AssistantMessage,
                    new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("And then?")]),
                ],
            },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var replayed = responsesClient.Requests[1].InputItems.OfType<ReasoningResponseItem>().Single();
        using var json = JsonDocument.Parse(SerializeModel(replayed));
        Assert.AreEqual(0, json.RootElement.GetProperty("summary").GetArrayLength());
        var content = json.RootElement.GetProperty("content").EnumerateArray().Single();
        Assert.AreEqual(("reasoning_text", "Thinking it through."), (content.GetProperty("type").GetString(), content.GetProperty("text").GetString()));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_MapsErrorUpdateToContextOverflowFailure()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateErrorResponseUpdate(
                    code: "invalid_prompt",
                    message: "maximum context length exceeded"),
            ],
        ]);

        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
            () => executor.ExecuteTurnAsync(
                CreateTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)).ConfigureAwait(false);

        Assert.IsTrue(exception.Failure.IsContextOverflow);
        StringAssert.Contains(exception.Message, "maximum context length exceeded");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_MapsUsageIntoCurrentWindowAndLastOperation()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-usage",
                    modelId: "gpt-test",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null,
                    inputTokens: 100,
                    outputTokens: 7,
                    cachedInputTokens: 40,
                    reasoningTokens: 3,
                    totalTokens: 107),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        var request = CreateTurnRequest() with
        {
            ModelInfo = new AgentModelInfo(
                "gpt-test",
                DisplayName: "GPT Test",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["inputTokenLimit"] = 200000L,
                    ["outputTokenLimit"] = 128000L,
                }),
        };

        var response = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(100L, response.Usage.LastOperation?.InputTokens);
        Assert.AreEqual(7L, response.Usage.LastOperation?.OutputTokens);
        Assert.AreEqual(40L, response.Usage.LastOperation?.CachedInputTokens);
        Assert.AreEqual(3L, response.Usage.LastOperation?.ReasoningTokens);
        Assert.AreEqual(107L, response.Usage.CurrentTokens);
        Assert.AreEqual(200000L, response.Usage.TokenLimit);
        Assert.AreEqual(AgentUsageScope.CurrentWindow, response.Usage.Scope);
        Assert.IsNull(response.Usage.PromptCacheExpiresAt, "A provider that names no cache lifetime gives no expiry.");
    }

    // The OpenAI API keeps a cached prefix 30 minutes after the request that wrote or read it (GPT-5.6 and later); the
    // response says no expiry, so the lifetime of the provider counts from the creation of the response.
    [TestMethod]
    [DataRow(4_012, null)]
    [DataRow(0, 4_022)]
    public async Task OpenAIResponsesTurnExecutor_ARequestThatReadOrWroteTheCache_KeepsItForTheLifetimeOfTheProvider(int cached, int? written)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-cache",
                    modelId: "gpt-5.6-terra",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null,
                    inputTokens: 4_100,
                    outputTokens: 7,
                    cachedInputTokens: cached,
                    cacheWriteTokens: written),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            PromptCacheLifetime = OpenAIProviderOptions.OpenAIApiPromptCacheLifetime,
        });

        var response = await executor.ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(response.Usage!.UpdatedAt + TimeSpan.FromMinutes(30), response.Usage.PromptCacheExpiresAt);
        Assert.AreEqual((long?)written, response.Usage.LastOperation?.CacheWriteTokens);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ARequestThatMissedTheCache_GivesNoExpiry()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-no-cache",
                    modelId: "gpt-5.5",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null,
                    inputTokens: 300,
                    outputTokens: 7,
                    cachedInputTokens: 0),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            PromptCacheLifetime = OpenAIProviderOptions.OpenAIApiPromptCacheLifetime,
        });

        var response = await executor.ExecuteTurnAsync(CreateTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.IsNull(response.Usage!.PromptCacheExpiresAt);
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_AppliesConfiguredExtraBody()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-extra-body",
                    modelId: "gpt-test",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "compat-provider",
                    IsDefault = true,
                    ExtraBody = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["custom_flag"] = true,
                    },
                    ResponsesClientFactory = _ => responsesClient,
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-test",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Hello")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.IsTrue(responsesClient.Requests[0].Options.Patch.TryGetValue("$.custom_flag"u8, out bool customFlag));
        Assert.IsTrue(customFlag);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_PassesRequestContextToResponsesClientFactory()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-context",
                    modelId: "gpt-test",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);
        OpenAIResponsesClientFactoryContext? capturedContext = null;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientContextFactory = context =>
            {
                capturedContext = context;
                return responsesClient;
            },
        });

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.IsNotNull(capturedContext);
        Assert.AreEqual("gpt-test", capturedContext!.ModelId);
        Assert.AreEqual("session-1", capturedContext.SessionId);
        Assert.AreEqual(new AgentRunId("run-1"), capturedContext.RunId);
        Assert.AreEqual("openai", capturedContext.Provider.ProviderKey);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReusesCodexTurnStateOnlyWithinSameRun()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-turn-state-1", "gpt-5.3-codex", "First answer.")],
            [CreateTextOnlyAssistantResponseUpdate("response-turn-state-2", "gpt-5.3-codex", "Second answer.")],
            [CreateTextOnlyAssistantResponseUpdate("response-turn-state-3", "gpt-5.3-codex", "Third answer.")],
        ]);
        var contexts = new List<OpenAIResponsesClientFactoryContext>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientContextFactory = context =>
            {
                contexts.Add(context);
                return responsesClient;
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var sameRun = CreateCodexTurnRequest() with
        {
            RunId = new AgentRunId("run-same-turn"),
        };
        var nextRun = CreateCodexTurnRequest() with
        {
            RunId = new AgentRunId("run-next-turn"),
        };

        _ = await executor.ExecuteTurnAsync(sameRun, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        Assert.IsNotNull(contexts[0].TurnState);
        var firstTurnState = contexts[0].TurnState!;
        Assert.IsFalse(firstTurnState.TryGetCapturedState(out _));
        firstTurnState.Capture("sticky-state");

        _ = await executor.ExecuteTurnAsync(sameRun, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, contexts.Count);
        Assert.AreSame(firstTurnState, contexts[1].TurnState);
        Assert.IsTrue(contexts[1].TurnState!.TryGetCapturedState(out var replayedState));
        Assert.AreEqual("sticky-state", replayedState);

        _ = await executor.ExecuteTurnAsync(nextRun, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(3, contexts.Count);
        Assert.AreNotSame(firstTurnState, contexts[2].TurnState);
        Assert.IsFalse(contexts[2].TurnState!.TryGetCapturedState(out _));
        Assert.IsFalse(firstTurnState.TryGetCapturedState(out _));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReusesSameImmutableCodexContextAcrossRetry()
    {
        var successClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-context-retry", "gpt-5.3-codex", "Retried.")],
        ]);
        var contexts = new List<CodexSubscriptionRequestContext?>();
        var factoryCalls = 0;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientContextFactory = context =>
            {
                contexts.Add(context.RequestContext);
                factoryCalls++;
                return factoryCalls == 1
                    ? new ThrowingOpenAIResponseClient(WithZeroRetryAfter(new HttpRequestException("retry")))
                    : successClient;
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        _ = await executor.ExecuteTurnAsync(CreateCodexTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, contexts.Count);
        Assert.IsNotNull(contexts[0]);
        Assert.AreSame(contexts[0], contexts[1]);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReusesSocketButPassesPerRunRequestContext()
    {
        var webSocketSession = new ContextRecordingOpenAIResponsesWebSocketSession(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-context-ws-1", "gpt-5.3-codex", "First.")],
            [CreateTextOnlyAssistantResponseUpdate("response-context-ws-2", "gpt-5.3-codex", "Second.")],
        ]);
        var factoryCalls = 0;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ =>
            {
                factoryCalls++;
                return ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession);
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });

        _ = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest() with { RunId = new AgentRunId("run-websocket-one") },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        _ = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest() with { RunId = new AgentRunId("run-websocket-two") },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(1, factoryCalls);
        Assert.AreEqual(2, webSocketSession.Contexts.Count);
        Assert.AreEqual("run-websocket-one", webSocketSession.Contexts[0].RunId.Value);
        Assert.AreEqual("run-websocket-two", webSocketSession.Contexts[1].RunId.Value);
        Assert.AreNotSame(webSocketSession.Contexts[0], webSocketSession.Contexts[1]);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_PreservesLegacyResponsesClientFactory()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-legacy",
                    modelId: "gpt-test",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);
        string? capturedModel = null;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = model =>
            {
                capturedModel = model;
                return responsesClient;
            },
        });

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual("gpt-test", capturedModel);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_InvokesRequestCustomizerAfterCommonMapping()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-customizer",
                    modelId: "gpt-test",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesRequestCustomizer = context =>
            {
                Assert.AreEqual("session-1", context.Request.SessionId);
                context.Options.Patch.Set("$.customized"u8, true);
            },
        });

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.IsTrue(responsesClient.Requests[0].Options.Patch.TryGetValue("$.customized"u8, out bool customized));
        Assert.IsTrue(customized);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_SendsTheCacheKeyOfTheSessionAForkComesFrom()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateAssistantResponseUpdate(responseId: "response-fork", modelId: "gpt-5.3-codex", text: "Answer.", reasoningText: "Thinking.", encryptedReasoning: null)],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            StateRootPath = temp.Path,
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http" },
        });
        var request = CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with { ProtocolFamily = "codex", ProviderKey = "codex", DisplayName = "Codex" },
            ModelId = "gpt-5.3-codex",
            PromptCacheKey = "root-session",
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        // The key is the one of the session at the start of the forks; the session stays itself in its metadata.
        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        Assert.AreEqual("root-session", document.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.AreEqual("session-1", document.RootElement.GetProperty("client_metadata").GetProperty("session_id").GetString());
        Assert.AreEqual("session-1", document.RootElement.GetProperty("client_metadata").GetProperty("thread_id").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AppliesCodexSubscriptionRequestDeltas()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-codex",
                    modelId: "gpt-5.3-codex",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: "encrypted-reasoning"),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            StateRootPath = temp.Path,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                IncludeEncryptedReasoning = true,
                SendInstallationId = true,
                TextVerbosity = "low",
            },
        });
        var request = CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with
            {
                ProtocolFamily = "codex",
                ProviderKey = "codex",
                DisplayName = "Codex",
                Profile = new AgentProviderProfile
                {
                    SupportsStore = false,
                    SupportsReasoningEffort = true,
                },
            },
            ModelId = "gpt-5.3-codex",
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
            ],
        };

        _ = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var options = responsesClient.Requests[0].Options;
        Assert.IsFalse(options.StoredOutputEnabled);
        Assert.IsTrue(options.StreamingEnabled);
        Assert.IsTrue(options.ParallelToolCallsEnabled);
        Assert.IsNotNull(options.ToolChoice);
        Assert.IsNull(options.PreviousResponseId);
        Assert.IsTrue(options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));

        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        Assert.IsFalse(document.RootElement.GetProperty("store").GetBoolean());
        Assert.IsTrue(document.RootElement.GetProperty("stream").GetBoolean());
        Assert.AreEqual("session-1", document.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.AreEqual("low", document.RootElement.GetProperty("text").GetProperty("verbosity").GetString());
        var installationId = document.RootElement
            .GetProperty("client_metadata")
            .GetProperty("x-codex-installation-id")
            .GetString();
        Assert.IsTrue(Guid.TryParse(installationId, out _));
        Assert.AreEqual("session-1", document.RootElement.GetProperty("client_metadata").GetProperty("session_id").GetString());
        Assert.AreEqual("session-1", document.RootElement.GetProperty("client_metadata").GetProperty("thread_id").GetString());
        Assert.AreEqual("run-1", document.RootElement.GetProperty("client_metadata").GetProperty("turn_id").GetString());
        Assert.IsTrue(document.RootElement.GetProperty("include").EnumerateArray().Any(
            static item => item.GetString() == "reasoning.encrypted_content"));
    }

    [TestMethod]
    [DataRow("absent")]
    [DataRow("null")]
    [DataRow("false")]
    [DataRow("true")]
    public async Task OpenAIResponsesTurnExecutor_AppliesTrustedCodexModelCapabilitiesToRequest(string legacyParallel)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-capabilities", "gpt-5.6-sol", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                TextVerbosity = "high",
            },
        });
        var capabilities = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = "codex-endpoint",
            ["supportsReasoningSummaries"] = false,
            ["supportVerbosity"] = false,
        };
        if (legacyParallel != "absent")
        {
            capabilities["supportsParallelToolCalls"] = legacyParallel == "null" ? null : bool.Parse(legacyParallel);
        }
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.6-sol",
            ReasoningEffort = AgentReasoningEffort.Low,
            ModelInfo = new AgentModelInfo(
                "gpt-5.6-sol",
                SupportedReasoningEfforts: [AgentReasoningEffort.Low],
                Capabilities: capabilities),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        Assert.IsTrue(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.IsFalse(document.RootElement.TryGetProperty("text", out _));
        Assert.IsTrue(document.RootElement.TryGetProperty("reasoning", out var reasoning));
        Assert.IsFalse(reasoning.TryGetProperty("summary", out _));
    }

    [TestMethod]
    [DataRow(false, null, true)]
    [DataRow(false, "priority", true)]
    [DataRow(false, "priority", false)]
    [DataRow(true, null, true)]
    [DataRow(true, "priority", true)]
    [DataRow(true, "priority", false)]
    public async Task OpenAIResponsesTurnExecutor_CompactionUsesProviderTierAndParallelPolicy(bool lite, string? tier, bool supported)
    {
        var client = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-compaction-tier", "gpt-5.4", "Summary.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => client,
            CodexSubscription = new OpenAICodexSubscriptionOptions { ResponseTransport = "http", ServiceTier = tier },
        });
        var turn = CreateCodexTurnRequest();
        var summaryExecutor = new AgentTurnExecutorCompactionSummaryExecutor(executor);
        var request = new AgentCompactionSummaryRequest(
            turn.ProviderId, turn.Provider, turn.SessionId, "gpt-5.4",
            new AgentModelInfo("gpt-5.4", Capabilities: new Dictionary<string, object?>
            {
                ["useResponsesLite"] = lite,
                ["serviceTiers"] = supported ? new[] { "priority" } : Array.Empty<string>(),
                ["supportsParallelToolCalls"] = false,
            }),
            turn.WorkingDirectory, turn.State, "Summarize the conversation.", "Conversation to summarize.", 1000);

        var summary = await summaryExecutor.ExecuteAsync(request).ConfigureAwait(false);

        Assert.AreEqual("Summary.", summary.Summary);
        using var payload = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        Assert.AreEqual(tier is not null && supported, payload.RootElement.TryGetProperty("service_tier", out var serviceTier));
        if (tier is not null && supported)
        {
            Assert.AreEqual("priority", serviceTier.GetString());
        }
        Assert.AreEqual(!lite, payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.IsFalse(payload.RootElement.TryGetProperty("max_output_tokens", out _));
    }

    [TestMethod]
    [DataRow(null, null, "default", false)]
    [DataRow(true, "priority", "priority", true)]
    [DataRow(false, "default", "default", false)]
    // A project whose default tier is fast runs a session that chose nothing fast: the response says it.
    [DataRow(null, null, "priority", true)]
    public async Task OpenAIResponsesTurnExecutor_SendsTheFastModeOfTheSession_AndReportsTheTierThatRan(
        bool? fastMode, string? sent, string served, bool reported)
    {
        var responsesClient = new RecordingOpenAIResponseClient([[CreateCompletedUpdateServedBy(served)]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions { ProviderKey = "openai", ResponsesClientFactory = _ => responsesClient });

        var response = await executor.ExecuteTurnAsync(CreateTurnRequest() with { FastMode = fastMode }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(sent is not null, payload.RootElement.TryGetProperty("service_tier", out var tier));
        if (sent is not null)
        {
            Assert.AreEqual(sent, tier.GetString());
        }

        Assert.AreEqual(reported, response.Usage?.LastOperation?.FastMode);
    }

    [TestMethod]
    [DataRow(null, false, "priority")]
    [DataRow(true, false, "priority")]
    [DataRow(false, false, "default")]
    [DataRow(null, true, "priority")]
    [DataRow(true, true, "priority")]
    [DataRow(false, true, "default")]
    public async Task OpenAIResponsesTurnExecutor_TheSessionFastModeOverridesConfiguredExtraBody(
        bool? fastMode, bool modelOverride, string expectedTier)
    {
        var extraBody = new Dictionary<string, object?> { ["service_tier"] = fastMode == true ? "default" : "priority" };
        var responsesClient = new RecordingOpenAIResponseClient([[CreateCompletedUpdateServedBy(expectedTier)]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            ExtraBody = modelOverride ? null : extraBody,
            ModelRequestOverrides = modelOverride
                ? new Dictionary<string, AgentModelRequestOverride> { ["gpt-test"] = new() { ExtraBody = extraBody } }
                : null,
        });

        _ = await executor.ExecuteTurnAsync(CreateTurnRequest() with { FastMode = fastMode }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(expectedTier, payload.RootElement.GetProperty("service_tier").GetString(),
            "A session's explicit speed must win over provider and model defaults, including raw JSON patches.");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpenAIResponsesTurnExecutor_SendsAndReportsNoFastModeForAnotherEndpoint(bool? fastMode)
    {
        var responsesClient = new RecordingOpenAIResponseClient([[CreateCompletedUpdateServedBy("priority")]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "gateway",
            BaseUri = new Uri("https://gateway.example/v1"),
            ResponsesClientFactory = _ => responsesClient,
        });

        var response = await executor.ExecuteTurnAsync(CreateTurnRequest() with { FastMode = fastMode }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.IsFalse(payload.RootElement.TryGetProperty("service_tier", out _));
        Assert.IsNull(response.Usage?.LastOperation?.FastMode, "Only the official OpenAI API reports fast mode from service_tier.");
    }

    [TestMethod]
    [DataRow("gpt-test", false)]
    [DataRow("ft:gpt-4.1:organization:custom:id", null)]
    public async Task ListModels_GivesOnlyBaseModelsOfTheOpenAIResponsesApi_AFastMode(string modelId, bool? expectedFastMode)
    {
        IReadOnlyList<AgentModelInfo> listed = [new(modelId)];
        var responses = CreateTurnRequest().Provider;
        async Task<bool?> FastModeAsync(Uri? baseUri, ModelProviderRuntimeDescriptor descriptor)
            => (await OpenAIProviderSdkFactory.ListModelsAsync(
                new OpenAIProviderOptions { ProviderKey = "openai", BaseUri = baseUri, ModelListAsync = _ => Task.FromResult(listed) },
                descriptor,
                CancellationToken.None).ConfigureAwait(false)).Single().FastMode;

        Assert.AreEqual(expectedFastMode, await FastModeAsync(null, responses).ConfigureAwait(false),
            "OpenAI fast mode does not support fine-tuned models.");
        Assert.IsNull(await FastModeAsync(new Uri("https://gateway.example/v1"), responses).ConfigureAwait(false));
        Assert.IsNull(await FastModeAsync(null, responses with { TransportKind = AgentTransportKind.OpenAIChatCompletions }).ConfigureAwait(false),
            "The Chat Completions requests of CodeAlta send no tier.");
    }

    [TestMethod]
    [DataRow(null, true, true, false)]
    [DataRow("priority", false, false, false)]
    [DataRow("priority", null, true, false)]
    [DataRow(null, null, false, false)]
    public async Task OpenAIResponsesTurnExecutor_CodexSendsTheFastModeOfTheSession_OverTheServiceTierOfTheProvider(
        string? configured, bool? fastMode, bool sendsPriority, bool warns)
    {
        var responsesClient = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("response-codex-fast", "gpt-5.4", "Answer.")]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions { ResponseTransport = "http", ServiceTier = configured },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.4",
            ModelInfo = new AgentModelInfo("gpt-5.4", Capabilities: new Dictionary<string, object?> { ["source"] = "codex-endpoint", ["serviceTiers"] = new[] { "priority" } }),
            FastMode = fastMode,
        };
        var updates = new List<AgentTurnSessionUpdate>();

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask, (update, _) =>
        {
            updates.Add(update);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(sendsPriority, payload.RootElement.TryGetProperty("service_tier", out var tier));
        if (sendsPriority)
        {
            Assert.AreEqual("priority", tier.GetString());
        }

        Assert.AreEqual(warns, updates.Any(static update => update.Kind == AgentSessionUpdateKind.Warning), "A session that turned fast mode off is not warned about it.");
    }

    [TestMethod]
    [DataRow("default")]
    [DataRow("priority")]
    public async Task OpenAIResponsesTurnExecutor_CodexReportsNoSpeed_FromTheTierOfItsResponse(string served)
    {
        // With a ChatGPT sign-in, Codex routes fast mode on its side, and the service_tier of a response is not the tier
        // that ran it: "default" does not mean that fast mode was ignored (openai/codex#14204, #30413).
        var responsesClient = new RecordingOpenAIResponseClient([[CreateCompletedUpdateServedBy(served)]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions { ResponseTransport = "http" },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.4",
            ModelInfo = new AgentModelInfo("gpt-5.4", Capabilities: new Dictionary<string, object?> { ["source"] = "codex-endpoint", ["serviceTiers"] = new[] { "priority" } }),
            FastMode = true,
        };

        var response = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.IsNotNull(response.Usage?.LastOperation);
        Assert.IsNull(response.Usage.LastOperation.FastMode);
    }

    [TestMethod]
    [DataRow(null, true, "priority", "priority")]
    [DataRow(null, false, "priority", null)]
    [DataRow(true, true, "default", "priority")]
    [DataRow(false, true, "priority", null)]
    [DataRow(true, false, "priority", null)]
    public async Task OpenAIResponsesTurnExecutor_CodexSessionFastModeOverridesConfiguredExtraBody(
        bool? fastMode, bool supportsPriority, string configuredTier, string? expectedTier)
    {
        var responsesClient = new RecordingOpenAIResponseClient([[CreateCompletedUpdateServedBy("default")]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ExtraBody = new Dictionary<string, object?> { ["service_tier"] = configuredTier },
            CodexSubscription = new OpenAICodexSubscriptionOptions { ResponseTransport = "http", ServiceTier = "priority" },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelInfo = new AgentModelInfo("gpt-test", Capabilities: new Dictionary<string, object?>
            {
                ["serviceTiers"] = supportsPriority ? new[] { "priority" } : Array.Empty<string>(),
            }),
            FastMode = fastMode,
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(expectedTier is not null, payload.RootElement.TryGetProperty("service_tier", out var tier));
        if (expectedTier is not null) Assert.AreEqual(expectedTier, tier.GetString());
    }

    // A completed response with its usage, served by a tier.
    private static StreamingResponseUpdate CreateCompletedUpdateServedBy(string tier)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {"type":"response.completed","sequence_number":1,"response":{"id":"response-fast","object":"response","created_at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},
              "model":"gpt-test","status":"completed","service_tier":"{{tier}}",
              "output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","logprobs":[],"text":"Answer.","annotations":[]}]}],
              "usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15} } }
            """);

    [TestMethod]
    [DataRow(null, "[\"priority\"]", false, false)]
    [DataRow("default", "[\"priority\"]", false, false)]
    [DataRow("priority", "[\"priority\"]", true, false)]
    [DataRow("fast", "[\"priority\"]", true, false)]
    [DataRow("priority", "[\"default\"]", false, true)]
    [DataRow("priority", null, false, true)]
    [DataRow("priority", "null", false, true)]
    [DataRow("priority", "\"priority\"", false, true)]
    [DataRow("priority", "[null,42,{}]", false, true)]
    public async Task OpenAIResponsesTurnExecutor_OnlyRequestsOptedInAdvertisedPriorityTier(
        string? configured, string? advertisedJson, bool sendsPriority, bool warns)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-tier", "gpt-5.4", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                ResponseTransport = "http",
                ServiceTier = configured,
            },
        });
        var capabilities = new Dictionary<string, object?> { ["source"] = "codex-endpoint" };
        if (advertisedJson is not null)
        {
            using var advertised = JsonDocument.Parse(advertisedJson);
            capabilities["serviceTiers"] = advertised.RootElement.Clone();
        }
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.4",
            ModelInfo = new AgentModelInfo("gpt-5.4", Capabilities: capabilities),
        };
        var updates = new List<AgentTurnSessionUpdate>();

        _ = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        using var payload = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(sendsPriority, payload.RootElement.TryGetProperty("service_tier", out var tier));
        if (sendsPriority)
        {
            Assert.AreEqual("priority", tier.GetString());
        }
        Assert.IsTrue(payload.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.AreEqual(warns ? 1 : 0, updates.Count);
        if (warns)
        {
            Assert.AreEqual(AgentSessionUpdateKind.Warning, updates[0].Kind);
            StringAssert.Contains(updates[0].Message, "does not advertise priority");
            StringAssert.Contains(updates[0].Message, "standard routing");
        }
    }

    [TestMethod]
    [DataRow("gpt-5.6-sol")]
    [DataRow("gpt-5.6-terra")]
    [DataRow("gpt-5.6-luna")]
    public async Task OpenAIResponsesTurnExecutor_UsesResponsesLiteRequestDialect(string modelId)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-lite", modelId, "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesRequestCustomizer = context =>
            {
                var content = ((MessageResponseItem)context.Options.InputItems[0]).Content;
                var image = content
                    .Single(static part => part.Kind == ResponseContentPartKind.InputImage);
                content.Remove(image);
                content.Add(ResponseContentPart.CreateInputImagePart(
                    new Uri(image.InputImageUri!),
                    ResponseImageDetailLevel.High));
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = modelId,
            SystemMessage = "System instructions",
            DeveloperInstructions = "Developer instructions",
            ReasoningEffort = null,
            ModelInfo = new AgentModelInfo(
                modelId,
                DefaultReasoningEffort: AgentReasoningEffort.Medium,
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium],
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["source"] = "codex-endpoint",
                    ["useResponsesLite"] = true,
                    ["supportsReasoningSummaries"] = true,
                    ["supportsParallelToolCalls"] = true,
                }),
            Conversation =
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [
                        new AgentMessagePart.Text("Inspect this image."),
                        new AgentMessagePart.Data("AQID", "image/png", "image.png"),
                    ]),
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [
                        new AgentMessagePart.Reasoning(
                            "Need a tool.",
                            "encrypted",
                            new AgentReasoningProvenance("codex", "codex", AgentTransportKind.OpenAIResponses, modelId)),
                        new AgentMessagePart.ToolCall("call-1", "inspect_file", JsonDocument.Parse("{}").RootElement.Clone()),
                    ]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))]),
            ],
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_file",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone()),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))),
            ],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var root = document.RootElement;
        Assert.IsFalse(root.TryGetProperty("instructions", out _));
        // The local tools go in the input; the hosted web search stays a top-level tool.
        var webSearch = root.GetProperty("tools").EnumerateArray().Single();
        Assert.AreEqual("web_search", webSearch.GetProperty("type").GetString());
        Assert.IsFalse(webSearch.GetProperty("external_web_access").GetBoolean());
        Assert.IsFalse(root.GetProperty("parallel_tool_calls").GetBoolean());
        var reasoning = root.GetProperty("reasoning");
        Assert.IsTrue(reasoning.TryGetProperty("effort", out var effort), root.GetRawText());
        Assert.AreEqual("medium", effort.GetString());
        Assert.AreEqual("auto", reasoning.GetProperty("summary").GetString());
        Assert.AreEqual("all_turns", reasoning.GetProperty("context").GetString());
        Assert.IsFalse(root.TryGetProperty("stream_options", out _));
        var input = root.GetProperty("input").EnumerateArray().ToArray();
        Assert.AreEqual("additional_tools", input[0].GetProperty("type").GetString());
        Assert.AreEqual("developer", input[0].GetProperty("role").GetString());
        Assert.AreEqual("function", input[0].GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.AreEqual("message", input[1].GetProperty("type").GetString());
        Assert.AreEqual("developer", input[1].GetProperty("role").GetString());
        StringAssert.Contains(input[1].GetProperty("content")[0].GetProperty("text").GetString(), "Developer instructions");
        Assert.AreEqual(1, input[0].GetProperty("tools").GetArrayLength());
        CollectionAssert.AreEqual(
            new[] { "message", "reasoning", "function_call", "function_call_output" },
            input.Skip(2).Select(static item => item.GetProperty("type").GetString()).ToArray());
        Assert.IsFalse(input[2].GetProperty("content")[1].TryGetProperty("detail", out _));
        Assert.IsTrue(root.TryGetProperty("client_metadata", out _));
    }

    [TestMethod]
    [DataRow("openai", "gpt-5.4", true)]
    [DataRow("openai", "gpt-6-astra", true)]
    [DataRow("openai", "openai/gpt-5.4", true)]
    [DataRow("openai", "gpt-4.1", false)]
    [DataRow("openai", "o3", false)]
    [DataRow("codex", "gpt-5.3-codex", true)]
    [DataRow("codex", "codex-auto-review", true)]
    [DataRow("codex", "gpt-4.1", false)]
    [DataRow("compatible", "gpt-5.4", false)]
    public async Task OpenAIResponsesTurnExecutor_DeclaresAFreeformTool_AsACustomTool_ForTheModelsTrainedOnIt(string providerKind, string modelId, bool custom)
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("response-freeform", modelId, "Answer.")]]);
        var executor = new OpenAIResponsesTurnExecutor(CreateFreeformTestProvider(providerKind, client));
        var request = (providerKind == "codex" ? CreateCodexTurnRequest() : CreateTurnRequest()) with
        {
            ModelId = modelId,
            ModelInfo = new AgentModelInfo(modelId),
            Tools = [CreateFreeformTestTool(), CreateInspectTestTool()],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        var freeform = tools.Single(static tool => tool.TryGetProperty("name", out var name) && name.GetString() == "apply_text");
        if (custom)
        {
            Assert.AreEqual("custom", freeform.GetProperty("type").GetString());
            Assert.AreEqual("Send the text itself, not JSON.", freeform.GetProperty("description").GetString());
            var format = freeform.GetProperty("format");
            Assert.AreEqual("grammar", format.GetProperty("type").GetString());
            Assert.AreEqual("lark", format.GetProperty("syntax").GetString());
            Assert.AreEqual(FreeformTestGrammar, format.GetProperty("definition").GetString());
            Assert.IsFalse(freeform.TryGetProperty("parameters", out _));
        }
        else
        {
            Assert.AreEqual("function", freeform.GetProperty("type").GetString());
            Assert.AreEqual("Apply a text.", freeform.GetProperty("description").GetString());
            Assert.IsTrue(freeform.GetProperty("parameters").GetProperty("properties").TryGetProperty("input", out _));
        }

        // A tool without a raw-text form stays a function.
        var inspect = tools.Single(static tool => tool.TryGetProperty("name", out var name) && name.GetString() == "inspect_file");
        Assert.AreEqual("function", inspect.GetProperty("type").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ResponsesLite_DeclaresAFreeformTool_AsACustomTool_InTheInput()
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("response-lite-freeform", "gpt-5.6-sol", "Answer.")]]);
        var executor = new OpenAIResponsesTurnExecutor(CreateFreeformTestProvider("codex", client));
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.6-sol",
            ModelInfo = new AgentModelInfo(
                "gpt-5.6-sol",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["useResponsesLite"] = true }),
            Tools = [CreateFreeformTestTool(), CreateInspectTestTool()],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        var tools = document.RootElement.GetProperty("input")[0].GetProperty("tools").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "custom", "function" }, tools.Select(static tool => tool.GetProperty("type").GetString()).ToArray());
        Assert.AreEqual("lark", tools[0].GetProperty("format").GetProperty("syntax").GetString());
    }

    [TestMethod]
    [DataRow("openai", "gpt-5.4", true)]
    [DataRow("openai", "gpt-4.1", false)]
    [DataRow("compatible", "gpt-5.4", false)]
    public async Task OpenAIResponsesTurnExecutor_ReplaysARawTextCall_AsACustomToolCall_OnlyWhereCustomToolsAreDeclared(string providerKind, string modelId, bool custom)
    {
        const string patch = "*** Begin Patch\n*** Add File: a.txt\n+say \"hi\"\n*** End Patch\n";
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("response-replay", modelId, "Answer.")]]);
        var executor = new OpenAIResponsesTurnExecutor(CreateFreeformTestProvider(providerKind, client));
        var request = CreateTurnRequest() with
        {
            ModelId = modelId,
            ModelInfo = new AgentModelInfo(modelId),
            Tools = [CreateFreeformTestTool(), CreateInspectTestTool()],
            Conversation =
            [
                new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Edit.")]),
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [
                        new AgentMessagePart.ToolCall("call-1", "apply_text", AgentToolFreeformInput.CreateArguments("input", patch)) { Freeform = true },
                        new AgentMessagePart.ToolCall("call-2", "inspect_file", JsonDocument.Parse("""{"path":"a.txt"}""").RootElement.Clone()),
                    ]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [
                        new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("applied")])),
                        new AgentMessagePart.ToolResult("call-2", new AgentToolResult(true, [new AgentToolResultItem.Text("say \"hi\"")])),
                    ]),
            ],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        var input = document.RootElement.GetProperty("input").EnumerateArray().Skip(1).ToArray();
        if (custom)
        {
            CollectionAssert.AreEqual(
                new[] { "custom_tool_call", "function_call", "custom_tool_call_output", "function_call_output" },
                input.Select(static item => item.GetProperty("type").GetString()).ToArray());
            Assert.AreEqual("call-1", input[0].GetProperty("call_id").GetString());
            Assert.AreEqual("apply_text", input[0].GetProperty("name").GetString());
            Assert.AreEqual(patch, input[0].GetProperty("input").GetString());
            Assert.AreEqual("call-1", input[2].GetProperty("call_id").GetString());
            Assert.AreEqual("applied", input[2].GetProperty("output").GetString());
        }
        else
        {
            CollectionAssert.AreEqual(
                new[] { "function_call", "function_call", "function_call_output", "function_call_output" },
                input.Select(static item => item.GetProperty("type").GetString()).ToArray());
            using var arguments = JsonDocument.Parse(input[0].GetProperty("arguments").GetString()!);
            Assert.AreEqual(patch, arguments.RootElement.GetProperty("input").GetString());
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_AStreamedCustomToolCall_ReachesTheHandlerAsJson_AndIsReplayedAsCustom_AfterAResume()
    {
        const string patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-old\n+new \"quoted\"\n*** End Patch\n";
        using var temp = TestTempDirectory.Create();
        var item = new CustomToolCallItem("call-1", patch, "apply_text");
        var response = new ResponseResult { Id = "response-1", CreatedAt = DateTimeOffset.UtcNow, Model = "gpt-5.4" };
        response.OutputItems.Add(item);
        var client = new RecordingOpenAIResponseClient(
        [
            [
                CreateOutputItemAddedUpdate(0, new CustomToolCallItem("call-1", string.Empty, "apply_text")),
                DeserializeStreamingResponseUpdate(
                    """{"type":"response.custom_tool_call_input.delta","sequence_number":0,"item_id":"ctc_1","output_index":0,"delta":"*** Begin Patch\n"}"""),
                CreateOutputItemDoneUpdate(0, item),
                CreateCompletedUpdate(response),
            ],
            [CreateTextOnlyAssistantResponseUpdate("response-2", "gpt-5.4", "Edited.")],
            [CreateTextOnlyAssistantResponseUpdate("response-3", "gpt-5.4", "Still edited.")],
        ]);
        var received = new List<JsonElement>();
        var tool = CreateFreeformTestTool(invocation =>
        {
            received.Add(invocation.Arguments.Clone());
            return new AgentToolResult(true, [new AgentToolResultItem.Text("applied")]);
        });
        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "openai",
                    IsDefault = true,
                    ResponsesClientFactory = _ => client,
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("gpt-5.4")]),
                },
            },
        });

        string sessionId;
        await using (var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            Tools = [tool],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false))
        {
            sessionId = session.SessionId;
            _ = await session.SendAsync(new AgentSendOptions { Input = new AgentInput([new AgentInputItem.Text("Edit a.txt")]) }).ConfigureAwait(false);
        }

        await using (var resumed = await providerRuntime.ResumeSessionAsync(
            sessionId,
            new AgentSessionResumeOptions
            {
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                Tools = [tool],
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            }).ConfigureAwait(false))
        {
            _ = await resumed.SendAsync(new AgentSendOptions { Input = new AgentInput([new AgentInputItem.Text("Again")]) }).ConfigureAwait(false);
        }

        // The handler gets the text in its JSON form.
        Assert.AreEqual(1, received.Count);
        Assert.AreEqual(patch, received[0].GetProperty("input").GetString());
        Assert.AreEqual(3, client.Requests.Count);
        // The next request of the run, and the first after the session was read back from its journal, send the call
        // back the way it came, with its output.
        foreach (var request in client.Requests.Skip(1))
        {
            using var document = JsonDocument.Parse(request.SerializedOptions);
            var input = document.RootElement.GetProperty("input").EnumerateArray().ToArray();
            var call = input.Single(static entry => entry.GetProperty("type").GetString() == "custom_tool_call");
            Assert.AreEqual("call-1", call.GetProperty("call_id").GetString());
            Assert.AreEqual(patch, call.GetProperty("input").GetString());
            var output = input.Single(static entry => entry.GetProperty("type").GetString() == "custom_tool_call_output");
            Assert.AreEqual("call-1", output.GetProperty("call_id").GetString());
            Assert.AreEqual("applied", output.GetProperty("output").GetString());
            Assert.IsFalse(input.Any(static entry => entry.GetProperty("type").GetString() is "function_call" or "function_call_output"));
        }
    }

    [TestMethod]
    public async Task OpenAIChatTurnExecutor_DeclaresAFreeformTool_AndReplaysARawTextCall_AsAFunction()
    {
        const string patch = "*** Begin Patch\n*** Add File: a.txt\n+hi\n*** End Patch\n";
        var chatClient = new RecordingOpenAIChatClient(
        [
            OpenAIChatModelFactory.StreamingChatCompletionUpdate(
                completionId: "chatcmpl-freeform",
                contentUpdate: [ChatMessageContentPart.CreateTextPart("OK")],
                model: "gpt-5.4"),
        ]);
        var executor = new OpenAIChatTurnExecutor(new OpenAIProviderOptions { ProviderKey = "openai", ChatClientFactory = _ => chatClient });
        var request = CreateChatTurnRequest() with
        {
            ModelId = "gpt-5.4",
            ModelInfo = new AgentModelInfo("gpt-5.4"),
            Tools = [CreateFreeformTestTool()],
            Conversation =
            [
                new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Edit.")]),
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("call-1", "apply_text", AgentToolFreeformInput.CreateArguments("input", patch)) { Freeform = true }]),
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("applied")]))]),
            ],
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var options = chatClient.Requests.Single().Options!;
        var declared = options.Tools.Single();
        Assert.AreEqual(ChatToolKind.Function, declared.Kind);
        Assert.AreEqual("Apply a text.", declared.FunctionDescription);
        StringAssert.Contains(declared.FunctionParameters.ToString(), "\"input\"");
        var call = chatClient.Requests.Single().Messages.OfType<AssistantChatMessage>().Single().ToolCalls.Single();
        Assert.AreEqual(ChatToolCallKind.Function, call.Kind);
        using var arguments = JsonDocument.Parse(call.FunctionArguments.ToString());
        Assert.AreEqual(patch, arguments.RootElement.GetProperty("input").GetString());
    }

    private const string FreeformTestGrammar = "start: TEXT\nTEXT: /[\\s\\S]+/\n";

    private static OpenAIProviderOptions CreateFreeformTestProvider(string providerKind, RecordingOpenAIResponseClient client)
        => new()
        {
            ProviderKey = providerKind,
            ResponsesClientFactory = _ => client,
            BaseUri = providerKind == "compatible" ? new Uri("http://localhost:1234/v1") : null,
            CodexSubscription = providerKind == "codex"
                ? new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http", WebSearch = OpenAICodexWebSearchMode.Disabled }
                : null,
        };

    private static AgentToolDefinition CreateFreeformTestTool(Func<AgentToolInvocation, AgentToolResult>? handler = null)
        => new(
            new AgentToolSpec(
                "apply_text",
                "Apply a text.",
                JsonDocument.Parse("""{"type":"object","properties":{"input":{"type":"string"}},"required":["input"],"additionalProperties":false}""").RootElement.Clone())
            {
                FreeformInput = new AgentToolFreeformInput("input", AgentToolFreeformSyntax.Lark, FreeformTestGrammar)
                {
                    Description = "Send the text itself, not JSON.",
                },
            },
            (invocation, _) => Task.FromResult(handler?.Invoke(invocation) ?? new AgentToolResult(true, [new AgentToolResultItem.Text("applied")])));

    private static AgentToolDefinition CreateInspectTestTool()
        => new(
            new AgentToolSpec(
                "inspect_file",
                "Inspect a file.",
                JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")])));

    [TestMethod]
    [DataRow(OpenAICodexWebSearchMode.Cached, false)]
    [DataRow(OpenAICodexWebSearchMode.Live, true)]
    [DataRow(OpenAICodexWebSearchMode.Disabled, null)]
    public async Task OpenAIResponsesTurnExecutor_CodexSendsTheHostedWebSearch_AsConfigured(OpenAICodexWebSearchMode mode, bool? externalWebAccess)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-web-search", "gpt-5.3-codex", "Answer.")],
            [CreateTextOnlyAssistantResponseUpdate("response-web-search-summary", "gpt-5.3-codex", "Summary.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http", WebSearch = mode },
        });

        var request = CreateCodexTurnRequest();
        if (mode == OpenAICodexWebSearchMode.Live)
        {
            request = request with { ModelInfo = new AgentModelInfo("gpt-6.3-astra", Capabilities: new Dictionary<string, object?>
            {
                ["webSearchToolType"] = "text_and_image",
                ["useResponsesLite"] = true,
            }) };
        }

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        // The summary of a compaction stands alone: it has nothing to search for.
        _ = await executor.ExecuteTurnAsync(CreateCodexTurnRequest() with { IsStandalone = true }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        static JsonElement[] WebSearchTools(string serializedOptions)
            => JsonDocument.Parse(serializedOptions).RootElement.TryGetProperty("tools", out var tools)
                ? tools.EnumerateArray().Where(static tool => tool.GetProperty("type").GetString() == "web_search").Select(static tool => tool.Clone()).ToArray()
                : [];
        var sent = WebSearchTools(responsesClient.Requests[0].SerializedOptions);
        Assert.AreEqual(externalWebAccess is null ? 0 : 1, sent.Length);
        if (externalWebAccess is { } expected)
        {
            Assert.AreEqual(expected, sent[0].GetProperty("external_web_access").GetBoolean());
            Assert.AreEqual(mode == OpenAICodexWebSearchMode.Live, sent[0].TryGetProperty("search_content_types", out var types));
            if (types.ValueKind != JsonValueKind.Undefined)
            {
                CollectionAssert.AreEqual(new[] { "text", "image" }, types.EnumerateArray().Select(static item => item.GetString()).ToArray());
            }
        }

        Assert.AreEqual(0, WebSearchTools(responsesClient.Requests[1].SerializedOptions).Length);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexKeepsAContinuationOnlyForASessionThatSendsOverTheWebSocket()
    {
        var request = CreateCodexTurnRequest() with
        {
            Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("First prompt")])],
            CanUseProviderContinuation = true,
        };

        // Over HTTP no request continues a previous response: the session keeps none, nor computes one.
        var httpExecutor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient(
                [[CreateTextOnlyAssistantResponseUpdate("response-http-1", "gpt-5.3-codex", "Answer.")]]),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http" },
        });
        _ = await httpExecutor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        Assert.AreEqual(0, httpExecutor.LiveContinuationCount);

        var webSocketSession = new RecordingOpenAIResponsesWebSocketSession(
            [[CreateTextOnlyAssistantResponseUpdate("response-ws-1", "gpt-5.3-codex", "Answer.")]]);
        var webSocketExecutor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });
        _ = await webSocketExecutor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        Assert.AreEqual(1, webSocketExecutor.LiveContinuationCount);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexShowsAWebSearch_AndKeepsTheCitationsTheAnswerWrites()
    {
        // As the subscription streams a search (live capture of 2026-10-18): the call, then the answer that cites it.
        const string Answer = "Tomlyn 2.10.1 was released on July 2, 2026. ([packages.nuget.org](https://packages.nuget.org/packages/tomlyn?utm_source=openai))";
        var webSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            CreateWebSearchResponseUpdates("response-search-1", Answer),
            [CreateTextOnlyAssistantResponseUpdate("response-search-2", "gpt-5.3-codex", "Second answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });
        var firstUserMessage = new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Which version?")]);
        var firstRequest = CreateCodexTurnRequest() with { Conversation = [firstUserMessage], CanUseProviderContinuation = true };

        var first = await executor.ExecuteTurnAsync(firstRequest, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(Answer, first.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        var activity = first.ProviderActivities!.Single();
        Assert.AreEqual(AgentActivityKind.WebSearch, activity.Kind);
        Assert.AreEqual("ws_1", activity.ActivityId);
        Assert.AreEqual(0, activity.PartIndex);
        Assert.AreEqual(AgentActivityPhase.Completed, activity.Phase);
        Assert.AreEqual("Tomlyn NuGet", activity.Message);
        Assert.AreEqual("Tomlyn NuGet", activity.Details!.Value.GetProperty("query").GetString());

        // The search is not replayed, and the next request still continues the response that has it.
        _ = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest() with
                {
                    CanUseProviderContinuation = true,
                    Conversation = [firstUserMessage, first.AssistantMessage, new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Thanks")])],
                },
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        Assert.AreEqual("response-search-1", webSocketSession.Requests[1].PreviousResponseId);
        Assert.IsFalse(webSocketSession.SerializedReconnectRequests[1].Contains("web_search_call", StringComparison.Ordinal));
    }

    private static StreamingResponseUpdate[] CreateWebSearchResponseUpdates(string responseId, string answer)
    {
        var search = """{"id":"ws_1","type":"web_search_call","status":"completed","action":{"type":"search","queries":["Tomlyn NuGet"],"query":"Tomlyn NuGet"}}""";
        var message = $$"""
            {"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","logprobs":[],"text":{{JsonSerializer.Serialize(answer)}},
              "annotations":[{"type":"url_citation","start_index":45,"end_index":{{answer.Length}},"title":"NuGet Gallery | Tomlyn 2.10.1","url":"https://packages.nuget.org/packages/tomlyn?utm_source=openai"}]}]}
            """;
        return
        [
            DeserializeStreamingResponseUpdate("""{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"id":"ws_1","type":"web_search_call","status":"in_progress"}}"""),
            DeserializeStreamingResponseUpdate("""{"type":"response.web_search_call.in_progress","sequence_number":2,"output_index":0,"item_id":"ws_1"}"""),
            DeserializeStreamingResponseUpdate("""{"type":"response.web_search_call.completed","sequence_number":3,"output_index":0,"item_id":"ws_1"}"""),
            DeserializeStreamingResponseUpdate("""{"type":"response.output_item.done","sequence_number":4,"output_index":0,"item":""" + search + "}"),
            DeserializeStreamingResponseUpdate("""{"type":"response.output_item.done","sequence_number":5,"output_index":1,"item":""" + message + "}"),
            DeserializeStreamingResponseUpdate(
                $$"""
                {"type":"response.completed","sequence_number":6,"response":{"id":"{{responseId}}","object":"response","created_at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},
                  "model":"gpt-5.3-codex","status":"completed","output":[{{search}},{{message}}],"usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15} } }
                """),
        ];
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexRequestsSummaryWithoutExplicitOrDefaultEffort()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-summary-only", "gpt-summary", "Answer.")],
        ]);
        var executor = CreateCodexExecutor(responsesClient);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-summary",
            ReasoningEffort = null,
            ModelInfo = new AgentModelInfo(
                "gpt-summary",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["source"] = "codex-endpoint",
                    ["supportsReasoningSummaries"] = true,
                }),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var reasoning = document.RootElement.GetProperty("reasoning");
        Assert.AreEqual("auto", reasoning.GetProperty("summary").GetString());
        Assert.IsFalse(reasoning.TryGetProperty("effort", out _));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexExplicitNoneDoesNotEnableLiteReasoning()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-none", "gpt-5.6-sol", "Answer.")],
        ]);
        var executor = CreateCodexExecutor(responsesClient);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.6-sol",
            ReasoningEffort = AgentReasoningEffort.None,
            ModelInfo = new AgentModelInfo(
                "gpt-5.6-sol",
                DefaultReasoningEffort: AgentReasoningEffort.Medium,
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium],
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["source"] = "codex-endpoint",
                    ["supportsReasoningSummaries"] = true,
                    ["useResponsesLite"] = true,
                }),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.IsFalse(document.RootElement.TryGetProperty("reasoning", out _));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_OfficialResponsesRequestsSummaryWithoutApplyingModelDefaultEffort()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-generic-default", "gpt-generic", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with
        {
            ModelId = "gpt-generic",
            ReasoningEffort = null,
            ModelInfo = new AgentModelInfo(
                "gpt-generic",
                DefaultReasoningEffort: AgentReasoningEffort.Medium,
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium]),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var reasoning = document.RootElement.GetProperty("reasoning");
        Assert.AreEqual("auto", reasoning.GetProperty("summary").GetString());
        Assert.IsFalse(reasoning.TryGetProperty("effort", out _));
        Assert.IsTrue(responsesClient.Requests.Single().Options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));
    }

    [TestMethod]
    [DataRow(true, AgentReasoningEffort.Persistent, AgentReasoningEffort.Low, "low")]
    [DataRow(true, null, AgentReasoningEffort.Persistent, null)]
    [DataRow(false, AgentReasoningEffort.Persistent, AgentReasoningEffort.Low, "low")]
    [DataRow(false, AgentReasoningEffort.Persistent, null, null)]
    public async Task Persistent_WithoutSessionContextNeverDisablesReasoning(bool codexSideQuestion,
        AgentReasoningEffort? requested, AgentReasoningEffort? modelDefault, string? expectedEffort)
    {
        var client = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-persistent", "astra", "Answer.")],
        ]);
        var executor = codexSideQuestion ? CreateCodexExecutor(client) : new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => client,
        });
        var request = (codexSideQuestion ? CreateCodexTurnRequest() : CreateTurnRequest()) with
        {
            ModelId = "astra",
            IsStandalone = codexSideQuestion,
            ReasoningEffort = requested,
            ModelInfo = new AgentModelInfo("astra", DefaultReasoningEffort: modelDefault,
                SupportedReasoningEfforts: [AgentReasoningEffort.Persistent, AgentReasoningEffort.High, AgentReasoningEffort.Low]),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var body = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        var effort = body.RootElement.TryGetProperty("reasoning", out var reasoning) && reasoning.TryGetProperty("effort", out var value)
            ? value.GetString() : null;
        Assert.AreEqual(expectedEffort, effort);
        var input = body.RootElement.GetProperty("input").GetRawText();
        Assert.IsFalse(input.Contains("persistent_mode", StringComparison.Ordinal));
        Assert.IsFalse(input.Contains("Current UTC time:", StringComparison.Ordinal));
    }

    // Nobody reads the reasoning of a headless run: no summary is asked for, and the reasoning and its replay stay.
    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AHeadlessTurnOfTheOpenAIApi_AsksForNoReasoningSummary()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-headless", "gpt-reasoning", "Answer.")],
            [CreateTextOnlyAssistantResponseUpdate("response-desktop", "gpt-reasoning", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with
        {
            ModelId = "gpt-reasoning",
            ReasoningEffort = AgentReasoningEffort.XHigh,
            ModelInfo = new AgentModelInfo(
                "gpt-reasoning",
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium, AgentReasoningEffort.XHigh]),
        };

        _ = await executor.ExecuteTurnAsync(request with { OmitReasoningSummaries = true }, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var headless = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        var reasoning = headless.RootElement.GetProperty("reasoning");
        Assert.IsFalse(reasoning.TryGetProperty("summary", out _), reasoning.GetRawText());
        Assert.AreEqual("xhigh", reasoning.GetProperty("effort").GetString());
        Assert.IsTrue(responsesClient.Requests[0].Options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));

        // CodeAlta Desktop keeps them.
        using var desktop = JsonDocument.Parse(responsesClient.Requests[1].SerializedOptions);
        Assert.AreEqual("auto", desktop.RootElement.GetProperty("reasoning").GetProperty("summary").GetString());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Persistent_CatalogDefaultStillRequiresExplicitAdvertisement(bool advertised)
    {
        var client = new RecordingOpenAIResponseClient([[CreateTextOnlyAssistantResponseUpdate("mode", "astra", "OK")]]);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "astra",
            ReasoningEffort = null,
            ModelInfo = new AgentModelInfo("astra", DefaultReasoningEffort: AgentReasoningEffort.Persistent,
                SupportedReasoningEfforts: advertised ? [AgentReasoningEffort.Persistent] : null),
        };
        await CreateCodexExecutor(client).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        var body = client.Requests.Single().SerializedOptions;
        Assert.AreEqual(advertised, body.Contains("persistent_mode", StringComparison.Ordinal));
        Assert.AreEqual(advertised, body.Contains("\"disabled\"", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task Persistent_CodexAddsContextOnlyWhenSelected(bool lite, bool selected)
    {
        var client = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-mode", "astra", "OK")],
        ]);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "astra",
            ReasoningEffort = selected ? AgentReasoningEffort.Persistent : AgentReasoningEffort.Low,
            ModelInfo = new AgentModelInfo("astra",
                SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Persistent],
                Capabilities: new Dictionary<string, object?> { ["useResponsesLite"] = lite }),
        };
        _ = await CreateCodexExecutor(client).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        using var document = JsonDocument.Parse(client.Requests.Single().SerializedOptions);
        var body = document.RootElement;
        Assert.AreEqual(selected ? "disabled" : "low", body.GetProperty("reasoning").GetProperty("effort").GetString());
        var instructions = body.GetProperty("input").EnumerateArray().Where(item =>
            item.TryGetProperty("role", out var role) && role.GetString() == "developer" &&
            item.TryGetProperty("content", out _)).Select(item => item.GetRawText());
        Assert.AreEqual(selected, instructions.Any(text => text.Contains("persistent_mode", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Persistent_HttpToolReplayPreservesPrefixAndSwitchingOffDropsContext(bool lite)
    {
        var client = new RecordingOpenAIResponseClient(
        [
            [CreateToolCallResponseUpdate("first", "astra", "call-1", "inspect_file", "{}", "Read")],
            [CreateTextOnlyAssistantResponseUpdate("second", "astra", "Done")],
            [CreateTextOnlyAssistantResponseUpdate("third", "astra", "OK")],
        ]);
        var executor = CreateCodexExecutor(client);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "astra",
            ReasoningEffort = AgentReasoningEffort.Persistent,
            ModelInfo = new AgentModelInfo("astra", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Persistent],
                Capabilities: new Dictionary<string, object?> { ["useResponsesLite"] = lite }),
        };
        var first = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        var next = request with
        {
            Conversation = [.. request.Conversation, first.AssistantMessage, new AgentConversationMessage(AgentConversationRole.Tool,
                [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))])],
        };
        await executor.ExecuteTurnAsync(next, static (_, _) => ValueTask.CompletedTask);
        await executor.ExecuteTurnAsync(next with { ReasoningEffort = AgentReasoningEffort.Low }, static (_, _) => ValueTask.CompletedTask);

        using var start = JsonDocument.Parse(client.Requests[0].SerializedOptions);
        using var replay = JsonDocument.Parse(client.Requests[1].SerializedOptions);
        var prefix = start.RootElement.GetProperty("input").EnumerateArray().Select(i => i.GetRawText()).ToArray();
        var items = replay.RootElement.GetProperty("input").EnumerateArray().Select(i => i.GetRawText()).ToArray();
        CollectionAssert.AreEqual(prefix, items.Take(prefix.Length).ToArray());
        Assert.AreEqual(1, items.Count(i => i.Contains("Current UTC time", StringComparison.Ordinal)));
        Assert.IsFalse(client.Requests[2].SerializedOptions.Contains("persistent_mode", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AHeadlessTurnOfTheCodexSubscription_AsksForNoReasoningSummary()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-headless", "gpt-6-astra", "Answer.")],
        ]);
        var executor = CreateCodexExecutor(responsesClient);
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-6-astra",
            ReasoningEffort = AgentReasoningEffort.XHigh,
            OmitReasoningSummaries = true,
            ModelInfo = new AgentModelInfo(
                "gpt-6-astra",
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium, AgentReasoningEffort.XHigh],
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["source"] = "codex-endpoint",
                    ["supportsReasoningSummaries"] = true,
                    ["useResponsesLite"] = true,
                }),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var reasoning = document.RootElement.GetProperty("reasoning");
        Assert.IsFalse(reasoning.TryGetProperty("summary", out _), reasoning.GetRawText());
        Assert.AreEqual("xhigh", reasoning.GetProperty("effort").GetString());
        // Responses Lite keeps the reasoning of every turn, and its tool calls one at a time, as Codex sends them.
        Assert.AreEqual("all_turns", reasoning.GetProperty("context").GetString());
        Assert.IsFalse(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_OfficialResponsesExplicitNoneDisablesReasoningSummary()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-openai-none", "gpt-reasoning", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with
        {
            ModelId = "gpt-reasoning",
            ReasoningEffort = AgentReasoningEffort.None,
            ModelInfo = new AgentModelInfo(
                "gpt-reasoning",
                DefaultReasoningEffort: AgentReasoningEffort.Medium,
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium]),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.IsFalse(document.RootElement.TryGetProperty("reasoning", out _));
        Assert.IsFalse(responsesClient.Requests.Single().Options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CustomResponsesRetainsCompatibleReasoningShape()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-custom-reasoning", "gpt-custom", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "custom",
            BaseUri = new Uri("https://responses.example.test/v1"),
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with
        {
            ModelId = "gpt-custom",
            ReasoningEffort = AgentReasoningEffort.Medium,
            ModelInfo = new AgentModelInfo(
                "gpt-custom",
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium]),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var options = responsesClient.Requests.Single().Options;
        Assert.AreEqual(ResponseReasoningSummaryVerbosity.Detailed, options.ReasoningOptions!.ReasoningSummaryVerbosity);
        Assert.IsFalse(options.IncludedProperties.Contains(IncludedResponseProperty.ReasoningEncryptedContent));
    }

    [TestMethod]
    // The OpenAI API: the model's own default, the setting where the model takes one, nothing to an older model.
    [DataRow(null, null, "gpt-6-astra", "low")]
    [DataRow(null, null, "gpt-5.4-mini", "medium")]
    [DataRow(null, null, "gpt-5.5-2026-04-23", "low")]
    [DataRow(null, null, "gpt-test", null)]
    [DataRow(null, "high", "gpt-6-astra", "high")]
    [DataRow(null, "high", "gpt-test", "high")]
    [DataRow(null, "low", "gpt-4.1", null)]
    [DataRow(null, "low", "o3", null)]
    // Another endpoint: no default it may not take; the setting is sent.
    [DataRow("https://responses.example.test/v1", null, "gpt-6-astra", null)]
    [DataRow("https://responses.example.test/v1", "low", "gpt-6-astra", "low")]
    public async Task OpenAIResponsesTurnExecutor_SendsTheModelVerbosity_AndNoSessionCacheKey(
        string? baseUri,
        string? configuredVerbosity,
        string modelId,
        string? expectedVerbosity)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-verbosity", modelId, "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            BaseUri = baseUri is null ? null : new Uri(baseUri),
            TextVerbosity = configuredVerbosity,
            ResponsesClientFactory = _ => responsesClient,
        });
        var request = CreateTurnRequest() with
        {
            ModelId = modelId,
            ModelInfo = new AgentModelInfo(modelId),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var verbosity = document.RootElement.TryGetProperty("text", out var text) && text.TryGetProperty("verbosity", out var value)
            ? value.GetString()
            : null;
        Assert.AreEqual(expectedVerbosity, verbosity);
        // A key of the session would keep apart the caches of sessions that send the same instructions and tools.
        Assert.IsFalse(document.RootElement.TryGetProperty("prompt_cache_key", out _));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_SendsTheSessionInstructionsFirstInTheInput_NotInTheInstructions()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-session", "gpt-6-astra", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
        });

        _ = await executor.ExecuteTurnAsync(
            CreateTurnRequest() with
            {
                SystemMessage = "Shared rules.",
                DeveloperInstructions = "Shared agent prompt.",
                SessionInstructions = "- Current working directory: `C:\\work\\a`",
            },
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var instructions = document.RootElement.GetProperty("instructions").GetString()!;
        StringAssert.Contains(instructions, "Shared agent prompt.");
        Assert.IsFalse(instructions.Contains("C:\\work\\a", StringComparison.Ordinal), "the instructions are the same for every session");
        var first = document.RootElement.GetProperty("input")[0];
        Assert.AreEqual("user", first.GetProperty("role").GetString());
        StringAssert.Contains(first.GetRawText(), "session_context");
        StringAssert.Contains(first.GetProperty("content")[0].GetProperty("text").GetString(), "C:\\work\\a");
    }

    [TestMethod]
    // The default of the model list, the provider's setting over it, nothing when neither is known.
    [DataRow(null, "medium", "gpt-5.3-codex", "medium")]
    [DataRow("high", "medium", "gpt-5.3-codex", "high")]
    [DataRow(null, null, "gpt-6-astra", "low")]
    [DataRow(null, null, "gpt-codex-next", null)]
    public async Task OpenAIResponsesTurnExecutor_CodexSendsTheModelDefaultVerbosity(
        string? configuredVerbosity,
        string? listedDefault,
        string modelId,
        string? expectedVerbosity)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-codex-verbosity", modelId, "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                TextVerbosity = configuredVerbosity,
            },
        });
        var capabilities = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = "codex-endpoint",
            ["supportVerbosity"] = true,
        };
        if (listedDefault is not null)
        {
            capabilities["defaultTextVerbosity"] = listedDefault;
        }

        var request = CreateCodexTurnRequest() with
        {
            ModelId = modelId,
            ModelInfo = new AgentModelInfo(modelId, Capabilities: capabilities),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        var verbosity = document.RootElement.TryGetProperty("text", out var text) && text.TryGetProperty("verbosity", out var value)
            ? value.GetString()
            : null;
        Assert.AreEqual(expectedVerbosity, verbosity);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CanNegotiateSequentialCutoffThroughInternalSeam()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-cutoff", "gpt-5.6-sol", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                EnableSequentialCutoffReasoningSummaries = true,
            },
        });

        _ = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual(
            "sequential_cutoff",
            document.RootElement.GetProperty("stream_options").GetProperty("reasoning_summary_delivery").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotNegotiateSequentialCutoffWithoutRequestedSummary()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-no-summary-cutoff", "gpt-no-summary", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                EnableSequentialCutoffReasoningSummaries = true,
            },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-no-summary",
            ReasoningEffort = AgentReasoningEffort.Medium,
            ModelInfo = new AgentModelInfo(
                "gpt-no-summary",
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium],
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["supportsReasoningSummaries"] = false,
                }),
        };

        _ = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests.Single().SerializedOptions);
        Assert.AreEqual("medium", document.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.IsFalse(document.RootElement.GetProperty("reasoning").TryGetProperty("summary", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("stream_options", out _));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ResponsesLiteReasoningEventsReachTimelineWithoutDuplication()
    {
        var reasoningItem = new ReasoningResponseItem(string.Empty) { Id = "reasoning-1" };
        var response = new ResponseResult
        {
            Id = "response-reasoning-done",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.6-sol",
            Status = ResponseStatus.Completed,
        };
        response.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Done.", []));
        response.OutputItems.Add(new ReasoningResponseItem([ReasoningSummaryPart.CreateTextPart("Final summary")])
        {
            Id = "reasoning-1",
            EncryptedContent = "encrypted-final",
        });
        var updates = new List<StreamingResponseUpdate>
        {
            CreateOutputItemAddedUpdate(1, reasoningItem),
            CreateReasoningSummaryPartUpdate("response.reasoning_summary_part.added", "reasoning-1", summaryIndex: 2),
            CreateReasoningSummaryTextDoneUpdate("other-item", "Ignored interleaved", summaryIndex: 0),
            CreateReasoningSummaryTextDoneUpdate("reasoning-1", "Done only", summaryIndex: 2),
            CreateReasoningSummaryPartUpdate("response.reasoning_summary_part.done", "reasoning-1", summaryIndex: 2),
            CreateReasoningSummaryTextDoneUpdate("reasoning-1", "Duplicate", summaryIndex: 2),
            CreateReasoningSummaryTextDeltaUpdate("reasoning-1", "Legacy", summaryIndex: 3),
            CreateReasoningSummaryTextDoneUpdate("reasoning-1", "Legacy", summaryIndex: 3),
            CreateReasoningTextDoneUpdate("reasoning-1", "Raw done", contentIndex: 0),
            CreateReasoningTextDoneUpdate("reasoning-1", "Raw duplicate", contentIndex: 0),
            CreateOutputItemDoneUpdate(1, response.OutputItems[1]),
            CreateCompletedUpdate(response),
        };
        var responsesClient = new RecordingOpenAIResponseClient([updates]);
        var executor = CreateCodexExecutor(responsesClient);
        var deltas = new List<AgentTurnDelta>();
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.6-sol",
            ReasoningEffort = AgentReasoningEffort.Medium,
            ModelInfo = new AgentModelInfo(
                "gpt-5.6-sol",
                DefaultReasoningEffort: AgentReasoningEffort.Medium,
                SupportedReasoningEfforts: [AgentReasoningEffort.Medium],
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["source"] = "codex-endpoint",
                    ["supportsReasoningSummaries"] = true,
                    ["useResponsesLite"] = true,
                }),
        };

        var result = await executor.ExecuteTurnAsync(
            request,
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        CollectionAssert.AreEqual(
            new[] { "Done only", "Legacy", "Raw done" },
            deltas.Where(static delta => delta.Kind == AgentContentKind.Reasoning).Select(static delta => delta.Text).ToArray());
        var finalReasoning = result.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single();
        Assert.AreEqual("encrypted-final", finalReasoning.ProtectedData);
        CollectionAssert.AreEqual(new[] { "Final summary" }, finalReasoning.SummaryParts!.ToArray());
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_CodexModelDiscoveryHttpFailureUsesStaticFallback()
    {
        using var temp = TestTempDirectory.Create();
        var credentialStore = new FileOpenAICodexSubscriptionCredentialStore(temp.Path);
        await credentialStore.SaveAsync(
            "codex",
            new OpenAICodexSubscriptionCredential
            {
                ClientId = "oaiapp_test",
                Subject = "subject",
                Scopes = [OpenAICodexSubscriptionOAuthDefaults.DirectTokenScope, "resource.invoke"],
                AccessToken = "access-token",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            }).ConfigureAwait(false);
        var handler = new StaticHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"detail":"model discovery is temporarily unavailable"}"""),
        });

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "codex",
                    IsDefault = true,
                    BaseUri = new Uri("https://api.openai.com/v1"),
                    CodexSubscriptionHttpClient = new HttpClient(handler),
                    CodexSubscription = new OpenAICodexSubscriptionOptions
                    {
                        Experimental = true,
                        ResponseTransport = "http",
                        ModelDiscovery = "codex_endpoint_with_static_fallback",
                    },
                },
            },
        });

        var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

        Assert.AreEqual(
            string.Join('|', CodexSubscriptionStaticModelCatalog.List(CreateCodexTurnRequest().Provider).Select(static model => model.Id)),
            string.Join('|', models.Select(static model => model.Id)));
        Assert.IsTrue(models.All(static model => Equals("codex-static-fallback", model.Capabilities?["source"])));
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("/v1/models", handler.Requests[0].AbsolutePath);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_SetsCodexToolControlFieldsWithoutTools()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-codex-compaction",
                    modelId: "gpt-5.3-codex",
                    text: "Summary.",
                    reasoningText: "Summarizing.",
                    encryptedReasoning: "encrypted-reasoning"),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                IncludeEncryptedReasoning = true,
                WebSearch = OpenAICodexWebSearchMode.Disabled,
            },
        });
        var request = CreateCodexTurnRequest() with
        {
            MaxOutputTokens = 1024,
            ReasoningEffort = null,
            Tools = [],
        };

        _ = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        var options = responsesClient.Requests[0].Options;
        Assert.IsTrue(options.ParallelToolCallsEnabled);
        Assert.IsNotNull(options.ToolChoice);
        Assert.IsNull(options.MaxOutputTokenCount);
        Assert.AreEqual(0, options.Tools.Count);

        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        Assert.IsTrue(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.IsTrue(document.RootElement.TryGetProperty("tool_choice", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.IsFalse(document.RootElement.TryGetProperty("tools", out _));
        Assert.IsTrue(document.RootElement.GetProperty("include").EnumerateArray().Any(
            static item => item.GetString() == "reasoning.encrypted_content"));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_OmitsCodexInstallationMetadataByDefault()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-codex-default",
                    modelId: "gpt-5.3-codex",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: "encrypted-reasoning"),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
                IncludeEncryptedReasoning = true,
            },
        });
        var request = CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with
            {
                ProtocolFamily = "codex",
                ProviderKey = "codex",
                DisplayName = "Codex",
                Profile = new AgentProviderProfile
                {
                    SupportsStore = false,
                    SupportsReasoningEffort = true,
                },
            },
            ModelId = "gpt-5.3-codex",
        };

        _ = await executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        var metadata = document.RootElement.GetProperty("client_metadata");
        Assert.IsFalse(metadata.TryGetProperty("x-codex-installation-id", out _));
        Assert.AreEqual("session-1", metadata.GetProperty("session_id").GetString());
        Assert.AreEqual("run-1", metadata.GetProperty("turn_id").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ReservedCodexMetadataOverridesCustomizerConflicts()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-metadata", "gpt-5.3-codex", "Answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesRequestCustomizer = context =>
            {
                context.Options.Patch.Set("$.client_metadata.session_id"u8, BinaryData.FromString("\"conflicting-session\""));
                context.Options.Patch.Set("$.client_metadata.turn_id"u8, BinaryData.FromString("\"conflicting-turn\""));
                context.Options.Patch.Set("$.client_metadata.custom"u8, BinaryData.FromString("\"preserved\""));
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        _ = await executor.ExecuteTurnAsync(CreateCodexTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        using var document = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        var metadata = document.RootElement.GetProperty("client_metadata");
        Assert.AreEqual("session-1", metadata.GetProperty("session_id").GetString());
        Assert.AreEqual("run-1", metadata.GetProperty("turn_id").GetString());
        Assert.AreEqual("preserved", metadata.GetProperty("custom").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_CodexUsesLocalToolBridgeSequentially()
    {
        using var temp = TestTempDirectory.Create();
        var callOneItem = ResponseItem.CreateFunctionCallItem(
            "call-one",
            "inspect_one",
            BinaryData.FromString("""{"path":"README.md"}"""));
        var callTwoItem = ResponseItem.CreateFunctionCallItem(
            "call-two",
            "inspect_two",
            BinaryData.FromString("""{"path":"src/CodeAlta.csproj"}"""));
        var toolResponse = new ResponseResult
        {
            Id = "response-tools",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        toolResponse.OutputItems.Add(callOneItem);
        toolResponse.OutputItems.Add(callTwoItem);
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateCreatedResponseUpdate(
                    responseId: "response-tools",
                    modelId: "gpt-5.3-codex"),
                CreateOutputItemDoneUpdate(
                    outputIndex: 0,
                    item: callOneItem),
                CreateOutputItemDoneUpdate(
                    outputIndex: 1,
                    item: callTwoItem),
                CreateCompletedUpdate(toolResponse),
            ],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-final",
                    modelId: "gpt-5.3-codex",
                    text: "Done.",
                    reasoningText: "Used local tools.",
                    encryptedReasoning: "encrypted-reasoning"),
            ],
        ]);
        var sequence = new List<string>();

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "codex",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    CodexSubscription = new OpenAICodexSubscriptionOptions
                    {
                        Experimental = true,
                        ResponseTransport = "http",
                        ModelDiscovery = "static",
                    },
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo(
                            "gpt-5.3-codex",
                            DisplayName: "GPT Codex",
                            Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["inputTokenLimit"] = 200000L,
                            }),
                    ]),
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-5.3-codex",
            WorkingDirectory = temp.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_one",
                        "Read a file.",
                        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                    (_, _) =>
                    {
                        sequence.Add("inspect_one");
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("README contents")]));
                    }),
                new AgentToolDefinition(
                    new AgentToolSpec(
                        "inspect_two",
                        "Inspect a file.",
                        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone()),
                    (_, _) =>
                    {
                        sequence.Add("inspect_two");
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("Project contents")]));
                    }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Use tools")]),
        }).ConfigureAwait(false);

        Assert.AreEqual("inspect_one,inspect_two", string.Join(",", sequence));
        Assert.AreEqual(2, responsesClient.Requests.Count);
        using var firstRequest = JsonDocument.Parse(responsesClient.Requests[0].SerializedOptions);
        var toolNames = firstRequest.RootElement.GetProperty("tools")
            .EnumerateArray()
            .Where(static tool => tool.GetProperty("type").GetString() == "function")
            .Select(static tool => tool.GetProperty("name").GetString())
            .ToArray();
        CollectionAssert.Contains(toolNames, "inspect_one");
        CollectionAssert.Contains(toolNames, "inspect_two");
        Assert.IsTrue(firstRequest.RootElement.GetProperty("parallel_tool_calls").GetBoolean());

        var secondInputs = responsesClient.Requests[1].InputItems.OfType<FunctionCallOutputResponseItem>().ToArray();
        Assert.AreEqual(2, secondInputs.Length);
        Assert.IsTrue(secondInputs.Any(static item => item.CallId == "call-one" && item.FunctionOutput == "README contents"));
        Assert.IsTrue(secondInputs.Any(static item => item.CallId == "call-two" && item.FunctionOutput == "Project contents"));

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.ToolOutput && e.Content == "README contents"));
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.ToolOutput && e.Content == "Project contents"));
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant && e.Content == "Done."));
        var reasoningEvent = history.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.Reasoning);
        Assert.AreEqual("Used local tools.", reasoningEvent.Content);
        Assert.IsNotNull(reasoningEvent.Details);
        Assert.IsTrue(reasoningEvent.Details!.Value.GetProperty("protectedDataRedacted").GetBoolean());
        Assert.IsFalse(reasoningEvent.Details.Value.GetRawText().Contains("encrypted-reasoning", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_CodexSessionResumeReplaysLocalHistory()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-before-resume",
                    modelId: "gpt-5.3-codex",
                    text: "First answer."),
            ],
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-after-resume",
                    modelId: "gpt-5.3-codex",
                    text: "Second answer."),
            ],
        ]);

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "codex",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    CodexSubscription = new OpenAICodexSubscriptionOptions
                    {
                        Experimental = true,
                        ResponseTransport = "http",
                        ModelDiscovery = "static",
                    },
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo(
                            "gpt-5.3-codex",
                            DisplayName: "GPT Codex",
                            Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["inputTokenLimit"] = 200000L,
                            }),
                    ]),
                },
            },
        });

        string sessionId;
        await using (var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-5.3-codex",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false))
        {
            sessionId = session.SessionId;
            _ = await session.SendAsync(new AgentSendOptions
            {
                Input = new AgentInput([new AgentInputItem.Text("First prompt")]),
            }).ConfigureAwait(false);
        }

        await using (var resumed = await providerRuntime.ResumeSessionAsync(
            sessionId,
            new AgentSessionResumeOptions
            {
                Model = "gpt-5.3-codex",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            }).ConfigureAwait(false))
        {
            _ = await resumed.SendAsync(new AgentSendOptions
            {
                Input = new AgentInput([new AgentInputItem.Text("Second prompt")]),
            }).ConfigureAwait(false);
        }

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.IsNull(responsesClient.Requests[0].Options.PreviousResponseId);
        Assert.IsNull(responsesClient.Requests[1].Options.PreviousResponseId);
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First prompt");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First answer.");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "Second prompt");
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_CodexHttpLiveSessionReplaysFullContextWithoutPreviousResponseId()
    {
        using var temp = TestTempDirectory.Create();
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-live-provider-1",
                    modelId: "gpt-5.3-codex",
                    text: "First live answer."),
            ],
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-live-provider-2",
                    modelId: "gpt-5.3-codex",
                    text: "Second live answer."),
            ],
        ]);

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "codex",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    CodexSubscription = new OpenAICodexSubscriptionOptions
                    {
                        Experimental = true,
                        ResponseTransport = "http",
                        ModelDiscovery = "static",
                    },
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo("gpt-5.3-codex", DisplayName: "GPT Codex"),
                    ]),
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-5.3-codex",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("First live prompt")]),
        }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Second live prompt")]),
        }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.IsNull(responsesClient.Requests[0].Options.PreviousResponseId);
        Assert.IsNull(responsesClient.Requests[1].Options.PreviousResponseId);
        Assert.IsTrue(responsesClient.Requests[1].InputItems.Count > 1);
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First live prompt");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First live answer.");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "Second live prompt");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexDefaultsToWebSocketAndFallsBackToHttpAfterRetriesBeforeStreaming()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            WithZeroRetryAfter(new HttpRequestException("WebSocket unavailable.")));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-fallback",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-fallback-2",
                    modelId: "gpt-5.3-codex",
                    text: "Sticky fallback answer.",
                    reasoningText: "Stayed on HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });
        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        var secondResponse = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.AreEqual("Sticky fallback answer.", secondResponse.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    [DataRow(true, null)]
    [DataRow(true, "priority")]
    [DataRow(false, null)]
    [DataRow(false, "priority")]
    public async Task OpenAIResponsesTurnExecutor_CodexRebuildsPayloadForHttpFallback(bool lite, string? tier)
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            WithZeroRetryAfter(new HttpRequestException("WebSocket unavailable.")),
            serializeOptions: true);
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateTextOnlyAssistantResponseUpdate("response-lite-fallback", "gpt-5.6-sol", "Fallback answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
                ServiceTier = tier,
            },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "gpt-5.6-sol",
            ModelInfo = new AgentModelInfo(
                "gpt-5.6-sol",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["useResponsesLite"] = lite,
                    ["serviceTiers"] = new[] { "priority" },
                }),
        };

        var response = await executor.ExecuteTurnAsync(
                request,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        foreach (var payload in webSocketSession.SerializedRequests.Append(responsesClient.Requests.Single().SerializedOptions))
        {
            using var serializedRequest = JsonDocument.Parse(payload);
            Assert.AreEqual(!lite, serializedRequest.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
            Assert.AreEqual(tier is not null, serializedRequest.RootElement.TryGetProperty("service_tier", out var serviceTier));
            if (tier is not null)
            {
                Assert.AreEqual("priority", serviceTier.GetString());
            }
            if (lite)
            {
                Assert.AreEqual("additional_tools", serializedRequest.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
            }
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketHandshakeServiceUnavailableRetriesThenFallsBackToHttp()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            WithZeroRetryAfter(new HttpRequestException(
                "Codex subscription WebSocket handshake failed with HTTP 503: The server returned status code '503' when status code '101' was expected.",
                new WebSocketException("The server returned status code '503' when status code '101' was expected."),
                HttpStatusCode.ServiceUnavailable)));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-handshake-fallback",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketRetryUpdatesStayWithinBudgetAndReportTransportFallback()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            WithZeroRetryAfter(new HttpRequestException(
                "Codex subscription WebSocket handshake failed with HTTP 503.",
                new WebSocketException("The server returned status code '503' when status code '101' was expected."),
                HttpStatusCode.ServiceUnavailable)));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-retry-budget",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask,
                (update, _) =>
                {
                    sessionUpdates.Add(update);
                    return ValueTask.CompletedTask;
                })
            .ConfigureAwait(false);

        var reconnectMessages = sessionUpdates
            .Where(static update => update.Kind == AgentSessionUpdateKind.Reconnecting)
            .Select(static update => update.Message)
            .ToList();

        // The first WebSocket retry stays silent, and no reconnect update exceeds the retry budget.
        CollectionAssert.AreEqual(
            new[]
            {
                "Reconnecting to ChatGPT/Codex... 2/5",
                "Reconnecting to ChatGPT/Codex... 3/5",
                "Reconnecting to ChatGPT/Codex... 4/5",
                "Reconnecting to ChatGPT/Codex... 5/5",
            },
            reconnectMessages);

        var fallbackUpdate = sessionUpdates.Single(static update => update.Kind == AgentSessionUpdateKind.Warning);
        StringAssert.StartsWith(fallbackUpdate.Message, "Falling back from WebSocket to HTTP transport for ChatGPT/Codex.");
        Assert.IsTrue(fallbackUpdate.Details.HasValue);
        Assert.AreEqual("websocket", fallbackUpdate.Details.Value.GetProperty("transport").GetString());
        Assert.AreEqual("http", fallbackUpdate.Details.Value.GetProperty("fallbackTransport").GetString());
        Assert.AreEqual(5, fallbackUpdate.Details.Value.GetProperty("maxRetries").GetInt32());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketUnexpectedBinaryFrameRetriesThenFallsBackToHttp()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            WithZeroRetryAfter(new OpenAIResponsesProtocolException(
                OpenAIResponsesProtocolErrorCode.UnexpectedBinaryFrame,
                "Codex subscription WebSocket returned a non-text frame.")));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-binary-frame-fallback",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketAbruptCloseFallsBackAfterRetriesBeforeVisibleOutput()
    {
        var webSocketSession = new PartiallyFailingOpenAIResponsesWebSocketSession(
            CreateCreatedResponseUpdate(
                responseId: "response-started",
                modelId: "gpt-5.3-codex"),
            WithZeroRetryAfter(new WebSocketException("The remote party closed the WebSocket connection without completing the close handshake.")));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-fallback-abrupt-close",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });
        var deltas = new List<AgentTurnDelta>();

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                (delta, _) =>
                {
                    deltas.Add(delta);
                    return ValueTask.CompletedTask;
                })
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(6, webSocketSession.DisposeCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual(0, deltas.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketTransportAbortFallsBackAfterRetriesBeforeVisibleOutput()
    {
        var webSocketSession = new PartiallyFailingOpenAIResponsesWebSocketSession(
            CreateCreatedResponseUpdate(
                responseId: "response-started",
                modelId: "gpt-5.3-codex"),
            WithZeroRetryAfter(CreateTransportAbortedTaskCanceledException()));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-fallback-transport-abort",
                    modelId: "gpt-5.3-codex",
                    text: "Fallback answer.",
                    reasoningText: "Recovered over HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(6, webSocketSession.DisposeCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("Fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketFallbackDiscardsAbandonedStreamState()
    {
        var webSocketSession = new PartiallyFailingOpenAIResponsesWebSocketSession(
            CreateOutputItemDoneUpdate(
                0,
                ResponseItem.CreateAssistantMessageItem("Abandoned WebSocket answer.", [])),
            WithZeroRetryAfter(new WebSocketException("The remote party closed the WebSocket connection without completing the close handshake.")));
        var fallbackResponse = new ResponseResult
        {
            Id = "response-http-empty",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Completed,
        };
        fallbackResponse.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("HTTP fallback answer.", []));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateCompletedUpdate(fallbackResponse)],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(6, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("response-http-empty", response.ProviderSessionId);
        Assert.AreEqual("HTTP fallback answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexHttpOnlyTransportSkipsWebSocket()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            new InvalidOperationException("WebSocket should not be used."));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-http-only",
                    modelId: "gpt-5.3-codex",
                    text: "HTTP answer.",
                    reasoningText: "Stayed on HTTP.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        _ = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(0, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexSlowResponseDoesNotPublishPendingStatus()
    {
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionUpdates = new List<AgentTurnSessionUpdate>();
        var responsesClient = new DelayedOpenAIResponseClient(
            releaseResponse.Task,
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-slow",
                    modelId: "gpt-5.3-codex",
                    text: "Slow answer."),
            ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var turnTask = executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            });

        releaseResponse.SetResult();

        var response = await turnTask.ConfigureAwait(false);
        Assert.AreEqual("Slow answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(sessionUpdates.Any(static update =>
            update.Kind == AgentSessionUpdateKind.Info &&
            update.Message?.Contains("Waiting for ChatGPT/Codex response", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketHttpErrorsDoNotFallbackToHttp()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            new HttpRequestException("Wrapped request error.", null, HttpStatusCode.BadRequest));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "unexpected-http",
                    modelId: "gpt-5.3-codex",
                    text: "Should not be used.",
                    reasoningText: "Should not be used.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, webSocketSession.RequestCount);
        Assert.AreEqual(0, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, "rejected the request shape");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexTurnWithoutAModelIsNotSent()
    {
        var responsesClient = new RecordingOpenAIResponseClient([]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true },
        });

        // The endpoint would answer "The 'None' model is not supported": the turn says what is missing instead.
        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest() with { ModelId = null },
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(0, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, "No model is selected");
        StringAssert.Contains(exception.Failure.Message, "'codex'");
    }

    private sealed class FallbackClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    [DataRow(0, 300)]
    [DataRow(600, 600)]
    public async Task OpenAIResponses_WebSocketCooldownExpiresAfterFiveMinutesOrLongerRetryAfter(int retryAfter, int cooldown)
    {
        var clock = new FallbackClock();
        var error = new HttpRequestException("Upgrade rejected.", null, HttpStatusCode.UpgradeRequired);
        if (retryAfter != 0) error.Data["Retry-After"] = retryAfter;
        var socket = new ThrowingOpenAIResponsesWebSocketSession(error);
        var client = new RecordingOpenAIResponseClient([
            [CreateTextOnlyAssistantResponseUpdate("first", "gpt-test", "OK")],
            [CreateTextOnlyAssistantResponseUpdate("second", "gpt-test", "OK")],
            [CreateTextOnlyAssistantResponseUpdate("third", "gpt-test", "OK")],
        ]);
        await using var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => client,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(socket),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        }, timeProvider: clock);

        await SendAsync();
        clock.Now = clock.Now.AddSeconds(cooldown - 1);
        await SendAsync();
        Assert.AreEqual(1, socket.RequestCount);
        clock.Now = clock.Now.AddSeconds(1);
        await SendAsync();
        Assert.AreEqual(2, socket.RequestCount);
        Assert.AreEqual(3, client.Requests.Count);

        Task SendAsync() => executor.ExecuteTurnAsync(CreateCodexTurnRequest(), static (_, _) => ValueTask.CompletedTask);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocket426FallsBackImmediatelyToHttp()
    {
        var webSocketSession = new ThrowingOpenAIResponsesWebSocketSession(
            new HttpRequestException("Upgrade rejected.", null, HttpStatusCode.UpgradeRequired));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-http-426-fallback",
                    modelId: "gpt-5.3-codex",
                    text: "Recovered over HTTP.",
                    reasoningText: "WebSocket unavailable.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(1, webSocketSession.RequestCount);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual("Recovered over HTTP.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexWebSocketConnectionLimitWithoutHttpFallback()
    {
        var connectionLimit = new HttpRequestException("Responses websocket connection limit reached.");
        connectionLimit.Data["OpenAI.WebSocketErrorCode"] = "websocket_connection_limit_reached";
        connectionLimit.Data["Retry-After"] = TimeSpan.Zero;
        var webSocketSession = new FlakyOpenAIResponsesWebSocketSession(
            [connectionLimit],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-websocket-retried",
                    modelId: "gpt-5.3-codex",
                    text: "Retried over WebSocket.",
                    reasoningText: "Opened a fresh WebSocket.",
                    encryptedReasoning: null),
            ]);
        var responsesClient = new RecordingOpenAIResponseClient([]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(2, webSocketSession.RequestCount);
        Assert.AreEqual(0, responsesClient.Requests.Count);
        Assert.AreEqual("Retried over WebSocket.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DisposeProviderSessionClosesWebSocketSession()
    {
        var webSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-dispose",
                    modelId: "gpt-5.3-codex",
                    text: "Disposable answer.",
                    reasoningText: "Disposable reasoning.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        _ = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        await ((IAgentProviderSessionCleanup)executor).DisposeProviderSessionAsync("session-1").ConfigureAwait(false);

        Assert.AreEqual(1, webSocketSession.RequestCount);
        Assert.AreEqual(1, webSocketSession.DisposeCount);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_IdleExpiryClosesWebSocketSession()
    {
        var firstWebSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-idle-1",
                    modelId: "gpt-5.3-codex",
                    text: "First WebSocket answer.",
                    reasoningText: "First reasoning.",
                    encryptedReasoning: null),
            ],
        ]);
        var secondWebSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-idle-2",
                    modelId: "gpt-5.3-codex",
                    text: "Second WebSocket answer.",
                    reasoningText: "Second reasoning.",
                    encryptedReasoning: null),
            ],
        ]);
        var sessions = new Queue<RecordingOpenAIResponsesWebSocketSession>([firstWebSocketSession, secondWebSocketSession]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(sessions.Dequeue()),
            ResponsesStreamIdleTimeout = TimeSpan.Zero,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        _ = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        _ = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(1, firstWebSocketSession.RequestCount);
        Assert.AreEqual(1, firstWebSocketSession.DisposeCount);
        Assert.AreEqual(1, secondWebSocketSession.RequestCount);
        Assert.AreEqual(1, secondWebSocketSession.DisposeCount);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketSideChannelsDoNotPersistRawPayloads()
    {
        var webSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-side-channel",
                    modelId: "gpt-5.3-codex",
                    text: "Side channel answer."),
            ],
        ],
        [
            new OpenAIResponsesWebSocketSideChannelEvent(
                "codex.rate_limits",
                BinaryData.FromString(
                    """
                    {
                      "type": "codex.rate_limits",
                      "limit_name": "ChatGPT Plus",
                      "metered_limit_name": "gpt-5",
                      "plan_type": "plus",
                      "rate_limits": {
                        "primary": { "used_percent": 12.5, "reset_at": 1234567890, "window_minutes": 300 },
                        "secondary": { "used_percent": 3 }
                      },
                      "credits": { "has_credits": true, "unlimited": false, "balance": "42" }
                    }
                    """)),
            new OpenAIResponsesWebSocketSideChannelEvent(
                "websocket.handshake",
                BinaryData.FromString(
                    """
                    {
                      "type": "websocket.handshake",
                      "headers": {
                        "OpenAI-Model": "gpt-5.3-codex",
                        "x-models-etag": "models-etag-handshake",
                        "x-reasoning-included": "true"
                      }
                    }
                    """)),
            new OpenAIResponsesWebSocketSideChannelEvent(
                "server_model",
                BinaryData.FromString(
                    """
                    {
                      "type": "server_model",
                      "model": "gpt-5.3-codex",
                      "models_etag": "models-etag-123"
                    }
                    """)),
            new OpenAIResponsesWebSocketSideChannelEvent(
                "response.metadata",
                BinaryData.FromString(
                    """
                    {
                      "type": "response.metadata",
                      "metadata": { "openai_verification_recommendation": ["trustedAccessForCyber"] }
                    }
                    """)),
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.IsTrue(response.ProviderState.HasValue);
        var providerState = response.ProviderState.Value;
        Assert.AreEqual("response-side-channel", providerState.GetProperty("responseId").GetString());
        Assert.IsFalse(providerState.TryGetProperty("codexWebSocketSideChannels", out _));
        Assert.IsFalse(providerState.ToString().Contains("trustedAccessForCyber", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ProjectsMetadataBeforeCompletionAndPersistsOnlyAllowlistedSummary()
    {
        var completed = CreateTextOnlyAssistantResponseUpdate(
            responseId: "response-metadata",
            modelId: "gpt-5.3-codex-reroute",
            text: "Metadata answer.");
        var session = new ProtocolEventOpenAIResponsesWebSocketSession(
        [
            new CodexProtocolEvent(
                CodexProtocolTransport.WebSocket,
                Type: null,
                Update: null,
                new CodexResponseMetadata(
                    RequestId: "request-allowlisted",
                    EffectiveModel: "gpt-5.3-codex-reroute",
                    ModelsETag: "models-v3",
                    ReasoningIncluded: true,
                    SafetyBufferingTreatment: new CodexSafetyBufferingTreatment("gpt-5.3-codex-fast"),
                    RateLimits:
                    [
                        new CodexNamedRateLimitSnapshot(
                            "codex",
                            Primary: new CodexNamedRateLimitWindow(12.5, 300, DateTimeOffset.FromUnixTimeSeconds(1770000000))),
                    ])),
            new CodexProtocolEvent(
                CodexProtocolTransport.WebSocket,
                "response.metadata",
                null,
                new CodexResponseMetadata(
                    SafetyBuffering: new CodexSafetyBuffering(false, null, ["cyber"], ["user_risk"]),
                    VerificationRecommendation: "trusted_access_for_cyber",
                    TurnModeration: "{\"flagged\":true,\"secret\":\"transient-only\"}",
                    TurnState: "never-persist-turn-state")),
            CodexProtocolEventParser.Parse(CodexProtocolTransport.WebSocket,
                BinaryData.FromString("""{"type":"response.metadata","metadata":{"type":"safety_buffering_released"}}""")),
            CodexProtocolEventParser.Parse(CodexProtocolTransport.WebSocket,
                BinaryData.FromString("""{"type":"response.metadata","metadata":{"type":"future_metadata"}}""")),
            new CodexProtocolEvent(
                CodexProtocolTransport.WebSocket,
                "response.completed",
                completed,
                new CodexResponseMetadata(),
                new CodexTerminalMetadata(false)),
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(session),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask,
                (update, _) =>
                {
                    updates.Add(update);
                    return ValueTask.CompletedTask;
                })
            .ConfigureAwait(false);

        Assert.IsTrue(response.RequiresProviderFollowUp);
        Assert.AreEqual(AgentSessionUpdateKind.ModelChanged, updates[0].Kind);
        Assert.IsTrue(updates.Any(static update => update.Kind == AgentSessionUpdateKind.UsageUpdated && update.Usage is not null));
        Assert.IsTrue(updates.Any(update => update.Details?.ToString().Contains("gpt-5.3-codex-fast", StringComparison.Ordinal) == true));
        var details = Assert.IsInstanceOfType<CodexSessionUsageDetails>(response.Usage?.Details);
        Assert.AreEqual("codex", details.NamedRateLimits?[0].LimitId);
        Assert.AreEqual(13, details.RateLimits?.Primary?.UsedPercent);
        var providerState = response.ProviderState?.ToString() ?? string.Empty;
        StringAssert.Contains(providerState, "request-allowlisted");
        StringAssert.Contains(providerState, "gpt-5.3-codex-reroute");
        Assert.IsFalse(providerState.Contains("transient-only", StringComparison.Ordinal));
        Assert.IsFalse(providerState.Contains("never-persist-turn-state", StringComparison.Ordinal));
        Assert.IsFalse(providerState.Contains("authorization", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexSafetyBufferingHeadersAloneDoNotReportBufferingAndRepeatsAreDeduplicated()
    {
        static CodexProtocolEvent Event(CodexResponseMetadata metadata, string? type = null, StreamingResponseUpdate? update = null)
            => new(CodexProtocolTransport.WebSocket, type, update, metadata, type == "response.completed" ? new CodexTerminalMetadata(true) : null);

        var buffering = new CodexSafetyBuffering(false, null, ["cyber"], ["user_risk"]);
        var session = new ProtocolEventOpenAIResponsesWebSocketSession(
        [
            Event(new CodexResponseMetadata(SafetyBufferingTreatment: new CodexSafetyBufferingTreatment("gpt-5.3-codex-fast"))),
            Event(new CodexResponseMetadata(SafetyBuffering: buffering), "response.output_text.delta"),
            Event(new CodexResponseMetadata(SafetyBuffering: buffering), "response.output_text.delta"),
            Event(new CodexResponseMetadata(SafetyBuffering: buffering with { RetryModelPresent = true }), "response.output_text.delta"),
            Event(
                new CodexResponseMetadata(),
                "response.completed",
                CreateTextOnlyAssistantResponseUpdate(responseId: "response-buffered", modelId: "gpt-5.3-codex", text: "Answer.")),
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(session),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });
        var updates = new List<AgentTurnSessionUpdate>();

        await executor.ExecuteTurnAsync(
                CreateCodexTurnRequest(),
                static (_, _) => ValueTask.CompletedTask,
                (update, _) =>
                {
                    updates.Add(update);
                    return ValueTask.CompletedTask;
                })
            .ConfigureAwait(false);

        var safetyUpdates = updates
            .Where(static update => update.Message?.Contains("safety review", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.AreEqual(2, safetyUpdates.Length, "Header treatment alone must not report buffering; repeats are reported only when the retry model changes.");
        Assert.AreEqual(AgentSessionUpdateKind.Warning, safetyUpdates[0].Kind);
        StringAssert.Contains(safetyUpdates[0].Details?.ToString(), "gpt-5.3-codex-fast");
        StringAssert.Contains(safetyUpdates[0].Details?.ToString(), "cyber");
        Assert.AreEqual(AgentSessionUpdateKind.Info, safetyUpdates[1].Kind);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("priority", false)]
    [DataRow(null, true)]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketReceivesFullReconnectPayloadForContinuation(string? tier, bool persistent)
    {
        var webSocketSession = new RecordingOpenAIResponsesWebSocketSession(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-ws-live-1",
                    modelId: "gpt-5.3-codex",
                    text: "First answer.",
                    phase: "final_answer"),
            ],
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-ws-live-2",
                    modelId: "gpt-5.3-codex",
                    text: "Second answer."),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
                ServiceTier = tier,
            },
        });
        var firstUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("First prompt")]);
        var firstRequest = CreateCodexTurnRequest() with
        {
            ReasoningEffort = persistent ? AgentReasoningEffort.Persistent : null,
            ModelInfo = new AgentModelInfo("gpt-5.3-codex",
                SupportedReasoningEfforts: persistent ? [AgentReasoningEffort.Persistent] : null,
                Capabilities: new Dictionary<string, object?>
                {
                    ["serviceTiers"] = new[] { "priority" },
                    ["persistentInstructions"] = "Stable guidance",
                }),
            Conversation = [firstUserMessage],
            CanUseProviderContinuation = true,
        };

        var firstResponse = await executor.ExecuteTurnAsync(
                firstRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        var secondRequest = firstRequest with
        {
            RunId = new AgentRunId("next-run"),
            Conversation =
            [
                firstUserMessage,
                firstResponse.AssistantMessage,
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("Second prompt")]),
            ],
        };

        var secondResponse = await executor.ExecuteTurnAsync(
                secondRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        // Only the continuation sent no more than the new input: its usage may count no more than that.
        Assert.IsFalse(firstResponse.UsageIsIncremental);
        Assert.IsTrue(secondResponse.UsageIsIncremental);
        Assert.AreEqual(2, webSocketSession.Requests.Count);
        Assert.IsNull(webSocketSession.Requests[0].PreviousResponseId);
        Assert.IsNull(webSocketSession.Requests[0].ReconnectPreviousResponseId);
        Assert.AreEqual("response-ws-live-1", webSocketSession.Requests[1].PreviousResponseId);
        Assert.IsNull(webSocketSession.Requests[1].ReconnectPreviousResponseId);
        Assert.IsTrue(webSocketSession.Requests[1].ReconnectInputItemCount > webSocketSession.Requests[1].InputItemCount);
        using var reconnect = JsonDocument.Parse(ChatGptPlanRequestNormalizer.Normalize(
            BinaryData.FromString(webSocketSession.SerializedReconnectRequests.Last()), isHttp: false));
        var assistant = reconnect.RootElement.GetProperty("input").EnumerateArray().Single(item => item.GetProperty("role").ValueEquals("assistant"));
        Assert.AreEqual("final_answer", assistant.GetProperty("phase").GetString());
        if (persistent)
        {
            StringAssert.Contains(webSocketSession.SerializedRequests[0], "Stable guidance");
            Assert.IsFalse(webSocketSession.SerializedRequests[1].Contains("Stable guidance", StringComparison.Ordinal));
            StringAssert.Contains(webSocketSession.SerializedRequests[1], "Current UTC time");
            StringAssert.Contains(webSocketSession.SerializedReconnectRequests.Last(), "Stable guidance");
        }
        foreach (var payload in webSocketSession.SerializedRequests.Concat(webSocketSession.SerializedReconnectRequests))
        {
            using var document = JsonDocument.Parse(payload);
            Assert.AreEqual(tier is not null, document.RootElement.TryGetProperty("service_tier", out var serviceTier));
            if (tier is not null)
            {
                Assert.AreEqual("priority", serviceTier.GetString());
            }
            Assert.IsTrue(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        }
    }

    [TestMethod]
    public async Task Persistent_WebSocketContinuesAToolCallButNotAnEffortChange()
    {
        var tool = new ResponseResult { Id = "tool", CreatedAt = DateTimeOffset.UtcNow, Model = "astra" };
        tool.OutputItems.Add(ResponseItem.CreateFunctionCallItem("call-1", "inspect_file", BinaryData.FromString("{}")));
        var socket = new RecordingOpenAIResponsesWebSocketSession(
        [
            [CreateCompletedUpdate(tool)],
            [CreateTextOnlyAssistantResponseUpdate("done", "astra", "Done")],
            [CreateTextOnlyAssistantResponseUpdate("ordinary", "astra", "OK")],
            [CreateTextOnlyAssistantResponseUpdate("back", "astra", "Back")],
        ]);
        await using var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(socket),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
        });
        var request = CreateCodexTurnRequest() with
        {
            ModelId = "astra",
            CanUseProviderContinuation = true,
            ReasoningEffort = AgentReasoningEffort.Persistent,
            ModelInfo = new AgentModelInfo("astra", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Persistent]),
        };
        var first = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        request = request with
        {
            Conversation = [.. request.Conversation, first.AssistantMessage, new AgentConversationMessage(AgentConversationRole.Tool,
                [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]))])],
        };
        var answer = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        Assert.AreEqual("tool", socket.Requests[1].PreviousResponseId);
        Assert.AreEqual(1, socket.Requests[1].InputItemCount);
        StringAssert.Contains(socket.SerializedRequests[1], "function_call_output");
        Assert.IsFalse(socket.SerializedRequests[1].Contains("persistent_mode", StringComparison.Ordinal));
        var index = 2;
        foreach (var effort in new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Persistent })
        {
            request = request with
            {
                RunId = new AgentRunId($"run-{index}"),
                ReasoningEffort = effort,
                Conversation = [.. request.Conversation, answer.AssistantMessage,
                    new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Next")])],
            };
            answer = await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
            Assert.IsNull(socket.Requests[index].PreviousResponseId);
            var payload = socket.SerializedRequests[index++];
            Assert.AreEqual(effort == AgentReasoningEffort.Persistent, payload.Contains("persistent_mode", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexWebSocketFallbackUsesFullContextWithoutPreviousResponseId()
    {
        var webSocketSession = new SecondRequestThrowingOpenAIResponsesWebSocketSession(
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-ws-fallback-live-1",
                    modelId: "gpt-5.3-codex",
                    text: "First answer."),
            ],
            WithZeroRetryAfter(new HttpRequestException("WebSocket failed before streaming.")));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-http-fallback-live-2",
                    modelId: "gpt-5.3-codex",
                    text: "Second answer."),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(webSocketSession),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "websocket_with_http_fallback",
            },
        });
        var firstUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("First prompt")]);
        var firstRequest = CreateCodexTurnRequest() with
        {
            Conversation = [firstUserMessage],
            CanUseProviderContinuation = true,
        };

        var firstResponse = await executor.ExecuteTurnAsync(
                firstRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        var secondRequest = CreateCodexTurnRequest() with
        {
            CanUseProviderContinuation = true,
            Conversation =
            [
                firstUserMessage,
                firstResponse.AssistantMessage,
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("Second prompt")]),
            ],
        };

        var secondResponse = await executor.ExecuteTurnAsync(
                secondRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.IsFalse(secondResponse.UsageIsIncremental);
        Assert.AreEqual(7, webSocketSession.Requests.Count);
        Assert.AreEqual("response-ws-fallback-live-1", webSocketSession.Requests[1].PreviousResponseId);
        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.IsNull(responsesClient.Requests[0].Options.PreviousResponseId);
        Assert.IsTrue(responsesClient.Requests[0].InputItems.Count > 1);
        StringAssert.Contains(responsesClient.Requests[0].SerializedOptions, "First prompt");
        StringAssert.Contains(responsesClient.Requests[0].SerializedOptions, "First answer.");
        StringAssert.Contains(responsesClient.Requests[0].SerializedOptions, "Second prompt");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_CodexHttpTransportReplaysFullContextWithoutPreviousResponseId()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-live-1",
                    modelId: "gpt-5.3-codex",
                    text: "First answer."),
            ],
            [
                CreateTextOnlyAssistantResponseUpdate(
                    responseId: "response-live-2",
                    modelId: "gpt-5.3-codex",
                    text: "Second answer."),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var firstUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("First prompt")]);
        var firstRequest = CreateCodexTurnRequest() with
        {
            Conversation = [firstUserMessage],
            CanUseProviderContinuation = true,
        };

        var firstResponse = await executor.ExecuteTurnAsync(
                firstRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);
        var secondRequest = CreateCodexTurnRequest() with
        {
            CanUseProviderContinuation = true,
            Conversation =
            [
                firstUserMessage,
                firstResponse.AssistantMessage,
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("Second prompt")]),
            ],
        };

        _ = await executor.ExecuteTurnAsync(
                secondRequest,
                static (_, _) => ValueTask.CompletedTask)
            .ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.IsNull(responsesClient.Requests[0].Options.PreviousResponseId);
        Assert.IsNull(responsesClient.Requests[1].Options.PreviousResponseId);
        Assert.IsTrue(responsesClient.Requests[1].InputItems.Count > 1);
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First prompt");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "First answer.");
        StringAssert.Contains(responsesClient.Requests[1].SerializedOptions, "Second prompt");
    }

    [TestMethod]
    public void CodexSubscriptionDiagnostics_EmitOnlySanitizedRequestShape()
    {
        var provider = new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            BaseUri = new Uri("https://api.openai.com/v1?access_token=secret"),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        };
        var request = CreateCodexTurnRequest() with
        {
            Conversation =
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("do not log this prompt")]),
            ],
        };

        var message = OpenAICodexSubscriptionDiagnostics.CreateRequestShape(
            provider,
            request,
            retryCount: 2,
            eventName: "retry",
            responseId: "response-1",
            httpStatus: HttpStatusCode.TooManyRequests,
            errorType: "HttpRequestException");

        StringAssert.Contains(message, "provider=codex");
        StringAssert.Contains(message, "endpoint=api.openai.com/v1");
        StringAssert.Contains(message, "session=session-1");
        StringAssert.Contains(message, "run=run-1");
        StringAssert.Contains(message, "retry=2");
        StringAssert.Contains(message, "response=response-1");
        StringAssert.Contains(message, "http=429");
        StringAssert.Contains(message, "errorType=HttpRequestException");
        Assert.IsFalse(message.Contains("access_token", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(message.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(message.Contains("do not log this prompt", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesModelProviderRuntime_CodexTokensAreNotStoredInSessionHistory()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileOpenAICodexSubscriptionCredentialStore(temp.Path);
        await store.SaveAsync(
                "codex",
                new OpenAICodexSubscriptionCredential
                {
                    ClientId = "oaiapp_test",
                    Subject = "subject",
                    Scopes = [OpenAICodexSubscriptionOAuthDefaults.DirectTokenScope, "resource.invoke"],
                    AccessToken = "access-token-should-not-appear",
                    RefreshToken = "refresh-token-should-not-appear",
                    IdToken = "id-token-should-not-appear",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    AccountId = "acct_123",
                })
            .ConfigureAwait(false);
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-token-history",
                    modelId: "gpt-5.3-codex",
                    text: "Answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);

        await using var providerRuntime = new OpenAIResponsesModelProviderRuntime(new OpenAIResponsesModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new OpenAIProviderOptions
                {
                    ProviderKey = "codex",
                    IsDefault = true,
                    ResponsesClientFactory = _ => responsesClient,
                    CodexSubscription = new OpenAICodexSubscriptionOptions
                    {
                        Experimental = true,
                        ResponseTransport = "http",
                        ModelDiscovery = "static",
                    },
                    ModelListAsync = static _ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
                    [
                        new AgentModelInfo("gpt-5.3-codex", DisplayName: "GPT Codex"),
                    ]),
                },
            },
        });

        await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            Model = "gpt-5.3-codex",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }).ConfigureAwait(false);

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Hello")]),
        }).ConfigureAwait(false);

        var sessionsRoot = Path.Combine(temp.Path, "sessions");
        var sessionHistory = string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories)
                .Select(File.ReadAllText));
        Assert.IsFalse(sessionHistory.Contains("access-token-should-not-appear", StringComparison.Ordinal));
        Assert.IsFalse(sessionHistory.Contains("refresh-token-should-not-appear", StringComparison.Ordinal));
        Assert.IsFalse(sessionHistory.Contains("id-token-should-not-appear", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_TranslatesCodexRateLimitErrors()
    {
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new ThrowingOpenAIResponseClient(
                new HttpRequestException("Too many requests.", null, HttpStatusCode.TooManyRequests)),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var request = CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with
            {
                ProtocolFamily = "codex",
                ProviderKey = "codex",
                DisplayName = "Codex",
            },
            ModelId = "gpt-5.3-codex",
        };

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        StringAssert.Contains(exception.Failure.Message, "rate limit");
        StringAssert.Contains(exception.Failure.Message, "Retry");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_TranslatesCodexAuthErrors()
    {
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new ThrowingOpenAIResponseClient(
                new HttpRequestException("Unauthorized.", null, HttpStatusCode.Unauthorized)),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var request = CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with
            {
                ProtocolFamily = "codex",
                ProviderKey = "codex",
                DisplayName = "Codex",
            },
            ModelId = "gpt-5.3-codex",
        };

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        StringAssert.Contains(exception.Failure.Message, "re-authentication");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_TranslatesCodexHttpErrors()
    {
        var cases = new (HttpStatusCode StatusCode, string Expected)[]
        {
            (HttpStatusCode.Forbidden, "account, workspace, plan, or policy"),
            (HttpStatusCode.TooManyRequests, "rate limit"),
            (HttpStatusCode.ServiceUnavailable, "temporarily unavailable"),
            (HttpStatusCode.BadRequest, "request shape"),
        };

        foreach (var testCase in cases)
        {
            var exceptionToThrow = new HttpRequestException(
                testCase.StatusCode.ToString(),
                null,
                testCase.StatusCode);
            exceptionToThrow.Data["Retry-After"] = TimeSpan.Zero;
            var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
            {
                ProviderKey = "codex",
                ResponsesClientFactory = _ => new ThrowingOpenAIResponseClient(exceptionToThrow),
                CodexSubscription = new OpenAICodexSubscriptionOptions
                {
                    Experimental = true,
                    ResponseTransport = "http",
                },
            });

            var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                    () => executor.ExecuteTurnAsync(
                        CreateCodexTurnRequest(),
                        static (_, _) => ValueTask.CompletedTask))
                .ConfigureAwait(false);

            StringAssert.Contains(exception.Failure.Message, testCase.Expected);
        }
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_TranslatesCodexProtocolDriftErrors()
    {
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([[]]),
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        StringAssert.Contains(exception.Failure.Message, "ended prematurely");
        StringAssert.Contains(exception.Failure.Message, "terminal response");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RefreshesCodexCredentialOnceAfterUnauthorized()
    {
        var unauthorized = new HttpRequestException("Unauthorized.", null, HttpStatusCode.Unauthorized);
        var responsesClient = new FlakyOpenAIResponseClient(
            [unauthorized],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-after-refresh",
                    modelId: "gpt-5.3-codex",
                    text: "Authorized answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ]);
        var refreshCount = 0;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscriptionCredentialRefreshAsync = _ =>
            {
                refreshCount++;
                return ValueTask.CompletedTask;
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(1, refreshCount);
        Assert.AreEqual(2, responsesClient.RequestCount);
        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Authorized answer.", text);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RefreshesCodexCredentialOnlyOnceAfterUnauthorized()
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [
                new HttpRequestException("Unauthorized once.", null, HttpStatusCode.Unauthorized),
                new HttpRequestException("Unauthorized twice.", null, HttpStatusCode.Unauthorized),
            ],
            []);
        var refreshCount = 0;
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscriptionCredentialRefreshAsync = _ =>
            {
                refreshCount++;
                return ValueTask.CompletedTask;
            },
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, refreshCount);
        Assert.AreEqual(2, responsesClient.RequestCount);
        StringAssert.Contains(exception.Failure.Message, "re-authentication");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexTransientErrorsWithinBudget()
    {
        var transient = new HttpRequestException("Service unavailable.", null, HttpStatusCode.ServiceUnavailable);
        transient.Data["Retry-After"] = TimeSpan.Zero;
        var responsesClient = new FlakyOpenAIResponseClient(
            [transient],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-retried",
                    modelId: "gpt-5.3-codex",
                    text: "Retried answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Retried answer.", text);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexResponseFailedServerOverloadedBeforeVisibleOutput()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateFailedResponseUpdate("response-overloaded", "gpt-5.3-codex", "server_overloaded", "Server overloaded.")],
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-retried",
                    modelId: "gpt-5.3-codex",
                    text: "Retried answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Retried answer.", text);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexUnknownStreamErrorBeforeVisibleOutput()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateErrorResponseUpdate(null, "Please try again in 0ms.")],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-5.3-codex", "Retried answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual(AgentSessionUpdateKind.Reconnecting, sessionUpdates.Single().Kind);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    [DataRow("invalid_prompt")]
    [DataRow("subscription_sharing_user_not_eligible")]
    [DataRow("subscription_sharing_usage_limit_exceeded")]
    [DataRow("subscription_sharing_unsupported_capability")]
    [DataRow("subscription_sharing_route_not_supported")]
    [DataRow("subscription_sharing_invalid_user")]
    [DataRow("chatpass_v2_scope_not_authorized")]
    [DataRow("chatpass_v2_invalid_authorization_context")]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexFatalStreamError(string errorCode)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateErrorResponseUpdate(errorCode, "The request was rejected.")],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-5.3-codex", "Unexpected.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, errorCode);
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_ReadsTheNestedErrorOfAStreamErrorEvent()
    {
        // The shape of the ChatGPT plan route and of the Codex backend: the SDK sees no top-level code nor message.
        var update = (StreamingResponseErrorUpdate)CreateNestedErrorResponseUpdate("cyber_policy", "This request was flagged.", status: 400, type: "invalid_request_error");
        Assert.IsTrue(string.IsNullOrEmpty(update.Message));

        var exception = OpenAIResponsesTurnExecutor.CreateStreamErrorException(update);

        StringAssert.Contains(exception.Message, "cyber_policy");
        StringAssert.Contains(exception.Message, "This request was flagged.");
        StringAssert.Contains(exception.Message, "HTTP 400");
        Assert.AreEqual("cyber_policy", exception.Data[AgentErrorData.Code]);
        Assert.AreEqual("invalid_request_error", exception.Data[AgentErrorData.Type]);
        Assert.AreEqual("400", exception.Data[AgentErrorData.HttpStatus]);
        StringAssert.Contains((string)exception.Data[AgentErrorData.Payload]!, "\"cyber_policy\"");
    }

    // Azure OpenAI nests the error with a null code: its `type` is what says the service failed.
    [TestMethod]
    [DataRow("""{"type":"error","error":{"type":"server_error","code":null,"message":"The model was unable to complete inference due to an internal error.","param":null},"sequence_number":7}""")]
    [DataRow("""{"type":"error","code":"server_error","message":"The model was unable to complete inference due to an internal error.","param":null,"sequence_number":7}""")]
    public void OpenAIResponsesTurnExecutor_ReportsAServerErrorOfTheStreamAsUnavailable(string payload)
    {
        var exception = OpenAIResponsesTurnExecutor.CreateStreamErrorException(
            (StreamingResponseErrorUpdate)DeserializeStreamingResponseUpdate(payload));

        Assert.AreEqual(
            "server_error: The model was unable to complete inference due to an internal error.",
            exception.Message);
        Assert.AreEqual(AgentFailureKind.Unavailable, OpenAIResponsesTurnExecutor.ClassifyFailure(exception)?.Kind);
    }

    // Azure OpenAI reports a throttle or an outage as an `error` event of a stream that started with HTTP 200: an
    // API-key provider asks again while nothing of the attempt reached the session.
    [TestMethod]
    [DataRow("rate_limit_exceeded", null, "Requests to the Responses API have exceeded the token rate limit of your current pricing tier.")]
    [DataRow("rate_limit_exceeded", null, "Requests to the Responses API have exceeded the token rate limit. Please retry after 0.01 seconds.")]
    [DataRow("429", null, "Too many requests.")]
    [DataRow("429", null, "Requests to the Responses Operation have exceeded token rate limit of your current AIServices S0 pricing tier. Please retry after 0.01 seconds. Please go here: https://aka.ms/oai/quotaincrease if you would like to further increase the default rate limit.")]
    [DataRow(null, "server_error", "The model was unable to complete inference due to an internal error.")]
    public async Task OpenAIResponsesTurnExecutor_RetriesAThrottledOrUnavailableStreamOfAnApiKeyProvider(string? code, string? type, string message)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateNestedErrorResponseUpdate(code, message, type: type)],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-test", "Retried answer.")],
        ]);
        var executor = CreateApiKeyExecutor(responsesClient);
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        var reconnect = sessionUpdates.Single();
        Assert.AreEqual(AgentSessionUpdateKind.Reconnecting, reconnect.Kind);
        StringAssert.EndsWith(reconnect.Message, "1/5");
        Assert.IsFalse(reconnect.Message.Contains("Codex", StringComparison.Ordinal), reconnect.Message);
        Assert.AreEqual("azure", reconnect.Details!.Value.GetProperty("provider").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_FailsWithTheStreamErrorOnceTheRetriesOfAnApiKeyProviderAreSpent()
    {
        const string message = "Requests have exceeded the token rate limit. Please retry after 0.001 seconds.";
        var responsesClient = new RecordingOpenAIResponseClient(
            Enumerable.Range(0, 7)
                .Select(static _ => (IReadOnlyList<StreamingResponseUpdate>)[CreateNestedErrorResponseUpdate("rate_limit_exceeded", message)])
                .ToArray());
        var executor = CreateApiKeyExecutor(responsesClient);

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(6, responsesClient.Requests.Count);
        Assert.AreEqual($"rate_limit_exceeded: {message}", exception.Failure.Message);
        Assert.AreEqual(AgentFailureKind.RateLimited, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryAStreamErrorOfAnApiKeyProviderAfterOutput()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [
                CreateOutputTextDeltaUpdate("msg-1", "Partial "),
                CreateNestedErrorResponseUpdate(null, "The model was unable to complete inference due to an internal error.", type: "server_error"),
            ],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-test", "Unexpected.")],
        ]);
        var executor = CreateApiKeyExecutor(responsesClient);

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual(AgentFailureKind.Unavailable, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    [DataRow("insufficient_quota", "You exceeded your current quota.", AgentFailureKind.QuotaExhausted)]
    [DataRow("rate_limit_exceeded", "Requests have exceeded the token rate limit. Please retry after 120 seconds.", AgentFailureKind.RateLimited)]
    [DataRow("user_weekly_rate_limited", "You have reached your weekly rate limit.", AgentFailureKind.RateLimited)]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryAStreamErrorOfAnApiKeyProviderThatWillNotPassSoon(
        string code,
        string message,
        AgentFailureKind expected)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateNestedErrorResponseUpdate(code, message)],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-test", "Unexpected.")],
        ]);
        var executor = CreateApiKeyExecutor(responsesClient);

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual(expected, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    [DataRow("api_key_spend_limit_exceeded", AgentFailureKind.QuotaExhausted)]
    [DataRow("flex_unavailable", AgentFailureKind.Unavailable)]
    [DataRow("audio_too_large", AgentFailureKind.Other)]
    [DataRow("audio_too_short", AgentFailureKind.Other)]
    [DataRow("invalid_audio", AgentFailureKind.Other)]
    [DataRow("invalid_audio_data", AgentFailureKind.Other)]
    [DataRow("invalid_audio_format", AgentFailureKind.Other)]
    [DataRow("missing_audio_sample_rate", AgentFailureKind.Other)]
    public async Task OpenAIResponses_DeterministicErrorsAreNotRetriedAcrossTransports(string code, AgentFailureKind expected)
    {
        const string message = "Rejected.";
        var payload = $$$"""{"type":"error","status":429,"error":{"code":"{{{code}}}","message":"Rejected."}}""";
        var handler = new SequenceHttpMessageHandler(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        await CheckAsync(new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai", ApiKey = "test-key", HttpClient = http,
        }), CreateTurnRequest());
        Assert.AreEqual(1, handler.Requests);

        foreach (var update in new[] { CreateNestedErrorResponseUpdate(code, message), CreateFailedResponseUpdate("failed", "gpt-test", code, message) })
        {
            var client = new RecordingOpenAIResponseClient([[update], [CreateTextOnlyAssistantResponseUpdate("unexpected", "gpt-test", "Unexpected")]]);
            await CheckAsync(CreateApiKeyExecutor(client), CreateTurnRequest());
            Assert.AreEqual(1, client.Requests.Count);
        }

        using var json = JsonDocument.Parse(payload);
        var socket = new ThrowingOpenAIResponsesWebSocketSession(OpenAICodexSubscriptionWebSocketSession.CreateWrappedWebSocketErrorException(json.RootElement, payload));
        await CheckAsync(new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => new RecordingOpenAIResponseClient([]),
            ResponsesWebSocketSessionFactory = _ => ValueTask.FromResult<IOpenAIResponsesWebSocketSession>(socket),
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "websocket_with_http_fallback" },
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        }), CreateCodexTurnRequest());
        Assert.AreEqual(1, socket.RequestCount);

        async Task CheckAsync(OpenAIResponsesTurnExecutor executor, AgentTurnRequest request)
        {
            await using var disposable = executor;
            var failure = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask));
            Assert.AreEqual(expected, failure.Failure.Failure?.Kind, failure.Message);
        }
    }

    [TestMethod]
    public async Task OpenAIResponses_CombinedAudioLimitFromHttpRebuildsTheRequest()
    {
        var handler = new SequenceHttpMessageHandler(
            () => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":"audio_too_large","message":"The combined audio input is too large."}}""", Encoding.UTF8, "application/json"),
            },
            () => CreateSseResponse("""
                data: {"type":"response.completed","sequence_number":1,"response":{"id":"resp_1","object":"response","created_at":1,"model":"gpt-test","status":"completed","output":[{"type":"message","id":"msg","role":"assistant","status":"completed","content":[{"type":"output_text","text":"OK","annotations":[]}]}]}}


                """));
        using var http = new HttpClient(handler);
        var inputs = new List<string>();
        await using var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai", ApiKey = "test-key", HttpClient = http,
            ResponsesRequestCustomizer = context => inputs.Add(SerializeModel(context.Options)),
        });
        var request = CreateTurnRequest() with
        {
            Conversation =
            [
                new(AgentConversationRole.User, [new AgentMessagePart.Data("AQID", "audio/mp3")]),
                new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("OK")]),
                new(AgentConversationRole.User, [new AgentMessagePart.Data("BAUG", "audio/wav")]),
                new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("OK")]),
                new(AgentConversationRole.User, [new AgentMessagePart.Text("Summarize")]),
            ],
        };

        await executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        Assert.AreEqual(2, handler.Requests);
        StringAssert.Contains(inputs[0], "AQID");
        Assert.IsFalse(inputs[1].Contains("AQID", StringComparison.Ordinal));
        StringAssert.Contains(inputs[1], "BAUG");
    }

    [TestMethod]
    [DataRow(true, true, true, 2)]
    [DataRow(true, true, false, 2)]
    [DataRow(false, true, false, 1)]
    [DataRow(true, false, false, 1)]
    public async Task OpenAIResponses_CombinedAudioRetryOnlyPrunesHistoryOnce(bool withHistory, bool combined, bool success, int expectedRequests)
    {
        var message = combined ? "The combined audio input is too large." : "The combined audio input is too large. Try a shorter recording.";
        var failure = CreateNestedErrorResponseUpdate("audio_too_large", message);
        var client = new RecordingOpenAIResponseClient([
            [success ? CreateFailedResponseUpdate("failed", "gpt-test", "audio_too_large", message) : failure],
            [success ? CreateTextOnlyAssistantResponseUpdate("ok", "gpt-test", "OK") : failure],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => client,
            ResponsesRequestCustomizer = static context => context.Options.PreviousResponseId = "previous",
        });
        var conversation = new List<AgentConversationMessage>();
        if (withHistory)
        {
            conversation.Add(new(AgentConversationRole.User, [new AgentMessagePart.Text("Remember"), new AgentMessagePart.Data("AQID", "audio/wav")]));
            conversation.Add(new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("OK")]));
        }

        conversation.Add(new(AgentConversationRole.User, [new AgentMessagePart.Data("BAUG", "audio/mpeg")]));
        var request = CreateTurnRequest() with { Conversation = conversation, CanUseProviderContinuation = true };
        var task = executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask);
        if (success)
        {
            await task;
        }
        else
        {
            await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => task);
        }

        Assert.AreEqual(expectedRequests, client.Requests.Count);
        if (expectedRequests == 2)
        {
            Assert.AreEqual("previous", client.Requests[0].Options.PreviousResponseId);
            StringAssert.Contains(client.Requests[0].SerializedOptions, "AQID");
            var retry = client.Requests[1];
            Assert.IsNull(retry.Options.PreviousResponseId);
            Assert.IsFalse(retry.SerializedOptions.Contains("previous_response_id", StringComparison.Ordinal));
            Assert.IsFalse(retry.SerializedOptions.Contains("AQID", StringComparison.Ordinal));
            StringAssert.Contains(retry.SerializedOptions, "Remember");
            StringAssert.Contains(retry.SerializedOptions, "BAUG");
            Assert.IsInstanceOfType<AgentMessagePart.Data>(conversation[0].Parts[1]);
        }
    }

    private static OpenAIResponsesTurnExecutor CreateApiKeyExecutor(ResponsesClient responsesClient)
        => new(new OpenAIProviderOptions
        {
            ProviderKey = "azure",
            ResponsesClientFactory = _ => responsesClient,
        });

    // What the SDK throws when the name of the endpoint does not resolve, or nothing listens: no HTTP status.
    private static ClientResultException CreateConnectionFailure(HttpRequestError error, SocketError socketError)
        => new(
            "No such host is known. (api.openai.com:443)",
            response: null,
            new HttpRequestException(error, "No such host is known. (api.openai.com:443)", new SocketException((int)socketError)));

    [TestMethod]
    [DataRow(HttpRequestError.NameResolutionError, SocketError.HostNotFound)]
    [DataRow(HttpRequestError.ConnectionError, SocketError.ConnectionRefused)]
    [DataRow(HttpRequestError.ConnectionError, SocketError.ConnectionReset)]
    [DataRow(HttpRequestError.SecureConnectionError, SocketError.Success)]
    public async Task OpenAIResponsesTurnExecutor_AnApiKeyTurnAsksAgainUntilTheConnectionComesBack(HttpRequestError error, SocketError socketError)
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [CreateConnectionFailure(error, socketError), CreateConnectionFailure(error, socketError), CreateConnectionFailure(error, socketError)],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-test", "Retried answer.")]);
        var delays = new List<TimeSpan>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(4, responsesClient.RequestCount);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) }, delays);
        Assert.AreEqual(3, sessionUpdates.Count);
        Assert.IsTrue(sessionUpdates.All(static update => update.Kind == AgentSessionUpdateKind.Reconnecting));
        Assert.AreEqual("The connection to the provider failed: reconnecting to the provider in 2 s... 1/6", sessionUpdates[0].Message);
        Assert.AreEqual("openai", sessionUpdates[0].Details!.Value.GetProperty("provider").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AnApiKeyTurnWaitsOverAMinute_ThenFailsWithTheConnectionError()
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            Enumerable.Range(0, 10).Select(static _ => (Exception)CreateConnectionFailure(HttpRequestError.NameResolutionError, SocketError.HostNotFound)).ToArray(),
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-test", "Unexpected.")]);
        var delays = new List<TimeSpan>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(7, responsesClient.RequestCount);
        CollectionAssert.AreEqual(new[] { 2, 4, 8, 16, 30, 30 }, delays.Select(static delay => (int)delay.TotalSeconds).ToArray());
        Assert.IsTrue(delays.Sum(static delay => delay.TotalSeconds) > 60);
        StringAssert.Contains(exception.Failure.Message, "No such host is known");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AnApiKeyStreamThatEndsBeforeItsResponse_IsAskedAgain()
    {
        var responsesClient = new PartiallyFailingThenSuccessOpenAIResponseClient(
            CreateCreatedResponseUpdate("response-started", "gpt-test"),
            CreatePrematureResponseEndException(),
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-test", "Retried answer.")]);
        var delays = new List<TimeSpan>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(2) }, delays);
        var reconnect = sessionUpdates.Single();
        Assert.AreEqual("The response of the provider was cut off: reconnecting to the provider in 2 s... 1/6", reconnect.Message);
        Assert.AreEqual("stream_closed_before_terminal", reconnect.Details!.Value.GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_AnApiKeyStreamThatEndsWithNothing_IsAskedAgain()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-test", "Retried answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        });

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    // Cloudflare, in front of api.openai.com, answers 520-524 when it cannot reach OpenAI: the SDK does not retry them.
    [TestMethod]
    [DataRow(520)]
    [DataRow(522)]
    [DataRow(524)]
    public async Task OpenAIResponsesTurnExecutor_AnApiKeyTurnAsksAgainAfterACloudflareStatus(int status)
    {
        const string message = """{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Answered.","annotations":[]}]}""";
        var handler = new SequenceHttpMessageHandler(
            () => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent($"error code: {status}") },
            () =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"data: {{\"type\":\"response.output_item.done\",\"sequence_number\":0,\"output_index\":0,\"item\":{message}}}\n\n" +
                        $"data: {{\"type\":\"response.completed\",\"sequence_number\":1,\"response\":{{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"model\":\"gpt-test\",\"status\":\"completed\",\"output\":[{message}]}}}}\n\n"),
                };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return response;
            });
        using var httpClient = new HttpClient(handler);
        var delays = new List<TimeSpan>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ApiKey = "test-key",
            BaseUri = new Uri("https://api.openai.com/v1"),
            HttpClient = httpClient,
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, handler.Requests);
        Assert.AreEqual("Answered.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(2) }, delays);
        var reconnect = sessionUpdates.Single(static update => update.Kind == AgentSessionUpdateKind.Reconnecting);
        Assert.AreEqual($"The gateway of the provider failed (HTTP {status}): reconnecting to the provider in 2 s... 1/6", reconnect.Message);
        Assert.AreEqual("gateway_error", reconnect.Details!.Value.GetProperty("reason").GetString());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, "Incorrect API key provided.")]
    [DataRow(HttpStatusCode.BadRequest, "Invalid value for 'input'.")]
    [DataRow(HttpStatusCode.TooManyRequests, "You exceeded your current quota (insufficient_quota).")]
    public async Task OpenAIResponsesTurnExecutor_AnAnswerOfTheEndpointIsNotAConnectionFailure(HttpStatusCode status, string message)
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [new HttpRequestException(HttpRequestError.Unknown, message, inner: null, status)],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-test", "Unexpected.")]);
        var delays = new List<TimeSpan>();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
        });

        _ = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
        Assert.AreEqual(0, delays.Count);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_TheWaitForTheConnectionEndsWithTheTurn()
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [CreateConnectionFailure(HttpRequestError.NameResolutionError, SocketError.HostNotFound)],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-test", "Unexpected.")]);
        using var turn = new CancellationTokenSource();
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "openai",
            ResponsesClientFactory = _ => responsesClient,
            RetryDelayAsync = async (delay, cancellationToken) =>
            {
                // The user stops the turn during the wait.
                await turn.CancelAsync().ConfigureAwait(false);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            },
        });

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
                () => executor.ExecuteTurnAsync(
                    CreateTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask,
                    turn.Token))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_SaysAnErrorEventCarriedNothing()
    {
        var exception = OpenAIResponsesTurnExecutor.CreateStreamErrorException(
            (StreamingResponseErrorUpdate)DeserializeStreamingResponseUpdate("""{"type":"error","sequence_number":0}"""));

        StringAssert.Contains(exception.Message, "without a code or a message");
        StringAssert.Contains((string)exception.Data[AgentErrorData.Payload]!, "\"type\":\"error\"");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexNestedFatalStreamError()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateNestedErrorResponseUpdate("cyber_policy", "This request was flagged.", status: 400)],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-5.3-codex", "Unexpected.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, "cyber_policy");
        StringAssert.Contains(exception.Failure.Message, "This request was flagged.");
        var data = AgentExceptionInfo.FromException(exception).CollectData();
        Assert.AreEqual("cyber_policy", data[AgentErrorData.Code]);
        Assert.AreEqual("1", data[AgentErrorData.Attempts]);
        Assert.AreEqual("http", data[AgentErrorData.Transport]);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexNestedServerErrorAndReportsIt()
    {
        var failure = CreateNestedErrorResponseUpdate("server_error", "An error occurred while processing your request. Please try again in 0ms.");
        var responsesClient = new RecordingOpenAIResponseClient([[failure], [failure], [failure], [failure], [failure], [failure]]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask,
                    (update, _) =>
                    {
                        sessionUpdates.Add(update);
                        return ValueTask.CompletedTask;
                    }))
            .ConfigureAwait(false);

        Assert.AreEqual(6, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, "server_error");
        StringAssert.Contains(exception.Failure.Message, "An error occurred while processing your request.");
        Assert.AreEqual(AgentFailureKind.Unavailable, exception.Failure.Failure?.Kind);
        Assert.AreEqual("6", AgentExceptionInfo.FromException(exception).CollectData()[AgentErrorData.Attempts]);
        // Each retry says what failed, for the journal.
        var retry = sessionUpdates.First(static update => update.Kind == AgentSessionUpdateKind.Reconnecting);
        Assert.AreEqual("server_error", retry.Details!.Value.GetProperty("providerCode").GetString());
        StringAssert.Contains(retry.Details.Value.GetProperty("error").GetString(), "An error occurred while processing your request.");
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexResponseFailedUnknownErrorBeforeVisibleOutput()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateFailedResponseUpdate("response-unknown", "gpt-5.3-codex", "unknown_error", "Unknown service error. Please try again in 0ms.")],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-5.3-codex", "Retried answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexIncompleteResponseEvenWithOutputItems()
    {
        var incompleteResponse = new ResponseResult
        {
            Id = "response-incomplete",
            CreatedAt = DateTimeOffset.UtcNow,
            Model = "gpt-5.3-codex",
            Status = ResponseStatus.Incomplete,
        };
        incompleteResponse.OutputItems.Add(ResponseItem.CreateAssistantMessageItem("Partial answer.", []));
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateIncompleteUpdate(incompleteResponse)],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-5.3-codex", "Retried answer.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.Requests.Count);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    [DataRow("usage_limit_reached")]
    [DataRow("subscription_sharing_usage_limit_exceeded")]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexUsageLimit429(string errorCode)
    {
        var usageLimit = new ClientResultException(
            new TestPipelineResponse(
                $$$"""
                {"error":{"code":"{{{errorCode}}}","message":"The request was rejected.","resets_at":1800000000}}
                """,
                status: 429,
                reasonPhrase: "Too Many Requests"));
        var responsesClient = new FlakyOpenAIResponseClient([usageLimit], []);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
        StringAssert.Contains(exception.Failure.Message, errorCode);
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, exception.Failure.Failure?.Kind);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), exception.Failure.Failure?.ResetsAt);
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_ClassifiesTheFailureThatEndsATurn()
    {
        static AgentFailureKind? Kind(Exception exception) => OpenAIResponsesTurnExecutor.ClassifyFailure(exception)?.Kind;

        Assert.AreEqual(AgentFailureKind.Auth, Kind(new HttpRequestException("Unauthorized.", null, HttpStatusCode.Unauthorized)));
        Assert.AreEqual(AgentFailureKind.Auth, Kind(new InvalidOperationException("ChatGPT/Codex authentication failed; re-authentication is required.")));
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, Kind(new HttpRequestException("You exceeded your current quota (insufficient_quota).", null, HttpStatusCode.TooManyRequests)));
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, Kind(new ClientResultException(new TestPipelineResponse("{\"error\":{\"code\":\"usage_not_included\"}}", status: 403, reasonPhrase: "Forbidden"))));
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, Kind(new ClientResultException(new TestPipelineResponse("{\"error\":{\"message\":\"Monthly quota exceeded\"}}", status: 402, reasonPhrase: "Payment Required"))));
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, Kind(new ClientResultException(new TestPipelineResponse("{\"error\":{\"message\":\"Payment is due.\"}}", status: 402, reasonPhrase: "Payment Required"))));
        Assert.AreEqual(AgentFailureKind.RateLimited, Kind(new HttpRequestException("Rate limit reached, slow down.", null, HttpStatusCode.TooManyRequests)));
        Assert.AreEqual(AgentFailureKind.Unavailable, Kind(new HttpRequestException("Service unavailable.", null, HttpStatusCode.ServiceUnavailable)));
        Assert.AreEqual(AgentFailureKind.Unavailable, Kind(new InvalidOperationException("wrapper", new HttpRequestException("Bad gateway.", null, HttpStatusCode.BadGateway))));
        Assert.IsNull(Kind(new HttpRequestException("Bad request.", null, HttpStatusCode.BadRequest)));

        var limited = new HttpRequestException("Too many requests.", null, HttpStatusCode.TooManyRequests);
        limited.Data["Retry-After"] = "20";
        var failure = OpenAIResponsesTurnExecutor.ClassifyFailure(limited)!;
        Assert.AreEqual(AgentFailureKind.RateLimited, failure.Kind);
        Assert.AreEqual(20, failure.RetryAfterSeconds);
    }

    [TestMethod]
    [DataRow(429, """{"error":{"message":"Your credit balance is exhausted.","type":"insufficient_quota","code":"credit_balance_exhausted"}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow(429, """{"error":{"message":"Your organization has reached its spend limit.","code":"organization_spend_limit_exceeded"}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow(429, """{"error":{"message":"The project has reached its spend limit.","code":"project_spend_limit_exceeded"}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow(429, """{"error":{"message":"The organization has reached its usage limit.","code":"organization_usage_limit_exceeded"}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow(403, """{"error":{"message":"Project `proj_x` does not have access to model `gpt-5-mini`","type":"invalid_request_error","param":null,"code":"model_not_found"}}""", AgentFailureKind.ModelUnavailable)]
    [DataRow(404, """{"error":{"message":"The model `gpt-9` does not exist or you do not have access to it.","type":"invalid_request_error","code":"model_not_found"}}""", AgentFailureKind.ModelUnavailable)]
    [DataRow(400, """{"error":{"message":"The requested model is not supported.","code":"model_not_supported","param":"model","type":"invalid_request_error"}}""", AgentFailureKind.ModelUnavailable)]
    [DataRow(429, """{"error":{"message":"Rate limit reached for gpt-5 in organization org-x on tokens per min (TPM). You can increase your rate limit by adding a payment method to your account at https://platform.openai.com/account/billing.","type":"tokens","code":"rate_limit_exceeded"}}""", AgentFailureKind.RateLimited)]
    [DataRow(401, """{"error":{"message":"Incorrect API key provided.","type":"invalid_request_error","code":"invalid_api_key"}}""", AgentFailureKind.Auth)]
    public void OpenAIResponsesTurnExecutor_ClassifiesTheCodesOfTheErrorBodyFirst(int status, string body, AgentFailureKind expected)
        => Assert.AreEqual(
            expected,
            OpenAIResponsesTurnExecutor.ClassifyFailure(new ClientResultException(new TestPipelineResponse(body, status: status, reasonPhrase: "Error")))?.Kind);

    // The weekly limit of Copilot says how long to wait: the fallback holds the provider that long, not 15 minutes.
    [TestMethod]
    public void OpenAIResponsesTurnExecutor_AWeeklyLimitOfCopilot_IsALongRateLimitWithItsWait()
    {
        var failure = OpenAIResponsesTurnExecutor.ClassifyFailure(new ClientResultException(new TestPipelineResponse(
            """{"error":{"message":"Sorry, you've exceeded your weekly rate limit. Please wait 5 hours 52 minutes before trying again or consider switching to Auto.","code":"user_weekly_rate_limited"}}""",
            status: 429,
            reasonPhrase: "Too Many Requests")))!;

        Assert.AreEqual(AgentFailureKind.RateLimited, failure.Kind);
        Assert.AreEqual(21_120, failure.RetryAfterSeconds);
        Assert.IsTrue(failure.ResetsAt > DateTimeOffset.UtcNow.AddHours(5));
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_ARateLimitWithItsWaitInTheMessage_IsAShortRateLimit()
    {
        var failure = OpenAIResponsesTurnExecutor.ClassifyFailure(new ClientResultException(new TestPipelineResponse(
            """{"error":{"message":"Rate limit reached for gpt-5 on requests per min (RPM). Please try again in 6.2s.","type":"requests","code":"rate_limit_exceeded"}}""",
            status: 429,
            reasonPhrase: "Too Many Requests")))!;

        Assert.AreEqual(AgentFailureKind.RateLimited, failure.Kind);
        Assert.AreEqual(7, failure.RetryAfterSeconds);
    }

    // A Codex 429 names the reset of the limit it hit in its body; the reset header is the one of the 5-hour window.
    [TestMethod]
    public void OpenAIResponsesTurnExecutor_ACodexUsageLimit_ResetsWhenItsBodySays()
    {
        var response = new TestPipelineResponse(
            """{"error":{"type":"usage_limit_reached","message":"The usage limit has been reached","resets_at":1800000000}}""",
            status: 429,
            reasonPhrase: "Too Many Requests");
        response.SetHeader("x-codex-primary-reset-at", "1790000000");

        var failure = OpenAIResponsesTurnExecutor.ClassifyFailure(new ClientResultException(response))!;

        Assert.AreEqual(AgentFailureKind.QuotaExhausted, failure.Kind);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), failure.ResetsAt);
    }

    // Z.ai and Alibaba answer with codes of their own, read only when the request went to them.
    [TestMethod]
    [DataRow("https://api.z.ai/api/coding/paas/v4", 429, """{"error":{"code":"1113","message":"Insufficient balance or no resource package. Please recharge."}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow("https://api.z.ai/api/coding/paas/v4", 429, """{"error":{"code":"1311","message":"The current plan does not include this model."}}""", AgentFailureKind.ModelUnavailable)]
    [DataRow("https://api.z.ai/api/coding/paas/v4", 429, """{"error":{"code":"1305","message":"The service may be temporarily overloaded, please try again later."}}""", AgentFailureKind.Unavailable)]
    [DataRow("https://open.bigmodel.cn/api/paas/v4", 429, """{"error":{"code":"1308","message":"Usage limit reached for 5 hours."}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow("https://dashscope-intl.aliyuncs.com/compatible-mode/v1", 400, """{"error":{"code":"Arrearage","message":"Access denied, please make sure your account is in good standing.","type":"Arrearage"}}""", AgentFailureKind.QuotaExhausted)]
    [DataRow("https://dashscope-intl.aliyuncs.com/compatible-mode/v1", 429, """{"error":{"code":"Throttling.RateQuota","message":"Requests rate limit exceeded, please try again later.","type":"Throttling.RateQuota"}}""", AgentFailureKind.RateLimited)]
    [DataRow("https://api.deepseek.com", 429, """{"error":{"code":"1305","message":"Too many requests."}}""", AgentFailureKind.RateLimited)]
    public void OpenAIResponsesTurnExecutor_ClassifiesTheCodesOfAProviderOfItsOwn(string baseUrl, int status, string body, AgentFailureKind expected)
        => Assert.AreEqual(
            expected,
            OpenAIResponsesTurnExecutor.ClassifyFailure(
                new ClientResultException(new TestPipelineResponse(body, status: status, reasonPhrase: "Error")),
                new Uri(baseUrl))?.Kind);

    [TestMethod]
    [DataRow("credit_balance_exhausted", AgentFailureKind.QuotaExhausted)]
    [DataRow("model_not_found", AgentFailureKind.ModelUnavailable)]
    [DataRow("user_global_rate_limited:pro_plus", AgentFailureKind.RateLimited)]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryAFailedResponseThatCannotSucceed(string code, AgentFailureKind expected)
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateFailedResponseUpdate("response-failed", "gpt-5.3-codex", code, "The request cannot be served.")],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-5.3-codex", "Unexpected.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        Assert.AreEqual(expected, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexResponseFailedUsageLimit()
    {
        var responsesClient = new RecordingOpenAIResponseClient(
        [
            [CreateFailedResponseUpdate("response-usage-limit", "gpt-5.3-codex", "usage_limit_reached", "The usage limit has been reached.")],
            [CreateTextOnlyAssistantResponseUpdate("response-should-not-run", "gpt-5.3-codex", "Unexpected.")],
        ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.Requests.Count);
        StringAssert.Contains(exception.Failure.Message, "usage_limit_reached");
        Assert.AreEqual(AgentFailureKind.QuotaExhausted, exception.Failure.Failure?.Kind);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_DoesNotRetryCodexBadRequest()
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [new HttpRequestException("Bad request.", null, HttpStatusCode.BadRequest)],
            []);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

        _ = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(
                () => executor.ExecuteTurnAsync(
                    CreateCodexTurnRequest(),
                    static (_, _) => ValueTask.CompletedTask))
            .ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexPrematureEndBeforeVisibleOutput()
    {
        var prematureEnd = CreatePrematureResponseEndException();
        prematureEnd.Data["Retry-After"] = TimeSpan.Zero;
        var responsesClient = new PartiallyFailingThenSuccessOpenAIResponseClient(
            CreateCreatedResponseUpdate(
                responseId: "response-started",
                modelId: "gpt-5.3-codex"),
            prematureEnd,
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-retried",
                    modelId: "gpt-5.3-codex",
                    text: "Retried answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var deltas = new List<AgentTurnDelta>();
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            },
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual(0, deltas.Count);
        Assert.AreEqual(1, sessionUpdates.Count);
        Assert.AreEqual(AgentSessionUpdateKind.Reconnecting, sessionUpdates[0].Kind);
        Assert.AreEqual("The response of the provider was cut off: reconnecting to ChatGPT/Codex in 1 s... 1/6", sessionUpdates[0].Message);
        var text = response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value;
        Assert.AreEqual("Retried answer.", text);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_RetriesCodexPrematureEndAfterVisibleOutputAndDiscardsDraft()
    {
        var prematureEnd = CreatePrematureResponseEndException();
        prematureEnd.Data["Retry-After"] = TimeSpan.Zero;
        var responsesClient = new PartiallyFailingThenSuccessOpenAIResponseClient(
            CreateOutputTextDeltaUpdate(itemId: "msg_1", delta: "partial"),
            prematureEnd,
            [
                CreateAssistantResponseUpdate(
                    responseId: "response-retried",
                    modelId: "gpt-5.3-codex",
                    text: "Retried answer.",
                    reasoningText: "Thinking.",
                    encryptedReasoning: null),
            ]);
        var executor = new OpenAIResponsesTurnExecutor(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });
        var deltas = new List<AgentTurnDelta>();
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            },
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual(1, deltas.Count);
        Assert.IsFalse(string.IsNullOrWhiteSpace(deltas[0].AttemptId));
        var reconnect = sessionUpdates.Single();
        Assert.AreEqual(AgentSessionUpdateKind.Reconnecting, reconnect.Kind);
        Assert.IsTrue(reconnect.Details.HasValue);
        Assert.IsTrue(reconnect.Details.Value.GetProperty("discardDraft").GetBoolean());
        Assert.AreEqual(deltas[0].AttemptId, reconnect.Details.Value.GetProperty("draftAttemptId").GetString());
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    public static IEnumerable<object[]> CutStreams =>
    [
        [CreatePrematureResponseEndException()],
        [CreateConnectionResetException()],
    ];

    // The tools of a response run after its turn returned: nothing ran of a call whose stream was cut.
    [TestMethod]
    [DynamicData(nameof(CutStreams))]
    public async Task OpenAIResponsesTurnExecutor_ACodexStreamCutAfterAToolCall_IsAskedAgain(Exception cut)
    {
        var responsesClient = new PartiallyFailingThenSuccessOpenAIResponseClient(
            CreateOutputItemDoneUpdate(0, ResponseItem.CreateFunctionCallItem("call-cut", "inspect_file", BinaryData.FromString("""{"path":"README.md"}"""))),
            cut,
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-5.3-codex", "Retried answer.")]);
        var executor = new OpenAIResponsesTurnExecutor(CreateCodexHttpOptions(responsesClient));

        var response = await executor.ExecuteTurnAsync(CreateCodexTurnRequest(), static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual("Retried answer.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Any());
    }

    [TestMethod]
    public void OpenAIResponsesTurnExecutor_AConnectionReset_IsAnUnavailableProvider()
        => Assert.AreEqual(AgentFailureKind.Unavailable, OpenAIResponsesTurnExecutor.ClassifyFailure(CreateConnectionResetException())?.Kind);

    // .NET reports a read stopped by its token as an aborted socket: it is the stop of the run, not an outage, which
    // would continue the run on a fallback provider.
    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_StoppingACodexTurn_IsACancellation()
    {
        using var stop = new CancellationTokenSource();
        var responsesClient = new PartiallyFailingThenSuccessOpenAIResponseClient(
            CreateOutputTextDeltaUpdate(itemId: "msg_1", delta: "partial"),
            CreateTransportAbortedTaskCanceledException(),
            [CreateTextOnlyAssistantResponseUpdate("response-unexpected", "gpt-5.3-codex", "Unexpected.")]);
        var executor = new OpenAIResponsesTurnExecutor(CreateCodexHttpOptions(responsesClient));
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        await Assert.ThrowsAsync<OperationCanceledException>(() => executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            (_, _) =>
            {
                stop.Cancel();
                return ValueTask.CompletedTask;
            },
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            },
            stop.Token)).ConfigureAwait(false);

        Assert.AreEqual(1, responsesClient.RequestCount);
        Assert.IsEmpty(sessionUpdates);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ASilentCodexStream_IsAskedAgain()
    {
        var responsesClient = new FlakyOpenAIResponseClient(
            [new OpenAIResponsesTransportException(OpenAIResponsesTransportErrorCode.StreamIdleTimeout, "Silent.")],
            [CreateTextOnlyAssistantResponseUpdate("response-retried", "gpt-5.3-codex", "Retried answer.")]);
        var executor = new OpenAIResponsesTurnExecutor(CreateCodexHttpOptions(responsesClient));
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        _ = await executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.AreEqual(2, responsesClient.RequestCount);
        Assert.AreEqual("The provider stopped sending its response: reconnecting to ChatGPT/Codex in 2 s... 1/6", sessionUpdates.Single().Message);
    }

    [TestMethod]
    public async Task OpenAIResponsesTurnExecutor_ACodexStreamCutAfterMinutes_IsAskedAgainTwiceOnly()
    {
        var responsesClient = new RecordingOpenAIResponseClient([]);
        var executor = new OpenAIResponsesTurnExecutor(
            CreateCodexHttpOptions(responsesClient),
            timeProvider: new LeapingClock(TimeSpan.FromMinutes(15)));
        var sessionUpdates = new List<AgentTurnSessionUpdate>();

        var exception = await Assert.ThrowsExactlyAsync<AgentTurnExecutionException>(() => executor.ExecuteTurnAsync(
            CreateCodexTurnRequest(),
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                sessionUpdates.Add(update);
                return ValueTask.CompletedTask;
            })).ConfigureAwait(false);

        Assert.HasCount(3, responsesClient.Requests);
        CollectionAssert.AreEqual(
            new[]
            {
                "The response of the provider was cut off after 15 minutes: reconnecting to ChatGPT/Codex in 2 s... 1/2",
                "The response of the provider was cut off after 15 minutes: reconnecting to ChatGPT/Codex in 4 s... 2/2",
            },
            sessionUpdates.Select(static update => update.Message).ToArray());
        StringAssert.Contains(exception.Failure.Message, "after 15 minutes");
        Assert.AreEqual(AgentFailureKind.Unavailable, exception.Failure.Failure?.Kind);
    }

    private static OpenAIProviderOptions CreateCodexHttpOptions(ResponsesClient responsesClient)
        => new()
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions { Experimental = true, ResponseTransport = "http" },
            RetryDelayAsync = static (_, _) => Task.CompletedTask,
        };

    private static IOException CreateConnectionResetException()
        => new("Unable to read data from the transport connection: Connection reset by peer.", new SocketException((int)SocketError.ConnectionReset));

    // Each look at the time is this much later than the one before it.
    private sealed class LeapingClock(TimeSpan leap) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, leap.Ticks);
    }

    private static FileSystemAgentSessionStore CreateSessionStore(string stateRootPath)
        => new(new AgentRuntimePathLayout(stateRootPath));

    private static StreamingResponseUpdate CreateAssistantResponseUpdate(
        string responseId,
        string modelId,
        string text,
        string reasoningText,
        string? encryptedReasoning,
        int inputTokens = 0,
        int outputTokens = 0,
        int? cachedInputTokens = null,
        int? reasoningTokens = null,
        int? totalTokens = null,
        int? cacheWriteTokens = null)
    {
        var response = new ResponseResult
        {
            Id = responseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Model = modelId,
        };
        response.OutputItems.Add(ResponseItem.CreateAssistantMessageItem(text, []));
        response.OutputItems.Add(
            new ReasoningResponseItem(reasoningText)
            {
                EncryptedContent = encryptedReasoning,
            });
        return DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.completed",
              "sequence_number": 0,
              "response": {{SerializeResponseWithUsage(response, inputTokens, outputTokens, cachedInputTokens, reasoningTokens, totalTokens, cacheWriteTokens)}}
            }
            """);
    }

    private static StreamingResponseUpdate CreateTextOnlyAssistantResponseUpdate(
        string responseId,
        string modelId,
        string text,
        string? phase = null)
    {
        var response = new ResponseResult
        {
            Id = responseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Model = modelId,
        };
        var message = ResponseItem.CreateAssistantMessageItem(text, []);
        if (phase is not null) message.Patch.Set("$.phase"u8, phase);
        response.OutputItems.Add(message);
        return CreateCompletedUpdate(response);
    }

    private static StreamingResponseUpdate CreateOutputTextDeltaUpdate(string itemId, string delta)
        => CreateOutputTextDeltaUpdate(itemId, delta, outputIndex: 0, contentIndex: 0);

    private static StreamingResponseUpdate CreateOutputTextDeltaUpdate(
        string itemId,
        string delta,
        int outputIndex,
        int contentIndex = 0)
        => DeserializeStreamingResponseUpdate(
            $$"""
              {
                "type": "response.output_text.delta",
                "sequence_number": 1,
                "item_id": "{{itemId}}",
                "output_index": {{outputIndex}},
                "content_index": {{contentIndex}},
                "delta": "{{delta}}"
              }
              """);

    private static StreamingResponseUpdate CreateReasoningSummaryTextDeltaUpdate(
        string itemId,
        string delta,
        int summaryIndex)
        => DeserializeStreamingResponseUpdate(
            $$"""
              {
                "type": "response.reasoning_summary_text.delta",
                "sequence_number": 1,
                "item_id": "{{itemId}}",
                "summary_index": {{summaryIndex}},
                "delta": "{{delta}}"
              }
              """);

    private static StreamingResponseUpdate CreateReasoningSummaryTextDoneUpdate(
        string itemId,
        string text,
        int summaryIndex)
        => DeserializeStreamingResponseUpdate(
            $$"""
              {
                "type": "response.reasoning_summary_text.done",
                "sequence_number": 2,
                "item_id": "{{itemId}}",
                "output_index": 1,
                "summary_index": {{summaryIndex}},
                "text": "{{text}}"
              }
              """);

    private static StreamingResponseUpdate CreateReasoningSummaryPartUpdate(
        string type,
        string itemId,
        int summaryIndex)
        => DeserializeStreamingResponseUpdate(
            $$"""
              {
                "type": "{{type}}",
                "sequence_number": 2,
                "item_id": "{{itemId}}",
                "output_index": 1,
                "summary_index": {{summaryIndex}},
                "part": { "type": "summary_text", "text": "Done only" }
              }
              """);

    private static StreamingResponseUpdate CreateReasoningTextDoneUpdate(
        string itemId,
        string text,
        int contentIndex)
        => DeserializeStreamingResponseUpdate(
            $$"""
              {
                "type": "response.reasoning_text.done",
                "sequence_number": 3,
                "item_id": "{{itemId}}",
                "output_index": 1,
                "content_index": {{contentIndex}},
                "text": "{{text}}"
              }
              """);

    private static HttpIOException CreatePrematureResponseEndException()
        => new(
            HttpRequestError.ResponseEnded,
            "The response ended prematurely. (ResponseEnded)",
            innerException: null!);

    private static TaskCanceledException CreateTransportAbortedTaskCanceledException()
        => new(
            "The operation was canceled.",
            new IOException(
                "Unable to read data from the transport connection: The I/O operation has been aborted because of either a session exit or an application request.",
                new SocketException((int)SocketError.OperationAborted)));

    private static TException WithZeroRetryAfter<TException>(TException exception)
        where TException : Exception
    {
        exception.Data["Retry-After"] = TimeSpan.Zero;
        return exception;
    }

    private static StreamingResponseUpdate CreateCreatedResponseUpdate(
        string responseId,
        string modelId)
    {
        var response = new ResponseResult
        {
            Id = responseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Model = modelId,
            Status = ResponseStatus.InProgress,
        };
        return DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.created",
              "sequence_number": 0,
              "response": {{SerializeModel(response)}}
            }
            """);
    }

    private static OpenAIResponsesTurnExecutor CreateCodexExecutor(ResponsesClient responsesClient)
        => new(new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            ResponsesClientFactory = _ => responsesClient,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ResponseTransport = "http",
            },
        });

    private static StreamingResponseUpdate CreateFailedResponseUpdate(
        string responseId,
        string modelId,
        string code,
        string message)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.failed",
              "sequence_number": 0,
              "response": {
                "id": "{{responseId}}",
                "object": "response",
                "created_at": {{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},
                "model": "{{modelId}}",
                "status": "failed",
                "error": {
                  "code": "{{code}}",
                  "message": "{{message}}"
                },
                "output": []
              }
            }
            """);

    private static StreamingResponseUpdate CreateOutputItemDoneUpdate(
        int outputIndex,
        ResponseItem item)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.output_item.done",
              "sequence_number": 0,
              "output_index": {{outputIndex}},
              "item": {{SerializeModel(item)}}
            }
            """);

    private static StreamingResponseUpdate CreateOutputItemAddedUpdate(
        int outputIndex,
        ResponseItem item)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.output_item.added",
              "sequence_number": 0,
              "output_index": {{outputIndex}},
              "item": {{SerializeModel(item)}}
            }
            """);

    private static StreamingResponseUpdate CreateNestedErrorResponseUpdate(
        string? code,
        string message,
        int? status = null,
        string? type = null)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "error",
              "sequence_number": 0,
              "error": {
                "type": {{SerializeJsonStringOrNull(type)}},
                "code": {{SerializeJsonStringOrNull(code)}},
                "message": {{SerializeJsonStringOrNull(message)}},
                "param": null
              }{{(status is { } value ? $", \"status\": {value}" : string.Empty)}}
            }
            """);

    private static StreamingResponseUpdate CreateErrorResponseUpdate(
        string? code,
        string message,
        string? param = null)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "error",
              "sequence_number": 0,
              "code": {{SerializeJsonStringOrNull(code)}},
              "message": {{SerializeJsonStringOrNull(message)}},
              "param": {{SerializeJsonStringOrNull(param)}}
            }
            """);

    private static StreamingResponseUpdate CreateToolCallResponseUpdate(
        string responseId,
        string modelId,
        string callId,
        string toolName,
        string arguments,
        string summaryText)
    {
        var response = new ResponseResult
        {
            Id = responseId,
            CreatedAt = DateTimeOffset.UtcNow,
            Model = modelId,
        };
        response.OutputItems.Add(new ReasoningResponseItem(summaryText));
        response.OutputItems.Add(ResponseItem.CreateFunctionCallItem(callId, toolName, BinaryData.FromString(arguments)));
        return CreateCompletedUpdate(response);
    }

    private static StreamingResponseUpdate CreateCompletedUpdate(ResponseResult response)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.completed",
              "sequence_number": 0,
              "response": {{SerializeModel(response)}}
            }
            """);

    private static StreamingResponseUpdate CreateIncompleteUpdate(ResponseResult response)
        => DeserializeStreamingResponseUpdate(
            $$"""
            {
              "type": "response.incomplete",
              "sequence_number": 0,
              "response": {{SerializeModel(response)}}
            }
            """);

    private static string SerializeResponseWithUsage(
        ResponseResult response,
        int inputTokens,
        int outputTokens,
        int? cachedInputTokens = null,
        int? reasoningTokens = null,
        int? totalTokens = null,
        int? cacheWriteTokens = null)
    {
        using var source = JsonDocument.Parse(SerializeModel(response));
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in source.RootElement.EnumerateObject())
            {
                if (property.NameEquals("usage"))
                {
                    continue;
                }

                writer.WritePropertyName(property.Name);
                property.Value.WriteTo(writer);
            }

            writer.WritePropertyName("usage");
            writer.WriteStartObject();
            writer.WriteNumber("input_tokens", inputTokens);
            writer.WriteNumber("output_tokens", outputTokens);
            writer.WriteNumber("total_tokens", totalTokens ?? inputTokens + outputTokens);
            if (cachedInputTokens is not null || cacheWriteTokens is not null)
            {
                writer.WritePropertyName("input_tokens_details");
                writer.WriteStartObject();
                writer.WriteNumber("cached_tokens", cachedInputTokens ?? 0);
                if (cacheWriteTokens is { } written)
                {
                    writer.WriteNumber("cache_write_tokens", written);
                }

                writer.WriteEndObject();
            }

            if (reasoningTokens is { } reasoning)
            {
                writer.WritePropertyName("output_tokens_details");
                writer.WriteStartObject();
                writer.WriteNumber("reasoning_tokens", reasoning);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.GetRawText();
    }

    private static StreamingResponseUpdate DeserializeStreamingResponseUpdate(string json)
    {
        var data = BinaryData.FromString(json);
        using var document = JsonDocument.Parse(data);
        return (StreamingResponseUpdate)DeserializeStreamingResponseUpdateMethod.Invoke(
            obj: null,
            parameters:
            [
                document.RootElement,
                data,
                new ModelReaderWriterOptions("J"),
            ])!;
    }

    private static StreamingChatCompletionUpdate DeserializeStreamingChatCompletionUpdate(string json)
    {
        var data = BinaryData.FromString(json);
        using var document = JsonDocument.Parse(data);
        return (StreamingChatCompletionUpdate)DeserializeStreamingChatCompletionUpdateMethod.Invoke(
            obj: null,
            parameters:
            [
                document.RootElement,
                data,
                new ModelReaderWriterOptions("J"),
            ])!;
    }

    private static string SerializeModel<T>(T model)
        where T : notnull
        => ((IPersistableModel<T>)model).Write(new ModelReaderWriterOptions("J")).ToString();

    private static string SerializeJsonStringOrNull(string? value)
        => value is null ? "null" : JsonSerializer.Serialize(value);

    // An event stream with the events of `sse`, then the failure of its connection when there is one.
    private static HttpResponseMessage CreateSseResponse(string sse, Exception? failure = null)
    {
        var content = new StreamContent(new BrokenStream(Encoding.UTF8.GetBytes(sse), failure));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage CreateChatStreamingResponse(string completionId, string content)
    {
        var escapedCompletionId = JsonSerializer.Serialize(completionId);
        var escapedContent = JsonSerializer.Serialize(content);
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""
                data: {"id":{{escapedCompletionId}},"object":"chat.completion.chunk","created":1744060800,"model":"gpt-chat-test","choices":[{"index":0,"delta":{"role":"assistant","content":{{escapedContent}}},"finish_reason":null}]}

                data: {"id":{{escapedCompletionId}},"object":"chat.completion.chunk","created":1744060800,"model":"gpt-chat-test","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

                data: [DONE]

                """,
                Encoding.UTF8,
                "text/event-stream"),
        };
        return response;
    }

    private static AgentTurnRequest CreateTurnRequest()
        => new()
        {
            Provider = new ModelProviderRuntimeDescriptor
            {
                ProtocolFamily = "openai-responses",
                ProviderKey = "openai",
                DisplayName = "OpenAI Responses",
                TransportKind = AgentTransportKind.OpenAIResponses,
            },
            ProviderId = new ModelProviderId("openai-responses"),
            SessionId = "session-1",
            RunId = new AgentRunId("run-1"),
            ModelId = "gpt-test",
            ModelInfo = new AgentModelInfo(
                "gpt-test",
                DisplayName: "GPT Test",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["inputTokenLimit"] = 200000L,
                }),
            Conversation =
            [
                new AgentConversationMessage(
                    AgentConversationRole.User,
                    [new AgentMessagePart.Text("Hello")]),
            ],
            Tools = [],
            State = new AgentSessionState
            {
                SessionId = "session-1",
                ProtocolFamily = "openai-responses",
                ProviderKey = "openai",
                UpdatedAt = DateTimeOffset.UtcNow,
            },
        };

    private static AgentTurnRequest CreateChatTurnRequest()
    {
        var request = CreateTurnRequest();
        return request with
        {
            Provider = request.Provider with
            {
                ProtocolFamily = "openai",
                ProviderKey = "openai",
                DisplayName = "OpenAI Chat",
                TransportKind = AgentTransportKind.OpenAIChatCompletions,
            },
            ProviderId = new ModelProviderId("openai"),
            State = request.State with
            {
                ProtocolFamily = "openai",
                ProviderKey = "openai",
            },
        };
    }

    private static AgentTurnRequest CreateCodexTurnRequest()
        => CreateTurnRequest() with
        {
            Provider = CreateTurnRequest().Provider with
            {
                ProtocolFamily = "codex",
                ProviderKey = "codex",
                DisplayName = "Codex",
            },
            ModelId = "gpt-5.3-codex",
        };

    private sealed class RecordingOpenAIResponseClient(IReadOnlyList<IReadOnlyList<StreamingResponseUpdate>> responseBatches)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public List<ResponseRequestRecord> Requests { get; } = [];

        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            var clonedOptions = CloneOptions(options);
            Requests.Add(new ResponseRequestRecord(
                clonedOptions.InputItems.ToArray(),
                clonedOptions,
                SerializeModel(options)));
            var requestIndex = Requests.Count - 1;
            var updates = requestIndex < responseBatches.Count
                ? responseBatches[requestIndex]
                : [];
            return StreamingResult(new TestAsyncCollectionResult<StreamingResponseUpdate>(updates), cancellationToken);
        }

        private static CreateResponseOptions CloneOptions(CreateResponseOptions? options)
        {
            var clone = new CreateResponseOptions
            {
                Model = options?.Model,
                Instructions = options?.Instructions,
                ParallelToolCallsEnabled = options?.ParallelToolCallsEnabled,
                ServiceTier = options?.ServiceTier,
                StoredOutputEnabled = options?.StoredOutputEnabled,
                PreviousResponseId = options?.PreviousResponseId,
                MaxOutputTokenCount = options?.MaxOutputTokenCount,
                ToolChoice = options?.ToolChoice,
                StreamingEnabled = options?.StreamingEnabled,
                ReasoningOptions = options?.ReasoningOptions is null
                    ? null
                    : new ResponseReasoningOptions
                    {
                        ReasoningEffortLevel = options.ReasoningOptions.ReasoningEffortLevel,
                        ReasoningSummaryVerbosity = options.ReasoningOptions.ReasoningSummaryVerbosity,
                    },
                TextOptions = options?.TextOptions is null ? null : new ResponseTextOptions(),
            };

            if (options is not null)
            {
                foreach (var inputItem in options.InputItems)
                {
                    clone.InputItems.Add(inputItem);
                }

                foreach (var tool in options.Tools)
                {
                    clone.Tools.Add(tool);
                }

                foreach (var includedProperty in options.IncludedProperties)
                {
                    clone.IncludedProperties.Add(includedProperty);
                }

                if (options.Patch.TryGetValue("$.custom_flag"u8, out bool customFlag))
                {
                    clone.Patch.Set("$.custom_flag"u8, customFlag);
                }

                if (options.Patch.TryGetValue("$.customized"u8, out bool customized))
                {
                    clone.Patch.Set("$.customized"u8, customized);
                }

                if (options.Patch.TryGetValue("$.prompt_cache_key"u8, out string? promptCacheKey) &&
                    promptCacheKey is not null)
                {
                    clone.Patch.Set("$.prompt_cache_key"u8, promptCacheKey);
                }

                if (options.TextOptions is not null &&
                    options.TextOptions.Patch.TryGetValue("$.verbosity"u8, out string? textVerbosity) &&
                    textVerbosity is not null)
                {
                    clone.TextOptions!.Patch.Set("$.verbosity"u8, textVerbosity);
                }

                if (options.Patch.TryGetValue("$.client_metadata.x-codex-installation-id"u8, out string? installationId) &&
                    installationId is not null)
                {
                    clone.Patch.Set("$.client_metadata.x-codex-installation-id"u8, installationId);
                }
            }

            return clone;
        }
    }

    private sealed class RecordingOpenAIResponsesWebSocketSession(
        IReadOnlyList<IReadOnlyList<StreamingResponseUpdate>> responseBatches,
        IReadOnlyList<OpenAIResponsesWebSocketSideChannelEvent>? sideChannelEvents = null)
        : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public int RequestCount { get; private set; }

        public int DisposeCount { get; private set; }

        public List<WebSocketRequestRecord> Requests { get; } = [];
        public List<string> SerializedRequests { get; } = [];
        public List<string> SerializedReconnectRequests { get; } = [];

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            RequestCount++;
            SerializedRequests.Add(SerializeModel(options));
            if (reconnectOptions is not null)
            {
                SerializedReconnectRequests.Add(SerializeModel(reconnectOptions));
            }
            Requests.Add(new WebSocketRequestRecord(
                options.PreviousResponseId,
                options.InputItems.Count,
                reconnectOptions?.PreviousResponseId,
                reconnectOptions?.InputItems.Count ?? 0));
            foreach (var sideChannelEvent in sideChannelEvents ?? [])
            {
                SideChannelReceived?.Invoke(sideChannelEvent);
            }

            var requestIndex = RequestCount - 1;
            var updates = requestIndex < responseBatches.Count
                ? responseBatches[requestIndex]
                : [];
            return new TestAsyncCollectionResult<StreamingResponseUpdate>(updates);
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class ContextRecordingOpenAIResponsesWebSocketSession(
        IReadOnlyList<IReadOnlyList<StreamingResponseUpdate>> responseBatches) : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public List<CodexSubscriptionRequestContext> Contexts { get; } = [];

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The context-aware protocol path should be used.");

        public async IAsyncEnumerable<CodexProtocolEvent> CreateProtocolEventsAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions,
            CodexSubscriptionRequestContext requestContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _ = options;
            _ = reconnectOptions;
            cancellationToken.ThrowIfCancellationRequested();
            Contexts.Add(requestContext);
            foreach (var update in responseBatches[Contexts.Count - 1])
            {
                yield return new CodexProtocolEvent(
                    CodexProtocolTransport.WebSocket,
                    update.GetType().Name,
                    update,
                    new CodexResponseMetadata());
                await Task.Yield();
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class ProtocolEventOpenAIResponsesWebSocketSession(IReadOnlyList<CodexProtocolEvent> events)
        : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The protocol event path should be used.");

        public async IAsyncEnumerable<CodexProtocolEvent> CreateProtocolEventsAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions,
            CodexSubscriptionRequestContext requestContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _ = options;
            _ = reconnectOptions;
            _ = requestContext;
            foreach (var protocolEvent in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return protocolEvent;
                await Task.Yield();
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class SecondRequestThrowingOpenAIResponsesWebSocketSession(
        IReadOnlyList<StreamingResponseUpdate> firstResponseUpdates,
        Exception secondRequestException) : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public List<WebSocketRequestRecord> Requests { get; } = [];

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            Requests.Add(new WebSocketRequestRecord(
                options.PreviousResponseId,
                options.InputItems.Count,
                reconnectOptions?.PreviousResponseId,
                reconnectOptions?.InputItems.Count ?? 0));
            if (Requests.Count == 1)
            {
                return new TestAsyncCollectionResult<StreamingResponseUpdate>(firstResponseUpdates);
            }

            throw secondRequestException;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FlakyOpenAIResponsesWebSocketSession(
        IReadOnlyList<Exception> failures,
        IReadOnlyList<StreamingResponseUpdate> successUpdates) : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public int RequestCount { get; private set; }

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
        {
            _ = options;
            _ = reconnectOptions;
            _ = cancellationToken;
            RequestCount++;
            if (RequestCount <= failures.Count)
            {
                throw failures[RequestCount - 1];
            }

            return new TestAsyncCollectionResult<StreamingResponseUpdate>(successUpdates);
        }

        public void Dispose()
        {
        }
    }

    private sealed class PartiallyFailingOpenAIResponsesWebSocketSession(
        StreamingResponseUpdate firstUpdate,
        Exception failure) : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public int RequestCount { get; private set; }

        public int DisposeCount { get; private set; }

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
        {
            _ = options;
            _ = reconnectOptions;
            _ = cancellationToken;
            RequestCount++;
            return new FailingAsyncCollectionResult<StreamingResponseUpdate>(firstUpdate, failure);
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class ThrowingOpenAIResponsesWebSocketSession(
        Exception exception,
        bool serializeOptions = false) : IOpenAIResponsesWebSocketSession
    {
        public bool HasOpenConnection => true;

        public Action<OpenAIResponsesWebSocketSideChannelEvent>? SideChannelReceived { get; set; }

        public int RequestCount { get; private set; }
        public List<string> SerializedRequests { get; } = [];

        public AsyncCollectionResult<StreamingResponseUpdate> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CreateResponseOptions? reconnectOptions = null,
            CancellationToken cancellationToken = default)
        {
            _ = reconnectOptions;
            _ = cancellationToken;
            RequestCount++;
            if (serializeOptions)
            {
                SerializedRequests.Add(SerializeModel(options));
            }

            throw exception;
        }

        public void Dispose()
        {
        }
    }

    private sealed record WebSocketRequestRecord(
        string? PreviousResponseId,
        int InputItemCount,
        string? ReconnectPreviousResponseId,
        int ReconnectInputItemCount);

    private sealed class ThrowingOpenAIResponseClient(Exception exception)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
            => throw exception;
    }

    private sealed class DelayedOpenAIResponseClient(
        Task release,
        IReadOnlyList<StreamingResponseUpdate> updates)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            _ = options;
            return StreamingResult(new DelayedAsyncCollectionResult<StreamingResponseUpdate>(release, updates), cancellationToken);
        }
    }

    private sealed class PendingAfterFirstUpdateResponseClient(StreamingResponseUpdate update)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public int RequestCount { get; private set; }

        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            _ = options;
            RequestCount++;
            return StreamingResult(new PendingAfterFirstAsyncCollectionResult<StreamingResponseUpdate>(update, cancellationToken), cancellationToken);
        }
    }

    private sealed class SequentialPendingAfterFirstUpdateResponseClient(
        IReadOnlyList<StreamingResponseUpdate> updates)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public int RequestCount { get; private set; }

        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            _ = options;
            var index = RequestCount++;
            return StreamingResult(new PendingAfterFirstAsyncCollectionResult<StreamingResponseUpdate>(updates[index], cancellationToken), cancellationToken);
        }
    }

    private sealed class FlakyOpenAIResponseClient(
        IReadOnlyList<Exception> failures,
        IReadOnlyList<StreamingResponseUpdate> successUpdates)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public int RequestCount { get; private set; }

        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            RequestCount++;
            if (RequestCount <= failures.Count)
            {
                throw failures[RequestCount - 1];
            }

            return StreamingResult(new TestAsyncCollectionResult<StreamingResponseUpdate>(successUpdates), cancellationToken);
        }
    }

    private sealed class PartiallyFailingThenSuccessOpenAIResponseClient(
        StreamingResponseUpdate firstUpdate,
        Exception failure,
        IReadOnlyList<StreamingResponseUpdate> successUpdates)
        : ResponsesClient(new ApiKeyCredential("test-key"))
    {
        public int RequestCount { get; private set; }

        public override Task<AsyncStreamingResult<StreamingResponseUpdate>> CreateResponseStreamingAsync(
            CreateResponseOptions options,
            CancellationToken cancellationToken = default)
        {
            RequestCount++;
            return StreamingResult(
                RequestCount == 1
                    ? new FailingAsyncCollectionResult<StreamingResponseUpdate>(firstUpdate, failure)
                    : new TestAsyncCollectionResult<StreamingResponseUpdate>(successUpdates),
                cancellationToken);
        }
    }

    private sealed class RecordingOpenAIChatClient : ChatClient
    {
        private readonly IReadOnlyList<IReadOnlyList<StreamingChatCompletionUpdate>> _responseBatches;

        public RecordingOpenAIChatClient(IReadOnlyList<StreamingChatCompletionUpdate> updates)
            : this([updates])
        {
        }

        private RecordingOpenAIChatClient(IReadOnlyList<IReadOnlyList<StreamingChatCompletionUpdate>> responseBatches)
            : base("test-model", new ApiKeyCredential("test-key"), new OpenAIClientOptions())
        {
            _responseBatches = responseBatches;
        }

        public List<ChatRequestRecord> Requests { get; } = [];

        public static RecordingOpenAIChatClient ForBatches(
            IReadOnlyList<IReadOnlyList<StreamingChatCompletionUpdate>> responseBatches)
            => new(responseBatches);

        public override AsyncCollectionResult<StreamingChatCompletionUpdate> CompleteChatStreamingAsync(
            IEnumerable<ChatMessage> messages,
            ChatCompletionOptions options = default!,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(new ChatRequestRecord(messages.ToArray(), CloneOptions(options)));
            var requestIndex = Requests.Count - 1;
            var updates = requestIndex < _responseBatches.Count
                ? _responseBatches[requestIndex]
                : [];
            return new TestAsyncCollectionResult<StreamingChatCompletionUpdate>(updates);
        }

        private static ChatCompletionOptions? CloneOptions(ChatCompletionOptions? options)
        {
            if (options is null)
            {
                return null;
            }

            var clone = new ChatCompletionOptions
            {
                AllowParallelToolCalls = options.AllowParallelToolCalls,
                StoredOutputEnabled = options.StoredOutputEnabled,
                ToolChoice = options.ToolChoice,
                ReasoningEffortLevel = options.ReasoningEffortLevel,
                MaxOutputTokenCount = options.MaxOutputTokenCount,
            };
            foreach (var tool in options.Tools)
            {
                clone.Tools.Add(tool);
            }

            if (options.Patch.TryGetValue("$.reasoning_split"u8, out bool reasoningSplit))
            {
                clone.Patch.Set("$.reasoning_split"u8, reasoningSplit);
            }

            if (options.Patch.TryGetValue("$.max_tokens"u8, out int maxTokens))
            {
                clone.Patch.Set("$.max_tokens"u8, maxTokens);
            }

            return clone;
        }
    }

    private sealed record ResponseRequestRecord(
        IReadOnlyList<ResponseItem> InputItems,
        CreateResponseOptions Options,
        string SerializedOptions);

    private sealed record ChatRequestRecord(
        IReadOnlyList<ChatMessage> Messages,
        ChatCompletionOptions? Options);

    private static readonly MethodInfo DeserializeStreamingResponseUpdateMethod =
        typeof(StreamingResponseUpdate).GetMethod(
            "DeserializeStreamingResponseUpdate",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The OpenAI package no longer exposes the expected response-stream deserializer.");

    private static readonly MethodInfo DeserializeStreamingChatCompletionUpdateMethod =
        typeof(StreamingChatCompletionUpdate).GetMethod(
            "DeserializeStreamingChatCompletionUpdate",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The OpenAI package no longer exposes the expected chat-stream deserializer.");

    // The Responses client answers once the response is established; its updates are then read once.
    private static Task<AsyncStreamingResult<StreamingResponseUpdate>> StreamingResult(
        IAsyncEnumerable<StreamingResponseUpdate> updates,
        CancellationToken cancellationToken)
        => Task.FromResult(AsyncStreamingResult.Create(
            new TestPipelineResponse { ContentStream = new MemoryStream() },
            (_, _) => updates,
            cancellationToken));

    private sealed class TestAsyncCollectionResult<T>(IReadOnlyList<T> values) : AsyncCollectionResult<T>
    {
        public override async IAsyncEnumerable<ClientResult> GetRawPagesAsync()
        {
            yield return ClientResult.FromResponse(new TestPipelineResponse());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        protected override async IAsyncEnumerable<T> GetValuesFromPageAsync(ClientResult page)
        {
            foreach (var value in values)
            {
                yield return value;
                await Task.Yield();
            }
        }

        public override ContinuationToken GetContinuationToken(ClientResult page) => default!;
    }

    private sealed class FailingAsyncCollectionResult<T>(T firstValue, Exception failure) : AsyncCollectionResult<T>
    {
        public override async IAsyncEnumerable<ClientResult> GetRawPagesAsync()
        {
            yield return ClientResult.FromResponse(new TestPipelineResponse());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        protected override async IAsyncEnumerable<T> GetValuesFromPageAsync(ClientResult page)
        {
            yield return firstValue;
            await Task.Yield();
            throw failure;
        }

        public override ContinuationToken GetContinuationToken(ClientResult page) => default!;
    }

    private sealed class DelayedAsyncCollectionResult<T>(Task release, IReadOnlyList<T> values) : AsyncCollectionResult<T>
    {
        public override async IAsyncEnumerable<ClientResult> GetRawPagesAsync()
        {
            yield return ClientResult.FromResponse(new TestPipelineResponse());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        protected override async IAsyncEnumerable<T> GetValuesFromPageAsync(ClientResult page)
        {
            await release.ConfigureAwait(false);
            foreach (var value in values)
            {
                yield return value;
                await Task.Yield();
            }
        }

        public override ContinuationToken GetContinuationToken(ClientResult page) => default!;
    }

    private sealed class PendingAfterFirstAsyncCollectionResult<T>(T firstValue, CancellationToken cancellationToken)
        : AsyncCollectionResult<T>
    {
        public override async IAsyncEnumerable<ClientResult> GetRawPagesAsync()
        {
            yield return ClientResult.FromResponse(new TestPipelineResponse());
            await Task.CompletedTask.ConfigureAwait(false);
        }

        protected override async IAsyncEnumerable<T> GetValuesFromPageAsync(ClientResult page)
        {
            yield return firstValue;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }

        public override ContinuationToken GetContinuationToken(ClientResult page) => default!;
    }

    private sealed class TestPipelineResponse(
        string content = "{}",
        int status = 200,
        string reasonPhrase = "OK") : PipelineResponse
    {
        private readonly TestPipelineResponseHeaders _headers = new();
        private readonly BinaryData _content = BinaryData.FromString(content);

        public void SetHeader(string name, string value) => _headers.Values[name] = value;

        public override int Status => status;

        public override string ReasonPhrase => reasonPhrase;

        protected override PipelineResponseHeaders HeadersCore => _headers;

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => _content;

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => _content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_content);

        public override void Dispose()
        {
        }
    }

    private sealed class TestPipelineResponseHeaders : PipelineResponseHeaders
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Values.GetEnumerator();

        public override bool TryGetValue(string name, out string? value)
            => Values.TryGetValue(name, out value);

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = Values.TryGetValue(name, out var value) ? [value] : null;
            return values is not null;
        }
    }

    // Answers each request with the next response of its sequence.
    private sealed class SequenceHttpMessageHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _requests) - 1;
            return index < responses.Length
                ? Task.FromResult(responses[index]())
                : throw new InvalidOperationException($"No answer is scripted for request {index + 1}.");
        }
    }

    // Reads its bytes, then throws `failure` as a connection that breaks; ends as a complete body when there is none.
    private sealed class BrokenStream(byte[] data, Exception? failure) : Stream
    {
        private readonly MemoryStream _data = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = _data.Read(buffer);
            return read > 0 || failure is null ? read : throw failure;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StaticHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri ?? throw new InvalidOperationException("Request URI was not set."));
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return response;
        }
    }

    private sealed class TestTempDirectory(string path) : IDisposable
    {
        public string Path { get; } = path;

        public static TestTempDirectory Create()
        {
            var path = System.IO.Path.Combine(
                AppContext.BaseDirectory,
                "openai-raw-api-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TestTempDirectory(path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
