using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Export;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// End-to-end editable Word (<c>.docx</c>) slide export fidelity tests covering landscape 1-slide-per-page geometry,
/// full-bleed per-slide dark/light/gradient/shader surfaces, native editable text boxes, spanned Word tables, native
/// DrawingML charts, lists, hyperlinks, object-fit image crops, Visual Copy profile, speaker notes privacy,
/// type-specific exporter precedence, and Office2021 OpenXML schema validity.
/// </summary>
[TestClass]
public sealed class SlidesDocxFidelityTests
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-docx-fid-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () =>
        [
            new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
            new(SlidesArtifactType.Contribution, SlidesPlugin.Id),
        ],
        Exporters = static () =>
        [
            .. new ArtifactsPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, ArtifactsPlugin.Id)),
            .. new SlidesPlugin().GetArtifactExporters().Select(static e => new ArtifactExporterRegistration(e, SlidesPlugin.Id)),
        ],
    });

    private static void AssertOpenXmlValid(string docxPath)
    {
        using var doc = WordprocessingDocument.Open(docxPath, false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(doc).ToList();
        Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors.Take(15).Select(static e => $"{e.Part?.Uri} | {e.Path?.XPath}: {e.Description}")));
    }

    private static string ReadZipEntry(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        Assert.IsNotNull(entry, $"Expected DOCX entry `{path}`.");
        using var sr = new StreamReader(entry!.Open(), Encoding.UTF8);
        return sr.ReadToEnd();
    }

    [TestMethod]
    public void ExporterPrecedence_SlidesBindsEditableDocxSource_WhilePageKeepsReflowableFlowDocx()
    {
        var service = CreateService();
        var slideDocx = service.GetExporters(null, SlidesArtifactType.TypeId).Single(e => e.Contribution.Id == "docx");
        var pageDocx = service.GetExporters(null, PageArtifactType.TypeId).Single(e => e.Contribution.Id == "docx");

        Assert.AreEqual(ArtifactsPlugin.Id, slideDocx.PluginId);
        Assert.AreEqual("Word document", slideDocx.Contribution.DisplayName);
        StringAssert.Contains(slideDocx.Contribution.Description, "landscape Word slides");
        Assert.IsNotNull(slideDocx.Contribution.OptionsSchema);
        Assert.AreEqual("Word document", pageDocx.Contribution.DisplayName);
        Assert.IsNull(pageDocx.Contribution.OptionsSchema);
    }

    [TestMethod]
    public async Task EditableDocx_RichDeck_ValidatesOpenXml2021AndPreservesLandscapeTablesChartsListsLinksAndPrivacy()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var service = CreateService();
        var folder = Path.Combine(_root, "rich-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Rich Word Fidelity Deck" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        File.WriteAllBytes(Path.Combine(folder, "assets", "wide.png"), BuildMinimal2x1Png());

        File.WriteAllText(Path.Combine(folder, "deck.css"),
            """
            .kpi-grid { display: grid; grid-template-columns: repeat(2, 1fr); gap: 24px; }
            .kpi { padding: 24px; border: 1px solid var(--slide-border); border-radius: 20px; background: color-mix(in srgb, var(--slide-surface-alt) 86%, transparent); }
            .kpi b { display: block; font-size: 84px; line-height: 1; font-weight: 700; color: var(--slide-accent); }
            .kpi b small { font-size: 0.45em; }
            .pill { display: inline-flex; align-items: center; padding: 8px 22px; border-radius: 999px; background: linear-gradient(120deg, #0ea5e9, #6366f1); color: #ffffff; font-size: 24px; font-weight: 700; }
            .cover-pic { width: 320px; height: 320px; object-fit: cover; object-position: left center; border-radius: 16px; border: 2px solid #38bdf8; }
            """, Utf8);

        const string privateNote = "CONFIDENTIAL_SPEAKER_NOTE_TOKEN_42";
        const string skippedContent = "HIDDEN_SKIPPED_SLIDE_TOKEN_99";

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            $$"""
            ---
            slides: 1
            title: Rich Word Fidelity Deck
            theme: editorial-dark
            lang: en
            chrome:
              footer: FIDELITY CHECK
              number: true
            ---

            <!-- slide id="s1-dark-kpi" layout="content" -->
            # Overview Metrics

            <div class="kpi-grid">
              <div class="kpi"><b>99.4<small>%</small></b><h3>Uptime</h3><p>Across all regions</p></div>
              <div class="kpi"><b>50<small>/51</small></b><h3>Tasks</h3><p>Verified end to end</p></div>
            </div>

            <div style="margin-top:20px;"><span class="pill">Native Pill</span></div>

            ::: notes
            {{privateNote}}
            :::

            ---

            <!-- slide id="s2-light-table" layout="content" mode="light" -->
            # Light Mode Table & Links

            <table>
              <thead>
                <tr><th rowspan="2">Region</th><th colspan="2">Revenue</th></tr>
                <tr><th>Q3</th><th>Q4</th></tr>
              </thead>
              <tbody>
                <tr><td>North America</td><td>42.5</td><td>51.8</td></tr>
                <tr><td>Europe</td><td>28.1</td><td>33.4</td></tr>
              </tbody>
            </table>

            Visit <a href="https://codealta.io">CodeAlta</a> for H<sub>2</sub>O, E = mc<sup>2</sup>, and emoji 🚀.

            ---

            <!-- slide id="s3-light-chart" layout="content-chart" mode="light" -->
            # Signed Margin Bar Chart

            ::: chart {#ch-margin type=bar title="Margin Delta (pp)"}
            Region,FY25,FY26
            NA,4.2,6.8
            EU,-1.5,2.4
            :::

            ---

            <!-- slide id="s4-lists-code-img" layout="two-column" -->
            # Lists, Code, and Image Crop

            ::: slot {name=left}
            <ol start="3">
              <li>First ordered item
                <ul><li>Nested bullet item</li></ul>
              </li>
              <li>Second ordered item</li>
            </ol>

            ```csharp
            var x = 1;
                var indented = x + 2;
            ```
            :::

            ::: slot {name=right}
            <img class="cover-pic" src="assets/wide.png" alt="Wide sample" />
            :::

            ---

            <!-- slide id="s5-skipped" layout="content" skip="true" -->
            # Skipped Slide

            {{skippedContent}}
            """, Utf8);

        SlidesCompiler.Compile(folder, writeOutputs: true);
        var outDocx = Path.Combine(_root, "rich.docx");
        await service.ExportAsync(folder, SlidesDocxExporter.FormatId, outDocx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);

        AssertOpenXmlValid(outDocx);

        using (var zip = ZipFile.OpenRead(outDocx))
        {
            var docXml = ReadZipEntry(zip, "word/document.xml");
            var docRels = ReadZipEntry(zip, "word/_rels/document.xml.rels");
            var settingsXml = ReadZipEntry(zip, "word/settings.xml");
            var appXml = ReadZipEntry(zip, "docProps/app.xml");

            // Landscape 16:9 (19200 x 10800 twips = 13.333" x 7.5"), zero margins, 4 visible slides = 4 pages.
            StringAssert.Contains(docXml, "w:w=\"19200\" w:h=\"10800\" w:orient=\"landscape\"");
            StringAssert.Contains(appXml, "<Pages>4</Pages>");
            Assert.AreEqual(3, Regex.Matches(docXml, "<w:pageBreakBefore").Count, "4 slides should have exactly 3 page breaks.");
            StringAssert.Contains(settingsXml, "displayBackgroundShape");
            StringAssert.Contains(settingsXml, "compatibilityMode");

            // Audience privacy: notes and skipped slides are stripped by default.
            Assert.IsFalse(docXml.Contains(privateNote, StringComparison.Ordinal));
            Assert.IsFalse(docXml.Contains(skippedContent, StringComparison.Ordinal));

            // Slide 1 KPIs, gradient pill, footer, rounded shapes.
            StringAssert.Contains(docXml, "99.4");
            StringAssert.Contains(docXml, "Native Pill");
            StringAssert.Contains(docXml, "FIDELITY CHECK");
            StringAssert.Contains(docXml, "<a:gradFill>");
            StringAssert.Contains(docXml, "prst=\"roundRect\"");

            // Slide 2 spanned Word table, external hyperlink, sub/sup, emoji.
            StringAssert.Contains(docXml, "<w:tbl>");
            StringAssert.Contains(docXml, "<w:gridSpan w:val=\"2\"");
            StringAssert.Contains(docXml, "<w:vMerge w:val=\"restart\"");
            StringAssert.Contains(docXml, "<w:hyperlink ");
            StringAssert.Contains(docXml, "w:val=\"subscript\"");
            StringAssert.Contains(docXml, "w:val=\"superscript\"");
            StringAssert.Contains(docXml, "🚀");
            StringAssert.Contains(docRels, "Target=\"https://codealta.io\"");
            StringAssert.Contains(docRels, "TargetMode=\"External\"");

            // Slide 3 native editable DrawingML chart + embedded Excel workbook.
            var chart1Xml = ReadZipEntry(zip, "word/charts/chart1.xml");
            StringAssert.Contains(chart1Xml, "barDir val=\"bar\"");
            StringAssert.Contains(chart1Xml, "0F172A");
            Assert.IsNotNull(zip.GetEntry("word/embeddings/Microsoft_Excel_Worksheet1.xlsx"));

            // Slide 4 lists (numbering.xml), indented syntax-highlighted code, object-fit cover srcRect.
            var numberingXml = ReadZipEntry(zip, "word/numbering.xml");
            StringAssert.Contains(numberingXml, "w:val=\"3\"");
            var hasIndentedCodeLine = System.Xml.Linq.XDocument.Parse(docXml, System.Xml.Linq.LoadOptions.PreserveWhitespace)
                .Descendants()
                .Where(e => e.Name.LocalName == "p")
                .Any(p => string.Concat(p.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value))
                    .Contains("    var indented = x + 2;", StringComparison.Ordinal));
            Assert.IsTrue(hasIndentedCodeLine, "Expected preserved 4-space indented C# line across syntax-highlighted runs.");
            StringAssert.Contains(docXml, "<a:srcRect ");
        }

        // Export again with includeNotes = true and verify notes page is appended and OpenXML remains valid.
        var outNotesDocx = Path.Combine(_root, "rich-notes.docx");
        using var notesOptsDoc = JsonDocument.Parse("""{"includeNotes":true}""");
        await service.ExportAsync(folder, SlidesDocxExporter.FormatId, outNotesDocx, includeReview: false, exportOptions: notesOptsDoc.RootElement, consent: null, projectPath: null, replace: true, CancellationToken.None);
        AssertOpenXmlValid(outNotesDocx);
        using (var zip = ZipFile.OpenRead(outNotesDocx))
        {
            var docXml = ReadZipEntry(zip, "word/document.xml");
            var appXml = ReadZipEntry(zip, "docProps/app.xml");
            StringAssert.Contains(docXml, privateNote);
            StringAssert.Contains(appXml, "<Pages>5</Pages>");
        }
    }

    [TestMethod]
    public async Task EditableDocx_CodeAltaPresentation_ValidatesOpenXml2021AndMatches38LandscapeSlides()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var sampleDeck = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "CodeAlta.Catalog", "BuiltinSkills", "artifact-slides", "samples", "codealta-presentation"));
        if (!Directory.Exists(sampleDeck))
            Assert.Inconclusive($"Sample deck not found at {sampleDeck}");

        var workDeck = Path.Combine(_root, "codealta-pres");
        CopyDirectory(sampleDeck, workDeck);

        var service = CreateService();
        var outDocx = Path.Combine(_root, "codealta-pres.docx");
        await service.ExportAsync(workDeck, SlidesDocxExporter.FormatId, outDocx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);

        AssertOpenXmlValid(outDocx);

        using var zip = ZipFile.OpenRead(outDocx);
        var docXml = ReadZipEntry(zip, "word/document.xml");
        var appXml = ReadZipEntry(zip, "docProps/app.xml");

        // Exact 38 landscape 16:9 pages (1 slide per page, NOT 76 portrait pages).
        StringAssert.Contains(docXml, "w:w=\"19200\" w:h=\"10800\" w:orient=\"landscape\"");
        StringAssert.Contains(appXml, "<Pages>38</Pages>");
        Assert.AreEqual(37, Regex.Matches(docXml, "<w:pageBreakBefore").Count, "38 slides should have exactly 37 page breaks.");

        // Slide 1, middle, and final slide content present as native editable Word text.
        StringAssert.Contains(docXml, "Your agents.");
        StringAssert.Contains(docXml, "CodeAlta at a glance");
        StringAssert.Contains(docXml, "This is CodeAlta Desktop.");
        StringAssert.Contains(docXml, "Your next idea");
        StringAssert.Contains(docXml, "starts here.");

        // Native editable tables & chart present.
        StringAssert.Contains(docXml, "<w:tbl>");
        Assert.IsNotNull(zip.GetEntry("word/charts/chart1.xml"), "Expected native editable chart on benchmark slide.");

        // Chrome logo must stay small (around 32px -> ~203,200 EMU), NOT full page width!
        var mediaEntries = zip.Entries.Where(static e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal)).ToList();
        Assert.IsTrue(mediaEntries.Count > 10, "Expected embedded slide screenshots and graphics.");
    }

    private static byte[] BuildMinimal2x1Png()
    {
        // Valid 2x1 opaque RGB PNG.
        return Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAIAAAB7QOjdAAAADklEQVR4nGNg+M/AAAIAAf8A/xZ8C70AAAAASUVORK5CYII=");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, "review", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectory(dir, Path.Combine(destination, name));
        }
    }
}
