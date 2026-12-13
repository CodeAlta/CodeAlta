using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

/// <summary>The plugins of the repository of a sub-project, when CodeAlta starts in the folder of the sub-project.</summary>
[TestClass]
public sealed class PluginInheritedRootsTests
{
    [TestMethod]
    public void AHostStartedInASubProject_FindsThePluginsOfItsRepository_ScopedToTheirFolder()
    {
        var repository = Path.Combine(Path.GetTempPath(), "contoso");
        var billing = Path.Combine(repository, "services", "billing");
        var roots = PluginRuntimeManager.BuildRoots(new PluginRuntimeManagerOptions
        {
            GlobalRoot = Path.Combine(Path.GetTempPath(), "alta-home"),
            ProjectContext = new PluginProjectContext { ProjectId = "billing", ProjectPath = billing, InheritedRoots = [repository] },
        });

        Assert.AreEqual(3, roots.Count);
        var inherited = roots[2];
        Assert.AreEqual((Path.Combine(repository, ".alta", "plugins"), PluginScope.Project, repository, true),
            (inherited.RootPath, inherited.Scope, inherited.ProjectPath, inherited.Inherited));
        Assert.IsFalse(roots[1].Inherited, "The project's own folder comes first.");
    }

    [TestMethod]
    public async Task AChildDeclarationReservesItsIdAcrossStartupRefreshAndEveryExplicitOperation()
    {
        using var temp = new TestTempDirectory();
        var repository = Path.Combine(temp.Path, "repo");
        var child = Path.Combine(repository, "app");
        var parentRoot = Directory.CreateDirectory(Path.Combine(repository, ".alta", "plugins", "Notes")).FullName;
        var source = Path.Combine(parentRoot, "plugin.cs");
        File.WriteAllText(source, "not a plugin");
        var settings = Path.Combine(Directory.CreateDirectory(Path.Combine(child, ".alta")).FullName, "config.toml");
        File.WriteAllText(settings, "[plugin_sources.notes]\ngit = \"https://example.org/team/notes\"\n");
        var options = new PluginRuntimeManagerOptions
        {
            GlobalRoot = Path.Combine(temp.Path, "home"),
            ProjectContext = new() { ProjectId = "app", ProjectPath = child, InheritedRoots = [repository] },
        };

        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(options);
        Assert.IsEmpty(startup.BuildResults);
        Assert.IsEmpty(runtime.GetPackages());
        Assert.IsEmpty(await runtime.RefreshPackagesAsync());
        var claim = runtime.GetInventory()!.Entries.Single();
        Assert.AreEqual(child, claim.Declaration!.Owner.Root);
        Assert.IsNull(claim.Package);
        Assert.AreEqual("exists", SourcePluginScaffold.Create(runtime.Roots[1], "NOTES").Error);

        // A setting alone does not reserve the ID. Replace it by a broken declaration after listing.
        File.WriteAllText(settings, "[plugins.notes]\nrequired = true\n");
        var inherited = runtime.GetPackages().Single().Package;
        Assert.IsTrue(inherited.Root.Inherited);
        Assert.AreEqual(repository, inherited.Origin.OwnerRoot);
        File.WriteAllText(settings, "[plugin_sources.NOTES]\nbranch = \"main\"\n");
        Assert.IsNull(runtime.GetInventory()!.Entries.Single().Declaration!.Spec);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(inherited, force: true));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.ReloadPackageAsync(inherited, force: true));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.StopPackageAsync(inherited));
        Assert.IsEmpty(await runtime.RefreshPackagesAsync());
        Assert.IsFalse(File.Exists(Path.Combine(inherited.Root.RootPath, "Directory.Build.props")));
        Assert.IsFalse(Directory.Exists(Path.Combine(options.GlobalRoot, "cache")));
    }

    [TestMethod]
    public async Task TheNearestLocalFolderShadowsAnInheritedDeclarationButNotAnAncestorDisable()
    {
        using var temp = new TestTempDirectory();
        var grandparent = Path.Combine(temp.Path, "outer");
        var parent = Path.Combine(grandparent, "inner");
        var child = Path.Combine(parent, "app");
        string Config(string root) => Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".alta")).FullName, "config.toml");
        File.WriteAllText(Config(grandparent), "[plugin_sources.notes]\ngit = \"https://example.org/team/notes\"\n[plugins.notes]\nenabled = false\n");
        File.WriteAllText(Config(child), "[plugins.NOTES]\nenabled = true\n");
        var local = Directory.CreateDirectory(Path.Combine(parent, ".alta", "plugins", "Notes")).FullName;
        File.WriteAllText(Path.Combine(local, "plugin.cs"), "not built");

        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = Path.Combine(temp.Path, "home"),
            ProjectContext = new() { ProjectId = "app", ProjectPath = child, InheritedRoots = [parent, grandparent] },
            ApprovedGeneration = static (_, _) => throw new AssertFailedException("No lookup of a shadowed declaration."),
        });
        Assert.IsEmpty(startup.BuildResults);
        var status = runtime.GetPackages().Single();
        Assert.IsFalse(status.Enabled);
        Assert.AreEqual(local, status.Package.PackageDirectory);
        Assert.IsTrue(status.Package.Root.Inherited);
        Assert.AreEqual(PluginPackageChange.Disabled, (await runtime.RefreshPackagesAsync()).Single().Change);
        Assert.AreEqual(PluginPackageChange.Disabled, (await runtime.ReloadPackageAsync(status.Package)).Change);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(status.Package));
    }

    [TestMethod]
    public void APackageOfTheProject_WinsOverTheOneOfTheSameIdOfItsRepository()
    {
        var own = new PluginRoot { RootPath = "own", Scope = PluginScope.Project };
        var inherited = new PluginRoot { RootPath = "repository", Scope = PluginScope.Project, Inherited = true };
        SourcePluginPackage Package(string id, PluginRoot root) => new() { PackageId = id, Root = root, PackageDirectory = Path.Combine(root.RootPath, id),
            EntryFilePath = Path.Combine(root.RootPath, id, "plugin.cs") };

        var kept = PluginRuntimeManager.WithoutInheritedShadows([Package("tasks", own), Package("tasks", inherited), Package("board", inherited)]);
        CollectionAssert.AreEqual(new[] { "own", "repository" }, kept.Select(static package => package.Root.RootPath).ToArray());
        CollectionAssert.AreEqual(new[] { "tasks", "board" }, kept.Select(static package => package.PackageId).ToArray());
    }
}
