using System.Text.Json;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginBuildManifestStoreTests
{
    [TestMethod]
    public async Task IncludedSourceFileChangesInvalidateManifest()
    {
        using var temp = new TestTempDirectory();
        var package = CreatePackage(temp.Path);
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");
        await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });

        var firstLookup = await store.TryGetUpToDateManifestAsync(package);
        Assert.IsTrue(firstLookup.IsUpToDate, firstLookup.Reason);

        File.WriteAllText(Path.Combine(package.PackageDirectory, "helper.cs"), "internal static class Helper { public const string Value = \"updated\"; }");
        var secondLookup = await store.TryGetUpToDateManifestAsync(package);

        Assert.IsFalse(secondLookup.IsUpToDate);
        Assert.AreEqual("Source inputs changed.", secondLookup.Reason);
    }

    [TestMethod]
    public async Task GlobIncludesExcludesProjectNameAndRefsInvalidateManifestCorrectly()
    {
        using var temp = new TestTempDirectory();
        var packageDirectory = Path.Combine(temp.Path, "multi");
        var helpersDirectory = Path.Combine(packageDirectory, "helpers", "nested");
        var sharedDirectory = Path.Combine(temp.Path, "shared");
        Directory.CreateDirectory(helpersDirectory);
        Directory.CreateDirectory(sharedDirectory);

        var rootHelper = Path.Combine(packageDirectory, "RootHelper.cs");
        var nestedHelper = Path.Combine(helpersDirectory, "NestedHelper.cs");
        var excludedHelper = Path.Combine(packageDirectory, "helpers", "Draft.cs");
        var projectNamed = Path.Combine(packageDirectory, "plugin.extra.cs");
        var spacedHelper = Path.Combine(packageDirectory, "helpers", "my helper.cs");
        var referencedFile = Path.Combine(sharedDirectory, "shared.cs");
        File.WriteAllText(rootHelper, "internal static class RootHelper { public const string V = \"1\"; }");
        File.WriteAllText(nestedHelper, "internal static class NestedHelper { public const string V = \"1\"; }");
        File.WriteAllText(excludedHelper, "#error excluded");
        File.WriteAllText(projectNamed, "internal static class Extra { public const string V = \"1\"; }");
        File.WriteAllText(spacedHelper, "internal static class Spaced { public const string V = \"1\"; }");
        File.WriteAllText(referencedFile, "public static class SharedLib { public const string V = \"1\"; }");
        File.WriteAllText(Path.Combine(packageDirectory, "plugin.cs"), """
            #:include "**/*.cs"
            #:include "$(MSBuildProjectName).*.cs"
            #:include	"helpers/my helper.cs"
            #:exclude "helpers/Draft.cs"
            #:ref "../shared/shared.cs"
            public sealed class Plugin { }
            """);

        var package = new SourcePluginPackage
        {
            PackageId = "multi",
            Root = new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global },
            PackageDirectory = packageDirectory,
            EntryFilePath = Path.Combine(packageDirectory, "plugin.cs"),
        };
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");

        async Task RecordAsync() => await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });

        await RecordAsync();
        Assert.IsTrue((await store.TryGetUpToDateManifestAsync(package)).IsUpToDate);

        // Editing an excluded file does not invalidate the manifest.
        File.WriteAllText(excludedHelper, "#error still excluded");
        Assert.IsTrue((await store.TryGetUpToDateManifestAsync(package)).IsUpToDate, "editing an excluded file must not invalidate the build manifest");

        // Editing a nested file matched by `**/*.cs` invalidates.
        File.WriteAllText(nestedHelper, "internal static class NestedHelper { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Editing a top-level file matched by `**/*.cs` invalidates.
        File.WriteAllText(rootHelper, "internal static class RootHelper { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Editing a file matched via quoted path with spaces (and tab separator) invalidates.
        File.WriteAllText(spacedHelper, "internal static class Spaced { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Adding a new file matching the glob invalidates.
        var addedHelper = Path.Combine(helpersDirectory, "AddedHelper.cs");
        File.WriteAllText(addedHelper, "internal static class AddedHelper { }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Removing a file matching the glob invalidates.
        File.Delete(addedHelper);
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Editing a `#:ref` file-based library invalidates.
        File.WriteAllText(referencedFile, "public static class SharedLib { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
    }

    [TestMethod]
    public async Task DirectiveOrderProjectNameScopeBackslashRefsAndDynamicExpressionsAreHandledSafely()
    {
        using var temp = new TestTempDirectory();
        var packageDirectory = Path.Combine(temp.Path, "ordered");
        var helpersDirectory = Path.Combine(packageDirectory, "helpers");
        var sharedDirectory = Path.Combine(temp.Path, "shared");
        Directory.CreateDirectory(helpersDirectory);
        Directory.CreateDirectory(sharedDirectory);

        var reincludedFile = Path.Combine(helpersDirectory, "Reincluded.cs");
        var projectNamedFile = Path.Combine(helpersDirectory, "plugin.extra.cs");
        var sharedFile = Path.Combine(sharedDirectory, "Lib.cs");
        File.WriteAllText(reincludedFile, "internal static class Reincluded { public const string V = \"1\"; }");
        File.WriteAllText(projectNamedFile, "internal static class ProjectNamed { public const string V = \"1\"; }");
        File.WriteAllText(sharedFile, "public static class Lib { public const string V = \"1\"; }");

        // `#:include` inside an included file still resolves $(MSBuildProjectName) to the entry project (`plugin`),
        // not the included file's own name (`Bridge`).
        var bridgeFile = Path.Combine(helpersDirectory, "Bridge.cs");
        File.WriteAllText(bridgeFile, "#:include \"$(MSBuildProjectName).extra.cs\"\ninternal static class Bridge { }");

        var entryFile = Path.Combine(packageDirectory, "plugin.cs");
        File.WriteAllText(entryFile, """
            #:include "helpers/**/*.cs"
            #:exclude "helpers/Reincluded.cs"
            #:include "helpers/Reincluded.cs"
            #:ref "..\shared\Lib.cs"
            public sealed class Plugin { }
            """);

        var package = new SourcePluginPackage
        {
            PackageId = "ordered",
            Root = new PluginRoot { RootPath = temp.Path, Scope = PluginScope.Global },
            PackageDirectory = packageDirectory,
            EntryFilePath = entryFile,
        };
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "ordered.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");

        async Task RecordAsync() => await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });

        await RecordAsync();
        Assert.IsTrue((await store.TryGetUpToDateManifestAsync(package)).IsUpToDate);

        // A file excluded and then re-included later must still be tracked.
        File.WriteAllText(reincludedFile, "internal static class Reincluded { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // A file included via $(MSBuildProjectName) inside a helper file must resolve to the entry project name.
        File.WriteAllText(projectNamedFile, "internal static class ProjectNamed { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Backslash-separated #:ref paths must be tracked on Unix as well as Windows.
        File.WriteAllText(sharedFile, "public static class Lib { public const string V = \"2\"; }");
        Assert.AreEqual("Source inputs changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await RecordAsync();

        // Unknown MSBuild expressions decline the cache hit rather than reusing a potentially stale DLL.
        File.WriteAllText(entryFile, """
            #:include "$(CustomIncludeDir)/*.cs"
            public sealed class Plugin { }
            """);
        await RecordAsync();
        var dynamicLookup = await store.TryGetUpToDateManifestAsync(package);
        Assert.IsFalse(dynamicLookup.IsUpToDate);
        Assert.IsNull(PluginBuildManifestStore.ComputeSourceStamp(package));

        // MSBuild percent-escaped paths (such as %20) also decline cache hits and source-stamp shortcuts.
        File.WriteAllText(entryFile, """
            #:include "helpers/my%20helper.cs"
            public sealed class Plugin { }
            """);
        await RecordAsync();
        var escapedLookup = await store.TryGetUpToDateManifestAsync(package);
        Assert.IsFalse(escapedLookup.IsUpToDate);
        Assert.IsNull(PluginBuildManifestStore.ComputeSourceStamp(package));
    }

    [TestMethod]
    public async Task ManifestRecordsFileBasedPackageDirectives()
    {
        using var temp = new TestTempDirectory();
        var package = CreatePackage(temp.Path, "#:package Humanizer@2.14.1\n");
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");
        await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });

        var manifestText = await File.ReadAllTextAsync(store.GetManifestPath(package));
        using var document = JsonDocument.Parse(manifestText);

        Assert.AreEqual("#:package Humanizer@2.14.1", document.RootElement.GetProperty("PackageDirectives")[0].GetString());
    }

    [TestMethod]
    public async Task ManifestInvalidatesWhenGeneratedFilesIdentityOrOutputAssemblyChanges()
    {
        using var temp = new TestTempDirectory();
        var package = CreatePackage(temp.Path);
        await new PluginRootBuildFileGenerator().GenerateAsync(package.Root, CreateBuildFileOptions(temp.Path));
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");
        await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });

        Assert.IsTrue((await store.TryGetUpToDateManifestAsync(package)).IsUpToDate);

        File.AppendAllText(Path.Combine(temp.Path, "Directory.Build.props"), "\n<!-- changed -->");
        Assert.AreEqual("Generated build files changed.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
        await store.WriteManifestAsync(new PluginBuildResult { Package = package, Succeeded = true, OutputAssemblyPath = outputAssemblyPath });

        var codeAltaChanged = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-new", "sdk-test");
        Assert.AreEqual("Build identity changed.", (await codeAltaChanged.TryGetUpToDateManifestAsync(package)).Reason);

        File.Delete(outputAssemblyPath);
        Assert.AreEqual("Output assembly does not exist.", (await store.TryGetUpToDateManifestAsync(package)).Reason);
    }

    [TestMethod]
    public async Task ForceRebuildBypassesUpToDateManifestFastPath()
    {
        using var temp = new TestTempDirectory();
        var package = CreatePackage(temp.Path);
        var outputAssemblyPath = Path.Combine(temp.Path, "cache", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        File.WriteAllText(outputAssemblyPath, "not a real assembly");
        var store = new PluginBuildManifestStore(Path.Combine(temp.Path, "manifest-cache"), "codealta-test", "sdk-test");
        await store.WriteManifestAsync(new PluginBuildResult
        {
            Package = package,
            Succeeded = true,
            OutputAssemblyPath = outputAssemblyPath,
        });
        Assert.IsTrue((await store.TryGetUpToDateManifestAsync(package)).IsUpToDate);

        //CodeAltaPluginRuntimeStartup.RegisterMsBuildDefaults();
        var result = await new PluginBuildService(store).BuildAsync(new PluginBuildRequest { Package = package, ForceRebuild = true });

        Assert.IsFalse(result.IsUpToDate);
    }

    private static SourcePluginPackage CreatePackage(string rootPath, string entryPrefix = "")
    {
        var packageDirectory = Path.Combine(rootPath, "hello");
        Directory.CreateDirectory(packageDirectory);
        File.WriteAllText(Path.Combine(packageDirectory, "helper.cs"), "internal static class Helper { public const string Value = \"initial\"; }");
        File.WriteAllText(Path.Combine(packageDirectory, "plugin.cs"), entryPrefix + "#:include helper.cs\npublic sealed class Plugin { }");
        return new SourcePluginPackage
        {
            PackageId = "hello",
            Root = new PluginRoot { RootPath = rootPath, Scope = PluginScope.Global },
            PackageDirectory = packageDirectory,
            EntryFilePath = Path.Combine(packageDirectory, "plugin.cs"),
        };
    }

    private static PluginRootBuildFileOptions CreateBuildFileOptions(string codeAltaExeFolder)
        => new()
        {
            CodeAltaExeFolder = codeAltaExeFolder,
            GlobalJsonContent = """
{
  "sdk": {
    "version": "11.0.100",
    "rollForward": "latestMinor",
    "allowPrerelease": false
  }
}
""",
        };
}
