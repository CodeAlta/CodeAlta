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

        // Snapshot theme into deck.css before detaching, respecting redistribution rights.
        var snap = await service.RunOperationAsync(deckFolder, "detach-theme-keeping-look", Json("""{}"""), updated.Artifact.Revision, null, CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "deck.css")));
        StringAssert.Contains(File.ReadAllText(Path.Combine(deckFolder, "deck.css")), "#7C3AED");
        Assert.IsTrue(File.Exists(Path.Combine(deckFolder, "assets", "theme", "fonts", "brand-open.woff2")));
        Assert.IsFalse(File.Exists(Path.Combine(deckFolder, "assets", "theme", "fonts", "brand-private.woff2")));

        // Detach the bound input -> OnInputsChangedAsync recompiles without @layer ds-slides, keeps deck.css styling, and deck remains valid.
        await service.DetachInputAsync(deckFolder, "theme", null, snap.Revision, null, CancellationToken.None);
        Assert.IsFalse(Directory.Exists(Path.Combine(deckFolder, "inputs", "theme")));
        var slideHtmlAfterDetach = File.ReadAllText(Path.Combine(deckFolder, "generated", "slides", "intro.html"));
        Assert.IsFalse(slideHtmlAfterDetach.Contains("@layer ds-slides", StringComparison.Ordinal));
        StringAssert.Contains(slideHtmlAfterDetach, "#7C3AED");
        var check = await service.CheckAsync(deckFolder, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid, string.Join("; ", check.Errors.Select(static e => e.Message)));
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
