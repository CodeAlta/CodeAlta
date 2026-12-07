using System.Xml.Linq;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Tests;

/// <summary>How the prompt lists skills within its budget, in rank order and stably from turn to turn.</summary>
[TestClass]
public sealed class SkillPromptCatalogTests
{
    [TestMethod]
    public void AutoKeepsDescriptionsPastTheOldCutoffsWhileFullAndCompactKeepTheirFormats()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-skill-prompt-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var app = Path.Combine(root, "app");
            var prompts = Path.Combine(app, "content", "prompts");
            Directory.CreateDirectory(Path.Combine(prompts, "agents"));
            Directory.CreateDirectory(Path.Combine(prompts, "system"));
            File.WriteAllText(Path.Combine(prompts, "agents", "default.prompt.md"), "---\nname: Fixture\nskills: true\nruntime_context: false\ntool_guidance: false\n---\nFixture prompt.");
            File.WriteAllText(Path.Combine(prompts, "system", "default.system-prompt.md"), "Fixture system.");
            var options = new CatalogOptions { GlobalRoot = Path.Combine(root, "global") };
            var skills = Path.Combine(options.GlobalRoot, "skills");
            void Skills(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var folder = Directory.CreateDirectory(Path.Combine(skills, $"skill-{i:00}")).FullName;
                    File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: skill-{i:00}\ndescription: Does task {i}. It has a long description that the short form leaves out.\n---\n# Skill {i}\n");
                }
            }

            Skills(5);
            var mode = "auto";
            string Instructions()
            {
                var template = new AgentInstructionTemplateProvider(new SkillCatalog([new UserCodeAltaSkillRootProvider()]), options,
                    new FileSystemPromptContentLocator(app), null, new(Path.Combine(root, "home"), root))
                {
                    SkillPromptCatalog = (_, _) => mode,
                };
                var bundle = template.BuildGeneralInstructions(Session(options.GlobalRoot), null, "model");
                return $"{bundle.SystemMessage}\n{bundle.DeveloperInstructions}";
            }

            // Few skills: the whole list, as before search.
            var few = Instructions();
            StringAssert.Contains(few, "It has a long description");
            Assert.DoesNotContain(AgentInstructionTemplateProvider.SearchHint, few);

            Skills(13);
            var many = Instructions();
            StringAssert.Contains(many, "Does task 12. It has a long description");
            mode = "full";
            Assert.AreEqual(many, Instructions());
            mode = "compact";
            many = Instructions();
            StringAssert.Contains(many, AgentInstructionTemplateProvider.SearchHint);
            StringAssert.Contains(many, "<skill name=\"skill-12\"");
            Assert.DoesNotContain("the short form leaves out", many);
            // The one line is the title of the skill, from its first heading.
            StringAssert.Contains(many, ">Skill 12</skill>");
            Assert.AreEqual(many, Instructions(), "the prompt is the same from turn to turn while nothing is installed");

            // Beyond sixty: the count per scope.
            Skills(70);
            var counts = Instructions();
            StringAssert.Contains(counts, "count=\"70\"");
            Assert.DoesNotContain("<skill name=", counts);

            // full keeps the whole list whatever the number, as a host without search does.
            mode = "full";
            StringAssert.Contains(Instructions(), "the short form leaves out");
            mode = "auto";
            var overBudget = Instructions();
            StringAssert.Contains(overBudget, "<skill name=\"skill-69\"");
            Assert.DoesNotContain("<scope location=", overBudget);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public void BudgetedAutoReservesNamesAndPrioritizesDescriptionsAndLateCues()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-skill-preferred-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var app = Path.Combine(root, "app");
            var prompts = Path.Combine(app, "content", "prompts");
            Directory.CreateDirectory(Path.Combine(prompts, "agents"));
            Directory.CreateDirectory(Path.Combine(prompts, "system"));
            File.WriteAllText(Path.Combine(prompts, "agents", "default.prompt.md"), "---\nname: Fixture\nskills: true\nruntime_context: false\ntool_guidance: false\n---\nFixture prompt.");
            File.WriteAllText(Path.Combine(prompts, "system", "default.system-prompt.md"), "Fixture system.");
            var options = new CatalogOptions { GlobalRoot = Path.Combine(root, "global") };
            var builtIn = Path.Combine(root, "builtin");
            var builtInFolder = Directory.CreateDirectory(Path.Combine(builtIn, "codealta-runtime")).FullName;
            File.WriteAllText(Path.Combine(builtInFolder, "SKILL.md"), "---\nname: codealta-runtime\ndescription: How CodeAlta works, in full whatever the number of skills.\n---\n# CodeAlta runtime\n");
            void Skills(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var folder = Directory.CreateDirectory(Path.Combine(options.GlobalRoot, "skills", $"skill-{i:00}")).FullName;
                    File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: skill-{i:00}\ndescription: Does task {i}. {new string('x', 130)}. Never use when cue {i} & input <matches>.\n---\n# Skill {i}\n");
                }
            }

            long? window = 300_000;
            IReadOnlyList<string> preferred = ["skill-03", "not-installed", "SKILL-01"];
            var asked = new List<PreferredSkillsRequest>();
            var catalog = new SkillCatalog([new UserCodeAltaSkillRootProvider(), new BuiltInCodeAltaSkillRootProvider(builtIn)]);
            string Instructions()
            {
                var template = new AgentInstructionTemplateProvider(catalog, options, new FileSystemPromptContentLocator(app), null, new(Path.Combine(root, "home"), root))
                {
                    SkillPromptCatalog = (_, _) => "auto",
                    SkillContextSize = (_, model, _) => model == "model" ? window : null,
                    PreferredSkills = request => { asked.Add(request); return preferred; },
                };
                var bundle = template.BuildGeneralInstructions(Session(options.GlobalRoot), null, "model");
                return $"{bundle.SystemMessage}\n{bundle.DeveloperInstructions}";
            }

            static int At(string text, string name) => text.IndexOf($"<skill name=\"{name}\"", StringComparison.Ordinal);

            // Few skills: the whole list, CodeAlta's first, then the preferred ones in their order.
            Skills(5);
            var few = Instructions();
            StringAssert.Contains(few, AgentInstructionTemplateProvider.PreferredHint);
            Assert.IsTrue(At(few, "codealta-runtime") < At(few, "skill-03") && At(few, "skill-03") < At(few, "skill-01") && At(few, "skill-01") < At(few, "skill-00"), few);
            StringAssert.Contains(few, "<skill name=\"skill-03\" preferred=\"true\"");
            StringAssert.Contains(few, "<skill name=\"skill-00\" preferred=\"false\"");
            Assert.DoesNotContain("not-installed", few);
            Assert.AreEqual(("s1", "default"), (asked[0].SessionId, asked[0].SpaceId));

            Directory.CreateDirectory(options.GlobalRoot);
            File.WriteAllText(options.ConfigPath, "[search]\nprompt_catalog_min_chars = 2200\n");
            Skills(20);
            window = null;
            var many = Instructions();
            StringAssert.Contains(many, "How CodeAlta works, in full");
            StringAssert.Contains(many, "Does task 3. " + new string('x', 130));
            StringAssert.Contains(many, "Never use when cue 4 &amp; input &lt;matches&gt;.");
            var xml = many[many.IndexOf("<available_skills>", StringComparison.Ordinal)..(many.IndexOf("</available_skills>", StringComparison.Ordinal) + "</available_skills>".Length)];
            var entries = XElement.Parse(xml).Elements("skill").ToArray();
            Assert.HasCount(21, entries);
            var shortened = entries.Count(entry => entry.Attribute("name")?.Value.StartsWith("skill-", StringComparison.Ordinal) == true
                && !entry.Value.StartsWith("Does task", StringComparison.Ordinal));
            StringAssert.Contains(many, $"Descriptions shortened: {shortened}; skills omitted: 0.");
            Assert.IsTrue(At(many, "skill-19") >= 0);
            var body = many[many.IndexOf("Filesystem skills", StringComparison.Ordinal)..].Split("alta skill show <name>`.")[0];
            Assert.IsLessThanOrEqualTo(2200, body.Length + "alta skill show <name>`.".Length);
            window = 300_000;
            Assert.DoesNotContain("Descriptions shortened:", Instructions());
            window = null;
            Assert.AreEqual(many, Instructions(), "the same ranking gives the same prompt");

            // Even the names alone no longer fit.
            Skills(90);
            var counts = Instructions();
            Assert.IsTrue(At(counts, "codealta-runtime") >= 0 && At(counts, "codealta-runtime") < At(counts, "skill-03") && At(counts, "skill-03") < At(counts, "skill-01"), counts);
            var listed = counts.Split("<skill name=").Length - 1;
            Assert.IsLessThan(91, listed);
            StringAssert.Contains(counts, $"skills omitted: {91 - listed}.");
            Assert.AreEqual(counts, Instructions());

            // At most eight are preferred, and none without a ranking.
            preferred = [.. Enumerable.Range(0, 20).Select(static i => $"skill-{i:00}")];
            window = 300_000;
            Assert.AreEqual(8, Instructions().Split("\" preferred=\"true\"").Length - 1);
            preferred = [];
            var none = Instructions();
            Assert.DoesNotContain(AgentInstructionTemplateProvider.PreferredHint, none);
            Assert.DoesNotContain("preferred=\"true\"", none);
            StringAssert.Contains(none, "How CodeAlta works, in full");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task HiddenSkillsMayBeBoundButNeverCrossSpacesOrSurviveAPromptSwitch()
    {
        var root = Directory.CreateTempSubdirectory("codealta-bound-").FullName;
        try
        {
            var global = new CatalogOptions { GlobalRoot = root };
            var agents = Directory.CreateDirectory(Path.Combine(root, "prompts", "agents")).FullName;
            File.WriteAllText(Path.Combine(agents, "bound.prompt.md"), "---\nname: Bound\nskills:\n  - private-skill\n  - excluded\n---\nBody");
            foreach (var name in new[] { "private-skill", "excluded" })
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, "skills", name));
                File.WriteAllText(Path.Combine(folder.FullName, "SKILL.md"), $"---\nname: {name}\ndescription: Bound test.\ndisable-model-invocation: true\n---\n{name} body.");
            }
            File.WriteAllText(global.ConfigPath, "[skills.spaces]\nexcluded = [\"business\"]");
            var template = new AgentInstructionTemplateProvider(new SkillCatalog([new UserCodeAltaSkillRootProvider()]), global);
            var session = Session(root);
            var bound = await template.BuildCoordinatorInstructionsAsync(session, null, null, "bound", default);
            StringAssert.Contains(bound.DeveloperInstructions!, "private-skill body.");
            StringAssert.Contains(bound.DeveloperInstructions!, Path.Combine(root, "skills", "private-skill"));
            Assert.DoesNotContain("excluded body.", bound.DeveloperInstructions!);
            var other = await template.BuildCoordinatorInstructionsAsync(session, null, null, "default", default);
            Assert.DoesNotContain("private-skill body.", other.DeveloperInstructions!);
            Assert.DoesNotContain("<skill name=\"private-skill\"", other.DeveloperInstructions!);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task PromptIncludesWhenToUseAndPaths_AndHidesNonUserInvocableSkillsFromPromptPicker()
    {
        var root = Directory.CreateTempSubdirectory("codealta-skill-meta-").FullName;
        try
        {
            var global = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName };
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var claudeSkill = Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "cs-rules")).FullName;
            File.WriteAllText(Path.Combine(claudeSkill, "SKILL.md"),
                "---\ndescription: C# coding guidelines.\nwhen_to_use: Apply whenever editing C# files.\npaths:\n  - \"src/**/*.cs\"\nuser-invocable: false\n---\nAlways use file-scoped namespaces.\n");
            var invocableSkill = Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "pr-review")).FullName;
            File.WriteAllText(Path.Combine(invocableSkill, "SKILL.md"),
                "---\ndescription: Review a pull request.\nargument-hint: \"[pr-number]\"\n---\nReview the PR.\n");

            var catalog = new SkillCatalog([new ProjectClaudeSkillRootProvider()]);
            var template = new AgentInstructionTemplateProvider(catalog, global);
            var projectDescriptor = new ProjectDescriptor { Id = "p1", Slug = "p1", ProjectPath = project };
            var session = new SessionViewDescriptor
            {
                SessionId = "s1", ProviderId = "prov", ProviderKey = "prov", Kind = SessionViewKind.ProjectSession, Status = SessionViewStatus.Active,
                Title = "s1", WorkingDirectory = project, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow,
            };
            var built = await template.BuildCoordinatorInstructionsAsync(session, projectDescriptor, null, "default", default);

            StringAssert.Contains(built.DeveloperInstructions!, "Apply whenever editing C# files.");
            StringAssert.Contains(built.DeveloperInstructions!, "paths=\"src/**/*.cs\"");
            StringAssert.Contains(built.DeveloperInstructions!, "location=\"project .claude/skills\"");

            // `user-invocable: false` stays model-visible above, but is omitted from `/` prompt picker.
            var sessionViewCatalog = new SessionViewCatalog(global);
            await using var hub = new AgentHub(new CodeAlta.Agent.ModelProviderRegistry(), global.GlobalRoot);
            await using var runtime = new SessionRuntimeService(
                hub,
                new CodeAlta.Agent.AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()),
                new ProjectCatalog(global),
                sessionViewCatalog,
                template,
                global,
                catalog);
            var offered = await runtime.ListPromptSkillsAsync(projectDescriptor, null);
            Assert.IsFalse(offered.Any(static s => s.Name == "cs-rules"));
            var pr = offered.Single(static s => s.Name == "pr-review");
            Assert.AreEqual("[pr-number]", pr.Frontmatter.ArgumentHint);

            // Manual-only skill is refused when modelVisibleOnly is true (agent caller), but still activates via `/name`
            // and expands `${CLAUDE_PROJECT_DIR}` to the session's active git worktree instead of the primary checkout.
            var manualSkill = Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "deploy-check")).FullName;
            File.WriteAllText(Path.Combine(manualSkill, "SKILL.md"),
                "---\ndescription: Deploy check.\ndisable-model-invocation: true\n---\nInspect `${CLAUDE_PROJECT_DIR}`.\n");
            var worktree = Directory.CreateDirectory(Path.Combine(root, "worktree-feature")).FullName;
            var projectCatalog = new ProjectCatalog(global);
            var savedProject = await projectCatalog.UpsertFromPathAsync(project);
            await using var runtime2 = new SessionRuntimeService(
                hub,
                new CodeAlta.Agent.AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()),
                projectCatalog,
                sessionViewCatalog,
                template,
                global,
                catalog);
            var wtSession = new SessionViewDescriptor
            {
                SessionId = "s-wt", ProjectRef = savedProject.Id, ProviderId = "prov", ProviderKey = "prov",
                Kind = SessionViewKind.ProjectSession, Status = SessionViewStatus.Active, Title = "wt",
                WorkingDirectory = worktree, WorktreeDirectory = worktree,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow,
            };
            var execOpts = new SessionExecutionOptions
            {
                ProviderId = new CodeAlta.Agent.ModelProviderId("prov"),
                WorkingDirectory = worktree,
                ProjectRoots = [project],
                OnPermissionRequest = static (_, _) => Task.FromResult(new CodeAlta.Agent.AgentPermissionDecision(CodeAlta.Agent.AgentPermissionDecisionKind.Deny)),
            };
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime2.CreateSkillActivationAsync(wtSession, execOpts, "deploy-check", modelVisibleOnly: true));
            var direct = await runtime2.CreateSkillActivationAsync(wtSession, execOpts, "deploy-check", modelVisibleOnly: false);
            StringAssert.Contains(direct.Payload, $"Inspect `{Path.GetFullPath(worktree)}`.");
            Assert.DoesNotContain($"Inspect `{Path.GetFullPath(project)}`.", direct.Payload);

            var promptNotes = await runtime2.ResolvePromptSkillsAsync(wtSession, "Please run /deploy-check now", default);
            Assert.HasCount(1, promptNotes);
            var hostContext = (CodeAlta.Agent.AgentInputItem.HostContext)promptNotes[0];
            StringAssert.Contains(hostContext.Value, $"Inspect `{Path.GetFullPath(worktree)}`.");
            Assert.DoesNotContain($"Inspect `{Path.GetFullPath(project)}`.", hostContext.Value);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static SessionViewDescriptor Session(string root)
        => new()
        {
            SessionId = "s1", ProviderId = "prov", ProviderKey = "prov", Kind = SessionViewKind.GlobalSession, Status = SessionViewStatus.Active,
            Title = "s1", WorkingDirectory = root, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow,
        };
}
