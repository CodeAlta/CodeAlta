using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Export;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// Slice 4 tests: animated WebGL shader backgrounds (preset over image + custom GLSL + bundling + security),
/// 4-tier motion compilation, WCAG flash & duplicate match validators, set-motion & duplicate-for-magic-move ops,
/// and OpenXML-validated PPTX p:timing + mc:AlternateContent p159:morph emission.
/// </summary>
[TestClass]
public sealed class SlidesSlice4Tests
{
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-s4-" + Guid.NewGuid().ToString("N")));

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
    public async Task ShaderBackground_PresetOverImage_CustomGlsl_Bundling_AndSecurityValidation()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "shader-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Shader Deck" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "assets", "images"));
        File.WriteAllBytes(Path.Combine(folder, "assets", "images", "bg.png"), SlidesPptxPackageWriter.MinimalTransparentPng);

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: Shader Deck
            ---

            <!-- slide id="hero" layout="title" -->
            ::: shader {#bg-hero preset=ripple image="assets/images/bg.png" speed=0.8 intensity=0.65 opacity=0.9 still=2000ms}
            :::

            # Living Visual Backdrop

            Powered by WebGL fragment shaders.

            ---

            <!-- slide id="custom" layout="content" -->
            ::: shader {#bg-custom preset=custom image="assets/images/bg.png" still=1200ms}
            ```glsl
            void main() {
              vec3 c = texture2D(u_image, imgUv(v_uv)).rgb;
              gl_FragColor = vec4(c * (0.85 + 0.15 * sin(u_time)), 1.0);
            }
            ```
            :::

            # Custom GLSL Shader

            ---

            <!-- slide id="unsafe" layout="content" -->
            ::: shader {#bg-bad preset=custom image="https://evil.example/a.png"}
            ```glsl
            </script><script>alert(1)</script> void main() {}
            ```
            :::

            # Unsafe Shader Sanitized
            """, new UTF8Encoding(false));

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);

        // 1. Valid shader slide renders poster fallback, WebGL canvas, runtime script, and __codealtaSeekShaders hook.
        var heroHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "hero.html"));
        StringAssert.Contains(heroHtml, "class=\"slide-shader-bg\"");
        StringAssert.Contains(heroHtml, "data-shader-preset=\"ripple\"");
        StringAssert.Contains(heroHtml, "data-shader-image=\"../../assets/images/bg.png\"");
        StringAssert.Contains(heroHtml, "data-still-ms=\"2000\"");
        StringAssert.Contains(heroHtml, "__codealtaSeekShaders");

        // 2. Custom GLSL encoded safely in base64 data-shader-glsl.
        var customHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "custom.html"));
        StringAssert.Contains(customHtml, "data-shader-glsl=\"");

        // 3. Remote shader image and </script> GLSL injection are rejected with explicit diagnostics and never emitted!
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.invalidShaderAsset"));
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.invalidShaderGlsl"));
        var unsafeHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "unsafe.html"));
        Assert.IsFalse(unsafeHtml.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(unsafeHtml.Contains("alert(1)", StringComparison.OrdinalIgnoreCase));

        // 4. SlidesHtmlBundler collects & inlines data-shader-image for offline HTML and frozen audience snapshots!
        var refs = SlidesHtmlBundler.CollectReferencedAssets(compiled.AudienceHtml, string.Empty);
        Assert.IsTrue(refs.Contains("assets/images/bg.png"), "Frozen audience snapshot must collect shader image assets.");
        var (bundledBytes, _, _) = SlidesHtmlBundler.BundleHtml(folder, "generated/slides/hero.html");
        var bundledHtml = Encoding.UTF8.GetString(bundledBytes);
        StringAssert.Contains(bundledHtml, "data-shader-image=\"data:image/png;base64,");
    }

    [TestMethod]
    public async Task Motion4Tier_WcagFlashValidator_DuplicateForMagicMove_AndPptxTimingAndMorph_ValidateWithOpenXml()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "motion-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Motion Deck" }, CancellationToken.None);

        // Seed fast flashing animation in deck.css to verify WCAG 2.3.1 validator catches < 333ms infinite animations!
        File.WriteAllText(Path.Combine(folder, "deck.css"), ".strobe { animation: blink 150ms infinite; }\n", new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: Motion Deck
            ---

            <!-- slide id="s1" layout="content" transition="fade" -->
            # Build & Morph

            ::: frame {#card-a x=120 y=260 w=460 h=180 layer=2 step=1 enter=rise match=hero-card}
            First click build card.
            :::

            ::: frame {#card-b x=660 y=260 w=460 h=180 layer=2 step=2 enter=pop}
            Second click build card.
            :::

            ::: steps
            - Step one
            - Step two
            :::
            """, new UTF8Encoding(false));

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.wcagFlashRisk"), "Expected WCAG flash risk diagnostic for 150ms infinite CSS animation.");
        Assert.AreEqual(2, compiled.Scene.Slides[0].StepCount);

        // Test duplicate-for-magic-move creates slide 2 with transition="magic" and matching match keys!
        var rev = service.Open(folder).Revision!;
        var mm = await service.RunOperationAsync(folder, "duplicate-for-magic-move", Json("""{"slideId":"s1"}"""), rev, null, CancellationToken.None);
        var createdId = mm.Output!.Value.GetProperty("createdSlideId").GetString()!;
        Assert.AreEqual("magic", mm.Output!.Value.GetProperty("transition").GetString());

        // Test set-motion updates enter/step on card-b and returns guarded Undo!
        var setMot = await service.RunOperationAsync(folder, "set-motion", Json("""{"slideId":"s1","nodeId":"card-b","enter":"grow","step":3}"""), mm.Revision, null, CancellationToken.None);
        Assert.IsTrue(setMot.HotApplied);
        Assert.IsNotNull(setMot.Undo);
        StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "enter=grow");
        StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "step=3");

        // Export PPTX and validate OpenXML schema + verify <p:timing>, exact shape IDs, p159:morph, p:fade fallback, and !!hero-card!
        var outPptx = Path.Combine(_root, "motion.pptx");
        var ast = CodeAlta.Plugin.Slides.Markdown.SlidesMarkdownParser.Parse(folder);
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [null, null], new CanvasPptxOptions(IncludeBuildSteps: true));
        await using (var fs = File.Create(outPptx))
        {
            await new SlidesPptxPackageWriter().WriteAsync(deckInput, new CanvasPptxOptions(IncludeBuildSteps: true), fs, CancellationToken.None);
        }

        // OpenXML validator check (zero schema errors!).
        using (var pres = PresentationDocument.Open(outPptx, false))
        {
            var validator = new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2016);
            var errors = validator.Validate(pres).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Select(static e => $"{e.Path?.XPath}: {e.Description}")));
        }

        // Inspect emitted slide1.xml & slide2.xml directly.
        using var zip = ZipFile.OpenRead(outPptx);
        string ReadPart(string name)
        {
            using var sr = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
            return sr.ReadToEnd();
        }

        var slide1Xml = ReadPart("ppt/slides/slide1.xml");
        var slide2Xml = ReadPart("ppt/slides/slide2.xml");

        StringAssert.Contains(slide1Xml, "<p:timing>");
        StringAssert.Contains(slide1Xml, "nodeType=\"mainSeq\"");
        StringAssert.Contains(slide1Xml, "name=\"!!hero-card\"");
        StringAssert.Contains(slide2Xml, "p159:morph");
        StringAssert.Contains(slide2Xml, "<p:fade");
        StringAssert.Contains(slide2Xml, "name=\"!!hero-card\"");
        _ = createdId;
    }

    [TestMethod]
    public async Task Slice4ReviewFixes_CssTime_BundlerDedup_HeaderShader_MeasuredTiming_MorphValidation_AndStepHandout()
    {
        var service = CreateService();
        var folder = Path.Combine(_root, "s4-fixes");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "S4 Fixes" }, CancellationToken.None);

        Directory.CreateDirectory(Path.Combine(folder, "assets", "images"));
        var imgBytes = new byte[4096];
        Array.Copy(SlidesPptxPackageWriter.MinimalTransparentPng, imgBytes, SlidesPptxPackageWriter.MinimalTransparentPng.Length);
        File.WriteAllBytes(Path.Combine(folder, "assets", "images", "bg.png"), imgBytes);
        File.WriteAllText(Path.Combine(folder, "assets", "secret.txt"), "NOT_AN_IMAGE");

        File.WriteAllText(Path.Combine(folder, "deck.md"),
            """
            ---
            slides: 1
            title: S4 Fixes
            ---

            <!-- slide id="s1" layout="content" shader="aurora" shader-image="assets/images/bg.png" -->
            # Slide One

            ::: frame {x=100 y=200 w=400 h=150 enter=rise delay="120ms;background:url(https://evil.example/x)" duration="0.4s"}
            Anonymous frame one.
            :::

            ::: frame {x=600 y=200 w=400 h=150 match="mm-1"}
            Already matched frame.
            :::

            ::: steps
            - Step Alpha
            - Step Beta
            :::
            """,
            new UTF8Encoding(false));

        var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
        var s1Html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "s1.html"), Encoding.UTF8);

        // 1. Header shader shorthand normalized to Shader AST node & rendered as isolated capture island.
        Assert.IsTrue(compiled.Ast.Segments[0].Nodes.Any(static n => n.Kind == CodeAlta.Plugin.Slides.Markdown.SlideNodeKind.Shader));
        StringAssert.Contains(s1Html, "data-layout-capture-isolated=\"true\"");
        StringAssert.Contains(s1Html, "data-step=\"1\"");
        StringAssert.Contains(s1Html, "data-step=\"2\"");

        // 2. CSS time injection stripped; valid 0.4s normalized to canonical 400ms.
        Assert.IsFalse(s1Html.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(s1Html, "--enter-duration:400ms");

        // 3. Bundler deduplicates shared image/poster so 4 KiB image fits cleanly inside a 6 KiB budget (would exceed 12 KiB if triple-charged!).
        var (bundledBytes, bundleProblems, exceeded) = SlidesHtmlBundler.BundleHtml(folder, "generated/slides/s1.html", maxInlineBytes: 6000);
        Assert.IsFalse(exceeded, "Shared shader image/poster should only be charged ONCE against inline budget.");
        Assert.AreEqual(0, bundleProblems.Count);

        // 4. PDF step expansion splits 2-step slide into 3 pages (0, 1, 2).
        var (idxBytes, _, _) = SlidesHtmlBundler.BundleHtml(folder, SlidesCompiler.GeneratedIndexDocument);
        var expandedPdfHtml = Encoding.UTF8.GetString(SlidesPdfExporter.ExpandPdfBuildStepsHtml(idxBytes));
        var slideCountInPdf = System.Text.RegularExpressions.Regex.Matches(expandedPdfHtml, "class=\"deck-slide\"").Count;
        Assert.AreEqual(3, slideCountInPdf, "Expected 3 expanded PDF pages for steps 0..2.");

        // 5. set-motion on anonymous frame does NOT materialize generated ID into deck.md, and rejects malicious CSS delay.
        var anonFrame = compiled.Ast.Segments[0].Nodes.First(static n => n.Kind == CodeAlta.Plugin.Slides.Markdown.SlideNodeKind.Frame);
        Assert.IsFalse(anonFrame.HasExplicitId);
        var rev = service.Open(folder).Revision!;
        await Assert.ThrowsExactlyAsync<CodeAlta.Plugins.Abstractions.ArtifactOperationException>(async () =>
            await service.RunOperationAsync(folder, "set-motion", Json($$"""{"slideId":"s1","nodeId":"{{anonFrame.NodeId}}","delay":"100ms;color:red"}"""), rev, null, CancellationToken.None));

        var sm = await service.RunOperationAsync(folder, "set-motion", Json($$"""{"slideId":"s1","nodeId":"{{anonFrame.NodeId}}","enter":"pop","step":1}"""), rev, null, CancellationToken.None);
        var deckAfterSm = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);
        Assert.IsFalse(deckAfterSm.Contains($"#{anonFrame.NodeId}", StringComparison.Ordinal), "Anonymous ID must not be materialized into Markdown source.");
        StringAssert.Contains(deckAfterSm, "enter=pop");

        // 6. duplicate-for-magic-move allocates non-colliding key (mm-2, skipping existing mm-1).
        var mm = await service.RunOperationAsync(folder, "duplicate-for-magic-move", Json("""{"slideId":"s1"}"""), sm.Revision, null, CancellationToken.None);
        var deckAfterMm = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);
        StringAssert.Contains(deckAfterMm, "match=mm-2");

        // 7. Browser-measured PPTX timing targets real measured leaf shapes (frame text + ::: steps items) & validates Morph pairing + OneSlidePerBuildStep.
        var ast = CodeAlta.Plugin.Slides.Markdown.SlidesMarkdownParser.Parse(folder);
        var fakeMeasured1 = new CodeAlta.Browser.Tools.MeasuredDocumentLayout(
            1920, 1080, "#0F172A",
            [
                new CodeAlta.Browser.Tools.MeasuredElementBox(
                    ElementId: null, TagName: "p",
                    DataAttributes: new Dictionary<string, string> { ["data-alta-owner-id"] = anonFrame.NodeId, ["data-step"] = "1", ["data-match"] = "pic-pair" },
                    ZIndex: 1, Bounds: new(100, 200, 400, 150), RotationDeg: 0, Opacity: 1, FillHex: null, StrokeHex: null, StrokeWidthPx: 0, CornerRadiusPx: 0,
                    Paragraphs: [new("left", 32, 0, 0, null, 0, [new("Anonymous frame one.", "Inter", 28, 400, false, false, false, "#FFFFFF", null, null)])],
                    TableCells: null, ColumnWidthsPx: null, RowHeightsPx: null, ImageSrc: null, AltText: null, ObjectFit: null, InlineSvgMarkup: null, MarkedAsCaptureIsland: false, CaptureId: null),
                new CodeAlta.Browser.Tools.MeasuredElementBox(
                    ElementId: null, TagName: "li",
                    DataAttributes: new Dictionary<string, string> { ["data-step"] = "2" },
                    ZIndex: 2, Bounds: new(100, 420, 600, 60), RotationDeg: 0, Opacity: 1, FillHex: null, StrokeHex: null, StrokeWidthPx: 0, CornerRadiusPx: 0,
                    Paragraphs: [new("left", 32, 0, 0, "bullet", 0, [new("Step Beta", "Inter", 24, 400, false, false, false, "#FFFFFF", null, null)])],
                    TableCells: null, ColumnWidthsPx: null, RowHeightsPx: null, ImageSrc: null, AltText: null, ObjectFit: null, InlineSvgMarkup: null, MarkedAsCaptureIsland: false, CaptureId: null),
            ],
            [], []);

        // Slide 2 has mismatched kind (Picture instead of ShapeText for pic-pair) -> Morph MUST downgrade cleanly to fade with loss receipt!
        var pngDataUri = "data:image/png;base64," + Convert.ToBase64String(SlidesPptxPackageWriter.MinimalTransparentPng);
        var fakeMeasured2 = new CodeAlta.Browser.Tools.MeasuredDocumentLayout(
            1920, 1080, "#0F172A",
            [
                new CodeAlta.Browser.Tools.MeasuredElementBox(
                    ElementId: null, TagName: "img",
                    DataAttributes: new Dictionary<string, string> { ["data-match"] = "pic-pair" },
                    ZIndex: 1, Bounds: new(300, 300, 400, 250), RotationDeg: 0, Opacity: 1, FillHex: null, StrokeHex: null, StrokeWidthPx: 0, CornerRadiusPx: 0,
                    Paragraphs: null, TableCells: null, ColumnWidthsPx: null, RowHeightsPx: null, ImageSrc: pngDataUri, AltText: "Hero", ObjectFit: "cover", InlineSvgMarkup: null, MarkedAsCaptureIsland: false, CaptureId: null),
            ],
            [], []);

        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [fakeMeasured1, fakeMeasured2], new CanvasPptxOptions(IncludeBuildSteps: true));
        var measuredPptx = Path.Combine(_root, "measured-motion.pptx");
        IReadOnlyList<ArtifactProblem> writeLosses;
        await using (var fs = File.Create(measuredPptx))
        {
            writeLosses = await new SlidesPptxPackageWriter().WriteAsync(deckInput, new CanvasPptxOptions(IncludeBuildSteps: true), fs, CancellationToken.None);
        }

        Assert.IsTrue(writeLosses.Any(static l => l.Code == "slides.pptx.magicMoveFallback"), "Incompatible Magic Move pair must report magicMoveFallback loss.");

        using (var pres = PresentationDocument.Open(measuredPptx, false))
        {
            var errors = new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2016).Validate(pres).ToList();
            Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Select(static e => $"{e.Path?.XPath}: {e.Description}")));
        }

        using (var z = ZipFile.OpenRead(measuredPptx))
        {
            using var r1 = new StreamReader(z.GetEntry("ppt/slides/slide1.xml")!.Open(), Encoding.UTF8);
            var x1 = r1.ReadToEnd();
            using var r2 = new StreamReader(z.GetEntry("ppt/slides/slide2.xml")!.Open(), Encoding.UTF8);
            var x2 = r2.ReadToEnd();
            // Both step 1 (frame text) and step 2 (::: steps <li>) must be targeted in <p:timing>!
            StringAssert.Contains(x1, "<p:timing>");
            Assert.IsGreaterThanOrEqualTo(2, System.Text.RegularExpressions.Regex.Matches(x1, "<p:spTgt spid=\"").Count);
            // Slide 2 downgraded from Morph to plain fade (no p159:morph, no !!pic-pair).
            Assert.IsFalse(x2.Contains("p159:morph", StringComparison.Ordinal));
            Assert.IsFalse(x2.Contains("!!pic-pair", StringComparison.Ordinal));
            StringAssert.Contains(x2, "<p:fade");
        }

        // 8. OneSlidePerBuildStep=true expands slide 1 (steps 0..2 -> 3 slides) + slide 2 (1 slide) = 4 slides in PPTX!
        var handoutPptx = Path.Combine(_root, "handout-steps.pptx");
        await using (var fs = File.Create(handoutPptx))
        {
            await new SlidesPptxPackageWriter().WriteAsync(deckInput, new CanvasPptxOptions(OneSlidePerBuildStep: true), fs, CancellationToken.None);
        }
        using (var zh = ZipFile.OpenRead(handoutPptx))
        {
            var slideXmlCount = zh.Entries.Count(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && e.FullName.EndsWith(".xml", StringComparison.Ordinal));
            Assert.AreEqual(4, slideXmlCount, "OneSlidePerBuildStep should expand 2-step slide + 0-step slide into 4 PPTX slides.");
        }
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
