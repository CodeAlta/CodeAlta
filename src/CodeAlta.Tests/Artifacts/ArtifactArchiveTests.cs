using System.IO.Compression;
using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactArchiveTests
{
    private const string Manifest = """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "acme.deck", "card": { "title": "A deck" } }""";

    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-archive-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void AFolder_IsPackedAndUnpackedToTheSameFiles_AlsoThoseOnlyItsTypeKnows()
    {
        // No plugin of the type `acme.deck` exists here: the files it owns travel all the same.
        var folder = Folder("deck",
            ("artifact.json", Manifest), ("index.html", "<h1>Deck</h1>"), ("slides.json", """{ "slides": [1, 2] }"""), ("DESIGN.md", "# Tokens"),
            ("slides/01 intro.html", "<section>Intro</section>"), ("card/icon.svg", "<svg/>"), ("design-system/tokens.json", "{}"),
            ("review/comments.json", """{ "schemaVersion": 1, "threads": [] }"""), ("review/brief.md", "For the board."),
            (".source.json", """{ "store": "zip" }"""), (".DS_Store", "noise"), ("assets/.DS_Store", "noise"));
        File.WriteAllBytes(Path.Combine(folder, "assets", "logo.bin"), [0, 1, 2, 255, 254, 13, 10]);

        using var zip = new MemoryStream();
        var packed = ArtifactArchive.Pack(folder, zip, includeReview: true);
        Assert.IsTrue(packed.Succeeded, string.Join("; ", packed.Problems));
        Assert.AreEqual(10, packed.Files);

        zip.Position = 0;
        var target = Path.Combine(_root, "unpacked");
        var unpacked = ArtifactArchive.Unpack(zip, target);
        Assert.IsTrue(unpacked.Succeeded, string.Join("; ", unpacked.Problems));
        Assert.AreEqual(packed.Bytes, unpacked.Bytes);

        var expected = FilesOf(folder).Where(static path => path is not ".source.json" && !path.EndsWith(".DS_Store", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEqual(expected, FilesOf(target), "What the host keeps beside an artifact and what a system adds are no part of it; everything else is.");
        foreach (var path in expected)
            CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(folder, path)), File.ReadAllBytes(Path.Combine(target, path)), path);

        // The same folder gives the same zip, and a zip of what was unpacked is that zip again.
        using var again = new MemoryStream();
        ArtifactArchive.Pack(target, again, includeReview: true);
        CollectionAssert.AreEqual(zip.ToArray(), again.ToArray());
        Assert.IsEmpty(Directory.GetDirectories(_root, "*.unpacking-*"));
    }

    [TestMethod]
    public void ACopyForOthers_LeavesTheReviewRecordOut_WhereverTheManifestPutsIt()
    {
        var folder = Folder("page",
            ("artifact.json", Manifest.Replace("\"card\"", "\"review\": { \"path\": \"notes\" }, \"card\"", StringComparison.Ordinal)),
            ("index.html", "<p>Page</p>"), ("notes/comments.json", "{}"), ("review/kept.txt", "not the review folder of this artifact"));

        var problems = new List<ArtifactProblem>();
        CollectionAssert.AreEqual(new[] { "artifact.json", "index.html", "review/kept.txt" }, ArtifactArchive.ListContent(folder, includeReview: false, problems).ToArray());
        Assert.HasCount(4, ArtifactArchive.ListContent(folder, includeReview: true, problems));
        Assert.IsEmpty(problems);
    }

    [TestMethod]
    public void AFolderThatHoldsWhatAnArtifactNeverCarries_IsRefused_NotThinnedSilently()
    {
        var forbidden = new[] { "AGENTS.md", ".mcp.json", ".github/mcp.json", ".git/config", "docs/.vscode/settings.json", ".env", "keys/server.pem", "Directory.Build.props", "lib/helper.dll", "tools/run.sh", "_codealta/helper.js" };
        var folder = Folder("bad", [("artifact.json", Manifest), ("index.html", "<p>Page</p>"), .. forbidden.Select(static path => (path, "x"))]);

        using var zip = new MemoryStream();
        var packed = ArtifactArchive.Pack(folder, zip, includeReview: true);

        Assert.IsFalse(packed.Succeeded);
        Assert.IsTrue(packed.Problems.All(static problem => problem.Code == "archive.forbidden"), string.Join("; ", packed.Problems));
        CollectionAssert.AreEquivalent(forbidden, packed.Problems.Select(static problem => problem.Path).ToArray());
    }

    [TestMethod]
    [DataRow("../outside.txt", "archive.path", DisplayName = "a path that leaves the folder")]
    [DataRow("/etc/passwd", "archive.path", DisplayName = "a rooted path")]
    [DataRow("assets\\logo.png", "archive.path", DisplayName = "a backslash")]
    [DataRow("assets/nul.txt", "archive.path", DisplayName = "a device name")]
    [DataRow("AGENTS.md", "archive.forbidden", DisplayName = "instructions for an agent")]
    [DataRow(".mcp.json", "archive.forbidden", DisplayName = "MCP servers")]
    [DataRow(".git/hooks/pre-commit", "archive.forbidden", DisplayName = "a hook of git")]
    [DataRow(".alta/plugins/p/plugin.cs", "archive.forbidden", DisplayName = "a plugin of CodeAlta")]
    [DataRow("plugin/.env", "archive.forbidden", DisplayName = "secrets")]
    [DataRow("plugin/Directory.Build.props", "archive.forbidden", DisplayName = "a build file")]
    [DataRow("plugin/NuGet.Config", "archive.forbidden", DisplayName = "the sources of packages")]
    [DataRow("plugin/native.dll", "archive.forbidden", DisplayName = "a binary")]
    [DataRow(".source.json", "archive.forbidden", DisplayName = "the file of the host")]
    [DataRow("Index.HTML", "archive.case", DisplayName = "the same path in another case")]
    [DataRow("Assets/b.png", "archive.case", DisplayName = "a folder in another case")]
    [DataRow("cafe\u0301.html", "archive.case", DisplayName = "the same letters composed another way")]
    [DataRow("index.html/part.txt", "archive.case", DisplayName = "a folder where there is a file")]
    [DataRow(".DS_Store", "archive.forbidden", DisplayName = "a file a system adds by itself")]
    [DataRow(".github/copilot-instructions.md", "archive.forbidden", DisplayName = "instructions for another agent")]
    public void AZipWithAFileAnArtifactCannotHold_IsRefusedWhole_AndLeavesNothing(string path, string code)
    {
        using var zip = Zip(("artifact.json", Manifest), ("index.html", "<p>Page</p>"), ("assets/a.png", "x"), ("caf\u00E9.html", "x"), (path, "x"));
        var target = Path.Combine(_root, "unpacked");

        var unpacked = ArtifactArchive.Unpack(zip, target);

        Assert.IsFalse(unpacked.Succeeded);
        Assert.AreEqual(code, unpacked.Problems.Single().Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_root), "Nothing is written for a zip that is refused.");
    }

    [TestMethod]
    public void AZipWithALink_OrWithoutAManifest_OrThatIsNoZip_IsRefused()
    {
        using var link = new MemoryStream();
        using (var archive = new ZipArchive(link, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, "artifact.json", Manifest);
            var entry = archive.CreateEntry("assets/outside");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000); // a symbolic link, mode 0777
            using var content = entry.Open();
            content.Write("/etc/passwd"u8);
        }

        link.Position = 0;
        Assert.AreEqual("archive.link", ArtifactArchive.Unpack(link, Path.Combine(_root, "a")).Problems.Single().Code);
        using var noManifest = Zip(("index.html", "<p>Page</p>"));
        Assert.AreEqual("archive.manifest", ArtifactArchive.Unpack(noManifest, Path.Combine(_root, "b")).Problems.Single().Code);
        using var nested = Zip(("deck/artifact.json", Manifest));
        Assert.AreEqual("archive.manifest", ArtifactArchive.Unpack(nested, Path.Combine(_root, "c")).Problems.Single().Code, "The manifest is at the root of the zip, not in a folder of it.");
        using var notZip = new MemoryStream("this is no zip"u8.ToArray());
        Assert.AreEqual("archive.zip", ArtifactArchive.Unpack(notZip, Path.Combine(_root, "d")).Problems.Single().Code);
        using var badManifest = Zip(("artifact.json", """{ "schemaVersion": 1, "type": "page" }"""));
        Assert.IsTrue(ArtifactArchive.Unpack(badManifest, Path.Combine(_root, "e")).Problems.Any(static problem => problem.Code == "manifest.id"));
        Assert.IsEmpty(Directory.GetFileSystemEntries(_root));
    }

    [TestMethod]
    public void TheLimits_AreCountedOnTheBytesThatComeOut_NotOnWhatTheZipSays()
    {
        // 4 MiB of zeros are a few kilobytes in the zip.
        using var bomb = Zip(("artifact.json", Manifest), ("assets/zeros.bin", new string('\0', 4 * 1024 * 1024)));
        Assert.IsLessThan(64 * 1024, bomb.Length);
        var limits = new ArtifactArchiveLimits { MaximumFileBytes = 1024 * 1024 };
        Assert.AreEqual("archive.fileSize", ArtifactArchive.Unpack(bomb, Path.Combine(_root, "a"), limits).Problems.Single().Code);

        using var many = Zip(("artifact.json", Manifest), ("a.txt", new string('a', 600)), ("b.txt", new string('b', 600)));
        Assert.AreEqual("archive.size", ArtifactArchive.Unpack(many, Path.Combine(_root, "b"), new ArtifactArchiveLimits { MaximumTotalBytes = 1000 }).Problems.Single().Code);
        many.Position = 0;
        Assert.AreEqual("archive.entries", ArtifactArchive.Unpack(many, Path.Combine(_root, "c"), new ArtifactArchiveLimits { MaximumEntries = 2 }).Problems.Single().Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_root), "A zip refused while it is read leaves no half of itself.");

        many.Position = 0;
        Assert.IsTrue(ArtifactArchive.Unpack(many, Path.Combine(_root, "d")).Succeeded);
        many.Position = 0;
        Assert.ThrowsExactly<IOException>(() => ArtifactArchive.Unpack(many, Path.Combine(_root, "d")));
    }

    [TestMethod]
    public void AZip_IsUnpackedBesideItsTarget_AlsoWhenTheTargetIsWrittenWithASeparatorAtItsEnd()
    {
        using var zip = Zip(("artifact.json", Manifest), ("index.html", "<p>Page</p>"));
        var target = Path.Combine(_root, "deck") + Path.DirectorySeparatorChar;

        Assert.IsTrue(ArtifactArchive.Unpack(zip, target).Succeeded);
        CollectionAssert.AreEqual(new[] { Path.Combine(_root, "deck") }, Directory.GetFileSystemEntries(_root));

        using var refused = Zip(("artifact.json", Manifest), ("AGENTS.md", "x"));
        Assert.IsFalse(ArtifactArchive.Unpack(refused, Path.Combine(_root, "other") + Path.DirectorySeparatorChar).Succeeded);
        CollectionAssert.AreEqual(new[] { Path.Combine(_root, "deck") }, Directory.GetFileSystemEntries(_root), "A zip that is refused does not leave its target behind.");
    }

    [TestMethod]
    public void TheEntriesOfAZip_AreCountedBeforeAnythingElse_ItsFoldersIncluded()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, "artifact.json", Manifest);
            for (var index = 0; index < 50; index++) archive.CreateEntry($"d{index}/");
        }

        stream.Position = 0;
        Assert.AreEqual("archive.entries", ArtifactArchive.Unpack(stream, Path.Combine(_root, "a"), new ArtifactArchiveLimits { MaximumEntries = 20 }).Problems.Single().Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_root));
    }

    [TestMethod]
    public void AManifestUnderAnotherSpelling_IsNoManifest_OnAnySystem()
    {
        using var zip = Zip(("Artifact.JSON", Manifest), ("index.html", "<p>Page</p>"));

        Assert.AreEqual("archive.manifest", ArtifactArchive.Unpack(zip, Path.Combine(_root, "a")).Problems.Single().Code);
    }

    [TestMethod]
    public void AFolderWhoseManifestIsRefused_IsNotPacked()
    {
        var folder = Folder("bad", ("artifact.json", """{ "schemaVersion": 1, "type": "page" }"""), ("index.html", "<p>Page</p>"));

        using var zip = new MemoryStream();
        var packed = ArtifactArchive.Pack(folder, zip, includeReview: true);

        Assert.IsFalse(packed.Succeeded);
        Assert.IsTrue(packed.Problems.Any(static problem => problem.Code == "manifest.id"));
    }

    [TestMethod]
    public void TheSizeAZipTellsOfAnEntry_IsNotBelieved()
    {
        // The header of the entry is rewritten to say 5 bytes, where 4 MiB come out.
        using var zip = Zip(("artifact.json", Manifest), ("assets/zeros.bin", new string('\0', 4 * 1024 * 1024)));
        var bytes = zip.ToArray();
        var name = Encoding.ASCII.GetBytes("assets/zeros.bin");
        var patched = 0;
        for (var index = 0; index + 46 + name.Length <= bytes.Length; index++)
        {
            // The entry of the central directory: its signature, then the size at 24, and its name at 46.
            if (bytes[index] != 0x50 || bytes[index + 1] != 0x4B || bytes[index + 2] != 0x01 || bytes[index + 3] != 0x02 || !bytes.AsSpan(index + 46, name.Length).SequenceEqual(name)) continue;
            BitConverter.TryWriteBytes(bytes.AsSpan(index + 24, 4), 5u);
            patched++;
        }

        Assert.AreEqual(1, patched);
        using var lying = new MemoryStream(bytes);
        var unpacked = ArtifactArchive.Unpack(lying, Path.Combine(_root, "a"), new ArtifactArchiveLimits { MaximumFileBytes = 1024 * 1024 });
        // The runtime gives no more than the entry says, or the zip is refused: either way, what is written is within
        // the limit, and what is counted is what was written.
        if (unpacked.Succeeded)
        {
            var written = new FileInfo(Path.Combine(_root, "a", "assets", "zeros.bin")).Length;
            Assert.IsLessThanOrEqualTo(1024 * 1024, written);
            Assert.AreEqual(written + Encoding.UTF8.GetByteCount(Manifest), unpacked.Bytes);
        }
        else Assert.IsEmpty(Directory.GetFileSystemEntries(_root));
    }

    [TestMethod]
    public void ALinkInAFolder_IsRefusedWhenItIsPacked()
    {
        if (!TestLinks.CanCreateSymbolicLinks) Assert.Inconclusive("This process cannot create symbolic links.");
        var folder = Folder("linked", ("artifact.json", Manifest), ("index.html", "<p>Page</p>"));
        var outside = Folder("outside", ("secret.txt", "not of the artifact"));
        Directory.CreateSymbolicLink(Path.Combine(folder, "assets"), outside);
        File.CreateSymbolicLink(Path.Combine(folder, "notes.txt"), Path.Combine(outside, "secret.txt"));

        using var zip = new MemoryStream();
        var packed = ArtifactArchive.Pack(folder, zip, includeReview: true);

        CollectionAssert.AreEquivalent(new[] { "archive.link assets", "archive.link notes.txt" }, packed.Problems.Select(static problem => problem.Code + " " + problem.Path).ToArray());
    }

    [TestMethod]
    public void AnArtifactOfANewerCodeAlta_IsUnpackedAsItIs()
    {
        using var zip = Zip(("artifact.json", """{ "schemaVersion": 9, "kind": "something new" }"""), ("index.html", "<p>Page</p>"), ("new-thing.bin", "x"));

        Assert.IsTrue(ArtifactArchive.Unpack(zip, Path.Combine(_root, "newer")).Succeeded);
        Assert.IsTrue(File.Exists(Path.Combine(_root, "newer", "new-thing.bin")));
    }

    private string Folder(string name, params (string Path, string Content)[] files)
    {
        var folder = Path.Combine(_root, name);
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, new UTF8Encoding(false));
        }

        return folder;
    }

    private static string[] FilesOf(string folder)
        => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static MemoryStream Zip(params (string Path, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files) Add(archive, path, content);
        }

        stream.Position = 0;
        return stream;
    }

    private static void Add(ZipArchive archive, string path, string content)
    {
        using var entry = archive.CreateEntry(path, CompressionLevel.Optimal).Open();
        entry.Write(Encoding.UTF8.GetBytes(content));
    }
}
