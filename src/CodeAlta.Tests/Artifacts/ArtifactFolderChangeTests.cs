using System.Diagnostics;
using CodeAlta.Artifacts;
using CodeAlta.Testing;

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
    public async Task AChangeOfSeveralFiles_ReplacesTheFolderWhole()
    {
        await ArtifactFolderChange.ApplyAsync(_folder, async (copy, token) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            // A change that waits is awaited to its end: the copy does not take the place of the folder before.
            await Task.Delay(20, token);
            File.Move(Path.Combine(copy, "slides", "01.json"), Path.Combine(copy, "slides", "intro.json"));
            // While the change is made, the artifact is still the one it was.
            Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        }, CancellationToken.None);

        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "slides", "intro.json")));
        Assert.IsFalse(File.Exists(Path.Combine(_folder, "slides", "01.json")));
        Assert.AreEqual("kept beside the artifact", File.ReadAllText(Path.Combine(_folder, ".source.json")), "What the host keeps beside the artifact follows it.");
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root), "Nothing of the change is left beside the folder.");
    }

    [TestMethod]
    public async Task AChangeThatFailsHalfway_LeavesTheArtifactAsItWas()
    {
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await ArtifactFolderChange.ApplyAsync(_folder, async (copy, token) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            await Task.Delay(1, token);
            File.Delete(Path.Combine(copy, "slides", "01.json"));
            throw new InvalidOperationException("The second file could not be upgraded.");
        }, CancellationToken.None));

        // A change that is canceled, even when it ended its writing, changes nothing either.
        using var canceled = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            canceled.Cancel();
            return ValueTask.CompletedTask;
        }, canceled.Token));

        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.AreEqual("old shape", File.ReadAllText(Path.Combine(_folder, "slides", "01.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetDirectories(_root));
    }

    [TestMethod]
    public async Task AProcessThatStoppedInTheMiddle_IsRecoveredFromWhereverItStopped()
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

        // A change after a recovery works as any other, and a neighbour whose name starts the same is not touched: not
        // even one named as if a change had left it.
        Directory.CreateDirectory(_folder + "-notes");
        foreach (var theirs in new[] { ".changing-notes", ".replaced-2026", ".changing-held-me", ".changing-00000000000000aa-0a1b2c3d-copy" })
            Directory.CreateDirectory(_folder + theirs);
        ArtifactFolderChange.Recover(_folder);
        foreach (var theirs in new[] { ".changing-notes", ".replaced-2026", ".changing-held-me", ".changing-00000000000000aa-0a1b2c3d-copy" })
        {
            Assert.IsTrue(Directory.Exists(_folder + theirs), theirs);
            Directory.Delete(_folder + theirs);
        }

        await ArtifactFolderChange.ApplyAsync(_folder, Write("version 2"), CancellationToken.None);
        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.IsTrue(Directory.Exists(_folder + "-notes"));
        await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(async () => await ArtifactFolderChange.ApplyAsync(Path.Combine(_root, "missing"), Write("x"), CancellationToken.None));
    }

    [TestMethod]
    public async Task AChangeThatStillRuns_IsLeftAloneByARecovery_InThisProcessOrInAnother()
    {
        string? seen = null;
        await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            // Another reader of the folder recovers it while the change is made.
            ArtifactFolderChange.Recover(_folder);
            seen = Directory.Exists(copy) ? File.ReadAllText(Path.Combine(copy, "artifact.json")) : null;
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.AreEqual("version 2", seen, "The copy of a change that runs is not what an interrupted change left.");
        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetFileSystemEntries(_root), "The file a change holds goes with it.");
    }

    [TestMethod]
    public async Task AFolderNamedWithTheCharactersOfASearchPattern_IsChangedAndRecoveredAsAnyOther()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Windows takes no such name.");
        var starred = Path.Combine(_root, "de*k");
        Directory.CreateDirectory(starred);
        File.WriteAllText(Path.Combine(starred, "artifact.json"), "starred");
        Directory.CreateDirectory(_folder + ".changing-00000000000000aa-0a1b2c3d");

        ArtifactFolderChange.Recover(starred);

        Assert.IsTrue(Directory.Exists(_folder + ".changing-00000000000000aa-0a1b2c3d"), "What another folder left is not what this one left.");
        await ArtifactFolderChange.ApplyAsync(starred, Write("changed"), CancellationToken.None);
        Assert.AreEqual("changed", File.ReadAllText(Path.Combine(starred, "artifact.json")));
    }

    [TestMethod]
    public async Task AChange_SucceedsWhileAProcessUsesTheArtifactFolderAsItsWorkingDirectory()
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle nullHandle = File.OpenNullHandle();
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/D /Q /C \"echo READY & set /p _= & type artifact.json\"") { WorkingDirectory = _folder, RedirectStandardInput = true, RedirectStandardOutput = true, StandardErrorHandle = nullHandle, CreateNoWindow = true, InheritedHandles = [] }
            : new ProcessStartInfo("/bin/sh", ["-c", "echo READY; read _; cat artifact.json"]) { WorkingDirectory = _folder, RedirectStandardInput = true, RedirectStandardOutput = true, StandardErrorHandle = nullHandle, CreateNoWindow = true, InheritedHandles = [] };

        using var process = Process.Start(startInfo)!;
        try
        {
            var readyLine = await process.StandardOutput.ReadLineAsync().WithinAsync(TestTime.Seconds(10));
            Assert.AreEqual("READY", readyLine?.Trim(), "Child process should have initialized its working directory.");

            await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
            {
                File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
                File.Move(Path.Combine(copy, "slides", "01.json"), Path.Combine(copy, "slides", "intro.json"));
                Directory.CreateDirectory(Path.Combine(copy, "tokens"));
                File.WriteAllText(Path.Combine(copy, "tokens", "base.json"), "{\"color\":\"#fff\"}");
                return ValueTask.CompletedTask;
            }, CancellationToken.None);

            Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
            Assert.IsTrue(File.Exists(Path.Combine(_folder, "slides", "intro.json")));
            Assert.IsFalse(File.Exists(Path.Combine(_folder, "slides", "01.json")));
            Assert.AreEqual("{\"color\":\"#fff\"}", File.ReadAllText(Path.Combine(_folder, "tokens", "base.json")));
            CollectionAssert.AreEqual(new[] { _folder }, Directory.GetFileSystemEntries(_root));

            // Confirm the child process's working directory still resolves to the live artifact folder on both Windows and Unix.
            await process.StandardInput.WriteLineAsync("go");
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(10));
            await process.WaitForExitStatusAsync().WithinAsync(TestTime.Seconds(10));
            StringAssert.Contains(output, "version 2", "The process whose working directory is the artifact folder should still read updated files.");
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await process.WaitForExitStatusAsync();
        }
    }

    [TestMethod]
    public async Task AChange_SucceedsWhenAFileInsideIsOpenForReadingWithDeleteShare()
    {
        var slidePath = Path.Combine(_folder, "slides", "01.json");
        using var reader = new FileStream(slidePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            File.WriteAllText(Path.Combine(copy, "slides", "01.json"), "new shape");
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.AreEqual("new shape", File.ReadAllText(slidePath));
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetFileSystemEntries(_root));
    }

    [TestMethod]
    public void AnInterruptedInPlaceCommit_IsRecoveredBackToTheOriginalFolder()
    {
        const string id = "00000000000000aa-0a1b2c3d";
        var replaced = _folder + ".replaced-" + id;
        var changing = _folder + ".changing-" + id;
        var committing = _folder + ".committing-" + id;
        var stage = _folder + ".changing-stage-" + id;

        // Snapshot original v1 into .replaced-<id> and v2 into .changing-<id>.
        Directory.CreateDirectory(Path.Combine(replaced, "slides"));
        File.WriteAllText(Path.Combine(replaced, "artifact.json"), "version 1");
        File.WriteAllText(Path.Combine(replaced, "slides", "01.json"), "old shape");
        File.WriteAllText(Path.Combine(replaced, ".source.json"), "kept beside the artifact");

        Directory.CreateDirectory(changing);
        File.WriteAllText(Path.Combine(changing, "artifact.json"), "version 2");
        File.WriteAllText(committing, string.Empty);
        File.WriteAllText(stage, "partial staged file");

        // Mutate _folder to simulate a crash halfway through syncing.
        File.WriteAllText(Path.Combine(_folder, "artifact.json"), "version 2");
        File.Delete(Path.Combine(_folder, "slides", "01.json"));
        Directory.CreateDirectory(Path.Combine(_folder, "extra"));
        File.WriteAllText(Path.Combine(_folder, "extra", "orphan.txt"), "leftover");

        // User-owned neighbour files/folders with similar prefixes must never be touched.
        var userCommitting = _folder + ".committing-notes";
        var userStage = _folder + ".changing-stage-mine";
        File.WriteAllText(userCommitting, "mine");
        File.WriteAllText(userStage, "mine");

        // While a change holds its lock file open, Recover leaves all its markers and folders alone.
        var heldPath = _folder + ".changing-held-" + id;
        using (new FileStream(heldPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            ArtifactFolderChange.Recover(_folder);
            Assert.IsTrue(File.Exists(committing));
            Assert.IsTrue(Directory.Exists(replaced));
            Assert.IsTrue(Directory.Exists(changing));
            Assert.IsTrue(File.Exists(stage));
            Assert.AreEqual("version 2", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        }

        // Once the lock file is gone (process exited/crashed), Recover restores v1 and removes all debris.
        ArtifactFolderChange.Recover(_folder);

        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")));
        Assert.AreEqual("old shape", File.ReadAllText(Path.Combine(_folder, "slides", "01.json")));
        Assert.AreEqual("kept beside the artifact", File.ReadAllText(Path.Combine(_folder, ".source.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "extra")));
        Assert.IsFalse(File.Exists(committing));
        Assert.IsFalse(Directory.Exists(replaced));
        Assert.IsFalse(Directory.Exists(changing));
        Assert.IsFalse(File.Exists(stage));
        Assert.IsTrue(File.Exists(userCommitting));
        Assert.IsTrue(File.Exists(userStage));
        File.Delete(userCommitting);
        File.Delete(userStage);
    }

    [TestMethod]
    public async Task AChangeThatFailsDuringCommit_RollsBackTheFolderToHowItWas()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows sharing violation is used to trigger a mid-commit failure.");

        var lockedFile = Path.Combine(_folder, "slides", "01.json");
        using var blocker = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);

        var thrown = await Assert.ThrowsAsync<Exception>(async () => await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
        {
            File.WriteAllText(Path.Combine(copy, "artifact.json"), "version 2");
            File.WriteAllText(Path.Combine(copy, "slides", "01.json"), "new shape");
            Directory.CreateDirectory(Path.Combine(copy, "added"));
            File.WriteAllText(Path.Combine(copy, "added", "new.txt"), "hello");
            return ValueTask.CompletedTask;
        }, CancellationToken.None));

        Assert.IsTrue(thrown is IOException or UnauthorizedAccessException, $"Unexpected exception type: {thrown.GetType()}");
        Assert.AreEqual("version 1", File.ReadAllText(Path.Combine(_folder, "artifact.json")), "Already-updated files must be rolled back.");
        Assert.AreEqual("old shape", File.ReadAllText(lockedFile));
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "added")), "Newly added directories must be rolled back.");
        CollectionAssert.AreEqual(new[] { _folder }, Directory.GetFileSystemEntries(_root), "No commit debris should remain after rollback.");
    }

    [TestMethod]
    public async Task AChange_HandlesFileToDirectory_DirectoryToFile_EmptyDirectories_AndCaseOnlyRenames()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "assets"));
        Directory.CreateDirectory(Path.Combine(_folder, "obsolete"));
        Directory.CreateDirectory(Path.Combine(_folder, "was-dir"));
        File.WriteAllText(Path.Combine(_folder, "was-dir", "child.txt"), "child");
        File.WriteAllText(Path.Combine(_folder, "Notes.txt"), "hello");

        await ArtifactFolderChange.ApplyAsync(_folder, (copy, _) =>
        {
            // File -> directory
            File.Delete(Path.Combine(copy, "slides", "01.json"));
            Directory.CreateDirectory(Path.Combine(copy, "slides", "01.json"));
            File.WriteAllText(Path.Combine(copy, "slides", "01.json", "nested.txt"), "inside");

            // Directory -> file
            Directory.Delete(Path.Combine(copy, "was-dir"), recursive: true);
            File.WriteAllText(Path.Combine(copy, "was-dir"), "now a file");

            // Remove obsolete empty dir, keep assets empty dir, add new empty dir
            Directory.Delete(Path.Combine(copy, "obsolete"));
            Directory.CreateDirectory(Path.Combine(copy, "empty-new"));

            // Case-only rename (via intermediate name for case-insensitive filesystems)
            File.Move(Path.Combine(copy, "Notes.txt"), Path.Combine(copy, "notes.txt.tmp"));
            File.Move(Path.Combine(copy, "notes.txt.tmp"), Path.Combine(copy, "notes.txt"));
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.IsTrue(Directory.Exists(Path.Combine(_folder, "slides", "01.json")));
        Assert.AreEqual("inside", File.ReadAllText(Path.Combine(_folder, "slides", "01.json", "nested.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "was-dir")));
        Assert.AreEqual("now a file", File.ReadAllText(Path.Combine(_folder, "was-dir")));
        Assert.IsTrue(Directory.Exists(Path.Combine(_folder, "assets")));
        Assert.IsTrue(Directory.Exists(Path.Combine(_folder, "empty-new")));
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "obsolete")));

        var rootFileNames = Directory.EnumerateFiles(_folder).Select(Path.GetFileName).ToArray();
        CollectionAssert.Contains(rootFileNames, "notes.txt", "Case-only rename should update the on-disk filename casing.");
        CollectionAssert.DoesNotContain(rootFileNames, "Notes.txt");
    }

    private static Func<string, CancellationToken, ValueTask> Write(string manifest) => (copy, _) =>
    {
        File.WriteAllText(Path.Combine(copy, "artifact.json"), manifest);
        return ValueTask.CompletedTask;
    };
}
