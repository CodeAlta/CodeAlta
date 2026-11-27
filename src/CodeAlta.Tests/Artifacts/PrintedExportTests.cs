using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The exports of a page that a browser prints: a PDF document and a PNG image.</summary>
[TestClass]
public sealed class PrintedExportTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [TestMethod]
    public async Task APage_IsPrintedAsAPdfAndAsAPicture_WithTheFilesItNames()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "artifact", "img")).Parent!.FullName;
        File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "index.html" }""");
        File.WriteAllText(Path.Combine(folder, "index.html"), """
            <!doctype html><html><head><title>Report</title><link rel="stylesheet" href="app.css"></head>
            <body><h1>Annual report</h1><img src="img/dot.png" alt="dot"><img src="https://example.com/remote.png" alt="remote"></body></html>
            """);
        File.WriteAllText(Path.Combine(folder, "app.css"), "body { background: #2d72d2; color: white }");
        File.WriteAllBytes(Path.Combine(folder, "img", "dot.png"), Png);
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.html" };
        Assert.IsNull(PrintedArtifactExporter.Pdf.Validate());
        Assert.IsNull(PrintedArtifactExporter.Png.Validate());
        Assert.IsTrue(PrintedArtifactExporter.Pdf.Handler.CanExport(new(folder, manifest)));
        // A page of Markdown is not printed by these formats.
        Assert.IsFalse(PrintedArtifactExporter.Pdf.Handler.CanExport(new(folder, manifest with { Entry = "index.md" })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await PrintedArtifactExporter.Png.Handler.ExportAsync(new(folder, manifest with { Entry = "index.md" }), new MemoryStream(), CancellationToken.None));

        using var pdf = new MemoryStream();
        IReadOnlyList<ArtifactProblem> losses;
        try
        {
            losses = await PrintedArtifactExporter.Pdf.Handler.ExportAsync(new(folder, manifest), pdf, CancellationToken.None);
        }
        catch (InvalidDataException none) when (none.Message.StartsWith("No Chromium browser", StringComparison.Ordinal))
        {
            Assert.Inconclusive("No Chromium browser is installed on this computer.");
            return;
        }

        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf.ToArray(), 0, 5));
        // A document with a page in it, not only the mark of one.
        // (A page of the document, not the list of its pages, which every PDF has.)
        StringAssert.Matches(Encoding.Latin1.GetString(pdf.ToArray()), new System.Text.RegularExpressions.Regex(@"/Type\s*/Page\b"));
        // What the page names on the web is not in the document, and is said.
        CollectionAssert.AreEqual(new[] { ("export.external", (string?)"https://example.com/remote.png") }, losses.Select(static loss => (loss.Code, loss.Path)).ToArray());

        using var png = new MemoryStream();
        await PrintedArtifactExporter.Png.Handler.ExportAsync(new(folder, manifest), png, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.ToArray().Take(8).ToArray());
        // The picture is the page as a browser draws it, with the files it names: on the background its style sheet gives it.
        using var picture = SkiaSharp.SKBitmap.Decode(png.ToArray());
        Assert.IsNotNull(picture, "The picture is one a program reads.");
        Assert.IsTrue(picture is { Width: >= 320, Height: >= 100 }, $"{picture.Width}x{picture.Height}");
        var corner = picture.GetPixel(picture.Width - 3, 2);
        Assert.IsTrue(Math.Abs(corner.Red - 0x2d) <= 3 && Math.Abs(corner.Green - 0x72) <= 3 && Math.Abs(corner.Blue - 0xd2) <= 3, $"The top right of the picture is {corner}, not the background of the page.");
    }
}
