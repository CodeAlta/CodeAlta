using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class PluginArtifactRegistrationTests
{
    [TestMethod]
    public async Task Activation_KeepsWhatAPluginBringsToArtifacts_AndLeavesOutWhatIsNotValidWithAWarning()
    {
        var registry = new PluginContributionRegistry();
        var activator = new PluginRuntimeActivator(registry);
        var discovered = new DiscoveredPluginType { Type = typeof(BoardsPlugin), Descriptor = PluginDescriptorFactory.FromType(typeof(BoardsPlugin)) };

        var result = await activator.ActivateAsync(discovered, null, null, new PluginActivationOptions { HostInfo = HostInfo() });

        Assert.IsTrue(result.Succeeded, "a contribution that is left out is a warning, not a failure of the plugin");
        string[] Kept(PluginPoint point) => [.. registry.GetSnapshot().Where(item => item.Handle.Point == point).Select(static item => item.Handle.NaturalName!)];
        CollectionAssert.AreEqual(new[] { "acme.board" }, Kept(PluginPoint.ArtifactType));
        CollectionAssert.AreEqual(new[] { "acme.drive" }, Kept(PluginPoint.ArtifactStore));
        CollectionAssert.AreEqual(new[] { "acme.png" }, Kept(PluginPoint.ArtifactExporter));

        var warnings = result.Diagnostics.Where(static diagnostic => diagnostic.Severity == PluginDiagnosticSeverity.Warning).Select(static diagnostic => diagnostic.Message).ToArray();
        Assert.AreEqual(7, warnings.Length, string.Join(Environment.NewLine, warnings));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact store 'zip'", StringComparison.Ordinal) && message.Contains("kept for the stores of the application", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact exporter 'pdf'", StringComparison.Ordinal) && message.Contains("kept for the formats of the application", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact type 'page'", StringComparison.Ordinal) && message.Contains("kept for the types of the application", StringComparison.Ordinal)),
            "A plugin that is not of the application does not take the place of one of its types.");
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact type 'acme.board'", StringComparison.Ordinal) && message.Contains("repeats", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact type 'acme.list'", StringComparison.Ordinal) && message.Contains("no description", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact store 'Acme Drive'", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(static message => message.Contains("artifact exporter 'acme.png'", StringComparison.Ordinal) && message.Contains("repeats", StringComparison.Ordinal)));

        await result.ActivePlugin!.DeactivateAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, registry.GetSnapshot().Count(static item => item.Handle.Point is PluginPoint.ArtifactType or PluginPoint.ArtifactStore or PluginPoint.ArtifactExporter), "what a plugin brings goes with it");
    }

    [TestMethod]
    public async Task TwoPluginsThatBringTheSameType_AreAConflict()
    {
        var registry = new PluginContributionRegistry();
        var activator = new PluginRuntimeActivator(registry);
        foreach (var type in new[] { typeof(BoardsPlugin), typeof(OtherBoardsPlugin) })
        {
            var discovered = new DiscoveredPluginType { Type = type, Descriptor = PluginDescriptorFactory.FromType(type) };
            await activator.ActivateAsync(discovered, null, null, new PluginActivationOptions { HostInfo = HostInfo() });
        }

        Assert.AreEqual(2, registry.GetSnapshot().Count(static item => item.Contribution is ArtifactTypeContribution { Id: "acme.board" }));
        Assert.IsTrue(registry.GetDiagnostics().Any(static diagnostic => diagnostic.Message.Contains("acme.board", StringComparison.Ordinal)), "the second one is reported");
    }

    [TestMethod]
    public async Task APluginOfTheApplication_BringsPlainIds()
    {
        var registry = new PluginContributionRegistry();
        var activator = new PluginRuntimeActivator(registry);
        var definition = new BuiltInPluginDefinition { Id = "boards", DisplayName = "Boards", PluginType = typeof(BoardsPlugin), Factory = static () => new BoardsPlugin() };
        var discovered = new DiscoveredPluginType { Type = typeof(BoardsPlugin), Descriptor = definition.CreateDescriptor() };

        var result = await activator.ActivateAsync(discovered, null, null, new PluginActivationOptions { HostInfo = HostInfo() });

        Assert.IsTrue(result.Succeeded);
        var kept = registry.GetSnapshot().Where(static item => item.Handle.Point is PluginPoint.ArtifactType or PluginPoint.ArtifactStore or PluginPoint.ArtifactExporter).Select(static item => item.Handle.NaturalName!).ToArray();
        CollectionAssert.IsSubsetOf(new[] { "page", "zip", "pdf" }, kept);
        await result.ActivePlugin!.DeactivateAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public void TheFormatOfArtifacts_IsOneAssemblyForTheHostAndForEveryPlugin()
    {
        // A plugin is compiled against it, and loads the copy of the host: the types of the contracts are the same types.
        CollectionAssert.Contains(PluginRootBuildFileGenerator.DefaultHostAssemblyNames.ToArray(), "CodeAlta.Artifacts.Format");
        CollectionAssert.Contains(PluginAssemblyLoader.DefaultHostSharedAssemblyNames.ToArray(), "CodeAlta.Artifacts.Format");
    }

    private static PluginHostInfo HostInfo() => new()
    {
        ApplicationName = "CodeAlta.Tests", Version = "1.0.0", HostApiVersion = "1.0.0", UserDataDirectory = Path.GetTempPath(), IsHeadless = true,
    };

    private static ArtifactTypeContribution Type(string id, string description = "A board of cards.") => new() { Id = id, DisplayName = "Board", Description = description, Handler = new BoardType() };

    private sealed class BoardsPlugin : PluginBase
    {
        public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [Type("acme.board"), Type("page"), Type("acme.board"), Type("acme.list", description: "")];

        public override IEnumerable<ArtifactStoreContribution> GetArtifactStores() =>
        [
            new() { Id = "acme.drive", DisplayName = "Acme Drive", Handler = new Store() },
            new() { Id = "Acme Drive", DisplayName = "Acme Drive", Handler = new Store() },
            new() { Id = "zip", DisplayName = "Another zip", Handler = new Store() },
        ];

        public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters() =>
        [
            new() { Id = "acme.png", DisplayName = "Picture", FileExtension = ".png", MediaType = "image/png", Handler = new Exporter() },
            new() { Id = "acme.png", DisplayName = "Picture again", FileExtension = ".png", MediaType = "image/png", Handler = new Exporter() },
            new() { Id = "pdf", DisplayName = "Another PDF", FileExtension = ".pdf", MediaType = "application/pdf", Handler = new Exporter() },
        ];
    }

    private sealed class OtherBoardsPlugin : PluginBase
    {
        public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [Type("acme.board")];
    }

    private sealed class BoardType : IArtifactType
    {
        public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken) => new(context.Manifest);
    }

    private sealed class Store : IArtifactStore
    {
        public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken) => new(new ArtifactStoreStatus(true));

        public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken) => new([]);

        public ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken) => new(new ArtifactStoreItem(reference, "a"));

        public ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken) => new(ArtifactStoreWriteResult.Conflicted(null));
    }

    private sealed class Exporter : IArtifactExporter
    {
        public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken) => new([]);
    }
}
