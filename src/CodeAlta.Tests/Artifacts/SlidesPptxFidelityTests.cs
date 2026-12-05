using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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
/// End-to-end editable PPTX visual and structural fidelity tests covering light/dark mode surfaces, custom HTML
/// KPIs/cards/pills/captions/pseudo-elements, mixed-size typography, spanned tables, themed native charts across
/// dark and light slides, nested/ordered lists, hyperlinks, code blocks, object-fit crops, and OpenXML 2021 schema validity.
/// </summary>
[TestClass]
public sealed class SlidesPptxFidelityTests
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-pptx-fid-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot()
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

    private static void AssertOpenXmlValid(string pptxPath)
    {
        using var doc = PresentationDocument.Open(pptxPath, false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(doc).ToList();
        Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors.Take(12).Select(static e => $"{e.Part?.Uri} | {e.Path?.XPath}: {e.Description}")));
    }

    private static string ReadZipEntry(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        Assert.IsNotNull(entry, $"Expected PPTX entry `{path}`.");
        using var sr = new StreamReader(entry!.Open(), Encoding.UTF8);
        return sr.ReadToEnd();
    }

    [TestMethod]
    public async Task EditablePptx_NonCodeAltaRichDeck_PreservesSurfacesCustomHtmlTablesChartsListsLinksAndFit()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var service = CreateService();
        var folder = Path.Combine(_root, "rich-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Rich Fidelity Deck" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        // 2x1 PNG image so object-fit: cover / contain produces non-zero <a:srcRect> crop math.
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

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: Rich Fidelity Deck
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
            """, Utf8);

        SlidesCompiler.Compile(folder, writeOutputs: true);
        var outPptx = Path.Combine(_root, "rich.pptx");
        await service.ExportAsync(folder, SlidesPptxExporter.FormatId, outPptx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);

        AssertOpenXmlValid(outPptx);

        using var zip = ZipFile.OpenRead(outPptx);

        // Slide 1: dark master clrMap + custom HTML KPIs (99.4% and 50/51 without line break between base & <small>) + gradient pill + footer.
        var masterXml = ReadZipEntry(zip, "ppt/slideMasters/slideMaster1.xml");
        StringAssert.Contains(masterXml, "bg1=\"dk1\" tx1=\"lt1\"");

        var s1Xml = ReadZipEntry(zip, "ppt/slides/slide1.xml");
        StringAssert.Contains(s1Xml, "99.4");
        StringAssert.Contains(s1Xml, "%");
        StringAssert.Contains(s1Xml, "50");
        StringAssert.Contains(s1Xml, "/51");
        StringAssert.Contains(s1Xml, "Native Pill");
        StringAssert.Contains(s1Xml, "FIDELITY CHECK");
        StringAssert.Contains(s1Xml, "<a:gradFill>");
        StringAssert.Contains(s1Xml, "lIns=\"0\" tIns=\"0\" rIns=\"0\" bIns=\"0\"");
        Assert.AreEqual(1, Regex.Matches(s1Xml, Regex.Escape(">Native Pill<")).Count, "Pill text must appear exactly once.");
        Assert.AreEqual(1, Regex.Matches(s1Xml, Regex.Escape(">99.4<")).Count, "KPI numeral must appear exactly once.");

        // Slide 2: light mode overrideClrMapping + light background (NOT dark #090d16!) + spanned table + external hyperlink + sub/sup baseline.
        var s2Xml = ReadZipEntry(zip, "ppt/slides/slide2.xml");
        var s2Rels = ReadZipEntry(zip, "ppt/slides/_rels/slide2.xml.rels");
        StringAssert.Contains(s2Xml, "overrideClrMapping");
        StringAssert.Contains(s2Xml, "bg1=\"lt1\" tx1=\"dk1\"");
        Assert.IsFalse(s2Xml.Contains("090D16", StringComparison.OrdinalIgnoreCase), "Light slide must NEVER inherit dark preview surround #090D16.");
        StringAssert.Contains(s2Xml, "rowSpan=\"2\"");
        StringAssert.Contains(s2Xml, "gridSpan=\"2\"");
        StringAssert.Contains(s2Xml, "hMerge=\"1\"");
        StringAssert.Contains(s2Xml, "vMerge=\"1\"");
        StringAssert.Contains(s2Xml, "{2D5ABB26-0587-4C30-8999-92F81FD0307C}");
        StringAssert.Contains(s2Xml, "hlinkClick");
        StringAssert.Contains(s2Xml, "baseline=\"-25000\"");
        StringAssert.Contains(s2Xml, "baseline=\"30000\"");
        StringAssert.Contains(s2Xml, "🚀", "Valid UTF-16 surrogate pairs (emoji) must survive XML sanitization.");
        StringAssert.Contains(s2Rels, "Target=\"https://codealta.io\"");
        StringAssert.Contains(s2Rels, "TargetMode=\"External\"");

        // Slide 3: light-mode horizontal bar chart with dark ink text, explicit min/max holding zero, low tick labels, invertIfNegative=0, and transparent spPr.
        var chart1Xml = ReadZipEntry(zip, "ppt/charts/chart1.xml");
        StringAssert.Contains(chart1Xml, "barDir val=\"bar\"");
        StringAssert.Contains(chart1Xml, "<c:varyColors val=\"0\"");
        StringAssert.Contains(chart1Xml, "<c:invertIfNegative val=\"0\"");
        StringAssert.Contains(chart1Xml, "<c:txPr>");
        StringAssert.Contains(chart1Xml, "<c:min val=");
        StringAssert.Contains(chart1Xml, "<c:max val=");
        StringAssert.Contains(chart1Xml, "tickLblPos val=\"low\"");
        StringAssert.Contains(chart1Xml, "0F172A", "Light slide chart must use dark ink color, not white/default.");

        // Slide 4: ordered list startAt="3", nested lvl="1", preserved indented syntax-highlighted code lines, and object-fit: cover <a:srcRect>.
        var s4Xml = ReadZipEntry(zip, "ppt/slides/slide4.xml");
        StringAssert.Contains(s4Xml, "startAt=\"3\"");
        StringAssert.Contains(s4Xml, "lvl=\"1\"");
        var hasIndentedCodeLine = System.Xml.Linq.XDocument.Parse(s4Xml, System.Xml.Linq.LoadOptions.PreserveWhitespace)
            .Descendants()
            .Where(e => e.Name.LocalName == "p")
            .Any(p => string.Concat(p.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value))
                .Contains("    var indented = x + 2;", StringComparison.Ordinal));
        Assert.IsTrue(hasIndentedCodeLine, "Expected preserved 4-space indented C# line across syntax-highlighted runs.");
        StringAssert.Contains(s4Xml, "<a:srcRect ");
        StringAssert.Contains(s4Xml, "prst=\"roundRect\"");
    }

    [TestMethod]
    public async Task EditablePptx_CodeAltaSampleDeck_ValidatesOpenXml2021AndPreservesLightSlidesKpisAndChart()
    {
        if (!PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");

        var sampleDeck = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "CodeAlta.Catalog", "BuiltinSkills", "artifact-slides", "samples", "codealta-presentation"));
        if (!Directory.Exists(sampleDeck))
            Assert.Inconclusive($"Sample deck not found at {sampleDeck}");

        // Copy to temp so the test never mutates the repository sample folder.
        var workDeck = Path.Combine(_root, "codealta-pres");
        CopyDirectory(sampleDeck, workDeck);

        var service = CreateService();
        var outPptx = Path.Combine(_root, "codealta-pres.pptx");
        await service.ExportAsync(workDeck, SlidesPptxExporter.FormatId, outPptx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);

        AssertOpenXmlValid(outPptx);

        using var zip = ZipFile.OpenRead(outPptx);

        // Slide 1: wordmark + command pill + trust row present as native editable text.
        var s1 = ReadZipEntry(zip, "ppt/slides/slide1.xml");
        StringAssert.Contains(s1, "Code");
        StringAssert.Contains(s1, "Alta");
        StringAssert.Contains(s1, "No telemetry");
        StringAssert.Contains(s1, "curl -fsSL");

        // Slide 3: all KPI values present as native editable text (single line, no stray <a:br/> splitting 50 and /51).
        var s3 = ReadZipEntry(zip, "ppt/slides/slide3.xml");
        StringAssert.Contains(s3, ">50<");
        StringAssert.Contains(s3, ">/51<");
        StringAssert.Contains(s3, "−12");
        StringAssert.Contains(s3, ">%<");

        // Light-mode slides (#7, #11, #18, #20, #26, #28, #33, #35) must carry light overrideClrMapping.
        foreach (var slideNum in new[] { 7, 11, 18, 20, 26, 28, 33, 35 })
        {
            var sXml = ReadZipEntry(zip, $"ppt/slides/slide{slideNum}.xml");
            StringAssert.Contains(sXml, "overrideClrMapping", $"Light-mode slide #{slideNum} must override dark master clrMap.");
            StringAssert.Contains(sXml, "bg1=\"lt1\" tx1=\"dk1\"", $"Light-mode slide #{slideNum} must set light bg1/dark tx1.");
        }

        // Slide 15 chart: light ink text on dark slide + explicit 0..60 Y-axis scaling.
        var chart1 = ReadZipEntry(zip, "ppt/charts/chart1.xml");
        StringAssert.Contains(chart1, "EAF2FF");
        StringAssert.Contains(chart1, "<c:min val=\"0\"");
        StringAssert.Contains(chart1, "<c:max val=\"60\"");

        // Slide 30: animated fleet-in-action.svg must NOT emit asvg:svgBlip (uses crisp rendered PNG still instead).
        var s30Rels = ReadZipEntry(zip, "ppt/slides/_rels/slide30.xml.rels");
        var s30Xml = ReadZipEntry(zip, "ppt/slides/slide30.xml");
        StringAssert.Contains(s30Xml, "One fleet, encrypted end to end.");
        Assert.AreEqual(1, Regex.Matches(s30Rels, "\\.svg\"").Count, "Only the static chrome logo SVG should be linked as .svg on slide 30, never the animated fleet diagram.");

        // Slide 36: pill cloud items exist as native editable text.
        var s36 = ReadZipEntry(zip, "ppt/slides/slide36.xml");
        StringAssert.Contains(s36, "Plan mode");
        StringAssert.Contains(s36, "Config recovery");
    }

    private static byte[] BuildMinimal2x1Png()
    {
        // Valid 4x2 (2:1 aspect ratio) RGBA PNG (cyan + purple pixels) for object-fit aspect ratio tests.
        return Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAYAAAB/qH1jAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAWSURBVBhXY2D4//8/CDcwNIAxA7oAAFkNE/HvymCfAAAAAElFTkSuQmCC");
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }
}
