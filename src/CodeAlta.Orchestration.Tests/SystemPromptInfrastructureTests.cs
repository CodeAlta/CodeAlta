using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class SystemPromptInfrastructureTests
{
    [TestMethod]
    public void OtherTools_PromptLabelsFollowTheSelectedSkillFolder()
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var app = Path.Combine(home, "app");
        WriteSystem(app, "default", "Built-in default system.");
        WritePrompt(app, "default", "Default", "default", "Built-in default prompt.");
        var global = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName;
        var options = new CatalogOptions { GlobalRoot = global };
        var template = new AgentInstructionTemplateProvider(new SkillCatalog([new UserClaudeSkillRootProvider()]),
            options, new FileSystemPromptContentLocator(app), null, new(home, home));
        var session = new SessionViewDescriptor
        {
            SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", Kind = SessionViewKind.GlobalSession, WorkingDirectory = global,
        };
        foreach (var folder in new[] { ".claude", "custom" })
        {
            var skill = Directory.CreateDirectory(Path.Combine(home, folder, "skills", "fixture")).FullName;
            File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: fixture\ndescription: A test skill.\n---\nTest.");
        }

        string Prompt() => template.BuildGeneralInstructions(session, null, "model").DeveloperInstructions!;
        StringAssert.Contains(Prompt(), "location=\"user ~/.claude/skills\"");
        File.WriteAllText(options.ConfigPath, "[other_tools.claude]\nfolder = '~/custom'\n");
        StringAssert.Contains(Prompt(), $"location=\"user {Path.Combine(home, "custom", "skills")}\"");
    }

    [TestMethod]
    public void OtherTools_MovedInstructionsAndAgentsUseNewRootsButTildeStillMeansHome()
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var app = Path.Combine(home, "app");
        WriteSystem(app, "default", "Built-in default system.");
        WritePrompt(app, "default", "Default", "default", "Built-in default prompt.");
        var global = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName;
        var moved = Directory.CreateDirectory(Path.Combine(home, "custom")).FullName;
        var rules = Directory.CreateDirectory(Path.Combine(moved, "rules")).FullName;
        foreach (var old in new[] { ".claude", ".copilot" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(home, old)).FullName, "old.md"), "No longer allowed.");
        File.WriteAllText(Path.Combine(moved, "CLAUDE.md"), "Moved instructions.\n@~/custom/import.md\n@~/.claude/old.md\n@~/.copilot/old.md");
        File.WriteAllText(Path.Combine(moved, "import.md"), "Imported from home.");
        File.WriteAllText(Path.Combine(rules, "one.md"), "Moved rule.");
        var tools = CodeAlta.Agent.OtherToolFolders.Resolve(home, claudeFolder: "~/custom", copilotFolder: "invalid");
        var locator = new FileSystemPromptContentLocator(app);
        var roots = locator.GetRoots(new SystemPromptDiscoveryContext { UserProfileRoot = home, OtherTools = tools });
        Assert.AreEqual(Path.Combine(moved, "agents"), roots.ClaudeUserAgentsRoot);
        Assert.IsNull(roots.CopilotUserAgentsRoot);
        var bundle = new SystemPromptBuilder(locator).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserProfileRoot = home, UserCodeAltaRoot = global, OtherTools = tools,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });
        StringAssert.Contains(bundle.DeveloperInstructions!, "Moved instructions.");
        StringAssert.Contains(bundle.DeveloperInstructions!, "Moved rule.");
        StringAssert.Contains(bundle.DeveloperInstructions!, "Imported from home.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("No longer allowed.", StringComparison.Ordinal));
        Assert.AreEqual(2, bundle.Diagnostics.Count(item => item.Code == "external_instruction_import_blocked"));
        Assert.AreEqual(1, bundle.Diagnostics.Count(item => item.Code == "invalid_other_tool_folder"));
    }

    [TestMethod]
    public void OtherTools_DisabledUserSourcesAreNotAgentOrInstructionRoots()
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var app = Path.Combine(home, "app");
        WriteSystem(app, "default", "Built-in default system.");
        WritePrompt(app, "default", "Default", "default", "Built-in default prompt.");
        var global = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName;
        File.WriteAllText(Path.Combine(global, "AGENTS.local.md"), "Local.\n@~/.claude/import.md\n@~/.copilot/import.md");
        foreach (var folder in new[] { ".claude", ".copilot" })
        {
            var path = Directory.CreateDirectory(Path.Combine(home, folder)).FullName;
            File.WriteAllText(Path.Combine(path, "import.md"), "Hidden import.");
            File.WriteAllText(Path.Combine(path, folder == ".claude" ? "CLAUDE.md" : "copilot-instructions.md"), "Hidden file.");
        }

        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".claude", "rules")).FullName, "one.md"), "Hidden rule.");
        var tools = CodeAlta.Agent.OtherToolFolders.Resolve(home, claudeAgents: false, claudeInstructions: false, copilotAgents: false, copilotInstructions: false);
        var locator = new FileSystemPromptContentLocator(app);
        var roots = locator.GetRoots(new SystemPromptDiscoveryContext { UserProfileRoot = home, OtherTools = tools });
        Assert.IsNull(roots.ClaudeUserAgentsRoot);
        Assert.IsNull(roots.CopilotUserAgentsRoot);
        var bundle = new SystemPromptBuilder(locator).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserProfileRoot = home, UserCodeAltaRoot = global, OtherTools = tools,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });
        StringAssert.Contains(bundle.DeveloperInstructions!, "Local.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Hidden", StringComparison.Ordinal));
        Assert.AreEqual(2, bundle.Diagnostics.Count(item => item.Code == "external_instruction_import_blocked"));
    }

    [TestMethod]
    [DataRow(null, false, true, "delegated")]
    [DataRow(null, false, false, "delegated")]
    [DataRow(null, true, false, "skipped")]
    [DataRow("~/account", false, true, "injected")]
    [DataRow("~/account", false, false, "skipped")]
    [DataRow("~/account", true, true, "injected")]
    [DataRow("~/account", true, false, "skipped")]
    [DataRow("~/.claude/", true, false, "skipped")]
    public void ClaudeInstructions_RespectAccountAndDiscoveryOwnership(string? configDir, bool disabled, bool enabled, string expectedClaude)
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var project = Path.Combine(home, "project");
        var separate = configDir == "~/account";
        if (configDir == "~/.claude/" && OperatingSystem.IsWindows()) configDir = "~/.CLAUDE/";
        var provider = configDir is null ? "" : $"config_dir = '{configDir}'";
        var config = $"""
            [other_tools.claude]
            instructions = {enabled.ToString().ToLowerInvariant()}
            [providers.work]
            type = "claude-code"
            disable_claude_mds = {disabled.ToString().ToLowerInvariant()}
            {provider}
            """;
        foreach (var name in new[] { ".claude", "account", "project" })
        {
            var folder = Path.Combine(home, name);
            var rules = Directory.CreateDirectory(Path.Combine(name == "project" ? Path.Combine(project, ".claude") : folder, "rules")).FullName;
            File.WriteAllText(Path.Combine(folder, "CLAUDE.md"), $"File for {name}.\n@detail.md");
            File.WriteAllText(Path.Combine(folder, "detail.md"), $"Detail for {name}.");
            File.WriteAllText(Path.Combine(rules, "style.md"), $"Rule for {name}.");
        }

        var bundle = BuildClaudePrompt(home, config);
        var receipts = bundle.Manifest.Parts.Single(p => p.Key == "project.context").Receipts;
        var text = bundle.DeveloperInstructions!;
        Check(".claude", expectedClaude);
        Check("project", disabled ? "injected" : "delegated");
        if (separate) Check("account", disabled ? "injected" : "delegated");
        else Assert.IsFalse(text.Contains("File for account.", StringComparison.Ordinal));

        void Check(string name, string status)
        {
            var isProject = name == "project";
            var file = isProject ? "CLAUDE.md" : Path.Combine(home, name, "CLAUDE.md");
            var rule = isProject ? ".claude/rules/style.md" : Path.Combine(home, name, "rules", "style.md");
            foreach (var path in new[] { file, rule })
            {
                var receipt = receipts.Single(r => string.Equals(r.DisplayPath, path, StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(status, receipt.Status, path);
                if (status == "skipped") StringAssert.Contains(receipt.Reason!, "other_tools.claude.instructions");
                if (!isProject && status == "injected") StringAssert.Contains(receipt.Reason!, name == "account" ? "account folder" : "Claude folder");
            }

            foreach (var kind in new[] { "File", "Detail", "Rule" })
                Assert.AreEqual(status == "injected", text.Contains($"{kind} for {name}.", StringComparison.Ordinal), $"{kind} for {name}");
        }
    }

    [TestMethod]
    [DataRow("args = ['--settings', 'override.json']", "project/override.json")]
    [DataRow("args = ['--settings=override.json']", "project/override.json")]
    [DataRow("args = ['--settings', '{\"env\":{\"CLAUDE_CODE_DISABLE_CLAUDE_MDS\":\"1\"}}']", null)]
    [DataRow("", "account/settings.json")]
    [DataRow("", "project/.claude/settings.json")]
    [DataRow("", "project/.claude/settings.local.json")]
    [DataRow("", "account/settings.json", "{invalid", "0", false)]
    [DataRow("", "account/settings.json", "{\"env\":{\"CLAUDE_CODE_DISABLE_CLAUDE_MDS\":\"0\"}}", "1", false)]
    public void ClaudeInstructions_SettingsOverrideLaunchEnvironment(string args, string? file,
        string settings = """{"env":{"CLAUDE_CODE_DISABLE_CLAUDE_MDS":"1"}}""", string launch = "0", bool injected = true)
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var account = Directory.CreateDirectory(Path.Combine(home, "account")).FullName;
        Directory.CreateDirectory(Path.Combine(home, "project", ".claude"));
        File.WriteAllText(Path.Combine(account, "CLAUDE.md"), "Account guidance.");
        File.WriteAllText(Path.Combine(home, "project", "CLAUDE.md"), "Project guidance.");
        if (file is not null)
            File.WriteAllText(Path.Combine(home, file), settings);
        var bundle = BuildClaudePrompt(home, $"""
            [providers.work]
            type = "claude-code"
            {args}
            [providers.work.env]
            CLAUDE_CONFIG_DIR = '{account}'
            CLAUDE_CODE_DISABLE_CLAUDE_MDS = "{launch}"
            """);
        Assert.AreEqual(injected, bundle.DeveloperInstructions!.Contains("Account guidance.", StringComparison.Ordinal));
        Assert.AreEqual(injected, bundle.DeveloperInstructions!.Contains("Project guidance.", StringComparison.Ordinal));
        Assert.IsTrue(bundle.Manifest.Parts.Single(p => p.Key == "project.context").Receipts.All(r => r.Status == (injected ? "injected" : "delegated")));
        Assert.IsEmpty(bundle.Diagnostics);
    }

    [TestMethod]
    public void ClaudeInstructions_MovedDiscoveryFolderDoesNotBlockDefaultAccountImports()
    {
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        Directory.CreateDirectory(Path.Combine(home, "project"));
        var account = Directory.CreateDirectory(Path.Combine(home, ".claude")).FullName;
        var moved = Directory.CreateDirectory(Path.Combine(home, "custom")).FullName;
        File.WriteAllText(Path.Combine(account, "CLAUDE.md"), "Account.\n@detail.md\n@~/custom/omitted.md");
        File.WriteAllText(Path.Combine(account, "detail.md"), "Imported account detail.");
        File.WriteAllText(Path.Combine(moved, "omitted.md"), "Disabled detail.");
        var bundle = BuildClaudePrompt(home, """
            [other_tools.claude]
            folder = "~/custom"
            instructions = false
            [providers.work]
            type = "claude-code"
            config_dir = "~/.claude"
            disable_claude_mds = true
            """);
        StringAssert.Contains(bundle.DeveloperInstructions!, "Imported account detail.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Disabled detail.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ClaudeInstructions_UserRulesFollowSafeLinksOnlyAndHonorGlobs()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        var user = Directory.CreateDirectory(Path.Combine(home, ".claude", "rules")).FullName;
        var account = Directory.CreateDirectory(Path.Combine(home, "account", "rules")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(home, "project", ".claude", "rules")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(home, "shared")).FullName;
        var secret = Directory.CreateDirectory(Path.Combine(home, ".ssh")).FullName;
        File.WriteAllText(Path.Combine(shared, "style.md"), "Shared style.");
        File.WriteAllText(Path.Combine(shared, "scoped.md"), "---\npaths: \"**/*.cs\"\n---\nScoped only.");
        File.WriteAllText(Path.Combine(secret, "private.md"), "Not public.");
        File.WriteAllText(Path.Combine(home, "rule.md"), "Linked account rule.");
        Directory.CreateSymbolicLink(Path.Combine(user, "shared"), shared);
        Directory.CreateSymbolicLink(Path.Combine(user, "secret"), secret);
        File.CreateSymbolicLink(Path.Combine(account, "external.md"), Path.Combine(home, "rule.md"));
        File.CreateSymbolicLink(Path.Combine(account, "private.md"), Path.Combine(secret, "private.md"));
        File.CreateSymbolicLink(Path.Combine(project, "rejected.md"), Path.Combine(home, "rule.md"));

        var bundle = BuildClaudePrompt(home, """
            [providers.work]
            type = "claude-code"
            config_dir = "~/account"
            disable_claude_mds = true
            """);
        var text = bundle.DeveloperInstructions!;
        StringAssert.Contains(text, "Shared style.");
        StringAssert.Contains(text, "Linked account rule.");
        StringAssert.Contains(text, "scoped.md` applies to `**/*.cs`");
        Assert.IsFalse(text.Contains("Scoped only.", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("Not public.", StringComparison.Ordinal));
        var receipts = bundle.Manifest.Parts.Single(p => p.Key == "project.context").Receipts;
        foreach (var name in new[] { "rejected.md", "secret", "private.md" })
            Assert.IsTrue(receipts.Any(r => r.Status == "blocked" && Path.GetFileName(r.DisplayPath) == name), name);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ClaudeInstructions_LinkedAccountIsLoadedOnlyOnce(bool disabled)
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = TempDirectory.Create();
        var home = temp.Path;
        Directory.CreateDirectory(Path.Combine(home, "project"));
        var folder = Directory.CreateDirectory(Path.Combine(home, ".claude")).FullName;
        File.WriteAllText(Path.Combine(folder, "CLAUDE.md"), "One copy.\n@detail.md");
        File.WriteAllText(Path.Combine(folder, "detail.md"), "Account detail.");
        Directory.CreateSymbolicLink(Path.Combine(home, "alias"), folder);
        var bundle = BuildClaudePrompt(home, $"""
            [other_tools.claude]
            folder = "~/alias"
            [providers.work]
            type = "claude-code"
            config_dir = "~/.claude"
            disable_claude_mds = {disabled.ToString().ToLowerInvariant()}
            """);
        Assert.AreEqual(disabled, bundle.DeveloperInstructions!.Contains("One copy.", StringComparison.Ordinal));
        Assert.AreEqual(disabled, bundle.DeveloperInstructions!.Contains("Account detail.", StringComparison.Ordinal));
        var receipts = bundle.Manifest.Parts.Single(p => p.Key == "project.context").Receipts;
        Assert.AreEqual(disabled ? "injected" : "delegated", receipts.Single(r => r.Kind == "user").Status);
    }

    private static SystemPromptBundle BuildClaudePrompt(string home, string config)
    {
        var app = Path.Combine(home, "app");
        WriteSystem(app, "default", "Fixture system.");
        WritePrompt(app, "default", "Default", "default", "Fixture prompt.");
        var global = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName;
        var project = Path.Combine(home, "project");
        var options = new CatalogOptions { GlobalRoot = global };
        File.WriteAllText(options.ConfigPath, config);
        var template = new AgentInstructionTemplateProvider(null, options, new FileSystemPromptContentLocator(app), null, new(home, project));
        var session = new SessionViewDescriptor
        {
            SessionId = "session-1", ProviderId = "claude-code", ProviderKey = "work", Kind = SessionViewKind.ProjectSession, WorkingDirectory = project,
        };
        return template.BuildGeneralInstructions(session, new ProjectDescriptor { Id = "p", Slug = "project", DisplayName = "Project", ProjectPath = project }, "model").PromptBundle!;
    }

    [TestMethod]
    public void PromptDiscoveryAndSelection_RejectPrivateResourcesAndLinkedFiles()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = TempDirectory.Create();
        var global = Path.Combine(temp.Path, "profile");
        var package = Path.Combine(global, "external-plugins", "packages", "revision", "package");
        WritePrompt(package, "hidden", "Hidden", "default", "PRIVATE");
        WritePrompt(global, "visible", "Visible", "default", "Local.");
        File.CreateSymbolicLink(Path.Combine(global, "prompts", "agents", "linked.prompt.md"),
            Path.Combine(package, "prompts", "agents", "hidden.prompt.md"));
        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(Path.Combine(temp.Path, "app")), () => [Path.Combine(package, "prompts")]);
        var query = new AgentPromptCatalogQuery { UserCodeAltaRoot = global };
        CollectionAssert.AreEqual(new[] { "visible" }, catalog.ListPrompts(query).Select(static item => item.PromptName).ToArray());
        CollectionAssert.AreEqual(new[] { "visible" }, catalog.ListEffectivePrompts(query).Select(static item => item.PromptName).ToArray());

        var app = Path.Combine(temp.Path, "app");
        WriteSystem(app, "default", "Built-in system.");
        WritePrompt(app, "default", "Default", "default", "Built-in prompt.");
        WriteSystem(package, "default", "PRIVATE SYSTEM");
        File.WriteAllText(Path.Combine(package, "prompts", "system", "private-name.txt"), "PRIVATE FILE");
        Directory.CreateSymbolicLink(Path.Combine(global, "prompts", "system"), Path.Combine(package, "prompts", "system"));
        foreach (var name in new[] { "linked", "hidden" })
        {
            var bundle = new SystemPromptBuilder(new FileSystemPromptContentLocator(app)).Build(new SystemPromptBuildRequest
            {
                ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserProfileRoot = temp.Path,
                UserCodeAltaRoot = global, PluginPromptRoots = [Path.Combine(package, "prompts")], SelectedPromptName = name,
                Session = new SessionViewDescriptor { SessionId = "boxed", ProviderId = "codex", ProviderKey = "codex", Kind = SessionViewKind.ProjectSession },
            });
            StringAssert.Contains(All(bundle), "Built-in prompt.");
            Assert.DoesNotContain("PRIVATE", bundle.SystemMessage + All(bundle));
            Assert.IsFalse(bundle.Diagnostics.Any(item => item.Message.Contains("private-name", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public void AgentPromptCatalog_ListsBuiltInGlobalProjectAndMarksOverrides()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        WritePrompt(appBase, "default", "Default Built-in", "default", "Built-in body.");
        WritePrompt(globalRoot, "default", "Default Global", "default", "Global body.");
        WritePrompt(globalRoot, "global-extra", "Global Extra", "default", "Global extra body.");
        WritePrompt(projectRoot, "default", "Default Project", "project-system", "Project body.");

        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var allPrompts = catalog.ListPrompts(new AgentPromptCatalogQuery
        {
            UserCodeAltaRoot = globalRoot,
            ProjectRoot = projectRoot,
            ProjectPromptResourcesTrusted = true,
        });

        CollectionAssert.AreEqual(
            new[]
            {
                AgentPromptSourceKind.BuiltIn,
                AgentPromptSourceKind.UserGlobal,
                AgentPromptSourceKind.UserGlobal,
                AgentPromptSourceKind.Project,
            },
            allPrompts.Select(static prompt => prompt.SourceKind).ToArray());
        Assert.IsTrue(allPrompts.Single(prompt => prompt.SourceKind == AgentPromptSourceKind.BuiltIn).IsShadowed);
        Assert.IsTrue(allPrompts.Single(prompt => prompt.SourceKind == AgentPromptSourceKind.UserGlobal && prompt.PromptName == "default").IsShadowed);

        var effectiveDefault = catalog.ResolvePrompt(
            new AgentPromptCatalogQuery
            {
                UserCodeAltaRoot = globalRoot,
                ProjectRoot = projectRoot,
                ProjectPromptResourcesTrusted = true,
            },
            "default");

        Assert.IsNotNull(effectiveDefault);
        Assert.AreEqual(AgentPromptSourceKind.Project, effectiveDefault.SourceKind);
        Assert.AreEqual("Default Project", effectiveDefault.DisplayName);
        Assert.AreEqual("project-system", effectiveDefault.SystemPromptName);
    }

    [TestMethod]
    public void ASubProject_TakesThePromptsOfTheFoldersItInheritsFrom_ItsOwnReplacingOrAddingToThem()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        // The helpers write the prompts of a folder whose name ends with "project" in its `.alta/prompts`.
        var repository = Path.Combine(temp.Path, "contoso-project");
        var billing = Path.Combine(repository, "services", "billing-project");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        WritePrompt(repository, "release", "Release", "default", "Release from the repository.");
        WritePrompt(repository, "review", "Review", "default", "Review from the repository.");
        WritePrompt(billing, "review", name: null, "default", "And the invoices of billing.", frontmatterLines: ["mode: append"]);
        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var query = new AgentPromptCatalogQuery { ProjectRoot = billing, InheritedProjectRoots = [repository], ProjectPromptResourcesTrusted = true };

        var release = catalog.ResolvePrompt(query, "release");
        Assert.AreEqual(("Release", AgentPromptSourceKind.Project), (release?.DisplayName, release?.SourceKind), "a prompt of the repository");
        Assert.AreEqual($"Review from the repository.{Environment.NewLine}{Environment.NewLine}And the invoices of billing.", catalog.ResolvePrompt(query, "review")?.Body,
            "the prompt of the sub-project adds to the one of its repository");
        Assert.AreEqual("default", catalog.ResolvePrompt(new AgentPromptCatalogQuery { ProjectRoot = billing, ProjectPromptResourcesTrusted = true }, "release")?.PromptName,
            "a project that is no sub-project reads its own folder only");

        var bundle = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase)).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = billing, Kind = SessionViewKind.ProjectSession },
            Project = new ProjectDescriptor
            {
                Id = "0b6f6d6e-0000-8000-8000-000000000001", Slug = "contoso-billing", ProjectPath = billing, ParentId = "0b6f6d6e-0000-8000-8000-000000000000",
                SubPath = "services/billing-project", InheritedRoots = [repository],
            },
            SelectedPromptName = "release",
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: false, ToolGuidance: false),
        });
        Assert.AreEqual("release", bundle.Manifest.Composition.AgentPromptName, "a session of the sub-project runs with a prompt of its repository");
        StringAssert.Contains(bundle.DeveloperInstructions!, "Release from the repository.");
    }

    [TestMethod]
    public void AgentPromptCatalog_AppendsEffectiveAgentPromptBodyAndMetadata()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        WritePrompt(appBase, "default", "Default Built-in", "built-in-system", "Built-in body.", "Built-in description.");
        WritePrompt(
            globalRoot,
            "default",
            name: null,
            system: "default",
            body: "Global appended body.",
            description: null,
            frontmatterLines: ["mode: append"]);

        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var allPrompts = catalog.ListPrompts(new AgentPromptCatalogQuery
        {
            UserCodeAltaRoot = globalRoot,
        });
        var effectiveDefault = catalog.ResolvePrompt(
            new AgentPromptCatalogQuery
            {
                UserCodeAltaRoot = globalRoot,
            },
            "default");

        Assert.IsNotNull(effectiveDefault);
        Assert.AreEqual(AgentPromptSourceKind.UserGlobal, effectiveDefault.SourceKind);
        Assert.AreEqual(PromptCompositionMode.Append, effectiveDefault.Mode);
        Assert.AreEqual("Default Built-in", effectiveDefault.DisplayName);
        Assert.AreEqual("Built-in description.", effectiveDefault.Description);
        Assert.AreEqual("built-in-system", effectiveDefault.SystemPromptName);
        Assert.AreEqual($"Built-in body.{Environment.NewLine}{Environment.NewLine}Global appended body.", effectiveDefault.Body);
        Assert.IsFalse(allPrompts.Single(prompt => prompt.SourceKind == AgentPromptSourceKind.BuiltIn).IsShadowed);
        Assert.IsFalse(allPrompts.Single(prompt => prompt.SourceKind == AgentPromptSourceKind.UserGlobal).IsShadowed);
    }

    [TestMethod]
    public void SystemPromptBuilder_UsesSelectedAgentPromptBodyAndSystemProperty()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        WriteSystem(projectRoot, "custom-system", "Project custom system.");
        WritePrompt(projectRoot, "review", "Review", "custom-system", "Review the current change set.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = projectRoot,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor
            {
                Id = "project-1",
                Slug = "project-1",
                DisplayName = "Project 1",
                ProjectPath = projectRoot,
            },
            UserCodeAltaRoot = globalRoot,
            SelectedPromptName = "review",
            PartOptionsOverride = new PartialSystemPromptPartOptions(
                Skills: false,
                ProjectContext: false,
                RuntimeContext: false,
                ToolGuidance: false),
        });

        Assert.AreEqual("Project custom system.", bundle.SystemMessage);
        StringAssert.Contains(bundle.DeveloperInstructions!, "# Agent Prompt");
        StringAssert.Contains(bundle.DeveloperInstructions!, "Review the current change set.");
        Assert.AreEqual("custom-system", bundle.Manifest.Composition.SystemPromptName);
        Assert.AreEqual("review", bundle.Manifest.Composition.AgentPromptName);
        Assert.IsTrue(bundle.Manifest.Parts.Any(static part => part.Key == "agents/review" && part.Status == "selected"));
    }

    [TestMethod]
    public void SystemPromptBuilder_TellsASessionThatHasExecToRunItsIndependentPartsTogether()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        string Instructions(string mode, params string[] disabled) => InstructionsOf(mode, null, disabled);
        string InstructionsOf(string mode, AltaActorProvenance? createdBy, params string[] disabled) => builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = projectRoot, Kind = SessionViewKind.ProjectSession, CreatedBy = createdBy },
            UserCodeAltaRoot = Path.Combine(temp.Path, "global"),
            CodeMode = mode,
            DisabledTools = disabled.ToHashSet(StringComparer.Ordinal),
        }).DeveloperInstructions!;

        var on = Instructions("on");
        StringAssert.Contains(on, "# Code Mode");
        StringAssert.Contains(on, "Several independent reads or searches: one `exec`");
        StringAssert.Contains(on, "await Promise.allSettled([");
        Assert.DoesNotContain("your first call is one `exec`", on);
        Assert.DoesNotContain(SystemPromptBuilder.CodeModeOnlyGuidance, on);
        StringAssert.Contains(Instructions("only"), SystemPromptBuilder.CodeModeOnlyGuidance);
        // A sub-agent of a script does its part itself: each level of sub-agents is a whole session more.
        Assert.DoesNotContain(SystemPromptBuilder.CodeModeSubAgentGuidance, on);
        StringAssert.Contains(InstructionsOf("on", new AltaActorProvenance { Kind = AltaActorProvenance.WorkflowKind }), SystemPromptBuilder.CodeModeSubAgentGuidance);
        // A session without exec is not told about it, so that it never calls a tool it does not have.
        Assert.DoesNotContain("# Code Mode", Instructions("off"));
        Assert.DoesNotContain("# Code Mode", Instructions("on", "exec"));
        // The same text for every session of a mode: provider prompt caches hold.
        Assert.AreEqual(on, Instructions("on"));
    }

    [TestMethod]
    public void SystemPromptBuilder_UsesAgentPromptFrontmatterCompositionOverrides()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        WritePrompt(
            projectRoot,
            "minimal",
            "Minimal",
            "default",
            "Minimal prompt body.",
            frontmatterLines:
            [
                "skills: false",
                "project_context: false",
                "runtime_context: false",
                "tool_guidance: false",
            ]);

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = projectRoot,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor
            {
                Id = "project-1",
                Slug = "project-1",
                DisplayName = "Project 1",
                ProjectPath = projectRoot,
            },
            UserCodeAltaRoot = globalRoot,
            SelectedPromptName = "minimal",
            AvailableSkillsMarkdown = "Available skill guidance.",
        });

        var developerInstructions = bundle.DeveloperInstructions!;
        StringAssert.Contains(developerInstructions, "Minimal prompt body.");
        Assert.IsFalse(developerInstructions.Contains("# Runtime Context", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("# Tool Guidance", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("# Agent Prompts", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("# Available Skills", StringComparison.Ordinal));
        Assert.IsFalse(bundle.Manifest.Parts.Any(static part => part.Kind is "runtime_context" or "tool_guidance" or "agent_prompts" or "available_skills"));
        Assert.AreEqual("minimal", bundle.Manifest.Composition.AgentPromptName);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.Skills);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.ProjectContext);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.RuntimeContext);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.ToolGuidance);
    }

    [TestMethod]
    public void SystemPromptBuilder_UnreadableAncestorInstructions_AreReportedWithoutBlockingComposition()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("This regression uses Windows file sharing, not Unix permissions.");
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var parent = Directory.CreateDirectory(Path.Combine(temp.Path, "parent")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        var blocked = Path.Combine(parent, "AGENTS.md");
        var accessible = Path.Combine(project, "AGENTS.md");
        File.WriteAllText(blocked, "Unavailable ancestor instructions.");
        File.WriteAllText(accessible, "Accessible project instructions.");
        WriteSystem(appBase, "default", "Built-in system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in prompt.");
        using var inaccessible = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None);
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var request = new SystemPromptBuildRequest
        {
            ProviderKey = "inert", ProviderType = "inert", ProtocolFamily = "inert",
            Session = new SessionViewDescriptor { SessionId = "inert", ProviderId = "inert", WorkingDirectory = project },
            DiscoveryScope = new(Path.Combine(temp.Path, "home"), temp.Path),
            UserCodeAltaRoot = Path.Combine(temp.Path, "global"),
            ProjectRoots = [project],
            PartOptionsOverride = new(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        };

        var bundle = builder.Build(request);

        StringAssert.Contains(bundle.DeveloperInstructions!, "Accessible project instructions.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Unavailable ancestor instructions.", StringComparison.Ordinal));
        var warning = bundle.Diagnostics.Single(item => item.Path == blocked);
        Assert.AreEqual(SystemPromptDiagnosticSeverity.Warning, warning.Severity);
        Assert.AreEqual("unreadable_project_context_file", warning.Code);
        StringAssert.Contains(warning.Message, "could not be read");
        Assert.IsTrue(bundle.Manifest.Diagnostics.Contains(warning));
        CollectionAssert.AreEqual(new[] { accessible }, bundle.Manifest.Parts.Single(item => item.Key == "project.context").SourcePaths!.ToArray());
        Assert.AreEqual(bundle.DeveloperInstructions, builder.Build(request).DeveloperInstructions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SystemPromptBuilder_UnreadableCopilotInstructions_ReportWarningAndKeepAccessibleFiles(bool scoped)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("This regression uses Windows file sharing, not Unix permissions.");
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var project = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(temp.Path, "home")).FullName;
        var folder = Directory.CreateDirectory(scoped ? Path.Combine(project, ".github", "instructions") : Path.Combine(home, ".copilot")).FullName;
        var blocked = Path.Combine(folder, scoped ? "blocked.instructions.md" : "copilot-instructions.md");
        File.WriteAllText(blocked, "---\napplyTo: '**/*.cs'\n---\nUnavailable guidance.");
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "Accessible guidance.");
        if (scoped) File.WriteAllText(Path.Combine(folder, "accessible.instructions.md"), "---\napplyTo: '**/*.ts'\n---\nAccessible scoped guidance.");
        WriteSystem(appBase, "default", "Fixture system.");
        WritePrompt(appBase, "default", "Default", "default", "Fixture prompt.");
        using var inaccessible = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None);
        var bundle = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase)).Build(new()
        {
            ProviderKey = "inert", ProviderType = "inert", ProtocolFamily = "inert",
            Session = new() { SessionId = "inert", ProviderId = "inert", WorkingDirectory = project },
            DiscoveryScope = new(home, temp.Path), UserCodeAltaRoot = Path.Combine(temp.Path, "global"), ProjectRoots = [project],
            PartOptionsOverride = new(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });
        var warning = bundle.Diagnostics.Single();
        Assert.AreEqual(blocked, warning.Path);
        Assert.AreEqual("unreadable_project_context_file", warning.Code);
        StringAssert.Contains(bundle.DeveloperInstructions!, "Accessible guidance.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Unavailable guidance.", StringComparison.Ordinal));
        if (scoped) StringAssert.Contains(bundle.DeveloperInstructions!, "accessible.instructions.md");
        Assert.IsFalse(bundle.Manifest.Parts.Single(part => part.Key == "project.context").SourcePaths!.Contains(blocked));
    }

    [TestMethod]
    public void SystemPromptBuilder_ReadsTheInstructionsOfTheCopilotLayout()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var projectRoot = Path.Combine(temp.Path, "project");
        var home = Path.Combine(temp.Path, "home");
        var instructions = Directory.CreateDirectory(Path.Combine(projectRoot, ".github", "instructions", "web")).Parent!.FullName;
        Directory.CreateDirectory(Path.Combine(home, ".copilot"));
        File.WriteAllText(Path.Combine(home, ".copilot", "copilot-instructions.md"), "Answer in short sentences.");
        File.WriteAllText(Path.Combine(projectRoot, "AGENTS.md"), "Project instructions.");
        File.WriteAllText(Path.Combine(instructions, "web", "frontend.instructions.md"), "---\napplyTo: \"src/**/*.ts,src/**/*.tsx\"\n---\nUse function components.");
        File.WriteAllText(Path.Combine(instructions, "csharp.instructions.md"), "---\ndescription: C# conventions\napplyTo: '**/*.cs'\n---\nFile-scoped namespaces.");
        // Not for a coding agent, or for no file: neither is named.
        File.WriteAllText(Path.Combine(instructions, "review.instructions.md"), "---\napplyTo: \"**\"\nexcludeAgent: \"coding-agent\"\n---\nOnly for reviews.");
        File.WriteAllText(Path.Combine(instructions, "manual.instructions.md"), "---\ndescription: attached by hand\n---\nNothing applies it.");
        File.WriteAllText(Path.Combine(instructions, "notes.md"), "---\napplyTo: \"**\"\n---\nNot an instructions file.");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));

        SystemPromptBundle Build(string? profile) => builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserProfileRoot = profile,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = projectRoot, Kind = SessionViewKind.ProjectSession },
            Project = new ProjectDescriptor { Id = "project-1", Slug = "project-1", DisplayName = "Project 1", ProjectPath = projectRoot },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: false, ToolGuidance: false),
        });

        var text = Build(home).DeveloperInstructions!;
        // The instructions the user wrote for every project come first, then those of the project.
        var personal = text.IndexOf($"File: `{Path.Combine(home, ".copilot", "copilot-instructions.md")}`", StringComparison.Ordinal);
        // The files of the project are named from its root, which the Session Context names.
        var project = text.IndexOf("File: `AGENTS.md`", StringComparison.Ordinal);
        Assert.IsTrue(personal >= 0 && project > personal, text);
        StringAssert.Contains(text, "Answer in short sentences.");
        // The instructions for some files are named with their patterns, and not included.
        StringAssert.Contains(text, "Before you change a file that matches a pattern, read the file of instructions and follow it:");
        StringAssert.Contains(text, "- `.github/instructions/csharp.instructions.md` applies to `**/*.cs`");
        StringAssert.Contains(text, "- `.github/instructions/web/frontend.instructions.md` applies to `src/**/*.ts, src/**/*.tsx`");
        foreach (var absent in new[] { "File-scoped namespaces.", "Use function components.", "review.instructions.md", "manual.instructions.md", "notes.md" })
        {
            Assert.IsFalse(text.Contains(absent, StringComparison.Ordinal), absent);
        }

        // A request that names no profile reads none.
        Assert.IsFalse(Build(null).DeveloperInstructions!.Contains("Answer in short sentences.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SystemPromptBuilder_CodeFormatsPathsInGeneratedMarkdown()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var projectRoot = Path.Combine(temp.Path, "project");
        var workingDirectory = Path.Combine(projectRoot, ".alta");
        var projectContextFile = Path.Combine(projectRoot, "AGENTS.md");
        Directory.CreateDirectory(workingDirectory);
        File.WriteAllText(projectContextFile, "Project instructions.");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = workingDirectory,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor
            {
                Id = "project-1",
                Slug = "project-1",
                DisplayName = "Project 1",
                ProjectPath = projectRoot,
            },
            PartOptionsOverride = new PartialSystemPromptPartOptions(
                Skills: false,
                ProjectContext: true,
                RuntimeContext: true,
                ToolGuidance: false),
        });

        var developerInstructions = All(bundle);
        StringAssert.Contains(bundle.SessionInstructions, $"- Current working directory: `{Path.GetFullPath(workingDirectory)}`");
        StringAssert.Contains(bundle.SessionInstructions, $"- Project root: `{Path.GetFullPath(projectRoot)}`");
        StringAssert.Contains(bundle.DeveloperInstructions, "File: `AGENTS.md`");
        // How an answer names a file, so that the frontends open it: a link relative to the root that is named above.
        StringAssert.Contains(developerInstructions, "- Links to files: to point the user to a file, write a Markdown link whose target is the path of the file relative to the project root, with forward slashes, and `#L<line>` after it");
        StringAssert.Contains(developerInstructions, "`[Program.cs](src/Program.cs#L42)`");
        // How an answer names a session, so that the desktop shows it as a chip that opens it.
        StringAssert.Contains(developerInstructions, "- Links to sessions: to point the user to a session, such as one you delegated to, write a Markdown link whose target is `session:` and the id of the session");
        // Where long instructions of the user are written down: a file the agent names after the day and the request,
        // which ends with a short hash of the session, under the CodeAlta root of the user (of their profile by default).
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("session-1"u8), 0, 3);
        StringAssert.Contains(developerInstructions, $"- Scratchpad file: `{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alta", "scratchpad", $"<yyyy-mm-dd>-<short-name>-{hash}.md")}`");
        var rooted = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserCodeAltaRoot = projectRoot,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = workingDirectory, Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        });
        StringAssert.Contains(rooted.SessionInstructions!, $"- Scratchpad file: `{Path.Combine(Path.GetFullPath(projectRoot), "scratchpad", $"<yyyy-mm-dd>-<short-name>-{hash}.md")}`");
        var developerRoot = Path.Combine(projectRoot, "dev");
        var isolated = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserCodeAltaRoot = projectRoot,
            InstanceStateRoot = developerRoot,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = workingDirectory, Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        });
        StringAssert.Contains(isolated.SessionInstructions!, $"- Scratchpad file: `{Path.Combine(developerRoot, "scratchpad", $"<yyyy-mm-dd>-<short-name>-{hash}.md")}`");
        // A session with a scratchpad folder of its own (a sandboxed one) has its file there, whatever the instance keeps.
        var own = Path.Combine(developerRoot, "scratchpad", "sandbox", "session-1");
        var sandboxed = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserCodeAltaRoot = projectRoot,
            InstanceStateRoot = developerRoot, ScratchpadRoot = Path.Combine(projectRoot, "elsewhere"), SessionScratchpad = own,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = workingDirectory, Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        });
        StringAssert.Contains(sandboxed.SessionInstructions!, $"- Scratchpad file: `{Path.Combine(own, $"<yyyy-mm-dd>-<short-name>-{hash}.md")}`");
        Assert.AreEqual(isolated.DeveloperInstructions, sandboxed.DeveloperInstructions, "Only the Session Context differs.");
        // A session of no project has no project root: its links start from where it works.
        StringAssert.Contains(rooted.DeveloperInstructions!, "the path of the file relative to the current working directory, with forward slashes");
        // Another session has another hash, whatever its id is made of: two agents never write the same file.
        var other = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex", UserCodeAltaRoot = projectRoot,
            Session = new SessionViewDescriptor { SessionId = "../other", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = workingDirectory, Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        });
        // An application that ships the user guide names it, and says what it is for; one that ships none says nothing.
        Assert.IsFalse(developerInstructions.Contains("CodeAlta user guide", StringComparison.Ordinal));
        var guide = Directory.CreateDirectory(Path.Combine(appBase, "content", "user-guide")).FullName;
        File.WriteAllText(Path.Combine(guide, "readme.md"), "# User Guide");
        StringAssert.Contains(other.SessionInstructions!, "- Scratchpad file:");
        var guided = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = workingDirectory, Kind = SessionViewKind.ProjectSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        }).DeveloperInstructions!;
        StringAssert.Contains(guided, $"- CodeAlta user guide: `{guide}` (start with `readme.md`; the pictures its pages name are in `img/`).");
        StringAssert.Contains(guided, "For a question about CodeAlta itself");
        var otherHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("../other"u8), 0, 3);
        Assert.AreNotEqual(hash, otherHash);
        StringAssert.Contains(other.SessionInstructions!, $"- Scratchpad file: `{Path.Combine(Path.GetFullPath(projectRoot), "scratchpad", $"<yyyy-mm-dd>-<short-name>-{otherHash}.md")}`");
    }

    [TestMethod]
    public void SystemPromptBuilder_ListsTheModelTiers_OnlyWhenTheUserSetSome()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        string Build(string? tiers, bool fallback, bool resume = false) => builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "codex",
            ModelTiers = tiers, ModelFallback = fallback, ModelResume = resume,
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = temp.Path, Kind = SessionViewKind.GlobalSession },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        }).DeveloperInstructions!;

        Assert.IsFalse(Build(null, fallback: true).Contains("Model tiers", StringComparison.Ordinal));
        var listed = Build("`quick` (claude-code:haiku@low)", fallback: false);
        StringAssert.Contains(listed, "- Model tiers: `quick` (claude-code:haiku@low). Give a session one with `alta session create --tier <name>` instead of naming a model.");
        Assert.IsFalse(listed.Contains("goes on with the next model", StringComparison.Ordinal));
        StringAssert.Contains(Build("`quick` (claude-code:haiku@low)", fallback: true), "a session goes on with the next model of its tier");
        Assert.IsFalse(Build("`quick` (claude-code:haiku@low)", fallback: true).Contains("resumes by itself", StringComparison.Ordinal));
        StringAssert.Contains(Build("`quick` (claude-code:haiku@low)", fallback: true, resume: true),
            "When every model of its tier reached its limit, it resumes by itself once a limit resets: a session that waits for it has not failed.");
    }

    [TestMethod]
    public void SystemPromptBuilder_NamesTheWorktreeASessionWorksIn_AndReadsItsInstructionFiles()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        // The project is a folder below the root of its repository; a file above the repository applies to both checkouts.
        var repository = Path.Combine(temp.Path, "work", "repository");
        var projectRoot = Path.Combine(repository, "src", "app");
        var worktreeRoot = Path.Combine(temp.Path, "trees", "quiet-heron");
        var worktree = Path.Combine(worktreeRoot, "src", "app");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktreeRoot, ".git"), "gitdir: " + Path.Combine(repository, ".git", "worktrees", "quiet-heron"));
        File.WriteAllText(Path.Combine(temp.Path, "work", "AGENTS.md"), "Above the repository.");
        File.WriteAllText(Path.Combine(repository, "AGENTS.md"), "Repository, main checkout.");
        File.WriteAllText(Path.Combine(worktreeRoot, "AGENTS.md"), "Repository, worktree.");
        // Not tracked by git: only the main checkout has it.
        File.WriteAllText(Path.Combine(projectRoot, "AGENTS.md"), "Project folder, main checkout only.");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));

        SystemPromptBundle Build(string? worktreeDirectory) => builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = projectRoot,
                WorktreeDirectory = worktreeDirectory,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor { Id = "project-1", Slug = "project-1", DisplayName = "Project 1", ProjectPath = projectRoot },
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: true, RuntimeContext: true, ToolGuidance: false),
        });

        var inWorktree = All(Build(worktree));
        StringAssert.Contains(inWorktree, $"- Current working directory: `{worktree}`");
        StringAssert.Contains(inWorktree, $"- Project root: `{worktree}`");
        // The links to files of that session start from the worktree, which is its project root.
        StringAssert.Contains(inWorktree, "the path of the file relative to the project root, with forward slashes");
        StringAssert.Contains(inWorktree, $"- Git worktree: the working directory is a git worktree of the project, a checkout of its own with its own branch. The main checkout of the project is `{projectRoot}`");
        // The files of the repository come from the worktree; what only the main checkout has, and what is above the repository, stay.
        StringAssert.Contains(inWorktree, "Above the repository.");
        StringAssert.Contains(inWorktree, "Repository, worktree.");
        StringAssert.Contains(inWorktree, "Project folder, main checkout only.");
        Assert.IsFalse(inWorktree.Contains("Repository, main checkout.", StringComparison.Ordinal));

        var inProject = All(Build(null));
        StringAssert.Contains(inProject, $"- Current working directory: `{projectRoot}`");
        StringAssert.Contains(inProject, "Repository, main checkout.");
        Assert.IsFalse(inProject.Contains("Git worktree", StringComparison.Ordinal));
        Assert.IsFalse(inProject.Contains("Repository, worktree.", StringComparison.Ordinal));

        // A worktree whose folder is gone is not where the session works.
        var gone = All(Build(Path.Combine(temp.Path, "trees", "gone", "src", "app")));
        StringAssert.Contains(gone, $"- Current working directory: `{projectRoot}`");
        Assert.IsFalse(gone.Contains("Git worktree", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SystemPromptBuilder_TellsASubProjectSessionItsRepository_InOneLineThatStaysTheSame()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var repository = Path.Combine(temp.Path, "contoso");
        var billing = Directory.CreateDirectory(Path.Combine(repository, "services", "billing")).FullName;
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));

        string Build(ProjectDescriptor project) => All(builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = project.ProjectPath, Kind = SessionViewKind.ProjectSession,
            },
            Project = project,
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: true, ToolGuidance: false),
        }));

        var subProject = new ProjectDescriptor
        {
            Id = "0b6f6d6e-0000-8000-8000-000000000001", Slug = "contoso-billing", DisplayName = "Billing", ProjectPath = billing,
            ParentId = "0b6f6d6e-0000-8000-8000-000000000000", SubPath = "services/billing", InheritedRoots = [repository],
            RepositoryName = "contoso", RepositorySlug = "contoso",
        };
        var prompt = Build(subProject);
        var line = prompt.Split('\n').Single(static text => text.StartsWith("- Repository:", StringComparison.Ordinal));
        Assert.AreEqual($"- Repository: contoso ({repository}); this project is its folder `services/billing`. "
            + "Other projects of the repository: `alta project list --parent contoso`.", line.TrimEnd('\r'));
        Assert.AreEqual(prompt, Build(subProject.Copy()), "The same sub-project gives the same prompt.");

        // A sub-project of a nested map: its repository is a sub-project of another one.
        var platform = Path.Combine(Path.GetDirectoryName(repository)!, "platform-map");
        var nested = subProject.Copy();
        nested.OuterRepositories = [new("0b6f6d6e-0000-8000-8000-000000000009", "platform-map", "platform-map", platform)];
        var nestedLine = Build(nested).Split('\n').Single(static text => text.StartsWith("- Repository:", StringComparison.Ordinal));
        Assert.AreEqual($"- Repository: contoso ({repository}), itself a sub-project of platform-map ({platform}); this project is its folder `services/billing`. "
            + "Other projects of the repository: `alta project list --parent contoso`.", nestedLine.TrimEnd('\r'));

        var plain = Build(new ProjectDescriptor { Id = "0b6f6d6e-0000-8000-8000-000000000000", Slug = "contoso", DisplayName = "contoso", ProjectPath = repository });
        Assert.IsFalse(plain.Contains("- Repository:", StringComparison.Ordinal), "A project that is no sub-project has no such line.");
    }

    [TestMethod]
    public void SystemPromptBuilder_AppendsSystemAndAgentPromptResources()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WriteSystem(globalRoot, "default", "Global system addition.", ["mode: append"]);
        WriteSystem(projectRoot, "default", "Project system addition.", ["append: true"]);
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        WritePrompt(
            globalRoot,
            "default",
            name: null,
            system: "default",
            body: "Global agent addition.",
            frontmatterLines: ["mode: append", "skills: false"]);
        WritePrompt(
            projectRoot,
            "default",
            name: null,
            system: "default",
            body: "Project agent addition.",
            frontmatterLines: ["append: true", "tool_guidance: false"]);

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = projectRoot,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor
            {
                Id = "project-1",
                Slug = "project-1",
                DisplayName = "Project 1",
                ProjectPath = projectRoot,
            },
            UserCodeAltaRoot = globalRoot,
            SelectedPromptName = "default",
            AvailableSkillsMarkdown = "Available skill guidance.",
        });

        var newline = Environment.NewLine;
        Assert.AreEqual($"Built-in default system.{newline}{newline}Global system addition.{newline}{newline}Project system addition.", bundle.SystemMessage);
        StringAssert.Contains(bundle.DeveloperInstructions!, $"Built-in default prompt.{newline}{newline}Global agent addition.{newline}{newline}Project agent addition.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("# Available Skills", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("# Tool Guidance", StringComparison.Ordinal));
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.Skills);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.ToolGuidance);
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "system/default" && part.Status == "selected"));
        Assert.AreEqual(2, bundle.Manifest.Parts.Count(part => part.Key == "system/default" && part.Status == "appended"));
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "agents/default" && part.Status == "selected"));
        Assert.AreEqual(2, bundle.Manifest.Parts.Count(part => part.Key == "agents/default" && part.Status == "appended"));
    }

    [TestMethod]
    public void SystemPromptBuilder_ListsEffectiveAgentPromptsWithoutSensitiveMetadata()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default Built-in", "default", "Built-in default body.", "Built-in default description.");
        WritePrompt(globalRoot, "default", "Default Global", "default", "Global default body.", "Global default description.");
        WritePrompt(globalRoot, "global-extra", "Global Extra", "default", "Global extra body.", "Global extra description.");
        WriteSystem(projectRoot, "project-system", "Project system.");
        WritePrompt(projectRoot, "default", "Project Default", "project-system", "Project default body.", "Project default description.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase));
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor
            {
                SessionId = "session-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = projectRoot,
                Kind = SessionViewKind.ProjectSession,
            },
            Project = new ProjectDescriptor
            {
                Id = "project-1",
                Slug = "project-1",
                DisplayName = "Project 1",
                ProjectPath = projectRoot,
            },
            UserCodeAltaRoot = globalRoot,
            SelectedPromptName = "global-extra",
            PartOptionsOverride = new PartialSystemPromptPartOptions(
                Skills: false,
                ProjectContext: false,
                RuntimeContext: false,
                ToolGuidance: true),
        });

        var developerInstructions = bundle.DeveloperInstructions!;
        var newline = Environment.NewLine;
        StringAssert.Contains(developerInstructions, "# Agent Prompts");
        StringAssert.Contains(developerInstructions, "Agent prompt profiles available for this session:");
        StringAssert.Contains(developerInstructions, $"- current: `global-extra` — Global Extra{newline}  - Source: user-global; system: `default`{newline}  - Description: Global extra description.");
        StringAssert.Contains(developerInstructions, $"- `default` — Project Default{newline}  - Source: project; system: `project-system`{newline}  - Description: Project default description.");
        StringAssert.Contains(developerInstructions, "alta session set_agent --prompt-id <id>");
        StringAssert.Contains(developerInstructions, "alta session send <session-id> --prompt-id <id> --stdin");
        Assert.IsFalse(developerInstructions.Contains("Default Built-in", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("Default Global", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("Project default body.", StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains(projectRoot, StringComparison.Ordinal));
        Assert.IsFalse(developerInstructions.Contains("sha256:", StringComparison.Ordinal));
        Assert.IsTrue(bundle.Manifest.Parts.Any(static part => part.Key == "prompt.discovery" && part.Kind == "agent_prompts" && part.Status == "selected"));
    }

    [TestMethod]
    public void AgentPromptCatalog_ListsTheCustomAgentsOfGitHubCopilot_AfterThePromptsOfCodeAlta()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        var profile = Path.Combine(temp.Path, "home");
        WritePrompt(appBase, "default", "Default", "default", "Built-in body.");
        WritePrompt(projectRoot, "docs", "Docs of CodeAlta", "default", "The docs prompt of CodeAlta.");
        var projectAgents = Directory.CreateDirectory(Path.Combine(projectRoot, ".github", "agents")).FullName;
        var userAgents = Directory.CreateDirectory(Path.Combine(profile, ".copilot", "agents")).FullName;
        // The header of an agent file is YAML: only its top-level scalars present the agent.
        File.WriteAllText(Path.Combine(projectAgents, "reviewer.agent.md"), """
            ---
            name: 'Security reviewer'
            description: >
              Reviews a change
              for security problems
            tools:
              - read
              - search
            mcp-servers:
              scanner:
                name: not-the-agent
                command: scan
            handoffs:
              - label: Fix
                agent: default
            ---
            Review the change for security problems.
            """);
        File.WriteAllText(Path.Combine(projectAgents, "docs.agent.md"), "---\nname: Docs of Copilot\n---\nThe docs agent of Copilot.\n");
        File.WriteAllText(Path.Combine(projectAgents, "README.md"), "# The agents of this project\n");
        File.WriteAllText(Path.Combine(projectAgents, "empty.agent.md"), "---\nname: Empty\n---\n");
        File.WriteAllText(Path.Combine(projectAgents, "a b.agent.md"), "Not an id.\n");
        File.WriteAllText(Path.Combine(userAgents, "reviewer.agent.md"), "The reviewer of the user.\n");
        File.WriteAllText(Path.Combine(userAgents, "planner.md"), "Plan the work.\n");

        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var query = new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot, UserProfileRoot = profile, ProjectRoot = projectRoot, ProjectPromptResourcesTrusted = true };
        var all = catalog.ListPrompts(query);

        CollectionAssert.AreEqual(
            new[] { "BuiltIn:default", "Project:docs", "CopilotUser:planner", "CopilotUser:reviewer", "CopilotProject:docs", "CopilotProject:reviewer" },
            all.Select(static prompt => $"{prompt.SourceKind}:{prompt.PromptName}").ToArray());
        var reviewer = all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.CopilotProject, PromptName: "reviewer" });
        Assert.AreEqual("Security reviewer", reviewer.DisplayName);
        Assert.AreEqual("Reviews a change for security problems", reviewer.Description);
        Assert.AreEqual("Review the change for security problems.", reviewer.Body);
        Assert.IsTrue(reviewer.IsCopilot);
        Assert.IsFalse(reviewer.IsBuiltIn);
        Assert.IsFalse(reviewer.IsShadowed);
        // The agent of the project comes before the one of the user, and a prompt of CodeAlta before both.
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.CopilotUser, PromptName: "reviewer" }).IsShadowed);
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.CopilotProject, PromptName: "docs" }).IsShadowed);
        Assert.AreEqual("planner", all.Single(static prompt => prompt.PromptName == "planner").DisplayName);

        var effective = catalog.ListEffectivePrompts(query);
        CollectionAssert.AreEqual(new[] { "default", "docs", "planner", "reviewer" }, effective.Select(static prompt => prompt.PromptName).ToArray());
        Assert.AreEqual("The docs prompt of CodeAlta.", effective.Single(static prompt => prompt.PromptName == "docs").Body);
        Assert.AreEqual(AgentPromptSourceKind.CopilotProject, catalog.ResolvePrompt(query, "reviewer")!.SourceKind);

        // Without a profile and a project, there is no agent of Copilot.
        Assert.HasCount(1, catalog.ListPrompts(new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot }));
    }

    [TestMethod]
    public void SystemPromptBuilder_UsesACustomAgentOfGitHubCopilotAsTheAgentPrompt()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        var profile = Path.Combine(temp.Path, "home");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var projectAgents = Directory.CreateDirectory(Path.Combine(projectRoot, ".github", "agents")).FullName;
        File.WriteAllText(Path.Combine(projectAgents, "reviewer.agent.md"), "---\nname: Reviewer\ntools: ['read']\n---\nReview the change for security problems.\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, ".copilot", "agents")).FullName, "writer.agent.md"), "Write the documentation.\n");

        SystemPromptBundle Build(string prompt) => new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase)).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = projectRoot, Kind = SessionViewKind.ProjectSession },
            Project = new ProjectDescriptor { Id = "project-1", Slug = "project-1", DisplayName = "Project 1", ProjectPath = projectRoot },
            UserCodeAltaRoot = globalRoot,
            UserProfileRoot = profile,
            SelectedPromptName = prompt,
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: false, ToolGuidance: true),
        });

        var bundle = Build("reviewer");
        Assert.AreEqual("Built-in default system.", bundle.SystemMessage);
        Assert.AreEqual("reviewer", bundle.Manifest.Composition.AgentPromptName);
        StringAssert.Contains(bundle.DeveloperInstructions!, "Review the change for security problems.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Built-in default prompt.", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions.Contains("tools:", StringComparison.Ordinal), "The header of the file is not part of the prompt.");
        Assert.IsTrue(bundle.Manifest.Parts.Any(static part => part.Key == "agents/reviewer" && part.Status == "selected"));
        // The session is told which agents it can give to a sub-agent.
        StringAssert.Contains(bundle.DeveloperInstructions, "- current: `reviewer` — Reviewer");
        StringAssert.Contains(bundle.DeveloperInstructions, "Source: copilot-project");
        StringAssert.Contains(bundle.DeveloperInstructions, "- `writer` — writer");
        StringAssert.Contains(bundle.DeveloperInstructions, "Source: copilot-user");

        StringAssert.Contains(Build("writer").DeveloperInstructions!, "Write the documentation.");

        // A prompt of CodeAlta that is appended extends the agent.
        WritePrompt(globalRoot, "writer", null, "default", "In CodeAlta, write for CodeAlta Desktop first.", description: null, frontmatterLines: ["mode: append"]);
        var extended = Build("writer").DeveloperInstructions!;
        Assert.IsTrue(extended.IndexOf("Write the documentation.", StringComparison.Ordinal) is var first and >= 0
            && extended.IndexOf("In CodeAlta, write for CodeAlta Desktop first.", StringComparison.Ordinal) > first, extended);

        // A prompt of CodeAlta with the same id is the one that is used.
        WritePrompt(projectRoot, "reviewer", "Reviewer of CodeAlta", "default", "The reviewer prompt of CodeAlta.");
        var replaced = Build("reviewer");
        StringAssert.Contains(replaced.DeveloperInstructions!, "The reviewer prompt of CodeAlta.");
        Assert.IsFalse(replaced.DeveloperInstructions!.Contains("Review the change for security problems.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AgentPromptCatalog_ListsTheSubagentsOfClaudeCode_AfterThePromptsOfCodeAlta()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        var profile = Path.Combine(temp.Path, "home");
        WritePrompt(appBase, "default", "Default", "default", "Built-in body.");
        WritePrompt(projectRoot, "docs", "Docs of CodeAlta", "default", "The docs prompt of CodeAlta.");
        var projectAgents = Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "agents")).FullName;
        var userAgents = Directory.CreateDirectory(Path.Combine(profile, ".claude", "agents")).FullName;
        var copilotUserAgents = Directory.CreateDirectory(Path.Combine(profile, ".copilot", "agents")).FullName;
        // The header of a subagent is YAML: its tools are a string or a list, its model a name of Claude Code, and its
        // hooks and MCP servers are maps whose names are not the name of the agent.
        var reviewerPath = Path.Combine(projectAgents, "code-reviewer.md");
        var reviewerText = """
            ---
            name: code-reviewer
            description: "Expert code review specialist.\nUse proactively after writing code."
            tools: Read, Grep, Glob, Bash
            model: sonnet
            mcpServers:
              scanner:
                name: not-the-agent
            ---
            You are a senior code reviewer.
            """;
        File.WriteAllText(reviewerPath, reviewerText);
        File.WriteAllText(Path.Combine(projectAgents, "docs.md"), "---\nname: docs\ndescription: Docs of Claude\n---\nThe docs agent of Claude.\n");
        File.WriteAllText(Path.Combine(projectAgents, "README.md"), "# The agents of this project\n");
        File.WriteAllText(Path.Combine(projectAgents, "empty.md"), "---\nname: empty\n---\n");
        File.WriteAllText(Path.Combine(projectAgents, "notes.txt"), "Not an agent.\n");
        // Claude Code reads the subfolders of its folders of agents too.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(projectAgents, "research")).FullName, "researcher.md"),
            "---\nname: researcher\ntools:\n  - Read\n  - WebSearch\nmodel: inherit\n---\nResearch the question.\n");
        File.WriteAllText(Path.Combine(userAgents, "code-reviewer.md"), "The reviewer of the user.\n");
        File.WriteAllText(Path.Combine(userAgents, "planner.md"), "---\nname: planner\nmodel: opus\n---\nPlan the work.\n");
        // An agent of GitHub Copilot of the user comes after the one of Claude Code of the user, and before the one of the project.
        File.WriteAllText(Path.Combine(copilotUserAgents, "planner.agent.md"), "Plan the work, for Copilot.\n");
        File.WriteAllText(Path.Combine(copilotUserAgents, "code-reviewer.agent.md"), "The reviewer of Copilot.\n");

        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var query = new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot, UserProfileRoot = profile, ProjectRoot = projectRoot, ProjectPromptResourcesTrusted = true };
        var all = catalog.ListPrompts(query);

        CollectionAssert.AreEqual(
            new[]
            {
                "BuiltIn:default", "Project:docs", "ClaudeUser:code-reviewer", "ClaudeUser:planner", "CopilotUser:code-reviewer", "CopilotUser:planner",
                "ClaudeProject:code-reviewer", "ClaudeProject:docs", "ClaudeProject:researcher",
            },
            all.Select(static prompt => $"{prompt.SourceKind}:{prompt.PromptName}").ToArray());
        var reviewer = all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.ClaudeProject, PromptName: "code-reviewer" });
        Assert.AreEqual("code-reviewer", reviewer.DisplayName);
        Assert.AreEqual("Expert code review specialist.\nUse proactively after writing code.", reviewer.Description);
        Assert.AreEqual("You are a senior code reviewer.", reviewer.Body);
        Assert.AreEqual(Path.GetFullPath(reviewerPath), reviewer.SourcePath);
        Assert.IsTrue(reviewer.IsClaude);
        Assert.IsTrue(reviewer.IsExternal);
        Assert.IsFalse(reviewer.IsCopilot);
        Assert.IsFalse(reviewer.IsBuiltIn);
        Assert.IsFalse(reviewer.IsShadowed);
        Assert.AreEqual("Research the question.", all.Single(static prompt => prompt.PromptName == "researcher").Body);
        // The agent of the project comes before those of the user, and a prompt of CodeAlta before all of them.
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.ClaudeUser, PromptName: "code-reviewer" }).IsShadowed);
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.CopilotUser, PromptName: "code-reviewer" }).IsShadowed);
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.ClaudeProject, PromptName: "docs" }).IsShadowed);
        Assert.IsTrue(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.ClaudeUser, PromptName: "planner" }).IsShadowed);
        Assert.IsFalse(all.Single(static prompt => prompt is { SourceKind: AgentPromptSourceKind.CopilotUser, PromptName: "planner" }).IsShadowed);

        var effective = catalog.ListEffectivePrompts(query);
        CollectionAssert.AreEqual(new[] { "default", "docs", "planner", "code-reviewer", "researcher" }, effective.Select(static prompt => prompt.PromptName).ToArray());
        Assert.AreEqual("The docs prompt of CodeAlta.", effective.Single(static prompt => prompt.PromptName == "docs").Body);
        Assert.AreEqual(AgentPromptSourceKind.ClaudeProject, catalog.ResolvePrompt(query, "code-reviewer")!.SourceKind);
        Assert.AreEqual(AgentPromptSourceKind.CopilotUser, catalog.ResolvePrompt(query, "planner")!.SourceKind);

        // A project that is not trusted brings no agent, and without a profile and a project there is no agent of Claude Code.
        Assert.IsFalse(new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase)).ListPrompts(new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot, UserProfileRoot = profile })
            .Any(static prompt => prompt.SourceKind == AgentPromptSourceKind.ClaudeProject));
        Assert.HasCount(1, catalog.ListPrompts(new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot }));
        // CodeAlta never writes the files.
        Assert.AreEqual(reviewerText, File.ReadAllText(reviewerPath));
    }

    [TestMethod]
    public void SystemPromptBuilder_UsesASubagentOfClaudeCodeAsTheAgentPrompt()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        var profile = Path.Combine(temp.Path, "home");
        WriteSystem(appBase, "default", "Built-in default system.");
        WritePrompt(appBase, "default", "Default", "default", "Built-in default prompt.");
        var projectAgents = Directory.CreateDirectory(Path.Combine(projectRoot, ".claude", "agents", "review")).FullName;
        File.WriteAllText(Path.Combine(projectAgents, "reviewer.md"), "---\nname: reviewer\ndescription: Reviews code\ntools: Read, Grep\nmodel: haiku\n---\nReview the change for security problems.\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, ".claude", "agents")).FullName, "writer.md"), "Write the documentation.\n");

        SystemPromptBundle Build(string prompt) => new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase)).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = projectRoot, Kind = SessionViewKind.ProjectSession },
            Project = new ProjectDescriptor { Id = "project-1", Slug = "project-1", DisplayName = "Project 1", ProjectPath = projectRoot },
            UserCodeAltaRoot = globalRoot,
            UserProfileRoot = profile,
            SelectedPromptName = prompt,
            PartOptionsOverride = new PartialSystemPromptPartOptions(Skills: false, ProjectContext: false, RuntimeContext: false, ToolGuidance: true),
        });

        var bundle = Build("reviewer");
        Assert.AreEqual("Built-in default system.", bundle.SystemMessage);
        Assert.AreEqual("reviewer", bundle.Manifest.Composition.AgentPromptName);
        StringAssert.Contains(bundle.DeveloperInstructions!, "Review the change for security problems.");
        Assert.IsFalse(bundle.DeveloperInstructions!.Contains("Built-in default prompt.", StringComparison.Ordinal));
        Assert.IsFalse(bundle.DeveloperInstructions.Contains("model: haiku", StringComparison.Ordinal), "The header of the file is not part of the prompt.");
        Assert.IsTrue(bundle.Manifest.Parts.Any(static part => part.Key == "agents/reviewer" && part.Status == "selected"));
        // The session is told which agents it can give to a sub-agent.
        StringAssert.Contains(bundle.DeveloperInstructions, "- current: `reviewer` — reviewer");
        StringAssert.Contains(bundle.DeveloperInstructions, "Source: claude-project");
        StringAssert.Contains(bundle.DeveloperInstructions, "- `writer` — writer");
        StringAssert.Contains(bundle.DeveloperInstructions, "Source: claude-user");

        StringAssert.Contains(Build("writer").DeveloperInstructions!, "Write the documentation.");

        // A prompt of CodeAlta with the same id is the one that is used.
        WritePrompt(projectRoot, "reviewer", "Reviewer of CodeAlta", "default", "The reviewer prompt of CodeAlta.");
        var replaced = Build("reviewer");
        StringAssert.Contains(replaced.DeveloperInstructions!, "The reviewer prompt of CodeAlta.");
        Assert.IsFalse(replaced.DeveloperInstructions!.Contains("Review the change for security problems.", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SystemPromptBuilder_ComposesInheritedAgentPromptsBeforeTheirHeir()
    {
        using var temp = TempDirectory.Create();
        var appBase = Path.Combine(temp.Path, "app");
        var globalRoot = Path.Combine(temp.Path, "global");
        var projectRoot = Path.Combine(temp.Path, "project");
        Directory.CreateDirectory(projectRoot);
        WriteSystem(appBase, "default", "Built-in default system.");
        WriteSystem(globalRoot, "maui-system", "MAUI system.");
        WritePrompt(appBase, "default", "Default", "default", "Default body.", frontmatterLines: ["disabled_tools: [webget]"]);
        WritePrompt(projectRoot, "default", name: null, system: "default", body: "Project addition to default.", frontmatterLines: ["mode: append"]);
        // `maui` inherits `default` itself: the text of default comes once, before both.
        WritePrompt(globalRoot, "maui", "MAUI", "maui-system", "MAUI body.", frontmatterLines: ["inherit: [default]", "skills: false"]);
        // The list of the issue: a YAML block list.
        WritePrompt(globalRoot, "maui-default", "MAUI Default", "default", "Own body.", frontmatterLines: ["inherit:", "  - default", "  - maui", "  - missing"]);
        WritePrompt(globalRoot, "loop-a", "Loop A", "default", "Loop A body.", frontmatterLines: ["inherit: loop-b"]);
        WritePrompt(globalRoot, "loop-b", "Loop B", "default", "Loop B body.", frontmatterLines: ["inherit: loop-a"]);

        SystemPromptBundle Build(string prompt) => new SystemPromptBuilder(new FileSystemPromptContentLocator(appBase)).Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            Session = new SessionViewDescriptor { SessionId = "session-1", ProviderId = "codex", ProviderKey = "codex", WorkingDirectory = projectRoot, Kind = SessionViewKind.ProjectSession },
            Project = new ProjectDescriptor { Id = "project-1", Slug = "project-1", DisplayName = "Project 1", ProjectPath = projectRoot },
            UserCodeAltaRoot = globalRoot,
            SelectedPromptName = prompt,
        });

        var newline = Environment.NewLine;
        var bundle = Build("maui-default");
        StringAssert.Contains(bundle.DeveloperInstructions!, $"# Agent Prompt{newline}{newline}Default body.{newline}{newline}Project addition to default.{newline}{newline}MAUI body.{newline}{newline}Own body.");
        // What an inherited prompt sets is inherited: its system prompt, its sections and the tools it turns off.
        Assert.AreEqual("MAUI system.", bundle.SystemMessage);
        Assert.IsFalse(bundle.Manifest.Composition.PartOptions.Skills);
        Assert.IsTrue(bundle.DisabledTools.Contains("webget"));
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "agents/default" && part.Status == "inherited"));
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "agents/default" && part.Status == "appended"));
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "agents/maui" && part.Status == "inherited"));
        Assert.AreEqual(1, bundle.Manifest.Parts.Count(part => part.Key == "agents/maui-default" && part.Status == "selected"));
        Assert.IsTrue(bundle.Diagnostics.Any(diagnostic => diagnostic.Code == "missing_inherited_prompt" && diagnostic.Message.Contains("missing", StringComparison.Ordinal)));

        // A circle of prompts that inherit each other is cut where it closes.
        var loop = Build("loop-a");
        StringAssert.Contains(loop.DeveloperInstructions!, $"Loop B body.{newline}{newline}Loop A body.");
        Assert.IsTrue(loop.Diagnostics.Any(diagnostic => diagnostic.Code == "circular_inherited_prompt"));

        // The catalog composes the same way.
        var catalog = new AgentPromptCatalog(new FileSystemPromptContentLocator(appBase));
        var query = new AgentPromptCatalogQuery { UserCodeAltaRoot = globalRoot, ProjectRoot = projectRoot };
        var effective = catalog.ListEffectivePrompts(query).Single(prompt => prompt.PromptName == "maui-default");
        Assert.AreEqual($"Default body.{newline}{newline}Project addition to default.{newline}{newline}MAUI body.{newline}{newline}Own body.", effective.Body);
        Assert.AreEqual("maui-system", effective.SystemPromptName);
        CollectionAssert.AreEqual(new[] { "default", "maui", "missing" }, effective.Inherits.ToArray());
        CollectionAssert.AreEqual(new[] { "default", "maui" }, effective.InheritedPrompts.ToArray());
        CollectionAssert.Contains(effective.DisabledTools.ToArray(), "webget");
        var file = catalog.ListPrompts(query).Single(prompt => prompt.PromptName == "maui");
        CollectionAssert.AreEqual(new[] { "default" }, file.Inherits.ToArray());

        // A prompt not saved yet: what it would be made of.
        var inheritance = catalog.ResolveInheritance(query, "new-one", ["maui", "missing", "new-one"]);
        CollectionAssert.AreEqual(new[] { "default", "maui" }, inheritance.Prompts.Select(static prompt => prompt.PromptName).ToArray());
        CollectionAssert.AreEqual(new[] { "missing" }, inheritance.Missing.ToArray());
        CollectionAssert.AreEqual(new[] { "new-one" }, inheritance.Circular.ToArray());
        Assert.AreEqual($"Default body.{newline}{newline}Project addition to default.", inheritance.Prompts[0].Body);
        Assert.AreEqual("MAUI body.", inheritance.Prompts[1].Body);
        Assert.AreEqual("maui-system", inheritance.SystemPromptName);
        CollectionAssert.AreEqual(new[] { "webget" }, inheritance.DisabledTools.ToArray());
    }

    [TestMethod]
    public void TypedInheritanceUsesEffectiveParentTargetsAndOnlyTheCurrentPromptsAbstractFlag()
    {
        using var temp = TempDirectory.Create();
        var app = Path.Combine(temp.Path, "app");
        var global = Path.Combine(temp.Path, "global");
        void Write(string id, params string[] fields) => WritePrompt(app, id, id, "default", id, frontmatterLines: fields);
        Write("core", "abstract: true", "skills: [shared]");
        Write("artifact", "abstract: true", "inherit: [core]", "targets: [artifact]");
        Write("page", "inherit: [artifact]", "targets: [artifact/page]", "skills: [page-skill, shared]");
        Write("custom", "inherit: [page]");
        Write("coding", "inherit: [core]");
        Write("both", "inherit: [custom, coding]");
        Write("board", "targets: [artifact/acme.board]");
        Write("any", "targets: ['*']");
        WritePrompt(global, "custom", null, "default", "Layer", frontmatterLines: ["mode: append", "skills: [extra]"]);
        var prompts = new AgentPromptCatalog(new FileSystemPromptContentLocator(app))
            .ListEffectivePrompts(new() { UserCodeAltaRoot = global }).ToDictionary(p => p.PromptName);
        Assert.IsFalse(prompts["artifact"].IsSelectable("artifact/page"));
        var custom = prompts["custom"];
        CollectionAssert.AreEqual(new[] { "shared", "page-skill", "extra" }, custom.Skills.ToArray());
        CollectionAssert.AreEqual(new[] { "artifact/page" }, custom.Targets.ToArray());
        Assert.IsTrue(custom.IsSelectable(" ARTIFACT/PAGE/child "));
        Assert.IsFalse(custom.IsSelectable("artifact/pages"));
        Assert.IsFalse(custom.IsSelectable(null));
        Assert.IsTrue(prompts["both"].IsSelectable(""));
        Assert.IsTrue(prompts["both"].IsSelectable("artifact/page"));
        Assert.IsTrue(prompts["any"].IsSelectable("other"));
        Assert.IsTrue(prompts["board"].IsSelectable("artifact/acme.board"));
        Assert.IsTrue(PromptTargets.Match(["artifact"], "artifact/page"));
    }

    [TestMethod]
    public void MissingCustomPromptOnTypedSessionFallsBackToMatchingKindPrompt()
    {
        using var temp = TempDirectory.Create();
        var app = Path.Combine(temp.Path, "app");
        var global = Path.Combine(temp.Path, "global");
        WriteSystem(app, "default", "Base system instructions.");
        WritePrompt(app, "default", "Default", "default", "Default body.");
        WritePrompt(app, "artifact", "Artifact", "default", "Artifact base.", frontmatterLines: ["abstract: true", "targets: [artifact]"]);
        WritePrompt(app, "artifact-page", "Artifact Page", "default", "Page body.", frontmatterLines: ["inherit: [artifact]", "targets: [artifact/page]"]);

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(app));
        var session = new SessionViewDescriptor
        {
            SessionId = "s-fallback",
            Title = "Page",
            ProviderKey = "codex",
            SessionKind = "artifact/page",
            AgentPromptId = "deleted-custom-page",
        };
        var bundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex",
            ProviderType = "codex",
            ProtocolFamily = "openai-codex",
            Model = "gpt-5",
            Session = session,
            UserCodeAltaRoot = global,
            SelectedPromptName = "deleted-custom-page",
        });

        Assert.AreEqual("artifact-page", bundle.Manifest.Composition.AgentPromptName);
        Assert.AreEqual("fallback-default", bundle.Manifest.Composition.AgentPromptReason);
        Assert.IsTrue(bundle.Diagnostics.Any(d => d.Code == "agent_prompt_fallback_default"));
        StringAssert.Contains(bundle.DeveloperInstructions!, "Page body.");
    }

    [TestMethod]
    public void SystemPrompt_ExpandsPlansFolderVariable_AndIncludesNonDefaultInSessionContext()
    {
        using var temp = TempDirectory.Create();
        var app = Directory.CreateDirectory(Path.Combine(temp.Path, "app")).FullName;
        var global = Directory.CreateDirectory(Path.Combine(temp.Path, "global")).FullName;
        WriteSystem(app, "default", "System base.");
        WritePrompt(app, "default", "Default", "default", "Default body.");
        WritePrompt(app, "plan", "Plan", "default", "Write plans under `{{plans_folder}}/` and review with `alta review request file \"{{plans_folder}}/x.md\"`.");

        var builder = new SystemPromptBuilder(new FileSystemPromptContentLocator(app));
        var session = new SessionViewDescriptor { SessionId = "s-plan", Title = "Plan", ProviderKey = "codex", AgentPromptId = "plan" };

        var defaultBundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "openai-codex", Model = "gpt-5",
            Session = session, UserCodeAltaRoot = global, SelectedPromptName = "plan",
        });
        StringAssert.Contains(defaultBundle.DeveloperInstructions!, "Write plans under `.alta/plans/`");
        StringAssert.Contains(defaultBundle.DeveloperInstructions!, "alta review request file \".alta/plans/x.md\"");
        Assert.IsFalse(All(defaultBundle).Contains("{{plans_folder}}", StringComparison.Ordinal));
        Assert.IsFalse(All(defaultBundle).Contains("- Plans folder:", StringComparison.Ordinal));

        var customBundle = builder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = "codex", ProviderType = "codex", ProtocolFamily = "openai-codex", Model = "gpt-5",
            Session = session, UserCodeAltaRoot = global, SelectedPromptName = "plan", PlansFolder = "docs/plans",
        });
        StringAssert.Contains(customBundle.DeveloperInstructions!, "Write plans under `docs/plans/`");
        StringAssert.Contains(customBundle.DeveloperInstructions!, "alta review request file \"docs/plans/x.md\"");
        StringAssert.Contains(customBundle.SessionInstructions!, "- Plans folder: `docs/plans`");
        Assert.IsFalse(All(customBundle).Contains("{{plans_folder}}", StringComparison.Ordinal));
    }

    // The developer instructions and the Session Context, as a provider is sent them.
    private static string All(SystemPromptBundle bundle) => bundle.DeveloperInstructions + "\n\n" + bundle.SessionInstructions;

    private static void WriteSystem(string root, string id, string body, IReadOnlyList<string>? frontmatterLines = null)
    {
        var directory = root.EndsWith("app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(root, "content", "prompts", "system")
            : root.EndsWith("project", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, ".alta", "prompts", "system")
                : Path.Combine(root, "prompts", "system");
        Directory.CreateDirectory(directory);
        var builder = new StringWriter();
        builder.WriteLine("---");
        builder.WriteLine("description: Test system prompt.");
        if (frontmatterLines is not null)
        {
            foreach (var line in frontmatterLines)
            {
                builder.WriteLine(line);
            }
        }

        builder.WriteLine("---");
        builder.WriteLine(body);
        File.WriteAllText(Path.Combine(directory, id + ".system-prompt.md"), builder.ToString());
    }

    private static void WritePrompt(string root, string id, string? name, string system, string body, string? description = "Test agent prompt.", IReadOnlyList<string>? frontmatterLines = null)
    {
        var directory = root.EndsWith("app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(root, "content", "prompts", "agents")
            : root.EndsWith("project", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, ".alta", "prompts", "agents")
                : Path.Combine(root, "prompts", "agents");
        Directory.CreateDirectory(directory);
        var builder = new StringWriter();
        builder.WriteLine("---");
        if (name is not null)
        {
            builder.WriteLine("name: " + name);
        }

        if (!string.Equals(system, "default", StringComparison.OrdinalIgnoreCase))
        {
            builder.WriteLine("system: " + system);
        }

        if (description is not null)
        {
            builder.WriteLine("description: " + description);
        }

        if (frontmatterLines is not null)
        {
            foreach (var line in frontmatterLines)
            {
                builder.WriteLine(line);
            }
        }

        builder.WriteLine("---");
        builder.WriteLine(body);
        File.WriteAllText(Path.Combine(directory, id + ".prompt.md"), builder.ToString());
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-orchestration-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
