using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class SkillsRpcTests
{
    private const string Epoch = "epoch-1";

    [TestMethod]
    public async Task WithoutAnOwnedHost_EveryOperationIsUnavailable_AndAnotherEpochIsRefused()
    {
        var unavailable = new SkillsService();
        Assert.AreEqual("unavailable", (await unavailable.ListAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.SetEnabledAsync(new(Epoch, null, "Global", "alpha", false), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.SetAllEnabledAsync(new(Epoch, null, "Global", ["alpha"], false), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.CreateAsync(new(Epoch, null, "Global", "new-skill", "A skill"), default)).Status);

        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("stale_epoch", (await fixture.Service.ListAsync(new("another", null), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetEnabledAsync(new(null, null, "Global", "alpha", false), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetAllEnabledAsync(new("another", null, "Global", ["alpha"], false), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.CreateAsync(new("another", null, "Global", "new-skill", "A skill"), default)).Status);
        Assert.IsFalse(File.Exists(fixture.GlobalConfig), "Refused requests must not write.");
        Assert.IsFalse(Directory.Exists(Path.Combine(fixture.GlobalRoot, "skills", "new-skill")));
    }

    [TestMethod]
    public async Task TheSkillsAPromptCanName_AreTheOnesTheRuntimeLists_ForTheProjectAndTheSpaceAsked()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("unavailable", (await fixture.Service.OfferedAsync(new(Epoch, null), default)).Status, "No runtime lists them.");

        var catalog = new SkillCatalog([new ProjectCodeAltaSkillRootProvider(), new UserCodeAltaSkillRootProvider()]);
        var asked = new List<(string? Project, string? Space)>();
        var service = new SkillsService(fixture.Projects, catalog, null, Epoch)
        {
            PromptSkills = async (project, space, cancellation) =>
            {
                asked.Add((project?.Id, space));
                return await catalog.ListAsync(SkillCatalogQuery.ForProject(null, fixture.GlobalRoot, null, project, null, null), cancellation);
            },
        };

        var ofProject = await service.OfferedAsync(new(Epoch, fixture.Project.Id, "work"), default);
        Assert.AreEqual("ok", ofProject.Status);
        CollectionAssert.AreEquivalent(new[] { "alpha:Alpha workflow", "beta:Beta workflow" }, ofProject.Skills.Select(static skill => $"{skill.Name}:{skill.Description}").ToArray());
        Assert.IsTrue(ofProject.Skills.All(static skill => skill.Title.Length > 0 && Enum.TryParse<SkillSourceKind>(skill.Source, out _)));
        CollectionAssert.AreEqual(new[] { "alpha" }, (await service.OfferedAsync(new(Epoch, null), default)).Skills.Select(static skill => skill.Name).ToArray());
        CollectionAssert.AreEqual(new (string?, string?)[] { (fixture.Project.Id, "work"), (null, null) }, asked);

        Assert.AreEqual("stale_epoch", (await service.OfferedAsync(new("another", null), default)).Status);
        Assert.AreNotEqual("ok", (await service.OfferedAsync(new(Epoch, "no-such-project"), default)).Status);
        Assert.HasCount(2, asked, "A refused request lists nothing.");

        // Another name of a skill, as the command of a type of artifact is one, is offered with the skills and says what it is.
        var named = new SkillsService(fixture.Projects, catalog, null, Epoch)
        {
            PromptSkills = service.PromptSkills,
            // (Given the skills that were just listed. One that is spelled as a skill of that list, or twice, is offered once: the skill.)
            PromptSkillAliases = static (_, listed, _) => [new("page", "alpha", "Page", "A page of the project."), new("PAGE", "alpha", "Again", "Twice."), new(listed[0].Name.ToUpperInvariant(), "alpha", "As a skill", "Its name.")],
        };
        var withName = (await named.OfferedAsync(new(Epoch, null), default)).Skills;
        CollectionAssert.AreEqual(new[] { "alpha", "page" }, withName.Select(static skill => skill.Name).ToArray());
        Assert.AreEqual(("Page", "A page of the project.", SkillsService.AliasSource), (withName[1].Title, withName[1].Description, withName[1].Source));
        Assert.HasCount(3, asked, "The skills are listed once for both.");
    }

    [TestMethod]
    public async Task TheMentionsOfAPrompt_AreItsSlashNamesOutsideCode_WithTheirPlaces()
    {
        // No host is needed: the prompt editor asks before a session exists.
        var service = new SkillsService();
        const string text = "/tdd the parser, see `/usr/bin` then\n```\n/research\n```\n(/Code-Review)";
        var found = (await service.MentionsAsync(new(text), default)).Mentions;
        CollectionAssert.AreEqual(new[] { "/tdd:tdd", "/Code-Review:Code-Review" }, found.Select(mention => $"{text[mention.Start..mention.End]}:{mention.Name}").ToArray());

        Assert.IsEmpty((await service.MentionsAsync(new(null), default)).Mentions);
        Assert.IsEmpty((await service.MentionsAsync(new(""), default)).Mentions);
        Assert.IsEmpty((await service.MentionsAsync(new("/tdd " + new string('a', 32768)), default)).Mentions, "A text longer than a prompt is not read.");
        Assert.HasCount(256, (await service.MentionsAsync(new(string.Concat(Enumerable.Repeat("/tdd ", 300))), default)).Mentions);
    }

    [TestMethod]
    public async Task ASlashCanBeginASkill_InPlainTextOnly()
    {
        var service = new SkillsService();
        Assert.IsTrue((await service.CanBeginAsync(new("ask /", 4), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new("```\ncd /", 7), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new("run `cd /", 8), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new("not \\/", 5), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new(null, 0), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new("ask /", 40), default)).Allowed);
        Assert.IsFalse((await service.CanBeginAsync(new(new string(' ', 32768) + "/", 32768), default)).Allowed);
    }

    [TestMethod]
    public async Task TheSkillsOfMcpServers_AreListedReadOnly_WithTheirSwitchTheirApprovalAndTheirContent()
    {
        using var fixture = await Fixture.CreateAsync();
        var child = await fixture.AddSubProjectAsync();
        var home = Path.GetDirectoryName(fixture.GlobalRoot)!;
        var settings = Directory.CreateDirectory(Path.Combine(child.ProjectPath, ".alta")).FullName;
        File.WriteAllText(Path.Combine(fixture.ProjectPath, ".alta", "mcp.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["tiny"] = new { command = "dotnet", args = new[] { Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll") }, env = new Dictionary<string, string> { ["MCP_TEST_SKILLS"] = "1" } },
            },
        }));
        // The sub-project sees both skills the repository defines and those from the library it configured.
        Fixture.WriteSkill(Path.Combine(fixture.ProjectPath, ".alta", "skills"), "document-conversion", "Repository conversion");
        var library = Path.Combine(home, "library");
        Fixture.WriteSkill(library, "refunds", "Local refunds");
        Assert.AreEqual(ProjectSpacesStatus.Updated, await fixture.Projects.UpdateSkillFoldersAsync(fixture.Project.Id, _ => [library]));
        await using var plugin = new CodeAlta.Plugin.Mcp.McpPlugin(createPresentation: null, home, new CodeAlta.Plugin.Mcp.McpPluginOptions { LoadsSkills = true });
        plugin.ConfigCache.InheritedProjectDirectories = fixture.Projects.GetInheritedRootsOfFolder;
        var service = new SkillsService(fixture.Projects, new SkillCatalog([new UserCodeAltaSkillRootProvider(), new ProjectCodeAltaSkillRootProvider()]), home, Epoch)
        {
            Mcp = () => plugin,
            McpHome = home,
        };
        const string pdf = "skill://pdf-processing/SKILL.md";

        // A server CodeAlta never listed has no skill to show.
        Assert.AreEqual(0, (await service.ListMcpAsync(new(Epoch, child.Id), default)).Servers.Count);
        await using (var runtime = new CodeAlta.Plugin.Mcp.McpRuntimeService(home, plugin.ConfigCache, advertiseApps: false, loadsSkills: true))
        {
            await runtime.ListToolsForServersAsync(new CodeAlta.Plugin.Mcp.McpRuntimeRequest { ProjectDirectory = child.ProjectPath }, ["tiny"], default);
        }

        var listed = await service.ListMcpAsync(new(Epoch, child.Id), default);
        var server = listed.Servers.Single();
        var skills = server.Skills.ToDictionary(static skill => skill.Uri);

        Assert.AreEqual("ok", listed.Status);
        Assert.AreEqual("tiny", server.Server);
        Assert.AreEqual(6, server.Skills.Count);
        StringAssert.Contains(server.Problems.Single(), "skill://broken/mismatch/SKILL.md");
        Assert.IsTrue(skills["skill://tools/document-conversion/SKILL.md"].NamedLikeLocal, "The skill of the repository has this name.");
        Assert.IsTrue(skills["skill://acme/billing/refunds/SKILL.md"].NamedLikeLocal, "The skill of the inherited library has this name.");
        Assert.IsTrue(skills[pdf] is { NamedLikeLocal: false, Enabled: true, InheritedServer: true, Approval: "not_approved", Dynamic: false, FileCount: 3, TotalBytes: 215 });
        CollectionAssert.AreEqual(new[] { "SKILL.md", "templates/invoice.md", "templates/purchase-order.md" }, skills[pdf].Files.Select(static file => file.Path).ToArray());
        Assert.AreEqual(new SkillsMcpField("allowed-tools", "Bash(curl:*)", true), skills["skill://acme/billing/refunds/SKILL.md"].Frontmatter.Single(static field => field.Name == "allowed-tools"));
        Assert.IsTrue(skills["skill://reports/daily/SKILL.md"] is { Dynamic: true, Approval: "once_only" });
        Assert.AreEqual("{\"version\":2,\"beta\":true}", skills["skill://reports/daily/SKILL.md"].Frontmatter.Single(static field => field.Name == "metadata").Value);

        // The switch writes the MCP policy of the server.
        var off = await service.SetMcpEnabledAsync(new(Epoch, child.Id, "Global", "tiny", pdf, false), default);
        Assert.AreEqual(("ok", 1), (off.Status, off.Changed));
        StringAssert.Contains(File.ReadAllText(Path.Combine(settings, "config.toml")), "disabled_skills = [\"skill://pdf-processing/SKILL.md\"]");
        Assert.IsFalse((await service.ListMcpAsync(new(Epoch, child.Id), default)).Servers.Single().Skills.Single(static skill => skill.Uri == pdf).Enabled);

        // A parent can subsequently lock the skill by name, even when the child already has a URI override.
        File.AppendAllText(fixture.ProjectConfig, "\n[plugins.mcp.servers.tiny]\ndisabled_skills = [\"pdf-processing\"]\n");
        var skill = (await service.ListMcpAsync(new(Epoch, child.Id), default)).Servers.Single().Skills.Single(static skill => skill.Uri == pdf);
        Assert.AreEqual(Path.GetFileName(fixture.ProjectPath), skill.DisabledByRepository);
        Assert.IsFalse(skill.Enabled);
        var locked = await service.SetMcpEnabledAsync(new(Epoch, child.Id, "Project", "tiny", pdf, true) { Name = "pdf-processing" }, default);
        Assert.AreEqual(("repository_locked", 0), (locked.Status, locked.Changed));

        // Its `SKILL.md`, read and checked for the user, without loading it.
        var content = await service.McpContentAsync(new(Epoch, child.Id, "tiny", pdf), default);
        Assert.AreEqual("ok", content.Status, content.Message);
        Assert.IsTrue(content.Verified);
        StringAssert.Contains(content.Content, "# PDF processing");
        Assert.AreEqual(("ok", 0), ((await service.ForgetMcpApprovalAsync(new(Epoch, child.Id, "tiny", pdf), default)) is var forgot ? (forgot.Status, forgot.Changed) : default));

        // What is refused, and a host without the plugin.
        Assert.AreEqual("invalid", (await service.McpContentAsync(new(Epoch, child.Id, "tiny", "file:///etc/hosts"), default)).Status);
        Assert.AreEqual("invalid", (await service.SetMcpEnabledAsync(new(Epoch, child.Id, "Global", " tiny", pdf, false), default)).Status);
        Assert.AreEqual("stale_epoch", (await service.ListMcpAsync(new("another", null), default)).Status);
        Assert.AreEqual("unavailable", (await new SkillsService().ListMcpAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual(0, (await fixture.Service.ListMcpAsync(new(Epoch, child.Id), default)).Servers.Count);
    }

    [TestMethod]
    public async Task ARepositoryCanDisableAUserSkillForItsSubProject_WithoutWritingTheSubProjectConfig()
    {
        using var fixture = await Fixture.CreateAsync();
        var child = await fixture.AddSubProjectAsync();
        var childConfig = Path.Combine(child.ProjectPath, ".alta", "config.toml");
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        config.SaveProjectDisabledSkillNames(fixture.ProjectPath, ["alpha"]);
        var repositoryConfig = File.ReadAllText(fixture.ProjectConfig);

        var listing = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
        Assert.AreEqual("ok", listing.Status);
        var alpha = listing.Skills.Single(skill => skill.Name == "alpha");
        Assert.IsTrue(alpha is { Enabled: false, EnabledGlobal: true, EnabledProject: false }, "The repository disabled this skill.");
        var detail = await fixture.Service.DetailAsync(new(Epoch, child.Id, null, alpha.Source, alpha.Id), default);
        Assert.AreEqual("ok", detail.Status);
        Assert.IsFalse(detail.ModelVisible);

        var enable = await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "alpha", true), default);
        Assert.AreEqual(0, enable.Changed);
        Assert.IsFalse((await fixture.Service.ListAsync(new(Epoch, child.Id), default)).Skills.Single(skill => skill.Name == "alpha").Enabled);
        Assert.IsFalse(File.Exists(childConfig));
        Assert.AreEqual(repositoryConfig, File.ReadAllText(fixture.ProjectConfig));
    }

    [TestMethod]
    public async Task ASubProjectReportsItsBrokenRepositoryConfigAndCanStillSwitchItsOwnSkill()
    {
        using var fixture = await Fixture.CreateAsync();
        var child = await fixture.AddSubProjectAsync();
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        Assert.AreEqual("ok", (await fixture.Service.CreateAsync(new(Epoch, child.Id, "Project", "child-skill", "A local skill"), default)).Status);
        config.SaveProjectDisabledSkillNames(child.ProjectPath, ["keep"]);
        const string broken = "[skills\nbroken";
        File.WriteAllText(fixture.ProjectConfig, broken);

        var listing = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
        Assert.AreEqual("ok", listing.Status);
        var problem = listing.Problems.Single();
        Assert.AreEqual(("config", "Inherited", fixture.ProjectConfig), (problem.Kind, problem.Scope, problem.Path));
        Assert.IsFalse(string.IsNullOrWhiteSpace(problem.Message));
        Assert.IsTrue(listing.Skills.Single(skill => skill.Name == "child-skill").Enabled);
        foreach (var enabled in new[] { false, true })
        {
            var toggle = await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "child-skill", enabled), default);
            Assert.AreEqual(("ok", 1), (toggle.Status, toggle.Changed));
            CollectionAssert.AreEquivalent(enabled ? new[] { "keep" } : ["keep", "child-skill"],
                config.LoadProjectDisabledSkillNames(child.ProjectPath).ToArray());
        }
        Assert.AreEqual(broken, File.ReadAllText(fixture.ProjectConfig));
    }

    [TestMethod]
    public async Task ASubProjectListsAndOffersRepositorySkillsAndFolders_WithoutEditingTheirFilesOrSettings()
    {
        using var fixture = await Fixture.CreateAsync();
        var child = await fixture.AddSubProjectAsync();
        var library = Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "library");
        Fixture.WriteSkill(library, "borrowed", "A skill from a folder added for the repository");
        Assert.AreEqual(ProjectSpacesStatus.Updated, await fixture.Projects.UpdateSkillFoldersAsync(fixture.Project.Id, _ => [library]));
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        var service = new SkillsService(fixture.Projects, fixture.Catalog, null, Epoch, fixture.Trash)
        {
            PromptSkills = (project, _, token) => fixture.Catalog.ListAsync(
                SkillCatalogQuery.ForProject(config, fixture.GlobalRoot, null, project, null, null) with { ModelVisibleOnly = true }, token),
        };
        fixture.Trash.Available = true;

        var listed = await service.ListAsync(new(Epoch, child.Id), default);
        var offered = await service.OfferedAsync(new(Epoch, child.Id), default);
        Assert.AreEqual(("ok", "ok"), (listed.Status, offered.Status));
        CollectionAssert.AreEquivalent(new[] { "alpha", "beta", "borrowed" }, offered.Skills.Select(skill => skill.Name).ToArray());
        CollectionAssert.AreEquivalent(offered.Skills.Select(skill => skill.Name).ToArray(), listed.Skills.Select(skill => skill.Name).ToArray());
        var folder = listed.Folders.Single();
        Assert.AreEqual(("Inherited", library, 1), (folder.Scope, folder.Path, folder.Skills));
        foreach (var inherited in listed.Skills.Where(skill => skill.Name != "alpha"))
        {
            Assert.AreEqual("Inherited", inherited.Scope);
            Assert.IsNull(inherited.Folder, "The child's editor never gets a writable handle to an inherited skill.");
            var request = new SkillsDetailRequest(Epoch, child.Id, null, inherited.Source, inherited.Id);
            var detail = await service.DetailAsync(request, default);
            Assert.AreEqual(("ok", true, false), (detail.Status, detail.ModelVisible, detail.Linked));
            Assert.IsNull(detail.Folder);
            StringAssert.Contains(detail.Content, $"# {inherited.Name}");
            Assert.AreEqual("read_only", (await service.DeleteAsync(request, default)).Status);
            Assert.IsTrue(File.Exists(detail.SkillFilePath));
        }

        Assert.AreEqual(0, (await service.SetMatchingEnabledAsync(new(Epoch, child.Id, "Project", "beta", false), default)).Changed);
        Assert.IsFalse(File.Exists(Path.Combine(child.ProjectPath, ".alta", "config.toml")));
        Assert.AreEqual("not_found", (await service.RemoveFolderAsync(new(Epoch, child.Id, null, "Project", library), default)).Status);
        Assert.AreEqual(library, (await fixture.Projects.GetByIdAsync(fixture.Project.Id))!.SkillFolders.Single());
        Assert.IsEmpty(fixture.Trash.Moved);

        var localLibrary = Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "own-library");
        Fixture.WriteSkill(localLibrary, "own", "A skill from a folder added for the child");
        Assert.AreEqual("ok", (await service.AddFolderAsync(new(Epoch, child.Id, null, "Project", localLibrary), default)).Status);
        Assert.AreEqual("ok", (await service.CreateAsync(new(Epoch, child.Id, "Project", "beta", "A local override"), default)).Status);
        var local = await service.ListAsync(new(Epoch, child.Id), default);
        Assert.AreEqual(("Project", localLibrary), (local.Folders.Single().Scope, local.Folders.Single().Path));
        Assert.IsFalse(local.Skills.Any(skill => skill.Name == "borrowed"));
        Assert.IsTrue(local.Skills.Single(skill => skill is { Name: "beta", Scope: "Inherited" }).Shadowed);
        var own = local.Skills.Single(skill => skill is { Name: "beta", Scope: "Project" });
        Assert.IsFalse(own.Shadowed);
        Assert.IsNotNull(own.Folder, "The local skill is editable even when it has an inherited namesake.");
    }

    [TestMethod]
    public async Task List_ReturnsUserSkillsAndTheProjectSkillsOfTheNamedProject()
    {
        using var fixture = await Fixture.CreateAsync();
        var global = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", global.Status);
        Assert.AreEqual(0, global.Omitted);
        var alpha = global.Skills.Single();
        Assert.AreEqual("alpha", alpha.Name);
        Assert.AreEqual("Alpha workflow", alpha.Description);
        Assert.AreEqual("UserAlta", alpha.Source);
        Assert.AreEqual("User", alpha.Scope);
        Assert.AreEqual(64, alpha.Id.Length);
        Assert.IsTrue(alpha is { Enabled: true, EnabledGlobal: true, EnabledProject: true, Valid: true, Shadowed: false });

        var scoped = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual(fixture.Project.Id, scoped.ProjectId);
        CollectionAssert.AreEquivalent(new[] { "alpha", "beta" }, scoped.Skills.Select(skill => skill.Name).ToArray());
        var beta = scoped.Skills.Single(skill => skill.Name == "beta");
        Assert.AreEqual("ProjectAlta", beta.Source);
        Assert.AreEqual("Project", beta.Scope);

        // A row opens the folder of its skill in the code editor: the id of that folder and its path come with it.
        Assert.AreEqual(("skill:global:UserAlta:alpha", Path.Combine(fixture.GlobalRoot, "skills", "alpha")), (alpha.Folder, alpha.Path));
        Assert.AreEqual(($"skill:project:{fixture.Project.Id}:ProjectAlta:beta", Path.Combine(fixture.ProjectPath, ".alta", "skills", "beta")), (beta.Folder, beta.Path));
        Assert.AreEqual("skill:global:UserAlta:alpha", scoped.Skills.Single(skill => skill.Name == "alpha").Folder, "A skill of the user is found without the project.");
        Assert.AreEqual(alpha.Id, scoped.Skills.Single(skill => skill.Name == "alpha").Id, "The same file keeps its identity across listings.");
    }

    [TestMethod]
    public async Task SetEnabled_WritesTheNamedConfigurationAndIsReflectedByTheListing()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var disabled = await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "alpha", false), default);
        Assert.AreEqual("ok", disabled.Status, disabled.Message);
        Assert.AreEqual(1, disabled.Changed);
        StringAssert.Contains(File.ReadAllText(fixture.GlobalConfig), "alpha");
        Assert.IsFalse(File.Exists(fixture.ProjectConfig));
        var alpha = (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.Single(skill => skill.Name == "alpha");
        Assert.IsTrue(alpha is { Enabled: false, EnabledGlobal: false, EnabledProject: true });
        Assert.AreEqual(0, (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "alpha", false), default)).Changed);

        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "beta", false), default)).Status);
        StringAssert.Contains(File.ReadAllText(fixture.ProjectConfig), "beta");
        Assert.IsFalse(File.ReadAllText(fixture.GlobalConfig).Contains("beta", StringComparison.Ordinal));
        var beta = (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.Single(skill => skill.Name == "beta");
        Assert.IsTrue(beta is { Enabled: false, EnabledGlobal: true, EnabledProject: false });

        Assert.AreEqual(1, (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "alpha", true), default)).Changed);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single().Enabled);
    }

    [TestMethod]
    public async Task SetAllEnabled_ChangesEveryListedNameInOneScopeOrNoneWhenOneIsInvalid()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var refused = await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Global", ["alpha", "Not A Skill"], false), default);
        Assert.AreEqual("invalid", refused.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(refused.Message));
        Assert.IsFalse(refused.Message!.Contains("Parameter", StringComparison.Ordinal), refused.Message);
        Assert.IsFalse(File.Exists(fixture.GlobalConfig), "No name is changed when one is invalid.");

        var disabled = await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Global", ["alpha", "beta"], false), default);
        Assert.AreEqual("ok", disabled.Status, disabled.Message);
        Assert.AreEqual(2, disabled.Changed);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.All(skill => skill is { Enabled: false, EnabledGlobal: false }));
        var enabled = await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Global", ["alpha", "beta"], true), default);
        Assert.AreEqual(2, enabled.Changed);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.All(skill => skill.Enabled));

        Assert.AreEqual("invalid", (await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Global", [], false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Global", null, false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetAllEnabledAsync(new(Epoch, project, "Both", ["alpha"], false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Project", "alpha", false), default)).Status, "The project scope requires a project.");
        Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", null, false), default)).Status);
    }

    [TestMethod]
    public async Task AGlobalBulkSwitchIncludesUserSkillsTheRepositoryDisabled()
    {
        using var fixture = await Fixture.CreateAsync();
        var child = await fixture.AddSubProjectAsync();
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        config.SaveProjectDisabledSkillNames(fixture.ProjectPath, ["alpha"]);
        var repositoryConfig = File.ReadAllText(fixture.ProjectConfig);
        foreach (var enabled in new[] { false, true })
        {
            var changed = await fixture.Service.SetMatchingEnabledAsync(new(Epoch, child.Id, "Global", "alpha", enabled), default);
            Assert.AreEqual(("ok", 1), (changed.Status, changed.Changed));
            Assert.AreEqual(!enabled, config.LoadGlobalDisabledSkillNames().Contains("alpha"));
            var alpha = (await fixture.Service.ListAsync(new(Epoch, child.Id), default)).Skills.Single(skill => skill.Name == "alpha");
            Assert.AreEqual((false, enabled), (alpha.Enabled, alpha.EnabledGlobal), "The project continues to inherit the repository's off.");
        }
        Assert.AreEqual(repositoryConfig, File.ReadAllText(fixture.ProjectConfig));
        Assert.IsFalse(File.Exists(Path.Combine(child.ProjectPath, ".alta", "config.toml")));
    }

    [TestMethod]
    public async Task ManySkills_AreListedBeyondFiveHundred_AndTheSwitchesOfAFilterChangeEveryMatch()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var skills = Path.Combine(fixture.GlobalRoot, "skills");
        for (var index = 0; index < 700; index++)
        {
            var name = $"bulk-{index:0000}";
            var directory = Directory.CreateDirectory(Path.Combine(skills, name)).FullName;
            File.WriteAllText(Path.Combine(directory, "SKILL.md"), $"---\nname: {name}\ndescription: Bulk workflow {index:0000}\n---\n\n# {name}\n");
        }

        // A name that a configuration cannot hold is listed, and left out of the switches, as the page leaves out its switch.
        var invalid = Directory.CreateDirectory(Path.Combine(skills, "Bulk_Odd")).FullName;
        File.WriteAllText(Path.Combine(invalid, "SKILL.md"), "---\nname: Bulk_Odd\ndescription: Bulk workflow odd\n---\n");

        var listed = await fixture.Service.ListAsync(new(Epoch, project), default);
        Assert.AreEqual("ok", listed.Status);
        Assert.AreEqual(703, listed.Skills.Count, "alpha, beta, the 700 and the odd one");
        Assert.AreEqual(0, listed.Omitted);

        // The text of the filter, in any case: bulk-0100 to bulk-0199.
        var some = await fixture.Service.SetMatchingEnabledAsync(new(Epoch, project, "Global", "WORKFLOW 01", false), default);
        Assert.AreEqual(("ok", 100), (some.Status, some.Changed), some.Message);
        var after = (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills;
        CollectionAssert.AreEquivalent(Enumerable.Range(100, 100).Select(static index => $"bulk-{index:0000}").ToArray(),
            after.Where(static skill => !skill.Enabled).Select(static skill => skill.Name).ToArray());

        // No filter: every skill with a usable name, in the project scope this time.
        var all = await fixture.Service.SetMatchingEnabledAsync(new(Epoch, project, "Project", null, false), default);
        Assert.AreEqual(("ok", 702), (all.Status, all.Changed), all.Message);
        Assert.IsTrue(File.Exists(fixture.ProjectConfig));
        Assert.AreEqual(1, (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.Count(static skill => skill.Enabled), "only the odd name stays on");
    }

    [TestMethod]
    public async Task TheSwitchesOfAFilter_RefuseWhatTheOthersRefuse_AndWriteNothingWhenNothingMatches()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("unavailable", (await new SkillsService().SetMatchingEnabledAsync(new(Epoch, null, "Global", null, false), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetMatchingEnabledAsync(new("another", null, "Global", null, false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetMatchingEnabledAsync(new(Epoch, null, "Both", null, false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetMatchingEnabledAsync(new(Epoch, null, "Project", null, false), default)).Status, "The project scope requires a project.");
        Assert.AreEqual("invalid", (await fixture.Service.SetMatchingEnabledAsync(new(Epoch, null, "Global", new string('a', 129), false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetMatchingEnabledAsync(new(Epoch, null, "Both", "no such skill", false), default)).Status, "the scope is checked before the match");
        var none = await fixture.Service.SetMatchingEnabledAsync(new(Epoch, null, "Global", "no such skill", false), default);
        Assert.AreEqual(("ok", 0), (none.Status, none.Changed));
        Assert.IsFalse(File.Exists(fixture.GlobalConfig), "Nothing matched: no configuration is written.");
    }

    [TestMethod]
    public async Task EnablementStillRequiresUsableNames_AndRejectsAnEntireInvalidBatch()
    {
        using var fixture = await Fixture.CreateAsync();
        foreach (var name in new[] { "", " ", "-skill", "skill-", "two--dashes", "bad_name", "../skill", new string('a', 65) })
        {
            Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", name, false), default)).Status, name);
            Assert.AreEqual("invalid", (await fixture.Service.SetAllEnabledAsync(new(Epoch, null, "Global", ["alpha", name], false), default)).Status, name);
        }
        Assert.IsFalse(File.Exists(fixture.GlobalConfig), "The per-file id contract does not relax the separate name-based configuration contract.");
    }

    [TestMethod]
    public async Task Create_ScaffoldsASkillInTheNamedScopeAndRefusesAnExistingOrInvalidOne()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var created = await fixture.Service.CreateAsync(new(Epoch, null, "Global", "release-notes", "Writes release notes"), default);
        Assert.AreEqual("ok", created.Status, created.Message);
        Assert.AreEqual("release-notes", created.Name);
        StringAssert.Contains(File.ReadAllText(Path.Combine(fixture.GlobalRoot, "skills", "release-notes", "SKILL.md")), "Writes release notes");
        var listed = (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single(skill => skill.Name == "release-notes");
        Assert.AreEqual("UserAlta", listed.Source);
        Assert.AreEqual("Writes release notes", listed.Description);

        var conflict = await fixture.Service.CreateAsync(new(Epoch, null, "Global", "release-notes", "Again"), default);
        Assert.AreEqual("conflict", conflict.Status);
        Assert.IsNull(conflict.Message, "A conflict must not name the folder.");

        Assert.AreEqual("ok", (await fixture.Service.CreateAsync(new(Epoch, project, "Project", "local-skill", "Project only"), default)).Status);
        Assert.IsTrue(File.Exists(Path.Combine(fixture.ProjectPath, ".alta", "skills", "local-skill", "SKILL.md")));
        Assert.AreEqual("ProjectAlta", (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.Single(skill => skill.Name == "local-skill").Source);

        foreach (var request in new SkillsCreateRequest[]
        {
            new(Epoch, null, "Global", "Bad Name", "Description"), new(Epoch, null, "Global", "../escape", "Description"),
            new(Epoch, null, "Global", "valid-name", " "), new(Epoch, null, "Global", null, "Description"),
            new(Epoch, null, "Global", "valid-name", null), new(Epoch, null, "Project", "valid-name", "Description"),
            new(Epoch, null, "Builtin", "valid-name", "Description"),
        })
        {
            var refused = await fixture.Service.CreateAsync(request, default);
            Assert.AreEqual("invalid", refused.Status, request.ToString());
            Assert.IsFalse(string.IsNullOrWhiteSpace(refused.Message));
            Assert.IsTrue(refused.Message!.Length <= 512);
        }

        Assert.IsFalse(Directory.Exists(Path.Combine(fixture.GlobalRoot, "skills", "valid-name")));
    }

    [TestMethod]
    public async Task AConfigurationFileThatDoesNotParse_HidesNoSkill_AndIsNamedWithTheListing()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "beta", false), default)).Status);
        Assert.IsEmpty((await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Problems);

        // The file of the user does not parse: the skills are listed as if it disabled none, and the file is named.
        File.WriteAllText(fixture.GlobalConfig, "[skills\nbroken");
        var listed = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEquivalent(new[] { "alpha", "beta" }, listed.Skills.Select(static skill => skill.Name).ToArray());
        var problem = listed.Problems.Single();
        Assert.AreEqual(("config", fixture.GlobalConfig, "Global"), (problem.Kind, problem.Path, problem.Scope));
        Assert.IsFalse(string.IsNullOrWhiteSpace(problem.Message), "What the parser said goes with the file.");
        Assert.IsFalse(problem.Message!.Any(char.IsControl));
        // What the file of the project says is still applied.
        Assert.IsFalse(listed.Skills.Single(static skill => skill.Name == "beta").Enabled);
        Assert.IsTrue(listed.Skills.Single(static skill => skill.Name == "alpha").Enabled);

        // The details of a skill are read, and its folder is found for the code editor.
        var detail = await fixture.Service.DetailAsync(new(Epoch, fixture.Project.Id, "alpha", "UserAlta"), default);
        Assert.AreEqual(("ok", "skill:global:UserAlta:alpha"), (detail.Status, detail.Folder));

        // The file of the project does not parse either: both are named, the one of the user first.
        File.WriteAllText(fixture.ProjectConfig, "[skills\nbroken");
        listed = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEqual(new[] { ("Global", fixture.GlobalConfig), ("Project", fixture.ProjectConfig) }, listed.Problems.Select(static item => (item.Scope!, item.Path!)).ToArray());
        Assert.IsTrue(listed.Skills.All(static skill => skill.Enabled), "A file that cannot be read disables nothing in the listing.");
        // Without the project, its file is not read.
        Assert.AreEqual("Global", (await fixture.Service.ListAsync(new(Epoch, null), default)).Problems.Single().Scope);

        // A skill is still removed, and nothing was written to the files that do not parse.
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, fixture.Project.Id, "beta", "ProjectAlta"), default)).Status);
        Assert.AreEqual("[skills\nbroken", File.ReadAllText(fixture.GlobalConfig));
        Assert.AreEqual("[skills\nbroken", File.ReadAllText(fixture.ProjectConfig));

        // Once the files are gone, nothing is named.
        File.Delete(fixture.GlobalConfig);
        File.Delete(fixture.ProjectConfig);
        Assert.IsEmpty((await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Problems);
    }

    [TestMethod]
    public async Task ProjectScope_IsResolvedThroughTheCatalog_AndUnreadableConfigurationIsLeftUntouched()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("unknown_project", (await fixture.Service.ListAsync(new(Epoch, Guid.NewGuid().ToString("D")), default)).Status);
        Assert.AreEqual("unknown_project", (await fixture.Service.SetEnabledAsync(new(Epoch, fixture.ProjectPath, "Project", "beta", false), default)).Status, "A path is not a project id.");
        Assert.AreEqual("unknown_project", (await fixture.Service.CreateAsync(new(Epoch, "missing", "Project", "valid-name", "Description"), default)).Status);

        // A configuration that does not parse is not written over: a change of enablement is refused.
        File.WriteAllText(fixture.GlobalConfig, "[skills\nbroken");
        var refused = await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "alpha", false), default);
        Assert.AreEqual("config_invalid", refused.Status);
        Assert.IsNull(refused.Message);
        Assert.AreEqual("[skills\nbroken", File.ReadAllText(fixture.GlobalConfig));
        File.Delete(fixture.GlobalConfig);

        fixture.Project.Archived = true;
        await fixture.Projects.SaveAsync(fixture.Project);
        Assert.AreEqual("archived_project", (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.SetEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "beta", false), default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.CreateAsync(new(Epoch, fixture.Project.Id, "Project", "valid-name", "Description"), default)).Status);
        Assert.IsFalse(File.Exists(fixture.ProjectConfig));
        Assert.IsFalse(Directory.Exists(Path.Combine(fixture.ProjectPath, ".alta", "skills", "valid-name")));
    }

    [TestMethod]
    public async Task Detail_DescribesTheNamedSkillWithItsFileTextAndRelatedFiles()
    {
        using var fixture = await Fixture.CreateAsync();
        var root = Path.Combine(fixture.GlobalRoot, "skills", "alpha");
        Directory.CreateDirectory(Path.Combine(root, "scripts"));
        File.WriteAllText(Path.Combine(root, "scripts", "run.ps1"), "Write-Output 1");

        var detail = await fixture.Service.DetailAsync(new(Epoch, null, "alpha", "UserAlta"), default);
        Assert.AreEqual("ok", detail.Status);
        Assert.IsFalse(detail.Linked);
        Assert.AreEqual("alpha", detail.Name);
        Assert.AreEqual(Path.Combine(root, "SKILL.md"), detail.SkillFilePath);
        Assert.AreEqual(root, detail.SkillRootPath);
        Assert.IsNull(detail.ShadowedBy);
        StringAssert.Contains(detail.Content, "# alpha");
        Assert.IsFalse(detail.ContentTruncated);
        CollectionAssert.AreEqual(new[] { "scripts/run.ps1" }, detail.RelatedFiles.Select(static file => file.Path).ToArray());
        Assert.AreEqual(0, detail.Diagnostics.Count);

        // A long file is cut, never refused, and says so.
        File.WriteAllText(Path.Combine(root, "SKILL.md"), string.Join('\n', "---", "name: alpha", "description: Alpha workflow", "---", "",
            new string('x', SkillsService.MaximumContentLength + 10)));
        var cut = await fixture.Service.DetailAsync(new(Epoch, null, "alpha", "UserAlta"), default);
        Assert.AreEqual(SkillsService.MaximumContentLength, cut.Content!.Length);
        Assert.IsTrue(cut.ContentTruncated);

        // The project's skill is only known with its project; a name with another source is not found.
        Assert.AreEqual("not_found", (await fixture.Service.DetailAsync(new(Epoch, null, "beta", "ProjectAlta"), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.DetailAsync(new(Epoch, fixture.Project.Id, "beta", "ProjectAlta"), default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.DetailAsync(new(Epoch, null, "alpha", "Builtin"), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.DetailAsync(new(Epoch, null, "", "UserAlta"), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.DetailAsync(new("another", null, "alpha", "UserAlta"), default)).Status);
        Assert.AreEqual("unavailable", (await new SkillsService().DetailAsync(new(Epoch, null, "alpha", "UserAlta"), default)).Status);
    }

    [TestMethod]
    public void TheFolderOfASkill_IsNamedByAnId_ThatSaysWhereTheSkillComesFrom()
    {
        Assert.AreEqual("skill:global:UserAlta:alpha", new SkillFolder(null, SkillSourceKind.UserAlta, "alpha").Id);
        Assert.AreEqual("skill:project:p1:ProjectCommon:beta", new SkillFolder("p1", SkillSourceKind.ProjectCommon, "beta").Id);
        Assert.IsTrue(SkillFolder.TryParse("skill:global:UserAlta:alpha", out var user));
        Assert.AreEqual(new SkillFolder(null, SkillSourceKind.UserAlta, "alpha"), user);
        Assert.IsTrue(SkillFolder.TryParse("skill:project:p1:ProjectCommon:beta", out var local));
        Assert.AreEqual(new SkillFolder("p1", SkillSourceKind.ProjectCommon, "beta"), local);
        // The name is the last part of an id: it keeps its colons.
        Assert.IsTrue(SkillFolder.TryParse("skill:global:Plugin:pack:tool", out var named));
        Assert.AreEqual(new SkillFolder(null, SkillSourceKind.Plugin, "pack:tool"), named);

        // The skills of the user and of a project are written to; every other one is only read.
        foreach (var source in Enum.GetValues<SkillSourceKind>())
        {
            // The folders of the user and of a project, those of the layouts of Claude Code and GitHub Copilot and those the user added included.
            var written = source is SkillSourceKind.ProjectAlta or SkillSourceKind.ProjectCommon or SkillSourceKind.UserAlta or SkillSourceKind.UserCommon
                or SkillSourceKind.ProjectClaude or SkillSourceKind.UserClaude or SkillSourceKind.ProjectCopilot or SkillSourceKind.UserCopilot
                or SkillSourceKind.UserFolder or SkillSourceKind.SpaceFolder or SkillSourceKind.ProjectFolder;
            Assert.AreEqual(!written, new SkillFolder(null, source, "a").ReadOnly, source.ToString());
        }

        // The id of a project, the id of a plugin folder, a source that is none, and a name that is none are not such ids.
        foreach (var other in new[] { null, "", "p1", "skill:", "skill:global:", "skill:global:UserAlta", "skill:global:UserAlta:", "skill:global:useralta:a",
            "skill:global:3:a", "skill:global:Nowhere:a", "skill:global::a", "skill:project:UserAlta:a", "skill:project::UserAlta:a", "skill:other:UserAlta:a",
            "plugin:global:notes", "skill:global:UserAlta:a\nb", "skill:global:UserAlta:" + new string('x', 129) })
        {
            Assert.IsFalse(SkillFolder.TryParse(other, out _), other);
        }
    }

    [TestMethod]
    public async Task Detail_NamesTheFolderOfTheSkill_AndCreate_TheFolderItMade()
    {
        using var fixture = await Fixture.CreateAsync(builtin: true);
        var project = fixture.Project.Id;
        // A skill of the user has one id, asked with a project or without; a skill of a project is found with its project.
        Assert.AreEqual("skill:global:UserAlta:alpha", (await fixture.Service.DetailAsync(new(Epoch, null, "alpha", "UserAlta"), default)).Folder);
        Assert.AreEqual("skill:global:UserAlta:alpha", (await fixture.Service.DetailAsync(new(Epoch, project, "alpha", "UserAlta"), default)).Folder);
        Assert.AreEqual($"skill:project:{project}:ProjectAlta:beta", (await fixture.Service.DetailAsync(new(Epoch, project, "beta", "ProjectAlta"), default)).Folder);
        var builtin = await fixture.Service.DetailAsync(new(Epoch, project, "gamma", "Builtin"), default);
        Assert.AreEqual(("skill:global:Builtin:gamma", Path.Combine(fixture.BuiltinRoot, "gamma")), (builtin.Folder, builtin.SkillRootPath));
        Assert.IsNull((await fixture.Service.DetailAsync(new(Epoch, null, "missing", "UserAlta"), default)).Folder);

        var created = await fixture.Service.CreateAsync(new(Epoch, null, "Global", "release-notes", "Writes release notes"), default);
        Assert.AreEqual(("skill:global:UserAlta:release-notes", Path.Combine(fixture.GlobalRoot, "skills", "release-notes")), (created.Folder, created.Path));
        var local = await fixture.Service.CreateAsync(new(Epoch, project, "Project", "local-skill", "Project only"), default);
        Assert.AreEqual(($"skill:project:{project}:ProjectAlta:local-skill", Path.Combine(fixture.ProjectPath, ".alta", "skills", "local-skill")), (local.Folder, local.Path));
        var again = await fixture.Service.CreateAsync(new(Epoch, null, "Global", "release-notes", "Again"), default);
        Assert.AreEqual(("conflict", (string?)null, (string?)null), (again.Status, again.Folder, again.Path));
        // The folder that was named is the one the detail of the new skill names.
        Assert.AreEqual(created.Folder, (await fixture.Service.DetailAsync(new(Epoch, null, "release-notes", "UserAlta"), default)).Folder);
    }

    [TestMethod]
    public async Task TheCodeEditor_WorksInTheFolderOfASkill_AndOnlyReadsOneThatIsNotOfTheUserOrOfAProject()
    {
        using var fixture = await Fixture.CreateAsync(builtin: true);
        var files = new ProjectFilesService(fixture.Projects, Epoch, skills: fixture.Service.Folders);
        const string User = "skill:global:UserAlta:alpha";
        var root = Path.Combine(fixture.GlobalRoot, "skills", "alpha");
        Directory.CreateDirectory(Path.Combine(root, "scripts"));
        File.WriteAllText(Path.Combine(root, "scripts", "run.ps1"), "Write-Output 1\n");

        var listed = await files.ListAsync(new(Epoch, User, [new("", null)], false), default);
        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEquivalent(new[] { "scripts", "SKILL.md" }, listed.Folders.Single().Entries.Select(static entry => entry.Name).ToArray());
        var read = await files.ReadAsync(new(Epoch, User, "SKILL.md"), default);
        Assert.AreEqual("ok", read.Status);
        Assert.IsFalse(read.ReadOnly);
        StringAssert.Contains(read.Content, "# alpha");
        Assert.AreEqual("ok", (await files.WriteAsync(new(Epoch, User, "SKILL.md", read.Content + "\nMore.\n", read.Revision, false), default)).Status);
        StringAssert.Contains(File.ReadAllText(Path.Combine(root, "SKILL.md")), "More.");
        Assert.AreEqual("ok", (await files.CreateAsync(new(Epoch, User, "references/notes.md", false), default)).Status);
        Assert.AreEqual("ok", (await files.RenameAsync(new(Epoch, User, "references/notes.md", "references/guide.md"), default)).Status);
        Assert.IsTrue(File.Exists(Path.Combine(root, "references", "guide.md")));
        Assert.AreEqual("ok", (await files.DeleteAsync(new(Epoch, User, "references/guide.md", true), default)).Status);
        Assert.IsFalse((await files.StatAsync(new(Epoch, User, ["SKILL.md"]), default)).Files.Single().ReadOnly);

        // The skill of a project is found with its project, and is written to as well.
        var local = $"skill:project:{fixture.Project.Id}:ProjectAlta:beta";
        var beta = await files.ReadAsync(new(Epoch, local, "SKILL.md"), default);
        Assert.AreEqual(("ok", false), (beta.Status, beta.ReadOnly));
        Assert.AreEqual("ok", (await files.CreateAsync(new(Epoch, local, "notes.md", false), default)).Status);
        Assert.IsTrue(File.Exists(Path.Combine(fixture.ProjectPath, ".alta", "skills", "beta", "notes.md")));

        // The folder is the limit, and an id names a skill that is found: no other folder is reached through one.
        Assert.AreEqual("outside_root", (await files.ReadAsync(new(Epoch, User, "../../config.toml"), default)).Status);
        Assert.AreEqual("project_unavailable", (await files.ReadAsync(new(Epoch, "skill:global:UserAlta:gone", "SKILL.md"), default)).Status);
        Assert.AreEqual("project_unavailable", (await files.ReadAsync(new(Epoch, "skill:global:UserCommon:alpha", "SKILL.md"), default)).Status);
        Assert.AreEqual("project_unavailable", (await files.ReadAsync(new(Epoch, "skill:global:ProjectAlta:beta", "SKILL.md"), default)).Status);
        Assert.AreEqual("unknown_project", (await files.ReadAsync(new(Epoch, "skill:project:no-such-project:ProjectAlta:beta", "SKILL.md"), default)).Status);
        // A name is compared with the names of the skills, never made into a path.
        Assert.AreEqual("project_unavailable", (await files.ReadAsync(new(Epoch, "skill:global:UserAlta:../alpha", "SKILL.md"), default)).Status);
        Assert.AreEqual("unknown_project", (await new ProjectFilesService(fixture.Projects, Epoch).ReadAsync(new(Epoch, User, "SKILL.md"), default)).Status,
            "A host that names no skill opens none.");

        // A built-in skill is read, and nothing of it is changed.
        const string Builtin = "skill:global:Builtin:gamma";
        var folder = Path.Combine(fixture.BuiltinRoot, "gamma");
        var before = File.ReadAllText(Path.Combine(folder, "SKILL.md"));
        var shown = await files.ReadAsync(new(Epoch, Builtin, "SKILL.md"), default);
        Assert.AreEqual(("ok", true, before), (shown.Status, shown.ReadOnly, shown.Content));
        Assert.IsTrue((await files.StatAsync(new(Epoch, Builtin, ["SKILL.md"]), default)).Files.Single().ReadOnly);
        var refused = await files.WriteAsync(new(Epoch, Builtin, "SKILL.md", "changed", shown.Revision, false), default);
        Assert.AreEqual(("read_only", shown.Revision), (refused.Status, refused.Revision));
        Assert.AreEqual("read_only", (await files.WriteAsync(new(Epoch, Builtin, "SKILL.md", "changed", null, true), default)).Status);
        Assert.AreEqual("read_only", (await files.CreateAsync(new(Epoch, Builtin, "new.md", false), default)).Status);
        Assert.AreEqual("read_only", (await files.CreateAsync(new(Epoch, Builtin, "scripts", true), default)).Status);
        Assert.AreEqual("read_only", (await files.RenameAsync(new(Epoch, Builtin, "SKILL.md", "OTHER.md"), default)).Status);
        Assert.AreEqual("read_only", (await files.DeleteAsync(new(Epoch, Builtin, "SKILL.md", true), default)).Status);
        Assert.AreEqual("read_only", (await files.DeleteAsync(new(Epoch, Builtin, "SKILL.md", false), default)).Status);
        Assert.AreEqual(before, File.ReadAllText(Path.Combine(folder, "SKILL.md")));
        CollectionAssert.AreEqual(new[] { "SKILL.md" }, Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task TheFolderOfASkill_IsFoundAgain_OnceItsFileIsGone()
    {
        using var fixture = await Fixture.CreateAsync();
        var folders = fixture.Service.Folders!;
        var alpha = new SkillFolder(null, SkillSourceKind.UserAlta, "alpha");
        var root = Path.Combine(fixture.GlobalRoot, "skills", "alpha");
        Assert.AreEqual(("ok", root), await folders.ResolveAsync(alpha, default));
        // The folder that was found is the answer while its skill file is there, and no longer once it is gone.
        Assert.AreEqual(("ok", root), await folders.ResolveAsync(alpha, default));
        Directory.Delete(root, recursive: true);
        Assert.AreEqual(("project_unavailable", (string?)null), await folders.ResolveAsync(alpha, default));

        // A skill of a project is not answered for a project that is not known, even after it was found.
        var beta = new SkillFolder(fixture.Project.Id, SkillSourceKind.ProjectAlta, "beta");
        Assert.AreEqual(("ok", Path.Combine(fixture.ProjectPath, ".alta", "skills", "beta")), await folders.ResolveAsync(beta, default));
        Assert.AreEqual(("unknown_project", (string?)null), await folders.ResolveAsync(beta with { ProjectId = "no-such-project" }, default));
    }

    [TestMethod]
    public async Task Delete_MovesTheFolderOfASkillOfTheUserOrOfAProjectToTheTrash_AndNothingElse()
    {
        using var fixture = await Fixture.CreateAsync(builtin: true);
        var project = fixture.Project.Id;
        var alpha = Path.Combine(fixture.GlobalRoot, "skills", "alpha");
        var beta = Path.Combine(fixture.ProjectPath, ".alta", "skills", "beta");
        File.WriteAllText(Path.Combine(alpha, "notes.md"), "kept with the skill");

        // What is refused moves nothing: another epoch, a skill that ships with CodeAlta, a source that is none, a skill that is not there.
        Assert.AreEqual("unavailable", (await new SkillsService().DeleteAsync(new(Epoch, null, "alpha", "UserAlta"), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.DeleteAsync(new("another", null, "alpha", "UserAlta"), default)).Status);
        foreach (var source in new[] { "Builtin", "Plugin", "UserClaude", "ProjectClaude", "UserCopilot", "ProjectCopilot" })
            Assert.AreEqual("read_only", (await fixture.Service.DeleteAsync(new(Epoch, project, "gamma", source), default)).Status, source);
        foreach (var source in new[] { "Elsewhere", "0", "useralta", "" })
            Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(new(Epoch, project, "alpha", source), default)).Status, source);
        Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(new(Epoch, project, null, "UserAlta"), default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(new(Epoch, project, "missing", "UserAlta"), default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(new(Epoch, project, "../alpha", "UserAlta"), default)).Status, "A name is compared with the names of the skills, never made into a path.");
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(new(Epoch, null, "beta", "ProjectAlta"), default)).Status, "A skill of a project is not found without that project.");
        Assert.AreEqual("unknown_project", (await fixture.Service.DeleteAsync(new(Epoch, "no-such-project", "alpha", "UserAlta"), default)).Status);
        fixture.Trash.Available = false;
        Assert.AreEqual("trash_unavailable", (await fixture.Service.DeleteAsync(new(Epoch, project, "alpha", "UserAlta"), default)).Status);
        fixture.Trash.Available = true;
        fixture.Trash.Fails = true;
        Assert.AreEqual("trash_failed", (await fixture.Service.DeleteAsync(new(Epoch, project, "alpha", "UserAlta"), default)).Status);
        fixture.Trash.Fails = false;
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(alpha) && Directory.Exists(beta) && Directory.Exists(Path.Combine(fixture.BuiltinRoot, "gamma")));

        // The folder of the skill goes to the trash with everything in it, and the skill is no longer listed.
        var removed = await fixture.Service.DeleteAsync(new(Epoch, project, "alpha", "UserAlta"), default);
        Assert.AreEqual(("ok", 1), (removed.Status, removed.Changed));
        CollectionAssert.AreEqual(new[] { alpha }, fixture.Trash.Moved);
        Assert.IsFalse(Directory.Exists(alpha));
        Assert.AreEqual("kept with the skill", File.ReadAllText(Path.Combine(fixture.Trash.Kept!, "notes.md")), "Nothing is removed for good.");
        Assert.IsTrue(Directory.Exists(Path.Combine(fixture.GlobalRoot, "skills")), "The folder of the skills stays.");
        CollectionAssert.AreEquivalent(new[] { "beta", "gamma" }, (await fixture.Service.ListAsync(new(Epoch, project), default)).Skills.Select(skill => skill.Name).ToArray());
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(new(Epoch, project, "alpha", "UserAlta"), default)).Status);

        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, project, "beta", "ProjectAlta"), default)).Status);
        Assert.IsFalse(Directory.Exists(beta));
        // The code editor that was open on the folder of the skill finds it gone.
        Assert.AreEqual(("project_unavailable", (string?)null), await fixture.Service.Folders!.ResolveAsync(new SkillFolder(null, SkillSourceKind.UserAlta, "alpha"), default));
    }

    [TestMethod]
    public async Task Delete_MalformedSkill_RemovesOnlyTheSelectedFolder()
    {
        using var fixture = await Fixture.CreateAsync();
        var root = Path.Combine(fixture.ProjectPath, ".alta", "skills");
        var first = Directory.CreateDirectory(Path.Combine(root, "broken-first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "broken-second")).FullName;
        foreach (var folder in new[] { first, second })
        {
            // An unquoted colon makes the frontmatter invalid, including its otherwise present name.
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {Path.GetFileName(folder)}\ndescription: Instructions: use these tools\n---\n\n# {Path.GetFileName(folder)}\n\nKeep this body.\n");
        }

        var listed = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        var chosen = listed.Skills.Single(skill => skill.Title == "broken-second");
        Assert.AreEqual(string.Empty, chosen.Name);
        Assert.IsFalse(chosen.Valid);
        Assert.AreNotEqual(chosen.Id, listed.Skills.Single(skill => skill.Title == "broken-first").Id);
        var request = new SkillsDetailRequest(Epoch, fixture.Project.Id, chosen.Name, chosen.Source, chosen.Id);
        var detail = await fixture.Service.DetailAsync(request, default);
        Assert.AreEqual(("ok", Path.Combine(second, "SKILL.md")), (detail.Status, detail.SkillFilePath));
        StringAssert.Contains(detail.Content, "# broken-second");
        Assert.IsTrue(detail.Diagnostics.Any(item => item.Code == "frontmatter-invalid"));
        Assert.IsFalse(detail.ModelVisible, "A new identity does not make malformed metadata valid.");
        Assert.IsNull(detail.Folder, "The editor's name-based handle is a separate contract.");
        var removed = await fixture.Service.DeleteAsync(request, default);
        Assert.AreEqual(("ok", 1), (removed.Status, removed.Changed));
        CollectionAssert.AreEqual(new[] { second }, fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(first));
        Assert.IsFalse(Directory.Exists(second));
        Assert.IsTrue(Directory.Exists(Path.Combine(root, "beta")));
        Assert.AreEqual("not_found", (await fixture.Service.DetailAsync(request, default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(request, default)).Status);
    }

    [TestMethod]
    public async Task DuplicateNamesInOneSource_OnlyTheIdSelectsTheSecondSkill()
    {
        using var fixture = await Fixture.CreateAsync();
        var root = Path.Combine(fixture.ProjectPath, ".alta", "skills");
        var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        File.WriteAllText(Path.Combine(second, "SKILL.md"), "---\nname: beta\ndescription: Another beta\n---\n\n# Second beta\n\nSecond body.\n");
        var listed = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        var duplicates = listed.Skills.Where(skill => skill.Name == "beta").ToArray();
        Assert.HasCount(2, duplicates);
        Assert.HasCount(2, duplicates.Select(skill => skill.Id).Distinct().ToArray());
        Assert.IsTrue(duplicates.All(skill => skill.Folder is null), "An ambiguous name cannot grant an editor handle to the wrong folder.");

        var legacy = new SkillsDetailRequest(Epoch, fixture.Project.Id, "beta", "ProjectAlta");
        Assert.AreEqual("invalid", (await fixture.Service.DetailAsync(legacy, default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(legacy, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);

        var chosen = duplicates.Single(skill => skill.Title == "Second beta");
        var request = legacy with { Id = chosen.Id };
        var detail = await fixture.Service.DetailAsync(request, default);
        Assert.AreEqual(("ok", Path.Combine(second, "SKILL.md")), (detail.Status, detail.SkillFilePath));
        StringAssert.Contains(detail.Content, "Second body.");
        Assert.IsNull(detail.Folder);
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(request, default)).Status);
        CollectionAssert.AreEqual(new[] { second }, fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(Path.Combine(root, "beta")));
        Assert.IsFalse(Directory.Exists(second));
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(request, default)).Status, "A stale id must not fall back to the remaining name.");
    }

    [TestMethod]
    public async Task IdsSurviveMetadataChanges_ButNotAFileMove()
    {
        using var fixture = await Fixture.CreateAsync();
        var alpha = (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single();
        var folder = Path.Combine(fixture.GlobalRoot, "skills", "alpha");
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: renamed\ndescription: Changed metadata\n---\n\n# Renamed\n");
        var changed = (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single();
        Assert.AreEqual(alpha.Id, changed.Id);
        var request = new SkillsDetailRequest(Epoch, null, alpha.Name, alpha.Source, alpha.Id);
        var detail = await fixture.Service.DetailAsync(request, default);
        Assert.AreEqual(("ok", "renamed"), (detail.Status, detail.Name), "An id selects the file even when its old metadata no longer matches.");

        Directory.Move(folder, folder + "-moved");
        Assert.AreNotEqual(alpha.Id, (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single().Id);
        Assert.AreEqual("not_found", (await fixture.Service.DetailAsync(request, default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
    }

    [TestMethod]
    public async Task IdRequests_RefuseForgedStaleSourceAndProjectIdentitiesWithoutNameFallback()
    {
        using var fixture = await Fixture.CreateAsync();
        var listed = (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Skills;
        var beta = listed.Single(skill => skill.Name == "beta");
        var alpha = listed.Single(skill => skill.Name == "alpha");
        var request = new SkillsDetailRequest(Epoch, fixture.Project.Id, beta.Name, beta.Source, beta.Id);
        var other = await fixture.Projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "other-project")).FullName);
        var otherFolder = Directory.CreateDirectory(Path.Combine(other.ProjectPath, ".alta", "skills", "beta")).FullName;
        File.WriteAllText(Path.Combine(otherFolder, "SKILL.md"), "---\nname: beta\ndescription: Other project\n---\n\n# Other beta\n");
        foreach (var (attempt, expected) in new (SkillsDetailRequest, string)[]
        {
            (request with { Id = "" }, "invalid"),
            (request with { Id = new string('G', 64) }, "invalid"),
            (request with { Id = new string('A', 65) }, "invalid"),
            (request with { Id = Path.Combine(otherFolder, "SKILL.md") }, "invalid"),
            (request with { Id = new string('0', 64) }, "not_found"),
            (request with { Id = alpha.Id }, "not_found"),
            (request with { Source = "UserAlta" }, "not_found"),
            (request with { Source = "0" }, "invalid"),
            (request with { ProjectId = null }, "not_found"),
            (request with { ProjectId = other.Id }, "not_found"),
            (request with { ProjectId = "missing" }, "unknown_project"),
            (request with { ExpectedEpoch = "another" }, "stale_epoch"),
        })
        {
            Assert.AreEqual(expected, (await fixture.Service.DetailAsync(attempt, default)).Status, attempt.ToString());
            Assert.AreEqual(expected, (await fixture.Service.DeleteAsync(attempt, default)).Status, attempt.ToString());
        }

        fixture.Project.Archived = true;
        await fixture.Projects.SaveAsync(fixture.Project);
        Assert.AreEqual("archived_project", (await fixture.Service.DetailAsync(request, default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(Path.Combine(fixture.ProjectPath, ".alta", "skills", "beta")) && Directory.Exists(otherFolder));
    }

    [TestMethod]
    public async Task IdRemoval_PreservesReadOnlySourcesAndTrashFailures()
    {
        using var fixture = await Fixture.CreateAsync(builtin: true);
        var listed = (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Skills;
        var builtin = listed.Single(skill => skill.Source == "Builtin");
        var readOnly = new SkillsDetailRequest(Epoch, fixture.Project.Id, null, builtin.Source, builtin.Id);
        Assert.AreEqual("ok", (await fixture.Service.DetailAsync(readOnly, default)).Status);
        Assert.AreEqual("read_only", (await fixture.Service.DeleteAsync(readOnly, default)).Status);

        var alpha = listed.Single(skill => skill.Name == "alpha");
        var request = new SkillsDetailRequest(Epoch, fixture.Project.Id, null, alpha.Source, alpha.Id);
        fixture.Trash.Available = false;
        Assert.AreEqual("trash_unavailable", (await fixture.Service.DeleteAsync(request, default)).Status);
        fixture.Trash.Available = true;
        fixture.Trash.Fails = true;
        Assert.AreEqual("trash_failed", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(Path.Combine(fixture.GlobalRoot, "skills", "alpha")));
        Assert.IsTrue(Directory.Exists(Path.Combine(fixture.BuiltinRoot, "gamma")));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("group/nested")]
    public async Task IdRemoval_StillRequiresASkillFolderDirectlyInItsSourceRoot(string relative)
    {
        using var fixture = await Fixture.CreateAsync();
        var root = Path.Combine(fixture.ProjectPath, ".alta", "skills");
        var folder = Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: not-direct\ndescription: A skill outside the removable layout\n---\n\n# Not direct\n");
        var skill = (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Skills.Single(skill => skill.Name == "not-direct");
        var request = new SkillsDetailRequest(Epoch, fixture.Project.Id, null, skill.Source, skill.Id);
        Assert.AreEqual("ok", (await fixture.Service.DetailAsync(request, default)).Status);
        Assert.AreEqual("read_only", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(File.Exists(Path.Combine(folder, "SKILL.md")));
    }

    [TestMethod]
    public async Task IdRequests_RefuseASkillFileReplacedByALink()
    {
        using var fixture = await Fixture.CreateAsync();
        var alpha = (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single();
        var file = Path.Combine(fixture.GlobalRoot, "skills", "alpha", "SKILL.md");
        var target = Path.Combine(fixture.ProjectPath, "outside.md");
        File.Move(file, target);
        try { File.CreateSymbolicLink(file, target); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Inconclusive($"Symbolic links are unavailable: {exception.Message}");
        }
        var request = new SkillsDetailRequest(Epoch, null, null, alpha.Source, alpha.Id);
        // The skill is shown, read where the link leads, and is neither given to the editor nor removed through the link.
        var detail = await fixture.Service.DetailAsync(request, default);
        Assert.AreEqual("ok", detail.Status);
        Assert.IsTrue(detail.Linked);
        Assert.IsNull(detail.Folder);
        Assert.AreNotEqual("ok", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(File.Exists(target));
    }

    [TestMethod]
    public async Task ALinkedSkillFolder_IsListedAndShown_ButNotRemovedThroughItsLink()
    {
        using var fixture = await Fixture.CreateAsync();
        var library = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "library", "shared")).FullName;
        File.WriteAllText(Path.Combine(library, "SKILL.md"), "---\nname: shared\ndescription: A skill of a shared library\n---\n\n# Shared\n");
        try { Directory.CreateSymbolicLink(Path.Combine(fixture.GlobalRoot, "skills", "shared"), library); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Inconclusive($"Symbolic links are unavailable: {exception.Message}");
        }

        fixture.Trash.Available = true;
        var shared = (await fixture.Service.ListAsync(new(Epoch, null), default)).Skills.Single(skill => skill.Name == "shared");
        var request = new SkillsDetailRequest(Epoch, null, null, shared.Source, shared.Id);
        var detail = await fixture.Service.DetailAsync(request, default);
        Assert.AreEqual("ok", detail.Status);
        Assert.IsTrue(detail.Linked, "A skill of a shared library is read through its link.");
        StringAssert.Contains(detail.Content, "# Shared");
        Assert.IsNull(detail.Folder, "Its files are edited in the folder the link leads to.");
        Assert.AreNotEqual("ok", (await fixture.Service.DeleteAsync(request, default)).Status);
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(File.Exists(Path.Combine(library, "SKILL.md")));
    }

    [TestMethod]
    public async Task ListDetailAndBulkFilter_ExposeClaudeSkillsFrontmatterMetadataAndUsageStats()
    {
        using var fixture = await Fixture.CreateAsync();
        var home = Path.GetDirectoryName(fixture.GlobalRoot)!;
        var projectClaudeDir = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, ".claude", "skills", "deploy-app")).FullName;
        File.WriteAllText(Path.Combine(projectClaudeDir, "SKILL.md"),
            "---\ndescription: Deploy the app.\nwhen_to_use: Run on release requests.\nargument-hint: \"[env]\"\npaths:\n  - \"deploy/**\"\ndisable-model-invocation: true\ncontext: fork\nagent: Explore\nmodel: sonnet\neffort: high\n---\nDeploy to $ARGUMENTS.\n");
        var userClaudeDir = Directory.CreateDirectory(Path.Combine(home, ".claude", "skills", "background-rules")).FullName;
        File.WriteAllText(Path.Combine(userClaudeDir, "SKILL.md"),
            "---\ndescription: Background conventions.\nuser-invocable: false\n---\nFollow conventions.\n");

        var catalog = new SkillCatalog([
            new ProjectCodeAltaSkillRootProvider(),
            new ProjectClaudeSkillRootProvider(),
            new UserCodeAltaSkillRootProvider(),
            new UserClaudeSkillRootProvider(),
        ]);
        var service = new SkillsService(fixture.Projects, catalog, home, Epoch, fixture.Trash)
        {
            SkillUses = static _ => new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { ["deploy-app"] = 7, ["beta"] = 4 },
        };

        var listing = await service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual("ok", listing.Status);

        var deploy = listing.Skills.Single(static s => s.Name == "deploy-app");
        Assert.AreEqual(("ProjectClaude", "Project", false, true, true, "[env]", 7),
            (deploy.Source, deploy.Scope, deploy.ModelVisible, deploy.DisableModelInvocation, deploy.UserInvocable, deploy.ArgumentHint, deploy.RecentUses));

        var bg = listing.Skills.Single(static s => s.Name == "background-rules");
        Assert.AreEqual(("UserClaude", "User", true, false, false, 0),
            (bg.Source, bg.Scope, bg.ModelVisible, bg.DisableModelInvocation, bg.UserInvocable, bg.RecentUses));

        var detail = await service.DetailAsync(new(Epoch, fixture.Project.Id, null, deploy.Source, deploy.Id), default);
        Assert.AreEqual("ok", detail.Status);
        Assert.AreEqual((true, true, "[env]", "Run on release requests.", "fork", "Explore", "sonnet", "high"),
            (detail.DisableModelInvocation, detail.UserInvocable, detail.ArgumentHint, detail.WhenToUse, detail.Context, detail.Agent, detail.Model, detail.Effort));
        CollectionAssert.AreEqual(new[] { "deploy/**" }, detail.Paths.ToArray());

        // Bulk disable restricted to ProjectClaude only disables deploy-app, leaving alpha/beta/background-rules enabled.
        var disabled = await service.SetMatchingEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "", false, Sources: ["ProjectClaude"], State: "manual"), default);
        Assert.AreEqual(("ok", 1), (disabled.Status, disabled.Changed));
        var after = await service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.IsFalse(after.Skills.Single(static s => s.Name == "deploy-app").Enabled);
        Assert.IsTrue(after.Skills.Single(static s => s.Name == "alpha").Enabled);
        Assert.IsTrue(after.Skills.Single(static s => s.Name == "beta").Enabled);
        Assert.IsTrue(after.Skills.Single(static s => s.Name == "background-rules").Enabled);

        // Shadowed Claude skill sharing a name with winning `.alta` skill `beta`:
        // 1. RecentUses is shown only on the winning row, not the overridden duplicate.
        // 2. Filtering to ProjectClaude + issues and clicking Disable all MUST NOT disable the winning `beta`.
        // 3. Unknown state filter returns invalid.
        // 4. Dotted Claude skill name (`team.review`) is toggleable, and provenance query matches `ProjectClaude`.
        Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, ".claude", "skills", "beta"));
        await File.WriteAllTextAsync(Path.Combine(fixture.ProjectPath, ".claude", "skills", "beta", "SKILL.md"),
            "---\ndescription: Overridden Claude copy of beta.\n---\nShadowed.\n");
        Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, ".claude", "skills", "team.review"));
        await File.WriteAllTextAsync(Path.Combine(fixture.ProjectPath, ".claude", "skills", "team.review", "SKILL.md"),
            "---\ndescription: Dotted Claude skill name.\n---\nReview.\n");

        var withShadowed = await service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual(4, withShadowed.Skills.Single(static s => s.Name == "beta" && !s.Shadowed).RecentUses);
        Assert.AreEqual(0, withShadowed.Skills.Single(static s => s.Name == "beta" && s.Shadowed).RecentUses);

        var shadowBulk = await service.SetMatchingEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "", false, Sources: ["ProjectClaude"], State: "issues"), default);
        Assert.AreEqual(("ok", 0), (shadowBulk.Status, shadowBulk.Changed));
        var afterShadowBulk = await service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.IsTrue(afterShadowBulk.Skills.Single(static s => s.Name == "beta" && !s.Shadowed).Enabled, "winning .alta skill must remain enabled");

        var badState = await service.SetMatchingEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "", false, State: "bogus"), default);
        Assert.AreEqual("invalid", badState.Status);

        var dottedToggle = await service.SetEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "team.review", false), default);
        Assert.AreEqual(("ok", 1), (dottedToggle.Status, dottedToggle.Changed));

        var provenanceBulk = await service.SetMatchingEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "ProjectClaude", true), default);
        Assert.AreEqual("ok", provenanceBulk.Status);
        Assert.IsTrue(provenanceBulk.Changed >= 2);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        private Fixture(string root, ProjectCatalog projects, ProjectDescriptor project, bool builtin)
        {
            _root = root;
            Projects = projects;
            Project = project;
            WriteSkill(Path.Combine(GlobalRoot, "skills"), "alpha", "Alpha workflow");
            WriteSkill(Path.Combine(ProjectPath, ".alta", "skills"), "beta", "Beta workflow");
            // No plugin roots, and a built-in root only when a test asks for it: the listing is exactly what the fixture wrote.
            List<ISkillRootProvider> providers = [new ProjectCodeAltaSkillRootProvider(), new ProjectCommonSkillRootProvider(),
                new UserCodeAltaSkillRootProvider(), new UserCommonSkillRootProvider()];
            if (builtin)
            {
                WriteSkill(BuiltinRoot, "gamma", "Gamma workflow");
                providers.Add(new BuiltInCodeAltaSkillRootProvider(BuiltinRoot));
            }

            Trash = new RecordingFileTrash(Path.Combine(root, "trash"));
            Catalog = new SkillCatalog(providers);
            Service = new SkillsService(projects, Catalog, Path.Combine(root, "home"), Epoch, Trash);
        }

        public RecordingFileTrash Trash { get; }

        public static async Task<Fixture> CreateAsync(bool builtin = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "CodeAlta-skills-" + Guid.NewGuid().ToString("N"));
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "home", ".alta")).FullName });
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "project")).FullName);
            return new Fixture(root, projects, project, builtin);
        }

        public string BuiltinRoot => Path.Combine(_root, "builtin");
        public ProjectCatalog Projects { get; }
        public ProjectDescriptor Project { get; }
        public SkillCatalog Catalog { get; }
        public SkillsService Service { get; }
        public string GlobalRoot => Projects.Options.GlobalRoot;
        public string ProjectPath => Project.ProjectPath;
        public string GlobalConfig => Projects.Options.ConfigPath;
        public string ProjectConfig => Path.Combine(ProjectPath, ".alta", "config.toml");

        public async Task<ProjectDescriptor> AddSubProjectAsync()
        {
            Directory.CreateDirectory(Path.Combine(ProjectPath, "app"));
            await File.WriteAllTextAsync(ProjectManifest.PathOf(ProjectPath), "[projects.app]\npath = \"app\"\n");
            return (await Projects.LoadAsync()).Single(project => project.DeclaredKey == "app");
        }

        public static void WriteSkill(string root, string name, string description)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(directory, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n\n# {name}\n\nUse this skill.\n");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
