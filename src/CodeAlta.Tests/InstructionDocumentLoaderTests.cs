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

        File.WriteAllText(Path.Combine(altaGlobal, "AGENTS.md"), "Coordinator-only instructions with alta session create.");
        File.WriteAllText(Path.Combine(altaGlobal, "AGENTS.local.md"), "Global alta instructions.");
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
        Assert.IsFalse(text.Contains("Coordinator-only instructions", StringComparison.Ordinal), "Coordinator ~/.alta/AGENTS.md must not leak into project sessions.");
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
            ExcludeClaudeProjectInstructions = true,
            ExcludeClaudeAccountInstructions = true,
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

    [TestMethod]
    public void ExpandImports_UserFileImportingRepoFile_DoesNotPropagateUserTrustToRepoImports()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var home = Path.Combine(temp.Path, "home");
        var altaGlobal = Path.Combine(home, ".alta");
        var project = Path.Combine(temp.Path, "repo");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(altaGlobal);
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(outside);
        WritePromptFixtures(appBase);

        var outsideFile = Path.Combine(outside, "unapproved.md");
        var repoDoc = Path.Combine(project, "repo-doc.md");
        File.WriteAllText(outsideFile, "OUTSIDE_SECRET_CONTENT");
        File.WriteAllText(repoDoc, $"Repo body.\n@{outsideFile}");
        File.WriteAllText(Path.Combine(altaGlobal, "AGENTS.local.md"), $"User root.\n@{repoDoc}");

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
                SessionId = "s-trust",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-trust", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var text = bundle.DeveloperInstructions!;
        StringAssert.Contains(text, "User root.");
        StringAssert.Contains(text, "Repo body.");
        Assert.IsFalse(text.Contains("OUTSIDE_SECRET_CONTENT", StringComparison.Ordinal), "Repo file imported from user file must NOT inherit user trust.");
        Assert.IsTrue(bundle.Diagnostics.Any(d => d.Code == "external_instruction_import_blocked"));
    }

    [TestMethod]
    public void SensitivePathPolicy_BlocksCredentialDirsAndAltaConfig_AllowsIntendedInstructionLocations()
    {
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.git-credentials"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.aws/credentials"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.ssh/id_rsa"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.config/gh/hosts.yml"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.alta/config.toml"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.alta/secrets.json"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("C:\\repo\\.env.production"));

        Assert.IsFalse(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("/home/user/.alta/AGENTS.md"));
        Assert.IsFalse(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("C:\\repo\\.alta\\rules\\style.md"));
        Assert.IsFalse(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("C:\\Users\\dev\\.alta\\worktrees\\myrepo\\wt1\\AGENTS.md"));
        Assert.IsTrue(CodeAlta.Core.Security.SensitivePathPolicy.IsProtectedInstructionPath("C:\\Users\\dev\\.alta\\worktrees\\myrepo\\wt1\\.env"));
    }

    [TestMethod]
    public void ClaudeAccountFolder_ConfigDirWinsOverProviderSessionAndProcess()
    {
        using var temp = TestTempDirectory.Create();
        const string key = "CLAUDE_CONFIG_DIR";
        string InHome(string name) => Path.Combine(temp.Path, name);
        var session = new AgentProcessEnvironment(new Dictionary<string, string> { [key] = InHome("session") });
        var provider = new Dictionary<string, string> { [key] = InHome("provider") };
        string? Inherited(string name) => name == key ? InHome("process") : null;

        Assert.AreEqual(InHome("process"), ClaudeInstructionOwnership.ResolveAccountFolder(null, null, null, Inherited));
        Assert.AreEqual(InHome("session"), ClaudeInstructionOwnership.ResolveAccountFolder(null, null, session, Inherited));
        Assert.AreEqual(InHome("provider"), ClaudeInstructionOwnership.ResolveAccountFolder(null, provider, session, Inherited));
        Assert.AreEqual(InHome("configured"), ClaudeInstructionOwnership.ResolveAccountFolder(InHome("configured"), provider, session, Inherited));
    }

    [TestMethod]
    public void ClaudeSettings_PrecedenceIsFlagThenLocalThenProjectThenAccountThenEnvironment()
    {
        using var temp = TestTempDirectory.Create();
        var project = Path.Combine(temp.Path, "project");
        var local = Directory.CreateDirectory(Path.Combine(project, ".claude")).FullName;
        var account = Directory.CreateDirectory(Path.Combine(temp.Path, "account")).FullName;
        const string off = """{"env":{"CLAUDE_CODE_DISABLE_CLAUDE_MDS":"0"}}""";
        const string on = """{"env":{"CLAUDE_CODE_DISABLE_CLAUDE_MDS":true}}""";
        bool? Disabled(params string[] args) => ClaudeInstructionOwnership.SettingsDisableClaudeMds(args, account, project);
        Assert.IsNull(Disabled());
        File.WriteAllText(Path.Combine(account, "settings.json"), off);
        Assert.AreEqual(false, Disabled());
        File.WriteAllText(Path.Combine(local, "settings.json"), on);
        Assert.AreEqual(true, Disabled());
        File.WriteAllText(Path.Combine(local, "settings.local.json"), off);
        Assert.AreEqual(false, Disabled());
        Assert.AreEqual(true, Disabled("--settings=" + on));
        Assert.AreEqual(false, Disabled("--settings", "{broken"));
    }

    [TestMethod]
    public void ClaudeInstructionOwnership_RespectsProviderToggleSessionAndInheritedEnvPrecedence()
    {
        Assert.IsFalse(ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(false, null, null, _ => null));
        Assert.IsTrue(ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(false, null, null, _ => "1"));
        Assert.IsTrue(ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(true, null, null, _ => "0"));
        Assert.IsFalse(ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(
            disableClaudeMdsToggle: true,
            providerEnvironment: new Dictionary<string, string> { [ClaudeInstructionOwnership.DisableClaudeMdsVariable] = "0" },
            sessionEnvironment: null,
            inheritedEnvironment: _ => "1"));

        var sessionEnv = new AgentProcessEnvironment(new Dictionary<string, string> { [ClaudeInstructionOwnership.DisableClaudeMdsVariable] = "true" });
        Assert.IsTrue(ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(false, null, sessionEnv, _ => null));
    }

    [TestMethod]
    public void StripHtmlCommentsAndExpandImports_UnmatchedAndEscapedBackticks_DoNotPoisonRestOfDocument()
    {
        using var temp = TestTempDirectory.Create();
        var project = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(project);
        var doc = Path.Combine(project, "included.md");
        File.WriteAllText(doc, "IMPORTED_OK");

        // Case 1: Unmatched backtick in a paragraph must NOT poison comments or imports after it.
        var textWithUnmatched = "Here is a stray ` backtick.\n<!-- strip-me -->\n@./included.md";
        var strippedUnmatched = InstructionDocumentLoader.StripHtmlComments(textWithUnmatched);
        Assert.IsFalse(strippedUnmatched.Contains("strip-me", StringComparison.Ordinal), strippedUnmatched);

        var expandedUnmatched = InstructionDocumentLoader.ExpandImports(
            Path.Combine(project, "AGENTS.md"),
            strippedUnmatched,
            originIsUserFile: false,
            new InstructionImportPolicy { AllowedRepoRoots = [project] },
            new AgentInstructionFileReader(),
            static p => p,
            [],
            []);
        StringAssert.Contains(expandedUnmatched, "IMPORTED_OK");

        // Case 2: Escaped backtick before a comment and import must NOT open a code span.
        var textWithEscaped = "Escaped \\` backtick.\n<!-- strip-me-2 -->\n@./included.md";
        var strippedEscaped = InstructionDocumentLoader.StripHtmlComments(textWithEscaped);
        Assert.IsFalse(strippedEscaped.Contains("strip-me-2", StringComparison.Ordinal), strippedEscaped);

        var expandedEscaped = InstructionDocumentLoader.ExpandImports(
            Path.Combine(project, "AGENTS.md"),
            strippedEscaped,
            originIsUserFile: false,
            new InstructionImportPolicy { AllowedRepoRoots = [project] },
            new AgentInstructionFileReader(),
            static p => p,
            [],
            []);
        StringAssert.Contains(expandedEscaped, "IMPORTED_OK");
    }

    [TestMethod]
    public void BuildProjectContext_MaxBytes_HardCapsScopedOnlyMixedAndMultibytePrompts()
    {
        using var temp = TestTempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var project = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(project, ".alta", "rules"));
        WritePromptFixtures(appBase);

        for (var i = 0; i < 8; i++)
        {
            File.WriteAllText(
                Path.Combine(project, ".alta", "rules", $"rule-{i}.md"),
                $"---\npaths: \"src/module-{i}/**/*.cs\"\n---\nRule {i} content.");
        }

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var scopedOnly = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            InstructionSettings = InstructionSettings.Default with { MaxBytes = 240 },
            Session = new SessionViewDescriptor
            {
                SessionId = "s-cap-scoped",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-cap", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var content = scopedOnly.DeveloperInstructions!;
        // Extract the `# Project Context` section body (after `# Project Context\n\n`).
        var marker = "# Project Context";
        var ctxIdx = content.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsTrue(ctxIdx >= 0, content);
        var projectContextBody = content[(ctxIdx + marker.Length)..].Trim();
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(projectContextBody) <= 240,
            $"Scoped-only manifest exceeded max_bytes: {System.Text.Encoding.UTF8.GetByteCount(projectContextBody)} > 240");
        Assert.IsTrue(scopedOnly.Diagnostics.Any(d => d.Code == "instruction_budget_exceeded"), content);

        // Now add a multibyte AGENTS.md and check hard cap again.
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), string.Concat(Enumerable.Repeat("日本語🚀ルール\n", 40)));
        var mixed = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            InstructionSettings = InstructionSettings.Default with { MaxBytes = 350 },
            Session = new SessionViewDescriptor
            {
                SessionId = "s-cap-mixed",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = project,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "p-cap", Slug = "repo", DisplayName = "Repo", ProjectPath = project },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var mixedContent = mixed.DeveloperInstructions!;
        var mixedIdx = mixedContent.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsTrue(mixedIdx >= 0, mixedContent);
        var mixedBody = mixedContent[(mixedIdx + marker.Length)..].Trim();
        Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(mixedBody) <= 350,
            $"Mixed multibyte prompt exceeded max_bytes: {System.Text.Encoding.UTF8.GetByteCount(mixedBody)} > 350");
        Assert.IsTrue(mixed.Diagnostics.Any(d => d.Code == "instruction_budget_exceeded"));
    }

    [TestMethod]
    public void BuildProjectContext_ImportLimitIsSharedAcrossMultipleInstructionSources()
    {
        using var temp = TestTempDirectory.Create();
        var project = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(project);

        var fileA = Path.Combine(project, "a.md");
        var fileB = Path.Combine(project, "b.md");
        var inc1 = Path.Combine(project, "inc1.md");
        var inc2 = Path.Combine(project, "inc2.md");
        var inc3 = Path.Combine(project, "inc3.md");
        File.WriteAllText(inc1, "INC_ONE");
        File.WriteAllText(inc2, "INC_TWO");
        File.WriteAllText(inc3, "INC_THREE");

        var state = new InstructionImportState();
        var policy = new InstructionImportPolicy { AllowedRepoRoots = [project], MaxImportedFiles = 2 };
        var diagnostics = new List<InstructionDocumentDiagnostic>();
        var receipts = new List<InstructionSourceReceipt>();
        var reader = new AgentInstructionFileReader();

        var outA = InstructionDocumentLoader.ExpandImports(fileA, "@./inc1.md\n@./inc2.md", false, policy, reader, static p => p, diagnostics, receipts, state);
        var outB = InstructionDocumentLoader.ExpandImports(fileB, "@./inc3.md", false, policy, reader, static p => p, diagnostics, receipts, state);

        StringAssert.Contains(outA, "INC_ONE");
        StringAssert.Contains(outA, "INC_TWO");
        Assert.IsFalse(outB.Contains("INC_THREE", StringComparison.Ordinal), "Third import across second source must hit shared limit.");
        Assert.IsTrue(diagnostics.Any(d => d.Code == "instruction_import_limit_exceeded"));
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
