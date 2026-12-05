using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// A type of artifact that is not built in, written by a person as a plugin of their own and compiled from its source
/// by the plugin runtime of a real host: what the core carries without knowing it.
/// </summary>
[TestClass]
public sealed class ArtifactTypeFromSourceTests
{
    // The plugin as its author writes it, in `~/.alta/plugins/acme-board/plugin.cs`: a board of cards, with files of its
    // own beside the page (`board.json`, a folder of cards) and one operation.
    private const string PluginSource = """
        using System.Text.Json;
        using CodeAlta.Artifacts;
        using CodeAlta.Plugins.Abstractions;

        [Plugin("acme-board", DisplayName = "Acme boards", Description = "Brings the board, a type of artifact.")]
        public sealed class BoardPlugin : PluginBase
        {
            public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() =>
            [
                new ArtifactTypeContribution { Id = "acme.board", DisplayName = "Board", Description = "A board of cards.", Icon = "panel-top", Color = "#8f3f71", Handler = new BoardType() },
            ];
        }

        public sealed class BoardType : IArtifactType
        {
            public IReadOnlyList<ArtifactOperation> Operations { get; } =
            [
                new ArtifactOperation { Name = "add-card", Description = "Adds a card to the board.", Handler = AddCardAsync },
            ];

            public async ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
            {
                Directory.CreateDirectory(Path.Combine(context.Folder, "cards"));
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "index.html"), "<!doctype html><title>Board</title><ul id=\"cards\"></ul>", cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "board.json"), "{ \"cards\": 1 }", cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "cards", "01.json"), "{ \"title\": \"First\" }", cancellationToken);
                return context.Manifest with { Entry = "index.html" };
            }

            public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
                => new(File.Exists(Path.Combine(context.Folder, "board.json")) ? [] : [new ArtifactProblem("board.missing", "The board has no `board.json`.", "board.json")]);

            private static async ValueTask<ArtifactOperationResult> AddCardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
            {
                var title = context.Input is { ValueKind: JsonValueKind.Object } input && input.TryGetProperty("title", out var given) ? given.GetString() : null;
                var count = Directory.GetFiles(Path.Combine(context.Folder, "cards")).Length + 1;
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "cards", $"{count:00}.json"), $"{{ \"title\": \"{JsonEncodedText.Encode(title ?? "Untitled")}\" }}", cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(context.Folder, "board.json"), $"{{ \"cards\": {count} }}", cancellationToken);
                return new ArtifactOperationResult { Changed = [$"cards/{count:00}.json", "board.json"] };
            }
        }
        """;

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task ATypeAPersonWrote_IsCompiledFromItsSource_AndItsArtifactTravelsWhereThePluginIsNot()
    {
        using var temp = TestTempDirectory.Create();
        var home = Path.Combine(temp.Path, "home");
        var projectRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(home, "plugins", "acme-board"));
        await File.WriteAllTextAsync(Path.Combine(home, "plugins", "acme-board", "plugin.cs"), PluginSource);
        var zip = Path.Combine(temp.Path, "out", "roadmap.alta-artifact.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        string revision;
        var folder = Path.Combine(projectRoot, "artifacts", "roadmap");

        // The host builds the plugin of the user as it builds any, and the type it brings is one of the types.
        await using (var host = await CodeAltaHost.CreateAsync(Options(home, projectRoot), CancellationToken.None))
        {
            if (host.Artifacts.GetTypes(projectRoot).All(static type => type.Contribution.Id != "acme.board"))
            {
                var said = string.Join(Environment.NewLine, host.PluginRuntime.Diagnostics.Select(static diagnostic => diagnostic.Message));
                if (said.Contains("The project file could not be loaded", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Inconclusive("The installed .NET SDK did not accept `dotnet build plugin.cs` file-based builds in this environment.");
                }

                Assert.Fail("The plugin of the user did not bring its type: " + said);
            }

            // An artifact of that type: the files of the type at the root of the artifact, beside the manifest of the core.
            var created = await host.Artifacts.CreateAsync(new ArtifactCreateRequest { Folder = folder, Type = "acme.board", Title = "Roadmap" }, CancellationToken.None);
            Assert.AreEqual("acme.board", created.Type!.Contribution.Id);
            CollectionAssert.AreEquivalent(new[] { "artifact.json", "board.json", "cards", "index.html" }, Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).ToArray());
            // Its operation, through the one path of every change; what the type checks is part of the check of the artifact.
            var added = await host.Artifacts.RunOperationAsync(folder, "add-card", JsonSerializer.SerializeToElement(new { title = "Ship the release" }), created.Revision, projectRoot, CancellationToken.None);
            CollectionAssert.AreEquivalent(new[] { "cards/02.json", "board.json" }, added.Changed.ToArray());
            Assert.AreEqual("{ \"title\": \"Ship the release\" }", await File.ReadAllTextAsync(Path.Combine(folder, "cards", "02.json")));
            Assert.IsTrue((await host.Artifacts.CheckAsync(folder, projectRoot, CancellationToken.None)).IsValid);
            File.Move(Path.Combine(folder, "board.json"), Path.Combine(folder, "board.kept"));
            Assert.IsTrue((await host.Artifacts.CheckAsync(folder, projectRoot, CancellationToken.None)).Problems.Any(static problem => problem.Code == "board.missing"));
            File.Move(Path.Combine(folder, "board.kept"), Path.Combine(folder, "board.json"));

            // It leaves as any artifact does.
            Assert.AreEqual(zip, (await host.Artifacts.PackAsync(folder, zip, includeReview: false, consent: null, CancellationToken.None)).Path);
            revision = added.Revision;
        }

        // On a CodeAlta that does not have the plugin, the artifact is installed, kept byte for byte, and leaves again
        // as the same zip: nothing of a type the core does not know is lost on the way.
        var elsewhere = Directory.CreateDirectory(Path.Combine(temp.Path, "elsewhere")).FullName;
        await using var plain = await CodeAltaHost.CreateAsync(Options(Path.Combine(temp.Path, "another-home"), elsewhere), CancellationToken.None);
        Assert.IsTrue(plain.Artifacts.GetTypes(elsewhere).All(static type => type.Contribution.Id != "acme.board"));
        var copy = Path.Combine(elsewhere, ".alta", "artifacts", "roadmap");
        var installed = await plain.Artifacts.InstallAsync(zip, copy, CancellationToken.None);
        Assert.AreEqual((revision, (ArtifactTypeRegistration?)null, "acme.board"), (installed.Revision, installed.Type, installed.Manifest.Manifest!.Type));
        foreach (var file in new[] { "artifact.json", "board.json", "index.html", Path.Combine("cards", "01.json"), Path.Combine("cards", "02.json") })
        {
            CollectionAssert.AreEqual(await File.ReadAllBytesAsync(Path.Combine(folder, file)), await File.ReadAllBytesAsync(Path.Combine(copy, file)), file);
        }

        var again = Path.Combine(temp.Path, "out", "again.alta-artifact.zip");
        await plain.Artifacts.PackAsync(copy, again, includeReview: false, consent: null, CancellationToken.None);
        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(zip), await File.ReadAllBytesAsync(again), "The same artifact is the same zip, with its type or without.");
        // What only its type can do is refused there, and said.
        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await plain.Artifacts.RunOperationAsync(copy, "add-card", null, null, elsewhere, CancellationToken.None));
        StringAssert.Contains(refused.Message, "No running plugin brings the type `acme.board`");
    }

    private static CodeAltaHostOptions Options(string home, string projectRoot) => new()
    {
        GlobalRoot = home,
        CurrentProjectPath = projectRoot,
        IsHeadless = true,
        HasInteractiveUi = false,
        RawArguments = ["--headless"],
        PluginBuiltIns =
        [
            new CodeAlta.Plugins.BuiltInPluginDefinition { Id = ArtifactsPlugin.Id, DisplayName = "Artifacts", PluginType = typeof(ArtifactsPlugin), Factory = static () => new ArtifactsPlugin() },
        ],
    };
}
