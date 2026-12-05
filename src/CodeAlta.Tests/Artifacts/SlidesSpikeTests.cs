using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using CodeAlta.Artifacts.Export;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class SlidesSpikeTests
{
    private const string PrivateNotesSentinel = "SUPER_SECRET_SPEAKER_NOTE_DO_NOT_LEAK_9421";
    private const string NestedNotesSentinel = "NESTED_SECRET_NOTE_MUST_NEVER_LEAK_7741";

    private const string SixSlideMixedFixture =
        "---\r\n" +
        "slides: 1\r\n" +
        "title: Architecture Spike Deck\r\n" +
        "canvas: { width: 1920, height: 1080 }\r\n" +
        "defaults: { layout: content, transition: fade, mode: dark }\r\n" +
        "chrome: { footer: \"Confidential Architecture\", number: true }\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"intro\" layout=\"title\" section=\"Overview\" -->\r\n" +
        "# Make decks **smaller** and sharper 🚀 {#headline}\r\n" +
        "\r\n" +
        "Untouched subtitle with mixed LF line.\n" +
        "\r\n" +
        "::: notes\r\n" +
        PrivateNotesSentinel + "\r\n" +
        ":::\r\n" +
        "\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"metrics\" layout=\"two-column\" section=\"Evidence\" -->\r\n" +
        "# Measured Numbers\r\n" +
        "\r\n" +
        "::: slot {name=left}\r\n" +
        "| Metric | Before | After |\r\n" +
        "| --- | ---: | ---: |\r\n" +
        "| Fidelity | Raster | Native XML |\r\n" +
        "| Latency | 420ms | 18ms |\r\n" +
        "\r\n" +
        "::: notes\r\n" +
        NestedNotesSentinel + "\r\n" +
        ":::\r\n" +
        ":::\r\n" +
        "\r\n" +
        "::: slot {name=right}\r\n" +
        "```markdown\r\n" +
        "---\r\n" +
        "This fence dash MUST NOT split slides!\r\n" +
        "---\r\n" +
        "```\r\n" +
        "Literal inline comment opener `<!--` must not swallow later slides.\r\n" +
        ":::\r\n" +
        "\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"orbit\" layout=\"content\" section=\"Living Diagrams\" -->\r\n" +
        "# Orbit Loop\r\n" +
        "\r\n" +
        "::: frame {#orbit-diagram x=\"0160\" y=220 w=640 h=360 layer=1 still=1500ms}\r\n" +
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 200 100\" onclick=\"alert(1)\"><script>evil()</script><circle cx=\"50\" cy=\"50\" r=\"20\" fill=\"#2563EB\"><animate attributeName=\"cx\" from=\"50\" to=\"150\" dur=\"3s\" repeatCount=\"indefinite\"/></circle></svg>\r\n" +
        ":::\r\n" +
        "\r\n" +
        "::: frame {#orbit-caption x=840 y=260 w=760 h=180 layer=2 match=summary}\r\n" +
        "Caption stays native text while the SVG exports cleanly.\r\n" +
        ":::\r\n" +
        "\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"match-next\" layout=\"content\" transition=\"magic\" -->\r\n" +
        "# Matched Frame\r\n" +
        "\r\n" +
        "<!--\r\n" +
        "---\r\n" +
        "Multiline HTML comment containing --- MUST NOT split slides.\r\n" +
        "-->\r\n" +
        "\r\n" +
        "::: frame {#orbit-caption-2 x=200 y=320 w=960 h=180 layer=2 match=summary}\r\n" +
        "Matched frame on slide 4.\r\n" +
        ":::\r\n" +
        "\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"skipped-slide\" skip=\"true\" -->\r\n" +
        "# Backup Appendix\r\n" +
        "\r\n" +
        "SKIPPED_SLIDE_SECRET_PAYLOAD\r\n" +
        "\r\n" +
        "---\r\n" +
        "\r\n" +
        "<!-- slide id=\"closing\" layout=\"content\" -->\r\n" +
        "Setext Heading Must Not Split\r\n" +
        "---\r\n" +
        "\r\n" +
        "Final slide body.\r\n";

    [TestMethod]
    public void Parser_RespectsFencesCommentsSetextNestedNotesAndExactSpans()
    {
        var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(SixSlideMixedFixture)).ToArray();
        var ast = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", bomBytes);

        // Expect ONLY the intentional slides.nestedNotes diagnostic; zero parse errors.
        Assert.AreEqual(1, ast.Diagnostics.Count, string.Join("; ", ast.Diagnostics.Select(d => d.Message)));
        Assert.AreEqual("slides.nestedNotes", ast.Diagnostics[0].Code);
        Assert.IsTrue(ast.HasUtf8Bom);
        Assert.AreEqual("\r\n", ast.DefaultLineEnding);
        Assert.AreEqual("Architecture Spike Deck", ast.Frontmatter.Title);
        Assert.AreEqual(6, ast.Segments.Count, "Expected exactly 6 slides (fenced ---, inline `<!--`, multiline HTML comment ---, and Setext --- must not split).");
        Assert.AreEqual("intro", ast.Segments[0].SlideId);
        Assert.AreEqual(PrivateNotesSentinel, ast.Segments[0].NotesMarkdown);
        Assert.IsTrue(ast.Segments[4].Header.Skip);
        Assert.AreEqual("closing", ast.Segments[5].SlideId);
    }

    [TestMethod]
    public void SourcePatcher_WordEditAndFrameMove_PreserveEveryUnrelatedByteAndUndoExact()
    {
        var originalBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(SixSlideMixedFixture)).ToArray();
        var ast = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", originalBytes);

        var headline = ast.Segments[0].Nodes.Single(n => n.NodeId == "headline");
        StringAssert.Contains(headline.MarkdownText, "**smaller**");

        // 1. Patch one emphasized word in the title (preserving UTF-8 BOM, astral emoji, mixed LF/CRLF, SVG, table).
        var replacedText = headline.MarkdownText.Replace("**smaller**", "**shorter**", StringComparison.Ordinal);
        var patch = SlidesSourcePatcher.ReplaceTextSpan(ast, "intro", "headline", headline.SpanSha256, headline.StructuralGuardSha256, replacedText);
        var afterBytes = patch.UpdatedFiles[SlidesMarkdownParser.RootFileName];

        Assert.IsTrue(afterBytes.Take(3).SequenceEqual(Encoding.UTF8.GetPreamble()), "UTF-8 BOM must be preserved.");
        var afterText = Encoding.UTF8.GetString(afterBytes, 3, afterBytes.Length - 3);
        StringAssert.Contains(afterText, "# Make decks **shorter** and sharper 🚀 {#headline}");
        StringAssert.Contains(afterText, "Untouched subtitle with mixed LF line.\n\r\n");

        // 2. Stale beforeHash AND structural-guard layout change must both be refused cleanly.
        var astAfter = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", afterBytes);
        var staleHashEx = Assert.ThrowsExactly<ArtifactOperationException>(() =>
            SlidesSourcePatcher.ReplaceTextSpan(astAfter, "intro", "headline", headline.SpanSha256, headline.StructuralGuardSha256, "stale"));
        Assert.AreEqual("conflict.spanChanged", staleHashEx.Code);

        var changedLayoutBytes = Encoding.UTF8.GetBytes(SixSlideMixedFixture.Replace("layout=\"title\"", "layout=\"content\"", StringComparison.Ordinal));
        var astChangedLayout = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", changedLayoutBytes);
        var layoutDriftEx = Assert.ThrowsExactly<ArtifactOperationException>(() =>
            SlidesSourcePatcher.ReplaceTextSpan(astChangedLayout, "intro", "headline", headline.SpanSha256, headline.StructuralGuardSha256, replacedText));
        Assert.AreEqual("conflict.structureChanged", layoutDriftEx.Code);

        // 3. Undo carrying post-edit hash must restore the EXACT original byte array.
        var undoInput = patch.InverseUndo.Input!.Value;
        var undoPatch = SlidesSourcePatcher.ReplaceTextSpan(
            astAfter,
            undoInput.GetProperty("slideId").GetString()!,
            undoInput.GetProperty("nodeId").GetString()!,
            undoInput.GetProperty("beforeHash").GetString()!,
            undoInput.GetProperty("structuralGuard").GetString(),
            undoInput.GetProperty("text").GetString()!);
        CollectionAssert.AreEqual(originalBytes, undoPatch.UpdatedFiles[SlidesMarkdownParser.RootFileName]);

        // 4. Duplicate frame IDs in one batch are rejected before splicing.
        var orbitFrame = ast.Segments[2].Nodes.Single(n => n.NodeId == "orbit-diagram");
        var dupEx = Assert.ThrowsExactly<ArtifactOperationException>(() =>
            SlidesSourcePatcher.PatchFrameAttributes(ast, "orbit", [
                new FramePatchItem("orbit-diagram", orbitFrame.SpanSha256, X: 240),
                new FramePatchItem("orbit-diagram", orbitFrame.SpanSha256, Y: 280),
            ]));
        Assert.AreEqual("slides.duplicateFramePatch", dupEx.Code);

        // 5. Moving a frame touches ONLY its opening line, AND applying its Undo restores quoted `x="0160"` byte-identically!
        var framePatch = SlidesSourcePatcher.PatchFrameAttributes(ast, "orbit", [
            new FramePatchItem("orbit-diagram", orbitFrame.SpanSha256, X: 240, Y: 280, ExpectedStructuralGuard: orbitFrame.StructuralGuardSha256),
        ]);
        var movedBytes = framePatch.UpdatedFiles[SlidesMarkdownParser.RootFileName];
        var movedText = Encoding.UTF8.GetString(movedBytes, 3, movedBytes.Length - 3);
        StringAssert.Contains(movedText, "::: frame {#orbit-diagram x=240 y=280 w=640 h=360 layer=1 still=1500ms}");

        var astMoved = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", movedBytes);
        var frameUndoItem = framePatch.InverseUndo.Input!.Value.GetProperty("items")[0];
        var frameUndoPatch = SlidesSourcePatcher.PatchFrameAttributes(astMoved, "orbit", [
            new FramePatchItem(
                NodeId: frameUndoItem.GetProperty("nodeId").GetString()!,
                ExpectedOpeningLineSha256: frameUndoItem.GetProperty("expectedOpeningLineSha256").GetString()!,
                ExpectedStructuralGuard: frameUndoItem.GetProperty("expectedStructuralGuard").GetString(),
                RawOpeningLine: frameUndoItem.GetProperty("rawOpeningLine").GetString()),
        ]);
        CollectionAssert.AreEqual(originalBytes, frameUndoPatch.UpdatedFiles[SlidesMarkdownParser.RootFileName]);
    }

    [TestMethod]
    public void SourcePatcher_ExtractAndInline_AreByteIdenticalAndSafeForHandAuthoredAndOccupiedTargets()
    {
        var originalBytes = Encoding.UTF8.GetBytes(SixSlideMixedFixture);
        var ast = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", originalBytes);

        // Round-trip extracted slide is byte-identical.
        var extracted = SlidesSourcePatcher.ExtractSlide(ast, "orbit", "slides/orbit.md");
        var rootWithInclude = extracted.UpdatedFiles[SlidesMarkdownParser.RootFileName];
        var childBytes = extracted.UpdatedFiles["slides/orbit.md"];
        var splitAst = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", rootWithInclude, p => p == "slides/orbit.md" ? childBytes : null);
        Assert.AreEqual(6, splitAst.Segments.Count);
        Assert.IsTrue(splitAst.Segments[2].IsIncluded);
        var inlined = SlidesSourcePatcher.InlineSlide(splitAst, "orbit");
        Assert.IsTrue(inlined.RemovedFiles.Contains("slides/orbit.md"));
        CollectionAssert.AreEqual(originalBytes, inlined.UpdatedFiles[SlidesMarkdownParser.RootFileName]);

        // Hand-authored child file with NO leading/trailing blank lines must NOT merge into adjacent `---` delimiters.
        var handChildBytes = Encoding.UTF8.GetBytes("<!-- slide id=\"hand\" -->\n# Hand Authored");
        var handDeck = Encoding.UTF8.GetBytes("---\nslides: 1\n---\n\n# Slide 1\n\n---\n\n<!-- include src=\"slides/hand.md\" -->\n\n---\n\n# Slide 3\n");
        var handAst = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", handDeck, p => p == "slides/hand.md" ? handChildBytes : null);
        Assert.AreEqual(3, handAst.Segments.Count);
        var handInlined = SlidesSourcePatcher.InlineSlide(handAst, "hand");
        var reparsedHand = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", handInlined.UpdatedFiles[SlidesMarkdownParser.RootFileName]);
        Assert.AreEqual(3, reparsedHand.Segments.Count, "Inlining a hand-authored child without blank padding must preserve exact slide count.");
        Assert.AreEqual("hand", reparsedHand.Segments[1].SlideId);

        // Extract refuses to overwrite an existing unreferenced file on disk.
        var tempDir = Directory.CreateTempSubdirectory("codealta-slides-extract-");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir.FullName, "slides"));
            File.WriteAllText(Path.Combine(tempDir.FullName, "deck.md"), "---\nslides: 1\n---\n\n<!-- slide id=\"s1\" -->\n# Hello\n");
            File.WriteAllText(Path.Combine(tempDir.FullName, "slides", "occupied.md"), "EXISTING CONTENT");
            var diskAst = SlidesMarkdownParser.Parse(tempDir.FullName);
            var ex = Assert.ThrowsExactly<ArtifactOperationException>(() =>
                SlidesSourcePatcher.ExtractSlide(diskAst, "s1", "slides/occupied.md"));
            Assert.AreEqual("slides.includeExists", ex.Code);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task PptxWriter_StructuralFallback_ValidatesFullRelationshipChainSanitizedSvgAndPrivacy()
    {
        var ast = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", Encoding.UTF8.GetBytes(SixSlideMixedFixture));
        var noBrowserMeasurements = new MeasuredDocumentLayout?[ast.Segments.Count];

        // 1. Default EditableDeck (IncludeNotes = false, IncludeSkipped = false).
        var defaultOptions = new CanvasPptxOptions(CanvasExportProfile.EditableDeck, IncludeNotes: false, IncludeSkipped: false);
        var defaultDeck = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, noBrowserMeasurements, defaultOptions);
        using var defaultStream = new MemoryStream();
        var writer = new SlidesPptxPackageWriter();
        var losses = await writer.WriteAsync(defaultDeck, defaultOptions, defaultStream, CancellationToken.None);

        Assert.IsTrue(losses.Any(l => l.Code == "pptx.structuralFallback"));
        AssertOpenXmlValid(defaultStream);

        defaultStream.Position = 0;
        using (var zip = new ZipArchive(defaultStream, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.IsFalse(zip.Entries.Any(e => e.FullName.Contains("notesSlide", StringComparison.OrdinalIgnoreCase)), "Default PPTX must contain ZERO notesSlide parts.");
            foreach (var entry in zip.Entries)
            {
                using var es = entry.Open();
                using var ms = new MemoryStream();
                es.CopyTo(ms);
                var rawText = Encoding.UTF8.GetString(ms.ToArray());
                Assert.IsFalse(rawText.Contains(PrivateNotesSentinel, StringComparison.Ordinal), $"Notes leaked into {entry.FullName}!");
                Assert.IsFalse(rawText.Contains(NestedNotesSentinel, StringComparison.Ordinal), $"Nested notes leaked into {entry.FullName}!");
                Assert.IsFalse(rawText.Contains("SKIPPED_SLIDE_SECRET_PAYLOAD", StringComparison.Ordinal), $"Skipped slide leaked into {entry.FullName}!");
            }

            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            XNamespace relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
            XNamespace asvg = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";

            // Follow full relationship chain: slide1 -> slideLayout -> slideMaster -> theme1, and verify NO notesSlide rel.
            var slide1Rels = LoadXml(zip, "ppt/slides/_rels/slide1.xml.rels");
            Assert.IsFalse(slide1Rels.Descendants(relNs + "Relationship").Any(e => ((string?)e.Attribute("Type") ?? "").Contains("notesSlide", StringComparison.Ordinal)), "Default slide1.xml.rels must have no notesSlide relationship.");
            var layoutTarget = (string?)slide1Rels.Descendants(relNs + "Relationship").Single(e => ((string?)e.Attribute("Type"))?.EndsWith("/slideLayout", StringComparison.Ordinal) == true).Attribute("Target");
            Assert.IsNotNull(layoutTarget);
            var layoutPath = NormalizeZipTarget("ppt/slides/", layoutTarget!);
            var layoutXml = LoadXml(zip, layoutPath);
            var layoutRels = LoadXml(zip, layoutPath.Replace("slideLayouts/", "slideLayouts/_rels/", StringComparison.Ordinal) + ".rels");
            var masterTarget = (string?)layoutRels.Descendants(relNs + "Relationship").Single(e => ((string?)e.Attribute("Type"))?.EndsWith("/slideMaster", StringComparison.Ordinal) == true).Attribute("Target");
            var masterPath = NormalizeZipTarget("ppt/slideLayouts/", masterTarget!);
            Assert.IsNotNull(zip.GetEntry(masterPath));
            var masterRels = LoadXml(zip, masterPath.Replace("slideMasters/", "slideMasters/_rels/", StringComparison.Ordinal) + ".rels");
            var themeTarget = (string?)masterRels.Descendants(relNs + "Relationship").Single(e => ((string?)e.Attribute("Type"))?.EndsWith("/theme", StringComparison.Ordinal) == true).Attribute("Target");
            Assert.IsNotNull(zip.GetEntry(NormalizeZipTarget("ppt/slideMasters/", themeTarget!)));

            // Slide 1: title shape uses p:sp/p:txBody and matches a placeholder declared on its target layout.
            var slide1 = LoadXml(zip, "ppt/slides/slide1.xml");
            var titleShape = slide1.Descendants(p + "sp").FirstOrDefault(sp => sp.Descendants(p + "ph").Any(ph => (string?)ph.Attribute("type") == "title"));
            Assert.IsNotNull(titleShape?.Element(p + "txBody"));
            Assert.IsNull(titleShape.Element(a + "txBody"));
            Assert.IsTrue(layoutXml.Descendants(p + "ph").Any(), "Target slideLayout must declare placeholder shapes.");

            // Slide 2: native table uses a:tbl with a:tc/a:txBody.
            var slide2 = LoadXml(zip, "ppt/slides/slide2.xml");
            var tableCells = slide2.Descendants(a + "tbl").Descendants(a + "tc").ToList();
            Assert.IsTrue(tableCells.Count >= 6);
            Assert.IsTrue(tableCells.All(tc => tc.Element(a + "txBody") is not null));

            // Slide 3: SVG media part MUST be sanitized (zero <script>, zero onclick, zero <animate>) and paired with PNG fallback.
            var slide3 = LoadXml(zip, "ppt/slides/slide3.xml");
            var slide3Rels = LoadXml(zip, "ppt/slides/_rels/slide3.xml.rels");
            var pic = slide3.Descendants(p + "pic").Single();
            var pngRelId = (string?)pic.Descendants(a + "blip").First().Attribute(r + "embed");
            var svgRelId = (string?)pic.Descendants(asvg + "svgBlip").First().Attribute(r + "embed");
            Assert.IsNotNull(pngRelId);
            Assert.IsNotNull(svgRelId);
            var svgTarget = (string?)slide3Rels.Descendants(relNs + "Relationship").Single(e => (string?)e.Attribute("Id") == svgRelId).Attribute("Target");
            var svgEntry = zip.GetEntry(NormalizeZipTarget("ppt/slides/", svgTarget!));
            Assert.IsNotNull(svgEntry);
            using (var sr = new StreamReader(svgEntry!.Open(), Encoding.UTF8))
            {
                var svgContent = sr.ReadToEnd();
                Assert.IsFalse(svgContent.Contains("<script", StringComparison.OrdinalIgnoreCase), "Embedded SVG must strip <script>.");
                Assert.IsFalse(svgContent.Contains("onclick", StringComparison.OrdinalIgnoreCase), "Embedded SVG must strip on* handlers.");
                Assert.IsFalse(svgContent.Contains("<animate", StringComparison.OrdinalIgnoreCase), "Embedded SVG must strip SMIL tags.");
            }
            var captionShape = slide3.Descendants(p + "sp").FirstOrDefault(sp => sp.Value.Contains("Caption stays native text", StringComparison.Ordinal));
            Assert.IsNotNull(captionShape?.Element(p + "txBody"));
        }

        // 2. Opt-in notes fixture: notesSlide1.xml emitted ONLY for slide 1 (which has notes) and passes OpenXmlValidator.
        var notesOptions = new CanvasPptxOptions(CanvasExportProfile.EditableDeck, IncludeNotes: true, IncludeSkipped: false);
        var notesDeck = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, noBrowserMeasurements, notesOptions);
        using var notesStream = new MemoryStream();
        await writer.WriteAsync(notesDeck, notesOptions, notesStream, CancellationToken.None);
        AssertOpenXmlValid(notesStream);
        notesStream.Position = 0;
        using (var zip = new ZipArchive(notesStream, ZipArchiveMode.Read, leaveOpen: true))
        {
            XNamespace relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
            var notesXml = LoadXml(zip, "ppt/notesSlides/notesSlide1.xml");
            StringAssert.Contains(notesXml.Root!.Value, PrivateNotesSentinel);
            var slide2Rels = LoadXml(zip, "ppt/slides/_rels/slide2.xml.rels");
            Assert.IsFalse(slide2Rels.Descendants(relNs + "Relationship").Any(e => ((string?)e.Attribute("Type") ?? "").Contains("notesSlide", StringComparison.Ordinal)), "Slide without notes must not have a notesSlide relationship.");
        }

        // 3. StrictEditable refuses BEFORE writing bytes when Chromium measurement is absent.
        var strictOptions = new CanvasPptxOptions(CanvasExportProfile.StrictEditable);
        var strictEx = Assert.ThrowsExactly<ArtifactOperationException>(() =>
            SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, noBrowserMeasurements, strictOptions));
        Assert.AreEqual("pptx.strictRefused", strictEx.Code);
    }

    [TestMethod]
    public async Task PageLayoutExtractor_LiveChromium_MeasuresDomImagesIslandsAndFailsClosedOnCorruptImage()
    {
        if (!PageLayoutExtractor.IsAvailable)
        {
            Assert.Inconclusive("No Chromium browser installed on this machine.");
            return;
        }

        var tinyPngB64 = Convert.ToBase64String(SlidesPptxPackageWriter.MinimalTransparentPng);
        var html = $$"""
            <!doctype html>
            <html>
            <head>
              <meta charset="utf-8" />
              <style>
                html, body { margin: 0; padding: 0; width: 1920px; height: 1080px; background: #0f172a; color: #f8fafc; font-family: sans-serif; }
                h1 { position: absolute; left: 96px; top: 72px; width: 1728px; font-size: 64px; margin: 0; }
                table { position: absolute; left: 96px; top: 220px; width: 760px; border-collapse: collapse; font-size: 26px; }
                th, td { border: 1px solid #334155; padding: 12px 16px; text-align: left; }
                img.badge { position: absolute; left: 96px; top: 520px; width: 120px; height: 120px; }
                .island { position: absolute; left: 960px; top: 220px; width: 640px; height: 360px; }
                .caption { position: absolute; left: 960px; top: 600px; width: 640px; font-size: 28px; margin: 0; }
              </style>
            </head>
            <body>
              <h1 data-alta-id="headline">Measured <strong>Browser</strong> Slide</h1>
              <table data-alta-id="metrics-table">
                <thead><tr><th>Metric</th><th>Value</th></tr></thead>
                <tbody><tr><td>Latency</td><td>18ms</td></tr></tbody>
              </table>
              <img class="badge" data-alta-id="logo-img" alt="Logo" src="data:image/png;base64,{{tinyPngB64}}" />
              <svg class="island" data-alta-id="orbit-island" data-layout-capture="island" data-still-ms="1500" viewBox="0 0 200 100">
                <rect width="200" height="100" fill="#1e293b"/>
                <circle cx="60" cy="50" r="24" fill="#2563eb"><animate attributeName="cx" from="60" to="140" dur="3s" repeatCount="indefinite"/></circle>
              </svg>
              <p class="caption" data-alta-id="orbit-caption">Native caption beside captured SVG island.</p>
            </body>
            </html>
            """;

        var measured = await PageLayoutExtractor.ExtractAsync(
            Encoding.UTF8.GetBytes(html),
            new PageLayoutExtractOptions { ViewportWidth = 1920, ViewportHeight = 1080, StillTimeMilliseconds = 1500 },
            CancellationToken.None);

        Assert.AreEqual(1920, measured.ViewportWidth);
        Assert.AreEqual(1080, measured.ViewportHeight);
        Assert.AreEqual("#0F172A", measured.BackgroundHex);
        Assert.IsTrue(measured.Elements.Any(e => e.ElementId == "headline"));
        Assert.IsTrue(measured.Elements.Any(e => e.ElementId == "metrics-table" && e.TableCells is { Count: 4 }));
        Assert.IsTrue(measured.Elements.Any(e => e.ElementId == "logo-img" && e.ImageSrc is not null));
        Assert.AreEqual(1, measured.IslandCaptures.Count);

        var ast = SlidesMarkdownParser.ParseBytes("C:\\virtual\\deck", Encoding.UTF8.GetBytes("---\nslides: 1\ntitle: Measured\n---\n\n<!-- slide id=\"s1\" -->\n# Measured\n"));
        var options = new CanvasPptxOptions(CanvasExportProfile.EditableDeck);
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [measured], options);
        using var pptx = new MemoryStream();
        var writer = new SlidesPptxPackageWriter();
        var losses = await writer.WriteAsync(deckInput, options, pptx, CancellationToken.None);
        AssertOpenXmlValid(pptx);

        // Verify both the ordinary <img> and the animated SVG island became real p:pic elements, and the animated SVG
        // emitted an exact 2x PNG still (no conflicting t=0 asvg:svgBlip) with an explicit animatedSvgStill loss.
        Assert.IsTrue(losses.Any(l => l.Code == "pptx.animatedSvgStill"));
        pptx.Position = 0;
        using (var zip = new ZipArchive(pptx, ZipArchiveMode.Read, leaveOpen: true))
        {
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            XNamespace asvg = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
            var slide1 = LoadXml(zip, "ppt/slides/slide1.xml");
            Assert.AreEqual(2, slide1.Descendants(p + "pic").Count(), "Both ordinary <img> and animated island must emit p:pic.");
            Assert.AreEqual(0, slide1.Descendants(asvg + "svgBlip").Count(), "Animated SVG island must NOT emit a phase-mismatched t=0 asvg:svgBlip alongside its 1500ms PNG still.");
        }

        // Corrupt embedded image MUST fail closed with PagePrintException.
        const string corruptImgHtml = "<!doctype html><html><body><img src=\"data:image/png;base64,NOT_A_VALID_PNG_IMAGE\" /></body></html>";
        await Assert.ThrowsExactlyAsync<PagePrintException>(() =>
            PageLayoutExtractor.ExtractAsync(Encoding.UTF8.GetBytes(corruptImgHtml), PageLayoutExtractOptions.Default, CancellationToken.None));
    }

    private static void AssertOpenXmlValid(MemoryStream pptxStream)
    {
        pptxStream.Position = 0;
        using var copy = new MemoryStream(pptxStream.ToArray());
        using var doc = PresentationDocument.Open(copy, isEditable: false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2016);
        var errors = validator.Validate(doc).ToList();
        Assert.AreEqual(0, errors.Count, "OpenXmlValidator errors:\n" + string.Join("\n", errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
    }

    private static XDocument LoadXml(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        Assert.IsNotNull(entry, $"Expected PPTX part `{path}` was not found.");
        using var s = entry.Open();
        return XDocument.Load(s);
    }

    private static string NormalizeZipTarget(string baseDir, string target)
    {
        var combined = new Uri(new Uri("http://pkg/" + baseDir), target);
        return combined.AbsolutePath.TrimStart('/');
    }
}
