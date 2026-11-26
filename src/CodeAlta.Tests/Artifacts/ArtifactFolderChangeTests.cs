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
        var copy = _folder + ".changing-0a1b2c3d";
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "artifact.json"), "half of version 2");
        ArtifactFolderChange.Recover(_folder);
        Assert.IsFalse(Directory.Exists(copy));
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));

        // It stopped between the two renames: nothing is at the place of the folder, which is put back.
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2, never in place");
        var replaced = _folder + ".replaced-0a1b2c3d";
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

        // A change after a recovery works as any other, and a neighbour whose name starts the same is not touched.
        Directory.CreateDirectory(_folder + "-notes");
        ArtifactFolderChange.Apply(_folder, changed => File.WriteAllText(Path.Combine(changed, "artifact.json"), "version 2"));
        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.IsTrue(Directory.Exists(_folder + "-notes"));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ArtifactFolderChange.Apply(Path.Combine(_root, "missing"), static _ => { }));
    }
}
