using System.IO.Compression;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugins.Abstractions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// Verifies the unified <see cref="IArtifactDocumentSource"/> contract and shared <c>docx</c>/<c>pptx</c>/<c>pdf</c>
/// export engine across custom third-party plugin artifact types, generic <c>page</c> artifacts (HTML and Markdown),
/// and built-in <c>slides</c> decks.
/// </summary>
[TestClass]
public sealed class UnifiedDocumentExportTests
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-unified-export-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ArtifactService CreateService(params ArtifactTypeRegistration[] extraTypes) => new(new ArtifactServiceOptions
    {
        Types = () =>
        [
            new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
            new(SlidesArtifactType.Contribution, SlidesPlugin.Id),
            .. extraTypes,
        ],
        Exporters = static () =>
        [
            .. new ArtifactsPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, ArtifactsPlugin.Id)),
            .. new SlidesPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, SlidesPlugin.Id)),
        ],
    });

    [TestMethod]
    public async Task CustomPluginType_ImplementingIArtifactDocumentSource_GetsDocxPptxPdfWithoutOpenXmlCode()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var customType = new FakeBoardArtifactType(omitPptx: false);
        var service = CreateService(new ArtifactTypeRegistration(customType.Contribution, "acme.boards"));

        var exporters = service.GetExporters(projectPath: null, typeId: customType.Contribution.Id);
        var docx = exporters.Single(e => e.Contribution.Id == "docx");
        var pptx = exporters.Single(e => e.Contribution.Id == "pptx");
        var pdf = exporters.Single(e => e.Contribution.Id == "pdf");

        Assert.AreEqual(ArtifactsPlugin.Id, docx.PluginId);
        Assert.AreEqual(ArtifactsPlugin.Id, pptx.PluginId);
        Assert.AreEqual(ArtifactsPlugin.Id, pdf.PluginId);
        Assert.AreEqual("Word document (Acme Board)", docx.Contribution.DisplayName);
        Assert.AreEqual("PowerPoint (Acme Board)", pptx.Contribution.DisplayName);
        Assert.AreEqual("PDF (Acme Board)", pdf.Contribution.DisplayName);

        var folder = Path.Combine(_root, "acme-board");
        await service.CreateAsync(new() { Folder = folder, Type = customType.Contribution.Id, Title = "Q4 Board" }, CancellationToken.None);

        var docxOut = Path.Combine(_root, "board.docx");
        var pptxOut = Path.Combine(_root, "board.pptx");
        var pdfOut = Path.Combine(_root, "board.pdf");

        await service.ExportAsync(folder, "docx", docxOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pptx", pptxOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pdf", pdfOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);

        // Validate Office 2021 OpenXML schemas on both DOCX and PPTX, and verify %PDF- signature.
        using (var wordDoc = WordprocessingDocument.Open(docxOut, isEditable: false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(wordDoc).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(10).Select(static e => $"{e.Part?.Uri}: {e.Description}")));
            var docXml = wordDoc.MainDocumentPart!.Document!.OuterXml;
            StringAssert.Contains(docXml, "Acme Board Page 1");
            StringAssert.Contains(docXml, "Acme Board Page 2");
        }

        using (var presDoc = PresentationDocument.Open(pptxOut, isEditable: false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(presDoc).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(10).Select(static e => $"{e.Part?.Uri}: {e.Description}")));
            Assert.AreEqual(2, presDoc.PresentationPart!.SlideParts.Count(), "Expected 2 slides for 2 canvas pages.");
        }

        var pdfBytes = File.ReadAllBytes(pdfOut);
        Assert.IsGreaterThan(200, pdfBytes.Length);
        StringAssert.StartsWith(Encoding.ASCII.GetString(pdfBytes, 0, 5), "%PDF-");
    }

    [TestMethod]
    public void CustomPluginType_DescribeReturningNull_OmitsThatFormatFromExporters()
    {
        var customType = new FakeBoardArtifactType(omitPptx: true);
        var service = CreateService(new ArtifactTypeRegistration(customType.Contribution, "acme.boards"));

        var exporters = service.GetExporters(projectPath: null, typeId: customType.Contribution.Id);
        Assert.IsTrue(exporters.Any(e => e.Contribution.Id == "docx"), "docx should still be offered.");
        Assert.IsTrue(exporters.Any(e => e.Contribution.Id == "pdf"), "pdf should still be offered.");
        Assert.IsFalse(exporters.Any(e => e.Contribution.Id == "pptx"), "pptx must be omitted when Describe(Pptx) returns null.");
    }

    [TestMethod]
    public async Task GenericMarkdownPage_ExportsToDocxPdfAndPptxOutOfTheBox()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var service = CreateService();
        var folder = Path.Combine(_root, "md-report");
        await service.CreateAsync(new() { Folder = folder, Type = PageArtifactType.TypeId, Title = "Markdown Report" }, CancellationToken.None);
        File.WriteAllText(Path.Combine(folder, "index.md"), "# Executive Brief\n\nThis **Markdown** report exports to Word, PDF, and PowerPoint.\n\n- Revenue up 24%\n- Latency down 38%\n", Utf8);
        var manifestPath = Path.Combine(folder, ArtifactManifest.FileName);
        var manifestJson = File.ReadAllText(manifestPath, Utf8).Replace("\"index.html\"", "\"index.md\"", StringComparison.Ordinal);
        File.WriteAllText(manifestPath, manifestJson, Utf8);

        var docxOut = Path.Combine(_root, "report.docx");
        var pdfOut = Path.Combine(_root, "report.pdf");
        var pptxOut = Path.Combine(_root, "report.pptx");

        await service.ExportAsync(folder, "docx", docxOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pdf", pdfOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pptx", pptxOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);

        Assert.IsTrue(File.Exists(docxOut) && new FileInfo(docxOut).Length > 1000);
        StringAssert.StartsWith(Encoding.ASCII.GetString(File.ReadAllBytes(pdfOut), 0, 5), "%PDF-");

        using var presDoc = PresentationDocument.Open(pptxOut, isEditable: false);
        var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(presDoc).ToList();
        Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(10).Select(static e => $"{e.Part?.Uri}: {e.Description}")));
        Assert.AreEqual(1, presDoc.PresentationPart!.SlideParts.Count());
    }

    [TestMethod]
    public async Task SlidesUnifiedExport_IncludeReviewDoesNotLeakSpeakerNotesOrSkippedSlidesAcrossAllThreeFormats()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        const string NotesSecret = "UNIFIED_SECRET_NOTES_SENTINEL_7391";
        const string SkippedSecret = "UNIFIED_SKIPPED_SLIDE_SENTINEL_8842";

        var service = CreateService();
        var folder = Path.Combine(_root, "privacy-unified");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Unified Privacy Deck" }, CancellationToken.None);
        File.WriteAllText(Path.Combine(folder, "deck.md"),
            $"""
            ---
            slides: 1
            title: Unified Privacy Deck
            ---

            <!-- slide id="public" -->
            # Public Headline

            Safe audience content.

            ::: notes
            {NotesSecret}
            :::

            ---

            <!-- slide id="hidden" skip="true" -->
            # Hidden Slide

            {SkippedSecret}
            """, Utf8);

        var docxOut = Path.Combine(_root, "privacy.docx");
        var pptxOut = Path.Combine(_root, "privacy.pptx");
        var pdfOut = Path.Combine(_root, "privacy.pdf");

        // Even with includeReview: true, audience exports must NEVER leak speaker notes or skipped slides by default.
        await service.ExportAsync(folder, "docx", docxOut, includeReview: true, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pptx", pptxOut, includeReview: true, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(folder, "pdf", pdfOut, includeReview: true, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);

        foreach (var zipPath in new[] { docxOut, pptxOut })
        {
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                var text = Encoding.UTF8.GetString(ms.ToArray());
                Assert.IsFalse(text.Contains(NotesSecret, StringComparison.Ordinal), $"Notes leaked into {Path.GetFileName(zipPath)}!{entry.FullName}");
                Assert.IsFalse(text.Contains(SkippedSecret, StringComparison.Ordinal), $"Skipped slide leaked into {Path.GetFileName(zipPath)}!{entry.FullName}");
            }
        }

        Assert.IsTrue(File.Exists(pdfOut) && new FileInfo(pdfOut).Length > 200);
        StringAssert.StartsWith(Encoding.ASCII.GetString(File.ReadAllBytes(pdfOut), 0, 5), "%PDF-");
    }

    [TestMethod]
    public async Task ResolvedCanvasDocx_SkipsHiddenSlideTextAndMediaByDefault()
    {
        const string SkippedText = "SKIPPED_CANVAS_DOCX_SECRET_4419";
        // Tiny valid 1x1 PNG
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var deck = new CodeAlta.Artifacts.Export.CanvasDeckInput(
            Title: "Canvas Privacy",
            CanvasWidthPx: 1920,
            CanvasHeightPx: 1080,
            Theme: new CodeAlta.Artifacts.Export.CanvasThemePalette(),
            MasterFooter: null,
            ShowSlideNumbers: false,
            Layouts: [],
            Slides:
            [
                new CodeAlta.Artifacts.Export.CanvasSlideInput(
                    SlideId: "s1",
                    LayoutId: "content",
                    Skipped: false,
                    BackgroundHex: "FFFFFF",
                    Nodes:
                    [
                        new CodeAlta.Artifacts.Export.CanvasNodeInput(
                            Name: "title-1",
                            Kind: CodeAlta.Artifacts.Export.CanvasNodeKind.ShapeText,
                            X: 80, Y: 80, Width: 600, Height: 80,
                            Paragraphs: [new CodeAlta.Artifacts.Export.CanvasParagraph([new CodeAlta.Artifacts.Export.CanvasTextRun("Visible Page 1")])]),
                    ]),
                new CodeAlta.Artifacts.Export.CanvasSlideInput(
                    SlideId: "s2",
                    LayoutId: "content",
                    Skipped: true,
                    BackgroundHex: "FFFFFF",
                    Nodes:
                    [
                        new CodeAlta.Artifacts.Export.CanvasNodeInput(
                            Name: "secret-text",
                            Kind: CodeAlta.Artifacts.Export.CanvasNodeKind.ShapeText,
                            X: 80, Y: 80, Width: 600, Height: 80,
                            Paragraphs: [new CodeAlta.Artifacts.Export.CanvasParagraph([new CodeAlta.Artifacts.Export.CanvasTextRun(SkippedText)])]),
                        new CodeAlta.Artifacts.Export.CanvasNodeInput(
                            Name: "secret-img",
                            Kind: CodeAlta.Artifacts.Export.CanvasNodeKind.Picture,
                            X: 80, Y: 200, Width: 200, Height: 200,
                            Image: new CodeAlta.Artifacts.Export.CanvasImageInput(pngBytes, SvgBytes: null, AltText: "secret", NaturalWidth: 1, NaturalHeight: 1)),
                    ]),
            ],
            PreflightLosses: [],
            Lang: "en-US");

        using var ms = new MemoryStream();
        await new CodeAlta.Artifacts.Export.OpenXmlDocxWriter().WriteAsync(deck, new CodeAlta.Artifacts.Export.CanvasDocxOptions(IncludeSkipped: false), ms, CancellationToken.None);
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.AreEqual(0, zip.Entries.Count(e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal)), "Skipped slide media must not be embedded in DOCX.");
        var docXml = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), Utf8).ReadToEnd();
        StringAssert.Contains(docXml, "Visible Page 1");
        Assert.IsFalse(docXml.Contains(SkippedText, StringComparison.Ordinal), "Skipped slide text must not be embedded in DOCX.");
    }

    [TestMethod]
    public void DeclinedGlobalDocumentSourceExporter_DoesNotShadowProjectScopedFallback()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-fallback")).FullName;
        var customType = new FakeBoardArtifactType(omitPptx: true);
        var projectPptx = new ArtifactExporterContribution
        {
            Id = "pptx",
            DisplayName = "Project Custom PPTX",
            Description = "Fallback project exporter when generic pptx declines.",
            FileExtension = ".pptx",
            MediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            Types = [customType.Contribution.Id],
            Handler = new NoOpExporter(),
        };

        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = () => [new(customType.Contribution, "acme.boards")],
            Exporters = () =>
            [
                .. new ArtifactsPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, ArtifactsPlugin.Id)),
                new ArtifactExporterRegistration(projectPptx, "proj.pptx", ProjectPath: projectDir),
            ],
        });

        var exporters = service.GetExporters(projectPath: projectDir, typeId: customType.Contribution.Id);
        var pptx = exporters.SingleOrDefault(e => e.Contribution.Id == "pptx");
        Assert.IsNotNull(pptx, "Project-scoped pptx exporter must remain visible when global BindDocumentSource declines.");
        Assert.AreEqual("proj.pptx", pptx.PluginId);
    }

    [TestMethod]
    public async Task HtmlPageWithDynamicJsImagesAndLazyLoading_ExportsToPdfAndPngWithImagesRendered()
    {
        if (!PagePrinter.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        // 1x1 green PNG (50% alpha green over white paints #80ff80)
        var greenPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var service = CreateService();
        var folder = Path.Combine(_root, "dynamic-page");
        await service.CreateAsync(new() { Folder = folder, Type = PageArtifactType.TypeId, Title = "Dynamic Concept Board" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "img"));
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        File.WriteAllBytes(Path.Combine(folder, "img", "swatch.png"), greenPng);
        File.WriteAllText(Path.Combine(folder, "data", "items.json"), """{"src":"img/swatch.png"}""", Utf8);
        File.WriteAllText(Path.Combine(folder, "plugin", "secret.txt"), "DO_NOT_SERVE", Utf8);
        File.WriteAllText(Path.Combine(folder, "app.js"), """
            document.addEventListener("DOMContentLoaded", async () => {
              const pluginStatus = await fetch("plugin/secret.txt").then(r => r.status).catch(() => 0);
              document.getElementById("status").textContent = "plugin:" + pluginStatus;
              if (pluginStatus !== 404) return;
              const data = await fetch("data/items.json").then(r => r.json());
              const img = document.createElement("img");
              img.loading = "lazy";
              img.src = data.src;
              img.alt = "Swatch";
              document.getElementById("board").appendChild(img);
            });
            """, Utf8);
        File.WriteAllText(Path.Combine(folder, "index.html"), """
            <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Dynamic Board</title>
            <style>body { margin: 0; background: #ffffff; } .spacer { height: 1800px; } img { display: block; width: 120px; height: 120px; }</style></head>
            <body>
              <div id="status">init</div>
              <div class="spacer"></div>
              <div id="board"></div>
              <script src="app.js"></script>
            </body></html>
            """, Utf8);

        var pdfOut = Path.Combine(_root, "dynamic.pdf");
        var pngOut = Path.Combine(_root, "dynamic.png");
        var pdfResult = await service.ExportAsync(folder, "pdf", pdfOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        var pngResult = await service.ExportAsync(folder, "png", pngOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);

        Assert.AreEqual(0, pdfResult.Losses.Count);
        Assert.AreEqual(0, pngResult.Losses.Count);
        var pdfBytes = File.ReadAllBytes(pdfOut);
        StringAssert.Contains(Encoding.Latin1.GetString(pdfBytes), "/Subtype /Image");
        StringAssert.StartsWith(Encoding.ASCII.GetString(pdfBytes, 0, 5), "%PDF-");

        using var bitmap = SkiaSharp.SKBitmap.Decode(File.ReadAllBytes(pngOut));
        Assert.IsNotNull(bitmap);
        Assert.IsTrue(bitmap.Height >= 1920, $"Expected full-page height >= 1920, got {bitmap.Height}.");
        var pixel = bitmap.GetPixel(40, 1860);
        Assert.IsTrue(pixel.Green >= 250 && pixel.Green - pixel.Red >= 100 && pixel.Green - pixel.Blue >= 100, $"Expected dynamically loaded lazy image to paint green at (40,1860), got {pixel}.");
    }

    [TestMethod]
    public async Task FlowAssets_InspectNestedCssAndResponsiveImages_WithoutReadingPrivateFiles()
    {
        var folder = Path.Combine(_root, "nested");
        await CreateService().CreateAsync(new() { Folder = folder, Type = PageArtifactType.TypeId, Title = "Nested page" }, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(folder, "sub", "css"));
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        File.WriteAllText(Path.Combine(folder, "plugin", "secret.txt"), "PRIVATE", Utf8);
        File.WriteAllText(Path.Combine(folder, "sub", "image 1.png"), "image", Utf8);
        File.WriteAllText(Path.Combine(folder, "sub", "missing.png"), "wrong directory", Utf8);
        File.WriteAllText(Path.Combine(folder, "sub", "css", "style sheet.css"), """
            /* url(ignored.png) */
            body { background: url('../image%201.png?v=1#test') }
            div { background: url(missing.png) }
            """, Utf8);
        File.WriteAllText(Path.Combine(folder, "root.css"), "p { background: url(plugin/secret.txt) }", Utf8);
        const string html = """
            <link rel="stylesheet" href="css/style%20sheet.css?v=1">
            <link rel="stylesheet" href="../root.css">
            <div style="background: url('inline.png')"></div>
            <picture><source srcset="https://example.com/image.png 1x, image%201.png 2x">
              <img srcset="data:image/png;base64,AA,BB 1x, absent.png 2x" src="absent.png"></picture>
            """;
        File.WriteAllText(Path.Combine(folder, "sub", "index.html"), html, Utf8);
        var (bundle, _) = ArtifactFlowHtmlHelper.BuildSelfContainedHtml(folder, "sub/index.html", null, CancellationToken.None);
        var text = Utf8.GetString(bundle.Span);
        Assert.IsFalse(text.Contains(Convert.ToBase64String("PRIVATE"u8), StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(Convert.ToBase64String("wrong directory"u8), StringComparison.Ordinal));
        StringAssert.Contains(text, Convert.ToBase64String("image"u8));

        var problems = ArtifactFlowHtmlHelper.InspectStaticProblems(folder, "sub/index.html", html, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[]
        {
            ("export.missing", (string?)"missing.png"),
            ("export.missing", "plugin/secret.txt"),
            ("export.missing", "inline.png"),
            ("export.external", "https://example.com/image.png"),
            ("export.missing", "absent.png"),
        }, problems.Select(static p => (p.Code, p.Path)).ToArray());
    }

    [TestMethod]
    public async Task SealedSite_LibraryRoutesKeepHostAndCarriedFilesSeparate()
    {
        var folder = Path.Combine(_root, "libraries");
        await CreateService().CreateAsync(new() { Folder = folder, Type = PageArtifactType.TypeId, Title = "Libraries" }, CancellationToken.None);
        var host = Path.Combine(_root, "host");
        Directory.CreateDirectory(Path.Combine(host, "charts@2"));
        Directory.CreateDirectory(Path.Combine(folder, "vendor", "charts@2"));
        File.WriteAllText(Path.Combine(host, "charts@2", "main.js"), "host", Utf8);
        File.WriteAllText(Path.Combine(host, "charts@2", "extra.js"), "extra", Utf8);
        File.WriteAllText(Path.Combine(folder, "vendor", "charts@2", "main.js"), "carried", Utf8);

        SealedSiteResponse Resolve(string path) => ArtifactFlowHtmlHelper.ResolveSiteFile(folder, host, path);
        CollectionAssert.AreEqual("host"u8.ToArray(), Resolve("_codealta/host/charts%402/main.js").Body);
        CollectionAssert.AreEqual("carried"u8.ToArray(), Resolve("_codealta/lib/charts@2/main.js").Body);
        Assert.AreEqual(404, Resolve("_codealta/lib/charts@2/extra.js").Status);
        Assert.AreEqual(404, Resolve("_codealta/host/charts@2/%2e%2e/charts@2/main.js").Status);
    }

    [TestMethod]
    public async Task SealedSiteExport_BlocksTraversalAndPrivateFolders_AndHandlesEncodedNamesAndMarkdownImages()
    {
        var greenPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var service = CreateService();
        var folder = Path.Combine(_root, "security-and-md");
        await service.CreateAsync(new() { Folder = folder, Type = PageArtifactType.TypeId, Title = "Security & Markdown" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "img"));
        Directory.CreateDirectory(Path.Combine(folder, "plugin"));
        Directory.CreateDirectory(Path.Combine(folder, "review"));
        File.WriteAllBytes(Path.Combine(folder, "img", "my swatch.png"), greenPng);
        File.WriteAllText(Path.Combine(folder, "plugin", "secret.txt"), "NO_PLUGIN", Utf8);
        File.WriteAllText(Path.Combine(folder, "review", "comments.jsonl"), """{"body":"NO_REVIEW"}""", Utf8);
        File.WriteAllText(Path.Combine(folder, ".source.json"), "{}", Utf8);
        File.WriteAllText(Path.Combine(folder, "private.key"), "PRIVATE", Utf8);
        File.WriteAllText(Path.Combine(folder, ".env"), "SECRET=1", Utf8);
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "NO_OUTSIDE", Utf8);

        // Verify ResolveSiteFile blocks private/forbidden/traversal paths (raw and percent-encoded) while serving encoded valid assets.
        foreach (var blocked in new[]
                 {
                     "plugin/secret.txt",
                     "PLUGIN/secret.txt",
                     "plugin%2fsecret.txt",
                     "plugin%5Csecret.txt",
                     "plugin%252fsecret.txt",
                     "%2esource.json",
                     "private.key",
                     "review/comments.jsonl",
                     "review%2fcomments.jsonl",
                     ".env",
                     "../outside.txt",
                     "..%2foutside.txt",
                     "img/%2e%2e/plugin/secret.txt",
                     "%ZZinvalid",
                 })
        {
            var resp = ArtifactFlowHtmlHelper.ResolveSiteFile(folder, vendorRoot: null, blocked);
            Assert.AreEqual(404, resp.Status, $"ResolveSiteFile must refuse `{blocked}`.");
        }

        var okResp = ArtifactFlowHtmlHelper.ResolveSiteFile(folder, vendorRoot: null, "img/my%20swatch.png");
        Assert.AreEqual(200, okResp.Status);
        Assert.AreEqual("image/png", okResp.ContentType);

        // Remove forbidden files before calling ArtifactService.ExportAsync, which independently refuses them.
        File.Delete(Path.Combine(folder, ".env"));
        File.Delete(Path.Combine(folder, ".source.json"));
        File.Delete(Path.Combine(folder, "private.key"));

        // Verify static diagnostics handle encoded names, deduplication, comments, UNC, root-relative, and inline styles.
        var diagHtml = """
            <!doctype html><html><head>
            <style>/* background: url(https://commented.example/skip.png); */ body { background: url(https://cdn.example/bg.png); }</style>
            </head><body>
              <img src="img/my%20swatch.png?v=1">
              <img src="blob:null/abc">
              <img src="https://cdn.example/a.png">
              <img src="https://cdn.example/a.png">
              <img src="\\attacker.example\share\a.png">
              <img src="/img/my%20swatch.png">
              <div style="background-image: url('https://cdn.example/inline.png')"></div>
            </body></html>
            """;
        var problems = ArtifactFlowHtmlHelper.InspectStaticProblems(folder, "index.html", diagHtml, CancellationToken.None);
        CollectionAssert.AreEquivalent(
            new[]
            {
                ("export.external", (string?)"https://cdn.example/bg.png"),
                ("export.external", "https://cdn.example/a.png"),
                ("export.external", @"\\attacker.example\share\a.png"),
                ("export.external", "https://cdn.example/inline.png"),
                ("export.missing", "/img/my%20swatch.png"),
            },
            problems.Select(static p => (p.Code, p.Path)).ToArray());

        if (!PagePrinter.IsAvailable) return;

        // Verify Markdown PDF export resolves local percent-encoded images and reports external images without false missing errors.
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "sub", "my report.md"), "# Visual Brief\n\n![Swatch](../img/my%20swatch.png?v=2)\n\n![Remote](https://example.com/remote.png)\n", Utf8);
        var manifestPath = Path.Combine(folder, ArtifactManifest.FileName);
        var manifestJson = File.ReadAllText(manifestPath, Utf8).Replace("\"index.html\"", "\"sub/my report.md\"", StringComparison.Ordinal);
        File.WriteAllText(manifestPath, manifestJson, Utf8);

        var mdPdfOut = Path.Combine(_root, "md-visual.pdf");
        var mdResult = await service.ExportAsync(folder, "pdf", mdPdfOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        CollectionAssert.AreEqual(
            new[] { ("export.external", (string?)"https://example.com/remote.png") },
            mdResult.Losses.Select(static l => (l.Code, l.Path)).ToArray());
        var mdPdfBytes = File.ReadAllBytes(mdPdfOut);
        StringAssert.Contains(Encoding.Latin1.GetString(mdPdfBytes), "/Subtype /Image");
        StringAssert.StartsWith(Encoding.ASCII.GetString(mdPdfBytes, 0, 5), "%PDF-");
    }

    private sealed class NoOpExporter : IArtifactExporter
    {
        public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<ArtifactProblem>>([]);
    }

    private sealed class FakeBoardArtifactType : IArtifactType, IArtifactDocumentSource
    {
        private readonly bool _omitPptx;

        public FakeBoardArtifactType(bool omitPptx)
        {
            _omitPptx = omitPptx;
            Contribution = new ArtifactTypeContribution
            {
                Id = "acme.board",
                DisplayName = "Acme Board",
                Description = "Multi-page visual board test artifact.",
                Handler = this,
            };
        }

        public ArtifactTypeContribution Contribution { get; }

        public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            File.WriteAllText(Path.Combine(context.Folder, "index.html"), "<!doctype html><html><body><h1>Acme Board</h1></body></html>", Utf8);
            return ValueTask.FromResult(context.Manifest with { Entry = "index.html" });
        }

        public ArtifactDocumentFormatInfo? Describe(ArtifactDocumentFormat format) => format switch
        {
            ArtifactDocumentFormat.Docx => new ArtifactDocumentFormatInfo { DisplayName = "Word document (Acme Board)", Description = "Exports each Acme board page to Word." },
            ArtifactDocumentFormat.Pptx => _omitPptx ? null : new ArtifactDocumentFormatInfo { DisplayName = "PowerPoint (Acme Board)", Description = "Exports each Acme board page to PowerPoint." },
            ArtifactDocumentFormat.Pdf => new ArtifactDocumentFormatInfo { DisplayName = "PDF (Acme Board)", Description = "Exports Acme board pages as a PDF." },
            _ => null,
        };

        public ValueTask<ArtifactExportDocument> PrepareAsync(ArtifactDocumentFormat format, ArtifactExportContext context, CancellationToken cancellationToken)
        {
            var pages = new ArtifactHtmlPage[]
            {
                new("page-1", Utf8.GetBytes("<!doctype html><html><body style='margin:0;width:1920px;height:1080px;background:#0f172a;color:#f8fafc;font-family:sans-serif;padding:72px;box-sizing:border-box'><h1>Acme Board Page 1</h1><p>First canvas page exported through the shared engine.</p></body></html>")),
                new("page-2", Utf8.GetBytes("<!doctype html><html><body style='margin:0;width:1920px;height:1080px;background:#1e293b;color:#f8fafc;font-family:sans-serif;padding:72px;box-sizing:border-box'><h1>Acme Board Page 2</h1><p>Second canvas page with zero OpenXML code in the plugin.</p></body></html>")),
            };
            return ValueTask.FromResult<ArtifactExportDocument>(new ArtifactCanvasPages(
                Size: new ArtifactCanvasSize(1920, 1080),
                Pages: pages)
            {
                Title = context.Manifest.Id ?? "Acme Board",
                Lang = "en-US",
            });
        }
    }
}
