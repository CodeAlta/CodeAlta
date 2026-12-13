using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginInventoryTests
{
    private const string Declaration = "[plugin_sources.notes]\ngit = \"https://example.org/team/notes\"\n";

    [TestMethod]
    public async Task PendingClaimsHaveManagementRowsButNeverDiscoverAnUnapprovedGeneration()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var project = Path.Combine(profile, "project");
        Config(profile, Declaration);
        Config(Path.Combine(project, ".alta"), Declaration + "[plugins.notes]\nrequired = true\n");
        var generation = Generation(profile, "unused");
        var folder = Package(generation);
        Directory.CreateDirectory(Path.Combine(folder, "skills"));
        File.WriteAllText(Path.Combine(folder, "README.md"), "# unapproved");
        using var source = File.Open(Path.Combine(folder, "plugin.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile,
            ProjectContext = new() { ProjectId = "project", ProjectPath = project },
        });

        Assert.IsEmpty(startup.ActivePlugins);
        Assert.IsEmpty(startup.BuildResults);
        Assert.IsEmpty(runtime.GetPackages());
        Assert.IsEmpty(await runtime.RefreshPackagesAsync());
        var inventory = runtime.GetInventory()!;
        Assert.AreEqual(2, inventory.Entries.Count);
        Assert.IsTrue(inventory.Entries.All(entry => entry.Package is null && entry.Origin.Kind == PluginOriginKind.External));
        var entries = new PluginManagementModelBuilder().Build([], inventory);
        CollectionAssert.AreEquivalent(new[] { PluginScope.Global, PluginScope.Project }, entries.Select(entry => entry.Scope).ToArray());
        Assert.IsTrue(entries.All(entry => entry is { State: PluginManagementState.ApprovalRequired, SourcePath: null, ReadmePath: null }
            && !entry.Actions.Contains(PluginManagementActionKind.Rebuild)));
        Assert.IsEmpty(Directory.EnumerateFiles(generation));
        Assert.IsFalse(Directory.Exists(Path.Combine(profile, "cache")));
        Assert.AreEqual("exists", SourcePluginScaffold.Create(runtime.Roots[0], "NOTES").Error);
        Assert.IsFalse(Directory.Exists(runtime.Roots[0].RootPath));
    }

    [TestMethod]
    public async Task ConflictOrBuiltInCollisionIsNotAnAdmissionEvenWithAnInstallation()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var local = Package(Path.Combine(profile, "plugins"), "Notes");
        Config(profile, Declaration + "[plugin_sources.gIT]\ngit = \"https://example.org/team/other\"\n");
        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile,
            BuiltIns = [new() { Id = "git", DisplayName = "Git", PluginType = typeof(Sample), Factory = static () => new Sample() }],
            ApprovedGeneration = static (_, _) => throw new AssertFailedException("No approval lookup for a collision."),
        });

        Assert.IsEmpty(startup.BuildResults);
        Assert.AreEqual(PluginOriginKind.BuiltIn, startup.ActivePlugins.Single().Origin.Kind);
        Assert.IsEmpty(runtime.GetPackages());
        var inventory = runtime.GetInventory()!;
        var message = inventory.Find(PluginScope.Global, "NOTES")!.Diagnostic!.Message;
        StringAssert.Contains(message, local);
        StringAssert.Contains(message, Path.Combine(profile, "config.toml"));
        StringAssert.Contains(inventory.Find(PluginScope.Global, "git")!.Diagnostic!.Message, "built-in");
        Assert.IsTrue(new PluginManagementModelBuilder().Build([], inventory).All(entry => entry.State == PluginManagementState.Failed));
    }

    [TestMethod]
    public void AmbiguousLocalCaseVariantsAreNotExecutable()
    {
        using var temp = new TestTempDirectory();
        var root = Path.Combine(temp.Path, "plugins");
        Package(root);
        if (Directory.Exists(Path.Combine(root, "Notes")))
        {
            Assert.AreEqual("exists", SourcePluginScaffold.Create(PluginRuntimeManager.GetDiscoveryRoots(temp.Path, null).Single(), "Notes").Error);
            return;
        }

        Package(root, "Notes");
        var inventory = PluginInventory.Resolve(new() { GlobalRoot = temp.Path });
        Assert.IsEmpty(inventory.Packages);
        StringAssert.Contains(inventory.Entries.Single().Diagnostic!.Message, "case");
    }

    [TestMethod]
    public async Task ALocalAliasCannotLaunderManagedCode()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var generation = Generation(profile, "one");
        var managed = Package(generation);
        var staging = Path.Combine(profile, "external-plugins", "staging");
        Package(staging);
        var local = Directory.CreateDirectory(Path.Combine(profile, "plugins")).FullName;
        var project = Path.Combine(profile, "project");
        var projectConfig = Directory.CreateDirectory(Path.Combine(project, ".alta")).FullName;
        Config(projectConfig, Declaration);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(local, "alias"), managed);
            Directory.CreateSymbolicLink(Path.Combine(projectConfig, "plugins"), staging);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This computer does not let the test make links.");
        }

        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile,
            ProjectContext = new() { ProjectPath = project },
            ApprovedGeneration = static (_, _) => throw new AssertFailedException("No lookup through an unavailable root."),
        });
        Assert.IsEmpty(startup.BuildResults);
        Assert.IsEmpty(runtime.GetPackages());
        var blocked = runtime.GetInventory()!.Find(PluginScope.Project, "notes");
        Assert.IsTrue(blocked is { Declaration: not null, Package: null, Diagnostic.Severity: PluginDiagnosticSeverity.Error });
        Assert.IsEmpty(await runtime.RefreshPackagesAsync());
        Assert.IsNull(SourcePluginScaffold.Create(runtime.Roots[1], "new-package").Package);
        Assert.IsFalse(Directory.Exists(Path.Combine(staging, "new-package")));
        Assert.IsFalse(File.Exists(Path.Combine(local, "Directory.Build.props")));
    }

    [TestMethod]
    public async Task OnlyTheExactApprovedChildCanBeBuiltAndAStaleOrSubstitutedRequestCannotTouchIt()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        Config(profile, Declaration);
        var path = Generation(profile, "one");
        var other = Generation(profile, "two");
        var folder = Package(path);
        Package(other);
        var generation = "one";
        var options = new PluginRuntimeManagerOptions { GlobalRoot = profile, ApprovedGeneration = (_, _) => generation };
        var first = PluginInventory.Resolve(options).Packages.Single();
        Assert.AreEqual("read_only", SourcePluginScaffold.Create(first.Root, "new-package").Error);
        var sibling = Directory.CreateDirectory(Path.Combine(path, "stray"));
        Assert.IsEmpty(PluginInventory.Resolve(options).Packages);
        sibling.Delete();
        File.Move(Path.Combine(folder, "plugin.cs"), Path.Combine(folder, "Plugin.cs"));
        Assert.IsEmpty(PluginInventory.Resolve(options).Packages);
        generation = "../two";
        Assert.IsEmpty(PluginInventory.Resolve(options).Packages);
        generation = "missing";
        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(options);
        Assert.IsEmpty(startup.BuildResults);
        generation = "two";
        var current = runtime.GetPackages().Single().Package;
        Assert.AreEqual("two", current.Origin.Generation);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(first));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.ReloadPackageAsync(first));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.StopPackageAsync(first));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(current with { EntryFilePath = first.EntryFilePath }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.ReloadPackageAsync(current with { Root = first.Root }));
        Assert.IsEmpty(Directory.EnumerateFiles(path));
        Assert.IsEmpty(Directory.EnumerateFiles(other));
        Assert.IsFalse(Directory.Exists(Path.Combine(profile, "cache")));
    }

    [TestMethod]
    public async Task SafeModeAndConfigLayersApplyAtStartupExplicitBuildAndRefresh()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        Config(profile, "[broken");
        Package(Path.Combine(profile, "plugins"));
        var options = new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile,
            Config = new()
            {
                IgnoreUserConfig = true, ReadOnly = true, Strict = true,
                Overlays = [CodeAltaConfigOverlay.FromAssignment("plugins.notes.enabled=false")],
            },
        };
        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(options);
        Assert.IsEmpty(startup.BuildResults);
        Assert.IsTrue(runtime.GetInventory()!.Config.Succeeded);
        var local = runtime.GetPackages().Single();
        Assert.IsFalse(local.Enabled);
        Assert.AreEqual(PluginPackageChange.Disabled, (await runtime.ReloadPackageAsync(local.Package)).Change);
        Assert.AreEqual(PluginPackageChange.Disabled, (await runtime.RefreshPackagesAsync()).Single().Change);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(local.Package));

        Config(profile, Declaration.Replace("notes", "external", StringComparison.Ordinal));
        await using var safe = new PluginRuntimeManager();
        await safe.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile, SafeMode = true,
            ApprovedGeneration = static (_, _) => throw new AssertFailedException("No external lookup in safe mode."),
        });
        Assert.IsNull(safe.GetInventory()!.Find(PluginScope.Global, "external")!.Package);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await safe.BuildPackageAsync(local.Package));
        Assert.IsFalse(File.Exists(Path.Combine(local.Package.Root.RootPath, "Directory.Build.props")));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task AnInheritedInstallationKeepsItsOriginThroughActivationRefreshAndRevocation()
    {
        using var temp = new TestTempDirectory();
        var profile = PhysicalPath.Resolve(temp.Path);
        var repository = Path.Combine(profile, "repo");
        var child = Path.Combine(repository, "app");
        Config(Path.Combine(repository, ".alta"), Declaration);
        var first = Package(Generation(profile, "one"));
        var second = Package(Generation(profile, "two"));
        File.WriteAllText(Path.Combine(first, "plugin.cs"), SourcePluginScaffold.Source("first", "First", "Test"));
        File.WriteAllText(Path.Combine(second, "plugin.cs"), SourcePluginScaffold.Source("second", "Second", "Test"));
        string? approved = "one";
        var options = new PluginRuntimeManagerOptions
        {
            GlobalRoot = profile, Frontend = PluginFrontends.Desktop, IsHeadless = true,
            ProjectContext = new() { ProjectId = "child", ProjectPath = child, InheritedRoots = [repository] },
            ApprovedGeneration = (root, declaration) => root == profile && declaration.Owner.Root == repository ? approved : null,
        };
        await using var runtime = new PluginRuntimeManager();
        var startup = await runtime.StartAsync(options);
        Assert.IsTrue(startup.BuildResults.Single().Succeeded, startup.BuildResults.Single().StandardOutput);
        var original = runtime.GetPackages().Single().Package;
        Assert.IsTrue(original.Root is { Scope: PluginScope.Project, ProjectId: null, Inherited: true });
        Assert.AreEqual(repository, original.Root.ProjectPath);
        Assert.AreEqual(new PluginOrigin(PluginOriginKind.External, repository, "one"), original.Origin);
        Assert.AreEqual(original.Origin, runtime.ActivePlugins.Single().Origin);
        Assert.AreEqual(original.Origin, runtime.Registry.GetSnapshot().Single().Origin);
        Assert.AreEqual(PluginPackageChange.Unchanged, (await runtime.RefreshPackagesAsync()).Single().Change);

        approved = "two";
        await runtime.RefreshPackagesAsync();
        Assert.AreEqual("plugin:second", runtime.ActivePlugins.Single().Descriptor.RuntimeKey);
        Assert.AreEqual("two", runtime.Registry.GetSnapshot().Single().Origin.Generation);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.StopPackageAsync(original));
        approved = "one";
        await runtime.ReloadPackageAsync(runtime.GetPackages().Single().Package);
        Assert.AreEqual("plugin:first", runtime.ActivePlugins.Single().Descriptor.RuntimeKey);
        Assert.AreEqual("one", runtime.Registry.GetSnapshot().Single().Origin.Generation);
        approved = null;
        Assert.AreEqual(PluginPackageChange.Stopped, (await runtime.RefreshPackagesAsync()).Single().Change);
        Assert.IsEmpty(runtime.Registry.GetSnapshot());
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.IsEmpty(runtime.GetPackages());

        // The same package, built for Desktop, does not run in a CLI host.
        approved = "one";
        await using var cli = new PluginRuntimeManager();
        await cli.StartAsync(options with { Frontend = PluginFrontends.Cli });
        Assert.AreEqual(PluginPackageState.Unsupported, cli.GetPackages().Single().State);
        Assert.IsEmpty(cli.ActivePlugins);
        Assert.IsEmpty(cli.Registry.GetSnapshot());
    }

    private static void Config(string directory, string text)
        => File.WriteAllText(Path.Combine(Directory.CreateDirectory(directory).FullName, "config.toml"), text);

    private static string Generation(string profile, string generation)
        => Path.Combine(profile, "external-plugins", "packages", generation);

    private static string Package(string root, string id = "notes")
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "plugin.cs"), "this should not be built");
        return folder;
    }

    private sealed class Sample : PluginBase;
}
