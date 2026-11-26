using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// When the code an artifact carries runs: the service decides, and the host that would build it is asked only then.
/// </summary>
[TestClass]
public sealed class ArtifactCodeTests
{
    private string _root = null!;
    private ArtifactTrustStore _trust = null!;
    private RecordingCodeHost _host = null!;
    private ArtifactService _service = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-code-" + Guid.NewGuid().ToString("N")));
        _trust = new ArtifactTrustStore(ArtifactTrustStore.PathOf(Path.Combine(_root, "home")));
        _host = new RecordingCodeHost();
        _service = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")], Trust = _trust, Code = _host });
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task TheCodeOfAnArtifact_RunsInAProject_AndOutsideOneOnlyOnceAPersonTrustedIt()
    {
        var folder = await CreateAsync("report", "// code");

        // A copy from outside, which nobody trusted: nothing of its code is built, and it has no operation of its own.
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(folder, ofProject: false, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: false, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await _service.InvokePageHandlerAsync(folder, "echo", null, ofProject: false, CancellationToken.None));
        Assert.AreEqual(0, _host.Loads.Count, "The code of an artifact nobody trusted is never handed to a build.");
        Assert.IsFalse(File.Exists(Path.Combine(folder, "stamp.txt")));

        // The same folder in a project is trusted as the project is: its operation runs as one of its type does.
        var stamped = await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: true, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "stamp.txt" }, stamped.Changed.ToArray());
        Assert.AreEqual("stamped", File.ReadAllText(Path.Combine(folder, "stamp.txt")));
        Assert.AreEqual(folder, _host.Loads.Single().Folder);
        Assert.AreEqual(ArtifactTrust.Describe(folder, ArtifactService.ReadManifest(folder).Manifest!).Hash, _host.Loads.Single().Subject.Hash, "What is built is what was judged.");
        var echoed = await _service.InvokePageHandlerAsync(folder, "echo", JsonSerializer.SerializeToElement(new { text = "hello" }), ofProject: true, CancellationToken.None);
        Assert.AreEqual("hello", echoed!.Value.GetProperty("text").GetString());
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(async () => await _service.InvokePageHandlerAsync(folder, "none", null, ofProject: true, CancellationToken.None));
        // An operation of the type is still one of the type, and needs no code.
        var loads = _host.Loads.Count;
        await _service.RunOperationAsync(folder, "write-file", JsonSerializer.SerializeToElement(new { path = "notes.md", content = "# Notes" }), null, null, ofProject: false, CancellationToken.None);
        Assert.AreEqual(loads, _host.Loads.Count);

        // Outside a project, a person trusts this code as it is: it runs. One byte of it changes: it stops, and nothing is built.
        File.Delete(Path.Combine(folder, "stamp.txt"));
        await _trust.TrustAsync(folder, ArtifactTrust.Describe(folder, ArtifactService.ReadManifest(folder).Manifest!), null);
        await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: false, CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(folder, "stamp.txt")));
        loads = _host.Loads.Count;
        _host.Unloads.Clear();
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// other code");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: false, CancellationToken.None));
        Assert.AreEqual(loads, _host.Loads.Count);
        CollectionAssert.Contains(_host.Unloads, folder, "Code that is no longer trusted is stopped.");

        // Code that would build more than its folder runs nowhere, not even in a project.
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "#:include ../../outside.cs\n// code");
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(folder, ofProject: true, CancellationToken.None));
        Assert.AreEqual(loads, _host.Loads.Count);

        // A call that may start no program runs an operation of the type, and never one of the code: nothing is built for it.
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        loads = _host.Loads.Count;
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: true, allowCode: false, CancellationToken.None));
        Assert.AreEqual(loads, _host.Loads.Count);
        await _service.RunOperationAsync(folder, "write-file", JsonSerializer.SerializeToElement(new { path = "more.md", content = "# More" }), null, null, ofProject: true, allowCode: false, CancellationToken.None);

        // A manifest that is not valid is no ground to trust anything on: the code does not run, even in a project.
        var manifest = File.ReadAllText(Path.Combine(folder, "artifact.json"));
        File.WriteAllText(Path.Combine(folder, "artifact.json"), manifest.Replace("\"type\": \"page\"", "\"type\": \"Not A Type\"", StringComparison.Ordinal));
        Assert.AreEqual(ArtifactManifestState.Invalid, ArtifactService.ReadManifest(folder).State);
        Assert.AreEqual(ArtifactTrustState.Untrusted, _service.GetTrust(folder, ofProject: true).State);
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(folder, ofProject: true, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await _service.InvokePageHandlerAsync(folder, "echo", null, ofProject: true, CancellationToken.None));
        Assert.AreEqual(loads, _host.Loads.Count);
        File.WriteAllText(Path.Combine(folder, "artifact.json"), manifest);

        // Code that did not build says why, where the operation it would bring is asked for.
        _host.Diagnostics = [new("code.build", "plugin.cs(3): a name is missing.")];
        var failed = await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.RunOperationAsync(folder, "stamp", null, null, null, ofProject: true, CancellationToken.None));
        StringAssert.Contains(failed.Message, "plugin.cs(3): a name is missing.");
        _host.Diagnostics = null;

        // An artifact that goes takes its code with it.
        _host.Unloads.Clear();
        await _service.DeleteAsync(folder, CancellationToken.None);
        CollectionAssert.Contains(_host.Unloads, folder);
    }

    [TestMethod]
    public async Task AnArtifactWithoutCode_AndAHostThatRunsNone_BuildNothing()
    {
        var page = await CreateAsync("page", plugin: null);
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(page, ofProject: true, CancellationToken.None));
        Assert.AreEqual(0, _host.Loads.Count);

        // Files beside the code without the source that is built (the chrome of an editor alone) are nothing to build.
        var chrome = await CreateAsync("chrome", plugin: null);
        Directory.CreateDirectory(Path.Combine(chrome, "plugin"));
        File.WriteAllText(Path.Combine(chrome, "plugin", "editor.js"), "// chrome");
        Assert.AreEqual(ArtifactTrustState.Project, _service.GetTrust(chrome, ofProject: true).State);
        Assert.AreEqual(ArtifactCode.None, await _service.GetCodeAsync(chrome, ofProject: true, CancellationToken.None));
        Assert.AreEqual(0, _host.Loads.Count);

        // A host without a build (a command-line run that starts no program) has the operations of the types only.
        var coded = await CreateAsync("coded", "// code");
        var plain = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")] });
        Assert.AreEqual(ArtifactCode.None, await plain.GetCodeAsync(coded, ofProject: true, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await plain.RunOperationAsync(coded, "stamp", null, null, null, ofProject: true, CancellationToken.None));
    }

    private async Task<string> CreateAsync(string name, string? plugin)
    {
        var folder = Path.Combine(_root, name);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = name }, CancellationToken.None);
        if (plugin is not null)
        {
            Directory.CreateDirectory(Path.Combine(folder, "plugin"));
            File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), plugin);
        }

        return folder;
    }

    // Stands for the host that builds the code of an artifact: it records what it is asked, and brings one operation
    // and one handler of a page.
    private sealed class RecordingCodeHost : IArtifactCodeHost
    {
        public List<ArtifactCodeRequest> Loads { get; } = [];

        public List<string> Unloads { get; } = [];

        /// <summary>When set, the code did not build: it brings nothing, and says this.</summary>
        public IReadOnlyList<ArtifactProblem>? Diagnostics { get; set; }

        public ValueTask<ArtifactCode> LoadAsync(ArtifactCodeRequest request, CancellationToken cancellationToken)
        {
            Loads.Add(request);
            if (Diagnostics is { } diagnostics) return new(new ArtifactCode([], [], diagnostics));
            return new(new ArtifactCode(
                [new ArtifactOperation
                {
                    Name = "stamp",
                    Description = "Writes a stamp in the artifact.",
                    Handler = static async (context, token) =>
                    {
                        await File.WriteAllTextAsync(Path.Combine(context.Folder, "stamp.txt"), "stamped", token);
                        return new ArtifactOperationResult { Changed = ["stamp.txt"] };
                    },
                }],
                [new ArtifactPageHandler { Name = "echo", Handler = static (call, _) => new(call.Input) }],
                []));
        }

        public void Unload(string folder) => Unloads.Add(folder);
    }
}
