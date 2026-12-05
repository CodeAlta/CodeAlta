using CodeAlta.Artifacts;
using CodeAlta.Core.IO;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The record, for the user of a computer, of what artifacts are connected to: the folders of the stores of the computer, and where a store keeps an artifact.</summary>
[TestClass]
public sealed class ArtifactStoreConnectionsTests
{
    [TestMethod]
    public async Task WhereAStoreKeepsAnArtifact_IsRecordedForItsFolderAndItsIdentity_AndForgotten()
    {
        using var temp = TestTempDirectory.Create();
        var path = ArtifactStoreConnections.PathOf(Path.Combine(temp.Path, "home"));
        var connections = new ArtifactStoreConnections(path);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "project", "artifacts", "deck")).FullName;

        Assert.IsNull(connections.BindingOf(folder, "id-1"));
        await connections.BindAsync(folder, "id-1", new("drive", "file-1", "r1") { LocationId = "root" }, CancellationToken.None);
        Assert.AreEqual(new ArtifactStoreBinding("drive", "file-1", "r1") { LocationId = "root" }, connections.BindingOf(folder, "id-1"));
        // Another artifact in the same folder is not the one that was recorded.
        Assert.IsNull(connections.BindingOf(folder, "id-2"));
        Assert.IsNull(connections.BindingOf(folder, null));
        // A folder has one record: the one written last.
        await connections.BindAsync(folder, "id-1", new("drive", "file-1", "r2"), CancellationToken.None);
        Assert.AreEqual("r2", connections.BindingOf(folder, "id-1")!.Revision);
        // The same folder by another path is the same folder.
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(temp.Path, "link");
            Directory.CreateSymbolicLink(link, Path.Combine(temp.Path, "project"));
            Assert.AreEqual("r2", connections.BindingOf(Path.Combine(link, "artifacts", "deck"), "id-1")?.Revision);
        }

        // Another instance reads what this one wrote.
        Assert.AreEqual("file-1", new ArtifactStoreConnections(path).BindingOf(folder, "id-1")!.Reference);
        await connections.UnbindAsync(folder, CancellationToken.None);
        Assert.IsNull(connections.BindingOf(folder, "id-1"));

        // The folders of the stores of this computer, each once per store.
        var place = PhysicalPath.Canonical(Directory.CreateDirectory(Path.Combine(temp.Path, "shared")).FullName);
        await connections.AddLocationAsync("zip", new(place, "shared"), CancellationToken.None);
        await connections.AddLocationAsync("zip", new(place, "shared"), CancellationToken.None);
        await connections.AddLocationAsync("folder", new(place, "shared"), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { place }, connections.LocationsOf("zip").Select(static location => location.Id).ToArray());
        await connections.RemoveLocationAsync("zip", place, CancellationToken.None);
        Assert.AreEqual(0, connections.LocationsOf("zip").Count);
        Assert.AreEqual(1, connections.LocationsOf("folder").Count);
    }

    [TestMethod]
    public async Task ARecordThatIsDamaged_IsKeptBesideTheNewOne_AndOneOfANewerCodeAltaIsNotWrittenOver()
    {
        using var temp = TestTempDirectory.Create();
        var path = ArtifactStoreConnections.PathOf(temp.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "deck")).FullName;
        var connections = new ArtifactStoreConnections(path);

        // A file that is no record connects nothing, and what it held is kept for a person to read.
        await File.WriteAllTextAsync(path, "{ \"schemaVersion\": 1, \"artifacts\": [ { \"folder\": \"/somewhere\", ");
        Assert.IsNull(connections.BindingOf(folder, "id-1"));
        connections.EnsureWritable();
        await connections.BindAsync(folder, "id-1", new("drive", "file-1", "r1"), CancellationToken.None);
        Assert.AreEqual("r1", connections.BindingOf(folder, "id-1")!.Revision);
        var damaged = Directory.GetFiles(Path.GetDirectoryName(path)!, "connections.json.damaged-*").Single();
        StringAssert.Contains(await File.ReadAllTextAsync(damaged), "/somewhere");

        // What a newer CodeAlta wrote is neither read as a record of this one, nor written over: it is said before
        // anything is done on the promise of recording it.
        const string Newer = "{ \"schemaVersion\": 99, \"places\": [] }";
        await File.WriteAllTextAsync(path, Newer);
        Assert.IsNull(connections.BindingOf(folder, "id-1"));
        Assert.ThrowsExactly<InvalidOperationException>(connections.EnsureWritable);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await connections.BindAsync(folder, "id-1", new("drive", "file-1", "r2"), CancellationToken.None));
        Assert.AreEqual(Newer, await File.ReadAllTextAsync(path));
    }

    [TestMethod]
    public void TheNoteOfACopy_IsAFewLinesOfItsOwnFolder()
    {
        using var temp = TestTempDirectory.Create();
        var copy = Directory.CreateDirectory(Path.Combine(temp.Path, "copy")).FullName;
        Assert.IsNull(ArtifactSourceNote.Read(copy));
        new ArtifactSourceNote { Kind = "store", Store = "drive", Reference = "file-1", Revision = "r1" }.Write(copy);
        Assert.AreEqual(("store", "drive", "file-1", "r1"), ArtifactSourceNote.Read(copy) is { } note ? (note.Kind, note.Store, note.Reference, note.Revision) : default);

        // A note larger than any note, or one that is not a note, is none.
        File.WriteAllText(Path.Combine(copy, ArtifactPath.SourceFileName), "{ \"kind\": \"" + new string('x', ArtifactSourceNote.MaximumBytes) + "\" }");
        Assert.IsNull(ArtifactSourceNote.Read(copy));
        File.WriteAllText(Path.Combine(copy, ArtifactPath.SourceFileName), "not json");
        Assert.IsNull(ArtifactSourceNote.Read(copy));
        // Nor a link to a file elsewhere.
        if (!OperatingSystem.IsWindows())
        {
            var elsewhere = Path.Combine(temp.Path, "elsewhere.json");
            File.WriteAllText(elsewhere, "{ \"schemaVersion\": 1, \"kind\": \"store\", \"store\": \"drive\", \"reference\": \"file-9\" }");
            File.Delete(Path.Combine(copy, ArtifactPath.SourceFileName));
            File.CreateSymbolicLink(Path.Combine(copy, ArtifactPath.SourceFileName), elsewhere);
            Assert.IsNull(ArtifactSourceNote.Read(copy));
        }
    }
}
