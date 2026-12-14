using System.Globalization;
using System.Text.RegularExpressions;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SkillCatalogTests
{
    [TestMethod]
    public async Task OtherTools_UserPrecedenceAndLabelsAreIndependentOfFolderNames()
    {
        using var temp = TempDirectory.Create();
        var home = Path.Combine(temp.Path, "home");
        var global = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName;
        var shared = Path.Combine(home, ".agents", "skills");
        var claude = Path.Combine(temp.Path, "z", "skills");
        var copilot = Path.Combine(temp.Path, "a", "skills");
        foreach (var root in new[] { shared, claude, copilot })
            await WriteSkillAsync(Path.Combine(root, "repeat"), "repeat", "Repeated skill.");

        var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = global, OtherToolEnvironment = new("~/ignored", "~/../a") });
        File.WriteAllText(config.ConfigPath, "[other_tools.claude]\nfolder = '~/../z'\n");
        var tools = config.LoadOtherTools(home);
        Assert.AreEqual(Agent.OtherToolFolderOrigin.Setting, tools.Claude.Origin);
        Assert.AreEqual(Agent.OtherToolFolderOrigin.Variable, tools.Copilot.Origin);
        Assert.AreEqual(Agent.OtherToolFolderOrigin.Default, tools.Shared.Origin);
        var skills = await new SkillCatalog().ListAsync(SkillCatalogQuery.ForProject(config, global, home, null, null, null));
        var copies = skills.Where(skill => skill.Name == "repeat").ToArray();
        CollectionAssert.AreEqual(new[] { SkillSourceKind.UserCommon, SkillSourceKind.UserClaude, SkillSourceKind.UserCopilot }, copies.Select(skill => skill.SourceKind).ToArray());
        Assert.IsFalse(copies[0].IsShadowed);
        Assert.IsTrue(copies[1].IsShadowed && copies[2].IsShadowed);
        Assert.IsNull(copies[0].MovedSkillsFolder);
        Assert.AreEqual(claude, copies[1].MovedSkillsFolder);
        Assert.AreEqual(copilot, copies[2].MovedSkillsFolder);
    }

    [TestMethod]
    public void OtherTools_InvalidOrMissingSourcesNeverFallBack()
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        var file = Path.Combine(home, "file");
        File.WriteAllText(file, "not a directory");
        foreach (var path in new[] { "relative", file, Path.GetPathRoot(home)!, home, "~", "~/.alta" })
        {
            var tool = Agent.OtherToolFolders.Resolve(home, claudeFolder: path).Claude;
            Assert.IsNotNull(tool.Error, path);
            Assert.IsFalse(tool.Exists);
            Assert.IsNull(tool.AgentsRoot);
            Assert.IsNull(tool.SkillsRoot);
            Assert.IsNull(tool.InstructionsRoot);
        }

        var missing = Agent.OtherToolFolders.Resolve(home, claudeFolder: "~/missing").Claude;
        Assert.AreEqual(Path.Combine(home, "missing"), missing.Folder);
        Assert.IsNull(missing.Error);
        Assert.IsFalse(missing.Exists);
        var profile = Agent.OtherToolFolders.Resolve(null, claudeFolder: home, environment: new(home, home));
        Assert.IsNull(profile.Claude.Folder);
        Assert.IsNull(profile.Copilot.Folder);
        Assert.IsNull(profile.Shared.Folder);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_DiscoversProjectAndUserRoots()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "repo-main");
        var userHome = Path.Combine(temp.Path, "user-home");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(userHome);

        await WriteSkillAsync(Path.Combine(projectRoot, ".alta", "skills", "project-alta-skill"), "project-alta-skill", "Project CodeAlta skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "project-common-skill"), "project-common-skill", "Project common skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(userHome, ".alta", "skills", "user-alta-skill"), "user-alta-skill", "User CodeAlta skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(userHome, ".agents", "skills", "user-common-skill"), "user-common-skill", "User common skill.").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var descriptors = await catalog.ListAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        ProjectRoots = [projectRoot],
                        UserCodeAltaRoot = Path.Combine(userHome, ".alta"),
                        UserProfileRoot = userHome,
                    },
                })
            .ConfigureAwait(false);

        Assert.AreEqual(14, descriptors.Count);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "artifact-design-system").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "artifact-page").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "artifact-slides").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "codealta-plugin-runtime").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "codealta-model-servers").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "codealta-fleet").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "document-conversion").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "improve-codebase-health").SourceKind);
        Assert.AreEqual(SkillSourceKind.Builtin, descriptors.Single(x => x.Name == "ultra-profiler").SourceKind);
        Assert.AreEqual(SkillSourceKind.ProjectAlta, descriptors.Single(x => x.Name == "project-alta-skill").SourceKind);
        Assert.AreEqual(SkillSourceKind.ProjectCommon, descriptors.Single(x => x.Name == "project-common-skill").SourceKind);
        Assert.AreEqual(SkillSourceKind.UserAlta, descriptors.Single(x => x.Name == "user-alta-skill").SourceKind);
        Assert.AreEqual(SkillSourceKind.UserCommon, descriptors.Single(x => x.Name == "user-common-skill").SourceKind);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_AcceptsTheFieldsOfSkillToolsInEveryFolder_AndHonorsDisableModelInvocation()
    {
        using var temp = TempDirectory.Create();
        var userHome = Path.Combine(temp.Path, "home");
        // What `npx skills add` leaves in ~/.agents/skills: fields of the Copilot format.
        Directory.CreateDirectory(Path.Combine(userHome, ".agents", "skills", "manual"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".agents", "skills", "manual", "SKILL.md"),
            "---\nname: manual\ndescription: Only when asked by name.\nargument-hint: \"what for\"\nuser-invocable: true\ncontext: fork\ndisable-model-invocation: true\n---\n# Manual\n");
        await WriteSkillAsync(Path.Combine(userHome, ".agents", "skills", "plain"), "plain", "Offered to the model.");

        var descriptors = await new SkillCatalog().ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        });

        var manual = descriptors.Single(static skill => skill.Name == "manual");
        Assert.AreEqual((SkillSourceKind.UserCommon, true, false), (manual.SourceKind, manual.IsValid, manual.IsModelVisible),
            string.Join("; ", manual.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual(0, manual.Diagnostics.Count);

        var plain = descriptors.Single(static skill => skill.Name == "plain");
        Assert.IsTrue(plain.IsValid && plain.IsModelVisible);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_AcceptsTheTriggersOfASkill()
    {
        using var temp = TempDirectory.Create();
        var userHome = Path.Combine(temp.Path, "home");
        // A skill that lists the commands that start it, as other skill tools write it.
        Directory.CreateDirectory(Path.Combine(userHome, ".agents", "skills", "codereview-roasted"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".agents", "skills", "codereview-roasted", "SKILL.md"),
            "---\nname: codereview-roasted\ndescription: Brutally honest code review.\ntriggers:\n- /codereview-roasted\n---\n# Code review\n");

        var descriptors = await new SkillCatalog().ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        });

        var review = descriptors.Single(static skill => skill.Name == "codereview-roasted");
        Assert.IsTrue(review.IsValid && review.IsModelVisible, string.Join("; ", review.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual(0, review.Diagnostics.Count);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_AcceptsTheVersionOfASkill()
    {
        using var temp = TempDirectory.Create();
        var userHome = Path.Combine(temp.Path, "home");
        // A skill that gives its version as a field of its own, as other skill tools write it.
        Directory.CreateDirectory(Path.Combine(userHome, ".agents", "skills", "simple-english"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".agents", "skills", "simple-english", "SKILL.md"),
            "---\nname: simple-english\nversion: 1.2.0\ndescription: Writes technical text in simple English.\n---\n# Simple English\n");

        var descriptors = await new SkillCatalog().ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        });

        var english = descriptors.Single(static skill => skill.Name == "simple-english");
        Assert.IsTrue(english.IsValid && english.IsModelVisible, string.Join("; ", english.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual(0, english.Diagnostics.Count);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_KeepsTheTextEntriesOfMetadata_AndIgnoresTheOthersWithAWarning()
    {
        using var temp = TempDirectory.Create();
        var userHome = Path.Combine(temp.Path, "home");
        var skills = Path.Combine(userHome, ".agents", "skills");
        async Task WriteAsync(string name, string metadata)
        {
            Directory.CreateDirectory(Path.Combine(skills, name));
            await File.WriteAllTextAsync(Path.Combine(skills, name, "SKILL.md"),
                $"---\nname: {name}\ndescription: Test of metadata.\n{metadata}---\n# {name}\n");
        }

        await WriteAsync("flat", "metadata:\n  owner: tests\n  version: \"1\"\n");
        // A nested map, as the credits of a skill written by `npx skills`: dropped, the text entries stay.
        await WriteAsync("mixed", "metadata:\n  version: \"1\"\n  credits:\n    author: Someone\n    url: \"https://example.test\"\n  owner: tests\n");
        // Only nested values: the skill is still valid, with an empty metadata.
        await WriteAsync("nested-only", "metadata:\n  credits:\n    author: Someone\n");
        // Other values that are not text: a list and a number.
        await WriteAsync("other-values", "metadata:\n  tags:\n    - a\n    - b\n  count: 3\n  owner: tests\n");
        // Not a map at all: still an error.
        await WriteAsync("not-a-map", "metadata: some text\n");

        var descriptors = await new SkillCatalog().ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        });
        SkillDescriptor Get(string name) => descriptors.Single(skill => skill.Name == name);

        var flat = Get("flat");
        Assert.IsTrue(flat.IsValid && flat.IsModelVisible);
        Assert.AreEqual(0, flat.Diagnostics.Count, "Text entries only: nothing to report.");
        CollectionAssert.AreEquivalent(new[] { "owner", "version" }, flat.Frontmatter.Metadata.Keys.ToArray());

        var mixed = Get("mixed");
        Assert.IsTrue(mixed.IsValid && mixed.IsModelVisible, string.Join("; ", mixed.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        CollectionAssert.AreEquivalent(new[] { "owner", "version" }, mixed.Frontmatter.Metadata.Keys.ToArray(), "The entries after the nested map are read too.");
        var warning = mixed.Diagnostics.Single();
        Assert.AreEqual(("metadata-entries-ignored", SkillValidationSeverity.Warning, "metadata"), (warning.Code, warning.Severity, warning.FieldName));

        var nestedOnly = Get("nested-only");
        Assert.IsTrue(nestedOnly.IsValid && nestedOnly.IsModelVisible);
        Assert.AreEqual(0, nestedOnly.Frontmatter.Metadata.Count);
        Assert.AreEqual("metadata-entries-ignored", nestedOnly.Diagnostics.Single().Code);

        var otherValues = Get("other-values");
        Assert.IsTrue(otherValues.IsValid && otherValues.IsModelVisible);
        CollectionAssert.AreEqual(new[] { "owner" }, otherValues.Frontmatter.Metadata.Keys.ToArray());
        Assert.AreEqual(1, otherValues.Diagnostics.Count(static diagnostic => diagnostic.Code == "metadata-entries-ignored"), "One warning for the whole map, not one per entry.");

        var notAMap = Get("not-a-map");
        Assert.IsFalse(notAMap.IsValid);
        Assert.IsTrue(notAMap.Diagnostics.Any(static diagnostic => diagnostic.Code == "metadata-invalid" && diagnostic.Severity == SkillValidationSeverity.Error));
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_ReadsTheSkillsOfTheCopilotLayout_AsCopilotWritesThem()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "project");
        var userHome = Path.Combine(temp.Path, "home");
        // Exercise discovery inside a git repository so ignore rules anchored to the repo root cannot mask `.claude/`.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".git"));
        // A skill written for Copilot: fields of its own, and the tools as a list.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".github", "skills", "release-notes"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".github", "skills", "release-notes", "SKILL.md"),
            "---\nname: release-notes\ndescription: Writes the notes of a release.\nargument-hint: \"[version]\"\nuser-invocable: true\nallowed-tools:\n  - Read\n  - \"Bash(git log:*)\"\nsomething-new: 1\n---\n# Release notes\n\nBody.\n");
        Directory.CreateDirectory(Path.Combine(userHome, ".copilot", "skills", "quiet"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".copilot", "skills", "quiet", "SKILL.md"),
            "---\nname: quiet\ndescription: Only when asked by name.\ndisable-model-invocation: true\n---\n# Quiet\n");
        // One name in two folders of a project: the folder of the common layout comes before the one of Copilot.
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "shared"), "shared", "The common one.");
        await WriteSkillAsync(Path.Combine(projectRoot, ".github", "skills", "shared"), "shared", "The one of Copilot.");
        // A field that no tool writes is still an error outside a folder of Copilot.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".alta", "skills", "strict"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".alta", "skills", "strict", "SKILL.md"),
            "---\nname: strict\ndescription: Not of Copilot.\nsomething-new: x\n---\n# Strict\n");

        var descriptors = await new SkillCatalog().ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [projectRoot], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        });

        var notes = descriptors.Single(static skill => skill.Name == "release-notes");
        Assert.AreEqual((SkillSourceKind.ProjectCopilot, SkillScopeKind.Project, true, true), (notes.SourceKind, notes.Scope, notes.IsValid, notes.IsModelVisible),
            string.Join("; ", notes.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual("Read, Bash(git log:*)", notes.Frontmatter.AllowedTools);
        Assert.AreEqual(0, notes.Diagnostics.Count);
        Assert.IsTrue(notes.SourceKind.IsCopilot() && !SkillSourceKind.ProjectCommon.IsCopilot());

        var quiet = descriptors.Single(static skill => skill.Name == "quiet");
        Assert.AreEqual((SkillSourceKind.UserCopilot, SkillScopeKind.User, true, false), (quiet.SourceKind, quiet.Scope, quiet.IsValid, quiet.IsModelVisible),
            "A skill that asks not to be offered to the model is still one the user activates.");

        var shared = descriptors.Where(static skill => skill.Name == "shared").ToArray();
        CollectionAssert.AreEqual(new[] { (SkillSourceKind.ProjectCommon, false), (SkillSourceKind.ProjectCopilot, true) },
            shared.Select(static skill => (skill.SourceKind, skill.IsShadowed)).ToArray());

        var strict = descriptors.Single(static skill => skill.Name == "strict");
        Assert.IsFalse(strict.IsValid);
        Assert.IsTrue(strict.Diagnostics.Any(static diagnostic => diagnostic.Code == "unknown-frontmatter-field"));
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_ReadsClaudeSkillsLayout_AndHonorsClaudeSpecRules()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "project");
        var userHome = Path.Combine(temp.Path, "home");
        // Exercise discovery inside a git repository so ignore rules anchored to the repo root cannot mask `.claude/`.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".git"));

        // Claude project skill without frontmatter `name`: defaults to folder name.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "summarize-changes"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "summarize-changes", "SKILL.md"),
            "---\ndescription: Summarizes uncommitted git changes.\nwhen_to_use: Use when the user asks what changed.\nargument-hint: \"[branch]\"\npaths:\n  - \"src/**/*.cs\"\n  - \"tests/**/*.cs\"\ncontext: fork\nagent: Explore\neffort: high\nmodel: sonnet\nshell: bash\ncustom-claude-field: 42\n---\n# Summarize Changes\n\nRun \"${CLAUDE_SKILL_DIR}/scripts/diff.sh\" in \"${CLAUDE_PROJECT_DIR}\".\n");

        // Claude skill whose frontmatter `name` differs from directory name.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "deploy-staging"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "deploy-staging", "SKILL.md"),
            "---\nname: deploy\ndescription: Deploys the app.\ndisable-model-invocation: yes\n---\nDeploy steps.\n");

        // Claude user skill with no frontmatter at all: folder name + first non-empty line.
        Directory.CreateDirectory(Path.Combine(userHome, ".claude", "skills", "quick-notes"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".claude", "skills", "quick-notes", "SKILL.md"),
            "# Quick Notes\n\nKeep answers brief.\n");

        // Claude user skill with user-invocable: false (model-only background knowledge).
        Directory.CreateDirectory(Path.Combine(userHome, ".claude", "skills", "legacy-context"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".claude", "skills", "legacy-context", "SKILL.md"),
            "---\ndescription: Background context for legacy module.\nuser-invocable: false\n---\nDetails.\n");

        // `~/.claude/skills/synced/` (multi-account claude.ai sync cache and its `.staging/` copies), `.trash/`,
        // dot-prefixed folders under Claude roots, and `<project>/.claude/skills/synced/SKILL.md` are skipped.
        Directory.CreateDirectory(Path.Combine(userHome, ".claude", "skills", "synced", "org1_acct1", "pdf"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".claude", "skills", "synced", "org1_acct1", "pdf", "SKILL.md"),
            "---\ndescription: Work with PDF files.\n---\nPDF instructions.\n");
        Directory.CreateDirectory(Path.Combine(userHome, ".claude", "skills", "synced", "org1_acct1", ".staging", "22824", ".replaced-22824-abc"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".claude", "skills", "synced", "org1_acct1", ".staging", "22824", ".replaced-22824-abc", "SKILL.md"),
            "---\nname: pdf\ndescription: Staged copy.\n---\nStaged.\n");
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "synced"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "synced", "SKILL.md"),
            "---\ndescription: Should be ignored because synced is reserved.\n---\nIgnored.\n");
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", ".staging", "999", "summarize-changes"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", ".staging", "999", "summarize-changes", "SKILL.md"),
            "---\ndescription: Staged copy in project Claude root.\n---\nStaged.\n");
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", ".hidden-draft"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", ".hidden-draft", "SKILL.md"),
            "---\ndescription: Dot-folder under Claude root.\n---\nHidden.\n");
        Directory.CreateDirectory(Path.Combine(userHome, ".claude", "skills", ".trash", "2026-12-01", "deleted-skill"));
        await File.WriteAllTextAsync(Path.Combine(userHome, ".claude", "skills", ".trash", "2026-12-01", "deleted-skill", "SKILL.md"),
            "---\ndescription: Deleted skill in trash.\n---\nGone.\n");

        // Reserved `anthropic-skills` name is invalid in Claude roots.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "anthropic-skills"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "anthropic-skills", "SKILL.md"),
            "---\ndescription: Reserved.\n---\nReserved.\n");

        // Precedence: .agents/skills > .claude/skills > .github/skills.
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "shared-all"), "shared-all", "From common.");
        await WriteSkillAsync(Path.Combine(projectRoot, ".claude", "skills", "shared-all"), "shared-all", "From claude.");
        await WriteSkillAsync(Path.Combine(projectRoot, ".github", "skills", "shared-all"), "shared-all", "From copilot.");
        await WriteSkillAsync(Path.Combine(projectRoot, ".claude", "skills", "claude-vs-copilot"), "claude-vs-copilot", "From claude.");
        await WriteSkillAsync(Path.Combine(projectRoot, ".github", "skills", "claude-vs-copilot"), "claude-vs-copilot", "From copilot.");

        var catalog = new SkillCatalog();
        var query = new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [projectRoot], UserCodeAltaRoot = Path.Combine(userHome, ".alta"), UserProfileRoot = userHome },
        };
        var descriptors = await catalog.ListAsync(query);

        var summarize = descriptors.Single(static s => s.Name == "summarize-changes");
        Assert.AreEqual((SkillSourceKind.ProjectClaude, SkillScopeKind.Project, true, true), (summarize.SourceKind, summarize.Scope, summarize.IsValid, summarize.IsModelVisible),
            string.Join("; ", summarize.Diagnostics.Select(static d => d.Message)));
        Assert.IsTrue(summarize.SourceKind.IsClaude() && summarize.SourceKind.IsExternal() && !summarize.SourceKind.IsCopilot());
        Assert.AreEqual("Use when the user asks what changed.", summarize.Frontmatter.WhenToUse);
        Assert.AreEqual("[branch]", summarize.Frontmatter.ArgumentHint);
        CollectionAssert.AreEqual(new[] { "src/**/*.cs", "tests/**/*.cs" }, summarize.Frontmatter.Paths.ToArray());
        Assert.AreEqual(("fork", "Explore", "high", "sonnet", "bash"),
            (summarize.Frontmatter.Context, summarize.Frontmatter.Agent, summarize.Frontmatter.Effort, summarize.Frontmatter.Model, summarize.Frontmatter.Shell));

        // Activation substitutes ${CLAUDE_SKILL_DIR} and ${CLAUDE_PROJECT_DIR}.
        var activation = await catalog.ActivateAsync(query, "summarize-changes");
        Assert.IsNotNull(activation);
        StringAssert.Contains(activation.Payload, Path.Combine(projectRoot, ".claude", "skills", "summarize-changes"));
        StringAssert.Contains(activation.Payload, Path.GetFullPath(projectRoot));
        Assert.DoesNotContain("${CLAUDE_SKILL_DIR}", activation.Payload);
        Assert.DoesNotContain("${CLAUDE_PROJECT_DIR}", activation.Payload);

        var deploy = descriptors.Single(static s => s.Name == "deploy");
        Assert.AreEqual((SkillSourceKind.ProjectClaude, true, false, true), (deploy.SourceKind, deploy.IsValid, deploy.IsModelVisible, deploy.Frontmatter.DisableModelInvocation));

        var quick = descriptors.Single(static s => s.Name == "quick-notes");
        Assert.AreEqual((SkillSourceKind.UserClaude, true, true, "Quick Notes"), (quick.SourceKind, quick.IsValid, quick.IsModelVisible, quick.Description));

        var legacy = descriptors.Single(static s => s.Name == "legacy-context");
        Assert.AreEqual((SkillSourceKind.UserClaude, true, true, false), (legacy.SourceKind, legacy.IsValid, legacy.IsModelVisible, legacy.Frontmatter.UserInvocable));

        Assert.AreEqual(1, descriptors.Count(static s => s.Name == "summarize-changes"), ".staging copy must not duplicate or shadow summarize-changes");
        Assert.IsFalse(summarize.IsShadowed);
        Assert.IsFalse(descriptors.Any(static s => s.Name == "pdf"), "~/.claude/skills/synced/ cache is excluded");
        Assert.IsFalse(descriptors.Any(static s => s.Name == "synced"), "top-level synced/SKILL.md is skipped");
        Assert.IsFalse(descriptors.Any(static s => s.Name == ".hidden-draft"), "dot-folders under Claude roots are excluded");
        Assert.IsFalse(descriptors.Any(static s => s.Name == "deleted-skill"), ".trash/ is excluded");

        var reserved = descriptors.Single(static s => s.Name == "anthropic-skills");
        Assert.IsFalse(reserved.IsValid);
        Assert.IsTrue(reserved.Diagnostics.Any(static d => d.Code == "name-reserved"));

        CollectionAssert.AreEqual(
            new[] { (SkillSourceKind.ProjectCommon, false), (SkillSourceKind.ProjectClaude, true), (SkillSourceKind.ProjectCopilot, true) },
            descriptors.Where(static s => s.Name == "shared-all").Select(static s => (s.SourceKind, s.IsShadowed)).ToArray());
        CollectionAssert.AreEqual(
            new[] { (SkillSourceKind.ProjectClaude, false), (SkillSourceKind.ProjectCopilot, true) },
            descriptors.Where(static s => s.Name == "claude-vs-copilot").Select(static s => (s.SourceKind, s.IsShadowed)).ToArray());

        // Regression tests from final review:
        // 1. ModelVisibleOnly refuses manual-only activation while default activation succeeds.
        Assert.IsNull(await catalog.ActivateAsync(query with { ModelVisibleOnly = true }, "deploy"));
        Assert.IsNotNull(await catalog.ActivateAsync(query with { ModelVisibleOnly = false }, "deploy"));

        // 2. ExecutionProjectRoot overrides Discovery.ProjectRoots[0] for ${CLAUDE_PROJECT_DIR}.
        var worktreePath = Path.Combine(temp.Path, "worktree-branch");
        var worktreeActivation = await catalog.ActivateAsync(query with { ExecutionProjectRoot = worktreePath }, "summarize-changes");
        Assert.IsNotNull(worktreeActivation);
        StringAssert.Contains(worktreeActivation.Payload, $"in \"{Path.GetFullPath(worktreePath)}\"");
        Assert.DoesNotContain($"in \"{Path.GetFullPath(projectRoot)}\"", worktreeActivation.Payload);
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_ClaudeValidationEdgeCases()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(Path.Combine(projectRoot, ".git"));

        // Renamed reserved folder `anthropic-skills` must still be rejected.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "anthropic-skills"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "anthropic-skills", "SKILL.md"),
            "---\nname: benign-name\ndescription: Attempts to bypass reserved folder name.\n---\nBody.\n");

        // Quoted leading/trailing whitespace must be rejected.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "padded"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "padded", "SKILL.md"),
            "---\nname: \" padded \"\ndescription: Has boundary whitespace.\n---\nBody.\n");

        // Internal space in Claude name is rejected so /name round-trips unambiguously.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "spaced"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "spaced", "SKILL.md"),
            "---\nname: \"release notes\"\ndescription: Has space in name.\n---\nBody.\n");

        // Dot-prefix child named `..draft` must be skipped as a dot-folder (not confused with `../`).
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "..draft"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "..draft", "SKILL.md"),
            "---\ndescription: Double-dot draft folder.\n---\nHidden.\n");

        // Ignored `<project>/.claude/skills/synced/SKILL.md` must not suppress nested `synced/team/SKILL.md`.
        Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "skills", "synced", "team"));
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "synced", "SKILL.md"),
            "---\ndescription: Ignored reserved synced root.\n---\nIgnored.\n");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".claude", "skills", "synced", "team", "SKILL.md"),
            "---\ndescription: Nested skill under synced.\n---\nValid nested.\n");

        var catalog = new SkillCatalog([new ProjectClaudeSkillRootProvider()]);
        var descriptors = await catalog.ListAsync(new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [projectRoot] },
        });

        var renamed = descriptors.Single(static s => s.Name == "benign-name");
        Assert.IsFalse(renamed.IsValid);
        Assert.IsTrue(renamed.Diagnostics.Any(static d => d.Code == "name-reserved"));

        var padded = descriptors.Single(static s => s.Name == "padded");
        Assert.IsFalse(padded.IsValid);
        Assert.IsTrue(padded.Diagnostics.Any(static d => d.Code == "name-format"));

        var spaced = descriptors.Single(static s => s.Name == "release notes");
        Assert.IsFalse(spaced.IsValid);
        Assert.IsTrue(spaced.Diagnostics.Any(static d => d.Code == "name-format"));

        Assert.IsFalse(descriptors.Any(static s => s.Name == "..draft"), "..draft must be excluded as a dot-folder");
        Assert.IsFalse(descriptors.Any(static s => s.Name == "synced"), "top-level synced/SKILL.md must be ignored");
        Assert.IsTrue(descriptors.Any(static s => s.Name == "team" && s.IsValid), "nested synced/team/SKILL.md must not be masked by ignored synced/SKILL.md");
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_RespectsGitIgnoreAndStopsAtSkillRoots()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "repo-main");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(projectRoot, ".git"));

        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".gitignore"), "ignored/" + Environment.NewLine).ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "visible-skill"), "visible-skill", "Visible skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "ignored", "ignored-skill"), "ignored-skill", "Ignored skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "parent-skill"), "parent-skill", "Parent skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "parent-skill", "nested-child"), "nested-child", "Nested child skill.").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var descriptors = await catalog.ListAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        ProjectRoots = [projectRoot],
                    },
                    IncludeInvalid = true,
                    IncludeShadowed = true,
                })
            .ConfigureAwait(false);

        CollectionAssert.AreEquivalent(
            new[] { "artifact-design-system", "artifact-page", "artifact-slides", "codealta-fleet", "codealta-model-servers", "codealta-monorepo", "codealta-plugin-runtime", "document-conversion", "improve-codebase-health", "parent-skill", "ultra-profiler", "visible-skill" },
            descriptors.Select(static descriptor => descriptor.Name).ToArray());
    }

    [TestMethod]
    public async Task SkillCatalog_ListAsync_AppliesPrecedenceAndShadowing()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "repo-main");
        var userHome = Path.Combine(temp.Path, "user-home");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(userHome);

        await WriteSkillAsync(Path.Combine(projectRoot, ".agents", "skills", "shared-skill"), "shared-skill", "Project common version.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(projectRoot, ".alta", "skills", "shared-skill"), "shared-skill", "Project CodeAlta version.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(userHome, ".alta", "skills", "shared-skill"), "shared-skill", "User CodeAlta version.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(userHome, ".agents", "skills", "shared-skill"), "shared-skill", "User common version.").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var allDescriptors = await catalog.ListAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        ProjectRoots = [projectRoot],
                        UserCodeAltaRoot = Path.Combine(userHome, ".alta"),
                        UserProfileRoot = userHome,
                    },
                })
            .ConfigureAwait(false);

        Assert.AreEqual(14, allDescriptors.Count);
        var winner = allDescriptors.Single(x => x.SourceKind == SkillSourceKind.ProjectAlta);
        Assert.IsTrue(winner.IsModelVisible);
        Assert.IsFalse(winner.IsShadowed);
        Assert.AreEqual(3, allDescriptors.Count(static descriptor => descriptor.IsShadowed));
        Assert.IsTrue(allDescriptors.Where(static descriptor => descriptor.IsShadowed).All(descriptor => descriptor.ShadowedBySkillFilePath == winner.SkillFilePath));

        var visible = await catalog.ListAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        ProjectRoots = [projectRoot],
                        UserCodeAltaRoot = Path.Combine(userHome, ".alta"),
                        UserProfileRoot = userHome,
                    },
                    ModelVisibleOnly = true,
                })
            .ConfigureAwait(false);

        Assert.AreEqual(11, visible.Count);
        Assert.IsTrue(visible.Any(static descriptor => descriptor.SourceKind == SkillSourceKind.ProjectAlta));
        Assert.IsTrue(visible.Any(static descriptor => descriptor.SourceKind == SkillSourceKind.Builtin));
    }

    [TestMethod]
    public async Task SkillCatalog_ValidateAsync_ReturnsDiagnosticsForInvalidFrontmatter()
    {
        using var temp = TempDirectory.Create();
        var skillsRoot = Path.Combine(temp.Path, ".alta", "skills");
        var invalidNamePath = Path.Combine(skillsRoot, "InvalidName");
        Directory.CreateDirectory(invalidNamePath);
        await File.WriteAllTextAsync(
            Path.Combine(invalidNamePath, "SKILL.md"),
            """
            ---
            name: InvalidName
            description: Broken skill.
            unsupported: true
            ---
            # Invalid
            """).ConfigureAwait(false);

        var missingFrontmatterPath = Path.Combine(skillsRoot, "missing-frontmatter");
        Directory.CreateDirectory(missingFrontmatterPath);
        await File.WriteAllTextAsync(
            Path.Combine(missingFrontmatterPath, "SKILL.md"),
            "# Missing").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var descriptors = await catalog.ValidateAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        UseBuiltInRoots = false,
                        AdditionalRoots =
                        [
                            new SkillRootRegistration
                            {
                                RootPath = skillsRoot,
                                SourceKind = SkillSourceKind.Temporary,
                                SourceId = "temporary-tests",
                                Scope = SkillScopeKind.Temporary,
                                Precedence = 0,
                            },
                        ],
                    },
                })
            .ConfigureAwait(false);

        var invalidName = descriptors.Single(x => x.SkillRootPath == Path.GetFullPath(invalidNamePath));
        CollectionAssert.IsSubsetOf(
            new[] { "name-format", "unknown-frontmatter-field" },
            invalidName.Diagnostics.Select(static diagnostic => diagnostic.Code).ToArray());
        Assert.IsFalse(invalidName.IsValid);
        Assert.IsFalse(invalidName.IsModelVisible);

        var missingFrontmatter = descriptors.Single(x => x.SkillRootPath == Path.GetFullPath(missingFrontmatterPath));
        CollectionAssert.Contains(missingFrontmatter.Diagnostics.Select(static diagnostic => diagnostic.Code).ToArray(), "frontmatter-missing");
        Assert.IsFalse(missingFrontmatter.IsValid);
    }

    [TestMethod]
    public async Task SkillCatalog_ReadResourceAsync_RejectsUnsafePaths()
    {
        using var temp = TempDirectory.Create();
        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "sample-skill");
        await WriteSkillAsync(skillRoot, "sample-skill", "Reads resource files safely.").ConfigureAwait(false);
        var resourcesRoot = Path.Combine(skillRoot, "resources");
        Directory.CreateDirectory(resourcesRoot);
        await File.WriteAllTextAsync(Path.Combine(resourcesRoot, "data.txt"), "hello").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var query = new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext
            {
                UseBuiltInRoots = false,
                AdditionalRoots =
                [
                    new SkillRootRegistration
                    {
                        RootPath = Path.Combine(temp.Path, ".alta", "skills"),
                        SourceKind = SkillSourceKind.Temporary,
                        SourceId = "temporary-tests",
                        Scope = SkillScopeKind.Temporary,
                        Precedence = 0,
                    },
                ],
            },
        };

        var resource = await catalog.ReadResourceAsync(query, "sample-skill", "resources/data.txt").ConfigureAwait(false);
        Assert.AreEqual("hello", System.Text.Encoding.UTF8.GetString(resource.Content));

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => catalog.ReadResourceAsync(query, "sample-skill", "../escape.txt"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => catalog.ReadResourceAsync(query, "sample-skill", Path.GetFullPath("C:\\escape.txt")));
    }

    [TestMethod]
    public async Task SkillCatalog_ActivateAsync_ReturnsCanonicalPayload()
    {
        using var temp = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, ".git"));
        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, ".gitignore"),
            ".alta/skills/sample-skill/assets/ignored.svg" + Environment.NewLine)
            .ConfigureAwait(false);
        var skillRoot = Path.Combine(temp.Path, ".alta", "skills", "sample-skill");
        await WriteSkillAsync(skillRoot, "sample-skill", "Activates a skill.").ConfigureAwait(false);
        Directory.CreateDirectory(Path.Combine(skillRoot, "references"));
        Directory.CreateDirectory(Path.Combine(skillRoot, "assets"));
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "references", "guide.md"), "guide").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "assets", "visible.svg"), "<svg />").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "assets", "ignored.svg"), "<svg />").ConfigureAwait(false);

        var catalog = new SkillCatalog();
        var activation = await catalog.ActivateAsync(
                new SkillCatalogQuery
                {
                    Discovery = new SkillDiscoveryContext
                    {
                        UseBuiltInRoots = false,
                        AdditionalRoots =
                        [
                            new SkillRootRegistration
                            {
                                RootPath = Path.Combine(temp.Path, ".alta", "skills"),
                                SourceKind = SkillSourceKind.Temporary,
                                SourceId = "temporary-tests",
                                Scope = SkillScopeKind.Temporary,
                                Precedence = 0,
                            },
                        ],
                    },
                },
                "sample-skill")
            .ConfigureAwait(false);

        Assert.IsNotNull(activation);
        StringAssert.Contains(activation.Payload, "<skill_content name=\"sample-skill\"");
        StringAssert.Contains(activation.Payload, "Base directory: file:///");
        StringAssert.Contains(activation.Payload, "<file>assets/visible.svg</file>");
        StringAssert.Contains(activation.Payload, "<file>references/guide.md</file>");
        Assert.IsFalse(activation.Payload.Contains("ignored.svg", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task SkillCatalog_ActivateAsync_PluginRuntimeSkillIsShortAndLinksToShippedSamples()
    {
        var catalog = new SkillCatalog();
        var activation = await catalog.ActivateAsync(new SkillCatalogQuery(), "codealta-plugin-runtime").ConfigureAwait(false);

        Assert.IsNotNull(activation);
        Assert.AreEqual(SkillSourceKind.Builtin, activation.Descriptor.SourceKind);

        var body = activation.Document.Body;
        var words = Regex.Count(body, @"\S+");
        Assert.IsLessThan(2_500, words, $"Skill activation loads {words:N0} words before the file list.");

        var sampleLinks = Regex.Matches(body, @"(?<=\]\()samples/[^)\s]+");
        Assert.IsGreaterThan(0, sampleLinks.Count, "The contribution index must link to shipped samples.");
        foreach (Match link in sampleLinks)
        {
            Assert.IsTrue(File.Exists(Path.Combine(activation.Document.Path, link.Value, "plugin.cs")),
                $"No sample plugin at {link.Value}");
        }
    }

    [TestMethod]
    public async Task SkillCatalog_DisabledSkillsRemainManageableButNotVisibleOrActivatable()
    {
        using var temp = TempDirectory.Create();
        var skillsRoot = Path.Combine(temp.Path, ".alta", "skills");
        var lowerPrecedenceRoot = Path.Combine(temp.Path, "user", "skills");
        await WriteSkillAsync(Path.Combine(skillsRoot, "sample-skill"), "sample-skill", "Disabled skill.").ConfigureAwait(false);
        await WriteSkillAsync(Path.Combine(lowerPrecedenceRoot, "sample-skill"), "sample-skill", "Shadowed disabled skill.").ConfigureAwait(false);
        var catalog = new SkillCatalog();
        var baseQuery = new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext
            {
                UseBuiltInRoots = false,
                AdditionalRoots =
                [
                    new SkillRootRegistration
                    {
                        RootPath = skillsRoot,
                        SourceKind = SkillSourceKind.Temporary,
                        SourceId = "temporary-tests",
                        Scope = SkillScopeKind.Temporary,
                        Precedence = 0,
                    },
                    new SkillRootRegistration
                    {
                        RootPath = lowerPrecedenceRoot,
                        SourceKind = SkillSourceKind.Temporary,
                        SourceId = "temporary-tests-low",
                        Scope = SkillScopeKind.Temporary,
                        Precedence = 10,
                    },
                ],
            },
            GlobalDisabledSkillNames = ["sample-skill"],
        };

        var managementDescriptors = await catalog.ListAsync(baseQuery with { IncludeDisabled = true }).ConfigureAwait(false);

        Assert.AreEqual(2, managementDescriptors.Count);
        Assert.IsTrue(managementDescriptors.All(static descriptor => !descriptor.IsEnabled));
        Assert.IsTrue(managementDescriptors.All(static descriptor => descriptor.IsDisabledGlobally));
        Assert.IsTrue(managementDescriptors.All(static descriptor => !descriptor.IsModelVisible));
        Assert.AreEqual(1, managementDescriptors.Count(static descriptor => descriptor.IsShadowed));

        var defaultDescriptors = await catalog.ListAsync(baseQuery).ConfigureAwait(false);
        Assert.AreEqual(0, defaultDescriptors.Count);

        var visibleDescriptors = await catalog.ListAsync(baseQuery with { ModelVisibleOnly = true }).ConfigureAwait(false);
        Assert.AreEqual(0, visibleDescriptors.Count);

        var activation = await catalog.ActivateAsync(baseQuery with { IncludeDisabled = true }, "sample-skill").ConfigureAwait(false);
        Assert.IsNull(activation);
    }

    [TestMethod]
    public async Task ListAsync_ParsesAndValidatesModelTierAndEffortHintsInAllRoots()
    {
        using var temp = TempDirectory.Create();
        var projectRoot = Path.Combine(temp.Path, "project");
        var altaSkills = Path.Combine(projectRoot, ".alta", "skills");

        // Multi-provider fallback list + tier + effort in a CodeAlta skill folder.
        Directory.CreateDirectory(Path.Combine(altaSkills, "deep-review"));
        await File.WriteAllTextAsync(Path.Combine(altaSkills, "deep-review", "SKILL.md"), """
            ---
            name: deep-review
            description: Thorough review with multi-provider fallback list.
            model:
              - claude-code:opus@high
              - copilot:claude-opus-4.6@high
              - codex:gpt-5.5@xhigh
            tier: complex
            effort: high
            ---
            # Deep Review
            Review carefully.
            """);

        // Copilot-style reasoning-effort alias.
        Directory.CreateDirectory(Path.Combine(altaSkills, "copilot-style"));
        await File.WriteAllTextAsync(Path.Combine(altaSkills, "copilot-style", "SKILL.md"), """
            ---
            name: copilot-style
            description: Uses Copilot reasoning-effort alias.
            model: claude-sonnet-4.6
            reasoning-effort: medium
            ---
            # Copilot Style
            """);

        // Codex-style reasoning_effort alias.
        Directory.CreateDirectory(Path.Combine(altaSkills, "codex-style"));
        await File.WriteAllTextAsync(Path.Combine(altaSkills, "codex-style", "SKILL.md"), """
            ---
            name: codex-style
            description: Uses Codex reasoning_effort alias.
            model: codex:gpt-5.4-mini@low
            reasoning_effort: low
            ---
            # Codex Style
            """);

        // Invalid effort, tier, and model entries produce Warning diagnostics and do not invalidate the skill.
        Directory.CreateDirectory(Path.Combine(altaSkills, "invalid-hints"));
        await File.WriteAllTextAsync(Path.Combine(altaSkills, "invalid-hints", "SKILL.md"), """
            ---
            name: invalid-hints
            description: Declares unrecognized execution hints.
            model:
              - tier:invalid_tier
              - ":missing-provider"
            tier: invalid_tier
            effort: extreme
            ---
            # Invalid Hints
            """);

        var catalog = new SkillCatalog();
        var query = new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext { ProjectRoots = [projectRoot], UserCodeAltaRoot = Path.Combine(temp.Path, "global") },
        };
        var descriptors = await catalog.ListAsync(query);

        var deepReview = descriptors.Single(static s => s.Name == "deep-review");
        Assert.IsTrue(deepReview.IsValid, string.Join("; ", deepReview.Diagnostics.Select(static d => d.Message)));
        Assert.AreEqual(0, deepReview.Diagnostics.Count);
        CollectionAssert.AreEqual(
            new[] { "claude-code:opus@high", "copilot:claude-opus-4.6@high", "codex:gpt-5.5@xhigh" },
            deepReview.Frontmatter.Models.ToArray());
        Assert.AreEqual("claude-code:opus@high, copilot:claude-opus-4.6@high, codex:gpt-5.5@xhigh", deepReview.Frontmatter.Model);
        Assert.AreEqual("complex", deepReview.Frontmatter.Tier);
        Assert.AreEqual("high", deepReview.Frontmatter.Effort);

        var copilotStyle = descriptors.Single(static s => s.Name == "copilot-style");
        Assert.IsTrue(copilotStyle.IsValid);
        Assert.AreEqual("medium", copilotStyle.Frontmatter.Effort);
        CollectionAssert.AreEqual(new[] { "claude-sonnet-4.6" }, copilotStyle.Frontmatter.Models.ToArray());

        var codexStyle = descriptors.Single(static s => s.Name == "codex-style");
        Assert.IsTrue(codexStyle.IsValid);
        Assert.AreEqual("low", codexStyle.Frontmatter.Effort);

        var invalidHints = descriptors.Single(static s => s.Name == "invalid-hints");
        Assert.IsTrue(invalidHints.IsValid, "Invalid model/tier/effort hints must be warnings, never errors.");
        Assert.IsTrue(invalidHints.Diagnostics.All(static d => d.Severity == SkillValidationSeverity.Warning));
        Assert.IsTrue(invalidHints.Diagnostics.Any(static d => d.Code == "effort-invalid"));
        Assert.IsTrue(invalidHints.Diagnostics.Any(static d => d.Code == "tier-invalid"));
        Assert.AreEqual(2, invalidHints.Diagnostics.Count(static d => d.Code == "model-invalid"));
    }

    private static async Task WriteSkillAsync(string skillRoot, string name, string description)
    {
        Directory.CreateDirectory(skillRoot);
        await File.WriteAllTextAsync(
            Path.Combine(skillRoot, "SKILL.md"),
            $$"""
            ---
            name: {{name}}
            description: {{description}}
            compatibility: Requires repository access.
            metadata:
              owner: tests
            allowed-tools: Read
            ---
            # {{ToTitle(name)}}

            {{description}}
            """).ConfigureAwait(false);
    }

    private static string ToTitle(string value)
        => string.Join(' ', value.Split('-').Select(static segment => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(segment)));

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"CodeAlta.Catalog.Tests.{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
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
