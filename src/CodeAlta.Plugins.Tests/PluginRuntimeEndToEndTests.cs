using System.Reflection;
using System.Runtime.CompilerServices;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginRuntimeEndToEndTests
{
    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task EnabledSourcePluginBuildsLoadsActivatesAndDeactivates()
    {
        //CodeAltaPluginRuntimeStartup.RegisterMsBuildDefaults();
        using var temp = new TestTempDirectory();
        var root = new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global };
        CopySample("hello-command", Path.Combine(temp.Path, "hello-command"));
        var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, new PluginRootBuildFileOptions
        {
            CodeAltaExeFolder = AppContext.BaseDirectory,
            GlobalJsonContent = """
{
  "sdk": {
    "version": "11.0.100",
    "rollForward": "latestMinor",
    "allowPrerelease": false
  }
}
""",
            PackageVersions = LoadPluginPackageVersions(),
        });
        Assert.IsTrue(generation.Succeeded, string.Join(Environment.NewLine, generation.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var package = new SourcePluginDiscoveryService().Discover(root).Single();
        var buildResult = await new PluginBuildService(new PluginBuildManifestStore(Path.Combine(temp.Path, ".cache"), "codealta-test", "sdk-test"))
            .BuildAsync(new PluginBuildRequest { Package = package, ForceRebuild = true });
        AssertIfFileBasedBuildIsUnsupported(buildResult);

        Assert.IsTrue(buildResult.Succeeded, BuildFailureMessage(buildResult));

        var registry = new PluginContributionRegistry();
        var activePlugin = await LoadAndActivateAsync(buildResult, package, registry, temp.Path);
        AssertHelloContribution(registry);

        var deactivationDiagnostics = await activePlugin.DeactivateAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, deactivationDiagnostics.Count, string.Join(Environment.NewLine, deactivationDiagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual(0, registry.GetSnapshot().Count);
        Assert.AreEqual(PluginRuntimeState.Unloaded, activePlugin.State);
    }

    [TestMethod]
    public void ConfigDisabledSourcePluginIsNotBuiltByEnablementPolicy()
    {
        using var temp = new TestTempDirectory();
        var packageDirectory = Path.Combine(temp.Path, "disabled");
        Directory.CreateDirectory(packageDirectory);
        File.WriteAllText(Path.Combine(packageDirectory, "plugin.cs"), "public sealed class Plugin { }");
        var package = new SourcePluginDiscoveryService()
            .Discover(new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global })
            .Single();
        var config = new CodeAlta.Catalog.CodeAltaConfigDocument
        {
            Plugins = new Dictionary<string, CodeAlta.Catalog.CodeAltaPluginSettingsDocument>
            {
                ["disabled"] = new() { Enabled = false },
            },
        };

        var enablement = new PluginRuntimeConfigResolver().ResolveSourcePlugin(package, config);

        Assert.IsFalse(enablement.Enabled);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task SourcePluginCanReloadAndUnloadRepeatedly()
    {
        //CodeAltaPluginRuntimeStartup.RegisterMsBuildDefaults();
        using var temp = new TestTempDirectory();
        var (package, buildResult) = await BuildHelloCommandSampleAsync(temp);

        for (var i = 0; i < 2; i++)
        {
            var registry = new PluginContributionRegistry();
            var activePlugin = await LoadAndActivateAsync(buildResult, package, registry, temp.Path);
            AssertHelloContribution(registry);

            var diagnostics = await activePlugin.DeactivateAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(0, diagnostics.Count, string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message)));
            Assert.AreEqual(0, registry.GetSnapshot().Count);
            Assert.AreEqual(PluginRuntimeState.Unloaded, activePlugin.State);
        }
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task SourcePluginThatSubscribesToItsSettingsCanUnload()
    {
        using var temp = new TestTempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "settings"));
        File.WriteAllText(Path.Combine(folder.FullName, "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;

            [Plugin("settings")]
            public sealed class SettingsPlugin : PluginBase
            {
                public override ValueTask OnActivatedAsync(CancellationToken cancellationToken = default)
                {
                    Services.Settings.Changed += (_, change) => Services.Settings.GetValue(change.Key);
                    return ValueTask.CompletedTask;
                }
            }
            """);
        var (package, build) = await BuildSourceAsync(temp);
        var plugin = await LoadAndActivateAsync(build, package, new PluginContributionRegistry(), temp.Path);
        var diagnostics = await plugin.DeactivateAsync(TestTime.Seconds(5));
        Assert.AreEqual(0, diagnostics.Count, string.Join(Environment.NewLine, diagnostics.Select(static item => item.Message)));
        Assert.AreEqual(PluginRuntimeState.Unloaded, plugin.State);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task PrivatePackageDependencyBuildsLoadsAndExecutesThroughEnableDynamicLoading()
    {
        //CodeAltaPluginRuntimeStartup.RegisterMsBuildDefaults();
        using var temp = new TestTempDirectory();
        var (package, buildResult) = await BuildSampleAsync(temp, "package-reference");
        var registry = new PluginContributionRegistry();
        var activePlugin = await LoadAndActivateAsync(buildResult, package, registry, temp.Path);
        var adapter = new PluginContributionAdapterService(registry);

        var (result, diagnostics) = await ExecuteSingleCommandAsync(registry, adapter, activePlugin);

        Assert.AreEqual(PluginCommandDisposition.Handled, result.Disposition);
        Assert.AreEqual("Humanizer says: Sample plugin", result.UserMessage);
        Assert.AreEqual(0, diagnostics.Count, string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message)));
        var deactivationDiagnostics = await activePlugin.DeactivateAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, deactivationDiagnostics.Count, string.Join(Environment.NewLine, deactivationDiagnostics.Select(static diagnostic => diagnostic.Message)));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task SourcePluginKeepsItsTablesInTheApplicationDatabase()
    {
        using var temp = new TestTempDirectory();
        var root = new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global };
        var packageDirectory = Path.Combine(temp.Path, "notes-db");
        Directory.CreateDirectory(packageDirectory);
        File.WriteAllText(Path.Combine(packageDirectory, "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;
            using Microsoft.Data.Sqlite;

            [Plugin("notes-db", DisplayName = "Notes DB")]
            public sealed class NotesDbPlugin : PluginBase
            {
                public override async ValueTask OnActivatedAsync(CancellationToken cancellationToken = default)
                {
                    var database = Context.Services.Database;
                    await database.MigrateAsync(1, async (connection, from, to, token) =>
                    {
                        await using var command = connection.CreateCommand();
                        command.CommandText = $"CREATE TABLE {database.TablePrefix}notes (id INTEGER PRIMARY KEY, text TEXT);";
                        await command.ExecuteNonQueryAsync(token);
                    }, cancellationToken);
                    await database.WriteAsync(async (connection, token) =>
                    {
                        await using var command = connection.CreateCommand();
                        command.CommandText = $"INSERT INTO {database.TablePrefix}notes (text) VALUES ($text);";
                        command.Parameters.AddWithValue("$text", "written by a source plugin");
                        await command.ExecuteNonQueryAsync(token);
                    }, cancellationToken);
                }
            }
            """);
        var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, new PluginRootBuildFileOptions
        {
            CodeAltaExeFolder = AppContext.BaseDirectory,
            GlobalJsonContent = """
            {
              "sdk": { "version": "11.0.100", "rollForward": "latestMinor", "allowPrerelease": false }
            }
            """,
            PackageVersions = LoadPluginPackageVersions(),
        });
        Assert.IsTrue(generation.Succeeded, string.Join(Environment.NewLine, generation.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var package = new SourcePluginDiscoveryService().Discover(root).Single();
        var buildResult = await new PluginBuildService(new PluginBuildManifestStore(Path.Combine(temp.Path, ".cache"), "codealta-test", "sdk-test"))
            .BuildAsync(new PluginBuildRequest { Package = package, ForceRebuild = true });
        AssertIfFileBasedBuildIsUnsupported(buildResult);
        Assert.IsTrue(buildResult.Succeeded, BuildFailureMessage(buildResult));
        await using var application = new CodeAlta.Catalog.ApplicationDatabase(new CodeAlta.Catalog.ApplicationDatabaseOptions
        {
            DatabasePath = Path.Combine(temp.Path, "data", "alta.sqlite3"),
        });

        var loadResult = new PluginAssemblyLoader().Load(buildResult);
        Assert.IsTrue(loadResult.Succeeded, string.Join(Environment.NewLine, loadResult.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var discoveredType = new PluginTypeDiscoveryService().Discover(loadResult).Single();
        var activation = await new PluginRuntimeActivator(new PluginContributionRegistry()).ActivateAsync(
            discoveredType,
            package,
            loadResult.LoadContext,
            new PluginActivationOptions { HostInfo = CreateHostInfo(temp.Path), ApplicationDatabase = application });

        Assert.IsTrue(activation.Succeeded, string.Join(Environment.NewLine, activation.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var prefix = PluginDatabase.CreateTablePrefix(discoveredType.Descriptor.RuntimeKey);
        var text = await application.ReadAsync("test", async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT text FROM {prefix}notes;";
            return (string?)await command.ExecuteScalarAsync(token);
        });
        Assert.AreEqual("written by a source plugin", text);
        Assert.AreEqual(1, await application.GetVersionAsync(PluginDatabase.GetOwner(discoveredType.Descriptor.RuntimeKey)));
        await activation.ActivePlugin!.DeactivateAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet11FileBuild")]
    public async Task MultiFileSourcePluginBuildsWithGlobsExcludesAndRuntimeAsync()
    {
        using var temp = new TestTempDirectory();
        var (package, buildResult) = await BuildSampleAsync(temp, "multi-file");

        Assert.AreEqual(0, buildResult.Diagnostics.Count(static diagnostic => diagnostic.Severity == PluginDiagnosticSeverity.Warning),
            "Multi-file plugin must build cleanly without CA2266 or other warnings: " + BuildFailureMessage(buildResult));

        var registry = new PluginContributionRegistry();
        var activePlugin = await LoadAndActivateAsync(buildResult, package, registry, temp.Path);
        try
        {
            var adapter = new PluginContributionAdapterService(registry);
            var (result, diagnostics) = await ExecuteSingleCommandAsync(registry, adapter, activePlugin);

            Assert.AreEqual(PluginCommandDisposition.Handled, result.Disposition);
            Assert.AreEqual("Hello from multi-file plugin on CodeAlta.Tests.", result.UserMessage);
            Assert.AreEqual(0, diagnostics.Count, string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message)));

            // Verify .NET 11 Runtime Async is active in both the dynamically built plugin and CodeAlta itself.
            // Inspect plugin reflection metadata in a non-inlined helper so Debug JIT does not keep the plugin ALC rooted through finally.
            AssertPluginRuntimeAsync(activePlugin);

            var hostMethod = typeof(PluginBuildService).GetMethod(nameof(PluginBuildService.BuildAsync), BindingFlags.Public | BindingFlags.Instance);
            Assert.IsNotNull(hostMethod);
            Assert.IsTrue((hostMethod.MethodImplementationFlags & MethodImplAttributes.Async) != 0,
                $"Expected Runtime Async on CodeAlta.Plugins method, got {hostMethod.MethodImplementationFlags}.");
            Assert.IsNull(hostMethod.GetCustomAttribute<AsyncStateMachineAttribute>());
        }
        finally
        {
            var deactivationDiagnostics = await activePlugin.DeactivateAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, deactivationDiagnostics.Count, string.Join(Environment.NewLine, deactivationDiagnostics.Select(static diagnostic => diagnostic.Message)));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertPluginRuntimeAsync(ActivePluginInstance activePlugin)
    {
        Assert.IsNotNull(activePlugin.Instance);
        var formatterType = activePlugin.Instance.GetType().Assembly.GetType("MultiFileFormatter");
        Assert.IsNotNull(formatterType);
        var formatMethod = formatterType.GetMethod("FormatGreetingAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.IsNotNull(formatMethod);
        Assert.IsTrue((formatMethod.MethodImplementationFlags & MethodImplAttributes.Async) != 0,
            $"Expected Runtime Async on plugin method, got {formatMethod.MethodImplementationFlags}.");
        Assert.IsNull(formatMethod.GetCustomAttribute<AsyncStateMachineAttribute>());
    }

    [TestMethod]
    [TestCategory("RequiresDotNet11FileBuild")]
    public async Task RefSourcePluginUnderSamePluginRootBuildsAndLoadsEntryAssembly()
    {
        using var temp = new TestTempDirectory();
        var pluginRoot = Path.Combine(temp.Path, "plugins");
        var sharedDirectory = Path.Combine(pluginRoot, "shared");
        var packageDirectory = Path.Combine(pluginRoot, "ref-demo");
        Directory.CreateDirectory(sharedDirectory);
        Directory.CreateDirectory(packageDirectory);

        File.WriteAllText(Path.Combine(sharedDirectory, "SharedHelper.cs"), """
            public static class SharedRefHelper
            {
                public static async Task<string> BuildMessageAsync(string hostName)
                {
                    await Task.Yield();
                    return $"Hello from #:ref library on {hostName}.";
                }
            }
            """);
        var entryFile = Path.Combine(packageDirectory, "plugin.cs");
        File.WriteAllText(entryFile, """
            #:ref ../shared/SharedHelper.cs
            using CodeAlta.Plugins.Abstractions;

            [Plugin("ref-demo", DisplayName = "Ref Demo", Description = "Runs a command backed by a #:ref C# library under the same plugin root.")]
            public sealed class RefDemoPlugin : PluginBase
            {
                public override IEnumerable<PluginCommandContribution> GetCommands()
                {
                    var hostName = Context.Host.ApplicationName;
                    yield return Command.Prompt("ref-hello", "Runs a command backed by a #:ref C# library under the same plugin root.", async (_, _) =>
                    {
                        var message = await SharedRefHelper.BuildMessageAsync(hostName);
                        return PluginCommandResult.Message(message);
                    });
                }
            }
            """);

        var root = new PluginRoot { RootPath = pluginRoot, Scope = PluginScope.Global };
        var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, new PluginRootBuildFileOptions
        {
            CodeAltaExeFolder = AppContext.BaseDirectory,
            GlobalJsonContent = DefaultGlobalJsonContent,
            PackageVersions = LoadPluginPackageVersions(),
        });
        Assert.IsTrue(generation.Succeeded, string.Join(Environment.NewLine, generation.Diagnostics.Select(static diagnostic => diagnostic.Message)));

        var package = new SourcePluginPackage
        {
            PackageId = "ref-demo",
            Root = root,
            PackageDirectory = packageDirectory,
            EntryFilePath = entryFile,
        };

        var buildService = new PluginBuildService();
        var buildResult = await buildService.BuildAsync(new PluginBuildRequest { Package = package });
        Assert.IsTrue(buildResult.Succeeded, BuildFailureMessage(buildResult));
        Assert.IsNotNull(buildResult.OutputAssemblyPath);
        Assert.IsTrue(File.Exists(buildResult.OutputAssemblyPath));
        StringAssert.EndsWith(buildResult.OutputAssemblyPath, "plugin.dll");

        var registry = new PluginContributionRegistry();
        var activePlugin = await LoadAndActivateAsync(buildResult, package, registry, temp.Path);
        try
        {
            var adapter = new PluginContributionAdapterService(registry);
            var (result, diagnostics) = await ExecuteSingleCommandAsync(registry, adapter, activePlugin);
            Assert.AreEqual(PluginCommandDisposition.Handled, result.Disposition);
            Assert.AreEqual("Hello from #:ref library on CodeAlta.Tests.", result.UserMessage);
            Assert.AreEqual(0, diagnostics.Count, string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.Message)));
        }
        finally
        {
            var deactivationDiagnostics = await activePlugin.DeactivateAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, deactivationDiagnostics.Count, string.Join(Environment.NewLine, deactivationDiagnostics.Select(static diagnostic => diagnostic.Message)));
        }
    }

    private static string BuildFailureMessage(PluginBuildResult buildResult)
        => string.Join(Environment.NewLine,
            buildResult.RuntimeDiagnostics.Select(static diagnostic => diagnostic.Message)
                .Concat(buildResult.Diagnostics.Select(static diagnostic => diagnostic.Message))
                .Concat([buildResult.StandardOutput, buildResult.StandardError]));

    private static async Task<(PluginCommandResult Result, IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics)> ExecuteSingleCommandAsync(
        PluginContributionRegistry registry,
        PluginContributionAdapterService adapter,
        ActivePluginInstance activePlugin)
    {
        var command = (PluginCommandContribution)registry.GetSnapshot().Single(static registration => registration.Contribution is PluginCommandContribution).Contribution;
        return await adapter.ExecuteCommandAsync([activePlugin], command);
    }

    private static async Task<(SourcePluginPackage Package, PluginBuildResult BuildResult)> BuildHelloCommandSampleAsync(TestTempDirectory temp)
        => await BuildSampleAsync(temp, "hello-command");

    private static async Task<(SourcePluginPackage Package, PluginBuildResult BuildResult)> BuildSampleAsync(TestTempDirectory temp, string sampleName)
    {
        CopySample(sampleName, Path.Combine(temp.Path, sampleName));
        return await BuildSourceAsync(temp);
    }

    private static async Task<(SourcePluginPackage Package, PluginBuildResult BuildResult)> BuildSourceAsync(TestTempDirectory temp)
    {
        var root = new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global };
        var generation = await new PluginRootBuildFileGenerator().GenerateAsync(root, new PluginRootBuildFileOptions
        {
            CodeAltaExeFolder = AppContext.BaseDirectory,
            GlobalJsonContent = DefaultGlobalJsonContent,
            PackageVersions = LoadPluginPackageVersions(),
        });
        Assert.IsTrue(generation.Succeeded, string.Join(Environment.NewLine, generation.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var package = new SourcePluginDiscoveryService().Discover(root).Single();
        var buildResult = await new PluginBuildService(new PluginBuildManifestStore(Path.Combine(temp.Path, ".cache"), "codealta-test", "sdk-test"))
            .BuildAsync(new PluginBuildRequest { Package = package, ForceRebuild = true });

        AssertIfFileBasedBuildIsUnsupported(buildResult);
        Assert.IsTrue(buildResult.Succeeded, BuildFailureMessage(buildResult));
        return (package, buildResult);
    }

    private static void AssertIfFileBasedBuildIsUnsupported(PluginBuildResult buildResult)
    {
        if (!buildResult.Succeeded && BuildFailureMessage(buildResult).Contains("The project file could not be loaded", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Inconclusive("The installed .NET SDK did not accept `dotnet build plugin.cs` file-based builds in this environment.");
        }
    }

    private const string DefaultGlobalJsonContent = """
{
  "sdk": {
    "version": "11.0.100",
    "rollForward": "latestMinor",
    "allowPrerelease": false
  }
}
""";

    private static async Task<ActivePluginInstance> LoadAndActivateAsync(
        PluginBuildResult buildResult,
        SourcePluginPackage package,
        PluginContributionRegistry registry,
        string tempPath)
    {
        var loadResult = new PluginAssemblyLoader().Load(buildResult);
        Assert.IsTrue(loadResult.Succeeded, string.Join(Environment.NewLine, loadResult.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var discoveredType = new PluginTypeDiscoveryService().Discover(loadResult).Single();
        var activationResult = await new PluginRuntimeActivator(registry).ActivateAsync(
            discoveredType,
            package,
            loadResult.LoadContext,
            new PluginActivationOptions { HostInfo = CreateHostInfo(tempPath) });

        Assert.IsTrue(activationResult.Succeeded, string.Join(Environment.NewLine, activationResult.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.IsNotNull(activationResult.ActivePlugin);
        return activationResult.ActivePlugin;
    }

    private static void AssertHelloContribution(PluginContributionRegistry registry)
    {
        var snapshot = registry.GetSnapshot();
        Assert.AreEqual(1, snapshot.Count);
        Assert.AreEqual("hello", snapshot[0].Handle.NaturalName);
    }

    private static PluginHostInfo CreateHostInfo(string tempPath)
        => new()
        {
            ApplicationName = "CodeAlta.Tests",
            Version = "1.0.0",
            HostApiVersion = "1.0.0",
            UserDataDirectory = tempPath,
            IsHeadless = true,
        };

    private static IReadOnlyList<PluginPackageVersion> LoadPluginPackageVersions()
        => PluginPackageVersionProvider.ExtractPluginPackageVersionsFromFile(PluginTestPaths.DirectoryPackagesPropsPath);

    private static void CopySample(string sampleName, string destination)
    {
        var source = Path.Combine(GetSampleRoot(), sampleName);
        Directory.CreateDirectory(destination);
        foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var targetFile = Path.Combine(destination, Path.GetRelativePath(source, sourceFile));
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(sourceFile, targetFile, overwrite: true);
        }
    }

    private static string GetSampleRoot()
    {
        var sampleRoot = PluginTestPaths.PluginRuntimeSampleRoot;
        if (Directory.Exists(sampleRoot))
        {
            return sampleRoot;
        }

        throw new DirectoryNotFoundException("Could not find built-in plugin runtime sample folders.");
    }
}
