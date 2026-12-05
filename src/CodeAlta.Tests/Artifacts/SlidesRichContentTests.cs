using System.IO.Compression;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class SlidesRichContentTests
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private string _root = null!;

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-rich-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () => [new(SlidesArtifactType.Contribution, SlidesPlugin.Id)],
        Exporters = static () =>
        [
            .. new ArtifactsPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, ArtifactsPlugin.Id)),
            .. new SlidesPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, SlidesPlugin.Id)),
        ],
    });

    [TestMethod]
    public void ProtectMathInMarkdown_PreservesCurrencyAndCodeWhileExtractingMath()
    {
        var md = """
            Revenue grew from $12M to $18M in Q4 ($15M target), with `$HOME` kept literal.

            Complexity is $O(n \log n)$ and $a_i + b_j = c_{i,j}$.

            $$
            \mathcal{L}(\theta) = -\frac{1}{N}\sum_{i=1}^{N} y_i \log \hat{y}_i
            $$

            ```csharp
            var price = "$100 + $200";
            ```
            """;

        var protectedMd = SlidesRichContent.ProtectMathInMarkdown(md, out var placeholders);
        Assert.AreEqual(3, placeholders.Count, "Expected exactly 2 inline formulas + 1 display formula (zero currency or code matches).");
        Assert.IsFalse(placeholders[0].IsDisplay);
        Assert.AreEqual(@"O(n \log n)", placeholders[0].Formula);
        Assert.IsFalse(placeholders[1].IsDisplay);
        Assert.AreEqual("a_i + b_j = c_{i,j}", placeholders[1].Formula);
        Assert.IsTrue(placeholders[2].IsDisplay);
        StringAssert.Contains(placeholders[2].Formula, @"\mathcal{L}(\theta)");
        StringAssert.Contains(protectedMd, "$12M to $18M");
        StringAssert.Contains(protectedMd, "`$HOME`");
        StringAssert.Contains(protectedMd, "\"$100 + $200\"");

        // Math inside an HTML attribute (e.g. Markdown link title) must NOT inject markup or leak placeholder tokens.
        var linkMd = "See [docs](https://example.com \"Cost $x^2$\") and $y_1$.";
        var protectedLink = SlidesRichContent.ProtectMathInMarkdown(linkMd, out var linkPlaceholders);
        var renderedLinkHtml = Markdig.Markdown.ToHtml(protectedLink);
        var restoredLink = SlidesRichContent.RestoreMathAndTransformRichBlocks(renderedLinkHtml, linkPlaceholders);
        StringAssert.Contains(restoredLink, "title=\"Cost $x^2$\"");
        StringAssert.Contains(restoredLink, "<span class=\"slide-math-inline\" data-math-display=\"0\">y_1</span>");
        Assert.IsFalse(restoredLink.Contains("ALTAMATH", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RichSlide_CompilesBundlesAndExportsToHtmlZipPdfPptxAndDocx()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var service = CreateService();
        var folder = Path.Combine(_root, "rich-tech-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Technical Deep Dive" }, CancellationToken.None);

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: Technical Deep Dive
            theme: midnight-tech
            ---

            <!-- slide id="plain" -->
            # Plain Slide

            Revenue rose from $12M to $18M with zero vendor scripts required.

            ---

            <!-- slide id="rich-slide" layout="two-column" -->
            # Algorithms, Flow & Code

            ::: slot {name=left}
            Latency scales as $O(n \log n)$ with gradient objective:

            $$
            \nabla_\theta J(\theta) = \frac{1}{m} \sum_{i=1}^{m} \left(h_\theta(x^{(i)}) - y^{(i)}\right) x^{(i)}
            $$

            ```mermaid
            flowchart LR
              A[Markdown] --> B[Compiler]
              B --> C[Live View]
              B --> D[PPTX / DOCX / PDF]
            ```
            :::

            ::: slot {name=right}
            ```csharp
            public sealed class ExportPipeline
            {
                // Shared across all artifact types
                public async ValueTask<int> RunAsync(string format)
                {
                    return format == "pptx" ? 1 : 0;
                }
            }
            ```
            :::
            """, Utf8);

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        Assert.IsFalse(SlidesCompiler.HasFatalCompileError(compiled.Diagnostics));

        // 1. Plain slide omits unused vendor scripts; rich slide references KaTeX, highlight.js, and Pele.
        var plainHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "plain.html"), Utf8);
        Assert.IsFalse(plainHtml.Contains("katex.min.js", StringComparison.Ordinal));
        Assert.IsFalse(plainHtml.Contains("pele.min.js", StringComparison.Ordinal));
        Assert.IsFalse(plainHtml.Contains("highlight.min.js", StringComparison.Ordinal));
        StringAssert.Contains(plainHtml, "$12M to $18M");

        var richHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "rich-slide.html"), Utf8);
        StringAssert.Contains(richHtml, "_codealta/host/katex@0/katex.min.css");
        StringAssert.Contains(richHtml, "_codealta/host/katex@0/katex.min.js");
        StringAssert.Contains(richHtml, "_codealta/host/highlight.js@11/highlight.min.js");
        StringAssert.Contains(richHtml, "_codealta/host/pele@1/pele.min.js");
        StringAssert.Contains(richHtml, "slide-math-display");
        StringAssert.Contains(richHtml, "slide-mermaid");
        StringAssert.Contains(richHtml, "language-csharp");

        // 2. Offline HTML & Web ZIP bundle host libraries cleanly with zero disallowed-asset problems.
        var (_, bundleProblems, _) = SlidesHtmlBundler.BundleHtml(folder, "generated/slides/rich-slide.html");
        Assert.IsFalse(bundleProblems.Any(p => p.Code == "slides.disallowedAsset"),
            "KaTeX/host-vendored stylesheets must not emit slides.disallowedAsset warnings: " + string.Join("; ", bundleProblems.Select(p => p.Message)));

        // Verify Pele actually renders a real <svg class="pele slide-mermaid-svg"> in Chromium (not the <pre> fallback).
        var (richSlideBytes, _, _) = SlidesHtmlBundler.BundleHtml(folder, "generated/slides/rich-slide.html");
        var uncapturedHtml = Utf8.GetString(richSlideBytes).Replace("class=\"slide-mermaid\" data-layout-capture=\"island\"", "class=\"slide-mermaid\"", StringComparison.Ordinal);
        var measured = await PageLayoutExtractor.ExtractAsync(Utf8.GetBytes(uncapturedHtml), new PageLayoutExtractOptions { ViewportWidth = 1920, ViewportHeight = 1080 }, CancellationToken.None);
        Assert.IsTrue(measured.Elements.Any(n => string.Equals(n.TagName, "svg", StringComparison.OrdinalIgnoreCase) && (n.InlineSvgMarkup?.Contains("slide-mermaid-svg", StringComparison.Ordinal) ?? false)),
            "Expected Pele to render a real <svg class=\"pele slide-mermaid-svg\"> in Chromium.");
        Assert.IsFalse(measured.Elements.Any(n => (n.Paragraphs?.Any(p => p.Runs.Any(r => r.Text.Contains("flowchart LR", StringComparison.Ordinal))) ?? false)),
            "Mermaid source fallback text must not remain after Pele renders.");

        var htmlOut = Path.Combine(_root, "deck.html");
        var zipOut = Path.Combine(_root, "deck.zip");
        await service.ExportAsync(folder, "html", htmlOut, false, null, null, null, CancellationToken.None);
        await service.ExportAsync(folder, "slides-web-zip", zipOut, false, null, null, null, CancellationToken.None);

        var bundledHtml = File.ReadAllText(htmlOut, Utf8);
        StringAssert.Contains(bundledHtml, "data-host-lib=\"_codealta/host/katex@0/katex.min.css\"");
        StringAssert.Contains(bundledHtml, "data-host-lib=\"_codealta/host/pele@1/pele.min.js\"");
        StringAssert.Contains(bundledHtml, "data-host-lib=\"_codealta/host/highlight.js@11/highlight.min.js\"");
        StringAssert.Contains(bundledHtml, "data:font/woff2;base64,");

        using (var zip = ZipFile.OpenRead(zipOut))
        {
            Assert.IsNotNull(zip.GetEntry("_codealta/host/pele@1/pele.min.js"));
            Assert.IsNotNull(zip.GetEntry("_codealta/host/katex@0/katex.min.js"));
            Assert.IsNotNull(zip.GetEntry("_codealta/host/highlight.js@11/highlight.min.js"));
        }

        // 3. Export to PPTX, DOCX, and PDF and verify OpenXML 2021 validity + syntax-highlighted colors + Mermaid SVG!
        var pptxOut = Path.Combine(_root, "deck.pptx");
        var docxOut = Path.Combine(_root, "deck.docx");
        var pdfOut = Path.Combine(_root, "deck.pdf");
        await service.ExportAsync(folder, "pptx", pptxOut, false, null, null, null, CancellationToken.None);
        await service.ExportAsync(folder, "docx", docxOut, false, null, null, null, CancellationToken.None);
        await service.ExportAsync(folder, "pdf", pdfOut, false, null, null, null, CancellationToken.None);

        using (var pres = PresentationDocument.Open(pptxOut, false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(pres).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(10).Select(static e => $"{e.Part?.Uri}: {e.Description}")));
        }

        using (var zip = ZipFile.OpenRead(pptxOut))
        {
            var slide2Xml = new StreamReader(zip.GetEntry("ppt/slides/slide2.xml")!.Open(), Utf8).ReadToEnd();
            // Syntax-highlighted C# keyword color (#C084FC in dark mode) and string color (#4ADE80) preserved as native PowerPoint runs!
            StringAssert.Contains(slide2Xml, "C084FC", "Expected syntax-highlighted keyword color in native PPTX code runs.");
            StringAssert.Contains(slide2Xml, "4ADE80", "Expected syntax-highlighted string color in native PPTX code runs.");
            StringAssert.Contains(slide2Xml, "ExportPipeline");
            // Both the rendered KaTeX display equation and the rendered Pele Mermaid diagram were captured as crisp 2x PNG islands
            // (and their raw source strings were replaced by rendered visuals, never leaked as raw text into PowerPoint!).
            var mediaPngs = zip.Entries.Where(e => e.FullName.StartsWith("ppt/media/", StringComparison.Ordinal) && e.FullName.EndsWith(".png", StringComparison.Ordinal)).ToList();
            Assert.IsGreaterThanOrEqualTo(2, mediaPngs.Count, "Expected captured 2x PNG islands for both display LaTeX math and Mermaid diagram.");
            Assert.IsFalse(slide2Xml.Contains("flowchart LR", StringComparison.Ordinal), "Mermaid source must be rendered by Pele, not left as raw text.");
            Assert.IsFalse(slide2Xml.Contains(@"\nabla_\theta", StringComparison.Ordinal), "Display LaTeX must be rendered by KaTeX, not left as raw text.");
        }

        using (var word = WordprocessingDocument.Open(docxOut, false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(word).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Take(10).Select(static e => $"{e.Part?.Uri}: {e.Description}")));
            var docXml = word.MainDocumentPart!.Document!.OuterXml;
            StringAssert.Contains(docXml, "C084FC", "Expected syntax-highlighted keyword color in native DOCX code runs.");
            StringAssert.Contains(docXml, "ExportPipeline");
        }

        StringAssert.StartsWith(Encoding.ASCII.GetString(File.ReadAllBytes(pdfOut), 0, 5), "%PDF-");
    }
}
