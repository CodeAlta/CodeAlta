using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Snippets;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Testing;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class SnippetsRpcTests
{
    private const string Epoch = "1a2b3c4d-5e6f-7a8b-9c0d-1e2f3a4b5c6d";

    [TestMethod]
    public async Task ListSaveMoveDeleteAndWatch_WorkAcrossScopesAndReportStatuses()
    {
        var root = Directory.CreateTempSubdirectory("codealta-snippets-rpc-").FullName;
        try
        {
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName };
            var projects = new ProjectCatalog(options);
            var spaces = new SpaceCatalog(projects);
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "app")).FullName);
            var catalog = new SnippetCatalog(options);
            var service = new SnippetsService(catalog, projects, spaces, Epoch);

            Assert.AreEqual("unavailable", (await new SnippetsService().ListAsync(new(Epoch, null, null), default)).Status);
            Assert.AreEqual("stale_epoch", (await service.ListAsync(new("wrong", null, null), default)).Status);
            Assert.AreEqual("not_found", (await service.ListAsync(new(Epoch, "unknown-project", null), default)).Status);

            // Start watching changes before mutating.
            using var watchCts = new CancellationTokenSource();
            await using var enumerator = service.WatchAsync(new(Epoch), watchCts.Token).GetAsyncEnumerator(watchCts.Token);
            Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WithinAsync(TestTime.Seconds(5), "initial snippets watch event"));
            Assert.AreEqual(0, enumerator.Current.Revision);

            var global = await service.SaveAsync(new(Epoch, "global", null, null, null, "Global 1", "Global body", 1, null, false), default);
            Assert.AreEqual("ok", global.Status);
            Assert.IsNotNull(global.Snippet);
            Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WithinAsync(TestTime.Seconds(5), "watch event after global save"));
            Assert.AreEqual(1, enumerator.Current.Revision);
            Assert.AreEqual("global", enumerator.Current.Scope);

            var space = await service.SaveAsync(new(Epoch, "space", null, "default", null, "Space 1", "Space body", 1, null, false), default);
            Assert.AreEqual("ok", space.Status);

            var proj = await service.SaveAsync(new(Epoch, "project", project.Id, null, null, "Project 1", "Project body", 1, null, false), default);
            Assert.AreEqual("ok", proj.Status);

            // Verify project > space > global precedence in RPC listing & JSON serialization.
            var listed = await service.ListAsync(new(Epoch, project.Id, "default"), default);
            Assert.AreEqual("ok", listed.Status);
            Assert.HasCount(3, listed.Items);
            Assert.AreEqual(1, listed.Items.Single(s => s.Scope == "project").EffectiveShortcut);
            Assert.AreEqual("project", listed.Items.Single(s => s.Scope == "space").OverriddenByScope);
            Assert.AreEqual("project", listed.Items.Single(s => s.Scope == "global").OverriddenByScope);
            StringAssert.Contains(JsonSerializer.Serialize(listed, DesktopJsonContext.Default.SnippetsListResponse), "\"effectiveShortcut\":1");

            // Same-scope shortcut conflict refused when replaceShortcut=false, displaced when true.
            var taken = await service.SaveAsync(new(Epoch, "global", null, null, null, "Global 1b", "Other", 1, null, false), default);
            Assert.AreEqual("shortcut_taken", taken.Status);
            Assert.AreEqual(global.Snippet.Id, taken.Displaced?.Id);

            // Stale revision conflict on update.
            var conflict = await service.SaveAsync(new(Epoch, "project", project.Id, null, proj.Snippet!.Id, "Edit", "Body", 1, "bad-rev", false), default);
            Assert.AreEqual("conflict", conflict.Status);

            // Move project snippet to global with shortcut displacement.
            var moved = await service.MoveAsync(new(Epoch, "project", "global", project.Id, "default", null, null, proj.Snippet.Id, true, proj.Snippet.Revision), default);
            Assert.AreEqual("ok", moved.Status);
            Assert.AreEqual("global", moved.Snippet?.Scope);
            Assert.AreEqual(global.Snippet.Id, moved.Displaced?.Id);

            var staleDelete = await service.DeleteAsync(new(Epoch, "global", null, null, moved.Snippet!.Id, "old"), default);
            Assert.AreEqual("conflict", staleDelete.Status);
            var staleMove = await service.MoveAsync(new(Epoch, "global", "project", project.Id, "default", null, null, moved.Snippet.Id, true, "old"), default);
            Assert.AreEqual("conflict", staleMove.Status);

            // Delete moved snippet.
            var deleted = await service.DeleteAsync(new(Epoch, "global", null, null, moved.Snippet!.Id, moved.Snippet.Revision), default);
            Assert.AreEqual("ok", deleted.Status);
            Assert.AreEqual("not_found", (await service.DeleteAsync(new(Epoch, "global", null, null, moved.Snippet.Id, moved.Snippet.Revision), default)).Status);

            watchCts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask().WithinAsync(TestTime.Seconds(5), "watch cancellation"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task SettingsFilesService_ListsSnippetsFoldersAndLocatesSnippetFiles()
    {
        var root = Directory.CreateTempSubdirectory("codealta-snippets-files-").FullName;
        try
        {
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(root, "global")).FullName };
            var projects = new ProjectCatalog(options);
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "app")).FullName);
            var catalog = new SnippetCatalog(options);
            var saved = await catalog.SaveAsync(new SnippetSaveRequest(SnippetScope.Project, null, project.ProjectPath, null, "Check", "Run tests."));
            Assert.AreEqual(SnippetSaveStatus.Ok, saved.Status);

            var revealed = new List<string>();
            var files = new SettingsFilesService(projects, Epoch, new DiskFolders(), new DesktopEditorView(), reveal: path => { revealed.Add(path); return true; })
            {
                Snippets = catalog,
            };

            var list = await files.ListAsync(new(Epoch, project.Id, "snippets"), default);
            Assert.AreEqual("ok", list.Status);
            Assert.HasCount(2, list.Locations);
            Assert.AreEqual("Global", list.Locations[0].Scope);
            Assert.AreEqual("Project", list.Locations[1].Scope);

            var reveal = await files.RevealAsync(new(Epoch, project.Id, "snippet", "project", saved.Snippet!.Id), default);
            Assert.AreEqual("ok", reveal.Status);
            Assert.HasCount(1, revealed);
            Assert.AreEqual(Path.GetFullPath(saved.Snippet.FilePath), revealed[0]);
            var spaceId = new string('s', 64);
            var spaced = await catalog.SaveAsync(new(SnippetScope.Space, spaceId, null, "same", "Team", "Text"));
            var global = await catalog.SaveAsync(new(SnippetScope.Global, null, null, "same", "Global", "Text"));
            var folders = await files.ListAsync(new(Epoch, null, "snippets", spaceId), default);
            Assert.AreEqual(catalog.SpaceFolder(spaceId), folders.Locations.Single(l => l.Scope == "Space").Path);
            Assert.AreEqual("ok", (await files.RevealAsync(new(Epoch, null, "snippet", "space", "same", spaceId), default)).Status);
            Assert.AreEqual("ok", (await files.RevealAsync(new(Epoch, null, "snippet", "global", "same"), default)).Status);
            Assert.AreEqual(spaced.Snippet!.FilePath, revealed[1]);
            Assert.AreEqual(global.Snippet!.FilePath, revealed[2]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
