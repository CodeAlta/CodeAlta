using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>An artifact that leaves (a pack, an export) or arrives (an installation), at the level of the service.</summary>
[TestClass]
public sealed class ArtifactLeavingTests
{
    private const string Secret = "correct-horse-battery-staple";
    private string _root = null!;
    private EchoExporter _exporter = null!;
    private ArtifactService _service = null!;

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-leaving-" + Guid.NewGuid().ToString("N"))).FullName;
        _exporter = new EchoExporter();
        _service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () => [new(PageArtifactType.Contribution, "artifacts")],
            Exporters = () => [new(new ArtifactExporterContribution
            {
                Id = "fixture.echo", DisplayName = "Echo", Description = "Writes what it is told.", FileExtension = ".out", MediaType = "application/octet-stream", Handler = _exporter,
            }, "fixture")],
            KnownSecrets = static () => [Secret],
            // What is about to leave is prepared here, and not where it goes.
            StagingRoot = Path.Combine(_root, "staging"),
        });
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task APack_PutsInItsPlaceTheBytesThatWereScanned_AndNoOthers()
    {
        var folder = await CreateAsync("report");
        File.WriteAllText(Path.Combine(folder, "notes.md"), $"The password is {Secret}.\n");
        var zip = Path.Combine(_root, "out", "report.alta-artifact.zip");

        // A person says yes, and the file changed while they were asked: what would be written is not what was scanned.
        ArtifactSecretConsent tampering = (_, _, _, _) =>
        {
            Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")), "Nothing is written where the zip goes while the person is asked.");
            File.AppendAllText(Directory.GetFiles(Path.Combine(_root, "staging"), "*", SearchOption.AllDirectories).Single(), "more");
            return new(true);
        };
        await Assert.ThrowsExactlyAsync<IOException>(async () => await _service.PackAsync(folder, zip, includeReview: false, tampering, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")), "Nothing is left of a zip that did not leave.");
        Assert.AreEqual(0, Directory.GetFileSystemEntries(Path.Combine(_root, "staging")).Length, "Nor of its preparation.");

        // The same answer for the bytes that were scanned: they are written.
        var packed = await _service.PackAsync(folder, zip, includeReview: false, static (_, _, _, _) => new(true), CancellationToken.None);
        Assert.AreEqual((zip, 1), (packed.Path, packed.Findings.Count));
        Assert.IsTrue(File.Exists(zip));
    }

    [TestMethod]
    public async Task AnExport_IsScannedWhateverItIs_AndAnExporterGetsNothingToWriteWhenNobodyCanAnswer()
    {
        var folder = await CreateAsync("report");

        // What the exporter writes is scanned as a file of its own: a text that starts as a zip does, a real zip, a large file.
        var asZipStarts = await ExportAsync(folder, "a.out", Encoding.UTF8.GetBytes($"PK is how this text starts, and it holds {Secret}.\n"));
        Assert.AreEqual((null, 1), (asZipStarts.Path, asZipStarts.Findings.Count));
        using (var zipped = new MemoryStream())
        {
            using (var archive = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("word/document.xml").Open();
                entry.Write(Encoding.UTF8.GetBytes($"<w:t>{Secret}</w:t>"));
            }

            var document = await ExportAsync(folder, "b.out", zipped.ToArray());
            Assert.AreEqual((null, "word/document.xml"), (document.Path, document.Findings.Single().Path));
        }

        var large = new byte[33 * 1024 * 1024];
        Array.Fill(large, (byte)'\n');
        Encoding.UTF8.GetBytes($"key {Secret}").CopyTo(large.AsSpan(large.Length - 64));
        var beyond = await ExportAsync(folder, "c.out", large);
        Assert.AreEqual((null, 1), (beyond.Path, beyond.Findings.Count));
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, "out")).Any());

        // A zip of more files than a scan reads is not taken for a file without secrets: it says it was not read.
        using (var crowded = new MemoryStream())
        {
            using (var archive = new ZipArchive(crowded, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (var index = 0; index <= new ArtifactArchiveLimits().MaximumEntries; index++) archive.CreateEntry($"part-{index}.txt");
            }

            var unread = await ExportAsync(folder, "f.out", crowded.ToArray());
            Assert.AreEqual((null, "scan-incomplete"), (unread.Path, unread.Findings.Single().Rule));
        }

        // What holds no secret leaves.
        var clean = await ExportAsync(folder, "d.out", "PK and nothing else"u8.ToArray());
        Assert.AreEqual(Path.Combine(_root, "out", "d.out"), clean.Path);

        // A secret in the artifact itself, and nobody to ask: the exporter is not even given the copy.
        File.WriteAllText(Path.Combine(folder, "notes.md"), $"The password is {Secret}.\n");
        var calls = _exporter.Calls;
        var held = await ExportAsync(folder, "e.out", "nothing"u8.ToArray());
        Assert.AreEqual((null, "notes.md", calls), (held.Path, held.Findings.Single().Path, _exporter.Calls));
    }

    [TestMethod]
    public async Task TheNameOfTheFileThatIsWritten_LeavesToo_WhateverTheFileHolds()
    {
        var folder = await CreateAsync("report");

        // A file that holds nothing, and one that holds no secret, under a name that is one: nobody to ask, nothing is
        // written, and the exporter is not even run.
        var (ran, asked) = (_exporter.Calls, _exporter.Asked);
        foreach (var content in new[] { Array.Empty<byte>(), "nothing to hide"u8.ToArray() })
        {
            var named = await ExportAsync(folder, $"{Secret}.out", content);
            Assert.AreEqual((null, ran, asked), (named.Path, _exporter.Calls, _exporter.Asked), "The code of the exporter is given nothing of what does not leave.");
            var finding = named.Findings.Single();
            Assert.AreEqual((ArtifactSecretScanner.NamePath, "known-secret"), (finding.Path, finding.Rule));
            Assert.IsFalse(finding.Preview?.Contains(Secret, StringComparison.Ordinal) ?? false, "A finding shows nothing of the secret.");
        }

        // The zip of an artifact too: its name is one an artifact may have.
        var zip = Path.Combine(_root, "out", $"{Secret}{ArtifactArchive.FileSuffix}");
        var packed = await _service.PackAsync(folder, zip, includeReview: false, consent: null, CancellationToken.None);
        Assert.AreEqual((null, ArtifactSecretScanner.NamePath), (packed.Path, packed.Findings.Single().Path));
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, "out")).Any());

        // Nothing is asked of where the file goes before a person lets its name leave: a file that is there under
        // that name is not looked for, so the answer is the finding, and not that the file exists.
        Directory.CreateDirectory(Path.Combine(_root, "out"));
        File.WriteAllText(zip, "what was there");
        File.WriteAllText(Path.Combine(_root, "out", $"{Secret}.out"), "what was there");
        packed = await _service.PackAsync(folder, zip, includeReview: false, consent: null, CancellationToken.None);
        Assert.AreEqual((null, 1), (packed.Path, packed.Findings.Count));
        Assert.AreEqual(1, (await ExportAsync(folder, $"{Secret}.out", "nothing to hide"u8.ToArray())).Findings.Count);
        // Once the person let it leave, the file that is there is not written over.
        // (The folder takes no new file meanwhile: a copy put beside the file that is there would fail another way.)
        var unix = !OperatingSystem.IsWindows();
        if (unix) File.SetUnixFileMode(Path.Combine(_root, "out"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var there = await Assert.ThrowsExactlyAsync<IOException>(async () => await _service.PackAsync(folder, zip, includeReview: false, static (_, _, _, _) => new(true), CancellationToken.None));
            StringAssert.Contains(there.Message, "exists");
        }
        finally
        {
            if (unix) File.SetUnixFileMode(Path.Combine(_root, "out"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.AreEqual("what was there", File.ReadAllText(zip));
        File.Delete(zip);
        File.Delete(Path.Combine(_root, "out", $"{Secret}.out"));
        // (A name that holds no secret is still told at once that a file is there.)
        File.WriteAllText(Path.Combine(_root, "out", "report.out"), "what was there");
        await Assert.ThrowsExactlyAsync<IOException>(async () => await ExportAsync(folder, "report.out", "nothing to hide"u8.ToArray()));
        File.Delete(Path.Combine(_root, "out", "report.out"));

        // The folders of a zip an exporter writes have names too, and what a zip calls a folder may hold bytes.
        using (var zipped = new MemoryStream())
        {
            using (var archive = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.CreateEntry($"data/{Secret}/");
                using (var entry = archive.CreateEntry("data/clean.txt").Open()) entry.Write("nothing to hide"u8);
                using var hidden = archive.CreateEntry("notes/").Open();
                hidden.Write(Encoding.UTF8.GetBytes($"The password is {Secret}."));
            }

            var foldered = await ExportAsync(folder, "folders.out", zipped.ToArray());
            Assert.IsNull(foldered.Path);
            CollectionAssert.AreEquivalent(new[] { ArtifactSecretScanner.NamePath, "notes/" }, foldered.Findings.Select(static finding => finding.Path).ToArray());
        }

        // The secrets this computer knows are read once for what leaves: its name and its bytes are looked at for the same ones.
        var reads = 0;
        var counting = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () => [new(PageArtifactType.Contribution, "artifacts")],
            Exporters = () => [new(new ArtifactExporterContribution { Id = "fixture.echo", DisplayName = "Echo", Description = "Writes what it is told.", FileExtension = ".out", MediaType = "application/octet-stream", Handler = _exporter }, "fixture")],
            KnownSecrets = () => { reads++; return [Secret]; }, StagingRoot = Path.Combine(_root, "staging"),
        });
        _exporter.Content = "nothing to hide"u8.ToArray();
        await counting.ExportAsync(folder, "fixture.echo", Path.Combine(_root, "out", "once.out"), includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        Assert.AreEqual(1, reads);
        await counting.PackAsync(folder, Path.Combine(_root, "out", "once.alta-artifact.zip"), includeReview: false, consent: null, CancellationToken.None);
        Assert.AreEqual(2, reads);
        File.Delete(Path.Combine(_root, "out", "once.out"));
        File.Delete(Path.Combine(_root, "out", "once.alta-artifact.zip"));

        // A person lets it leave: it is written under that name.
        var confirmed = 0;
        packed = await _service.PackAsync(folder, zip, includeReview: false, (findings, _, _, _) => { confirmed += findings.Count; return new(true); }, CancellationToken.None);
        Assert.AreEqual((zip, 1), (packed.Path, confirmed));
    }

    [TestMethod]
    public async Task AnInstallation_ThatIsRefused_LeavesNothing_AndOneThatSucceedsLeavesTheArtifactAlone()
    {
        var folder = await CreateAsync("report");
        var good = Path.Combine(_root, "out", "report.alta-artifact.zip");
        await _service.PackAsync(folder, good, includeReview: false, consent: null, CancellationToken.None);
        // The zip of something that has a manifest and is no artifact: its page is missing.
        var broken = Path.Combine(_root, "out", "broken.alta-artifact.zip");
        using (var archive = ZipFile.Open(broken, ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry("artifact.json").Open();
            entry.Write(File.ReadAllBytes(Path.Combine(folder, "artifact.json")));
        }

        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var installed = Path.Combine(project, ".alta", "artifacts");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await _service.InstallAsync(broken, Path.Combine(installed, "broken"), CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(project, ".alta")), "The folders made for an installation that is refused go with it.");

        var artifact = await _service.InstallAsync(good, Path.Combine(installed, "report"), CancellationToken.None);
        Assert.AreEqual(Path.Combine(installed, "report"), artifact.Folder);
        CollectionAssert.AreEqual(new[] { "report" }, Directory.GetFileSystemEntries(installed).Select(Path.GetFileName).ToArray(), "Nothing of the preparation is left beside it.");
        Assert.IsTrue(File.Exists(Path.Combine(installed, "report", ArtifactPath.SourceFileName)));
        // A second refusal beside it removes nothing that was there.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await _service.InstallAsync(broken, Path.Combine(installed, "broken"), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await _service.InstallAsync(good, Path.Combine(installed, "report"), CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "report" }, Directory.GetFileSystemEntries(installed).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task NothingLeaves_WhileTheSecretsOfTheComputerCannotBeRead()
    {
        // The key store of the system is locked: what cannot be looked for is not let out, in any way an artifact leaves.
        var locked = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () => [new(PageArtifactType.Contribution, "artifacts")],
            Exporters = () => [new(new ArtifactExporterContribution
            {
                Id = "fixture.echo", DisplayName = "Echo", Description = "Writes what it is told.", FileExtension = ".out", MediaType = "application/octet-stream", Handler = _exporter,
            }, "fixture")],
            // What masks a text reads what it can; what guards what leaves reads everything, or fails.
            KnownSecrets = static () => [],
            SecretsOfWhatLeaves = static () => throw new IOException("The secrets of this computer cannot be read now."),
            Connections = new ArtifactStoreConnections(ArtifactStoreConnections.PathOf(Path.Combine(_root, "home"))),
            StagingRoot = Path.Combine(_root, "staging"),
        });
        var folder = await CreateAsync("report");
        File.WriteAllText(Path.Combine(folder, "notes.md"), $"The password is {Secret}.\n");
        var zip = Path.Combine(_root, "out", "report.alta-artifact.zip");
        var shared = Directory.CreateDirectory(Path.Combine(_root, "shared")).FullName;
        await locked.ConnectStoreAsync(ZipArtifactStore.StoreId, shared, null, CancellationToken.None);
        _exporter.Content = [1, 2, 3];

        await Assert.ThrowsExactlyAsync<IOException>(async () => await locked.PackAsync(folder, zip, includeReview: false, static (_, _, _, _) => new(true), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await locked.ExportAsync(folder, "fixture.echo", Path.Combine(_root, "out", "report.out"), includeReview: false, exportOptions: null,
            static (_, _, _, _) => new(true), projectPath: null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await locked.PushAsync(new ArtifactPushRequest { Folder = folder, Store = ZipArtifactStore.StoreId, LocationId = shared },
            static (_, _, _, _) => new(true), CancellationToken.None));

        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "out")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, "out")).Any(), "Nothing was written.");
        Assert.AreEqual(0, Directory.GetFileSystemEntries(shared).Length, "Nothing was given to the store.");
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "staging")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, "staging")).Any(), "And nothing is left of what was prepared.");
    }

    private async Task<string> CreateAsync(string name)
    {
        var folder = Path.Combine(_root, name);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = name }, CancellationToken.None);
        return folder;
    }

    private ValueTask<ArtifactExportResult> ExportAsync(string folder, string file, byte[] content)
    {
        _exporter.Content = content;
        return _service.ExportAsync(folder, "fixture.echo", Path.Combine(_root, "out", file), includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
    }

    // An exporter that writes what the test tells it, whatever the artifact holds: what an exporter adds of its own.
    private sealed class EchoExporter : IArtifactExporter
    {
        public byte[] Content { get; set; } = [];

        public int Calls { get; private set; }

        /// <summary>Gets how often the exporter was asked whether it can export, which hands it the copy too.</summary>
        public int Asked { get; private set; }

        public bool CanExport(ArtifactTypeContext context)
        {
            Asked++;
            return true;
        }

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            Calls++;
            await output.WriteAsync(Content, cancellationToken);
            return [];
        }
    }
}
