using System.Collections.Concurrent;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class SkillModelOverrideTests
{
    [TestMethod]
    public void ResolveClosestReasoningEffort_ClampsAlongMonotonicScaleAndClearsUnsupportedCompleteLists()
    {
        var limited = new AgentModelInfo("limited", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]);
        Assert.AreEqual(AgentReasoningEffort.High, AgentModelDefaults.ResolveClosestReasoningEffort(limited, AgentReasoningEffort.XHigh));
        Assert.AreEqual(AgentReasoningEffort.High, AgentModelDefaults.ResolveClosestReasoningEffort(limited, AgentReasoningEffort.Max));
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveClosestReasoningEffort(limited, AgentReasoningEffort.Minimal));
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveClosestReasoningEffort(limited, AgentReasoningEffort.None));
        Assert.AreEqual(AgentReasoningEffort.Medium, AgentModelDefaults.ResolveClosestReasoningEffort(limited, AgentReasoningEffort.Medium));

        var sparse = new AgentModelInfo("sparse", SupportedReasoningEfforts: [AgentReasoningEffort.None, AgentReasoningEffort.Low, AgentReasoningEffort.High]);
        Assert.AreEqual(AgentReasoningEffort.Low, AgentModelDefaults.ResolveClosestReasoningEffort(sparse, AgentReasoningEffort.Minimal));
        Assert.AreEqual(AgentReasoningEffort.High, AgentModelDefaults.ResolveClosestReasoningEffort(sparse, AgentReasoningEffort.Medium));

        var haiku = new AgentModelInfo(
            "claude-haiku-4-5",
            SupportedReasoningEfforts: null,
            Capabilities: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [AgentReasoningEffortCapability.CompleteListKey] = true,
            });
        Assert.IsNull(AgentModelDefaults.ResolveClosestReasoningEffort(haiku, AgentReasoningEffort.High));

        var unknown = new AgentModelInfo("custom-model");
        Assert.AreEqual(AgentReasoningEffort.XHigh, AgentModelDefaults.ResolveClosestReasoningEffort(unknown, AgentReasoningEffort.XHigh));

        Assert.IsTrue(SkillExecutionHintSyntax.TryParseEffort("persistent", out var parsedEffort, out var isInherit));
        Assert.AreEqual(AgentReasoningEffort.Persistent, parsedEffort);
        Assert.IsFalse(isInherit);
        Assert.IsTrue(SkillExecutionHintSyntax.TryParseModelCandidate("codex:gpt-6.3-astra@persistent", out var candidate, out var error), error);
        Assert.AreEqual(AgentReasoningEffort.Persistent, candidate.Effort);
    }

    [TestMethod]
    public void Resolver_ResolvesMultiProviderFallbackListClaudeAliasesTiersAndColons()
    {
        var claudeDescriptor = new ModelProviderDescriptor(new ModelProviderId("claude-code"), "Claude Code", "claude-code");
        var copilotDescriptor = new ModelProviderDescriptor(new ModelProviderId("copilot"), "GitHub Copilot", "copilot");
        var codexDescriptor = new ModelProviderDescriptor(new ModelProviderId("codex"), "Codex", "codex");
        var ollamaDescriptor = new ModelProviderDescriptor(new ModelProviderId("ollama"), "Ollama", "openai-chat");
        var allProviders = new[] { claudeDescriptor, copilotDescriptor, codexDescriptor, ollamaDescriptor };

        var copilotModels = new[]
        {
            new AgentModelInfo("claude-opus-4.5", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
            new AgentModelInfo("claude-opus-4.6", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
            new AgentModelInfo("claude-sonnet-4.6", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
            new AgentModelInfo("claude-haiku-4.5", Capabilities: new Dictionary<string, object?> { [AgentReasoningEffortCapability.CompleteListKey] = true }),
            new AgentModelInfo("gpt-5.4", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High, AgentReasoningEffort.XHigh]),
        };
        var codexModels = new[]
        {
            new AgentModelInfo("gpt-5.5", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High, AgentReasoningEffort.XHigh]),
            new AgentModelInfo("gpt-5.4-mini", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
        };
        var ollamaModels = new[]
        {
            new AgentModelInfo("qwen3:32b"),
        };

        var states = new[]
        {
            new ModelProviderStateSnapshot { Descriptor = claudeDescriptor, Availability = ModelProviderAvailability.Ready, Models = [new AgentModelInfo("opus"), new AgentModelInfo("sonnet"), new AgentModelInfo("haiku", Capabilities: new Dictionary<string, object?> { [AgentReasoningEffortCapability.CompleteListKey] = true })] },
            new ModelProviderStateSnapshot { Descriptor = copilotDescriptor, Availability = ModelProviderAvailability.Ready, Models = copilotModels },
            new ModelProviderStateSnapshot { Descriptor = codexDescriptor, Availability = ModelProviderAvailability.Ready, Models = codexModels },
            new ModelProviderStateSnapshot { Descriptor = ollamaDescriptor, Availability = ModelProviderAvailability.Ready, Models = ollamaModels },
        };

        var tiers = new ModelTierSettings(
            complex: [new ModelTierTarget("claude-code", "opus", [AgentReasoningEffort.High]), new ModelTierTarget("codex", "gpt-5.5", [AgentReasoningEffort.XHigh])],
            standard: [new ModelTierTarget("codex", "gpt-5.4-mini", [AgentReasoningEffort.Medium])],
            quick: [new ModelTierTarget("copilot", "claude-haiku-4.5", [])]);
        var scope = new ModelTierScope(tiers, FromSpace: false, SpaceDescriptor.DefaultId, SpaceAssignments.Empty);

        // 1. Multi-provider fallback list picks the matching provider's entry on Codex and Copilot.
        var multiSkill = Skill("multi", models: ["claude-code:opus@high", "copilot:claude-opus-4.6@max", "codex:gpt-5.5@xhigh"], effort: "low");
        var onCodex = SkillModelOverrideResolver.Resolve(multiSkill, new SkillModelResolutionContext(
            "codex", codexDescriptor, codexModels, allProviders, states, scope, "gpt-5.4-mini", AgentReasoningEffort.Medium));
        Assert.AreEqual("gpt-5.5", onCodex.ModelId);
        Assert.AreEqual(AgentReasoningEffort.XHigh, onCodex.ReasoningEffort);
        Assert.IsTrue(onCodex.HasReasoningEffortOverride);
        Assert.AreEqual(0, onCodex.Warnings.Count);

        // On Copilot, `@max` clamps to closest supported (`high`).
        var onCopilot = SkillModelOverrideResolver.Resolve(multiSkill, new SkillModelResolutionContext(
            "copilot", copilotDescriptor, copilotModels, allProviders, states, scope, "gpt-5.4", AgentReasoningEffort.Medium));
        Assert.AreEqual("claude-opus-4.6", onCopilot.ModelId);
        Assert.AreEqual(AgentReasoningEffort.High, onCopilot.ReasoningEffort);
        Assert.AreEqual(0, onCopilot.Warnings.Count);

        // 2. Claude alias `opus` resolves to highest non-deprecated Claude Opus on Copilot (`claude-opus-4.6`).
        var aliasSkill = Skill("claude-alias", models: ["opus"], effort: "high");
        var aliasOnCopilot = SkillModelOverrideResolver.Resolve(aliasSkill, new SkillModelResolutionContext(
            "copilot", copilotDescriptor, copilotModels, allProviders, states, scope, "gpt-5.4", AgentReasoningEffort.Low));
        Assert.AreEqual("claude-opus-4.6", aliasOnCopilot.ModelId);
        Assert.AreEqual(AgentReasoningEffort.High, aliasOnCopilot.ReasoningEffort);
        Assert.AreEqual(0, aliasOnCopilot.Warnings.Count);

        // 3. Switching to Haiku (complete empty effort list) clears inherited effort instead of sending unsupported effort.
        var haikuSkill = Skill("fast-haiku", models: ["haiku"]);
        var haikuOnCopilot = SkillModelOverrideResolver.Resolve(haikuSkill, new SkillModelResolutionContext(
            "copilot", copilotDescriptor, copilotModels, allProviders, states, scope, "claude-opus-4.6", AgentReasoningEffort.High));
        Assert.AreEqual("claude-haiku-4.5", haikuOnCopilot.ModelId);
        Assert.IsTrue(haikuOnCopilot.HasReasoningEffortOverride);
        Assert.IsNull(haikuOnCopilot.ReasoningEffort);

        // 4. CodeAlta `tier: complex` picks the tier target matching the session's provider (Codex -> gpt-5.5@xhigh).
        var tierSkill = Skill("tier-complex", tier: "complex");
        var tierOnCodex = SkillModelOverrideResolver.Resolve(tierSkill, new SkillModelResolutionContext(
            "codex", codexDescriptor, codexModels, allProviders, states, scope, "gpt-5.4-mini", AgentReasoningEffort.Low));
        Assert.AreEqual("gpt-5.5", tierOnCodex.ModelId);
        Assert.AreEqual(AgentReasoningEffort.XHigh, tierOnCodex.ReasoningEffort);
        Assert.AreEqual(0, tierOnCodex.Warnings.Count);

        // 5. Bare Ollama model id containing a colon (`qwen3:32b`) resolves without misinterpreting `qwen3` as a provider.
        var ollamaSkill = Skill("local-qwen", models: ["qwen3:32b"]);
        var onOllama = SkillModelOverrideResolver.Resolve(ollamaSkill, new SkillModelResolutionContext(
            "ollama", ollamaDescriptor, ollamaModels, allProviders, states, scope, "other", null));
        Assert.AreEqual("qwen3:32b", onOllama.ModelId);
        Assert.AreEqual(0, onOllama.Warnings.Count);

        // 6. Unresolvable model warns without blocking and still applies valid skill effort.
        var unknownSkill = Skill("unknown-model", models: ["does-not-exist"], effort: "low");
        var unknownResult = SkillModelOverrideResolver.Resolve(unknownSkill, new SkillModelResolutionContext(
            "codex", codexDescriptor, codexModels, allProviders, states, scope, "gpt-5.5", AgentReasoningEffort.High));
        Assert.IsNull(unknownResult.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, unknownResult.ReasoningEffort);
        Assert.IsTrue(unknownResult.HasReasoningEffortOverride);
        Assert.AreEqual(1, unknownResult.Warnings.Count);
        StringAssert.Contains(unknownResult.Warnings[0], "does-not-exist");

        // 7. `inherit` keeps session model with no warning.
        var inheritSkill = Skill("inherit-model", models: ["inherit"], effort: "medium");
        var inheritResult = SkillModelOverrideResolver.Resolve(inheritSkill, new SkillModelResolutionContext(
            "codex", codexDescriptor, codexModels, allProviders, states, scope, "gpt-5.5", AgentReasoningEffort.High));
        Assert.IsNull(inheritResult.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Medium, inheritResult.ReasoningEffort);
        Assert.AreEqual(0, inheritResult.Warnings.Count);
    }

    [TestMethod]
    public async Task ActivateSkillAsync_AppliesModelAndEffortForActivationRunOnlyAndRevertsNextRun()
    {
        using var temp = TempDirectory.Create();
        await WriteSkillAsync(temp.ProjectRoot, "deep-audit", """
            ---
            name: deep-audit
            description: Audits code on the strong model at high effort.
            model: test-provider:model-strong
            effort: max
            ---
            # Deep Audit
            Audit the repository.
            """);

        var providerId = new ModelProviderId("test-provider");
        var recorder = new RecordingTurnExecutor();
        await using var host = await CreateHostAsync(temp, providerId, recorder);

        var executionOptions = new SessionExecutionOptions
        {
            ProviderId = providerId,
            ProviderKey = providerId.Value,
            WorkingDirectory = temp.ProjectRoot,
            ProjectRoots = [temp.ProjectRoot],
            Model = "model-base",
            ReasoningEffort = AgentReasoningEffort.Low,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        };

        var session = await host.RuntimeService.CreateProjectSessionAsync(
            host.CurrentProject,
            executionOptions,
            title: "Skill override test",
            CancellationToken.None);

        // 1. Activate the skill -> runs on model-strong with effort clamped from max -> high.
        var skillRunId = await host.RuntimeService.ActivateSkillAsync(session, executionOptions, "deep-audit", CancellationToken.None)
            .WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(1, recorder.Requests.Count);
        Assert.AreEqual("model-strong", recorder.Requests[0].ModelId);
        Assert.AreEqual(AgentReasoningEffort.High, recorder.Requests[0].ReasoningEffort);

        // Session's own persisted model & effort must NOT have been mutated.
        Assert.AreEqual("model-base", session.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, session.ReasoningEffort);

        // 2. Subsequent normal prompt -> reverts to session's original model-base + low.
        var normalRunId = await host.RuntimeService.SendAsync(
                session,
                executionOptions,
                new AgentSendOptions { Input = AgentInput.Text("follow up question") },
                CancellationToken.None)
            .WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(2, recorder.Requests.Count);
        Assert.AreEqual("model-base", recorder.Requests[1].ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, recorder.Requests[1].ReasoningEffort);

        // 3. Stored history shows ModelChanged events for both runs with their respective models & efforts.
        var history = await host.RuntimeService.TryReadStoredHistoryAsync(session, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.IsNotNull(history);
        var modelEvents = history.OfType<AgentSessionUpdateEvent>()
            .Where(static e => e.Kind == AgentSessionUpdateKind.ModelChanged)
            .ToArray();
        var skillModelEvent = modelEvents.Single(e => e.RunId == skillRunId);
        var normalModelEvent = modelEvents.Single(e => e.RunId == normalRunId);
        Assert.AreEqual("model-strong", skillModelEvent.Details!.Value.GetProperty("modelId").GetString());
        Assert.AreEqual("High", skillModelEvent.Details!.Value.GetProperty("reasoningEffort").GetString());
        Assert.AreEqual("model-base", normalModelEvent.Details!.Value.GetProperty("modelId").GetString());
        Assert.AreEqual("Low", normalModelEvent.Details!.Value.GetProperty("reasoningEffort").GetString());
    }

    [TestMethod]
    public async Task OwnedSend_SlashSkillMention_AppliesModelAndEffortForSingleRunOnly()
    {
        using var temp = TempDirectory.Create();
        await WriteSkillAsync(temp.ProjectRoot, "quick-check", """
            ---
            name: quick-check
            description: Quick check on strong model with medium effort.
            model: model-strong@medium
            ---
            # Quick Check
            Check quickly.
            """);

        var providerId = new ModelProviderId("test-provider");
        var recorder = new RecordingTurnExecutor();
        await using var host = await CreateHostAsync(temp, providerId, recorder);

        var providerDescriptor = host.ModelProviderRegistry.ListProviders().Single(p => p.ProviderId == providerId);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, providerDescriptor, "Slash skill test");

        // Send #1 with `/quick-check` -> uses model-strong@medium for that run only.
        var send1 = host.Commands.AdmitSend(new OwnedTextSendRequest(
            "req-1",
            session.SessionId,
            "/quick-check inspect this")
        {
            Selection = new OwnedSessionSelection(providerId.Value, "default", "model-base", AgentReasoningEffort.Low),
            Skills = true,
        });
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send1.Kind);
        var result1 = await send1.Receipt!.Completion.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result1.Outcome);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(1, recorder.Requests.Count);
        Assert.AreEqual("model-strong", recorder.Requests[0].ModelId);
        Assert.AreEqual(AgentReasoningEffort.Medium, recorder.Requests[0].ReasoningEffort);

        // Send #2 without a skill -> uses session's model-base@low again.
        var send2 = host.Commands.AdmitSend(new OwnedTextSendRequest(
            "req-2",
            session.SessionId,
            "regular follow-up")
        {
            Skills = true,
        });
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send2.Kind);
        var result2 = await send2.Receipt!.Completion.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result2.Outcome);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(2, recorder.Requests.Count);
        Assert.AreEqual("model-base", recorder.Requests[1].ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, recorder.Requests[1].ReasoningEffort);
    }

    [TestMethod]
    public async Task ActivateSkillAsync_UnresolvableModel_DoesNotBlockAndWritesWarningAndShowDiagnostic()
    {
        using var temp = TempDirectory.Create();
        await WriteSkillAsync(temp.ProjectRoot, "missing-model-skill", """
            ---
            name: missing-model-skill
            description: Requests an unknown model.
            model: test-provider:nonexistent-model
            effort: high
            ---
            # Missing Model Skill
            Still run on the session model.
            """);

        var providerId = new ModelProviderId("test-provider");
        var recorder = new RecordingTurnExecutor();
        await using var host = await CreateHostAsync(temp, providerId, recorder);

        var executionOptions = new SessionExecutionOptions
        {
            ProviderId = providerId,
            ProviderKey = providerId.Value,
            WorkingDirectory = temp.ProjectRoot,
            ProjectRoots = [temp.ProjectRoot],
            Model = "model-base",
            ReasoningEffort = AgentReasoningEffort.Low,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        };

        var session = await host.RuntimeService.CreateProjectSessionAsync(
            host.CurrentProject,
            executionOptions,
            title: "Unresolvable skill test",
            CancellationToken.None);

        // Activation succeeds on session's model-base, still applying valid `effort: high`!
        _ = await host.RuntimeService.ActivateSkillAsync(session, executionOptions, "missing-model-skill", CancellationToken.None)
            .WithinAsync(TestDeadlines.Hang);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(1, recorder.Requests.Count);
        Assert.AreEqual("model-base", recorder.Requests[0].ModelId);
        Assert.AreEqual(AgentReasoningEffort.High, recorder.Requests[0].ReasoningEffort);

        var history = await host.RuntimeService.TryReadStoredHistoryAsync(session, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.IsNotNull(history);
        var warnings = history.OfType<AgentSessionUpdateEvent>()
            .Where(static e => e.Kind == AgentSessionUpdateKind.Warning)
            .ToArray();
        Assert.IsTrue(warnings.Any(static w => w.Message?.Contains("nonexistent-model", StringComparison.Ordinal) == true),
            "Expected a session warning mentioning the unresolved model.");

        // `DiagnoseSkillExecutionHintsAsync` (used by `alta skill show`) also reports a warning diagnostic.
        var catalog = new SkillCatalog();
        var doc = await catalog.GetAsync(
            new SkillCatalogQuery { Discovery = new SkillDiscoveryContext { ProjectRoots = [temp.ProjectRoot], UserCodeAltaRoot = temp.GlobalRoot } },
            "missing-model-skill",
            CancellationToken.None);
        Assert.IsNotNull(doc);

        var diagnostics = await host.RuntimeService.DiagnoseSkillExecutionHintsAsync(doc.Descriptor, session.SessionId, host.CurrentProject?.Id, CancellationToken.None)
            .WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(1, diagnostics.Count);
        Assert.AreEqual(SkillValidationSeverity.Warning, diagnostics[0].Severity);
        Assert.AreEqual("model-unresolved", diagnostics[0].Code);
        StringAssert.Contains(diagnostics[0].Message, "nonexistent-model");
    }

    [TestMethod]
    public void Resolve_EmptyModelCatalog_RefusesArbitraryModelIdAndAdvancesFallbackList()
    {
        var openai = new ModelProviderDescriptor(ModelProviderIds.OpenAIResponses, "OpenAI", "openai-responses")
        {
            DefaultModelId = "gpt-5.4",
        };
        var skill = Skill("typo-fallback", models: ["not-a-real-model-id", "inherit"]);

        var result = SkillModelOverrideResolver.Resolve(
            skill,
            new SkillModelResolutionContext(
                openai.ProviderId.Value,
                openai,
                SessionModels: [],
                [openai],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "gpt-5.4",
                SessionReasoningEffort: AgentReasoningEffort.Medium));

        Assert.IsNull(result.ModelId, "An empty catalog must not accept an arbitrary unverified model ID.");
        Assert.AreEqual(0, result.Warnings.Count, "Explicit inherit after an unverified model ID should absorb the fallback cleanly.");

        var withoutInherit = Skill("typo-only", models: ["not-a-real-model-id"]);
        var warned = SkillModelOverrideResolver.Resolve(
            withoutInherit,
            new SkillModelResolutionContext(
                openai.ProviderId.Value,
                openai,
                SessionModels: [],
                [openai],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "gpt-5.4",
                SessionReasoningEffort: AgentReasoningEffort.Medium));

        Assert.IsNull(warned.ModelId);
        Assert.AreEqual(1, warned.Warnings.Count);

        // `DiagnoseForShow` (outside a session) uses the same catalog-less predicate: a misspelled Claude Code tier
        // target is rejected when Claude Code's catalog is empty (while native alias `opus` is accepted).
        var claude = new ModelProviderDescriptor(new ModelProviderId("claude-code"), "Claude Code", "claude-code");
        var emptyReadyClaude = new ModelProviderStateSnapshot { Descriptor = claude, Availability = ModelProviderAvailability.Ready, Models = [] };
        var badTierScope = new ModelTierScope(
            new ModelTierSettings(complex: [new ModelTierTarget("claude-code", "not-a-claude-alias", [])], standard: [], quick: []),
            FromSpace: false,
            SpaceDescriptor.DefaultId,
            SpaceAssignments.Empty);
        var showDiagnostics = SkillModelOverrideResolver.DiagnoseForShow(
            Skill("bad-tier", tier: "complex"),
            sessionContext: null,
            [claude],
            [emptyReadyClaude],
            badTierScope);
        Assert.AreEqual(1, showDiagnostics.Count, "Outside-session show must reject a misspelled target on an empty Claude Code catalog.");
    }

    [TestMethod]
    public void Resolve_ExplicitProviderPrefix_DoesNotFuzzyMatchOpenRouterSlashModel_WhileExactOllamaColonIdMatches()
    {
        var anthropic = new ModelProviderDescriptor(new ModelProviderId("anthropic"), "Anthropic", "anthropic");
        var openRouter = new ModelProviderDescriptor(new ModelProviderId("openrouter"), "OpenRouter", "openrouter");
        var openRouterModels = new AgentModelInfo[]
        {
            new("anthropic/claude-sonnet-4-6", "Claude Sonnet 4.6"),
            new("openai/gpt-5.4", "GPT-5.4"),
        };

        // On OpenRouter, `anthropic:claude-sonnet-4-6` targets the `anthropic` provider and must advance to the
        // OpenRouter fallback entry rather than fuzzy-matching `anthropic/claude-sonnet-4-6`.
        var skill = Skill("cross-provider", models: ["anthropic:claude-sonnet-4-6", "openrouter:openai/gpt-5.4"]);
        var openRouterResult = SkillModelOverrideResolver.Resolve(
            skill,
            new SkillModelResolutionContext(
                openRouter.ProviderId.Value,
                openRouter,
                openRouterModels,
                [anthropic, openRouter],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "anthropic/claude-sonnet-4-6",
                SessionReasoningEffort: null));

        Assert.AreEqual("openai/gpt-5.4", openRouterResult.ModelId);
        Assert.AreEqual(0, openRouterResult.Warnings.Count);

        // On Ollama, an exact catalog ID with a colon (`qwen3:32b`) must still match cleanly.
        var ollama = new ModelProviderDescriptor(new ModelProviderId("ollama"), "Ollama", "ollama");
        var ollamaModels = new AgentModelInfo[] { new("qwen3:32b", "Qwen 3 32B") };
        var ollamaSkill = Skill("local-ollama", models: ["qwen3:32b"]);
        var ollamaResult = SkillModelOverrideResolver.Resolve(
            ollamaSkill,
            new SkillModelResolutionContext(
                ollama.ProviderId.Value,
                ollama,
                ollamaModels,
                [ollama],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "llama3:8b",
                SessionReasoningEffort: null));

        Assert.AreEqual("qwen3:32b", ollamaResult.ModelId);
        Assert.AreEqual(0, ollamaResult.Warnings.Count);
    }

    [TestMethod]
    public void Resolve_TierUsesOrderedSupportedReasoning_AndExplicitInheritSuppressesTierDefault()
    {
        var provider = new ModelProviderDescriptor(ModelProviderIds.OpenAIResponses, "OpenAI", "openai-responses");
        var models = new AgentModelInfo[]
        {
            new("model-base", "Base", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
            new("model-tier", "Tier", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.High]),
        };

        // Ordered [max, low]: model-tier supports [low, high], so the first supported configured effort is `low` (not clamped `high`).
        var tiers = new ModelTierSettings(
            complex: [new ModelTierTarget("openai-responses", "model-tier", [AgentReasoningEffort.Max, AgentReasoningEffort.Low])],
            standard: [],
            quick: []);
        var scope = new ModelTierScope(tiers, FromSpace: false, SpaceDescriptor.DefaultId, SpaceAssignments.Empty);
        var state = new ModelProviderStateSnapshot { Descriptor = provider, Availability = ModelProviderAvailability.Ready, Models = models };

        var tierOnly = Skill("tier-ordered", tier: "complex");
        var orderedResult = SkillModelOverrideResolver.Resolve(
            tierOnly,
            new SkillModelResolutionContext(
                provider.ProviderId.Value,
                provider,
                models,
                [provider],
                [state],
                scope,
                SessionModelId: "model-base",
                SessionReasoningEffort: AgentReasoningEffort.Medium));

        Assert.AreEqual("model-tier", orderedResult.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, orderedResult.ReasoningEffort);
        Assert.IsTrue(orderedResult.HasReasoningEffortOverride);

        // Explicit `effort: inherit` suppresses the tier's default effort and inherits the session effort (adapted if needed).
        var inheritEffort = Skill("tier-inherit-effort", tier: "complex", effort: "inherit");
        var inheritResult = SkillModelOverrideResolver.Resolve(
            inheritEffort,
            new SkillModelResolutionContext(
                provider.ProviderId.Value,
                provider,
                models,
                [provider],
                [state],
                scope,
                SessionModelId: "model-base",
                SessionReasoningEffort: AgentReasoningEffort.High));

        Assert.AreEqual("model-tier", inheritResult.ModelId);
        Assert.IsFalse(inheritResult.HasReasoningEffortOverride, "Explicit `effort: inherit` must suppress the tier default when the session effort is supported.");
    }

    [TestMethod]
    public void Resolve_Opus1m_RequiresExtendedContextAndCarriesContextSize()
    {
        var anthropic = new ModelProviderDescriptor(new ModelProviderId("anthropic"), "Anthropic", "anthropic");
        var standardModels = new AgentModelInfo[]
        {
            new("claude-opus-4-6", "Claude Opus 4.6", Capabilities: new Dictionary<string, object?> { ["contextWindow"] = 200_000L }),
            new("claude-sonnet-4-6", "Claude Sonnet 4.6", Capabilities: new Dictionary<string, object?> { ["contextWindow"] = 200_000L }),
        };

        // Without any 1M model, `opus[1m]` must fall through to `sonnet` rather than selecting 200K opus.
        var fallbackSkill = Skill("need-1m", models: ["opus[1m]", "sonnet"]);
        var fellThrough = SkillModelOverrideResolver.Resolve(
            fallbackSkill,
            new SkillModelResolutionContext(
                anthropic.ProviderId.Value,
                anthropic,
                standardModels,
                [anthropic],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "claude-opus-4-6",
                SessionReasoningEffort: null));

        Assert.AreEqual("claude-sonnet-4-6", fellThrough.ModelId);
        Assert.IsNull(fellThrough.ContextSize);

        // When a model natively advertises a 1M context window, `opus[1m]` matches without needing a ContextSize override.
        var nativeExtendedModels = new AgentModelInfo[]
        {
            new("claude-opus-4-6", "Claude Opus 4.6", Capabilities: new Dictionary<string, object?> { ["contextWindow"] = 1_000_000L }),
        };
        var nativeMatched = SkillModelOverrideResolver.Resolve(
            Skill("use-1m-native", models: ["opus[1m]"]),
            new SkillModelResolutionContext(
                anthropic.ProviderId.Value,
                anthropic,
                nativeExtendedModels,
                [anthropic],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "claude-sonnet-4-6",
                SessionReasoningEffort: null));

        Assert.AreEqual("claude-opus-4-6", nativeMatched.ModelId);
        Assert.IsNull(nativeMatched.ContextSize);

        // When a model exposes selectable context sizes (as Claude Code CLI does), `opus[1m]` carries ContextSize = 1_000_000.
        var selectableExtendedModels = new AgentModelInfo[]
        {
            new("claude-opus-4-6", "Claude Opus 4.6") { ContextSizes = [200_000L, 1_000_000L] },
        };
        var selectableMatched = SkillModelOverrideResolver.Resolve(
            Skill("use-1m-selectable", models: ["opus[1m]"]),
            new SkillModelResolutionContext(
                anthropic.ProviderId.Value,
                anthropic,
                selectableExtendedModels,
                [anthropic],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "claude-sonnet-4-6",
                SessionReasoningEffort: null));

        Assert.AreEqual("claude-opus-4-6", selectableMatched.ModelId);
        Assert.AreEqual(1_000_000L, selectableMatched.ContextSize);
    }

    [TestMethod]
    public void Resolve_MultipleSkills_FirstSkillDeclaringEffortWins()
    {
        var provider = new ModelProviderDescriptor(ModelProviderIds.OpenAIResponses, "OpenAI", "openai-responses");
        var models = new AgentModelInfo[]
        {
            new("model-base", "Base", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
            new("model-strong", "Strong", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
        };

        var first = Skill("first-effort", effort: "low");
        var second = Skill("second-model-and-effort", models: ["model-strong"], effort: "high");

        var result = SkillModelOverrideResolver.Resolve(
            [first, second],
            new SkillModelResolutionContext(
                provider.ProviderId.Value,
                provider,
                models,
                [provider],
                ProviderStates: [],
                TierScope: null,
                SessionModelId: "model-base",
                SessionReasoningEffort: AgentReasoningEffort.Medium));

        Assert.AreEqual("model-strong", result.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Low, result.ReasoningEffort, "First skill declaring effort in mention order must win.");
        Assert.IsTrue(result.HasReasoningEffortOverride);
    }

    [TestMethod]
    public async Task OwnedSend_PdfAttachment_UsesSkillModelCapabilityNotBaseModel_AndJournalsTemporaryModelChanged()
    {
        using var temp = TempDirectory.Create();
        await WriteSkillAsync(
            temp.ProjectRoot,
            "no-pdf-skill",
            """
            ---
            name: no-pdf-skill
            description: Switches to a model that does not natively read PDFs.
            model: model-strong
            effort: high
            ---

            Summarize the document.
            """);

        var providerId = new ModelProviderId("test-provider");
        var recorder = new RecordingTurnExecutor();
        await using var host = await CreateHostAsync(temp, providerId, recorder);

        var convertedFiles = new List<string>();
        host.Commands.Documents = new AttachedDocumentConverter("dotnet", (start, _, _) =>
        {
            var file = Path.GetFileName(start.ArgumentList[start.ArgumentList.IndexOf("--") + 1]);
            convertedFiles.Add(file);
            var outIdx = start.ArgumentList.IndexOf("-o");
            if (outIdx >= 0 && outIdx + 1 < start.ArgumentList.Count)
            {
                File.WriteAllText(start.ArgumentList[outIdx + 1], "# Converted PDF");
            }
            return Task.FromResult(0);
        });

        var providerDescriptor = host.ModelProviderRegistry.ListProviders().Single(p => p.ProviderId == providerId);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, providerDescriptor, "PDF skill test");

        var pdfBytes = "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF\n"u8.ToArray();
        var send = host.Commands.AdmitSend(new OwnedTextSendRequest(
            "pdf-req-1",
            session.SessionId,
            "/no-pdf-skill please read")
        {
            Selection = new OwnedSessionSelection(providerId.Value, "default", "model-base", AgentReasoningEffort.Low),
            References = new OwnedProjectReferenceScope(host.CurrentProject!.Id, temp.ProjectRoot),
            Images = [new OwnedPromptImage("spec.pdf", "application/pdf", Convert.ToBase64String(pdfBytes))],
            Skills = true,
        });
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send.Kind);
        var outcome = await send.Receipt!.Completion.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, outcome.Outcome);
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        // Base model (`model-base`) supports native PDF input, but `model-strong` does not:
        // attachment preparation must inspect the skill's effective model and convert the PDF to Markdown.
        Assert.AreEqual(1, convertedFiles.Count, "PDF must be converted when the skill override model does not read PDFs.");
        StringAssert.EndsWith(convertedFiles[0], ".pdf");

        // The journaled ModelChanged event for the temporary skill run must be flagged `temporary: true`.
        var history = await host.RuntimeService.TryReadStoredHistoryAsync(session, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.IsNotNull(history);
        var modelEvent = history.OfType<AgentSessionUpdateEvent>()
            .Last(static evt => evt.Kind == AgentSessionUpdateKind.ModelChanged);
        Assert.IsTrue(
            modelEvent.Details is { ValueKind: JsonValueKind.Object } details &&
            details.TryGetProperty("temporary", out var tempProp) &&
            tempProp.ValueKind == JsonValueKind.True,
            "Temporary skill runs must mark ModelChanged with temporary=true.");
    }

    [TestMethod]
    public async Task OwnedSend_FailedTemporarySkillRun_DoesNotTriggerPermanentSessionFallback()
    {
        using var temp = TempDirectory.Create();
        await WriteSkillAsync(
            temp.ProjectRoot,
            "failing-skill",
            """
            ---
            name: failing-skill
            description: Skill whose overridden model fails.
            model: model-strong
            ---

            Run on strong model.
            """);

        var settingsPath = Path.Combine(temp.GlobalRoot, "config.toml");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            [models.tiers]
            standard = ["test-provider:model-base@low", "fallback-provider:fallback-model@low"]

            [models.fallback]
            enabled = true
            """);

        var providerId = new ModelProviderId("test-provider");
        var fallbackProviderId = new ModelProviderId("fallback-provider");
        var recorder = new RecordingTurnExecutor { FailNextForModel = "model-strong" };
        var fallbackRecorder = new RecordingTurnExecutor(
        [
            new("fallback-model", "Fallback Model", SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High]),
        ]);

        await using var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = temp.GlobalRoot,
                CurrentProjectPath = temp.ProjectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry =>
                {
                    var descriptor = new ModelProviderDescriptor(providerId, "Test Provider", "test-type")
                    {
                        DefaultModelId = "model-base",
                        DefaultReasoningEffort = AgentReasoningEffort.Low,
                    };
                    var runtimeDescriptor = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "test-type",
                        ProviderKey = providerId.Value,
                        DisplayName = "Test Provider",
                        TransportKind = AgentTransportKind.OpenAIResponses,
                    };
                    registry.RegisterOrReplace(descriptor, () => new AgentModelProviderRuntime(descriptor, runtimeDescriptor, recorder));

                    var fbDescriptor = new ModelProviderDescriptor(fallbackProviderId, "Fallback Provider", "test-type")
                    {
                        DefaultModelId = "fallback-model",
                        DefaultReasoningEffort = AgentReasoningEffort.Low,
                    };
                    var fbRuntimeDescriptor = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "test-type",
                        ProviderKey = fallbackProviderId.Value,
                        DisplayName = "Fallback Provider",
                        TransportKind = AgentTransportKind.OpenAIResponses,
                    };
                    registry.RegisterOrReplace(fbDescriptor, () => new AgentModelProviderRuntime(fbDescriptor, fbRuntimeDescriptor, fallbackRecorder));
                },
            },
            CancellationToken.None);

        await host.ModelProviderInitializationService.RefreshProviderAsync(providerId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        await host.ModelProviderInitializationService.RefreshProviderAsync(fallbackProviderId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        var providerDescriptor = host.ModelProviderRegistry.ListProviders().Single(p => p.ProviderId == providerId);
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, providerDescriptor, "Fallback guard test");

        var send = host.Commands.AdmitSend(new OwnedTextSendRequest(
            "fallback-req-1",
            session.SessionId,
            "/failing-skill try it")
        {
            Selection = new OwnedSessionSelection(providerId.Value, "default", "model-base", AgentReasoningEffort.Low),
            Skills = true,
        });
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send.Kind);
        var outcome = await send.Receipt!.Completion.WithinAsync(TestDeadlines.Hang);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, outcome.Outcome, "The failed temporary skill run should surface its own failure without falling back.");
        await host.RuntimeService.WhenRunEndedAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);

        Assert.AreEqual(1, recorder.Requests.Count);
        Assert.AreEqual("model-strong", recorder.Requests[0].ModelId);
        Assert.AreEqual(0, fallbackRecorder.Requests.Count, "A failed temporary skill override must not switch the session onto a fallback provider.");
        Assert.AreEqual(0, host.Commands.LastFallbacks.Count);

        var after = await host.RuntimeService.ResolveOwnedSessionAsync(session.SessionId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        Assert.IsNotNull(after);
        Assert.AreEqual(providerId.Value, after.ResolvedProviderKey);
        Assert.AreEqual("model-base", after.ModelId);
    }

    private static async Task<CodeAltaHost> CreateHostAsync(TempDirectory temp, ModelProviderId providerId, RecordingTurnExecutor recorder)
    {
        var host = await CodeAltaHost.CreateAsync(
            new CodeAltaHostOptions
            {
                GlobalRoot = temp.GlobalRoot,
                CurrentProjectPath = temp.ProjectRoot,
                IsHeadless = true,
                HasInteractiveUi = false,
                StartPlugins = false,
                ConfigureModelProviders = registry =>
                {
                    var descriptor = new ModelProviderDescriptor(providerId, "Test Provider", "test-type")
                    {
                        DefaultModelId = "model-base",
                        DefaultReasoningEffort = AgentReasoningEffort.Low,
                    };
                    var runtimeDescriptor = new ModelProviderRuntimeDescriptor
                    {
                        ProtocolFamily = "test-type",
                        ProviderKey = providerId.Value,
                        DisplayName = "Test Provider",
                        TransportKind = AgentTransportKind.OpenAIResponses,
                    };
                    registry.RegisterOrReplace(descriptor, () => new AgentModelProviderRuntime(descriptor, runtimeDescriptor, recorder));
                },
            },
            CancellationToken.None);
        await host.ModelProviderInitializationService.RefreshProviderAsync(providerId, CancellationToken.None).WithinAsync(TestDeadlines.Hang);
        return host;
    }

    private static async Task WriteSkillAsync(string projectRoot, string name, string content)
    {
        var dir = Path.Combine(projectRoot, ".alta", "skills", name);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "SKILL.md"), content);
    }

    private static SkillDescriptor Skill(string name, IReadOnlyList<string>? models = null, string? tier = null, string? effort = null)
        => new()
        {
            Name = name,
            NormalizedName = name,
            Title = name,
            Description = "Test skill.",
            SkillRootPath = $"/skills/{name}",
            SkillFilePath = $"/skills/{name}/SKILL.md",
            SourceKind = SkillSourceKind.ProjectAlta,
            SourceId = "project",
            Scope = SkillScopeKind.Project,
            Precedence = 0,
            IsTrusted = true,
            IsValid = true,
            IsEnabled = true,
            IsModelVisible = true,
            Frontmatter = new SkillFrontmatter
            {
                Name = name,
                Description = "Test skill.",
                Model = models is { Count: > 0 } ? string.Join(", ", models) : null,
                Models = models ?? [],
                Tier = tier,
                Effort = effort,
            },
        };

    private sealed class RecordingTurnExecutor(IReadOnlyList<AgentModelInfo>? models = null) : IModelProviderTurnExecutor, IModelProviderModelCatalog
    {
        private static readonly AgentModelInfo[] DefaultListedModels =
        [
            new(
                "model-base",
                "Base Model",
                SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High],
                Capabilities: new Dictionary<string, object?> { ["supportsPdfInput"] = true }),
            new(
                "model-strong",
                "Strong Model",
                SupportedReasoningEfforts: [AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High],
                Capabilities: new Dictionary<string, object?> { ["supportsPdfInput"] = false }),
        ];

        private readonly IReadOnlyList<AgentModelInfo> _listedModels = models ?? DefaultListedModels;

        public string? FailNextForModel { get; set; }
        public ConcurrentQueue<RecordedRequest> Recorded { get; } = new();
        public IReadOnlyList<RecordedRequest> Requests => [.. Recorded];

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
            => Task.FromResult(_listedModels);

        public async Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            Recorded.Enqueue(new RecordedRequest(request.ModelId, request.ReasoningEffort));
            if (!string.IsNullOrWhiteSpace(FailNextForModel) &&
                string.Equals(request.ModelId, FailNextForModel, StringComparison.OrdinalIgnoreCase))
            {
                FailNextForModel = null;
                throw new AgentProviderFailureException(
                    "Simulated temporary skill model quota failure.",
                    new AgentFailureInfo(AgentFailureKind.QuotaExhausted, DateTimeOffset.UtcNow.AddHours(2)));
            }

            await onUpdate(new AgentTurnDelta { Kind = AgentContentKind.Assistant, ContentId = "content-1", Text = "ok" }, cancellationToken).ConfigureAwait(false);
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            };
        }
    }

    private sealed record RecordedRequest(string? ModelId, AgentReasoningEffort? ReasoningEffort);

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string root)
        {
            Root = root;
            GlobalRoot = Path.Combine(root, "global");
            ProjectRoot = Path.Combine(root, "project");
            Directory.CreateDirectory(GlobalRoot);
            Directory.CreateDirectory(ProjectRoot);
        }

        public string Root { get; }
        public string GlobalRoot { get; }
        public string ProjectRoot { get; }

        public static TempDirectory Create()
        {
            var root = Path.Combine(Path.GetTempPath(), $"CodeAlta.SkillOverrideTests.{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            return new TempDirectory(root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch
            {
            }
        }
    }
}
