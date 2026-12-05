using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class PageArtifactTypeTests
{
    private static readonly ArtifactManifest Manifest = new() { Id = "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", Type = "page", Card = new ArtifactCard { Title = "Q4 <Metrics>" } };

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => Directory.CreateDirectory(_folder = Path.Combine(Path.GetTempPath(), "codealta-artifact-page-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void ThePage_IsAValidType_ThatThePluginBrings()
    {
        Assert.IsNull(PageArtifactType.Contribution.Validate());
        Assert.AreEqual("page", PageArtifactType.Contribution.Command);
        Assert.AreEqual("artifact-page", PageArtifactType.Contribution.AgentPromptName);
        CollectionAssert.AreEqual(new[] { "write-file", "delete-file", "set-entry", "set-tweaks" }, PageArtifactType.Contribution.Handler.Operations.Select(static operation => operation.Name).ToArray());
        foreach (var operation in PageArtifactType.Contribution.Handler.Operations) JsonDocument.Parse(operation.InputSchema!).Dispose();
        Assert.AreSame(PageArtifactType.Contribution, new ArtifactsPlugin().GetArtifactTypes().Single());
    }

    [TestMethod]
    public async Task ANewPage_StartsWithItsTitle_OrWithWhatItsCallerGives()
    {
        var type = PageArtifactType.Contribution.Handler;

        var manifest = await type.CreateAsync(new ArtifactCreateContext(_folder, Manifest), CancellationToken.None);
        Assert.AreEqual("index.html", manifest.Entry);
        var html = File.ReadAllText(Path.Combine(_folder, "index.html"));
        Assert.Contains("<h1>Q4 &lt;Metrics&gt;</h1>", html);
        // It follows the theme of who opens it, as the skill asks of a page.
        Assert.Contains("color-scheme: light dark", html);
        // (The theme of the window that shows it comes before the one of the system.)
        Assert.Contains(":root[data-codealta-theme=\"dark\"] { color-scheme: dark; }", html);
        Assert.IsFalse(File.ReadAllBytes(Path.Combine(_folder, "index.html")).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), "A page has no byte order mark.");

        var markdown = await type.CreateAsync(new ArtifactCreateContext(_folder, Manifest) { Input = Json("""{ "format": "markdown", "content": "# Notes\n" }""") }, CancellationToken.None);
        Assert.AreEqual("index.md", markdown.Entry);
        Assert.AreEqual("# Notes\n", File.ReadAllText(Path.Combine(_folder, "index.md")));

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await type.CreateAsync(new ArtifactCreateContext(_folder, Manifest) { Input = Json("""{ "format": "pdf" }""") }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await type.CreateAsync(new ArtifactCreateContext(_folder, Manifest) { Input = Json("[]") }, CancellationToken.None));

        File.WriteAllText(Path.Combine(_folder, "artifact.json"), "{}");
        var description = await type.DescribeAsync(new ArtifactTypeContext(_folder, manifest), CancellationToken.None);
        Assert.Contains("opens on `index.html`", description!);
        Assert.Contains("- `index.md` (8 bytes)", description!);
        Assert.DoesNotContain("artifact.json", description!, "What the core keeps is not a file of the page.");
    }

    [TestMethod]
    public async Task TheOperationsOfAPage_WriteAndRemoveItsFiles_AndChangeWhatOpens()
    {
        var manifest = Manifest with { Entry = "index.html" };
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<p>Page</p>");

        var written = await RunAsync("write-file", manifest, """{ "path": "assets/data/q4.json", "content": "{ \"total\": 4 }" }""");
        CollectionAssert.AreEqual(new[] { "assets/data/q4.json" }, written.Changed.ToArray());
        Assert.IsNull(written.Manifest, "A file of the page changes no manifest.");
        Assert.AreEqual("{ \"total\": 4 }", File.ReadAllText(Path.Combine(_folder, "assets", "data", "q4.json")));

        await RunAsync("write-file", manifest, """{ "path": "assets/logo.bin", "contentBase64": "AAEC/w==" }""");
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 255 }, File.ReadAllBytes(Path.Combine(_folder, "assets", "logo.bin")));
        await RunAsync("write-file", manifest, """{ "path": "report.html", "content": "<p>Report</p>" }""");

        var entry = await RunAsync("set-entry", manifest, """{ "path": "report.html" }""");
        Assert.AreEqual("report.html", entry.Manifest!.Entry);
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await RunAsync("set-entry", manifest, """{ "path": "missing.html" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("set-entry", manifest, """{ "path": "assets/logo.bin" }"""));

        var removed = await RunAsync("delete-file", manifest, """{ "path": "assets/logo.bin" }""");
        CollectionAssert.AreEqual(new[] { "assets/logo.bin" }, removed.Changed.ToArray());
        Assert.IsFalse(File.Exists(Path.Combine(_folder, "assets", "logo.bin")));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await RunAsync("delete-file", manifest, """{ "path": "assets/logo.bin" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("delete-file", manifest, """{ "path": "index.html" }"""));

        var tweaks = await RunAsync("set-tweaks", manifest, """{ "tweaks": [{ "id": "accent", "label": "Accent", "kind": "color", "default": "#2d72d2" }, { "id": "density", "label": "Density", "kind": "number", "default": 2, "min": 1, "max": 3, "step": 1 }] }""");
        Assert.HasCount(2, tweaks.Manifest!.Tweaks!);
        Assert.AreEqual("#2d72d2", tweaks.Manifest.Tweaks![0].Default!.Value.GetString());
        Assert.AreEqual(3, tweaks.Manifest.Tweaks[1].Max);
        Assert.AreEqual(ArtifactManifestState.Current, ArtifactManifestFile.Read(ArtifactManifestFile.Write(tweaks.Manifest)).State, "What an operation gives back is a manifest the host can write.");
    }

    [TestMethod]
    [DataRow("../outside.txt", DisplayName = "a path that leaves the artifact")]
    [DataRow("/etc/passwd", DisplayName = "a rooted path")]
    [DataRow("artifact.json", DisplayName = "the manifest")]
    [DataRow("plugin/plugin.cs", DisplayName = "the code of the artifact")]
    [DataRow("review/comments.json", DisplayName = "the review record")]
    [DataRow("card/banner.webp", DisplayName = "the card")]
    [DataRow("vendor/echarts@6/echarts.js", DisplayName = "a vendored library")]
    [DataRow("AGENTS.md", DisplayName = "instructions for an agent")]
    [DataRow("assets/.env", DisplayName = "secrets")]
    [DataRow("tools/run.sh", DisplayName = "a program")]
    [DataRow(".git/hooks/pre-commit", DisplayName = "a hook of git")]
    public async Task AnOperationOfAPage_WritesOnlyItsOwnFiles(string path)
    {
        var manifest = Manifest with { Entry = "index.html" };
        var input = JsonSerializer.Serialize(path);

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("write-file", manifest, $$"""{ "path": {{input}}, "content": "x" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("delete-file", manifest, $$"""{ "path": {{input}} }"""));
        Assert.IsEmpty(Directory.GetFileSystemEntries(_folder), "Nothing is written for a path that is refused.");
    }

    [TestMethod]
    public async Task AnOperationOfAPage_NeverWritesThroughALinkThatLeavesTheArtifact()
    {
        if (!TestLinks.CanCreateSymbolicLinks) Assert.Inconclusive("This process cannot create symbolic links.");
        var outside = Directory.CreateDirectory(_folder + "-outside").FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "assets"), outside);
            var manifest = Manifest with { Entry = "index.html" };

            await Assert.ThrowsExactlyAsync<IOException>(async () => await RunAsync("write-file", manifest, """{ "path": "assets/planted.txt", "content": "x" }"""));
            Assert.IsEmpty(Directory.GetFileSystemEntries(outside));

            File.WriteAllText(Path.Combine(outside, "theirs.txt"), "not of the artifact");
            await Assert.ThrowsExactlyAsync<IOException>(async () => await RunAsync("delete-file", manifest, """{ "path": "assets/theirs.txt" }"""));
            Assert.IsTrue(File.Exists(Path.Combine(outside, "theirs.txt")));
        }
        finally
        {
            Directory.Delete(Path.Combine(_folder, "assets"));
            Directory.Delete(outside, recursive: true);
        }
    }

    [TestMethod]
    public async Task AFileWrittenFromNothingOrFromBoth_OrFromWhatIsNotBase64_IsRefused()
    {
        var manifest = Manifest with { Entry = "index.html" };

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("write-file", manifest, """{ "path": "a.txt" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("write-file", manifest, """{ "path": "a.txt", "content": "x", "contentBase64": "eA==" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("write-file", manifest, """{ "path": "a.txt", "contentBase64": "not base64!" }"""));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await RunAsync("set-tweaks", manifest, """{ "tweaks": "none" }"""));
    }

    private ValueTask<ArtifactOperationResult> RunAsync(string operation, ArtifactManifest manifest, string input)
        => PageArtifactType.Contribution.Handler.Operations.Single(candidate => candidate.Name == operation).Handler(new ArtifactOperationContext(_folder, manifest, Json(input)), CancellationToken.None);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
