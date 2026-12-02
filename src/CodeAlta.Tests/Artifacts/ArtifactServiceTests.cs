using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactServiceTests
{
    private string _root = null!;
    private readonly List<ArtifactTypeRegistration> _types = [];
    private ArtifactService _service = null!;
    private readonly FakeTime _time = new();
    private readonly DeckType _deck = new();

    [TestInitialize]
    public void CreateRoot()
    {
        Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-artifact-service-" + Guid.NewGuid().ToString("N")));
        _types.Add(new(_deck.Contribution(), "fixture"));
        _service = new ArtifactService(new ArtifactServiceOptions { Types = () => _types, Time = _time, ApplicationVersion = "5.0.0-test" });
    }

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ATypeThatIsNotBuiltIn_CreatesAnArtifactWithFilesOfItsOwn()
    {
        var folder = Path.Combine(_root, "deck");

        var artifact = await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "fixture.deck", Title = "Board deck", Labels = ["q4"], Model = "test-model", Input = Json("""{ "slides": 2 }""") }, CancellationToken.None);

        Assert.AreEqual(ArtifactManifestState.Current, artifact.Manifest.State);
        var manifest = artifact.Manifest.Manifest!;
        Assert.IsTrue(Guid.TryParseExact(manifest.Id, "D", out _));
        Assert.AreEqual(("fixture.deck", 2, "index.html", "Board deck"), (manifest.Type, manifest.TypeVersion, manifest.Entry, manifest.Card!.Title));
        Assert.AreEqual("presentation", manifest.Card.Icon, "A new artifact has the icon of its type.");
        Assert.AreEqual(("test-model", "5.0.0-test"), (manifest.Provenance!.Model, manifest.Provenance.AppVersion));
        CollectionAssert.AreEqual(new[] { "q4" }, manifest.Labels!.ToArray());
        // Files at the root of the artifact and in a folder of the type: none of them a folder the core knows.
        foreach (var path in new[] { "artifact.json", "index.html", "deck.json", "slides/01.json", "slides/02.json" }) Assert.IsTrue(File.Exists(Path.Combine(folder, path)), path);
        Assert.AreEqual("fixture.deck", artifact.Type!.Contribution.Id);
        Assert.AreEqual(ArtifactArchive.ContentHash(folder, includeReview: true), artifact.Revision);
        Assert.IsTrue((await _service.CheckAsync(folder, null, CancellationToken.None)).IsValid);
        Assert.Contains("2 slides", (await _service.DescribeAsync(folder, null, CancellationToken.None))!);
    }

    [TestMethod]
    public async Task AnArtifactThatCannotBeCreated_LeavesNothing()
    {
        var folder = Path.Combine(_root, "deck");
        async Task CreateAsync(string type = "fixture.deck", string title = "Deck", string input = "{}", string? project = null)
            => await _service.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = type, Title = title, Input = Json(input), ProjectPath = project }, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => CreateAsync(type: "fixture.unknown"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => CreateAsync(title: "Two\nlines"));
        await Assert.ThrowsExactlyAsync<ArtifactOperationException>(() => CreateAsync(input: """{ "slides": 0 }"""));
        // The type writes a file an artifact never carries, or names a page that is not there: what it wrote is no artifact.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => CreateAsync(input: """{ "plant": "AGENTS.md" }"""));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => CreateAsync(input: """{ "entry": "missing.html" }"""));
        Assert.IsEmpty(Directory.GetFileSystemEntries(_root), "Nothing is left of an artifact that was not created.");

        // A folder that exists and is empty is taken, and stays when the creation fails; one that holds something is refused.
        Directory.CreateDirectory(folder);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => CreateAsync(input: """{ "plant": "AGENTS.md" }"""));
        Assert.IsTrue(Directory.Exists(folder));
        Assert.IsEmpty(Directory.GetFileSystemEntries(folder));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        await Assert.ThrowsExactlyAsync<IOException>(() => CreateAsync());
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(folder, "notes.txt")));
    }

    [TestMethod]
    public async Task ATypeOfAProject_IsUsedByTheArtifactsOfThatProjectOnly_AndNeverInPlaceOfAnother()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        _types.Add(new(_deck.Contribution("local.board"), "local", project));
        // A plugin of the project brings an id a plugin of the user already brings: the user's stays the one used.
        _types.Insert(0, new(_deck.Contribution() with { DisplayName = "From the project" }, "local", project));

        CollectionAssert.AreEqual(new[] { "fixture.deck" }, _service.GetTypes(null).Select(static type => type.Contribution.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "fixture.deck" }, _service.GetTypes(other).Select(static type => type.Contribution.Id).ToArray());
        var inProject = _service.GetTypes(Path.Combine(project, "docs"));
        CollectionAssert.AreEqual(new[] { "fixture.deck", "local.board" }, inProject.Select(static type => type.Contribution.Id).ToArray());
        Assert.AreEqual("fixture", inProject[0].PluginId);

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.CreateAsync(new ArtifactCreateRequest { Folder = Path.Combine(other, "board"), Type = "local.board", Title = "Board", ProjectPath = other }, CancellationToken.None));
        var created = await _service.CreateAsync(new ArtifactCreateRequest { Folder = Path.Combine(project, "board"), Type = "local.board", Title = "Board", ProjectPath = project }, CancellationToken.None);
        Assert.IsNull(_service.Open(created.Folder, other).Type, "Elsewhere, the artifact is shown without its type.");
    }

    [TestMethod]
    public async Task AChangeOfAReview_PutsTheFilesItAttachesBesideTheComments_OrChangesNothing()
    {
        var artifact = await CreateDeckAsync();
        var anchor = new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Document };
        ReadOnlyMemory<byte> picture = new byte[] { 1, 2, 3 };
        (ArtifactReviewComments, IReadOnlyDictionary<string, ReadOnlyMemory<byte>>?) Open(ArtifactReviewComments comments, DateTimeOffset now, string path, ReadOnlyMemory<byte> bytes)
            => (ArtifactReview.Open(comments, anchor, null, "user", ArtifactReviewAuthorKinds.User, "A comment.", now), new Dictionary<string, ReadOnlyMemory<byte>> { [path] = bytes });

        var changed = await _service.ChangeReviewWithFilesAsync(artifact.Folder, (comments, now) => Open(comments, now, "pictures/one.png", picture), CancellationToken.None);
        Assert.AreEqual(1, changed.Threads.Count);
        CollectionAssert.AreEqual(picture.ToArray(), File.ReadAllBytes(Path.Combine(artifact.Folder, "review", "pictures", "one.png")));

        // A name the review has, a path that leaves the review, a file an artifact does not carry, the comments
        // themselves, nothing and too much: nothing is written, the comments included.
        foreach (var (path, bytes) in new (string, ReadOnlyMemory<byte>)[]
        {
            ("pictures/one.png", picture), ("../outside.png", picture), ("pictures/.env", picture), ("run.sh", picture), ("comments.json", picture), ("pictures/empty.png", ReadOnlyMemory<byte>.Empty),
            ("pictures/large.png", new byte[ArtifactService.MaximumReviewAttachmentBytes + 1]),
        })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.ChangeReviewWithFilesAsync(artifact.Folder, (comments, now) => Open(comments, now, path, bytes), CancellationToken.None), path);
        }

        Assert.AreEqual(1, _service.ReadReview(artifact.Folder).Comments!.Threads.Count);
        CollectionAssert.AreEqual(new[] { "one.png" }, Directory.GetFiles(Path.Combine(artifact.Folder, "review", "pictures")).Select(Path.GetFileName).ToArray());
        Assert.IsFalse(File.Exists(Path.Combine(artifact.Folder, "outside.png")));
        // Two files of one change: when the second is refused, the first is taken away again.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.ChangeReviewWithFilesAsync(artifact.Folder, (comments, now) =>
            (ArtifactReview.Open(comments, anchor, null, "user", ArtifactReviewAuthorKinds.User, "Two.", now),
                new Dictionary<string, ReadOnlyMemory<byte>> { ["pictures/two.png"] = picture, ["pictures/one.png"] = picture }), CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "one.png" }, Directory.GetFiles(Path.Combine(artifact.Folder, "review", "pictures")).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task ARemix_CarriesTheReviewOfTheOtherWhenAsked_AndLeavesTheOtherAsItWas()
    {
        var artifact = await CreateDeckAsync();
        var anchor = new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Document };
        ReadOnlyMemory<byte> picture = new byte[] { 1, 2, 3 };
        var written = await _service.ChangeReviewWithFilesAsync(artifact.Folder, (comments, now) =>
            (ArtifactReview.Open(comments, anchor, artifact.Revision, "user", ArtifactReviewAuthorKinds.User, "A comment.", now),
                new Dictionary<string, ReadOnlyMemory<byte>> { ["pictures/one.png"] = picture }), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(artifact.Folder, "review", ArtifactReview.DecisionsFileName), "Blue stays.");
        var before = _service.Open(artifact.Folder, null).Revision;

        var plain = await _service.RemixAsync(artifact.Folder, Path.Combine(_root, "plain"), "Plain", projectPath: null, refuseWhatNeedsTrust: true, CancellationToken.None);
        Assert.IsFalse(Directory.Exists(Path.Combine(plain.Folder, "review")), "A copy starts without the review of the other.");

        var reviewed = await _service.RemixAsync(artifact.Folder, Path.Combine(_root, "reviewed"), "Reviewed", projectPath: null, refuseWhatNeedsTrust: true, withReview: true, CancellationToken.None);
        var thread = _service.ReadReview(reviewed.Folder).Comments!.Threads.Single();
        Assert.AreEqual((written.Threads[0].Id, artifact.Revision, ArtifactReviewStatuses.Open), (thread.Id, thread.Revision, thread.Status), "A thread is the one that was written, on the revision it was written on.");
        Assert.AreEqual("A comment.", thread.Comments.Single().Body);
        CollectionAssert.AreEqual(picture.ToArray(), File.ReadAllBytes(Path.Combine(reviewed.Folder, "review", "pictures", "one.png")));
        Assert.AreEqual("Blue stays.", await File.ReadAllTextAsync(Path.Combine(reviewed.Folder, "review", ArtifactReview.DecisionsFileName)));
        Assert.AreNotEqual(artifact.Manifest.Manifest!.Id, reviewed.Manifest.Manifest!.Id);

        // The copy is answered; the other is as it was.
        await _service.ChangeReviewWithFilesAsync(reviewed.Folder, (comments, now) => (ArtifactReview.Reply(comments, thread.Id!, "agent", ArtifactReviewAuthorKinds.Agent, "Done.", now), null), CancellationToken.None);
        Assert.AreEqual(1, _service.ReadReview(artifact.Folder).Comments!.Threads.Single().Comments.Count);
        Assert.AreEqual(before, _service.Open(artifact.Folder, null).Revision);
    }

    [TestMethod]
    public async Task WhatAPluginBrings_IsOfferedInTheSpacesThePluginIsAssignedTo_AndAnArtifactOfItsTypeIsStillRead()
    {
        // A plugin of the user that is assigned to the space `business` alone brings a type, a store and a format; a
        // plugin that is in every space brings the deck; and a plugin of a project brings a type of its own.
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        _types.Add(new(_deck.Contribution("acme.board"), "acme"));
        _types.Add(new(_deck.Contribution("local.note"), "local", project));
        var asked = new List<(string Plugin, string Space)>();
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = () => _types, Time = _time, ApplicationVersion = "5.0.0-test",
            Stores = static () => [new(new ArtifactStoreContribution { Id = "acme.drive", DisplayName = "Acme", Handler = new NoStore() }, "acme"), new(new ArtifactStoreContribution { Id = "open.drive", DisplayName = "Open", Handler = new NoStore() }, "fixture")],
            Exporters = static () =>
            [
                new(new ArtifactExporterContribution { Id = "acme.slides", DisplayName = "Acme slides", FileExtension = ".acme", MediaType = "application/x-acme", Handler = new NoExporter() }, "acme"),
                new(new ArtifactExporterContribution { Id = "open.text", DisplayName = "Text", FileExtension = ".txt", MediaType = "text/plain", Handler = new NoExporter() }, "fixture"),
            ],
            OfferedInSpace = (plugin, space) => { asked.Add((plugin, space)); return plugin == "fixture" || space == "business"; },
        });
        static string[] Ids(IEnumerable<ArtifactTypeRegistration> types) => [.. types.Select(static type => type.Contribution.Id)];

        // Asked from no space, everything is there; from a space, what the plugins assigned to it bring. A plugin of a
        // project follows its project: nobody is asked for it.
        CollectionAssert.AreEqual(new[] { "fixture.deck", "acme.board", "local.note" }, Ids(service.GetTypes(project)));
        Assert.IsEmpty(asked);
        var business = service.InSpace("business");
        var personal = service.InSpace("personal");
        CollectionAssert.AreEqual(new[] { "fixture.deck", "acme.board", "local.note" }, Ids(business.GetTypes(project)));
        CollectionAssert.AreEqual(new[] { "fixture.deck", "local.note" }, Ids(personal.GetTypes(project)));
        CollectionAssert.AreEqual(new[] { "fixture.deck" }, Ids(personal.GetTypes(null)));
        Assert.IsFalse(asked.Any(static question => question.Plugin == "local"));
        // The stores (the two of this computer are in every space) and the formats, by the same rule.
        CollectionAssert.AreEqual(new[] { "folder", "zip", "acme.drive", "open.drive" }, business.GetStores(null).Select(static store => store.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "folder", "zip", "open.drive" }, personal.GetStores(null).Select(static store => store.Id).ToArray());
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => Task.FromResult(personal.GetStore("acme.drive")));
        CollectionAssert.AreEqual(new[] { "acme.slides", "open.text" }, business.GetExporters(null).Select(static exporter => exporter.Contribution.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "open.text" }, personal.GetExporters(null).Select(static exporter => exporter.Contribution.Id).ToArray());
        // The space of a service is the one it was asked for: the same one again is the same service, and no space is every space.
        Assert.AreEqual(("personal", true, true, (string?)null), (personal.Space, ReferenceEquals(personal.InSpace("personal"), personal), ReferenceEquals(service.InSpace(" "), service), business.InSpace(null).Space));

        // An artifact of the type is made where the type is offered, and nowhere else.
        var folder = Path.Combine(_root, "board");
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await personal.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "acme.board", Title = "Board" }, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(folder));
        var created = await business.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "acme.board", Title = "Board" }, CancellationToken.None);
        Assert.AreEqual("acme.board", created.Type!.Contribution.Id);

        // In a space its plugin is not assigned to, the artifact is still read, checked and packed, as an artifact whose
        // plugin does not run is: its type is not there, so its operations are not either.
        var elsewhere = personal.Open(folder);
        Assert.AreEqual((ArtifactManifestState.Current, "acme.board", null, created.Revision), (elsewhere.Manifest.State, elsewhere.Manifest.Manifest!.Type, elsewhere.Type, elsewhere.Revision));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await personal.RunOperationAsync(folder, "add-slide", Json("""{ "title": "Results" }"""), created.Revision, null, CancellationToken.None));
        Assert.AreEqual(created.Revision, personal.Open(folder).Revision, "Nothing of it changed.");
        var packed = await personal.PackAsync(folder, Path.Combine(_root, "board.alta-artifact.zip"), includeReview: false, consent: null, CancellationToken.None);
        Assert.IsTrue(packed.Path is not null && File.Exists(packed.Path));
        // Where it is offered, the operation runs.
        Assert.AreNotEqual(created.Revision, (await business.RunOperationAsync(folder, "add-slide", Json("""{ "title": "Results" }"""), created.Revision, null, CancellationToken.None)).Revision);
    }

    private sealed class NoStore : IArtifactStore
    {
        public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken) => new(new ArtifactStoreStatus(false));

        public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken) => new([]);

        public ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoExporter : IArtifactExporter
    {
        public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task AnOperation_ChangesTheRevision_AndIsRefusedOnARevisionItsCallerHasNotSeen()
    {
        var artifact = await CreateDeckAsync();

        var added = await _service.RunOperationAsync(artifact.Folder, "add-slide", Json("""{ "title": "Results" }"""), artifact.Revision, null, CancellationToken.None);
        Assert.AreNotEqual(artifact.Revision, added.Revision);
        CollectionAssert.AreEqual(new[] { "slides/03.json", "deck.json" }, added.Changed.ToArray());
        Assert.AreEqual(3, added.Output!.Value.GetProperty("count").GetInt32());

        var stale = await Assert.ThrowsExactlyAsync<ArtifactConflictException>(async () => await _service.RunOperationAsync(artifact.Folder, "add-slide", Json("{}"), artifact.Revision, null, CancellationToken.None));
        Assert.AreEqual(added.Revision, stale.CurrentRevision);
        Assert.IsFalse(File.Exists(Path.Combine(artifact.Folder, "slides", "04.json")), "Nothing is written on a revision the caller has not seen.");

        // Without a revision, the operation runs on the artifact as it is.
        Assert.AreEqual(4, (await _service.RunOperationAsync(artifact.Folder, "add-slide", null, null, null, CancellationToken.None)).Output!.Value.GetProperty("count").GetInt32());
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.RunOperationAsync(artifact.Folder, "no-such-operation", null, null, null, CancellationToken.None));
        var refused = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () => await _service.RunOperationAsync(artifact.Folder, "add-slide", Json("""{ "title": "" }"""), null, null, CancellationToken.None));
        Assert.AreEqual("slide.title", refused.Code);
    }

    [TestMethod]
    public async Task AnOperationThatSaysItOnlyReads_IsHeldToIt()
    {
        var artifact = await CreateDeckAsync();

        var listed = await _service.RunOperationAsync(artifact.Folder, "list-slides", null, artifact.Revision, null, CancellationToken.None);
        Assert.AreEqual(artifact.Revision, listed.Revision);
        Assert.IsEmpty(listed.Changed);
        Assert.AreEqual(2, listed.Output!.Value.GetArrayLength());

        // A type whose operation says it only reads, and writes, is found out and told so. The service does not run every
        // read on a copy to undo it: the files are as that operation left them, and the error says it.
        var lied = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () => await _service.RunOperationAsync(artifact.Folder, "list-and-write", null, null, null, CancellationToken.None));
        Assert.AreEqual("operation.readOnly", lied.Code);
        StringAssert.Contains(lied.Message, "as the operation left them");
    }

    [TestMethod]
    public async Task AnOperationOnSeveralFiles_HappensWholeOrNotAtAll()
    {
        var artifact = await CreateDeckAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.RunOperationAsync(artifact.Folder, "reverse", Json("""{ "failHalfway": true }"""), null, null, CancellationToken.None));
        Assert.AreEqual(artifact.Revision, _service.Open(artifact.Folder).Revision, "An operation that fails halfway leaves the artifact as it was.");
        CollectionAssert.AreEqual(new[] { artifact.Folder }, Directory.GetFileSystemEntries(_root));

        // A file somebody saves in the artifact while the operation works on its copy is not lost under the copy: the
        // operation is refused, and the artifact is as that person left it.
        var notes = Path.Combine(artifact.Folder, "notes.md");
        var conflict = await Assert.ThrowsExactlyAsync<ArtifactConflictException>(async () =>
            await _service.RunOperationAsync(artifact.Folder, "reverse", JsonSerializer.SerializeToElement(new { editOriginal = notes }), artifact.Revision, null, CancellationToken.None));
        Assert.AreEqual("Saved by hand.", File.ReadAllText(notes));
        Assert.AreEqual(conflict.CurrentRevision, _service.Open(artifact.Folder).Revision);
        CollectionAssert.AreEqual(new[] { artifact.Folder }, Directory.GetFileSystemEntries(_root));
        File.Delete(notes);

        var reversed = await _service.RunOperationAsync(artifact.Folder, "reverse", null, artifact.Revision, null, CancellationToken.None);
        Assert.AreNotEqual(artifact.Revision, reversed.Revision);
        Assert.AreEqual("Slide 2", JsonNode.Parse(File.ReadAllText(Path.Combine(artifact.Folder, "slides", "01.json")))!["title"]!.GetValue<string>());
        Assert.AreEqual("reversed", _service.Open(artifact.Folder).Manifest.Manifest!.TypeData!.Value.GetProperty("order").GetString(), "The manifest an operation gives back is written with its files.");
    }

    [TestMethod]
    public async Task TheManifestAnOperationGivesBack_IsTheManifestOfTheSameArtifact_AndOneThatIsRead()
    {
        var artifact = await CreateDeckAsync();
        var own = artifact.Manifest.Manifest!;

        await _service.RunOperationAsync(artifact.Folder, "set-manifest", Json("""{ "id": "00000000-0000-4000-8000-000000000000", "type": "page", "typeVersion": 9, "title": "Renamed by its type" }"""), null, null, CancellationToken.None);
        var after = _service.Open(artifact.Folder).Manifest.Manifest!;
        Assert.AreEqual((own.Id, own.Type, own.TypeVersion), (after.Id, after.Type, after.TypeVersion), "The identity, the type and the versions of an artifact are not its type's to change.");
        Assert.AreEqual("Renamed by its type", after.Card!.Title);

        var before = File.ReadAllBytes(Path.Combine(artifact.Folder, "artifact.json"));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await _service.RunOperationAsync(artifact.Folder, "set-manifest", Json("""{ "entry": "../outside.html" }"""), null, null, CancellationToken.None));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Path.Combine(artifact.Folder, "artifact.json")), "A manifest that would be refused never takes the place of one that is read.");

        // What the type changes in the manifest it received changes nothing by itself.
        await _service.RunOperationAsync(artifact.Folder, "scribble", null, null, null, CancellationToken.None);
        Assert.AreEqual("Renamed by its type", _service.Open(artifact.Folder).Manifest.Manifest!.Card!.Title);
    }

    [TestMethod]
    public async Task TheCardOfAnArtifact_IsChangedByTheHost_NotByItsType()
    {
        var artifact = await CreateDeckAsync();
        _time.Now = _time.Now.AddHours(1);

        var updated = await _service.UpdateCardAsync(artifact.Folder, static card => card with { Title = "Q4 board deck", Description = "For the board.", Color = "#238551" }, ["q4", "board"], artifact.Revision, CancellationToken.None);

        var manifest = updated.Manifest.Manifest!;
        Assert.AreEqual(("Q4 board deck", "For the board.", "#238551"), (manifest.Card!.Title, manifest.Card.Description, manifest.Card.Color));
        CollectionAssert.AreEqual(new[] { "q4", "board" }, manifest.Labels!.ToArray());
        Assert.AreEqual(_time.Now, manifest.Provenance!.UpdatedAt);
        Assert.AreNotEqual(manifest.Provenance.CreatedAt, manifest.Provenance.UpdatedAt);
        await Assert.ThrowsExactlyAsync<ArtifactConflictException>(async () => await _service.UpdateCardAsync(artifact.Folder, static card => card, null, artifact.Revision, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await _service.UpdateCardAsync(artifact.Folder, static card => card with { Color = "green" }, null, null, CancellationToken.None));
        Assert.IsNull((await _service.UpdateCardAsync(artifact.Folder, static card => card, [], null, CancellationToken.None)).Manifest.Manifest!.Labels);
    }

    [TestMethod]
    public async Task AnArtifactOfAnOlderVersionOfItsType_IsUpgradedWhole_OrStaysAsItWas()
    {
        // As version 1 of the type wrote it: the deck in `slides.json`.
        var folder = Path.Combine(_root, "old");
        Directory.CreateDirectory(Path.Combine(folder, "slides"));
        File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "type": "fixture.deck", "typeVersion": 1, "card": { "title": "Old deck" } }""");
        File.WriteAllText(Path.Combine(folder, "index.html"), "<p>Deck</p>");
        File.WriteAllText(Path.Combine(folder, "slides.json"), """{ "count": 1 }""");
        File.WriteAllText(Path.Combine(folder, "slides", "01.json"), """{ "title": "Slide 1" }""");
        var before = _service.Open(folder);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.RunOperationAsync(folder, "add-slide", null, null, null, CancellationToken.None));
        Assert.IsTrue((await _service.CheckAsync(folder, null, CancellationToken.None)).IsValid, "What only the newer type knows is not checked on an older artifact.");

        _deck.FailMigration = true;
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.UpgradeAsync(folder, null, CancellationToken.None));
        }
        finally
        {
            _deck.FailMigration = false;
        }

        Assert.AreEqual(before.Revision, _service.Open(folder).Revision, "An upgrade that fails halfway leaves the artifact as it was.");
        Assert.IsTrue(File.Exists(Path.Combine(folder, "slides.json")));

        var (upgraded, changed) = await _service.UpgradeAsync(folder, null, CancellationToken.None);
        Assert.IsTrue(changed);
        Assert.AreEqual(2, upgraded.Manifest.Manifest!.TypeVersion);
        Assert.IsTrue(File.Exists(Path.Combine(folder, "deck.json")));
        Assert.IsFalse(File.Exists(Path.Combine(folder, "slides.json")));
        Assert.IsFalse((await _service.UpgradeAsync(folder, null, CancellationToken.None)).Upgraded, "An upgrade of what is up to date changes nothing.");
        Assert.AreEqual(2, (await _service.RunOperationAsync(folder, "add-slide", null, null, null, CancellationToken.None)).Output!.Value.GetProperty("count").GetInt32());

        // Older than the plugin upgrades from, and newer than the plugin writes: neither is changed.
        File.WriteAllText(Path.Combine(folder, "artifact.json"), File.ReadAllText(Path.Combine(folder, "artifact.json")).Replace("\"typeVersion\": 2", "\"typeVersion\": 7", StringComparison.Ordinal));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.RunOperationAsync(folder, "add-slide", null, null, null, CancellationToken.None));
        Assert.IsFalse((await _service.UpgradeAsync(folder, null, CancellationToken.None)).Upgraded);
    }

    [TestMethod]
    public async Task AnArtifactWhoseTypeIsNotThere_OrOfANewerCodeAlta_IsShownAndNotChanged()
    {
        var artifact = await CreateDeckAsync();
        using var zip = new MemoryStream();
        Assert.IsTrue(ArtifactArchive.Pack(artifact.Folder, zip, includeReview: true).Succeeded);

        // On a CodeAlta that has not the plugin of the type: every file is there, byte for byte.
        var elsewhere = new ArtifactService(new ArtifactServiceOptions { Types = static () => [] });
        zip.Position = 0;
        var copy = Path.Combine(_root, "copy");
        Assert.IsTrue(ArtifactArchive.Unpack(zip, copy).Succeeded);
        var opened = elsewhere.Open(copy);
        Assert.AreEqual(artifact.Revision, opened.Revision);
        Assert.IsNull(opened.Type);
        Assert.AreEqual("Board deck", opened.Manifest.Manifest!.Card!.Title);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await elsewhere.RunOperationAsync(copy, "add-slide", null, null, null, CancellationToken.None));
        Assert.IsNull(await elsewhere.DescribeAsync(copy, null, CancellationToken.None));
        Assert.IsTrue((await elsewhere.CheckAsync(copy, null, CancellationToken.None)).IsValid);
        // Its card is the host's to change, whatever its type.
        Assert.AreEqual("Renamed", (await elsewhere.UpdateCardAsync(copy, static card => card with { Title = "Renamed" }, null, null, CancellationToken.None)).Manifest.Manifest!.Card!.Title);

        var manifestPath = Path.Combine(copy, "artifact.json");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 4", StringComparison.Ordinal));
        var newer = File.ReadAllBytes(manifestPath);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.RunOperationAsync(copy, "add-slide", null, null, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.UpdateCardAsync(copy, static card => card, null, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.UpgradeAsync(copy, null, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await _service.ChangeReviewAsync(copy, static (comments, _) => comments, CancellationToken.None));
        CollectionAssert.AreEqual(newer, File.ReadAllBytes(manifestPath), "What a newer CodeAlta wrote is never written over.");
    }

    [TestMethod]
    public async Task TheReviewOfAnArtifact_IsChangedUnderItsLock_AndAnAgentDoesNotResolveIt()
    {
        var artifact = await CreateDeckAsync();

        var opened = await _service.ChangeReviewAsync(artifact.Folder, static (comments, now)
            => ArtifactReview.Open(comments, new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Type, Page = "index.html" }, null, "Alex", ArtifactReviewAuthorKinds.User, "Shorter title.", now), CancellationToken.None);
        var id = opened.Threads.Single().Id!;
        Assert.AreEqual(_time.Now, opened.Threads[0].Comments[0].CreatedAt);

        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await _service.ChangeReviewAsync(artifact.Folder, (comments, _) => ArtifactReview.Resolve(comments, id, ArtifactReviewAuthorKinds.Agent), CancellationToken.None));
        var addressed = await _service.ChangeReviewAsync(artifact.Folder, (comments, now) => ArtifactReview.Address(ArtifactReview.Reply(comments, id, "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done.", now), id), CancellationToken.None);
        Assert.AreEqual(ArtifactReviewStatuses.Addressed, addressed.Threads.Single().Status);
        Assert.AreEqual(ArtifactReviewStatuses.Addressed, ArtifactReview.Load(Path.Combine(artifact.Folder, "review")).Comments!.Threads.Single().Status);
        Assert.AreNotEqual(artifact.Revision, _service.Open(artifact.Folder).Revision, "The review is part of what a store keeps of an artifact.");
        Assert.IsTrue((await _service.CheckAsync(artifact.Folder, null, CancellationToken.None)).IsValid);
    }

    private async Task<ArtifactSnapshot> CreateDeckAsync()
        => await _service.CreateAsync(new ArtifactCreateRequest { Folder = Path.Combine(_root, "deck"), Type = "fixture.deck", Title = "Board deck", Input = Json("""{ "slides": 2 }""") }, CancellationToken.None);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 20, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A type as a plugin that is not built in writes one: a deck with a file of its own at the root of the artifact
    // (`deck.json`), a folder of slides, operations that read, write one file, and write several together, and an
    // upgrade from its first version, which kept the deck in `slides.json`.
    private sealed class DeckType : IArtifactType
    {
        // Set by the test of a failing upgrade: the type has no other way to be told to fail.
        public bool FailMigration { get; set; }

        public ArtifactTypeContribution Contribution(string id = "fixture.deck") => new()
        {
            Id = id, DisplayName = "Deck", Description = "A deck of slides, for the tests.", Icon = "presentation", Color = "#8f3f71",
            MinTypeVersion = 1, CurrentTypeVersion = 2, Handler = this,
        };

        public IReadOnlyList<ArtifactOperation> Operations { get; } =
        [
            new() { Name = "add-slide", Description = "Adds a slide at the end of the deck.", Handler = AddSlideAsync },
            new() { Name = "list-slides", Description = "Lists the titles of the slides.", ReadOnly = true, Handler = ListSlidesAsync },
            new() { Name = "list-and-write", Description = "Says it lists, and writes.", ReadOnly = true, Handler = ListAndWriteAsync },
            new() { Name = "reverse", Description = "Reverses the order of the slides.", Staged = true, Handler = ReverseAsync },
            new() { Name = "set-manifest", Description = "Gives back a manifest made from its input.", Handler = SetManifestAsync },
            new() { Name = "scribble", Description = "Changes the manifest it received and gives nothing back.", Handler = static (context, _) =>
            {
                context.Manifest.Card!.Title = "Scribbled";
                context.Manifest.Id = "scribbled";
                return new(ArtifactOperationResult.None);
            } },
        ];

        public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            var input = context.Input ?? default;
            var count = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("slides", out var slides) ? slides.GetInt32() : 1;
            if (count < 1) throw new ArtifactOperationException("deck.empty", "A deck has at least one slide.");
            Directory.CreateDirectory(Path.Combine(context.Folder, "slides"));
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "index.html"), "<p>Deck</p>", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "deck.json"), $$"""{ "count": {{count}} }""", cancellationToken);
            for (var index = 1; index <= count; index++)
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "slides", $"{index:00}.json"), $$"""{ "title": "Slide {{index}}" }""", cancellationToken);
            if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("plant", out var plant)) await File.WriteAllTextAsync(Path.Combine(context.Folder, plant.GetString()!), "planted", cancellationToken);
            var entry = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("entry", out var named) ? named.GetString() : "index.html";
            return context.Manifest with { Entry = entry };
        }

        public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
            => new(File.Exists(Path.Combine(context.Folder, "deck.json")) ? [] : [new ArtifactProblem("deck.missing", "The deck has no `deck.json`.", "deck.json")]);

        public async ValueTask<ArtifactManifest> MigrateAsync(ArtifactMigrateContext context, CancellationToken cancellationToken)
        {
            Assert.AreEqual((1, 2), (context.FromVersion, context.ToVersion));
            File.Move(Path.Combine(context.Folder, "slides.json"), Path.Combine(context.Folder, "deck.json"));
            await Task.Yield();
            if (FailMigration) throw new InvalidOperationException("The second step of the upgrade failed.");
            return context.Manifest;
        }

        public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
            => new($"A deck of {Count(context.Folder)} slides.");

        private static int Count(string folder) => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "deck.json")))!["count"]!.GetValue<int>();

        private static async ValueTask<ArtifactOperationResult> AddSlideAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var title = context.Input is { ValueKind: JsonValueKind.Object } input && input.TryGetProperty("title", out var given) ? given.GetString() : "Untitled";
            if (string.IsNullOrEmpty(title)) throw new ArtifactOperationException("slide.title", "A slide has a title.");
            var count = Count(context.Folder) + 1;
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "slides", $"{count:00}.json"), JsonSerializer.Serialize(new { title }), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(context.Folder, "deck.json"), $$"""{ "count": {{count}} }""", cancellationToken);
            return new() { Changed = [$"slides/{count:00}.json", "deck.json"], Output = JsonSerializer.SerializeToElement(new { count }) };
        }

        private static async ValueTask<ArtifactOperationResult> ListAndWriteAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            await AddSlideAsync(context with { Input = null }, cancellationToken);
            return ArtifactOperationResult.None;
        }

        private static ValueTask<ArtifactOperationResult> ListSlidesAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var titles = Directory.GetFiles(Path.Combine(context.Folder, "slides")).Order(StringComparer.Ordinal).Select(static file => JsonNode.Parse(File.ReadAllText(file))!["title"]!.GetValue<string>()).ToArray();
            return new(new ArtifactOperationResult { Output = JsonSerializer.SerializeToElement(titles) });
        }

        private static async ValueTask<ArtifactOperationResult> ReverseAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var files = Directory.GetFiles(Path.Combine(context.Folder, "slides")).Order(StringComparer.Ordinal).ToArray();
            var contents = files.Select(File.ReadAllText).Reverse().ToArray();
            // What a person does in the artifact while this operation works on its copy.
            if (context.Input is { ValueKind: JsonValueKind.Object } given && given.TryGetProperty("editOriginal", out var saved)) File.WriteAllText(saved.GetString()!, "Saved by hand.");
            for (var index = 0; index < files.Length; index++)
            {
                await File.WriteAllTextAsync(files[index], contents[index], cancellationToken);
                if (index == 0 && context.Input is { ValueKind: JsonValueKind.Object } input && input.TryGetProperty("failHalfway", out _)) throw new InvalidOperationException("The second slide could not be written.");
            }

            return new() { Changed = [.. files.Select(static file => "slides/" + Path.GetFileName(file))], Manifest = context.Manifest with { TypeData = JsonSerializer.SerializeToElement(new { order = "reversed" }) } };
        }

        private static ValueTask<ArtifactOperationResult> SetManifestAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
        {
            var input = context.Input!.Value;
            string? Text(string name) => input.TryGetProperty(name, out var value) ? value.GetString() : null;
            var manifest = context.Manifest with
            {
                Id = Text("id") ?? context.Manifest.Id,
                Type = Text("type") ?? context.Manifest.Type,
                TypeVersion = input.TryGetProperty("typeVersion", out var version) ? version.GetInt32() : context.Manifest.TypeVersion,
                Entry = Text("entry") ?? context.Manifest.Entry,
                Card = context.Manifest.Card! with { Title = Text("title") ?? context.Manifest.Card.Title },
            };
            return new(new ArtifactOperationResult { Manifest = manifest });
        }
    }
}
