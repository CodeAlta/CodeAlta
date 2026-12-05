using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The libraries an artifact names: what the host has of them, what the artifact carries, and what leaves with it.</summary>
[TestClass]
public sealed class ArtifactLibraryTests
{
    private string _root = null!;
    private string _set = null!;
    private ListingExporter _exporter = null!;
    private ArtifactService _service = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-libraries-" + Guid.NewGuid().ToString("N"))).FullName;
        _set = WriteSet("set", "2.3.1", "// charts 2.3.1");
        _exporter = new ListingExporter();
        _service = ServiceWith(_set);
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void TheSetOfAHost_IsWhatItsManifestSays_OrNothing()
    {
        var set = ArtifactLibrarySet.Load(_set)!;

        CollectionAssert.AreEquivalent(new[] { "charts@2", "tables@1" }, set.Libraries.Keys.ToArray());
        var charts = set.Libraries["charts@2"];
        Assert.AreEqual(("2.3.1", "MIT"), (charts.Version, charts.License));
        CollectionAssert.AreEqual(new[] { "LICENSE", "charts.js", "fonts/a.woff2" }, charts.Files.Keys.ToArray());
        // The hash of a library is the one of its files, as a folder that holds them has it.
        Assert.AreEqual(ArtifactLibraryFiles.Digest(ArtifactLibraryFiles.Read(Path.Combine(_set, "charts@2"))!), charts.Sha256);
        Assert.AreNotEqual(charts.Sha256, set.Libraries["tables@1"].Sha256);

        Assert.IsNull(ArtifactLibrarySet.Load(null));
        Assert.IsNull(ArtifactLibrarySet.Load(Path.Combine(_root, "none")));
        // A manifest that names a file outside its library, a hash that is none, or a folder that is no library, gives no set.
        foreach (var (name, manifest) in new[]
                 {
                     ("outside", """{ "libraries": { "charts@2": { "version": "2.0.0", "files": { "../charts.js": "HASH" } } } }"""),
                     ("hash", """{ "libraries": { "charts@2": { "version": "2.0.0", "files": { "charts.js": "abc" } } } }"""),
                     ("name", """{ "libraries": { "Charts": { "version": "2.0.0", "files": { "charts.js": "HASH" } } } }"""),
                     ("empty", """{ "libraries": { "charts@2": { "version": "2.0.0", "files": { } } } }"""),
                     ("text", "not json"),
                 })
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "bad-" + name)).FullName;
            File.WriteAllText(Path.Combine(folder, ArtifactLibraries.ManifestFileName), manifest.Replace("HASH", new string('a', 64), StringComparison.Ordinal));
            Assert.IsNull(ArtifactLibrarySet.Load(folder), name);
        }

        Assert.IsTrue(ArtifactLibraryFiles.IsId("highlight.js@11") && !ArtifactLibraryFiles.IsId("charts") && !ArtifactLibraryFiles.IsId("charts@2/x") && !ArtifactLibraryFiles.IsId(null));
        Assert.IsNull(ArtifactLibraryFiles.Read(Path.Combine(_set, "none@1")));
    }

    [TestMethod]
    public async Task TheLibrariesAnArtifactNames_AreCopiedIntoIt_AndLockedInItsManifest()
    {
        var folder = await CreateAsync("report", "charts@2", "nope@9");
        var charts = ArtifactLibrarySet.Load(_set)!.Libraries["charts@2"];

        var vendored = await _service.VendorAsync(folder, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "charts@2" }, vendored.Copied.ToArray());
        CollectionAssert.AreEqual(new[] { "nope@9" }, vendored.Missing.ToArray());
        Assert.AreEqual(0, vendored.Carried.Count);
        Assert.AreEqual("// charts 2.3.1", File.ReadAllText(Path.Combine(folder, "vendor", "charts@2", "charts.js")));
        Assert.IsTrue(File.Exists(Path.Combine(folder, "vendor", "charts@2", "fonts", "a.woff2")));
        Assert.IsFalse(Directory.Exists(Path.Combine(folder, "vendor", "nope@9")) || Directory.Exists(Path.Combine(folder, "vendor", "tables@1")), "Only what the artifact names, and the host has.");
        Assert.AreEqual(("charts@2", "2.3.1", charts.Sha256), Lock(vendored.Artifact).Single());
        Assert.AreEqual(ArtifactManifestState.Current, vendored.Artifact.Manifest.State);

        // What it carries is left as it is, and nothing is written when nothing changes.
        var again = await _service.VendorAsync(folder, CancellationToken.None);
        Assert.AreEqual((0, "charts@2", vendored.Artifact.Revision), (again.Copied.Count, again.Carried.Single(), again.Artifact.Revision));
        // A copy that is not the one of the host is the artifact's own: it is locked as it is, known by its major version.
        File.WriteAllText(Path.Combine(folder, "vendor", "charts@2", "charts.js"), "// patched");
        var patched = await _service.VendorAsync(folder, CancellationToken.None);
        var own = ArtifactLibraryFiles.Digest(ArtifactLibraryFiles.Read(Path.Combine(folder, "vendor", "charts@2"))!);
        Assert.AreEqual(("charts@2", "2", own), Lock(patched.Artifact).Single());
        Assert.AreEqual("// patched", File.ReadAllText(Path.Combine(folder, "vendor", "charts@2", "charts.js")));

        // The check names what is nowhere, and only that.
        var check = await _service.CheckAsync(folder, null, CancellationToken.None);
        var missing = check.Problems.Single(static problem => problem.Code == "library.missing");
        StringAssert.Contains(missing.Message, "`nope@9`");
        // An artifact that names no library is left alone.
        var plain = await CreateAsync("plain");
        var nothing = await _service.VendorAsync(plain, CancellationToken.None);
        Assert.AreEqual((0, 0, 0), (nothing.Copied.Count, nothing.Carried.Count, nothing.Missing.Count));
        Assert.IsFalse(Directory.Exists(Path.Combine(plain, "vendor")));
    }

    [TestMethod]
    public async Task ALock_IsWrittenWithTheManifest_AndStaysWhenTheHostHasALaterVersion()
    {
        var folder = await CreateAsync("report", "charts@2");
        var first = ArtifactLibrarySet.Load(_set)!.Libraries["charts@2"];

        // The host writes the manifest: it says which bytes the page loads now.
        var updated = await _service.UpdateCardAsync(folder, static card => card with { Description = "With charts." }, null, null, CancellationToken.None);
        Assert.AreEqual(("charts@2", "2.3.1", first.Sha256), Lock(updated).Single());

        // A later CodeAlta, with a later version of the library: what the page was written against is not rewritten.
        var later = ServiceWith(WriteSet("later", "2.4.0", "// charts 2.4.0"));
        updated = await later.UpdateCardAsync(folder, static card => card with { Description = "Still with charts." }, null, null, CancellationToken.None);
        Assert.AreEqual(("charts@2", "2.3.1", first.Sha256), Lock(updated).Single());
        // The copy it is given is the one the host has, and the lock says so.
        var vendored = await later.VendorAsync(folder, CancellationToken.None);
        Assert.AreEqual("// charts 2.4.0", File.ReadAllText(Path.Combine(folder, "vendor", "charts@2", "charts.js")));
        Assert.AreEqual("2.4.0", Lock(vendored.Artifact).Single().Version);

        // An artifact that names no library any more keeps no lock.
        Declare(folder);
        updated = await later.UpdateCardAsync(folder, static card => card with { Description = "Without." }, null, null, CancellationToken.None);
        Assert.AreEqual(0, Lock(updated).Length);
    }

    [TestMethod]
    public async Task AnArtifact_NamesTheLibrariesItsPageUses_AmongThoseThatAreSomewhere()
    {
        var folder = await CreateAsync("report");

        var named = await _service.UpdateCardAsync(folder, static card => card, null, ["tables@1", "charts@2", "charts@2"], null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "tables@1", "charts@2" }, named.Manifest.Manifest!.Capabilities!.Libraries!.ToArray());
        CollectionAssert.AreEqual(new[] { ("tables@1", "1.0.0"), ("charts@2", "2.3.1") }, Lock(named).Select(static entry => (entry.Name!, entry.Version!)).ToArray());
        // A library that is nowhere is refused, and the answer says what there is.
        var refused = await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.UpdateCardAsync(folder, static card => card, null, ["charts@2", "nope@9"], null, CancellationToken.None));
        StringAssert.Contains(refused.Message, "`nope@9` is no library of this CodeAlta, which has: `charts@2`, `tables@1`.");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.UpdateCardAsync(folder, static card => card, null, ["Charts"], null, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "tables@1", "charts@2" }, (await _service.CheckAsync(folder, null, CancellationToken.None)).Manifest.Manifest!.Capabilities!.Libraries!.ToArray());
        // One the artifact carries itself is its own to name.
        Directory.CreateDirectory(Path.Combine(folder, "vendor", "own@3"));
        File.WriteAllText(Path.Combine(folder, "vendor", "own@3", "own.js"), "// own");
        named = await _service.UpdateCardAsync(folder, static card => card, null, ["own@3"], null, CancellationToken.None);
        Assert.AreEqual(("own@3", "3"), (Lock(named).Single().Name, Lock(named).Single().Version));
        // The card and the labels are changed without a word on the libraries, which stay; none at all removes them.
        named = await _service.UpdateCardAsync(folder, static card => card with { Description = "A report." }, ["finance"], null, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "own@3" }, named.Manifest.Manifest!.Capabilities!.Libraries!.ToArray());
        named = await _service.UpdateCardAsync(folder, static card => card, null, [], null, CancellationToken.None);
        Assert.IsNull(named.Manifest.Manifest!.Capabilities?.Libraries);
        Assert.AreEqual(0, Lock(named).Length);
    }

    [TestMethod]
    public async Task WhatAnArtifactCarriesOfALibrary_IsAFolderOfItsOwn_AndNotWhatASystemLeavesThere()
    {
        var folder = await CreateAsync("report", "charts@2");
        // What a file manager leaves in a folder is no library: the artifact carries nothing yet.
        Directory.CreateDirectory(Path.Combine(folder, "vendor", "charts@2"));
        File.WriteAllText(Path.Combine(folder, "vendor", "charts@2", ".DS_Store"), "junk");
        File.WriteAllText(Path.Combine(folder, "vendor", "charts@2", "Thumbs.db"), "junk");
        Assert.IsFalse(ArtifactLibraryFiles.IsCarried(folder, "charts@2"));
        Assert.IsNull(ArtifactLibraryFiles.ReadCarried(folder, "charts@2"));
        var vendored = await _service.VendorAsync(folder, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "charts@2" }, vendored.Copied.ToArray());
        // And it changes nothing of the hash of a library that is there.
        Assert.AreEqual(ArtifactLibrarySet.Load(_set)!.Libraries["charts@2"].Sha256, ArtifactLibraryFiles.Digest(ArtifactLibraryFiles.ReadCarried(folder, "charts@2")!));

        // A `vendor` that is a link leads outside the artifact: nothing is read through it.
        var linked = await CreateAsync("linked", "charts@2");
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside", "charts@2")).Parent!.FullName;
        File.WriteAllText(Path.Combine(outside, "charts@2", "charts.js"), "// elsewhere");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(linked, "vendor"), outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        Assert.IsFalse(ArtifactLibraryFiles.IsCarried(linked, "charts@2"));
        Assert.IsNull(ArtifactLibraryFiles.ReadCarried(linked, "charts@2"));
        Assert.IsNull(ArtifactContent.ResolveLibrary(linked, "charts@2/charts.js", hostLibraries: null));
        var updated = await _service.UpdateCardAsync(linked, static card => card with { Description = "Linked." }, null, null, CancellationToken.None);
        Assert.AreEqual(ArtifactLibrarySet.Load(_set)!.Libraries["charts@2"].Sha256, Lock(updated).Single().Sha256, "The lock names the library of the host, not what a link leads to.");
        // A folder with more files than a library holds is not read as one.
        var many = Directory.CreateDirectory(Path.Combine(_root, "many")).FullName;
        for (var index = 0; index <= ArtifactLibraryFiles.MaximumFiles; index++) File.WriteAllBytes(Path.Combine(many, $"f{index}.js"), []);
        Assert.ThrowsExactly<InvalidDataException>(() => ArtifactLibraryFiles.Read(many));
    }

    [TestMethod]
    public async Task ASetThatIsNotTheOneItsManifestDescribes_IsNotCopied()
    {
        var folder = await CreateAsync("report", "charts@2");
        var revision = (await _service.CheckAsync(folder, null, CancellationToken.None)).Manifest.Manifest!.Provenance?.UpdatedAt;
        File.WriteAllText(Path.Combine(_set, "charts@2", "charts.js"), "// replaced");

        var refused = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await _service.VendorAsync(folder, CancellationToken.None));

        StringAssert.Contains(refused.Message, "`charts@2`");
        Assert.IsFalse(Directory.Exists(Path.Combine(folder, "vendor")), "The artifact is as it was.");
        Assert.AreEqual(revision, (await _service.CheckAsync(folder, null, CancellationToken.None)).Manifest.Manifest!.Provenance?.UpdatedAt);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await _service.PackAsync(folder, Path.Combine(_root, "out", "report.alta-artifact.zip"), includeReview: false, consent: null, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, "out")).Any());
    }

    [TestMethod]
    public async Task AnArtifactThatLeaves_CarriesTheLibrariesItNames_AndItsFolderIsLeftAsItIs()
    {
        var folder = await CreateAsync("report", "charts@2");
        var before = ArtifactArchive.ContentHash(folder, includeReview: true);
        var zip = Path.Combine(_root, "out", "report.alta-artifact.zip");

        var packed = await _service.PackAsync(folder, zip, includeReview: false, consent: null, CancellationToken.None);

        Assert.AreEqual(zip, packed.Path);
        using (var archive = ZipFile.OpenRead(zip))
        {
            var names = archive.Entries.Select(static entry => entry.FullName).ToArray();
            CollectionAssert.IsSubsetOf(new[] { "artifact.json", "vendor/charts@2/LICENSE", "vendor/charts@2/charts.js", "vendor/charts@2/fonts/a.woff2" }, names);
            Assert.IsFalse(names.Any(static name => name.StartsWith("vendor/tables@1/", StringComparison.Ordinal)));
            CollectionAssert.AreEqual(names.Order(StringComparer.Ordinal).ToArray(), names, "The entries of the zip are in order.");
        }

        Assert.AreEqual(before, ArtifactArchive.ContentHash(folder, includeReview: true), "A pack changes nothing in the folder.");
        Assert.IsFalse(Directory.Exists(Path.Combine(folder, "vendor")));
        // What is unpacked elsewhere shows its page without the set of that CodeAlta.
        var elsewhere = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")] });
        var installed = await elsewhere.InstallAsync(zip, Path.Combine(_root, "installed", "report"), CancellationToken.None);
        Assert.IsNotNull(ArtifactContent.ResolveLibrary(installed.Folder, "charts@2/charts.js", hostLibraries: null));
        Assert.IsFalse((await elsewhere.CheckAsync(installed.Folder, null, CancellationToken.None)).Problems.Any(static problem => problem.Code == "library.missing"));

        // The manifest that leaves says which bytes leave with it, whatever the lock of the folder says: here it was
        // written by a CodeAlta with an earlier version of the library, and the folder is packed by a later one.
        var locked = await _service.UpdateCardAsync(folder, static card => card with { Description = "Locked." }, null, null, CancellationToken.None);
        Assert.AreEqual("2.3.1", Lock(locked).Single().Version);
        var later = ServiceWith(WriteSet("later", "2.4.0", "// charts 2.4.0"));
        var laterZip = Path.Combine(_root, "out", "later.alta-artifact.zip");
        await later.PackAsync(folder, laterZip, includeReview: false, consent: null, CancellationToken.None);
        using (var archive = ZipFile.OpenRead(laterZip))
        {
            using var manifest = JsonDocument.Parse(archive.GetEntry("artifact.json")!.Open());
            var entry = manifest.RootElement.GetProperty("capabilities").GetProperty("libraryLock")[0];
            using var charts = new StreamReader(archive.GetEntry("vendor/charts@2/charts.js")!.Open());
            Assert.AreEqual(("2.4.0", "// charts 2.4.0"), (entry.GetProperty("version").GetString(), charts.ReadToEnd()));
            Assert.AreEqual(ArtifactLibrarySet.Load(Path.Combine(_root, "later"))!.Libraries["charts@2"].Sha256, entry.GetProperty("sha256").GetString());
        }

        Assert.AreEqual("2.3.1", Lock(await _service.UpdateCardAsync(folder, static card => card, null, null, CancellationToken.None)).Single().Version, "The folder keeps its own lock.");

        // An export is made from a copy that carries them too.
        var exported = await _service.ExportAsync(folder, "fixture.listing", Path.Combine(_root, "out", "report.out"), includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        Assert.IsNotNull(exported.Path);
        CollectionAssert.Contains(_exporter.Files.ToArray(), "vendor/charts@2/charts.js");

        // A library that is nowhere keeps the artifact from leaving: what is given to somebody else is whole.
        Declare(folder, "charts@2", "nope@9");
        var refused = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            await _service.PackAsync(folder, Path.Combine(_root, "out", "again.alta-artifact.zip"), includeReview: false, consent: null, CancellationToken.None));
        StringAssert.Contains(refused.Message, "`nope@9`");
        Assert.IsFalse(File.Exists(Path.Combine(_root, "out", "again.alta-artifact.zip")));
        Assert.IsFalse(Directory.EnumerateDirectories(Path.GetTempPath(), "codealta-artifact-pack-*").Any(directory => Directory.GetCreationTimeUtc(directory) > DateTime.UtcNow.AddSeconds(-30)
            && File.Exists(Path.Combine(directory, "artifact.json")) && File.ReadAllText(Path.Combine(directory, "artifact.json")).Contains("nope@9", StringComparison.Ordinal)), "No copy is left behind.");
    }

    private ArtifactService ServiceWith(string set) => new(new ArtifactServiceOptions
    {
        Types = static () => [new(PageArtifactType.Contribution, "artifacts")],
        Exporters = () => [new(new ArtifactExporterContribution
        {
            Id = "fixture.listing", DisplayName = "Listing", Description = "Lists what it is given.", FileExtension = ".out", MediaType = "text/plain", Handler = _exporter,
        }, "fixture")],
        Libraries = ArtifactLibrarySet.Load(set),
    });

    private async Task<string> CreateAsync(string name, params string[] libraries)
    {
        var folder = Path.Combine(_root, name);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = name }, CancellationToken.None);
        if (libraries.Length > 0) Declare(folder, libraries);
        return folder;
    }

    // What a session does when it writes a page that uses a library: it names it in the manifest.
    private static void Declare(string folder, params string[] libraries)
    {
        var path = Path.Combine(folder, ArtifactManifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        manifest["capabilities"] = new JsonObject { ["libraries"] = new JsonArray([.. libraries.Select(static library => (JsonNode?)JsonValue.Create(library))]) };
        File.WriteAllText(path, manifest.ToJsonString());
    }

    private static (string? Name, string? Version, string? Sha256)[] Lock(ArtifactSnapshot artifact)
        => [.. (artifact.Manifest.Manifest!.Capabilities?.LibraryLock ?? []).Select(static entry => (entry.Name, entry.Version, entry.Sha256))];

    // A set as the build of the page writes it: a folder per library, and a manifest with the hash of each file.
    private string WriteSet(string name, string chartsVersion, string charts)
    {
        var set = Path.Combine(_root, name);
        var libraries = new JsonObject();
        foreach (var (id, version, files) in new[]
                 {
                     ("charts@2", chartsVersion, new[] { ("charts.js", charts), ("fonts/a.woff2", "font"), ("LICENSE", "MIT License") }),
                     ("tables@1", "1.0.0", new[] { ("tables.js", "// tables"), ("LICENSE", "MIT License") }),
                 })
        {
            var hashes = new JsonObject();
            foreach (var (path, content) in files)
            {
                var full = Path.Combine(set, id, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
                hashes[path] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(full)));
            }

            libraries[id] = new JsonObject { ["version"] = version, ["license"] = "MIT", ["files"] = hashes };
        }

        File.WriteAllText(Path.Combine(set, ArtifactLibraries.ManifestFileName), new JsonObject { ["libraries"] = libraries }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return set;
    }

    private sealed class ListingExporter : IArtifactExporter
    {
        public IReadOnlyList<string> Files { get; private set; } = [];

        public bool CanExport(ArtifactTypeContext context) => true;

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            Files = ArtifactArchive.ListContent(context.Folder, includeReview: false, []);
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', Files)), cancellationToken);
            return [];
        }
    }
}
