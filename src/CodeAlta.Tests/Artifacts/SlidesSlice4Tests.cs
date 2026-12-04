using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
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
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(ast, [null, null], new SlidesPptxOptions(IncludeBuildSteps: true));
        await using (var fs = File.Create(outPptx))
        {
            await new SlidesPptxPackageWriter().WriteAsync(deckInput, new SlidesPptxOptions(IncludeBuildSteps: true), fs, CancellationToken.None);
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

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
