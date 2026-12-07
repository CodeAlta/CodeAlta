using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Memory;

namespace CodeAlta.Tests;

[TestClass]
public sealed class MemoryBackgroundAndHygieneTests
{
    [TestMethod]
    public void TranscriptExtractor_IncludesOnlyHumanAndAssistantText_RedactsSecrets_AndParsesValidJson()
    {
        var knownSecret = "super-secret-db-password-4422";
        var conversation = new List<AgentConversationMessage>
        {
            new(AgentConversationRole.User, [new AgentMessagePart.Text("We always run migrations before starting the API.")]),
            new(AgentConversationRole.Assistant, [
                new AgentMessagePart.ToolCall("shell_command", "call-1", System.Text.Json.JsonDocument.Parse("{\"command\":\"echo hidden-tool-arg\"}").RootElement),
                new AgentMessagePart.Text("Got it, migrations first."),
            ]),
            new(AgentConversationRole.Tool, [new AgentMessagePart.Text("RAW_TOOL_OUTPUT_NEVER_INCLUDED")]),
            new(AgentConversationRole.User, [new AgentMessagePart.Text($"Also note our token is {knownSecret} and we ship on Thursdays.")]),
            new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Noted: ship on Thursdays.")]),
        };

        var (transcript, newUserTurns, nextWatermark) = MemoryTranscriptExtractor.BuildIncrementalTranscript(
            conversation,
            watermarkMessageIndex: 0,
            minUserTurns: 2,
            knownSecrets: [knownSecret]);

        Assert.IsNotNull(transcript);
        Assert.AreEqual(2, newUserTurns);
        Assert.AreEqual(5, nextWatermark);
        StringAssert.Contains(transcript, "migrations before starting");
        StringAssert.Contains(transcript, "ship on Thursdays");
        StringAssert.Contains(transcript, "[REDACTED]");
        Assert.IsFalse(transcript.Contains(knownSecret, StringComparison.Ordinal), "Known secret must be redacted before leaving machine.");
        Assert.IsFalse(transcript.Contains("hidden-tool-arg", StringComparison.Ordinal), "Tool calls must never appear in extraction transcript.");
        Assert.IsFalse(transcript.Contains("RAW_TOOL_OUTPUT_NEVER_INCLUDED", StringComparison.Ordinal), "Tool outputs must never appear in extraction transcript.");

        // Below watermark returns null (incremental!).
        var (second, _, _) = MemoryTranscriptExtractor.BuildIncrementalTranscript(conversation, watermarkMessageIndex: nextWatermark, minUserTurns: 1);
        Assert.IsNull(second);

        // ParseExtractionResponse filters secrets and validates types.
        var json = """
            ```json
            {
              "memories": [
                { "type": "project", "name": "Thursday releases", "description": "Weekly releases happen Thursdays", "body": "Ship every Thursday after migrations." },
                { "type": "reference", "name": "Leaked", "description": "Bad", "body": "Token ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" },
                { "type": "invalid_type", "name": "BadType", "description": "Bad", "body": "Ignored" }
              ]
            }
            ```
            """;
        var candidates = MemoryTranscriptExtractor.ParseExtractionResponse(json, [knownSecret]);
        Assert.AreEqual(1, candidates.Count);
        Assert.AreEqual("Thursday releases", candidates[0].Name);
        Assert.AreEqual(MemoryType.Project, candidates[0].Type);
    }

    [TestMethod]
    public async Task HygienePlannerAndStore_DetectsMissingPathsAndRelativeDates_AndAppliesAcceptedProposalsReversibly()
    {
        using var temp = TestTempDirectory.Create();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, "src", "alive.cs"), "// exists");

        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var hygiene = new MemoryHygieneStore(store);
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-hyg" };

        var m1 = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Old script note", "Mentions deleted path", "Check `src/deleted.cs` and `src/alive.cs` next Friday.", Id: "proj_old"));
        var m2 = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "Duplicate tip A", "Use Debug build", "Build with -c Debug.", Id: "fb_a"));
        var m3 = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "Duplicate tip B", "Always build Debug", "Never build Release while desktop runs.", Id: "fb_b"));
        Assert.IsTrue(m1.Succeeded && m2.Succeeded && m3.Succeeded);

        var listed = await store.ListAsync(person, MemoryScope.Project);
        var hints = MemoryHygienePlanner.InspectDeterministically(listed.Items, repo);
        Assert.IsTrue(hints.TryGetValue("proj_old", out var oldHints));
        Assert.IsTrue(oldHints.Contains("contains_relative_date_phrase"));
        Assert.IsTrue(oldHints.Contains("missing_path:src/deleted.cs"));
        Assert.IsFalse(oldHints.Contains("missing_path:src/alive.cs"));

        var activeById = listed.Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var proposals = MemoryHygienePlanner.ParseHygieneResponse("""
            {
              "proposals": [
                {
                  "kind": "merge",
                  "target_ids": ["fb_a", "fb_b"],
                  "type": "feedback",
                  "name": "Build with Debug config",
                  "description": "Use -c Debug while Release desktop runs",
                  "body": "Always build with `-c Debug` when Release desktop is running.",
                  "rationale": "Consolidated duplicate build guidance."
                },
                {
                  "kind": "archive_stale",
                  "target_ids": ["proj_old"],
                  "rationale": "Referenced file src/deleted.cs no longer exists."
                },
                {
                  "kind": "archive_stale",
                  "target_ids": ["nonexistent_id"],
                  "rationale": "Hallucinated ID must be discarded."
                }
              ]
            }
            """, MemoryScope.Project, "repo-hyg", activeById);

        Assert.AreEqual(2, proposals.Count, "Hallucinated target_id proposal must be rejected.");
        await hygiene.SaveProposalsAsync(MemoryScope.Project, "repo-hyg", proposals);

        // Agent cannot accept proposals (person-only).
        var agent = person with { IsPerson = false };
        var (agentOk, _) = await hygiene.AcceptProposalAsync(agent, MemoryScope.Project, "repo-hyg", proposals[0].Id);
        Assert.IsFalse(agentOk);

        // Person accepts merge -> new merged memory created & both source IDs moved to .trash/!
        var (mergeOk, mergeErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", proposals[0].Id);
        Assert.IsTrue(mergeOk, mergeErr);
        Assert.IsNull(await store.ReadAsync(person, "fb_a", MemoryScope.Project));
        Assert.IsNull(await store.ReadAsync(person, "fb_b", MemoryScope.Project));

        // Person accepts archive_stale -> proj_old moved to .trash/ (reversible!).
        var (archOk, archErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", proposals[1].Id);
        Assert.IsTrue(archOk, archErr);
        Assert.IsNull(await store.ReadAsync(person, "proj_old", MemoryScope.Project));

        var trashed = await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash);
        Assert.AreEqual(3, trashed.Items.Count);
    }

    [TestMethod]
    public async Task BackgroundService_EnforcesDailyCapQuotaCooldownAndLocalToCloudPrivacyGuard()
    {
        using var temp = TestTempDirectory.Create();
        var globalRoot = Path.Combine(temp.Path, "global");
        var stateRoot = Path.Combine(temp.Path, "state");
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(repo);

        var catalogOptions = new CatalogOptions { GlobalRoot = globalRoot, StateRoot = stateRoot };
        File.WriteAllText(catalogOptions.ConfigPath, """
            [memory]
            enabled = true
            auto_consolidate = true
            max_background_runs_per_day = 1
            allow_cross_provider_background = false

            [providers.local-llama]
            type = "llama-cpp"
            enabled = true

            [providers.cloud-openai]
            type = "openai-responses"
            enabled = true

            [models.tiers]
            quick = ["cloud-openai:gpt-5-mini"]
            """);
        var configStore = new CodeAltaConfigStore(catalogOptions);

        var projectCatalog = new ProjectCatalog(catalogOptions);
        var sessionViewCatalog = new SessionViewCatalog(catalogOptions);
        var hub = new AgentHub(new ModelProviderRegistry());
        var agentSessionCatalog = new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore());
        var templates = new AgentInstructionTemplateProvider(catalogOptions: catalogOptions);

        await using var runtime = new SessionRuntimeService(hub, agentSessionCatalog, projectCatalog, sessionViewCatalog, templates, catalogOptions);

        var readyCloudState = new ModelProviderStateSnapshot
        {
            Descriptor = new ModelProviderDescriptor(new ModelProviderId("cloud-openai"), "Cloud OpenAI"),
            Availability = ModelProviderAvailability.Ready,
        };

        var calls = 0;
        await using var bg = new MemoryBackgroundService(
            runtime,
            isPrimaryInstance: true,
            readProviderStates: _ => Task.FromResult<IReadOnlyList<ModelProviderStateSnapshot>>([readyCloudState]),
            askModel: (_, _, _, _, _, _, _, _) =>
            {
                calls++;
                if (calls == 1) throw new InvalidOperationException("HTTP 429 quota exceeded");
                return Task.FromResult("""{"proposals":[]}""");
            });

        // 1. Cross-provider guard blocks local-llama -> cloud-openai when allow_cross_provider_background is false!
        var settings = configStore.LoadGlobalMemorySettings();
        var (blockedChoice, blockedReason) = await bg.ResolveQuickModelAsync("personal", null, "local-llama", settings, CancellationToken.None);
        Assert.IsNull(blockedChoice);
        StringAssert.Contains(blockedReason, "Blocked cross-provider background call");

        // 2. Seed two active memories and trigger manual consolidation -> first call hits 429 -> enters quota cooldown!
        var person = await runtime.ResolvePersonMemoryPrincipalAsync("personal", repo);
        await runtime.MemoryStore.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Mem 1", "D1", "Body 1", Id: "m1"));
        await runtime.MemoryStore.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Mem 2", "D2", "Body 2", Id: "m2"));

        var quotaRun = await bg.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(quotaRun.Executed);
        Assert.AreEqual("quota_cooldown", quotaRun.Outcome);

        // Second attempt immediately after is skipped due to cooldown (no extra model call!).
        var cooledDown = await bg.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(cooledDown.Executed);
        Assert.AreEqual(1, calls, "Provider in quota cooldown must not be called again.");
    }
}
