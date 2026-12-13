namespace CodeAlta.Catalog.Tests;

/// <summary>The configuration of a sub-project: the one of its repository, then its own on top.</summary>
[TestClass]
public sealed class SubProjectConfigTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-subproject-config-" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
    }

    private static void Config(string folder, string toml)
    {
        Directory.CreateDirectory(Path.Combine(folder, ".alta"));
        File.WriteAllText(Path.Combine(folder, ".alta", "config.toml"), toml);
    }

    [TestMethod]
    public void TheSettingsASessionReads_AreThoseOfTheRepositoryUnderItsOwn_WhenTheHostTellsTheInheritedFolders()
    {
        var repository = Path.Combine(_root, "contoso");
        var billing = Directory.CreateDirectory(Path.Combine(repository, "services", "billing")).FullName;
        Config(repository, "[search]\nenabled = false\n\n[chat]\ndefault_provider = \"codex\"\n\n[identity.cli.az]\nenv = { AZURE_CONFIG_DIR = \"~/.azure-contoso\" }\n");
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "alta") };
        var store = new CodeAltaConfigStore(options);
        Assert.IsFalse(store.IsProjectExcludedFromSearch(billing), "without the host, its own file alone");

        options.InheritedProjectRoots = folder => string.Equals(folder, billing, StringComparison.OrdinalIgnoreCase) ? [repository] : [];
        Assert.IsTrue(store.IsProjectExcludedFromSearch(billing), "the repository keeps its sub-projects out of search");
        Assert.AreEqual("codex", store.GetEffectiveDefaultProvider(billing));
        CollectionAssert.AreEqual(new[] { "az" }, store.LoadProjectCliProfiles(billing).Select(static profile => profile.Name).ToArray());

        Config(billing, "[search]\nenabled = true\n\n[chat]\ndefault_provider = \"claude-code\"\n");
        Assert.IsTrue(store.IsProjectExcludedFromSearch(billing), "what the repository turns off stays off");
        Assert.AreEqual("claude-code", store.GetEffectiveDefaultProvider(billing));
        Assert.IsFalse(File.ReadAllText(Path.Combine(billing, ".alta", "config.toml")).Contains("identity", StringComparison.Ordinal), "nothing is written to its file");
    }

    [TestMethod]
    public void AChildOwnsTheWholeSource_EvenWhenInvalid_WithoutUndoingAnAncestorDisable()
    {
        var repository = Path.Combine(_root, "repository");
        var project = Path.Combine(repository, "app");
        Config(repository, """
            [plugin_sources.Deploy]
            git = "https://example.org/repo"
            branch = "main"
            path = "deploy"
            commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            [plugin_sources.kept]
            git = "https://example.org/kept"
            [plugins.Deploy]
            enabled = false
            required = true
            """);
        Config(project, """
            [plugin_sources.deploy]
            git = "https://example.org/other"
            [plugins.deploy]
            enabled = true
            """);
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = _root });
        var result = store.LoadProject(project, [repository]);
        Assert.IsFalse(result.Plugins!["deploy"].Enabled);
        Assert.IsTrue(result.Plugins["deploy"].Required);
        var source = result.PluginSources.Single(entry => entry.PackageId == "deploy");
        Assert.AreEqual(new PluginSourceSpec("https://example.org/other"), source.Spec);
        Assert.AreEqual(project, source.Owner.Root);
        Assert.AreEqual(ScopeKind.Project, source.Owner.Scope);
        Assert.IsFalse(source.Owner.Inherited);
        var inherited = result.PluginSources.Single(entry => entry.PackageId == "kept");
        Assert.IsTrue(inherited.Owner.Inherited);
        Assert.AreEqual(repository, inherited.Owner.Root);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.SavePluginSources(inherited.Owner, [new("kept", null)]));

        Config(project, "[plugin_sources.deploy]\ntag = 'next'\n");
        var broken = store.LoadProject(project, [repository]);
        var invalid = broken.PluginSources.Single(entry => entry.PackageId == "deploy");
        Assert.IsNull(invalid.Spec);
        Assert.Contains("git", invalid.Diagnostic!);
        Assert.AreEqual(Path.Combine(project, ".alta", "config.toml"), invalid.Owner.ConfigPath);
        Assert.AreEqual(inherited, broken.PluginSources.Single(entry => entry.PackageId == "kept"));
        var inspection = store.LoadProject(project, [repository], (_, _) => Assert.Fail());
        Assert.IsNotNull(inspection.Inherited!.PluginSources.Single(entry => entry.PackageId == "Deploy").Spec);
        Assert.AreEqual(invalid, inspection.Local!.PluginSources.Single());
        Assert.AreEqual(invalid, inspection.Effective.PluginSources.Single(entry => entry.PackageId == "deploy"));
    }

    [TestMethod]
    public void StrictReadingChecksEachFileBeforeItCanBeShadowed()
    {
        var repository = Path.Combine(_root, "repo");
        var project = Path.Combine(repository, "child");
        Config(repository, "[plugin_sources.p]\nbranch = 'main'\n");
        Config(project, "[plugin_sources.p]\ngit = 'https://example.org/valid'\n");
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = _root, Config = new() { Strict = true } });
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadProject(project, [repository]));
        Assert.Contains(Path.Combine(repository, ".alta", "config.toml"), failure.Message);
        Assert.Contains("plugin_sources.p", failure.Message);

        Config(repository, "[plugin_sources.p]\ngit = 'https://example.org/parent'\n");
        Config(project, "[plugin_sources.p]\nunknown = 1\n");
        failure = Assert.ThrowsExactly<InvalidDataException>(() => store.LoadProject(project, [repository]));
        Assert.Contains(Path.Combine(project, ".alta", "config.toml"), failure.Message);
        Config(repository, "[bad syntax");
        Assert.ThrowsExactly<InvalidDataException>(() =>
            new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = _root }).LoadProject(project, [repository]));
    }

    [TestMethod]
    public void ASubProjectReadsTheConfigurationOfItsRepository_ItsOwnOnTop_AndWhatTheRepositoryTurnsOffStaysOff()
    {
        var repository = Path.Combine(_root, "contoso");
        var billing = Directory.CreateDirectory(Path.Combine(repository, "services", "billing")).FullName;
        var core = Directory.CreateDirectory(Path.Combine(billing, "core")).FullName;
        Config(repository, "[skills]\ndisabled = [\"legacy\"]\n\n[plugins.jira]\nenabled = false\n\n[plugins.git]\nenabled = true\n\n[review]\nbefore_commit = true\n");
        Config(billing, "[skills]\ndisabled = [\"draft\"]\n");
        Config(core, "[plugins.jira]\nenabled = true\n\n[plugins.git]\nenabled = false\n\n[review]\nbefore_commit = false\n");
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(_root, "alta") });

        var config = store.LoadProject(core, [billing, repository]);
        CollectionAssert.AreEquivalent(new[] { "legacy", "draft" }, config.Skills!.Disabled!.ToArray(), "the skills each folder disables");
        Assert.IsFalse(config.Plugins!["jira"].Enabled, "what the repository turns off stays off");
        Assert.IsFalse(config.Plugins["git"].Enabled, "what the sub-project turns off");
        Assert.IsNull(config.Review, "its own value of a setting wins: `before_commit = false`, the default, which the document leaves out");

        Assert.IsTrue(store.LoadProject(core).Plugins!["jira"].Enabled, "its own file alone, as before");
        Assert.IsTrue(store.LoadProject(core, []).Plugins!["jira"].Enabled, "a project that is no sub-project reads its own file");
        Assert.IsTrue(store.LoadProject(Directory.CreateDirectory(Path.Combine(repository, "apps", "web")).FullName, [repository]).Review!.BeforeCommit,
            "a sub-project without a file of its own has the configuration of its repository");
    }
}
