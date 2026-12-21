using CodeAlta.Agent;
using CodeAlta.Catalog.ModelTiers;
using TierTarget = CodeAlta.Catalog.ModelTiers.ModelTierTarget;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class ModelTierSettingsTests
{
    [TestMethod]
    public void Defaults_HaveNoTierAndFallbackOff()
    {
        Assert.AreSame(ModelSettings.Default.Tiers, ModelSettings.Read(null).Tiers);
        Assert.AreEqual(ModelFallbackSettings.Default, ModelSettings.Read(null).Fallback);
        Assert.IsFalse(ModelFallbackSettings.Default.Enabled);
        Assert.IsTrue(ModelSettings.Read(new CodeAltaModelSettingsDocument()).Tiers.IsEmpty);
        WithStore(store => Assert.IsTrue(store.LoadGlobalModelSettings().Tiers.IsEmpty));
    }

    [TestMethod]
    public void Target_ParsesProviderModelAndOrderedReasoning()
    {
        Assert.IsTrue(TierTarget.TryParse(" Claude-Code:opus@high,xhigh ", out var target, out var error), error);
        Assert.AreEqual("claude-code", target.ProviderKey);
        Assert.AreEqual("opus", target.ModelId);
        CollectionAssert.AreEqual(new[] { AgentReasoningEffort.High, AgentReasoningEffort.XHigh }, target.Reasoning.ToArray());
        Assert.AreEqual(AgentReasoningEffort.High, target.PreferredReasoning);
        Assert.AreEqual("claude-code:opus@high,xhigh", target.Format());

        Assert.IsTrue(TierTarget.TryParse("ollama:llama3:8b", out target, out _));
        Assert.AreEqual("llama3:8b", target.ModelId);
        Assert.IsNull(target.PreferredReasoning);
        Assert.AreEqual("ollama:llama3:8b", target.Format());
    }

    [TestMethod]
    public void ReplaceProvider_RemovesOrRenamesTheTargetsOfAProvider()
    {
        static TierTarget Target(string value) => TierTarget.TryParse(value, out var target, out var error) ? target : throw new AssertFailedException(error ?? value);
        static string[] Written(IReadOnlyList<TierTarget> targets) => [.. targets.Select(static target => target.Format())];
        var tiers = new ModelTierSettings([Target("work:opus@high"), Target("codex:gpt-6.1")], [Target("home:sonnet"), Target("work:sonnet@low")], [Target("work:haiku")]);
        Assert.AreSame(tiers, tiers.ReplaceProvider("other", null), "Tiers that do not name the provider are not changed.");

        var removed = tiers.ReplaceProvider("WORK", null);
        CollectionAssert.AreEqual(new[] { "codex:gpt-6.1" }, Written(removed.Complex));
        CollectionAssert.AreEqual(new[] { "home:sonnet" }, Written(removed.Standard));
        Assert.AreEqual(0, removed.Quick.Count);

        // A model the tier already lists under the new key keeps its first place only.
        var renamed = tiers.ReplaceProvider("work", "Home");
        CollectionAssert.AreEqual(new[] { "home:opus@high", "codex:gpt-6.1" }, Written(renamed.Complex));
        CollectionAssert.AreEqual(new[] { "home:sonnet" }, Written(renamed.Standard));
        CollectionAssert.AreEqual(new[] { "home:haiku" }, Written(renamed.Quick));
    }

    [TestMethod]
    [DataRow("codex")]
    [DataRow(":gpt-6.1")]
    [DataRow("codex:")]
    [DataRow("codex:@high")]
    [DataRow("codex:gpt-6.1@")]
    [DataRow("codex:gpt-6.1@huge")]
    [DataRow("codex:gpt-6.1@high,high")]
    [DataRow("co dex:gpt-6.1")]
    public void Target_RefusesWhatIsNotATarget(string value)
    {
        Assert.IsFalse(TierTarget.TryParse(value, out _, out var error));
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void Validate_NamesTheSettingOfEachError()
    {
        var errors = ModelSettings.Validate(new CodeAltaModelSettingsDocument
        {
            Tiers = new CodeAltaModelTiersDocument
            {
                Complex = ["codex:gpt-6.1@xhigh", "codex:gpt-6.1@high"],
                Quick = ["claude-code:haiku@fast"],
            },
            Fallback = new CodeAltaModelFallbackDocument { On = ["quota", "tests"] },
        });

        Assert.HasCount(3, errors);
        StringAssert.StartsWith(errors[0], "models.tiers.complex[2]:");
        StringAssert.Contains(errors[0], "listed twice");
        StringAssert.StartsWith(errors[1], "models.tiers.quick[1]:");
        StringAssert.Contains(errors[1], "'fast' is not a reasoning effort");
        StringAssert.StartsWith(errors[2], "models.fallback.on:");
        Assert.Throws<InvalidDataException>(() => ModelSettings.Read(new CodeAltaModelSettingsDocument
        {
            Tiers = new CodeAltaModelTiersDocument { Standard = ["nothing"] },
        }));
    }

    [TestMethod]
    public void FindTierOf_TakesTheTierWhereTheModelComesFirst()
    {
        var tiers = Read(
            complex: ["claude-code:opus@high", "codex:gpt-6.1@xhigh"],
            standard: ["codex:gpt-6.1@medium", "claude-code:opus@medium"],
            quick: ["claude-code:haiku@low"]);

        Assert.AreEqual(ModelTier.Standard, tiers.FindTierOf("codex", "gpt-6.1"));
        Assert.AreEqual(ModelTier.Complex, tiers.FindTierOf("CLAUDE-CODE", "opus"));
        Assert.AreEqual(ModelTier.Quick, tiers.FindTierOf("claude-code", "haiku"));
        Assert.IsNull(tiers.FindTierOf("copilot", "gpt-6.1"));
    }

    [TestMethod]
    public void Config_RoundTripsTiersAndFallback_PreservesUnknownKeys_OmitsDefaults()
    {
        WithStore(store =>
        {
            File.WriteAllText(store.ConfigPath, "[models]\nfuture = 1\n[custom]\nkeep = 'yes'\n");
            var settings = new ModelSettings(
                Read(complex: ["claude-code:opus@high,xhigh", "codex:gpt-6.1@xhigh"], standard: [], quick: ["claude-code:haiku@low"]),
                new ModelFallbackSettings(true, OnQuota: true, OnUnavailable: false));
            store.SaveGlobalModelSettings(settings);

            var content = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(content, "\"claude-code:opus@high,xhigh\"");
            StringAssert.Contains(content, "enabled = true");
            StringAssert.Contains(content, "on = [\"quota\"]");
            Assert.DoesNotContain("standard", content);
            var loaded = store.LoadGlobalModelSettings();
            CollectionAssert.AreEqual(settings.Tiers.Complex.ToArray(), loaded.Tiers.Complex.ToArray());
            CollectionAssert.AreEqual(settings.Tiers.Quick.ToArray(), loaded.Tiers.Quick.ToArray());
            Assert.AreEqual(settings.Fallback, loaded.Fallback);

            store.SaveGlobalModelSettings(loaded);
            Assert.AreEqual(content, File.ReadAllText(store.ConfigPath));
            Assert.DoesNotContain("custom_tiers", content);

            store.SaveGlobalModelSettings(ModelSettings.Default);
            content = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(content, "future = 1");
            StringAssert.Contains(content, "keep =");
            Assert.DoesNotContain("tiers", content);
            Assert.DoesNotContain("fallback", content);
        });
    }

    [TestMethod]
    public void CustomTiers_RoundTripInOrderAndCanBeRemoved()
    {
        WithStore(store =>
        {
            File.WriteAllText(store.ConfigPath, """
                [models.tiers]
                standard = ["test:normal"]

                [[models.custom_tiers]]
                name = "review"
                label = "Review"
                description = "Review a change."
                future_flag = "keep-me"
                models = ["test:critic@high", "test:second"]

                [[models.custom_tiers]]
                name = "local"
                models = []
                """);
            var loaded = store.LoadGlobalModelSettings();
            CollectionAssert.AreEqual(new[] { "complex", "standard", "quick", "review", "local" },
                loaded.Tiers.Definitions.Select(static definition => definition.Tier.Name).ToArray());
            Assert.IsTrue(ModelTier.TryParse(" Review ", out var review));
            Assert.IsFalse(ModelTier.TryParse("-review", out _));
            Assert.IsFalse(ModelTier.TryParse("--worktree", out _));
            Assert.AreEqual(new ModelTierDefinition(review, "Review", "Review a change."), loaded.Tiers.Definitions[3]);
            CollectionAssert.AreEqual(new[] { "test:critic@high", "test:second" },
                loaded.Tiers.Get(review).Select(static target => target.Format()).ToArray());
            var renamed = loaded.Tiers.ReplaceProvider("test", "renamed");
            Assert.AreEqual("renamed:critic@high", renamed.Get(review)[0].Format());

            // Reordering preserves unmodeled per-entry keys on the moved entry.
            var reordered = new ModelTierSettings([], renamed.Standard, [], [renamed.CustomTiers[1], renamed.CustomTiers[0]]);
            store.SaveGlobalModelTiers(reordered, loaded.Fallback);
            var afterReorder = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(afterReorder, "[[models.custom_tiers]]");
            StringAssert.Contains(afterReorder, "future_flag = \"keep-me\"");
            var saved = store.LoadGlobalModelSettings();
            CollectionAssert.AreEqual(new[] { "complex", "standard", "quick", "local", "review" },
                saved.Tiers.Definitions.Select(static definition => definition.Tier.Name).ToArray());
            CollectionAssert.AreEqual(renamed.Get(review).ToArray(), saved.Tiers.Get(review).ToArray());

            store.SaveGlobalModelTiers(new ModelTierSettings([], saved.Tiers.Standard, []), loaded.Fallback);
            Assert.DoesNotContain("custom_tiers", File.ReadAllText(store.ConfigPath));
            Assert.DoesNotContain("future_flag", File.ReadAllText(store.ConfigPath));
            Assert.HasCount(3, store.LoadGlobalModelSettings().Tiers.Definitions);
        });
    }

    [TestMethod]
    public void CustomTiers_ValidateNamesMetadataAndTargetsWithTheirSettings()
    {
        var document = new CodeAltaModelSettingsDocument
        {
            CustomTiers =
            [
                new() { Name = "bad_tier" },
                new() { Name = "quick" },
                new() { Name = "review" },
                new() { Name = "REVIEW", Description = "A\nB", Label = new string('a', 201), Models = ["llama", "p:m", "p:m@high"] },
                new() { Name = "adaptive" },
                new() { Name = "inherit" },
                new() { Name = new string('x', 33) },
                new() { Name = "local" },
                new() { Name = "extra" },
            ],
        };
        var errors = ModelSettings.Validate(document);
        CollectionAssert.AreEqual(new[]
        {
            "models.custom_tiers", "models.custom_tiers[1].name", "models.custom_tiers[2].name",
            "models.custom_tiers[4].name", "models.custom_tiers[4].label", "models.custom_tiers[4].description",
            "models.custom_tiers[4].models[1]", "models.custom_tiers[4].models[3]", "models.custom_tiers[5].name",
            "models.custom_tiers[6].name", "models.custom_tiers[7].name",
        }, errors.Select(static error => error[..error.IndexOf(':')]).ToArray());
        var exception = Assert.Throws<InvalidDataException>(() => ModelSettings.Read(document));
        StringAssert.Contains(exception.Message, "'quick' is a tier of CodeAlta");
        StringAssert.Contains(exception.Message, "'review' is defined twice");

        var tooManyTargets = ModelSettings.Validate(new CodeAltaModelSettingsDocument
        {
            CustomTiers = [new() { Name = "many", Models = [.. Enumerable.Range(1, ModelTierSettings.MaximumTargets + 1).Select(static i => $"p:m{i}")] }],
        });
        Assert.HasCount(1, tooManyTargets);
        StringAssert.Contains(tooManyTargets[0], "at most 16 models");

        var leadingHyphen = ModelSettings.Validate(new CodeAltaModelSettingsDocument
        {
            CustomTiers = [new() { Name = "-review" }],
        });
        Assert.HasCount(1, leadingHyphen);
        StringAssert.Contains(leadingHyphen[0], "models.custom_tiers[1].name");
    }

    [TestMethod]
    public void CustomTiers_SpaceYamlAndScopeDistinguishLocalEmptyAndGlobal()
    {
        var serializer = new CatalogYamlSerializer();
        var space = serializer.DeserializeSpaceMarkdown("""
            ---
            name: Studio
            new_sessions:
              custom_tiers:
                - name: work-review
                  label: Work review
                  description: Look for regressions.
                  models: ["work:critic"]
            ---
            """);
        var global = ModelSettings.Read(new CodeAltaModelSettingsDocument
        {
            CustomTiers = [new() { Name = "review", Models = ["home:critic"] }],
        });
        Assert.IsTrue(ModelTier.TryParse("review", out var review));
        Assert.IsTrue(ModelTier.TryParse("work-review", out var workReview));

        ModelTierScope Scope() => ModelTierScope.Of(global, space, SpaceAssignments.Empty);
        var original = Scope();
        Assert.IsTrue(original.FromSpace);
        Assert.IsFalse(original.Tiers.Contains(review));
        Assert.AreEqual("work:critic", original.Tiers.Get(workReview)[0].Format());
        space = serializer.DeserializeSpaceMarkdown(serializer.SerializeSpaceMarkdown(space));
        CollectionAssert.AreEqual(original.Tiers.Definitions.ToArray(), Scope().Tiers.Definitions.ToArray());

        space.Settings = new SpaceSettings(new SpaceNewSessions(Tiers: SpaceModelTiers.From(ModelTierSettings.Empty, keepEmpty: true)));
        space = serializer.DeserializeSpaceMarkdown(serializer.SerializeSpaceMarkdown(space));
        Assert.IsTrue(Scope().FromSpace);
        Assert.IsTrue(Scope().Tiers.IsEmpty);
        space.Settings = new SpaceSettings();
        Assert.IsFalse(Scope().FromSpace);
        Assert.IsTrue(Scope().Tiers.Contains(review));
        Assert.IsFalse(Scope().Tiers.Contains(workReview));

        space = serializer.DeserializeSpaceMarkdown("""
            ---
            name: Studio
            new_sessions:
              agent_prompt: review
              custom_tiers:
                - name: work-review
                  label: Work review
                  models: ["work:critic"]
                - name: standard
                  models: ["invalid"]
            ---
            """);
        StringAssert.Contains(space.ModelTierProblem, "new_sessions.custom_tiers[2].name");
        StringAssert.Contains(space.ModelTierProblem, "new_sessions.custom_tiers[2].models[1]");
        Assert.AreEqual("review", space.Settings.NewSessions?.AgentPrompt);
        Assert.IsTrue(Scope().FromSpace);
        Assert.IsTrue(Scope().Tiers.Contains(workReview), "Valid custom tiers survive an invalid sibling entry.");
        Assert.IsFalse(Scope().Tiers.Contains(review));

        // Serializing after an invalid read preserves the valid custom tier and drops only the invalid one.
        var rewritten = serializer.DeserializeSpaceMarkdown(serializer.SerializeSpaceMarkdown(space));
        Assert.IsNull(rewritten.ModelTierProblem);
        Assert.IsTrue(ModelTierScope.Of(global, rewritten, SpaceAssignments.Empty).Tiers.Contains(workReview));
    }

    [TestMethod]
    public void Config_RoundTripsTheResumeAfterALimit_AndOmitsItsDefaults()
    {
        WithStore(store =>
        {
            var tiers = Read(complex: [], standard: ["claude-code:opus@high"], quick: []);
            var resuming = new ModelFallbackSettings(true, OnQuota: true, OnUnavailable: true) { Resume = true, MaxResumes = 3 };
            store.SaveGlobalModelSettings(new ModelSettings(tiers, resuming));

            var content = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(content, "resume = true");
            StringAssert.Contains(content, "max_resumes = 3");
            Assert.AreEqual(resuming, store.LoadGlobalModelSettings().Fallback);

            // The usual number of resumes is not written; nor is the resume while it is off.
            store.SaveGlobalModelSettings(new ModelSettings(tiers, resuming with { MaxResumes = ModelFallbackSettings.DefaultMaxResumes }));
            content = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(content, "resume = true");
            Assert.DoesNotContain("max_resumes", content);
            store.SaveGlobalModelSettings(new ModelSettings(tiers, resuming with { Resume = false, MaxResumes = ModelFallbackSettings.DefaultMaxResumes }));
            Assert.DoesNotContain("resume", File.ReadAllText(store.ConfigPath));
            Assert.IsFalse(store.LoadGlobalModelSettings().Fallback.Resume);
        });

        // Off, five resumes in a row, unless the file says otherwise.
        Assert.IsFalse(ModelFallbackSettings.Default.Resume);
        Assert.AreEqual(5, ModelFallbackSettings.Default.MaxResumes);
        var errors = ModelSettings.Validate(new CodeAltaModelSettingsDocument { Fallback = new CodeAltaModelFallbackDocument { Resume = true, MaxResumes = 0 } });
        StringAssert.StartsWith(errors.Single(), "models.fallback.max_resumes:");
        Assert.IsFalse(CodeAltaConfigStore.ValidateGlobalConfigContent("[models.fallback]\nmax_resumes = 51\n").IsValid);
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent("[models.fallback]\nenabled = true\nresume = true\nmax_resumes = 50\n").IsValid);
    }

    [TestMethod]
    public void Adaptive_IsSetUpByItsTable_RoundTripsItsLevels_AndIsReadyOnceALevelIsSet()
    {
        var medium = Level(AdaptiveLevel.Medium, "codex:gpt-6.1-sol@low", "claude-code:sonnet@high");
        var max = Level(AdaptiveLevel.Max, "codex:gpt-6.1-sol@high", "claude-code:sonnet@high", "claude-code:opus@high");
        WithStore(store =>
        {
            Assert.IsNull(store.LoadGlobalModelSettings().Adaptive);

            var adaptive = new AdaptiveModelSettings(AdaptiveLevel.Max, [medium, max]);
            store.SaveGlobalModelSettings(ModelSettings.Default with { Adaptive = adaptive });
            var content = File.ReadAllText(store.ConfigPath);
            StringAssert.Contains(content, "level = \"max\"");
            StringAssert.Contains(content, "[models.adaptive.medium]");
            StringAssert.Contains(content, "model = \"codex:gpt-6.1-sol@low\"");
            StringAssert.Contains(content, "\"claude-code:opus@high\"");
            var loaded = store.LoadGlobalModelSettings();
            Assert.AreEqual(adaptive, loaded.Adaptive);
            Assert.IsTrue(loaded.Adaptive!.IsReady);
            Assert.IsTrue(ModelTierScope.Of(loaded, null, SpaceAssignments.Empty).IsAdaptiveReady);
            Assert.IsFalse(ModelTierScope.Of(loaded with { Adaptive = AdaptiveModelSettings.Empty }, null, SpaceAssignments.Empty).IsAdaptiveReady);
            Assert.IsFalse(ModelTierScope.Of(loaded with { Adaptive = null }, null, SpaceAssignments.Empty).IsAdaptiveReady);

            // Saving the tiers again keeps it; taking it out writes no table.
            store.SaveGlobalModelSettings(loaded with { Tiers = Read(complex: ["claude-code:opus@high"], standard: [], quick: ["claude-code:haiku@high"]) });
            Assert.AreEqual(adaptive, store.LoadGlobalModelSettings().Adaptive);
            store.SaveGlobalModelSettings(loaded with { Adaptive = null });
            Assert.DoesNotContain("adaptive", File.ReadAllText(store.ConfigPath));
        });

        // A table that names no level sets Adaptive up without a level: it cannot be chosen yet.
        Assert.AreEqual(AdaptiveModelSettings.Empty, ModelSettings.Read(new CodeAltaModelSettingsDocument { Adaptive = new() }).Adaptive);
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent("[models.adaptive]\nlevel = \"huge\"\n[models.adaptive.low]\nmodel = \"haiku\"\ncritics = [\"codex:gpt-6.1-sol@low,high\"]\n");
        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "models.adaptive.level");
        StringAssert.Contains(result.Message, "models.adaptive.low.model");
        StringAssert.Contains(result.Message, "models.adaptive.low.critics[1]");
        Assert.IsFalse(CodeAltaConfigStore.ValidateGlobalConfigContent("[models.adaptive.high]\ncritics = [\"claude-code:opus@high\"]\n").IsValid);
    }

    [TestMethod]
    public void SpaceAdaptive_RoundTripsAllLevels_AndDistinguishesEmptyFromInherited()
    {
        var yaml = new CatalogYamlSerializer();
        var space = new SpaceDescriptor { Id = "studio", Name = "Studio" };
        var original = yaml.SerializeSpaceMarkdown(space);
        Assert.DoesNotContain("adaptive", original);
        Assert.IsTrue(yaml.DeserializeSpaceMarkdown(original).Settings.IsEmpty);

        var levels = new AdaptiveModelSettings(AdaptiveLevel.High,
        [
            Level(AdaptiveLevel.Low, "local:small"),
            Level(AdaptiveLevel.Medium, "codex:sol@medium", "claude:sonnet@high"),
            Level(AdaptiveLevel.High, "codex:sol@high", "claude:opus@high", "local:large"),
            Level(AdaptiveLevel.Max, "codex:sol@xhigh", "claude:opus", "local:large", "claude:sonnet"),
        ]);
        foreach (var adaptive in new[] { levels, AdaptiveModelSettings.Empty })
        {
            space.Settings = new SpaceSettings(new SpaceNewSessions { Adaptive = adaptive });
            Assert.IsFalse(space.Settings.IsEmpty);
            var written = yaml.SerializeSpaceMarkdown(space);
            StringAssert.Contains(written, "adaptive:");
            Assert.DoesNotContain("tiers:", written);
            var read = yaml.DeserializeSpaceMarkdown(written).Settings.Sanitized();
            Assert.AreEqual(space.Settings, read);
            Assert.AreNotSame(adaptive, read.NewSessions!.Adaptive);
            Assert.IsNull(read.Problem());
        }

        // Old keys and invalid models do not turn off other settings or cause a fallback to global levels.
        var edited = yaml.DeserializeSpaceMarkdown("""
            ---
            id: studio
            name: Studio
            new_sessions:
              agent_prompt: review
              adaptive:
                code: standard
                escalate: complex
                recheck: true
                low:
                  model: "local:small@low,high"
                medium:
                  model: "local:large"
                  critics: ["invalid", "local:small@high"]
            ---
            """).Settings.Sanitized();
        Assert.AreEqual("review", edited.NewSessions!.AgentPrompt);
        Assert.AreEqual(Level(AdaptiveLevel.Medium, "local:large", "local:small@high"), edited.NewSessions.Adaptive!.Levels.Single());
        var invalid = new SpaceSettings(new SpaceNewSessions { Adaptive = new(AdaptiveLevel.Low, [Level(AdaptiveLevel.Low, "local:small@low,high")]) });
        Assert.IsNotNull(invalid.Problem());
    }

    [TestMethod]
    public void SpaceAdaptive_FiltersBothSources_AndOverridesIndependentlyOfTiers()
    {
        var assignments = SpaceAssignments.Parse("[providers.private]\nspaces = [\"personal\"]\n");
        var space = new SpaceDescriptor { Id = "studio", Name = "Studio" };
        var settings = ModelSettings.Default with
        {
            Adaptive = new(AdaptiveLevel.High, [Level(AdaptiveLevel.Medium, "shared:usual", "private:critic", "shared:critic"),
                Level(AdaptiveLevel.High, "private:large")]),
        };
        var inherited = ModelTierScope.Of(settings, space, assignments);
        Assert.IsFalse(inherited.AdaptiveFromSpace);
        Assert.AreEqual(Level(AdaptiveLevel.Medium, "shared:usual", "shared:critic"), inherited.Adaptive!.Resolve(null));
        Assert.AreEqual(2, settings.Adaptive.Levels.Count);

        space.Settings = new SpaceSettings(new SpaceNewSessions
        {
            Adaptive = new(AdaptiveLevel.Max, [Level(AdaptiveLevel.Max, "shared:own", "PRIVATE:critic")]),
        });
        var own = ModelTierScope.Of(settings, space, assignments);
        Assert.IsTrue(own.AdaptiveFromSpace);
        Assert.IsFalse(own.FromSpace);
        Assert.AreEqual(Level(AdaptiveLevel.Max, "shared:own"), own.Adaptive!.Resolve(null));
        space.Settings = new SpaceSettings(new SpaceNewSessions { Adaptive = new(AdaptiveLevel.Low, [Level(AdaptiveLevel.Low, "private:small")]) });
        Assert.IsFalse(ModelTierScope.Of(settings, space, assignments).IsAdaptiveReady);
        space.Settings = new SpaceSettings(new SpaceNewSessions { Adaptive = AdaptiveModelSettings.Empty });
        Assert.IsFalse(ModelTierScope.Of(settings, space, assignments).IsAdaptiveReady);
    }

    [TestMethod]
    public void Adaptive_ReadsTheKeysOfItsFirstVersion_AndIgnoresThem()
    {
        // A file of October 2026 still loads; its tiers no longer drive Adaptive, which needs levels now.
        const string Older = "[models.adaptive]\ncode = \"quick\"\nescalate = \"complex\"\nrecheck = true\n";
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent(Older).IsValid);
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent("[models.adaptive]\ncode = \"cheap\"\n").IsValid);
        Assert.AreEqual(AdaptiveModelSettings.Empty,
            ModelSettings.Read(new CodeAltaModelSettingsDocument { Adaptive = new() { Code = "standard", Escalate = "complex", Recheck = false } }).Adaptive);
        WithStore(store =>
        {
            File.WriteAllText(store.ConfigPath, Older + "[models.adaptive.medium]\nmodel = \"codex:gpt-6.1-sol@low\"\n");
            var loaded = store.LoadGlobalModelSettings();
            Assert.AreEqual(AdaptiveLevel.Medium, loaded.Adaptive!.Levels.Single().Level);
            // Saved again, the file keeps the levels and drops the keys of the first version.
            store.SaveGlobalModelSettings(loaded);
            var content = File.ReadAllText(store.ConfigPath);
            Assert.DoesNotContain("escalate", content);
            StringAssert.Contains(content, "[models.adaptive.medium]");
        });
    }

    [TestMethod]
    public void Adaptive_ResolvesTheLevelOfASession_ToTheNearestLevelThatIsSet()
    {
        var low = Level(AdaptiveLevel.Low, "codex:gpt-6.1-sol@low");
        var high = Level(AdaptiveLevel.High, "codex:gpt-6.1-sol@medium", "claude-code:sonnet@high");
        var adaptive = new AdaptiveModelSettings(AdaptiveLevel.Medium, [low, high]);
        Assert.AreEqual(high, adaptive.Resolve(AdaptiveLevel.High));
        // The default level is not set: the nearest one, the cheaper on a tie.
        Assert.AreEqual(low, adaptive.Resolve(null));
        Assert.AreEqual(high, adaptive.Resolve(AdaptiveLevel.Max));
        Assert.IsNull(AdaptiveModelSettings.Empty.Resolve(AdaptiveLevel.Low));
        Assert.AreEqual(AdaptiveLevel.Max, AdaptiveLevels.Parse(" MAX "));
        Assert.IsNull(AdaptiveLevels.Parse("xhigh"));
    }

    [TestMethod]
    public void AdaptiveProposals_CombineTwoFamilies_PreferSubscriptions_AndFallBackOnOneFamily()
    {
        var both = AdaptiveProposals.Propose(
        [
            new("openai", "gpt-6.2-sol", Subscription: false),
            new("codex", "gpt-6.2-sol", Subscription: true),
            new("codex", "gpt-6.3-astra", Subscription: true),
            new("claude-code", "sonnet", Subscription: true),
            new("claude-code", "opus", Subscription: true),
            new("claude-code", "haiku", Subscription: true),
        ]);
        Assert.AreEqual("codex:gpt-6.2-sol@medium <- claude-code:sonnet@low", Written(both, AdaptiveLevel.Low), "Haiku is not proposed.");
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:sonnet@high", Written(both, AdaptiveLevel.Medium));
        Assert.AreEqual("codex:gpt-6.3-astra@medium <- claude-code:opus@medium", Written(both, AdaptiveLevel.High));
        Assert.AreEqual("codex:gpt-6.3-astra@high <- claude-code:opus@high", Written(both, AdaptiveLevel.Max));

        // Without GPT-6.3 Astra, High and Max run on Sol thinking longer; Claude Fable 5.2 is not proposed.
        var wider = AdaptiveProposals.Propose(
        [
            new("codex", "gpt-6.2-sol", true),
            new("codex", "gpt-6.1-sol", true),
            new("claude-code", "sonnet", true, "Sonnet 5.6"),
            new("claude-code", "opus", true, "Opus 5.6"),
            new("claude-code", "fable", true, "Fable 5.2"),
        ]);
        Assert.AreEqual("codex:gpt-6.2-sol@medium <- claude-code:sonnet@low", Written(wider, AdaptiveLevel.Low));
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:sonnet@high", Written(wider, AdaptiveLevel.Medium));
        Assert.AreEqual("codex:gpt-6.2-sol@high <- claude-code:opus@medium", Written(wider, AdaptiveLevel.High));
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:opus@high", Written(wider, AdaptiveLevel.Max));

        // Without Opus, Sonnet is the critic of every level.
        var sonnetOnly = AdaptiveProposals.Propose([new("codex", "gpt-6.2-sol", true), new("claude-code", "sonnet", true, "Sonnet 5.6")]);
        Assert.AreEqual("codex:gpt-6.2-sol@high <- claude-code:sonnet@medium", Written(sonnetOnly, AdaptiveLevel.High));
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:sonnet@high", Written(sonnetOnly, AdaptiveLevel.Max));

        var openAi = AdaptiveProposals.Propose([new("openai", "gpt-6.2-sol", Subscription: false)]);
        Assert.AreEqual(4, openAi.Count);
        Assert.AreEqual(0, openAi.Single(level => level.Level == AdaptiveLevel.Low).Critics.Count);
        Assert.AreEqual("openai:gpt-6.2-sol@high", openAi.Single(level => level.Level == AdaptiveLevel.High).Critics.Single().Format());
        Assert.AreEqual(0, AdaptiveProposals.Propose([new("codex", "gpt-6.1-sol", true), new("codex", "gpt-6.3-astra", true)]).Count, "Sol 6.2 makes the proposal.");

        var claude = AdaptiveProposals.Propose([new("anthropic", "claude-sonnet-5-6", false), new("anthropic", "claude-opus-5-6", false), new("anthropic", "claude-haiku-5-5", false)]);
        Assert.AreEqual("anthropic:claude-sonnet-5-6@low", Written(claude, AdaptiveLevel.Low), "Sonnet at a low effort, not Haiku.");
        Assert.AreEqual("anthropic:claude-sonnet-5-6@high", claude.Single(level => level.Level == AdaptiveLevel.Medium).Model.Format());
        Assert.AreEqual("anthropic:claude-opus-5-6@high", claude.Single(level => level.Level == AdaptiveLevel.Medium).Critics.Single().Format());

        Assert.AreEqual(0, AdaptiveProposals.Propose([new("other", "llama", false)]).Count);
        Assert.AreEqual(0, AdaptiveProposals.Propose([new("claude-code", "haiku", true, "Haiku 5.5")]).Count, "Haiku alone makes no proposal.");
    }

    [TestMethod]
    public void AdaptiveProposals_TakeTheClaudeModelsAsClaudeCodeNamesThem_AndNotTheOnesBeforeThem()
    {
        // The models as Claude Code 2.1.354 lists them: an alias for the newest version, the id for the one before it.
        var listed = AdaptiveProposals.Propose(
        [
            new("codex", "gpt-6.2-sol", true, "GPT-6.2-Sol"),
            new("claude-code", "claude-opus-5-5", true, "Opus 5.5"),
            new("claude-code", "claude-sonnet-5-5", true, "Sonnet 5.5"),
            new("claude-code", "opus", true, "Opus 5.6"),
            new("claude-code", "fable", true, "Fable 5.2"),
            new("claude-code", "sonnet", true, "Sonnet 5.6"),
            new("claude-code", "haiku", true, "Haiku 5.5"),
        ]);
        Assert.AreEqual("codex:gpt-6.2-sol@medium <- claude-code:sonnet@low", Written(listed, AdaptiveLevel.Low));
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:sonnet@high", Written(listed, AdaptiveLevel.Medium));
        Assert.AreEqual("codex:gpt-6.2-sol@high <- claude-code:opus@medium", Written(listed, AdaptiveLevel.High));
        Assert.AreEqual("codex:gpt-6.2-sol@max <- claude-code:opus@high", Written(listed, AdaptiveLevel.Max));

        // An older CLI, whose aliases are still the 5.5 models: they are not proposed.
        var older = AdaptiveProposals.Propose(
        [
            new("codex", "gpt-6.2-sol", true, "GPT-6.2-Sol"),
            new("claude-code", "opus", true, "Opus 5.5"),
            new("claude-code", "sonnet", true, "Sonnet 5.5"),
        ]);
        Assert.AreEqual("codex:gpt-6.2-sol@medium", Written(older, AdaptiveLevel.Medium));
    }

    // A proposed level as one line: the model of its turns, then its critics.
    private static string Written(IReadOnlyList<AdaptiveLevelSettings> proposal, AdaptiveLevel level)
    {
        var found = proposal.Single(each => each.Level == level);
        return found.Critics.Count == 0 ? found.Model.Format() : $"{found.Model.Format()} <- {string.Join(", ", found.Critics.Select(static critic => critic.Format()))}";
    }

    private static AdaptiveLevelSettings Level(AdaptiveLevel level, string model, params string[] critics)
        => new(level, Target(model), [.. critics.Select(Target)]);

    private static ModelTierTarget Target(string written)
        => ModelTierTarget.TryParse(written, out var target, out var error) ? target : throw new AssertFailedException(error ?? written);

    [TestMethod]
    public void InvalidTargets_FailTheValidationOfTheFile()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent("[models.tiers]\nquick = [\"haiku\"]\n");
        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(result.Message, "models.tiers.quick[1]");
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent("[models.tiers]\nquick = [\"claude-code:haiku@low\"]\n").IsValid);
    }

    private static ModelTierSettings Read(string[] complex, string[] standard, string[] quick)
        => ModelSettings.Read(new CodeAltaModelSettingsDocument
        {
            Tiers = new CodeAltaModelTiersDocument { Complex = [.. complex], Standard = [.. standard], Quick = [.. quick] },
        }).Tiers;

    private static void WithStore(Action<CodeAltaConfigStore> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-model-tiers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { action(new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = root })); }
        finally { Directory.Delete(root, recursive: true); }
    }
}
