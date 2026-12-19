using CodeAlta.Catalog;
using CodeAlta.Catalog.Snippets;
using CodeAlta.Testing;

namespace CodeAlta.Catalog.Tests;

[TestClass]
public sealed class SnippetCatalogTests
{
    [TestMethod]
    public async Task SaveListUpdateDelete_RoundTripsAcrossAllScopes()
    {
        using var root = TestTempDirectory.Create();
        var projectDir = Path.Combine(root.Path, "repo");
        Directory.CreateDirectory(projectDir);
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });
        var events = new List<SnippetChangeEvent>();
        catalog.Changed += events.Add;

        var globalSaved = await catalog.SaveAsync(new SnippetSaveRequest(
            SnippetScope.Global, null, null, null, "Global Greeting", "Hello from global\nSecond line", Shortcut: 1));
        Assert.AreEqual(SnippetSaveStatus.Ok, globalSaved.Status);
        Assert.IsNotNull(globalSaved.Snippet);
        Assert.AreEqual("global-greeting", globalSaved.Snippet.Id);
        Assert.AreEqual("Hello from global\nSecond line", globalSaved.Snippet.Body);
        Assert.IsTrue(File.Exists(Path.Combine(catalog.GlobalFolder, "global-greeting.md")));

        var spaceSaved = await catalog.SaveAsync(new SnippetSaveRequest(
            SnippetScope.Space, "work", null, null, "Space Checklist", "Check CI before merge.", Shortcut: 2));
        Assert.AreEqual(SnippetSaveStatus.Ok, spaceSaved.Status);
        Assert.IsNotNull(spaceSaved.Snippet);
        Assert.AreEqual("work", spaceSaved.Snippet.SpaceId);

        var projectSaved = await catalog.SaveAsync(new SnippetSaveRequest(
            SnippetScope.Project, null, projectDir, null, "Project Review", "Run dotnet test -c Debug.", Shortcut: 3));
        Assert.AreEqual(SnippetSaveStatus.Ok, projectSaved.Status);
        Assert.IsNotNull(projectSaved.Snippet);
        Assert.IsTrue(File.Exists(Path.Combine(SnippetCatalog.ProjectFolder(projectDir), "project-review.md")));

        var listed = catalog.List(projectDir, "work");
        Assert.HasCount(3, listed);
        Assert.AreEqual(1, listed.Single(s => s.Id == "global-greeting").EffectiveShortcut);
        Assert.AreEqual(2, listed.Single(s => s.Id == "space-checklist").EffectiveShortcut);
        Assert.AreEqual(3, listed.Single(s => s.Id == "project-review").EffectiveShortcut);

        // Update with matching revision succeeds; stale revision conflicts.
        var updated = await catalog.SaveAsync(new SnippetSaveRequest(
            SnippetScope.Project, null, projectDir, projectSaved.Snippet.Id,
            "Project Review Updated", "Run full test suite.", Shortcut: 4, ExpectedRevision: projectSaved.Snippet.Revision));
        Assert.AreEqual(SnippetSaveStatus.Ok, updated.Status);
        Assert.AreEqual(4, updated.Snippet!.Shortcut);

        var conflict = await catalog.SaveAsync(new SnippetSaveRequest(
            SnippetScope.Project, null, projectDir, projectSaved.Snippet.Id,
            "Stale", "Stale body", Shortcut: 5, ExpectedRevision: "stale-rev"));
        Assert.AreEqual(SnippetSaveStatus.Conflict, conflict.Status);

        var deleted = await catalog.DeleteAsync(SnippetScope.Space, "space-checklist", spaceId: "work");
        Assert.AreEqual(SnippetDeleteStatus.Ok, deleted.Status);
        Assert.AreEqual(SnippetDeleteStatus.NotFound, (await catalog.DeleteAsync(SnippetScope.Space, "space-checklist", spaceId: "work")).Status);
        Assert.IsGreaterThanOrEqualTo(5, events.Count);
    }

    [TestMethod]
    public async Task ShortcutPrecedence_ProjectOverridesSpaceOverridesGlobal()
    {
        using var root = TestTempDirectory.Create();
        var projectDir = Path.Combine(root.Path, "repo");
        Directory.CreateDirectory(projectDir);
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });

        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "g1", "Global 1", "global-body-1", Shortcut: 1));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "g2", "Global 2", "global-body-2", Shortcut: 2));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Space, "team", null, "s1", "Space 1", "space-body-1", Shortcut: 1));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Space, "team", null, "s2", "Space 2", "space-body-2", Shortcut: 2));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Project, null, projectDir, "p1", "Project 1", "project-body-1", Shortcut: 1));

        var listed = catalog.List(projectDir, "team");
        var p1 = listed.Single(s => s.Id == "p1");
        var s1 = listed.Single(s => s.Id == "s1");
        var g1 = listed.Single(s => s.Id == "g1");
        var s2 = listed.Single(s => s.Id == "s2");
        var g2 = listed.Single(s => s.Id == "g2");

        Assert.AreEqual(1, p1.EffectiveShortcut);
        Assert.IsNull(p1.OverriddenByScope);

        Assert.IsNull(s1.EffectiveShortcut);
        Assert.AreEqual(SnippetScope.Project, s1.OverriddenByScope);

        Assert.IsNull(g1.EffectiveShortcut);
        Assert.AreEqual(SnippetScope.Project, g1.OverriddenByScope);

        Assert.AreEqual(2, s2.EffectiveShortcut);
        Assert.IsNull(s2.OverriddenByScope);

        Assert.IsNull(g2.EffectiveShortcut);
        Assert.AreEqual(SnippetScope.Space, g2.OverriddenByScope);
    }

    [TestMethod]
    public async Task SameScopeShortcutCollision_RefusesByDefaultAndDisplacesWhenAllowed()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });

        var first = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "First", "First text", Shortcut: 3));
        Assert.AreEqual(SnippetSaveStatus.Ok, first.Status);

        var blocked = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Second", "Second text", Shortcut: 3, ReplaceShortcut: false));
        Assert.AreEqual(SnippetSaveStatus.ShortcutTaken, blocked.Status);
        Assert.AreEqual("first", blocked.Displaced?.Id);

        var replaced = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Second", "Second text", Shortcut: 3, ReplaceShortcut: true));
        Assert.AreEqual(SnippetSaveStatus.Ok, replaced.Status);
        Assert.AreEqual("first", replaced.Displaced?.Id);
        Assert.IsNull(replaced.Displaced?.Shortcut);

        var listed = catalog.List(null, null);
        Assert.IsNull(listed.Single(s => s.Id == "first").Shortcut);
        Assert.AreEqual(3, listed.Single(s => s.Id == "second").EffectiveShortcut);
    }

    [TestMethod]
    public async Task DuplicateTitles_AllocateUniqueSlugs_AndExplicitCreateFailsIfExists()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });

        var a = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Review: Diff!", "Body A"));
        var b = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Review: Diff!", "Body B"));
        Assert.AreEqual("review-diff", a.Snippet!.Id);
        Assert.AreEqual("review-diff-2", b.Snippet!.Id);

        var exists = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "review-diff", "Another", "Body C"));
        Assert.AreEqual(SnippetSaveStatus.Exists, exists.Status);
    }

    [TestMethod]
    public async Task MoveAsync_MovesAcrossScopesAndHandlesShortcutDisplacement()
    {
        using var root = TestTempDirectory.Create();
        var projectDir = Path.Combine(root.Path, "repo");
        Directory.CreateDirectory(projectDir);
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });

        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "existing", "Existing Global", "Global body", Shortcut: 5));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Project, null, projectDir, "local", "Local Snippet", "Local body", Shortcut: 5));

        var blocked = await catalog.MoveAsync(SnippetScope.Project, "local", SnippetScope.Global, sourceProjectPath: projectDir, replaceShortcut: false);
        Assert.AreEqual(SnippetSaveStatus.ShortcutTaken, blocked.Status);
        Assert.IsNotNull(catalog.Get(SnippetScope.Project, "local", projectPath: projectDir), "Source must stay intact on failed move.");

        var moved = await catalog.MoveAsync(SnippetScope.Project, "local", SnippetScope.Global, sourceProjectPath: projectDir, replaceShortcut: true);
        Assert.AreEqual(SnippetSaveStatus.Ok, moved.Status);
        Assert.AreEqual(SnippetScope.Global, moved.Snippet!.Scope);
        Assert.IsNull(catalog.Get(SnippetScope.Project, "local", projectPath: projectDir));
        Assert.IsNull(catalog.Get(SnippetScope.Global, "existing")!.Shortcut);
    }

    [TestMethod]
    public async Task CorruptAndOversizedFiles_AreSkippedGracefully_AndOrphanSpacesAreDetected()
    {
        using var root = TestTempDirectory.Create();
        var warnings = new List<string>();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") }, warnings.Add);

        Directory.CreateDirectory(catalog.GlobalFolder);
        await File.WriteAllTextAsync(Path.Combine(catalog.GlobalFolder, "bad.md"), "not frontmatter at all");
        await File.WriteAllTextAsync(Path.Combine(catalog.GlobalFolder, "huge.md"), new string('x', SnippetCatalog.MaximumFileBytes + 1024));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "good", "Good", "Valid text"));
        await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Space, "deleted-space", null, "orphan", "Orphan", "Still here"));

        var listed = catalog.List(null, null);
        Assert.HasCount(1, listed);
        Assert.AreEqual("good", listed[0].Id);
        Assert.IsGreaterThanOrEqualTo(2, warnings.Count);

        var orphans = catalog.ListOrphanSpaceIds(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "default" });
        CollectionAssert.AreEqual(new[] { "deleted-space" }, orphans.ToArray());
    }

    [TestMethod]
    public async Task Validation_RejectsInvalidInputs()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "global") });

        Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "", "body"))).Status);
        Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Title", "   "))).Status);
        Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, null, "Title", "body", Shortcut: 10))).Status);
        Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Global, null, null, "CON", "Title", "body"))).Status);
        Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Project, null, null, null, "Title", "body"))).Status);
        foreach (var invalid in new[] { "../escape", "aux.log", "team.", "com9", "dev:ads", "foo/bar", "a\\b" })
            Assert.AreEqual(SnippetSaveStatus.Invalid, (await catalog.SaveAsync(new(SnippetScope.Space, invalid, null, null, "Title", "body"))).Status);
        Assert.AreEqual(SnippetSaveStatus.Ok, (await catalog.SaveAsync(new(SnippetScope.Space, "team.dev", null, null, "Title", "body"))).Status);
    }

    [TestMethod]
    public async Task MalformedAndUnlistedFilesCannotBeOverwrittenOrClearAnotherShortcut()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        var holder = await catalog.SaveAsync(new(SnippetScope.Global, null, null, "holder", "Title", "Text", 2));
        var path = Path.Combine(catalog.GlobalFolder, "invalid.md");
        await File.WriteAllTextAsync(path, "---\n---\ntext");
        Assert.IsNull(catalog.Get(SnippetScope.Global, "invalid"));
        var result = await catalog.SaveAsync(new(SnippetScope.Global, null, null, "invalid", "Title", "New", 2, ReplaceShortcut: true));
        Assert.AreEqual(SnippetSaveStatus.Exists, result.Status);
        Assert.AreEqual("---\n---\ntext", await File.ReadAllTextAsync(path));
        Assert.AreEqual(holder.Snippet!.Revision, catalog.Get(SnippetScope.Global, "holder")!.Revision);
        var unique = await catalog.SaveAsync(new(SnippetScope.Global, null, null, null, "Invalid", "New"));
        Assert.AreEqual("invalid-2", unique.Snippet!.Id);
        for (var i = 2; i < SnippetCatalog.MaximumFilesPerScope; i++)
            File.Copy(holder.Snippet.FilePath, Path.Combine(catalog.GlobalFolder, $"copy-{i}.md"));
        var full = await catalog.SaveAsync(new(SnippetScope.Global, null, null, null, "Last", "Body"));
        Assert.AreEqual(SnippetSaveStatus.Invalid, full.Status);
    }

    [TestMethod]
    public async Task RevisionsDetectEqualLengthEditsEvenWhenTimestampIsUnchanged()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        var request = new SnippetSaveRequest(SnippetScope.Global, null, null, "test", "Hi", "old");
        var saved = (await catalog.SaveAsync(request)).Snippet!;
        var time = File.GetLastWriteTimeUtc(saved.FilePath);
        await File.WriteAllTextAsync(saved.FilePath, (await File.ReadAllTextAsync(saved.FilePath)).Replace("old", "new", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(saved.FilePath, time);
        Assert.AreEqual(SnippetSaveStatus.Conflict, (await catalog.SaveAsync(request with { ExpectedRevision = saved.Revision })).Status);
        Assert.AreEqual("new", catalog.Get(SnippetScope.Global, saved.Id)!.Body);
    }

    [TestMethod]
    public async Task FrontMatterSupportsQuotedScalarsCommentsAndMultilineTitlesWithoutChangingBody()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        const string body = "---\r\n# Title\r\n---\r\n: '\\'\r\n\r\n";
        foreach (var title in new[] { "---", "ends:", "O'Brien", "true", "1", "null", "# hi: \"quoted\" \\ path", "日本語\t# test", "first\nsecond" })
        {
            var saved = (await catalog.SaveAsync(new(SnippetScope.Global, null, null, null, title, body))).Snippet!;
            Assert.AreEqual(title.ReplaceLineEndings(" "), saved.Title);
            Assert.AreEqual(body.ReplaceLineEndings("\n"), saved.Body);
        }

        var path = Path.Combine(catalog.GlobalFolder, "manual.md");
        await File.WriteAllTextAsync(path, "---\ntitle: 'It''s: # mine' # note\nshortcut: 3 # slot\n---\nbody");
        Assert.AreEqual("It's: # mine", catalog.Get(SnippetScope.Global, "manual")?.Title);
        await File.WriteAllTextAsync(path, "---\ntitle: >-\n  First\n  second\n---\nbody");
        Assert.AreEqual("First second", catalog.Get(SnippetScope.Global, "manual")?.Title);
    }

    [TestMethod]
    public async Task NearestProjectWinsOverAlphabeticallyEarlierInheritedShortcut()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = Path.Combine(root.Path, "profile") });
        var child = Directory.CreateDirectory(Path.Combine(root.Path, "child")).FullName;
        await catalog.SaveAsync(new(SnippetScope.Project, null, root.Path, "a", "Root", "parent", 1));
        await catalog.SaveAsync(new(SnippetScope.Project, null, child, "z", "Local", "child", 1));
        Assert.AreEqual("z", catalog.List(child, null, [root.Path]).Single(s => s.EffectiveShortcut == 1).Id);
    }

    [TestMethod]
    public async Task QuickMoveAndUndoCheckBothRevisionsAndRestoreBothScopes()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        await catalog.SaveAsync(new(SnippetScope.Space, "team", null, "original", "Original", "Space", 1));
        await catalog.SaveAsync(new(SnippetScope.Global, null, null, "other", "Other", "Global", 1));
        var quick = await catalog.SaveAsync(new(SnippetScope.Space, "team", null, "quick", "Quick", "Text", 1, ReplaceShortcut: true));
        var removal = new SnippetRemoval(quick.Snippet!.Revision, "original", quick.Displaced!.Revision);
        var refused = await catalog.MoveAsync(SnippetScope.Space, "quick", SnippetScope.Global, "team", replaceShortcut: true,
            removal: removal with { RestoreRevision = "stale" });
        Assert.AreEqual(SnippetSaveStatus.Conflict, refused.Status);
        Assert.IsNull(catalog.Get(SnippetScope.Global, "quick"));
        Assert.AreEqual(1, catalog.Get(SnippetScope.Global, "other")!.Shortcut);
        var moved = await catalog.MoveAsync(SnippetScope.Space, "quick", SnippetScope.Global, "team", replaceShortcut: true,
            removal: removal, edits: new("Renamed", "Text", 1));
        Assert.AreEqual("Renamed", moved.Snippet!.Title);
        Assert.AreEqual(1, catalog.Get(SnippetScope.Space, "original", "team")!.Shortcut);
        var undo = new SnippetRemoval(moved.Snippet.Revision, "other", moved.Displaced!.Revision);
        Assert.AreEqual(SnippetDeleteStatus.Conflict, (await catalog.DeleteAsync(SnippetScope.Global, "quick", removal: undo with { ExpectedRevision = "stale" })).Status);
        Assert.AreEqual(SnippetDeleteStatus.Conflict, (await catalog.DeleteAsync(SnippetScope.Global, "quick", removal: undo with { RestoreRevision = "stale" })).Status);
        Assert.AreEqual(SnippetDeleteStatus.Ok, (await catalog.DeleteAsync(SnippetScope.Global, "quick", removal: undo)).Status);
        Assert.AreEqual(1, catalog.Get(SnippetScope.Global, "other")!.Shortcut);
    }

    [TestMethod]
    public async Task LinkedProfileStoreAndProjectLockAreRefused()
    {
        using var root = TestTempDirectory.Create();
        var catalog = new SnippetCatalog(new CatalogOptions { GlobalRoot = root.Path });
        var outside = Directory.CreateDirectory(Path.Combine(root.Path, "outside")).FullName;
        var folder = Directory.CreateDirectory(SnippetCatalog.ProjectFolder(root.Path)).FullName;
        var target = Path.Combine(outside, "missing");
        try
        {
            Directory.CreateSymbolicLink(catalog.SnippetsRoot, outside);
            File.CreateSymbolicLink(Path.Combine(folder, ".scope.lock"), target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Inconclusive("Symbolic links unavailable: " + ex.Message);
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.SaveAsync(new(SnippetScope.Global, null, null, "test", "Test", "Body")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => catalog.SaveAsync(new(SnippetScope.Project, null, root.Path, "test", "Test", "Body")));
        Assert.IsEmpty(Directory.GetFileSystemEntries(outside));
    }

    [TestMethod]
    public void PathCheckAcceptsVolumeRootsAndRefusesSiblingPrefixesAndTraversal()
    {
        using var root = TestTempDirectory.Create();
        CodeAlta.Core.IO.LinkFreePath.Check(Path.GetPathRoot(root.Path)!, Path.Combine(Path.GetPathRoot(root.Path)!, "codealta-snippet-test"));
        Assert.Throws<UnauthorizedAccessException>(() => CodeAlta.Core.IO.LinkFreePath.Check(root.Path, root.Path + "-other"));
        Assert.Throws<UnauthorizedAccessException>(() => CodeAlta.Core.IO.LinkFreePath.Check(root.Path, Path.Combine(root.Path, "..", "other")));
    }

    [TestMethod]
    public async Task ConcurrentCreatesUseTheSameLockAcrossCatalogsAndOnlyOneUpdateWins()
    {
        using var root = TestTempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        var first = new SnippetCatalog(options);
        var second = new SnippetCatalog(options);
        var request = new SnippetSaveRequest(SnippetScope.Global, null, null, "one", "Title", "Text");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SnippetSaveResult> Save(SnippetCatalog catalog)
        {
            await start.Task;
            return await catalog.SaveAsync(request);
        }
        var a = Save(first);
        var b = Save(second);
        start.SetResult();
        var results = await Task.WhenAll(a, b).WithinAsync(TestTime.Seconds(10), "concurrent snippet creates");
        CollectionAssert.AreEquivalent(new[] { SnippetSaveStatus.Ok, SnippetSaveStatus.Exists }, results.Select(result => result.Status).ToArray());
        var revision = first.Get(SnippetScope.Global, "one")!.Revision;
        request = request with { ExpectedRevision = revision, Body = "Next" };
        start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a = Save(first);
        b = Save(second);
        start.SetResult();
        results = await Task.WhenAll(a, b).WithinAsync(TestTime.Seconds(10), "concurrent snippet edits");
        CollectionAssert.AreEquivalent(new[] { SnippetSaveStatus.Ok, SnippetSaveStatus.Conflict }, results.Select(result => result.Status).ToArray());
    }

    private sealed class TestTempDirectory : IDisposable
    {
        private TestTempDirectory(string path) => Path = path;
        public string Path { get; }
        public static TestTempDirectory Create() => new(Directory.CreateTempSubdirectory("codealta-snippets-").FullName);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
