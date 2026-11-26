using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactFolderChangeTests
{
    private string _root = null!;
    private string _folder = null!;

    [TestInitialize]
    public void CreateArtifact()
    {
        _root = Path.Combine(Path.GetTempPath(), "codealta-artifact-change-" + Guid.NewGuid().ToString("N"));
        _folder = Path.Combine(_root, "deck");
        Directory.CreateDirectory(Path.Combine(_folder, "slides"));
        File.WriteAllText(Path.Combine(_folder, "artifact.json"), "version 1");
        File.WriteAllText(Path.Combine(_folder, "slides", "01.json"), "old shape");
        File.WriteAllText(Path.Combine(_folder, ".source.json"), "kept beside the artifact");
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void AChangeOfSeveralFiles_ReplacesTheFolderWhole()
    {
        ArtifactFolderChange.Apply(_folder, copy =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            File.Move(Path.Combine(copy, "slides", "01.json"), Path.Combine(copy, "slides", "intro.json"));
            // While the change is made, the artifact is still the one it was.
            Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        });

        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "slides", "intro.json")));
        Assert.IsFalse(File.Exists(Path.Combine(_folder, "slides", "01.json")));
        Assert.AreEqual("kept beside the artifact", File.ReadAllText(Path.Combine(_folder, ".source.json")), "What the host keeps beside the artifact follows it.");
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root), "Nothing of the change is left beside the folder.");
    }

    [TestMethod]
    public void AChangeThatFailsHalfway_LeavesTheArtifactAsItWas()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => ArtifactFolderChange.Apply(_folder, copy =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            File.Delete(Path.Combine(copy, "slides", "01.json"));
            throw new InvalidOperationException("The second file could not be upgraded.");
        }));

        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.AreEqual("old shape", File.ReadAllText(Path.Combine(_folder, "slides", "01.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root));
    }

    [TestMethod]
    public void AProcessThatStoppedInTheMiddle_IsRecoveredFromWhereverItStopped()
    {
        // It stopped while it wrote the copy: the copy goes, the artifact stays.
        var copy = _folder + ".changing-00000000000000aa-0a1b2c3d";
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "artifact.json"), "half of version 2");
        ArtifactFolderChange.Recover(_folder);
        Assert.IsFalse(Directory.Exists(copy));
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));

        // It stopped between the two renames: nothing is at the place of the folder, which is put back.
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2, never in place");
        var replaced = _folder + ".replaced-00000000000000aa-0a1b2c3d";
        Directory.Move(_folder, replaced);
        ArtifactFolderChange.Recover(_folder);
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.AreEqual("old shape", File.ReadAllText(Path.Combine(_folder, "slides", "01.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root));

        // It stopped after the copy took its place: the folder as it was is only removed.
        Directory.CreateDirectory(replaced);
        File.WriteAllText(Path.Combine(replaced, "artifact.json"), "version 0");
        ArtifactFolderChange.Recover(_folder);
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root));

        // Two folders were left behind, by a change that could not remove the first: the later one is the artifact.
        var older = _folder + ".replaced-0000000000000001-aaaaaaaa";
        Directory.CreateDirectory(older);
        File.WriteAllText(Path.Combine(older, "artifact.json"), "version 0, left by a change that ended");
        Directory.Move(_folder, _folder + ".replaced-0000000000000002-bbbbbbbb");
        ArtifactFolderChange.Recover(_folder);
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root));

        // A change after a recovery works as any other, and a neighbour whose name starts the same is not touched.
        Directory.CreateDirectory(_folder + "-notes");
        ArtifactFolderChange.Apply(_folder, changed => File.WriteAllText(Path.Combine(changed, "artifact.json"), "version 2"));
        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.IsTrue(Directory.Exists(_folder + "-notes"));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ArtifactFolderChange.Apply(Path.Combine(_root, "missing"), static _ => { }));
    }

    [TestMethod]
    public void AChangeThatStillRuns_IsLeftAloneByARecovery_InThisProcessOrInAnother()
    {
        string? seen = null;
        ArtifactFolderChange.Apply(_folder, copy =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            // Another reader of the folder recovers it while the change is made.
            ArtifactFolderChange.Recover(_folder);
            seen = Directory.Exists(copy) ? File.ReadAllText(Path.Combine(copy, "artifact.json")) : null;
        });

        Assert.AreEqual("version 2", seen, "The copy of a change that runs is not what an interrupted change left.");
        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetFileSystemEntries(_root), "The file a change holds goes with it.");
    }

    [TestMethod]
    public void AFolderNamedWithTheCharactersOfASearchPattern_IsChangedAndRecoveredAsAnyOther()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Windows takes no such name.");
        var starred = Path.Combine(_root, "de*k");
        Directory.CreateDirectory(starred);
        File.WriteAllText(Path.Combine(starred, "artifact.json"), "starred");
        Directory.CreateDirectory(_folder + ".changing-00000000000000aa-0a1b2c3d");

        ArtifactFolderChange.Recover(starred);

        Assert.IsTrue(Directory.Exists(_folder + ".changing-00000000000000aa-0a1b2c3d"), "What another folder left is not what this one left.");
        ArtifactFolderChange.Apply(starred, copy => File.WriteAllText(Path.Combine(copy, "artifact.json"), "changed"));
        Assert.AreEqual("changed", File.ReadAllText(Path.Combine(starred, "artifact.json")));
    }
}
