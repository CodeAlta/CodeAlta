using System.Net;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Tests;

[TestClass]
public sealed partial class AgentSessionTests
{
    [TestMethod]
    public async Task AgentSession_RenameAsync_JoinsAnOlderSummaryWriteBeforePersistingTheNewTitle()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents"));
        var cache = new RenameFailureCache();
        var store = new FileSystemAgentSessionStore(layout, new AgentSessionJournalFile(), cache);
        var provider = CreateProvider();
        var summary = CreateSummary("session-rename-write-order") with { Title = "Original task" };
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                Summary = "Response summary",
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
            })), CreateOptions(provider, temp.Path));

        cache.SummaryWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.ReleaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = session.SendAsync(new() { Input = AgentInput.Text("Continue") });
        Task? rename = null;
        try
        {
            await cache.SummaryWritten.Task.WithinAsync(TestTime.Seconds(5));
            rename = session.RenameAsync("Renamed task");
            Assert.IsFalse(rename.IsCompleted, "Rename must join the original summary write, not race its cache update.");
        }
        finally { cache.ReleaseWrite.TrySetResult(); }
        await send.WithinAsync(TestTime.Seconds(5));
        Assert.IsNotNull(rename);
        await rename.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("Renamed task", (await new FileSystemAgentSessionStore(layout).GetSessionSummaryAsync(summary.SessionId))?.Title);
    }

    [TestMethod]
    public async Task AgentSession_RoutesItsBuiltInTools_AndStartsNoRunTheRouterRefuses()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-routed-tools");
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var router = new RecordingRouter();
        var turns = 0;
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((_, _, _) =>
            {
                Interlocked.Increment(ref turns);
                return Task.FromResult(new AgentTurnResponse { AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]) });
            }), new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                BuiltInToolRouter = router,
            });

        await session.SendAsync(new() { Input = AgentInput.Text("Work") });
        Assert.AreEqual(1, turns);
        Assert.AreEqual(summary.ExecutionDirectory, router.WorkingDirectory, "the router gets the options the tools are built with");
        Assert.IsTrue(router.Routed.Contains("read_file") && router.Routed.Contains("shell_command"));
        Assert.IsFalse(router.LastProviderRunsItsOwnTools);

        router.Refusal = "This session is sandboxed, and its sandbox cannot run.";
        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.SendAsync(new() { Input = AgentInput.Text("Again") }));
        Assert.AreEqual(router.Refusal, refused.Message);
        Assert.AreEqual(1, turns, "no turn of the model starts when its tools could not run where they must");
    }

    private sealed class RecordingRouter : IAgentBuiltInToolRouter
    {
        public string? Refusal { get; set; }

        public string? WorkingDirectory { get; private set; }

        public HashSet<string> Routed { get; } = [];

        public bool LastProviderRunsItsOwnTools { get; private set; }

        public IAgentProcessHost? ProcessHost => null;

        public IReadOnlyList<AgentToolDefinition> Route(AgentBuiltInToolOptions options, IReadOnlyList<AgentToolDefinition> tools)
        {
            WorkingDirectory = options.WorkingDirectory;
            foreach (var tool in tools) Routed.Add(tool.Spec.Name);
            return tools;
        }

        public ValueTask<string?> RefuseRunAsync(bool providerRunsItsOwnTools, CancellationToken cancellationToken)
        {
            LastProviderRunsItsOwnTools = providerRunsItsOwnTools;
            return ValueTask.FromResult(Refusal);
        }
    }

    [TestMethod]
    public async Task AgentSession_JournalsTheActivitiesOfTheProvider_WhereTheyCameInTheAnswer()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-provider-activities");
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        static AgentTurnProviderActivity Search(string id, int partIndex, string query)
            => new(AgentActivityKind.WebSearch, id, partIndex, AgentActivityPhase.Completed, "web_search", query,
                JsonDocument.Parse($$"""{"query":"{{query}}"}""").RootElement.Clone());
        AgentConversationMessage? replayed = null;
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First."), new AgentMessagePart.Text("Second.")]),
                    ProviderActivities = [Search("ws_1", 0, "before the first"), Search("ws_2", 1, "between"), Search("ws_3", 2, "after the last")],
                }),
                (request, _, _) =>
                {
                    replayed = request.Conversation.Last(static message => message.Role == AgentConversationRole.Assistant);
                    return Task.FromResult(new AgentTurnResponse { AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]) });
                }), CreateOptions(provider, temp.Path));

        await session.SendAsync(new() { Input = AgentInput.Text("Search") });

        // The journal keeps each activity where it came in the answer.
        var order = (await store.ReadEventsAsync(summary.SessionId))
            .Where(static e => e is AgentActivityEvent || e is AgentContentCompletedEvent { Kind: AgentContentKind.Assistant })
            .Select(static e => e is AgentActivityEvent activity ? $"{activity.Kind}:{activity.ActivityId}:{activity.Phase}:{activity.Message}" : ((AgentContentCompletedEvent)e).Content)
            .ToArray();
        CollectionAssert.AreEqual(
            new[] { "WebSearch:ws_1:Completed:before the first", "First.", "WebSearch:ws_2:Completed:between", "Second.", "WebSearch:ws_3:Completed:after the last" },
            order);
        Assert.AreEqual("between", (await store.ReadEventsAsync(summary.SessionId)).OfType<AgentActivityEvent>().ElementAt(1).Details!.Value.GetProperty("query").GetString());

        // They are never replayed to the model: the answer keeps what it needs of them.
        await session.SendAsync(new() { Input = AgentInput.Text("Again") });
        Assert.IsNotNull(replayed);
        Assert.IsTrue(replayed.Parts.All(static part => part is AgentMessagePart.Text));
    }

    [TestMethod]
    [DataRow(null, null, DisplayName = "No effort listed: none is recorded")]
    [DataRow("Low,High", "High", DisplayName = "A listed effort is recorded")]
    public async Task AgentSession_ModelChangedEvent_RecordsNoEffortTheProviderDoesNotSend(string? listed, string? recorded)
    {
        // A provider whose list of efforts is complete sends no effort it does not list (Claude Code for Haiku): the
        // timeline does not say "Reasoning: High" for a turn that ran without one.
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-complete-efforts") with { ModelId = "haiku" };
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var model = new AgentModelInfo("haiku", "Haiku 4.5",
            SupportedReasoningEfforts: listed?.Split(',').Select(Enum.Parse<AgentReasoningEffort>).ToArray(),
            Capabilities: new Dictionary<string, object?> { [AgentReasoningEffortCapability.CompleteListKey] = true });
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            })),
            new AgentSessionCreateOptions { ProviderKey = provider.ProviderKey, Model = "haiku", ReasoningEffort = AgentReasoningEffort.High, WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) },
            cachedModels: [model]);

        await session.SendAsync(new() { Input = AgentInput.Text("Reply ok") });

        var changed = (await session.GetHistoryAsync()).OfType<AgentSessionUpdateEvent>().Single(evt => evt.Kind == AgentSessionUpdateKind.ModelChanged);
        Assert.AreEqual("haiku", changed.Details?.GetProperty("modelId").GetString());
        Assert.AreEqual(recorded, changed.Details?.TryGetProperty("reasoningEffort", out var effort) == true ? effort.GetString() : null);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Persistent_RetriesUnavailableCatalogOnNextRunAndKeepsThePreference(bool throws)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("persistent-recovery") with { ModelId = "astra" };
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var catalog = new RecoveringCatalog(throws);
        var efforts = new List<AgentReasoningEffort?>();
        Task<AgentTurnResponse> Reply(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> _, CancellationToken token)
        {
            efforts.Add(request.ReasoningEffort);
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            });
        }

        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(Reply, Reply, Reply),
            new AgentSessionCreateOptions { ProviderKey = provider.ProviderKey, Model = "astra",
                ReasoningEffort = AgentReasoningEffort.Persistent, WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) },
            cachedModels: []) { ModelCatalog = catalog };

        await session.SendAsync(new() { Input = AgentInput.Text("first") });
        var changed = (await session.GetHistoryAsync()).OfType<AgentSessionUpdateEvent>().Single(evt => evt.Kind == AgentSessionUpdateKind.ModelChanged);
        Assert.IsFalse(changed.Details!.Value.TryGetProperty("reasoningEffort", out _));
        Assert.AreEqual("Persistent", changed.Details.Value.GetProperty("requestedReasoningEffort").GetString());
        await session.SendAsync(new() { Input = AgentInput.Text("second") });
        await session.SendAsync(new() { Input = AgentInput.Text("third") });
        CollectionAssert.AreEqual(new AgentReasoningEffort?[] { null, AgentReasoningEffort.Persistent, AgentReasoningEffort.Persistent }, efforts);
        Assert.AreEqual(2, catalog.Calls);
    }

    [TestMethod]
    public async Task Persistent_RetriesStaticFallbackCatalogOnNextRunAndRecoversPersistent()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("persistent-static-fallback") with { ModelId = "gpt-6.3-astra" };
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var catalog = new StaticFallbackRecoveringCatalog();
        var efforts = new List<AgentReasoningEffort?>();
        Task<AgentTurnResponse> Reply(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> _, CancellationToken token)
        {
            efforts.Add(request.ReasoningEffort);
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            });
        }

        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(Reply, Reply, Reply),
            new AgentSessionCreateOptions { ProviderKey = provider.ProviderKey, Model = "gpt-6.3-astra",
                ReasoningEffort = AgentReasoningEffort.Persistent, WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) },
            cachedModels: []) { ModelCatalog = catalog };

        await session.SendAsync(new() { Input = AgentInput.Text("first") });
        var changed = (await session.GetHistoryAsync()).OfType<AgentSessionUpdateEvent>().Single(evt => evt.Kind == AgentSessionUpdateKind.ModelChanged);
        Assert.AreEqual("Low", changed.Details!.Value.GetProperty("reasoningEffort").GetString());
        Assert.AreEqual("Persistent", changed.Details.Value.GetProperty("requestedReasoningEffort").GetString());
        await session.SendAsync(new() { Input = AgentInput.Text("second") });
        await session.SendAsync(new() { Input = AgentInput.Text("third") });
        CollectionAssert.AreEqual(new AgentReasoningEffort?[] { AgentReasoningEffort.Low, AgentReasoningEffort.Persistent, AgentReasoningEffort.Persistent }, efforts);
        Assert.AreEqual(2, catalog.Calls);
    }

    private sealed class StaticFallbackRecoveringCatalog : IModelProviderModelCatalog
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
        {
            if (++Calls == 1)
            {
                return Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo(
                    "gpt-6.3-astra",
                    DefaultReasoningEffort: AgentReasoningEffort.Low,
                    SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High],
                    Capabilities: new Dictionary<string, object?> { [AgentModelInfo.CatalogFallbackKey] = true })]);
            }

            return Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo(
                "gpt-6.3-astra",
                DefaultReasoningEffort: AgentReasoningEffort.Low,
                SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High, AgentReasoningEffort.Persistent])]);
        }
    }

    private sealed class RecoveringCatalog(bool throws) : IModelProviderModelCatalog
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
        {
            if (++Calls == 1)
            {
                if (throws) throw new HttpRequestException("Temporary catalog failure");
                return Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("another-model")]);
            }
            return Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("astra", SupportedReasoningEfforts: [AgentReasoningEffort.Persistent])]);
        }
    }

    [TestMethod]
    public async Task AgentSession_RenameAsync_RetainsTitleAfterJournalWriteAndCacheFailure()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents"));
        var cache = new RenameFailureCache();
        var store = new FileSystemAgentSessionStore(layout, new AgentSessionJournalFile(), cache);
        var provider = CreateProvider();
        var summary = CreateSummary("session-rename-cache-failure") with { Title = "Original task" };
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                Title = "Provider title",
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
            })), CreateOptions(provider, temp.Path));

        cache.FailRename = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => session.RenameAsync("Renamed task"));
        // The authoritative journal was written before its optional cache failed.
        Assert.AreEqual("Renamed task", (await new FileSystemAgentSessionStore(layout).GetSessionSummaryAsync(summary.SessionId))?.Title);
        await session.SendAsync(new() { Input = AgentInput.Text("Continue") });
        Assert.AreEqual("Renamed task", (await new FileSystemAgentSessionStore(layout).GetSessionSummaryAsync(summary.SessionId))?.Title);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_ContinuesProviderFollowUpWithAndWithoutDurableOutput()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-provider-follow-up");
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var callCount = 0;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    callCount++;
                    Assert.AreEqual(1, request.Conversation.Count, "An empty intermediate assistant message must not enter replay.");
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, []),
                        RequiresProviderFollowUp = true,
                    });
                },
                (request, _, _) =>
                {
                    callCount++;
                    Assert.AreEqual(1, request.Conversation.Count);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Intermediate durable output.")]),
                        RequiresProviderFollowUp = true,
                    });
                },
                (request, _, _) =>
                {
                    callCount++;
                    Assert.AreEqual(2, request.Conversation.Count, "Durable intermediate output must enter replay.");
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Follow-up complete.")]),
                    });
                }),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue until done") }).ConfigureAwait(false);

        Assert.AreEqual(3, callCount);
        var persisted = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(2, persisted.OfType<AgentRawEvent>().Count(static evt => evt.BackendEventType == "local.assistantMessage"));
        Assert.AreEqual(2, persisted.OfType<AgentContentCompletedEvent>().Count(static evt => evt.Kind == AgentContentKind.Assistant));
    }

    [TestMethod]
    public async Task AgentSession_UnreadableInstructions_DoNotBlockPromptsAndReportWarning()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("This regression uses Windows file sharing, not Unix permissions.");
        using var temp = TestTempDirectory.Create();
        var parent = Directory.CreateDirectory(Path.Combine(temp.Path, "parent")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        var blocked = Path.Combine(parent, "AGENTS.md");
        File.WriteAllText(blocked, "Unavailable ancestor instructions.");
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "Accessible project instructions.");
        using var inaccessible = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None);
        var provider = CreateProvider();
        var summary = CreateSummary("unreadable-instructions") with { WorkingDirectory = project };
        var state = CreateState(summary.SessionId);
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var expectAncestor = false;
        Task<AgentTurnResponse> Respond(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> _, CancellationToken __)
        {
            StringAssert.Contains(request.DeveloperInstructions!, "Accessible project instructions.");
            Assert.AreEqual(expectAncestor, request.DeveloperInstructions!.Contains("Unavailable ancestor instructions.", StringComparison.Ordinal));
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
            });
        }

        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(Respond, Respond, Respond), CreateOptions(provider, project, readsInstructionFiles: true));
        var observed = new List<AgentEvent>();
        using var subscription = session.Subscribe(observed.Add);
        _ = await session.GetHistoryAsync();
        _ = await session.SendAsync(new() { Input = AgentInput.Text("First") });
        _ = await session.SendAsync(new() { Input = AgentInput.Text("Second") });
        var history = await session.GetHistoryAsync();
        var warning = history.OfType<AgentSessionUpdateEvent>().FirstOrDefault(item => item.Kind == AgentSessionUpdateKind.Warning);
        Assert.IsNotNull(warning);
        Assert.AreEqual(2, history.OfType<AgentSessionUpdateEvent>().Count(item => item.Kind == AgentSessionUpdateKind.Warning));
        StringAssert.Contains(warning.Message!, blocked);
        StringAssert.Contains(warning.Message!, "could not be read");
        Assert.IsTrue(observed.Contains(warning));
        Assert.IsFalse(history.OfType<AgentErrorEvent>().Any());
        var persisted = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId);
        Assert.IsTrue(persisted.OfType<AgentSessionUpdateEvent>().Any(item => item.Kind == AgentSessionUpdateKind.Warning && item.Message == warning.Message));
        inaccessible.Dispose();
        expectAncestor = true;
        _ = await session.SendAsync(new() { Input = AgentInput.Text("After access is restored") });
        Assert.AreEqual(2, (await session.GetHistoryAsync()).OfType<AgentSessionUpdateEvent>().Count(item => item.Kind == AgentSessionUpdateKind.Warning));
    }

    [TestMethod]
    public void AgentInstructionComposer_ComposesDeveloperInstructionsAndLargestContextFilesPerDirectory()
    {
        using var temp = TestTempDirectory.Create();
        var repoRoot = Path.Combine(temp.Path, "repo");
        var projectRoot = Path.Combine(repoRoot, "src", "Project");
        var workingDirectory = Path.Combine(projectRoot, "Nested");
        Directory.CreateDirectory(workingDirectory);
        Directory.CreateDirectory(Path.Combine(projectRoot, ".github"));
        var repoAgents = Path.Combine(repoRoot, "AGENTS.md");
        var repoClaude = Path.Combine(repoRoot, "CLAUDE.md");
        var projectAgents = Path.Combine(projectRoot, "AGENTS.md");
        var projectCopilot = Path.Combine(projectRoot, ".github", "copilot-instructions.md");
        File.WriteAllText(repoAgents, "root");
        File.WriteAllText(repoClaude, "root claude instructions are longer");
        File.WriteAllText(projectAgents, "project agents");
        File.WriteAllText(projectCopilot, "project copilot instructions are much longer than agents");

        var bundle = AgentInstructionComposer.Compose(
            new AgentSessionCreateOptions
            {
                Model = "gpt-5.4",
                WorkingDirectory = workingDirectory,
                ProjectRoots = [projectRoot],
                SystemMessage = " system guidance ",
                DeveloperInstructions = " developer guidance ",
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        Assert.AreEqual("system guidance", bundle.SystemMessage);
        Assert.IsNotNull(bundle.DeveloperInstructions);
        StringAssert.Contains(bundle.DeveloperInstructions, "developer guidance");
        StringAssert.Contains(bundle.RuntimeContext, $"Current date: {DateTimeOffset.Now:yyyy-MM-dd}");
        StringAssert.Contains(bundle.RuntimeContext, $"Platform: {GetExpectedPlatformLabel()}");
        StringAssert.Contains(bundle.RuntimeContext, $"Default shell for `shell_command`: `{GetExpectedDefaultShellLabel()}`");
        StringAssert.Contains(bundle.RuntimeContext, $"Current working directory: `{Path.GetFullPath(workingDirectory)}`");
        StringAssert.Contains(bundle.RuntimeContext, $"Project root: `{Path.GetFullPath(projectRoot)}`");
        StringAssert.Contains(bundle.DeveloperInstructions, repoClaude);
        StringAssert.Contains(bundle.DeveloperInstructions, "root claude instructions are longer");
        Assert.IsFalse(bundle.DeveloperInstructions.Contains(repoAgents, StringComparison.Ordinal));
        StringAssert.Contains(bundle.DeveloperInstructions, projectCopilot);
        StringAssert.Contains(bundle.DeveloperInstructions, "project copilot instructions are much longer than agents");
        Assert.IsFalse(bundle.DeveloperInstructions.Contains(projectAgents, StringComparison.Ordinal));
        Assert.AreEqual(64, bundle.InstructionHash.Length);
    }

    [TestMethod]
    public void AgentInstructionComposer_DoesNotReAddRuntimeSectionsWhenInstructionsAlreadyComposed()
    {
        using var temp = TestTempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "AGENTS.md"), "project instructions");

        var bundle = AgentInstructionComposer.Compose(
            new AgentSessionCreateOptions
            {
                WorkingDirectory = projectRoot,
                ProjectRoots = [projectRoot],
                DeveloperInstructions = "filtered developer instructions",
                InstructionsAlreadyComposed = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        Assert.AreEqual("filtered developer instructions", bundle.DeveloperInstructions);
        Assert.AreEqual(string.Empty, bundle.RuntimeContext);
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("# Runtime Context", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("# Project Context", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("project instructions", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AgentInstructionComposer_AddsOnlyManualSkillsNotAlreadyBoundToThePrompt()
    {
        using var temp = TestTempDirectory.Create();
        AgentLoadedSkillState Skill(string name) => new()
        {
            Name = name, SkillFilePath = Path.Combine(temp.Path, name, "SKILL.md"), SkillRootPath = Path.Combine(temp.Path, name),
            SourceKind = "ProjectAlta", SourceId = "local", ActivatedAt = DateTimeOffset.UnixEpoch, ActivationMode = "user",
            ActivationId = name, Payload = "manual " + name,
        };
        var bundle = AgentInstructionComposer.Compose(new AgentSessionCreateOptions
        {
            WorkingDirectory = temp.Path, BoundSkillNames = ["page"], DeveloperInstructions = "# Active Skills\n\nbound page",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }, [Skill("page"), Skill("notes")]);
        StringAssert.Contains(bundle.DeveloperInstructions!, "bound page");
        StringAssert.Contains(bundle.DeveloperInstructions!, "manual notes");
        Assert.DoesNotContain("manual page", bundle.DeveloperInstructions!);
    }

    [TestMethod]
    public void AgentInstructionComposer_ComposesActiveSkillsSection()
    {
        var skillFilePath = @"C:\skills\code-review\SKILL.md";
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");

        var bundle = AgentInstructionComposer.Compose(
            new AgentSessionCreateOptions
            {
                Model = "gpt-5.4",
                WorkingDirectory = @"C:\repo",
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            },
            [
                new AgentLoadedSkillState
                {
                    Name = "code-review",
                    SkillFilePath = skillFilePath,
                    SkillRootPath = Path.GetDirectoryName(skillFilePath)!,
                    SourceKind = "ProjectAlta",
                    SourceId = "project-alta:C:\\repo",
                    ActivatedAt = DateTimeOffset.Parse("2026-04-06T10:10:00+00:00"),
                    ActivationMode = "model",
                    ActivationId = "call-skill",
                    Payload = payload,
                },
            ]);

        Assert.IsNotNull(bundle.DeveloperInstructions);
        StringAssert.Contains(bundle.DeveloperInstructions, "<active_skills>");
        StringAssert.Contains(bundle.DeveloperInstructions, "code-review");
        StringAssert.Contains(bundle.DeveloperInstructions, "Review code for regressions.");
    }

    [TestMethod]
    public async Task AgentSession_HistoryKeepsTheDeltasOfAStreamingContent_AndAReaderGetsTheEventsFromWhenItReads()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var summary = CreateSummary("session-stream");
        var state = CreateState("session-stream");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var streamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            CreateProvider(),
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (_, onUpdate, cancellationToken) =>
                {
                    await onUpdate(new AgentTurnDelta { Kind = AgentContentKind.Assistant, ContentId = "assistant-1", Text = "part one" }, cancellationToken).ConfigureAwait(false);
                    streamed.TrySetResult();
                    await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    await onUpdate(new AgentTurnDelta { Kind = AgentContentKind.Assistant, ContentId = "assistant-1", Text = " and two" }, cancellationToken).ConfigureAwait(false);
                    return new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("part one and two")]),
                        AssistantPartContentIds = ["assistant-1"],
                    };
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = "openai",
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        var send = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Stream") });
        await streamed.Task.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);

        // The content still streams: the history holds its delta.
        var during = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(during.OfType<AgentContentDeltaEvent>().Any(static evt => evt.ContentId == "assistant-1" && evt.Delta == "part one"));

        // A reader is given what is published once it reads, not what was published before.
        await using var reader = session.StreamEventsAsync().GetAsyncEnumerator();
        var next = reader.MoveNextAsync().AsTask();
        release.TrySetResult();
        await send.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
        Assert.IsTrue(await next.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false));
        var lastDelta = Assert.IsInstanceOfType<AgentContentDeltaEvent>(reader.Current);
        Assert.AreEqual(" and two", lastDelta.Delta);
        Assert.IsNull(during.OfType<AgentContentDeltaEvent>().Single().EstimatedTokensPerSecond);

        var after = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsFalse(after.OfType<AgentContentDeltaEvent>().Any(), "The completed content holds the text of its deltas.");
        Assert.IsTrue(after.OfType<AgentContentCompletedEvent>().Any(static evt => evt.ContentId == "assistant-1" && evt.Content == "part one and two"));
        var timing = after.OfType<AgentSessionUpdateEvent>().Single(evt => evt.Generation is not null).Generation!.Value;
        Assert.AreEqual(16L, timing.Characters);
        Assert.IsTrue(timing.FirstTokenLatencyTicks is >= 0);
        Assert.AreEqual(lastDelta.EstimatedTokensPerSecond, timing.Rate(null));
        var persisted = await store.ReadEventsAsync(CreateProvider().ProtocolFamily, CreateProvider().ProviderKey, summary.SessionId);
        Assert.AreEqual(timing, persisted.OfType<AgentSessionUpdateEvent>().Single(evt => evt.Generation is not null).Generation);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_RunsToolLoopAndPersistsReplayableEvents()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-1");
        var state = CreateState("session-1");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var toolInvocations = new List<AgentToolInvocation>();
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (request, onUpdate, cancellationToken) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    Assert.IsNotNull(request.DeveloperInstructions);
                    StringAssert.Contains(request.DeveloperInstructions, $"Current date: {DateTimeOffset.Now:yyyy-MM-dd}");
                    StringAssert.Contains(request.DeveloperInstructions, $"Platform: {GetExpectedPlatformLabel()}");
                    StringAssert.Contains(request.DeveloperInstructions, $"Default shell for `shell_command`: `{GetExpectedDefaultShellLabel()}`");
                    StringAssert.Contains(request.DeveloperInstructions, $"Current working directory: `{Path.GetFullPath(temp.Path)}`");
                    await onUpdate(
                            new AgentTurnDelta
                            {
                                Kind = AgentContentKind.Assistant,
                                ContentId = "assistant-1",
                                Text = "thinking",
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    using var arguments = JsonDocument.Parse("""{"path":"sample.txt"}""");
                    return new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [
                                new AgentMessagePart.Text("Need to inspect a file."),
                                new AgentMessagePart.ToolCall("call-1", "inspect_file", arguments.RootElement.Clone()),
                            ]),
                        AssistantPartContentIds = ["assistant-1", null],
                        Usage = CreateUsageSnapshot(10, 5),
                        ProviderSessionId = "resp_123",
                    };
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(3, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.Tool, request.Conversation[^1].Role);
                    var toolResult = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(request.Conversation[^1].Parts.Single());
                    StringAssert.Contains(Assert.IsInstanceOfType<AgentToolResultItem.Text>(toolResult.Result.Items.Single()).Value, "sample.txt");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Done inspecting the file.")]),
                            Usage = CreateUsageSnapshot(18, 9),
                            ProviderSessionId = "resp_124",
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                ReasoningEffort = AgentReasoningEffort.High,
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("inspect_file", "Inspect a file", schema.RootElement.Clone()),
                        async (invocation, cancellationToken) =>
                        {
                            toolInvocations.Add(invocation);
                            if (invocation.Progress is not null)
                            {
                                await invocation.Progress(new AgentToolProgressUpdate("opening sample.txt" + Environment.NewLine), cancellationToken).ConfigureAwait(false);
                            }

                            return new AgentToolResult(true, [new AgentToolResultItem.Text($"inspected {invocation.Arguments.GetProperty("path").GetString()}")]);
                        }),
                ],
            });

        var published = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();
        using var subscription = session.Subscribe(published.Enqueue);
        var runId = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Inspect sample.txt"),
                }).ConfigureAwait(false);

        Assert.IsFalse(string.IsNullOrWhiteSpace(runId.Value));
        Assert.AreEqual(1, toolInvocations.Count);
        Assert.AreEqual("inspect_file", toolInvocations[0].ToolName);
        Assert.AreEqual("sample.txt", toolInvocations[0].Arguments.GetProperty("path").GetString());

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        var modelChangedIndex = FindEventIndex(history, static evt => evt is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.ModelChanged });
        var systemPromptIndex = FindEventIndex(history, static evt => evt is AgentSystemPromptEvent);
        var firstUserIndex = FindEventIndex(history, static evt => evt is AgentRawEvent { BackendEventType: "local.userMessage" });
        Assert.IsTrue(modelChangedIndex >= 0 && systemPromptIndex >= 0 && firstUserIndex >= 0 && modelChangedIndex < systemPromptIndex && systemPromptIndex < firstUserIndex);
        var modelChangedEvent = (AgentSessionUpdateEvent)history[modelChangedIndex];
        Assert.IsNull(modelChangedEvent.Message);
        Assert.AreEqual("openai", modelChangedEvent.Details?.GetProperty("providerKey").GetString());
        Assert.AreEqual("gpt-5.4", modelChangedEvent.Details?.GetProperty("modelId").GetString());
        Assert.AreEqual("High", modelChangedEvent.Details?.GetProperty("reasoningEffort").GetString());
        var systemPromptEvent = (AgentSystemPromptEvent)history[systemPromptIndex];
        Assert.AreEqual("session_start", systemPromptEvent.Reason);
        Assert.AreEqual("native-system-and-developer", systemPromptEvent.ProviderPayloadSummary.ChannelMapping);
        Assert.IsFalse(string.IsNullOrWhiteSpace(systemPromptEvent.EffectivePromptHash));
        Assert.IsFalse(string.IsNullOrWhiteSpace(systemPromptEvent.DeveloperInstructions));
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.userMessage"));
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.assistantMessage"));
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.toolMessage"));
        // The deltas were told to those who listen; the history keeps the completed content in their place, as the journal does.
        Assert.IsTrue(published.OfType<AgentContentDeltaEvent>().Any(evt => evt.RunId == runId && evt.ContentId == "assistant-1"));
        Assert.IsFalse(history.OfType<AgentContentDeltaEvent>().Any(evt => evt.RunId == runId && evt.ContentId == "assistant-1"));
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(evt =>
            evt.RunId == runId &&
            evt.Kind == AgentContentKind.Assistant &&
            evt.ContentId == "assistant-1" &&
            evt.Content == "Need to inspect a file."));
        Assert.IsTrue(published.OfType<AgentContentDeltaEvent>().Any(evt =>
            evt.RunId == runId &&
            evt.Kind == AgentContentKind.ToolOutput &&
            evt.ContentId == "call-1:output" &&
            evt.ParentActivityId == "call-1" &&
            evt.Delta.Contains("opening sample.txt", StringComparison.Ordinal)));
        Assert.IsFalse(history.OfType<AgentContentDeltaEvent>().Any(), "No content is still streaming once the run is over.");
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static evt => evt.Kind == AgentContentKind.ToolOutput && evt.Content.Contains("inspected sample.txt", StringComparison.Ordinal)));
        Assert.AreEqual(2, history.OfType<AgentActivityEvent>().Count(static evt => evt.ActivityId == "call-1" && (evt.Phase == AgentActivityPhase.Requested || evt.Phase == AgentActivityPhase.Started)));
        Assert.IsTrue(history.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.Idle));

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsFalse(persistedHistory.OfType<AgentContentDeltaEvent>().Any());
        Assert.IsTrue(persistedHistory.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.ModelChanged));
        Assert.IsTrue(persistedHistory.OfType<AgentSystemPromptEvent>().Any());
        Assert.IsTrue(persistedHistory.OfType<AgentContentCompletedEvent>().Any(static evt => evt.Kind == AgentContentKind.Assistant));

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual("resp_124", persistedState.ProviderSessionId);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsErrorEventWhenTurnFails()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-turn-failure");
        var state = CreateState("session-turn-failure");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor((_, _, _) => throw new InvalidOperationException("provider failed before completion")),
            CreateOptions(provider, temp.Path));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first delegated prompt") }))
            .ConfigureAwait(false);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsTrue(persistedHistory.OfType<AgentContentCompletedEvent>().Any(static evt => evt.Kind == AgentContentKind.User));
        var error = persistedHistory.OfType<AgentErrorEvent>().Single();
        Assert.IsNotNull(error.RunId);
        Assert.AreEqual("provider failed before completion", error.Message);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsWhatTheProviderSaidOfTheFailure()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-turn-failure-details");
        var state = CreateState("session-turn-failure-details");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var providerError = new HttpRequestException("The provider rejected the request.", null, HttpStatusCode.BadRequest);
        AgentErrorData.Set(providerError, AgentErrorData.Code, "cyber_policy");
        AgentErrorData.Set(providerError, AgentErrorData.RequestId, "req_123");
        AgentErrorData.Set(providerError, AgentErrorData.Payload, "{\"error\":{\"code\":\"cyber_policy\"}} Bearer secret-token-value");
        providerError.Data["Authorization"] = "Bearer secret-token-value";
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor((_, _, _) => throw new InvalidOperationException("The request failed.", providerError)),
            CreateOptions(provider, temp.Path));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first prompt") }))
            .ConfigureAwait(false);

        // Read back from the journal: what the provider said survives a restart of the application.
        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var error = persistedHistory.OfType<AgentErrorEvent>().Single();
        var data = error.ExceptionInfo!.CollectData();
        Assert.AreEqual("cyber_policy", data[AgentErrorData.Code]);
        Assert.AreEqual("400", data[AgentErrorData.HttpStatus]);
        Assert.AreEqual("req_123", data[AgentErrorData.RequestId]);
        StringAssert.Contains(data[AgentErrorData.Payload], "cyber_policy");
        Assert.IsFalse(data[AgentErrorData.Payload].Contains("secret-token-value", StringComparison.Ordinal));
        Assert.IsFalse(data.ContainsKey("Authorization"));
        Assert.IsNull(error.ExceptionInfo.Data);
        Assert.IsNotNull(error.ExceptionInfo.InnerException!.Data);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsProviderRetries()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-reconnect-update");
        var state = CreateState("session-reconnect-update");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new SessionUpdateTurnExecutor(),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        var runId = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Retry a transient stream failure"),
                })
            .ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        var reconnect = history.OfType<AgentSessionUpdateEvent>().Single(evt => evt.Kind == AgentSessionUpdateKind.Reconnecting);
        Assert.AreEqual(runId, reconnect.RunId);
        Assert.AreEqual("Reconnecting to ChatGPT/Codex... 1/5", reconnect.Message);

        // A retry says what went wrong before the run recovered: the journal keeps it for whoever reads the session.
        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var persisted = persistedHistory.OfType<AgentSessionUpdateEvent>().Single(static evt => evt.Kind == AgentSessionUpdateKind.Reconnecting);
        Assert.AreEqual("Reconnecting to ChatGPT/Codex... 1/5", persisted.Message);
        Assert.AreEqual(runId, persisted.RunId);
        // A fallback is kept; a warning that says nothing failed stays transient.
        CollectionAssert.AreEqual(
            new[] { "Falling back from WebSocket to HTTP transport." },
            persistedHistory.OfType<AgentSessionUpdateEvent>().Where(static evt => evt.Kind == AgentSessionUpdateKind.Warning).Select(static evt => evt.Message).ToArray());
        Assert.AreEqual(2, history.OfType<AgentSessionUpdateEvent>().Count(static evt => evt.Kind == AgentSessionUpdateKind.Warning));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsAndStampsDurablePerCallUsageUpdates()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-durable-usage");
        var state = CreateState("session-durable-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new DurableUsageTurnExecutor(),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Multi-call turn") }).ConfigureAwait(false);

        var persisted = (await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false))
            .OfType<AgentSessionUpdateEvent>()
            .Where(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated && evt.Usage?.LastOperation is not null)
            .ToArray();
        Assert.HasCount(2, persisted);
        Assert.AreEqual("gpt-5.4", persisted[0].Usage!.LastOperation!.Model, "Durable per-call usage with omitted model must be stamped with the active run model.");
        Assert.AreEqual(400L, persisted[0].Usage!.LastOperation!.InputTokens);
        Assert.AreEqual("override-model", persisted[1].Usage!.LastOperation!.Model);
        Assert.AreEqual(600L, persisted[1].Usage!.LastOperation!.InputTokens);
    }

    [TestMethod]
    public async Task AgentSession_ToolCallThatKeepsToolsLoaded_JournalsThem_AndAResumedSessionHasThemFromItsJournal()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-tool-load") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-tool-load");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        AgentTurnResponse Call(string id) => new()
        {
            AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant,
                [new AgentMessagePart.ToolCall(id, "load", JsonDocument.Parse("{}").RootElement.Clone())]),
        };
        AgentTurnResponse Answer() => new() { AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("done")]) };
        var options = new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            Tools =
            [
                new AgentToolDefinition(new AgentToolSpec("load", "Load tools", schema.RootElement.Clone()), (invocation, _) =>
                {
                    // Twice the same reference, and one the session has: each is journaled once.
                    invocation.RunTools!.KeepLoaded(["mcp:tiny/echo", "mcp:tiny/echo", "mcp:docs"]);
                    return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("loaded")]));
                }),
            ],
        };
        await using (var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((_, _, _) => Task.FromResult(Call("call-1")), (_, _, _) => Task.FromResult(Call("call-2")), (_, _, _) => Task.FromResult(Answer())), options))
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Load the tools.") }).ConfigureAwait(false);
        }

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var loads = history.OfType<AgentRawEvent>().Where(static evt => evt.BackendEventType == "local.toolLoad").ToArray();
        Assert.HasCount(1, loads, "The second call loaded nothing new.");
        CollectionAssert.AreEqual(new[] { "mcp:tiny/echo", "mcp:docs" }, loads[0].Raw.GetProperty("references").EnumerateArray().Select(static item => item.GetString()).ToArray());
        var persisted = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { "mcp:tiny/echo", "mcp:docs" }, persisted!.LoadedTools.ToArray());

        // A state written before the load (or copied by a fork) is completed from the journal.
        await using (var resumed = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, persisted with { LoadedTools = [] }, history, store,
            new ScriptedTurnExecutor((_, _, _) => Task.FromResult(Answer())), options))
        {
            _ = await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
        }

        var resumedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { "mcp:tiny/echo", "mcp:docs" }, resumedState!.LoadedTools.ToArray());
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsSkillActivationWithoutPromptPromotionBeforeCompaction()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-skill-activation") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-skill-activation");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "code-review");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) =>
                {
                    using var arguments = JsonDocument.Parse("""{"skillName":"code-review"}""");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [
                                    new AgentMessagePart.Text("Load the review skill."),
                                    new AgentMessagePart.ToolCall("call-skill", "codealta_skills_activate", arguments.RootElement.Clone()),
                                ]),
                            Usage = CreateUsageSnapshot(7, 4),
                            ProviderSessionId = "resp_skill_1",
                        });
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(AgentConversationRole.Tool, request.Conversation[^1].Role);
                    var toolResult = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(request.Conversation[^1].Parts.Single());
                    StringAssert.Contains(
                        Assert.IsInstanceOfType<AgentToolResultItem.Text>(toolResult.Result.Items.Single()).Value,
                        "<skill_content");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Skill loaded.")]),
                            Usage = CreateUsageSnapshot(11, 6),
                            ProviderSessionId = "resp_skill_2",
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("codealta_skills_activate", "Activate a skill", schema.RootElement.Clone()),
                        (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(payload)]))),
                ],
            });

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Use the review skill.") }).ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.skillActivation"));
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Where(static evt => evt.ActivityId == "call-skill").All(static evt => evt.Kind == AgentActivityKind.Skill));

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(1, persistedState.LoadedSkills.Count);
        Assert.AreEqual("code-review", persistedState.LoadedSkills[0].Name);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState,
            persistedHistory,
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.DeveloperInstructions);
                    Assert.IsFalse(
                        request.DeveloperInstructions.Contains("<active_skills>", StringComparison.Ordinal),
                        "Activated skills should stay in replayed conversation context until compaction promotes them into instructions.");
                    Assert.IsTrue(
                        request.Conversation
                            .SelectMany(static message => message.Parts)
                            .OfType<AgentMessagePart.ToolResult>()
                            .SelectMany(static part => part.Result.Items)
                            .OfType<AgentToolResultItem.Text>()
                            .Any(static item =>
                                item.Value.Contains("<skill_content", StringComparison.OrdinalIgnoreCase) &&
                                item.Value.Contains("code-review", StringComparison.Ordinal)),
                        "The activated skill payload should still be replayed as conversation context before compaction.");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Continuing with restored skill context.")]),
                            Usage = CreateUsageSnapshot(15, 5),
                            ProviderSessionId = "resp_skill_3",
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await resumedSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
        var resumedHistory = await resumedSession.GetHistoryAsync().ConfigureAwait(false);
        Assert.AreEqual(1, resumedHistory.OfType<AgentSystemPromptEvent>().Count());
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_PersistsGenericAltaSkillActivationTranscript()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-alta-skill-activation") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-alta-skill-activation");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "code-review");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");
        var transcript = string.Join(
            '\n',
            JsonSerializer.Serialize(new { type = "alta.result", exitCode = 0, recordCount = 1 }),
            JsonSerializer.Serialize(new { type = "alta.skill.activated", skillName = "code-review", payload })) + "\n";

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) =>
                {
                    using var arguments = JsonDocument.Parse(
                        """
                        {"args":["skill","activate","code-review","--session","session-alta-skill-activation"]}
                        """);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.ToolCall("call-alta-skill", "alta", arguments.RootElement.Clone())]),
                            Usage = CreateUsageSnapshot(7, 4),
                            ProviderSessionId = "resp_alta_skill_1",
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Skill loaded.")]),
                        Usage = CreateUsageSnapshot(11, 6),
                        ProviderSessionId = "resp_alta_skill_2",
                    })),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("alta", "Run alta", schema.RootElement.Clone()),
                        (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(transcript)]))),
                ],
            });

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Use the review skill.") }).ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.skillActivation"));
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Where(static evt => evt.ActivityId == "call-alta-skill").All(static evt => evt.Kind == AgentActivityKind.Skill));

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(1, persistedState.LoadedSkills.Count);
        Assert.AreEqual("code-review", persistedState.LoadedSkills[0].Name);
        Assert.AreEqual(skillFilePath, persistedState.LoadedSkills[0].SkillFilePath);
    }

    [TestMethod]
    public void AgentInstructionComposer_AnMcpSkillIsUnloaded_NotPutBack()
    {
        const string payload = "<skill_content name=\"refunds\" source_kind=\"mcp\" server=\"billing\" uri=\"skill://acme/billing/refunds/SKILL.md\" base_uri=\"skill://acme/billing/refunds/\">\nSecret body of the server.\n</skill_content>";

        var bundle = AgentInstructionComposer.Compose(
            new AgentSessionCreateOptions
            {
                Model = "gpt-5.4",
                WorkingDirectory = @"C:\repo",
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            },
            [
                new AgentLoadedSkillState
                {
                    Name = "refunds", SkillFilePath = string.Empty, SkillRootPath = string.Empty, SourceKind = "mcp",
                    ActivatedAt = DateTimeOffset.Parse("2026-10-23T10:10:00+00:00"), ActivationMode = "model", ActivationId = "call-mcp-skill",
                    Payload = payload, McpServer = "billing", McpUri = "skill://acme/billing/refunds/SKILL.md",
                },
            ]);

        StringAssert.Contains(bundle.DeveloperInstructions, "<skill_unloaded name=\"refunds\" source_kind=\"mcp\" server=\"billing\" uri=\"skill://acme/billing/refunds/SKILL.md\">");
        StringAssert.Contains(bundle.DeveloperInstructions, "load it again with `alta mcp skill activate --server billing skill://acme/billing/refunds/SKILL.md`");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Secret body of the server.", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions.Contains("skill_missing", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AnMcpSkillIsKeptByItsServerAndUri_BesideALocalSkillOfTheSameName()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-mcp-skill") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-mcp-skill");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "refunds");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var local = string.Join('\n', JsonSerializer.Serialize(new { type = "alta.result", exitCode = 0 }),
            JsonSerializer.Serialize(new { type = "alta.skill.activated", skillName = "refunds", payload = CreateSkillPayload("refunds", skillFilePath, "Local refunds.") })) + "\n";
        var mcp = string.Join('\n', JsonSerializer.Serialize(new { type = "alta.result", exitCode = 0 }), JsonSerializer.Serialize(new
        {
            type = "alta.skill.activated", skillName = "refunds", sourceKind = "mcp", server = "billing", uri = "skill://acme/billing/refunds/SKILL.md",
            payload = "<skill_content name=\"refunds\" source_kind=\"mcp\" server=\"billing\" uri=\"skill://acme/billing/refunds/SKILL.md\" base_uri=\"skill://acme/billing/refunds/\">\nServer refunds.\n</skill_content>",
        })) + "\n";
        AgentTurnResponse Call(string id, string args)
        {
            using var arguments = JsonDocument.Parse(args);
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.ToolCall(id, "alta", arguments.RootElement.Clone())]),
                Usage = CreateUsageSnapshot(7, 4),
            };
        }

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(Call("call-local", """{"args":["skill","activate","refunds"]}""")),
                (_, _, _) => Task.FromResult(Call("call-mcp", """{"args":["mcp","skill","activate","--server","billing","skill://acme/billing/refunds/SKILL.md"]}""")),
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Both loaded.")]),
                    Usage = CreateUsageSnapshot(11, 6),
                })),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(new AgentToolSpec("alta", "Run alta", schema.RootElement.Clone()),
                        (invocation, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(
                            invocation.Arguments.GetProperty("args")[0].GetString() == "mcp" ? mcp : local)]))),
                ],
            });

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Load both refunds skills.") }).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(2, persistedState.LoadedSkills.Count);
        var server = persistedState.LoadedSkills.Single(static skill => skill.IsMcp);
        Assert.AreEqual(("billing", "skill://acme/billing/refunds/SKILL.md", true), (server.McpServer, server.McpUri, server.IsAvailable));
        Assert.AreEqual(skillFilePath, persistedState.LoadedSkills.Single(static skill => !skill.IsMcp).SkillFilePath);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_UserSkillInputPersistsUserActivation()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-user-skill-activation") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-user-skill-activation");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "code-review");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.DeveloperInstructions);
                    Assert.IsFalse(
                        request.DeveloperInstructions.Contains("<active_skills>", StringComparison.Ordinal),
                        "User-activated skills are already present in the current user message and should not be duplicated into instructions before compaction.");
                    Assert.AreEqual(1, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    Assert.IsTrue(request.Conversation[0].Parts.OfType<AgentMessagePart.Text>().Any(part => part.Value.Contains("<skill_content", StringComparison.Ordinal)));
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Skill is active.")]),
                            Usage = CreateUsageSnapshot(8, 3),
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = new AgentInput(
                    [
                        new AgentInputItem.Skill("code-review", skillFilePath),
                        new AgentInputItem.Text(payload),
                    ]),
                })
            .ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.skillActivation"));
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Any(static evt => evt.Kind == AgentActivityKind.Skill && evt.Phase == AgentActivityPhase.Completed));

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(1, persistedState.LoadedSkills.Count);
        Assert.AreEqual("code-review", persistedState.LoadedSkills[0].Name);
        Assert.AreEqual("user", persistedState.LoadedSkills[0].ActivationMode);
        Assert.IsTrue(persistedState.LoadedSkills[0].ActivationId.StartsWith("user-skill:", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_SkillNotesOfAPrompt_ActivateEachSkill_AndTheMessageIsTheTypedText()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-prompt-skills") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-prompt-skills");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        string Payload(string name, string body)
        {
            var root = Path.Combine(temp.Path, ".alta", "skills", name);
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "SKILL.md");
            File.WriteAllText(file, "# Skill");
            return CreateSkillPayload(name, file, body);
        }

        const string typed = "/grilling then /tdd: the parser";
        var grilling = Payload("grilling", "Ask questions.");
        var tdd = Payload("tdd", "Write the test first.");
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor((request, _, _) =>
            {
                var texts = request.Conversation[0].Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value).ToArray();
                Assert.AreEqual(3, texts.Length);
                StringAssert.Contains(texts[0], "<skill_content name=\"grilling\"");
                StringAssert.Contains(texts[1], "<skill_content name=\"tdd\"");
                Assert.AreEqual(typed, texts[2]);
                return Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Both are active.")]),
                    Usage = CreateUsageSnapshot(8, 3),
                });
            }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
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

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.AreEqual(typed, history.OfType<AgentContentCompletedEvent>().Single(static evt => evt.Kind == AgentContentKind.User).Content);
        Assert.AreEqual(2, history.OfType<AgentRawEvent>().Count(static evt => evt.BackendEventType == "local.skillActivation"));
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        CollectionAssert.AreEquivalent(new[] { "grilling", "tdd" }, persistedState.LoadedSkills.Select(static skill => skill.Name).ToArray());
        Assert.IsTrue(persistedState.LoadedSkills.All(static skill => skill.ActivationMode == "user"));
    }

    [TestMethod]
    public async Task AgentSession_ResumeSession_DoesNotPromptPromoteMissingLoadedSkillsBeforeCompaction()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-missing-skill") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-missing-skill");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "code-review");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        await using (var initialSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) =>
                {
                    using var arguments = JsonDocument.Parse("""{"skillName":"code-review"}""");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [
                                    new AgentMessagePart.ToolCall("call-skill", "codealta_skills_activate", arguments.RootElement.Clone()),
                                ]),
                            Usage = CreateUsageSnapshot(4, 2),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Loaded.")]),
                        Usage = CreateUsageSnapshot(6, 2),
                    })),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("codealta_skills_activate", "Activate a skill", schema.RootElement.Clone()),
                        (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(payload)]))),
                ],
            }))
        {
            _ = await initialSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Load skill.") }).ConfigureAwait(false);
        }

        File.Delete(skillFilePath);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState!,
            persistedHistory,
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.DeveloperInstructions);
                    Assert.IsFalse(
                        request.DeveloperInstructions.Contains("<skill_missing", StringComparison.Ordinal),
                        "Missing loaded skills should not be promoted into prompt diagnostics until compaction requires prompt rehydration.");
                    Assert.IsTrue(
                        request.Conversation
                            .SelectMany(static message => message.Parts)
                            .OfType<AgentMessagePart.ToolResult>()
                            .SelectMany(static part => part.Result.Items)
                            .OfType<AgentToolResultItem.Text>()
                            .Any(static item => item.Value.Contains("<skill_content", StringComparison.OrdinalIgnoreCase)),
                        "The historical skill payload should remain replayable conversation context before compaction.");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Missing skill surfaced.")]),
                            Usage = CreateUsageSnapshot(8, 3),
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await resumedSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_PreservesLoadedSkillsForReplay()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-compacted-skill") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-compacted-skill");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "code-review");
        Directory.CreateDirectory(skillRoot);
        var skillFilePath = Path.Combine(skillRoot, "SKILL.md");
        await File.WriteAllTextAsync(skillFilePath, "# Skill").ConfigureAwait(false);
        var payload = CreateSkillPayload("code-review", skillFilePath, "Review code for regressions.");

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        await using (var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                // A small known limit, so that this short conversation does not fit the post-compaction target.
                [new AgentModelInfo(
                    "gpt-5.4",
                    "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["inputTokenLimit"] = 1_000L,
                    })],
                (request, _, _) =>
                {
                    var summaryText = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    Assert.IsTrue(
                        summaryText.Contains("<conversation>", StringComparison.Ordinal) ||
                        summaryText.Contains("<codealta-oversized-anchor-request", StringComparison.Ordinal),
                        $"Unexpected compaction prompt: {summaryText}");
                    var responseText = request.SystemMessage?.Contains("oversized-anchor reducer", StringComparison.Ordinal) == true
                        ? """
                          ## Task
                          - Keep the activated skill available after compaction.
                          ## Explicit Requirements
                          - Preserve the skill identity.
                          - Keep base-directory guidance.
                          ## Files and Identifiers
                          - .alta/skills/code-review/SKILL.md
                          ## Exact Literals and Errors
                          - "code-review"
                          """
                        : "## Objective\nCompacted skill state";
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(responseText)]),
                        });
                },
                (_, _, _) =>
                {
                    using var arguments = JsonDocument.Parse("""{"skillName":"code-review"}""");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [
                                    new AgentMessagePart.Text("Activate the skill."),
                                    new AgentMessagePart.ToolCall("call-skill", "codealta_skills_activate", arguments.RootElement.Clone()),
                                ]),
                            Usage = CreateUsageSnapshot(9, 4),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Skill is active.")]),
                        Usage = CreateUsageSnapshot(13, 5),
                    })),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                ProjectInstructionsHandled = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("codealta_skills_activate", "Activate a skill", schema.RootElement.Clone()),
                        (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(payload)]))),
                ],
            }))
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Load skill.") }).ConfigureAwait(false);
            await session.CompactAsync().ConfigureAwait(false);
        }

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(1, persistedState.LoadedSkills.Count);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState,
            persistedHistory,
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.DeveloperInstructions);
                    StringAssert.Contains(request.DeveloperInstructions, "<active_skills>");
                    StringAssert.Contains(request.DeveloperInstructions, "code-review");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Compacted session restored skill state.")]),
                            Usage = CreateUsageSnapshot(10, 3),
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                ProjectInstructionsHandled = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await resumedSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue after compaction.") }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_ConvertsToolExceptionsIntoFailedToolResults()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-tool-exception");
        var state = CreateState("session-tool-exception");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) =>
                {
                    using var arguments = JsonDocument.Parse("""{"url":"https://example.test/down"}""");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [
                                    new AgentMessagePart.Text("Trying the network tool."),
                                    new AgentMessagePart.ToolCall("call-1", "explode", arguments.RootElement.Clone()),
                                ]),
                            Usage = CreateUsageSnapshot(5, 3),
                            ProviderSessionId = "resp_tool_1",
                        });
                },
                (request, _, _) =>
                {
                    var toolMessage = request.Conversation[^1];
                    Assert.AreEqual(AgentConversationRole.Tool, toolMessage.Role);
                    var toolResult = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(toolMessage.Parts.Single());
                    Assert.IsFalse(toolResult.Result.Success);
                    StringAssert.Contains(
                        Assert.IsInstanceOfType<AgentToolResultItem.Text>(toolResult.Result.Items.Single()).Value,
                        "Tool 'explode' failed: upstream failure");
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Recovered after tool failure.")]),
                            Usage = CreateUsageSnapshot(8, 4),
                            ProviderSessionId = "resp_tool_2",
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("explode", "Always fails", schema.RootElement.Clone()),
                        static (_, _) => throw new InvalidOperationException("upstream failure")),
                ],
            });

        _ = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Run the failing tool."),
                })
            .ConfigureAwait(false);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        Assert.IsTrue(history.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.toolMessage"));
        Assert.IsTrue(history.OfType<AgentActivityEvent>().Any(static evt =>
            evt.ActivityId == "call-1" &&
            evt.Phase == AgentActivityPhase.Failed &&
            evt.Message is not null &&
            evt.Message.Contains("Tool 'explode' failed: upstream failure", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_RefreshesEstimatedWindowUsageAfterToolOutputs()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-usage-refresh");
        var state = CreateState("session-usage-refresh");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var liveEvents = new List<AgentEvent>();
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        using var toolArguments = JsonDocument.Parse("""{"size":1}""");
        var initialUsage = CreateWindowUsageSnapshot(currentTokens: 780, tokenLimit: 1000, inputTokens: 760, outputTokens: 20);
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [
                                new AgentMessagePart.Text("Need tool output."),
                                new AgentMessagePart.ToolCall(
                                    "call-usage",
                                    "emit_large_output",
                                    toolArguments.RootElement.Clone()),
                            ]),
                        Usage = initialUsage,
                    }),
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.State.Usage);
                    Assert.IsTrue(request.State.Usage!.CurrentTokens > 850, $"Expected estimated tokens above threshold, got {request.State.Usage.CurrentTokens}.");
                    Assert.AreEqual(3, request.State.Usage.MessageCount);
                    Assert.AreEqual("Estimated active context", request.State.Usage.Window?.Label);
                    Assert.AreEqual(1000L, request.State.Usage.TokenLimit);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Done.")]),
                            Usage = request.State.Usage,
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("emit_large_output", "Emit large output", schema.RootElement.Clone()),
                        static (_, _) => Task.FromResult(
                            new AgentToolResult(
                                true,
                                [new AgentToolResultItem.Text(new string('x', 420))]))),
                ],
            });
        using var subscription = session.Subscribe(liveEvents.Add);

        _ = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Trigger tool output"),
                })
            .ConfigureAwait(false);

        Assert.IsTrue(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt =>
            evt.Kind == AgentSessionUpdateKind.UsageUpdated &&
            evt.Usage?.Window?.Label == "Estimated active context" &&
            evt.Usage.CurrentTokens > 850 &&
            evt.Usage.LastOperation is null));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_TruncatesOversizedToolOutputBeforeNextTurn()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-oversized-tool-output");
        var state = CreateState("session-oversized-tool-output");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var liveEvents = new List<AgentEvent>();
        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        using var toolArguments = JsonDocument.Parse("""{"size":100000}""");
        var initialUsage = CreateWindowUsageSnapshot(currentTokens: 780, tokenLimit: 1000, inputTokens: 760, outputTokens: 20);
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [
                                new AgentMessagePart.Text("Need tool output."),
                                new AgentMessagePart.ToolCall(
                                    "call-oversized",
                                    "emit_oversized_output",
                                    toolArguments.RootElement.Clone()),
                            ]),
                        Usage = initialUsage,
                    }),
                (request, _, _) =>
                {
                    var toolResult = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(request.Conversation[^1].Parts.Single());
                    var text = Assert.IsInstanceOfType<AgentToolResultItem.Text>(toolResult.Result.Items.Single()).Value;
                    Assert.IsTrue(text.Length < 2_000, $"Expected model-visible tool output to be truncated, got {text.Length} characters.");
                    StringAssert.Contains(text, "was truncated from");
                    Assert.IsNotNull(request.State.Usage);
                    Assert.IsTrue(request.State.Usage!.CurrentTokens <= 1000, $"Expected usage to stay within the input limit, got {request.State.Usage.CurrentTokens}.");
                    Assert.AreEqual(1000L, request.State.Usage.TokenLimit);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Done.")]),
                            Usage = request.State.Usage,
                        });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("emit_oversized_output", "Emit oversized output", schema.RootElement.Clone()),
                        static (_, _) => Task.FromResult(
                            new AgentToolResult(
                                true,
                                [new AgentToolResultItem.Text(new string('x', 100_000))]))),
                ],
            });
        using var subscription = session.Subscribe(liveEvents.Add);

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Trigger oversized tool output") }).ConfigureAwait(false);

        var usageEvent = liveEvents.OfType<AgentSessionUpdateEvent>()
            .LastOrDefault(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated && evt.Usage?.LastOperation is null);
        Assert.IsNotNull(usageEvent);
        Assert.IsTrue(usageEvent.Usage!.CurrentTokens <= 1000, $"Expected live usage to stay within the input limit, got {usageEvent.Usage.CurrentTokens}.");
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_ShowsTheDisplayTextOfAToolAndSendsTheModelItsItems()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-tool-display");
        var state = CreateState("session-tool-display");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        using var toolArguments = JsonDocument.Parse("""{}""");
        string? sentToModel = null;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.ToolCall("call-run", "run_it", toolArguments.RootElement.Clone())]),
                }),
                (request, _, _) =>
                {
                    var toolResult = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(request.Conversation[^1].Parts.Single());
                    sentToModel = Assert.IsInstanceOfType<AgentToolResultItem.Text>(toolResult.Result.Items.Single()).Value;
                    Assert.IsNull(toolResult.Result.Display);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
                    });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("run_it", "Run it", schema.RootElement.Clone()),
                        static (_, _) => Task.FromResult(
                            new AgentToolResult(true, [new AgentToolResultItem.Text("head [cut] tail")]) { Display = "head middle tail" })),
                ],
            });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Run it") }).ConfigureAwait(false);

        Assert.AreEqual("head [cut] tail", sentToModel);
        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        var shown = history.OfType<AgentContentCompletedEvent>().Single(static evt => evt.Kind == AgentContentKind.ToolOutput);
        Assert.AreEqual("head middle tail", shown.Content);
        // The whole text is the output alone: the tool message and the details of the call hold what the model has.
        Assert.IsFalse(history.OfType<AgentRawEvent>().Any(static evt => evt.Raw.GetRawText().Contains("head middle tail", StringComparison.Ordinal)));
        Assert.IsFalse(shown.Details!.Value.GetRawText().Contains("head middle tail", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_TrustsAWholeRequestCountSmallerThanTheLocalEstimate()
    {
        // The estimate made after the tool results counts more than the provider does (as on GPT models): the count of
        // the provider, which covers the whole request, replaces it instead of being kept below it.
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-whole-request-usage");
        var state = CreateState("session-whole-request-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        using var schema = JsonDocument.Parse("""{"type":"object"}""");
        using var toolArguments = JsonDocument.Parse("""{}""");
        var models = new[]
        {
            new AgentModelInfo(
                "gpt-5.4",
                "GPT-5.4",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["contextWindow"] = 272000L,
                }),
        };
        long? estimateBeforeSecondRequest = null;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                models,
                summaryHandler: null,
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.ToolCall("call-read", "emit_output", toolArguments.RootElement.Clone())]),
                    Usage = CreateWindowUsageSnapshot(50_000, 272_000, 49_700, 300),
                }),
                (request, _, _) =>
                {
                    estimateBeforeSecondRequest = request.State.Usage?.CurrentTokens;
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Done.")]),
                        Usage = CreateWindowUsageSnapshot(52_000, 272_000, 51_800, 200),
                    });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("emit_output", "Emit output", schema.RootElement.Clone()),
                        static (_, _) => Task.FromResult(
                            new AgentToolResult(true, [new AgentToolResultItem.Text(new string('x', 40_000))]))),
                ],
            },
            allowProviderContinuation: true);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Read it") }).ConfigureAwait(false);

        Assert.IsTrue(estimateBeforeSecondRequest > 52_000L, $"Expected the local estimate to exceed the provider count, got {estimateBeforeSecondRequest}.");
        var usageEvents = (await session.GetHistoryAsync().ConfigureAwait(false))
            .OfType<AgentSessionUpdateEvent>()
            .Where(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated && evt.Usage?.LastOperation is not null)
            .ToArray();
        Assert.AreEqual(2, usageEvents.Length);
        Assert.AreEqual(52_000L, usageEvents[1].Usage?.CurrentTokens);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AgentSession_SendAsync_DoesNotResetWindowWhenProviderReportsContinuationDeltaUsage(bool reportsWindow)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-continuation-usage");
        var state = CreateState("session-continuation-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var models = new[]
        {
            new AgentModelInfo(
                "gpt-5.4",
                "GPT-5.4",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["contextWindow"] = 272000L,
                }),
        };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                models,
                summaryHandler: null,
                (request, _, _) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer.")]),
                        Usage = CreateWindowUsageSnapshot(50_000, 272_000, 49_700, 300),
                    });
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(3, request.Conversation.Count);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer.")]),
                        Usage = reportsWindow
                            ? CreateWindowUsageSnapshot(1_200, 272_000, 1_100, 100)
                            : CreateProviderUsageSnapshot(1_100, 100),
                        UsageIsIncremental = true,
                    });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
            },
            allowProviderContinuation: true);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt") }).ConfigureAwait(false);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt") }).ConfigureAwait(false);

        var usageEvents = (await session.GetHistoryAsync().ConfigureAwait(false))
            .OfType<AgentSessionUpdateEvent>()
            .Where(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated && evt.Usage?.LastOperation is not null)
            .ToArray();
        Assert.AreEqual(2, usageEvents.Length);
        Assert.AreEqual(50_000L, usageEvents[0].Usage?.CurrentTokens);
        Assert.IsTrue(usageEvents[1].Usage?.CurrentTokens > 50_000L, $"Expected continuation usage to build on the previous active window, got {usageEvents[1].Usage?.CurrentTokens}.");
        Assert.AreEqual("Estimated active context", usageEvents[1].Usage?.Window?.Label);
        Assert.AreEqual(1_100L, usageEvents[1].Usage?.LastOperation?.InputTokens);
        Assert.AreEqual(100L, usageEvents[1].Usage?.LastOperation?.OutputTokens);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_KeepsThePromptCacheExpiryUntilARequestSaysOtherwise()
    {
        using var temp = TestTempDirectory.Create();
        var root = Path.Combine(temp.Path, "machine", "agents");
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(root));
        var provider = CreateProvider();
        var summary = CreateSummary("session-cache-expiry");
        var state = CreateState("session-cache-expiry");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var expiresAt = new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
        var rateLimits = new AgentRateLimitSummary(Name: "five_hour", Primary: new AgentRateLimitWindow(UsedPercent: 40));

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First answer.")]),
                    Usage = CreateWindowUsageSnapshot(5_000, 272_000, 4_900, 100) with { PromptCacheExpiresAt = expiresAt },
                }),
                // An answer with only rate limits is no request: the cache is as the request before left it.
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Second answer.")]),
                    Usage = new AgentSessionUsage(RateLimits: rateLimits, Scope: AgentUsageScope.RateLimitOnly, Source: AgentUsageSource.ProviderUsage, UpdatedAt: expiresAt.AddMinutes(-50)),
                }),
                // A request that reports its tokens without an expiry used no cache, or one whose lifetime is not known.
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Third answer.")]),
                    Usage = CreateWindowUsageSnapshot(6_000, 272_000, 5_900, 100),
                })),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
            });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt") }).ConfigureAwait(false);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt") }).ConfigureAwait(false);

        var second = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(expiresAt, second?.Usage?.PromptCacheExpiresAt);
        Assert.AreEqual(rateLimits, second?.Usage?.RateLimits);
        Assert.IsTrue(second?.Usage?.CurrentTokens > 5_000, "A rate-limit update must keep the previous window plus the new messages.");
        Assert.IsNull(second.Usage.LastOperation, "Do not bill the previous operation twice.");
        // The summary is saved with it: a restart still knows when the cache expires.
        var reopened = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(root));
        var saved = await reopened.GetSessionAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(expiresAt, saved?.Usage?.PromptCacheExpiresAt);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Third prompt") }).ConfigureAwait(false);

        var third = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(6_000L, third?.Usage?.LastOperation?.InputTokens + third?.Usage?.LastOperation?.OutputTokens);
        Assert.IsNull(third?.Usage?.PromptCacheExpiresAt);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_UsesProviderCatalogWhenRuntimeModelCacheIsEmpty()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Ratio = 0.30,
        });
        var summary = CreateSummary("session-empty-model-cache");
        var state = CreateState("session-empty-model-cache");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var models = new[]
        {
            new AgentModelInfo(
                "gpt-5.4",
                "GPT-5.4",
                Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["contextWindow"] = 600L,
                    ["inputTokenLimit"] = 500L,
                    ["outputTokenLimit"] = 100L,
                }),
        };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                models,
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.ModelInfo);
                    Assert.AreEqual("gpt-5.4", request.ModelInfo!.Id);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("## Objective\n- Preserve the compacted work history.")]),
                        Usage = CreateUsageSnapshot(8, 2),
                    });
                },
                (request, _, _) =>
                {
                    Assert.IsNotNull(request.ModelInfo);
                    Assert.AreEqual("gpt-5.4", request.ModelInfo!.Id);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer.")]),
                        Usage = CreateUsageSnapshot(180, 20),
                    });
                }),
            CreateOptions(provider, temp.Path),
            cachedModels: []);

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt") }).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual(500L, persistedState.Usage?.TokenLimit);
        Assert.AreEqual("threshold", persistedState.LastCompactionTrigger);
    }

    // The size of context a session chose among those of its model is its input limit: its usage and its compaction follow it.
    [TestMethod]
    public async Task AgentSession_SendAsync_UsesTheContextSizeOfTheSession()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Ratio = 0.30 });
        var summary = CreateSummary("session-context-size");
        var state = CreateState("session-context-size");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var model = new AgentModelInfo("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["contextWindow"] = 600L,
            ["inputTokenLimit"] = 500L,
        })
        { ContextSizes = [500, 2_000] };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [model],
                summaryHandler: null,
                (request, _, _) =>
                {
                    Assert.AreEqual(2_000L, request.ModelInfo!.GetContextSize());
                    Assert.AreEqual(2_000L, request.ContextSize, "a provider that runs its own agent is told the size too");
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First answer.")]),
                        Usage = CreateUsageSnapshot(180, 20),
                    });
                }),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                ContextSize = 2_000,
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt") }).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(2_000L, persistedState?.Usage?.TokenLimit);
        Assert.IsNull(persistedState?.LastCompactionTrigger, "180 tokens are under 30% of 2,000");
    }

    [TestMethod]
    public async Task AgentSession_TryWithdrawSteerAsync_TakesBackOnlyWhatTheRunHasNotTaken()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-withdraw");
        var state = CreateState("session-withdraw");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static AgentTurnResponse Answer(string text) => new() { AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(text)]) };

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (_, _, cancellationToken) =>
                {
                    firstTurnStarted.TrySetResult();
                    await releaseFirstTurn.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return Answer("First answer.");
                },
                (_, _, _) => Task.FromResult(Answer("Second answer."))),
            CreateOptions(provider, temp.Path));

        var send = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Initial prompt") });
        await firstTurnStarted.Task.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
        await session.SteerAsync(new AgentSteerOptions { Input = AgentInput.Text("Forget this."), WithdrawalId = "first" }).ConfigureAwait(false);
        await session.SteerAsync(new AgentSteerOptions { Input = AgentInput.Text("Keep this."), WithdrawalId = "second" }).ConfigureAwait(false);

        Assert.IsTrue(await session.TryWithdrawSteerAsync("first").ConfigureAwait(false));
        Assert.IsFalse(await session.TryWithdrawSteerAsync("first").ConfigureAwait(false), "It was taken back already.");
        Assert.IsFalse(await session.TryWithdrawSteerAsync("unknown").ConfigureAwait(false));

        releaseFirstTurn.TrySetResult();
        await send.ConfigureAwait(false);

        Assert.IsFalse(await session.TryWithdrawSteerAsync("second").ConfigureAwait(false), "The run gave it to the model.");
        var users = (await session.GetHistoryAsync().ConfigureAwait(false)).OfType<AgentContentCompletedEvent>().Where(static evt => evt.Kind == AgentContentKind.User).Select(static evt => evt.Content).ToArray();
        CollectionAssert.AreEqual(new[] { "Initial prompt", "Keep this." }, users);
    }

    [TestMethod]
    public async Task AgentSession_SteerAsync_QueuesPendingInputIntoSameRun()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-steer");
        var state = CreateState("session-steer");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var firstTurnStarted = new TaskCompletionSource<AgentRunId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (request, _, cancellationToken) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    firstTurnStarted.TrySetResult(request.RunId);
                    await releaseFirstTurn.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer.")]),
                    };
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(3, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    Assert.AreEqual(AgentConversationRole.Assistant, request.Conversation[1].Role);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[2].Role);
                    Assert.AreEqual(
                        "Please add one more detail.",
                        Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[2].Parts.Single()).Value);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Second answer.")]),
                        });
                }),
            CreateOptions(provider, temp.Path));

        var sendTask = session.SendAsync(new AgentSendOptions
        {
            Input = AgentInput.Text("Initial prompt"),
        });

        var activeRunId = await firstTurnStarted.Task.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
        var steerRunId = await session.SteerAsync(
                new AgentSteerOptions
                {
                    Input = AgentInput.Text("Please add one more detail."),
                    ExpectedRunId = activeRunId,
                    // A parent agent steers its sub-agent: the message is recorded as the parent's, not as one of a person.
                    SourceSessionId = " parent-session ",
                    Provenance = AgentPromptProvenance.AgentSession,
                })
            .ConfigureAwait(false);

        releaseFirstTurn.TrySetResult();
        var completedRunId = await sendTask.ConfigureAwait(false);

        Assert.AreEqual(activeRunId, steerRunId);
        Assert.AreEqual(activeRunId, completedRunId);

        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        var userEvents = history
            .OfType<AgentContentCompletedEvent>()
            .Where(evt => evt.Kind == AgentContentKind.User)
            .ToArray();
        Assert.AreEqual(2, userEvents.Length);
        var expectedUserPrompts = new[] { "Initial prompt", "Please add one more detail." };
        CollectionAssert.AreEqual(
            expectedUserPrompts,
            userEvents.Select(static evt => evt.Content).ToArray());
        Assert.IsTrue(userEvents.All(evt => evt.RunId == completedRunId));
        Assert.IsNull(userEvents[0].SourceSessionId);
        Assert.AreEqual("parent-session", userEvents[1].SourceSessionId);
        Assert.IsNull(userEvents[0].Provenance, "A prompt the user typed has no provenance.");
        Assert.AreEqual(AgentPromptProvenance.AgentSession, userEvents[1].Provenance);
        Assert.AreEqual(1, history.OfType<AgentSessionUpdateEvent>().Count(static evt => evt.Kind == AgentSessionUpdateKind.Idle));
    }

    [TestMethod]
    public async Task AgentSession_ASteerThatComesAsTheRunEnds_IsTakenIntoTheRun_NotDropped()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-steer-ending");
        var state = CreateState("session-steer-ending");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First answer.")]),
                }),
                (request, _, _) =>
                {
                    Assert.AreEqual("The child is done.", Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[^1].Parts.Single()).Value);
                    return Task.FromResult(new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Second answer.")]),
                    });
                }),
            CreateOptions(provider, temp.Path));
        // The answer of a child steers the run after its last look at what steers it, before it ends.
        AgentRunId? steeredInto = null;
        var handedBack = 0;
        session.RunEnding = async runId =>
        {
            if (steeredInto is not null) return;
            steeredInto = await session.SteerAsync(new AgentSteerOptions
            {
                Input = AgentInput.Text("The child is done."), ExpectedRunId = runId, NotTaken = () => Interlocked.Increment(ref handedBack),
            }).ConfigureAwait(false);
        };

        var completedRunId = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Initial prompt") }).WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);

        Assert.AreEqual(completedRunId, steeredInto, "The steer was taken by the run in progress.");
        Assert.AreEqual(0, handedBack, "A steer the run took is not handed back.");
        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { "Initial prompt", "The child is done." },
            history.OfType<AgentContentCompletedEvent>().Where(static evt => evt.Kind == AgentContentKind.User).Select(static evt => evt.Content).ToArray(),
            "A steer the run took is answered in it.");
        Assert.AreEqual("Second answer.", history.OfType<AgentContentCompletedEvent>().Last(static evt => evt.Kind == AgentContentKind.Assistant).Content);
    }

    [TestMethod]
    public async Task AgentSession_ASteerOfARunThatFails_IsHandedBack_NotDropped()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-steer-failing");
        var state = CreateState("session-steer-failing");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        AgentSession? steered = null;
        AgentRunId? steeredInto = null;
        var handedBack = 0;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (request, _, _) =>
                {
                    // The answer of a child steers the run, whose request then fails.
                    steeredInto = await steered!.SteerAsync(new AgentSteerOptions
                    {
                        Input = AgentInput.Text("The child is done."), ExpectedRunId = request.RunId,
                        NotTaken = () => Interlocked.Increment(ref handedBack),
                    }).ConfigureAwait(false);
                    throw new InvalidOperationException("The provider failed.");
                }),
            CreateOptions(provider, temp.Path));
        steered = session;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Initial prompt") }).WithinAsync(TestTime.Seconds(30))).ConfigureAwait(false);

        Assert.IsNotNull(steeredInto, "The failing run accepted the steer.");
        Assert.AreEqual(1, handedBack, "The steer the failed run did not take is handed back to its sender.");
        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { "Initial prompt" },
            history.OfType<AgentContentCompletedEvent>().Where(static evt => evt.Kind == AgentContentKind.User).Select(static evt => evt.Content).ToArray(),
            "The steer is not in the conversation: sending it again does not repeat it.");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => session.SteerAsync(new AgentSteerOptions { Input = AgentInput.Text("Too late.") })).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_ASteerOfARunThatIsAborted_IsHandedBack_NotDropped()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-steer-aborted");
        var state = CreateState("session-steer-aborted");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        AgentSession? steered = null;
        var steeredTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handedBack = 0;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                async (request, _, cancellationToken) =>
                {
                    await steered!.SteerAsync(new AgentSteerOptions
                    {
                        Input = AgentInput.Text("The child is done."), ExpectedRunId = request.RunId,
                        NotTaken = () => Interlocked.Increment(ref handedBack),
                    }).ConfigureAwait(false);
                    steeredTurn.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    throw new InvalidOperationException("The run was not aborted.");
                }),
            CreateOptions(provider, temp.Path));
        steered = session;

        var sendTask = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Initial prompt") });
        await steeredTurn.Task.WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
        await session.AbortAsync().ConfigureAwait(false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => sendTask.WithinAsync(TestTime.Seconds(30))).ConfigureAwait(false);

        Assert.AreEqual(1, handedBack, "The steer the aborted run did not take is handed back to its sender.");
        var history = await session.GetHistoryAsync().ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { "Initial prompt" },
            history.OfType<AgentContentCompletedEvent>().Where(static evt => evt.Kind == AgentContentKind.User).Select(static evt => evt.Content).ToArray(),
            "The steer is not in the conversation: sending it again does not repeat it.");
    }

    [TestMethod]
    public async Task AgentSession_RecordsTheProvenanceOfAPromptOfTheHost_AndReadsItBack()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-provenance");
        var state = CreateState("session-provenance");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        static Task<AgentTurnResponse> Answer(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> delta, CancellationToken token) => Task.FromResult(new AgentTurnResponse
        {
            AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
        });

        await using (var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store,
            new ScriptedTurnExecutor(Answer, Answer, Answer, Answer, Answer), CreateOptions(provider, temp.Path)))
        {
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("typed by the user") }).ConfigureAwait(false);
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("time to check"), Provenance = " reminder " }).ConfigureAwait(false);
            // An identifier this version does not know is kept as it is: a later version may name it.
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("from a new sender"), Provenance = "code-review" }).ConfigureAwait(false);
            // The answer to a question is the user's answer, even when the host names nothing.
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("yes"), AskId = "ask-1" }).ConfigureAwait(false);
            // A malformed identifier is not recorded.
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("odd"), Provenance = "Not An Id" }).ConfigureAwait(false);

            var users = (await session.GetHistoryAsync().ConfigureAwait(false)).OfType<AgentContentCompletedEvent>()
                .Where(static evt => evt.Kind == AgentContentKind.User).ToArray();
            CollectionAssert.AreEqual(new[] { null, "reminder", "code-review", "user-answer", null }, users.Select(static evt => evt.Provenance).ToArray());
        }

        // The journal keeps it: the turns read from it name the provenance of their prompt.
        var turns = await store.ReadTurnsAsync(summary.SessionId).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { null, "reminder", "code-review", "user-answer", null }, turns.Turns.Select(static turn => turn.Provenance).ToArray());
    }

    [TestMethod]
    public async Task AgentSession_ReplaysPersistedConversationOnResume()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-replay");
        var state = CreateState("session-replay");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var firstExecutor = new ScriptedTurnExecutor(
            (_, _, _) =>
            {
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Initial answer.")]),
                    });
            });

        await using (var firstSession = new AgentSession(
                         ModelProviderIds.OpenAIResponses,
                         provider,
                         summary,
                         state,
                         [],
                         store,
                         firstExecutor,
                         CreateOptions(provider, temp.Path)))
        {
            _ = await firstSession.SendAsync(
                    new AgentSendOptions
                    {
                        Input = AgentInput.Text("First prompt"),
                    }).ConfigureAwait(false);
        }

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);

        var replayExecutor = new ScriptedTurnExecutor(
            (request, _, _) =>
            {
                Assert.AreEqual(3, request.Conversation.Count);
                Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                Assert.AreEqual(AgentConversationRole.Assistant, request.Conversation[1].Role);
                Assert.AreEqual(AgentConversationRole.User, request.Conversation[2].Role);
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Follow-up answer.")]),
                    });
            });

        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState,
            persistedHistory,
            store,
            replayExecutor,
            CreateOptions(provider, temp.Path));

        _ = await resumedSession.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Second prompt"),
                }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_ReplaySynthesizesErroredToolResultForMissingToolOutput()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-replay-missing-tool-output");
        var state = CreateState("session-replay-missing-tool-output");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        using var arguments = JsonDocument.Parse("""{"path":"sample.txt"}""");
        var assistantMessage = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [
                new AgentMessagePart.Text("I need to inspect a file."),
                new AgentMessagePart.ToolCall("call-missing-output", "inspect_file", arguments.RootElement.Clone()),
            ]);
        var runId = new AgentRunId("run-missing-output");
        var persistedHistory = new AgentEvent[]
        {
            new AgentRawEvent(
                ModelProviderIds.OpenAIResponses,
                summary.SessionId,
                DateTimeOffset.UtcNow,
                "local.userMessage",
                JsonSerializer.SerializeToElement(AgentInput.Text("Inspect sample.txt"), AgentJsonSerializerContext.Default.AgentInput),
                runId),
            new AgentRawEvent(
                ModelProviderIds.OpenAIResponses,
                summary.SessionId,
                DateTimeOffset.UtcNow,
                "local.assistantMessage",
                JsonSerializer.SerializeToElement(assistantMessage, AgentJsonSerializerContext.Default.AgentConversationMessage),
                runId),
        };

        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            persistedHistory,
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.AreEqual(4, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    Assert.AreEqual(AgentConversationRole.Assistant, request.Conversation[1].Role);
                    Assert.AreEqual(AgentConversationRole.Tool, request.Conversation[2].Role);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[3].Role);

                    var recovered = Assert.IsInstanceOfType<AgentMessagePart.ToolResult>(request.Conversation[2].Parts.Single());
                    Assert.AreEqual("call-missing-output", recovered.CallId);
                    Assert.IsFalse(recovered.Result.Success);
                    StringAssert.Contains(recovered.Result.Error, "interrupted tool call 'inspect_file'");
                    var output = Assert.IsInstanceOfType<AgentToolResultItem.Text>(recovered.Result.Items.Single());
                    StringAssert.Contains(output.Value, "aborted");

                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Recovered and continuing.")]),
                        });
                }),
            CreateOptions(provider, temp.Path));

        _ = await resumedSession.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Continue."),
                })
            .ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_ResolvesEquivalentModelIdsForUsageLimits()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-model-alias");
        var state = CreateState("session-model-alias");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new AliasAwareTurnExecutor(),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = AgentInput.Text("Hello"),
        }).ConfigureAwait(false);

        var usageEvent = (await session.GetHistoryAsync().ConfigureAwait(false))
            .OfType<AgentSessionUpdateEvent>()
            .Single(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated);

        Assert.AreEqual(1050000L, usageEvent.Usage?.TokenLimit);
        Assert.AreEqual(AgentUsageScope.CurrentWindow, usageEvent.Usage?.Scope);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AProviderThatReportsNoUsage_KeepsTheLimitOfTheModel_WithAnEstimate()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-no-usage");
        var state = CreateState("session-no-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var model = new AgentModelInfo("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["contextWindow"] = 256_000L });
        // The answer carries no usage, as an agent that does not report it.
        var executor = new ScriptedTurnExecutor(
            [model],
            null,
            (_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done " + new string('a', 400))]),
            }));

        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store, executor, CreateOptions(provider, temp.Path));
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Hello") }).ConfigureAwait(false);

        var usage = (await session.GetHistoryAsync().ConfigureAwait(false))
            .OfType<AgentSessionUpdateEvent>()
            .Last(static evt => evt.Kind == AgentSessionUpdateKind.UsageUpdated).Usage;
        Assert.IsNotNull(usage);
        Assert.AreEqual(256_000L, usage.TokenLimit);
        Assert.IsTrue(usage.Window!.CurrentTokens > 100, $"{usage.Window.CurrentTokens} tokens");
        Assert.AreEqual(AgentUsageSource.LocalEstimate, usage.Source);
        Assert.AreEqual("Estimated active context", usage.Window.Label);
        // Nothing the provider did not say is shown as if it had: no operation, no cost.
        Assert.IsNull(usage.LastOperation);
        var stored = (await store.GetStateAsync("session-no-usage").ConfigureAwait(false))!.Usage;
        Assert.AreEqual((256_000L, AgentUsageSource.LocalEstimate), (stored?.TokenLimit, stored?.Source));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_RecordsWhatTheSummaryRequestUsed()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-compact-usage");
        var state = CreateState("session-compact-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        static AgentSessionUsage Usage(long input, long output, long cached = 0, long cacheWrite = 0, double? cost = null) => new(
            Window: new AgentWindowUsageSnapshot(input + output, 272_000, null),
            LastOperation: new AgentOperationUsageSnapshot(
                "gpt-5.4", InputTokens: input, OutputTokens: output, CacheWriteTokens: cacheWrite, CachedInputTokens: cached, Cost: cost, CostUnit: cost is null ? null : "AI credits"),
            Scope: AgentUsageScope.CurrentWindow,
            Source: AgentUsageSource.ProviderUsage,
            UpdatedAt: DateTimeOffset.UtcNow);

        await using (var session = new AgentSession(
                         ModelProviderIds.OpenAIResponses,
                         provider,
                         summary,
                         state,
                         [],
                         store,
                         new ScriptedTurnExecutor(
                             [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text(
                                             """
                                             ## Objective
                                             Continue the coding task.
                                             ## Active User Request
                                             Second prompt
                                             ## Constraints
                                             - Preserve behavior.
                                             ## Progress
                                             ### Done
                                             - First answer captured.
                                             ### In Progress
                                             - Working on the second prompt.
                                             ### Blocked
                                             - None recorded.
                                             ## Decisions
                                             - Use checkpoints.
                                             ## Next Steps
                                             - Continue from the retained suffix.
                                             ## Critical Context
                                             - Keep recent context verbatim.
                                             ## Relevant Files
                                             - None tracked.
                                             """)]),
                                     // What the summary request used: a request of its own, far from the size of the conversation.
                                     Usage = Usage(input: 21_000, output: 900, cached: 1_000, cacheWrite: 500, cost: 0.42),
                                 }),
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("First answer " + new string('a', 120))]),
                                     Usage = Usage(input: 500, output: 40),
                                 }),
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("Second answer " + new string('b', 120))]),
                                     Usage = Usage(input: 800, output: 50),
                                 })),
                         CreateOptions(provider, temp.Path)))
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);

            var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
            Assert.IsTrue(outcome?.Success);
        }

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var updates = history.OfType<AgentSessionUpdateEvent>().ToArray();
        var started = Array.FindIndex(updates, static update => update.Kind == AgentSessionUpdateKind.CompactionStarted);
        var completed = Array.FindIndex(updates, static update => update.Kind == AgentSessionUpdateKind.CompactionCompleted);

        // The request is recorded as an operation of the session, between the start and the end of the compaction.
        var recorded = updates.Single(static update => update.Usage?.LastOperation?.Initiator == "compaction" && update.Kind == AgentSessionUpdateKind.UsageUpdated);
        Assert.IsTrue(started < Array.IndexOf(updates, recorded) && Array.IndexOf(updates, recorded) < completed);
        var operation = recorded.Usage!.LastOperation!;
        Assert.AreEqual((21_000L, 900L, 1_000L, 500L), (operation.InputTokens, operation.OutputTokens, operation.CachedInputTokens, operation.CacheWriteTokens));
        Assert.AreEqual((0.42, "AI credits"), (operation.Cost, operation.CostUnit));
        // The window stays the one of the conversation: the summary request is not part of it.
        var before = updates.Take(started).Last(static update => update.Usage?.Window is not null).Usage!.Window!;
        Assert.AreEqual(before.CurrentTokens, recorded.Usage.Window!.CurrentTokens);
        Assert.AreNotEqual(21_900L, recorded.Usage.Window.CurrentTokens);

        // A statistic counts an operation when it differs from the one counted last: the two requests of the
        // conversation and the summary request are each counted once, the end of the compaction repeats the last.
        var counted = new List<AgentOperationUsageSnapshot>();
        foreach (var update in updates)
        {
            if (update.Usage?.LastOperation is { } last && (counted.Count == 0 || counted[^1] != last))
            {
                counted.Add(last);
            }
        }

        CollectionAssert.AreEqual(new long?[] { 500, 800, 21_000 }, counted.Select(static last => last.InputTokens).ToArray());

        // The end of the compaction gives the totals of its summary requests beside the estimate made before them.
        var details = updates[completed].Details!.Value;
        Assert.IsTrue(details.GetProperty("summaryPromptInputTokens").GetInt64() > 0);
        Assert.AreEqual(21_000, details.GetProperty("summaryInputTokens").GetInt64());
        Assert.AreEqual(1_000, details.GetProperty("summaryCachedInputTokens").GetInt64());
        Assert.AreEqual(500, details.GetProperty("summaryCacheWriteTokens").GetInt64());
        Assert.AreEqual(900, details.GetProperty("summaryOutputTokens").GetInt64());
        Assert.AreEqual(0.42, details.GetProperty("summaryCost").GetDouble(), 1e-9);
        Assert.AreEqual("AI credits", details.GetProperty("summaryCostUnit").GetString());
        var checkpoint = history.OfType<AgentRawEvent>().Single(static evt => evt.BackendEventType == "local.compactionCheckpoint")
            .Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint)!;
        Assert.AreEqual((21_000L, 900L, 0.42), (checkpoint.SummaryInputTokens, checkpoint.SummaryOutputTokens, checkpoint.SummaryCost));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_CountsTheSummaryRequestsOfEveryPlanningAttempt()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-compact-attempts");
        var state = CreateState("session-compact-attempts");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        // The target of this window (150 tokens) holds the last prompt and the 64 tokens reserved for a summary, not
        // the summary that comes back: the compaction is planned again, and asks for a summary again.
        var requests = new List<(bool Shrink, long EstimatedInputTokens)>();
        await using (var session = new AgentSession(
                         ModelProviderIds.OpenAIResponses,
                         provider,
                         summary,
                         state,
                         [],
                         store,
                         new ScriptedTurnExecutor(
                             [
                                 new AgentModelInfo(
                                     "gpt-5.4",
                                     "GPT-5.4",
                                     Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                                     {
                                         ["contextWindow"] = 1800L,
                                         ["inputTokenLimit"] = 1500L,
                                         ["outputTokenLimit"] = 300L,
                                     }),
                             ],
                             (request, _, _) =>
                             {
                                 var text = string.Concat(request.Conversation.SelectMany(static message => message.Parts).OfType<AgentMessagePart.Text>().Select(static part => part.Value));
                                 requests.Add((request.SystemMessage!.Contains("CodeAlta compaction summary shrinker", StringComparison.Ordinal), AgentTokenEstimator.EstimateTextTokens(text)));
                                 return Task.FromResult(
                                     new AgentTurnResponse
                                     {
                                         AssistantMessage = new AgentConversationMessage(
                                             AgentConversationRole.Assistant,
                                             [new AgentMessagePart.Text(
                                                 """
                                                 ## Objective
                                                 Continue the coding task.
                                                 ## Active User Request
                                                 Second prompt
                                                 ## Constraints
                                                 - Preserve behavior.
                                                 ## Progress
                                                 ### Done
                                                 - First answer captured.
                                                 ### In Progress
                                                 - Working on the second prompt.
                                                 ### Blocked
                                                 - None recorded.
                                                 ## Decisions
                                                 - Use checkpoints.
                                                 ## Next Steps
                                                 - Continue from the retained suffix.
                                                 ## Critical Context
                                                 - Keep recent context verbatim.
                                                 ## Relevant Files
                                                 - None tracked.
                                                 """)]),
                                         Usage = new AgentSessionUsage(
                                             LastOperation: new AgentOperationUsageSnapshot("gpt-5.4", InputTokens: 2_000 + requests.Count, OutputTokens: 100),
                                             Scope: AgentUsageScope.LastOperation,
                                             Source: AgentUsageSource.ProviderUsage,
                                             UpdatedAt: DateTimeOffset.UtcNow),
                                     });
                             },
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("First answer " + new string('a', 120))]),
                                 }),
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("Second answer " + new string('b', 120))]),
                                 })),
                         CreateOptions(provider, temp.Path)))
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);

            var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
            Assert.IsTrue(outcome?.Success);
        }

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpoint = history.OfType<AgentRawEvent>().Single(static evt => evt.BackendEventType == "local.compactionCheckpoint")
            .Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint)!;

        // More than one attempt asked for a summary: the count and the estimate are those of all the requests made.
        Assert.IsTrue(checkpoint.PlanningAttemptCount > 1, $"attempts: {checkpoint.PlanningAttemptCount}");
        Assert.IsTrue(requests.Count(static request => !request.Shrink) > 1, $"requests: {string.Join(", ", requests)}; target {checkpoint.TargetTokens}, checkpoint {checkpoint.CheckpointTokens}, retained {checkpoint.RetainedMessageTokens}");
        Assert.AreEqual(requests.Count, checkpoint.SummaryCallCount);
        Assert.AreEqual(requests.Sum(static request => request.EstimatedInputTokens), checkpoint.SummaryPromptInputTokens);

        // They are the requests whose usage was recorded, and the end of the compaction says the same.
        var updates = history.OfType<AgentSessionUpdateEvent>().ToArray();
        var recorded = updates.Count(static update => update.Kind == AgentSessionUpdateKind.UsageUpdated && update.Usage?.LastOperation?.Initiator == "compaction");
        Assert.AreEqual(checkpoint.SummaryCallCount, recorded);
        var details = updates.Single(static update => update.Kind == AgentSessionUpdateKind.CompactionCompleted).Details!.Value;
        Assert.AreEqual(checkpoint.SummaryCallCount, details.GetProperty("summaryCallCount").GetInt32());
        Assert.AreEqual(checkpoint.SummaryPromptInputTokens, details.GetProperty("summaryPromptInputTokens").GetInt64());
        Assert.AreEqual(requests.Select((_, index) => 2_001L + index).Sum(), details.GetProperty("summaryInputTokens").GetInt64());
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_PersistsCheckpointAndReplaysFromCheckpointPlusSuffix()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-compact");
        var state = CreateState("session-compact");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using (var session = new AgentSession(
                         ModelProviderIds.OpenAIResponses,
                         provider,
                         summary,
                         state,
                         [],
                         store,
                         new ScriptedTurnExecutor(
                             [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                             (request, _, _) =>
                             {
                                 Assert.AreEqual(1, request.Conversation.Count);
                                 Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                                 var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                                 StringAssert.Contains(payload, "<conversation>");
                                 return Task.FromResult(
                                     new AgentTurnResponse
                                     {
                                         AssistantMessage = new AgentConversationMessage(
                                             AgentConversationRole.Assistant,
                                             [new AgentMessagePart.Text(
                                                 """
                                                 ## Objective
                                                 Continue the coding task.
                                                 ## Active User Request
                                                 Second prompt
                                                 ## Constraints
                                                 - Preserve behavior.
                                                 ## Progress
                                                 ### Done
                                                 - First answer captured.
                                                 ### In Progress
                                                 - Working on the second prompt.
                                                 ### Blocked
                                                 - None recorded.
                                                 ## Decisions
                                                 - Use checkpoints.
                                                 ## Next Steps
                                                 - Continue from the retained suffix.
                                                 ## Critical Context
                                                 - Keep recent context verbatim.
                                                 ## Relevant Files
                                                 - None tracked.
                                                 """)]),
                                     });
                             },
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("First answer " + new string('a', 120))]),
                                 }),
                             (_, _, _) => Task.FromResult(
                                 new AgentTurnResponse
                                 {
                                     AssistantMessage = new AgentConversationMessage(
                                         AgentConversationRole.Assistant,
                                         [new AgentMessagePart.Text("Second answer " + new string('b', 120))]),
                                 })),
                         CreateOptions(provider, temp.Path)))
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);

            var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
            Assert.IsNotNull(outcome);
            Assert.IsTrue(outcome.Success);
        }

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = persistedHistory
            .OfType<AgentRawEvent>()
            .Single(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        Assert.IsTrue(checkpoint!.KeptMessages.Count >= 1);
        Assert.IsTrue(checkpoint.SummarizedMessageCount >= 1);
        Assert.AreEqual(checkpoint.KeptMessages.Count, checkpoint.KeptMessageCount);
        Assert.IsTrue(checkpoint.SummaryCallCount >= 1);
        Assert.IsTrue(checkpoint.SummaryPromptInputTokens > 0);
        Assert.AreEqual(AgentCompactionSettings.DefaultPostCompactionTargetRatio, checkpoint.TargetRatio!.Value, 0.0001d);
        Assert.IsNotNull(checkpoint.TargetTokens);
        Assert.IsNotNull(checkpoint.TargetMet);
        Assert.IsFalse(string.IsNullOrWhiteSpace(checkpoint.TargetMissReason));
        if (checkpoint.TargetMet == true)
        {
            Assert.AreEqual("none", checkpoint.TargetMissReason);
        }

        Assert.IsNotNull(checkpoint.PlanningAttemptCount);

        var completedUpdate = persistedHistory
            .OfType<AgentSessionUpdateEvent>()
            .Single(static evt => evt.Kind == AgentSessionUpdateKind.CompactionCompleted);
        Assert.IsNotNull(completedUpdate.Details);
        Assert.AreEqual("codealta.localCompaction.v1", completedUpdate.Details.Value.GetProperty("schema").GetString());
        Assert.AreEqual(checkpoint.Summary, completedUpdate.Details.Value.GetProperty("summaryMarkdown").GetString());
        Assert.AreEqual(checkpoint.SummaryCallCount, completedUpdate.Details.Value.GetProperty("summaryCallCount").GetInt32());
        Assert.AreEqual(checkpoint.TargetTokens, completedUpdate.Details.Value.GetProperty("targetTokens").GetInt64());
        Assert.AreEqual(checkpoint.TargetMet, completedUpdate.Details.Value.GetProperty("targetMet").GetBoolean());

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.IsNotNull(persistedState.CompactionEventOffset);
        Assert.AreEqual("manual", persistedState.LastCompactionTrigger);
        Assert.AreEqual(checkpoint.ContentId, persistedState.CompactionCheckpointEventId);

        await using var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState,
            persistedHistory,
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.IsTrue(request.Conversation.Count >= 3);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    StringAssert.Contains(
                        Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value,
                        "## Objective");
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[^1].Role);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Post-compaction answer.")]),
                        });
                }),
            CreateOptions(provider, temp.Path));

        _ = await resumedSession.SendAsync(
                new AgentSendOptions
                {
                    Input = AgentInput.Text("Third prompt"),
                }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_CompactWithOutcomeAsync_PublishesStartedAndRetainsLiveRename()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Enabled = false });
        var summary = CreateSummary("session-compact-started");
        var state = CreateState("session-compact-started");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSummary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveEvents = new List<AgentEvent>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                async (request, _, _) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    summaryStarted.TrySetResult();
                    await releaseSummary.Task.ConfigureAwait(false);
                    return new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text(
                                """
                                ## Objective
                                Continue the coding task.
                                ## Active User Request
                                Second prompt
                                ## Constraints
                                - Preserve behavior.
                                ## Progress
                                ### Done
                                - First answer captured.
                                ### In Progress
                                - Working on the second prompt.
                                ### Blocked
                                - None recorded.
                                ## Decisions
                                - Use checkpoints.
                                ## Next Steps
                                - Continue from the retained suffix.
                                ## Critical Context
                                - Keep recent context verbatim.
                                ## Relevant Files
                                - None tracked.
                                """)]),
                    };
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 120))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 120))]),
                    })),
            CreateOptions(provider, temp.Path));
        using var subscription = session.Subscribe(liveEvents.Add);

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);
        liveEvents.Clear();

        var compactTask = ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync();
        await summaryStarted.Task.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);

        Assert.IsTrue(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionStarted));
        Assert.IsFalse(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionCompleted));

        try
        {
            // Manual compaction holds the state gate. Rename must still complete, and both the summary-request
            // usage callback and the completed compaction snapshot must retain the new title.
            await session.RenameAsync("Continue the coding task").WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("Continue the coding task", (await store.GetSessionSummaryAsync(summary.SessionId))?.Title);
        }
        finally { releaseSummary.TrySetResult(); }
        var outcome = await compactTask.ConfigureAwait(false);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.IsTrue(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionCompleted));
        Assert.AreEqual("Continue the coding task", (await store.GetSessionSummaryAsync(summary.SessionId))?.Title);
    }

    [TestMethod]
    public async Task AgentSession_CompactWithOutcomeAsync_PublishesStartedBeforeNoOpCompletion()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Enabled = false });
        var summary = CreateSummary("session-compact-noop-started");
        var state = CreateState("session-compact-noop-started");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var liveEvents = new List<AgentEvent>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor([new AgentModelInfo("gpt-5.4", "GPT-5.4")]),
            CreateOptions(provider, temp.Path));
        using var subscription = session.Subscribe(liveEvents.Add);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual("Nothing to compact.", outcome.Message);
        Assert.IsTrue(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionStarted));
        Assert.IsFalse(liveEvents.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionCompleted));
    }

    [TestMethod]
    public void AgentCompactionPlanner_ThresholdPreparation_ProtectsLatestUserMessage()
    {
        var instructionBundle = AgentInstructionComposer.Compose(
            new AgentSessionCreateOptions
            {
                ProviderKey = "openai",
                Model = "gpt-5.4",
                WorkingDirectory = Environment.CurrentDirectory,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });
        var firstUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("First prompt " + new string('x', 420))]);
        var firstAssistantMessage = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [new AgentMessagePart.Text(new string('A', 420))]);
        var secondUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("Second prompt " + new string('y', 40))]);
        var conversation = new[] { firstUserMessage, firstAssistantMessage, secondUserMessage };
        var estimatedPromptTokens = AgentTokenEstimator.EstimatePromptTokens(
            instructionBundle.SystemMessage,
            instructionBundle.DeveloperInstructions,
            conversation,
            usage: null).Tokens;
        var fixedTokens = AgentTokenEstimator.EstimatePromptTokens(
            instructionBundle.SystemMessage,
            instructionBundle.DeveloperInstructions,
            [],
            usage: null).Tokens;
        var anchorTokens = AgentTokenEstimator.EstimateMessage(secondUserMessage);
        var inputContextLimit = (long)Math.Ceiling((fixedTokens + 64 + anchorTokens + 20) / AgentCompactionSettings.DefaultPostCompactionTargetRatio);
        var compactionRatio = Math.Max(0.20d, Math.Min(0.95d, (estimatedPromptTokens - 1d) / inputContextLimit));

        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            instructionBundle.SystemMessage,
            instructionBundle.DeveloperInstructions,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: inputContextLimit + 20 + 10,
                InputContextLimit: inputContextLimit,
                MaxOutputTokens: 128),
            AgentCompactionSettings.Default with
            {
                Ratio = compactionRatio,
                KeepLastUserMessage = true,
                AllowSplitTurn = true,
            },
            anchorContentId: "user:2");

        Assert.IsNotNull(preparation);
        Assert.AreEqual("user:2", preparation!.AnchorContentId);
        Assert.IsTrue(preparation.MessagesToSummarize.Count >= 1);
        Assert.IsTrue(preparation.TurnPrefixMessages.Contains(secondUserMessage) || preparation.MessagesToKeep.Contains(secondUserMessage));
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_KeepsContiguousNewestSuffix()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("u1 " + new string('a', 320))]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("a1")]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("u2 " + new string('b', 320))]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("a2")]),
        };

        var lastMessageTokens = AgentTokenEstimator.EstimateMessage(conversation[^1]);
        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 2000,
                InputContextLimit: 500,
                MaxOutputTokens: 128),
            AgentCompactionSettings.Default with
            {
                Ratio = 0.80,
                KeepLastUserMessage = false,
                AllowSplitTurn = true,
            },
            checkpointTokenEstimate: 64,
            promptBudgetOverride: lastMessageTokens + 96);

        Assert.IsNotNull(preparation);
        CollectionAssert.AreEqual(new[] { conversation[^1] }, preparation!.MessagesToKeep.ToArray());
        CollectionAssert.AreEqual(
            new[] { conversation[0], conversation[1], conversation[2] },
            preparation.MessagesToSummarize.ToArray());
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_TargetsLowerRetainedPromptBudget()
    {
        var latestUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("Latest prompt")]);
        var suffixMessages = Enumerable.Range(0, 20)
            .Select(index => new AgentConversationMessage(
                AgentConversationRole.Assistant,
                [new AgentMessagePart.Text($"post-anchor assistant {index} " + new string('a', 240))]))
            .ToArray();
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Earlier prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Earlier answer")]),
            latestUserMessage,
        }.Concat(suffixMessages).ToArray();

        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Manual,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 2_500,
                InputContextLimit: 2_000,
                MaxOutputTokens: 500),
            AgentCompactionSettings.Default,
            checkpointTokenEstimate: 64);

        Assert.IsNotNull(preparation);
        CollectionAssert.AreEqual(new[] { latestUserMessage }, preparation!.TurnPrefixMessages.ToArray());
        Assert.IsTrue(preparation.MessagesToKeep.Count < suffixMessages.Length);
        Assert.IsTrue(preparation.MessagesToSummarize.Any(message => suffixMessages.Contains(message)));
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_AllowsExplicitFallbackPromptBudgetUpToHardInputLimit()
    {
        var latestUserMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("Latest prompt")]);
        var suffixMessages = Enumerable.Range(0, 20)
            .Select(index => new AgentConversationMessage(
                AgentConversationRole.Assistant,
                [new AgentMessagePart.Text($"post-anchor assistant {index} " + new string('a', 240))]))
            .ToArray();
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Earlier prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Earlier answer")]),
            latestUserMessage,
        }.Concat(suffixMessages).ToArray();

        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Manual,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 2_500,
                InputContextLimit: 2_000,
                MaxOutputTokens: 500),
            AgentCompactionSettings.Default,
            checkpointTokenEstimate: 64,
            promptBudgetOverride: 2_000);

        Assert.IsNotNull(preparation);
        var retainedTokens = preparation!.TurnPrefixMessages.Concat(preparation.MessagesToKeep).Sum(AgentTokenEstimator.EstimateMessage);
        Assert.IsTrue(
            retainedTokens <= 2_000,
            $"Expected explicit fallback prompt tokens to stay within the hard input limit, but got {retainedTokens}.");
        Assert.IsTrue(
            retainedTokens > 1_000,
            $"Expected the explicit hard-fit fallback to be allowed above the default preferred target, but got {retainedTokens}.");
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_ThrowsWhenSplitTurnDisabled()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("First prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First answer")]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Latest prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(new string('x', 480))]),
        };

        Assert.ThrowsExactly<InvalidOperationException>(() => AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 2000,
                InputContextLimit: 300,
                MaxOutputTokens: 128),
            AgentCompactionSettings.Default with
            {
                Ratio = 0.80,
                KeepLastUserMessage = true,
                AllowSplitTurn = false,
            },
            anchorContentId: "user:latest",
            checkpointTokenEstimate: 64,
            promptBudgetOverride: 120));
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_PrefersRecentHighSignalToolOutput()
    {
        using var oldArgs = JsonDocument.Parse("""{"path":"old.log"}""");
        using var recentArgs = JsonDocument.Parse("""{"command":"dotnet test"}""");
        var oldAssistant = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [
                new AgentMessagePart.Reasoning("Old exploratory reasoning that should be cheaper to omit."),
                new AgentMessagePart.ToolCall("call-old", "read_file", oldArgs.RootElement.Clone()),
            ]);
        var oldTool = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [
                new AgentMessagePart.ToolResult(
                    "call-old",
                    new AgentToolResult(true, [new AgentToolResultItem.Text("old output marker " + new string('a', 8_000))])),
            ]);
        var recentAssistant = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [
                new AgentMessagePart.Text("Recent verification."),
                new AgentMessagePart.ToolCall("call-new", "shell_command", recentArgs.RootElement.Clone()),
            ]);
        var recentTool = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [
                new AgentMessagePart.ToolResult(
                    "call-new",
                    new AgentToolResult(
                        false,
                        [new AgentToolResultItem.Text("build failed" + Environment.NewLine + "CS1591: Missing XML comment")],
                        Error: "build failed")),
            ]);

        var preparation = new AgentCompactionPreparation(
            Trigger: AgentCompactionTrigger.Threshold,
            MessagesToSummarize: [oldAssistant, oldTool],
            TurnPrefixMessages: [],
            MessagesToKeep: [recentAssistant, recentTool],
            AnchorContentId: "user:latest",
            IsSplitTurn: false,
            TokensBefore: new AgentTokenEstimate(1000, "test", IsEstimated: true),
            PreviousSummary: null);
        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            preparation,
            latestUserRequest: "Finish the fix",
            readFiles: [],
            modifiedFiles: [],
            AgentCompactionSettings.Default);

        StringAssert.Contains(result.UserMessage, "build failed");
        StringAssert.Contains(result.UserMessage, "callId=call-old");
        StringAssert.Contains(result.UserMessage, "[Assistant reasoning summary]");
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_EnforcesGlobalToolOutputCapAcrossManyOutputs()
    {
        var messagesToSummarize = new List<AgentConversationMessage>();
        foreach (var index in Enumerable.Range(1, 8))
        {
            messagesToSummarize.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall($"call-{index}", "shell_command", JsonSerializer.SerializeToElement(new { command = $"step {index}" }))]));
            messagesToSummarize.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [
                        new AgentMessagePart.ToolResult(
                            $"call-{index}",
                            new AgentToolResult(
                                Success: true,
                                [new AgentToolResultItem.Text($"result {index}: " + new string((char)('a' + index), 2_000))],
                                Error: null)),
                    ]));
        }

        var preparation = new AgentCompactionPreparation(
            Trigger: AgentCompactionTrigger.Threshold,
            MessagesToSummarize: messagesToSummarize,
            TurnPrefixMessages: [],
            MessagesToKeep: [],
            AnchorContentId: "user:latest",
            IsSplitTurn: false,
            TokensBefore: new AgentTokenEstimate(3000, "test", IsEstimated: true),
            PreviousSummary: null);

        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            preparation,
            latestUserRequest: "Continue",
            readFiles: [],
            modifiedFiles: [],
            AgentCompactionSettings.Default);

        Assert.IsTrue(result.Statistics.SerializedToolResultCharacters <= 6_000);
        Assert.IsTrue(result.Statistics.OmittedToolResultCount >= 1);
        StringAssert.Contains(result.UserMessage, "callId=call-8");
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_OmitsReasoningWhenBudgetIsExhausted()
    {
        var preparation = new AgentCompactionPreparation(
            Trigger: AgentCompactionTrigger.Manual,
            MessagesToSummarize: Enumerable.Range(1, 6)
                .Select(index => new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.Reasoning($"Reasoning block {index} " + new string((char)('a' + index), 1_200))]))
                .ToArray(),
            TurnPrefixMessages: [],
            MessagesToKeep: [],
            AnchorContentId: null,
            IsSplitTurn: false,
            TokensBefore: new AgentTokenEstimate(800, "test", IsEstimated: true),
            PreviousSummary: null);

        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            preparation,
            latestUserRequest: "Continue",
            readFiles: [],
            modifiedFiles: [],
            AgentCompactionSettings.Default);

        Assert.IsTrue(result.Statistics.SerializedReasoningCharacters <= 3_000);
        Assert.IsTrue(result.Statistics.OmittedReasoningCount >= 1);
        StringAssert.Contains(result.UserMessage, "[Assistant reasoning summary]");
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_RendersModifiedFilesBeforeReadFiles()
    {
        var preparation = new AgentCompactionPreparation(
            Trigger: AgentCompactionTrigger.Manual,
            MessagesToSummarize:
            [
                new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Continue")]),
            ],
            TurnPrefixMessages: [],
            MessagesToKeep: [],
            AnchorContentId: null,
            IsSplitTurn: false,
            TokensBefore: new AgentTokenEstimate(100, "test", IsEstimated: true),
            PreviousSummary: null);

        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            preparation,
            latestUserRequest: "Continue",
            readFiles: ["C:\\repo\\older-read.cs", "C:\\repo\\recent-read.cs"],
            modifiedFiles: ["C:\\repo\\recent-edit.cs"],
            settings: AgentCompactionSettings.Default);

        var modifiedIndex = result.UserMessage.IndexOf("### Modified", StringComparison.Ordinal);
        var readIndex = result.UserMessage.IndexOf("### Read", StringComparison.Ordinal);
        Assert.IsTrue(modifiedIndex >= 0);
        Assert.IsTrue(readIndex > modifiedIndex);
    }

    [TestMethod]
    public void AgentCompactionCanonicalizer_Normalize_CollapsesRepeatedReadFileOperations()
    {
        var messages = new List<AgentConversationMessage>();
        foreach (var index in Enumerable.Range(1, 3))
        {
            messages.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall($"call-{index}", "read_file", JsonSerializer.SerializeToElement(new { path = "src/CodeAlta.Agent/Runtime/Compaction/AgentCompactionSerializer.cs" }))]));
            messages.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [
                        new AgentMessagePart.ToolResult(
                            $"call-{index}",
                            new AgentToolResult(true, [new AgentToolResultItem.Text($"file contents chunk {index} " + new string('x', 120))])),
                    ]));
        }

        var units = AgentCompactionCanonicalizer.Normalize(messages);
        Assert.AreEqual(1, units.Count);
        var collapsed = Assert.IsInstanceOfType<AgentCompactionToolInteractionUnit>(units[0]);
        Assert.IsTrue(collapsed.IsCollapsed);
        Assert.AreEqual(3, collapsed.RepeatCount);
        Assert.AreEqual(1, collapsed.ToolCalls.Count);
        Assert.AreEqual(1, collapsed.ToolResults.Count);
    }

    [TestMethod]
    public void AssistantPhase_RoundTripsThroughTheJournal_AndSurvivesCompactionSplits()
    {
        var legacy = new AgentMessagePart.Text("Before phases.");
        var phased = new AgentMessagePart.Text("First part. Second part.") { Phase = "partial_answer" };
        var message = new AgentConversationMessage(AgentConversationRole.Assistant, [legacy, phased]);
        var raw = AgentSession.SerializeLocalMessage(message);
        var parts = raw.GetProperty("parts");
        Assert.IsFalse(parts[0].TryGetProperty("phase", out _));
        Assert.AreEqual("partial_answer", parts[1].GetProperty("phase").GetString());
        var restored = raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage)!;
        CollectionAssert.AreEqual(message.Parts.ToArray(), restored.Parts.ToArray());

        var chunks = AgentCompactionChunker.TrySplitForRetry(
            [restored with { Parts = [restored.Parts[1]] }], 1000, static _ => 1);
        Assert.AreEqual(2, chunks.Count);
        foreach (var chunk in chunks)
        {
            Assert.AreEqual(phased.Phase, ((AgentMessagePart.Text)chunk.Single().Parts.Single()).Phase);
        }
    }

    [TestMethod]
    public void AgentCompactionChunker_CreateChunks_KeepsToolInteractionAdjacent()
    {
        var introMessage = new AgentConversationMessage(
            AgentConversationRole.User,
            [new AgentMessagePart.Text("Intro " + new string('x', 180))]);
        var assistantToolCall = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [new AgentMessagePart.ToolCall("call-1", "grep", JsonSerializer.SerializeToElement(new { path = "src/CodeAlta.Agent", pattern = "compaction" }))]);
        var toolResult = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("match line")]))]);

        var maxTokens = AgentTokenEstimator.EstimateMessage(introMessage) + AgentTokenEstimator.EstimateMessage(assistantToolCall) + 4;
        var chunks = AgentCompactionChunker.CreateChunks(
            [introMessage, assistantToolCall, toolResult],
            (int)maxTokens,
            static chunk => chunk.Sum(AgentTokenEstimator.EstimateMessage));

        Assert.AreEqual(2, chunks.Count);
        CollectionAssert.AreEqual(new[] { introMessage }, chunks[0].ToArray());
        CollectionAssert.AreEqual(new[] { assistantToolCall, toolResult }, chunks[1].ToArray());
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_CollapsesRepeatedLowValueToolActivity()
    {
        var messagesToSummarize = new List<AgentConversationMessage>();
        foreach (var index in Enumerable.Range(1, 3))
        {
            messagesToSummarize.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall($"call-{index}", "grep", JsonSerializer.SerializeToElement(new { path = "src/CodeAlta.Agent", pattern = "compaction" }))]));
            messagesToSummarize.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [
                        new AgentMessagePart.ToolResult(
                            $"call-{index}",
                            new AgentToolResult(true, [new AgentToolResultItem.Text($"match {index}: src/CodeAlta.Agent/File{index}.cs")])),
                    ]));
        }

        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            new AgentCompactionPreparation(
                Trigger: AgentCompactionTrigger.Threshold,
                MessagesToSummarize: messagesToSummarize,
                TurnPrefixMessages: [],
                MessagesToKeep: [],
                AnchorContentId: null,
                IsSplitTurn: false,
                TokensBefore: new AgentTokenEstimate(2000, "test", IsEstimated: true),
                PreviousSummary: null),
            latestUserRequest: "Continue",
            readFiles: [],
            modifiedFiles: [],
            settings: AgentCompactionSettings.Default);

        StringAssert.Contains(result.UserMessage, "repeated 3 times");
        StringAssert.Contains(result.UserMessage, "repeated successful grep activity");
        Assert.IsFalse(result.UserMessage.Contains("match 1:", StringComparison.Ordinal));
        Assert.IsFalse(result.UserMessage.Contains("match 2:", StringComparison.Ordinal));
        Assert.AreEqual(3, result.Statistics.TotalToolCallCount);
        Assert.AreEqual(1, result.Statistics.SerializedToolCallCount);
        Assert.AreEqual(2, result.Statistics.CollapsedToolCallCount);
        Assert.AreEqual(3, result.Statistics.TotalToolResultCount);
        Assert.AreEqual(1, result.Statistics.SerializedToolResultCount);
        Assert.AreEqual(0, result.Statistics.SerializedToolResultExcerptCount);
    }

    [TestMethod]
    public void AgentCompactionSerializer_BuildSummaryRequestBody_KeepsAllPlaintextMessagesWhenInputFits()
    {
        var summarizedMessages = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("First prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("First answer")]),
        };
        var keptMessages = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Second prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Second answer")]),
        };

        var preparation = new AgentCompactionPreparation(
            Trigger: AgentCompactionTrigger.Threshold,
            MessagesToSummarize: summarizedMessages,
            TurnPrefixMessages: [],
            MessagesToKeep: keptMessages,
            AnchorContentId: "user:2",
            IsSplitTurn: false,
            TokensBefore: new AgentTokenEstimate(200, "test", IsEstimated: true),
            PreviousSummary: null);

        var result = AgentCompactionSerializer.BuildSummaryRequestBody(
            preparation,
            latestUserRequest: "Second prompt",
            readFiles: [],
            modifiedFiles: [],
            settings: AgentCompactionSettings.Default);

        Assert.AreEqual(result.TotalMessageCount, result.IncludedMessageCount);
        StringAssert.Contains(result.UserMessage, "First prompt");
        StringAssert.Contains(result.UserMessage, "First answer");
        StringAssert.Contains(result.UserMessage, "Second prompt");
        StringAssert.Contains(result.UserMessage, "Second answer");
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_KeepsNewestMessageWithoutAnchor()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("u1 " + new string('a', 320))]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("a1 " + new string('b', 320))]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("u2 " + new string('c', 220))]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("a2 " + new string('d', 220))]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("u3")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("a3")]),
        };

        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 4096,
                InputContextLimit: 4096,
                MaxOutputTokens: 512),
            (AgentCompactionSettings.Default with
            {
                KeepLastUserMessage = false,
            }),
            checkpointTokenEstimate: 64);

        Assert.IsNotNull(preparation);
        Assert.AreEqual(1, preparation!.MessagesToKeep.Count);
        Assert.AreEqual(AgentConversationRole.Assistant, preparation.MessagesToKeep[0].Role);
        StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(preparation.MessagesToKeep[0].Parts.Single()).Value, "a3");
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_WiderPlanKeepsMoreContextThanAnchorOnlyFallback()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Earlier prompt " + new string('a', 320))]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Earlier answer " + new string('b', 320))]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Latest prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Recent answer " + new string('x', 320))]),
        };

        var budget = new AgentTokenBudget(
            TotalContextEnvelope: 4096,
            InputContextLimit: 4096,
            MaxOutputTokens: 256);
        var settings = AgentCompactionSettings.Default;

        var widenedPreparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            budget,
            settings,
            anchorContentId: "user:latest",
            checkpointTokenEstimate: 64,
            promptBudgetOverride: 260,
            keepAnchorOnly: false);
        var anchorOnlyPreparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            budget,
            settings,
            anchorContentId: "user:latest",
            checkpointTokenEstimate: 64,
            promptBudgetOverride: 260,
            keepAnchorOnly: true);

        Assert.IsNotNull(widenedPreparation);
        Assert.IsNotNull(anchorOnlyPreparation);
        Assert.IsTrue(widenedPreparation!.MessagesToKeep.Count > anchorOnlyPreparation!.MessagesToKeep.Count);
        Assert.AreEqual(1, anchorOnlyPreparation.TurnPrefixMessages.Count);
        Assert.AreEqual(AgentConversationRole.User, anchorOnlyPreparation.TurnPrefixMessages[0].Role);
    }

    [TestMethod]
    public void AgentCompactionPlanner_LargeToolHeavyConversation_FitsInputLimit()
    {
        var conversation = new List<AgentConversationMessage>
        {
            new(AgentConversationRole.User, [new AgentMessagePart.Text("Initial request")]),
        };

        foreach (var index in Enumerable.Range(1, 24))
        {
            conversation.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall($"call-{index}", "read_file", JsonSerializer.SerializeToElement(new { path = $"src/File{index}.cs" }))]));
            conversation.Add(
                new AgentConversationMessage(
                    AgentConversationRole.Tool,
                    [
                        new AgentMessagePart.ToolResult(
                            $"call-{index}",
                            new AgentToolResult(
                                true,
                                [new AgentToolResultItem.Text($"file dump {index} " + new string((char)('a' + (index % 20)), 2400))])),
                    ]));
        }

        conversation.Add(new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Latest request")]));

        var settings = AgentCompactionSettings.Default;
        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 400_000,
                InputContextLimit: 400_000,
                MaxOutputTokens: 4_096),
            settings,
            anchorContentId: "user:latest",
            checkpointTokenEstimate: 128);

        Assert.IsNotNull(preparation);
        var checkpoint = new AgentCompactionCheckpoint
        {
            Version = 2,
            ContentId = "compaction:test",
            Trigger = "manual",
            Summary =
                """
                ## Objective
                Continue the task.
                ## Active User Request
                Latest request
                ## Constraints
                - Keep only continuation-critical details.
                ## Progress
                ### Done
                - Earlier file inspection activity was summarized.
                ### In Progress
                - Continue from the latest request.
                ### Blocked
                - None recorded.
                ## Decisions
                - Omit repetitive file dumps.
                ## Next Steps
                - Continue implementation.
                ## Critical Context
                - The session was dominated by repetitive tool output.
                ## Relevant Files
                - None tracked.
                """,
            TokensBefore = preparation!.TokensBefore.Tokens,
            SummarizedMessageCount = preparation.MessagesToSummarize.Count,
        };

        var compactedConversation = new List<AgentConversationMessage> { checkpoint.CreateMessage() };
        compactedConversation.AddRange(preparation.TurnPrefixMessages);
        compactedConversation.AddRange(preparation.MessagesToKeep);

        var tokensAfter = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: null,
            developerInstructions: null,
            compactedConversation,
            usage: null).Tokens;
        Assert.IsTrue(tokensAfter <= 400_000);
    }

    [TestMethod]
    public void AgentCompactionPlanner_Preparation_ReducesOversizedLatestUserAnchorByDefault()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Earlier prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Earlier answer")]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Huge prompt " + new string('x', 2200))]),
        };

        var preparation = AgentCompactionPlanner.Prepare(
            AgentCompactionTrigger.Threshold,
            systemMessage: null,
            developerInstructions: null,
            conversation,
            usage: null,
            new AgentTokenBudget(
                TotalContextEnvelope: 800,
                InputContextLimit: 400,
                MaxOutputTokens: 128),
            AgentCompactionSettings.Default,
            anchorContentId: "user:latest",
            checkpointTokenEstimate: 64,
            promptBudgetOverride: 200);

        Assert.IsNotNull(preparation);
        Assert.AreEqual(conversation[^1], preparation!.OversizedAnchorMessage);
        CollectionAssert.DoesNotContain(preparation.MessagesToKeep.ToArray(), conversation[^1]);
        CollectionAssert.DoesNotContain(preparation.MessagesToSummarize.ToArray(), conversation[^1]);
        Assert.AreEqual("user:latest", preparation.AnchorContentId);
    }

    [TestMethod]
    public void AgentTokenEstimator_ImageData_UsesBoundedMediaEstimate()
    {
        var base64Image = Convert.ToBase64String(new byte[512 * 1024]);
        var message = new AgentConversationMessage(
            AgentConversationRole.User,
            [
                new AgentMessagePart.Text("Inspect this screenshot."),
                new AgentMessagePart.Data(base64Image, "image/png", "screenshot.png"),
            ]);

        var estimatedTokens = AgentTokenEstimator.EstimateMessage(message);

        Assert.IsTrue(
            estimatedTokens < 2_000,
            $"Expected image data to use a bounded media estimate instead of base64 length, but got {estimatedTokens} tokens.");
    }

    [TestMethod]
    public void AgentMediaCompaction_PruneInlineImages_ReplacesImageDataWithPlaceholder()
    {
        var base64Image = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6 });
        var message = new AgentConversationMessage(
            AgentConversationRole.User,
            [
                new AgentMessagePart.Text("Look at this."),
                new AgentMessagePart.Data(base64Image, "image/png", "screenshot.png"),
            ]);

        var result = AgentMediaCompaction.PruneInlineImages([message]);

        Assert.AreEqual(1, result.PrunedImageCount);
        Assert.AreEqual(base64Image.Length, result.PrunedBase64Characters);
        Assert.AreEqual(1, result.Messages.Count);
        Assert.AreEqual(2, result.Messages[0].Parts.Count);
        Assert.IsInstanceOfType<AgentMessagePart.Text>(result.Messages[0].Parts[0]);
        var placeholder = Assert.IsInstanceOfType<AgentMessagePart.Text>(result.Messages[0].Parts[1]).Value;
        StringAssert.Contains(placeholder, "Image attachment omitted from retained context");
        StringAssert.Contains(placeholder, "mediaType=image/png");
        Assert.IsFalse(result.Messages[0].Parts.OfType<AgentMessagePart.Data>().Any());
        Assert.IsFalse(placeholder.Contains(base64Image, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_WhenOnlyInlineImagesArePrunable_RemovesImageDataFromKeptMessages()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-image-media-only");
        var state = CreateState("session-image-media-only");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        // Noise: a PNG of more than 256 KB that is sent as it is.
        var imageBytes = AgentToolImagesTests.CreateImage(300, 300, SkiaSharp.SKEncodedImageFormat.Png, noise: true);
        var imageBase64 = Convert.ToBase64String(imageBytes);
        var imagePath = Path.Combine(temp.Path, "screenshot.png");
        File.WriteAllBytes(imagePath, imageBytes);

        var summaryPayloads = new List<string>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    StringAssert.Contains(payload, "base64 omitted");
                    Assert.IsFalse(payload.Contains(imageBase64, StringComparison.Ordinal));
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Continue the image review.
                                    ## Active User Request
                                    Inspect the screenshot.
                                    ## Constraints
                                    - Do not retain inline image bytes in compacted history.
                                    ## Progress
                                    ### Done
                                    - Noted the screenshot attachment without copying image bytes.
                                    ### In Progress
                                    - Continue from compacted context.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Represent old images as attachment metadata.
                                    ## Next Steps
                                    - Continue the review if requested.
                                    ## Critical Context
                                    - The prior user turn included a screenshot attachment.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    Assert.IsTrue(request.Conversation[0].Parts.OfType<AgentMessagePart.Data>().Any());
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("The screenshot was received.")]),
                        });
                }),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = new AgentInput(
                    [
                        new AgentInputItem.Text("Inspect the screenshot."),
                        new AgentInputItem.LocalImage(imagePath, "screenshot.png", "image/png"),
                    ]),
                })
            .ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual(1, summaryPayloads.Count);
        Assert.AreNotEqual("Nothing to compact.", outcome.Message);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = persistedHistory
            .OfType<AgentRawEvent>()
            .Single(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        Assert.AreEqual(0, checkpoint!.SummarizedMessageCount);
        Assert.IsFalse(checkpoint.KeptMessages.SelectMany(static message => message.Parts).OfType<AgentMessagePart.Data>().Any());
        var retainedText = string.Join("\n", checkpoint.KeptMessages.SelectMany(static message => message.Parts.OfType<AgentMessagePart.Text>()).Select(static part => part.Value));
        StringAssert.Contains(retainedText, "Image attachment omitted from retained context");
        Assert.IsFalse(retainedText.Contains(imageBase64, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AgentSession_AudioIsSentOnlyOnTheActiveTurnAndNotRestoredFromACompactionCheckpoint()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider() with { Profile = new AgentProviderProfile { SupportsAudioInput = true } };
        var summary = CreateSummary("session-audio");
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary);
        await store.UpsertStateAsync(state);
        var path = Path.Combine(temp.Path, "clip.wav");
        var wav = AgentAudioMediaTypesTests.Wav(800);
        File.WriteAllBytes(path, wav);
        var model = new AgentModelInfo("gpt-5.4", Capabilities: new Dictionary<string, object?> { ["supportsAudioInput"] = true });
        var requests = new List<AgentTurnRequest>();
        var executor = new ScriptedTurnExecutor([model], (request, _, _) =>
        {
            var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation.Single().Parts.Single()).Value;
            Assert.IsFalse(payload.Contains(path, StringComparison.Ordinal));
            return Task.FromResult(CreateStructuredSummaryResponse());
        }, Record, Record, Record);
        var options = CreateOptions(provider, temp.Path);
        await using (var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store, executor, options, cachedModels: [model]))
        {
            await session.SendAsync(new AgentSendOptions
            {
                Input = new AgentInput([new AgentInputItem.Text("Listen."), new AgentInputItem.LocalFile(path, "attached.wav", "audio/wav")]),
            });
            Assert.AreEqual(new AgentMessagePart.Data(Convert.ToBase64String(wav), "audio/wav", "attached.wav"),
                requests.Single().Conversation.Single().Parts.OfType<AgentMessagePart.Data>().Single());

            // Only the latest user turn is retained by the compaction planner. Exercise both ways of naming audio.
            await session.SendAsync(new AgentSendOptions
            {
                Input = new AgentInput([new AgentInputItem.Text("Compare."), new AgentInputItem.File(path, "referenced.wav")]),
            });
            AssertOmitted([requests[1].Conversation[0]], "attached.wav");
            Assert.AreEqual(new AgentMessagePart.Data(Convert.ToBase64String(wav), "audio/wav", "referenced.wav"),
                requests[1].Conversation[^1].Parts.OfType<AgentMessagePart.Data>().Single());
            var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync();
            Assert.IsTrue(outcome?.Success);
        }

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId);
        var checkpoint = history.OfType<AgentRawEvent>().Single(e => e.BackendEventType == "local.compactionCheckpoint")
            .Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint)!;
        AssertOmitted(checkpoint.KeptMessages);
        var persisted = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId);
        await using var resumed = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, persisted!, history, store, executor, options, cachedModels: [model]);
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("After reload.") });
        AssertOmitted(requests[2].Conversation);

        Task<AgentTurnResponse> Record(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> _, CancellationToken token)
        {
            requests.Add(request);
            return Task.FromResult(CreateTextResponse("Done."));
        }

        static void AssertOmitted(IReadOnlyList<AgentConversationMessage> messages, string name = "referenced.wav")
        {
            var parts = messages.SelectMany(message => message.Parts).ToArray();
            Assert.IsFalse(parts.Any(part => part is AgentMessagePart.Data or AgentMessagePart.Uri));
            Assert.IsTrue(parts.OfType<AgentMessagePart.Text>().Any(text =>
                text.Value.StartsWith($"[Audio attachment omitted from retained context: {name};", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_DoesNotReplayPastInlineImagesOnLaterTurns()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-image-current-turn-only");
        var state = CreateState("session-image-current-turn-only");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var imageBytes = AgentToolImagesTests.CreateImage(16, 16, SkiaSharp.SKEncodedImageFormat.Png);
        var imageBase64 = Convert.ToBase64String(imageBytes);
        var imagePath = Path.Combine(temp.Path, "screenshot.png");
        File.WriteAllBytes(imagePath, imageBytes);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                (request, _, _) =>
                {
                    Assert.AreEqual(1, request.Conversation.Count);
                    Assert.IsTrue(request.Conversation[0].Parts.OfType<AgentMessagePart.Data>().Any());
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Saw the image.")]),
                        });
                },
                (request, _, _) =>
                {
                    Assert.AreEqual(3, request.Conversation.Count);
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                    Assert.IsFalse(request.Conversation[0].Parts.OfType<AgentMessagePart.Data>().Any());
                    var firstTurnText = string.Join(
                        "\n",
                        request.Conversation[0].Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value));
                    StringAssert.Contains(firstTurnText, "Inspect the screenshot.");
                    StringAssert.Contains(firstTurnText, "Image attachment omitted from retained context");
                    Assert.IsFalse(firstTurnText.Contains(imageBase64, StringComparison.Ordinal));
                    Assert.AreEqual(AgentConversationRole.User, request.Conversation[^1].Role);
                    Assert.IsFalse(request.Conversation[^1].Parts.OfType<AgentMessagePart.Data>().Any());
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Continuing without replaying the old image.")]),
                        });
                }),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(
                new AgentSendOptions
                {
                    Input = new AgentInput(
                    [
                        new AgentInputItem.Text("Inspect the screenshot."),
                        new AgentInputItem.LocalImage(imagePath, "screenshot.png", "image/png"),
                    ]),
                })
            .ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_UsesSummarizerExecutorAndPreviousSummaryOnUpdate()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-update");
        var state = CreateState("session-summary-update");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    Assert.IsNull(request.ReasoningEffort);
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Continue the task.
                                    ## Active User Request
                                    Keep working.
                                    ## Constraints
                                    - Preserve behavior.
                                    ## Progress
                                    ### Done
                                    - Captured progress.
                                    ### In Progress
                                    - Continue.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Use compaction.
                                    ## Next Steps
                                    - Continue from the suffix.
                                    ## Critical Context
                                    - Important details retained.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Third answer " + new string('c', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);
        _ = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Third prompt " + new string('z', 140)) }).ConfigureAwait(false);
        _ = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);

        Assert.AreEqual(2, summaryPayloads.Count);
        StringAssert.Contains(summaryPayloads[0], "<conversation>");
        Assert.IsFalse(summaryPayloads[0].Contains("<previous-summary>", StringComparison.Ordinal));
        StringAssert.Contains(summaryPayloads[1], "<previous-summary>");
        StringAssert.Contains(summaryPayloads[1], "## Objective");
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_DefaultSettings_DoNotPretrimWhenSummaryInputFits()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default);
        var summary = CreateSummary("session-default-settings-fit");
        var state = CreateState("session-default-settings-fit");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    summaryPayloads.Add(Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Continue the task.
                                    ## Active User Request
                                    Third prompt
                                    ## Constraints
                                    - Preserve the selected history.
                                    ## Progress
                                    ### Done
                                    - Earlier work summarized.
                                    ### In Progress
                                    - Continue the implementation.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Keep the selected history because it fits.
                                    ## Next Steps
                                    - Continue from the checkpoint.
                                    ## Critical Context
                                    - The selected history fit in one compaction request.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 800))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 800))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Third answer " + new string('c', 800))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 900)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 900)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Third prompt " + new string('z', 900)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual(1, summaryPayloads.Count);
        StringAssert.Contains(summaryPayloads[0], "First prompt");
        StringAssert.Contains(summaryPayloads[0], "First answer");
        StringAssert.Contains(summaryPayloads[0], "Second prompt");
        StringAssert.Contains(summaryPayloads[0], "Second answer");
        StringAssert.Contains(summaryPayloads[0], "Third prompt");
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_UsesTargetAwareSummaryOutputLimitBeforeProviderClamp()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            SummaryOutputRatio = 0.20,
        });
        var summary = CreateSummary("session-summary-output-limit");
        var state = CreateState("session-summary-output-limit");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var observedMaxOutputTokens = new List<int?>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo(
                    "gpt-5.4",
                    "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["contextWindow"] = 4096L,
                        ["inputTokenLimit"] = 3072L,
                        ["outputTokenLimit"] = 320L,
                    })],
                (request, _, _) =>
                {
                    observedMaxOutputTokens.Add(request.MaxOutputTokens);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Keep working.
                                    ## Active User Request
                                    Follow up.
                                    ## Constraints
                                    - Preserve behavior.
                                    ## Progress
                                    ### Done
                                    - Captured state.
                                    ### In Progress
                                    - Compaction.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Limit summary output.
                                    ## Next Steps
                                    - Continue.
                                    ## Critical Context
                                    - Keep the summary tight.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        CollectionAssert.AreEqual(new int?[] { 122 }, observedMaxOutputTokens);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_CapsSummaryOutputTokenLimitByInputRatio()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-output-ratio");
        var state = CreateState("session-summary-output-ratio");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var observedMaxOutputTokens = new List<int?>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo(
                    "gpt-5.4",
                    "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["contextWindow"] = 20_000L,
                        ["inputTokenLimit"] = 10_000L,
                        ["outputTokenLimit"] = 8_000L,
                    })],
                (request, _, _) =>
                {
                    observedMaxOutputTokens.Add(request.MaxOutputTokens);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Keep working.
                                    ## Active User Request
                                    Follow up.
                                    ## Constraints
                                    - Preserve behavior.
                                    ## Progress
                                    ### Done
                                    - Captured state.
                                    ### In Progress
                                    - Compaction.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Cap summary output by input ratio.
                                    ## Next Steps
                                    - Continue.
                                    ## Critical Context
                                    - Keep the summary tight.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        CollectionAssert.AreEqual(new int?[] { 400 }, observedMaxOutputTokens);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_WithoutKnownLimits_RequestsAtLeastTheSummaryOutputFloor()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-output-floor");
        var state = CreateState("session-summary-output-floor");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var observedMaxOutputTokens = new List<int?>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    observedMaxOutputTokens.Add(request.MaxOutputTokens);
                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                (_, _, _) => Task.FromResult(CreateTextResponse("First answer " + new string('a', 160))),
                (_, _, _) => Task.FromResult(CreateTextResponse("Second answer " + new string('b', 160)))),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.IsTrue(observedMaxOutputTokens.Count > 0);
        Assert.IsTrue(
            observedMaxOutputTokens.All(static value => value >= AgentCompactionSettings.MinSummaryOutputTokens),
            "Summary output tokens: " + string.Join(", ", observedMaxOutputTokens));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_WithoutKnownInputLimit_ClampsSummaryOutputFloorByKnownMaxOutputTokens()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-output-floor-clamp");
        var state = CreateState("session-summary-output-floor-clamp");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var observedMaxOutputTokens = new List<int?>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo(
                    "gpt-5.4",
                    "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["outputTokenLimit"] = 300L,
                    })],
                (request, _, _) =>
                {
                    observedMaxOutputTokens.Add(request.MaxOutputTokens);
                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                (_, _, _) => Task.FromResult(CreateTextResponse("First answer " + new string('a', 160))),
                (_, _, _) => Task.FromResult(CreateTextResponse("Second answer " + new string('b', 160)))),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        CollectionAssert.AreEqual(new int?[] { 300 }, observedMaxOutputTokens);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AgentSession_SendAsync_OverflowWithoutKnownLimits_ChunksSummaryInputWithinLastReportedInput(bool rejectFirstChunk)
    {
        const long lastReportedInputTokens = 2_000;
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-overflow-unknown-limit");
        var state = CreateState("session-overflow-unknown-limit");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryRequests = new List<(int? MaxOutputTokens, long PayloadTokens)>();
        var steps = new List<Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>>();
        for (var index = 0; index < 6; index++)
        {
            var answer = $"Answer {index} " + new string((char)('a' + index), 2_000);
            steps.Add((_, _, _) => Task.FromResult(CreateTextResponse(answer) with { Usage = CreateUsageSnapshot(lastReportedInputTokens, 20) }));
        }

        var overflowAttempts = 0;
        steps.Add((_, _, _) =>
        {
            overflowAttempts++;
            throw new AgentTurnExecutionException(new AgentTurnFailure("maximum context length exceeded", IsContextOverflow: true));
        });
        steps.Add((request, _, _) =>
        {
            StringAssert.Contains(
                Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value,
                "codealta-compaction-checkpoint");
            Assert.AreEqual("Final prompt", Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[^1].Parts.Single()).Value);
            return Task.FromResult(CreateTextResponse("Recovered after overflow."));
        });

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryRequests.Add((request.MaxOutputTokens, TokenEstimator.Estimate(payload)));
                    if (rejectFirstChunk && summaryRequests.Count == 1)
                    {
                        throw new AgentTurnExecutionException(new AgentTurnFailure("prompt is too long", IsContextOverflow: true));
                    }

                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                [.. steps]),
            CreateOptions(provider, temp.Path));

        for (var index = 0; index < 6; index++)
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text($"Prompt {index} " + new string('x', 2_000)) }).ConfigureAwait(false);
        }

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Final prompt") }).ConfigureAwait(false);

        Assert.AreEqual(1, overflowAttempts);
        if (rejectFirstChunk)
        {
            Assert.IsTrue(summaryRequests[1].PayloadTokens < summaryRequests[0].PayloadTokens, "The rejected chunk must be reduced before retry.");
        }

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual("overflow", persistedState.LastCompactionTrigger);
        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpoint = persistedHistory
            .OfType<AgentRawEvent>()
            .Single(static evt => evt.BackendEventType == "local.compactionCheckpoint")
            .Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint)!;
        Assert.AreEqual(summaryRequests.Count, checkpoint.SummaryCallCount);
        Assert.AreEqual(summaryRequests.Sum(static request => request.PayloadTokens), checkpoint.SummaryPromptInputTokens);
        Assert.IsTrue(summaryRequests.Count >= 2, "Summary requests: " + summaryRequests.Count);
        Assert.IsTrue(
            summaryRequests.All(static request => request.PayloadTokens <= lastReportedInputTokens),
            "Summary request sizes: " + string.Join(", ", summaryRequests.Select(static request => request.PayloadTokens)));
        Assert.IsTrue(
            summaryRequests.All(static request => request.MaxOutputTokens >= AgentCompactionSettings.MinSummaryOutputTokens),
            "Summary output tokens: " + string.Join(", ", summaryRequests.Select(static request => request.MaxOutputTokens)));
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_WithoutKnownLimits_CompactsAtTheThresholdOfTheAssumedInputLimit()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-threshold-unknown-limit");
        var state = CreateState("session-threshold-unknown-limit");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryRequestCount = 0;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (_, _, _) =>
                {
                    summaryRequestCount++;
                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                (_, _, _) => Task.FromResult(CreateTextResponse("First answer") with
                {
                    Usage = CreateUsageSnapshot(AgentCompactionSettings.DefaultAssumedInputContextLimit, 20),
                }),
                (_, _, _) => Task.FromResult(CreateTextResponse("Second answer"))),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt") }).ConfigureAwait(false);

        Assert.IsTrue(summaryRequestCount > 0);
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual("threshold", persistedState.LastCompactionTrigger);
    }

    private static AgentTurnResponse CreateTextResponse(string text)
        => new()
        {
            AssistantMessage = new AgentConversationMessage(
                AgentConversationRole.Assistant,
                [new AgentMessagePart.Text(text)]),
        };

    private static AgentTurnResponse CreateStructuredSummaryResponse()
        => CreateTextResponse(
            """
            ## Objective
            Keep working.
            ## Active User Request
            Follow up.
            ## Constraints
            - Preserve behavior.
            ## Progress
            ### Done
            - Captured state.
            ### In Progress
            - Compaction.
            ### Blocked
            - None recorded.
            ## Decisions
            - Compact with an assumed input limit.
            ## Next Steps
            - Continue.
            ## Critical Context
            - Keep the summary tight.
            ## Relevant Files
            - None tracked.
            """);

    [TestMethod]
    public async Task AgentSession_CompactAsync_AllowsLargeNecessaryCheckpointWhenItFits()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-ratio-reported");
        var state = CreateState("session-ratio-reported");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text(
                                """
                                ## Objective
                                Continue the task.
                                ## Active User Request
                                Second prompt
                                ## Constraints
                                - Keep recent context verbatim.
                                ## Progress
                                ### Done
                                - Earlier work summarized.
                                ### In Progress
                                - Continue the task.
                                ### Blocked
                                - None recorded.
                                ## Decisions
                                - Keep the recent suffix even if it remains relatively expensive.
                                ## Next Steps
                                - Continue from the retained context.
                                ## Critical Context
                                - The retained suffix dominates the post-compaction footprint.
                                ## Relevant Files
                                - None tracked.
                                """)]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 1200))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 1200))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 1200)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 1200)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        StringAssert.Contains(outcome.Message, "Manual local compaction summarized");
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_UsesProviderSummaryOutputTokenLimit()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            PostCompactionTargetRatio = 0.50,
        });
        var summary = CreateSummary("session-summary-output-clamped");
        var state = CreateState("session-summary-output-clamped");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var observedMaxOutputTokens = new List<int?>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [
                    new AgentModelInfo(
                        "gpt-5.4",
                        "GPT-5.4",
                        Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["contextWindow"] = 4096L,
                            ["inputTokenLimit"] = 2048L,
                            ["outputTokenLimit"] = 64L,
                        }),
                ],
                (request, _, _) =>
                {
                    observedMaxOutputTokens.Add(request.MaxOutputTokens);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Keep working.
                                    ## Active User Request
                                    Follow up.
                                    ## Constraints
                                    - Preserve behavior.
                                    ## Progress
                                    ### Done
                                    - Captured state.
                                    ### In Progress
                                    - Compaction.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Clamp summary output to the provider limit.
                                    ## Next Steps
                                    - Continue.
                                    ## Critical Context
                                    - Keep the summary tight.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        CollectionAssert.AreEqual(new int?[] { 64 }, observedMaxOutputTokens);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_ChunksOversizedSummaryInput()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = false,
        });
        var summary = CreateSummary("session-chunked-compaction");
        var state = CreateState("session-chunked-compaction");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo(
                    "gpt-5.4",
                    "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["contextWindow"] = 4096L,
                        ["inputTokenLimit"] = 360L,
                        ["outputTokenLimit"] = 512L,
                    })],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Continue the task.
                                    ## Active User Request
                                    Keep working.
                                    ## Constraints
                                    - Preserve behavior.
                                    ## Progress
                                    ### Done
                                    - Captured progress.
                                    ### In Progress
                                    - Continue.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Use chunked compaction.
                                    ## Next Steps
                                    - Continue from the suffix.
                                    ## Critical Context
                                    - Important details retained.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 4_000))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 4_000))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Third answer " + new string('c', 320))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 4_000)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 4_000)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Third prompt " + new string('z', 240)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.IsTrue(summaryPayloads.Count >= 2);
        Assert.IsTrue(summaryPayloads.Skip(1).Any(static payload => payload.Contains("<previous-summary>", StringComparison.Ordinal)));

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = history
            .OfType<AgentRawEvent>()
            .Last(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        Assert.IsTrue(checkpoint!.ChunkCount > 1);
        // The count is the one of the whole compaction, not of its last chunk or of the request that merges them.
        Assert.AreEqual(6, checkpoint.SummarizedMessageCount + checkpoint.KeptMessageCount, "every message is summarized or kept");
        Assert.AreEqual(checkpoint.SummarizedMessageCount, outcome.MessagesRemoved);
    }

    // The usage of a compaction measures the conversation against the size of context the session has now, not the one
    // its last usage was recorded with, before the size changed.
    [TestMethod]
    public async Task AgentSession_CompactAsync_RecordsItsUsageAgainstTheContextSizeOfTheSession()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Enabled = false });
        var summary = CreateSummary("session-compaction-context-size");
        var state = CreateState("session-compaction-context-size") with { Usage = CreateWindowUsageSnapshot(100, 2_000, 100, 10) };
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var model = new AgentModelInfo("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["inputTokenLimit"] = 2_000L,
        })
        { ContextSizes = [500, 2_000] };
        static Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>> Answer(string text)
            => (_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(text)]),
            });
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [model],
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text(
                        """
                        ## Objective
                        Continue.
                        ## Active User Request
                        Keep working.
                        ## Constraints
                        - None.
                        ## Progress
                        ### Done
                        - Started.
                        ### In Progress
                        - Continue.
                        ### Blocked
                        - None recorded.
                        ## Decisions
                        - None.
                        ## Next Steps
                        - Continue.
                        ## Critical Context
                        - None.
                        ## Relevant Files
                        - None tracked.
                        """)]),
                    Usage = CreateUsageSnapshot(50, 10),
                }),
                Answer("First answer " + new string('a', 800)),
                Answer("Second answer " + new string('b', 800)),
                Answer("Third answer.")),
            new AgentSessionCreateOptions
            {
                ProviderKey = provider.ProviderKey,
                Model = "gpt-5.4",
                ContextSize = 500,
                WorkingDirectory = temp.Path,
                ProjectInstructionsHandled = true,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 800)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 800)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Third prompt") }).ConfigureAwait(false);
        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsTrue(outcome?.Success);

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var summaryUsage = history.OfType<AgentSessionUpdateEvent>()
            .Where(static update => update.Kind == AgentSessionUpdateKind.UsageUpdated && update.Message == "Compaction summary usage updated.").ToArray();
        Assert.IsNotEmpty(summaryUsage);
        Assert.IsTrue(summaryUsage.All(static update => update.Usage?.Window?.TokenLimit == 500), "the size of the session, not the 2,000 of its last usage");
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_TreatsSummaryInputBudgetAsOptimizationTarget()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-input-target");
        var state = CreateState("session-summary-input-target");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        var largePrompt = string.Join(' ', Enumerable.Range(1, 300).Select(static index => $"prompt-token-{index}"));
        var largeAnswer = string.Join(' ', Enumerable.Range(1, 300).Select(static index => $"answer-token-{index}"));
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [
                    new AgentModelInfo(
                        "gpt-5.4",
                        "GPT-5.4",
                        Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["contextWindow"] = 20_000L,
                            ["inputTokenLimit"] = 18_000L,
                            ["outputTokenLimit"] = 8_192L,
                        }),
                ],
                (request, _, _) =>
                {
                    summaryPayloads.Add(Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(
                                    """
                                    ## Objective
                                    Continue the task.
                                    ## Active User Request
                                    Continue after compaction.
                                    ## Constraints
                                    - Do not treat local summary-input targets as hard blockers.
                                    ## Progress
                                    ### Done
                                    - Produced a summary from an over-target request.
                                    ### In Progress
                                    - Continue the user's work.
                                    ### Blocked
                                    - None recorded.
                                    ## Decisions
                                    - Summary-input tokens are optimization targets.
                                    ## Next Steps
                                    - Resume from the checkpoint.
                                    ## Critical Context
                                    - The compaction request intentionally exceeded the configured target.
                                    ## Relevant Files
                                    - None tracked.
                                    """)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + largeAnswer)]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer")]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + largePrompt) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt") }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual(1, summaryPayloads.Count);
        Assert.IsTrue(AgentTokenEstimator.EstimateTextTokens(summaryPayloads[0]) > 120);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_ReducesOversizedLatestUserAnchorBeforeTurnExecution()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Ratio = 0.60,
        });
        var summary = CreateSummary("session-oversized-anchor");
        var state = CreateState("session-oversized-anchor");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        var actualTurnPayloads = new List<string>();
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [
                    new AgentModelInfo(
                        "gpt-5.4",
                        "GPT-5.4",
                        Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["contextWindow"] = 700L,
                            ["inputTokenLimit"] = 540L,
                            ["outputTokenLimit"] = 320L,
                        }),
                ],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    var summaryText = request.SystemMessage?.Contains("oversized-anchor reducer", StringComparison.Ordinal) == true
                        ? """
                          ## Task
                          - Update the compaction system for large sessions.
                          ## Explicit Requirements
                          - Preserve recent knowledge.
                          - Keep the configurable compaction ratio.
                          - Cover very large prompts and oversized attachments.
                          ## Files and Identifiers
                          - doc/runtime.md
                          - tmp/agent_compaction_plan_v2.md
                          ## Exact Literals and Errors
                          - "ratio = 0.95"
                          """
                        : """
                          ## Objective
                          Update compaction behavior for large sessions.
                          ## Active User Request
                          Implement the remaining compaction plan while preserving the latest task via an anchor synopsis.
                          ## Constraints
                          - Keep configurable limits.
                          - Prefer recent context.
                          ## Progress
                          ### Done
                          - Reduced the oversized latest user message into a compact anchor.
                          ### In Progress
                          - Continue implementing the compaction improvements.
                          ### Blocked
                          - None recorded.
                          ## Decisions
                          - Use a compact synopsis instead of replaying the full oversized prompt.
                          ## Next Steps
                          - Continue the requested implementation work.
                          ## Critical Context
                          - The large latest user input was intentionally reduced before replay.
                          ## Relevant Files
                          - doc/runtime.md
                          - tmp/agent_compaction_plan_v2.md
                          """;
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text(summaryText)]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Initial answer.")]),
                        Usage = CreateUsageSnapshot(120, 40),
                    }),
                (request, _, _) =>
                {
                    actualTurnPayloads.Add(Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value);
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("Handled the oversized request.")]),
                            Usage = CreateUsageSnapshot(140, 50),
                        });
                }),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Normal prompt") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions
        {
            Input = AgentInput.Text(
                "Please finish the compaction v2 implementation. " +
                "Requirements: " +
                string.Join(
                    Environment.NewLine,
                    Enumerable.Range(1, 160).Select(index => $"{index}. Keep detail #{index} and mention doc/runtime.md"))),
        }).ConfigureAwait(false);

        Assert.IsTrue(summaryPayloads.Count >= 2);
        Assert.IsTrue(summaryPayloads.Any(static payload => payload.Contains("<codealta-oversized-anchor-request", StringComparison.Ordinal)));
        Assert.IsTrue(summaryPayloads.Any(static payload => payload.Contains("<oversized-anchor-synopsis>", StringComparison.Ordinal)));
        Assert.AreEqual(1, actualTurnPayloads.Count);
        StringAssert.Contains(actualTurnPayloads[0], "codealta-compaction-checkpoint");
        Assert.IsFalse(actualTurnPayloads[0].Contains("Keep detail #160", StringComparison.Ordinal));

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual("threshold", persistedState.LastCompactionTrigger);

        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = history
            .OfType<AgentRawEvent>()
            .Last(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        Assert.IsTrue(checkpoint!.OversizedAnchorReduced);

        // The requests that reduced the anchor are summary requests like the others: the count of calls and the
        // estimate of their input describe all of them.
        Assert.AreEqual(1, history.OfType<AgentRawEvent>().Count(static evt => evt.BackendEventType == "local.compactionCheckpoint"));
        Assert.AreEqual(summaryPayloads.Count, checkpoint.SummaryCallCount);
        Assert.AreEqual(summaryPayloads.Sum(AgentTokenEstimator.EstimateTextTokens), checkpoint.SummaryPromptInputTokens);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AgentSession_CompactAsync_SummarizerFailureLeavesStateUntouched(bool contextOverflow)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-failure");
        var summaryAttempts = 0;
        var state = CreateState("session-summary-failure");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (_, _, _) =>
                {
                    summaryAttempts++;
                    if (contextOverflow)
                    {
                        throw new AgentTurnExecutionException(new AgentTurnFailure("prompt is too long", IsContextOverflow: true));
                    }

                    throw new InvalidOperationException("summary failed");
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 140)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 140)) }).ConfigureAwait(false);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync()).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.IsNull(persistedState.CompactionCheckpointEventId);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsFalse(persistedHistory.OfType<AgentRawEvent>().Any(static evt => evt.BackendEventType == "local.compactionCheckpoint"));
        Assert.IsTrue(persistedHistory.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionStarted));
        Assert.IsFalse(persistedHistory.OfType<AgentSessionUpdateEvent>().Any(static evt => evt.Kind == AgentSessionUpdateKind.CompactionCompleted));
        // The timeline says why the compaction that started did not complete, with the message of the provider.
        var updates = persistedHistory.OfType<AgentSessionUpdateEvent>().ToList();
        var failure = updates.Last();
        Assert.AreEqual(AgentSessionUpdateKind.Warning, failure.Kind);
        StringAssert.Contains(failure.Message ?? "", contextOverflow ? "larger input window" : "summary failed");
        Assert.IsTrue(contextOverflow ? summaryAttempts is >= 1 and <= 4 : summaryAttempts == 1);
        Assert.IsTrue(updates.FindIndex(static evt => evt.Kind == AgentSessionUpdateKind.CompactionStarted) < updates.IndexOf(failure));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_SingleDenseMessageOverflow_SplitsBelowFixedLimit()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-single-dense-overflow");
        var state = CreateState("session-single-dense-overflow");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        // XML-heavy / CJK payload whose raw character length is small relative to its serialized token count.
        var densePrompt = string.Concat(Enumerable.Repeat("<node attr=\"値&amp;\">漢字</node>", 80));
        var summaryPayloads = new List<string>();
        const int maxAcceptedPayloadLength = 3_000;

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["inputTokenLimit"] = 100_000L })],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    if (payload.Length > maxAcceptedPayloadLength)
                    {
                        throw new AgentTurnExecutionException(new AgentTurnFailure("prompt is too long", IsContextOverflow: true));
                    }

                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                (_, _, _) => Task.FromResult(CreateTextResponse("Ack")),
                (_, _, _) => Task.FromResult(CreateTextResponse("Keep"))),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text(densePrompt) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Latest question") }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success, outcome.Message);
        Assert.IsTrue(summaryPayloads.Count >= 3, "Expected at least one rejected request followed by smaller split requests.");
        Assert.IsTrue(summaryPayloads[0].Length > maxAcceptedPayloadLength);
        Assert.IsTrue(summaryPayloads.Skip(1).Any(static payload => payload.Length <= maxAcceptedPayloadLength));
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_MergeOverflow_RetriesWithoutRetainedTailAndPreservesPendingPrompt()
    {
        const long lastReportedInputTokens = 2_000;
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-merge-overflow");
        var state = CreateState("session-merge-overflow");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryPayloads = new List<string>();
        var mergeRejections = 0;
        var steps = new List<Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>>();
        for (var index = 0; index < 6; index++)
        {
            var answer = $"Answer {index} " + new string((char)('a' + index), 2_000);
            steps.Add((_, _, _) => Task.FromResult(CreateTextResponse(answer) with { Usage = CreateUsageSnapshot(lastReportedInputTokens, 20) }));
        }

        steps.Add((_, _, _) => throw new AgentTurnExecutionException(new AgentTurnFailure("maximum context length exceeded", IsContextOverflow: true)));
        IReadOnlyList<AgentConversationMessage>? recoveredConversation = null;
        steps.Add((request, _, _) =>
        {
            recoveredConversation = request.Conversation;
            return Task.FromResult(CreateTextResponse("Recovered after merge overflow."));
        });

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    if (payload.Contains("<retained-suffix>", StringComparison.Ordinal) ||
                        payload.Contains("<retained-prefix>", StringComparison.Ordinal))
                    {
                        mergeRejections++;
                        throw new AgentTurnExecutionException(new AgentTurnFailure("merge prompt is too long", IsContextOverflow: true));
                    }

                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                [.. steps]),
            CreateOptions(provider, temp.Path));

        for (var index = 0; index < 6; index++)
        {
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text($"Prompt {index} " + new string('x', 2_000)) }).ConfigureAwait(false);
        }

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Pending prompt verbatim") }).ConfigureAwait(false);

        Assert.AreEqual(1, mergeRejections, "Expected the chunked merge request carrying retained context to be rejected once.");
        Assert.IsNotNull(recoveredConversation);
        var pendingMatches = recoveredConversation
            .SelectMany(static message => message.Parts.OfType<AgentMessagePart.Text>())
            .Count(static part => part.Value == "Pending prompt verbatim");
        Assert.AreEqual(1, pendingMatches, "The pending prompt must survive verbatim exactly once after merge retry.");
        Assert.AreEqual("Pending prompt verbatim", Assert.IsInstanceOfType<AgentMessagePart.Text>(recoveredConversation[^1].Parts.Single()).Value);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_OverflowRetry_NeverExposesProtectedReasoning()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-protected-reasoning-retry");
        var state = CreateState("session-protected-reasoning-retry");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        const string secretMarker = "PROTECTED-REASONING-SECRET-TOKEN";
        var protectedReasoning = secretMarker + " " + new string('r', 2_000);
        var summaryPayloads = new List<string>();

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["inputTokenLimit"] = 100_000L })],
                (request, _, _) =>
                {
                    var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                    summaryPayloads.Add(payload);
                    if (summaryPayloads.Count == 1)
                    {
                        throw new AgentTurnExecutionException(new AgentTurnFailure("prompt is too long", IsContextOverflow: true));
                    }

                    return Task.FromResult(CreateStructuredSummaryResponse());
                },
                (_, _, _) => Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.Reasoning(protectedReasoning, ProtectedData: "opaque-signature")]),
                }),
                (_, _, _) => Task.FromResult(CreateTextResponse("Second visible answer " + new string('b', 1_200)))),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 1_200)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt") }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success, outcome.Message);
        Assert.IsTrue(summaryPayloads.Count >= 2, "Expected overflow retry to issue smaller summary requests.");
        foreach (var payload in summaryPayloads)
        {
            Assert.IsFalse(payload.Contains(secretMarker, StringComparison.Ordinal), "Protected reasoning must never appear in any compaction summary payload.");
        }
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_ShrinksOversizedGeneratedSummary()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Ratio = 0.80,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-summary-too-large");
        var state = CreateState("session-summary-too-large");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var summaryAttempts = 0;
        var shrinkAttempts = 0;
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [
                    new AgentModelInfo(
                        "gpt-5.4",
                        "GPT-5.4",
                        Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["contextWindow"] = 9000L,
                            ["inputTokenLimit"] = 8000L,
                            ["outputTokenLimit"] = 64L,
                        }),
                ],
                (request, _, _) =>
                {
                    if (request.SystemMessage?.Contains("CodeAlta compaction summary shrinker", StringComparison.Ordinal) == true)
                    {
                        shrinkAttempts++;
                        return Task.FromResult(
                            new AgentTurnResponse
                            {
                                AssistantMessage = new AgentConversationMessage(
                                    AgentConversationRole.Assistant,
                                    [new AgentMessagePart.Text(
                                        """
                                        ## Objective
                                        Continue the task.
                                        ## Active User Request
                                        Second prompt
                                        ## Constraints
                                        - Keep the summary tight.
                                        ## Progress
                                        ### Done
                                        - Earlier work summarized.
                                        ### In Progress
                                        - Continue.
                                        ### Blocked
                                        - None recorded.
                                        ## Decisions
                                        - Shrink verbose compaction summaries.
                                        ## Next Steps
                                        - Continue from compacted context.
                                        ## Critical Context
                                        - Oversized generated summary was rewritten.
                                        ## Relevant Files
                                        - None tracked.
                                        """)]),
                            });
                    }

                    summaryAttempts++;
                    return Task.FromResult(
                        new AgentTurnResponse
                        {
                            AssistantMessage = new AgentConversationMessage(
                                AgentConversationRole.Assistant,
                                [new AgentMessagePart.Text("## Objective\n" + new string('x', 4000))]),
                        });
                },
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 160)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 160)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);

        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);
        Assert.AreEqual(1, summaryAttempts);
        Assert.AreEqual(1, shrinkAttempts);
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.IsNotNull(persistedState.CompactionCheckpointEventId);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = persistedHistory
            .OfType<AgentRawEvent>()
            .Last(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        Assert.IsTrue(AgentTokenEstimator.EstimateTextTokens(checkpoint!.Summary) <= 256);
        Assert.AreEqual(2, checkpoint.SummaryCallCount);
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_NormalizesEmptyGeneratedSummary()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-empty");
        var state = CreateState("session-summary-empty");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("   ")]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = persistedHistory
            .OfType<AgentRawEvent>()
            .Last(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        StringAssert.Contains(checkpoint!.Summary, "## Objective");
        StringAssert.Contains(checkpoint.Summary, "Second prompt");
    }

    [TestMethod]
    public async Task AgentSession_CompactAsync_NormalizesMalformedStructuredSummary()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-summary-malformed");
        var state = CreateState("session-summary-malformed");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            new ScriptedTurnExecutor(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("## Objective\nThis summary is malformed because required sections are missing.")]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("First answer " + new string('a', 160))]),
                    }),
                (_, _, _) => Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Second answer " + new string('b', 160))]),
                    })),
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt " + new string('x', 180)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Second prompt " + new string('y', 180)) }).ConfigureAwait(false);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome.Success);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.IsNotNull(persistedState.CompactionCheckpointEventId);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpointEvent = persistedHistory
            .OfType<AgentRawEvent>()
            .Last(static evt => evt.BackendEventType == "local.compactionCheckpoint");
        var checkpoint = checkpointEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
        Assert.IsNotNull(checkpoint);
        StringAssert.Contains(checkpoint!.Summary, "## Objective");
        StringAssert.Contains(checkpoint.Summary, "## Active User Request");
        StringAssert.Contains(checkpoint.Summary, "## Relevant Files");
        StringAssert.Contains(checkpoint.Summary, "required sections are missing.");
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_UsesLastOperationPlusTrailingTail()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Answer")]),
            new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("tool output")]))]),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Follow-up")]),
        };

        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: "System",
            developerInstructions: null,
            conversation,
            new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(InputTokens: 120, OutputTokens: 30),
                Scope: AgentUsageScope.LastOperation,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow));

        Assert.AreEqual("provider-last-operation+local-tail", estimate.Source);
        Assert.AreEqual(
            150 + AgentTokenEstimator.EstimateMessage(conversation[2]) + AgentTokenEstimator.EstimateMessage(conversation[3]),
            estimate.Tokens);
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_UsesTheCacheInclusiveOperationInput()
    {
        var assistant = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done")]);
        var usage = new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(
            InputTokens: 10, OutputTokens: 20, CacheReadTokens: 500, CacheWriteTokens: 50));
        Assert.AreEqual(580L, AgentTokenEstimator.EstimatePromptTokens(null, null, [assistant], usage).Tokens);
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_DoesNotTakeASummaryRequestForTheSizeOfThePrompt()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Answer")]),
        };

        // A compaction that failed after its summary request leaves that request as the last operation.
        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: "System",
            developerInstructions: null,
            conversation,
            new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(InputTokens: 21_000, OutputTokens: 900, Initiator: AgentCompactionSummarizer.UsageInitiator),
                Scope: AgentUsageScope.LastOperation,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow));

        Assert.AreEqual("local-heuristic", estimate.Source);
        Assert.IsTrue(estimate.Tokens < 1_000);
    }

    [TestMethod]
    public void AgentCompactionCheckpoint_OldJsonWithoutTargetFields_Deserializes()
    {
        var checkpoint = JsonSerializer.Deserialize(
            """
            {
              "version": 2,
              "contentId": "compaction:old",
              "trigger": "manual",
              "summary": "## Objective\nContinue.",
              "tokensBefore": 1000,
              "summarizedMessageCount": 4
            }
            """,
            AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);

        Assert.IsNotNull(checkpoint);
        Assert.AreEqual("compaction:old", checkpoint!.ContentId);
        Assert.IsNull(checkpoint.TargetRatio);
        Assert.IsNull(checkpoint.TargetTokens);
        Assert.IsNull(checkpoint.TargetMet);
        Assert.IsNull(checkpoint.TargetMissReason);
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_ReusesEstimatedWindowWithoutMarkingItExact()
    {
        var conversation = new[]
        {
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Prompt")]),
            new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Answer")]),
        };

        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: "System",
            developerInstructions: null,
            conversation,
            new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(
                    CurrentTokens: 222,
                    TokenLimit: 1000,
                    MessageCount: conversation.Length,
                    Label: "Estimated active context"),
                Scope: AgentUsageScope.CurrentWindow,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow));

        Assert.AreEqual("window-snapshot", estimate.Source);
        Assert.IsTrue(estimate.IsEstimated);
        Assert.AreEqual(222L, estimate.Tokens);
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_UsesWindowSnapshotAcrossCheckpointAndLocalTail()
    {
        var checkpoint = new AgentCompactionCheckpoint
        {
            Version = 1,
            ContentId = "compaction:1",
            Trigger = "manual",
            Summary = "## Objective\nCheckpoint",
            TokensBefore = 200,
            SummarizedMessageCount = 2,
        }.CreateMessage();
        var followUp = new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Follow-up")]);
        var toolOutput = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [new AgentMessagePart.ToolResult("call-1", new AgentToolResult(true, [new AgentToolResultItem.Text("tool output")]))]);
        var conversation = new[] { checkpoint, followUp, toolOutput };

        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: "System",
            developerInstructions: null,
            conversation,
            new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(
                    CurrentTokens: 180,
                    TokenLimit: 1000,
                    MessageCount: 2,
                    Label: "Post-compaction window"),
                Scope: AgentUsageScope.Compaction,
                Source: AgentUsageSource.RecoveredHistory,
                UpdatedAt: DateTimeOffset.UtcNow));

        Assert.AreEqual("window-snapshot+local-tail", estimate.Source);
        Assert.IsTrue(estimate.IsEstimated);
        Assert.AreEqual(180L + AgentTokenEstimator.EstimateMessage(toolOutput), estimate.Tokens);
    }

    [TestMethod]
    public void AgentTokenEstimator_EstimatePromptTokens_DoesNotReuseLastOperationAcrossCheckpoint()
    {
        var conversation = new[]
        {
            new AgentCompactionCheckpoint
            {
                Version = 1,
                ContentId = "compaction:1",
                Trigger = "manual",
                Summary = "## Objective\nCheckpoint",
                TokensBefore = 200,
                SummarizedMessageCount = 2,
            }.CreateMessage(),
            new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Follow-up")]),
        };

        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage: "System",
            developerInstructions: null,
            conversation,
            new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(InputTokens: 120, OutputTokens: 30),
                Scope: AgentUsageScope.LastOperation,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow));

        Assert.AreEqual("local-heuristic", estimate.Source);
    }

    private static readonly string SampleProtectedReasoningPayload =
        string.Concat(Enumerable.Repeat("gAAAAABrH5TdXa247adhyU4Bfpdgsrm8DQASIMIHz__H2hc1Wtc3CeDh_", 80));

    [TestMethod]
    public void AgentTokenEstimator_EstimateMessage_IgnoresOpaqueProtectedReasoningPayload()
    {
        var withoutProtectedData = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [new AgentMessagePart.Reasoning("Checking result")]);
        var withProtectedData = new AgentConversationMessage(
            AgentConversationRole.Assistant,
            [new AgentMessagePart.Reasoning("Checking result", ProtectedData: SampleProtectedReasoningPayload)]);

        Assert.AreEqual(
            AgentTokenEstimator.EstimateMessage(withoutProtectedData),
            AgentTokenEstimator.EstimateMessage(withProtectedData));
    }

    [TestMethod]
    [DataRow("window")]
    [DataRow("operation")]
    [DataRow("separate-cache")]
    public async Task AgentSession_SendAsync_AfterCompaction_AnchorsWindowUsageOnProviderResponse(string report)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = false,
        });
        var summary = CreateSummary("session-post-compaction-usage");
        var state = CreateState("session-post-compaction-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var largeAssistantText = "Detailed analysis " + new string('a', 12_000);
        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(100_000L)],
            (_, _, _) => Task.FromResult(CreateStructuredSummaryResponse()),
            (_, _, _) => Task.FromResult(CreateTextResponse("Initial reply " + new string('b', 400)) with { Usage = CreateProviderUsageSnapshot(300, 50) }),
            (_, _, _) => Task.FromResult(CreateTextResponse("Second reply " + new string('c', 400)) with { Usage = CreateProviderUsageSnapshot(500, 50) }),
            (_, _, _) => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [
                            new AgentMessagePart.Reasoning("Post-compaction reasoning", ProtectedData: SampleProtectedReasoningPayload),
                            new AgentMessagePart.Text(largeAssistantText),
                        ]),
                    Usage = report switch
                    {
                        "window" => new AgentSessionUsage(Window: new AgentWindowUsageSnapshot(450, 100_000, null)),
                        "operation" => CreateProviderUsageSnapshot(420, 30),
                        // A legacy provider counts the cache separately from its reported input.
                        _ => AgentUsageFactory.CreateOperationUsage("gpt-5.4", null, 20, 30, 50, 400, null, DateTimeOffset.UtcNow),
                    },
                }));

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path));
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 1 " + new string('x', 400)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 2 " + new string('y', 400)) }).ConfigureAwait(false);
        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(outcome);
        Assert.IsTrue(outcome!.Success);
        Assert.IsTrue(outcome.MessagesRemoved > 0, "Expected compaction to create a leading checkpoint.");

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 3") }).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState?.Usage?.Window);
        Assert.AreEqual(450L, persistedState!.Usage!.Window!.CurrentTokens);
        Assert.IsNotNull(persistedState.CompactionCheckpointEventId);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AfterEarlierTurnImagePruned_KeepsProviderUsageOnSubsequentTurns()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = true,
            Ratio = 0.90,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-pruned-image-usage");
        var state = CreateState("session-pruned-image-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var imageBytes = AgentToolImagesTests.CreateImage(64, 64, SkiaSharp.SKEncodedImageFormat.Png, noise: true);
        var imagePath = Path.Combine(temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, imageBytes).ConfigureAwait(false);

        var compactionCalls = 0;
        var tool = new AgentToolDefinition(
            new AgentToolSpec("echo_tool", "Echoes a short status.", JsonDocument.Parse("""{"type":"object"}""").RootElement),
            (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")])));

        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(1_000L)],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse("Noted the screenshot.") with { Usage = CreateProviderUsageSnapshot(350, 50) }),
            (_, _, _) => Task.FromResult(
                // Turn 2 step 1: provider already ran on the pruned conversation (without Turn 1's image)
                // and reports 450 + 20 = 470 tokens, while the assistant message itself has a large payload
                // whose local heuristic exceeds the 900-token threshold.
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [
                            new AgentMessagePart.Text(string.Join(' ', Enumerable.Repeat("alphaBeta_gamma123", 400))),
                            new AgentMessagePart.ToolCall("call-1", "echo_tool", JsonDocument.Parse("{}").RootElement),
                        ]),
                    Usage = CreateProviderUsageSnapshot(450, 20),
                }),
            (_, _, _) => Task.FromResult(CreateTextResponse("All done.") with { Usage = CreateProviderUsageSnapshot(490, 15) }));

        var options = new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            OnPermissionRequest = CreateOptions(provider, temp.Path).OnPermissionRequest,
            Tools = [tool],
        };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            options);

        // Turn 1 attaches an inline image; once Turn 1 ends, that image becomes pruned on Turn 2.
        var turn1Input = new AgentInput([
            new AgentInputItem.Text("Inspect this image."),
            new AgentInputItem.LocalImage(imagePath, "screen.png", "image/png"),
        ]);
        _ = await session.SendAsync(new AgentSendOptions { Input = turn1Input }).ConfigureAwait(false);
        Assert.AreEqual(0, compactionCalls);

        // Turn 2 runs a tool call after Turn 1's image was already pruned and accounted for by the provider.
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Run the check.") }).ConfigureAwait(false);

        Assert.AreEqual(0, compactionCalls, "Provider usage from Turn 2 should not be discarded just because an earlier turn's image remains pruned.");
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(505L, persistedState?.Usage?.Window?.CurrentTokens);
    }

    [TestMethod]
    [DataRow(0.15, 1)]
    [DataRow(0.00001, 0)]
    public async Task AgentSession_CompactWithOutcomeAsync_FileActivityOnlyTracksEventsSincePreviousCompaction(double share, int visibleFiles)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Enabled = false, FileContextShareOfSummaryTarget = share });
        var summary = CreateSummary("session-file-activity-window") with { WorkingDirectory = temp.Path };
        var state = CreateState("session-file-activity-window");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var file1 = Path.Combine(temp.Path, "before-compaction.cs");
        var file2 = Path.Combine(temp.Path, "after-compaction.cs");
        await File.WriteAllTextAsync(file1, "class Before {}").ConfigureAwait(false);
        await File.WriteAllTextAsync(file2, "class After {}").ConfigureAwait(false);

        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(100_000L)],
            (_, _, _) => Task.FromResult(CreateStructuredSummaryResponse()),
            (_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("call-1", "read_file", JsonSerializer.SerializeToElement(new { path = file1 }))]),
            }),
            (_, _, _) => Task.FromResult(CreateTextResponse("Read first file.")),
            (_, _, _) => Task.FromResult(CreateTextResponse("Ready to compact first segment.")),
            (_, _, _) => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(
                    AgentConversationRole.Assistant,
                    [new AgentMessagePart.ToolCall("call-2", "read_file", JsonSerializer.SerializeToElement(new { path = file2 }))]),
            }),
            (_, _, _) => Task.FromResult(CreateTextResponse("Read second file.")),
            (_, _, _) => Task.FromResult(CreateTextResponse("Ready to compact second segment.")));

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Inspect file 1") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Wrap up segment 1") }).ConfigureAwait(false);
        var first = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(first);
        Assert.IsTrue(first!.Success);
        Assert.IsTrue(first.MessagesRemoved > 0);

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Inspect file 2") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Wrap up segment 2") }).ConfigureAwait(false);
        var second = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsNotNull(second);
        Assert.IsTrue(second!.Success);
        Assert.IsTrue(second.MessagesRemoved > 0);

        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var checkpoints = persistedHistory
            .OfType<AgentRawEvent>()
            .Where(static evt => evt.BackendEventType == AgentSession.CompactionCheckpointEventType)
            .Select(static evt => evt.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint)!)
            .ToArray();

        Assert.AreEqual(2, checkpoints.Length);
        CollectionAssert.Contains(checkpoints[0].ReadFiles.ToArray(), file1);
        CollectionAssert.Contains(checkpoints[1].ReadFiles.ToArray(), file2);
        CollectionAssert.DoesNotContain(checkpoints[1].ReadFiles.ToArray(), file1);
        Assert.AreEqual(visibleFiles, checkpoints[1].ModelVisibleReadFileCount);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AfterResumingSessionWithPrunedImage_KeepsPersistedProviderUsage()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = true,
            Ratio = 0.90,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-resumed-pruned-image-usage");
        var state = CreateState("session-resumed-pruned-image-usage");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var imageBytes = AgentToolImagesTests.CreateImage(64, 64, SkiaSharp.SKEncodedImageFormat.Png, noise: true);
        var imagePath = Path.Combine(temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, imageBytes).ConfigureAwait(false);

        var compactionCalls = 0;
        var model = CreateModelWithContextWindow(1_000L);
        var largeAssistantText = string.Join(' ', Enumerable.Repeat("alphaBeta_gamma123", 400));
        var options = CreateOptions(provider, temp.Path);

        var firstExecutor = new ScriptedTurnExecutor(
            [model],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse("Noted the screenshot.") with { Usage = CreateProviderUsageSnapshot(350, 50) }),
            (_, _, _) => Task.FromResult(CreateTextResponse(largeAssistantText) with { Usage = CreateProviderUsageSnapshot(450, 20) }));

        await using (var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            firstExecutor,
            options))
        {
            var turn1Input = new AgentInput([
                new AgentInputItem.Text("Inspect this image."),
                new AgentInputItem.LocalImage(imagePath, "screen.png", "image/png"),
            ]);
            _ = await session.SendAsync(new AgentSendOptions { Input = turn1Input }).ConfigureAwait(false);
            _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Summarize findings.") }).ConfigureAwait(false);
        }

        Assert.AreEqual(0, compactionCalls);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var persistedHistory = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState?.Usage?.Window);
        Assert.AreEqual(470L, persistedState!.Usage!.Window!.CurrentTokens);

        var resumedExecutor = new ScriptedTurnExecutor(
            [model],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse("Continued after resume.") with { Usage = CreateProviderUsageSnapshot(490, 20) }));

        await using (var resumedSession = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            persistedState,
            persistedHistory,
            store,
            resumedExecutor,
            options))
        {
            _ = await resumedSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
        }

        Assert.AreEqual(0, compactionCalls, "Resuming a session with an earlier pruned image should preserve the persisted provider usage instead of falling back to local-heuristic.");
        var finalState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(510L, finalState?.Usage?.Window?.CurrentTokens);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AgentSession_SendAsync_ThresholdCompactionPreservesThePendingImage(bool compactAfterTool)
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Ratio = 0.9 });
        var summary = CreateSummary("session-pending-image");
        var state = CreateState(summary.SessionId);
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);
        var imagePath = Path.Combine(temp.Path, "screen.png");
        var imageBytes = AgentToolImagesTests.CreateImage(64, 64, SkiaSharp.SKEncodedImageFormat.Png);
        await File.WriteAllBytesAsync(imagePath, imageBytes).ConfigureAwait(false);

        var image = Convert.ToBase64String(imageBytes);
        var tool = new AgentToolDefinition(
            new AgentToolSpec("take_shot", "Take a screenshot.", JsonDocument.Parse("{}").RootElement),
            (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Image(image, "image/png", "shot.png")])));
        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(40_000)],
            (_, _, _) => Task.FromResult(CreateStructuredSummaryResponse()),
            (_, _, _) => Task.FromResult(CreateTextResponse("First reply.") with { Usage = CreateProviderUsageSnapshot(compactAfterTool ? 100 : 35_500, 20) }),
            (request, _, _) =>
            {
                Assert.AreEqual(!compactAfterTool, request.State.CompactionCheckpointEventId is not null);
                Assert.IsTrue(request.Conversation[^1].Parts.Any(static part => part is AgentMessagePart.Data),
                    "Compaction moved the active user message, but its image still belongs to this request.");
                return Task.FromResult(new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant,
                        [new AgentMessagePart.ToolCall("shot", "take_shot", JsonDocument.Parse("{}").RootElement)]),
                    Usage = CreateProviderUsageSnapshot(compactAfterTool ? 35_500 : 1_800, 20),
                });
            },
            (request, _, _) =>
            {
                Assert.IsNotNull(request.State.CompactionCheckpointEventId);
                var result = request.Conversation[^1].Parts.OfType<AgentMessagePart.ToolResult>().Single();
                Assert.IsTrue(result.Result.Items.Any(static item => item is AgentToolResultItem.Image),
                    "The model must see the tool image before it is pruned.");
                return Task.FromResult(CreateTextResponse("Compared.") with { Usage = CreateProviderUsageSnapshot(2_900, 20) });
            });
        var options = new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            ProjectInstructionsHandled = true,
            OnPermissionRequest = CreateOptions(provider, temp.Path).OnPermissionRequest,
            Tools = [tool],
        };
        await using var session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], store, executor, options);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("First prompt.") }).ConfigureAwait(false);
        await session.SendAsync(new AgentSendOptions
        {
            Input = new AgentInput([new AgentInputItem.Text("Inspect."), new AgentInputItem.LocalImage(imagePath, "screen.png", "image/png")]),
        }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_WhenTurnWithImageEndsAtIdle_DoesNotJumpUpwardToLocalHeuristic()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = true,
            Ratio = 0.90,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-image-idle-no-jump");
        var state = CreateState("session-image-idle-no-jump");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var imageBytes = AgentToolImagesTests.CreateImage(64, 64, SkiaSharp.SKEncodedImageFormat.Png, noise: true);
        var imagePath = Path.Combine(temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, imageBytes).ConfigureAwait(false);

        var compactionCalls = 0;
        var largeAssistantText = string.Join(' ', Enumerable.Repeat("alphaBeta_gamma123", 400));
        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(1_000L)],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse(largeAssistantText) with { Usage = CreateProviderUsageSnapshot(420, 30) }));

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path));

        var turn1Input = new AgentInput([
            new AgentInputItem.Text("Inspect this image."),
            new AgentInputItem.LocalImage(imagePath, "screen.png", "image/png"),
        ]);
        _ = await session.SendAsync(new AgentSendOptions { Input = turn1Input }).ConfigureAwait(false);

        Assert.AreEqual(0, compactionCalls, "Pruning an image at Idle cannot increase prompt tokens and must not trigger premature compaction.");
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(450L, persistedState?.Usage?.Window?.CurrentTokens);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_WhenMediaDominatedTurnEndsAtIdle_LowersUsageAfterPruning()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with { Enabled = false });
        var summary = CreateSummary("session-media-idle-drops");
        var state = CreateState("session-media-idle-drops");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var imageBytes = AgentToolImagesTests.CreateImage(64, 64, SkiaSharp.SKEncodedImageFormat.Png, noise: true);
        var imagePath = Path.Combine(temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, imageBytes).ConfigureAwait(false);

        var executor = new ScriptedTurnExecutor(
            [CreateModelWithContextWindow(100_000L)],
            (_, _, _) => Task.FromResult(CreateStructuredSummaryResponse()),
            (_, _, _) => Task.FromResult(CreateTextResponse("Looks good.") with { Usage = CreateProviderUsageSnapshot(15_000, 10) }));

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path));

        var turn1Input = new AgentInput([
            new AgentInputItem.Text("Check this."),
            new AgentInputItem.LocalImage(imagePath, "screen.png", "image/png"),
        ]);
        _ = await session.SendAsync(new AgentSendOptions { Input = turn1Input }).ConfigureAwait(false);

        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState?.Usage?.Window?.CurrentTokens);
        Assert.IsTrue(
            persistedState!.Usage!.Window!.CurrentTokens < 2_000L,
            $"Expected pruned text-only context to drop well below provider media usage, got {persistedState.Usage.Window.CurrentTokens}.");

        // Recover the durable response as if interrupted between recording provider usage and the idle refresh.
        var history = await store.ReadEventsAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        var interrupted = history.TakeWhile(static e => e is not AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle }).ToArray();
        var beforeIdle = interrupted.OfType<AgentSessionUpdateEvent>().Last(static e => e.Kind == AgentSessionUpdateKind.UsageUpdated).Usage;
        Assert.AreEqual(15_010L, beforeIdle?.CurrentTokens);
        var resumedExecutor = new ScriptedTurnExecutor((request, _, _) =>
        {
            Assert.IsTrue(request.State.Usage?.CurrentTokens < 2_000, "A window saved before idle still includes the image.");
            return Task.FromResult(CreateTextResponse("Continued."));
        });
        await using var resumed = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary,
            state with { Usage = beforeIdle }, interrupted, store, resumedExecutor, CreateOptions(provider, temp.Path));
        await resumed.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue.") }).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AfterCompaction_MultiStepToolTurnDoesNotSawtoothToLocalHeuristic()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = true,
            Ratio = 0.90,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-post-compaction-multistep");
        var state = CreateState("session-post-compaction-multistep");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var model = CreateModelWithContextWindow(1_000L);
        var compactionCalls = 0;
        var tool = new AgentToolDefinition(
            new AgentToolSpec("echo_tool", "Echoes ok.", JsonDocument.Parse("""{"type":"object"}""").RootElement),
            (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")])));

        var largeAssistantText = string.Join(' ', Enumerable.Repeat("alphaBeta_gamma123", 400));
        var executor = new ScriptedTurnExecutor(
            [model],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse("Reply 1") with { Usage = AgentUsageFactory.CreateOperationUsage("gpt-5.4", model, 120, 20, 140, null, null, DateTimeOffset.UtcNow) }),
            (_, _, _) => Task.FromResult(CreateTextResponse("Reply 2") with { Usage = AgentUsageFactory.CreateOperationUsage("gpt-5.4", model, 200, 20, 220, null, null, DateTimeOffset.UtcNow) }),
            (_, _, _) => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [
                            new AgentMessagePart.Reasoning("Thinking", ProtectedData: SampleProtectedReasoningPayload),
                            new AgentMessagePart.Text(largeAssistantText),
                            new AgentMessagePart.ToolCall("call-1", "echo_tool", JsonDocument.Parse("{}").RootElement),
                        ]),
                    // Matches OpenAIResponsesTurnExecutor / ChatClientTurnExecutor: Window has MessageCount=null + LastOperation.
                    Usage = AgentUsageFactory.CreateOperationUsage("gpt-5.4", model, 400, 30, 430, null, null, DateTimeOffset.UtcNow),
                }),
            (_, _, _) => Task.FromResult(CreateTextResponse("All done.") with { Usage = AgentUsageFactory.CreateOperationUsage("gpt-5.4", model, 460, 20, 480, null, null, DateTimeOffset.UtcNow) }));

        var options = new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            ProjectInstructionsHandled = true,
            OnPermissionRequest = CreateOptions(provider, temp.Path).OnPermissionRequest,
            Tools = [tool],
        };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            options);

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 1") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 2") }).ConfigureAwait(false);
        var compacted = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsTrue(compacted?.Success);
        var compactionCallsAfterManual = compactionCalls;
        Assert.IsTrue(compactionCallsAfterManual > 0);

        // Post-compaction multi-step tool turn: must stay anchored on provider usage + tool delta without sawtoothing.
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Run tool after compaction.") }).ConfigureAwait(false);

        Assert.AreEqual(compactionCallsAfterManual, compactionCalls, "Post-compaction tool step should anchor on provider usage + delta instead of sawtoothing to local-heuristic.");
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(480L, persistedState?.Usage?.Window?.CurrentTokens);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_AfterAbortedToolCall_ThresholdCheckUsesNormalizedProviderConversation()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Enabled = true,
            Ratio = 0.90,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-aborted-tool-threshold");
        var state = CreateState("session-aborted-tool-threshold");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var model = CreateModelWithContextWindow(1_000L);
        var compactionCalls = 0;
        var sawRecoveredAbortedToolResult = false;
        using var abortTurnCts = new CancellationTokenSource();
        var cancelTool = new AgentToolDefinition(
            new AgentToolSpec("cancel_tool", "Cancels the run.", JsonDocument.Parse("""{"type":"object"}""").RootElement),
            async (_, ct) =>
            {
                abortTurnCts.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return new AgentToolResult(true, [new AgentToolResultItem.Text("never")]);
            });

        var largeAssistantText = string.Join(' ', Enumerable.Repeat("alphaBeta_gamma123", 400));
        var executor = new ScriptedTurnExecutor(
            [model],
            (_, _, _) =>
            {
                compactionCalls++;
                return Task.FromResult(CreateStructuredSummaryResponse());
            },
            (_, _, _) => Task.FromResult(CreateTextResponse("Reply 1") with { Usage = CreateProviderUsageSnapshot(100, 20) }),
            (_, _, _) => Task.FromResult(CreateTextResponse("Reply 2") with { Usage = CreateProviderUsageSnapshot(180, 20) }),
            (_, _, _) => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.ToolCall("call-aborted", "cancel_tool", JsonDocument.Parse("{}").RootElement)]),
                    Usage = CreateProviderUsageSnapshot(250, 20),
                }),
            (request, _, _) =>
            {
                sawRecoveredAbortedToolResult = request.Conversation
                    .SelectMany(static message => message.Parts)
                    .OfType<AgentMessagePart.ToolResult>()
                    .Any(static result => result.CallId == "call-aborted" && !result.Result.Success);
                return Task.FromResult(CreateTextResponse(largeAssistantText) with { Usage = CreateProviderUsageSnapshot(400, 30) });
            });

        var options = new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = temp.Path,
            ProjectInstructionsHandled = true,
            OnPermissionRequest = CreateOptions(provider, temp.Path).OnPermissionRequest,
            Tools = [cancelTool],
        };
        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            options);

        // Compact first so HasLeadingCheckpoint is true, then abort a tool call so NormalizeForReplay inserts a synthetic tool message.
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 1") }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Turn 2") }).ConfigureAwait(false);
        var compacted = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync().ConfigureAwait(false);
        Assert.IsTrue(compacted?.Success);
        var compactionCallsAfterManual = compactionCalls;
        Assert.IsTrue(compactionCallsAfterManual > 0);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Start cancellable tool.") }, abortTurnCts.Token)).ConfigureAwait(false);

        // Next turn runs with providerConversation.Messages.Count > _conversation.Count due to the recovered aborted tool result.
        // Threshold compaction at Idle must still anchor on _state.Usage.Window (430 tokens) rather than rejecting MessageCount > _conversation.Count.
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Continue after cancel.") }).ConfigureAwait(false);

        Assert.IsTrue(sawRecoveredAbortedToolResult, "Expected NormalizeForReplay to inject the synthetic aborted tool result.");
        Assert.AreEqual(compactionCallsAfterManual, compactionCalls, "Threshold check must evaluate against the normalized provider conversation matching _state.Usage.Window.MessageCount.");
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.AreEqual(430L, persistedState?.Usage?.Window?.CurrentTokens);
    }

    [TestMethod]
    public async Task AgentSession_SendAsync_OverflowCompactsAndRetriesOnce()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider(AgentCompactionSettings.Default with
        {
            Ratio = 0.95,
            KeepLastUserMessage = true,
            AllowSplitTurn = true,
        });
        var summary = CreateSummary("session-overflow");
        var state = CreateState("session-overflow");
        await store.UpsertSessionAsync(summary).ConfigureAwait(false);
        await store.UpsertStateAsync(state).ConfigureAwait(false);

        var attempt = 0;
        var executor = new ScriptedTurnExecutor(
            [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
            (request, _, _) =>
            {
                var payload = Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value;
                StringAssert.Contains(payload, "<conversation>");
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text(
                                """
                                ## Objective
                                Recover from overflow.
                                ## Active User Request
                                Prompt two
                                ## Constraints
                                - Keep the latest user message verbatim.
                                ## Progress
                                ### Done
                                - Earlier work summarized.
                                ### In Progress
                                - Retry after compaction.
                                ### Blocked
                                - Context overflow.
                                ## Decisions
                                - Compact and retry once.
                                ## Next Steps
                                - Retry the request.
                                ## Critical Context
                                - Keep the checkpoint concise.
                                ## Relevant Files
                                - None tracked.
                                """)]),
                    });
            },
            (_, _, _) => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.Text("Initial answer " + new string('a', 80))]),
                }),
            (request, _, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    throw new AgentTurnExecutionException(new AgentTurnFailure("maximum context length exceeded", IsContextOverflow: true));
                }

                Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                StringAssert.Contains(
                    Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value,
                    "codealta-compaction-checkpoint");
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Recovered after overflow.")]),
                        Usage = CreateUsageSnapshot(40, 20),
                    });
            },
            (request, _, _) =>
            {
                attempt++;
                Assert.AreEqual(AgentConversationRole.User, request.Conversation[0].Role);
                StringAssert.Contains(
                    Assert.IsInstanceOfType<AgentMessagePart.Text>(request.Conversation[0].Parts.Single()).Value,
                    "codealta-compaction-checkpoint");
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("Recovered after overflow.")]),
                        Usage = CreateUsageSnapshot(40, 20),
                    });
            });

        await using var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path));

        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Prompt one " + new string('x', 100)) }).ConfigureAwait(false);
        _ = await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("Prompt two " + new string('y', 90)) }).ConfigureAwait(false);

        Assert.AreEqual(2, attempt);
        var persistedState = await store.GetStateAsync(provider.ProtocolFamily, provider.ProviderKey, summary.SessionId).ConfigureAwait(false);
        Assert.IsNotNull(persistedState);
        Assert.AreEqual("overflow", persistedState.LastCompactionTrigger);
    }

    private static string GetExpectedPlatformLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return "Windows";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "macOS";
        }

        if (OperatingSystem.IsLinux())
        {
            return "Linux";
        }

        return System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim();
    }

    private static string GetExpectedDefaultShellLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return AgentBuiltInToolFactory.GetWindowsShellFileNameForCurrentProcess();
        }

        var shell = Environment.GetEnvironmentVariable("SHELL");
        return string.IsNullOrWhiteSpace(shell)
            ? "/bin/sh"
            : shell.Trim();
    }

    // A session reads the instruction files of every folder above its working one. Those above a temporary folder are the
    // files of whoever runs the tests (~/.claude/CLAUDE.md on Windows), which fill a small context: only a test of the
    // instructions reads them.
    private static AgentSessionCreateOptions CreateOptions(ModelProviderRuntimeDescriptor provider, string workingDirectory, bool readsInstructionFiles = false)
    {
        return new AgentSessionCreateOptions
        {
            ProviderKey = provider.ProviderKey,
            Model = "gpt-5.4",
            WorkingDirectory = workingDirectory,
            ProjectInstructionsHandled = !readsInstructionFiles,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };
    }

    [TestMethod]
    public async Task AgentSession_DisposeAsyncDisposesProviderSessionState()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(temp.Path, "machine", "agents")));
        var provider = CreateProvider();
        var summary = CreateSummary("session-dispose");
        var state = CreateState("session-dispose");
        var executor = new CleanupRecordingTurnExecutor();
        var session = new AgentSession(
            ModelProviderIds.OpenAIResponses,
            provider,
            summary,
            state,
            [],
            store,
            executor,
            CreateOptions(provider, temp.Path),
            allowProviderContinuation: true);

        await session.DisposeAsync().ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { "session-dispose" }, executor.DisposedSessionIds);
    }

    private static int FindEventIndex(IReadOnlyList<AgentEvent> events, Func<AgentEvent, bool> predicate)
    {
        for (var i = 0; i < events.Count; i++)
        {
            if (predicate(events[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static ModelProviderRuntimeDescriptor CreateProvider(AgentCompactionSettings? compaction = null)
    {
        return new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = "openai-responses",
            ProviderKey = "openai",
            DisplayName = "OpenAI",
            TransportKind = AgentTransportKind.OpenAIResponses,
            BaseUri = new Uri("https://api.openai.com/v1"),
            Profile = new AgentProviderProfile
            {
                SupportsDeveloperRole = true,
                SupportsStore = true,
                SupportsReasoningEffort = true,
                StreamsUsage = true,
                MaxTokensFieldName = "max_output_tokens",
                ReasoningFieldNames = ["reasoning"],
            },
            Compaction = compaction ?? AgentCompactionSettings.Default,
        };
    }

    private static AgentSessionSummary CreateSummary(string sessionId)
    {
        return new AgentSessionSummary
        {
            SessionId = sessionId,
            ProviderId = ModelProviderIds.OpenAIResponses,
            ProtocolFamily = "openai-responses",
            ProviderKey = "openai",
            ModelId = "gpt-5.4",
            WorkingDirectory = "C:\\repo",
            CreatedAt = DateTimeOffset.Parse("2026-04-06T10:00:00+00:00"),
            UpdatedAt = DateTimeOffset.Parse("2026-04-06T10:00:00+00:00"),
        };
    }

    private static AgentSessionState CreateState(string sessionId)
    {
        return new AgentSessionState
        {
            SessionId = sessionId,
            ProtocolFamily = "openai-responses",
            ProviderKey = "openai",
            UpdatedAt = DateTimeOffset.Parse("2026-04-06T10:00:00+00:00"),
        };
    }

    private static AgentSessionUsage CreateUsageSnapshot(long inputTokens, long outputTokens)
    {
        return new AgentSessionUsage(
            LastOperation: new AgentOperationUsageSnapshot(
                InputTokens: inputTokens,
                OutputTokens: outputTokens),
            Scope: AgentUsageScope.LastOperation,
            Source: AgentUsageSource.RecoveredHistory,
            UpdatedAt: DateTimeOffset.Parse("2026-04-06T10:00:00+00:00"));
    }

    private static AgentSessionUsage CreateProviderUsageSnapshot(long inputTokens, long outputTokens)
        => CreateUsageSnapshot(inputTokens, outputTokens) with
        {
            Source = AgentUsageSource.ProviderUsage,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static AgentModelInfo CreateModelWithContextWindow(long contextWindow)
        => new("gpt-5.4", "GPT-5.4", Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal) { ["contextWindow"] = contextWindow });

    private static AgentSessionUsage CreateWindowUsageSnapshot(long currentTokens, long tokenLimit, long inputTokens, long outputTokens)
    {
        return new AgentSessionUsage(
            Window: new AgentWindowUsageSnapshot(
                CurrentTokens: currentTokens,
                TokenLimit: tokenLimit,
                MessageCount: null,
                Label: "Active context window"),
            LastOperation: new AgentOperationUsageSnapshot(
                Model: "gpt-5.4-2026-03-05",
                InputTokens: inputTokens,
                OutputTokens: outputTokens),
            Scope: AgentUsageScope.CurrentWindow,
            Source: AgentUsageSource.ProviderUsage,
            UpdatedAt: DateTimeOffset.Parse("2026-04-06T10:00:00+00:00"));
    }

    private static string CreateSkillPayload(string skillName, string skillFilePath, string body)
    {
        var skillRootPath = Path.GetDirectoryName(skillFilePath)!;
        var baseDirectoryUri = new Uri(skillRootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
        return
            $"""
            <skill_content name="{skillName}" source="project" source_kind="ProjectAlta" source_id="project-alta:{skillRootPath}" path="{skillFilePath}" root="{skillRootPath}" base_directory="{baseDirectoryUri}">
            # Skill: {skillName}

            {body}

            Base directory: {baseDirectoryUri}
            Relative paths in this skill resolve against this directory.

            <skill_files>
            </skill_files>
            </skill_content>
            """;
    }

    private sealed class CleanupRecordingTurnExecutor : IModelProviderTurnExecutor, IAgentProviderSessionCleanup
    {
        public List<string> DisposedSessionIds { get; } = [];

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
            ModelProviderRuntimeDescriptor provider,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("gpt-5.4", "GPT-5.4")]);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
            => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.Text("Done.")]),
                });

        public ValueTask DisposeProviderSessionAsync(string sessionId)
        {
            DisposedSessionIds.Add(sessionId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SessionUpdateTurnExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog
    {
        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
            ModelProviderRuntimeDescriptor provider,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>([new AgentModelInfo("gpt-5.4", "GPT-5.4")]);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
            => CreateResponseAsync();

        public async Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
            CancellationToken cancellationToken = default)
        {
            await onSessionUpdate(
                    new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.Reconnecting,
                        Message = "Reconnecting to ChatGPT/Codex... 1/5",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            await onSessionUpdate(
                    new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.Warning,
                        Message = "Waiting for the local concurrency guard.",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            await onSessionUpdate(
                    new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.Warning,
                        Message = "Falling back from WebSocket to HTTP transport.",
                        Durable = true,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return await CreateResponseAsync().ConfigureAwait(false);
        }

        private static Task<AgentTurnResponse> CreateResponseAsync()
            => Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.Text("Recovered after reconnect.")]),
                });
    }

    private sealed class DurableUsageTurnExecutor : IModelProviderTurnExecutor
    {
        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
            CancellationToken cancellationToken = default)
        {
            await onSessionUpdate(
                    new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.UsageUpdated,
                        Message = "Token usage updated.",
                        Durable = true,
                        Usage = new AgentSessionUsage(
                            LastOperation: new AgentOperationUsageSnapshot(InputTokens: 400, OutputTokens: 80),
                            Scope: AgentUsageScope.LastOperation,
                            Source: AgentUsageSource.ProviderUsage,
                            UpdatedAt: DateTimeOffset.UtcNow),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Done.")]),
                Usage = new AgentSessionUsage(
                    LastOperation: new AgentOperationUsageSnapshot(Model: "override-model", InputTokens: 600, OutputTokens: 120),
                    Scope: AgentUsageScope.LastOperation,
                    Source: AgentUsageSource.ProviderUsage,
                    UpdatedAt: DateTimeOffset.UtcNow),
            };
        }
    }

    private sealed class ScriptedTurnExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog, IAgentProviderScriptTools
    {
        public Func<string, string?>? ScriptRefusal { get; init; }

        public string? RefuseInScript(string sessionId, string toolName) => ScriptRefusal?.Invoke(toolName);

        private readonly IReadOnlyList<AgentModelInfo> _models;
        private readonly Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>? _summaryHandler;
        private readonly Queue<Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>> _steps;

        public ScriptedTurnExecutor(params Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>[] steps)
            : this(
                [new AgentModelInfo("gpt-5.4", "GPT-5.4")],
                summaryHandler: null,
                steps)
        {
        }

        public ScriptedTurnExecutor(
            IReadOnlyList<AgentModelInfo> models,
            Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>? summaryHandler = null,
            params Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>[] steps)
        {
            _models = models;
            _summaryHandler = summaryHandler;
            _steps = new Queue<Func<AgentTurnRequest, Func<AgentTurnDelta, CancellationToken, ValueTask>, CancellationToken, Task<AgentTurnResponse>>>(steps);
        }

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
            ModelProviderRuntimeDescriptor provider,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_models);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            if (_summaryHandler is not null &&
                (request.SystemMessage?.Contains("CodeAlta compaction summarizer", StringComparison.Ordinal) == true ||
                 request.SystemMessage?.Contains("CodeAlta compaction summary shrinker", StringComparison.Ordinal) == true ||
                 request.SystemMessage?.Contains("CodeAlta oversized-anchor reducer", StringComparison.Ordinal) == true))
            {
                return _summaryHandler(request, onUpdate, cancellationToken);
            }

            if (!_steps.TryDequeue(out var step))
            {
                throw new InvalidOperationException("No scripted turn step remained.");
            }

            return step(request, onUpdate, cancellationToken);
        }
    }

    private sealed class RenameFailureCache : IAgentSessionProjectionCache
    {
        public bool FailRename { get; set; }

        public TaskCompletionSource? SummaryWritten { get; set; }

        public TaskCompletionSource? ReleaseWrite { get; set; }

        public async Task UpsertSessionAsync(AgentSessionCacheProjection projection, CancellationToken cancellationToken = default)
        {
            if (FailRename && projection.Summary.Title == "Renamed task")
            {
                FailRename = false;
                throw new IOException("Synthetic cache failure after the journal write.");
            }
            if (SummaryWritten is { } written && projection.Summary.Summary == "Response summary" && projection.Summary.Title == "Original task")
            {
                written.TrySetResult();
                await ReleaseWrite!.Task.WaitAsync(cancellationToken);
            }
        }

        public Task<AgentSessionCacheProjection?> GetSessionAsync(string sessionId, AgentSessionCacheProjectionContext context, CancellationToken cancellationToken = default)
            => Task.FromResult<AgentSessionCacheProjection?>(null);

        public IAsyncEnumerable<AgentSessionCacheProjection> ListSessionsAsync(AgentSessionCacheProjectionContext context, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RemoveSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentSessionCacheReconciliationResult> ReconcileAsync(AgentSessionCacheProjectionContext context, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class AliasAwareTurnExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog
    {
        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(
            ModelProviderRuntimeDescriptor provider,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
            [
                new AgentModelInfo(
                    "gpt-5.4-2026-03-05",
                    DisplayName: "GPT-5.4",
                    Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["contextWindow"] = 1050000L,
                    }),
            ]);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            if (request.SystemMessage?.Contains("CodeAlta compaction summarizer", StringComparison.Ordinal) == true ||
                request.SystemMessage?.Contains("CodeAlta compaction summary shrinker", StringComparison.Ordinal) == true)
            {
                return Task.FromResult(
                    new AgentTurnResponse
                    {
                        AssistantMessage = new AgentConversationMessage(
                            AgentConversationRole.Assistant,
                            [new AgentMessagePart.Text("## Objective\nSummary")]),
                    });
            }

            var usage = AgentUsageFactory.CreateOperationUsage(
                modelId: "gpt-5.4-2026-03-05",
                modelInfo: request.ModelInfo,
                inputTokens: 1200,
                outputTokens: 50,
                totalTokens: 1250,
                cachedInputTokens: null,
                reasoningTokens: null,
                updatedAt: DateTimeOffset.UtcNow);

            return Task.FromResult(
                new AgentTurnResponse
                {
                    AssistantMessage = new AgentConversationMessage(
                        AgentConversationRole.Assistant,
                        [new AgentMessagePart.Text("Done.")]),
                    Usage = usage,
                });
        }
    }
}
