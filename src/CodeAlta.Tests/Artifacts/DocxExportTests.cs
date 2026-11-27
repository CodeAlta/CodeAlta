using System.IO.Compression;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The export of a page as a Word document: what the document holds, and what the export says it lost.</summary>
[TestClass]
public sealed class DocxExportTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [TestMethod]
    public async Task APageOfMarkdown_IsWrittenAsAWordDocument_WithItsTextAndTheImagesOfTheArtifact()
    {
        using var temp = TestTempDirectory.Create();
        var outside = Path.Combine(temp.Path, "outside.png");
        File.WriteAllBytes(outside, Png);
        var folder = Artifact(temp.Path, "index.md", """
            # Quarterly results

            The **revenue** grew, see the [dashboard](https://example.com/dashboard).

            - First point
            - Second point

            | Region | Revenue |
            | --- | --- |
            | North | 12 |

            ![The trend](img/trend.png "Trend") ![On the web](https://example.com/web.png) ![Elsewhere](../outside.png) ![Missing](img/none.png)
            """, new() { ["img/trend.png"] = Png });
        var exporter = OfficeImoDocumentExporter.Contribution;
        Assert.IsNull(exporter.Validate());
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.md" };
        Assert.IsTrue(exporter.Handler.CanExport(new(folder, manifest)));

        using var written = new MemoryStream();
        var losses = await exporter.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);

        var (text, media) = Read(written);
        foreach (var expected in new[] { "Quarterly results", "revenue", "First point", "Second point", "Region", "North", "12" }) StringAssert.Contains(text, expected);
        Assert.AreEqual(1, media.Count, "The image of the artifact is in the document; the others are not: " + string.Join(", ", media));
        // An image of the web, one outside the artifact and one that is missing are not read: each is a loss of the export.
        var said = losses.Where(static loss => loss.Code is "export.external" or "export.missing").Select(static loss => (loss.Code, loss.Path)).ToArray();
        CollectionAssert.AreEquivalent(new (string, string?)[] { ("export.external", "https://example.com/web.png"), ("export.missing", "../outside.png"), ("export.missing", "img/none.png") }, said,
            string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Path + " " + loss.Message)));
    }

    [TestMethod]
    public async Task AnHtmlPage_IsWrittenAsAWordDocument_AndWhatItCannotKeepIsSaid()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Artifact(temp.Path, "index.html", """
            <!doctype html><html><head><title>Report</title><style>.grid { display: flex; border-radius: 4px }</style></head>
            <body><h1>Annual report</h1><p>Sales <strong>doubled</strong> this year.</p>
            <ul><li>Alpha</li><li>Beta</li></ul>
            <div class="grid"><img src="img/chart.png" alt="Chart"><img src="https://example.com/remote.png" alt="Remote"></div>
            <canvas id="plot"></canvas><script>document.title = "ran";</script></body></html>
            """, new() { ["img/chart.png"] = Png });
        var exporter = OfficeImoDocumentExporter.Contribution.Handler;
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.html" };

        using var written = new MemoryStream();
        var losses = await exporter.ExportAsync(new(folder, manifest), written, CancellationToken.None);

        var (text, media) = Read(written);
        foreach (var expected in new[] { "Annual report", "Sales", "doubled", "Alpha", "Beta" }) StringAssert.Contains(text, expected);
        Assert.IsFalse(text.Contains("document.title", StringComparison.Ordinal), "A script is not text of the document.");
        Assert.AreEqual(1, media.Count, "The image of the artifact is in the document, the one of the web is not: " + string.Join(", ", media));
        // The image of the web is said, and so is what a Word document does not keep of the page.
        Assert.IsTrue(losses.Any(static loss => loss is { Code: "export.external", Path: "https://example.com/remote.png" }), string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Path)));
        Assert.IsTrue(losses.Any(static loss => loss.Code == "export.lost"), "What the format does not keep is said.");
        Assert.IsTrue(losses.Count <= OfficeImoDocumentExporter.MaximumLosses + 8);

        // What is no page is not written.
        Assert.IsFalse(exporter.CanExport(new(folder, manifest with { Entry = "data.json" })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await exporter.ExportAsync(new(folder, manifest with { Entry = "data.json" }), new MemoryStream(), CancellationToken.None));
    }

    // The text of the body of a Word document, and the names of the images it holds.
    private static (string Text, IReadOnlyList<string> Media) Read(MemoryStream written)
    {
        written.Position = 0;
        using var zip = new ZipArchive(written, ZipArchiveMode.Read, leaveOpen: true);
        using var body = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), Encoding.UTF8);
        var xml = body.ReadToEnd();
        var text = new StringBuilder();
        foreach (System.Text.RegularExpressions.Match run in System.Text.RegularExpressions.Regex.Matches(xml, "<w:t(?: [^>]*)?>([^<]*)</w:t>")) text.Append(System.Net.WebUtility.HtmlDecode(run.Groups[1].Value)).Append(' ');
        // The images are parts of the package, in a folder `media`: at its root, or under `word`.
        return (text.ToString(), [.. zip.Entries.Where(static entry => entry.FullName.StartsWith("media/", StringComparison.Ordinal) || entry.FullName.Contains("/media/", StringComparison.Ordinal))
            .Select(static entry => entry.FullName)]);
    }

    private static string Artifact(string root, string entry, string content, Dictionary<string, byte[]> files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "artifact")).FullName;
        File.WriteAllText(Path.Combine(folder, "artifact.json"), $$"""{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "{{entry}}" }""");
        File.WriteAllText(Path.Combine(folder, entry), content);
        foreach (var (path, bytes) in files)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        return folder;
    }
}
