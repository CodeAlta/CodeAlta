using System.IO.Compression;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides.Compile;
using OfficeIMO.Markdown;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The export of a page as a Word document: what the document holds, and what the export says it lost.</summary>
[TestClass]
public sealed class DocxExportTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
    // Another image, of other bytes.
    private static readonly byte[] Logo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");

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

            An image named through a label: ![The logo][logo], and a link that is none: [the site][site].

            [logo]: img/logo.png "Logo"
            [site]: https://example.com/

            ```markdown
            ![An example](img/trend.png)
            ```

            Inline code stays: `![Not an image](img/trend.png)`.

            Images of another computer or of a disk: ![Share](\\attacker.example\share\a.png) ![Disk](file:///etc/hosts) ![Rooted](/etc/hosts) ![Labelled][unc]

            [unc]: \\attacker.example\share\b.png
            """, new() { ["img/trend.png"] = Png, ["img/logo.png"] = Logo });
        var exporter = OfficeImoDocumentExporter.Contribution;
        Assert.IsNull(exporter.Validate());
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.md" };
        Assert.IsTrue(exporter.Handler.CanExport(new(folder, manifest)));

        using var written = new MemoryStream();
        var losses = await exporter.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);

        var (text, media, _) = Read(written);
        foreach (var expected in new[] { "Quarterly results", "revenue", "First point", "Second point", "Region", "North", "12" }) StringAssert.Contains(text, expected);
        Assert.AreEqual(2, media.Count, "The two images of the artifact the page shows are in the document; the others are not: " + string.Join(", ", media.Keys));
        // The images of the document are the files of the artifact, byte for byte.
        CollectionAssert.AreEquivalent(new[] { Convert.ToBase64String(Png), Convert.ToBase64String(Logo) }, media.Values.Select(Convert.ToBase64String).ToArray());
        // What a block or a span of code holds is text, as it was written.
        StringAssert.Contains(text, "![An example](img/trend.png)");
        StringAssert.Contains(text, "![Not an image](img/trend.png)");
        Assert.IsFalse(text.Contains("base64", StringComparison.Ordinal));
        // An image of the web, one outside the artifact and one that is missing are not read: each is a loss of the export.
        var said = losses.Where(static loss => loss.Code is "export.external" or "export.missing").Select(static loss => (loss.Code, loss.Path)).ToArray();
        CollectionAssert.AreEquivalent(new (string, string?)[]
        {
            ("export.external", "https://example.com/web.png"), ("export.missing", "../outside.png"), ("export.missing", "img/none.png"),
            // (An address is said as the reader of the page gives it: a backslash before a backslash is one.)
            ("export.external", "\\attacker.example\\share\\a.png"), ("export.external", "file:///etc/hosts"), ("export.missing", "/etc/hosts"), ("export.external", "\\attacker.example\\share\\b.png"),
        }, said, string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Path + " " + loss.Message)));
        // An image that is not written in is the text that stood for it: the converter is given no address of it, so it
        // looks for no file, says nothing of one, and names no folder of this computer.
        foreach (var shown in new[] { "On the web", "Elsewhere", "Missing", "Share", "Disk", "Rooted", "Labelled" }) StringAssert.Contains(text, shown);
        Assert.IsFalse(losses.Any(loss => loss.Message.Contains(temp.Path, StringComparison.OrdinalIgnoreCase) || loss.Message.Contains(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase)
            || loss.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)), string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Message)));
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

        var (text, media, relationships) = Read(written);
        foreach (var expected in new[] { "Annual report", "Sales", "doubled", "Alpha", "Beta" }) StringAssert.Contains(text, expected);
        Assert.IsFalse(text.Contains("document.title", StringComparison.Ordinal), "A script is not text of the document.");
        Assert.AreEqual(1, media.Count, "The image of the artifact is in the document, the one of the web is not: " + string.Join(", ", media.Keys));
        CollectionAssert.AreEqual(Png, media.Values.Single());
        // The image of the web is said, and so is what a Word document does not keep of the page.
        Assert.IsTrue(losses.Any(static loss => loss is { Code: "export.external", Path: "https://example.com/remote.png" }), string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Path)));
        // What the format does not keep is said, each kind once, under a code of its own and with no path that is none.
        var lost = losses.Where(static loss => loss.Code.StartsWith("export.docx.", StringComparison.Ordinal)).ToArray();
        Assert.IsTrue(lost.Length > 0 && lost.All(static loss => loss.Path is null) && lost.Select(static loss => loss.Code).Distinct().Count() == lost.Length,
            string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Path)));
        Assert.IsTrue(losses.Count <= OfficeImoDocumentExporter.MaximumLosses);
        // Nothing of the document is kept outside it: no part of the package names an address of the web for an image.
        Assert.IsFalse(relationships.Contains("example.com/remote.png", StringComparison.Ordinal), relationships);

        // What is no page is not written.
        Assert.IsFalse(exporter.CanExport(new(folder, manifest with { Entry = "data.json" })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await exporter.ExportAsync(new(folder, manifest with { Entry = "data.json" }), new MemoryStream(), CancellationToken.None));
    }

    [TestMethod]
    public void TheImagesOfAPage_AreChangedInWhatTheConverterReads_AndNoAddressOfAnImageIsLeftInIt()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Artifact(temp.Path, "notes.md", string.Empty, new() { ["img/trend.png"] = Png, ["img/my image.png"] = Logo });
        // Each a way to write an image that a reading of the text line by line gets wrong, or that names another computer or a disk.
        var text = string.Join("\n\n",
            @"!![](missing.png)[label](\\attacker.example\share\seam.png)",
            "![two\nlines](\\\\attacker.example\\share\\lines.png)",
            "![address on the next line](\n\\\\attacker.example\\share\\next.png)",
            @"![a [nested] text](\\attacker.example\share\nested.png)",
            @"![an escaped \] bracket](\\attacker.example\share\escaped.png)",
            "> ![in a quote][quoted]\n>\n> [quoted]: //attacker.example/quoted.png",
            "[![linked](file:///etc/hosts)](https://example.com/away)",
            "![entities](&#47;&#47;attacker.example/entities.png)",
            "| a |\n| --- |\n| ![in a cell](C:\\x\\cell.png) |",
            "- ![in an item](https://example.com/item.png)",
            "---\nx: |\n  ```\n---\n\n![after a fence that is none](\\\\attacker.example\\share\\front.png)",
            "![kept](../img/trend.png) and [![kept too](<../img/my image.png>)](https://example.com/linked) with the text of their line");
        using var page = MarkdownDocument.Parse(text, new MarkdownLoadOptions { StandaloneImageBlocks = false });
        static bool IsImage(MarkdownObject node) => node is ImageBlock or ImageInline or ImageLinkInline;
        Assert.IsTrue(page.Descendants().Count(IsImage) >= 12, "The reader of the converter takes each of them for an image.");
        var losses = new List<ArtifactProblem>();

        MarkdownImages.Embed(page, folder, "pages/notes.md", OfficeImoDocumentExporter.MaximumImageCharacters, losses.Add);

        // What the converter is given: the two images of the artifact, with their data, and no other image at all.
        Assert.IsFalse(page.Descendants().Any(MarkdownImages.Unembedded));
        CollectionAssert.AreEqual(new[] { "data:image/png;base64," + Convert.ToBase64String(Png), "data:image/png;base64," + Convert.ToBase64String(Logo) },
            page.Descendants().Where(IsImage).Select(static node => ((ImageInline)node).Src).ToArray());
        // The others are said, each with the address the reader gave it, and the link of an image that is one.
        var said = losses.Select(static loss => (loss.Code, loss.Path)).ToArray();
        foreach (var expected in new (string, string?)[]
                 {
                     ("export.missing", "missing.png"), ("export.external", "\\attacker.example\\share\\lines.png"), ("export.external", "\\attacker.example\\share\\next.png"),
                     ("export.external", "\\attacker.example\\share\\nested.png"), ("export.external", "\\attacker.example\\share\\escaped.png"), ("export.external", "//attacker.example/quoted.png"),
                     ("export.external", "file:///etc/hosts"), ("export.external", "//attacker.example/entities.png"), ("export.external", "C:\\x\\cell.png"),
                     ("export.external", "https://example.com/item.png"), ("export.external", "\\attacker.example\\share\\front.png"), ("export.docx.image-link", "https://example.com/linked"),
                 })
        {
            CollectionAssert.Contains(said, expected, string.Join(" | ", said));
        }

        // An image that is none becomes text in what was read: the link that follows it stays a link, which no writing
        // of the text again can make an image of.
        Assert.IsTrue(page.Descendants().OfType<LinkInline>().Any(static link => link.Text == "label"));
    }

    [TestMethod]
    public async Task EachUseOfAnImage_IsCounted_AlsoOneThePageHoldsAsData_AndAPageWithAnImageLeftIsNotConverted()
    {
        using var temp = TestTempDirectory.Create();
        var data = "data:image/png;base64," + Convert.ToBase64String(Png);
        // One image the page holds as data, shown five times through its label.
        var text = string.Concat(Enumerable.Range(0, 5).Select(static index => $"Use {index}: ![shown {index}][dot]\n\n")) + $"[dot]: {data}\n";
        var folder = Artifact(temp.Path, "index.md", text, []);
        using var page = MarkdownDocument.Parse(text, new MarkdownLoadOptions { StandaloneImageBlocks = false });
        var losses = new List<ArtifactProblem>();

        // Room for two uses of the image, not for five.
        MarkdownImages.Embed(page, folder, "index.md", (data.Length * 2) + 10, losses.Add);

        Assert.AreEqual(2, page.Descendants().OfType<ImageInline>().Count());
        Assert.AreEqual(3, losses.Count(static loss => loss.Code == "export.tooLarge"));
        var markdown = page.ToMarkdown();
        foreach (var shown in new[] { "shown 2", "shown 3", "shown 4" }) StringAssert.Contains(markdown, shown);

        // The whole export of the page: the image is in the document, and the text of the page is whole.
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.md" };
        using var written = new MemoryStream();
        await OfficeImoDocumentExporter.Contribution.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);
        var (body, media, _) = Read(written);
        Assert.IsTrue(media.Count >= 1 && media.Values.All(static bytes => bytes.AsSpan().SequenceEqual(Png)), string.Join(", ", media.Keys));
        // (The text of a document is read here run by run, with a space between two runs.)
        foreach (var index in Enumerable.Range(0, 5)) StringAssert.Contains(body.Replace(" ", string.Empty, StringComparison.Ordinal), $"Use{index}:");
    }

    [TestMethod]
    public async Task CodeAltaPresentation_ExportsToWord_WithAllSlidesVisibleAndNoSurfaceLimitCrash()
    {
        var presentationFolder = FindBundledSampleFolder("codealta-presentation");
        using var temp = TestTempDirectory.Create();
        var workFolder = Path.Combine(temp.Path, "codealta-presentation");
        CopyDirectory(presentationFolder, workFolder);
        SlidesCompiler.Compile(workFolder, writeOutputs: true);

        var read = ArtifactService.ReadManifest(workFolder);
        Assert.AreEqual(ArtifactManifestState.Current, read.State);
        var manifest = read.Manifest!;

        using var written = new MemoryStream();
        var losses = await OfficeImoDocumentExporter.Contribution.Handler.ExportAsync(new(workFolder, manifest), written, CancellationToken.None);

        Assert.IsTrue(written.Length > 0);
        Assert.IsTrue(losses.Count <= OfficeImoDocumentExporter.MaximumLosses);
        Assert.IsFalse(losses.Any(static loss => loss.Code == "export.docx.layout-simplified"),
            "HighFidelityPrint paged projection should export the presentation without falling back to simplified layout.");
        var (text, media, _) = Read(written);
        // Print media context activates all slides (not just slide 1 with data-active="true"):
        StringAssert.Contains(text, "Your agents. One workspace.");
        StringAssert.Contains(text, "CodeAlta at a glance");
        StringAssert.Contains(text, "Your next idea starts here.");
        Assert.IsTrue(media.Count > 0, "Embedded presentation images should be included in the Word document.");
    }

    [TestMethod]
    public async Task OversizedPageHtml_ExceedingRendererSurfaceBounds_FallsBackToSemanticWordFlow()
    {
        using var temp = TestTempDirectory.Create();
        // An oversized @page geometry with positioned content triggers OfficeIMO's 32768px surface cap in paged mode.
        var html = """
            <!doctype html>
            <html><head><style>
              @page { size: 40000px 40000px; }
              .giant { position: absolute; top: 0; left: 0; width: 600px; height: 200px; }
            </style></head>
            <body>
              <h1>Oversized Report</h1>
              <div class="giant"><p>Positioned content on an oversized page.</p></div>
              <p>Final summary paragraph.</p>
            </body></html>
            """;
        var folder = Artifact(temp.Path, "index.html", html, []);
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.html" };

        using var written = new MemoryStream();
        var losses = await OfficeImoDocumentExporter.Contribution.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);

        Assert.IsTrue(written.Length > 0);
        Assert.IsTrue(losses.Any(static loss => loss.Code == "export.docx.layout-simplified"),
            "Expected fallback diagnostic when paged layout projection exceeds renderer surface bounds: "
            + string.Join(" | ", losses.Select(static loss => loss.Code + " " + loss.Message)));
        var (text, _, _) = Read(written);
        StringAssert.Contains(text, "Oversized Report");
        StringAssert.Contains(text, "Final summary paragraph.");
        Assert.IsTrue(losses.Count <= OfficeImoDocumentExporter.MaximumLosses);
    }

    private static string FindBundledSampleFolder(string sampleName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CodeAlta.Catalog", "BuiltinSkills", "artifact-slides", "samples", sampleName);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate bundled sample `{sampleName}` from `{AppContext.BaseDirectory}`.");
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, "generated", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectory(dir, Path.Combine(destinationDir, name));
        }
    }

    // The text of the body of a Word document, the images it holds, and what its body names outside itself.
    private static (string Text, IReadOnlyDictionary<string, byte[]> Media, string Relationships) Read(MemoryStream written)
    {
        written.Position = 0;
        using var zip = new ZipArchive(written, ZipArchiveMode.Read, leaveOpen: true);
        using var body = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), Encoding.UTF8);
        var xml = body.ReadToEnd();
        var text = new StringBuilder();
        foreach (System.Text.RegularExpressions.Match run in System.Text.RegularExpressions.Regex.Matches(xml, "<w:t(?: [^>]*)?>([^<]*)</w:t>")) text.Append(System.Net.WebUtility.HtmlDecode(run.Groups[1].Value)).Append(' ');
        // The images are parts of the package, in a folder `media`: at its root, or under `word`.
        var media = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(static entry => entry.FullName.StartsWith("media/", StringComparison.Ordinal) || entry.FullName.Contains("/media/", StringComparison.Ordinal)))
        {
            using var part = entry.Open();
            using var copy = new MemoryStream();
            part.CopyTo(copy);
            media[entry.FullName] = copy.ToArray();
        }

        using var named = new StreamReader(zip.GetEntry("word/_rels/document.xml.rels")!.Open(), Encoding.UTF8);
        return (text.ToString(), media, named.ReadToEnd());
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
