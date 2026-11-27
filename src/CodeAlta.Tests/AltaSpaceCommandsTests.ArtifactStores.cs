using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.LiveTool;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

// The commands of `alta artifact` that use a store: a folder of zips of this computer, and a drive a plugin brings.
public sealed partial class AltaSpaceCommandsTests
{
    [TestMethod]
    public async Task Artifact_IsWrittenInAStore_ReadBackAsACopyFromOutside_AndNeverOverWhatSomeoneElseSaved()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var id = created.GetProperty("id").GetString()!;
        var folder = created.GetProperty("path").GetString()!;
        var shared = Directory.CreateDirectory(Path.Combine(fixture.Root, "shared")).FullName;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };

        // The stores: the two of this computer, which have no folder until the user connects one, and the drive of a plugin.
        var stores = Records(await fixture.OkAsync("artifact", "stores")).Where(static line => Type(line) == "alta.artifact.store").ToArray();
        CollectionAssert.AreEqual(new[] { "folder", "zip", "fixture.drive" }, stores.Select(static store => store.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual(0, stores[1].GetProperty("locations").GetArrayLength());
        Assert.AreEqual(("fixture", "person@example.com", "My Drive"),
            (stores[2].GetProperty("plugin").GetString(), stores[2].GetProperty("account").GetString(), stores[2].GetProperty("locations")[0].GetProperty("name").GetString()));

        // Only the user says what a store reaches; a folder is named.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "connect", "zip", "--location", shared], caller: session);
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingLocation", "artifact", "store", "connect", "zip");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "store", "connect", "nowhere", "--location", shared);
        // Nothing is written in a folder nobody connected.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "q4-metrics", "--store", "zip", "--location", shared);
        var connected = fixture.Single(await fixture.OkAsync("artifact", "store", "connect", "zip", "--location", shared), "alta.artifact.store.connected");
        Assert.AreEqual((true, shared), (connected.GetProperty("connected").GetBoolean(), connected.GetProperty("location").GetString()));
        Assert.AreEqual(shared, StoreOf(await fixture.OkAsync("artifact", "stores"), "zip").GetProperty("locations")[0].GetProperty("id").GetString());

        // An artifact that is in no store names one; then it is where the store keeps it.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "q4-metrics");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "revisions", "q4-metrics");
        var zip = Path.Combine(shared, "q4-metrics.alta-artifact.zip");
        var pushed = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "zip", "--location", shared), "alta.artifact.pushed");
        Assert.AreEqual((id, "zip", zip, $"zip:{zip}"), (pushed.GetProperty("id").GetString(), pushed.GetProperty("store").GetString(), pushed.GetProperty("reference").GetString(), pushed.GetProperty("ref").GetString()));
        var first = pushed.GetProperty("revision").GetString()!;
        Assert.IsTrue(File.Exists(zip));

        // A session of the project writes it again, where it is: a new revision of the same file.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, second</h1>");
        var second = fixture.Single(await fixture.OkAsync(["artifact", "push", "q4-metrics"], caller: session), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        Assert.AreNotEqual(first, second);

        // A secret keeps it from leaving: the store has what it had.
        fixture.KnownSecrets.Add("correct-horse-battery-staple");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "The password is correct-horse-battery-staple.\n");
        var blocked = await fixture.RunAsync("artifact", "push", "q4-metrics");
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "artifact.secretsDetected"), (blocked.ExitCode, fixture.Single(blocked, "alta.error").GetProperty("code").GetString()));
        Assert.AreEqual(second, await RevisionOfAsync(zip));
        File.Delete(Path.Combine(folder, "notes.md"));

        // Read back in another project: a copy that came from outside, which remembers its store and its revision.
        var listed = StoreItem(await fixture.OkAsync("artifact", "store", "list", "zip"));
        Assert.AreEqual(("q4-metrics", $"zip:{zip}"), (listed.GetProperty("name").GetString(), listed.GetProperty("ref").GetString()));
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingStoreRef", "artifact", "pull", "q4-metrics");
        // What is not in a folder the user connected is not read, whatever it is.
        var elsewhere = Path.Combine(fixture.Root, "elsewhere", "q4-metrics.alta-artifact.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.Copy(zip, elsewhere);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "pull", $"zip:{elsewhere}", "--project", fabrikam.Slug);
        var pulled = fixture.Single(await fixture.OkAsync("artifact", "pull", $"zip:{zip}", "--project", fabrikam.Slug), "alta.artifact.pulled");
        var copy = pulled.GetProperty("path").GetString()!;
        Assert.AreEqual((id, "zip", zip, second, "notNeeded"),
            (pulled.GetProperty("id").GetString(), pulled.GetProperty("store").GetString(), pulled.GetProperty("reference").GetString(), pulled.GetProperty("storeRevision").GetString(), pulled.GetProperty("trust").GetString()));
        Assert.AreEqual(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "q4-metrics"), copy);
        var note = ArtifactSourceNote.Read(copy)!;
        Assert.AreEqual(("store", "zip", zip, second), (note.Kind, note.Store, note.Reference, note.Revision));
        Assert.IsTrue(File.Exists(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", ".gitignore")));

        // The first writer saves again; the copy, which read the revision before, is refused, and nothing is lost.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, third</h1>");
        var third = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(copy, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, from the copy</h1>");
        var refused = await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.conflict", "artifact", "push", copy);
        StringAssert.Contains(refused.GetProperty("message").GetString(), third);
        Assert.AreEqual(third, await RevisionOfAsync(zip));
        // With the revision that is there, it is written, and the copy remembers the new one.
        var merged = fixture.Single(await fixture.OkAsync("artifact", "push", copy, "--base-revision", third), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        Assert.AreEqual((merged, merged), (await RevisionOfAsync(zip), ArtifactSourceNote.Read(copy)!.Revision));
        // And the first writer is the one refused now.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, fourth</h1>");
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.conflict", "artifact", "push", "q4-metrics");

        // A folder of zips keeps the artifact as it is: no older revision, and no address.
        var revisions = fixture.Single(await fixture.OkAsync("artifact", "revisions", copy), "alta.artifact.revisions.summary");
        Assert.AreEqual(("zip", 0), (revisions.GetProperty("store").GetString(), revisions.GetProperty("count").GetInt32()));
        Assert.IsFalse(fixture.Single(await fixture.OkAsync("artifact", "link", copy), "alta.artifact.link").TryGetProperty("link", out var address) && address.ValueKind != JsonValueKind.Null);

        // The user forgets the folder: its zips stay, and nothing is written there any more.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "disconnect", "zip", "--location", shared], caller: session);
        await fixture.OkAsync("artifact", "store", "disconnect", "zip", "--location", shared);
        Assert.IsTrue(File.Exists(zip));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", copy, "--base-revision", merged);
    }

    [TestMethod]
    public async Task Artifact_InADrive_HasItsRevisionsAndItsAddress_AndTwoWritersAtOnceLoseNothing()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;

        // A new artifact in the drive, with what the drive keeps beside its zip.
        var pushed = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "fixture.drive"), "alta.artifact.pushed");
        Assert.AreEqual(("fixture.drive:file-1", "r1", "q4-metrics", "Q4 metrics", "page"),
            (pushed.GetProperty("ref").GetString(), pushed.GetProperty("revision").GetString(), pushed.GetProperty("name").GetString(), pushed.GetProperty("title").GetString(), pushed.GetProperty("artifactType").GetString()));
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, second</h1>");
        Assert.AreEqual("r2", fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed").GetProperty("revision").GetString());

        // Its revisions, the latest first, and the address people who have access open.
        var revisions = Records(await fixture.OkAsync("artifact", "revisions", "q4-metrics", "--limit", "5")).Where(static line => Type(line) == "alta.artifact.revision").ToArray();
        CollectionAssert.AreEqual(new[] { ("r2", true), ("r1", false) }, revisions.Select(static revision => (revision.GetProperty("revision").GetString()!, revision.GetProperty("current").GetBoolean())).ToArray());
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidLimit", "artifact", "revisions", "q4-metrics", "--limit", "0");
        Assert.AreEqual("https://drive.example/file-1", fixture.Single(await fixture.OkAsync("artifact", "link", "q4-metrics"), "alta.artifact.link").GetProperty("link").GetString());
        Assert.AreEqual("https://drive.example/file-1?revision=r1", fixture.Single(await fixture.OkAsync("artifact", "link", "q4-metrics", "--revision", "r1"), "alta.artifact.link").GetProperty("link").GetString());

        // An older revision is read as a copy of its own, under the name the drive lists the artifact by.
        var old = fixture.Single(await fixture.OkAsync("artifact", "pull", "fixture.drive:file-1", "--project", contoso.Slug, "--revision", "r1", "--name", "q4-first"), "alta.artifact.pulled");
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(old.GetProperty("path").GetString()!, "index.html")), "<h1>Q4</h1>");
        Assert.AreEqual("r1", old.GetProperty("storeRevision").GetString());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.fileNotFound", "artifact", "pull", "fixture.drive:file-9", "--project", contoso.Slug, "--name", "none");

        // A drive that cannot refuse and write in one step: someone else wrote between its check and this write. It keeps
        // both revisions and says so, and the artifact is the revision this computer wrote.
        fixture.Drive.SomeoneElseWritesFirst = true;
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, third</h1>");
        var both = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed");
        Assert.AreEqual((true, "r4", "r3"), (both.GetProperty("conflict").GetBoolean(), both.GetProperty("revision").GetString(), both.GetProperty("currentRevision").GetString()));
        Assert.AreEqual(4, fixture.Single(await fixture.OkAsync("artifact", "revisions", "q4-metrics"), "alta.artifact.revisions.summary").GetProperty("count").GetInt32());
        fixture.Drive.SomeoneElseWritesFirst = false;

        // A drive that is not reachable is said as that, and the other stores are still listed.
        fixture.Drive.Offline = true;
        var offline = StoreOf(await fixture.OkAsync("artifact", "stores"), "fixture.drive");
        Assert.AreEqual((false, "The drive cannot be reached."), (offline.GetProperty("ready").GetBoolean(), offline.GetProperty("message").GetString()));
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.io", "artifact", "push", "q4-metrics");
    }

    private static JsonElement StoreOf(AltaCommandResult result, string id)
        => Records(result).Single(line => Type(line) == "alta.artifact.store" && line.GetProperty("id").GetString() == id);

    private static JsonElement StoreItem(AltaCommandResult result) => Records(result).Single(static line => Type(line) == "alta.artifact.store.item");

    // The revision a folder of zips gives a file: the SHA-256 of its bytes.
    private static async Task<string> RevisionOfAsync(string zip)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(zip)));

    // A drive, in memory: it keeps every revision of an artifact, names an artifact by an id of its own, and gives an
    // address for it. It refuses a write whose caller has not seen its current revision, unless it is made to behave as
    // a drive that only finds out afterwards.
    private sealed class MemoryDrive : IArtifactStore
    {
        private readonly Dictionary<string, (ArtifactStoreWrite Written, List<byte[]> Revisions)> _files = new(StringComparer.Ordinal);

        public ArtifactStoreContribution Contribution => new() { Id = "fixture.drive", DisplayName = "Fixture Drive", Description = "A drive of the tests.", Handler = this };

        /// <summary>Whether someone else writes a revision between the check of the drive and the write of its caller.</summary>
        public bool SomeoneElseWritesFirst { get; set; }

        public bool Offline { get; set; }

        public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
            => Offline ? throw new IOException("The drive cannot be reached.") : new(new ArtifactStoreStatus(true) { Account = "person@example.com", Locations = [new("root", "My Drive")] });

        public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
            => new([.. _files.Keys.Order(StringComparer.Ordinal).Select(reference => Item(reference, null))]);

        public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
        {
            if (!_files.TryGetValue(reference, out var file)) throw new FileNotFoundException($"The drive has no artifact `{reference}`.");
            var index = revision is null ? file.Revisions.Count : int.TryParse(revision.AsSpan(1), out var number) && number <= file.Revisions.Count ? number : throw new FileNotFoundException($"The drive has no revision `{revision}`.");
            await output.WriteAsync(file.Revisions[index - 1], cancellationToken);
            return Item(reference, index);
        }

        public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
        {
            if (Offline) throw new IOException("The drive cannot be reached.");
            using var bytes = new MemoryStream();
            await zip.CopyToAsync(bytes, cancellationToken);
            if (write.Reference is not { } reference)
            {
                reference = $"file-{_files.Count + 1}";
                _files[reference] = (write, [bytes.ToArray()]);
                return new(Item(reference, null));
            }

            var file = _files[reference];
            var current = $"r{file.Revisions.Count}";
            if (write.ExpectedRevision != current) return ArtifactStoreWriteResult.Conflicted(current);
            if (!SomeoneElseWritesFirst)
            {
                file.Revisions.Add(bytes.ToArray());
                return new(Item(reference, null));
            }

            file.Revisions.Add([1, 2, 3]);
            var theirs = $"r{file.Revisions.Count}";
            file.Revisions.Add(bytes.ToArray());
            return new(Item(reference, null), Conflict: true, CurrentRevision: theirs);
        }

        public ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
            => new([.. Enumerable.Range(1, _files[reference].Revisions.Count).Reverse().Take(limit).Select(static number => new ArtifactStoreRevision($"r{number}", null) { Author = "person@example.com" })]);

        public ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
            => new(new Uri($"https://drive.example/{reference}{(revision is null ? string.Empty : $"?revision={revision}")}"));

        private ArtifactStoreItem Item(string reference, int? revision)
        {
            var (written, revisions) = _files[reference];
            return new(reference, written.Name!) { Revision = $"r{revision ?? revisions.Count}", LocationId = "root", ArtifactId = written.ArtifactId, Type = written.Type, Title = written.Title };
        }
    }
}
