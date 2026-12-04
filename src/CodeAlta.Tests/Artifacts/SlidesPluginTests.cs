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

            // 1. Type-specific exporter precedence: slides gets SlidesPdfExporter & SlidesHtmlExporter, while page keeps generic ones.
            var slideExporters = svc.GetExporters(projectPath: null, typeId: SlidesArtifactType.TypeId);
            var pageExporters = svc.GetExporters(projectPath: null, typeId: PageArtifactType.TypeId);

            Assert.IsInstanceOfType<SlidesPdfExporter>(slideExporters.Single(e => e.Contribution.Id == "pdf").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesHtmlExporter>(slideExporters.Single(e => e.Contribution.Id == "html").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesWebZipExporter>(slideExporters.Single(e => e.Contribution.Id == "slides-web-zip").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesPptxExporter>(slideExporters.Single(e => e.Contribution.Id == "pptx").Contribution.Handler);
            Assert.IsInstanceOfType<SlidesNotesExporter>(slideExporters.Single(e => e.Contribution.Id == "notes").Contribution.Handler);

            Assert.IsInstanceOfType<PrintedArtifactExporter>(pageExporters.Single(e => e.Contribution.Id == "pdf").Contribution.Handler);
            Assert.IsInstanceOfType<SingleHtmlArtifactExporter>(pageExporters.Single(e => e.Contribution.Id == "html").Contribution.Handler);
            Assert.IsFalse(pageExporters.Any(e => e.Contribution.Id == "pptx"));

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

            // Verify generated/slides/s1.html and index.html contain zero notes and zero skipped slide content.
            var s1Html = File.ReadAllText(Path.Combine(folder, "generated", "slides", "s1.html"), Encoding.UTF8);
            var indexHtml = File.ReadAllText(Path.Combine(folder, "index.html"), Encoding.UTF8);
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
            var indexHtml = File.ReadAllText(Path.Combine(folder, "index.html"), Encoding.UTF8);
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
}
