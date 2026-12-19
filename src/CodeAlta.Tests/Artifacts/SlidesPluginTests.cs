using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class SlidesPluginTests
{
    private const string NotesSentinel = "SLICE1_PRIVATE_SPEAKER_NOTE_88321";
    private const string SkippedSentinel = "SLICE1_SKIPPED_SLIDE_BODY_44109";

    private static ArtifactService CreateService()
    {
        var artifactsPlugin = new ArtifactsPlugin();
        var slidesPlugin = new SlidesPlugin();
        ArtifactTypeRegistration[] types =
        [
            .. artifactsPlugin.GetArtifactTypes().Select(t => new ArtifactTypeRegistration(t, ArtifactsPlugin.Id)),
            .. slidesPlugin.GetArtifactTypes().Select(t => new ArtifactTypeRegistration(t, SlidesPlugin.Id)),
        ];
        ArtifactExporterRegistration[] exporters =
        [
            .. artifactsPlugin.GetArtifactExporters().Select(e => new ArtifactExporterRegistration(e, ArtifactsPlugin.Id)),
            .. slidesPlugin.GetArtifactExporters().Select(e => new ArtifactExporterRegistration(e, SlidesPlugin.Id)),
        ];
        return new ArtifactService(new ArtifactServiceOptions
        {
            Types = () => types,
            Exporters = () => exporters,
        });
    }

    [TestMethod]
    public async Task CreateSingleAndMultiFile_CompileIdenticalScene_AndNoOpWritesZeroFiles()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-p1-");
        try
        {
            var svc = CreateService();
            var singleFolder = Path.Combine(root.FullName, "single-deck");
            var multiFolder = Path.Combine(root.FullName, "multi-deck");

            using var singleInput = JsonDocument.Parse("""{"mode":"starter","layoutMode":"single-file","title":"Q4 Review"}""");
            using var multiInput = JsonDocument.Parse("""{"mode":"starter","layoutMode":"multi-file","title":"Q4 Review"}""");

            await svc.CreateAsync(new() { Folder = singleFolder, Type = SlidesArtifactType.TypeId, Title = "Q4 Review", Input = singleInput.RootElement }, CancellationToken.None);
            await svc.CreateAsync(new() { Folder = multiFolder, Type = SlidesArtifactType.TypeId, Title = "Q4 Review", Input = multiInput.RootElement }, CancellationToken.None);

            // Multi-file mode extracted slides/*.md; single-file kept them in deck.md.
            Assert.IsFalse(Directory.Exists(Path.Combine(singleFolder, "slides")));
            Assert.IsTrue(File.Exists(Path.Combine(multiFolder, "slides", "intro.md")));

            // Recompiling without changes writes 0 files!
            var noOp = SlidesCompiler.Compile(singleFolder, writeOutputs: true);
            Assert.AreEqual(0, noOp.WrittenFiles.Count, "No-op compile must write zero bytes.");

            // Semantic scene slide IDs, titles, recipes, and rendered HTML match between single and multi-file decks.
            var singleCompiled = SlidesCompiler.Compile(singleFolder, writeOutputs: false);
            var multiCompiled = SlidesCompiler.Compile(multiFolder, writeOutputs: false);
            CollectionAssert.AreEqual(
                singleCompiled.Scene.Slides.Select(static s => (s.Id, s.Title, s.Recipe, s.HasNotes)).ToArray(),
                multiCompiled.Scene.Slides.Select(static s => (s.Id, s.Title, s.Recipe, s.HasNotes)).ToArray());

            // DescribeAsync produces a readable deck summary for agents.
            var manifest = ArtifactService.ReadManifest(singleFolder).Manifest!;
            var described = await SlidesArtifactType.Contribution.Handler.DescribeAsync(new ArtifactTypeContext(singleFolder, manifest), CancellationToken.None);
            StringAssert.Contains(described, "Q4 Review");
            StringAssert.Contains(described, "`intro`");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Operations_InsertDuplicateMoveChangeLayoutNotesMasterAndSplitMerge_WorkCleanly()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-ops-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "ops-deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Ops Deck" }, CancellationToken.None);

            // 1. Insert slide after intro.
            using var insIn = JsonDocument.Parse("""{"after":"intro","layout":"content","title":"Inserted Slide","section":"Deep Dive"}""");
            var insRes = await svc.RunOperationAsync(folder, "insert-slide", insIn.RootElement, expectedRevision: null, projectPath: null, CancellationToken.None);
            var insertedId = insRes.Output!.Value.GetProperty("slideId").GetString()!;

            // 2. Duplicate slide mints fresh ID; move preserves IDs.
            using var dupIn = JsonDocument.Parse($$"""{"ids":["{{insertedId}}"]}""");
            var dupRes = await svc.RunOperationAsync(folder, "duplicate-slides", dupIn.RootElement, null, null, CancellationToken.None);
            var dupId = dupRes.Output!.Value.GetProperty("createdIds")[0].GetString()!;
            Assert.AreNotEqual(insertedId, dupId);

            using var moveIn = JsonDocument.Parse($$"""{"ids":["{{dupId}}"],"before":"intro"}""");
            await svc.RunOperationAsync(folder, "move-slides", moveIn.RootElement, null, null, CancellationToken.None);
            var afterMove = SlidesCompiler.Compile(folder, writeOutputs: false);
            Assert.AreEqual(dupId, afterMove.Scene.Slides[0].Id);

            // 3. Change layout from two-column to content preserves unmapped `left`/`right` slots in Markdown and warns cleanly.
            using var layoutIn = JsonDocument.Parse("""{"slideId":"overview","layout":"content"}""");
            var layoutRes = await svc.RunOperationAsync(folder, "change-layout", layoutIn.RootElement, null, null, CancellationToken.None);
            Assert.IsTrue((layoutRes.Diagnostics ?? []).Any(d => d.Code == "slides.unmappedSlot"));
            var deckMdAfterLayout = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);
            StringAssert.Contains(deckMdAfterLayout, "::: slot {name=left}");
            StringAssert.Contains(deckMdAfterLayout, "::: slot {name=right}");

            // Switching back to two-column restores clean zero-unmapped-slot compilation!
            using var restoreIn = JsonDocument.Parse("""{"slideId":"overview","layout":"two-column"}""");
            var restoreRes = await svc.RunOperationAsync(folder, "change-layout", restoreIn.RootElement, null, null, CancellationToken.None);
            Assert.IsFalse((restoreRes.Diagnostics ?? []).Any(d => d.Code == "slides.unmappedSlot"));

            // 4. Set notes + update master + split-deck + merge-deck.
            using var notesIn = JsonDocument.Parse($$"""{"slideId":"intro","markdown":"{{NotesSentinel}}"}""");
            await svc.RunOperationAsync(folder, "set-notes", notesIn.RootElement, null, null, CancellationToken.None);

            using var masterIn = JsonDocument.Parse("""{"theme":"swiss-paper","footer":"Board Pack","number":true}""");
            await svc.RunOperationAsync(folder, "update-master", masterIn.RootElement, null, null, CancellationToken.None);

            await svc.RunOperationAsync(folder, "split-deck", null, null, null, CancellationToken.None);
            Assert.IsTrue(File.Exists(Path.Combine(folder, "slides", "intro.md")));

            await svc.RunOperationAsync(folder, "merge-deck", null, null, null, CancellationToken.None);
            var finalCompiled = SlidesCompiler.Compile(folder, writeOutputs: false);
            Assert.AreEqual("swiss-paper", finalCompiled.Scene.ThemeId);
            Assert.IsTrue(finalCompiled.Scene.Slides.All(static s => !s.IsIncluded));
            Assert.AreEqual(NotesSentinel, finalCompiled.Scene.Slides.Single(s => s.Id == "intro").NotesMarkdown);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task Exporters_TypeSpecificPrecedence_AndAudiencePrivacySentinels()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-exp-");
        try
        {
            var svc = CreateService();

            // 1. Unified document export binding & type-specific exporter precedence:
            //    docx/pptx/pdf come from the shared ArtifactsPlugin engine bound to SlidesArtifactType (IArtifactDocumentSource),
            //    while html/slides-web-zip/notes come from SlidesPlugin and page keeps generic exporters (including generic pptx).
            var slideExporters = svc.GetExporters(projectPath: null, typeId: SlidesArtifactType.TypeId);
            var pageExporters = svc.GetExporters(projectPath: null, typeId: PageArtifactType.TypeId);

            var slidePdf = slideExporters.Single(e => e.Contribution.Id == "pdf");
            var slideDocx = slideExporters.Single(e => e.Contribution.Id == "docx");
            var slidePptx = slideExporters.Single(e => e.Contribution.Id == "pptx");
            Assert.AreEqual(ArtifactsPlugin.Id, slidePdf.PluginId);
            Assert.AreEqual(ArtifactsPlugin.Id, slideDocx.PluginId);
            Assert.AreEqual(ArtifactsPlugin.Id, slidePptx.PluginId);
            Assert.AreEqual("Word document", slideDocx.Contribution.DisplayName);
            StringAssert.Contains(slideDocx.Contribution.Description, "landscape Word slides");
            Assert.AreEqual("PowerPoint deck", slidePptx.Contribution.DisplayName);
            Assert.AreEqual("PDF slides", slidePdf.Contribution.DisplayName);
            Assert.IsNotNull(slideDocx.Contribution.OptionsSchema);
            Assert.IsNotNull(slidePptx.Contribution.OptionsSchema);
            Assert.IsNotNull(slidePdf.Contribution.OptionsSchema);

            Assert.IsInstanceOfType<SlidesHtmlExporter>(slideExporters.Single(e => e.Contribution.Id == "html").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesWebZipExporter>(slideExporters.Single(e => e.Contribution.Id == "slides-web-zip").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesNotesExporter>(slideExporters.Single(e => e.Contribution.Id == "notes").Contribution.Handler);

            var pagePdf = pageExporters.Single(e => e.Contribution.Id == "pdf");
            var pageDocx = pageExporters.Single(e => e.Contribution.Id == "docx");
            var pagePptx = pageExporters.Single(e => e.Contribution.Id == "pptx");
            Assert.AreEqual(ArtifactsPlugin.Id, pagePdf.PluginId);
            Assert.AreEqual(ArtifactsPlugin.Id, pageDocx.PluginId);
            Assert.AreEqual(ArtifactsPlugin.Id, pagePptx.PluginId);
            Assert.AreEqual("Word document", pageDocx.Contribution.DisplayName);
            Assert.IsNull(pageDocx.Contribution.OptionsSchema);
            Assert.IsInstanceOfType<SingleHtmlArtifactExporter>(pageExporters.Single(e => e.Contribution.Id == "html").Contribution.Handler);

            // 2. Create a deck with private notes, a skipped slide, and a referenced local asset.
            var folder = Path.Combine(root.FullName, "privacy-deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Privacy Deck" }, CancellationToken.None);
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            File.WriteAllBytes(Path.Combine(folder, "assets", "pixel.png"), SlidesPptxPackageWriter.MinimalTransparentPng);
            File.WriteAllText(Path.Combine(folder, "assets", "unused-secret.txt"), "UNUSED_ASSET_SECRET_999");

            File.WriteAllText(Path.Combine(folder, "deck.md"),
                $"---\nslides: 1\ntitle: Privacy Deck\n---\n\n" +
                $"<!-- slide id=\"s1\" -->\n# Public Slide\n\n![Pixel](assets/pixel.png)\n\n::: notes\n{NotesSentinel}\n:::\n\n---\n\n" +
                $"<!-- slide id=\"s2\" skip=\"true\" -->\n# Hidden Slide\n\n{SkippedSentinel}\n",
                new UTF8Encoding(false));

            await svc.RunOperationAsync(folder, "sync", null, null, null, CancellationToken.None);

            // Verify generated/slides/s1.html and generated/index.html contain zero notes and zero skipped slide content.
            var s1Html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "s1.html"), Encoding.UTF8);
            var indexHtml = File.ReadAllText(Path.Combine(folder, "generated", "index.html"), Encoding.UTF8);
            Assert.IsFalse(File.Exists(Path.Combine(folder, "index.html")));
            StringAssert.Contains(indexHtml, "src=\"../assets/pixel.png\"");
            Assert.IsFalse(s1Html.Contains(NotesSentinel, StringComparison.Ordinal));
            Assert.IsFalse(indexHtml.Contains(NotesSentinel, StringComparison.Ordinal));
            Assert.IsFalse(indexHtml.Contains(SkippedSentinel, StringComparison.Ordinal));

            // Export offline HTML (`html`), offline Web ZIP (`slides-web-zip`), and speaker notes (`notes`).
            var htmlOut = Path.Combine(root.FullName, "out.html");
            var zipOut = Path.Combine(root.FullName, "out.zip");
            var notesOut = Path.Combine(root.FullName, "out.md");

            await svc.ExportAsync(folder, "html", htmlOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
            await svc.ExportAsync(folder, "slides-web-zip", zipOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
            await svc.ExportAsync(folder, "notes", notesOut, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);

            var exportedHtml = File.ReadAllText(htmlOut, Encoding.UTF8);
            Assert.IsFalse(exportedHtml.Contains(NotesSentinel, StringComparison.Ordinal));
            Assert.IsFalse(exportedHtml.Contains(SkippedSentinel, StringComparison.Ordinal));
            StringAssert.Contains(exportedHtml, "data:image/png;base64,");
            // Without the navigation options the export keeps the keys only, as the player of CodeAlta (generated/index.html) does.
            Assert.IsFalse(exportedHtml.Contains("codealta:slide-changed', sync", StringComparison.Ordinal));
            Assert.IsFalse(indexHtml.Contains("codealta:slide-changed', sync", StringComparison.Ordinal));
            // Each way is chosen on its own: swipe and the address without the buttons.
            var navHtmlOut = Path.Combine(root.FullName, "out-nav.html");
            using (var navOptions = JsonDocument.Parse("""{"navigation":{"swipe":true,"address":true}}"""))
                await svc.ExportAsync(folder, "html", navHtmlOut, includeReview: false, exportOptions: navOptions.RootElement, consent: null, projectPath: null, CancellationToken.None);
            var navHtml = File.ReadAllText(navHtmlOut, Encoding.UTF8);
            StringAssert.Contains(navHtml, "const use = { buttons: false, tap: false, swipe: true, address: true };");
            Assert.IsFalse(navHtml.Contains("id=\"deck-nav\"", StringComparison.Ordinal));
            Assert.IsFalse(navHtml.Contains(NotesSentinel, StringComparison.Ordinal));
            var buttonsHtmlOut = Path.Combine(root.FullName, "out-buttons.html");
            using (var buttonsOptions = JsonDocument.Parse("""{"navigation":{"buttons":true}}"""))
                await svc.ExportAsync(folder, "html", buttonsHtmlOut, includeReview: false, exportOptions: buttonsOptions.RootElement, consent: null, projectPath: null, CancellationToken.None);
            var buttonsHtml = File.ReadAllText(buttonsHtmlOut, Encoding.UTF8);
            StringAssert.Contains(buttonsHtml, "<nav class=\"deck-nav\" id=\"deck-nav\"");
            StringAssert.Contains(buttonsHtml, "const use = { buttons: true, tap: false, swipe: false, address: false };");
            // The position between the buttons opens the board of all slides. Every deck has the board (G), and the title of
            // each slide for it; the skipped slide and the notes are not in it.
            StringAssert.Contains(buttonsHtml, "class=\"deck-nav-board\"");
            Assert.IsFalse(exportedHtml.Contains("class=\"deck-nav-board\"", StringComparison.Ordinal));
            StringAssert.Contains(exportedHtml, "data-title=\"Public Slide\"");
            StringAssert.Contains(indexHtml, "data-title=\"Public Slide\"");
            Assert.IsFalse(exportedHtml.Contains("data-title=\"Hidden Slide\"", StringComparison.Ordinal));
            Assert.IsFalse(buttonsHtml.Contains(NotesSentinel, StringComparison.Ordinal));

            using (var zip = ZipFile.OpenRead(zipOut))
            {
                var names = zip.Entries.Select(static e => e.FullName).ToArray();
                CollectionAssert.Contains(names, "index.html");
                CollectionAssert.Contains(names, "assets/pixel.png");
                CollectionAssert.DoesNotContain(names, "deck.md");
                CollectionAssert.DoesNotContain(names, "assets/unused-secret.txt");
                foreach (var entry in zip.Entries)
                {
                    using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                    var content = sr.ReadToEnd();
                    Assert.IsFalse(content.Contains(NotesSentinel, StringComparison.Ordinal));
                    Assert.IsFalse(content.Contains(SkippedSentinel, StringComparison.Ordinal));
                }
            }

            // The web bundle takes the same navigation options as the single file.
            var navZipOut = Path.Combine(root.FullName, "out-nav.zip");
            using (var zipNavOptions = JsonDocument.Parse("""{"navigation":{"buttons":true,"tap":true}}"""))
                await svc.ExportAsync(folder, "slides-web-zip", navZipOut, includeReview: false, exportOptions: zipNavOptions.RootElement, consent: null, projectPath: null, CancellationToken.None);
            using (var navZip = ZipFile.OpenRead(navZipOut))
            {
                using var sr = new StreamReader(navZip.GetEntry("index.html")!.Open(), Encoding.UTF8);
                var zipIndex = sr.ReadToEnd();
                StringAssert.Contains(zipIndex, "<nav class=\"deck-nav\" id=\"deck-nav\"");
                StringAssert.Contains(zipIndex, "const use = { buttons: true, tap: true, swipe: false, address: false };");
                // With buttons and tap, the bar shows where a click of the mouse would go.
                StringAssert.Contains(zipIndex, "nav.dataset.aim = value");
            }

            var exportedNotes = File.ReadAllText(notesOut, Encoding.UTF8);
            StringAssert.Contains(exportedNotes, NotesSentinel);
            Assert.IsFalse(exportedNotes.Contains(SkippedSentinel, StringComparison.Ordinal));

            // Verify generated/slides/s1.html kept the real local image (sanitized BEFORE ../../ rebasing).
            StringAssert.Contains(s1Html, "src=\"../../assets/pixel.png\"");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task SecuritySanitization_NotesFenceBreakout_UndoReplay_MasterCommentPreservation_AndInvalidSourceRefusal()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-sec-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "sec-deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Sec Deck" }, CancellationToken.None);

            // 1. deck.css attempting </style><script> breakout + remote @import + remote url(...)
            File.WriteAllText(Path.Combine(folder, "deck.css"),
                "@import url('https://evil.example/x.css');\n" +
                ".box { background: url('https://evil.example/track.png'); }\n" +
                "</style><script>window.__xss=1</script><style>\n");

            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            File.WriteAllText(Path.Combine(folder, "assets", "unused-secret.txt"), "PRIVATE_ASSET_BY_PROSE_NAME");

            // 2. Frontmatter with comment + nested unknown key, slide with layout BEFORE id + CSS hex color + prose mentioning unused asset + <style>/srcset attempt.
            File.WriteAllText(Path.Combine(folder, "deck.md"),
                "---\n" +
                "# Keep this YAML comment verbatim\n" +
                "slides: 1\n" +
                "title: \"Sec Deck\"\n" +
                "customMeta:\n" +
                "  owner: team-platform\n" +
                "---\n\n" +
                "<!-- slide layout=\"content\" id=\"first\" -->\n" +
                "# Accent #2563EB {#hero}\n\n" +
                "<style>body{display:none}</style>\n" +
                "<img src=\"assets/pixel.png\" srcset=\"https://evil.example/hi.png 2x\" />\n\n" +
                "```css\n" +
                "/* Prose mention MUST NOT pull assets/unused-secret.txt into ZIP! */\n" +
                "background: url(\"assets/unused-secret.txt\");\n" +
                "```\n",
                new UTF8Encoding(false));

            await svc.RunOperationAsync(folder, "sync", null, null, null, CancellationToken.None);

            // Verify </style> breakout and <script> and remote @import are neutralized in compiled HTML.
            var firstHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "first.html"), Encoding.UTF8);
            var indexHtml = File.ReadAllText(Path.Combine(folder, "generated", "index.html"), Encoding.UTF8);
            Assert.IsFalse(firstHtml.Contains("<script>window.__xss=1</script>", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(indexHtml.Contains("<script>window.__xss=1</script>", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(firstHtml.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(firstHtml.Contains("srcset", StringComparison.OrdinalIgnoreCase));

            // 3. set-notes containing `:::` closing fence MUST NOT leak trailing text into audience HTML!
            const string afterFenceSecret = "SECRET_AFTER_TRIPLE_COLON_FENCE_7712";
            using var notesBreakout = JsonDocument.Parse($$"""{"slideId":"first","markdown":"Line 1\n:::\n{{afterFenceSecret}}"}""");
            await svc.RunOperationAsync(folder, "set-notes", notesBreakout.RootElement, null, null, CancellationToken.None);
            var afterNotesHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "first.html"), Encoding.UTF8);
            Assert.IsFalse(afterNotesHtml.Contains(afterFenceSecret, StringComparison.Ordinal), "Embedded ::: in set-notes must not break out into audience HTML!");

            // 4. update-master preserves YAML comment and unknown nested mapping!
            using var masterEdit = JsonDocument.Parse("""{"footer":"Updated Footer"}""");
            await svc.RunOperationAsync(folder, "update-master", masterEdit.RootElement, null, null, CancellationToken.None);
            var deckAfterMaster = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);
            StringAssert.Contains(deckAfterMaster, "# Keep this YAML comment verbatim");
            StringAssert.Contains(deckAfterMaster, "owner: team-platform");
            StringAssert.Contains(deckAfterMaster, "Updated Footer");

            // 5. duplicate-slides rewrites id even when layout precedes id, AND keeps #2563EB hex color untouched!
            using var dupReq = JsonDocument.Parse("""{"ids":["first"]}""");
            var dupOut = await svc.RunOperationAsync(folder, "duplicate-slides", dupReq.RootElement, null, null, CancellationToken.None);
            var dupId = dupOut.Output!.Value.GetProperty("createdIds")[0].GetString()!;
            var deckAfterDup = File.ReadAllText(Path.Combine(folder, "deck.md"), Encoding.UTF8);
            StringAssert.Contains(deckAfterDup, $"id=\"{dupId}\"");
            StringAssert.Contains(deckAfterDup, "# Accent #2563EB {#hero-" + dupId + "}");

            // 6. extract-slide + replay its Undo (`inline-slide`) works end-to-end!
            using var extReq = JsonDocument.Parse("""{"id":"first","path":"slides/first.md"}""");
            var extOut = await svc.RunOperationAsync(folder, "extract-slide", extReq.RootElement, null, null, CancellationToken.None);
            Assert.IsTrue(File.Exists(Path.Combine(folder, "slides", "first.md")));
            Assert.IsNotNull(extOut.Undo);
            await svc.RunOperationAsync(folder, extOut.Undo!.Operation, extOut.Undo.Input, null, null, CancellationToken.None);
            Assert.IsFalse(File.Exists(Path.Combine(folder, "slides", "first.md")));

            // 7. Web ZIP MUST NOT include assets/unused-secret.txt merely because it appeared in a code block!
            var zipPath = Path.Combine(root.FullName, "sec-web.zip");
            await svc.ExportAsync(folder, "slides-web-zip", zipPath, false, null, null, null, CancellationToken.None);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                CollectionAssert.DoesNotContain(zip.Entries.Select(static e => e.FullName).ToArray(), "assets/unused-secret.txt");
            }

            // 8. Fatal source error (duplicate slide ID) MUST refuse export instead of serving stale index.html!
            File.WriteAllText(Path.Combine(folder, "deck.md"),
                "---\nslides: 1\n---\n\n<!-- slide id=\"dup\" -->\n# A\n\n---\n\n<!-- slide id=\"dup\" -->\n# B\n",
                new UTF8Encoding(false));
            var staleHtmlOut = Path.Combine(root.FullName, "stale.html");
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                svc.ExportAsync(folder, "html", staleHtmlOut, false, null, null, null, CancellationToken.None).AsTask());
            Assert.IsFalse(File.Exists(staleHtmlOut));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task DeckFonts_UpdateMaster_LocalFontFaces_AndExports_WorkEndToEnd()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-fonts-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "font-deck");
            await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Font Deck" }, CancellationToken.None);

            // Bundle a local .woff2 font in assets/fonts/ + assets/catalog.json (matching ArtifactFontService output).
            Directory.CreateDirectory(Path.Combine(folder, "assets", "fonts"));
            byte[] woff2 = [0x77, 0x4F, 0x46, 0x32, 0x00, 0x01, 0x00, 0x00, 0xAA, 0xBB, 0xCC, 0xDD];
            File.WriteAllBytes(Path.Combine(folder, "assets", "fonts", "fraunces-400.woff2"), woff2);
            File.WriteAllText(Path.Combine(folder, "assets", "catalog.json"),
                """
                {
                  "schemaVersion": 1,
                  "assets": [
                    {
                      "path": "assets/fonts/fraunces-400.woff2",
                      "kind": "font",
                      "rights": "redistributable",
                      "family": "Fraunces",
                      "weight": "400",
                      "style": "normal",
                      "license": "OFL-1.1"
                    }
                  ]
                }
                """);

            // Update deck master fonts via update-master.
            using var fontUpdate = JsonDocument.Parse(
                """{"fontDisplay":"\"Fraunces\", Georgia, serif","fontBody":"\"Plus Jakarta Sans\", system-ui, sans-serif","fontMono":"\"JetBrains Mono\", monospace"}""");
            await svc.RunOperationAsync(folder, "update-master", fontUpdate.RootElement, null, null, CancellationToken.None);

            // Inspect returns font overrides, effective stacks, and localFonts.
            using var emptyIn = JsonDocument.Parse("{}");
            var inspectRes = await svc.RunOperationAsync(folder, "inspect", emptyIn.RootElement, null, null, CancellationToken.None);
            var outEl = inspectRes.Output!.Value;
            Assert.AreEqual("\"Fraunces\", Georgia, serif", outEl.GetProperty("fontDisplay").GetString());
            Assert.AreEqual("\"Plus Jakarta Sans\", system-ui, sans-serif", outEl.GetProperty("fontBody").GetString());
            Assert.AreEqual("\"JetBrains Mono\", monospace", outEl.GetProperty("fontMono").GetString());
            CollectionAssert.AreEqual(new[] { "Fraunces" }, outEl.GetProperty("localFonts").EnumerateArray().Select(static e => e.GetString()).ToArray());

            // Compiled slide HTML and offline index.html both emit @font-face and font stack overrides.
            var slideHtml = File.ReadAllText(Path.Combine(folder, "generated", "slides", "intro.html"), Encoding.UTF8);
            StringAssert.Contains(slideHtml, "font-family: \"Fraunces\";");
            StringAssert.Contains(slideHtml, "url(\"../../assets/fonts/fraunces-400.woff2\") format(\"woff2\")");
            StringAssert.Contains(slideHtml, "--slide-font-display: \"Fraunces\", Georgia, serif;");

            var indexHtml = File.ReadAllText(Path.Combine(folder, "generated", "index.html"), Encoding.UTF8);
            StringAssert.Contains(indexHtml, "url(\"../assets/fonts/fraunces-400.woff2\") format(\"woff2\")");

            // Offline single-HTML export inlines the bundled .woff2 as a base64 data URI!
            var offlineHtmlPath = Path.Combine(root.FullName, "deck-offline.html");
            await svc.ExportAsync(folder, "html", offlineHtmlPath, false, null, null, null, CancellationToken.None);
            var offlineHtml = File.ReadAllText(offlineHtmlPath, Encoding.UTF8);
            StringAssert.Contains(offlineHtml, "data:font/woff2;base64," + Convert.ToBase64String(woff2));

            // PPTX theme palette picks up DeckFonts Display and Body primary families!
            var compiled = SlidesCompiler.Compile(folder, writeOutputs: false);
            var pptxPalette = SlidesThemeBinding.ResolvePptxThemePalette(folder, SlideThemes.Resolve(compiled.Scene.ThemeId), "dark", compiled.Scene.Fonts);
            Assert.AreEqual("Fraunces", pptxPalette.HeadingFont);
            Assert.AreEqual("Plus Jakarta Sans", pptxPalette.BodyFont);

            // Clearing fontDisplay resets it to theme default while keeping fontBody.
            using var clearDisplay = JsonDocument.Parse("""{"fontDisplay":""}""");
            await svc.RunOperationAsync(folder, "update-master", clearDisplay.RootElement, null, null, CancellationToken.None);
            var afterClear = SlidesCompiler.Compile(folder, writeOutputs: false);
            Assert.IsNull(afterClear.Scene.Fonts?.Display);
            Assert.AreEqual("\"Plus Jakarta Sans\", system-ui, sans-serif", afterClear.Scene.Fonts?.Body);

            // Private (`internal-only`) and hostile-name fonts:
            // 1) Local preview keeps the private font while escaping `</style><script>` safely in parsed HTML.
            // 2) Audience exports (`html` and `slides-web-zip`) MUST omit `internal-only` font bytes and report `slides.omittedPrivateFont`!
            byte[] privateWoff2 = [0x77, 0x4F, 0x46, 0x32, 0x00, 0x01, 0x00, 0x00, 0x50, 0x52, 0x49, 0x56];
            File.WriteAllBytes(Path.Combine(folder, "assets", "fonts", "corp-brand.woff2"), privateWoff2);
            File.WriteAllText(Path.Combine(folder, "assets", "catalog.json"),
                """
                {
                  "schemaVersion": 1,
                  "assets": [
                    {
                      "path": "assets/fonts/fraunces-400.woff2",
                      "kind": "font",
                      "rights": "redistributable",
                      "family": "Fraunces</style><script>window.__xss=1</script>",
                      "weight": "400",
                      "style": "normal",
                      "license": "OFL-1.1"
                    },
                    {
                      "path": "assets/fonts/corp-brand.woff2",
                      "kind": "font",
                      "rights": "internal-only",
                      "family": "Corp Brand",
                      "weight": "400",
                      "style": "normal"
                    }
                  ]
                }
                """);

            SlidesCompiler.Compile(folder, writeOutputs: true);
            var compiledSlideDoc = File.ReadAllText(Path.Combine(folder, "generated", "slides", "intro.html"), Encoding.UTF8);
            Assert.IsFalse(compiledSlideDoc.Contains("<script>window.__xss=1</script>", StringComparison.OrdinalIgnoreCase), "Font family must not break out of <style> tag.");
            StringAssert.Contains(compiledSlideDoc, "corp-brand.woff2", "Local preview may still render internal-only fonts.");

            // Offline HTML export omits private font bytes and reports slides.omittedPrivateFont!
            var privateB64 = Convert.ToBase64String(privateWoff2);
            var safeHtmlOut = Path.Combine(root.FullName, "deck-safe.html");
            var htmlExportRes = await svc.ExportAsync(folder, "html", safeHtmlOut, false, null, null, null, CancellationToken.None);
            var safeHtml = File.ReadAllText(safeHtmlOut, Encoding.UTF8);
            Assert.IsFalse(safeHtml.Contains(privateB64, StringComparison.Ordinal), "Private font bytes must not be inlined in audience HTML export.");
            Assert.IsFalse(safeHtml.Contains("corp-brand.woff2", StringComparison.Ordinal), "Private font URL must not be emitted in audience HTML export.");
            Assert.IsTrue(htmlExportRes.Losses.Any(static p => p.Code == "slides.omittedPrivateFont"));

            // Offline Web ZIP export omits private font file and reports slides.omittedPrivateFont!
            var safeZipOut = Path.Combine(root.FullName, "deck-safe.zip");
            var zipExportRes = await svc.ExportAsync(folder, "slides-web-zip", safeZipOut, false, null, null, null, CancellationToken.None);
            Assert.IsTrue(zipExportRes.Losses.Any(static p => p.Code == "slides.omittedPrivateFont"));
            using (var zip = ZipFile.OpenRead(safeZipOut))
            {
                var names = zip.Entries.Select(static e => e.FullName).ToArray();
                CollectionAssert.Contains(names, "assets/fonts/fraunces-400.woff2");
                CollectionAssert.DoesNotContain(names, "assets/fonts/corp-brand.woff2");
            }

            // Effective fonts honor bound inputs/theme/tokens.json before standalone theme fallback.
            Directory.CreateDirectory(Path.Combine(folder, "inputs", "theme"));
            File.WriteAllText(Path.Combine(folder, "inputs", "theme", "tokens.json"),
                """{"dark":{"font.display":"'Newsreader', Georgia, serif","font.body":"'IBM Plex Sans', sans-serif","font.mono":"'Fira Code', monospace"}}""");
            var (effDisplay, effBody, effMono) = SlidesThemeBinding.ResolveEffectiveFonts(folder, SlideThemes.Resolve("editorial-dark"), "dark", deckFonts: null);
            Assert.AreEqual("'Newsreader', Georgia, serif", effDisplay);
            Assert.AreEqual("'IBM Plex Sans', sans-serif", effBody);
            Assert.AreEqual("'Fira Code', monospace", effMono);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task GeneratedIndex_EnsureGenerated_Remix_Pack_AndLegacySyncMigration_WorkEndToEnd()
    {
        var root = Directory.CreateTempSubdirectory("codealta-slides-gen-");
        try
        {
            var svc = CreateService();
            var folder = Path.Combine(root.FullName, "gen-deck");
            var created = await svc.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Generated Deck" }, CancellationToken.None);
            Assert.AreEqual(SlidesCompiler.GeneratedIndexDocument, created.Manifest.Manifest!.Entry);
            Assert.IsTrue(File.Exists(Path.Combine(folder, "generated", "index.html")));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "index.html")));

            // Simulate a source-only git checkout with generated/ absent.
            Directory.Delete(Path.Combine(folder, "generated"), recursive: true);
            Assert.IsFalse(Directory.Exists(Path.Combine(folder, "generated")));

            // Pack and Remix succeed from a source-only folder.
            var packedZip = Path.Combine(root.FullName, "gen-deck.alta-artifact.zip");
            await svc.PackAsync(folder, packedZip, false, null, CancellationToken.None);
            Assert.IsTrue(File.Exists(packedZip));
            Assert.IsFalse(Directory.Exists(Path.Combine(folder, "generated")), "PackAsync must not mutate the source folder.");

            var remixedFolder = Path.Combine(root.FullName, "gen-deck-remix");
            var remixed = await svc.RemixAsync(folder, remixedFolder, "Remixed Deck", null, false, CancellationToken.None);
            Assert.IsTrue(File.Exists(Path.Combine(remixedFolder, "generated", "index.html")));
            Assert.AreEqual(SlidesCompiler.GeneratedIndexDocument, remixed.Manifest.Manifest!.Entry);

            // EnsureGeneratedAsync compiles missing generated/ on demand.
            Assert.IsTrue(await svc.EnsureGeneratedAsync(folder, null, CancellationToken.None));
            Assert.IsTrue(File.Exists(Path.Combine(folder, "generated", "index.html")));
            Assert.IsFalse(await svc.EnsureGeneratedAsync(folder, null, CancellationToken.None));

            // Legacy sync migration updates entry="index.html" to generated/index.html and removes root index.html.
            var manifestPath = Path.Combine(folder, ArtifactManifest.FileName);
            File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace(SlidesCompiler.GeneratedIndexDocument, "index.html", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(folder, "index.html"), "<html>legacy</html>");
            await svc.RunOperationAsync(folder, "sync", null, null, null, CancellationToken.None);
            Assert.AreEqual(SlidesCompiler.GeneratedIndexDocument, svc.Open(folder).Manifest.Manifest!.Entry);
            Assert.IsFalse(File.Exists(Path.Combine(folder, "index.html")));
            Assert.IsTrue(File.Exists(Path.Combine(folder, "generated", "index.html")));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
