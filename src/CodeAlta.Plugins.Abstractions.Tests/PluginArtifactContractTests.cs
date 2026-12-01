using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions.Tests;

[TestClass]
public sealed class PluginArtifactContractTests
{
    [TestMethod]
    public async Task ATypeThatOnlyCreates_IsAWholeType()
    {
        IArtifactType type = new OnlyCreates();
        var context = new ArtifactTypeContext(Path.GetTempPath(), new ArtifactManifest { Type = "acme.note" });

        Assert.IsEmpty(type.Operations);
        Assert.IsEmpty(await type.ValidateAsync(context, CancellationToken.None));
        Assert.IsNull(await type.DescribeAsync(context, CancellationToken.None));
        Assert.ThrowsExactly<NotSupportedException>(() => type.MigrateAsync(new ArtifactMigrateContext(Path.GetTempPath(), context.Manifest, 1, 2), CancellationToken.None));

        var contribution = Type("acme.note");
        Assert.IsNull(contribution.Validate());
        Assert.AreEqual("acme-note", contribution.Command, "A type without a command of its own has one made from its id.");
        Assert.AreEqual("note", (contribution with { SlashCommand = "note" }).Command);
    }

    [TestMethod]
    public void ATypeContribution_SaysWhyItIsNotValid()
    {
        var valid = Type("acme.board");
        Assert.IsNull(valid.Validate());
        Assert.IsNull(Type("page").Validate(), "Who may bring a plain id is decided where the plugin is known, not here.");

        Assert.Contains("id", Type("Acme.Board").Validate()!);
        Assert.Contains("id", Type("acme.board.card").Validate()!);
        Assert.Contains("display name", (valid with { DisplayName = " " }).Validate()!);
        Assert.Contains("description", (valid with { Description = new string('d', ArtifactTypeContribution.MaximumDescriptionLength + 1) }).Validate()!);
        Assert.Contains("display name", (valid with { DisplayName = "Board\u0007" }).Validate()!);
        Assert.Contains("description", (valid with { Description = "Two\nlines." }).Validate()!);
        Assert.Contains("banner", (valid with { Banner = "../../outside.png" }).Validate()!);
        Assert.IsNull((valid with { Banner = "images/board.png", Icon = "kanban", SkillName = "acme-board" }).Validate());
        Assert.Contains("icon", (valid with { Icon = "../icon.svg" }).Validate()!);
        Assert.Contains("skill", (valid with { SkillName = "Acme Board" }).Validate()!);
        Assert.Contains("schema", (valid with { CreateInputSchema = "{ not json" }).Validate()!);
        Assert.IsNull((valid with { CreateInputSchema = """{ "type": "object" }""" }).Validate());
        Assert.Contains("color", (valid with { Color = "blue" }).Validate()!);
        Assert.IsNull((valid with { Color = "#2d72d2" }).Validate());
        Assert.Contains("command", (valid with { SlashCommand = "My Board" }).Validate()!);
        Assert.Contains("versions", (valid with { MinTypeVersion = 3, CurrentTypeVersion = 2 }).Validate()!);
        Assert.Contains("versions", (valid with { MinTypeVersion = 0 }).Validate()!);
        Assert.Contains("handler", (valid with { Handler = null! }).Validate()!);

        Assert.IsNull((valid with
        {
            OfferedProtocols = [new() { Protocol = "design.tokens/v1", DisplayName = "Design Tokens", Description = "Design tokens" }],
            InputSlots = [new() { Slot = "dataset", DisplayName = "Dataset", AcceptedProtocols = ["data.table/v1"], Required = true, MaxCount = 2 }],
        }).Validate());
        Assert.Contains("protocol", (valid with { OfferedProtocols = [new() { Protocol = "invalid", DisplayName = "Invalid" }] }).Validate()!);
        Assert.Contains("twice", (valid with { OfferedProtocols = [new() { Protocol = "design.tokens/v1", DisplayName = "A" }, new() { Protocol = "design.tokens/v1", DisplayName = "B" }] }).Validate()!);
        Assert.Contains("slot", (valid with { InputSlots = [new() { Slot = "Bad Slot", DisplayName = "Bad", AcceptedProtocols = ["data.table/v1"] }] }).Validate()!);
        Assert.Contains("protocol", (valid with { InputSlots = [new() { Slot = "dataset", DisplayName = "Data", AcceptedProtocols = [] }] }).Validate()!);
        Assert.Contains("MaxCount", (valid with { InputSlots = [new() { Slot = "dataset", DisplayName = "Data", AcceptedProtocols = ["data.table/v1"], MaxCount = 0 }] }).Validate()!);
    }

    [TestMethod]
    public void TheOperationsOfAType_AreNamedOnce_AndEachSaysWhatItDoes()
    {
        static ValueTask<ArtifactOperationResult> Run(ArtifactOperationContext context, CancellationToken cancellationToken) => new(ArtifactOperationResult.None);
        var add = new ArtifactOperation { Name = "add-card", Description = "Adds a card to the board.", Handler = Run };

        Assert.IsNull(add.Validate());
        Assert.IsFalse(add.ReadOnly, "An operation changes the artifact unless it says it only reads.");
        Assert.Contains("name", (add with { Name = "Add Card" }).Validate()!);
        Assert.Contains("description", (add with { Description = "" }).Validate()!);
        Assert.Contains("handler", (add with { Handler = null! }).Validate()!);
        Assert.Contains("schema", (add with { InputSchema = "[]" }).Validate()!);
        Assert.Contains("schema", (add with { OutputSchema = "nope" }).Validate()!);
        Assert.IsNull((add with { Staged = true, InputSchema = """{ "type": "object" }""" }).Validate());
        Assert.Contains("both", (add with { ReadOnly = true, Staged = true }).Validate()!);
        Assert.AreEqual("card.notFound", new ArtifactOperationException("card.notFound", "The board has no card 7.").Code);

        Assert.IsNull((Type("acme.board") with { Handler = new WithOperations([add, add with { Name = "list-cards", ReadOnly = true }]) }).Validate());
        Assert.Contains("twice", (Type("acme.board") with { Handler = new WithOperations([add, add]) }).Validate()!);
        Assert.Contains("'Add Card'", (Type("acme.board") with { Handler = new WithOperations([add with { Name = "Add Card" }]) }).Validate()!);
        Assert.IsEmpty(ArtifactOperationResult.None.Changed);
        Assert.IsNull(ArtifactOperationResult.None.Manifest);
    }

    [TestMethod]
    public async Task AStoreContribution_SaysWhyItIsNotValid_AndAStoreNeedsOnlyToReadAndWrite()
    {
        var store = new ArtifactStoreContribution { Id = "acme.drive", DisplayName = "Acme Drive", Handler = new MinimalStore() };

        Assert.IsNull(store.Validate());
        Assert.IsNull((store with { Id = "google-drive" }).Validate(), "Who may bring a plain id is decided where the plugin is known, not here.");
        Assert.Contains("id", (store with { Id = "Acme Drive" }).Validate()!);
        Assert.Contains("id", (store with { Id = "acme.drive.eu" }).Validate()!);
        Assert.Contains("display name", (store with { DisplayName = "" }).Validate()!);
        Assert.Contains("handler", (store with { Handler = null! }).Validate()!);

        IArtifactStore handler = store.Handler;
        Assert.IsEmpty(await handler.ListRevisionsAsync("a", 10, CancellationToken.None));
        Assert.IsNull(await handler.GetLinkAsync("a", null, CancellationToken.None));
        Assert.IsFalse(await handler.PinRevisionAsync("a", "rev-1", CancellationToken.None));
        Assert.IsNull(await handler.PickAsync(CancellationToken.None));
        await handler.SignOutAsync(CancellationToken.None);
        Assert.IsNull(await handler.ConnectAsync(null, CancellationToken.None), "A store without a place to connect connects none.");
        await handler.DisconnectAsync("anywhere", CancellationToken.None);

        var conflict = ArtifactStoreWriteResult.Conflicted("rev-7");
        Assert.IsTrue(conflict.Conflict);
        Assert.IsNull(conflict.Item);
        Assert.AreEqual("rev-7", conflict.CurrentRevision);
        // A store that cannot refuse and write in one step: written, while someone else wrote too.
        var beside = new ArtifactStoreWriteResult(new ArtifactStoreItem("a", "a") { Revision = "rev-8", ArtifactId = "019a2f7c-3e18-7b20-9a14-8d2f41c0e112" }, Conflict: true, CurrentRevision: "rev-9");
        Assert.IsNotNull(beside.Item);
        Assert.IsTrue(beside.Conflict);
    }

    [TestMethod]
    public void AnExporterContribution_SaysWhyItIsNotValid()
    {
        var exporter = new ArtifactExporterContribution { Id = "pdf", DisplayName = "PDF document", FileExtension = ".pdf", MediaType = "application/pdf", Handler = new MinimalExporter() };

        Assert.IsNull(exporter.Validate());
        Assert.IsTrue(exporter.Handler.CanExport(new ArtifactTypeContext(Path.GetTempPath(), new ArtifactManifest())), "An exporter takes every artifact of its types unless it says otherwise.");
        Assert.IsNull((exporter with { Types = ["page", "acme.board"] }).Validate());
        Assert.IsNull((exporter with { Id = "zip", FileExtension = ".alta-artifact.zip" }).Validate(), "The zip of an artifact is an export like another.");
        Assert.IsNull((exporter with { Id = "acme.epub", FileExtension = ".epub", OptionsSchema = """{ "type": "object" }""" }).Validate());
        Assert.Contains("schema", (exporter with { OptionsSchema = "{" }).Validate()!);
        Assert.Contains("id", (exporter with { Id = "PDF" }).Validate()!);
        foreach (var extension in new[] { "pdf", ".", ".PDF", ".p df", "../x", "..pdf", ".pdf.", new string('.', 1) + new string('a', 40), null })
            Assert.Contains("file extension", (exporter with { FileExtension = extension! }).Validate()!, extension);
        Assert.Contains("media type", (exporter with { MediaType = "pdf" }).Validate()!);
        Assert.Contains("media type", (exporter with { MediaType = "/" }).Validate()!);
        Assert.Contains("media type", (exporter with { MediaType = "application/pdf/x" }).Validate()!);
        Assert.IsNull((exporter with { MediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document" }).Validate());
        Assert.Contains("media type", (exporter with { MediaType = "application/pdf\r\nX-Injected: 1" }).Validate()!);
        Assert.Contains("type of artifact", (exporter with { Types = ["Page"] }).Validate()!);
        Assert.Contains("handler", (exporter with { Handler = null! }).Validate()!);
    }

    private static ArtifactTypeContribution Type(string id) => new() { Id = id, DisplayName = "Board", Description = "A board of cards.", Handler = new OnlyCreates() };

    private sealed class OnlyCreates : IArtifactType
    {
        public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken) => new(context.Manifest);
    }

    private sealed class WithOperations(IReadOnlyList<ArtifactOperation> operations) : IArtifactType
    {
        public IReadOnlyList<ArtifactOperation> Operations => operations;

        public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken) => new(context.Manifest);
    }

    private sealed class MinimalStore : IArtifactStore
    {
        public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken) => new(new ArtifactStoreStatus(true));

        public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken) => new([]);

        public ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken) => new(new ArtifactStoreItem(reference, "a"));

        public ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken) => new(new ArtifactStoreWriteResult(new ArtifactStoreItem("a", "a")));
    }

    private sealed class MinimalExporter : IArtifactExporter
    {
        public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken) => new([]);
    }
}
