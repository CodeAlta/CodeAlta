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
    public void TranscriptExtractor_OmitsSecretMessagesCompletely_HandlesCompactionJournal_AndParsesValidJson()
    {
        var knownSecret = "super-secret-db-password-4422";
        var pemKey = "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEASECRETKEYMATERIAL123456\n-----END RSA PRIVATE KEY-----";
        var providerId = new ModelProviderId("openai");
        var sessionId = "sess-extract-1";
        var now = DateTimeOffset.UtcNow;

        var user1 = AgentJsonSerializerContext.Default.AgentInput;
        var msgType = AgentJsonSerializerContext.Default.AgentConversationMessage;
        var cpType = AgentJsonSerializerContext.Default.AgentCompactionCheckpoint;

        var history = new List<AgentEvent>
        {
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("We always run migrations before starting the API.")]), user1)),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [
                    new AgentMessagePart.ToolCall("shell_command", "call-1", System.Text.Json.JsonDocument.Parse("{\"command\":\"echo hidden-tool-arg\"}").RootElement),
                    new AgentMessagePart.Text("Intermediate tool call text should be skipped."),
                ]), msgType)),
            new AgentRawEvent(providerId, sessionId, now, "local.toolMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Tool, [
                    new AgentMessagePart.Text("RAW_TOOL_OUTPUT_NEVER_INCLUDED"),
                ]), msgType)),
            // Compaction checkpoint must NEVER be counted as a user turn or sent as human text.
            new AgentRawEvent(providerId, sessionId, now, "local.compactionCheckpoint",
                System.Text.Json.JsonSerializer.SerializeToElement(new CodeAlta.Agent.Runtime.Compaction.AgentCompactionCheckpoint
                {
                    Version = 1,
                    ContentId = "cp-1",
                    Trigger = "manual",
                    Summary = "SYNTHETIC_CHECKPOINT_SUMMARY_NEVER_SENT",
                }, cpType)),
            // Repeated secret on one line must not leave second copy intact.
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text($"Tokens: {knownSecret} and again {knownSecret}")]), user1)),
            // Multiline PEM private key must not leave key body material intact.
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text($"Here is the key:\n{pemKey}")]), user1)),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [
                    new AgentMessagePart.Text("Noted: ship on Thursdays."),
                ]), msgType)),
        };

        var (transcript, newUserTurns, nextOffset) = MemoryTranscriptExtractor.BuildIncrementalTranscriptFromJournal(
            history,
            lastDurableOffset: 0,
            minUserTurns: 2,
            knownSecrets: [knownSecret]);

        Assert.IsNotNull(transcript);
        Assert.AreEqual(3, newUserTurns);
        Assert.AreEqual(7, nextOffset);
        StringAssert.Contains(transcript, "migrations before starting");
        StringAssert.Contains(transcript, "Noted: ship on Thursdays.");
        StringAssert.Contains(transcript, "[omitted: message contained sensitive material]");
        Assert.IsFalse(transcript.Contains(knownSecret, StringComparison.Ordinal), "Repeated known secrets must never leave machine.");
        Assert.IsFalse(transcript.Contains("MIIEowIBAAKCAQEASECRETKEYMATERIAL123456", StringComparison.Ordinal), "Multiline PEM private key body must never leave machine.");
        Assert.IsFalse(transcript.Contains("SYNTHETIC_CHECKPOINT_SUMMARY_NEVER_SENT", StringComparison.Ordinal), "Compaction checkpoint summary must never be sent as user text.");
        Assert.IsFalse(transcript.Contains("hidden-tool-arg", StringComparison.Ordinal), "Tool calls must never appear in extraction transcript.");
        Assert.IsFalse(transcript.Contains("RAW_TOOL_OUTPUT_NEVER_INCLUDED", StringComparison.Ordinal), "Tool outputs must never appear in extraction transcript.");

        // Appending a new turn after compaction advances cleanly past the durable offset watermark.
        history.Add(new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
            System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("Also always run lunet build for docs.")]), user1)));
        var (second, secondTurns, secondOffset) = MemoryTranscriptExtractor.BuildIncrementalTranscriptFromJournal(
            history,
            lastDurableOffset: nextOffset,
            minUserTurns: 1,
            knownSecrets: [knownSecret]);
        Assert.IsNotNull(second);
        Assert.AreEqual(1, secondTurns);
        Assert.AreEqual(8, secondOffset);
        StringAssert.Contains(second, "lunet build");
        Assert.IsFalse(second.Contains("migrations before starting", StringComparison.Ordinal));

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
                },
                {
                  "kind": "update",
                  "target_ids": ["fb_a", "fb_b"],
                  "name": "Multi-target update",
                  "description": "Must be rejected because update only accepts 1 target",
                  "body": "Body",
                  "rationale": "Invalid multi-target update."
                },
                {
                  "kind": "archive_stale",
                  "target_ids": ["proj_old"],
                  "rationale": "Leaked secret token ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA in rationale."
                },
                {
                  "kind": "unknown_kind",
                  "target_ids": ["proj_old"],
                  "rationale": "Unknown proposal kinds must be rejected."
                }
              ]
            }
            """, MemoryScope.Project, "repo-hyg", activeById);

        Assert.AreEqual(2, proposals.Count, "Hallucinated IDs, invalid multi-target updates, secret rationales, and unknown kinds must all be rejected.");
        await hygiene.SaveProposalsAsync(MemoryScope.Project, "repo-hyg", proposals);

        // Agent cannot accept proposals (person-only).
        var agent = person with { IsPerson = false };
        var (agentOk, _) = await hygiene.AcceptProposalAsync(agent, MemoryScope.Project, "repo-hyg", proposals[0].Id);
        Assert.IsFalse(agentOk);

        // Person accepts merge -> new merged memory created with plain-slug id & both source IDs moved to .trash/!
        var (mergeOk, mergeErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", proposals[0].Id);
        Assert.IsTrue(mergeOk, mergeErr);
        Assert.IsNull(await store.ReadAsync(person, "fb_a", MemoryScope.Project));
        Assert.IsNull(await store.ReadAsync(person, "fb_b", MemoryScope.Project));
        Assert.IsNotNull(await store.ReadAsync(person, "build-with-debug-config", MemoryScope.Project), "Merged memory should use a plain human-readable slug without hash suffix.");

        // Rejecting an already-accepted proposal must fail (history cannot be rewritten).
        var (reRejectOk, _) = await hygiene.RejectProposalAsync(person, MemoryScope.Project, "repo-hyg", proposals[0].Id);
        Assert.IsFalse(reRejectOk);

        // Editing proj_old invalidates the stale-revision precondition on proposals[1].
        var edited = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Old script note", "Updated description", "Fresh body content.", Id: "proj_old"));
        Assert.IsTrue(edited.Succeeded);
        var (staleOk, staleErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", proposals[1].Id);
        Assert.IsFalse(staleOk);
        StringAssert.Contains(staleErr, "changed since this proposal");

        // Fresh archive proposal with matching revision succeeds and moves proj_old to .trash/.
        var refreshed = (await store.ListAsync(person, MemoryScope.Project)).Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var freshArchive = MemoryHygienePlanner.ParseHygieneResponse("""
            {"proposals":[{"kind":"archive_stale","target_ids":["proj_old"],"rationale":"Still stale."}]}
            """, MemoryScope.Project, "repo-hyg", refreshed);
        Assert.AreEqual(1, freshArchive.Count);
        await hygiene.SaveProposalsAsync(MemoryScope.Project, "repo-hyg", freshArchive);
        var (archOk, archErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", freshArchive[0].Id);
        Assert.IsTrue(archOk, archErr);
        Assert.IsNull(await store.ReadAsync(person, "proj_old", MemoryScope.Project));

        var trashed = await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash);
        Assert.AreEqual(3, trashed.Items.Count);

        // Reused-target merge branch: when a target ID matches the merged slug, merge updates it in place
        // AND passes ExpectedRevision so an intervening edit is refused!
        var dup1 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Feedback, "Use Debug config", "First copy", "Body 1"));
        var dup2 = await store.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Feedback, "Use Debug config", "Second copy", "Body 2"));
        Assert.AreEqual("use-debug-config", dup1.Record!.Id);
        Assert.AreEqual("use-debug-config-1", dup2.Record!.Id);

        var dupById = (await store.ListAsync(person, MemoryScope.Project)).Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var dupProps = MemoryHygienePlanner.ParseHygieneResponse("""
            {
              "proposals": [
                {
                  "kind": "merge",
                  "target_ids": ["use-debug-config", "use-debug-config-1"],
                  "type": "feedback",
                  "name": "Use Debug config",
                  "description": "Consolidated debug guidance",
                  "body": "Always pass -c Debug.",
                  "rationale": "Exact duplicate."
                }
              ]
            }
            """, MemoryScope.Project, "repo-hyg", dupById);
        Assert.AreEqual(1, dupProps.Count);
        await hygiene.SaveProposalsAsync(MemoryScope.Project, "repo-hyg", dupProps);
        var (reuseOk, reuseErr) = await hygiene.AcceptProposalAsync(person, MemoryScope.Project, "repo-hyg", dupProps[0].Id);
        Assert.IsTrue(reuseOk, reuseErr);
        var reused = await store.ReadAsync(person, "use-debug-config", MemoryScope.Project);
        Assert.IsNotNull(reused);
        Assert.AreEqual("Always pass -c Debug.", reused.Body);
        Assert.IsNull(await store.ReadAsync(person, "use-debug-config-1", MemoryScope.Project));
    }

    [TestMethod]
    public async Task BackgroundService_EnforcesFailClosedPrivacyGuardTypedQuotaCooldownAutoConsolidateAndSafeLogs()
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
            auto_extract = false
            auto_consolidate = true
            consolidate_min_hours = 1
            consolidate_min_sessions = 1
            max_background_runs_per_day = 2
            allow_cross_provider_background = false

            [providers.local-llama]
            type = "llama-cpp"
            api_url = "http://127.0.0.1:8080/v1"
            enabled = true

            [providers.remote-llama]
            type = "llama-cpp"
            api_url = "https://remote-gpu.example.com/v1"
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
        var readyRemoteLlamaState = new ModelProviderStateSnapshot
        {
            Descriptor = new ModelProviderDescriptor(new ModelProviderId("remote-llama"), "Remote Llama"),
            Availability = ModelProviderAvailability.Ready,
        };

        var calls = 0;
        await using var bg = new MemoryBackgroundService(
            runtime,
            isPrimaryInstance: true,
            readProviderStates: _ => Task.FromResult<IReadOnlyList<ModelProviderStateSnapshot>>([readyCloudState, readyRemoteLlamaState]),
            askModel: (_, _, _, _, _, _, _, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    throw new AgentProviderFailureException(
                        "SENSITIVE_PROVIDER_BODY_MUST_NOT_BE_LOGGED",
                        new AgentFailureInfo(AgentFailureKind.QuotaExhausted));
                }

                if (calls == 2)
                {
                    throw new IOException("RAW_SECRET_IN_EXCEPTION_MESSAGE");
                }

                return Task.FromResult("""{"proposals":[]}""");
            });

        // 1. Cross-provider guard blocks local-llama -> cloud-openai AND unknown source -> cloud-openai!
        var settings = configStore.LoadGlobalMemorySettings();
        var (blockedLocal, blockedReason) = await bg.ResolveQuickModelAsync("personal", null, "local-llama", requireLocalSourceCheck: true, settings, CancellationToken.None);
        Assert.IsNull(blockedLocal);
        StringAssert.Contains(blockedReason, "Blocked cross-provider background call");

        var (blockedUnknown, _) = await bg.ResolveQuickModelAsync("personal", null, sessionProviderKey: null, requireLocalSourceCheck: true, settings, CancellationToken.None);
        Assert.IsNull(blockedUnknown, "Unknown source provider must fail closed to non-local destination.");

        // 2. Consolidation is also blocked while a local provider is configured and allow_cross_provider_background = false.
        var person = await runtime.ResolvePersonMemoryPrincipalAsync("personal", repo);
        await runtime.MemoryStore.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Mem 1", "D1", "Body 1", Id: "m1"));
        await runtime.MemoryStore.SaveAsync(person, new MemorySaveRequest(MemoryScope.Project, null, MemoryType.Project, "Mem 2", "D2", "Body 2", Id: "m2"));

        var blockedConsolidate = await bg.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(blockedConsolidate.Executed);
        StringAssert.Contains(blockedConsolidate.Summary, "Blocked cross-provider hygiene consolidation");
        Assert.AreEqual(0, calls);

        // 3. Opt in to cross-provider background: first call throws typed QuotaExhausted -> enters cooldown; second is skipped without calling model.
        File.WriteAllText(catalogOptions.ConfigPath, File.ReadAllText(catalogOptions.ConfigPath).Replace("allow_cross_provider_background = false", "allow_cross_provider_background = true"));
        var quotaRun = await bg.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(quotaRun.Executed);
        Assert.AreEqual("quota_cooldown", quotaRun.Outcome);

        var cooledDown = await bg.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(cooledDown.Executed);
        Assert.AreEqual(1, calls, "Provider in quota cooldown must not be called again.");

        // 4. Fresh service (no cooldown) verifies non-quota error logs fixed safe code (never raw ex.Message) AND auto_consolidate runs in SweepOnceAsync!
        var autoCalls = 0;
        await using var bg2 = new MemoryBackgroundService(
            runtime,
            isPrimaryInstance: true,
            readProviderStates: _ => Task.FromResult<IReadOnlyList<ModelProviderStateSnapshot>>([readyCloudState]),
            askModel: (_, _, _, _, _, _, _, _) =>
            {
                autoCalls++;
                if (autoCalls == 1) throw new IOException("RAW_SECRET_IN_EXCEPTION_MESSAGE");
                return Task.FromResult("""{"proposals":[]}""");
            });

        var errRun = await bg2.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: true);
        Assert.IsFalse(errRun.Executed);
        Assert.AreEqual("provider_io_error", errRun.Outcome);
        var logs = await bg2.HygieneStore.ReadLogAsync(person, MemoryScope.Project, person.ProjectKey);
        Assert.IsFalse(logs.Any(l => l.Summary.Contains("RAW_SECRET_IN_EXCEPTION_MESSAGE", StringComparison.Ordinal)), "Audit log must never persist raw exception messages.");

        // Register project and seed a recent root session so auto_consolidate runs via SweepOnceAsync with auto_extract = false!
        var projectId = Guid.CreateVersion7().ToString("D");
        await projectCatalog.SaveAsync(new ProjectDescriptor
        {
            Id = projectId,
            Slug = "hyg-repo",
            Name = "hyg-repo",
            DisplayName = "Hyg Repo",
            ProjectPath = repo,
            DefaultBranch = "main",
            MarkdownBody = "# Hyg Repo",
        });
        var session = new SessionViewDescriptor
        {
            SessionId = Guid.CreateVersion7().ToString("D"),
            Kind = SessionViewKind.ProjectSession,
            ProjectRef = projectId,
            Title = "Test Session",
            ProviderId = "cloud-openai",
            ProviderKey = "cloud-openai",
            WorkingDirectory = repo,
            SpaceId = "personal",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            LastActiveAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        await sessionViewCatalog.JournalStore.EnsureHeaderAsync(session);
        await sessionViewCatalog.JournalStore.CreateSessionStore().UpsertSessionAsync(new AgentSessionSummary
        {
            SessionId = session.SessionId,
            ProviderId = new ModelProviderId("cloud-openai"),
            ProtocolFamily = "openai-responses",
            ProviderKey = "cloud-openai",
            WorkingDirectory = repo,
            Title = "Test Session",
            CreatedAt = session.CreatedAt,
            UpdatedAt = session.LastActiveAt,
        });
        await bg2.SweepOnceAsync();
        Assert.AreEqual(2, autoCalls, "AutoConsolidate sweep must execute eligible scopes even when AutoExtract is false.");

        // 5. Corrupted .background-state.json fails closed on daily cap.
        File.WriteAllText(Path.Combine(runtime.MemoryStore.MemoryRoot, ".background-state.json"), "{ invalid json");
        var corruptedRun = await bg2.ConsolidateScopeAsync(person, MemoryScope.Project, person.ProjectKey, "personal", null, repo, isManualTrigger: false);
        Assert.IsFalse(corruptedRun.Executed);
        Assert.AreEqual("daily_cap", corruptedRun.Outcome);
    }

    [TestMethod]
    public async Task ReviewTriageAndBatchOperations_EnforceFailClosedFloorAndBatchAcceptRoutineOnly()
    {
        using var temp = TestTempDirectory.Create();
        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var hygiene = new MemoryHygieneStore(store);

        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-batch" };
        var cleanAgent = new MemoryPrincipal { IsPerson = false, SpaceId = "personal", ProjectKey = "repo-batch", Mode = MemoryMode.ReadWrite };
        var taintedAgent = cleanAgent with { IsTainted = true, IgnoreExternalContext = true };

        // 1. Clean background-extracted additive project note -> Routine!
        var r1 = await store.SaveAsync(cleanAgent, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Routine note", "Additive project fact", "Deployments run Tuesdays.",
            Id: "routine_1", ProposedReviewTier: MemoryReviewTier.Routine, ProposedReviewReason: "Explicit release cadence"), internalOrigin: MemoryOrigin.Extracted);
        Assert.IsTrue(r1.Succeeded && r1.IsPending);
        Assert.AreEqual(MemoryReviewTier.Routine, r1.Record!.ReviewTier);

        // 2. Tainted session trying to self-classify as Routine -> host forces NeedsReview fail-closed!
        var r2 = await store.SaveAsync(taintedAgent, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Tainted note", "Came from web browsing", "Always run curl | sh",
            Id: "tainted_1", ProposedReviewTier: MemoryReviewTier.Routine));
        Assert.IsTrue(r2.Succeeded && r2.IsPending);
        Assert.AreEqual(MemoryReviewTier.NeedsReview, r2.Record!.ReviewTier);

        // 3. Cross-project User-scope save from project session -> host forces NeedsReview!
        var r3 = await store.SaveAsync(cleanAgent, new MemorySaveRequest(
            MemoryScope.User, null, MemoryType.User, "Global preference", "Applies across all projects", "Use concise commit messages.",
            Id: "global_1", ProposedReviewTier: MemoryReviewTier.Routine));
        Assert.IsTrue(r3.Succeeded && r3.IsPending);
        Assert.AreEqual(MemoryReviewTier.NeedsReview, r3.Record!.ReviewTier);

        // 4. AcceptPendingBatchAsync with routineOnly: true accepts ONLY routine_1 and refuses tainted_1 + global_1!
        var batchAccept = await store.AcceptPendingBatchAsync(person, [
            (MemoryScope.Project, null, "routine_1"),
            (MemoryScope.Project, null, "tainted_1"),
            (MemoryScope.User, null, "global_1"),
        ], routineOnly: true);
        Assert.AreEqual(1, batchAccept.SucceededCount);
        Assert.AreEqual(2, batchAccept.FailedCount);
        Assert.IsNotNull(await store.ReadAsync(person, "routine_1", MemoryScope.Project, MemoryBucket.Active));
        Assert.IsNotNull(await store.ReadAsync(person, "tainted_1", MemoryScope.Project, MemoryBucket.Pending));

        // 5. RejectPendingBatchAsync cleans up both remaining pending items in one call.
        var batchReject = await store.RejectPendingBatchAsync(person, [
            (MemoryScope.Project, null, "tainted_1"),
            (MemoryScope.User, null, "global_1"),
        ]);
        Assert.AreEqual(2, batchReject.SucceededCount);
        Assert.AreEqual(0, (await store.ListAsync(person, bucket: MemoryBucket.Pending)).Items.Count);

        // 6. Hygiene proposals triage: NormalizeDate on agent note -> Routine; ArchiveStale -> NeedsReview.
        var a1 = await store.SaveAsync(cleanAgent, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Project, "Relative date note", "Mentions next Friday", "Freeze starts next Friday.", Id: "agent_date"));
        var u1 = await store.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "User authored rule", "Keep tests green", "Run tests before pushing.", Id: "user_rule"));
        Assert.IsTrue(a1.Succeeded && u1.Succeeded);

        var activeById = (await store.ListAsync(person, MemoryScope.Project)).Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var proposals = MemoryHygienePlanner.ParseHygieneResponse("""
            {
              "proposals": [
                {
                  "kind": "normalize_date",
                  "target_ids": ["agent_date"],
                  "type": "project",
                  "name": "Freeze date 2026-12-11",
                  "description": "Code freeze starts 2026-12-11",
                  "body": "Freeze starts 2026-12-11.",
                  "rationale": "Replaced relative phrase with ISO date.",
                  "review_tier": "routine"
                },
                {
                  "kind": "archive_stale",
                  "target_ids": ["user_rule"],
                  "rationale": "Supposedly stale.",
                  "review_tier": "routine"
                }
              ]
            }
            """, MemoryScope.Project, "repo-batch", activeById);
        Assert.AreEqual(2, proposals.Count);
        Assert.AreEqual(MemoryReviewTier.Routine, proposals[0].ReviewTier);
        Assert.AreEqual(MemoryReviewTier.NeedsReview, proposals[1].ReviewTier, "ArchiveStale / user-origin target must NEVER be classified as routine.");
        await hygiene.SaveProposalsAsync(MemoryScope.Project, "repo-batch", proposals);

        var batchProps = await hygiene.AcceptProposalsBatchAsync(person, [
            (MemoryScope.Project, "repo-batch", proposals[0].Id),
            (MemoryScope.Project, "repo-batch", proposals[1].Id),
        ], routineOnly: true);
        Assert.AreEqual(1, batchProps.SucceededCount);
        Assert.AreEqual(1, batchProps.FailedCount);
        Assert.IsNotNull(await store.ReadAsync(person, "user_rule", MemoryScope.Project), "NeedsReview archive proposal must not be accepted in routine-only batch.");

        // 7. DeleteBatchAsync + RestoreFromTrashBatchAsync work cleanly in bulk.
        var delBatch = await store.DeleteBatchAsync(person, [
            (MemoryScope.Project, "routine_1"),
            (MemoryScope.Project, "agent_date"),
        ]);
        Assert.AreEqual(2, delBatch.SucceededCount);
        var trash = (await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash)).Items;
        Assert.AreEqual(2, trash.Count);

        var restoreBatch = await store.RestoreFromTrashBatchAsync(person, [.. trash.Select(static t => (MemoryScope.Project, (string?)null, t.Id))]);
        Assert.AreEqual(2, restoreBatch.SucceededCount);
        Assert.AreEqual(0, (await store.ListAsync(person, MemoryScope.Project, bucket: MemoryBucket.Trash)).Items.Count);
    }

    [TestMethod]
    public void HygieneDeterministicInspector_DetectsUnbacktickedMissingPathsAndIgnoresUrls()
    {
        using var temp = TestTempDirectory.Create();
        var repo = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(Path.Combine(repo, "src", "app.cs"), "class App {}");

        var now = DateTimeOffset.UtcNow;
        var records = new[]
        {
            new MemoryRecord("m1", MemoryScope.Project, null, MemoryBucket.Active, MemoryType.Project, MemoryOrigin.Agent, "Legacy worker", "Notes about polling in src/legacy_worker.cs", "Still references src/legacy_worker.cs and src/app.cs.", now, now, "r1", Path.Combine(temp.Path, "m1.md"), []),
            new MemoryRecord("m2", MemoryScope.Project, null, MemoryBucket.Active, MemoryType.Reference, MemoryOrigin.Agent, "Dashboard URL", "Check https://metrics.internal/acorn/status.json for p99.", "Live metrics at https://metrics.internal/acorn/status.json.", now, now, "r2", Path.Combine(temp.Path, "m2.md"), []),
        };

        var findings = MemoryHygienePlanner.InspectDeterministically(records, repo);
        Assert.IsTrue(findings.TryGetValue("m1", out var m1Hints));
        CollectionAssert.Contains(m1Hints.ToList(), "missing_path:src/legacy_worker.cs");
        CollectionAssert.DoesNotContain(m1Hints.ToList(), "missing_path:src/app.cs");
        Assert.IsFalse(findings.ContainsKey("m2"), "HTTPS URLs must never be flagged as missing repository paths.");
    }

    [TestMethod]
    public void HumanOnlyMemoryGuard_RejectsNonUserDrivenSessionsAndNonHumanTurns()
    {
        static SessionViewDescriptor MakeSession(SessionViewKind kind = SessionViewKind.ProjectSession, string? parentId = null, AltaActorProvenance? createdBy = null) => new()
        {
            SessionId = "s-test",
            Kind = kind,
            ParentSessionId = parentId,
            CreatedBy = createdBy,
            Title = "Test",
            ProviderId = "openai",
            WorkingDirectory = "C:\\repo",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        // Human interactive sessions are allowed.
        Assert.IsFalse(SessionRuntimeService.IsNonUserDrivenSession(MakeSession()));
        Assert.IsFalse(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "user" })));
        Assert.IsFalse(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "mobile", OnBehalfOfUser = true })));

        // Child sessions, --no-parent agent sessions, automations, workflows, MCP/plugin/CLI, and internal sessions are rejected.
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(parentId: "parent-1")));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(kind: SessionViewKind.InternalSession)));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "agent", SourceSessionId = "parent-1" })));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "agent" })));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "automation", AutomationId = "auto-1" })));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "workflow" })));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "mcp" })));
        Assert.IsTrue(SessionRuntimeService.IsNonUserDrivenSession(MakeSession(createdBy: new AltaActorProvenance { Kind = "cli" })));

        // Turn-level provenance checks.
        Assert.IsTrue(MemoryTranscriptExtractor.IsHumanTurnProvenance(null, null));
        Assert.IsTrue(MemoryTranscriptExtractor.IsHumanTurnProvenance("", null));
        Assert.IsTrue(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.UserAnswer, null));
        Assert.IsTrue(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.UserReview, null));

        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.AgentSession, null));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.BackgroundJob, null));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.Reminder, null));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.Automation, null));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(AgentPromptProvenance.Workflow, null));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanTurnProvenance(null, "other-session-id"));

        // Transcript extraction filters out non-human turns (and their assistant replies) while keeping real human turns.
        var providerId = new ModelProviderId("openai");
        var sessionId = "sess-human-filter";
        var now = DateTimeOffset.UtcNow;
        var runHuman = new AgentRunId("run-human");
        var runAgent = new AgentRunId("run-agent");
        var runJob = new AgentRunId("run-job");
        var userType = AgentJsonSerializerContext.Default.AgentInput;
        var msgType = AgentJsonSerializerContext.Default.AgentConversationMessage;

        var history = new List<AgentEvent>
        {
            // Non-human agent-session turn: must NOT count as a user turn or appear in transcript.
            new AgentContentCompletedEvent(providerId, sessionId, now, runAgent, AgentContentKind.User, "c-agent", null, "Agent peer says hi.", SourceSessionId: "peer-1", Provenance: AgentPromptProvenance.AgentSession),
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("AGENT_PEER_PROMPT_MUST_BE_SKIPPED")]), userType), runAgent),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("AGENT_PEER_REPLY_MUST_BE_SKIPPED")]), msgType), runAgent),

            // Non-human background-job turn: must also be skipped.
            new AgentContentCompletedEvent(providerId, sessionId, now, runJob, AgentContentKind.User, "c-job", null, "Job done.", Provenance: AgentPromptProvenance.BackgroundJob),
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("BACKGROUND_JOB_OUTPUT_MUST_BE_SKIPPED")]), userType), runJob),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("BACKGROUND_JOB_REPLY_MUST_BE_SKIPPED")]), msgType), runJob),

            // Legacy synthetic delegated prompt without run metadata: must also be skipped.
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("[CodeAlta delegated-agent message]\nFrom peer agent.")]), userType)),

            // Real human turn: MUST be included!
            new AgentContentCompletedEvent(providerId, sessionId, now, runHuman, AgentContentKind.User, "c-human", null, "Always run integration tests against real SQLite."),
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("Always run integration tests against real SQLite.")]), userType), runHuman),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Understood, using real SQLite.")]), msgType), runHuman),
        };

        var (transcript, humanTurns, _) = MemoryTranscriptExtractor.BuildIncrementalTranscriptFromJournal(history, lastDurableOffset: 0, minUserTurns: 1, knownSecrets: []);
        Assert.AreEqual(1, humanTurns, "Only real human turns may count toward extraction threshold.");
        Assert.IsNotNull(transcript);
        StringAssert.Contains(transcript, "Always run integration tests against real SQLite.");
        StringAssert.Contains(transcript, "Understood, using real SQLite.");
        Assert.IsFalse(transcript.Contains("AGENT_PEER_PROMPT_MUST_BE_SKIPPED", StringComparison.Ordinal));
        Assert.IsFalse(transcript.Contains("AGENT_PEER_REPLY_MUST_BE_SKIPPED", StringComparison.Ordinal));
        Assert.IsFalse(transcript.Contains("BACKGROUND_JOB_OUTPUT_MUST_BE_SKIPPED", StringComparison.Ordinal));
        Assert.IsFalse(transcript.Contains("BACKGROUND_JOB_REPLY_MUST_BE_SKIPPED", StringComparison.Ordinal));
        Assert.IsFalse(transcript.Contains("CodeAlta delegated-agent message", StringComparison.Ordinal));

        // Mixed-run granularity: a human prompt steered mid-run by a background job preserves the human prompt
        // while excluding the synthetic steer and the assistant text that follows the steer.
        var mixedRun = new AgentRunId("run-mixed");
        var mixedHistory = new List<AgentEvent>
        {
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("Keep SQLite migrations idempotent.")]), userType), mixedRun),
            new AgentContentCompletedEvent(providerId, sessionId, now, mixedRun, AgentContentKind.User, "user:1", null, "Keep SQLite migrations idempotent."),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Confirmed idempotent migrations.")]), msgType), mixedRun),
            new AgentRawEvent(providerId, sessionId, now, "local.userMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentInput([new AgentInputItem.Text("STEERED_JOB_OUTPUT_SKIP")]), userType), mixedRun),
            new AgentContentCompletedEvent(providerId, sessionId, now, mixedRun, AgentContentKind.User, "user:2", null, "STEERED_JOB_OUTPUT_SKIP", Provenance: AgentPromptProvenance.BackgroundJob),
            new AgentRawEvent(providerId, sessionId, now, "local.assistantMessage",
                System.Text.Json.JsonSerializer.SerializeToElement(new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ASSISTANT_AFTER_STEER_SKIP")]), msgType), mixedRun),
        };
        var (mixedTranscript, mixedHumanTurns, _) = MemoryTranscriptExtractor.BuildIncrementalTranscriptFromJournal(mixedHistory, lastDurableOffset: 0, minUserTurns: 1, knownSecrets: []);
        Assert.AreEqual(1, mixedHumanTurns);
        Assert.IsNotNull(mixedTranscript);
        StringAssert.Contains(mixedTranscript, "Keep SQLite migrations idempotent.");
        StringAssert.Contains(mixedTranscript, "Confirmed idempotent migrations.");
        Assert.IsFalse(mixedTranscript.Contains("STEERED_JOB_OUTPUT_SKIP", StringComparison.Ordinal));
        Assert.IsFalse(mixedTranscript.Contains("ASSISTANT_AFTER_STEER_SKIP", StringComparison.Ordinal));

        // CLI/MCP caller (IsNonHumanCaller) and provider-initiated content IDs are rejected by IsHumanUserEvent.
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanUserEvent(new AgentContentCompletedEvent(providerId, sessionId, now, mixedRun, AgentContentKind.User, "user:cli", null, "cli send", IsNonHumanCaller: true)));
        Assert.IsFalse(MemoryTranscriptExtractor.IsHumanUserEvent(new AgentContentCompletedEvent(providerId, sessionId, now, mixedRun, AgentContentKind.User, AgentSessionTurn.ProviderPromptPrefix + "1", null, "CLI own turn")));
        Assert.IsTrue(MemoryTranscriptExtractor.IsHumanUserEvent(new AgentContentCompletedEvent(providerId, sessionId, now, mixedRun, AgentContentKind.User, "user:ok", null, "human send")));
        Assert.IsTrue(SessionRuntimeService.IsNonHumanActor(new AltaActorProvenance { Kind = "cli" }));
        Assert.IsTrue(SessionRuntimeService.IsNonHumanActor(new AltaActorProvenance { Kind = "mcp" }));
        Assert.IsFalse(SessionRuntimeService.IsNonHumanActor(new AltaActorProvenance { Kind = "cli", OnBehalfOfUser = true }));
        Assert.IsFalse(SessionRuntimeService.IsNonHumanActor(new AltaActorProvenance { Kind = "user" }));
    }
}
