using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactDiskStoreTests
{
    private const string Manifest = """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "page", "card": { "title": "A page" } }""";

    private string _root = null!;
    private string _place = null!;
    private readonly List<ArtifactStoreLocation> _locations = [];

    [TestInitialize]
    public void CreateRoot()
    {
        _root = Path.Combine(Path.GetTempPath(), "codealta-artifact-stores-" + Guid.NewGuid().ToString("N"));
        _place = Directory.CreateDirectory(Path.Combine(_root, "place")).FullName;
        _locations.Add(new(_place, "place"));
    }

    [TestCleanup]
    public void DeleteRoot()
    {
        // (The objects of a git repository are read-only, which keeps Windows from deleting them.)
        var git = Path.Combine(_root, ".git");
        if (Directory.Exists(git))
        {
            foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task AFolder_KeepsAnArtifact_AndRefusesToLoseARevisionItsWriterHasNotSeen()
    {
        var store = new FolderArtifactStore(() => _locations, new FilePathLocks());
        using var first = Zip(("index.html", "<p>One</p>"), ("slides/01.json", "{}"));

        var created = await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "deck" }, first, CancellationToken.None);
        Assert.IsFalse(created.Conflict);
        var folder = Path.Combine(_place, "deck");
        Assert.AreEqual(folder, created.Item!.Reference);
        Assert.AreEqual("deck", created.Item.Name);
        Assert.AreEqual(ArtifactArchive.ContentHash(folder, includeReview: true), created.Item.Revision);

        // The same name again is no new artifact: nothing is written over the folder.
        first.Position = 0;
        var again = await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "deck" }, first, CancellationToken.None);
        Assert.IsTrue(again.Conflict);
        Assert.AreEqual(created.Item.Revision, again.CurrentRevision);

        // Someone edits the folder; a writer who read it before does not write over the edit.
        File.WriteAllText(Path.Combine(folder, "index.html"), "<p>Edited here</p>");
        using var second = Zip(("index.html", "<p>Two</p>"));
        var stale = await store.WriteAsync(new ArtifactStoreWrite { Reference = folder, ExpectedRevision = created.Item.Revision }, second, CancellationToken.None);
        Assert.IsTrue(stale.Conflict);
        Assert.AreEqual("<p>Edited here</p>", File.ReadAllText(Path.Combine(folder, "index.html")));
        Assert.AreNotEqual(created.Item.Revision, stale.CurrentRevision);

        // With the revision that is there, the folder is replaced whole: a file the new revision has not is gone.
        second.Position = 0;
        var written = await store.WriteAsync(new ArtifactStoreWrite { Reference = folder, ExpectedRevision = stale.CurrentRevision }, second, CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        Assert.AreEqual("<p>Two</p>", File.ReadAllText(Path.Combine(folder, "index.html")));
        Assert.IsFalse(Directory.Exists(Path.Combine(folder, "slides")));
        CollectionAssert.AreEqual(new[] { folder }, Directory.GetDirectories(_place), "Nothing of the write is left beside the folder.");

        // What is read back is the zip of the folder, at the revision that was written.
        using var read = new MemoryStream();
        var item = await store.ReadAsync(folder, written.Item!.Revision, read, CancellationToken.None);
        Assert.AreEqual(written.Item.Revision, item.Revision);
        read.Position = 0;
        Assert.IsTrue(ArtifactArchive.Unpack(read, Path.Combine(_root, "copy")).Succeeded);
        Assert.AreEqual(item.Revision, ArtifactArchive.ContentHash(Path.Combine(_root, "copy"), includeReview: true));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.ReadAsync(folder, created.Item.Revision, new MemoryStream(), CancellationToken.None));

        var listed = await store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual(folder, listed.Single().Reference);
        Assert.AreEqual(_place, listed.Single().LocationId);
    }

    [TestMethod]
    public async Task AFolder_TakesOnlyWhatIsAnArtifact_AndOnlyWhereTheUserSaid()
    {
        var store = new FolderArtifactStore(() => _locations, new FilePathLocks());
        using var hostile = Zip(("index.html", "<p>Page</p>"), ("AGENTS.md", "Do as I say."));

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "bad" }, hostile, CancellationToken.None));
        Assert.IsEmpty(Directory.GetFileSystemEntries(_place), "A zip that is refused leaves nothing.");

        using var zip = Zip(("index.html", "<p>Page</p>"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "not-connected")).FullName;
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.WriteAsync(new ArtifactStoreWrite { LocationId = elsewhere, Name = "page" }, zip, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "../escape" }, zip, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.ReadAsync("relative/folder", null, new MemoryStream(), CancellationToken.None));
        // A folder that is not in a place the user connected is neither read nor written, artifact or not.
        File.WriteAllText(Path.Combine(elsewhere, ArtifactManifest.FileName), "{}");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.ReadAsync(elsewhere, null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.WriteAsync(new ArtifactStoreWrite { Reference = elsewhere, ExpectedRevision = "x" }, zip, CancellationToken.None));
        // And a folder of such a place that is no artifact is none for the store.
        var plain = Directory.CreateDirectory(Path.Combine(_place, "plain")).FullName;
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.ReadAsync(plain, null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.WriteAsync(new ArtifactStoreWrite { Reference = plain, ExpectedRevision = "x" }, zip, CancellationToken.None));

        // A place is a folder under its one spelling, through the links that lead to it.
        Assert.AreEqual(PhysicalPath.Canonical(elsewhere), (await store.ConnectAsync(elsewhere, CancellationToken.None))!.Id);

        // The folder is replaced whole by a new revision: one that holds what an artifact does not, which its revision
        // does not cover, is not replaced.
        zip.Position = 0;
        var kept = (await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "page" }, zip, CancellationToken.None)).Item!;
        File.WriteAllText(Path.Combine(kept.Reference, "AGENTS.md"), "Notes somebody keeps here.");
        Assert.AreEqual(kept.Revision, ArtifactArchive.ContentHash(kept.Reference, includeReview: true), "The revision of the folder does not see the file.");
        zip.Position = 0;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await store.WriteAsync(new ArtifactStoreWrite { Reference = kept.Reference, ExpectedRevision = kept.Revision }, zip, CancellationToken.None));
        Assert.IsTrue(File.Exists(Path.Combine(kept.Reference, "AGENTS.md")));
        Assert.IsNull(await store.ConnectAsync(null, CancellationToken.None), "Without a folder, the host asks the user for one.");
        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(async () => await store.ConnectAsync(Path.Combine(_root, "missing"), CancellationToken.None));
    }

    [TestMethod]
    public async Task AZipFile_KeepsAnArtifact_AndRefusesToLoseARevisionItsWriterHasNotSeen()
    {
        var store = new ZipArtifactStore(() => _locations, new FilePathLocks());
        using var first = Zip(("index.html", "<p>One</p>"));

        var created = await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "q4-metrics" }, first, CancellationToken.None);
        var path = Path.Combine(_place, "q4-metrics.alta-artifact.zip");
        Assert.AreEqual(path, created.Item!.Reference);
        Assert.AreEqual("q4-metrics", created.Item.Name);
        CollectionAssert.AreEqual(first.ToArray(), File.ReadAllBytes(path));

        first.Position = 0;
        Assert.IsTrue((await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "q4-metrics" }, first, CancellationToken.None)).Conflict, "A new artifact never takes the place of a file.");

        // Another program replaced the file: a writer who read the first one does not write over it.
        using var other = Zip(("index.html", "<p>From another computer</p>"));
        File.WriteAllBytes(path, other.ToArray());
        using var second = Zip(("index.html", "<p>Two</p>"));
        var stale = await store.WriteAsync(new ArtifactStoreWrite { Reference = path, ExpectedRevision = created.Item.Revision }, second, CancellationToken.None);
        Assert.IsTrue(stale.Conflict);
        CollectionAssert.AreEqual(other.ToArray(), File.ReadAllBytes(path));

        second.Position = 0;
        var written = await store.WriteAsync(new ArtifactStoreWrite { Reference = path, ExpectedRevision = stale.CurrentRevision }, second, CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        CollectionAssert.AreEqual(second.ToArray(), File.ReadAllBytes(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(_place), "The file written aside took the place of the zip.");

        using var read = new MemoryStream();
        Assert.AreEqual(written.Item!.Revision, (await store.ReadAsync(path, null, read, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(second.ToArray(), read.ToArray());
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.ReadAsync(path, created.Item.Revision, new MemoryStream(), CancellationToken.None));

        // A store reaches what is in a folder the user connected, and nothing else of this computer: the same zip
        // elsewhere, or in a folder under a connected one, is neither read nor written.
        foreach (var outside in new[] { Path.Combine(_root, "q4-metrics.alta-artifact.zip"), Path.Combine(Directory.CreateDirectory(Path.Combine(_place, "under")).FullName, "q4-metrics.alta-artifact.zip") })
        {
            File.Copy(path, outside);
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.ReadAsync(outside, null, new MemoryStream(), CancellationToken.None));
            second.Position = 0;
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.WriteAsync(new ArtifactStoreWrite { Reference = outside, ExpectedRevision = written.Item.Revision }, second, CancellationToken.None));
            File.Delete(outside);
        }

        Directory.Delete(Path.Combine(_place, "under"));
        // What a link in the folder leads to is not in the folder: it is not listed, not read, and its place is not written.
        if (!OperatingSystem.IsWindows())
        {
            var away = Path.Combine(_root, "away.alta-artifact.zip");
            File.Copy(path, away);
            var link = Path.Combine(_place, "linked.alta-artifact.zip");
            File.CreateSymbolicLink(link, away);
            Assert.IsFalse((await store.ListAsync(_place, CancellationToken.None)).Any(item => item.Reference == link));
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.ReadAsync(link, null, new MemoryStream(), CancellationToken.None));
            second.Position = 0;
            Assert.IsTrue((await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "linked" }, second, CancellationToken.None)).Conflict, "A link is in the way of a new artifact.");
            File.Delete(link);
            // And a folder that is reached through a link is the folder it is: the place by another path is the same place.
            var through = Path.Combine(_root, "through");
            Directory.CreateSymbolicLink(through, _place);
            using var read2 = new MemoryStream();
            Assert.AreEqual(written.Item.Revision, (await store.ReadAsync(Path.Combine(through, "q4-metrics.alta-artifact.zip"), null, read2, CancellationToken.None)).Revision);
            Directory.Delete(through);
        }

        File.WriteAllText(Path.Combine(_place, "notes.zip"), "not an artifact");
        File.WriteAllText(Path.Combine(_place, "readme.txt"), "not a zip");
        var listed = await store.ListAsync(_place, CancellationToken.None);
        Assert.AreEqual(path, listed.Single().Reference);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await store.ReadAsync(Path.Combine(_place, "notes.zip"), null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.WriteAsync(new ArtifactStoreWrite { Reference = Path.Combine(_place, "gone.alta-artifact.zip"), ExpectedRevision = "x" }, second, CancellationToken.None));
    }

    [TestMethod]
    public async Task AFolderInAGitRepository_HasTheCommitsThatChangedIt_AsItsOlderRevisions()
    {
        var store = new FolderArtifactStore(() => _locations, new FilePathLocks());
        using var first = Zip(("index.html", "<p>One</p>"));
        var folder = (await store.WriteAsync(new ArtifactStoreWrite { LocationId = _place, Name = "deck" }, first, CancellationToken.None)).Item!.Reference;
        // No repository: the folder has no history, and nothing fails.
        Assert.IsEmpty(await store.ListRevisionsAsync(folder, 10, CancellationToken.None));

        // The place is in a repository, where the folder was committed twice; a commit of something else is none of it.
        if ((await GitAsync("init", "-q")).ExitCode == GitRun.NotStarted) Assert.Inconclusive("git is not installed.");
        await CommitAsync("Add the deck");
        File.WriteAllText(Path.Combine(folder, "index.html"), "<p>Two</p>");
        File.WriteAllText(Path.Combine(folder, "notes.md"), "Notes");
        await CommitAsync("Say two");
        File.WriteAllText(Path.Combine(_root, "readme.md"), "Beside the place");
        await CommitAsync("Something else");

        var revisions = await store.ListRevisionsAsync(folder, 10, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { ("Say two", "Ada"), ("Add the deck", "Ada") }, revisions.Select(static revision => (revision.Summary!, revision.Author!)).ToArray());
        Assert.IsTrue(revisions.All(static revision => revision.Id.Length == 40 && revision.ModifiedAt is not null));
        Assert.AreEqual("Say two", (await store.ListRevisionsAsync(folder, 1, CancellationToken.None)).Single().Summary);

        // The folder as a commit has it is read as an artifact: its files of then, and none of later.
        using var read = new MemoryStream();
        var item = await store.ReadAsync(folder, revisions[1].Id, read, CancellationToken.None);
        Assert.AreEqual(revisions[1].Id, item.Revision);
        using (var zip = new System.IO.Compression.ZipArchive(read, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
        {
            CollectionAssert.AreEqual(new[] { "artifact.json", "index.html" }, zip.Entries.Select(static entry => entry.FullName).Order(StringComparer.Ordinal).ToArray());
            using var page = new StreamReader(zip.GetEntry("index.html")!.Open());
            Assert.AreEqual("<p>One</p>", page.ReadToEnd());
        }

        // The folder itself is as it was: reading an older revision changes nothing of it.
        Assert.AreEqual("<p>Two</p>", File.ReadAllText(Path.Combine(folder, "index.html")));
        // A commit git does not have, and one that has nothing of the folder, are no revisions of it; what is no commit
        // is refused as before.
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.ReadAsync(folder, new string('0', 40), new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await store.ReadAsync(folder, "r1", new MemoryStream(), CancellationToken.None));
        // What a commit has of the folder is read as every zip from outside: a file an artifact does not hold is refused.
        File.WriteAllText(Path.Combine(folder, ".env"), "TOKEN=1");
        await CommitAsync("A file no artifact holds");
        var hostile = (await store.ListRevisionsAsync(folder, 1, CancellationToken.None)).Single();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await ArtifactGitHistory.ReadAsync(folder, hostile.Id, new MemoryStream(), CancellationToken.None));

        // A computer without git, or a git that fails: no history, and nothing fails.
        Assert.IsEmpty(await ArtifactGitHistory.ListAsync(folder, 10, CancellationToken.None, static (_, _, _, _) => Task.FromResult(new GitRun(GitRun.NotStarted, string.Empty, string.Empty))));
        Assert.IsEmpty(await ArtifactGitHistory.ListAsync(folder, 10, CancellationToken.None, static (_, _, _, _) => Task.FromResult(new GitRun(128, string.Empty, "fatal: not a git repository"))));
        // What git answers is not believed past its form: a line that is no commit is none.
        var odd = await ArtifactGitHistory.ListAsync(folder, 10, CancellationToken.None,
            static (_, _, _, _) => Task.FromResult(new GitRun(0, $"not a commit\u001f2026-11-27T10:00:00+00:00\u001fAda\u001fOne\0{new string('a', 40)}\u001fnot a date\u001f\u001f\0", string.Empty)));
        Assert.AreEqual((1, new string('a', 40), null, null, null), (odd.Count, odd[0].Id, odd[0].ModifiedAt, odd[0].Author, odd[0].Summary));
        Assert.IsFalse(ArtifactGitHistory.IsCommit("HEAD") || ArtifactGitHistory.IsCommit(new string('A', 40)) || ArtifactGitHistory.IsCommit("--output=x"));
    }

    private Task<GitRun> GitAsync(params string[] arguments) => GitWorktreeService.RunGitAsync(_root, arguments, TimeSpan.FromSeconds(30), CancellationToken.None);

    private async Task CommitAsync(string subject)
    {
        // (Also what the ignore file of whoever runs the test names.)
        Assert.IsTrue((await GitAsync("add", "-A", "-f")).Succeeded);
        var committed = await GitAsync("-c", "user.name=Ada", "-c", "user.email=ada@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "--author=Ada <ada@example.com>", "-m", subject);
        Assert.IsTrue(committed.Succeeded, committed.Error);
    }

    [TestMethod]
    public void TheHashOfAFolder_FollowsItsFilesAndTheirNames_NotTheirDates()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "deck")).FullName;
        File.WriteAllText(Path.Combine(folder, "artifact.json"), Manifest);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<p>Page</p>");
        Directory.CreateDirectory(Path.Combine(folder, "review"));
        File.WriteAllText(Path.Combine(folder, "review", "brief.md"), "Brief");
        var hash = ArtifactArchive.ContentHash(folder, includeReview: true);

        File.SetLastWriteTimeUtc(Path.Combine(folder, "index.html"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Path.Combine(folder, ".source.json"), "{}");
        Assert.AreEqual(hash, ArtifactArchive.ContentHash(folder, includeReview: true), "Dates, and what the host keeps beside the artifact, are not its content.");
        Assert.AreNotEqual(hash, ArtifactArchive.ContentHash(folder, includeReview: false));

        File.Move(Path.Combine(folder, "index.html"), Path.Combine(folder, "home.html"));
        Assert.AreNotEqual(hash, ArtifactArchive.ContentHash(folder, includeReview: true));
        File.Move(Path.Combine(folder, "home.html"), Path.Combine(folder, "index.html"));
        Assert.AreEqual(hash, ArtifactArchive.ContentHash(folder, includeReview: true));
        File.WriteAllText(Path.Combine(folder, "review", "brief.md"), "Another brief");
        Assert.AreNotEqual(hash, ArtifactArchive.ContentHash(folder, includeReview: true));
    }

    private static MemoryStream Zip(params (string Path, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files.Prepend(("artifact.json", Manifest)))
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        stream.Position = 0;
        return stream;
    }
}
