using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Artifacts;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactCatalogIndexTests
{
    private string _root = null!;
    private ProjectCatalog _projects = null!;
    private ApplicationDatabase _database = null!;
    private ArtifactService _service = null!;
    private ArtifactCatalogIndex _index = null!;
    private ProjectDescriptor _contoso = null!;

    [TestInitialize]
    public async Task CreateRoot()
    {
        Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-catalog-" + Guid.NewGuid().ToString("N")));
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        Directory.CreateDirectory(options.GlobalRoot);
        _projects = new ProjectCatalog(options);
        _database = ApplicationDatabase.Create(options);
        _service = new ArtifactService(new ArtifactServiceOptions { Types = static () => [new(PageArtifactType.Contribution, "artifacts")] });
        // A search looks at the files every time: a test changes them and searches at once.
        _index = new ArtifactCatalogIndex(new ArtifactCatalogStore(_database), _projects) { MaximumAge = TimeSpan.Zero };
        _contoso = await AddProjectAsync("contoso");
    }

    [TestCleanup]
    public async Task DeleteRoot()
    {
        await _database.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task TheIndex_FollowsTheMapsAndTheManifests_AndReadsOnlyWhatChanged()
    {
        Assert.AreEqual(new ArtifactCatalogSync(0, 0, 0), await _index.SyncAsync());
        var metrics = await AddArtifactAsync(_contoso, "q4-metrics", "Q4 metrics", "Revenue and churn of the quarter.", "finance");
        await AddArtifactAsync(_contoso, "roadmap", "Roadmap");

        Assert.AreEqual(new ArtifactCatalogSync(2, 2, 0), await _index.SyncAsync());
        Assert.AreEqual(new ArtifactCatalogSync(2, 0, 0), await _index.SyncAsync(), "A row whose artifact did not change is not read again.");
        var item = (await _index.QueryAsync(new ArtifactCatalogQuery { Label = "finance" }))!.Items.Single();
        var manifest = ArtifactService.ReadManifest(metrics).Manifest!;
        Assert.AreEqual((manifest.Id, "Q4 metrics", "Revenue and churn of the quarter.", "page", ArtifactManifestState.Current),
            (item.ArtifactId, item.Title, item.Description, item.Type, item.State));
        Assert.AreEqual((_contoso.Id, _contoso.DisplayName, "q4-metrics", ArtifactCatalogScopes.Repository, "folder", metrics),
            (item.ProjectId, item.ProjectName, item.Key, item.Scope, item.StoreId, item.LocalPath));
        Assert.AreEqual(ProjectCatalog.DeriveSubProjectId(_contoso.Id, "q4-metrics"), item.SubProjectId);
        Assert.IsFalse(item.NeedsTrust);
        Assert.IsNull(item.ProblemCode);

        // A card that changes, code that appears, a manifest that breaks: each is one row read again.
        await _service.UpdateCardAsync(metrics, static card => card with { Title = "Q4 metrics (final)", Color = "#2d72d2" }, null, null, CancellationToken.None);
        Assert.AreEqual(new ArtifactCatalogSync(2, 1, 0), await _index.SyncAsync());
        Assert.AreEqual(("Q4 metrics (final)", "#2d72d2"), ((await Find("final")).Title, (await Find("final")).Color));
        // A folder of code says that a trust may be needed, whatever is in it yet: no file added later is missed.
        Directory.CreateDirectory(Path.Combine(metrics, "plugin", "parts"));
        Assert.IsTrue((await Find("final")).NeedsTrust);
        await File.WriteAllTextAsync(Path.Combine(metrics, "plugin", "parts", "part.cs"), "// code");
        Assert.IsTrue((await Find("final")).NeedsTrust);
        await File.WriteAllTextAsync(Path.Combine(metrics, ArtifactManifest.FileName), "{ not json");
        var broken = (await _index.QueryAsync(new ArtifactCatalogQuery()))!.Items.Single(candidate => candidate.LocalPath == metrics);
        Assert.AreEqual(ArtifactManifestState.Invalid, broken.State);
        Assert.IsNotNull(broken.ProblemCode);
        Assert.IsNull(broken.Title);

        // An artifact that leaves the map leaves the index; its folder stays.
        Assert.IsTrue(ProjectManifestEditor.RemoveProject(_contoso.ProjectPath, "q4-metrics").Succeeded);
        Assert.AreEqual(new ArtifactCatalogSync(1, 0, 1), await _index.SyncAsync());
        Assert.IsTrue(Directory.Exists(metrics));
        CollectionAssert.AreEqual(new[] { "Roadmap" }, (await _index.QueryAsync(new ArtifactCatalogQuery()))!.Items.Select(static candidate => candidate.Title).ToArray());

        async Task<ArtifactCatalogItem> Find(string text) => (await _index.QueryAsync(new ArtifactCatalogQuery { Text = text }))!.Items.Single();
    }

    [TestMethod]
    public async Task ASearch_FindsByWordsAsTheyAreTyped_AndReadsNoneOfThemAsAnOperator()
    {
        var fabrikam = await AddProjectAsync("fabrikam");
        await AddArtifactAsync(_contoso, "q4-metrics", "Q4 metrics", "Revenue and churn of the quarter.", "finance", "2026");
        await AddArtifactAsync(_contoso, "resume", "Résumé of the année", "A summary.");
        await AddArtifactAsync(fabrikam, "metrics", "Fleet metrics", "Machines and their load.", "ops");

        async Task<string?[]> Titles(ArtifactCatalogQuery query) => [.. (await _index.QueryAsync(query))!.Items.Select(static item => item.Title)];
        CollectionAssert.AreEqual(new[] { "Fleet metrics", "Q4 metrics", "Résumé of the année" }, await Titles(new ArtifactCatalogQuery()), "Without words, by title.");
        CollectionAssert.AreEquivalent(new[] { "Fleet metrics", "Q4 metrics" }, await Titles(new ArtifactCatalogQuery { Text = "metrics" }));
        CollectionAssert.AreEqual(new[] { "Q4 metrics" }, await Titles(new ArtifactCatalogQuery { Text = "metrics", ProjectId = _contoso.Id }));
        CollectionAssert.AreEqual(new[] { "Q4 metrics" }, await Titles(new ArtifactCatalogQuery { Text = "quarter rev" }), "Every word, the last one as the start of a word.");
        CollectionAssert.AreEqual(new[] { "Résumé of the année" }, await Titles(new ArtifactCatalogQuery { Text = "resume annee" }), "Without the accents.");
        CollectionAssert.AreEqual(new[] { "Fleet metrics" }, await Titles(new ArtifactCatalogQuery { Text = "fabrikam" }), "By the name of the project.");
        CollectionAssert.AreEqual(new[] { "Q4 metrics" }, await Titles(new ArtifactCatalogQuery { Text = "finance" }), "By a label.");
        CollectionAssert.AreEqual(new[] { "Q4 metrics" }, await Titles(new ArtifactCatalogQuery { Label = "2026" }));
        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Label = "20" })).Length, "A label is matched whole.");
        Assert.AreEqual(3, (await Titles(new ArtifactCatalogQuery { Type = "page" })).Length);
        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Type = "slides" })).Length);
        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Scope = ArtifactCatalogScopes.Scratch })).Length);
        var first = (await _index.QueryAsync(new ArtifactCatalogQuery { Limit = 1 }))!;
        Assert.AreEqual((1, true), (first.Items.Count, first.Truncated));
        Assert.IsFalse((await _index.QueryAsync(new ArtifactCatalogQuery { Limit = 3 }))!.Truncated);
        // A folder is asked before the limit applies: the best match of another project does not take the place of this one's.
        var here = (await _index.QueryAsync(new ArtifactCatalogQuery { Text = "metrics", Folder = _contoso.ProjectPath + Path.DirectorySeparatorChar, Limit = 1 }))!;
        Assert.AreEqual(("Q4 metrics", false), (here.Items.Single().Title, here.Truncated));
        CollectionAssert.AreEqual(new[] { "Fleet metrics" }, await Titles(new ArtifactCatalogQuery { Folder = Path.Combine(fabrikam.ProjectPath, "artifacts", "metrics") }));
        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Folder = _contoso.ProjectPath[..^1] })).Length, "A folder is no start of a name.");

        // What is typed is words, whatever it looks like: no operator, no column, no syntax error.
        foreach (var text in new[] { "metrics OR summary", "title:metrics", "\"metrics", "metrics*", "NOT metrics", "(metrics", "metrics AND", "^metrics", "a\" OR \"b", "met\0rics", "metrics\u0001", "{metrics}" })
        {
            Assert.IsTrue((await Titles(new ArtifactCatalogQuery { Text = text })).Length <= 2, text);
        }

        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Text = "metrics OR summary" })).Length, "`OR` is a word that no artifact has.");
        Assert.AreEqual(0, (await Titles(new ArtifactCatalogQuery { Text = "* - :" })).Length, "Punctuation alone finds nothing, not everything.");
        Assert.IsNull(ArtifactCatalogStore.BuildMatch("  "));
        Assert.AreEqual("\"quarter\" \"rev\"*", ArtifactCatalogStore.BuildMatch(" quarter  rev "));
        Assert.AreEqual("\"q4\" \"metrics\" \"a\" \"b\"*", ArtifactCatalogStore.BuildMatch("q4-metrics a\0b"), "A word is letters and digits: nothing else reaches the query.");
    }

    [TestMethod]
    public async Task AnIndexThatIsGone_IsMadeAgainFromTheFiles_AndTheOneOfANewerBuildIsLeftAlone()
    {
        await AddArtifactAsync(_contoso, "roadmap", "Roadmap");
        Assert.AreEqual(1, (await _index.QueryAsync(new ArtifactCatalogQuery()))!.Items.Count);

        // The tables are derived: dropped, they come back with every row at the next search.
        CollectionAssert.Contains((await _database.DropTablesAsync(ArtifactCatalogStore.Owner, ArtifactCatalogStore.TablePrefix)).ToArray(), "artifact_catalog_items");
        Assert.AreEqual("Roadmap", (await _index.QueryAsync(new ArtifactCatalogQuery { Text = "road" }))!.Items.Single().Title);
        Assert.AreEqual(new ArtifactCatalogSync(1, 0, 0), await _index.SyncAsync());

        // So do tables that say they are of this version and are not what it makes: a text index without its rows, or
        // one that is gone, would find nothing for as long as no artifact changes.
        await _database.WriteAsync(ArtifactCatalogStore.Owner, static async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM artifact_catalog_fts;";
            await command.ExecuteNonQueryAsync(token);
        });
        Assert.AreEqual("Roadmap", (await _index.QueryAsync(new ArtifactCatalogQuery { Text = "road" }))!.Items.Single().Title);
        await _database.WriteAsync(ArtifactCatalogStore.Owner, static async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE artifact_catalog_fts;";
            await command.ExecuteNonQueryAsync(token);
        });
        Assert.AreEqual("Roadmap", (await _index.QueryAsync(new ArtifactCatalogQuery { Text = "road" }))!.Items.Single().Title);

        // Also for an index that looked a moment ago and trusts what it saw: a search that finds no table makes them again.
        var trusting = new ArtifactCatalogIndex(new ArtifactCatalogStore(_database), _projects) { MaximumAge = TimeSpan.FromMinutes(5) };
        Assert.AreEqual(1, (await trusting.QueryAsync(new ArtifactCatalogQuery()))!.Items.Count);
        await _database.DropTablesAsync(ArtifactCatalogStore.Owner, ArtifactCatalogStore.TablePrefix);
        Assert.AreEqual("Roadmap", (await trusting.QueryAsync(new ArtifactCatalogQuery { Text = "road" }))!.Items.Single().Title);

        // Tables a newer build wrote are not read as if they were this version's, and not dropped: the caller reads the files.
        await _database.DropTablesAsync(ArtifactCatalogStore.Owner, ArtifactCatalogStore.TablePrefix);
        await _database.MigrateAsync(ArtifactCatalogStore.Owner, ArtifactCatalogStore.TablePrefix, ArtifactCatalogStore.SchemaVersion + 1, static async (connection, _, _, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE artifact_catalog_items (location_key TEXT NOT NULL PRIMARY KEY, shape_of_tomorrow TEXT);";
            await command.ExecuteNonQueryAsync(token);
        });
        Assert.IsNull(await _index.SyncAsync());
        Assert.IsNull(await _index.QueryAsync(new ArtifactCatalogQuery()));
        CollectionAssert.Contains((await _database.ListTablesAsync(ArtifactCatalogStore.TablePrefix)).ToArray(), "artifact_catalog_items");
    }

    private async Task<ProjectDescriptor> AddProjectAsync(string name)
    {
        var folder = Path.Combine(_root, "code", name);
        Directory.CreateDirectory(folder);
        return await _projects.UpsertFromPathAsync(folder);
    }

    private async Task<string> AddArtifactAsync(ProjectDescriptor project, string name, string title, string? description = null, params string[] labels)
    {
        var folder = Path.Combine(project.ProjectPath, "artifacts", name);
        await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "page", Title = title, Description = description, Labels = labels }, CancellationToken.None);
        Assert.IsTrue(ProjectManifestEditor.AddArtifact(project.ProjectPath, name, new ProjectManifestEdit(Path: $"artifacts/{name}")).Succeeded);
        return folder;
    }
}
