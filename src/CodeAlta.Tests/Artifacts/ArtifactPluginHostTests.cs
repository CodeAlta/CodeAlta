using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The host that builds the code an artifact carries, with the plugin runtime of a real host.</summary>
[TestClass]
public sealed class ArtifactPluginHostTests
{
    private const string PluginSource = """
        #:include helper.cs
        using System.Text.Json;
        using CodeAlta.Artifacts;
        using CodeAlta.Plugins.Abstractions;

        public sealed class ReportPlugin : PluginBase
        {
            // Slow to stop, and says when it has: beside the folder that is built, not in it.
            public override async ValueTask OnDeactivatingAsync(CancellationToken cancellationToken = default)
            {
                await Task.Delay(300, CancellationToken.None);
                await File.WriteAllTextAsync(Path.Combine(Context.PackageDirectory, "..", "..", "stopped.txt"), "stopped", CancellationToken.None);
            }

            public override IEnumerable<ArtifactOperation> GetArtifactOperations() =>
            [
                new ArtifactOperation
                {
                    Name = "stamp",
                    Description = "Writes a stamp in the artifact.",
                    Handler = async (context, token) =>
                    {
                        await File.WriteAllTextAsync(Path.Combine(context.Folder, "stamp.txt"), Helper.Text, token);
                        return new ArtifactOperationResult { Changed = ["stamp.txt"] };
                    },
                },
            ];

            public override IEnumerable<ArtifactPageHandler> GetArtifactPageHandlers() =>
            [
                new ArtifactPageHandler { Name = "echo", Handler = static (call, _) => new ValueTask<JsonElement?>(call.Input) },
            ];
        }
        """;

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task TheCodeOfAnArtifact_IsBuiltFromACopyOfWhatWasJudged_AndRunsItsOperation()
    {
        using var temp = TestTempDirectory.Create();
        var projectRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var home = Path.Combine(temp.Path, "home");
        await using var host = await CodeAltaHost.CreateAsync(Options(home, projectRoot), CancellationToken.None);
        var folder = Path.Combine(projectRoot, "artifacts", "report");
        await host.Artifacts.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = "Report" }, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "plugin.cs"), PluginSource);
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "helper.cs"), "static class Helper { public const string Text = \"stamped by its own code\"; }\n");
        var staged = Path.Combine(home, "cache", "artifact-plugins");

        // A copy nobody trusted: nothing is prepared, and nothing is built.
        Assert.AreEqual(ArtifactCode.None, await host.Artifacts.GetCodeAsync(folder, ofProject: false, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(staged));

        // In a project: its code is built, from a copy in the cache of the user, and its operation runs.
        var code = await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None);
        if (code.Diagnostics.Any(static problem => problem.Message.Contains("The project file could not be loaded", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Inconclusive("The installed .NET SDK did not accept `dotnet build plugin.cs` file-based builds in this environment.");
        }

        Assert.AreEqual(0, code.Diagnostics.Count, string.Join(Environment.NewLine, code.Diagnostics.Select(static problem => problem.Message)));
        CollectionAssert.AreEqual(new[] { "stamp" }, code.Operations.Select(static operation => operation.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "echo" }, code.PageHandlers.Select(static handler => handler.Name).ToArray());
        var stamped = await host.Artifacts.RunOperationAsync(folder, "stamp", null, null, null, ofProject: true, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "stamp.txt" }, stamped.Changed.ToArray());
        Assert.AreEqual("stamped by its own code", await File.ReadAllTextAsync(Path.Combine(folder, "stamp.txt")));
        var echoed = await host.Artifacts.InvokePageHandlerAsync(folder, "echo", JsonSerializer.SerializeToElement(new { text = "hello" }), ofProject: true, CancellationToken.None);
        Assert.AreEqual("hello", echoed!.Value.GetProperty("text").GetString());

        // The folder of the artifact got no file of a build: what was built is the copy, named by the hash that was judged.
        CollectionAssert.AreEquivalent(new[] { "helper.cs", "plugin.cs" }, Directory.GetFileSystemEntries(Path.Combine(folder, "plugin")).Select(Path.GetFileName).ToArray());
        var manifest = ArtifactService.ReadManifest(folder).Manifest!;
        var stage = Path.Combine(staged, manifest.Id!, ArtifactTrust.Describe(folder, manifest).Hash!);
        Assert.IsTrue(File.Exists(Path.Combine(stage, "plugin", "plugin.cs")) && File.Exists(Path.Combine(stage, "plugin", "helper.cs")));
        Assert.IsTrue((await host.Artifacts.CheckAsync(folder, null, CancellationToken.None)).IsValid);

        // Another CodeAlta of this user waits for this copy at its lock file.
        Assert.IsTrue(File.Exists(stage + ".lock"));
        // The same code again is the code that runs: nothing is built twice.
        Assert.AreSame(code, await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None));
        // What the build left is beside the sources, not among them: the copy is still exactly what was judged.
        CollectionAssert.AreEquivalent(new[] { "helper.cs", "plugin.cs" }, Directory.GetFileSystemEntries(Path.Combine(stage, "plugin")).Select(Path.GetFileName).ToArray());

        // Code that is unloaded stops behind its caller, and a host that stops waits for it.
        var stopped = Path.Combine(staged, manifest.Id!, "stopped.txt");
        host.ArtifactCode.Unload(folder);
        await host.ArtifactCode.DisposeAsync();
        Assert.IsTrue(File.Exists(stopped), "The host stopped before the code it was unloading had.");

        // A copy whose sources are no longer the judged ones is not what is built: it is made again from the artifact.
        await File.WriteAllTextAsync(Path.Combine(stage, "plugin", "helper.cs"), "static class Helper { public const string Text = \"not what was judged\"; }\n");
        await File.WriteAllTextAsync(Path.Combine(stage, "plugin", "added.cs"), "// Nobody judged this file.\n");
        var again = await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None);
        Assert.AreEqual(0, again.Diagnostics.Count, string.Join(Environment.NewLine, again.Diagnostics.Select(static problem => problem.Message)));
        CollectionAssert.AreEquivalent(new[] { "helper.cs", "plugin.cs" }, Directory.GetFileSystemEntries(Path.Combine(stage, "plugin")).Select(Path.GetFileName).ToArray());
        File.Delete(Path.Combine(folder, "stamp.txt"));
        await host.Artifacts.RunOperationAsync(folder, "stamp", null, null, null, ofProject: true, CancellationToken.None);
        Assert.AreEqual("stamped by its own code", await File.ReadAllTextAsync(Path.Combine(folder, "stamp.txt")));

        // Code that fails as it starts brings nothing, says why, and what it had started is stopped.
        var failing = Path.Combine(projectRoot, "artifacts", "failing");
        await host.Artifacts.CreateAsync(new ArtifactCreateRequest { Folder = failing, Type = "page", Title = "Failing" }, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(failing, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(failing, "plugin", "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;

            public sealed class FailingPlugin : PluginBase
            {
                public override ValueTask InitializeAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("No start today.");

                public override async ValueTask DisposeAsync()
                {
                    await File.WriteAllTextAsync(Path.Combine(Context.PackageDirectory, "..", "..", "disposed.txt"), "disposed");
                    await base.DisposeAsync();
                }
            }
            """);
        var notStarted = await host.Artifacts.GetCodeAsync(failing, ofProject: true, CancellationToken.None);
        StringAssert.Contains(notStarted.Diagnostics.Single().Message, "No start today.");
        Assert.IsTrue(File.Exists(Path.Combine(staged, ArtifactService.ReadManifest(failing).Manifest!.Id!, "disposed.txt")), "A plugin that fails as it starts is disposed.");

        // Code that does not build brings nothing, and says why.
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "helper.cs"), "static class Helper { public const string Text = ; }\n");
        var broken = await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None);
        Assert.AreEqual(0, broken.Operations.Count);
        Assert.AreEqual("code.build", broken.Diagnostics[0].Code);
    }

    [TestMethod]
    public async Task WhenPluginsAreTurnedOff_TheCodeOfAnArtifactDoesNotRun()
    {
        using var temp = TestTempDirectory.Create();
        var projectRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        var home = Path.Combine(temp.Path, "home");
        await using var host = await CodeAltaHost.CreateAsync(Options(home, projectRoot, safeMode: true), CancellationToken.None);
        var folder = Path.Combine(temp.Path, "report");
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "Report" } }""");
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<h1>Report</h1>");
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "plugin.cs"),
            PluginSource.Replace("#:include helper.cs\r\n", string.Empty, StringComparison.Ordinal).Replace("#:include helper.cs\n", string.Empty, StringComparison.Ordinal));

        var code = await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None);

        Assert.AreEqual(0, code.Operations.Count);
        StringAssert.Contains(code.Diagnostics.Single().Message, "turned off");
        // Code that asks for a newer CodeAlta than this one is not built, and says so.
        var newer = Path.Combine(temp.Path, "newer");
        Directory.CreateDirectory(Path.Combine(newer, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(newer, "artifact.json"),
            """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0f", "type": "page", "card": { "title": "Newer" }, "plugin": { "minHostApiVersion": "99.0" } }""");
        await File.WriteAllTextAsync(Path.Combine(newer, "index.html"), "<h1>Newer</h1>");
        await File.WriteAllTextAsync(Path.Combine(newer, "plugin", "plugin.cs"), "// code");
        Assert.AreEqual("code.hostVersion", (await host.Artifacts.GetCodeAsync(newer, ofProject: true, CancellationToken.None)).Diagnostics.Single().Code);

        // What did not load is not tried again at every call, and is tried again after a while: a failure may pass.
        Assert.AreSame(code, await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None));
        host.ArtifactCode.RetryFailedAfter = TimeSpan.Zero;
        Assert.AreNotSame(code, await host.Artifacts.GetCodeAsync(folder, ofProject: true, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(home, "cache", "artifact-plugins", "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e")) &&
            Directory.EnumerateFiles(Path.Combine(home, "cache", "artifact-plugins"), "*.dll", SearchOption.AllDirectories).Any(), "Nothing is built.");
    }

    [TestMethod]
    public void WhatAnArtifactBrings_IsItsOperationsAndTheHandlersOfItsPage_AndNothingElse()
    {
        var code = ArtifactPluginHost.Read(new Overreaching());

        CollectionAssert.AreEqual(new[] { "stamp" }, code.Operations.Select(static operation => operation.Name).ToArray());
        Assert.AreEqual(0, code.PageHandlers.Count);
        CollectionAssert.AreEquivalent(new[] { "code.invalid", "code.duplicate", "code.ignored", "code.failed" }, code.Diagnostics.Select(static problem => problem.Code).ToArray());
        StringAssert.Contains(code.Diagnostics.Single(static problem => problem.Code == "code.ignored").Message, "types of artifact");
    }

    private static CodeAltaHostOptions Options(string home, string projectRoot, bool safeMode = false) => new()
    {
        GlobalRoot = home,
        PluginSafeMode = safeMode,
        CurrentProjectPath = projectRoot,
        IsHeadless = true,
        HasInteractiveUi = false,
        RawArguments = ["--headless"],
        PluginBuiltIns =
        [
            new CodeAlta.Plugins.BuiltInPluginDefinition { Id = ArtifactsPlugin.Id, DisplayName = "Artifacts", PluginType = typeof(ArtifactsPlugin), Factory = static () => new ArtifactsPlugin() },
        ],
    };

    // A plugin of an artifact that declares more than an artifact brings, and some of it wrongly.
    private sealed class Overreaching : PluginBase
    {
        private static ArtifactOperation Operation(string name) => new() { Name = name, Description = "Stamps.", Handler = static (_, _) => new(ArtifactOperationResult.None) };

        public override IEnumerable<ArtifactOperation> GetArtifactOperations() => [Operation("stamp"), Operation("Not A Name"), Operation("stamp")];

        public override IEnumerable<ArtifactPageHandler> GetArtifactPageHandlers() => throw new InvalidOperationException("No handler today.");

        public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [PageArtifactType.Contribution];
    }
}
