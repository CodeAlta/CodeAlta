using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Statistics;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Plugins.Tui;
using XenoAtom.CommandLine;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Extensions.Markdown;
using XenoAtom.Terminal.UI.Styling;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class StatisticsPluginTests
{
    [TestMethod]
    public void FormattingHelpers_UseCurrentTokenAndByteRules()
    {
        Assert.AreEqual(0, StatisticsPlugin.EstimateTokensFromCharacters(0));
        Assert.AreEqual(1, StatisticsPlugin.EstimateTokensFromCharacters(1));
        Assert.AreEqual(2, StatisticsPlugin.EstimateTokensFromCharacters(8));
        Assert.AreEqual(1, StatisticsPlugin.EstimateTokens("abcd"));
        Assert.IsTrue(StatisticsPlugin.EstimateTokens("{\"filePath\":\"/README.md\"}") > StatisticsPlugin.EstimateTokensFromCharacters(25));
        Assert.AreEqual("512 B", StatisticsPlugin.FormatBytes(512));
        Assert.AreEqual("1.5 KB", StatisticsPlugin.FormatBytes(1536));
        Assert.AreEqual("1.0s", StatisticsPlugin.FormatDuration(TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public async Task AltaCommand_Estimate_WritesJsonlEstimate()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(new PluginAltaCommandContext
        {
            Plugin = new PluginDescriptor
            {
                RuntimeKey = "statistics",
                TypeName = typeof(StatisticsPlugin).FullName!,
                AssemblyName = typeof(StatisticsPlugin).Assembly.GetName().Name!,
                DisplayName = "Statistics",
            },
            Services = NoopPluginServices.Create(),
            Scope = PluginScope.Global,
            CorrelationId = "corr-1",
            Stdin = TextReader.Null,
            Stdout = stdout,
            Stderr = stderr,
        }) };

        var exitCode = await app.RunAsync(["statistics", "estimate", "abcd"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });

        Assert.AreEqual(0, exitCode);
        Assert.AreEqual(string.Empty, stderr.ToString());
        using var document = JsonDocument.Parse(stdout.ToString());
        var root = document.RootElement;
        Assert.AreEqual("alta.statistics.estimate", root.GetProperty("type").GetString());
        Assert.AreEqual("statistics", root.GetProperty("pluginRuntimeKey").GetString());
        Assert.AreEqual(4, root.GetProperty("bytes").GetInt64());
        Assert.AreEqual(1, root.GetProperty("estimatedTokens").GetInt64());
    }

    [TestMethod]
    public async Task Projection_EmitsCompletedTurnCardWithEstimatedStatsAndShellBucket()
    {
        var plugin = new StatisticsPlugin(StatisticsTerminalContributions.DecorateProjection);
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: true, includeUsage: false, runId: new AgentRunId("run-1"));

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("statistics:session-1:run-run-1", result[0].EventId);
        Assert.IsNull(result[0].DynamicContent);
        Assert.IsFalse(result[0].Markdown?.Contains("computing", StringComparison.OrdinalIgnoreCase) == true);
        var completed = await WaitForDynamicProjectionAsync(result[0]);
        StringAssert.Contains(completed.Markdown, "**Turn statistics**");
        StringAssert.Contains(completed.Markdown, "estimated heuristic");
        Assert.AreEqual(1, completed.DetailSections.Count);
        StringAssert.Contains(completed.DetailSections[0].Markdown, "shell");
        StringAssert.Contains(completed.DetailSections[0].Markdown, "Assistant | 11 chars");
        var cardVisualFactory = Assert.IsInstanceOfType<PluginTerminalDerivedSessionEvent>(result[0]).VisualFactory;
        Assert.IsNotNull(cardVisualFactory);
        var cardVisual = cardVisualFactory(new PluginSessionEventVisualContext
        {
            EventId = result[0].EventId,
            Markdown = completed.Markdown,
        });
        var card = Assert.IsInstanceOfType<Collapsible>(cardVisual);
        var cardHeader = Assert.IsInstanceOfType<Markup>(card.Header);
        StringAssert.Contains(cardHeader.Text, "[bold]Turn statistics[/]");
        Assert.IsInstanceOfType<WrapHStack>(card.Content);
        var visualFactory = Assert.IsInstanceOfType<PluginTerminalDerivedSessionEventDetailSection>(completed.DetailSections[0]).VisualFactory;
        Assert.IsNotNull(visualFactory);
        var detailVisual = visualFactory(new PluginSessionEventVisualContext
        {
            EventId = result[0].EventId,
            Markdown = completed.DetailSections[0].Markdown,
            DetailHeader = completed.DetailSections[0].Header,
        });
        var detailWrap = Assert.IsInstanceOfType<WrapHStack>(detailVisual);
        Assert.AreEqual(2, detailWrap.Children.Count);
        var firstTable = Assert.IsInstanceOfType<MarkdownControl>(detailWrap.Children[0]);
        Assert.AreEqual(TableStyle.Minimal, firstTable.Options.TableStyle);
    }

    [TestMethod]
    public async Task Projection_PrefersCompletedContentOverDeltasForFinalSize()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: true, includeUsage: false, runId: new AgentRunId("run-2"));

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var completed = await WaitForDynamicProjectionAsync(result.Single());
        StringAssert.Contains(completed.DetailSections.Single().Markdown, "Assistant | 11 chars");
        Assert.IsFalse(completed.DetailSections.Single().Markdown.Contains("22 chars", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Projection_UsesReportedUsageWhenAvailable()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: false, includeUsage: true, runId: new AgentRunId("run-3"));

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var completed = await WaitForDynamicProjectionAsync(result.Single());
        StringAssert.Contains(completed.Markdown, "provider aggregate");
        StringAssert.Contains(completed.Markdown, "1,234 in (provider aggregate) / 567 out (provider aggregate; ≈7 observed generated)");
        StringAssert.Contains(completed.DetailSections.Single().Markdown, "Cached input (provider aggregate)");
    }

    [TestMethod]
    public async Task Projection_AttachesRunlessIdleUpdateToPreviousTurn()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var providerId = new ModelProviderId("provider-1");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: true, includeUsage: false, runId: new AgentRunId("run-idle"))
            .ToList();
        events.Add(new AgentSessionUpdateEvent(
            providerId,
            "session-1",
            startedAt.AddSeconds(8),
            null,
            AgentSessionUpdateKind.Idle,
            "idle"));

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("statistics:session-1:run-run-idle", result[0].EventId);
    }

    [TestMethod]
    public async Task Projection_DoesNotEmitCardBeforeTurnIsIdle()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-task-completed");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new List<AgentEvent>
        {
            new AgentActivityEvent(providerId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "response"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.TaskCompleted, "task completed"),
        };

        var incompleteResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(0, incompleteResult.Count);

        events.Add(new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), null, AgentSessionUpdateKind.Idle, "idle"));
        var completeResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(1, completeResult.Count);
        Assert.AreEqual("statistics:session-1:run-run-task-completed", completeResult[0].EventId);
    }

    [TestMethod]
    public async Task Projection_ReusesReadyCardForUnchangedCompletedTurn()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: true, includeUsage: false, runId: new AgentRunId("run-stable"));

        var firstResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);
        var secondResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreSame(firstResult.Single(), secondResult.Single());
    }

    [TestMethod]
    public async Task Projection_DoesNotReemitCompletedTurnWhileNextTurnIsRunning()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var providerId = new ModelProviderId("provider-1");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: true, includeUsage: false, runId: new AgentRunId("run-complete"))
            .ToList();
        var firstResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        events.Add(new AgentActivityEvent(providerId, "session-1", startedAt.AddSeconds(10), new AgentRunId("run-next"), AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-2", null, "turn", null));
        events.Add(new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(11), new AgentRunId("run-next"), AgentContentKind.User, "user-2", "turn-2", "follow up"));
        events.Add(new AgentContentDeltaEvent(providerId, "session-1", startedAt.AddSeconds(12), new AgentRunId("run-next"), AgentContentKind.Reasoning, "reasoning-2", "turn-2", "thinking"));
        var secondResult = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(1, secondResult.Count);
        Assert.AreSame(firstResult.Single(), secondResult.Single());
    }

    [TestMethod]
    public async Task Projection_AggregatesProviderUsageAcrossTurnOperations()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-provider-aggregate");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(150), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "response"),
            new AgentSessionUpdateEvent(
                ProviderId,
                "session-1",
                startedAt.AddMilliseconds(200),
                runId,
                AgentSessionUpdateKind.UsageUpdated,
                null,
                Usage: new AgentSessionUsage(
                    LastOperation: new AgentOperationUsageSnapshot(
                        InputTokens: 100,
                        OutputTokens: 50,
                        CachedInputTokens: 20,
                        ReasoningTokens: 15,
                        Cost: 2.5,
                        CostUnit: "AI credits"))),
            new AgentSessionUpdateEvent(
                ProviderId,
                "session-1",
                startedAt.AddMilliseconds(300),
                runId,
                AgentSessionUpdateKind.UsageUpdated,
                null,
                Usage: new AgentSessionUsage(
                    LastOperation: new AgentOperationUsageSnapshot(
                        InputTokens: 10,
                        OutputTokens: 30,
                        ReasoningTokens: 5,
                        Cost: 0.5,
                        CostUnit: " ai credits "))),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(1), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var completed = await WaitForDynamicProjectionAsync(result.Single());
        StringAssert.Contains(completed.Markdown, "110 in (provider aggregate) / 80 out (provider aggregate");
        StringAssert.Contains(completed.Markdown, "cost 3 AI credits");
        var detailsMarkdown = completed.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Cost (provider aggregate, AI credits) | 3");
        StringAssert.Contains(detailsMarkdown, "Input total (provider aggregate) | 110");
        StringAssert.Contains(detailsMarkdown, "Fresh input (provider aggregate) | 90");
        StringAssert.Contains(detailsMarkdown, "Cached input (provider aggregate) | 20");
        StringAssert.Contains(detailsMarkdown, "Output total (provider aggregate) | 80");
        StringAssert.Contains(detailsMarkdown, "Non-reasoning output (provider aggregate) | 60");
        StringAssert.Contains(detailsMarkdown, "Reasoning output (provider aggregate) | 20");
        StringAssert.Contains(detailsMarkdown, "Observed generated estimate | 2");
        StringAssert.Contains(detailsMarkdown, "Observed non-reasoning estimate | 2");
        StringAssert.Contains(detailsMarkdown, "Provider minus observed output | +78");
        StringAssert.Contains(detailsMarkdown, "Provider minus observed reasoning | +20");
    }

    [TestMethod]
    public async Task Projection_CountsIdenticalCostOnlyRequestsAndDeduplicatesTheIdleSnapshot()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("copilot");
        var runId = new AgentRunId("run-cost-only");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var operation = new AgentOperationUsageSnapshot(Cost: 1, CostUnit: "AI credits");
        var usage = new AgentSessionUsage(LastOperation: operation);
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.UsageUpdated, null, Usage: usage),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.UsageUpdated, null, Usage: usage),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.Idle, null, Usage: usage),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);
        var completed = await WaitForDynamicProjectionAsync(result.Single());

        StringAssert.Contains(completed.Markdown, "cost 2 AI credits");
        var detailsMarkdown = completed.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Cost (provider aggregate, AI credits) | 2");
    }

    [TestMethod]
    public async Task Projection_DeduplicatesRepeatedWholeTurnCostAndDuration_WhileKeepingRequestTokens()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("claude-code");
        var runId = new AgentRunId("run-claude-cost");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(Model: "claude-opus-5-5", InputTokens: 2, OutputTokens: 669, CacheReadTokens: 14932, CacheWriteTokens: 24624, CachedInputTokens: 14932))),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(Model: "claude-opus-5-5", InputTokens: 3, OutputTokens: 995, CacheReadTokens: 245627, CacheWriteTokens: 1656, CachedInputTokens: 245627, Cost: 6.5957132, DurationMs: 806888.0))),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(Model: "claude-opus-5-5", InputTokens: 3, OutputTokens: 995, CacheReadTokens: 245627, CacheWriteTokens: 1656, CachedInputTokens: 245627, Cost: 6.5957132, DurationMs: 806888.0))),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(4), runId, AgentSessionUpdateKind.Idle, null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);
        var completed = await WaitForDynamicProjectionAsync(result.Single());

        StringAssert.Contains(completed.Markdown, "cost 6.5957132 usd");
        var detailsMarkdown = completed.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 3");
        StringAssert.Contains(detailsMarkdown, "Cost (provider aggregate, usd) | 6.5957132");
        StringAssert.Contains(detailsMarkdown, "Input total (provider aggregate) | 534,130");
    }

    [TestMethod]
    public async Task Projection_DoesNotChargePreviousTurnCostFromCarriedIdleSnapshot()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("copilot");
        var run1 = new AgentRunId("run-1");
        var run2 = new AgentRunId("run-2");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var usage = new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(Cost: 1, CostUnit: "AI credits"));
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, run1, AgentContentKind.User, "user-1", null, "first"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), run1, AgentSessionUpdateKind.UsageUpdated, null, Usage: usage),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(2), run1, AgentContentKind.Assistant, "assistant-1", null, "answer 1"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), run1, AgentSessionUpdateKind.Idle, null, Usage: usage),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(4), run2, AgentContentKind.User, "user-2", null, "second"),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(5), run2, AgentContentKind.Assistant, "assistant-2", null, "answer 2"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(6), run2, AgentSessionUpdateKind.Idle, null, Usage: usage),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);
        Assert.AreEqual(2, result.Count);
        var turn1 = await WaitForDynamicProjectionAsync(result[0]);
        var turn2 = await WaitForDynamicProjectionAsync(result[1]);

        StringAssert.Contains(turn1.Markdown, "cost 1 AI credits");
        Assert.IsFalse(turn2.Markdown.Contains("cost ", StringComparison.Ordinal), "Turn 2 reported no usage and must not inherit turn 1's cost from its idle snapshot.");
    }

    [TestMethod]
    public async Task Projection_NormalizesImplicitAndExplicitUsdAndIgnoresWindowOnlyUsageUpdates()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-usd-units");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            // Window-only live context notification (e.g. Codex CLI): must not count as a provider operation.
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.UsageUpdated, "Context usage updated.",
                Usage: new AgentSessionUsage(Window: new AgentWindowUsageSnapshot(150, 400_000, 1), LastOperation: null)),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(InputTokens: 100, OutputTokens: 50, Cost: 0.25, CostUnit: null))),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(InputTokens: 50, OutputTokens: 25, Cost: 0.75, CostUnit: " USD "))),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(4), runId, AgentSessionUpdateKind.Idle, null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);
        var completed = await WaitForDynamicProjectionAsync(result.Single());

        StringAssert.Contains(completed.Markdown, "cost 1 usd");
        var detailsMarkdown = completed.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Cost (provider aggregate, usd) | 1");
        Assert.IsFalse(detailsMarkdown.Contains("USD", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Projection_CountsARequestOnceWhenLaterUpdatesRepeatItsUsage()
    {
        // What an agent session records for a turn of two requests: the usage of each request when its answer
        // arrives, a predictive update without an operation, a compaction and the idle update. The last two carry
        // the usage of the session, which still holds the request counted before them. A journal that is read back
        // gives each event its own copy of it.
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-repeated-usage");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        static AgentSessionUsage First(long? currentTokens = 7_000) => new(
            Window: new AgentWindowUsageSnapshot(currentTokens, 200_000, 2),
            LastOperation: new AgentOperationUsageSnapshot(Model: "model-1", InputTokens: 6_909, OutputTokens: 13, CachedInputTokens: 0));
        static AgentSessionUsage Second(long? currentTokens = 7_400) => new(
            Window: new AgentWindowUsageSnapshot(currentTokens, 200_000, 4),
            LastOperation: new AgentOperationUsageSnapshot(Model: "model-1", InputTokens: 7_222, OutputTokens: 40, CachedInputTokens: 6_922));
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.UsageUpdated, "Usage updated.", Usage: First()),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.UsageUpdated, "Usage updated.",
                Usage: First(7_100) with { LastOperation = null }),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.CompactionCompleted, "compacted", Usage: First(900)),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(4), runId, AgentContentKind.Assistant, "assistant-1", null, "response"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(4), runId, AgentSessionUpdateKind.UsageUpdated, "Usage updated.", Usage: Second()),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(5), runId, AgentSessionUpdateKind.Idle, null, Usage: Second(7_450)),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var completed = await WaitForDynamicProjectionAsync(result.Single());
        var detailsMarkdown = completed.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Input total (provider aggregate) | 14,131");
        StringAssert.Contains(detailsMarkdown, "Fresh input (provider aggregate) | 7,209");
        StringAssert.Contains(detailsMarkdown, "Cached input (provider aggregate) | 6,922");
        StringAssert.Contains(detailsMarkdown, "Output total (provider aggregate) | 53");
        StringAssert.Contains(completed.Markdown, "14,131 in (provider aggregate) / 53 out (provider aggregate");
    }

    [TestMethod]
    public async Task Projection_CountsTheSummaryRequestOfACompactionWithTheRequestsOfTheTurn()
    {
        // What a session records around a compaction: the request before it, the summary request as an operation
        // of its own, then the end of the compaction and the idle update, which repeat the summary request.
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-compaction-usage");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var request = new AgentSessionUsage(
            Window: new AgentWindowUsageSnapshot(170_500, 272_000, 40),
            LastOperation: new AgentOperationUsageSnapshot(Model: "model-1", InputTokens: 170_000, OutputTokens: 500, CachedInputTokens: 169_000));
        var summary = request with
        {
            LastOperation = new AgentOperationUsageSnapshot(Model: "model-1", InputTokens: 21_000, OutputTokens: 900, CachedInputTokens: 0, Initiator: "compaction"),
        };
        var compacted = summary with { Window = new AgentWindowUsageSnapshot(18_000, 272_000, 6, "Post-compaction window"), Scope = AgentUsageScope.Compaction };
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.UsageUpdated, "Usage updated.", Usage: request),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(2), runId, AgentSessionUpdateKind.CompactionStarted, "started"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.UsageUpdated, "Compaction summary usage updated.", Usage: summary),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(4), runId, AgentSessionUpdateKind.CompactionCompleted, "compacted", Usage: compacted),
            new AgentContentCompletedEvent(providerId, "session-1", startedAt.AddSeconds(5), runId, AgentContentKind.Assistant, "assistant-1", null, "response"),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(6), runId, AgentSessionUpdateKind.Idle, null, Usage: compacted),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var detailsMarkdown = (await WaitForDynamicProjectionAsync(result.Single())).DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Input total (provider aggregate) | 191,000");
        StringAssert.Contains(detailsMarkdown, "Cached input (provider aggregate) | 169,000");
        StringAssert.Contains(detailsMarkdown, "Output total (provider aggregate) | 1,400");
    }

    [TestMethod]
    public async Task Projection_CountsTwoRequestsThatDifferOnlyByOneValue()
    {
        // Only a request equal in every value to the one counted last is the same request.
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var providerId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-near-equal-usage");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        static AgentSessionUpdateEvent Usage(ModelProviderId providerId, AgentRunId runId, DateTimeOffset at, long cacheRead) => new(
            providerId, "session-1", at, runId, AgentSessionUpdateKind.UsageUpdated, null,
            Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(InputTokens: 10, OutputTokens: 5, CacheReadTokens: cacheRead)));
        var events = new AgentEvent[]
        {
            new AgentContentCompletedEvent(providerId, "session-1", startedAt, runId, AgentContentKind.User, "user-1", null, "prompt"),
            Usage(providerId, runId, startedAt.AddSeconds(1), cacheRead: 1_000),
            Usage(providerId, runId, startedAt.AddSeconds(2), cacheRead: 1_100),
            new AgentSessionUpdateEvent(providerId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.Idle, null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var detailsMarkdown = (await WaitForDynamicProjectionAsync(result.Single())).DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Provider operations | 2");
        StringAssert.Contains(detailsMarkdown, "Input total (provider aggregate) | 2,120");
    }

    [TestMethod]
    public async Task Projection_GroupsEventsWithoutRunIdByStableFallbackTurn()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = CreateTurnEvents(startedAt, includeCompletedAssistant: false, includeUsage: false, runId: null);

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("statistics:session-1:session-session-1-turn-1", result[0].EventId);
    }

    [TestMethod]
    public async Task Projection_DoesNotEmitCardForIncompleteTurn()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-open");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", DateTimeOffset.UtcNow, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentDeltaEvent(ProviderId, "session-1", DateTimeOffset.UtcNow.AddSeconds(1), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "still running"), // not a limit
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        Assert.AreEqual(0, result.Count);
    }

    [TestMethod]
    public async Task Projection_CountsModelGeneratedToolInputAsOutputWithoutToolOutput()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-output-accounting");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var details = ParseDetails("{\"command\":\"run\",\"arguments\":\"tool args\"}");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(200), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "hi"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(300), runId, AgentContentKind.Reasoning, "reasoning-1", "turn-1", "abc"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(400), runId, AgentContentKind.ReasoningSummary, "summary-1", "turn-1", "sum"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(500), runId, AgentContentKind.Plan, "plan-1", "turn-1", "plan"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddMilliseconds(600), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "tool-1", "turn-1", "tool", null, details),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(700), runId, AgentContentKind.ToolOutput, "tool-output-1", "tool-1", "tool output is not model output"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddMilliseconds(800), runId, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "tool-1", "turn-1", "tool", "done"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(1), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var card = await WaitForDynamicProjectionAsync(result.Single());
        StringAssert.Contains(card.Markdown, "2 in (estimated heuristic) / ≈8 out (estimated generated)");
        var detailsMarkdown = card.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Tool input (observed model generated) | 14 chars");
        StringAssert.Contains(detailsMarkdown, "Observed generated output | 23 chars");
        StringAssert.Contains(detailsMarkdown, "Tool output | 31 chars");
    }

    [TestMethod]
    public async Task Projection_UsesReasoningSummaryForOutputOnlyWhenFullReasoningIsAbsent()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-reasoning-summary-accounting");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(200), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "ok"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(300), runId, AgentContentKind.Reasoning, "reasoning-1", "turn-1", "full reasoning"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(400), runId, AgentContentKind.ReasoningSummary, "summary-1", "turn-1", "summary duplicate"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(1), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var card = await WaitForDynamicProjectionAsync(result.Single());
        var detailsMarkdown = card.DetailSections.Single().Markdown;
        StringAssert.Contains(detailsMarkdown, "Reasoning | 14 chars");
        StringAssert.Contains(detailsMarkdown, "Reasoning summary | 17 chars");
        StringAssert.Contains(detailsMarkdown, "Observed generated output | 16 chars");
    }

    [TestMethod]
    public async Task Projection_DoesNotInferHeadlineSpeedOrTtftFromCompletedContent()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-speed-unavailable");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddSeconds(2), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "completed assistant text"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddSeconds(4), runId, AgentContentKind.Reasoning, "reasoning-1", "turn-1", "completed reasoning text"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(10), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var card = await WaitForDynamicProjectionAsync(result.Single());
        var detailsMarkdown = card.DetailSections.Single().Markdown;
        Assert.IsFalse(detailsMarkdown.Contains("Assistant speed | n/a", StringComparison.Ordinal), detailsMarkdown);
        Assert.IsFalse(detailsMarkdown.Contains("Reasoning speed | n/a", StringComparison.Ordinal), detailsMarkdown);
        StringAssert.Contains(detailsMarkdown, "Generated output speed | n/a");
        StringAssert.Contains(detailsMarkdown, "TTFT | n/a");
        Assert.IsFalse(card.Markdown.Contains("tok/s", StringComparison.Ordinal));
        StringAssert.Contains(detailsMarkdown, "Assistant speed | ");
        StringAssert.Contains(detailsMarkdown, "Reasoning speed | ");
        StringAssert.Contains(detailsMarkdown, "Generated output speed | ");
    }

    [TestMethod]
    public async Task Projection_IncludesCompactionCountAndDurationInDetails()
    {
        var plugin = new StatisticsPlugin();
        var contribution = plugin.GetSessionEventProjections().Single();
        var ProviderId = new ModelProviderId("provider-1");
        var runId = new AgentRunId("run-compaction");
        var startedAt = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var events = new AgentEvent[]
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "prompt"),
            new AgentSessionUpdateEvent(ProviderId, "session-1", startedAt.AddSeconds(1), runId, AgentSessionUpdateKind.CompactionStarted, "compacting"),
            new AgentSessionUpdateEvent(ProviderId, "session-1", startedAt.AddSeconds(3), runId, AgentSessionUpdateKind.CompactionCompleted, "compacted"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(4), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null),
        };

        var result = await contribution.ProjectAsync(CreateContext(events), CancellationToken.None);

        var card = await WaitForDynamicProjectionAsync(result.Single());
        StringAssert.Contains(card.Markdown, "compactions 1 / 2.0s");
        StringAssert.Contains(card.DetailSections.Single().Markdown, "Compactions | 1 / 2.0s");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GenerationSpeed_UsesOnlyStreamingIntervalsAndPrefersReportedTokens(bool reported)
    {
        var projection = new StatisticsPlugin().GetSessionEventProjections().Single();
        var provider = new ModelProviderId("provider-1");
        var run = new AgentRunId("generation");
        var at = DateTimeOffset.UnixEpoch;
        AgentEvent Delta(int second) => new AgentContentDeltaEvent(provider, "session-1", at.AddSeconds(second), run, AgentContentKind.Reasoning, "r", null, "abcd");
        AgentEvent Tool(int second, AgentActivityPhase phase) => new AgentActivityEvent(provider, "session-1", at.AddSeconds(second), run, AgentActivityKind.ToolCall, phase, "t", null, "tool", null);
        AgentEvent[] events = [
            new AgentContentCompletedEvent(provider, "session-1", at, run, AgentContentKind.User, "u", null, "prompt"),
            Delta(1), Delta(2), Tool(3, AgentActivityPhase.Started), Tool(60, AgentActivityPhase.Completed), Delta(61), Delta(62),
            new AgentSessionUpdateEvent(provider, "session-1", at.AddSeconds(63), run, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: reported ? new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(OutputTokens: 85)) : null),
            new AgentSessionUpdateEvent(provider, "session-1", at.AddSeconds(65), run, AgentSessionUpdateKind.Idle, null),
        ];
        var item = (await projection.ProjectAsync(CreateContext(events), CancellationToken.None)).Single();
        var card = await WaitForDynamicProjectionAsync(item);
        var speed = reported ? "42.5 tok/s" : "≈2 tok/s";
        StringAssert.Contains(card.Markdown, " · " + speed);
        Assert.IsFalse(card.Markdown.Contains("TTFT", StringComparison.Ordinal), "Deltas alone do not identify the provider request start.");
        StringAssert.Contains(card.DetailSections.Single().Markdown, "Generated output speed | " + speed);
        var payload = JsonSerializer.SerializeToElement(item.Payload, JsonSerializerOptions.Web);
        Assert.AreEqual(reported ? 42.5 : 2, payload.GetProperty("generatedOutputTokensPerSecond").GetDouble());
        Assert.AreEqual(!reported, payload.GetProperty("estimatedSpeed").GetBoolean());
    }

    [TestMethod]
    [DataRow(2000, true)]
    [DataRow(10, false)]
    public async Task GenerationSummary_DoesNotChargeToolOnlyRequestsToTheFollowingStream(int durationMs, bool hasRate)
    {
        var projection = new StatisticsPlugin().GetSessionEventProjections().Single();
        var provider = new ModelProviderId("provider-1");
        var run = new AgentRunId("generation-tool-only");
        var at = DateTimeOffset.UnixEpoch;
        AgentEvent Usage(int second, long tokens, AgentGenerationSample? sample = null) =>
            new AgentSessionUpdateEvent(provider, "session-1", at.AddSeconds(second), run, AgentSessionUpdateKind.UsageUpdated, null,
                Usage: new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot(OutputTokens: tokens))) { Generation = sample };
        var requestStart = at.AddSeconds(42);
        var clock = new AgentGenerationClock(requestStart);
        var first = requestStart.AddMilliseconds(250);
        clock.Observe(AgentContentKind.Reasoning, "r", 100, first);
        clock.Observe(AgentContentKind.Reasoning, "r", 300, first.AddMilliseconds(durationMs));
        AgentEvent[] events = [
            new AgentContentCompletedEvent(provider, "session-1", at, run, AgentContentKind.User, "u", null, "prompt"),
            Usage(1, 300),
            new AgentActivityEvent(provider, "session-1", at.AddSeconds(2), run, AgentActivityKind.ToolCall, AgentActivityPhase.Started, "t", null, "tool", null),
            new AgentActivityEvent(provider, "session-1", requestStart, run, AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "t", null, "tool", null),
            Usage(45, 100, clock.Sample),
            new AgentSessionUpdateEvent(provider, "session-1", at.AddSeconds(46), run, AgentSessionUpdateKind.Idle, null),
        ];

        var item = (await projection.ProjectAsync(CreateContext(events), CancellationToken.None)).Single();
        var card = await WaitForDynamicProjectionAsync(item);
        var payload = JsonSerializer.SerializeToElement(item.Payload, JsonSerializerOptions.Web);
        StringAssert.Contains(card.Markdown, "TTFT 250 ms");
        Assert.AreEqual(400L, payload.GetProperty("reportedOutputTokens").GetInt64());
        Assert.IsFalse(payload.GetProperty("estimatedSpeed").GetBoolean());
        if (hasRate)
        {
            StringAssert.Contains(card.Markdown, " · 50 tok/s");
            Assert.AreEqual(50d, payload.GetProperty("generatedOutputTokensPerSecond").GetDouble());
        }
        else
        {
            Assert.IsFalse(card.Markdown.Contains("tok/s", StringComparison.Ordinal));
            Assert.AreEqual(JsonValueKind.Null, payload.GetProperty("generatedOutputTokensPerSecond").ValueKind);
        }
    }

    private static PluginSessionEventProjectionContext CreateContext(IReadOnlyList<AgentEvent> events)
        => new()
        {
            Handle = PluginContributionHandle.Create("builtin:statistics", typeof(StatisticsPlugin).FullName!, PluginPoint.SessionEventProjection, "statistics", 0, 1),
            SessionId = "session-1",
            ProjectId = "project-1",
            ProjectPath = "C:/project",
            ProviderId = "provider-1",
            Model = "model-1",
            RuntimeSessionId = events.LastOrDefault()?.SessionId,
            RunId = events.LastOrDefault(static item => item.RunId is not null)?.RunId?.Value,
            Events = events,
            IsCompleteBatch = true,
        };

    private static async Task<(string Markdown, IReadOnlyList<PluginDerivedSessionEventDetailSection> DetailSections)> WaitForDynamicProjectionAsync(PluginDerivedSessionEvent derivedEvent)
    {
        if (derivedEvent.DynamicContent is not { } dynamicContent)
        {
            return (derivedEvent.Markdown ?? string.Empty, derivedEvent.DetailSections);
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!dynamicContent.Markdown.Contains("computing", StringComparison.OrdinalIgnoreCase))
            {
                return (dynamicContent.Markdown, dynamicContent.DetailSections);
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? _, EventArgs __) => completion.TrySetResult();

            dynamicContent.Changed += OnChanged;
            try
            {
                if (!dynamicContent.Markdown.Contains("computing", StringComparison.OrdinalIgnoreCase))
                {
                    return (dynamicContent.Markdown, dynamicContent.DetailSections);
                }

                await completion.Task.WithinAsync(TestTime.Seconds(2));
            }
            finally
            {
                dynamicContent.Changed -= OnChanged;
            }
        }

        Assert.Fail("Timed out waiting for dynamic statistics projection.");
        return (string.Empty, []);
    }

    private static JsonElement ParseDetails(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static IReadOnlyList<AgentEvent> CreateTurnEvents(DateTimeOffset startedAt, bool includeCompletedAssistant, bool includeUsage, AgentRunId? runId)
    {
        var ProviderId = new ModelProviderId("provider-1");
        var events = new List<AgentEvent>
        {
            new AgentActivityEvent(ProviderId, "session-1", startedAt, runId, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-1", null, "turn", null),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddMilliseconds(100), runId, AgentContentKind.User, "user-1", "turn-1", "please help"),
            new AgentContentDeltaEvent(ProviderId, "session-1", startedAt.AddSeconds(1), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "hello "),
            new AgentContentDeltaEvent(ProviderId, "session-1", startedAt.AddSeconds(2), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "world"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(3), runId, AgentActivityKind.CommandExecution, AgentActivityPhase.Started, "tool-1", "turn-1", "shell_command", "pwsh"),
            new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddSeconds(4), runId, AgentContentKind.CommandOutput, "tool-output-1", "tool-1", "file contents"),
            new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(5), runId, AgentActivityKind.CommandExecution, AgentActivityPhase.Completed, "tool-1", "turn-1", "shell_command", "ok"),
        };

        if (includeCompletedAssistant)
        {
            events.Add(new AgentContentCompletedEvent(ProviderId, "session-1", startedAt.AddSeconds(6), runId, AgentContentKind.Assistant, "assistant-1", "turn-1", "hello world"));
        }

        if (includeUsage)
        {
            events.Add(new AgentSessionUpdateEvent(
                ProviderId,
                "session-1",
                startedAt.AddSeconds(6),
                runId,
                AgentSessionUpdateKind.UsageUpdated,
                null,
                Usage: new AgentSessionUsage(
                    LastOperation: new AgentOperationUsageSnapshot(
                        Model: "model-1",
                        InputTokens: 1234,
                        OutputTokens: 567,
                        CachedInputTokens: 100,
                        CacheReadTokens: 100,
                        CacheWriteTokens: 20,
                        ReasoningTokens: 89))));
        }

        events.Add(new AgentActivityEvent(ProviderId, "session-1", startedAt.AddSeconds(7), runId, AgentActivityKind.Turn, AgentActivityPhase.Completed, "turn-1", null, "turn", null));
        return events;
    }
}
