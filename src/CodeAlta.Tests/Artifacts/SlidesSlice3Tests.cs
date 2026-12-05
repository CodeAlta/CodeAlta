using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Export;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// Slice 3 tests: design-system binding + OnInputsChangedAsync auto-recompile, detach-theme-keeping-look with rights
/// gating, PPTX privacy sentinel scan across every ZIP entry, opt-in notes/skipped, and strict export refusal.
/// </summary>
[TestClass]
public sealed class SlidesSlice3Tests
{
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-slides-s3-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () =>
        [
            new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            new(SlidesArtifactType.Contribution, SlidesPlugin.Id),
        ],
        Exporters = static () => [.. SlidesExporters.All.Select(static e => new ArtifactExporterRegistration(e, SlidesPlugin.Id))],
    });

    [TestMethod]
    public async Task BindDesignSystem_AutoRecompilesOnBindAndUpdate_AndDetachKeepingLookRespectsAssetRights()
    {
        var service = CreateService();
        var dsFolder = Path.Combine(_root, "brand-ds");
        var deckFolder = Path.Combine(_root, "q4-deck");

        await service.CreateAsync(new()
        {
            Folder = dsFolder,
            Type = DesignSystemArtifactType.TypeId,
            Title = "Brand DS",
            Input = Json("""{ "preset": "swiss-editorial" }"""),
        }, CancellationToken.None);

        // Add one redistributable font and one internal-only font to the design system.
        Directory.CreateDirectory(Path.Combine(dsFolder, "assets", "fonts"));
        File.WriteAllBytes(Path.Combine(dsFolder, "assets", "fonts", "brand-open.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x11]);
        File.WriteAllBytes(Path.Combine(dsFolder, "assets", "fonts", "brand-private.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x22]);
        File.WriteAllText(Path.Combine(dsFolder, "assets", "catalog.json"), """
            {
              "schemaVersion": 1,
              "assets": [
                { "path": "assets/fonts/brand-open.woff2", "kind": "font", "family": "Brand Open", "weight": "400", "rights": "redistributable" },
                { "path": "assets/fonts/brand-private.woff2", "kind": "font", "family": "Brand Private", "weight": "700", "rights": "internal-only" }
              ]
            }
            """);

        await service.CreateAsync(new()
        {
            Folder = deckFolder,
            Type = SlidesArtifactType.TypeId,
            Title = "Q4 Deck",
        }, CancellationToken.None);

        // Bind design-system to the slides deck: OnInputsChangedAsync must recompile automatically!
        var bound = await service.BindInputAsync(
            deckFolder,
            new() { Slot = "theme", ProviderFolder = dsFolder, ProviderKey = "brand-ds" },
            expectedRevision: null,
            consumerProjectPath: null,
            CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "inputs", "theme", "slides.css")));
        var slideHtmlAfterBind = File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html"));
        StringAssert.Contains(slideHtmlAfterBind, "@layer ds-slides");
        StringAssert.Contains(slideHtmlAfterBind, "--ds-slide-surface:");

        // Mutate provider token, then re-bind/update pin -> slide HTML reflects new color automatically!
        var dsOpen = service.Open(dsFolder);
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.accent", "value": "#7C3AED", "mode": "light" }"""), dsOpen.Revision, null, CancellationToken.None);
        var updated = await service.BindInputAsync(
            deckFolder,
            new() { Slot = "theme", ProviderFolder = dsFolder, ProviderKey = "brand-ds" },
            expectedRevision: bound.Artifact.Revision,
            consumerProjectPath: null,
            CancellationToken.None);
        StringAssert.Contains(File.ReadAllText(Path.Combine(deckFolder, "inputs", "theme", "tokens.css")), "#7C3AED");
        StringAssert.Contains(File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html")), "#7C3AED");

        // Single-call detach-theme-keeping-look atomically snapshots styles & affirmative-rights redistributable assets,
        // removes the manifest binding & inputs/theme/ mount, and recompiles into a standalone deck!
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "inputs", "theme", "assets", "catalog.json")), "Projection must emit explicit rights catalog for redistributable assets.");
        var snap = await service.RunOperationAsync(deckFolder, "detach-theme-keeping-look", Json("""{}"""), updated.Artifact.Revision, null, CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "deck.css")));
        StringAssert.Contains(File.ReadAllText(Path.Combine(deckFolder, "deck.css")), "#7C3AED");
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "assets", "theme", "fonts", "brand-open.woff2")));
        Assert.IsFalse(File.Exists(Path.Combine(deckFolder, "assets", "theme", "fonts", "brand-private.woff2")));
        Assert.IsFalse(Directory.Exists(Path.Combine(deckFolder, "inputs", "theme")), "Single detach-theme-keeping-look op must remove inputs/theme mount.");
        Assert.IsNull(ArtifactService.ReadManifest(deckFolder).Manifest?.Uses, "Single detach-theme-keeping-look op must remove theme binding from artifact.json.");

        var slideHtmlAfterDetach = File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html"));
        Assert.IsFalse(slideHtmlAfterDetach.Contains("@layer ds-slides", StringComparison.Ordinal));
        StringAssert.Contains(slideHtmlAfterDetach, "#7C3AED");
        var check = await service.CheckAsync(deckFolder, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid, string.Join("; ", check.Errors.Select(static e => e.Message)));
    }

    [TestMethod]
    public async Task Slice3ReviewFixes_LegacyInvalidCss_MissingRightsDeny_FatalOnInputsRollback_AndLockedRevisionExport()
    {
        var service = CreateService();
        var dsFolder = Path.Combine(_root, "fix-ds");
        var deckFolder = Path.Combine(_root, "fix-deck");

        await service.CreateAsync(new()
        {
            Folder = dsFolder,
            Type = DesignSystemArtifactType.TypeId,
            Title = "Fix DS",
            Input = Json("""{ "preset": "swiss-editorial" }"""),
        }, CancellationToken.None);
        await service.CreateAsync(new()
        {
            Folder = deckFolder,
            Type = SlidesArtifactType.TypeId,
            Title = "Fix Deck",
        }, CancellationToken.None);

        // 1. Legacy slides.css with `rgb(bogus)` is stripped on compile with diagnostic (never emitted into slide HTML).
        var legacyThemeDir = Path.Combine(deckFolder, "inputs", "theme");
        Directory.CreateDirectory(Path.Combine(legacyThemeDir, "assets", "fonts"));
        File.WriteAllBytes(Path.Combine(legacyThemeDir, "assets", "fonts", "unknown-rights.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x33]);
        File.WriteAllText(Path.Combine(legacyThemeDir, "tokens.css"), "@font-face { font-family: 'Mystery'; src: url('assets/fonts/unknown-rights.woff2'); }\n");
        File.WriteAllText(Path.Combine(legacyThemeDir, "slides.css"), ":root {\n  --ds-chart-1: rgb(bogus);\n  --ds-chart-2: #10B981;\n}\n");

        var compiled = CodeAlta.Plugin.Slides.Compile.SlidesCompiler.Compile(deckFolder, writeOutputs: true);
        Assert.IsTrue(compiled.Diagnostics.Any(static d => d.Code == "slides.invalidThemeCssDeclaration"));
        var slideHtml = File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html"));
        Assert.IsFalse(slideHtml.Contains("rgb(bogus)", StringComparison.Ordinal));
        StringAssert.Contains(slideHtml, "--ds-chart-2: #10B981;");

        // 2. Missing/unknown rights asset is DENIED on detach-theme-keeping-look (never copied without affirmative `redistributable` grant!).
        var (_, copiedAssets, warnings) = CodeAlta.Plugin.Slides.Compile.SlidesThemeBinding.SnapshotBoundThemeToDeck(deckFolder);
        Assert.AreEqual(0, copiedAssets.Count);
        Assert.IsFalse(File.Exists(Path.Combine(deckFolder, "assets", "theme", "fonts", "unknown-rights.woff2")));
        Assert.IsTrue(warnings.Any(static w => w.Code == "slides.nonRedistributableThemeAsset"));
        Directory.Delete(Path.Combine(deckFolder, "inputs"), recursive: true);

        // 3. Fatal Markdown error causes BindInputAsync -> OnInputsChangedAsync to abort & preserve prior state cleanly!
        var goodHtmlBefore = File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html"));
        File.WriteAllText(Path.Combine(deckFolder, "deck.md"), "---\nslides: 1\n: [unclosed yaml\n", new UTF8Encoding(false));
        await Assert.ThrowsAsync<CodeAlta.Plugins.Abstractions.ArtifactOperationException>(async () =>
            await service.BindInputAsync(deckFolder, new() { Slot = "theme", ProviderFolder = dsFolder }, null, null, CancellationToken.None));
        Assert.IsFalse(Directory.Exists(Path.Combine(deckFolder, "inputs", "theme")), "Aborted bind must not leave inputs/theme behind.");
        Assert.AreEqual(goodHtmlBefore, File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html")));

        // Restore valid deck & test locked expectedRevision refusal during ExportAsync!
        File.WriteAllText(Path.Combine(deckFolder, "deck.md"), "---\nslides: 1\ntitle: Valid\n---\n\n<!-- slide id=\"s1\" -->\n# Hello\n", new UTF8Encoding(false));
        await service.RunOperationAsync(deckFolder, "sync", null, null, null, CancellationToken.None);
        var rev = service.Open(deckFolder).Revision!;
        var outPptx = Path.Combine(_root, "stale.pptx");
        await Assert.ThrowsExactlyAsync<ArtifactConflictException>(async () =>
            await service.ExportAsync(deckFolder, SlidesPptxExporter.FormatId, outPptx, false, null, null, null, true, expectedRevision: "wrong-rev-" + rev, CancellationToken.None));
        Assert.IsFalse(File.Exists(outPptx));
    }

    [TestMethod]
    public async Task PptxExport_DefaultRedactsNotesSkippedAndReviewSentinels_OptInIncludesThem_AndStrictRefusesOnLosses()
    {
        var service = CreateService();
        var deckFolder = Path.Combine(_root, "privacy-deck");
        await service.CreateAsync(new()
        {
            Folder = deckFolder,
            Type = SlidesArtifactType.TypeId,
            Title = "Privacy Deck",
        }, CancellationToken.None);

        const string noteSentinel = "PRIVATE_SPEAKER_NOTE_SENTINEL_9941";
        const string skippedSentinel = "SKIPPED_DRAFT_SLIDE_SENTINEL_8832";
        const string reviewSentinel = "PRIVATE_REVIEW_COMMENT_SENTINEL_7723";

        var deckMd = $"""
            ---
            title: Privacy Deck
            aspect: 16:9
            ---

            <!-- slide id="s-01" layout="content" -->
            # Public Summary

            Visible audience takeaway.

            ::: notes
            {noteSentinel}
            :::

            ---

            <!-- slide id="s-02" layout="content" skip=true -->
            # Internal Backup

            {skippedSentinel}

            ---

            <!-- slide id="s-03" layout="content" -->
            # Formula Slide

            $$
            E = mc^2
            $$
            """;
        File.WriteAllText(Path.Combine(deckFolder, "deck.md"), deckMd, new UTF8Encoding(false));

        // Add a real review comment thread under the official review folder!
        var reviewFolder = ArtifactService.GetReviewFolder(deckFolder);
        Directory.CreateDirectory(reviewFolder);
        File.WriteAllText(Path.Combine(reviewFolder, "comments.json"), $$"""
            { "version": 1, "threads": [{ "id": "t1", "status": "open", "comments": [{ "id": "c1", "body": "{{reviewSentinel}}" }] }] }
            """);

        // Recompile via check-deck
        await service.RunOperationAsync(deckFolder, "check-deck", null, null, null, CancellationToken.None);

        // 1. Default PPTX export: ZERO sentinels anywhere in ANY part of the .pptx ZIP archive!
        var defaultPptx = Path.Combine(_root, "default.pptx");
        var defaultExport = await service.ExportAsync(deckFolder, SlidesPptxExporter.FormatId, defaultPptx, includeReview: false, exportOptions: null, consent: null, projectPath: null, replace: true, CancellationToken.None);
        Assert.AreEqual(defaultPptx, defaultExport.Path);
        Assert.IsTrue(File.Exists(defaultPptx));

        var defaultContents = ReadAllZipText(defaultPptx);
        Assert.IsFalse(defaultContents.Contains(noteSentinel, StringComparison.Ordinal), "Default PPTX must NEVER leak speaker notes.");
        Assert.IsFalse(defaultContents.Contains(skippedSentinel, StringComparison.Ordinal), "Default PPTX must NEVER leak skipped slides.");
        Assert.IsFalse(defaultContents.Contains(reviewSentinel, StringComparison.Ordinal), "Default PPTX must NEVER leak .alta-review comments.");
        StringAssert.Contains(defaultContents, "Visible audience takeaway.");

        // 2. Opt-in includeNotes=true & includeSkipped=true: notes and skipped slide ARE included, review sentinel STILL excluded!
        var optInPptx = Path.Combine(_root, "optin.pptx");
        var optInExport = await service.ExportAsync(
            deckFolder,
            SlidesPptxExporter.FormatId,
            optInPptx,
            includeReview: false,
            exportOptions: Json("""{ "profile": "editable", "includeNotes": true, "includeSkipped": true }"""),
            consent: null,
            projectPath: null,
            replace: true,
            CancellationToken.None);
        Assert.AreEqual(optInPptx, optInExport.Path);
        var optInContents = ReadAllZipText(optInPptx);
        StringAssert.Contains(optInContents, noteSentinel);
        StringAssert.Contains(optInContents, skippedSentinel);
        Assert.IsFalse(optInContents.Contains(reviewSentinel, StringComparison.Ordinal), "Review comments must NEVER enter PPTX.");

        // 3. preview-export predicts the math-block loss deterministically; profile="strict" refuses without writing output file!
        var previewOutcome = await service.RunOperationAsync(
            deckFolder,
            "preview-export",
            Json("""{ "format": "pptx", "options": { "profile": "strict" } }"""),
            null,
            null,
            CancellationToken.None);
        Assert.IsTrue(previewOutcome.Output.HasValue);
        Assert.IsGreaterThan(0, previewOutcome.Output.Value.GetProperty("lossCount").GetInt32(), "Expected math block loss prediction in preview-export.");
        Assert.IsGreaterThan(0, previewOutcome.Output.Value.GetProperty("losses").GetArrayLength());

        var strictPptx = Path.Combine(_root, "strict.pptx");
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await service.ExportAsync(
                deckFolder,
                SlidesPptxExporter.FormatId,
                strictPptx,
                includeReview: false,
                exportOptions: Json("""{ "profile": "strict" }"""),
                consent: null,
                projectPath: null,
                replace: true,
                CancellationToken.None));
        Assert.IsFalse(File.Exists(strictPptx), "Strict export refusal must not leave a partial PPTX file behind.");
    }

    private static string ReadAllZipText(string zipPath)
    {
        var sb = new StringBuilder();
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            sb.AppendLine($"=== {entry.FullName} ===");
            sb.AppendLine(Encoding.UTF8.GetString(ms.ToArray()));
        }
        return sb.ToString();
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
