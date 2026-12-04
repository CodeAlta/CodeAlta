using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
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
}
