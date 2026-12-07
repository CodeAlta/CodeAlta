using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class InstructionDocumentLoaderTests
{
    [TestMethod]
    public void StripHtmlComments_RemovesCommentsOutsideCodeBlocksAndPreservesCodeAndUnclosed()
    {
        var input = """
            <!-- maintainer note -->
            Keep this line.
            <!--
            multi-line comment
            -->
            Inline <!-- hidden --> kept.
            `<!-- inside inline code -->`
            ```html
            <!-- inside backtick fence -->
            ```
            ~~~markdown
            <!-- inside tilde fence -->
            ~~~
            Unclosed <!-- stays intact.
            """;

        var stripped = InstructionDocumentLoader.StripHtmlComments(input);

        Assert.IsFalse(stripped.Contains("maintainer note", StringComparison.Ordinal));
        Assert.IsFalse(stripped.Contains("multi-line comment", StringComparison.Ordinal));
        Assert.IsFalse(stripped.Contains("hidden", StringComparison.Ordinal));
        StringAssert.Contains(stripped, "Keep this line.");
        StringAssert.Contains(stripped, "Inline  kept.");
        StringAssert.Contains(stripped, "`<!-- inside inline code -->`");
        StringAssert.Contains(stripped, "<!-- inside backtick fence -->");
        StringAssert.Contains(stripped, "<!-- inside tilde fence -->");
        StringAssert.Contains(stripped, "Unclosed <!-- stays intact.");
    }

    [TestMethod]
    public void BuildProjectContext_LoadsLocalOverridesDotClaudeAndUnifiedRules()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var home = Path.Combine(temp.Path, "home");
        var altaGlobal = Path.Combine(home, ".alta");
        var project = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(project, ".claude", "rules", "nested"));
        Directory.CreateDirectory(Path.Combine(project, ".alta", "rules"));
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        Directory.CreateDirectory(altaGlobal);
        WritePromptFixtures(appBase);

        File.WriteAllText(Path.Combine(altaGlobal, "AGENTS.md"), "Global alta instructions.");
        File.WriteAllText(Path.Combine(home, ".claude", "CLAUDE.md"), "Global claude instructions.");
        File.WriteAllText(Path.Combine(project, ".claude", "CLAUDE.md"), "Dot claude shared instructions.");
        File.WriteAllText(Path.Combine(project, "AGENTS.local.md"), "Personal local override.");
        File.WriteAllText(Path.Combine(project, ".alta", "rules", "always.md"), "Eager alta rule body.");
        File.WriteAllText(Path.Combine(project, ".alta", "rules", "sql.md"), "---\npaths:\n  - \"**/*.sql\"\n  - \"db/**\"\n---\nUse parameterized queries.");
        File.WriteAllText(Path.Combine(project, ".claude", "rules", "nested", "react.md"), "---\npaths: \"**/*.tsx\"\n---\nUse hooks.");
        File.WriteAllText(Path.Combine(project, ".claude", "rules", "excluded.md"), "---\nexcludeAgent: coding-agent\n---\nNever included.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            UserProfileRoot = home,
            UserCodeAltaRoot = altaGlobal,
            Session = new SessionViewDescriptor
            {
                SessionId = "s-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-1", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var text = bundle.DeveloperInstructions!;
        var globalAltaPos = text.IndexOf("Global alta instructions.", StringComparison.Ordinal);
        var globalClaudePos = text.IndexOf("Global claude instructions.", StringComparison.Ordinal);
        var sharedPos = text.IndexOf("Dot claude shared instructions.", StringComparison.Ordinal);
        var localPos = text.IndexOf("Personal local override.", StringComparison.Ordinal);
        var eagerRulePos = text.IndexOf("Eager alta rule body.", StringComparison.Ordinal);

        Assert.IsTrue(globalAltaPos >= 0 && globalClaudePos > globalAltaPos, text);
        Assert.IsTrue(sharedPos > globalClaudePos && localPos > sharedPos && eagerRulePos > localPos, text);
        StringAssert.Contains(text, "- `.alta/rules/sql.md` applies to `**/*.sql, db/**`");
        StringAssert.Contains(text, "- `.claude/rules/nested/react.md` applies to `**/*.tsx`");
        Assert.IsFalse(text.Contains("Use parameterized queries.", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("Never included.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void BuildProjectContext_ExpandsInternalImportsAndBlocksExternalProtectedAndCycles()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var project = Path.Combine(temp.Path, "repo");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(Path.Combine(project, "docs"));
        Directory.CreateDirectory(outside);
        WritePromptFixtures(appBase);

        var externalFile = Path.Combine(outside, "external.md");
        File.WriteAllText(externalFile, "External secret rule.");
        File.WriteAllText(Path.Combine(project, ".env"), "API_KEY=supersecret");
        File.WriteAllText(Path.Combine(project, "docs", "api guide.md"), "API guide content.\nSee @./cycle-a.md");
        File.WriteAllText(Path.Combine(project, "docs", "cycle-a.md"), "Cycle A.\n@./cycle-b.md");
        File.WriteAllText(Path.Combine(project, "docs", "cycle-b.md"), "Cycle B.\n@./cycle-a.md");
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), $"""
            <!-- hidden header -->
            Contact dev@example.com or `@docs/api\ guide.md` in code.
            @docs/api\ guide.md
            @.env
            @{externalFile}
            @\\server\share\evil.md
            """);

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "s-2",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-2", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var text = bundle.DeveloperInstructions!;
        StringAssert.Contains(text, "API guide content.");
        StringAssert.Contains(text, "Cycle A.");
        StringAssert.Contains(text, "Cycle B.");
        StringAssert.Contains(text, "Contact dev@example.com");
        Assert.IsFalse(text.Contains("hidden header", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("API_KEY=supersecret", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("External secret rule.", StringComparison.Ordinal));

        var codes = bundle.Diagnostics.Select(static d => d.Code).ToHashSet(StringComparer.Ordinal);
        CollectionAssert.Contains(codes.ToArray(), "instruction_import_cycle");
        CollectionAssert.Contains(codes.ToArray(), "instruction_import_protected_file");
        CollectionAssert.Contains(codes.ToArray(), "external_instruction_import_blocked");
        CollectionAssert.Contains(codes.ToArray(), "instruction_import_network_path");

        // Now explicitly approve the external file at user level — it expands, and non-transitive external hops still block.
        var externalHop = Path.Combine(outside, "hop.md");
        File.WriteAllText(externalHop, "Hopped external content.");
        File.WriteAllText(externalFile, $"Approved external content.\n@{externalHop}");

        var approvedBundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            ApprovedExternalInstructionImports = [externalFile],
            Session = new SessionViewDescriptor
            {
                SessionId = "s-2",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-2", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        StringAssert.Contains(approvedBundle.DeveloperInstructions!, "Approved external content.");
        Assert.IsFalse(approvedBundle.DeveloperInstructions!.Contains("Hopped external content.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void BuildProjectContext_ClaudeNativeDelegationOmitsClaudeFilesAndRecordsReceipts()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var project = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(project, ".claude", "rules"));
        WritePromptFixtures(appBase);

        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "Claude native instructions.");
        File.WriteAllText(Path.Combine(project, "CLAUDE.local.md"), "Claude local override.");
        File.WriteAllText(Path.Combine(project, ".claude", "rules", "style.md"), "Claude rule.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "claude-code",
            ProviderType = "claude-code",
            ProtocolFamily = "claude-code",
            ExcludeClaudeNativeInstructions = true,
            Session = new SessionViewDescriptor
            {
                SessionId = "s-3",
                ProviderId = "claude-code",
                ProviderKey = "claude-code",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-3", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Claude native instructions.", StringComparison.Ordinal));
        var part = bundle.Manifest.Parts.Single(p => p.Key == "project.context");
        Assert.AreEqual("delegated", part.Status);
        Assert.IsTrue(part.Receipts.Any(r => r.Status == "delegated" && r.DisplayPath == "CLAUDE.md"));
        Assert.IsTrue(part.Receipts.Any(r => r.Status == "delegated" && r.DisplayPath == ".claude/rules/style.md"));
    }

    [TestMethod]
    public void ProjectInstructionsHandled_PreventsRawComposerFallbackEvenWhenSectionOmitted()
    {
        using var temp = TestTempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "CLAUDE.md"), "Should not be re-read by fallback.");
        var reader = new AgentInstructionFileReader(
            _ => throw new AssertFailedException("Fallback must not probe instruction files."),
            _ => throw new AssertFailedException("Fallback must not read instruction files."));

        var bundle = AgentInstructionComposer.Compose(new AgentSessionCreateOptions
        {
            WorkingDirectory = temp.Path,
            ProjectRoots = [temp.Path],
            DeveloperInstructions = "# Agent Prompt\n\nFixture.",
            ProjectInstructionsHandled = true,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        }, null, reader);

        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Should not be re-read", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AggregateBudget_PrioritizesMostSpecificFilesAndTruncatesOnUtf8Boundary()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var parent = Path.Combine(temp.Path, "parent");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        WritePromptFixtures(appBase);

        File.WriteAllText(Path.Combine(parent, "AGENTS.md"), new string('A', 600) + "\nParent tail.");
        File.WriteAllText(Path.Combine(child, "AGENTS.md"), "Child specific guidance — émoji 🚀.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            InstructionSettings = InstructionSettings.Default with { MaxBytes = 320 },
            Session = new SessionViewDescriptor
            {
                SessionId = "s-4",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = child,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-4", Slug = "child", DisplayName = "Child", ProjectPath = child },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        StringAssert.Contains(bundle.DeveloperInstructions!, "Child specific guidance — émoji 🚀.");
        Assert.IsTrue(bundle.Diagnostics.Any(d => d.Code == "instruction_budget_exceeded"));
    }

    [TestMethod]
    public void ClaudeCodeLauncher_AppliesDisableClaudeMdsAndRespectsExplicitEnvOverride()
    {
        var optsDisabled = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            DisableClaudeMds = true,
        };
        var launch = ClaudeCodeLauncher.Create("claude", optsDisabled, new ClaudeCodeLaunchKey(null, null, null, DisableClaudeMds: true), "s1", null, withTools: false);
        Assert.AreEqual("1", launch.Environment[ClaudeCodeLauncher.DisableClaudeMdsVariable]);

        var optsExplicitEnv = new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            DisableClaudeMds = true,
            EnvironmentVariables = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ClaudeCodeLauncher.DisableClaudeMdsVariable] = "0",
            },
        };
        var launchOverride = ClaudeCodeLauncher.Create("claude", optsExplicitEnv, new ClaudeCodeLaunchKey(null, null, null, DisableClaudeMds: true), "s2", null, withTools: false);
        Assert.AreEqual("0", launchOverride.Environment[ClaudeCodeLauncher.DisableClaudeMdsVariable]);
    }

    private static void WritePromptFixtures(string appBase)
    {
        var prompts = Path.Combine(appBase, "content", "prompts");
        Directory.CreateDirectory(Path.Combine(prompts, "system"));
        Directory.CreateDirectory(Path.Combine(prompts, "agents"));
        File.WriteAllText(Path.Combine(prompts, "system", "default.system-prompt.md"), "Fixture system.");
        File.WriteAllText(Path.Combine(prompts, "agents", "default.prompt.md"), "---\nname: Default\nsystem: default\n---\nFixture prompt.");
    }
}
