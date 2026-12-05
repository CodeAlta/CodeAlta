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
        var given = Directory.CreateDirectory(Path.Combine(fixture.Root, "shared")).FullName;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        var ofFabrikam = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = fabrikam.Id };

        // The stores: the two of this computer, which have no folder until the user connects one, and the drive of a plugin.
        var stores = Records(await fixture.OkAsync("artifact", "stores")).Where(static line => Type(line) == "alta.artifact.store").ToArray();
        CollectionAssert.AreEqual(new[] { "folder", "zip", "fixture.drive" }, stores.Select(static store => store.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual(0, stores[1].GetProperty("locations").GetArrayLength());
        Assert.AreEqual(("fixture", "person@example.com", "My Drive"),
            (stores[2].GetProperty("plugin").GetString(), stores[2].GetProperty("account").GetString(), stores[2].GetProperty("locations")[0].GetProperty("name").GetString()));

        // Only the user says what a store reaches; a folder is named.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "connect", "zip", "--location", given], caller: session);
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingLocation", "artifact", "store", "connect", "zip");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "store", "connect", "nowhere", "--location", given);
        // Nothing is written in a folder nobody connected.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "q4-metrics", "--store", "zip", "--location", given);
        var connected = fixture.Single(await fixture.OkAsync("artifact", "store", "connect", "zip", "--location", given), "alta.artifact.store.connected");
        // The place is the folder under its one spelling, whichever path named it.
        var shared = connected.GetProperty("location").GetString()!;
        Assert.AreEqual((true, CodeAlta.Core.IO.PhysicalPath.Canonical(given)), (connected.GetProperty("connected").GetBoolean(), shared));
        var place = StoreOf(await fixture.OkAsync("artifact", "stores"), "zip").GetProperty("locations")[0];
        Assert.AreEqual((shared, false), (place.GetProperty("id").GetString(), place.GetProperty("permanent").GetBoolean()));
        // The place a drive has of itself says so: it is not one to disconnect.
        Assert.IsTrue(stores[2].GetProperty("locations")[0].GetProperty("permanent").GetBoolean());

        // An artifact that is in no store names one; then it is where the store keeps it.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "q4-metrics");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "revisions", "q4-metrics");
        // A revision to start from is for an artifact the store keeps already.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "q4-metrics", "--store", "zip", "--location", given, "--base-revision", "x");
        var zip = Path.Combine(shared, "q4-metrics.alta-artifact.zip");
        var pushed = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "zip", "--location", given), "alta.artifact.pushed");
        Assert.AreEqual((id, "zip", zip, $"zip:{zip}"), (pushed.GetProperty("id").GetString(), pushed.GetProperty("store").GetString(), pushed.GetProperty("reference").GetString(), pushed.GetProperty("ref").GetString()));
        var first = pushed.GetProperty("revision").GetString()!;
        Assert.IsTrue(File.Exists(zip));
        // Where a store keeps an artifact is recorded for the user, never in the artifact: its folder has no new file.
        Assert.IsFalse(File.Exists(Path.Combine(folder, ".source.json")));

        // A session of the project writes it again, where it is: a new revision of the same file. Naming its place again is the same thing.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, second</h1>");
        var again = fixture.Single(await fixture.OkAsync(["artifact", "push", "q4-metrics"], caller: session), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        Assert.AreNotEqual(first, again);
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, second again</h1>");
        var second = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "zip", "--location", given), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        Assert.AreEqual(second, await RevisionOfAsync(zip));
        // A session publishes what it may change: not the artifact of another project, which it can read.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "push", folder], caller: ofFabrikam);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "push", folder, "--store", "fixture.drive"], caller: ofFabrikam);

        // Nothing a folder holds says where a push of it writes: a note somebody put in another artifact, which names
        // the zip of this one, is not followed.
        var other = fixture.Single(await fixture.OkAsync(["artifact", "create", "other", "--type", "page", "--project", contoso.Slug, "--title", "Other", "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        new ArtifactSourceNote { Kind = "store", Store = "zip", Reference = zip, Revision = second }.Write(other);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "other");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "link", "other");
        Assert.AreEqual(second, await RevisionOfAsync(zip));
        File.Delete(Path.Combine(other, ".source.json"));

        // A secret keeps it from leaving, in a file or in the name of one: the store has what it had.
        fixture.KnownSecrets.Add("correct-horse-battery-staple");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "The password is correct-horse-battery-staple.\n");
        var blocked = await fixture.RunAsync("artifact", "push", "q4-metrics");
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "artifact.secretsDetected"), (blocked.ExitCode, fixture.Single(blocked, "alta.error").GetProperty("code").GetString()));
        File.Delete(Path.Combine(folder, "notes.md"));
        await File.WriteAllTextAsync(Path.Combine(folder, "correct-horse-battery-staple.txt"), "Nothing here.\n");
        var named = await fixture.RunAsync("artifact", "push", "q4-metrics");
        Assert.AreEqual(AltaExitCodes.PolicyDenied, named.ExitCode, named.Stdout);
        Assert.AreEqual("(a name)", fixture.Single(named, "alta.artifact.secrets").GetProperty("findings")[0].GetProperty("path").GetString());
        Assert.IsFalse(named.Stdout.Contains("correct-horse-battery-staple", StringComparison.Ordinal), "The answer never shows the secret.");
        File.Delete(Path.Combine(folder, "correct-horse-battery-staple.txt"));
        Assert.AreEqual(second, await RevisionOfAsync(zip));

        // Read back in another project: a copy that came from outside, whose store and revision CodeAlta remembers.
        var listed = StoreItem(await fixture.OkAsync("artifact", "store", "list", "zip"));
        Assert.AreEqual(("q4-metrics", $"zip:{zip}"), (listed.GetProperty("name").GetString(), listed.GetProperty("ref").GetString()));
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingStoreRef", "artifact", "pull", "q4-metrics");
        // What is not in a folder the user connected is not read, whatever it is; nor what a link there leads to.
        var elsewhere = Path.Combine(fixture.Root, "elsewhere", "q4-metrics.alta-artifact.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.Copy(zip, elsewhere);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "pull", $"zip:{elsewhere}", "--project", fabrikam.Slug);
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(shared, "linked.alta-artifact.zip");
            File.CreateSymbolicLink(link, elsewhere);
            await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "pull", $"zip:{link}", "--project", fabrikam.Slug);
            Assert.AreEqual(1, Records(await fixture.OkAsync("artifact", "store", "list", "zip")).Count(static line => Type(line) == "alta.artifact.store.item"));
            File.Delete(link);
        }

        // A session installs where it works, as for a zip: it is refused before anything is read.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "pull", $"zip:{zip}", "--project", fabrikam.Slug], caller: session);
        var pulled = fixture.Single(await fixture.OkAsync("artifact", "pull", $"zip:{zip}", "--project", fabrikam.Slug), "alta.artifact.pulled");
        var copy = pulled.GetProperty("path").GetString()!;
        Assert.AreEqual((id, "zip", zip, second, "notNeeded"),
            (pulled.GetProperty("id").GetString(), pulled.GetProperty("store").GetString(), pulled.GetProperty("reference").GetString(), pulled.GetProperty("storeRevision").GetString(), pulled.GetProperty("trust").GetString()));
        Assert.AreEqual(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "q4-metrics"), copy);
        // Its note says where it came from, for a person to read.
        var note = ArtifactSourceNote.Read(copy)!;
        Assert.AreEqual(("store", "zip", zip, second), (note.Kind, note.Store, note.Reference, note.Revision));
        Assert.IsTrue(File.Exists(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", ".gitignore")));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.nameTaken", "artifact", "pull", $"zip:{zip}", "--project", fabrikam.Slug);

        // The first writer saves again; the copy, which read the revision before, is refused, and nothing is lost.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, third</h1>");
        var third = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(copy, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, from the copy</h1>");
        var refused = await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.conflict", "artifact", "push", copy);
        StringAssert.Contains(refused.GetProperty("message").GetString(), third);
        Assert.AreEqual(third, await RevisionOfAsync(zip));
        // With the revision that is there, it is written, and that revision is the one remembered for the copy.
        var merged = fixture.Single(await fixture.OkAsync("artifact", "push", copy, "--base-revision", third), "alta.artifact.pushed").GetProperty("revision").GetString()!;
        Assert.AreEqual(merged, await RevisionOfAsync(zip));
        // And the first writer is the one refused now.
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, fourth</h1>");
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.conflict", "artifact", "push", "q4-metrics");

        // A folder of zips keeps the artifact as it is: no older revision, and no address.
        var revisions = fixture.Single(await fixture.OkAsync("artifact", "revisions", copy), "alta.artifact.revisions.summary");
        Assert.AreEqual(("zip", 0, merged), (revisions.GetProperty("store").GetString(), revisions.GetProperty("count").GetInt32(), revisions.GetProperty("revision").GetString()));
        Assert.IsFalse(fixture.Single(await fixture.OkAsync("artifact", "link", copy), "alta.artifact.link").TryGetProperty("link", out var address) && address.ValueKind != JsonValueKind.Null);

        // An artifact is not written onto itself, nor inside itself.
        await fixture.OkAsync("artifact", "store", "connect", "folder", "--location", Path.GetDirectoryName(folder)!);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "other", "--store", "folder", "--location", Path.GetDirectoryName(folder)!);
        // The catalog of the window names a place as the value of its option (`--location=<place>`).
        await fixture.OkAsync("artifact", "store", "connect", "zip", "--location=" + other);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", "other", "--store", "zip", "--location", other);

        // The user forgets the folder: its zips stay, and nothing is written there any more.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "disconnect", "zip", "--location", given], caller: session);
        await fixture.OkAsync("artifact", "store", "disconnect", "zip", "--location=" + given);
        Assert.IsTrue(File.Exists(zip));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "push", copy, "--base-revision", merged);

        // A deleted artifact is forgotten by the record of the stores: another one in its folder later is in no store.
        await fixture.OkAsync("artifact", "delete", "q4-metrics", "--delete-files");
        await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 again", "--stdin"], stdin: PageInput);
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "revisions", "q4-metrics");
    }

    [TestMethod]
    public async Task ArtifactList_IsNarrowedByWhereAnArtifactCameFrom_ByTheStoreThatKeepsIt_AndByTheSpaceOfItsProject()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        await fixture.OkAsync("space", "create", "--name", "Work");
        await fixture.OkAsync("space", "create", "--name", "Personal");
        await fixture.OkAsync("space", "add", "work", contoso.Slug);
        await fixture.OkAsync("space", "add", "personal", fabrikam.Slug);
        // An artifact of contoso, kept in a folder of zips; a copy of it that came from outside, in fabrikam; and an
        // artifact of fabrikam that no store keeps.
        await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput);
        await fixture.OkAsync(["artifact", "create", "notes", "--type", "page", "--project", fabrikam.Slug, "--title", "Notes", "--stdin"], stdin: PageInput);
        var shared = Directory.CreateDirectory(Path.Combine(fixture.Root, "shared")).FullName;
        await fixture.OkAsync("artifact", "store", "connect", "zip", "--location", shared);
        await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "zip", "--location", shared);
        var zip = Directory.GetFiles(CodeAlta.Core.IO.PhysicalPath.Canonical(shared), "*.zip").Single();
        await fixture.OkAsync("artifact", "unpack", zip, "--project", fabrikam.Slug);
        (string Title, string? Scope, string? Store)[] Listed(AltaCommandResult result) =>
        [
            .. Records(result).Where(static line => Type(line) == "alta.artifact.item")
                .Select(static line => (line.GetProperty("title").GetString()!, line.GetProperty("scope").GetString(), line.TryGetProperty("store", out var store) ? store.GetString() : null))
                .OrderBy(static item => item.Item1, StringComparer.Ordinal).ThenBy(static item => item.Item2, StringComparer.Ordinal),
        ];

        // Each artifact says the store that keeps it, when one does.
        CollectionAssert.AreEqual(new[] { ("Notes", "repo", (string?)null), ("Q4 metrics", "installed", null), ("Q4 metrics", "repo", "zip") }, Listed(await fixture.OkAsync("artifact", "list", "--all")));
        // Where it came from.
        CollectionAssert.AreEqual(new[] { ("Q4 metrics", "installed", (string?)null) }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--origin", "outside")));
        CollectionAssert.AreEqual(new[] { ("Notes", "repo", (string?)null), ("Q4 metrics", "repo", "zip") }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--origin", "project")));
        // The store that keeps it.
        CollectionAssert.AreEqual(new[] { ("Q4 metrics", "repo", (string?)"zip") }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--store", "zip")));
        Assert.IsEmpty(Listed(await fixture.OkAsync("artifact", "list", "--all", "--store", "folder")));
        // The space of its project, by the id or the name of the space; with the other filters.
        CollectionAssert.AreEqual(new[] { ("Q4 metrics", "repo", (string?)"zip") }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--space", "work")));
        CollectionAssert.AreEqual(new[] { ("Notes", "repo", (string?)null), ("Q4 metrics", "installed", null) }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--space", "Personal")));
        CollectionAssert.AreEqual(new[] { ("Notes", "repo", (string?)null) }, Listed(await fixture.OkAsync("artifact", "list", "--all", "--space", "personal", "--origin", "project")));
        CollectionAssert.AreEqual(new[] { ("Q4 metrics", "installed", (string?)null) }, Listed(await fixture.OkAsync("artifact", "list", "--project", fabrikam.Slug, "--origin", "outside")));

        // What is no origin, no store and no space is said; what a session keeps apart is listed alone.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidOrigin", "artifact", "list", "--all", "--origin", "anywhere");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.storeNotFound", "artifact", "list", "--all", "--store", "nowhere");
        // A store the plugin of one project brings is a store where that project is listed, and over every project.
        fixture.ProjectStores.Add(new(new ArtifactStoreContribution { Id = "contoso.vault", DisplayName = "Vault", Description = "A store of one project.", Handler = fixture.Drive }, "local", contoso.ProjectPath));
        Assert.IsEmpty(Listed(await fixture.OkAsync("artifact", "list", "--project", contoso.Slug, "--store", "contoso.vault")));
        Assert.IsEmpty(Listed(await fixture.OkAsync("artifact", "list", "--all", "--store", "contoso.vault")));
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.storeNotFound", "artifact", "list", "--project", fabrikam.Slug, "--store", "contoso.vault");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "space.notFound", "artifact", "list", "--all", "--space", "nowhere");
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.scopeConflict", "artifact", "list", "--scratch", "--origin", "outside");
    }

    [TestMethod]
    public async Task ArtifactCommands_HaveWhatThePluginsBringToTheSpaceOfWhoeverCalls()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        await fixture.OkAsync("space", "create", "--name", "Work");
        await fixture.OkAsync("space", "create", "--name", "Personal");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        await fixture.OkAsync("space", "add", "work", contoso.Slug);
        await fixture.OkAsync("space", "add", "personal", fabrikam.Slug);
        // The plugin that brings the page, and the one that brings the drive and the text format, are assigned to `work` alone.
        fixture.OfferedInSpace = static (_, space) => space == "work";
        string[] Types(AltaCommandResult result) => [.. Records(result).Where(static line => Type(line) == "alta.artifact.type").Select(static line => line.GetProperty("id").GetString()!)];
        string[] Stores(AltaCommandResult result) => [.. Records(result).Where(static line => Type(line) == "alta.artifact.store").Select(static line => line.GetProperty("id").GetString()!)];

        // The person, in the window of a space: what the canvas of the catalog lists and creates with is of that space.
        fixture.View.ShownSpaceId = "work";
        CollectionAssert.AreEqual(new[] { "page" }, Types(await fixture.OkAsync("artifact", "types")));
        CollectionAssert.AreEqual(new[] { "folder", "zip", "fixture.drive" }, Stores(await fixture.OkAsync("artifact", "stores")));
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput), "alta.artifact.created");
        fixture.View.ShownSpaceId = "personal";
        Assert.IsEmpty(Types(await fixture.OkAsync("artifact", "types")));
        CollectionAssert.AreEqual(new[] { "folder", "zip" }, Stores(await fixture.OkAsync("artifact", "stores")));
        await fixture.FailsWithAsync(AltaExitCodes.NotFound, "artifact.typeNotFound", ["artifact", "create", "notes", "--type", "page", "--project", contoso.Slug, "--title", "Notes", "--stdin"], stdin: PageInput);
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "notes")));
        // The artifact that is there is still listed and shown there, and packed: its type is not, so its operations are not.
        Assert.AreEqual(created.GetProperty("id").GetString(), fixture.Single(await fixture.OkAsync("artifact", "show", "q4-metrics"), "alta.artifact.detail").GetProperty("id").GetString());
        Assert.AreEqual(1, Records(await fixture.OkAsync("artifact", "list", "--project", contoso.Slug)).Count(static line => Type(line) == "alta.artifact.item"));
        var zip = Path.Combine(fixture.Root, "q4-metrics.alta-artifact.zip");
        await fixture.OkAsync("artifact", "pack", "q4-metrics", "--out", zip);
        Assert.IsTrue(File.Exists(zip));
        var without = await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.notWritable", ["artifact", "op", "q4-metrics", "write-file", "--stdin"], stdin: """{ "path": "index.html", "content": "x" }""");
        StringAssert.Contains(without.GetProperty("message").GetString(), "it has no operation here");
        // A window that says no space (and a terminal) has what every plugin brings.
        fixture.View.ShownSpaceId = null;
        CollectionAssert.AreEqual(new[] { "page" }, Types(await fixture.OkAsync("artifact", "types")));

        // A session calls with its own space (the one of its project), whatever the window shows.
        fixture.View.ShownSpaceId = "work";
        Assert.IsEmpty(Types(await fixture.OkAsync(["artifact", "types"], caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = fabrikam.Id })));
        fixture.View.ShownSpaceId = "personal";
        CollectionAssert.AreEqual(new[] { "page" }, Types(await fixture.OkAsync(["artifact", "types"], caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = contoso.Id })));
    }

    [TestMethod]
    public async Task Artifact_OfAProjectInNoStore_HasTheCommitsOfGitThatChangedItsFolder()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;
        // The project is no repository yet: the artifact is in no store, and has no history.
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "revisions", "q4-metrics");

        Task<CodeAlta.Catalog.Worktrees.GitRun> GitAsync(params string[] arguments)
            => CodeAlta.Catalog.Worktrees.GitWorktreeService.RunGitAsync(contoso.ProjectPath, arguments, TimeSpan.FromSeconds(30), CancellationToken.None);
        async Task CommitAsync(string subject)
        {
            Assert.IsTrue((await GitAsync("add", "-A", "-f")).Succeeded);
            var committed = await GitAsync("-c", "user.name=Ada", "-c", "user.email=ada@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "--author=Ada <ada@example.com>", "-m", subject);
            Assert.IsTrue(committed.Succeeded, committed.Error);
        }

        if ((await GitAsync("init", "-q")).ExitCode == CodeAlta.Catalog.Worktrees.GitRun.NotStarted) Assert.Inconclusive("git is not installed.");
        try
        {
            await CommitAsync("Add the metrics");
            File.AppendAllText(Path.Combine(folder, "index.html"), "<p>More</p>");
            await CommitAsync("Say more");

            // Its history is the one of its project: the commits that changed its folder, the latest first. No store
            // is named, none of them is said to be the one a store has, and the answer says how a commit is read.
            var answer = Records(await fixture.OkAsync("artifact", "revisions", "q4-metrics"));
            var revisions = answer.Where(static line => Type(line) == "alta.artifact.revision").ToArray();
            CollectionAssert.AreEqual(new[] { ("Say more", "Ada", false), ("Add the metrics", "Ada", false) },
                revisions.Select(static revision => (revision.GetProperty("summary").GetString()!, revision.GetProperty("author").GetString()!, revision.GetProperty("current").GetBoolean())).ToArray());
            var summary = answer.Single(static line => Type(line) == "alta.artifact.revisions.summary");
            Assert.AreEqual((false, 2), (summary.TryGetProperty("store", out var named) && named.ValueKind == JsonValueKind.String, summary.GetProperty("count").GetInt32()));
            StringAssert.Contains(summary.GetProperty("next").GetString(), "git show");
            Assert.AreEqual(1, Records(await fixture.OkAsync("artifact", "revisions", "q4-metrics", "--limit", "1")).Count(static line => Type(line) == "alta.artifact.revision"));

            // Git reads the settings of the repository it is run in: it is not run in a folder somebody merely names,
            // which is of no project, whatever history that folder has.
            var merelyNamed = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-named-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                foreach (var file in new[] { "artifact.json", "index.html" }) File.Copy(Path.Combine(folder, file), Path.Combine(merelyNamed, file));
                Task<CodeAlta.Catalog.Worktrees.GitRun> ThereAsync(params string[] arguments)
                    => CodeAlta.Catalog.Worktrees.GitWorktreeService.RunGitAsync(merelyNamed, arguments, TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.IsTrue((await ThereAsync("init", "-q")).Succeeded);
                Assert.IsTrue((await ThereAsync("add", "-A")).Succeeded);
                Assert.IsTrue((await ThereAsync("-c", "user.name=Eve", "-c", "user.email=eve@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "--author=Eve <eve@example.com>", "-m", "Theirs")).Succeeded);
                await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.noStore", "artifact", "revisions", merelyNamed);
            }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(merelyNamed, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(merelyNamed, recursive: true);
            }
        }
        finally
        {
            // (The objects of a git repository are read-only, which keeps Windows from deleting them.)
            foreach (var file in Directory.EnumerateFiles(Path.Combine(contoso.ProjectPath, ".git"), "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [TestMethod]
    public async Task Artifact_InADrive_HasItsRevisionsAndItsAddress_AndTwoWritersAtOnceLoseNothing()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;

        // A new artifact in the drive, with what the drive keeps beside its zip.
        var pushed = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "fixture.drive"), "alta.artifact.pushed");
        Assert.AreEqual(("fixture.drive:file-1", "r1", "q4-metrics", "Q4 metrics", "page"),
            (pushed.GetProperty("ref").GetString(), pushed.GetProperty("revision").GetString(), pushed.GetProperty("name").GetString(), pushed.GetProperty("title").GetString(), pushed.GetProperty("artifactType").GetString()));
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, second</h1>");
        Assert.AreEqual("r2", fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed").GetProperty("revision").GetString());
        // The place the drive keeps it in names that same artifact: no second one is made there.
        var same = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "fixture.drive", "--location", "root"), "alta.artifact.pushed");
        Assert.AreEqual(("fixture.drive:file-1", "r3"), (same.GetProperty("ref").GetString(), same.GetProperty("revision").GetString()));
        // The drive is told the place that was named, and none when none was: it says when the artifact is no longer there.
        Assert.AreEqual("root", fixture.Drive.LastPlace);

        // Its revisions, the latest first, and the address people who have access open.
        var revisions = Records(await fixture.OkAsync("artifact", "revisions", "q4-metrics", "--limit", "5")).Where(static line => Type(line) == "alta.artifact.revision").ToArray();
        CollectionAssert.AreEqual(new[] { ("r3", true), ("r2", false), ("r1", false) }, revisions.Select(static revision => (revision.GetProperty("revision").GetString()!, revision.GetProperty("current").GetBoolean())).ToArray());
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidLimit", "artifact", "revisions", "q4-metrics", "--limit", "0");
        Assert.AreEqual("https://drive.example/file-1", fixture.Single(await fixture.OkAsync("artifact", "link", "q4-metrics"), "alta.artifact.link").GetProperty("link").GetString());
        Assert.AreEqual("https://drive.example/file-1?revision=r1", fixture.Single(await fixture.OkAsync("artifact", "link", "q4-metrics", "--revision", "r1"), "alta.artifact.link").GetProperty("link").GetString());

        // It is installed under the name the drive gives it, not under what the drive names it by.
        var named = fixture.Single(await fixture.OkAsync("artifact", "pull", "fixture.drive:file-1", "--project", fabrikam.Slug), "alta.artifact.pulled");
        Assert.AreEqual((Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "q4-metrics"), "r3"), (named.GetProperty("path").GetString(), named.GetProperty("storeRevision").GetString()));
        // A drive that gives another artifact than the one it announces, or another revision than the one asked for, installs nothing.
        fixture.Drive.Announces = "0193a8f2-0000-7000-8000-000000000000";
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.invalid", "artifact", "pull", "fixture.drive:file-1", "--project", fabrikam.Slug, "--name", "forged");
        Assert.IsFalse(Directory.Exists(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "forged")));
        fixture.Drive.Announces = null;

        // An older revision is read as a copy of its own.
        var old = fixture.Single(await fixture.OkAsync("artifact", "pull", "fixture.drive:file-1", "--project", contoso.Slug, "--revision", "r1", "--name", "q4-first"), "alta.artifact.pulled");
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(old.GetProperty("path").GetString()!, "index.html")), "<h1>Q4</h1>");
        Assert.AreEqual("r1", old.GetProperty("storeRevision").GetString());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.fileNotFound", "artifact", "pull", "fixture.drive:file-9", "--project", contoso.Slug, "--name", "none");

        // A drive that cannot refuse and write in one step: someone else wrote between its check and this write. It keeps
        // both revisions and says so, and the artifact is the revision this computer wrote.
        fixture.Drive.SomeoneElseWritesFirst = true;
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><title>Q4</title><h1>Q4, third</h1>");
        var both = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed");
        Assert.AreEqual((true, "r5", "r4"), (both.GetProperty("conflict").GetBoolean(), both.GetProperty("revision").GetString(), both.GetProperty("currentRevision").GetString()));
        var kept = fixture.Single(await fixture.OkAsync("artifact", "revisions", "q4-metrics"), "alta.artifact.revisions.summary");
        Assert.AreEqual((5, "r5"), (kept.GetProperty("count").GetInt32(), kept.GetProperty("revision").GetString()), "The artifact of this computer is the revision it wrote.");
        fixture.Drive.SomeoneElseWritesFirst = false;

        // Only the user gives a drive a file, or signs out of it.
        var ofContoso = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "pick", "fixture.drive"], caller: ofContoso);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "store", "signout", "fixture.drive"], caller: ofContoso);
        Assert.IsFalse(fixture.Single(await fixture.OkAsync("artifact", "store", "pick", "fixture.drive"), "alta.artifact.store.picked").GetProperty("picked").GetBoolean());
        fixture.Drive.Picks = "file-1";
        Assert.AreEqual("fixture.drive:file-1", fixture.Single(await fixture.OkAsync("artifact", "store", "pick", "fixture.drive"), "alta.artifact.store.item").GetProperty("ref").GetString());
        await fixture.OkAsync("artifact", "store", "signout", "fixture.drive");
        Assert.IsTrue(fixture.Drive.SignedOut);

        // What a store is told beside the zip leaves with it. A name that holds a secret of this computer does not
        // leave, and the answer does not show it, not even in the folder it names.
        const string Secret = "correct-horse-battery-staple";
        fixture.KnownSecrets.Add(Secret);
        var secretFolder = fixture.Single(await fixture.OkAsync(["artifact", "create", Secret, "--type", "page", "--project", contoso.Slug, "--title", "Notes", "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        var withSecret = await fixture.RunAsync("artifact", "push", Secret, "--store", "fixture.drive");
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "(a name)"), (withSecret.ExitCode, fixture.Single(withSecret, "alta.artifact.secrets").GetProperty("findings")[0].GetProperty("path").GetString()));
        Assert.IsFalse(withSecret.Stdout.Contains(Secret, StringComparison.Ordinal), "The answer never shows what was found.");
        // Another secret, of the same length, in a file of the artifact: a finding shows a kind and a length, so the
        // two look the same. The name is said all the same, and the folder is still not shown; and a file whose name
        // holds a secret is not named by what is found in it.
        const string Other = "another-horse-battery-staple";
        Assert.AreEqual(Secret.Length, Other.Length);
        fixture.KnownSecrets.Add(Other);
        await File.WriteAllTextAsync(Path.Combine(secretFolder, "index.html"), $"<!doctype html><title>Notes</title><p>{Other}</p>");
        await File.WriteAllTextAsync(Path.Combine(secretFolder, $"{Secret}.txt"), $"The key is {Other}.");
        var withBoth = await fixture.RunAsync("artifact", "push", Secret, "--store", "fixture.drive");
        var paths = fixture.Single(withBoth, "alta.artifact.secrets").GetProperty("findings").EnumerateArray().Select(static finding => finding.GetProperty("path").GetString()).ToArray();
        Assert.AreEqual(AltaExitCodes.PolicyDenied, withBoth.ExitCode);
        CollectionAssert.Contains(paths, "index.html");
        // The name of the file, what is in that file, and the name of the artifact.
        Assert.AreEqual(3, paths.Count(static path => path == "(a name)"), string.Join(" | ", paths));
        Assert.IsFalse(withBoth.Stdout.Contains(Secret, StringComparison.Ordinal) || withBoth.Stdout.Contains(Other, StringComparison.Ordinal), "The answer never shows what was found.");
        // An export scans the files it stages the same way: the file is not named there either.
        var exported = await fixture.RunAsync("artifact", "export", Secret, "--format", "fixture.text", "--out", Path.Combine(fixture.Root, "out", "notes-with-a-secret.txt"));
        Assert.AreEqual(AltaExitCodes.PolicyDenied, exported.ExitCode, exported.Stdout + exported.Stderr);
        Assert.IsFalse(exported.Stdout.Contains(Secret, StringComparison.Ordinal) || exported.Stdout.Contains(Other, StringComparison.Ordinal), "The answer never shows what was found.");
        File.Delete(Path.Combine(secretFolder, $"{Secret}.txt"));
        // An artifact the store keeps already is not told by its name again: a secret that its name holds is not shown
        // by the refusal of a later push either, whatever that push found.
        const string Later = "kept-horse-battery-staple";
        var keptFolder = fixture.Single(await fixture.OkAsync(["artifact", "create", Later, "--type", "page", "--project", contoso.Slug, "--title", "Kept", "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        await fixture.OkAsync("artifact", "push", Later, "--store", "fixture.drive");
        fixture.KnownSecrets.Add(Later);
        await File.WriteAllTextAsync(Path.Combine(keptFolder, "index.html"), $"<!doctype html><title>Kept</title><p>{Other}</p>");
        var keptPush = await fixture.RunAsync("artifact", "push", Later);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, keptPush.ExitCode);
        CollectionAssert.AreEqual(new[] { "index.html" }, fixture.Single(keptPush, "alta.artifact.secrets").GetProperty("findings").EnumerateArray().Select(static finding => finding.GetProperty("path").GetString()).ToArray());
        Assert.IsFalse(keptPush.Stdout.Contains(Later, StringComparison.Ordinal), "The folder is given without the name that holds a secret.");
        fixture.KnownSecrets.Remove(Later);
        // Nor does a title the manifest writes with an escape, which the store would be given in clear.
        var titled = fixture.Single(await fixture.OkAsync(["artifact", "create", "roadmap", "--type", "page", "--project", contoso.Slug, "--title", "Roadmap", "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        var manifest = Path.Combine(titled, "artifact.json");
        var written = await File.ReadAllTextAsync(manifest);
        StringAssert.Contains(written, "\"Roadmap\"");
        await File.WriteAllTextAsync(manifest, written.Replace("\"Roadmap\"", "\"\\u0063" + Secret[1..] + "\"", StringComparison.Ordinal));
        var escaped = await fixture.RunAsync("artifact", "push", "roadmap", "--store", "fixture.drive");
        Assert.AreEqual((AltaExitCodes.PolicyDenied, 1), (escaped.ExitCode, fixture.Single(escaped, "alta.artifact.secrets").GetProperty("count").GetInt32()));
        await File.WriteAllTextAsync(manifest, written);
        // An ordinary name that has the shape of a key is the name of an artifact.
        var plain = fixture.Single(await fixture.OkAsync(["artifact", "create", "sk-telecom-q4-revenue-report", "--type", "page", "--project", contoso.Slug, "--title", "SK Telecom", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        Assert.AreEqual("fixture.drive:file-3", fixture.Single(await fixture.OkAsync("artifact", "push", "sk-telecom-q4-revenue-report", "--store", "fixture.drive"), "alta.artifact.pushed").GetProperty("ref").GetString());
        Assert.IsNotNull(plain.GetProperty("path").GetString());

        // An artifact somebody moved out of the places the user connected is in none, as its drive says: it is written
        // where it is when no place is named, and a place that is named afterwards is a new artifact there.
        fixture.Drive.InNoPlace = true;
        var moved = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics"), "alta.artifact.pushed");
        Assert.AreEqual(("fixture.drive:file-1", JsonValueKind.Null, (string?)null), (moved.GetProperty("ref").GetString(), moved.GetProperty("location").ValueKind, fixture.Drive.LastPlace));
        fixture.Drive.InNoPlace = false;
        var copy = fixture.Single(await fixture.OkAsync("artifact", "push", "q4-metrics", "--store", "fixture.drive", "--location", "root"), "alta.artifact.pushed");
        Assert.AreEqual("fixture.drive:file-4", copy.GetProperty("ref").GetString());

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

        /// <summary>Whether the drive says of its artifacts that they are in no place the user connected.</summary>
        public bool InNoPlace { get; set; }

        /// <summary>The place the last write named; null when it named none.</summary>
        public string? LastPlace { get; private set; }

        /// <summary>The identity the drive says an artifact has, in the place of the one its writer gave; null for that one.</summary>
        public string? Announces { get; set; }

        public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
            => Offline ? throw new IOException("The drive cannot be reached.") : new(new ArtifactStoreStatus(true) { Account = "person@example.com", Locations = [new("root", "My Drive") { Permanent = true }] });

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
            LastPlace = write.LocationId;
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

        /// <summary>The artifact the user gives the drive when asked to choose one; null for none.</summary>
        public string? Picks { get; set; }

        public bool SignedOut { get; private set; }

        public ValueTask<ArtifactStoreItem?> PickAsync(CancellationToken cancellationToken) => new(Picks is { } picked ? Item(picked, null) : null);

        public ValueTask SignOutAsync(CancellationToken cancellationToken)
        {
            SignedOut = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
            => new(new Uri($"https://drive.example/{reference}{(revision is null ? string.Empty : $"?revision={revision}")}"));

        private ArtifactStoreItem Item(string reference, int? revision)
        {
            var (written, revisions) = _files[reference];
            return new(reference, written.Name!) { Revision = $"r{revision ?? revisions.Count}", LocationId = InNoPlace ? null : "root", ArtifactId = Announces ?? written.ArtifactId, Type = written.Type, Title = written.Title };
        }
    }
}
