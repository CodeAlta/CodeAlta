using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;

namespace CodeAlta.Tests;

/// <summary>
/// What a session read again (the first prompt after a start of CodeAlta, an archive, a move) reads of its journal:
/// what the provider needs, never the whole history when it does not need it.
/// </summary>
[TestClass]
public sealed class AgentRuntimeResumeHistoryTests
{
    private const string KeptProviderKey = "kept";
    private const string ApiProviderKey = "api";

    [TestMethod]
    public async Task SessionOfAProviderThatKeepsItsConversation_IsReadAgainWithoutItsHistory()
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one") });
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("two") });
        }

        var kept = new KeptConversationExecutor();
        await using var resumedRuntime = CreateRuntime(temp.Path, kept, new ApiExecutor());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions());
        Assert.AreEqual(0, resumedRuntime.SessionStore.HistoryEventsRead, "The provider holds the conversation: no event of the journal is read.");

        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("three") });

        Assert.AreEqual(0, resumedRuntime.SessionStore.HistoryEventsRead, "The provider continued its conversation without the history.");
        var request = kept.Requests.Single();
        CollectionAssert.AreEqual(new[] { "three" }, Texts(request.Conversation));
        Assert.IsNotNull(request.EarlierConversation);
        Assert.IsNull(request.EarlierConversation.Messages, "Nothing loaded the earlier conversation.");
        Assert.AreEqual("2", request.EarlierConversation.State.ProviderState?.GetProperty("turns").ToString());

        // The provider that cannot continue its own conversation loads the one CodeAlta recorded.
        var earlier = await request.EarlierConversation.LoadAsync();
        CollectionAssert.AreEqual(new[] { "one", "kept #1", "two", "kept #2" }, Texts(earlier));
        Assert.IsGreaterThan(0L, resumedRuntime.SessionStore.HistoryEventsRead);

        // And the history is whole for whoever asks the session for it.
        var history = await resumed.GetHistoryAsync();
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, Prompts(history));
    }

    [TestMethod]
    public async Task ColdResumes_KeepTheProvidersWindowWithoutReadingItsEarlierMessages()
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor { ReportedUsage = Measured(2, 482_358) }, new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one") });
        }

        // The agent counts its earlier messages too. Its window may legitimately shrink after a compaction.
        foreach (var (count, before, after) in new[] { (4, 482_358L, 483_000L), (6, 483_000L, 24_000L) })
        {
            var kept = new KeptConversationExecutor { ReportedUsage = Measured(count, after) };
            await using var runtime = CreateRuntime(temp.Path, kept, new ApiExecutor());
            await using var session = await runtime.ResumeSessionAsync(sessionId, ResumeOptions());
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("continue") });

            var request = kept.Requests.Single();
            Assert.AreEqual(1, request.Conversation.Count);
            Assert.IsGreaterThan(before, request.State.Usage!.CurrentTokens!.Value, "The new prompt adds to the saved window.");
            var usage = (await runtime.SessionStore.GetStateAsync(sessionId))!.Usage!;
            Assert.AreEqual(after, usage.CurrentTokens);
            Assert.AreEqual("Active context window", usage.Window!.Label);
            Assert.AreEqual(1_442_372L, usage.LastOperation!.CachedInputTokens);
            Assert.AreEqual(0, runtime.SessionStore.HistoryEventsRead);
        }

        // A provider can also skip its window update on the first turn in a new process.
        var operationOnly = new KeptConversationExecutor
        {
            ReportedUsage = new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(InputTokens: 120, OutputTokens: 30),
                Scope: AgentUsageScope.LastOperation, Source: AgentUsageSource.ProviderUsage),
        };
        await using (var runtime = CreateRuntime(temp.Path, operationOnly, new ApiExecutor()))
        {
            await using var session = await runtime.ResumeSessionAsync(sessionId, ResumeOptions());
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("continue") });
            var usage = (await runtime.SessionStore.GetStateAsync(sessionId))!.Usage!;
            Assert.IsGreaterThan(24_000L, usage.CurrentTokens!.Value);
            Assert.AreEqual(1_048_576L, usage.TokenLimit);
            Assert.AreEqual("Estimated active context", usage.Window!.Label);
            Assert.AreEqual(0, runtime.SessionStore.HistoryEventsRead);
        }

        static AgentSessionUsage Measured(int count, long tokens) => new(
            Window: new AgentWindowUsageSnapshot(tokens, 1_048_576, count, "Active context window"),
            LastOperation: new AgentOperationUsageSnapshot(InputTokens: 7_003, OutputTokens: 2_841, CachedInputTokens: 1_442_372),
            Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ColdResume_MissingWindowKeepsThePrefixAndDoesNotStarveTools(bool measured)
    {
        using var temp = TestTempDirectory.Create();
        var original = new KeptConversationExecutor
        {
            ReportedUsage = measured ? new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(99_000, 100_000, 2, "Active context window"),
                Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage) : null,
        };
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, original, new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text(new string('x', 40_000)) });
        }

        // The first segment after resume is a tool call with no usage. Even rate limits alone on
        // the follow-up must not cause the runtime to count just the new messages.
        var kept = new KeptConversationExecutor
        {
            ToolFirst = true,
            ReportedUsage = measured ? new AgentSessionUsage(RateLimits: new AgentRateLimitSummary(Name: "quota"),
                Scope: AgentUsageScope.RateLimitOnly, Source: AgentUsageSource.ProviderUsage) : null,
        };
        await using var resumedRuntime = CreateRuntime(temp.Path, kept, new ApiExecutor());
        var output = new string('y', 2_000);
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, new AgentSessionResumeOptions
        {
            WorkingDirectory = "C:\\repo\\sample",
            Tools = [new AgentToolDefinition(new AgentToolSpec("check", "Check status", JsonSerializer.SerializeToElement(new { type = "object" })),
                (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(output)])))],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("continue") });

        var result = kept.Requests[1].Conversation.SelectMany(m => m.Parts).OfType<AgentMessagePart.ToolResult>().Single().Result;
        Assert.AreEqual(output, AgentSession.RenderToolResult(result));
        var usage = (await resumedRuntime.SessionStore.GetStateAsync(sessionId))!.Usage!;
        Assert.IsGreaterThan(measured ? 99_000L : 8_000L, usage.CurrentTokens!.Value);
        Assert.AreEqual("Estimated active context", usage.Window!.Label);
        if (measured) Assert.AreEqual("quota", usage.RateLimits!.Name);
        Assert.AreEqual(0, resumedRuntime.SessionStore.HistoryEventsRead);
    }

    [TestMethod]
    public async Task KeptConversation_OperationTotalsDoNotReplaceTheContextEstimate()
    {
        using var temp = TestTempDirectory.Create();
        var kept = new KeptConversationExecutor
        {
            ReportedUsage = new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(InputTokens: 200_000, OutputTokens: 50_000),
                Scope: AgentUsageScope.LastOperation, Source: AgentUsageSource.ProviderUsage),
        };
        await using var runtime = CreateRuntime(temp.Path, kept, new ApiExecutor());
        await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("short prompt") });

        var usage = (await runtime.SessionStore.GetStateAsync(session.SessionId))!.Usage!;
        Assert.AreEqual("Estimated active context", usage.Window!.Label);
        Assert.IsLessThan(200_000L, usage.CurrentTokens!.Value);
        Assert.AreEqual(200_000L, usage.LastOperation!.InputTokens);
    }

    [TestMethod]
    public async Task SessionOfAProviderThatKeepsItsConversation_IsGivenItWhenTheProviderLoadsIt()
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one") });
        }

        var kept = new KeptConversationExecutor { LoadsEarlierConversation = true };
        await using var resumedRuntime = CreateRuntime(temp.Path, kept, new ApiExecutor());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions());
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("two") });
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("three") });

        CollectionAssert.AreEqual(new[] { "one", "kept #1", "two" }, Texts(kept.WholeConversations[0]));
        CollectionAssert.AreEqual(new[] { "one", "kept #1", "two", "kept #1", "three" }, Texts(kept.WholeConversations[1]));
    }

    [TestMethod]
    public async Task NativelyCompactedSessionWithoutPortableCheckpoint_ReplaysAndRecountsItsWholeConversation()
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        var kept = new KeptConversationExecutor
        {
            ReportedUsage = new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(CurrentTokens: 500_020, TokenLimit: 1_000_000, MessageCount: 2),
                LastOperation: new AgentOperationUsageSnapshot(Model: "kept-model", InputTokens: 500_000, OutputTokens: 20),
                RateLimits: new AgentRateLimitSummary(Name: "kept-quota", Primary: new AgentRateLimitWindow(UsedPercent: 95)),
                Scope: AgentUsageScope.CurrentWindow,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow),
        };
        await using (var runtime = CreateRuntime(temp.Path, kept, new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one " + new string('x', 600)) });
            await session.CompactAsync();
        }

        var api = new ApiExecutor();
        await using (var resumedRuntime = CreateRuntime(temp.Path, new KeptConversationExecutor(), api))
        await using (var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions(ApiProviderKey)))
        {
            await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("two") });
        }

        var request = api.Requests.Single();
        Assert.IsNull(request.EarlierConversation);
        CollectionAssert.AreEqual(new[] { "one " + new string('x', 600), "kept #1", "two" }, Texts(request.Conversation));
        Assert.AreEqual(AgentUsageSource.LocalEstimate, request.State.Usage?.Source);
        Assert.IsNull(request.State.Usage?.LastOperation, "The old provider's operation usage must not survive transfer.");
        Assert.IsNull(request.State.Usage?.RateLimits, "The old provider's rate limits must not survive transfer.");
        Assert.IsGreaterThan(100L, request.State.Usage!.CurrentTokens!.Value, "The old provider counted its compacted context, not the history sent to the new one.");

        // Reopen on provider B after B's first turn (which only recorded a local estimate):
        // history recovery must not merge provider A's earlier operation or rate limits back in.
        var reopenedApi = new ApiExecutor();
        await using var reopenedRuntime = CreateRuntime(temp.Path, new KeptConversationExecutor(), reopenedApi);
        await using var reopened = await reopenedRuntime.ResumeSessionAsync(sessionId, ResumeOptions(ApiProviderKey));
        await reopened.SendAsync(new AgentSendOptions { Input = AgentInput.Text("three") });

        var reopenedRequest = reopenedApi.Requests.Single();
        Assert.AreEqual(AgentUsageSource.LocalEstimate, reopenedRequest.State.Usage?.Source);
        Assert.IsNull(reopenedRequest.State.Usage?.LastOperation, "Old-provider operation usage must not return after reopening on the new provider.");
        Assert.IsNull(reopenedRequest.State.Usage?.RateLimits, "Old-provider rate limits must not return after reopening on the new provider.");
    }

    [TestMethod]
    public async Task NativeCompactionDoesNotReplaceThePortableCheckpointOrLoseItsTailOnTransfer()
    {
        using var temp = TestTempDirectory.Create();
        var api = new ApiExecutor();
        await using var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), api);
        string sessionId;
        await using (var session = await runtime.CreateSessionAsync(CreateOptions(ApiProviderKey)))
        {
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Superseded prefix") });
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Retained task") });
            await session.CompactAsync();
        }

        await using (var native = await runtime.ResumeSessionAsync(sessionId, ResumeOptions(KeptProviderKey)))
        {
            await native.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Native tail") });
            await native.CompactAsync();
        }

        await using var resumed = await runtime.ResumeSessionAsync(sessionId, ResumeOptions(ApiProviderKey));
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Pending prompt") });
        var replay = api.Requests[^1].Conversation;
        Assert.IsNotNull(AgentCompactionCheckpoint.TryExtractSummary(replay[0]));
        var texts = Texts(replay);
        CollectionAssert.DoesNotContain(texts, "Superseded prefix");
        CollectionAssert.AreEqual(new[] { "Native tail", "kept #1", "Pending prompt" }, texts[^3..]);
    }

    [TestMethod]
    public async Task CompactedSessionOfCodeAlta_IsReadAgainFromItsLastCheckpoint_AndSendsTheSameRequest()
    {
        using var temp = TestTempDirectory.Create();
        var live = new ApiExecutor();
        await using var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), live);
        await using var session = await runtime.CreateSessionAsync(CreateOptions(ApiProviderKey));
        foreach (var prompt in new[] { "one", "two", "three" })
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text(prompt + " " + new string('x', 400)) });
        }

        await session.CompactAsync();
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("four") });

        // The same journal, read again by another start of CodeAlta while this session goes on.
        var copy = Path.Combine(temp.Path, "copy");
        CopyDirectory(Path.Combine(temp.Path, "machine"), Path.Combine(copy, "machine"));
        var resumedApi = new ApiExecutor();
        await using var resumedRuntime = CreateRuntime(copy, new KeptConversationExecutor(), resumedApi);
        await using var resumed = await resumedRuntime.ResumeSessionAsync(session.SessionId, ResumeOptions());

        var read = resumedRuntime.SessionStore.HistoryEventsRead;
        var whole = (await new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(copy, "machine", "agents")))
            .ReadEventsAsync(session.SessionId)).Count;
        Assert.IsGreaterThan(0L, read);
        Assert.IsLessThan(whole, read, "Only the events from the last compaction checkpoint are read.");

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("five") });
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("five") });

        var expected = live.Requests[^1];
        var actual = resumedApi.Requests[^1];
        Assert.IsNull(actual.EarlierConversation);
        CollectionAssert.AreEqual(Serialize(expected.Conversation), Serialize(actual.Conversation));
        Assert.AreEqual(expected.DeveloperInstructions, actual.DeveloperInstructions);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task SessionWhoseLastRecordAPowerLossCut_IsReadAgainWithoutIt_AndGoesOn(bool compacted, bool cutInCharacter)
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(ApiProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one " + new string('x', 400)) });
            if (compacted)
            {
                await session.CompactAsync();
            }

            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("two") });
        }

        // The power went off while an answer was written: the record stops inside a character, or zeros stand for its end.
        var layout = new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents"));
        var journal = Directory.EnumerateFiles(layout.SessionsRootPath, "*.jsonl", SearchOption.AllDirectories).Single();
        var whole = await File.ReadAllBytesAsync(journal);
        var wholeEvents = (await new FileSystemAgentSessionStore(layout).ReadEventsAsync(sessionId)).Count;
        byte[] cut = [.. "{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"cut\",\"content\":\"caf"u8, .. cutInCharacter ? [(byte)0xc3] : new byte[600]];
        await File.WriteAllBytesAsync(journal, [.. whole, .. cut]);

        var api = new ApiExecutor();
        await using var resumedRuntime = CreateRuntime(temp.Path, new KeptConversationExecutor(), api);
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions());
        if (compacted)
        {
            Assert.IsLessThan(wholeEvents, resumedRuntime.SessionStore.HistoryEventsRead, "The journal is still read from its last compaction checkpoint.");
        }

        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("three") });

        CollectionAssert.AreEqual(new[] { "two", "api #2", "three" }, Texts(api.Requests.Single().Conversation)[^3..]);
        var bytes = await File.ReadAllBytesAsync(journal);
        CollectionAssert.AreEqual(whole, bytes[..whole.Length], "The whole records are kept, and the cut one is gone.");
        Assert.AreEqual((byte)'{', bytes[whole.Length]);
        // Every record of the journal is whole again: the strict read of a transfer takes it.
        var history = (await new FileSystemAgentSessionStore(layout).ReadTransferSnapshotAsync(sessionId, CancellationToken.None)).History;
        CollectionAssert.AreEqual(new[] { "one " + new string('x', 400), "two", "three" }, Prompts(history));
    }

    // The history before what a session read again appends is the journal up to a length: the cut record that is
    // removed is not counted in it, or the first records the session writes would be read as earlier history too.
    [TestMethod]
    public async Task SessionOfAProviderThatKeepsItsConversation_WhoseLastRecordWasCut_HasEachEventOnce()
    {
        using var temp = TestTempDirectory.Create();
        string sessionId;
        await using (var runtime = CreateRuntime(temp.Path, new KeptConversationExecutor(), new ApiExecutor()))
        {
            await using var session = await runtime.CreateSessionAsync(CreateOptions(KeptProviderKey));
            sessionId = session.SessionId;
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("one") });
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("two") });
        }

        // A cut record longer than what the next turn writes.
        var layout = new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents"));
        var journal = Directory.EnumerateFiles(layout.SessionsRootPath, "*.jsonl", SearchOption.AllDirectories).Single();
        await using (var stream = new FileStream(journal, FileMode.Append, FileAccess.Write))
        {
            await stream.WriteAsync((byte[])[.. "{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"cut\",\"content\":\"caf"u8, .. new byte[16 * 1024]]);
        }

        var withCutRecord = new FileInfo(journal).Length;
        var kept = new KeptConversationExecutor();
        await using var resumedRuntime = CreateRuntime(temp.Path, kept, new ApiExecutor());
        await using var resumed = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions());
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("three") });

        var earlier = await kept.Requests.Single().EarlierConversation!.LoadAsync();
        CollectionAssert.AreEqual(new[] { "one", "kept #1", "two", "kept #2" }, Texts(earlier));
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, Prompts(await resumed.GetHistoryAsync()));

        // Read again by the same runtime, the journal ends inside what the cut record took: the turn written there
        // is of the history before, and is read.
        Assert.IsLessThan(withCutRecord, new FileInfo(journal).Length);
        await resumed.DisposeAsync();
        await using var again = await resumedRuntime.ResumeSessionAsync(sessionId, ResumeOptions());
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, Prompts(await again.GetHistoryAsync()));
        await again.SendAsync(new AgentSendOptions { Input = AgentInput.Text("four") });
        var before = await kept.Requests[^1].EarlierConversation!.LoadAsync();
        CollectionAssert.AreEqual(new[] { "one", "kept #1", "two", "kept #2", "three", "kept #1" }, Texts(before));
        CollectionAssert.AreEqual(new[] { "one", "two", "three", "four" }, Prompts(await again.GetHistoryAsync()));
    }

    private static AgentSessionCreateOptions CreateOptions(string providerKey)
        => new()
        {
            ProviderKey = providerKey,
            Model = "model-1",
            WorkingDirectory = "C:\\repo\\sample",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };

    private static AgentSessionResumeOptions ResumeOptions(string? providerKey = null)
        => new()
        {
            ProviderKey = providerKey,
            WorkingDirectory = "C:\\repo\\sample",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };

    private static string[] Texts(IEnumerable<AgentConversationMessage> conversation)
        => [.. conversation.Select(static message => string.Concat(message.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value)))];

    private static string[] Prompts(IEnumerable<AgentEvent> history)
        => [.. history.OfType<AgentContentCompletedEvent>().Where(static item => item.Kind is AgentContentKind.User).Select(static item => item.Content)];

    private static string[] Serialize(IEnumerable<AgentConversationMessage> conversation)
        => [.. conversation.Select(static message => JsonSerializer.Serialize(message, AgentJsonSerializerContext.Default.AgentConversationMessage))];

    private static void CopyDirectory(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
        }
    }

    private static AgentRuntime CreateRuntime(string root, KeptConversationExecutor kept, ApiExecutor api)
        => new(
            ModelProviderIds.OpenAIResponses,
            "Fixture",
            new AgentRuntimeOptions
            {
                StateRootPath = Path.Combine(root, "machine", "agents"),
                Providers =
                [
                    CreateRegistration(KeptProviderKey, "kept-cli", kept, isDefault: false),
                    CreateRegistration(ApiProviderKey, "openai-responses", api, isDefault: true),
                ],
            });

    private static AgentRuntimeProviderRegistration CreateRegistration(string key, string family, IModelProviderTurnExecutor executor, bool isDefault)
        => new()
        {
            Provider = new ModelProviderRuntimeDescriptor
            {
                ProtocolFamily = family,
                ProviderKey = key,
                DisplayName = key,
                TransportKind = AgentTransportKind.OpenAIResponses,
                BaseUri = new Uri("https://api.example.com/v1"),
                IsDefault = isDefault,
                Profile = new AgentProviderProfile { SupportsDeveloperRole = true, StreamsUsage = true, MaxTokensFieldName = "max_output_tokens" },
            },
            TurnExecutor = executor,
        };

    // A provider whose CLI keeps the conversation: what it holds is counted in its state.
    private sealed class KeptConversationExecutor : IModelProviderTurnExecutor, IAgentProviderKeptConversation
    {
        public List<AgentTurnRequest> Requests { get; } = [];

        public List<IReadOnlyList<AgentConversationMessage>> WholeConversations { get; } = [];

        public bool LoadsEarlierConversation { get; init; }

        public AgentSessionUsage? ReportedUsage { get; init; }

        public bool ToolFirst { get; init; }

        public Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new AgentCompactionOutcome(true, "Compacted by the provider.", PostCompactionTokens: 12));

        public async Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (LoadsEarlierConversation)
            {
                WholeConversations.Add(await AgentEarlierConversation.GetWholeConversationAsync(request, cancellationToken));
            }

            var turns = (request.State.ProviderState is { } state ? state.GetProperty("turns").GetInt32() : 0) + 1;
            var tool = ToolFirst && Requests.Count == 1;
            AgentMessagePart part = tool
                ? new AgentMessagePart.ToolCall("check-1", "check", JsonSerializer.SerializeToElement(new { }))
                : new AgentMessagePart.Text($"kept #{Requests.Count}");
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [part]),
                ProviderSessionId = "cli-conversation",
                ProviderState = JsonSerializer.SerializeToElement(new Dictionary<string, int> { ["turns"] = turns }),
                Usage = tool || ReportedUsage is null ? null : ReportedUsage with { UpdatedAt = DateTimeOffset.UtcNow },
            };
        }
    }

    // A provider CodeAlta sends the whole conversation to at each turn.
    private sealed class ApiExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog
    {
        public List<AgentTurnRequest> Requests { get; } = [];

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
            [
                new AgentModelInfo("model-1", "Model 1", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["inputTokenLimit"] = 1_000L }),
            ]);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            if (request.IsStandalone)
            {
                return Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("## Objective\nThe summary.")]),
                });
            }

            Requests.Add(request);
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text($"api #{Requests.Count}")]),
            });
        }
    }
}
