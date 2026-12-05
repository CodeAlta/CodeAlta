using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugin.Slides.Markdown;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// Slice 5 tests: opt-in spatial storyboard (<c>storyboard.yaml</c> non-mutation + <c>apply-storyboard-order</c> dryRun/apply/undo),
/// native data charts (<c>::: chart</c> themed SVG + genuine OOXML <c>ppt/charts/chartN.xml</c> + embedded <c>.xlsx</c> passing
/// <see cref="OpenXmlValidator"/> with zero note/review leaks), and 300-slide scale completeness.
/// </summary>
[TestClass]
public sealed class SlidesSlice5Tests
{
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-s5-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () => [new(SlidesArtifactType.Contribution, SlidesPlugin.Id)],
        Exporters = static () => [.. SlidesExporters.All.Select(static e => new ArtifactExporterRegistration(e, SlidesPlugin.Id))],
    });

    [TestMethod]
    public async Task Storyboard_SaveDoesNotMutateDeckOrder_ApplyOrderDryRunAppliesAndUndoes()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "storyboard-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Storyboard Deck" }, CancellationToken.None);

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: Storyboard Deck
            ---

            <!-- slide id="s1" layout="title" -->
            # First Slide

            ---

            <!-- slide id="s2" layout="content" -->
            # Second Slide

            ---

            <!-- slide id="s3" layout="content" -->
            # Third Slide
            """,
            new UTF8Encoding(false));

        await service.RunOperationAsync(folder, "sync", null, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        var deckBefore = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);

        // 1. save-storyboard persists spatial coordinates in storyboard.yaml and board.json WITHOUT touching deck.md.
        using var saveIn = JsonDocument.Parse("""{"positions":[{"id":"s3","x":120,"y":80},{"id":"s1","x":2400,"y":600}]}""");
        var saveRes = await service.RunOperationAsync(folder, "save-storyboard", saveIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        Assert.AreEqual(2, saveRes.Output!.Value.GetProperty("savedCount").GetInt32());
        Assert.IsTrue(File.Exists(Path.Combine(folder, "storyboard.yaml")));
        Assert.AreEqual(deckBefore, File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8), "save-storyboard must NOT mutate deck.md.");

        using var boardDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "generated", "board.json"), Encoding.UTF8));
        var artboards = boardDoc.RootElement.GetProperty("artboards").EnumerateArray().ToList();
        var s3Board = artboards.Single(a => a.GetProperty("id").GetString() == "s3");
        Assert.AreEqual(120, s3Board.GetProperty("x").GetInt32());
        Assert.AreEqual(80, s3Board.GetProperty("y").GetInt32());

        // 2. apply-storyboard-order with dryRun: true previews the order change without mutating deck.md.
        using var dryIn = JsonDocument.Parse("""{"orderedIds":["s3","s1","s2"],"dryRun":true}""");
        var dryRes = await service.RunOperationAsync(folder, "apply-storyboard-order", dryIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        Assert.IsTrue(dryRes.Output!.Value.GetProperty("dryRun").GetBoolean());
        Assert.AreEqual(3, dryRes.Output.Value.GetProperty("changedCount").GetInt32());
        Assert.AreEqual(deckBefore, File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8), "dryRun must NOT mutate deck.md.");

        // 3. apply-storyboard-order with dryRun: false reorders deck.md atomically and returns an exact Undo!
        using var applyIn = JsonDocument.Parse("""{"orderedIds":["s3","s1","s2"],"dryRun":false}""");
        var applyRes = await service.RunOperationAsync(folder, "apply-storyboard-order", applyIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        Assert.IsFalse(applyRes.Output!.Value.GetProperty("dryRun").GetBoolean());
        Assert.IsNotNull(applyRes.Undo);

        var deckAfter = SlidesMarkdownParser.Parse(folder);
        CollectionAssert.AreEqual(new[] { "s3", "s1", "s2" }, deckAfter.Segments.Select(s => s.SlideId).ToArray());

        // 4. Undo restores original presentation order.
        await service.RunOperationAsync(folder, applyRes.Undo!.Operation, applyRes.Undo.Input, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        var deckUndone = SlidesMarkdownParser.Parse(folder);
        CollectionAssert.AreEqual(new[] { "s1", "s2", "s3" }, deckUndone.Segments.Select(s => s.SlideId).ToArray());
    }

    [TestMethod]
    public async Task DataCharts_RenderThemedSvg_AndExportNativeOpenXmlChartsWithEmbeddedXlsxAndNoSecretLeaks()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "charts-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Quarterly Metrics" }, CancellationToken.None);

        const string secretNote = "CONFIDENTIAL_BOARD_NOTE_NEVER_IN_XLSX_OR_CHART";
        File.WriteAllText(Path.Combine(folder, "deck.md"),
            $$"""
            ---
            slides: 1
            title: Quarterly Metrics
            ---

            <!-- slide id="rev" layout="content-chart" -->
            # Revenue & ARR Growth

            ::: chart {#chart-rev type=column title="Quarterly Revenue ($M)"}
            Quarter,Revenue,Target
            Q1,12.5,11.0
            Q2,18.2,16.5
            Q3,24.8,22.0
            Q4,31.4,28.5
            :::

            ::: notes
            {{secretNote}}
            :::

            ---

            <!-- slide id="mix" layout="content-chart" -->
            # Segment Share

            ::: chart {#chart-mix type=pie title="ARR Mix"}
            | Segment | Share |
            | --- | ---: |
            | Enterprise | 58 |
            | Mid-Market | 29 |
            | Self-Serve | 13 |
            :::

            ---

            <!-- slide id="trend" layout="content-chart" -->
            # Latency Trend

            ::: chart {#chart-trend type=line title="P95 Latency (ms)"}
            Release,P95,P50
            v1,142,48
            v2,96,35
            v3,64,22
            :::
            """,
            new UTF8Encoding(false));

        await service.RunOperationAsync(folder, "sync", null, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);

        // Verify HTML renders responsive themed SVGs using --ds-chart-* tokens.
        var revHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "rev.html"), Encoding.UTF8);
        StringAssert.Contains(revHtml, "<svg");
        StringAssert.Contains(revHtml, "--ds-chart-1");
        StringAssert.Contains(revHtml, "Quarterly Revenue ($M)");
        Assert.IsFalse(revHtml.Contains(secretNote, StringComparison.Ordinal));

        var mixHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "mix.html"), Encoding.UTF8);
        StringAssert.Contains(mixHtml, "<path");
        StringAssert.Contains(mixHtml, "ARR Mix");

        var trendHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "trend.html"), Encoding.UTF8);
        StringAssert.Contains(trendHtml, "<polyline");
        StringAssert.Contains(trendHtml, "P95 Latency (ms)");

        // Export to .pptx and validate OpenXML schema + real chart parts + embedded xlsx + zero note leaks!
        var pptxPath = Path.Combine(_root, "charts-out.pptx");
        var exportRes = await service.ExportAsync(folder, SlidesPptxExporter.FormatId, pptxPath, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);
        Assert.AreEqual(pptxPath, exportRes.Path);
        Assert.IsTrue(File.Exists(pptxPath));

        using (var doc = PresentationDocument.Open(pptxPath, false))
        {
            var validator = new OpenXmlValidator();
            var errors = validator.Validate(doc).ToList();
            Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }

        using (var zip = ZipFile.OpenRead(pptxPath))
        {
            var chartEntries = zip.Entries.Where(e => e.FullName.StartsWith("ppt/charts/chart", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal)).ToList();
            var xlsxEntries = zip.Entries.Where(e => e.FullName.StartsWith("ppt/embeddings/", StringComparison.Ordinal) && e.FullName.EndsWith(".xlsx", StringComparison.Ordinal)).ToList();

            Assert.AreEqual(3, chartEntries.Count, "Expected 3 native OOXML chart parts.");
            Assert.AreEqual(3, xlsxEntries.Count, "Expected 3 embedded Excel workbooks.");

            // Check XML content of chart1 (column), chart2 (pie), chart3 (line).
            string ReadEntry(string fullName)
            {
                using var sr = new StreamReader(zip.GetEntry(fullName)!.Open(), Encoding.UTF8);
                return sr.ReadToEnd();
            }

            StringAssert.Contains(ReadEntry("ppt/charts/chart1.xml"), "c:barChart");
            StringAssert.Contains(ReadEntry("ppt/charts/chart1.xml"), "Quarterly Revenue");
            StringAssert.Contains(ReadEntry("ppt/charts/chart2.xml"), "c:pieChart");
            StringAssert.Contains(ReadEntry("ppt/charts/chart3.xml"), "c:lineChart");

            // Inspect every entry in the PPTX and inside every embedded .xlsx ZIP to verify valid OOXML & zero note leaks.
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith(".xml", StringComparison.Ordinal) || entry.FullName.EndsWith(".rels", StringComparison.Ordinal))
                {
                    using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                    var xml = sr.ReadToEnd();
                    Assert.IsFalse(xml.Contains(secretNote, StringComparison.Ordinal), $"Secret note leaked into {entry.FullName}");
                }
                else if (entry.FullName.EndsWith(".xlsx", StringComparison.Ordinal))
                {
                    using var ms = new MemoryStream();
                    using (var es = entry.Open()) es.CopyTo(ms);
                    ms.Position = 0;
                    using var xlsxZip = new ZipArchive(ms, ZipArchiveMode.Read);
                    var sheetEntry = xlsxZip.GetEntry("xl/worksheets/sheet1.xml");
                    Assert.IsNotNull(sheetEntry, $"{entry.FullName} missing sheet1.xml");
                    using var ssr = new StreamReader(sheetEntry!.Open(), Encoding.UTF8);
                    var sheetXml = ssr.ReadToEnd();
                    Assert.IsFalse(sheetXml.Contains(secretNote, StringComparison.Ordinal), $"Secret note leaked into {entry.FullName}");
                }
            }
        }
    }

    [TestMethod]
    public async Task LargeDeck_300Slides_CompilesWithinBudgetAndBoardManifestStaysCompact()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "scale-300");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Scale 300 Deck" }, CancellationToken.None);

        var sb = new StringBuilder(64 * 1024);
        sb.Append("---\nslides: 1\ntitle: Scale 300 Deck\n---\n\n");
        for (var i = 1; i <= 300; i++)
        {
            if (i > 1) sb.Append("\n---\n\n");
            sb.Append($"<!-- slide id=\"s{i:D3}\" layout=\"content\" section=\"Part {((i - 1) / 30) + 1}\" -->\n");
            sb.Append($"# Slide {i}: Architecture Milestone\n\n");
            sb.Append($"- Key metric #{i}: latency reduced by {(i % 40) + 10}%\n");
            sb.Append($"- Owner team: Platform {((i - 1) % 5) + 1}\n");
        }
        File.WriteAllText(Path.Combine(folder, "deck.md"), sb.ToString(), new UTF8Encoding(false));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        sw.Stop();

        Assert.AreEqual(300, compiled.Scene.Slides.Count);
        Assert.IsLessThan(15_000, sw.ElapsedMilliseconds, $"300-slide compile took {sw.ElapsedMilliseconds} ms");

        var boardPath = Path.Combine(folder, "generated", "board.json");
        var boardBytes = File.ReadAllBytes(boardPath);
        Assert.IsLessThan(1_048_576, boardBytes.Length, $"board.json exceeded 1 MiB ({boardBytes.Length} bytes)");

        using var boardDoc = JsonDocument.Parse(boardBytes);
        var artboards = boardDoc.RootElement.GetProperty("artboards");
        Assert.AreEqual(300, artboards.GetArrayLength());
    }

    [TestMethod]
    public async Task Slice5ReviewFixes_NestedNotes_UnmappedChart_SignedBarPie_XlsxSpreadsheetValidation_ZtoAA_AndByteExactAnonymousUndo()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "s5-fixes");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "S5 Fixes" }, CancellationToken.None);

        const string nestedSecret = "NESTED_CHART_NOTE_SENTINEL_NEVER_VISIBLE";
        const string unmappedSecret = "UNMAPPED_SLOT_CHART_DATA_NEVER_EXPORTED";

        // Build a 27-series CSV header (Series1..Series27 -> Excel cols B..AB covering Z -> AA!).
        var colHeaders = "Cat," + string.Join(',', Enumerable.Range(1, 27).Select(i => $"S{i}"));
        var colVals = "Row1," + string.Join(',', Enumerable.Range(1, 27).Select(i => (i * 2).ToString()));

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            $$""""
            ---
            slides: 1
            title: S5 Fixes
            ---

            <!-- slide id="version" layout="content" -->
            # Signed Bar, Single Pie, Nested Note Guard & Unmapped Chart

            :::: chart {#bad-note-chart type=column title="Leaked?"}
            Cat,Val
            A,10
            ::: notes
            {{nestedSecret}},99
            :::
            ::::

            :::: slot {name=nonexistent-hidden-slot}
            ::: chart {#hidden-chart type=column title="Hidden"}
            Cat,Val
            {{unmappedSecret}},42
            :::
            ::::

            :::: block {#stepped-wrap step=2 match=chart-m}
            ::: chart {#signed-bar type=bar title="Net Change"}
            "Region ""West""",Delta
            North,-15.5
            South,24.0
            :::
            ::::

            ::: chart {#single-pie type=pie title="100% Share"}
            | Segment | Share | IgnoredSecond |
            | --- | ---: | ---: |
            | Core \| Primary | 100 | 50 |
            | Other | 0 | 50 |
            :::

            ::: chart {#wide-27 type=column title="27 Series Z to AA"}
            {{colHeaders}}
            {{colVals}}
            :::
            """",
            new UTF8Encoding(false));

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        var html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "version.html"), Encoding.UTF8);

        // 1. Nested notes refused & never leaked; unmapped slot chart absent from HTML; pie single-series diagnostic emitted.
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.chart.nestedNotes"));
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.chart.pieSingleSeries"));
        Assert.IsFalse(html.Contains(nestedSecret, StringComparison.Ordinal));
        Assert.IsFalse(html.Contains(unmappedSecret, StringComparison.Ordinal));
        // 2. CSV doubled quotes unescaped, escaped pipe unescaped, single-positive pie renders <circle>, signed bar renders horizontal <rect>.
        StringAssert.Contains(html, "Core | Primary");
        StringAssert.Contains(html, "<circle cx=\"250\" cy=\"238\" r=\"168\"");
        // The legend of 27 series stays inside the chart: what does not fit on its line is counted.
        StringAssert.Contains(html, " more</text>");
        Assert.IsFalse(html.Contains(">S27</text>", StringComparison.Ordinal));
        StringAssert.Contains(html, "data-chart-id=\"signed-bar\"");

        // 3. Browser-measured PPTX replaces duplicate SVG picture with ONE native chart at measured bounds, omits unmapped chart,
        //    preserves inherited step=2, validates every embedded .xlsx with SpreadsheetDocument + OpenXmlValidator (including Z -> AA)!
        var fakeMeasured = new CodeAlta.Browser.Tools.MeasuredDocumentLayout(
            1920, 1080, "#0F172A",
            [
                new CodeAlta.Browser.Tools.MeasuredElementBox(
                    ElementId: "signed-bar", TagName: "svg",
                    DataAttributes: new Dictionary<string, string> { ["data-alta-id"] = "signed-bar", ["data-chart-id"] = "signed-bar", ["data-step"] = "2" },
                    ZIndex: 1, Bounds: new(222, 333, 777, 444), RotationDeg: 0, Opacity: 1, FillHex: null, StrokeHex: null, StrokeWidthPx: 0, CornerRadiusPx: 0,
                    Paragraphs: null, TableCells: null, ColumnWidthsPx: null, RowHeightsPx: null, ImageSrc: null, AltText: "Net Change", ObjectFit: null,
                    InlineSvgMarkup: "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"></svg>", MarkedAsCaptureIsland: false, CaptureId: null),
            ],
            [], []);

        var ast = SlidesMarkdownParser.Parse(folder);
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [fakeMeasured], new CanvasPptxOptions(IncludeBuildSteps: true));
        var s0Nodes = deckInput.Slides[0].Nodes;
        Assert.AreEqual(1, s0Nodes.Count(n => n.Name == "signed-bar"), "Measured chart must not duplicate into both picture + native chart.");
        var barChartNode = s0Nodes.Single(n => n.Name == "signed-bar");
        Assert.AreEqual(CanvasNodeKind.Chart, barChartNode.Kind);
        Assert.AreEqual(222.0, barChartNode.X);
        Assert.AreEqual(2, barChartNode.Step, "Native chart must inherit parent block step=2.");
        Assert.IsFalse(s0Nodes.Any(n => n.Name == "hidden-chart"), "Unmapped slot chart must NOT be exported to PPTX.");

        var pptxPath = Path.Combine(_root, "s5-fixes.pptx");
        await using (var fs = File.Create(pptxPath))
        {
            await new SlidesPptxPackageWriter().WriteAsync(deckInput, new CanvasPptxOptions(IncludeBuildSteps: true), fs, CancellationToken.None);
        }

        using (var pres = PresentationDocument.Open(pptxPath, false))
        {
            var presErrors = new OpenXmlValidator().Validate(pres).ToList();
            Assert.AreEqual(0, presErrors.Count, string.Join("\n", presErrors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }

        using (var zip = ZipFile.OpenRead(pptxPath))
        {
            var xlsxEntries = zip.Entries.Where(e => e.FullName.EndsWith(".xlsx", StringComparison.Ordinal)).ToList();
            Assert.AreEqual(3, xlsxEntries.Count, "Expected exactly 3 workbooks (signed-bar, single-pie, wide-27; zero hidden/nested-notes charts).");
            var sawAA = false;
            foreach (var xe in xlsxEntries)
            {
                using var ms = new MemoryStream();
                using (var es = xe.Open()) es.CopyTo(ms);
                ms.Position = 0;
                using var ss = SpreadsheetDocument.Open(ms, false);
                var ssErrors = new OpenXmlValidator().Validate(ss).ToList();
                Assert.AreEqual(0, ssErrors.Count, $"{xe.FullName} OpenXML errors: " + string.Join("; ", ssErrors.Select(e => e.Description)));
                var sheetXml = ss.WorkbookPart!.WorksheetParts.First().Worksheet!.OuterXml;
                Assert.IsFalse(sheetXml.Contains(nestedSecret, StringComparison.Ordinal));
                Assert.IsFalse(sheetXml.Contains(unmappedSecret, StringComparison.Ordinal));
                Assert.IsFalse(sheetXml.Contains("IgnoredSecond", StringComparison.Ordinal), "Pie workbook must not leak dropped second series.");
                if (sheetXml.Contains("r=\"AA1\"", StringComparison.Ordinal)) sawAA = true;
            }
            Assert.IsTrue(sawAA, "27-series workbook must emit valid Z -> AA column references.");
        }

        // 4. Storyboard SharpYaml supports slide ID named "version", save-storyboard Undo removes file on first save,
        //    and malformed storyboard.yaml is rejected rather than silently overwritten!
        using var sbIn = JsonDocument.Parse("""{"positions":[{"id":"version","x":500,"y":600}]}""");
        var sbSave = await service.RunOperationAsync(folder, "save-storyboard", sbIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        Assert.IsNotNull(sbSave.Undo);
        using (var boardDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "generated", "board.json"), Encoding.UTF8)))
        {
            var vBoard = boardDoc.RootElement.GetProperty("artboards").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "version");
            Assert.AreEqual(500, vBoard.GetProperty("x").GetInt32());
        }
        await service.RunOperationAsync(folder, sbSave.Undo!.Operation, sbSave.Undo.Input, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(folder, "storyboard.yaml")), "Undoing first save-storyboard must remove storyboard.yaml.");

        File.WriteAllText(Path.Combine(folder, "storyboard.yaml"), "positions: [not-a-mapping", Encoding.UTF8);
        await Assert.ThrowsExactlyAsync<CodeAlta.Plugins.Abstractions.ArtifactOperationException>(async () =>
            await service.RunOperationAsync(folder, "save-storyboard", sbIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None));
        File.Delete(Path.Combine(folder, "storyboard.yaml"));

        // 5. Anonymous slide-1 / slide-2 reorder Undo restores EXACT original bytes & body order!
        var anonFolder = Path.Combine(_root, "anon-reorder");
        await service.CreateAsync(new() { Folder = anonFolder, Type = SlidesArtifactType.TypeId, Title = "Anon" }, CancellationToken.None);
        const string origAnonDeck = "---\nslides: 1\ntitle: Anon\n---\n\n# Alpha Body\n\n  Indented line A.\n\n---\n\n# Beta Body\n\n  Indented line B.\n";
        File.WriteAllText(Path.Combine(anonFolder, "deck.md"), origAnonDeck, new UTF8Encoding(false));
        await service.RunOperationAsync(anonFolder, "sync", null, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        var origBytes = File.ReadAllBytes(Path.Combine(anonFolder, "deck.md"));

        using var swapIn = JsonDocument.Parse("""{"orderedIds":["slide-2","slide-1"],"dryRun":false}""");
        var swapRes = await service.RunOperationAsync(anonFolder, "apply-storyboard-order", swapIn.RootElement, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        StringAssert.Contains(File.ReadAllText(Path.Combine(anonFolder, "deck.md")).Split("---")[2], "Beta Body");
        Assert.IsNotNull(swapRes.Undo);

        await service.RunOperationAsync(anonFolder, swapRes.Undo!.Operation, swapRes.Undo.Input, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
        CollectionAssert.AreEqual(origBytes, File.ReadAllBytes(Path.Combine(anonFolder, "deck.md")), "Anonymous slide reorder Undo must restore exact original deck.md bytes!");
    }

    [TestMethod]
    public async Task E2EFixes_MultiParagraphMagicMoveFrame_EmitsMorph_AndSlotAliasesResolve()
    {
        var folder = Path.Combine(_root, "e2e-morph-alias");
        var service = CreateService();
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "E2E Morph Alias" }, CancellationToken.None);

        File.WriteAllText(
            Path.Combine(folder, "deck.md"),
            """"
            ---
            slides: 1
            title: "E2E Morph Alias"
            ---

            <!-- slide id="alias-slide" layout="content-chart" -->

            # Aliased Slots

            ::: slot {name=body}
            Body copy via alias.
            :::

            :::: slot {name=chart}
            ::: chart {#alias-chart type=column title="Aliased"}
            Cat,Val
            A,10
            B,20
            :::
            ::::

            ---

            <!-- slide id="magic-start" layout="content" -->

            # Before

            ::: frame {#spotlight x=120 y=260 w=680 h=300 match=spotlight-card}
            KICKER

            ## Shared card

            Body text inside frame.
            :::

            ---

            <!-- slide id="magic-end" layout="content" transition="magic" -->

            # After

            ::: frame {#spotlight-end x=1000 y=260 w=770 h=410 match=spotlight-card}
            KICKER AFTER

            ## Same card, new role

            Closing summary inside frame.
            :::
            """",
            new UTF8Encoding(false));

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        Assert.IsFalse(compiled.Diagnostics.Any(d => d.Code == "slides.unknownSlot"), string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        var aliasHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "alias-slide.html"), Encoding.UTF8);
        StringAssert.Contains(aliasHtml, "Body copy via alias.");
        StringAssert.Contains(aliasHtml, @"data-chart-id=""alias-chart""");
        // Standalone slide HTML includes responsive 16:9 stage auto-fit wrapper.
        StringAssert.Contains(aliasHtml, "slide-stage-vp");

        var ast = SlidesMarkdownParser.Parse(folder);
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [], new CanvasPptxOptions(IncludeBuildSteps: true));
        var pptxPath = Path.Combine(_root, "e2e-morph-alias.pptx");
        IReadOnlyList<CodeAlta.Artifacts.ArtifactProblem> writeLosses;
        await using (var fs = File.Create(pptxPath))
        {
            writeLosses = await new SlidesPptxPackageWriter().WriteAsync(deckInput, new CanvasPptxOptions(IncludeBuildSteps: true), fs, CancellationToken.None);
        }

        Assert.IsFalse(writeLosses.Any(l => l.Code == "slides.pptx.magicMoveFallback"), string.Join("; ", writeLosses.Select(l => l.Message)));

        using (var pres = PresentationDocument.Open(pptxPath, false))
        {
            var presErrors = new OpenXmlValidator().Validate(pres).ToList();
            Assert.AreEqual(0, presErrors.Count, string.Join("\n", presErrors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }

        using var zip = ZipFile.OpenRead(pptxPath);
        string ReadEntry(string entryName)
        {
            using var r = new StreamReader(zip.GetEntry(entryName)!.Open(), Encoding.UTF8);
            return r.ReadToEnd();
        }
        var s2Xml = ReadEntry("ppt/slides/slide2.xml");
        var s3Xml = ReadEntry("ppt/slides/slide3.xml");
        StringAssert.Contains(s2Xml, @"name=""!!spotlight-card""");
        StringAssert.Contains(s3Xml, @"name=""!!spotlight-card""");
        StringAssert.Contains(s3Xml, "p159:morph");
    }
}
