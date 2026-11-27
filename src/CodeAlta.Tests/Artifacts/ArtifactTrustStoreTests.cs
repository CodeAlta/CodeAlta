using System.Text.Json;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactTrustStoreTests
{
    private string _root = null!;
    private string _file = null!;
    private ArtifactTrustStore _store = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        // Without a link in its path: a record names the folder the disk has.
        _root = CodeAlta.Core.IO.PhysicalPath.Resolve(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-trust-" + Guid.NewGuid().ToString("N"))).FullName);
        _file = ArtifactTrustStore.PathOf(Path.Combine(_root, "home"));
        _store = new ArtifactTrustStore(_file);
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ATrust_IsGivenToOneCopyAndToItsCodeAsItIs()
    {
        var folder = Artifact("installed", "// code");
        Assert.AreEqual(Path.Combine(_root, "home", "artifacts", "trust.json"), _file);
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(folder));
        Assert.IsFalse(File.Exists(_file), "Reading the state writes nothing.");

        var record = await _store.TrustAsync(folder, Subject(folder), "artifact-1");

        Assert.AreEqual((folder, Subject(folder).Hash, "artifact-1"), (record.Folder, record.Hash, record.ArtifactId));
        Assert.AreEqual(ArtifactTrustState.Trusted, State(folder));
        Assert.AreEqual(ArtifactTrustState.Trusted, new ArtifactTrustStore(_file).StateOf(folder + Path.DirectorySeparatorChar, Subject(folder), ofProject: false), "Another CodeAlta reads the same record.");

        // The page changes: the trust holds. One byte of the code, or one more thing asked for: it does not.
        File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Changed</h1>");
        Assert.AreEqual(ArtifactTrustState.Trusted, State(folder));
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code.");
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(folder));
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        Assert.AreEqual(ArtifactTrustState.Trusted, State(folder), "The same bytes again are what was trusted.");
        var asking = Manifest() with { Capabilities = new ArtifactCapabilities { Network = ["https://cdn.example.com"] } };
        Assert.AreEqual(ArtifactTrustState.Untrusted, _store.StateOf(folder, ArtifactTrust.Describe(folder, asking), ofProject: false));

        // The same code in another folder is another copy: nobody trusted it there.
        var copy = Artifact("copy", "// code");
        Assert.AreEqual(Subject(folder).Hash, Subject(copy).Hash);
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(copy));

        // A new trust of a copy replaces the one it had; taking it back leaves the others.
        await _store.TrustAsync(copy, Subject(copy), null);
        File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// newer code");
        await _store.TrustAsync(folder, Subject(folder), "artifact-1");
        Assert.AreEqual(2, _store.List().Count);
        Assert.IsTrue(await _store.RevokeAsync(folder));
        Assert.IsFalse(await _store.RevokeAsync(folder));
        Assert.AreEqual((ArtifactTrustState.Untrusted, ArtifactTrustState.Trusted), (State(folder), State(copy)));
    }

    [TestMethod]
    public async Task WhatNeedsNoTrust_WhatAProjectHolds_AndWhatCannotBeTrusted_AreToldApart()
    {
        var page = Path.Combine(_root, "page");
        Directory.CreateDirectory(page);
        Assert.AreEqual(ArtifactTrustState.NotNeeded, State(page));
        Assert.AreEqual(ArtifactTrustState.NotNeeded, _store.StateOf(page, Subject(page), ofProject: true));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _store.TrustAsync(page, Subject(page), null));

        // In a folder of a project, the code is trusted as the project is, and nothing is recorded for it.
        var ofProject = Artifact("of-project", "// code");
        Assert.AreEqual(ArtifactTrustState.Project, _store.StateOf(ofProject, Subject(ofProject), ofProject: true));
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(ofProject));

        // Code that would build more than its folder is refused wherever it is, and no trust is recorded for it.
        var reaching = Artifact("reaching", "#:include ../../secrets.cs\n// code");
        Assert.IsFalse(Subject(reaching).CanBeTrusted);
        Assert.AreEqual(ArtifactTrustState.Refused, State(reaching));
        Assert.AreEqual(ArtifactTrustState.Refused, _store.StateOf(reaching, Subject(reaching), ofProject: true));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _store.TrustAsync(reaching, Subject(reaching), null));
        Assert.IsFalse(File.Exists(_file));
    }

    [TestMethod]
    public async Task AFileThatCannotBeRead_TrustsNothing_AndTheOneOfANewerVersionIsNotWrittenOver()
    {
        var folder = Artifact("installed", "// code");
        await _store.TrustAsync(folder, Subject(folder), "artifact-1");
        using (var written = JsonDocument.Parse(File.ReadAllBytes(_file)))
        {
            Assert.AreEqual(ArtifactTrustStore.CurrentSchemaVersion, written.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.AreEqual(Subject(folder).Hash, written.RootElement.GetProperty("trusted")[0].GetProperty("hash").GetString());
        }

        // Damaged: nothing is trusted, and taking a trust back, which finds none, leaves the file as it is.
        File.WriteAllText(_file, "{ not json");
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(folder));
        Assert.AreEqual(0, _store.List().Count);
        Assert.IsFalse(await _store.RevokeAsync(folder));
        Assert.AreEqual("{ not json", File.ReadAllText(_file));
        // The next trust writes a file that reads again, and keeps the damaged one beside it: what it held is not lost.
        await _store.TrustAsync(folder, Subject(folder), "artifact-1");
        Assert.AreEqual(ArtifactTrustState.Trusted, State(folder));
        Assert.AreEqual("{ not json", File.ReadAllText(Directory.GetFiles(Path.GetDirectoryName(_file)!, "trust.json.damaged-*").Single()));

        // What a later version added to a record, or to the file, is kept when this one writes it again.
        var json = File.ReadAllText(_file).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"note\": \"kept\"", StringComparison.Ordinal);
        File.WriteAllText(_file, json);
        var other = Artifact("other", "// other code");
        await _store.TrustAsync(other, Subject(other), null);
        StringAssert.Contains(File.ReadAllText(_file), "\"note\": \"kept\"");

        // Written by a newer CodeAlta: this one trusts nothing of it, and changes nothing of it.
        var newer = File.ReadAllText(_file).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal);
        File.WriteAllText(_file, newer);
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(folder));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _store.TrustAsync(folder, Subject(folder), null));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _store.RevokeAsync(folder));
        Assert.AreEqual(newer, File.ReadAllText(_file));
    }

    [TestMethod]
    public async Task ATrust_IsForTheFolderTheDiskNames_HoweverItsPathIsWritten()
    {
        var folder = Artifact("Installed-Here", "// code");
        var otherwise = Path.Combine(_root, "installed-here");
        // Where the system finds a folder whatever the case of its letters, both paths name this folder; elsewhere
        // the second names no folder, and a folder of that name would be another one.
        var sameFolder = Directory.Exists(otherwise);

        var record = await _store.TrustAsync(otherwise, Subject(folder), null);

        Assert.AreEqual(sameFolder ? folder : otherwise, record.Folder, "The record names the folder as the disk spells it.");
        Assert.AreEqual(sameFolder ? ArtifactTrustState.Trusted : ArtifactTrustState.Untrusted, State(folder));
        Assert.AreEqual(sameFolder ? ArtifactTrustState.Trusted : ArtifactTrustState.Untrusted, _store.StateOf(folder.ToUpperInvariant(), Subject(folder), ofProject: false));
        Assert.AreEqual(ArtifactTrustState.Trusted, _store.StateOf(otherwise, Subject(folder), ofProject: false));
        Assert.AreEqual(sameFolder, await _store.RevokeAsync(folder));
        Assert.AreEqual(sameFolder ? 0 : 1, _store.List().Count);
    }

    [TestMethod]
    public async Task ATrust_IsForTheFolderALinkLeadsTo_ByWhicheverPathItIsNamed()
    {
        var folder = Artifact("installed", "// code");
        var link = Path.Combine(_root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        var record = await _store.TrustAsync(link, Subject(folder), null);

        // One folder, one record: the origin of its page is made of the same path.
        Assert.AreEqual(folder, record.Folder);
        Assert.AreEqual(ArtifactTrustState.Trusted, State(folder));
        Assert.AreEqual(ArtifactTrustState.Trusted, _store.StateOf(link, Subject(folder), ofProject: false));
        Assert.IsTrue(await _store.RevokeAsync(link));
        Assert.AreEqual(ArtifactTrustState.Untrusted, State(folder));
    }

    [TestMethod]
    public async Task TwoCodeAlta_ThatTrustAtTheSameTime_BothKeepTheirRecord()
    {
        var folders = Enumerable.Range(0, 12).Select(index => Artifact($"installed-{index}", $"// code {index}")).ToArray();

        // Each with a store of its own, as two processes have: the lock file orders them.
        await Task.WhenAll(folders.Select(folder => Task.Run(async () => await new ArtifactTrustStore(_file).TrustAsync(folder, Subject(folder), null))));

        Assert.AreEqual(folders.Length, _store.List().Count);
        foreach (var folder in folders) Assert.AreEqual(ArtifactTrustState.Trusted, State(folder), folder);
    }

    private ArtifactTrustState State(string folder) => _store.StateOf(folder, Subject(folder), ofProject: false);

    private static ArtifactTrustSubject Subject(string folder) => ArtifactTrust.Describe(folder, Manifest());

    private static ArtifactManifest Manifest() => new() { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Card = new ArtifactCard { Title = "A page" } };

    // An artifact folder with a page and, when given, the source of a plugin.
    private string Artifact(string name, string? plugin)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Page</h1>");
        if (plugin is not null)
        {
            Directory.CreateDirectory(Path.Combine(folder, "plugin"));
            File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), plugin);
        }

        return folder;
    }
}
