using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The look of compiled slides (themes, tones, charts, placeholders) and the undo of structural edits.</summary>
[TestClass]
public sealed class SlidesPolishTests
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static ArtifactService CreateService()
    {
        ArtifactTypeRegistration[] types = [new ArtifactTypeRegistration(SlidesArtifactType.Contribution, SlidesPlugin.Id)];
        return new ArtifactService(new ArtifactServiceOptions { Types = () => types });
    }

    private static ValueTask<ArtifactOperationOutcome> RunOpAsync(ArtifactService svc, string folder, string op, string? json)
        => svc.RunOperationAsync(folder, op, json is null ? null : JsonDocument.Parse(json).RootElement, expectedRevision: null, projectPath: null, CancellationToken.None);

    private static ValueTask<ArtifactOperationOutcome> UndoAsync(ArtifactService svc, string folder, ArtifactOperationOutcome outcome)
        => svc.RunOperationAsync(folder, outcome.Undo!.Operation, outcome.Undo.Input, expectedRevision: null, projectPath: null, CancellationToken.None);

    private static async Task<string> CreateDeckAsync(ArtifactService svc, DirectoryInfo root, string deckMarkdown)
    {
        var folder = Path.Combine(root.FullName, "deck");
        await svc.CreateAsync(new ArtifactCreateRequest
        {
            Folder = folder,
            Type = SlidesArtifactType.TypeId,
            Title = "Polish",
            Input = JsonDocument.Parse("""{"mode":"blank","title":"Polish"}""").RootElement,
        }, CancellationToken.None);
        File.WriteAllText(Path.Combine(folder, "deck.md"), deckMarkdown, Utf8);
        SlidesCompiler.Compile(folder, writeOutputs: true);
        return folder;
    }

    [TestMethod]
    public void BuiltInThemes_KeepReadableContrastInBothModes()
    {
        foreach (var id in SlideThemes.AllIds)
        {
            var theme = SlideThemes.Resolve(id);
            foreach (var mode in new[] { "dark", "light" })
            {
                var p = theme.PaletteFor(mode);
                var where = $"{id}/{mode}";
                Assert.IsTrue(Contrast(p.Ink, p.Surface) >= 7.0, $"{where}: text on the surface.");
                Assert.IsTrue(Contrast(p.Ink, p.SurfaceAlt) >= 7.0, $"{where}: text on the alternate surface.");
                Assert.IsTrue(Contrast(p.InkMuted, p.Surface) >= 4.5, $"{where}: muted text on the surface.");
                Assert.IsTrue(Contrast(p.InkMuted, p.SurfaceAlt) >= 4.5, $"{where}: muted text on the alternate surface.");
                Assert.IsTrue(Contrast(p.Accent, p.Surface) >= 4.5, $"{where}: accent (links, kicker) on the surface.");
                Assert.IsTrue(Contrast(p.OnAccent, p.Accent) >= 4.5, $"{where}: text of an accent slide.");
            }

            // The default mode is one of the two palettes, and an unknown mode gives it.
            Assert.AreSame(theme.PaletteFor(theme.DefaultMode), theme.PaletteFor("sepia"));
        }
    }

    [TestMethod]
    public async Task CompiledSlides_SwitchPaletteByModeAndRepaintRolesByTone()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-look-");
        try
        {
            var folder = await CreateDeckAsync(CreateService(), root, """
                ---
                slides: 1
                title: Look
                theme: editorial-dark
                ---

                <!-- slide id="dark" -->
                # Dark by default

                ---

                <!-- slide id="light" mode="light" tone="accent" -->
                # Light, accent tone
                """);
            var theme = SlideThemes.Resolve("editorial-dark");
            var html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "light.html"), Utf8);

            // Both palettes are in every slide document: the mode of a slide picks one, also in the one-file player.
            StringAssert.Contains(html, $"--slide-p-surface: var(--ds-slide-surface, {theme.Dark.Surface});");
            StringAssert.Contains(html, $"--slide-p-surface: var(--ds-slide-surface, {theme.Light.Surface});");
            StringAssert.Contains(html, """<section class="slide-root" data-slide-id="light" data-layout="content" data-recipe="content" data-tone="accent" data-transition="fade" data-ds-mode="light">""");
            Assert.IsTrue(html.IndexOf("[data-ds-mode=\"light\"] {", StringComparison.Ordinal) > html.IndexOf(":root, [data-ds-mode=\"dark\"] {", StringComparison.Ordinal),
                "The palette of the other mode comes after the default one, so it wins on an element that names it.");

            // A tone derives every role from the palette: muted text and code never keep the colors of the plain surface.
            foreach (var tone in new[] { "surface-alt", "accent", "inverted" })
                StringAssert.Contains(html, $".slide-root[data-tone=\"{tone}\"] {{");
            StringAssert.Contains(html, "--slide-ink-muted: color-mix(in srgb, var(--slide-p-on-accent)");

            // One line ending whatever the checkout of the sources, so the same deck compiles to the same bytes everywhere.
            Assert.IsFalse(html.Contains('\r'));
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "generated", "index.html"), Utf8).Contains('\r'));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public void ChartAxis_UsesRoundTicksThatHoldZero()
    {
        static SlidesChartData Data(params double[] values)
            => new("column", null, [.. values.Select(static (_, i) => $"c{i}")], [new SlidesChartSeries("s", values)]);

        var (min, max, ticks) = SlidesChartRenderer.ComputeSignedDomain(Data(120, 160, 205, 310));
        Assert.AreEqual(0.0, min);
        Assert.AreEqual(400.0, max);
        CollectionAssert.AreEqual(new[] { 0.0, 100.0, 200.0, 300.0, 400.0 }, ticks.ToArray());

        (min, max, ticks) = SlidesChartRenderer.ComputeSignedDomain(Data(14, -6, 22, -11));
        Assert.AreEqual(-20.0, min);
        Assert.AreEqual(30.0, max);
        CollectionAssert.Contains(ticks.ToArray(), 0.0);

        // Fractions do not pick up rounding noise, and a flat series still has an axis.
        (_, _, ticks) = SlidesChartRenderer.ComputeSignedDomain(Data(0.1, 0.2, 0.3));
        CollectionAssert.AreEqual(new[] { "0", "0.1", "0.2", "0.3" }, ticks.Select(SlidesChartRenderer.FormatTick).ToArray());
        (min, max, ticks) = SlidesChartRenderer.ComputeSignedDomain(Data(0, 0));
        Assert.AreEqual(0.0, min);
        Assert.AreEqual(1.0, max);
        Assert.AreEqual(5, ticks.Count);

        Assert.AreEqual("12k", SlidesChartRenderer.FormatTick(12_000));
        Assert.AreEqual("1.5M", SlidesChartRenderer.FormatTick(1_500_000));
        Assert.AreEqual("-2B", SlidesChartRenderer.FormatTick(-2_000_000_000));
        Assert.AreEqual("950", SlidesChartRenderer.FormatTick(950));
    }

    [TestMethod]
    public async Task Compile_NamesHeadinglessSlides_ShowsMissingPictures_AndKeepsSectionLabelsClear()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-compile-");
        try
        {
            var svc = CreateService();
            var folder = await CreateDeckAsync(svc, root, """
                ---
                slides: 1
                title: Compile
                ---

                <!-- slide id="quote" layout="quote" section="Opening" -->
                > Make the [simple](https://example.com) things **simple**.

                ---

                <!-- slide id="media" section="Opening" -->
                # Pictures {#pics}

                ![Here](assets/here.png)

                ![Gone](assets/gone.png)
                """);
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            File.WriteAllBytes(Path.Combine(folder, "assets", "here.png"), [0x89, 0x50, 0x4E, 0x47]);

            var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);

            // A slide without a heading is named by its first words, without their markup.
            Assert.AreEqual("Make the simple things simple.", compiled.Scene.Slides[0].Title);
            Assert.AreEqual("Pictures", compiled.Scene.Slides[1].Title);
            Assert.AreEqual("A link and code", SlidesCompiler.PlainTitleText("- A [link](x.md) and `code` {#id}"));

            // The picture that is not there is said once, as a warning, and the slide shows a labelled placeholder.
            var missing = compiled.Diagnostics.Where(static d => d.Code == "slides.missingAsset").ToList();
            Assert.AreEqual(1, missing.Count);
            Assert.AreEqual(ArtifactProblemSeverity.Warning, missing[0].Severity);
            StringAssert.Contains(missing[0].Message, "assets/gone.png");
            var html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "media.html"), Utf8);
            StringAssert.Contains(html, """<span class="slide-missing-asset" role="img" aria-label="Missing image"><strong>Missing image</strong><code>assets/gone.png</code></span>""");
            StringAssert.Contains(html, "src=\"../../assets/here.png\"");
            Assert.IsFalse(html.Contains("gone.png\" alt", StringComparison.Ordinal));

            // The label of a section sits above the first row of the board: the default arrangement gives no overlap warning.
            using var board = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "generated", "board.json")));
            Assert.AreEqual(-64, board.RootElement.GetProperty("sections")[0].GetProperty("y").GetInt32());
            Assert.IsFalse(ArtifactCheck.Run(folder).Warnings.Any(static w => w.Code == "board.sectionOverlap"));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task StructuralEdits_UndoAndRedoRestoreExactBytes_AndRefuseAChangedDeck()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-undo-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Undo Deck" }, CancellationToken.None);
            await RunOpAsync(svc, folder, "extract-slide", """{"id":"overview"}""");
            var deckPath = Path.Combine(folder, "deck.md");
            var childPath = Path.Combine(folder, "slides", "overview.md");
            var deckBefore = File.ReadAllBytes(deckPath);
            var childBefore = File.ReadAllBytes(childPath);

            // Delete an inline slide and an included one: undo brings back deck.md and the removed file, byte for byte.
            var deleted = await RunOpAsync(svc, folder, "delete-slides", """{"ids":["overview","closing"]}""");
            Assert.IsFalse(File.Exists(childPath));
            Assert.IsNotNull(deleted.Undo);
            Assert.AreEqual("restore-sources", deleted.Undo.Operation);
            var deckAfterDelete = File.ReadAllBytes(deckPath);
            var undone = await UndoAsync(svc, folder, deleted);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));
            CollectionAssert.AreEqual(childBefore, File.ReadAllBytes(childPath));
            Assert.AreEqual(3, SlidesCompiler.Compile(folder, writeOutputs: false).Scene.Slides.Count);

            // Redo is the undo of the undo.
            var redone = await UndoAsync(svc, folder, undone);
            CollectionAssert.AreEqual(deckAfterDelete, File.ReadAllBytes(deckPath));
            Assert.IsFalse(File.Exists(childPath));
            await UndoAsync(svc, folder, redone);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));

            // Move: undo restores the order; moving a slide to where it is writes nothing and records no step.
            var moved = await RunOpAsync(svc, folder, "move-slides", """{"ids":["closing"],"before":"intro"}""");
            Assert.AreEqual("closing", SlidesCompiler.Compile(folder, writeOutputs: false).Scene.Slides[0].Id);
            await UndoAsync(svc, folder, moved);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));
            var stayed = await RunOpAsync(svc, folder, "move-slides", """{"ids":["closing"],"before":null}""");
            Assert.IsNull(stayed.Undo);
            Assert.AreEqual(0, stayed.Changed.Count);

            // Deck settings: undo restores the frontmatter; a field left as it was changes nothing.
            var master = await RunOpAsync(svc, folder, "update-master", """{"footer":"Board pack","theme":"swiss-paper"}""");
            StringAssert.Contains(File.ReadAllText(deckPath, Utf8), "footer: \"Board pack\"");
            var same = await RunOpAsync(svc, folder, "update-master", """{"footer":"Board pack"}""");
            Assert.IsNull(same.Undo);
            Assert.AreEqual(0, same.Changed.Count);
            await UndoAsync(svc, folder, master);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));

            // Split and merge are one step each.
            var split = await RunOpAsync(svc, folder, "split-deck", null);
            Assert.IsTrue(File.Exists(Path.Combine(folder, "slides", "intro.md")));
            await UndoAsync(svc, folder, split);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "slides", "intro.md")));
            var merged = await RunOpAsync(svc, folder, "merge-deck", null);
            Assert.IsFalse(File.Exists(childPath));
            await UndoAsync(svc, folder, merged);
            CollectionAssert.AreEqual(childBefore, File.ReadAllBytes(childPath));

            // Notes saved as they are (a drawer that saves when it is left) write nothing and record no step.
            var sameNotes = await RunOpAsync(svc, folder, "set-notes", """{"slideId":"intro","markdown":"Welcome the audience and frame the core message in 30 seconds.\n"}""");
            Assert.IsNull(sameNotes.Undo);
            Assert.AreEqual(0, sameNotes.Changed.Count);
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(deckPath));

            // An undo recorded for other bytes touches nothing.
            var deletedAgain = await RunOpAsync(svc, folder, "delete-slides", """{"ids":["closing"]}""");
            File.AppendAllText(deckPath, "\n<!-- edited meanwhile -->\n", Utf8);
            var edited = File.ReadAllBytes(deckPath);
            var refused = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () => await UndoAsync(svc, folder, deletedAgain));
            Assert.AreEqual("conflict.spanChanged", refused.Code);
            CollectionAssert.AreEqual(edited, File.ReadAllBytes(deckPath));

            // Only the Markdown sources of the deck can be restored.
            var outside = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () => await RunOpAsync(svc, folder, "restore-sources",
                """{"files":[{"path":"artifact.json","expectedSha256":null,"contentBase64":"e30="}]}"""));
            Assert.AreEqual("slides.invalidInput", outside.Code);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task SlideHeaderEdits_RejectUnknownValues_AndFreeTextCannotBreakTheHeader()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-header-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Header Deck" }, CancellationToken.None);
            var deckBefore = File.ReadAllBytes(Path.Combine(folder, "deck.md"));

            foreach (var (op, input, code) in new[]
            {
                ("set-slide", """{"id":"intro","tone":"neon"}""", "slides.invalidInput"),
                ("set-slide", """{"id":"intro","mode":"sepia"}""", "slides.invalidInput"),
                ("set-slide", """{"id":"intro","transition":"spin --> <b>"}""", "slides.invalidInput"),
                ("set-slide", """{"id":"intro","layout":"nope"}""", "slides.invalidLayout"),
                ("change-layout", """{"slideId":"intro","layout":"nope"}""", "slides.invalidLayout"),
                ("insert-slide", """{"after":"intro","layout":"nope"}""", "slides.invalidLayout"),
                ("update-master", """{"theme":"nope"}""", "slides.invalidInput"),
                ("update-master", """{"defaultMode":"sepia"}""", "slides.invalidInput"),
            })
            {
                var refused = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () => await RunOpAsync(svc, folder, op, input), $"{op} {input}");
                Assert.AreEqual(code, refused.Code, $"{op} {input}");
            }
            CollectionAssert.AreEqual(deckBefore, File.ReadAllBytes(Path.Combine(folder, "deck.md")));

            // Every tone the inspector offers is one the compiler paints.
            await RunOpAsync(svc, folder, "set-slide", """{"id":"intro","tone":"inverted","mode":"light","transition":"push"}""");
            var slide = SlidesCompiler.Compile(folder, writeOutputs: false).Scene.Slides[0];
            Assert.AreEqual(("inverted", "light", "push"), (slide.Tone, slide.Mode, slide.Transition));

            // A section name that holds the end of a comment, quotes and a line break stays one attribute.
            await RunOpAsync(svc, folder, "set-slide", """{"id":"intro","section":"Before --> \"After\"\nand more"}""");
            await RunOpAsync(svc, folder, "insert-slide", """{"after":"intro","title":"Two\nlines","section":"A --> B"}""");
            var compiled = SlidesCompiler.Compile(folder, writeOutputs: false);
            Assert.AreEqual(0, compiled.Diagnostics.Count, string.Join("; ", compiled.Diagnostics.Select(static d => d.Message)));
            Assert.AreEqual("intro", compiled.Scene.Slides[0].Id);
            Assert.AreEqual("Before -> 'After' and more", compiled.Scene.Slides[0].Section);
            Assert.AreEqual("A -> B", compiled.Scene.Slides[1].Section);
            Assert.AreEqual("Two lines", compiled.Scene.Slides[1].Title);
            Assert.AreEqual(4, compiled.Scene.Slides.Count);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task DuplicateSlides_MintsFreshNodeIds_ButNeverRewritesCode()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-dup-");
        try
        {
            var svc = CreateService();
            var folder = await CreateDeckAsync(svc, root, """
                ---
                slides: 1
                title: Dup
                ---

                <!-- slide id="code" -->
                # Styles {#headline}

                Inline `{ color: #fff }` and `{#abc}` stay as written.

                ```css
                .card { color: #abc; border-color: #fade00 }
                ```

                ::: frame {#box x=100 y=600 w=400 h=120}
                Pinned.
                :::
                """);

            var duplicated = await RunOpAsync(svc, folder, "duplicate-slides", """{"ids":["code"]}""");
            var newId = duplicated.Output!.Value.GetProperty("createdIds")[0].GetString()!;
            var deck = File.ReadAllText(Path.Combine(folder, "deck.md"), Utf8);
            var copy = deck[deck.IndexOf($"id=\"{newId}\"", StringComparison.Ordinal)..];

            StringAssert.Contains(copy, $"{{#headline-{newId}}}");
            StringAssert.Contains(copy, $"{{#box-{newId} x=100");
            StringAssert.Contains(copy, "Inline `{ color: #fff }` and `{#abc}` stay as written.");
            StringAssert.Contains(copy, ".card { color: #abc; border-color: #fade00 }");
            Assert.AreEqual(0, SlidesCompiler.Compile(folder, writeOutputs: false).Diagnostics.Count);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task CheckDeck_MeasuresCanvasOverflow_AndReportsSlidesContentOverflow()
    {
        if (!CodeAlta.Browser.Tools.PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");
        var root = Directory.CreateTempSubdirectory("codealta-slides-overflow-");
        try
        {
            var folder = Path.Combine(root.FullName, "deck");
            var service = CreateService();
            await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Overflow" }, CancellationToken.None);
            var longBullets = string.Join("\n", Enumerable.Range(1, 24).Select(i => $"- Point {i}: this is a presentation bullet that fills vertical space on a 1920x1080 canvas."));
            File.WriteAllText(Path.Combine(folder, "deck.md"), $"""
                ---
                slides: 1
                title: Overflow Test
                ---

                <!-- slide id="fits" layout="content" -->
                # Fits Comfortably

                - Short bullet one
                - Short bullet two
                - Short bullet three

                ---

                <!-- slide id="too-tall" layout="content" -->
                # Way Too Many Bullets

                {longBullets}
                """, new UTF8Encoding(false));

            var check = await service.RunOperationAsync(folder, "check-deck", null, expectedRevision: null, projectPath: null, ofProject: false, allowCode: false, CancellationToken.None);
            Assert.IsTrue(check.Output!.Value.GetProperty("overflowChecked").GetBoolean());
            Assert.AreEqual(1, check.Output.Value.GetProperty("overflowCount").GetInt32());
            var outputIssues = check.Output.Value.GetProperty("issues");
            Assert.AreEqual(1, outputIssues.GetArrayLength());
            Assert.AreEqual("slides.contentOverflow", outputIssues[0].GetProperty("code").GetString());
            StringAssert.Contains(outputIssues[0].GetProperty("message").GetString(), "too-tall");
            var diags = check.Diagnostics ?? [];
            var overflow = diags.Single(d => d.Code == "slides.contentOverflow");
            StringAssert.Contains(overflow.Message, "too-tall");
            StringAssert.Contains(overflow.Message, "bottom by");
            Assert.IsFalse(diags.Any(d => d.Code == "slides.contentOverflow" && d.Message.Contains("fits", StringComparison.Ordinal)));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Compile_PreservesClasses_EmitsDataLayout_UsesValidGridAreaBody_AndDecodesTitleBreaks()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-classes-");
        try
        {
            var folder = await CreateDeckAsync(CreateService(), root, """
                ---
                slides: 1
                title: Classes & Layouts
                layouts:
                  hero-kpi: { recipe: two-column, tone: surface-alt, chrome: hide }
                ---

                <!-- slide id="hero" layout="hero-kpi" -->
                # More minds.<br>Spaces &amp; Monorepos {.hero-title}

                :::: slot {name=left .cards-col}
                ::: block {#kpi .kpi-grid .highlight}
                Lead paragraph {.lead}
                :::
                ::::

                :::: slot {name=right}
                ::: steps {.checklist}
                - Step one
                - Step two
                :::
                ::::

                ::: frame {#badge .glass x=1200 y=80 w=320 h=90}
                Beta
                :::
                """);

            var compiled = SlidesCompiler.Compile(folder, writeOutputs: true);
            Assert.AreEqual("More minds. Spaces & Monorepos", compiled.Scene.Slides[0].Title);

            var html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "hero.html"), Utf8);
            Assert.IsFalse(html.Contains("grid-area: default", StringComparison.Ordinal), "CSS keyword `default` must never be emitted as a grid-area.");
            StringAssert.Contains(html, ".slot-default { grid-area: body;");
            StringAssert.Contains(html, """data-layout="hero-kpi" data-recipe="two-column" """);
            StringAssert.Contains(html, "<title>More minds. Spaces &amp; Monorepos</title>");
            Assert.IsFalse(html.Contains("&amp;amp;", StringComparison.Ordinal));
            StringAssert.Contains(html, """<div class="slot-left cards-col" data-slot="left">""");
            StringAssert.Contains(html, """<div class="kpi-grid highlight" data-alta-id="kpi">""");
            StringAssert.Contains(html, """<div class="slide-node lead" """);
            StringAssert.Contains(html, """<div class="slide-node hero-title" """);
            StringAssert.Contains(html, """<div class="checklist" """);
            StringAssert.Contains(html, """<div class="slide-frame glass" data-alta-id="badge" """);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task RenderPreviews_GeneratesSlidePngsAndContactSheetWithoutModifyingDeck()
    {
        if (!CodeAlta.Browser.Tools.PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");
        var root = Directory.CreateTempSubdirectory("codealta-slides-previews-");
        string? outDir = null;
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Preview Deck" }, CancellationToken.None);
            var filesBefore = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(static p => p, StringComparer.Ordinal).ToArray();

            var result = await RunOpAsync(svc, folder, "render-previews", """{"contactSheet":true,"columns":2,"perSheet":4,"scale":0.5}""");
            Assert.AreEqual(0, result.Changed.Count);
            var output = result.Output!.Value;
            outDir = output.GetProperty("outDir").GetString();
            Assert.IsNotNull(outDir);
            Assert.AreEqual(3, output.GetProperty("slideCount").GetInt32());
            Assert.AreEqual(3, output.GetProperty("renderedCount").GetInt32());

            var slides = output.GetProperty("slides");
            Assert.AreEqual(3, slides.GetArrayLength());
            foreach (var s in slides.EnumerateArray())
            {
                var p = s.GetProperty("path").GetString()!;
                Assert.IsTrue(File.Exists(p), $"Expected slide PNG at {p}");
                var bytes = File.ReadAllBytes(p);
                Assert.IsTrue(bytes.Length > 200 && bytes[0] == 0x89 && bytes[1] == 0x50, "Expected valid PNG header.");
            }

            var sheets = output.GetProperty("sheets");
            Assert.AreEqual(1, sheets.GetArrayLength());
            var sheetPath = sheets[0].GetProperty("path").GetString()!;
            Assert.IsTrue(File.Exists(sheetPath), $"Expected contact sheet PNG at {sheetPath}");
            var sheetBytes = File.ReadAllBytes(sheetPath);
            Assert.IsTrue(sheetBytes.Length > 500 && sheetBytes[0] == 0x89 && sheetBytes[1] == 0x50, "Expected valid PNG header on contact sheet.");

            var filesAfter = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(static p => p, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(filesBefore, filesAfter, "render-previews must stay strictly read-only.");
        }
        finally
        {
            try { if (!string.IsNullOrEmpty(outDir) && Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); } catch (IOException) { }
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task PptxExport_EmbedsMarkdownAndWebpImagesWithoutUnresolvedImageLosses()
    {
        if (!CodeAlta.Browser.Tools.PageLayoutExtractor.IsAvailable) Assert.Inconclusive("Local Chromium browser not available.");
        var root = Directory.CreateTempSubdirectory("codealta-slides-webp-pptx-");
        try
        {
            ArtifactTypeRegistration[] types = [new ArtifactTypeRegistration(SlidesArtifactType.Contribution, SlidesPlugin.Id)];
            ArtifactExporterRegistration[] exporters = [new ArtifactExporterRegistration(CodeAlta.Plugin.Slides.Export.SlidesPptxExporter.Contribution, SlidesPlugin.Id)];
            var svc = new ArtifactService(new ArtifactServiceOptions { Types = () => types, Exporters = () => exporters });
            var folder = await CreateDeckAsync(svc, root, """
                ---
                slides: 1
                title: WebP Export
                ---

                <!-- slide id="pic" layout="content" -->
                # WebP Images

                ![Markdown WebP](assets/pixel.webp)

                <figure><img src="assets/pixel.webp" alt="Figure WebP" /></figure>
                """);
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            // Valid minimal 1x1 lossless WebP image (VP8L).
            var tinyWebp = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAAAfQ//73v/+BiOh/AAA=");
            File.WriteAllBytes(Path.Combine(folder, "assets", "pixel.webp"), tinyWebp);
            SlidesCompiler.Compile(folder, writeOutputs: true);

            var outPptx = Path.Combine(root.FullName, "out.pptx");
            var res = await svc.ExportAsync(folder, CodeAlta.Plugin.Slides.Export.SlidesPptxExporter.FormatId, outPptx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);

            Assert.IsTrue(File.Exists(outPptx));
            var unresolved = (res.Losses ?? []).Where(static l => l.Code == "pptx.unresolvedImage").ToList();
            Assert.AreEqual(0, unresolved.Count, string.Join("; ", unresolved.Select(static l => l.Message)));

            using var zip = System.IO.Compression.ZipFile.OpenRead(outPptx);
            var mediaEntries = zip.Entries.Where(static e => e.FullName.StartsWith("ppt/media/image", StringComparison.Ordinal)).ToList();
            Assert.IsTrue(mediaEntries.Count >= 1, $"Expected at least 1 embedded media entry in PPTX, found {mediaEntries.Count}.");
            using var slideReader = new StreamReader(zip.GetEntry("ppt/slides/slide1.xml")!.Open(), Encoding.UTF8);
            var slideXml = slideReader.ReadToEnd();
            var picCount = System.Text.RegularExpressions.Regex.Matches(slideXml, "<p:pic\\b").Count;
            Assert.IsTrue(picCount >= 2, $"Expected at least 2 <p:pic> elements referencing embedded media, found {picCount}.");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task PptxExport_WithNotes_UsesDistinctNotesThemePartAndValidates()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-notes-theme-");
        try
        {
            var svc = CreateService();
            var folder = await CreateDeckAsync(svc, root, """
                ---
                slides: 1
                title: Notes Theme Test
                ---

                <!-- slide id="intro" layout="title" -->
                # Hello World

                ::: notes
                Speaker note for slide 1.
                :::
                """);

            var compiled = SlidesCompiler.Compile(folder, writeOutputs: false);
            var writer = new CodeAlta.Plugin.Slides.Export.SlidesPptxPackageWriter();

            // With notes enabled: notesMaster1 MUST reference its own distinct ppt/theme/theme2.xml (never theme1.xml).
            var optsWithNotes = new CodeAlta.Artifacts.Export.CanvasPptxOptions(IncludeNotes: true);
            var deckWithNotes = CodeAlta.Plugin.Slides.Export.SlidesPptxPackageWriter.MapFromAstAndMeasurements(compiled.Ast, [null], optsWithNotes);
            using var msWithNotes = new MemoryStream();
            await writer.WriteAsync(deckWithNotes, optsWithNotes, msWithNotes, CancellationToken.None);
            msWithNotes.Position = 0;

            using (var zip = new System.IO.Compression.ZipArchive(msWithNotes, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
            {
                Assert.IsNotNull(zip.GetEntry("ppt/theme/theme1.xml"));
                Assert.IsNotNull(zip.GetEntry("ppt/theme/theme2.xml"));
                Assert.IsNotNull(zip.GetEntry("ppt/notesMasters/notesMaster1.xml"));

                using var relReader = new StreamReader(zip.GetEntry("ppt/notesMasters/_rels/notesMaster1.xml.rels")!.Open(), Utf8);
                var notesMasterRels = relReader.ReadToEnd();
                StringAssert.Contains(notesMasterRels, "../theme/theme2.xml");
                Assert.IsFalse(notesMasterRels.Contains("../theme/theme1.xml", StringComparison.Ordinal), "notesMaster1 must never share theme1.xml with slideMaster1.");

                using var ctReader = new StreamReader(zip.GetEntry("[Content_Types].xml")!.Open(), Utf8);
                var ct = ctReader.ReadToEnd();
                StringAssert.Contains(ct, "/ppt/theme/theme2.xml");
            }

            msWithNotes.Position = 0;
            using (var doc = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(msWithNotes, isEditable: false))
            {
                var validator = new DocumentFormat.OpenXml.Validation.OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2021);
                var errors = validator.Validate(doc).ToList();
                Assert.AreEqual(0, errors.Count, string.Join("\n", errors.Select(static e => $"{e.Path?.XPath}: {e.Description}")));
            }

            // Without notes: omit notesMaster1 and theme2.xml cleanly.
            var optsNoNotes = new CodeAlta.Artifacts.Export.CanvasPptxOptions(IncludeNotes: false);
            var deckNoNotes = CodeAlta.Plugin.Slides.Export.SlidesPptxPackageWriter.MapFromAstAndMeasurements(compiled.Ast, [null], optsNoNotes);
            using var msNoNotes = new MemoryStream();
            await writer.WriteAsync(deckNoNotes, optsNoNotes, msNoNotes, CancellationToken.None);
            msNoNotes.Position = 0;
            using (var zip = new System.IO.Compression.ZipArchive(msNoNotes, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
            {
                Assert.IsNull(zip.GetEntry("ppt/theme/theme2.xml"));
                Assert.IsNull(zip.GetEntry("ppt/notesMasters/notesMaster1.xml"));
            }
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public void PdfExport_InjectsPrintNormalizationAndDisablesEntryAnimations()
    {
        var baseCss = SlideThemes.BuildBaseCss(SlideThemes.Resolve("midnight-tech"), 1920, 1080);
        StringAssert.Contains(baseCss, "[data-enter] { animation: none !important; opacity: 1 !important; transform: none !important; }");

        var sampleHtml = Utf8.GetBytes("<!doctype html><html><body><div class=\"deck-slide\"><span class=\"grad\">Hi</span></div></body></html>");
        var normalized = Utf8.GetString(CodeAlta.Plugin.Slides.Export.SlidesPdfExporter.InjectPdfPrintNormalizationHtml(sampleHtml));
        StringAssert.Contains(normalized, "window.__codealtaPreparePrint");
        StringAssert.Contains(normalized, "webkitBackgroundClip");
        StringAssert.Contains(normalized, "padding-box");
    }

    [TestMethod]
    public async Task GetAndSetSlideSource_EditsExactSpan_RejectsStaleHash_AndUndoesCleanly()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-source-");
        try
        {
            var svc = CreateService();
            var folder = await CreateDeckAsync(svc, root, """
                ---
                slides: 1
                title: Slice Edit
                ---

                <!-- slide id="intro" layout="title" -->
                # Original Title

                Subtitle line.

                ---

                <!-- slide id="second" layout="content" -->
                # Second Slide

                - Item A
                """);

            var deckPath = Path.Combine(folder, "deck.md");
            var beforeBytes = File.ReadAllBytes(deckPath);

            var got = await RunOpAsync(svc, folder, "get-slide-source", """{"slideId":"intro"}""");
            var outObj = got.Output!.Value;
            Assert.AreEqual("intro", outObj.GetProperty("slideId").GetString());
            Assert.AreEqual("deck.md", outObj.GetProperty("sourceFile").GetString());
            Assert.IsFalse(outObj.GetProperty("isIncluded").GetBoolean());
            Assert.IsTrue(outObj.GetProperty("startLine").GetInt32() >= 6);
            var sha = outObj.GetProperty("spanSha256").GetString()!;
            var md = outObj.GetProperty("markdown").GetString()!;
            StringAssert.Contains(md, "# Original Title");
            Assert.IsFalse(md.Contains("# Second Slide", StringComparison.Ordinal));

            // Missing expectedSpanSha256 must fail closed (never silently overwrite).
            var missingHash = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                await RunOpAsync(svc, folder, "set-slide-source", """{"slideId":"intro","markdown":"<!-- slide id=\"intro\" -->\n# Bad"}"""));
            Assert.AreEqual("slides.invalidInput", missingHash.Code);
            CollectionAssert.AreEqual(beforeBytes, File.ReadAllBytes(deckPath));

            // Stale expectedSpanSha256 is refused without modifying disk.
            var stale = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                await RunOpAsync(svc, folder, "set-slide-source", """{"slideId":"intro","markdown":"<!-- slide id=\"intro\" -->\n# Bad","expectedSpanSha256":"0000"}"""));
            Assert.AreEqual("conflict.spanChanged", stale.Code);
            CollectionAssert.AreEqual(beforeBytes, File.ReadAllBytes(deckPath));

            // Replacing the whole editor text with a bare heading (no trailing blank lines) must preserve separator padding and keep slide 2 intact.
            var setInput = System.Text.Json.JsonSerializer.Serialize(new { slideId = "intro", markdown = "<!-- slide id=\"intro\" layout=\"title\" -->\n# Updated Title", expectedSpanSha256 = sha });
            var applied = await RunOpAsync(svc, folder, "set-slide-source", setInput);
            Assert.IsNotNull(applied.Undo);
            CollectionAssert.Contains(applied.Changed.ToArray(), "deck.md");
            var recompiled = SlidesCompiler.Compile(folder, writeOutputs: false);
            Assert.AreEqual(2, recompiled.Ast.Segments.Count, "Saving a slide without trailing blank lines must never merge neighboring slides.");
            Assert.AreEqual("Updated Title", recompiled.Scene.Slides[0].Title);
            Assert.AreEqual("Second Slide", recompiled.Scene.Slides[1].Title);

            // Undo restores byte-exact original deck.md.
            await UndoAsync(svc, folder, applied);
            CollectionAssert.AreEqual(beforeBytes, File.ReadAllBytes(deckPath));

            // Included slide file with UTF-8 BOM, CRLF line endings, and non-ASCII text preserves BOM, CRLF, exact lines, and byte-exact undo.
            Directory.CreateDirectory(Path.Combine(folder, "slides"));
            var incPath = Path.Combine(folder, "slides", "intro.md");
            byte[] incOriginalBytes = [0xEF, 0xBB, 0xBF, .. Utf8.GetBytes("<!-- slide id=\"ext\" layout=\"content\" -->\r\n# Café Résumé\r\n\r\n- Détail 1\r\n")];
            File.WriteAllBytes(incPath, incOriginalBytes);
            File.AppendAllText(deckPath, "\n\n---\n\n<!-- include src=\"slides/intro.md\" -->\n", Utf8);

            var gotInc = await RunOpAsync(svc, folder, "get-slide-source", """{"slideId":"ext"}""");
            var incOut = gotInc.Output!.Value;
            Assert.AreEqual("slides/intro.md", incOut.GetProperty("sourceFile").GetString());
            Assert.IsTrue(incOut.GetProperty("isIncluded").GetBoolean());
            Assert.AreEqual(1, incOut.GetProperty("startLine").GetInt32());
            Assert.AreEqual(4, incOut.GetProperty("endLine").GetInt32());
            var incSha = incOut.GetProperty("spanSha256").GetString()!;
            var incMd = incOut.GetProperty("markdown").GetString()!;
            StringAssert.Contains(incMd, "Café Résumé");

            var incSet = await RunOpAsync(svc, folder, "set-slide-source",
                System.Text.Json.JsonSerializer.Serialize(new { slideId = "ext", markdown = incMd.Replace("Détail 1", "Détail 2", StringComparison.Ordinal), expectedSpanSha256 = incSha }));
            CollectionAssert.Contains(incSet.Changed.ToArray(), "slides/intro.md");
            var incAfterBytes = File.ReadAllBytes(incPath);
            Assert.IsTrue(incAfterBytes.Length >= 3 && incAfterBytes[0] == 0xEF && incAfterBytes[1] == 0xBB && incAfterBytes[2] == 0xBF, "UTF-8 BOM must be preserved.");
            StringAssert.Contains(Encoding.UTF8.GetString(incAfterBytes), "\r\n# Café Résumé\r\n");
            StringAssert.Contains(Encoding.UTF8.GetString(incAfterBytes), "Détail 2");

            await UndoAsync(svc, folder, incSet);
            CollectionAssert.AreEqual(incOriginalBytes, File.ReadAllBytes(incPath));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public void ArtifactSlidesPrompt_TargetsSlidesArtifactsAndInheritsArtifactWorkflow()
    {
        var promptPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "CodeAlta.Orchestration", "content", "prompts", "agents", "artifact-slides.prompt.md"));
        Assert.IsTrue(File.Exists(promptPath), $"Expected built-in prompt at {promptPath}");
        var text = File.ReadAllText(promptPath, Utf8);
        StringAssert.Contains(text, "inherit: [artifact]");
        StringAssert.Contains(text, "targets: [artifact/slides]");
        StringAssert.Contains(text, "skills: [artifact-slides]");
    }

    private static double Contrast(string hexA, string hexB)
    {
        var a = Luminance(hexA);
        var b = Luminance(hexB);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string hex)
    {
        static double Channel(string hex, int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(hex, 1) + 0.7152 * Channel(hex, 3) + 0.0722 * Channel(hex, 5);
    }
}
