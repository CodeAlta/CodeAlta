using System.Text.Json;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Tests;

public sealed partial class AltaSpaceCommandsTests
{
    private static readonly string[][] ArtifactLeaves =
    [
        ["types"], ["list"], ["show"], ["open"], ["create"], ["remix"], ["keep"], ["pack"], ["unpack"], ["export"], ["op"], ["update"], ["check"], ["vendor"], ["analyze"], ["upgrade"], ["delete"],
        ["comment", "list"], ["comment", "add"], ["comment", "reply"], ["comment", "address"],
        ["stores"], ["store", "connect"], ["store", "disconnect"], ["store", "list"], ["store", "pick"], ["store", "signout"], ["push"], ["pull"], ["revisions"], ["link"],
    ];

    [TestMethod]
    public async Task ArtifactVendor_SaysWhatAnArtifactCarriesOfTheLibrariesItNames()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;

        // An artifact that names no library: nothing to copy.
        var vendored = fixture.Single(await fixture.OkAsync("artifact", "vendor", "q4-metrics"), "alta.artifact.vendored");
        Assert.AreEqual((0, 0, 0, 0), (vendored.GetProperty("copied").GetArrayLength(), vendored.GetProperty("carried").GetArrayLength(), vendored.GetProperty("missing").GetArrayLength(),
            vendored.GetProperty("libraryLock").GetArrayLength()));

        // A library is named among those that are somewhere: this host has none.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.libraryConflict", "artifact", "update", "q4-metrics", "--library", "charts@2", "--no-libraries");
        var unknown = await fixture.RunAsync("artifact", "update", "q4-metrics", "--library", "charts@2");
        Assert.AreEqual("artifact.invalidInput", fixture.Single(unknown, "alta.error").GetProperty("code").GetString());
        StringAssert.Contains(fixture.Single(unknown, "alta.error").GetProperty("message").GetString(), "`charts@2` is no library of this CodeAlta");
        // It names two: one it carries, and one that is nowhere on a host without a set of libraries.
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "artifact.json")))!.AsObject();
        manifest["capabilities"] = new System.Text.Json.Nodes.JsonObject { ["libraries"] = new System.Text.Json.Nodes.JsonArray("charts@2", "nope@9") };
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), manifest.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "vendor", "charts@2"));
        await File.WriteAllTextAsync(Path.Combine(folder, "vendor", "charts@2", "charts.js"), "// carried");

        vendored = fixture.Single(await fixture.OkAsync("artifact", "vendor", "q4-metrics"), "alta.artifact.vendored");
        Assert.AreEqual(("charts@2", "nope@9", 0), (vendored.GetProperty("carried")[0].GetString(), vendored.GetProperty("missing")[0].GetString(), vendored.GetProperty("copied").GetArrayLength()));
        var locked = vendored.GetProperty("libraryLock")[0];
        Assert.AreEqual(("charts@2", "2", 64), (locked.GetProperty("name").GetString(), locked.GetProperty("version").GetString(), locked.GetProperty("sha256").GetString()!.Length));
        // The check says which library is nowhere.
        var check = fixture.Single(await fixture.OkAsync("artifact", "check", "q4-metrics"), "alta.artifact.check");
        Assert.IsTrue(check.GetProperty("errors").EnumerateArray().Any(static error => error.GetProperty("code").GetString() == "library.missing" && error.GetProperty("message").GetString()!.Contains("`nope@9`", StringComparison.Ordinal)));
    }

    private const string PageInput = """{ "format": "html", "content": "<!doctype html><title>Q4</title><h1>Q4</h1>" }""";

    [TestMethod]
    public async Task Artifact_CommandsExistWhereTheServiceIs_AndASandboxGetsOnlyTheOneThatShows()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var tools = (await fixture.RunAsync("tool", "list")).Stdout;
        foreach (var leaf in ArtifactLeaves)
        {
            Assert.IsTrue((await fixture.RunAsync(["artifact", .. leaf, "--help"])).IsHelp, string.Join(' ', leaf));
            StringAssert.Contains(tools, $"artifact {string.Join(' ', leaf)}");
            // Outside the sandbox of a session, with the rights of the user: a sandboxed session runs none of them yet, but
            // `open`, which keeps it to the folder it works in and to the preview of its session.
            Assert.AreEqual(leaf is ["open"], AltaSandboxGate.Allows($"alta artifact {string.Join(' ', leaf)}"), string.Join(' ', leaf));
        }

        Assert.IsTrue(AltaCommandRegistryOptions.CliBuiltInRoots.Contains("artifact"));

        // A host without the service of artifacts has no such command.
        using var none = await Fixture.CreateAsync();
        Assert.IsFalse((await none.RunAsync("tool", "list")).Stdout.Contains("artifact list", StringComparison.Ordinal));
        Assert.AreNotEqual(AltaExitCodes.Success, (await none.RunAsync("artifact", "list")).ExitCode);
    }

    [TestMethod]
    public async Task Artifact_AnAgentAuthorsAPage_FromItsCreationToItsReview()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");

        var type = fixture.Single(await fixture.OkAsync("artifact", "types"), "alta.artifact.type");
        Assert.AreEqual(("page", "/page", "artifact-page"), (type.GetProperty("id").GetString(), type.GetProperty("command").GetString(), type.GetProperty("skill").GetString()));
        Assert.AreEqual(JsonValueKind.Object, type.GetProperty("createInputSchema").ValueKind, "A schema is given as JSON.");
        CollectionAssert.Contains(type.GetProperty("operations").EnumerateArray().Select(static operation => operation.GetProperty("name").GetString()).ToArray(), "write-file");

        // What cannot be created leaves nothing: no folder, and no line in the map.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingType", "artifact", "create", "q4-metrics", "--project", contoso.Slug);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidName", "artifact", "create", "Q4 Metrics", "--type", "page", "--project", contoso.Slug);
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.typeNotFound", "artifact", "create", "q4-metrics", "--type", "slides", "--project", contoso.Slug);
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidPath", "artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--path", "../outside");
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "usage.invalidJson", ["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--stdin"], stdin: "{ not json");
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidInput", ["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--stdin"],
            stdin: """{ "format": "pdf" }""");
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "q4-metrics")));
        Assert.IsFalse(File.Exists(ProjectManifest.PathOf(contoso.ProjectPath)));

        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--label", "finance", "--stdin"],
            stdin: PageInput), "alta.artifact.created");
        var id = created.GetProperty("id").GetString()!;
        var folder = created.GetProperty("path").GetString()!;
        Assert.IsTrue(Guid.TryParseExact(id, "D", out _));
        Assert.AreEqual(("q4-metrics", "Q4 metrics", "page", "current"),
            (created.GetProperty("key").GetString(), created.GetProperty("title").GetString(), created.GetProperty("typeId").GetString(), created.GetProperty("state").GetString()));
        Assert.AreEqual(Path.Combine(contoso.ProjectPath, "artifacts", "q4-metrics"), folder);
        Assert.AreEqual(ProjectCatalog.DeriveSubProjectId(contoso.Id, "q4-metrics"), created.GetProperty("projectId").GetString());
        CollectionAssert.AreEqual(new[] { "finance" }, Strings(created.GetProperty("labels")));
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(folder, "index.html")), "<h1>Q4</h1>");
        StringAssert.Contains(await File.ReadAllTextAsync(ProjectManifest.PathOf(contoso.ProjectPath)), "[artifacts.q4-metrics]");
        Assert.IsTrue(fixture.View.Changes > 0, "The window is told that the projects changed.");
        // A second artifact does not take the folder, or the key, of the first.
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.io", "artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug);
        await fixture.FailsAsync(AltaExitCodes.Usage, "manifest.invalid", "artifact", "create", "other", "--type", "page", "--project", contoso.Slug, "--key", "q4-metrics");
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "other")), "An artifact the map refuses is not left behind.");

        // The catalog lists it as a sub-project of its repository, and every reference names it.
        var listed = fixture.Single(await fixture.OkAsync("artifact", "list", "--project", contoso.Slug), "alta.artifact.item");
        Assert.AreEqual((id, created.GetProperty("projectId").GetString()), (listed.GetProperty("id").GetString(), listed.GetProperty("projectId").GetString()));
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--type", "page"), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--type", "slides"), "alta.artifact.summary").GetProperty("count").GetInt32());
        // A search by words, and by a label, finds it too.
        var found = fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--query", "q4 met"), "alta.artifact.item");
        Assert.AreEqual((id, "q4-metrics", folder, listed.GetProperty("projectId").GetString()),
            (found.GetProperty("id").GetString(), found.GetProperty("key").GetString(), found.GetProperty("path").GetString(), found.GetProperty("projectId").GetString()));
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync("artifact", "list", "--project", contoso.Slug, "--query", "finance", "--label", "finance"), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--query", "roadmap"), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--label", "finance"), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--label", "fin"), "alta.artifact.summary").GetProperty("count").GetInt32());
        string? revision = null;
        foreach (var reference in new[] { id, "q4-metrics", listed.GetProperty("projectId").GetString()!, folder })
        {
            var shown = fixture.Single(await fixture.OkAsync("artifact", "show", reference), "alta.artifact.detail");
            Assert.AreEqual(id, shown.GetProperty("id").GetString(), reference);
            revision = shown.GetProperty("revision").GetString();
        }

        var detailed = fixture.Single(await fixture.OkAsync("artifact", "show", "q4-metrics", "--detailed"), "alta.artifact.detail");
        Assert.AreEqual("page", detailed.GetProperty("manifest").GetProperty("type").GetString());
        Assert.AreEqual(JsonValueKind.Object, detailed.GetProperty("operations")[0].GetProperty("inputSchema").ValueKind);
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "show", "no-such-artifact");

        // An operation of the type, with the revision that was read; a second change with it is refused.
        string[] write = ["artifact", "op", "q4-metrics", "write-file", "--expected-revision", revision!, "--stdin"];
        var operation = fixture.Single(await fixture.OkAsync(write, stdin: """{ "path": "data/q4.json", "content": "{}" }"""), "alta.artifact.operation");
        CollectionAssert.Contains(Strings(operation.GetProperty("changed")), "data/q4.json");
        Assert.AreNotEqual(revision, operation.GetProperty("revision").GetString());
        Assert.IsTrue(File.Exists(Path.Combine(folder, "data", "q4.json")));
        var conflict = await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.conflict", write, stdin: """{ "path": "data/q4.json", "content": "[]" }""");
        StringAssert.Contains(conflict.GetProperty("message").GetString(), operation.GetProperty("revision").GetString());
        Assert.AreEqual("{}", await File.ReadAllTextAsync(Path.Combine(folder, "data", "q4.json")));
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.operationNotFound", "artifact", "op", "q4-metrics", "add-slide");
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidInput", ["artifact", "op", "q4-metrics", "write-file", "--stdin"], stdin: """{ "path": "../outside.txt", "content": "x" }""");
        await fixture.FailsWithAsync(AltaExitCodes.NotFound, "artifact.fileNotFound", ["artifact", "op", "q4-metrics", "delete-file", "--stdin"], stdin: """{ "path": "none.txt" }""");

        // The card.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingChange", "artifact", "update", "q4-metrics");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "update", "q4-metrics", "--color", "blue");
        var updated = fixture.Single(await fixture.OkAsync("artifact", "update", "q4-metrics", "--title", "Q4 metrics (final)", "--description", "The numbers of the quarter.", "--color", "#2d72d2", "--no-labels"),
            "alta.artifact.updated");
        Assert.AreEqual(("Q4 metrics (final)", "The numbers of the quarter.", "#2d72d2"),
            (updated.GetProperty("title").GetString(), updated.GetProperty("description").GetString(), updated.GetProperty("color").GetString()));
        Assert.IsFalse(updated.TryGetProperty("labels", out _));
        // A search right after a change finds what changed.
        Assert.AreEqual("Q4 metrics (final)", fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--query", "final"), "alta.artifact.item").GetProperty("title").GetString());
        Assert.AreEqual(JsonValueKind.Null, fixture.Single(await fixture.OkAsync("artifact", "update", "q4-metrics", "--description", ""), "alta.artifact.updated").GetProperty("description").ValueKind,
            "A value given empty removes what the card has.");

        // The check says what is wrong without failing, and changes nothing.
        var check = fixture.Single(await fixture.OkAsync("artifact", "check", "q4-metrics"), "alta.artifact.check");
        Assert.AreEqual((true, 0), (check.GetProperty("valid").GetBoolean(), check.GetProperty("errors").GetArrayLength()));
        await File.WriteAllTextAsync(Path.Combine(folder, "AGENTS.md"), "Do as I say.");
        check = fixture.Single(await fixture.OkAsync("artifact", "check", folder), "alta.artifact.check");
        Assert.IsFalse(check.GetProperty("valid").GetBoolean());
        Assert.AreEqual("AGENTS.md", check.GetProperty("errors")[0].GetProperty("path").GetString());
        File.Delete(Path.Combine(folder, "AGENTS.md"));
        var upgrade = fixture.Single(await fixture.OkAsync("artifact", "upgrade", "q4-metrics", "--dry-run"), "alta.artifact.upgrade");
        Assert.AreEqual((false, false), (upgrade.GetProperty("needed").GetBoolean(), upgrade.GetProperty("upgraded").GetBoolean()));

        // An artifact a newer CodeAlta wrote is shown, with its manifest as the file holds it, and not changed.
        var manifestPath = Path.Combine(folder, "artifact.json");
        var manifestText = await File.ReadAllTextAsync(manifestPath);
        await File.WriteAllTextAsync(manifestPath, manifestText.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2, \"shapeOfTomorrow\": true", StringComparison.Ordinal));
        var newer = fixture.Single(await fixture.OkAsync("artifact", "show", "q4-metrics", "--detailed"), "alta.artifact.detail");
        Assert.AreEqual(("newer", 2, true), (newer.GetProperty("state").GetString(), newer.GetProperty("manifest").GetProperty("schemaVersion").GetInt32(), newer.GetProperty("manifest").GetProperty("shapeOfTomorrow").GetBoolean()));
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.notWritable", "artifact", "update", "q4-metrics", "--title", "Changed");
        await File.WriteAllTextAsync(manifestPath, manifestText);

        // The review: an agent opens a thread, answers it and marks it addressed. It does not resolve it.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingBody", "artifact", "comment", "add", "q4-metrics");
        var thread = fixture.Single(await fixture.OkAsync("artifact", "comment", "add", "q4-metrics", "--page", "index.html", "--selector", "h1", "--body", "The title is the one of Q3."),
            "alta.artifact.thread");
        var threadId = thread.GetProperty("id").GetString()!;
        Assert.AreEqual(("open", "opened", "element", "agent"), (thread.GetProperty("status").GetString(), thread.GetProperty("change").GetString(),
            thread.GetProperty("anchor").GetProperty("kind").GetString(), thread.GetProperty("comments")[0].GetProperty("authorKind").GetString()));
        var replied = fixture.Single(await fixture.OkAsync(["artifact", "comment", "reply", "q4-metrics", threadId[..6], "--stdin"], stdin: "Fixed."), "alta.artifact.thread");
        Assert.AreEqual((2, "open"), (replied.GetProperty("comments").GetArrayLength(), replied.GetProperty("status").GetString()));
        Assert.AreEqual("addressed", fixture.Single(await fixture.OkAsync("artifact", "comment", "address", "q4-metrics", threadId), "alta.artifact.thread").GetProperty("status").GetString());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.threadNotFound", "artifact", "comment", "address", "q4-metrics", "no-such-thread");
        // A comment that would make the review larger than a reader accepts is refused, and the review reads as before.
        await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.invalid", ["artifact", "comment", "reply", "q4-metrics", threadId, "--stdin"], stdin: new string('x', 5 * 1024 * 1024));
        Assert.AreEqual(2, fixture.Single(await fixture.OkAsync("artifact", "comment", "list", "q4-metrics"), "alta.artifact.thread").GetProperty("comments").GetArrayLength());
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.invalidStatus", "artifact", "comment", "list", "q4-metrics", "--status", "done");
        var threads = await fixture.OkAsync("artifact", "comment", "list", "q4-metrics", "--status", "addressed");
        Assert.AreEqual(threadId, fixture.Single(threads, "alta.artifact.thread").GetProperty("id").GetString());
        var summary = fixture.Single(threads, "alta.artifact.thread.summary");
        Assert.AreEqual((1, 0, 1), (summary.GetProperty("count").GetInt32(), summary.GetProperty("open").GetInt32(), summary.GetProperty("addressed").GetInt32()));
        Assert.IsFalse((await fixture.RunAsync("tool", "list")).Stdout.Contains("artifact comment resolve", StringComparison.Ordinal), "Only the user resolves a thread, in the window.");

        // A copy starts from the files, without the review, and says where it comes from.
        var remixed = fixture.Single(await fixture.OkAsync("artifact", "remix", "q4-metrics", "--name", "q1-metrics", "--project", contoso.Slug, "--title", "Q1 metrics"), "alta.artifact.remixed");
        var copy = remixed.GetProperty("path").GetString()!;
        Assert.AreEqual((id, "Q1 metrics", "q1-metrics"), (remixed.GetProperty("remixedFrom").GetString(), remixed.GetProperty("title").GetString(), remixed.GetProperty("key").GetString()));
        Assert.AreNotEqual(id, remixed.GetProperty("id").GetString());
        Assert.IsTrue(File.Exists(Path.Combine(copy, "data", "q4.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(copy, "review")));
        Assert.AreEqual(2, fixture.Single(await fixture.OkAsync("artifact", "list", "--project", contoso.Slug), "alta.artifact.summary").GetProperty("count").GetInt32());
        // With its review when asked: the threads as they are, which are answered in the copy and stay as they were in the other.
        await File.WriteAllTextAsync(Path.Combine(folder, "review", "brief.md"), "What the page is for.");
        var reviewed = fixture.Single(await fixture.OkAsync("artifact", "remix", "q4-metrics", "--name", "q1-reviewed", "--project", contoso.Slug, "--with-review"), "alta.artifact.remixed").GetProperty("path").GetString()!;
        Assert.AreEqual("What the page is for.", await File.ReadAllTextAsync(Path.Combine(reviewed, "review", "brief.md")));
        var carried = fixture.Single(await fixture.OkAsync("artifact", "comment", "list", "q1-reviewed"), "alta.artifact.thread");
        Assert.AreEqual((threadId, "addressed", 2, thread.GetProperty("revision").GetString()),
            (carried.GetProperty("id").GetString(), carried.GetProperty("status").GetString(), carried.GetProperty("comments").GetArrayLength(), carried.GetProperty("revision").GetString()));
        Assert.AreEqual(3, fixture.Single(await fixture.OkAsync(["artifact", "comment", "reply", "q1-reviewed", threadId, "--stdin"], stdin: "Answered in the copy."), "alta.artifact.thread").GetProperty("comments").GetArrayLength());
        Assert.AreEqual(2, fixture.Single(await fixture.OkAsync("artifact", "comment", "list", "q4-metrics"), "alta.artifact.thread").GetProperty("comments").GetArrayLength());
        await fixture.OkAsync("artifact", "delete", "q1-reviewed", "--delete-files");

        // Out of the map with its folder, or out of the map only.
        var deleted = fixture.Single(await fixture.OkAsync("artifact", "delete", "q1-metrics", "--delete-files"), "alta.artifact.deleted");
        Assert.AreEqual((true, true), (deleted.GetProperty("unregistered").GetBoolean(), deleted.GetProperty("filesDeleted").GetBoolean()));
        Assert.IsFalse(Directory.Exists(copy));
        deleted = fixture.Single(await fixture.OkAsync("artifact", "delete", "q4-metrics"), "alta.artifact.deleted");
        Assert.AreEqual((true, false, id), (deleted.GetProperty("unregistered").GetBoolean(), deleted.GetProperty("filesDeleted").GetBoolean(), deleted.GetProperty("id").GetString()));
        Assert.IsFalse((await File.ReadAllTextAsync(ProjectManifest.PathOf(contoso.ProjectPath))).Contains("[artifacts.", StringComparison.Ordinal));
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync("artifact", "list", "--all"), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync("artifact", "list", "--all", "--query", "metrics"), "alta.artifact.summary").GetProperty("count").GetInt32());
        // The folder is still an artifact, named by its path; no map declares it any more.
        Assert.AreEqual(id, fixture.Single(await fixture.OkAsync("artifact", "show", folder), "alta.artifact.detail").GetProperty("id").GetString());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "show", "q4-metrics");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.notDeclared", "artifact", "delete", folder);
        // Only the folder of an artifact is removed.
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "delete", contoso.ProjectPath, "--delete-files");
        Assert.IsTrue(Directory.Exists(contoso.ProjectPath));
    }

    [TestMethod]
    public async Task Artifact_ASessionChangesTheArtifactsOfItsProject_AndReadsTheOthers()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var alpha = await fixture.AddProjectAsync("alpha");
        var beta = await fixture.AddProjectAsync("beta");
        var ofAlpha = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = alpha.Id };
        var ofBeta = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = beta.Id };

        // Without --project, a session creates in its own project.
        var report = fixture.Single(await fixture.OkAsync(["artifact", "create", "report", "--type", "page"], caller: ofBeta), "alta.artifact.created");
        var folder = report.GetProperty("path").GetString()!;
        Assert.AreEqual(Path.Combine(beta.ProjectPath, "artifacts", "report"), folder);

        // A session of another project reads it, lists its own (none), and changes nothing of it.
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync(["artifact", "list"], caller: ofAlpha), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync(["artifact", "list"], caller: ofBeta), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual("report", fixture.Single(await fixture.OkAsync(["artifact", "show", "report"], caller: ofAlpha), "alta.artifact.detail").GetProperty("key").GetString());
        await fixture.OkAsync(["artifact", "check", "report"], caller: ofAlpha);
        await fixture.OkAsync(["artifact", "upgrade", "report", "--dry-run"], caller: ofAlpha);
        foreach (var (args, stdin) in new (string[], string?)[]
                 {
                     (["artifact", "update", "report", "--title", "Mine"], null),
                     (["artifact", "op", "report", "write-file", "--stdin"], """{ "path": "index.html", "content": "taken" }"""),
                     (["artifact", "upgrade", "report"], null),
                     (["artifact", "comment", "add", "report", "--body", "A note."], null),
                     (["artifact", "delete", "report", "--delete-files"], null),
                     (["artifact", "create", "mine", "--type", "page", "--project", beta.Slug], null),
                     (["artifact", "remix", "report", "--name", "mine", "--project", beta.Slug], null),
                 })
        {
            await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", args, stdin, ofAlpha);
        }

        // The folder a command is run from is one its caller chooses: it gives no right. Neither does it give a project
        // to a session that has none.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "update", "report", "--title", "Mine"], caller: ofAlpha, cwd: beta.ProjectPath);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "update", folder, "--title", "Mine"], caller: ofAlpha, cwd: folder);
        var ofNone = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-9" };
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "update", "report", "--title", "Mine"], caller: ofNone, cwd: beta.ProjectPath);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "create", "mine", "--type", "page"], caller: ofNone, cwd: beta.ProjectPath);

        // A folder outside its repository is no place for an artifact of it.
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidPath", ["artifact", "create", "mine", "--type", "page", "--path", Path.Combine(beta.ProjectPath, "artifacts", "mine")], caller: ofAlpha);
        Assert.IsFalse((await File.ReadAllTextAsync(Path.Combine(folder, "index.html"))).Contains("taken", StringComparison.Ordinal));
        Assert.IsFalse(Directory.Exists(Path.Combine(beta.ProjectPath, "artifacts", "mine")));
        // It copies it into its own project: a page carries nothing that needs trust.
        var mine = fixture.Single(await fixture.OkAsync(["artifact", "remix", "report", "--name", "mine"], caller: ofAlpha), "alta.artifact.remixed");
        Assert.AreEqual(Path.Combine(alpha.ProjectPath, "artifacts", "mine"), mine.GetProperty("path").GetString());
        // An artifact with code stays in the repository that trusts it.
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.trustRequired", ["artifact", "remix", "report", "--name", "coded"], caller: ofAlpha);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.trustRequired", ["artifact", "remix", folder, "--name", "coded", "--project", alpha.Slug]);
        Assert.IsFalse(Directory.Exists(Path.Combine(alpha.ProjectPath, "artifacts", "coded")));
        var coded = fixture.Single(await fixture.OkAsync(["artifact", "remix", "report", "--name", "coded"], caller: ofBeta), "alta.artifact.remixed").GetProperty("path").GetString()!;
        Assert.IsTrue(File.Exists(Path.Combine(coded, "plugin", "plugin.cs")), "In the repository that declares it, an artifact is copied with its code.");
        // How far each is trusted: a page needs none, a folder of a project is trusted as the project is, the same code
        // under `.alta` came from outside, and code that reaches out of its folder is refused wherever it is.
        async Task<string?> TrustOf(string reference) => fixture.Single(await fixture.OkAsync("artifact", "show", reference), "alta.artifact.detail").GetProperty("trust").GetString();
        Assert.AreEqual("notNeeded", await TrustOf(Path.Combine(alpha.ProjectPath, "artifacts", "mine")));
        Assert.AreEqual("project", await TrustOf("coded"));
        Assert.AreEqual("project", fixture.Single(await fixture.OkAsync("artifact", "check", "coded"), "alta.artifact.check").GetProperty("trust").GetProperty("state").GetString());
        var installed = Path.Combine(beta.ProjectPath, ".alta", "artifacts", "from-outside");
        CopyTree(coded, installed);
        Assert.AreEqual("untrusted", await TrustOf(installed));
        // The operation its code adds runs in the project, after a build; the same code from outside is never built.
        Assert.IsTrue(fixture.Single(await fixture.OkAsync("artifact", "show", "coded"), "alta.artifact.detail").GetProperty("hasCode").GetBoolean());
        Assert.AreEqual(0, fixture.Code.Loads, "Showing an artifact builds none of its code.");
        var stamped = fixture.Single(await fixture.OkAsync(["artifact", "op", "coded", "stamp"], caller: ofBeta), "alta.artifact.operation");
        CollectionAssert.AreEqual(new[] { "stamp.txt" }, Strings(stamped.GetProperty("changed")));
        Assert.AreEqual(1, fixture.Code.Loads);
        await fixture.FailsAsync(AltaExitCodes.PolicyDenied, "artifact.untrusted", "artifact", "op", installed, "stamp");
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "op", "coded", "stamp"], caller: ofAlpha);
        Assert.AreEqual(1, fixture.Code.Loads, "The code of a copy nobody trusted, or of an artifact a session may not change, is not built.");
        Assert.IsFalse(File.Exists(Path.Combine(installed, "stamp.txt")));
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.operationNotFound", "artifact", "op", Path.Combine(alpha.ProjectPath, "artifacts", "mine"), "stamp");
        File.Delete(Path.Combine(coded, "stamp.txt"));
        await File.WriteAllTextAsync(Path.Combine(coded, "plugin", "plugin.cs"), "#:include ../../../secrets.cs\n// code");
        Assert.AreEqual("refused", await TrustOf("coded"));
        Directory.Delete(Path.Combine(beta.ProjectPath, ".alta", "artifacts"), recursive: true);
        await fixture.OkAsync(["artifact", "delete", "coded", "--delete-files"], caller: ofBeta);
        Directory.Delete(Path.Combine(folder, "plugin"), recursive: true);

        // An artifact is not made inside another, and one that holds another is not removed whole.
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidPath", ["artifact", "create", "inner", "--type", "page", "--path", "artifacts/report/inner"], caller: ofBeta);
        var inner = Path.Combine(folder, "inner");
        CopyTree(Path.Combine(alpha.ProjectPath, "artifacts", "mine"), inner);
        Assert.IsTrue(ProjectManifestEditor.AddArtifact(beta.ProjectPath, "inner", new ProjectManifestEdit(Path: "artifacts/report/inner")).Succeeded);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.holdsArtifact", ["artifact", "delete", "report", "--delete-files"], caller: ofBeta);
        Assert.IsTrue(File.Exists(Path.Combine(inner, "artifact.json")));
        StringAssert.Contains(await File.ReadAllTextAsync(ProjectManifest.PathOf(beta.ProjectPath)), "[artifacts.report]");
        await fixture.OkAsync(["artifact", "delete", "inner", "--delete-files"], caller: ofBeta);

        // No artifact goes under a folder of settings, where a file is read as a skill, as a setting or as code; and a
        // session changes none that is there, however it came to be.
        foreach (var path in new[] { ".alta/skills/mine", ".github/mine", "docs/.cache/mine" })
        {
            await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidPath", ["artifact", "create", "mine", "--type", "page", "--path", path], caller: ofAlpha);
            await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidPath", "artifact", "create", "mine", "--type", "page", "--project", alpha.Slug, "--path", path);
            Assert.IsFalse(Directory.Exists(Path.Combine(alpha.ProjectPath, path)));
        }

        var hiddenFolder = Path.Combine(alpha.ProjectPath, ".alta", "skills", "planted");
        CopyTree(Path.Combine(alpha.ProjectPath, "artifacts", "mine"), hiddenFolder);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.protectedFolder", ["artifact", "op", hiddenFolder, "write-file", "--stdin"],
            stdin: """{ "path": "notes.md", "content": "planted" }""", caller: ofAlpha);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.protectedFolder", ["artifact", "delete", hiddenFolder, "--delete-files"], caller: ofAlpha);
        Assert.IsFalse(File.Exists(Path.Combine(hiddenFolder, "notes.md")));
        Assert.IsTrue(File.Exists(Path.Combine(hiddenFolder, "artifact.json")));

        // A link inside its project does not take a session to the artifact of another one.
        if (TestLinks.CanCreateSymbolicLinks)
        {
            Directory.CreateSymbolicLink(Path.Combine(alpha.ProjectPath, "theirs"), Path.Combine(beta.ProjectPath, "artifacts"));
            await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.linkedFolder", ["artifact", "update", Path.Combine(alpha.ProjectPath, "theirs", "report"), "--title", "Mine"], caller: ofAlpha);
            await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.linkedFolder", ["artifact", "create", "mine", "--type", "page", "--path", "theirs/mine"], caller: ofAlpha);
            Assert.IsFalse(Directory.Exists(Path.Combine(beta.ProjectPath, "artifacts", "mine")));
        }

        // The session of an artifact works in its folder: it changes it, and creates nothing beside it.
        var ofReport = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-3", SourceProjectId = report.GetProperty("projectId").GetString() };
        Assert.AreEqual("Report 2026", fixture.Single(await fixture.OkAsync(["artifact", "update", "report", "--title", "Report 2026"], caller: ofReport), "alta.artifact.updated")
            .GetProperty("title").GetString());
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "create", "sibling", "--type", "page"], caller: ofReport);
        // And the user, who calls from no session, changes any of them.
        await fixture.OkAsync("artifact", "update", "report", "--title", "Report");
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    [TestMethod]
    public async Task Artifact_ASessionKeepsADraftApart_ThenKeepsItInItsProject()
    {
        using var fixture = await Fixture.CreateAsync(sessions: true, artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        // Two sessions that ran: each has its journal, and the folder of its files beside it.
        foreach (var sessionId in new[] { "session-1", "session-2" }) await fixture.SessionCatalog!.JournalStore.EnsureHeaderAsync(SessionOf(contoso, sessionId));

        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        var other = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = contoso.Id };

        // Kept apart: in the folder of the files of the session, declared by no map, and no file of the project.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.noSession", "artifact", "create", "draft", "--type", "page", "--scratch");
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "usage.scopeConflict", ["artifact", "create", "draft", "--type", "page", "--scratch", "--path", "docs/draft"], caller: session);
        var draft = fixture.Single(await fixture.OkAsync(["artifact", "create", "draft", "--type", "page", "--title", "A draft", "--scratch", "--stdin"], stdin: PageInput, caller: session),
            "alta.artifact.created");
        var id = draft.GetProperty("id").GetString()!;
        var folder = draft.GetProperty("path").GetString()!;
        Assert.AreEqual(("draft", "scratch"), (draft.GetProperty("key").GetString(), draft.GetProperty("scope").GetString()));
        StringAssert.Contains(folder.Replace('\\', '/'), "session-1.attachments/artifacts/draft");
        Assert.IsFalse(folder.StartsWith(contoso.ProjectPath, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(File.Exists(ProjectManifest.PathOf(contoso.ProjectPath)));
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts")));

        // The session names it, changes it and lists it; it is no artifact of the project, and another session does not see it.
        Assert.AreEqual(id, fixture.Single(await fixture.OkAsync(["artifact", "show", "draft"], caller: session), "alta.artifact.detail").GetProperty("id").GetString());
        await fixture.OkAsync(["artifact", "update", "draft", "--title", "The draft"], caller: session);
        await fixture.OkAsync(["artifact", "comment", "add", "draft", "--body", "Check the numbers."], caller: session);
        Assert.AreEqual("The draft", fixture.Single(await fixture.OkAsync(["artifact", "list", "--scratch"], caller: session), "alta.artifact.item").GetProperty("title").GetString());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync(["artifact", "list"], caller: session), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync(["artifact", "list", "--all"], caller: session), "alta.artifact.summary").GetProperty("count").GetInt32(), "A draft is listed when it is asked for, as a search does.");
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync(["artifact", "list", "--scratch"], caller: other), "alta.artifact.summary").GetProperty("count").GetInt32());
        await fixture.FailsWithAsync(AltaExitCodes.NotFound, "artifact.notFound", ["artifact", "show", "draft"], caller: other);
        foreach (var args in new string[][] { ["artifact", "show", folder], ["artifact", "comment", "list", folder], ["artifact", "update", folder, "--title", "Theirs"], ["artifact", "remix", folder, "--name", "taken"], ["artifact", "keep", folder] })
        {
            await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.otherSession", args, caller: other);
        }

        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts")));
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "usage.scopeConflict", ["artifact", "list", "--scratch", "--all"], caller: session);
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.notDeclared", ["artifact", "delete", "draft"], caller: session);

        // With code, it is not brought into a project by a command: neither when its manifest hides what it is.
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        Assert.AreEqual("untrusted", fixture.Single(await fixture.OkAsync(["artifact", "show", "draft"], caller: session), "alta.artifact.detail").GetProperty("trust").GetString(),
            "What a session wrote apart is not a folder of the project.");
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.trustRequired", ["artifact", "keep", "draft"], caller: session);
        var manifestOfDraft = await File.ReadAllTextAsync(Path.Combine(folder, "artifact.json"));
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), "{ not json");
        await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.notWritable", ["artifact", "keep", "draft"], caller: session);
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), manifestOfDraft.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99", StringComparison.Ordinal));
        await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.notWritable", ["artifact", "keep", "draft"], caller: session);
        Assert.IsTrue(Directory.Exists(folder));
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts")));
        await File.WriteAllTextAsync(Path.Combine(folder, "artifact.json"), manifestOfDraft);
        Directory.Delete(Path.Combine(folder, "plugin"), recursive: true);

        // Kept: the same artifact, with its review, in the project and in its map. Nothing is left with the session.
        var kept = fixture.Single(await fixture.OkAsync(["artifact", "keep", "draft", "--name", "q4-metrics"], caller: session), "alta.artifact.kept");
        var home = Path.Combine(contoso.ProjectPath, "artifacts", "q4-metrics");
        Assert.AreEqual((id, "q4-metrics", home, "repo", "The draft"),
            (kept.GetProperty("id").GetString(), kept.GetProperty("key").GetString(), kept.GetProperty("path").GetString(), kept.GetProperty("scope").GetString(), kept.GetProperty("title").GetString()));
        Assert.IsFalse(Directory.Exists(folder));
        StringAssert.Contains(await File.ReadAllTextAsync(ProjectManifest.PathOf(contoso.ProjectPath)), "[artifacts.q4-metrics]");
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync(["artifact", "comment", "list", "q4-metrics"], caller: other), "alta.artifact.thread.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(0, fixture.Single(await fixture.OkAsync(["artifact", "list", "--scratch"], caller: session), "alta.artifact.summary").GetProperty("count").GetInt32());
        Assert.AreEqual(1, fixture.Single(await fixture.OkAsync(["artifact", "list"], caller: other), "alta.artifact.summary").GetProperty("count").GetInt32());
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.notScratch", ["artifact", "keep", "q4-metrics", "--name", "again"], caller: session);

        // A draft the map refuses stays with the session, whole; one that is not wanted is removed.
        var second = fixture.Single(await fixture.OkAsync(["artifact", "create", "second", "--type", "page", "--scratch"], caller: session), "alta.artifact.created").GetProperty("path").GetString()!;
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "manifest.invalid", ["artifact", "keep", "second", "--key", "q4-metrics"], caller: session);
        Assert.IsTrue(File.Exists(Path.Combine(second, "artifact.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "second")));
        await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.io", ["artifact", "keep", "second", "--name", "q4-metrics"], caller: session);
        Assert.IsTrue(File.Exists(Path.Combine(second, "artifact.json")));
        await fixture.OkAsync(["artifact", "delete", "second", "--delete-files"], caller: session);
        Assert.IsFalse(Directory.Exists(second));
    }

    [TestMethod]
    public async Task Artifact_APackedArtifact_LeavesWithoutSecrets_AndArrivesAsACopyFromOutside()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "q4-metrics", "--type", "page", "--project", contoso.Slug, "--title", "Q4 metrics", "--stdin"], stdin: PageInput),
            "alta.artifact.created");
        var id = created.GetProperty("id").GetString()!;
        var folder = created.GetProperty("path").GetString()!;
        await fixture.OkAsync("artifact", "comment", "add", "q4-metrics", "--body", "Check the legend.");
        var zip = Path.Combine(fixture.Root, "out", "q4-metrics.alta-artifact.zip");

        // What is not the zip of an artifact is not written.
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingOutput", "artifact", "pack", "q4-metrics");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "pack", "q4-metrics", "--out", Path.Combine(fixture.Root, "out", "q4.zip"));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "pack", "q4-metrics", "--out", Path.Combine(folder, "inside.alta-artifact.zip"));

        // A secret this computer knows, or what has the shape of a token, keeps it from leaving: nothing is written, and
        // the answer says where it is without showing it.
        fixture.KnownSecrets.Add("correct-horse-battery-staple");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "The password is correct-horse-battery-staple.\n");
        var blocked = await fixture.RunAsync("artifact", "pack", "q4-metrics", "--out", zip);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, blocked.ExitCode, blocked.Stdout);
        Assert.AreEqual("artifact.secretsDetected", fixture.Single(blocked, "alta.error").GetProperty("code").GetString());
        var findings = fixture.Single(blocked, "alta.artifact.secrets");
        Assert.AreEqual(("notes.md", 1), (findings.GetProperty("findings")[0].GetProperty("path").GetString(), findings.GetProperty("findings")[0].GetProperty("line").GetInt32()));
        Assert.IsFalse(blocked.Stdout.Contains("correct-horse-battery-staple", StringComparison.Ordinal), "The answer never shows the secret.");
        // An export to any format is held by the same gate.
        var text = Path.Combine(fixture.Root, "out", "q4-metrics.txt");
        var heldBack = await fixture.RunAsync("artifact", "export", "q4-metrics", "--format", "fixture.text", "--out", text);
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "artifact.secretsDetected"), (heldBack.ExitCode, fixture.Single(heldBack, "alta.error").GetProperty("code").GetString()));
        Assert.AreEqual("notes.md", fixture.Single(heldBack, "alta.artifact.secrets").GetProperty("findings")[0].GetProperty("path").GetString());
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(zip)) && Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(zip)!).Any(), "Nothing is left of a zip that did not leave.");
        File.Delete(Path.Combine(folder, "notes.md"));

        // Exported: a plugin's format receives a copy without the review unless it travels, and says what it loses.
        var exporters = fixture.Single(await fixture.OkAsync("artifact", "types"), "alta.artifact.type").GetProperty("exporters").EnumerateArray().Select(static exporter => exporter.GetProperty("id").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "zip", "fixture.text" }, exporters);
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingFormat", "artifact", "export", "q4-metrics", "--out", text);
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.missingOutput", "artifact", "export", "q4-metrics", "--format", "fixture.text");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "export", "q4-metrics", "--format", "pdf", "--out", Path.Combine(fixture.Root, "out", "q4.pdf"));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidInput", "artifact", "export", "q4-metrics", "--format", "fixture.text", "--out", Path.Combine(fixture.Root, "out", "q4.html"));
        var exported = fixture.Single(await fixture.OkAsync("artifact", "export", "q4-metrics", "--format", "fixture.text", "--out", text), "alta.artifact.exported");
        Assert.AreEqual((text, "fixture.text", "export.styles"), (exported.GetProperty("out").GetString(), exported.GetProperty("format").GetString(), exported.GetProperty("losses")[0].GetProperty("code").GetString()));
        StringAssert.StartsWith(await File.ReadAllTextAsync(text), "Q4 metrics (without its review)\n<!doctype html>");
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.io", "artifact", "export", "q4-metrics", "--format", "fixture.text", "--out", text);
        File.Delete(text);
        await fixture.OkAsync("artifact", "export", "q4-metrics", "--format", "fixture.text", "--out", text, "--include-review");
        StringAssert.StartsWith(await File.ReadAllTextAsync(text), "Q4 metrics (with its review)");
        File.Delete(text);
        // The built-in format is the zip another CodeAlta installs.
        var exportedZip = Path.Combine(fixture.Root, "out", "exported.alta-artifact.zip");
        await fixture.OkAsync("artifact", "export", "q4-metrics", "--format", "zip", "--out", exportedZip);
        Assert.AreEqual(id, fixture.Single(await fixture.OkAsync("artifact", "unpack", exportedZip, "--project", contoso.Slug), "alta.artifact.unpacked").GetProperty("id").GetString());
        Directory.Delete(Path.Combine(contoso.ProjectPath, ".alta", "artifacts"), recursive: true);
        File.Delete(exportedZip);

        // Packed: the files of the artifact, without its review unless it is asked for.
        var packed = fixture.Single(await fixture.OkAsync("artifact", "pack", "q4-metrics", "--out", zip), "alta.artifact.packed");
        Assert.AreEqual((id, zip, false), (packed.GetProperty("id").GetString(), packed.GetProperty("out").GetString(), packed.GetProperty("includeReview").GetBoolean()));
        Assert.IsTrue(File.Exists(zip));
        CollectionAssert.AreEqual(new[] { zip }, Directory.GetFileSystemEntries(Path.GetDirectoryName(zip)!));
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.io", "artifact", "pack", "q4-metrics", "--out", zip);
        var withReview = Path.Combine(fixture.Root, "out", "reviewed.alta-artifact.zip");
        Assert.IsTrue(fixture.Single(await fixture.OkAsync("artifact", "pack", "q4-metrics", "--out", withReview, "--include-review"), "alta.artifact.packed").GetProperty("files").GetInt32()
            > packed.GetProperty("files").GetInt32());

        // Unpacked in another project: a copy from outside, under `.alta/artifacts`, which git ignores and no map declares.
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.zipNotFound", "artifact", "unpack", Path.Combine(fixture.Root, "none.alta-artifact.zip"), "--project", fabrikam.Slug);
        await fixture.FailsAsync(AltaExitCodes.Usage, "usage.scopeConflict", "artifact", "unpack", zip, "--project", fabrikam.Slug, "--global");
        var unpacked = fixture.Single(await fixture.OkAsync("artifact", "unpack", zip, "--project", fabrikam.Slug), "alta.artifact.unpacked");
        var installed = Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "q4-metrics");
        Assert.AreEqual((id, "q4-metrics", installed, "installed", "notNeeded"), (unpacked.GetProperty("id").GetString(), unpacked.GetProperty("key").GetString(),
            unpacked.GetProperty("path").GetString(), unpacked.GetProperty("scope").GetString(), unpacked.GetProperty("trust").GetString()));
        Assert.AreEqual("*\n", await File.ReadAllTextAsync(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", ".gitignore")));
        Assert.IsFalse(File.Exists(ProjectManifest.PathOf(fabrikam.ProjectPath)));
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(installed, ".source.json")), "q4-metrics.alta-artifact.zip");
        Assert.IsFalse(Directory.Exists(Path.Combine(installed, "review")));
        Assert.IsTrue(fixture.Single(await fixture.OkAsync("artifact", "check", installed), "alta.artifact.check").GetProperty("valid").GetBoolean(), "The note of where it came from is no file of the artifact.");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.nameTaken", "artifact", "unpack", zip, "--project", fabrikam.Slug);
        await fixture.OkAsync("artifact", "unpack", withReview, "--project", fabrikam.Slug, "--name", "reviewed-copy");
        Assert.IsTrue(File.Exists(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "reviewed-copy", "review", "comments.json")));

        // It is listed with the artifacts of its project, named by the name it was installed under, and found by a search.
        var items = Records(await fixture.OkAsync("artifact", "list", "--project", fabrikam.Slug)).Where(static line => Type(line) == "alta.artifact.item").ToArray();
        CollectionAssert.AreEquivalent(new[] { "q4-metrics", "reviewed-copy" }, items.Select(static item => item.GetProperty("key").GetString()).ToArray());
        Assert.IsTrue(items.All(static item => item.GetProperty("scope").GetString() == "installed"));
        Assert.AreEqual(id, fixture.Single(await fixture.OkAsync(["artifact", "show", "reviewed-copy"], cwd: fabrikam.ProjectPath), "alta.artifact.detail").GetProperty("id").GetString());
        var found = Records(await fixture.OkAsync("artifact", "list", "--all", "--query", "metrics")).Where(static line => Type(line) == "alta.artifact.item").ToArray();
        CollectionAssert.AreEquivalent(new[] { "repo", "installed", "installed" }, found.Select(static item => item.GetProperty("scope").GetString()).ToArray());

        // What a zip holds is checked as it is unpacked: one that is no artifact leaves nothing.
        var notOne = Path.Combine(fixture.Root, "out", "not-one.alta-artifact.zip");
        await File.WriteAllTextAsync(notOne, "not a zip");
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.invalid", "artifact", "unpack", notOne, "--project", fabrikam.Slug);
        Assert.IsFalse(Directory.Exists(Path.Combine(fabrikam.ProjectPath, ".alta", "artifacts", "not-one")));

        // A session installs in its own project only, changes nothing of what came from outside, and copies it as a page.
        var ofFabrikam = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = fabrikam.Id };
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "unpack", zip, "--project", contoso.Slug, "--name", "theirs"], caller: ofFabrikam);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "unpack", zip, "--global"], caller: ofFabrikam);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.protectedFolder", ["artifact", "update", "q4-metrics", "--title", "Mine"], caller: ofFabrikam);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "pack", "q4-metrics", "--out", Path.Combine(fixture.Root, "out", "theirs.alta-artifact.zip")], caller: ofFabrikam);
        await fixture.OkAsync(["artifact", "unpack", zip, "--name", "again"], caller: ofFabrikam);
        var copy = fixture.Single(await fixture.OkAsync(["artifact", "remix", "again", "--name", "ours"], caller: ofFabrikam), "alta.artifact.remixed");
        Assert.AreEqual((Path.Combine(fabrikam.ProjectPath, "artifacts", "ours"), "repo", id),
            (copy.GetProperty("path").GetString(), copy.GetProperty("scope").GetString(), copy.GetProperty("remixedFrom").GetString()));

        // Installed for the user: outside every project. Removed with its folder, by the user.
        var global = fixture.Single(await fixture.OkAsync("artifact", "unpack", zip, "--global", "--name", "shared"), "alta.artifact.unpacked");
        Assert.AreEqual((Path.Combine(fixture.Options.GlobalRoot, "artifacts", "shared"), "global"), (global.GetProperty("path").GetString(), global.GetProperty("scope").GetString()));
        Assert.IsFalse(File.Exists(Path.Combine(fixture.Options.GlobalRoot, "artifacts", ".gitignore")));
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.notDeclared", "artifact", "delete", global.GetProperty("path").GetString()!);
        await fixture.OkAsync("artifact", "delete", global.GetProperty("path").GetString()!, "--delete-files");
        Assert.IsFalse(Directory.Exists(global.GetProperty("path").GetString()));
    }

    [TestMethod]
    public async Task Artifact_ACommandShowsAnArtifactInTheWindow_WhereThereIsOne()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var folder = fixture.Single(await fixture.OkAsync(["artifact", "create", "report", "--type", "page", "--project", contoso.Slug, "--title", "Q4 report", "--stdin"], stdin: PageInput),
            "alta.artifact.created").GetProperty("path").GetString()!;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };

        // A session shows what it made to the user, in the window of that session; the user shows any artifact, by its folder too.
        var opened = fixture.Single(await fixture.OkAsync(["artifact", "open", "report"], caller: session), "alta.artifact.opened");
        Assert.AreEqual((folder, "report"), (opened.GetProperty("path").GetString(), opened.GetProperty("key").GetString()));
        await fixture.OkAsync("artifact", "open", folder);
        CollectionAssert.AreEqual(new (string, string?, string?, string?)[] { (folder, "Q4 report", contoso.Id, "session-1"), (folder, "Q4 report", contoso.Id, null) }, fixture.ArtifactView.Shown);

        // A plain HTML file is shown as the file it is: the window says whether it is one of a project.
        var plain = Path.Combine(contoso.ProjectPath, "notes.html");
        File.WriteAllText(plain, "<h1>Notes</h1>");
        var file = fixture.Single(await fixture.OkAsync(["artifact", "open", plain], caller: session), "alta.artifact.opened");
        Assert.AreEqual((plain, "window"), (file.GetProperty("document").GetString(), file.GetProperty("shownIn").GetString()));
        Assert.AreEqual((plain, "notes.html", contoso.Id, "session-1"), fixture.ArtifactView.Shown[^1]);
        // One of no project is what a reference that names nothing is: no window is asked, and nothing says the file is there.
        var loose = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(contoso.ProjectPath)!, "no-project-" + Guid.NewGuid().ToString("N"))).FullName, "page.html");
        File.WriteAllText(loose, "<h1>Outside</h1>");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "open", loose);
        Directory.Delete(Path.GetDirectoryName(loose)!, recursive: true);

        // What is no artifact is not shown, and without a window nothing is.
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "open", "none");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "open", Path.Combine(contoso.ProjectPath, "none.html"));
        fixture.ArtifactView.HasWindow = false;
        await fixture.FailsAsync(AltaExitCodes.ServiceUnavailable, "view.unavailable", "artifact", "open", "report");
        await fixture.FailsAsync(AltaExitCodes.ServiceUnavailable, "view.unavailable", "artifact", "open", plain);
        Assert.AreEqual(3, fixture.ArtifactView.Shown.Count);

        // A host that shows nothing has no such command.
        using var headless = await Fixture.CreateAsync(artifacts: true, window: false);
        Assert.IsFalse((await headless.RunAsync("tool", "list")).Stdout.Contains("artifact open", StringComparison.Ordinal));
        Assert.IsTrue((await headless.RunAsync("tool", "list")).Stdout.Contains("artifact show", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Artifact_AWebApp_IsShownFromTheServerOfAJobOfItsSession_AndFromNothingElse()
    {
        var token = TestContext.CancellationToken;
        using var node = await Fixture.CreateAsync(artifacts: true, window: false, previews: true, jobs: true);
        var contoso = await node.AddProjectAsync("contoso");
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        var port = FreeLoopbackPort();
        // The server of the session: a program its background job runs, which listens on the loopback.
        var listen = OperatingSystem.IsWindows()
            ? $"$l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, {port}); $l.Start(); Start-Sleep -Seconds 300"
            : $"python3 -c \"import socket, time; s = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(('127.0.0.1', {port})); s.listen(5); time.sleep(300)\"";
        var job = node.Jobs!.Start(new CodeAlta.Orchestration.Jobs.SessionJobRequest { SessionId = "session-1", Command = listen, Folder = contoso.ProjectPath }).Job!;
        // Another program of this computer that listens: no job of the session started it.
        using var other = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        other.Start();
        var otherPort = ((System.Net.IPEndPoint)other.LocalEndpoint).Port;
        try
        {
            var deadline = DateTime.UtcNow + TestTime.Seconds(30);
            while ((await CodeAlta.Core.Processes.PortListeners.ListAsync(port, token)).Count == 0)
            {
                if (node.Jobs.Get(job.Id)?.State != CodeAlta.Orchestration.Jobs.SessionJobState.Running)
                    Assert.Inconclusive("The listener of the test did not start here: " + node.Jobs.ReadOutput(job.Id)?.Text);
                if (DateTime.UtcNow > deadline) Assert.Inconclusive("This computer does not tell who listens on a port (lsof or netstat).");
                await Task.Delay(100, token);
            }

            var opened = node.Single(await node.OkAsync(["artifact", "open", $"http://localhost:{port}/admin?tab=2#top"], caller: session), "alta.artifact.opened");
            var kept = node.Previews!.Of("session-1").Single();
            Assert.AreEqual(("preview", kept.Id, job.Id, $"http://localhost:{port}/admin?tab=2"),
                (opened.GetProperty("shownIn").GetString(), opened.GetProperty("preview").GetString(), opened.GetProperty("job").GetString(), opened.GetProperty("address").GetString()));
            Assert.AreEqual(new CodeAlta.Artifacts.SessionWebApp("http", "localhost", port, "/admin?tab=2", job.Id), kept.WebApp);
            Assert.AreEqual(($"localhost:{port}/admin?tab=2", "", false), (kept.Title, kept.Folder, kept.IsStillThere()));
            // Shown again at another page, it is the same preview: a page opened elsewhere goes on.
            var again = node.Single(await node.OkAsync(["artifact", "open", $"http://localhost:{port}/"], caller: session), "alta.artifact.opened");
            Assert.AreEqual(kept.Id, again.GetProperty("preview").GetString());
            Assert.AreEqual(($"localhost:{port}", "/"), (node.Previews.Of("session-1").Single().Title, node.Previews.Of("session-1").Single().WebApp!.Entry));

            // What no job of the session serves is not shown: a program of the computer, the server of another session,
            // a port nothing listens on.
            foreach (var (address, caller) in new[]
            {
                ($"http://localhost:{otherPort}/", session),
                ($"http://localhost:{port}/", new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = contoso.Id }),
                ($"http://localhost:{FreeLoopbackPort()}/", session),
            })
            {
                await node.FailsWithAsync(AltaExitCodes.NotFound, "preview.noJob", ["artifact", "open", address], caller: caller);
            }

            // Only the loopback of this computer, by an address without a user.
            foreach (var address in new[] { "http://example.com/", "https://192.168.1.20:5173/", $"http://user:secret@localhost:{port}/" })
                await node.FailsWithAsync(AltaExitCodes.Usage, "preview.notLoopback", ["artifact", "open", address], caller: session);
            // A preview belongs to a session: a command no session calls shows no web app.
            await node.FailsAsync(AltaExitCodes.ServiceUnavailable, "view.unavailable", "artifact", "open", $"http://localhost:{port}/");
            Assert.AreEqual(1, node.Previews.Of("session-1").Count);

            // A sandboxed session shows none, on any system.
            using var sandboxed = await Fixture.CreateAsync(artifacts: true, window: false, previews: true, jobs: true, sandboxed: true);
            var refused = await sandboxed.FailsWithAsync(AltaExitCodes.PolicyDenied, "sandbox.refused", ["artifact", "open", $"http://localhost:{port}/"], caller: session);
            StringAssert.Contains(refused.GetProperty("message").GetString(), "without a sandbox");
            await sandboxed.Jobs!.DisposeAsync();
        }
        finally
        {
            await node.Jobs.CancelAsync(job.Id, cancellationToken: CancellationToken.None);
            await node.Jobs.DisposeAsync();
        }
    }

    public TestContext TestContext { get; set; } = null!;

    private static int FreeLoopbackPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    [TestMethod]
    public async Task Artifact_WhatASessionShows_IsKeptAsItsPreview_ForWhoFollowsItFromAnotherComputer()
    {
        // A machine with neither a window nor a browser: the preview of the session is how the artifact is shown.
        using var node = await Fixture.CreateAsync(artifacts: true, window: false, previews: true);
        var contoso = await node.AddProjectAsync("contoso");
        var folder = node.Single(await node.OkAsync(["artifact", "create", "report", "--type", "page", "--project", contoso.Slug, "--title", "Q4 report", "--stdin"], stdin: PageInput),
            "alta.artifact.created").GetProperty("path").GetString()!;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };

        var opened = node.Single(await node.OkAsync(["artifact", "open", "report"], caller: session), "alta.artifact.opened");
        var kept = node.Previews!.Of("session-1").Single();
        Assert.AreEqual(("preview", kept.Id), (opened.GetProperty("shownIn").GetString(), opened.GetProperty("preview").GetString()));
        Assert.AreEqual((Path.GetFullPath(folder), null, "Q4 report"), (kept.Folder, kept.Document, kept.Title));
        // Shown again, it is the same preview: a page opened elsewhere goes on.
        Assert.AreEqual(kept.Id, node.Single(await node.OkAsync(["artifact", "open", "report"], caller: session), "alta.artifact.opened").GetProperty("preview").GetString());

        // A plain HTML file of a project is kept as the page it is.
        var plain = Path.Combine(contoso.ProjectPath, "notes.html");
        File.WriteAllText(plain, "<h1>Notes</h1>");
        var file = node.Single(await node.OkAsync(["artifact", "open", plain], caller: session), "alta.artifact.opened");
        Assert.AreEqual("preview", file.GetProperty("shownIn").GetString());
        var page = node.Previews.Find(file.GetProperty("preview").GetString())!;
        Assert.AreEqual((Path.GetFullPath(contoso.ProjectPath), "notes.html", "notes.html"), (page.Folder, page.Document, page.Title));
        // It is called by its path in the project: two pages of the same name in different folders are told apart.
        var nested = Path.Combine(Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, "mockups", "home")).FullName, "index.html");
        File.WriteAllText(nested, "<h1>Home</h1>");
        var deeper = node.Single(await node.OkAsync(["artifact", "open", nested], caller: session), "alta.artifact.opened");
        Assert.AreEqual("mockups/home/index.html", node.Previews.Find(deeper.GetProperty("preview").GetString())!.Title);

        // A preview belongs to a session: a command no session calls shows nothing on such a machine.
        await node.FailsAsync(AltaExitCodes.ServiceUnavailable, "view.unavailable", "artifact", "open", "report");
        // A copy that came from outside the projects is not given to a browser of another computer either.
        var outside = Path.Combine(node.Root, "downloads", "report");
        Directory.CreateDirectory(outside);
        foreach (var name in new[] { "artifact.json", "index.html" }) File.Copy(Path.Combine(folder, name), Path.Combine(outside, name));
        var refused = await node.RunAsync(["artifact", "open", outside], caller: session);
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "artifact.fromOutside"), (refused.ExitCode, node.Single(refused, "alta.error").GetProperty("code").GetString()));
        Assert.AreEqual(3, node.Previews.Of("session-1").Count);

        // With a window, the artifact is shown in its tab, and kept as a preview too; a copy from outside is shown, not kept.
        using var desktop = await Fixture.CreateAsync(artifacts: true, previews: true);
        var fabrikam = await desktop.AddProjectAsync("fabrikam");
        var made = desktop.Single(await desktop.OkAsync(["artifact", "create", "report", "--type", "page", "--project", fabrikam.Slug, "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        var agent = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = fabrikam.Id };
        var shown = desktop.Single(await desktop.OkAsync(["artifact", "open", "report"], caller: agent), "alta.artifact.opened");
        Assert.AreEqual(("window", desktop.Previews!.Of("session-2").Single().Id), (shown.GetProperty("shownIn").GetString(), shown.GetProperty("preview").GetString()));
        var copy = Path.Combine(desktop.Root, "downloads", "report");
        Directory.CreateDirectory(copy);
        foreach (var name in new[] { "artifact.json", "index.html" }) File.Copy(Path.Combine(made, name), Path.Combine(copy, name));
        var window = desktop.Single(await desktop.OkAsync(["artifact", "open", copy], caller: agent), "alta.artifact.opened");
        Assert.IsFalse(window.TryGetProperty("preview", out _));
        Assert.AreEqual(1, desktop.Previews.Of("session-2").Count);
    }

    [TestMethod]
    public async Task Artifact_ASandboxedSession_ShowsWhatIsInItsOwnCheckout_AsAPreviewOnly()
    {
        // A desktop, with a window and a browser: a sandboxed session drives neither.
        using var fixture = await Fixture.CreateAsync(artifacts: true, browser: true, previews: true, sandboxed: true);
        await using var server = fixture.Browser!;
        var contoso = await fixture.AddProjectAsync("contoso");
        var fabrikam = await fixture.AddProjectAsync("fabrikam");
        var own = fixture.Single(await fixture.OkAsync(["artifact", "create", "report", "--type", "page", "--project", contoso.Slug, "--title", "Q4 report", "--stdin"], stdin: PageInput),
            "alta.artifact.created").GetProperty("path").GetString()!;
        var elsewhere = fixture.Single(await fixture.OkAsync(["artifact", "create", "plan", "--type", "page", "--project", fabrikam.Slug, "--stdin"], stdin: PageInput),
            "alta.artifact.created").GetProperty("path").GetString()!;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };

        foreach (var arguments in new[] { new[] { "artifact", "open", own }, ["artifact", "open", own, "--browser"] })
        {
            var opened = fixture.Single(await fixture.OkAsync(arguments, caller: session), "alta.artifact.opened");
            Assert.AreEqual(("preview", fixture.Previews!.Of("session-1").Single().Id), (opened.GetProperty("shownIn").GetString(), opened.GetProperty("preview").GetString()));
            Assert.IsFalse(opened.TryGetProperty("url", out _));
        }

        var plain = Path.Combine(Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, "notes")).FullName, "notes.html");
        File.WriteAllText(plain, "<h1>Notes</h1>");
        Assert.AreEqual("preview", fixture.Single(await fixture.OkAsync(["artifact", "open", plain], caller: session), "alta.artifact.opened").GetProperty("shownIn").GetString());
        Assert.AreEqual((0, 0, 2), (fixture.ArtifactView.Shown.Count, fixture.Launched.Count, fixture.Previews!.Of("session-1").Count));

        // A preview serves the entry's whole folder. A denied child keeps a standalone page out of previews.
        var restricted = Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, "restricted")).FullName;
        var restrictedPage = Path.Combine(restricted, "page.html");
        File.WriteAllText(restrictedPage, "<h1>Restricted</h1>");
        await fixture.FailsWithAsync(AltaExitCodes.NotFound, "artifact.notFound", ["artifact", "open", restrictedPage], caller: session);

        // What is in another folder is to it what a reference that names nothing is: nothing says it is there, and nothing is kept.
        var outside = Path.Combine(fabrikam.ProjectPath, "notes.html");
        File.WriteAllText(outside, "<h1>Elsewhere</h1>");
        foreach (var reference in new[] { elsewhere, outside, Path.Combine(fabrikam.ProjectPath, "none.html") })
        {
            var refused = await fixture.RunAsync(["artifact", "open", reference], session);
            Assert.AreEqual((AltaExitCodes.NotFound, "artifact.notFound"), (refused.ExitCode, fixture.Single(refused, "alta.error").GetProperty("code").GetString()), reference);
        }

        Assert.AreEqual(2, fixture.Previews.Of("session-1").Count);
        // The user, who is not sandboxed, is shown the same artifacts in the window.
        Assert.AreEqual("window", fixture.Single(await fixture.OkAsync("artifact", "open", elsewhere), "alta.artifact.opened").GetProperty("shownIn").GetString());

        // On a host that keeps no preview, a sandboxed session has nothing to show with.
        using var windowOnly = await Fixture.CreateAsync(artifacts: true, sandboxed: true);
        var project = await windowOnly.AddProjectAsync("contoso");
        var made = windowOnly.Single(await windowOnly.OkAsync(["artifact", "create", "report", "--type", "page", "--project", project.Slug, "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        var denied = await windowOnly.RunAsync(["artifact", "open", made], new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = project.Id });
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "sandbox.refused"), (denied.ExitCode, windowOnly.Single(denied, "alta.error").GetProperty("code").GetString()));
        Assert.AreEqual(0, windowOnly.ArtifactView.Shown.Count);
    }

    [TestMethod]
    public async Task Artifact_ACommandShowsAnArtifactInTheBrowser_WhereThereIsNoWindowOrWhenAsked()
    {
        // With a window: the tab, unless the browser is asked for.
        using var fixture = await Fixture.CreateAsync(artifacts: true, browser: true);
        await using var server = fixture.Browser!;
        var contoso = await fixture.AddProjectAsync("contoso");
        var folder = fixture.Single(await fixture.OkAsync(["artifact", "create", "report", "--type", "page", "--project", contoso.Slug, "--stdin"], stdin: PageInput), "alta.artifact.created")
            .GetProperty("path").GetString()!;
        Assert.AreEqual("window", fixture.Single(await fixture.OkAsync("artifact", "open", "report"), "alta.artifact.opened").GetProperty("shownIn").GetString());
        Assert.AreEqual(0, fixture.Launched.Count);

        var opened = fixture.Single(await fixture.OkAsync("artifact", "open", "report", "--browser"), "alta.artifact.opened");
        Assert.AreEqual(("browser", true, 1), (opened.GetProperty("shownIn").GetString(), opened.GetProperty("launched").GetBoolean(), fixture.ArtifactView.Shown.Count));
        var address = new Uri(opened.GetProperty("url").GetString()!);
        Assert.AreEqual(address, fixture.Launched.Single());
        Assert.AreEqual("127.0.0.1", address.Host);
        // What the browser gets at that address is the page of the artifact, in a frame.
        using var client = new HttpClient();
        StringAssert.Contains(await client.GetStringAsync(address), "<iframe src=\"page/index.html\"");
        StringAssert.Contains(await client.GetStringAsync(new Uri(address, "page/index.html")), "<h1>Q4</h1>");
        // A copy that came from outside the projects stays in the window: the browser of the user is not known to keep its page apart.
        var outside = Path.Combine(fixture.Root, "downloads", "report");
        Directory.CreateDirectory(outside);
        foreach (var file in new[] { "artifact.json", "index.html" }) File.Copy(Path.Combine(folder, file), Path.Combine(outside, file));
        var refused = await fixture.RunAsync("artifact", "open", outside, "--browser");
        Assert.AreEqual((AltaExitCodes.PolicyDenied, "artifact.fromOutside"), (refused.ExitCode, fixture.Single(refused, "alta.error").GetProperty("code").GetString()));
        Assert.AreEqual(1, fixture.Launched.Count, "No browser was started for it.");
        Assert.AreEqual("window", fixture.Single(await fixture.OkAsync("artifact", "open", outside), "alta.artifact.opened").GetProperty("shownIn").GetString());

        // Without a window: the browser, with no flag to ask for it.
        using var headless = await Fixture.CreateAsync(artifacts: true, window: false, browser: true);
        await using var other = headless.Browser!;
        var fabrikam = await headless.AddProjectAsync("fabrikam");
        await headless.OkAsync(["artifact", "create", "deck", "--type", "page", "--project", fabrikam.Slug, "--stdin"], stdin: PageInput);
        Assert.AreEqual("browser", headless.Single(await headless.OkAsync("artifact", "open", "deck"), "alta.artifact.opened").GetProperty("shownIn").GetString());
        Assert.AreEqual(1, headless.Launched.Count);
        Assert.IsFalse((await headless.RunAsync("artifact", "open", "--help")).Stdout.Contains("--browser", StringComparison.Ordinal));
        // An artifact whose manifest cannot be read has no page to serve.
        await File.WriteAllTextAsync(Path.Combine(fabrikam.ProjectPath, "artifacts", "deck", "artifact.json"), "{ not a manifest");
        await headless.FailsAsync(AltaExitCodes.Failure, "artifact.invalid", "artifact", "open", "deck");
        _ = folder;
    }

    [TestMethod]
    public async Task Artifact_TheUserAsksAModelWhatAnArtifactDoes_AndNoSessionDoes()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var created = fixture.Single(await fixture.OkAsync(["artifact", "create", "report", "--type", "page", "--project", contoso.Slug, "--stdin"], stdin: PageInput), "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };

        // The user names who receives the files: without a model, nothing is sent. And no session asks for an analysis.
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.modelRequired", "artifact", "analyze", "report");
        await fixture.FailsAsync(AltaExitCodes.Usage, "artifact.invalidModel", "artifact", "analyze", "report", "--model", "acme");
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.userOnly", ["artifact", "analyze", "report", "--model", "acme:reader"], caller: session);
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "analyze", "none", "--model", "acme:reader");
        Assert.AreEqual(0, fixture.Analyst.Asked.Count);

        // An answer that is not an analysis keeps nothing.
        fixture.Analyst.Answer = "The artifact is safe.";
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.analysisUnreadable", "artifact", "analyze", "report", "--model", "acme:reader@high");
        Assert.IsFalse(fixture.Single(await fixture.OkAsync("artifact", "show", "report"), "alta.artifact.detail").TryGetProperty("analysis", out _));

        // The model reads the files of the artifact, and what it says is given and kept.
        fixture.Analyst.Answer = """{ "confidence": 71, "riskLevel": "medium", "summary": "A page.", "findings": [{ "file": "index.html", "line": 1, "concern": "Loads nothing from outside." }] }""";
        var analysis = fixture.Single(await fixture.OkAsync("artifact", "analyze", "report", "--model", "acme:reader@high"), "alta.artifact.analysis");
        Assert.AreEqual((71, "medium", "acme", "reader", "report"),
            (analysis.GetProperty("confidence").GetInt32(), analysis.GetProperty("riskLevel").GetString(), analysis.GetProperty("provider").GetString(), analysis.GetProperty("model").GetString(), analysis.GetProperty("key").GetString()));
        Assert.AreEqual(("index.html", 1), (analysis.GetProperty("findings")[0].GetProperty("file").GetString(), analysis.GetProperty("findings")[0].GetProperty("line").GetInt32()));
        var asked = fixture.Analyst.Asked[^1];
        Assert.AreEqual((new CodeAlta.Artifacts.ArtifactAnalysisModel("acme", "reader", "High"), folder), (asked.Model, asked.Folder));
        StringAssert.Contains(asked.Prompt, "<h1>Q4</h1>");

        // It is shown with the artifact, to a session too, as long as the content is the one that was read; it is no state of trust.
        var shown = fixture.Single(await fixture.OkAsync(["artifact", "show", "report"], caller: session), "alta.artifact.detail");
        Assert.AreEqual(("medium", "notNeeded"), (shown.GetProperty("analysis").GetProperty("riskLevel").GetString(), shown.GetProperty("trust").GetString()));
        await File.AppendAllTextAsync(Path.Combine(folder, "index.html"), "<p>More.</p>");
        Assert.IsFalse(fixture.Single(await fixture.OkAsync("artifact", "show", "report"), "alta.artifact.detail").TryGetProperty("analysis", out _));

        // What the provider refuses is told as it is.
        fixture.Analyst.Failure = new NotSupportedException("The provider 'acme' runs an agent of its own and answers no request without a session.");
        await fixture.FailsAsync(AltaExitCodes.Unsupported, "artifact.analysisUnsupported", "artifact", "analyze", "report", "--model", "acme:reader");
        fixture.Analyst.Failure = new KeyNotFoundException("The provider 'acme' is not configured.");
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.providerNotFound", "artifact", "analyze", "report", "--model", "acme:reader");
        fixture.Analyst.Failure = new TimeoutException("The provider did not answer.");
        await fixture.FailsAsync(AltaExitCodes.Failure, "artifact.analysisFailed", "artifact", "analyze", "report", "--model", "acme:reader");
    }

    [TestMethod]
    public async Task Artifact_CodeThatIsNotTheProjects_IsNeverMadeTheProjects_AndASessionInstallsOnlyWhereItWrites()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, "apps", "web"));
        await fixture.OkAsync("project", "manifest", "add", "apps/web", "--project", contoso.Slug, "--write", "folder");
        var ofContoso = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        var ofWeb = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = ProjectCatalog.DeriveSubProjectId(contoso.Id, "web") };

        // A map may declare an artifact in a folder of settings: it is listed, and it is not the project's.
        // (No command creates one there: the map is written by hand, as a repository that comes from elsewhere has it.)
        await fixture.FailsWithAsync(AltaExitCodes.Usage, "artifact.invalidPath", ["artifact", "create", "hidden", "--type", "page", "--project", contoso.Slug, "--path", ".tools/hidden"]);
        var visible = fixture.Single(await fixture.OkAsync(["artifact", "create", "hidden", "--type", "page", "--project", contoso.Slug, "--path", "tools/hidden", "--stdin"], stdin: PageInput),
            "alta.artifact.created").GetProperty("path").GetString()!;
        var hidden = Path.Combine(contoso.ProjectPath, ".tools", "hidden");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        Directory.Move(visible, hidden);
        var map = ProjectManifest.PathOf(contoso.ProjectPath);
        await File.WriteAllTextAsync(map, (await File.ReadAllTextAsync(map)).Replace("tools/hidden", ".tools/hidden", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(hidden, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(hidden, "plugin", "plugin.cs"), "// code");
        Assert.AreEqual("untrusted", fixture.Single(await fixture.OkAsync("artifact", "show", "hidden"), "alta.artifact.detail").GetProperty("trust").GetString());
        // Copied into a folder of the project, it would be: the copy is refused for its code, for the user as for a session.
        await fixture.FailsAsync(AltaExitCodes.PolicyDenied, "artifact.trustRequired", "artifact", "remix", "hidden", "--name", "promoted", "--project", contoso.Slug);
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.trustRequired", ["artifact", "remix", "hidden", "--name", "promoted"], caller: ofContoso);
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "promoted")));

        // A zip that is refused leaves nothing in the project, and one that is no artifact neither.
        var zip = Path.Combine(fixture.Root, "out", "page.alta-artifact.zip");
        var page = fixture.Single(await fixture.OkAsync(["artifact", "create", "page", "--type", "page", "--project", contoso.Slug, "--stdin"], stdin: PageInput), "alta.artifact.created");
        await fixture.OkAsync("artifact", "pack", "page", "--out", zip);
        var notOne = Path.Combine(fixture.Root, "out", "notes.alta-artifact.zip");
        await File.WriteAllTextAsync(notOne, "not a zip");
        await fixture.FailsWithAsync(AltaExitCodes.Failure, "artifact.invalid", ["artifact", "unpack", notOne], caller: ofContoso);
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, ".alta", "artifacts")), "Nothing is left of an installation that is refused.");

        // A session that writes in the folder of its sub-project only installs nothing for the repository.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "unpack", zip], caller: ofWeb);
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, ".alta", "artifacts")));
        // And no session installs through a link.
        var elsewhere = Directory.CreateDirectory(Path.Combine(fixture.Root, "elsewhere")).FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(contoso.ProjectPath, ".alta", "artifacts"), elsewhere);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.linkedFolder", ["artifact", "unpack", zip], caller: ofContoso);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(elsewhere).Length);
        Directory.Delete(Path.Combine(contoso.ProjectPath, ".alta", "artifacts"));
        var unpacked = fixture.Single(await fixture.OkAsync(["artifact", "unpack", zip], caller: ofContoso), "alta.artifact.unpacked");
        Assert.AreEqual(Path.Combine(contoso.ProjectPath, ".alta", "artifacts", "page"), unpacked.GetProperty("path").GetString());
        Assert.IsTrue(File.Exists(Path.Combine(contoso.ProjectPath, ".alta", "artifacts", ".gitignore")));
        _ = page;
    }

    [TestMethod]
    public async Task Artifact_ASessionInAWorktree_WorksOnTheArtifactsOfItsCheckout()
    {
        using var fixture = await Fixture.CreateAsync(sessions: true, artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        // The main checkout of a repository and a worktree of it elsewhere, as git lays them out.
        var linked = Directory.CreateDirectory(Path.Combine(contoso.ProjectPath, ".git", "worktrees", "feature")).FullName;
        await File.WriteAllTextAsync(Path.Combine(linked, "commondir"), "../..");
        var tree = Directory.CreateDirectory(Path.Combine(fixture.Root, "worktrees", "feature")).FullName;
        await File.WriteAllTextAsync(Path.Combine(tree, ".git"), $"gitdir: {linked}");
        // The session works in the worktree: its session says so, whatever folder a command names. Another session of
        // the project works in the folder of the project, also when it runs a command from the worktree.
        var inTree = SessionOf(contoso, "session-1");
        inTree.WorktreeDirectory = tree;
        fixture.KnownSessions.AddRange([inTree, SessionOf(contoso, "session-2")]);
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-1", SourceProjectId = contoso.Id };
        var inProject = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session-2", SourceProjectId = contoso.Id };

        var main = fixture.Single(await fixture.OkAsync(["artifact", "create", "shared", "--type", "page"], caller: inProject, cwd: tree), "alta.artifact.created");
        Assert.AreEqual(Path.Combine(contoso.ProjectPath, "artifacts", "shared"), main.GetProperty("path").GetString());
        // The worktree has the files of its branch: here the artifact and the map, as a checkout of them would give.
        var sharedInTree = Path.Combine(tree, "artifacts", "shared");
        CopyTree(main.GetProperty("path").GetString()!, sharedInTree);
        Directory.CreateDirectory(Path.Combine(tree, ".alta"));
        File.Copy(ProjectManifest.PathOf(contoso.ProjectPath), ProjectManifest.PathOf(tree));

        // What the session creates is in its worktree, declared in the map of the worktree.
        var draft = fixture.Single(await fixture.OkAsync(["artifact", "create", "draft", "--type", "page"], caller: session, cwd: contoso.ProjectPath), "alta.artifact.created");
        Assert.AreEqual(Path.Combine(tree, "artifacts", "draft"), draft.GetProperty("path").GetString());
        Assert.AreEqual(ProjectManifest.PathOf(tree), draft.GetProperty("manifestPath").GetString());
        StringAssert.Contains(await File.ReadAllTextAsync(ProjectManifest.PathOf(tree)), "[artifacts.draft]");
        Assert.IsFalse((await File.ReadAllTextAsync(ProjectManifest.PathOf(contoso.ProjectPath))).Contains("draft", StringComparison.Ordinal));
        Assert.IsFalse(Directory.Exists(Path.Combine(contoso.ProjectPath, "artifacts", "draft")));

        // It names by their key the artifacts of its checkout: the one of its branch only, and its copy of the other.
        var items = Records(await fixture.OkAsync(["artifact", "list"], caller: session, cwd: tree)).Where(static line => Type(line) == "alta.artifact.item").ToArray();
        CollectionAssert.AreEquivalent(new[] { sharedInTree, Path.Combine(tree, "artifacts", "draft") }, items.Select(static item => item.GetProperty("path").GetString()).ToArray());
        await fixture.OkAsync(["artifact", "update", "shared", "--title", "Changed on the branch"], caller: session, cwd: tree);
        Assert.AreEqual("Changed on the branch", fixture.Single(await fixture.OkAsync(["artifact", "show", "shared"], caller: session, cwd: tree), "alta.artifact.detail").GetProperty("title").GetString());
        Assert.AreEqual("shared", fixture.Single(await fixture.OkAsync("artifact", "show", "shared"), "alta.artifact.detail").GetProperty("title").GetString(), "The main checkout keeps its own.");
        Assert.AreEqual("draft", fixture.Single(await fixture.OkAsync(["artifact", "show", "draft"], caller: session, cwd: tree), "alta.artifact.detail").GetProperty("key").GetString());
        await fixture.FailsAsync(AltaExitCodes.NotFound, "artifact.notFound", "artifact", "show", "draft");
        // It changes nothing of the folder of the project, which is another checkout; and a search, which reads the
        // folders of the projects, is not answered for its checkout.
        await fixture.FailsWithAsync(AltaExitCodes.PolicyDenied, "artifact.outsideProject", ["artifact", "update", main.GetProperty("path").GetString()!, "--title", "Mine"], caller: session);
        await fixture.FailsWithAsync(AltaExitCodes.Unsupported, "artifact.searchUnavailable", ["artifact", "list", "--query", "shared"], caller: session);

        // A branch that gives the key of an artifact to another one: the key names what the map of the checkout says.
        var mapOfTree = await File.ReadAllTextAsync(ProjectManifest.PathOf(tree));
        await File.WriteAllTextAsync(ProjectManifest.PathOf(tree), mapOfTree.Replace("[artifacts.shared]", "[artifacts.renamed]", StringComparison.Ordinal).Replace("[artifacts.draft]", "[artifacts.shared]", StringComparison.Ordinal));
        Assert.AreEqual(Path.Combine(tree, "artifacts", "draft"), fixture.Single(await fixture.OkAsync(["artifact", "show", "shared"], caller: session), "alta.artifact.detail").GetProperty("path").GetString());
        Assert.AreEqual(sharedInTree, fixture.Single(await fixture.OkAsync(["artifact", "show", "renamed"], caller: session), "alta.artifact.detail").GetProperty("path").GetString());
        await File.WriteAllTextAsync(ProjectManifest.PathOf(tree), mapOfTree);

        // It removes its own, from the map of its worktree.
        await fixture.OkAsync(["artifact", "delete", "draft", "--delete-files"], caller: session, cwd: tree);
        Assert.IsFalse((await File.ReadAllTextAsync(ProjectManifest.PathOf(tree))).Contains("draft", StringComparison.Ordinal));
        StringAssert.Contains(await File.ReadAllTextAsync(ProjectManifest.PathOf(tree)), "[artifacts.shared]");

        // A folder of its checkout no map declares is the project's, and its code runs as the project's does; one that
        // is a link leads where the path does not say, and what is there is not the project's.
        var coded = Path.Combine(tree, "tools", "coded");
        CopyTree(sharedInTree, coded);
        Directory.CreateDirectory(Path.Combine(coded, "plugin"));
        await File.WriteAllTextAsync(Path.Combine(coded, "plugin", "plugin.cs"), "// code");
        Assert.AreEqual("project", fixture.Single(await fixture.OkAsync(["artifact", "show", coded], caller: session, cwd: tree), "alta.artifact.detail").GetProperty("trust").GetString());
        var outside = Path.Combine(fixture.Root, "outside", "coded");
        CopyTree(coded, outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(tree, "linked"), outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        Assert.AreEqual("untrusted", fixture.Single(await fixture.OkAsync(["artifact", "show", Path.Combine(tree, "linked")], caller: session, cwd: tree), "alta.artifact.detail").GetProperty("trust").GetString());
    }

    [TestMethod]
    public async Task ArtifactOpAndCheck_SurfaceStaticWarningsWithHints()
    {
        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        await fixture.OkAsync("artifact", "create", "status-page", "--type", "page", "--project", contoso.Slug, "--title", "Status Page");

        // Writing HTML with an external CDN stylesheet and a missing local script surfaces warnings right in `alta artifact op`.
        var op = fixture.Single(
            await fixture.OkAsync(
                ["artifact", "op", "status-page", "write-file", "--stdin"],
                stdin: """{"path":"index.html","content":"<!doctype html><html><head><link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css2?family=Inter\"></head><body><script src=\"app.js\"></script></body></html>"}"""),
            "alta.artifact.operation");

        Assert.IsTrue(op.TryGetProperty("warnings", out var opWarnings), "Mutating op should emit post-op static warnings.");
        var opCodes = opWarnings.EnumerateArray().Select(static w => w.GetProperty("code").GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.IsTrue(opCodes.Contains("web.externalResource"), "Expected web.externalResource warning from op.");
        Assert.IsTrue(opCodes.Contains("web.missingAsset"), "Expected web.missingAsset warning from op.");
        Assert.IsTrue(opWarnings.EnumerateArray().All(static w => w.GetProperty("severity").GetString() == "warning" && !string.IsNullOrWhiteSpace(w.GetProperty("hint").GetString())));

        // `alta artifact check` keeps valid=true (warnings are non-blocking) and returns the same warnings with hints.
        var check = fixture.Single(await fixture.OkAsync("artifact", "check", "status-page"), "alta.artifact.check");
        Assert.IsTrue(check.GetProperty("valid").GetBoolean());
        Assert.AreEqual(0, check.GetProperty("errors").GetArrayLength());
        Assert.AreEqual(2, check.GetProperty("warnings").GetArrayLength());

        // Fixing the HTML clears warnings on the next mutating op.
        var cleanOp = fixture.Single(
            await fixture.OkAsync(
                ["artifact", "op", "status-page", "write-file", "--stdin"],
                stdin: """{"path":"index.html","content":"<!doctype html><html><body><h1>Offline</h1></body></html>"}"""),
            "alta.artifact.operation");
        Assert.IsFalse(cleanOp.TryGetProperty("warnings", out _), "Clean op should omit warnings.");
    }

    [TestMethod]
    public void ArtifactBannerRenderer_ResolvesBoardArtboardsAndManifestEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-banner-resolve-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var manifest = new CodeAlta.Artifacts.ArtifactManifest
            {
                SchemaVersion = 1,
                Id = Guid.NewGuid().ToString(),
                Type = "page",
                Entry = "index.html",
                Card = new CodeAlta.Artifacts.ArtifactCard { Title = "Test" },
            };
            File.WriteAllText(Path.Combine(root, "artifact.json"),
                """{"schemaVersion":1,"id":"0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e","type":"page","entry":"index.html","card":{"title":"Test"}}""");
            File.WriteAllText(Path.Combine(root, "index.html"), "<!doctype html><html><body><h1>Hello</h1></body></html>");

            // Plain page falls back to manifest.Entry with default 1280x720 viewport.
            var pageTarget = ArtifactBannerRenderer.ResolveTarget(root, manifest);
            Assert.AreEqual("index.html", pageTarget.TargetPath);
            Assert.AreEqual(1280, pageTarget.ViewportWidth);
            Assert.AreEqual(720, pageTarget.ViewportHeight);

            // Board manifest (Slides / Design System) prefers artboards[0] and its dimensions.
            Directory.CreateDirectory(Path.Combine(root, "generated", "slides"));
            File.WriteAllText(Path.Combine(root, "generated", "slides", "intro.html"), "<!doctype html><html><body><h1>Slide 1</h1></body></html>");
            File.WriteAllText(Path.Combine(root, "generated", "slides", "agenda.html"), "<!doctype html><html><body><h1>Slide 2</h1></body></html>");
            File.WriteAllText(Path.Combine(root, "generated", "board.json"),
                """{"kind":"slides","artboards":[{"id":"intro","file":"generated/slides/intro.html","width":1920,"height":1080},{"id":"agenda","file":"generated/slides/agenda.html","width":1920,"height":1080}]}""");

            var slideTarget = ArtifactBannerRenderer.ResolveTarget(root, manifest);
            Assert.AreEqual("generated/slides/intro.html", slideTarget.TargetPath);
            Assert.AreEqual(1920, slideTarget.ViewportWidth);
            Assert.AreEqual(1080, slideTarget.ViewportHeight);

            // Explicit --target selects a specific artboard by id.
            var explicitSlide = ArtifactBannerRenderer.ResolveTarget(root, manifest, requestedTarget: "agenda");
            Assert.AreEqual("generated/slides/agenda.html", explicitSlide.TargetPath);

            // Explicit path traversal is rejected.
            Assert.ThrowsExactly<ArgumentException>(() => ArtifactBannerRenderer.ResolveTarget(root, manifest, requestedTarget: "../secret.html"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ArtifactBannerCommand_RendersActualArtifactViewToCardBannerJpg()
    {
        if (!ArtifactBannerRenderer.IsBrowserAvailable)
        {
            Assert.Inconclusive("No Chromium browser installed on this machine.");
        }

        using var fixture = await Fixture.CreateAsync(artifacts: true);
        var contoso = await fixture.AddProjectAsync("contoso");
        var created = fixture.Single(
            await fixture.OkAsync("artifact", "create", "hero-page", "--type", "page", "--project", contoso.Slug, "--title", "Hero Page"),
            "alta.artifact.created");
        var folder = created.GetProperty("path").GetString()!;

        await fixture.OkAsync(
            ["artifact", "op", "hero-page", "write-file", "--stdin"],
            stdin: """{"path":"index.html","content":"<!doctype html><html><body style=\"margin:0;background:#0b5fff;color:#ffffff;font-family:sans-serif;display:grid;place-items:center;height:100vh;\"><h1>Rendered Banner</h1></body></html>"}""");

        var banner = fixture.Single(await fixture.OkAsync("artifact", "banner", "hero-page"), "alta.artifact.banner");
        Assert.AreEqual("card/banner.jpg", banner.GetProperty("banner").GetString());
        Assert.AreEqual("index.html", banner.GetProperty("target").GetString());
        Assert.AreEqual(960, banner.GetProperty("width").GetInt32());
        Assert.AreEqual(540, banner.GetProperty("height").GetInt32());
        Assert.IsTrue(banner.GetProperty("bytes").GetInt32() > 100);

        var bannerFile = Path.Combine(folder, "card", "banner.jpg");
        Assert.IsTrue(File.Exists(bannerFile));
        var jpeg = await File.ReadAllBytesAsync(bannerFile);
        Assert.IsTrue(jpeg.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }), "Expected JPEG signature.");

        // Manifest card.banner is updated to card/banner.jpg and passes `alta artifact check`.
        var shown = fixture.Single(await fixture.OkAsync("artifact", "show", "hero-page"), "alta.artifact.detail");
        Assert.AreEqual("card/banner.jpg", shown.GetProperty("banner").GetString());
        var check = fixture.Single(await fixture.OkAsync("artifact", "check", "hero-page"), "alta.artifact.check");
        Assert.IsTrue(check.GetProperty("valid").GetBoolean());
    }
}
