using System.Security.AccessControl;
using System.Security.Principal;
using CodeAlta.Catalog;
using CodeAlta.Credentials;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugins.Tests;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class PluginsRpcTests
{
    private const string Epoch = "epoch-1";

    private const string GlobalConfiguration = """
        [skills]
        disabled = ["one"]

        [plugins.mcp]
        enabled = false
        tool_timeout_ms = 1234

        [plugins.mcp.servers.docs]
        enabled = false
        disabled_tools = ["search"]
        """;

    [TestMethod]
    public async Task WithoutAnOwnedHost_EveryOperationIsUnavailable_AndAnotherEpochIsRefused()
    {
        var unavailable = new PluginsService();
        Assert.AreEqual("unavailable", (await unavailable.ListAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.SetEnabledAsync(new(Epoch, null, "Global", "sample-plugin", false), default)).Status);

        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        Assert.AreEqual("stale_epoch", (await fixture.Service.ListAsync(new("another", null), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetEnabledAsync(new(null, null, "Global", "sample-plugin", false), default)).Status);
        Assert.AreEqual(GlobalConfiguration, File.ReadAllText(fixture.GlobalConfig), "Refused requests must not write.");
    }

    [TestMethod]
    public async Task List_ReturnsDiscoveredSourcePackagesAndConfiguredIds()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        var global = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", global.Status);
        Assert.AreEqual(0, global.Omitted);
        CollectionAssert.AreEquivalent(new[] { "sample-plugin", "mcp" }, global.Plugins.Select(plugin => plugin.Id).ToArray());
        var sample = global.Plugins.Single(plugin => plugin.Id == "sample-plugin");
        Assert.AreEqual("Source", sample.Kind);
        Assert.AreEqual("Global", sample.Scope);
        Assert.AreEqual("Sample plugin", sample.Description);
        Assert.AreEqual("Enabled", sample.State);
        Assert.IsTrue(sample is { Enabled: true, EnabledGlobal: null, EnabledProject: null });
        var configured = global.Plugins.Single(plugin => plugin.Id == "mcp");
        Assert.AreEqual("Config", configured.Kind);
        Assert.AreEqual("Disabled", configured.State);
        Assert.IsTrue(configured is { Enabled: false, EnabledGlobal: false, EnabledProject: null });

        var scoped = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual(fixture.Project.Id, scoped.ProjectId);
        Assert.HasCount(3, scoped.Plugins);
        var local = scoped.Plugins.Single(plugin => plugin.Id == "local-plugin");
        Assert.AreEqual("Source", local.Kind);
        Assert.AreEqual("Project", local.Scope);
        Assert.IsNull(local.Description, "A package without a README has no description.");
        Assert.IsFalse(scoped.Plugins.Any(plugin => (plugin.Description ?? plugin.Name).Contains(fixture.ProjectPath, StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task PendingChildSourceShadowsTheRepositoryWithoutAnEditorOrAnImage()
    {
        using var fixture = await Fixture.CreateAsync(null);
        var child = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "app")).FullName;
        File.WriteAllText(ProjectManifest.PathOf(fixture.ProjectPath), "[projects.app]\npath = \"app\"\n");
        var project = (await fixture.Projects.LoadAsync()).Single(item => item.DeclaredKey == "app");
        var config = Directory.CreateDirectory(Path.Combine(child, ".alta")).FullName;
        File.WriteAllText(Path.Combine(config, "config.toml"), "[plugin_sources.local-plugin]\ngit = \"https://example.org/team/local\"\n");

        var response = await fixture.Service.ListAsync(new(Epoch, project.Id), default);
        Assert.AreEqual("ok", response.Status);
        var row = response.Plugins.Single(item => item.Id == "local-plugin");
        Assert.IsTrue(row is { Kind: "Source", Scope: "Project", Folder: null, Path: null, Image: null, Loadable: false });
        Assert.AreEqual("exists", (await fixture.Service.CreateAsync(new(Epoch, project.Id, "Project", "LOCAL-plugin", null), default)).Status);
        Assert.IsFalse(Directory.Exists(Path.Combine(config, "plugins")));
    }

    [TestMethod]
    public async Task ASubProjectListsInheritedPluginsReadOnly_AndKeepsRepositoryDisablementOutOfLocalConfig()
    {
        using var fixture = await Fixture.CreateAsync(null);
        var childPath = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "app")).FullName;
        File.WriteAllText(ProjectManifest.PathOf(fixture.ProjectPath), "[projects.app]\npath = \"app\"\n");
        var child = (await fixture.Projects.LoadAsync()).Single(project => project.DeclaredKey == "app");
        var repoSource = Path.Combine(fixture.ProjectPath, ".alta", "plugins", "local-plugin");
        var picture = new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 };
        File.WriteAllBytes(Path.Combine(repoSource, "plugin.webp"), picture);
        const string repositoryConfig = "[plugins.local-plugin]\nenabled = false\n";
        File.WriteAllText(fixture.ProjectConfig, repositoryConfig);
        var childConfig = Path.Combine(childPath, ".alta", "config.toml");

        var listing = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
        Assert.AreEqual("ok", listing.Status);
        var inherited = listing.Plugins.SingleOrDefault(plugin => plugin.Id == "local-plugin");
        Assert.IsNotNull(inherited, "Settings must show the repository's package.");
        Assert.IsTrue(inherited is { Scope: "Inherited", Kind: "Source", Enabled: false, EnabledProject: null, Folder: null, DisabledByRepository: true });
        Assert.AreEqual(repoSource, inherited.Path);
        var packageRequest = new PluginsPackageRequest(Epoch, child.Id, inherited.Scope, inherited.Id);
        var image = await fixture.Service.ImageAsync(packageRequest, default);
        Assert.AreEqual("ok", image.Status);
        Assert.AreEqual(Convert.ToBase64String(picture), image.Data);
        Assert.AreEqual("read_only", (await fixture.Service.DeleteAsync(packageRequest, default)).Status);
        Assert.AreEqual("read_only", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, inherited.Scope, inherited.Id, true), default)).Status);
        Assert.AreEqual("read_only", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", inherited.Id, true), default)).Status);
        Assert.IsFalse(File.Exists(childConfig), "Inheritance is not saved as an override.");
        Assert.AreEqual(repositoryConfig, File.ReadAllText(fixture.ProjectConfig));
        Assert.IsTrue(File.Exists(Path.Combine(repoSource, "plugin.cs")));

        // A package of the child shadows the repository's package, but the repository's off still applies.
        Assert.AreEqual("ok", (await fixture.Service.CreateAsync(new(Epoch, child.Id, "Project", "local-plugin", null), default)).Status);
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        config.SaveProjectPluginEnabled(childPath, "local-plugin", true);
        var childSource = Path.Combine(childPath, ".alta", "plugins", "local-plugin");
        var local = (await fixture.Service.ListAsync(new(Epoch, child.Id), default)).Plugins.Single(plugin => plugin.Id == "local-plugin");
        Assert.IsTrue(local is { Scope: "Project", EnabledProject: true, Enabled: false, DisabledByRepository: true });
        Assert.AreEqual(childSource, local.Path);
        var childBefore = File.ReadAllText(childConfig);
        Assert.AreEqual("read_only", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "local-plugin", false), default)).Status);
        Assert.AreEqual(childBefore, File.ReadAllText(childConfig));
        Assert.AreEqual(repositoryConfig, File.ReadAllText(fixture.ProjectConfig));

        File.WriteAllText(fixture.ProjectConfig, "[plugins.local-plugin\nenabled = false\n");
        var withProblem = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
        Assert.AreEqual("ok", withProblem.Status);
        Assert.IsTrue(withProblem.Plugins.Single(plugin => plugin.Id == "local-plugin").Enabled, "The valid child override is still read.");
        var problem = withProblem.Problems!.Single();
        Assert.AreEqual(("config", "Inherited", fixture.ProjectConfig), (problem.Kind, problem.Scope, problem.Path));

        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "local-plugin", false), default)).Status);
        Assert.AreEqual(false, config.LoadProject(childPath).Plugins!["local-plugin"].Enabled);
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "local-plugin", true), default)).Status);
        Assert.AreEqual(true, config.LoadProject(childPath).Plugins!["local-plugin"].Enabled);
        Assert.AreEqual("[plugins.local-plugin\nenabled = false\n", File.ReadAllText(fixture.ProjectConfig));
    }

    [TestMethod]
    public async Task AnUnreadableAncestorPluginFolderDoesNotBlockWritingLocalConfiguration()
    {
        using var fixture = await Fixture.CreateAsync(null);
        var childPath = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "app")).FullName;
        File.WriteAllText(ProjectManifest.PathOf(fixture.ProjectPath), "[projects.app]\npath = \"app\"\n");
        var child = (await fixture.Projects.LoadAsync()).Single(project => project.DeclaredKey == "app");
        var repositoryPlugins = Path.Combine(fixture.ProjectPath, ".alta", "plugins");
        var config = new CodeAltaConfigStore(fixture.Projects.Options);
        config.SaveProjectPluginEnabled(childPath, "configured-here", true);
        if (OperatingSystem.IsWindows())
        {
            var directory = new DirectoryInfo(repositoryPlugins);
            var acl = directory.GetAccessControl(AccessControlSections.Access);
            var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ListDirectory, AccessControlType.Deny);
            acl.AddAccessRule(deny);
            directory.SetAccessControl(acl);
            try { await VerifyAsync(); }
            finally
            {
                acl.RemoveAccessRuleSpecific(deny);
                directory.SetAccessControl(acl);
            }
        }
        else
        {
            var mode = File.GetUnixFileMode(repositoryPlugins);
            File.SetUnixFileMode(repositoryPlugins, UnixFileMode.UserExecute);
            try { await VerifyAsync(); }
            finally { File.SetUnixFileMode(repositoryPlugins, mode); }
        }

        async Task VerifyAsync()
        {
            var listing = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
            Assert.AreEqual("ok", listing.Status);
            if (listing.Problems!.Count == 0) Assert.Inconclusive("This user can still list the directory.");
            var problem = listing.Problems.Single();
            Assert.AreEqual(("folder", "Inherited", repositoryPlugins), (problem.Kind, problem.Scope, problem.Path));
            Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "configured-here", false), default)).Status);
            Assert.AreEqual(false, config.LoadProject(childPath).Plugins!["configured-here"].Enabled);
        }
    }

    [TestMethod]
    public async Task List_SaysHowTheCardOfASourcePackageLooks_FromItsSourceAndItsPicture()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        var sample = Path.Combine(fixture.Projects.Options.GlobalRoot, "plugins", "sample-plugin");
        var plain = (await fixture.Service.ListAsync(new(Epoch, null), default)).Plugins.Single(plugin => plugin.Id == "sample-plugin");
        Assert.IsTrue(plain is { Icon: null, Color: null, Version: null, Author: null, Tags: null, Image: null }, "A package that says nothing has the card of plugins.");
        Assert.AreEqual("unknown", (await fixture.Service.ImageAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Status);

        // The plugin does not run here: what its attribute says is read from its source.
        File.WriteAllText(Path.Combine(sample, "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;

            // A comment with [Plugin("other", Icon = "bug")] in a string is not the attribute: "] Icon = \"wrong\"".
            [Plugin("sample-plugin", DisplayName = "Sample \"one\"", Description = "Says ] and ) in a text.",
                Icon = "notebook-pen", Color = "#FF8800", Version = "1.2.0", Author = "Ada", Tags = ["notes"])]
            public sealed class SamplePlugin : PluginBase { private const string Icon = "not-this"; }
            """);
        var picture = new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 };
        File.WriteAllBytes(Path.Combine(sample, "plugin.webp"), picture);
        var listed = (await fixture.Service.ListAsync(new(Epoch, null), default)).Plugins.Single(plugin => plugin.Id == "sample-plugin");
        Assert.AreEqual("notebook-pen", listed.Icon);
        Assert.AreEqual("#ff8800", listed.Color);
        Assert.AreEqual("1.2.0", listed.Version);
        Assert.AreEqual("Ada", listed.Author);
        Assert.IsNotNull(listed.Image);

        var image = await fixture.Service.ImageAsync(new(Epoch, null, "Global", "sample-plugin"), default);
        Assert.AreEqual("ok", image.Status);
        Assert.AreEqual("image/webp", image.Mime);
        CollectionAssert.AreEqual(picture, Convert.FromBase64String(image.Data!));
        Assert.AreEqual(listed.Image, image.Token, "The picture read is the one the listing named.");

        // Another picture has another token; one that is too large, or that is not a picture file, is none.
        File.WriteAllBytes(Path.Combine(sample, "plugin.webp"), [.. picture, 5]);
        Assert.AreNotEqual(listed.Image, (await fixture.Service.ListAsync(new(Epoch, null), default)).Plugins.Single(plugin => plugin.Id == "sample-plugin").Image);
        File.WriteAllBytes(Path.Combine(sample, "plugin.webp"), new byte[PluginPresentation.MaximumImageLength + 1]);
        File.WriteAllText(Path.Combine(sample, "plugin.svg"), "<svg/>");
        Assert.IsNull((await fixture.Service.ListAsync(new(Epoch, null), default)).Plugins.Single(plugin => plugin.Id == "sample-plugin").Image);
        Assert.AreEqual("unknown", (await fixture.Service.ImageAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Status);
        File.WriteAllBytes(Path.Combine(sample, "plugin.png"), picture);
        Assert.AreEqual("image/png", (await fixture.Service.ImageAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Mime);

        // A request that names no package, or another host, reads nothing.
        Assert.AreEqual("invalid", (await fixture.Service.ImageAsync(new(Epoch, null, "Global", "..\\sample-plugin"), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.ImageAsync(new(Epoch, null, "Elsewhere", "sample-plugin"), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.ImageAsync(new("another", null, "Global", "sample-plugin"), default)).Status);
        Assert.AreEqual("unavailable", (await new PluginsService().ImageAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Status);
    }

    [TestMethod]
    public void TheIconAndTheColorOfAPlugin_AreWhatALibraryIconAndAColorAre()
    {
        Assert.AreEqual("git-commit-horizontal", PluginPresentation.Icon(" git-commit-horizontal "));
        foreach (var refused in new[] { null, "", "Git", "a b", "../icon.svg", "<svg>", new string('a', 65) }) Assert.IsNull(PluginPresentation.Icon(refused), refused);
        Assert.AreEqual("#abc", PluginPresentation.Color("#ABC"));
        Assert.AreEqual("#12ab9f", PluginPresentation.Color(" #12AB9F "));
        foreach (var refused in new[] { null, "", "red", "#12", "#12345", "#1234567", "url(x)" }) Assert.IsNull(PluginPresentation.Color(refused), refused);
        // A source without the attribute, or that is not there, says nothing.
        Assert.AreEqual(default, PluginPresentation.ReadSource(Path.Combine(Path.GetTempPath(), "CodeAlta-missing-" + Guid.NewGuid().ToString("N"), "plugin.cs")));
        Assert.AreEqual(default, PluginPresentation.ReadSource(null));
    }

    [TestMethod]
    public async Task SetEnabled_WritesTheOverrideAndKeepsEveryOtherSetting()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        var project = fixture.Project.Id;
        var disabled = await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "sample-plugin", false), default);
        Assert.AreEqual("ok", disabled.Status, disabled.Message);
        var store = new CodeAltaConfigStore(fixture.Projects.Options);
        Assert.AreEqual(false, store.LoadGlobal().Plugins!["sample-plugin"].Enabled);
        var text = File.ReadAllText(fixture.GlobalConfig);
        foreach (var kept in new[] { "tool_timeout_ms = 1234", "docs", "disabled_tools", "search", "\"one\"" })
            StringAssert.Contains(text, kept, "Settings the toggle does not own are preserved.");
        var sample = (await fixture.Service.ListAsync(new(Epoch, project), default)).Plugins.Single(plugin => plugin.Id == "sample-plugin");
        Assert.AreEqual("Disabled", sample.State);
        Assert.IsTrue(sample is { Enabled: false, EnabledGlobal: false, EnabledProject: null });
        Assert.IsFalse(File.Exists(fixture.ProjectConfig));

        // An id only named in configuration, and one the desktop cannot list at all (a built-in), can be set too.
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "mcp", true), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "git", false), default)).Status);
        var listed = await fixture.Service.ListAsync(new(Epoch, project), default);
        Assert.IsTrue(listed.Plugins.Single(plugin => plugin.Id == "mcp") is { Enabled: true, EnabledGlobal: true, State: "Configured" });
        Assert.IsTrue(listed.Plugins.Single(plugin => plugin.Id == "git") is { Kind: "Config", Enabled: false, State: "Disabled" });
        StringAssert.Contains(File.ReadAllText(fixture.GlobalConfig), "tool_timeout_ms = 1234");

        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "local-plugin", false), default)).Status);
        Assert.AreEqual(false, store.LoadProject(fixture.ProjectPath).Plugins!["local-plugin"].Enabled);
        var local = (await fixture.Service.ListAsync(new(Epoch, project), default)).Plugins.Single(plugin => plugin.Id == "local-plugin");
        Assert.IsTrue(local is { Enabled: false, EnabledGlobal: null, EnabledProject: false, State: "Disabled" });
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "local-plugin", true), default)).Status);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, project), default)).Plugins.Single(plugin => plugin.Id == "local-plugin") is { Enabled: true, EnabledProject: true });
    }

    [TestMethod]
    public async Task SetEnabled_OnAMissingGlobalFileStartsFromTheBundledTemplate()
    {
        using var fixture = await Fixture.CreateAsync(null);
        using var reference = await Fixture.CreateAsync(null);
        var template = new CodeAltaConfigStore(reference.Projects.Options);
        template.EnsureGlobalConfigExists();

        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "sample-plugin", false), default)).Status);
        Assert.IsTrue(CodeAltaConfigStore.ValidateGlobalConfigContent(File.ReadAllText(fixture.GlobalConfig)).IsValid);
        var store = new CodeAltaConfigStore(fixture.Projects.Options);
        Assert.AreEqual(false, store.LoadGlobal().Plugins!["sample-plugin"].Enabled);
        static string[] Effective(CodeAltaConfigStore source) => source.LoadGlobalProviderDefinitions(includeDisabled: true)
            .Select(provider => provider.ProviderKey + "\n" + Tomlyn.TomlSerializer.Serialize(provider)).ToArray();
        CollectionAssert.AreEquivalent(Effective(template), Effective(store),
            "The providers of the template the editor shows for a missing file are not lost or changed.");
    }

    [TestMethod]
    public async Task InvalidRequestsUnknownProjectsAndUnreadableConfiguration_WriteNothing()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        foreach (var request in new PluginsSetEnabledRequest[]
        {
            new(Epoch, null, "Global", "../escape", false), new(Epoch, null, "Global", "", false), new(Epoch, null, "Global", null, false),
            new(Epoch, null, "Global", "has space", false), new(Epoch, null, "Global", new string('a', 129), false),
            new(Epoch, null, "Everywhere", "sample-plugin", false), new(Epoch, null, "Project", "sample-plugin", false),
        })
        {
            var refused = await fixture.Service.SetEnabledAsync(request, default);
            Assert.AreEqual("invalid", refused.Status, request.ToString());
            Assert.IsFalse(string.IsNullOrWhiteSpace(refused.Message));
        }

        Assert.AreEqual("unknown_project", (await fixture.Service.ListAsync(new(Epoch, Guid.NewGuid().ToString("D")), default)).Status);
        Assert.AreEqual("unknown_project", (await fixture.Service.SetEnabledAsync(new(Epoch, fixture.ProjectPath, "Project", "local-plugin", false), default)).Status, "A path is not a project id.");
        Assert.AreEqual(GlobalConfiguration, File.ReadAllText(fixture.GlobalConfig));

        File.WriteAllText(fixture.GlobalConfig, "[plugins\nbroken");
        var unreadable = await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "sample-plugin", false), default);
        Assert.AreEqual("config_invalid", unreadable.Status);
        Assert.IsNull(unreadable.Message);
        Assert.AreEqual("[plugins\nbroken", File.ReadAllText(fixture.GlobalConfig));
        File.WriteAllText(fixture.GlobalConfig, "plugins = 1\n");
        Assert.AreEqual("config_invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "sample-plugin", false), default)).Status);
        Assert.AreEqual("plugins = 1\n", File.ReadAllText(fixture.GlobalConfig));
        File.WriteAllText(fixture.GlobalConfig, GlobalConfiguration);

        fixture.Project.Archived = true;
        await fixture.Projects.SaveAsync(fixture.Project);
        Assert.AreEqual("archived_project", (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.SetEnabledAsync(new(Epoch, fixture.Project.Id, "Project", "local-plugin", false), default)).Status);
        Assert.IsFalse(File.Exists(fixture.ProjectConfig));
    }

    [TestMethod]
    public async Task List_WithAConfigurationFileThatDoesNotParse_ListsThePluginsAndNamesTheFile()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        var project = fixture.Project.Id;
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.ProjectConfig)!);
        // What an agent wrote to turn its plugin on, with a table that does not close.
        File.WriteAllText(fixture.ProjectConfig, "[plugins.local-plugin\nenabled = true\n");

        var listed = await fixture.Service.ListAsync(new(Epoch, project), default);

        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEquivalent(new[] { "sample-plugin", "mcp", "local-plugin" }, listed.Plugins.Select(plugin => plugin.Id).ToArray());
        var problem = listed.Problems!.Single();
        Assert.AreEqual(("config", fixture.ProjectConfig, "Project"), (problem.Kind, problem.Path, problem.Scope));
        Assert.IsFalse(string.IsNullOrWhiteSpace(problem.Message));
        // The global file is read: what it says still applies. The project file says nothing here.
        Assert.IsTrue(listed.Plugins.Single(plugin => plugin.Id == "mcp") is { Enabled: false, EnabledGlobal: false });
        Assert.IsTrue(listed.Plugins.Single(plugin => plugin.Id == "local-plugin") is { Enabled: true, EnabledProject: null, Scope: "Project" });
        Assert.AreEqual(0, (await fixture.Service.ListAsync(new(Epoch, null), default)).Problems!.Count, "The file of a project is not read without that project.");

        File.Delete(fixture.ProjectConfig);
        File.WriteAllText(fixture.GlobalConfig, "[plugins\nbroken");
        listed = await fixture.Service.ListAsync(new(Epoch, project), default);
        Assert.AreEqual("ok", listed.Status);
        CollectionAssert.AreEquivalent(new[] { "sample-plugin", "local-plugin" }, listed.Plugins.Select(plugin => plugin.Id).ToArray());
        problem = listed.Problems!.Single();
        Assert.AreEqual(("config", fixture.GlobalConfig, "Global"), (problem.Kind, problem.Path, problem.Scope));
    }

    [TestMethod]
    public async Task List_WithAConfigurationFileAnotherProgramIsWriting_ListsThePlugins()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration);
        PluginsListResponse listed;
        using (new FileStream(fixture.GlobalConfig, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            listed = await fixture.Service.ListAsync(new(Epoch, null), default);
        }

        Assert.AreEqual("ok", listed.Status);
        Assert.IsTrue(listed.Plugins.Any(plugin => plugin.Id == "sample-plugin"));
        if (!OperatingSystem.IsWindows()) return; // Elsewhere a file that is open for writing is still read.
        Assert.AreEqual(("config", fixture.GlobalConfig), (listed.Problems!.Single().Kind, listed.Problems!.Single().Path));
    }

    [TestMethod]
    public async Task List_NamesThePackageItSkipsForTheNameOfItsFolder()
    {
        using var fixture = await Fixture.CreateAsync(null);
        var skipped = Directory.CreateDirectory(Path.Combine(fixture.Projects.Options.GlobalRoot, "plugins", "my plugin")).FullName;
        File.WriteAllText(Path.Combine(skipped, "plugin.cs"), "// A folder name with a space is no plugin id.\n");

        var listed = await fixture.Service.ListAsync(new(Epoch, null), default);

        Assert.AreEqual(("ok", 0), (listed.Status, listed.Omitted));
        CollectionAssert.AreEqual(new[] { "sample-plugin" }, listed.Plugins.Select(plugin => plugin.Id).ToArray());
        var problem = listed.Problems!.Single();
        Assert.AreEqual(("name", skipped, "Global"), (problem.Kind, problem.Path, problem.Scope));
    }

    [TestMethod]
    public async Task Delete_MovesTheFolderOfASourcePluginToTheTrash_AndDropsItsSwitchFromTheConfiguration()
    {
        using var fixture = await Fixture.CreateAsync(GlobalConfiguration + "\n[plugins.sample-plugin]\nenabled = false\n");
        var project = fixture.Project.Id;
        var sample = Path.Combine(fixture.Projects.Options.GlobalRoot, "plugins", "sample-plugin");
        var local = Path.Combine(fixture.ProjectPath, ".alta", "plugins", "local-plugin");
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "local-plugin", false), default)).Status);
        File.AppendAllText(fixture.ProjectConfig, "\n[skills]\ndisabled = [\"kept\"]\n");

        // What is refused moves nothing: a plugin that ships with CodeAlta has no folder to remove.
        Assert.AreEqual("unavailable", (await new PluginsService().DeleteAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.DeleteAsync(new("another", null, "Global", "sample-plugin"), default)).Status);
        foreach (var id in new[] { "mcp", "git", "missing", "local-plugin" })
            Assert.AreEqual("unknown", (await fixture.Service.DeleteAsync(new(Epoch, project, "Global", id), default)).Status, id);
        foreach (var id in new[] { "../plugins", "sample-plugin/..", "", null, "has space" })
            Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(new(Epoch, project, "Global", id), default)).Status, id);
        Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(new(Epoch, project, "Everywhere", "sample-plugin"), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.DeleteAsync(new(Epoch, null, "Project", "local-plugin"), default)).Status, "A project plugin needs its project.");
        fixture.Trash.Available = false;
        Assert.AreEqual("trash_unavailable", (await fixture.Service.DeleteAsync(new(Epoch, project, "Global", "sample-plugin"), default)).Status);
        fixture.Trash.Available = true;
        fixture.Trash.Fails = true;
        Assert.AreEqual("trash_failed", (await fixture.Service.DeleteAsync(new(Epoch, project, "Global", "sample-plugin"), default)).Status);
        fixture.Trash.Fails = false;
        Assert.IsEmpty(fixture.Trash.Moved);
        Assert.IsTrue(Directory.Exists(sample) && Directory.Exists(local));
        var store = new CodeAltaConfigStore(fixture.Projects.Options);
        Assert.AreEqual(false, store.LoadGlobal().Plugins!["sample-plugin"].Enabled, "A refused removal leaves the configuration as it is.");

        // The folder goes to the trash with what it holds, and the entry that turned the plugin off goes with it.
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, project, "Global", "sample-plugin"), default)).Status);
        CollectionAssert.AreEqual(new[] { sample }, fixture.Trash.Moved);
        Assert.IsFalse(Directory.Exists(sample));
        Assert.IsTrue(File.Exists(Path.Combine(fixture.Trash.Kept!, "plugin.cs")) && File.Exists(Path.Combine(fixture.Trash.Kept!, "README.md")), "Nothing is removed for good.");
        Assert.IsTrue(Directory.Exists(Path.Combine(fixture.Projects.Options.GlobalRoot, "plugins")), "The plugin folder stays.");
        Assert.IsFalse(store.LoadGlobal().Plugins!.ContainsKey("sample-plugin"));
        var text = File.ReadAllText(fixture.GlobalConfig);
        foreach (var kept in new[] { "tool_timeout_ms = 1234", "docs", "disabled_tools", "\"one\"" }) StringAssert.Contains(text, kept, "The settings of the other plugins are kept.");
        var listed = await fixture.Service.ListAsync(new(Epoch, project), default);
        CollectionAssert.AreEquivalent(new[] { "mcp", "local-plugin" }, listed.Plugins.Select(plugin => plugin.Id).ToArray(), "No row is left for an id of configuration.");

        // A plugin of a project: its folder, and the entry of the configuration of that project.
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, project, "Project", "local-plugin"), default)).Status);
        Assert.IsFalse(Directory.Exists(local));
        Assert.IsNull(store.LoadProject(fixture.ProjectPath).Plugins);
        StringAssert.Contains(File.ReadAllText(fixture.ProjectConfig), "kept");
        Assert.AreEqual("unknown", (await fixture.Service.DeleteAsync(new(Epoch, project, "Project", "local-plugin"), default)).Status);
    }

    [TestMethod]
    public async Task Delete_OfAPluginWithoutAConfigurationEntry_WritesNoConfigurationFile()
    {
        using var fixture = await Fixture.CreateAsync(null);
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, fixture.Project.Id, "Project", "local-plugin"), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.DeleteAsync(new(Epoch, null, "Global", "sample-plugin"), default)).Status);
        Assert.IsFalse(File.Exists(fixture.GlobalConfig) || File.Exists(fixture.ProjectConfig));
        Assert.AreEqual(2, fixture.Trash.Moved.Count);
    }

    [TestMethod]
    public async Task List_WhenTheProjectIsTheFolderOfTheGlobalRoot_ListsEachPluginOnce()
    {
        // CodeAlta started in the home folder: the plugin folder of that project is the one of the user.
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-plugins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(home, ".alta")).FullName });
            var project = await projects.UpsertFromPathAsync(home);
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = projects.Options.GlobalRoot, IsHeadless = true,
                ProjectContext = new PluginProjectContext { ProjectId = project.Id, ProjectPath = project.ProjectPath },
            });
            // Written after the start, as an agent does: nothing is built here.
            var package = Directory.CreateDirectory(Path.Combine(projects.Options.GlobalRoot, "plugins", "commits")).FullName;
            File.WriteAllText(Path.Combine(package, "plugin.cs"), "// Lists the commits of the project.\n");
            var service = new PluginsService(projects, Epoch, runtime);

            foreach (var projectId in new[] { null, project.Id })
            {
                var listed = await service.ListAsync(new(Epoch, projectId), default);
                Assert.AreEqual("ok", listed.Status, projectId);
                Assert.AreEqual(0, listed.Problems!.Count, projectId);
                var entry = listed.Plugins.Single();
                Assert.AreEqual(("commits", "Global", "plugin:global:commits", package), (entry.Id, entry.Scope, entry.Folder, entry.Path));
                Assert.IsTrue(entry.Loadable, "The running host loads it.");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }

    [TestMethod]
    public async Task SetEnabled_StartsAndStopsABuiltInPluginOfTheRunningHost()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-plugins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName });
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = projects.Options.GlobalRoot, IsHeadless = true,
                BuiltIns = [new BuiltInPluginDefinition { Id = "phone", DisplayName = "Phone", EnabledByDefault = false, PluginType = typeof(QuietPlugin), Factory = static () => new QuietPlugin() }],
            });
            var service = new PluginsService(projects, Epoch, runtime);
            bool Runs() => runtime.ActivePlugins.Any(static plugin => plugin.Descriptor.RuntimeKey == "builtin:phone");
            Assert.IsFalse(Runs(), "Off until it is turned on.");

            var on = await service.SetEnabledAsync(new(Epoch, null, "Global", "phone", true), default);
            Assert.AreEqual(("ok", true), (on.Status, on.Applied), "Applied at once: no restart.");
            Assert.IsTrue(Runs());

            var off = await service.SetEnabledAsync(new(Epoch, null, "Global", "phone", false), default);
            Assert.AreEqual(("ok", true), (off.Status, off.Applied));
            Assert.IsFalse(Runs());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }

    [TestMethod]
    public async Task ProviderSessions_CountsTheRunningSessionsOfTheProvidersOfAPlugin()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-plugins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName });
            File.WriteAllText(projects.Options.ConfigPath, "[providers.agent-one]\ntype = \"fake-agent\"\n\n[providers.agent-two]\ntype = \"fake-agent\"\n");
            await using var runtime = new PluginRuntimeManager();
            await runtime.StartAsync(new PluginRuntimeManagerOptions
            {
                GlobalRoot = projects.Options.GlobalRoot, IsHeadless = true,
                BuiltIns =
                [
                    new BuiltInPluginDefinition { Id = "agents", DisplayName = "Agents", PluginType = typeof(AgentsPlugin), Factory = static () => new AgentsPlugin() },
                    new BuiltInPluginDefinition { Id = "quiet", DisplayName = "Quiet", PluginType = typeof(QuietPlugin), Factory = static () => new QuietPlugin() },
                ],
            });
            await using var endpoints = new CodeAlta.Agent.Harness.LoopbackHarnessToolEndpoints();
            var types = new CodeAlta.Hosting.PluginModelProviderTypes(endpoints);
            types.Attach(runtime.GetModelProviderTypes);
            types.RegisterOrReplace(new CodeAlta.Agent.ModelProviderRegistry(), new CodeAltaConfigStore(projects.Options), projects.Options.GlobalRoot, includeDisabled: false);
            var presence = new Presence();
            var anotherRunning = false;
            var service = new PluginsService(projects, Epoch, runtime)
            {
                Verifier = presence,
                ProviderTypes = types,
                Sessions = () =>
                [
                    new("s1", null, "With the agent", Running: true, 0, false) { ProviderKey = "agent-one" },
                    new("s2", null, "With the other agent", Running: true, 0, false) { ProviderKey = "AGENT-TWO" },
                    new("s3", null, "Idle with the agent", Running: anotherRunning, 0, false) { ProviderKey = "agent-one" },
                    new("s4", null, "With another provider", Running: true, 0, false) { ProviderKey = "codex" },
                ],
            };

            var agents = service.ProviderSessions(new(Epoch, "Agents"));
            Assert.AreEqual(("ok", 2), (agents.Status, agents.Sessions));
            Assert.AreEqual(0, service.ProviderSessions(new(Epoch, "agents", "Project")).Sessions);
            Assert.AreEqual(0, service.ProviderSessions(new(Epoch, "agents", "Global", "wrong-generation")).Sessions);
            Assert.IsTrue(service.WouldInterrupt(null));
            presence.Reason = "Windows Hello is not available in a Remote Desktop session.";
            var blocked = await service.SetEnabledAsync(new(Epoch, null, "Global", "agents", false), default);
            Assert.AreEqual(("unavailable", presence.Reason), (blocked.Status, blocked.Message),
                "A forged switch cannot dismiss the host-side check when other sessions are running, and surfaces the verifier reason.");
            presence.Available = true;
            presence.DuringChallenge = () => anotherRunning = true;
            Assert.AreEqual("stale", (await service.SetEnabledAsync(new(Epoch, null, "Global", "agents", false), default)).Status,
                "A session that started while confirming the previous set was not reviewed.");
            Assert.AreEqual(3, service.ProviderSessions(new(Epoch, "agents", "BuiltIn")).Sessions);
            CollectionAssert.AreEqual(new[] { "AGENT-TWO", "agent-one" }, agents.Providers.ToArray());
            Assert.AreEqual(("ok", 0), (service.ProviderSessions(new(Epoch, "quiet")).Status, service.ProviderSessions(new(Epoch, "quiet")).Sessions), "A plugin without providers.");
            Assert.AreEqual(0, service.ProviderSessions(new(Epoch, "missing")).Sessions);
            Assert.AreEqual("stale_epoch", service.ProviderSessions(new("other", "agents")).Status);
            Assert.AreEqual("invalid", service.ProviderSessions(new(Epoch, "../agents")).Status);
            Assert.AreEqual("unavailable", new PluginsService(projects, Epoch, runtime).ProviderSessions(new(Epoch, "agents")).Status);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }

    private sealed class Presence : IUserPresenceVerifier
    {
        public bool Available { get; set; }
        public string? Reason { get; set; }
        public UserPresenceResult Answer { get; set; } = UserPresenceResult.Verified;
        public Action? DuringAvailability { get; set; }
        public Action? DuringChallenge { get; set; }
        public int Challenges { get; private set; }

        public ValueTask<UserPresenceAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
        {
            DuringAvailability?.Invoke();
            return ValueTask.FromResult(new UserPresenceAvailability(Available, Available ? null : Reason));
        }

        public ValueTask<UserPresenceResult> VerifyAsync(string message, CancellationToken cancellationToken)
        {
            Challenges++;
            DuringChallenge?.Invoke();
            return ValueTask.FromResult(Answer);
        }
    }

    [TestMethod]
    public async Task GitReviewIsBoundToOwnerConfigRefAndUserPresenceAndCanOnlyBeAppliedOnce()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// one");
        var picture = new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 1, 2, 3 };
        repo.Write("plugin.webp", picture);
        repo.Commit();
        var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = repo.Profile });
        var elsewhere = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo.Profile)!, "elsewhere")).FullName;
        var project = await catalog.UpsertFromPathAsync(elsewhere);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(repo.Options with { GitOverride = repo.Client });
        var verifier = new Presence();
        var service = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier };
        var inspect = new PluginsGitRequest(Epoch, project.Id, "inspect", "Project", Repo: ExternalPluginRepository.Url, Branch: "main");
        Assert.AreEqual("stale_epoch", (await service.GitAsync(inspect with { ExpectedEpoch = "old" }, default)).Status);
        Assert.AreEqual("unavailable", (await service.GitAsync(inspect, default)).Status);
        Assert.IsEmpty(repo.Advertisements);
        Assert.AreEqual(0, verifier.Challenges);
        verifier.Available = true;
        async Task<PluginsGitRequest> Prepare()
        {
            var inspected = await service.GitAsync(inspect, default);
            Assert.AreEqual("ok", inspected.Status, inspected.Reason);
            var candidate = inspected.Candidates!.Single();
            Assert.AreEqual("", candidate.Path);
            var ready = await service.GitAsync(new(Epoch, project.Id, "add", "Project",
                [new("team", Path: "", Target: candidate.Commit)], Token: inspected.Token), default);
            Assert.AreEqual("ok", ready.Status, ready.Reason);
            Assert.AreEqual(candidate.Commit, ready.Review!.Changes.Single().Pin);
            Assert.AreEqual(Path.Combine(elsewhere, ".alta", "config.toml"), ready.Review.Owner);
            var apply = new PluginsGitRequest(Epoch, project.Id, "apply", Token: ready.Review.Token);
            Assert.AreEqual("stale", (await service.GitAsync(apply with { ProjectId = null }, default)).Status);
            return apply;
        }
        var config = Path.Combine(Directory.CreateDirectory(Path.Combine(elsewhere, ".alta")).FullName, "config.toml");
        var changed = await Prepare();
        File.WriteAllText(config, "# Do not lose this edit.\n");
        Assert.AreEqual("stale", (await service.GitAsync(changed, default)).Status);
        Assert.AreEqual("# Do not lose this edit.\n", File.ReadAllText(config));
        var moved = await Prepare();
        verifier.DuringChallenge = () => { repo.Write("plugin.cs", "// two"); repo.Commit(); };
        Assert.AreEqual("stale", (await service.GitAsync(moved, default)).Status);
        verifier.DuringChallenge = null;
        var install = await Prepare();
        var applied = await service.GitAsync(install, default);
        Assert.AreEqual("applied", applied.Status, applied.Reason);
        Assert.AreEqual("NotStarted", applied.Outcomes!.Single().Status);
        var challenges = verifier.Challenges;
        Assert.AreEqual("stale", (await service.GitAsync(install, default)).Status);
        Assert.AreEqual(challenges, verifier.Challenges);
        Assert.IsEmpty(runtime.ActivePlugins);
        var row = (await service.ListAsync(new(Epoch, project.Id), default)).Plugins.Single();
        Assert.AreEqual("Verified", row.Git!.Admission);
        Assert.IsNull(row.Folder);
        Assert.IsNull(row.Path);
        Assert.IsFalse(PluginFolder.TryParse(row.Git.Package, out _));
        var forged = new PluginsPackageRequest(Epoch, project.Id, "Project", row.Id);
        Assert.IsNull((await new PluginFolder(project.Id, row.Id).ResolveAsync(catalog, default)).Root);
        Assert.AreEqual("unknown", (await service.ImageAsync(forged, default)).Status);
        var imageRequest = forged with { Key = row.Git.Key };
        var image = await service.ImageAsync(imageRequest, default);
        Assert.AreEqual("ok", image.Status);
        Assert.AreEqual(row.Image, image.Token);
        CollectionAssert.AreEqual(picture, Convert.FromBase64String(image.Data!));
        Assert.AreEqual("read_only", (await service.DeleteAsync(forged, default)).Status);
        Assert.AreEqual("read_only", (await service.ReloadAsync(forged, default)).Status);
        Assert.AreEqual("// two", (await service.GitAsync(new(Epoch, project.Id, "source", Selection: [new(row.Id, row.Git.Key)], File: "plugin.cs"), default)).Text);
        var original = File.ReadAllText(config);
        var check = new PluginsGitRequest(Epoch, project.Id, "check", Selection: [new(row.Id, row.Git.Key)]);
        Assert.AreEqual("Current", (await service.GitAsync(check, default)).Outcomes!.Single().Status);
        Assert.AreEqual(original, File.ReadAllText(config));

        // A project pin tracks a branch. It must not turn a moving upstream into unconditional consent.
        repo.Write("plugin.cs", "// three");
        var third = repo.Commit();
        Assert.AreEqual("Available", (await service.GitAsync(check, default)).Outcomes!.Single().Status);
        var upgrade = check with { Operation = "upgrade", Selection = [new(row.Id, row.Git.Key, Target: third)] };
        var proposed = await service.GitAsync(upgrade, default);
        Assert.AreEqual("ok", proposed.Status, proposed.Reason);
        Assert.AreEqual(third, proposed.Review!.Changes.Single().Pin);
        repo.Write("plugin.cs", "// four");
        var fourth = repo.Commit();
        Assert.AreEqual("stale", (await service.GitAsync(new(Epoch, project.Id, "apply", Token: proposed.Review.Token), default)).Status);
        Assert.AreEqual(original, File.ReadAllText(config));
        Assert.AreEqual("Available", (await service.GitAsync(check, default)).Outcomes!.Single().Status);
        Assert.AreEqual("stale", (await service.GitAsync(upgrade, default)).Status);
        proposed = await service.GitAsync(upgrade with { Selection = [new(row.Id, row.Git.Key, Target: fourth)] }, default);
        Assert.AreEqual("ok", proposed.Status, proposed.Reason);
        Assert.AreEqual("applied", (await service.GitAsync(new(Epoch, project.Id, "apply", Token: proposed.Review!.Token), default)).Status);
        original = File.ReadAllText(config);
        StringAssert.Contains(original, fourth);
        Assert.AreEqual("unknown", (await service.ImageAsync(imageRequest, default)).Status, "The image belongs to the reviewed generation.");
        Assert.AreEqual("stale", (await service.GitAsync(check, default)).Status);

        // A live review belongs to the calling turn. A sandbox switch during the OS prompt invalidates it.
        var visible = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactive = true;
        var live = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier, ShowReview = visible.TrySetResult };
        var job = live.RequestReviewAsync(new("remove", "caller", project.Id, false, [row.Id], null, false,
            () => Task.FromResult(interactive)), default);
        Assert.AreEqual("caller", await visible.Task.WithinAsync(TestTime.Seconds(5)));
        var pending = (await live.ListAsync(new(Epoch, project.Id), default)).Review!;
        verifier.DuringChallenge = () => interactive = false;
        Assert.AreEqual("stale", (await live.GitAsync(new(Epoch, project.Id, "apply", Token: pending.Token), default)).Status);
        var refused = await job;
        Assert.AreEqual(("stale", true), (refused.Status, refused.ReviewRequested));
        Assert.AreEqual(original, File.ReadAllText(config));

        // A live caller and the review panel receive the same refusal if verification disappears mid-challenge.
        visible = new(TaskCreationOptions.RunContinuationsAsynchronously);
        live = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier, ShowReview = visible.TrySetResult };
        verifier.Reason = "Windows credential services could not be loaded.";
        verifier.DuringChallenge = () => verifier.Available = false;
        verifier.Answer = UserPresenceResult.Unavailable;
        job = live.RequestReviewAsync(new("remove", "caller", project.Id, false, [row.Id], null, false,
            static () => Task.FromResult(true)), default);
        await visible.Task.WithinAsync(TestTime.Seconds(5));
        pending = (await live.ListAsync(new(Epoch, project.Id), default)).Review!;
        var refusal = await live.GitAsync(new(Epoch, project.Id, "apply", Token: pending.Token), default);
        refused = await job.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual(("unavailable", verifier.Reason), (refusal.Status, refusal.Reason));
        Assert.AreEqual(("unavailable", true, verifier.Reason), (refused.Status, refused.ReviewRequested, refused.Reason));
        Assert.AreEqual(original, File.ReadAllText(config));
    }

    [TestMethod]
    public async Task GitBatchReportsBuildFailureWithoutLosingSuccessfulSelection()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("good/plugin.cs", "using CodeAlta.Plugins.Abstractions; [Plugin(\"good\")] public sealed class Good : PluginBase { }");
        repo.Write("bad/plugin.cs", "#error bad");
        repo.Commit();
        var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = repo.Profile });
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(repo.Options with { IsHeadless = true, GitOverride = repo.Client, Frontend = PluginFrontends.Desktop });
        var verifier = new Presence { Available = true };
        var service = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier };
        var inspected = await service.GitAsync(new(Epoch, null, "inspect", "Global", Repo: ExternalPluginRepository.Url), default);
        Assert.AreEqual("ok", inspected.Status);
        var selected = inspected.Candidates!.Select(c => new PluginsGitSelection(c.Path, Path: c.Path, Target: c.Commit)).ToArray();
        Assert.HasCount(2, selected);
        var preview = await service.GitAsync(new(Epoch, null, "add", "Global", selected, inspected.Token), default);
        Assert.AreEqual("ok", preview.Status);
        var applied = await service.GitAsync(new(Epoch, null, "apply", Token: preview.Review!.Token), default);
        Assert.AreEqual("partial", applied.Status, applied.Reason);
        Assert.AreEqual("BuildFailed", applied.Outcomes!.Single(r => r.Id == "bad").Status);
        Assert.AreEqual("Running", applied.Outcomes!.Single(r => r.Id == "good").Status);
        Assert.AreEqual(2, verifier.Challenges, "One contact decision and one confirmation for both folders.");
        Assert.AreEqual("good", new CodeAltaConfigStore(catalog.Options).LoadGlobalPluginSources().Declarations.Single().PackageId);
        var good = (await service.ListAsync(new(Epoch, null), default)).Plugins.Single();
        var check = await service.GitAsync(new(Epoch, null, "check", Selection: [new(good.Id, good.Git!.Key)]), default);
        Assert.AreEqual("Current", check.Outcomes!.Single().Status);
        Assert.AreEqual(PluginUpdateStatus.Current, runtime.LastInventory!.Entries.Single().CachedUpdate,
            "Sandboxed readers see the checked state without touching a file or resolving a foreign project.");
    }

    [TestMethod]
    public async Task InheritedApprovalPreservesTeamDeclarationAndDisablement()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// shared");
        repo.Commit();
        var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = repo.Profile });
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo.Profile)!, "team")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "app"));
        Directory.CreateDirectory(Path.Combine(root, ".alta"));
        File.WriteAllText(ProjectManifest.PathOf(root), "[projects.app]\npath = \"app\"\n");
        await projects.UpsertFromPathAsync(root);
        var project = (await projects.LoadAsync()).Single(p => p.DeclaredKey == "app");
        var config = Path.Combine(root, ".alta", "config.toml");
        var original = $"[plugins.notes]\nenabled = false\n[plugin_sources.notes]\ngit = \"{ExternalPluginRepository.Url}\"\n";
        File.WriteAllText(config, original);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(repo.Options with { GitOverride = repo.Client });
        var presence = new Presence { Available = true };
        var service = new PluginsService(projects, Epoch, runtime) { Verifier = presence };
        var row = (await service.ListAsync(new(Epoch, project.Id), default)).Plugins.Single();
        Assert.AreEqual(("Inherited", config), (row.Scope, row.Git!.Owner));
        Assert.DoesNotContain("remove", row.Git.Actions);
        var approve = new PluginsGitRequest(Epoch, project.Id, "approve", Selection: [new(row.Id, row.Git.Key)]);
        var preview = await service.GitAsync(approve, default);
        Assert.AreEqual("ok", preview.Status, preview.Reason);
        var nearer = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "app", ".alta")).FullName, "config.toml");
        presence.DuringChallenge = () => File.WriteAllText(nearer, original);
        Assert.AreEqual("stale", (await service.GitAsync(new(Epoch, project.Id, "apply", Token: preview.Review!.Token), default)).Status);
        presence.DuringChallenge = null;
        File.Delete(nearer);
        preview = await service.GitAsync(approve, default);
        Assert.AreEqual("ok", preview.Status, preview.Reason);
        Assert.IsFalse(preview.Review!.Changes.Single().EditsConfig);
        Assert.AreEqual("applied", (await service.GitAsync(new(Epoch, project.Id, "apply", Token: preview.Review.Token), default)).Status);
        Assert.AreEqual(original, File.ReadAllText(config));
        var installed = (await service.ListAsync(new(Epoch, project.Id), default)).Plugins.Single();
        Assert.IsFalse(installed.Enabled);
        Assert.AreEqual("Verified", installed.Git!.Admission);
        Assert.IsFalse(File.Exists(Path.Combine(root, "app", ".alta", "config.toml")));
    }

    [TestMethod]
    public async Task GitVerificationAvailabilityAndReasonsAreReportedUpFrontAndThroughRefusals()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// one");
        repo.Commit();
        var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = repo.Profile });
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(repo.Options with { GitOverride = repo.Client });
        const string rdpReason = "Windows Hello is not available in a Remote Desktop session, and Windows credential verification is unavailable: This Windows session is not interactive.";
        var verifier = new Presence { Available = false, Reason = rdpReason };
        var service = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier, ShowReview = static _ => true };

        var listedUnavailable = await service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", listedUnavailable.Status);
        Assert.IsNotNull(listedUnavailable.Verification);
        Assert.IsFalse(listedUnavailable.Verification.Available);
        Assert.AreEqual(rdpReason, listedUnavailable.Verification.Reason);

        var probeUnavailable = await service.GitAsync(new(Epoch, null, "availability"), default);
        Assert.AreEqual(("unavailable", rdpReason), (probeUnavailable.Status, probeUnavailable.Reason));

        var inspectRefused = await service.GitAsync(new(Epoch, null, "inspect", "Global", Repo: ExternalPluginRepository.Url), default);
        Assert.AreEqual(("unavailable", rdpReason), (inspectRefused.Status, inspectRefused.Reason));

        var callerRefused = await service.RequestReviewAsync(new("inspect", "session-1", null, true, [],
            new(ExternalPluginRepository.Url, null, "main", null, null), true, static () => Task.FromResult(true)), default);
        Assert.AreEqual(("unavailable", rdpReason), (callerRefused.Status, callerRefused.Reason));

        verifier.Available = true;
        var listedAvailable = await service.ListAsync(new(Epoch, null), default);
        Assert.IsTrue(listedAvailable.Verification?.Available);
        Assert.IsNull(listedAvailable.Verification?.Reason);
        Assert.AreEqual("ok", (await service.GitAsync(new(Epoch, null, "availability"), default)).Status);

        var inspected = await service.GitAsync(new(Epoch, null, "inspect", "Global", Repo: ExternalPluginRepository.Url), default);
        Assert.AreEqual("ok", inspected.Status);
        var candidate = inspected.Candidates!.Single();

        // Becoming unavailable before PrepareAsync carries the reason.
        verifier.Available = false;
        var prepareRefused = await service.GitAsync(new(Epoch, null, "add", "Global",
            [new("sample", Path: candidate.Path, Target: candidate.Commit)], Token: inspected.Token), default);
        Assert.AreEqual(("unavailable", rdpReason), (prepareRefused.Status, prepareRefused.Reason));

        // Becoming unavailable before FinishAsync ("apply") carries the reason as well.
        verifier.Available = true;
        var preview = await service.GitAsync(new(Epoch, null, "add", "Global",
            [new("sample", Path: candidate.Path, Target: candidate.Commit)], Token: inspected.Token), default);
        Assert.AreEqual("ok", preview.Status);
        verifier.Available = false;
        var applyRefused = await service.GitAsync(new(Epoch, null, "apply", Token: preview.Review!.Token), default);
        Assert.AreEqual(("unavailable", rdpReason), (applyRefused.Status, applyRefused.Reason));

        var inspect = new PluginsGitRequest(Epoch, null, "inspect", "Global", Repo: ExternalPluginRepository.Url);
        verifier.Available = true;
        verifier.Answer = UserPresenceResult.Unavailable;
        verifier.DuringChallenge = () => verifier.Available = false;
        var lost = await service.GitAsync(inspect, default);
        Assert.AreEqual(("unavailable", rdpReason), (lost.Status, lost.Reason));

        verifier.Available = true;
        verifier.Answer = UserPresenceResult.Canceled;
        verifier.DuringChallenge = null;
        Assert.AreEqual("declined", (await service.GitAsync(inspect, default)).Status);
        verifier.DuringAvailability = () => throw new InvalidOperationException(repo.Profile);
        var failure = await service.GitAsync(inspect, default);
        Assert.AreEqual("unavailable", failure.Status);
        Assert.IsNull(failure.Reason, "Do not forward exceptions containing local paths.");

        var challenges = verifier.Challenges;
        using var stop = new CancellationTokenSource();
        verifier.DuringAvailability = stop.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.GitAsync(inspect, stop.Token));
        Assert.AreEqual(challenges, verifier.Challenges, "A canceled probe must not open a prompt.");
        verifier.DuringAvailability = service.CloseReviews;
        Assert.AreEqual("unavailable", (await service.GitAsync(inspect, default)).Status);
        Assert.AreEqual(challenges, verifier.Challenges, "A closed service must not open a prompt.");
    }

    [TestMethod]
    public async Task GitFailure_MapsFileAccessDeniedSeparatelyFromVerificationUnavailable()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("plugin.cs", "// one");
        repo.Commit();
        var catalog = new ProjectCatalog(new CatalogOptions { GlobalRoot = repo.Profile });
        var projectDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo.Profile)!, "locked-project")).FullName;
        var project = await catalog.UpsertFromPathAsync(projectDir);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(repo.Options with { GitOverride = repo.Client });
        var verifier = new Presence { Available = true };
        var service = new PluginsService(catalog, Epoch, runtime) { Verifier = verifier };

        var fileDenied = service.Failure(new UnauthorizedAccessException("Access to the path is denied."));
        Assert.AreEqual(("failed", "AccessDenied"), (fileDenied.Status, fileDenied.Reason));

        var selectionChanged = service.Failure(new UnauthorizedAccessException("External plugin management is not available in this context."), stale: true);
        Assert.AreEqual(("stale", (string?)null), (selectionChanged.Status, selectionChanged.Reason));

        // End-to-end: a real filesystem permission failure reading the project config must not report system verification unavailable.
        var configDir = Directory.CreateDirectory(Path.Combine(projectDir, ".alta")).FullName;
        var configPath = Path.Combine(configDir, "config.toml");
        File.WriteAllText(configPath, "# locked\n");
        var inspect = new PluginsGitRequest(Epoch, project.Id, "inspect", "Project", Repo: ExternalPluginRepository.Url);
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(configPath);
            var acl = file.GetAccessControl(AccessControlSections.Access);
            var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadData, AccessControlType.Deny);
            acl.AddAccessRule(deny);
            file.SetAccessControl(acl);
            try
            {
                var reply = await service.GitAsync(inspect, default);
                if (reply.Status != "ok") Assert.AreEqual(("failed", "AccessDenied"), (reply.Status, reply.Reason));
            }
            finally
            {
                acl.RemoveAccessRuleSpecific(deny);
                file.SetAccessControl(acl);
            }
        }
        else
        {
            var mode = File.GetUnixFileMode(configPath);
            File.SetUnixFileMode(configPath, UnixFileMode.None);
            try
            {
                var reply = await service.GitAsync(inspect, default);
                if (reply.Status != "ok") Assert.AreEqual(("failed", "AccessDenied"), (reply.Status, reply.Reason));
            }
            finally { File.SetUnixFileMode(configPath, mode); }
        }

        // Once the service is closed (CanManage is false), unauthorized management remains unavailable.
        service.CloseReviews();
        var closed = service.Failure(new UnauthorizedAccessException("External plugin management is not available in this context."));
        Assert.AreEqual(("unavailable", (string?)null), (closed.Status, closed.Reason));
    }

    /// <summary>A built-in plugin that contributes nothing.</summary>
    public sealed class QuietPlugin : PluginBase;

    /// <summary>A built-in plugin that gives a provider type.</summary>
    public sealed class AgentsPlugin : PluginBase
    {
        /// <inheritdoc />
        public override IEnumerable<PluginModelProviderContribution> GetModelProviders()
        {
            yield return new PluginModelProviderContribution
            {
                ProviderType = "fake-agent",
                DisplayName = "Fake agent",
                CreateRuntime = static _ => throw new NotSupportedException("Not created in this test."),
            };
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        private Fixture(string root, ProjectCatalog projects, ProjectDescriptor project, string? configuration)
        {
            _root = root;
            Projects = projects;
            Project = project;
            if (configuration is not null) File.WriteAllText(GlobalConfig, configuration);
            var sample = Directory.CreateDirectory(Path.Combine(projects.Options.GlobalRoot, "plugins", "sample-plugin")).FullName;
            File.WriteAllText(Path.Combine(sample, "plugin.cs"), "// A source plugin entry file; the desktop never builds it.\n");
            File.WriteAllText(Path.Combine(sample, "README.md"), "\n# Sample plugin\n\nMore text.\n");
            var local = Directory.CreateDirectory(Path.Combine(project.ProjectPath, ".alta", "plugins", "local-plugin")).FullName;
            File.WriteAllText(Path.Combine(local, "plugin.cs"), "// A project source plugin entry file.\n");
            Trash = new RecordingFileTrash(Path.Combine(root, "trash"));
            Service = new PluginsService(projects, Epoch, trash: Trash);
        }

        public RecordingFileTrash Trash { get; }

        public static async Task<Fixture> CreateAsync(string? configuration)
        {
            var root = Path.Combine(Path.GetTempPath(), "CodeAlta-plugins-" + Guid.NewGuid().ToString("N"));
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName });
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "project")).FullName);
            return new Fixture(root, projects, project, configuration);
        }

        public ProjectCatalog Projects { get; }
        public ProjectDescriptor Project { get; }
        public PluginsService Service { get; }
        public string ProjectPath => Project.ProjectPath;
        public string GlobalConfig => Projects.Options.ConfigPath;
        public string ProjectConfig => Path.Combine(ProjectPath, ".alta", "config.toml");

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
