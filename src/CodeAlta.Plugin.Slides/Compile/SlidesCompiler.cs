using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Markdown;
using Markdig;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>Compiled metadata for one slide in a deck.</summary>
public sealed record CompiledSlideModel(
    int Index,
    string Id,
    string Title,
    string Layout,
    string Recipe,
    string? Section,
    bool Skipped,
    string Transition,
    string Tone,
    string Mode,
    string SourceFile,
    bool IsIncluded,
    string HtmlFile,
    bool HasNotes,
    string? NotesMarkdown,
    int StepCount,
    string ThumbnailKey,
    IReadOnlyList<string> UnmappedSlots);

/// <summary>Full compiled presentation scene produced by <see cref="SlidesCompiler"/>.</summary>
public sealed record SlidesScene(
    int SchemaVersion,
    string Title,
    string Lang,
    string ThemeId,
    int CanvasWidth,
    int CanvasHeight,
    DeckDefaults Defaults,
    DeckChrome Chrome,
    IReadOnlyList<CompiledSlideModel> Slides,
    IReadOnlyList<ArtifactProblem> Diagnostics,
    DeckFonts? Fonts = null);

/// <summary>Deterministic 3-way SHA-256 build receipt written to <c>generated/build.json</c> (zero timestamps).</summary>
public sealed record SlidesBuildReceipt(
    int SchemaVersion,
    string CompilerVersion,
    IReadOnlyDictionary<string, string> InputHashes,
    IReadOnlyDictionary<string, string> OutputHashes);

/// <summary>Output of <see cref="SlidesCompiler.Compile"/>.</summary>
public sealed record SlidesCompileResult(
    SlideDocumentAst Ast,
    SlidesScene Scene,
    IReadOnlyList<string> WrittenFiles,
    SlidesBuildReceipt Receipt,
    IReadOnlyList<ArtifactProblem> Diagnostics,
    string AudienceHtml = "",
    IReadOnlyDictionary<string, byte[]>? CompiledFiles = null);

/// <summary>
/// Deterministic pure-C# compiler for <c>type: "slides"</c>. Emits audience-safe per-slide HTML
/// (<c>generated/slides/&lt;id&gt;.html</c>), <c>generated/deck.json</c>, shared Stage <c>generated/board.json</c>,
/// standalone offline <c>generated/index.html</c> (zero notes, zero skipped slides, zero host RPC), and <c>generated/build.json</c>.
/// Writes ONLY changed files so a no-op compile touches zero bytes.
/// </summary>
public static class SlidesCompiler
{
    /// <summary>Current compiler version recorded in <c>generated/build.json</c>.</summary>
    public const string CompilerVersion = "1.0.0";

    /// <summary>Artifact-relative path of the compiled standalone offline deck document.</summary>
    public const string GeneratedIndexDocument = "generated/index.html";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly MarkdownPipeline InlineRenderPipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseGenericAttributes()
        .Build();

    /// <summary>Compiles a slides artifact folder deterministically.</summary>
    /// <param name="artifactFolder">Full path to the artifact folder.</param>
    /// <param name="writeOutputs">When true, writes changed generated outputs to disk (preserving last-good outputs on fatal syntax errors).</param>
    public static SlidesCompileResult Compile(string artifactFolder, bool writeOutputs = true)
        => CompileCore(artifactFolder, writeOutputs, forExport: false, SlidesPlayerNavigation.KeysOnly);

    /// <summary>
    /// Compiles an audience-safe offline <c>index.html</c> in memory (omitting non-redistributable local fonts
    /// such as <c>internal-only</c> brand fonts and reporting each omission) without modifying local preview files on disk.
    /// </summary>
    public static (string IndexHtml, IReadOnlyList<ArtifactProblem> Diagnostics) BuildAudienceExportIndexHtml(string artifactFolder)
        => BuildAudienceExportIndexHtml(artifactFolder, SlidesPlayerNavigation.KeysOnly);

    /// <summary>
    /// Compiles an audience-safe offline <c>index.html</c> in memory, as <see cref="BuildAudienceExportIndexHtml(string)"/> does,
    /// whose player moves between slides with the keys and the ways <paramref name="navigation"/> chooses.
    /// </summary>
    public static (string IndexHtml, IReadOnlyList<ArtifactProblem> Diagnostics) BuildAudienceExportIndexHtml(string artifactFolder, SlidesPlayerNavigation navigation)
    {
        var result = CompileCore(artifactFolder, writeOutputs: false, forExport: true, navigation);
        var exportDiagnostics = new List<ArtifactProblem>(result.Diagnostics);
        foreach (var font in ArtifactFontCss.ReadCatalogFonts(artifactFolder))
        {
            if (!string.Equals(font.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
            {
                exportDiagnostics.Add(new ArtifactProblem(
                    "slides.omittedPrivateFont",
                    $"Omitted local font `{font.Family}` (`{font.Path}`) from export because its rights are `{font.Rights}` (only `redistributable` fonts are bundled into audience exports).",
                    font.Path,
                    ArtifactProblemSeverity.Warning));
            }
        }

        return (result.AudienceHtml, exportDiagnostics);
    }

    private static SlidesCompileResult CompileCore(string artifactFolder, bool writeOutputs, bool forExport, SlidesPlayerNavigation navigation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactFolder);
        var fullFolder = Path.GetFullPath(artifactFolder);
        var ast = SlidesMarkdownParser.Parse(fullFolder);
        var diagnostics = new List<ArtifactProblem>(ast.Diagnostics);

        var hasFatalParseError = HasFatalCompileError(diagnostics);
        var theme = SlideThemes.Resolve(ast.Frontmatter.Theme);
        var deckCssRel = "deck.css";
        var deckCss = ReadOptionalThemeFile(fullFolder, deckCssRel);

        // Optional Design System inputs/theme/ stylesheets (resolved & sanitized cleanly if bound).
        SlidesThemeBinding.ValidateBoundTheme(fullFolder, diagnostics);
        var dsTokensCss = ReadOptionalThemeFile(fullFolder, "inputs/theme/tokens.css");
        var rawDsSlidesCss = ReadOptionalThemeFile(fullFolder, "inputs/theme/slides.css");
        var dsSlidesCss = rawDsSlidesCss is not null ? SlidesThemeBinding.SanitizeBoundSlidesCss(rawDsSlidesCss, diagnostics) : null;
        var slideLocalFontsCss = ArtifactFontCss.EmitFontFaces(fullFolder, assetUrlPrefix: "../../", redistributableOnly: forExport);
        var generatedIndexLocalFontsCss = ArtifactFontCss.EmitFontFaces(fullFolder, assetUrlPrefix: "../", redistributableOnly: forExport);
        var indexLocalFontsCss = ArtifactFontCss.EmitFontFaces(fullFolder, assetUrlPrefix: "", redistributableOnly: forExport);
        var deckFontsKey = $"{ast.Frontmatter.Fonts?.Display ?? ""}|{ast.Frontmatter.Fonts?.Body ?? ""}|{ast.Frontmatter.Fonts?.Mono ?? ""}";
        var themeHash = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes($"{theme.Id}|{deckFontsKey}|{deckCss ?? ""}|{dsTokensCss ?? ""}|{dsSlidesCss ?? ""}|{indexLocalFontsCss}"));

        var compiledSlides = new List<CompiledSlideModel>(ast.Segments.Count);
        var pendingFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var visibleSlideHtmlFragments = new List<(CompiledSlideModel Model, string BodyInnerHtml)>();
        var generatedVisibleSlideHtmlFragments = new List<(CompiledSlideModel Model, string BodyInnerHtml)>();
        var totalVisible = ast.Segments.Count(static s => !s.Header.Skip);
        var visibleNumber = 0;

        // WCAG 2.3.1 Three Flashes check on user deck.css: flag infinite animations faster than 333ms (> 3 Hz).
        if (!string.IsNullOrWhiteSpace(deckCss))
        {
            ValidateDeckCssFlashRisk(deckCss, diagnostics);
        }

        for (var i = 0; i < ast.Segments.Count; i++)
        {
            var seg = ast.Segments[i];
            ValidateDuplicateMatchKeys(seg, diagnostics);
            var (recipe, variant) = SlideLayoutRecipes.Resolve(seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout, ast.Frontmatter);
            var assignment = SlideLayoutRecipes.Assign(recipe, seg.Nodes);
            var title = ExtractSlideTitle(seg, i);
            var mode = seg.Header.Mode ?? ast.Frontmatter.Defaults.Mode ?? theme.DefaultMode;
            var tone = seg.Header.Tone ?? variant?.Tone ?? "surface";
            var transition = seg.Header.Transition ?? ast.Frontmatter.Defaults.Transition ?? "fade";
            var chromeMode = seg.Header.Chrome ?? variant?.Chrome ?? "inherit";
            var unmappedNames = assignment.UnmappedSlots.Select(static u => u.SlotName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var unmappedName in unmappedNames)
            {
                diagnostics.Add(new ArtifactProblem(
                    "slides.unmappedSlot",
                    $"Slide `{seg.SlideId}` has content in slot `{unmappedName}` which is not part of layout `{recipe.Id}` (preserved in Markdown, hidden from audience output).",
                    seg.SourceFile));
            }

            if (!seg.Header.Skip) visibleNumber++;
            var stepCount = ComputeMaxStep(seg.Nodes);
            var htmlFile = $"generated/slides/{seg.SlideId}.html";
            var thumbnailKey = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes($"{seg.ContentSha256}|{themeHash}|{ast.Frontmatter.Canvas.Width}x{ast.Frontmatter.Canvas.Height}|0"))[..16];

            var model = new CompiledSlideModel(
                Index: i,
                Id: seg.SlideId,
                Title: title,
                Layout: seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout,
                Recipe: recipe.Id,
                Section: seg.Header.Section,
                Skipped: seg.Header.Skip,
                Transition: transition,
                Tone: tone,
                Mode: mode,
                SourceFile: seg.SourceFile,
                IsIncluded: seg.IsIncluded,
                HtmlFile: htmlFile,
                HasNotes: !string.IsNullOrWhiteSpace(seg.NotesMarkdown),
                NotesMarkdown: seg.NotesMarkdown,
                StepCount: stepCount,
                ThumbnailKey: thumbnailKey,
                UnmappedSlots: unmappedNames);
            compiledSlides.Add(model);

            var bodyHtml = RenderSlideBodyHtml(model, recipe, assignment, ast.Frontmatter.Chrome, chromeMode, seg.Header.Skip ? i + 1 : visibleNumber, totalVisible, assetPrefix: "../../", new RenderScope(fullFolder, seg.SlideId, seg.SourceFile, diagnostics));
            var slideDocHtml = WrapSlideHtmlDocument(model, ast.Frontmatter, theme, bodyHtml, deckCss, dsTokensCss, dsSlidesCss, slideLocalFontsCss, assetPrefix: "../../");
            pendingFiles[htmlFile] = Utf8.GetBytes(slideDocHtml);

            if (!seg.Header.Skip)
            {
                var rootBodyHtml = RenderSlideBodyHtml(model, recipe, assignment, ast.Frontmatter.Chrome, chromeMode, visibleNumber, totalVisible, assetPrefix: "", new RenderScope(fullFolder, seg.SlideId, seg.SourceFile, null));
                visibleSlideHtmlFragments.Add((model, rootBodyHtml));
                var generatedBodyHtml = RenderSlideBodyHtml(model, recipe, assignment, ast.Frontmatter.Chrome, chromeMode, visibleNumber, totalVisible, assetPrefix: "../", new RenderScope(fullFolder, seg.SlideId, seg.SourceFile, null));
                generatedVisibleSlideHtmlFragments.Add((model, generatedBodyHtml));
            }
        }

        var scene = new SlidesScene(
            SchemaVersion: 1,
            Title: ast.Frontmatter.Title ?? Path.GetFileName(fullFolder),
            Lang: ast.Frontmatter.Lang ?? "en",
            ThemeId: theme.Id,
            CanvasWidth: ast.Frontmatter.Canvas.Width,
            CanvasHeight: ast.Frontmatter.Canvas.Height,
            Defaults: ast.Frontmatter.Defaults,
            Chrome: ast.Frontmatter.Chrome,
            Slides: compiledSlides,
            Diagnostics: diagnostics,
            Fonts: ast.Frontmatter.Fonts);

        // Emit generated/deck.json (author metadata for inspector/studio; NOT served on audience route).
        pendingFiles["generated/deck.json"] = JsonSerializer.SerializeToUtf8Bytes(scene, SlidesCompileJsonContext.Default.SlidesScene);

        // Emit generated/board.json (shared Stage v2 manifest, honoring optional storyboard.yaml coordinates).
        pendingFiles["generated/board.json"] = BuildBoardManifestBytes(fullFolder, scene, diagnostics);

        // Emit standalone offline audience generated/index.html (strips notes, skipped slides, review, host RPC).
        // AudienceHtml stays root-relative for in-memory presentation shows, single-HTML export, and offline Web ZIP.
        var indexHtml = BuildOfflineIndexHtml(scene, theme, visibleSlideHtmlFragments, deckCss, dsTokensCss, dsSlidesCss, indexLocalFontsCss, navigation, assetPrefix: "", desktopShow: !forExport);
        var generatedIndexHtml = BuildOfflineIndexHtml(scene, theme, generatedVisibleSlideHtmlFragments, deckCss, dsTokensCss, dsSlidesCss, generatedIndexLocalFontsCss, SlidesPlayerNavigation.KeysOnly, assetPrefix: "../", desktopShow: false);
        pendingFiles[GeneratedIndexDocument] = Utf8.GetBytes(generatedIndexHtml);

        // Build deterministic 3-way SHA-256 receipt (zero timestamps).
        var inputHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, bytes) in ast.SourceFiles)
            inputHashes[rel] = SlidesMarkdownParser.ComputeSha256Hex(bytes);
        if (deckCss is not null)
            inputHashes[deckCssRel] = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes(deckCss));
        if (dsTokensCss is not null)
            inputHashes["inputs/theme/tokens.css"] = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes(dsTokensCss));
        if (dsSlidesCss is not null)
            inputHashes["inputs/theme/slides.css"] = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes(dsSlidesCss));
        if (!string.IsNullOrEmpty(indexLocalFontsCss))
            inputHashes["assets/catalog.json"] = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes(indexLocalFontsCss));

        var outputHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, bytes) in pendingFiles)
            outputHashes[rel] = SlidesMarkdownParser.ComputeSha256Hex(bytes);

        var receipt = new SlidesBuildReceipt(1, CompilerVersion, inputHashes, outputHashes);
        pendingFiles["generated/build.json"] = JsonSerializer.SerializeToUtf8Bytes(receipt, SlidesCompileJsonContext.Default.SlidesBuildReceipt);

        var written = new List<string>();
        if (writeOutputs && !hasFatalParseError)
        {
            foreach (var (rel, bytes) in pendingFiles)
            {
                var target = ArtifactPath.Combine(fullFolder, rel);
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                    continue;
                File.WriteAllBytes(target, bytes);
                written.Add(rel);
            }

            // Clean up stale generated/slides/*.html files whose slides were removed/renamed.
            var slidesOutDir = ArtifactPath.Combine(fullFolder, "generated/slides");
            if (Directory.Exists(slidesOutDir))
            {
                var expectedSlideFiles = new HashSet<string>(
                    compiledSlides.Select(static s => Path.GetFileName(s.HtmlFile)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var existing in Directory.EnumerateFiles(slidesOutDir, "*.html"))
                {
                    if (!expectedSlideFiles.Contains(Path.GetFileName(existing)))
                    {
                        File.Delete(existing);
                        written.Add($"generated/slides/{Path.GetFileName(existing)}");
                    }
                }
            }
        }

        return new SlidesCompileResult(ast, scene, written, receipt, diagnostics, indexHtml, pendingFiles);
    }

    private static string RenderSlideBodyHtml(
        CompiledSlideModel model,
        SlideLayoutRecipe recipe,
        SlideSlotAssignment assignment,
        DeckChrome chrome,
        string chromeMode,
        int slideNumber,
        int totalVisible,
        string assetPrefix,
        RenderScope scope)
    {
        var sb = new StringBuilder();
        sb.Append("<section class=\"slide-root\" data-slide-id=\"").Append(Enc(model.Id))
          .Append("\" data-layout=\"").Append(Enc(model.Layout))
          .Append("\" data-recipe=\"").Append(Enc(recipe.Id))
          .Append("\" data-tone=\"").Append(Enc(model.Tone))
          .Append("\" data-transition=\"").Append(Enc(model.Transition))
          .Append("\" data-ds-mode=\"").Append(Enc(model.Mode))
          .Append("\">\n");

        if (assignment.Shaders is { Count: > 0 } shaders)
        {
            foreach (var shader in shaders)
            {
                SlidesShaderRuntime.RenderShaderHtml(sb, shader, assetPrefix);
            }
        }

        if (!string.Equals(chromeMode, "hide", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(chrome.Header) || !string.IsNullOrWhiteSpace(chrome.Logo))
            {
                sb.Append("  <header class=\"slide-chrome-header\"><span>").Append(Enc(chrome.Header ?? "")).Append("</span>");
                if (!string.IsNullOrWhiteSpace(chrome.Logo) && ArtifactPath.IsSafe(chrome.Logo))
                {
                    sb.Append("<img class=\"slide-chrome-logo\" src=\"").Append(Enc(assetPrefix + chrome.Logo)).Append("\" alt=\"\" />");
                }
                sb.Append("</header>\n");
            }

            if (!string.IsNullOrWhiteSpace(chrome.Footer) || chrome.Number)
            {
                sb.Append("  <footer class=\"slide-chrome-footer\"><span>").Append(Enc(chrome.Footer ?? "")).Append("</span>");
                if (chrome.Number)
                {
                    sb.Append("<span>").Append(slideNumber.ToString(CultureInfo.InvariantCulture)).Append(" / ").Append(Math.Max(1, totalVisible).ToString(CultureInfo.InvariantCulture)).Append("</span>");
                }
                sb.Append("</footer>\n");
            }
        }

        foreach (var slotName in recipe.Slots)
        {
            if (!assignment.Slots.TryGetValue(slotName, out var slotNodes) || slotNodes.Count == 0) continue;
            sb.Append("  <div class=\"slot-").Append(Enc(slotName));
            if (assignment.SlotClasses is not null && assignment.SlotClasses.TryGetValue(slotName, out var extraSlotCls) && extraSlotCls.Count > 0)
            {
                AppendExtraClasses(sb, extraSlotCls);
            }
            sb.Append("\" data-slot=\"").Append(Enc(slotName)).Append("\">\n");
            foreach (var node in slotNodes)
            {
                RenderNodeHtml(sb, node, assetPrefix, scope);
            }
            sb.Append("  </div>\n");
        }

        foreach (var frame in assignment.Frames)
        {
            var g = frame.Frame ?? new FrameGeometry(96, 96, 480, 240);
            sb.Append("  <div class=\"slide-frame");
            AppendExtraClasses(sb, frame.Classes);
            sb.Append("\" data-alta-id=\"").Append(Enc(frame.NodeId)).Append("\"");
            AppendMotionAttributes(sb, frame.Motion);
            sb.Append(" style=\"left:").Append(g.X.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;top:").Append(g.Y.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;width:").Append(g.Width.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;height:").Append(g.Height.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;z-index:").Append(g.Layer.ToString(CultureInfo.InvariantCulture));
            if (Math.Abs(g.Rotation) > 0.01)
                sb.Append(";transform:rotate(").Append(g.Rotation.ToString("0.##", CultureInfo.InvariantCulture)).Append("deg)");
            if (SlidesMarkdownParser.TryNormalizeCssTimeMs(frame.Motion?.Delay, out var frameDelay))
                sb.Append(";--enter-delay:").Append(frameDelay);
            if (SlidesMarkdownParser.TryNormalizeCssTimeMs(frame.Motion?.Duration, out var frameDur))
                sb.Append(";--enter-duration:").Append(frameDur);
            sb.Append(";\">\n");
            if (frame.Children is { Count: > 0 } children)
            {
                foreach (var child in children)
                    RenderNodeHtml(sb, child, assetPrefix, scope);
            }
            sb.Append("  </div>\n");
        }

        sb.Append("</section>");
        return sb.ToString();
    }

    /// <summary>What rendering a slide needs beside its nodes: where its assets are, and where problems go (null on the second rendering of a slide).</summary>
    private sealed record RenderScope(string Folder, string SlideId, string SourceFile, List<ArtifactProblem>? Diagnostics);

    private static void RenderNodeHtml(StringBuilder sb, SlideNodeAst node, string assetPrefix, RenderScope scope)
    {
        if (node.Kind == SlideNodeKind.Shader)
        {
            SlidesShaderRuntime.RenderShaderHtml(sb, node, assetPrefix);
            return;
        }

        if (node.Kind == SlideNodeKind.Chart)
        {
            sb.Append(SlidesChartRenderer.RenderSvgHtml(node, scope.Diagnostics));
            return;
        }

        if (node.Kind is SlideNodeKind.Block or SlideNodeKind.Steps)
        {
            sb.Append("<div");
            if (node.Classes is { Count: > 0 })
            {
                sb.Append(" class=\"");
                for (var i = 0; i < node.Classes.Count; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append(Enc(node.Classes[i]));
                }
                sb.Append('"');
            }
            sb.Append(" data-alta-id=\"").Append(Enc(node.NodeId)).Append("\"");
            AppendMotionAttributes(sb, node.Motion);
            if (node.Kind == SlideNodeKind.Steps) sb.Append(" data-steps=\"true\"");
            if (node.Kind == SlideNodeKind.Chart) sb.Append(" data-chart=\"true\"");
            var hasDelay = SlidesMarkdownParser.TryNormalizeCssTimeMs(node.Motion?.Delay, out var nodeDelay);
            var hasDur = SlidesMarkdownParser.TryNormalizeCssTimeMs(node.Motion?.Duration, out var nodeDur);
            if (hasDelay || hasDur)
            {
                sb.Append(" style=\"");
                if (hasDelay) sb.Append("--enter-delay:").Append(nodeDelay).Append(';');
                if (hasDur) sb.Append("--enter-duration:").Append(nodeDur).Append(';');
                sb.Append('"');
            }
            sb.Append('>');
            if (node.Children is { Count: > 0 } children)
            {
                if (node.Kind == SlideNodeKind.Steps)
                {
                    var innerSb = new StringBuilder();
                    foreach (var child in children)
                        RenderNodeHtml(innerSb, child, assetPrefix, scope);
                    // Assign deterministic compile-time data-step="1..N" onto each <li> so browser measurement & PPTX timing match player runtime!
                    var stepIdx = 0;
                    var annotated = System.Text.RegularExpressions.Regex.Replace(
                        innerSb.ToString(),
                        @"<li(?![^>]*data-step=)",
                        _ => $"<li data-step=\"{++stepIdx}\"",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    sb.Append(annotated);
                }
                else
                {
                    foreach (var child in children)
                        RenderNodeHtml(sb, child, assetPrefix, scope);
                }
            }
            sb.Append("</div>\n");
            return;
        }

        if (node.Kind == SlideNodeKind.SvgIsland)
        {
            var sanitized = SlideHtmlSanitizer.SanitizeFragment(node.MarkdownText, allowExternalLinks: false);
            sb.Append("<div class=\"slide-svg-island");
            AppendExtraClasses(sb, node.Classes);
            sb.Append("\" data-alta-id=\"").Append(Enc(node.NodeId))
              .Append("\" data-layout-capture=\"island\"");
            AppendMotionAttributes(sb, node.Motion);
            sb.Append('>').Append(sanitized).Append("</div>\n");
            return;
        }

        var mdInput = node.Kind == SlideNodeKind.Heading ? $"# {node.MarkdownText}" : node.MarkdownText;
        var protectedMd = SlidesRichContent.ProtectMathInMarkdown(mdInput, out var mathPlaceholders);
        var rendered = Markdig.Markdown.ToHtml(protectedMd, InlineRenderPipeline);
        // Sanitize FIRST while author asset URLs are clean artifact-root-relative (`assets/...`),
        // then restore math/mermaid blocks and rebase relative URLs to `assetPrefix` (`../../assets/...`).
        var clean = ReplaceMissingAssets(SlideHtmlSanitizer.SanitizeFragment(rendered, allowExternalLinks: true), scope);
        clean = SlidesRichContent.RestoreMathAndTransformRichBlocks(clean, mathPlaceholders);
        if (!string.IsNullOrEmpty(assetPrefix))
        {
            clean = RewriteRelativeAssetSrc(clean, assetPrefix);
        }

        sb.Append("<div class=\"slide-node");
        AppendExtraClasses(sb, node.Classes);
        sb.Append("\" data-alta-id=\"").Append(Enc(node.NodeId)).Append("\"");
        AppendMotionAttributes(sb, node.Motion);
        sb.Append('>').Append(clean).Append("</div>\n");
    }

    /// <summary>
    /// Replaces a picture or a video whose local file is not in the artifact by a labelled placeholder, and reports it:
    /// the slide says what is missing instead of showing the broken-image mark of the browser.
    /// </summary>
    private static string ReplaceMissingAssets(string html, RenderScope scope)
    {
        if (!html.Contains("src=\"", StringComparison.Ordinal)) return html;
        return System.Text.RegularExpressions.Regex.Replace(
            html,
            @"<(?<tag>img|video)\b[^>]*?\bsrc=""(?<src>[^""]+)""[^>]*>(?:\s*</video>)?",
            match =>
            {
                var src = WebUtility.HtmlDecode(match.Groups["src"].Value);
                if (src.Contains(':', StringComparison.Ordinal) || src.StartsWith('/') || src.StartsWith('#')) return match.Value;
                var relPath = Uri.UnescapeDataString(src.Split('?', '#')[0]);
                if (SlidesMarkdownParser.IsLinkFreeRelativePath(scope.Folder, relPath, out var fullPath) && File.Exists(fullPath))
                    return match.Value;

                var kind = string.Equals(match.Groups["tag"].Value, "img", StringComparison.OrdinalIgnoreCase) ? "image" : "video";
                scope.Diagnostics?.Add(new ArtifactProblem(
                    "slides.missingAsset",
                    $"Slide `{scope.SlideId}` shows the {kind} `{relPath}`, which is not in the artifact folder.",
                    scope.SourceFile,
                    ArtifactProblemSeverity.Warning,
                    "Add the file under `assets/`, or correct its path."));
                return $"<span class=\"slide-missing-asset\" role=\"img\" aria-label=\"Missing {kind}\"><strong>Missing {kind}</strong><code>{Enc(relPath)}</code></span>";
            },
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static void AppendExtraClasses(StringBuilder sb, IReadOnlyList<string>? classes)
    {
        if (classes is null || classes.Count == 0) return;
        foreach (var c in classes)
        {
            sb.Append(' ').Append(Enc(c));
        }
    }

    private static void AppendMotionAttributes(StringBuilder sb, MotionMetadata? motion)
    {
        if (motion is null) return;
        if (motion.Step is { } st) sb.Append(" data-step=\"").Append(st.ToString(CultureInfo.InvariantCulture)).Append('"');
        if (!string.IsNullOrWhiteSpace(motion.Enter)) sb.Append(" data-enter=\"").Append(Enc(motion.Enter)).Append('"');
        if (!string.IsNullOrWhiteSpace(motion.Match)) sb.Append(" data-match=\"").Append(Enc(motion.Match)).Append('"');
        if (motion.StillMs is { } still) sb.Append(" data-still-ms=\"").Append(still.ToString("0.##", CultureInfo.InvariantCulture)).Append('"');
    }

    private static string RewriteRelativeAssetSrc(string html, string assetPrefix)
        => html.Replace("src=\"assets/", $"src=\"{assetPrefix}assets/", StringComparison.Ordinal)
               .Replace("poster=\"assets/", $"poster=\"{assetPrefix}assets/", StringComparison.Ordinal);

    private static string WrapSlideHtmlDocument(
        CompiledSlideModel model,
        DeckFrontmatter fm,
        SlideThemeDefinition theme,
        string bodyHtml,
        string? deckCss,
        string? dsTokensCss,
        string? dsSlidesCss,
        string? localFontsCss,
        string assetPrefix)
    {
        var richFeatures = SlidesRichContent.DetectFeatures(bodyHtml);
        var baseCss = SlideThemes.BuildBaseCss(theme, fm.Canvas.Width, fm.Canvas.Height, fm.Fonts);
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"").Append(Enc(fm.Lang ?? "en"))
          .Append("\" data-ds-mode=\"").Append(Enc(model.Mode)).Append("\">\n<head>\n")
          .Append("  <meta charset=\"utf-8\" />\n")
          .Append("  <meta name=\"viewport\" content=\"width=").Append(fm.Canvas.Width.ToString(CultureInfo.InvariantCulture)).Append(", initial-scale=1\" />\n")
          .Append("  <title>").Append(Enc(model.Title)).Append("</title>\n");
        SlidesRichContent.AppendHeadAssets(sb, richFeatures, assetPrefix + ArtifactContent.HostLibraryPrefix);
        sb.Append("  <style>\n").Append(baseCss).Append("\n");
        if (!string.IsNullOrWhiteSpace(localFontsCss))
            sb.Append(SlideHtmlSanitizer.SanitizeStyleTagContent(localFontsCss)).Append('\n');
        if (!string.IsNullOrWhiteSpace(dsTokensCss))
            sb.Append("@layer ds-tokens {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsTokensCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(dsSlidesCss))
            sb.Append("@layer ds-slides {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsSlidesCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(deckCss))
            sb.Append("@layer deck-theme {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssDeckAssetUrls(deckCss, assetPrefix))).Append("\n}\n");
        sb.Append($$"""
            html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; display: flex; align-items: center; justify-content: center; background: #090d16; }
            .slide-stage-vp { width: {{fm.Canvas.Width}}px; height: {{fm.Canvas.Height}}px; flex: 0 0 auto; transform-origin: center center; position: relative; }
            @media print {
              html, body { display: block; width: auto; height: auto; background: none; overflow: visible; }
              .slide-stage-vp { transform: none !important; }
            }
          </style>
        </head>
        <body>
        <div class="slide-stage-vp" id="slide-stage-vp" data-w="{{fm.Canvas.Width}}" data-h="{{fm.Canvas.Height}}">
        """).Append(bodyHtml).Append("\n</div>\n").Append("""
        <script>
        (() => {
          const vp = document.getElementById('slide-stage-vp');
          if (!vp) return;
          const W = Number(vp.dataset.w) || 1920, H = Number(vp.dataset.h) || 1080;
          const fit = () => {
            const vw = window.innerWidth, vh = window.innerHeight;
            if (Math.abs(vw - W) < 2 && Math.abs(vh - H) < 2) { vp.style.transform = 'none'; return; }
            const pad = vw < 800 ? 12 : 24;
            const s = Math.min(Math.max(40, vw - pad) / W, Math.max(40, vh - pad) / H);
            vp.style.transform = 'scale(' + Math.max(0.05, s) + ')';
          };
          window.addEventListener('resize', fit);
          fit();
        })();
        </script>
        """);
        if (richFeatures.Any)
        {
            sb.Append(SlidesRichContent.BuildInlineRuntimeScript(richFeatures)).Append('\n');
        }
        if (bodyHtml.Contains("slide-shader-bg", StringComparison.Ordinal))
        {
            sb.Append(SlidesShaderRuntime.BuildInlineRuntimeScript()).Append('\n');
        }
        sb.Append("</body>\n</html>\n");
        return sb.ToString().ReplaceLineEndings("\n");
    }

    private static string BuildOfflineIndexHtml(
        SlidesScene scene,
        SlideThemeDefinition theme,
        List<(CompiledSlideModel Model, string BodyInnerHtml)> visibleSlides,
        string? deckCss,
        string? dsTokensCss,
        string? dsSlidesCss,
        string? localFontsCss,
        SlidesPlayerNavigation navigation,
        string assetPrefix,
        bool desktopShow)
    {
        var richFeatures = default(SlidesRichFeatures);
        foreach (var slide in visibleSlides)
            richFeatures = richFeatures.Merge(SlidesRichContent.DetectFeatures(slide.BodyInnerHtml));
        var baseCss = SlideThemes.BuildBaseCss(theme, scene.CanvasWidth, scene.CanvasHeight, scene.Fonts);
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"").Append(Enc(scene.Lang))
          .Append("\" data-ds-mode=\"").Append(Enc(scene.Defaults.Mode)).Append("\">\n<head>\n")
          .Append("  <meta charset=\"utf-8\" />\n")
          .Append("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n")
          .Append("  <title>").Append(Enc(scene.Title)).Append("</title>\n");
        SlidesRichContent.AppendHeadAssets(sb, richFeatures, assetPrefix + ArtifactContent.HostLibraryPrefix);
        sb.Append("  <style>\n").Append(baseCss).Append("\n");
        if (!string.IsNullOrWhiteSpace(localFontsCss))
            sb.Append(SlideHtmlSanitizer.SanitizeStyleTagContent(localFontsCss)).Append('\n');
        if (!string.IsNullOrWhiteSpace(dsTokensCss))
            sb.Append("@layer ds-tokens {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsTokensCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(dsSlidesCss))
            sb.Append("@layer ds-slides {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsSlidesCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(deckCss))
            sb.Append("@layer deck-theme {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(string.IsNullOrEmpty(assetPrefix) ? deckCss : RewriteCssDeckAssetUrls(deckCss, assetPrefix))).Append("\n}\n");

        sb.Append($$"""
            html, body { width: 100vw; height: 100vh; background: #000; display: flex; align-items: center; justify-content: center; overflow: hidden; }
            .deck-viewport { position: relative; width: {{scene.CanvasWidth}}px; height: {{scene.CanvasHeight}}px; flex: 0 0 auto; transform-origin: center center; }
            .deck-slide { position: absolute; inset: 0; display: none; }
            .deck-slide[data-active="true"] { display: block; }
            .deck-blackout { position: fixed; inset: 0; background: #000; z-index: 9999; display: none; }
            .deck-blackout[data-on="true"] { display: block; }
            /* The position, while the pointer moves: a click on it opens the board of all slides. */
            .deck-hud { position: fixed; bottom: 16px; right: 20px; z-index: 100; display: inline-flex; align-items: center; gap: 7px; margin: 0; border: 0; background: rgba(15,23,42,0.78); color: #f8fafc; padding: 6px 12px; border-radius: 999px; font: 13px/1.2 system-ui, sans-serif; font-variant-numeric: tabular-nums; opacity: 0; transition: opacity 240ms ease, background-color 120ms ease; user-select: none; -webkit-user-select: none; pointer-events: none; cursor: pointer; }
            .deck-hud[data-show="true"] { opacity: 0.85; pointer-events: auto; }
            .deck-hud[data-show="true"]:hover { opacity: 1; background: rgba(30,41,59,0.94); }
            .deck-hud svg { flex: none; width: 12px; height: 12px; fill: currentColor; }
            html[data-pointer-idle="true"], html[data-pointer-idle="true"] * { cursor: none !important; }
        {{SlidesOverviewRuntime.Css}}
            @media print {
              html, body { display: block; width: auto; height: auto; background: none; overflow: visible; }
              .deck-viewport { width: auto; height: auto; transform: none !important; }
              .deck-slide { position: static; display: block !important; page-break-after: always; break-after: page; }
              .deck-slide:last-child { page-break-after: auto; break-after: auto; }
              .deck-hud, .deck-blackout, .deck-board { display: none !important; }
            }
          </style>
        </head>
        <body>
          <main class="deck-viewport" id="deck-viewport"{{(desktopShow ? " data-desktop-show" : "")}} data-w="{{scene.CanvasWidth}}" data-h="{{scene.CanvasHeight}}">
        """);

        for (var i = 0; i < visibleSlides.Count; i++)
        {
            var (m, body) = visibleSlides[i];
            sb.Append("    <div class=\"deck-slide\" data-idx=\"").Append(i.ToString(CultureInfo.InvariantCulture))
              .Append("\" data-slide-id=\"").Append(Enc(m.Id))
              .Append("\" data-title=\"").Append(Enc(m.Title))
              .Append("\" data-active=\"").Append(i == 0 && !desktopShow ? "true" : "false").Append("\">\n")
              .Append(body).Append("\n    </div>\n");
        }

        sb.Append("""
          </main>
          <div class="deck-blackout" id="deck-blackout" data-on="false"></div>
          <button type="button" class="deck-hud" id="deck-hud" tabindex="-1" aria-label="All slides" title="All slides (G)">
        """).Append(SlidesOverviewRuntime.GridIcon).Append("""
        <span></span></button>
          <script>
          (() => {
            const vp = document.getElementById('deck-viewport');
            const slides = Array.from(document.querySelectorAll('#deck-viewport > .deck-slide'));
            const embedded = window.parent !== window;
            const desktopShow = vp.hasAttribute('data-desktop-show');
            const hud = document.getElementById('deck-hud');
            const hudText = hud.querySelector('span');
            const blackout = document.getElementById('deck-blackout');
            const w = Number(vp.dataset.w) || 1920, h = Number(vp.dataset.h) || 1080;
            let idx = 0, step = 0;

            // Auto-assign sequential data-step on list items inside ::: steps containers.
            for (const slideEl of slides) {
              let autoStep = 1;
              for (const stepsBox of slideEl.querySelectorAll('[data-steps="true"]')) {
                for (const li of stepsBox.querySelectorAll('li')) {
                  if (!li.hasAttribute('data-step')) li.setAttribute('data-step', String(autoStep++));
                }
              }
            }

            const maxStepOf = (slideEl) => {
              let max = 0;
              for (const el of slideEl.querySelectorAll('[data-step]')) {
                const v = Number(el.getAttribute('data-step'));
                if (Number.isFinite(v) && v > max) max = v;
              }
              return max;
            };

            const applySteps = (slideEl, currentStep) => {
              for (const el of slideEl.querySelectorAll('[data-step]')) {
                const s = Number(el.getAttribute('data-step')) || 0;
                if (s > currentStep) {
                  el.setAttribute('data-step-state', 'hidden');
                  el.setAttribute('aria-hidden', 'true');
                } else if (s === currentStep) {
                  el.setAttribute('data-step-state', 'current');
                  el.removeAttribute('aria-hidden');
                } else {
                  el.setAttribute('data-step-state', 'past');
                  el.removeAttribute('aria-hidden');
                }
              }
            };

            const collectUniqueMatchRects = (slideEl) => {
              const counts = new Map();
              const rects = new Map();
              for (const el of slideEl.querySelectorAll('[data-match]')) {
                const k = el.getAttribute('data-match');
                if (!k) continue;
                counts.set(k, (counts.get(k) || 0) + 1);
                const r = el.getBoundingClientRect();
                if (r.width > 0 && r.height > 0) rects.set(k, r);
              }
              for (const [k, c] of counts) {
                if (c !== 1) rects.delete(k);
              }
              return rects;
            };

            const runTransition = (prevSlide, nextSlide, prevRects, direction) => {
              if (!prevSlide || !nextSlide || prevSlide === nextSlide) return;
              if (document.documentElement.dataset.motionPaused === 'true') return;
              if (window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
              const trans = (nextSlide.querySelector('.slide-root')?.getAttribute('data-transition') || 'none').toLowerCase();
              if (trans === 'none') return;
              const scale = Math.min(window.innerWidth / w, window.innerHeight / h) || 1;

              if (trans === 'magic' && prevRects && prevRects.size > 0) {
                const nextCounts = new Map();
                const nextEls = Array.from(nextSlide.querySelectorAll('[data-match]'));
                for (const el of nextEls) {
                  const k = el.getAttribute('data-match');
                  if (k) nextCounts.set(k, (nextCounts.get(k) || 0) + 1);
                }
                let animatedPairs = 0;
                for (const el of nextEls) {
                  const k = el.getAttribute('data-match');
                  if (!k || nextCounts.get(k) !== 1) continue;
                  const from = prevRects.get(k);
                  if (!from) continue;
                  const to = el.getBoundingClientRect();
                  if (to.width <= 0 || to.height <= 0) continue;
                  const dx = (from.left - to.left) / scale;
                  const dy = (from.top - to.top) / scale;
                  const sx = from.width / to.width;
                  const sy = from.height / to.height;
                  el.animate([
                    { transform: `translate(${dx}px, ${dy}px) scale(${sx}, ${sy})`, transformOrigin: 'top left' },
                    { transform: 'none', transformOrigin: 'top left' }
                  ], { duration: 480, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
                  animatedPairs++;
                }
                if (animatedPairs > 0) return;
                // Degrade cleanly to fade when no valid unique matched pair exists.
              }

              if (trans === 'push') {
                const offset = direction < 0 ? '-100%' : '100%';
                nextSlide.animate([
                  { transform: `translateX(${offset})`, opacity: 0.9 },
                  { transform: 'translateX(0)', opacity: 1 }
                ], { duration: 360, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
                return;
              }

              // fade (and magic fallback)
              nextSlide.animate([
                { opacity: 0 },
                { opacity: 1 }
              ], { duration: 300, easing: 'ease-out' });
            };

            const getState = () => {
              const active = slides[idx];
              const maxS = active ? maxStepOf(active) : 0;
              return {
                type: 'codealta.slides.present.state',
                slideId: active ? (active.dataset.slideId || '') : '',
                index: idx,
                step,
                maxStep: maxS,
                slideCount: slides.length,
                blackout: blackout.getAttribute('data-on') === 'true',
                paused: document.documentElement.dataset.motionPaused === 'true',
              };
            };

            const publishState = () => {
              const state = getState();
              try {
                if (window.parent && window.parent !== window) {
                  window.parent.postMessage(state, '*');
                }
              } catch {}
              return state;
            };

            const fit = () => {
              const s = Math.min(window.innerWidth / w, window.innerHeight / h);
              vp.style.transform = `scale(${s})`;
            };
            const show = (nextIdx, nextStep = 0) => {
              if (!slides.length) { hudText.textContent = '0 / 0'; return publishState(); }
              const prevIdx = idx;
              const prevSlide = slides[prevIdx];
              // Measure outgoing geometry BEFORE changing visibility so Magic Move FLIP has real non-zero bounds!
              const prevRects = prevSlide && prevIdx !== nextIdx ? collectUniqueMatchRects(prevSlide) : null;
              idx = Math.max(0, Math.min(slides.length - 1, nextIdx));
              const active = slides[idx];
              const maxS = maxStepOf(active);
              step = Math.max(0, Math.min(maxS, nextStep));
              slides.forEach((el, i) => el.setAttribute('data-active', i === idx ? 'true' : 'false'));
              applySteps(active, step);
              if (prevSlide && prevSlide !== active) {
                runTransition(prevSlide, active, prevRects, idx >= prevIdx ? 1 : -1);
              }
              document.dispatchEvent(new CustomEvent('codealta:slide-changed', { detail: { index: idx, slideId: active.dataset.slideId } }));
              hudText.textContent = maxS > 0 ? `${idx + 1} / ${slides.length} · step ${step}/${maxS}` : `${idx + 1} / ${slides.length}`;
              return publishState();
            };
            const advance = () => {
              if (!slides.length) return getState();
              const maxS = maxStepOf(slides[idx]);
              if (step < maxS) return show(idx, step + 1);
              if (idx < slides.length - 1) return show(idx + 1, 0);
              return publishState();
            };
            const retreat = () => {
              if (!slides.length) return getState();
              if (step > 0) return show(idx, step - 1);
              if (idx > 0) return show(idx - 1, maxStepOf(slides[idx - 1]));
              return publishState();
            };
            const togglePauseMotion = (explicit) => {
              const next = typeof explicit === 'boolean' ? explicit : document.documentElement.dataset.motionPaused !== 'true';
              document.documentElement.dataset.motionPaused = next ? 'true' : 'false';
              return publishState();
            };
            const setBlackout = (explicit) => {
              const next = typeof explicit === 'boolean' ? explicit : blackout.getAttribute('data-on') !== 'true';
              if (next) overview.close();
              blackout.setAttribute('data-on', next ? 'true' : 'false');
              return publishState();
            };
            window.addEventListener('resize', fit);
        """).Append('\n').Append(SlidesOverviewRuntime.Script).Append("""
            // The position and the pointer show while the pointer moves; two seconds later the slide is alone again.
            let idleTimer = 0;
            let toldAt = 0;
            if (embedded || desktopShow) hud.style.display = 'none';
            const wake = () => {
              // The window that shows the player has its own controls: it is told that the pointer moves, at most twice a second.
              if (embedded && Date.now() - toldAt > 400) {
                toldAt = Date.now();
                try { window.parent.postMessage({ type: 'codealta.slides.present.activity' }, '*'); } catch {}
              }
              hud.setAttribute('data-show', 'true');
              document.documentElement.dataset.pointerIdle = 'false';
              clearTimeout(idleTimer);
              idleTimer = setTimeout(() => {
                // The board of all slides keeps the pointer.
                if (overview.isOpen()) return;
                hud.setAttribute('data-show', 'false');
                document.documentElement.dataset.pointerIdle = 'true';
              }, 2000);
            };
            // A click opens the board when the position already showed: the tap that brings the position up does no more.
            let hudShown = false;
            window.addEventListener('pointerdown', () => { hudShown = hud.getAttribute('data-show') === 'true'; }, { capture: true, passive: true });
            hud.addEventListener('click', (e) => {
              e.stopPropagation();
              if (hudShown) overview.open();
            });
            window.addEventListener('pointermove', wake, { passive: true });
            window.addEventListener('pointerdown', wake, { passive: true });
            const handleCommand = (msg) => {
              if (!msg) return getState();
              if (msg.cmd === 'host') {
                hostOverview = embedded && (desktopShow || msg.overview === true);
                if (hostOverview) overview.close();
                return getState();
              }
              if (msg.cmd === 'overview') {
                if (hostOverview || msg.open === false) overview.close();
                else if (msg.open === true) overview.open();
                else overview.toggle();
                return publishState();
              }
              // What moves the show from outside (the console of the speaker) closes the board: the audience sees the slide.
              if (msg.cmd === 'next' || msg.cmd === 'prev' || msg.cmd === 'jump') overview.close();
              if (msg.cmd === 'next') return advance();
              if (msg.cmd === 'prev') return retreat();
              if (msg.cmd === 'blackout') return setBlackout(typeof msg.on === 'boolean' ? msg.on : undefined);
              if (msg.cmd === 'pauseMotion') return togglePauseMotion(typeof msg.paused === 'boolean' ? msg.paused : undefined);
              if (msg.cmd === 'jump') {
                const targetIdx = typeof msg.slideId === 'string'
                  ? slides.findIndex(s => s.dataset.slideId === msg.slideId)
                  : Number(msg.index);
                if (Number.isInteger(targetIdx) && targetIdx >= 0 && targetIdx < slides.length) return show(targetIdx, Number(msg.step) || 0);
              }
              return publishState();
            };
            window.__codealtaPresentCommand = handleCommand;
            window.__codealtaPresentState = getState;
            window.addEventListener('message', (e) => {
              if (!embedded || e.source !== window.parent) return;
              const msg = e.data;
              if (!msg || msg.type !== 'codealta.slides.present.command') return;
              handleCommand(msg);
            });
            window.addEventListener('keydown', (e) => {
              if (e.defaultPrevented || e.isComposing || e.keyCode === 229 || e.ctrlKey || e.metaKey || e.altKey) return;
              if (e.shiftKey && e.key !== 'Tab' && e.key.length > 1) return;
              if (e.repeat && (e.key === 'Escape' || e.key === 'Enter')) { e.preventDefault(); return; }
              if (overview.isOpen()) { overview.key(e); return; }
              if (e.repeat && ['b', 'B', 'p', 'P', '.'].includes(e.key)) return;
              if (e.target instanceof Element && vp.contains(e.target) &&
                  e.target.closest('a,button,input,select,textarea,summary,video,audio,[contenteditable],[role="button"],[role="textbox"]')) return;
              if (e.key === 'Escape') {
                e.preventDefault();
                try { if (window.parent && window.parent !== window) window.parent.postMessage({ type: 'codealta.slides.present.exit' }, '*'); } catch {}
              } else if (e.key === 'ArrowRight' || e.key === 'ArrowDown' || e.key === ' ' || e.key === 'PageDown' || e.key === 'Enter') { e.preventDefault(); advance(); }
              else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp' || e.key === 'PageUp' || e.key === 'Backspace') { e.preventDefault(); retreat(); }
              else if (e.key === 'Home') { e.preventDefault(); show(0, 0); }
              else if (e.key === 'End') { e.preventDefault(); show(slides.length - 1, 0); }
              else if (e.key === 'b' || e.key === 'B' || e.key === '.') { setBlackout(); }
              else if (e.key === 'p' || e.key === 'P') { togglePauseMotion(); }
              else if ((e.key === 'g' || e.key === 'G') && !e.repeat && !getState().blackout) {
                e.preventDefault();
                if (!hostOverview) overview.open();
                else try { window.parent.postMessage({ type: 'codealta.slides.present.overview' }, '*'); } catch {}
              }
            });
            fit();
            // The separate audience window starts at the acknowledged position, without playing a transition from slide one.
            if (desktopShow && !embedded) {
              const initial = new URLSearchParams(location.hash.slice(1));
              const position = Number(initial.get('index')), build = Number(initial.get('step'));
              if (Number.isInteger(position) && position >= 0 && position < slides.length) idx = position;
              if (Number.isInteger(build)) step = build;
              blackout.dataset.on = String(initial.get('blackout') === 'true');
              document.documentElement.dataset.motionPaused = String(initial.get('paused') === 'true');
            }
            show(idx, step);
          })();
          </script>
        """);

        if (richFeatures.Any)
        {
            sb.Append('\n').Append(SlidesRichContent.BuildInlineRuntimeScript(richFeatures)).Append('\n');
        }
        if (visibleSlides.Any(static s => s.BodyInnerHtml.Contains("slide-shader-bg", StringComparison.Ordinal)))
        {
            sb.Append('\n').Append(SlidesShaderRuntime.BuildInlineRuntimeScript()).Append('\n');
        }
        SlidesNavigationRuntime.Append(sb, navigation);

        sb.Append("""
        </body>
        </html>
        """);

        return sb.ToString().ReplaceLineEndings("\n");
    }

    private static byte[] BuildBoardManifestBytes(string fullFolder, SlidesScene scene, List<ArtifactProblem> diagnostics)
    {
        var pages = new List<SlideBoardPage> { new("deck", scene.Title) };
        var sections = new List<SlideBoardSection>();
        var artboards = new List<SlideBoardArtboard>(scene.Slides.Count);
        var savedPositions = ReadStoryboardPositions(fullFolder, diagnostics);

        const int cols = 4;
        const int gapX = 120;
        const int gapY = 180;
        var seenSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < scene.Slides.Count; i++)
        {
            var slide = scene.Slides[i];
            var col = i % cols;
            var row = i / cols;
            var x = savedPositions.TryGetValue(slide.Id, out var pos) ? pos.X : col * (scene.CanvasWidth + gapX);
            var y = savedPositions.TryGetValue(slide.Id, out pos) ? pos.Y : row * (scene.CanvasHeight + gapY);

            if (!string.IsNullOrWhiteSpace(slide.Section) && seenSections.Add(slide.Section))
            {
                // The label is drawn above its y: 64 px over the slide clears the slide's own title bar, also on the first row.
                sections.Add(new SlideBoardSection($"sec-{sections.Count + 1}", "deck", slide.Section, x, y - 64));
            }

            artboards.Add(new SlideBoardArtboard(
                Id: slide.Id,
                Page: "deck",
                Title: slide.Title,
                File: slide.HtmlFile,
                X: x,
                Y: y,
                Width: scene.CanvasWidth,
                Height: scene.CanvasHeight,
                Sizing: "fixed",
                Radius: 12,
                Mode: slide.Mode,
                SlideIndex: i,
                Section: slide.Section,
                Skipped: slide.Skipped,
                HasNotes: slide.HasNotes,
                StepCount: slide.StepCount,
                SourceFile: slide.SourceFile,
                Layout: slide.Layout,
                ThumbnailKey: slide.ThumbnailKey));
        }

        var cover = scene.Slides.FirstOrDefault(static s => !s.Skipped)?.Id ?? scene.Slides.FirstOrDefault()?.Id ?? "slide-1";
        var manifest = new SlideBoardManifest(
            SchemaVersion: 2,
            Kind: "slides",
            RailMode: "filmstrip",
            DefaultView: "focused",
            CoverArtboard: cover,
            Pages: pages,
            Sections: sections,
            Artboards: artboards);

        return JsonSerializer.SerializeToUtf8Bytes(manifest, SlidesCompileJsonContext.Default.SlideBoardManifest);
    }

    private static string ExtractSlideTitle(SlideSegmentAst seg, int index)
    {
        var heading = FindFirstHeading(seg.Nodes);
        if (heading is not null && PlainTitleText(heading.MarkdownText) is { Length: > 0 } fromHeading)
            return fromHeading;

        // A slide without a heading (a quote, a full-bleed picture with a caption) is named by its first words.
        if (FindFirstText(seg.Nodes) is { } text && PlainTitleText(text.MarkdownText) is { Length: > 0 } fromText)
            return fromText;

        return $"Slide {index + 1}";
    }

    private static SlideNodeAst? FindFirstText(IReadOnlyList<SlideNodeAst> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { Count: > 0 } children)
            {
                if (FindFirstText(children) is { } found) return found;
                continue;
            }

            if (node.Kind is SlideNodeKind.Paragraph or SlideNodeKind.BlockQuote or SlideNodeKind.List && !string.IsNullOrWhiteSpace(node.MarkdownText))
                return node;
        }

        return null;
    }

    /// <summary>Reduces the Markdown of a block to the plain words of its first line, at most 80 characters.</summary>
    internal static string PlainTitleText(string markdown)
    {
        var line = markdown.AsSpan().Trim();
        var eol = line.IndexOfAny('\r', '\n');
        if (eol >= 0) line = line[..eol];
        var text = line.ToString();
        text = System.Text.RegularExpressions.Regex.Replace(text, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\{[#.][^}]*\}\s*$", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^\s*(?:>+|#{1,6}|[-*+]|\d+[.)])\s+", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<br\s*/?>", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<[^>]+>", "");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal).Replace("*", "", StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 80 ? text[..80].TrimEnd() : text;
    }

    private static SlideNodeAst? FindFirstHeading(IReadOnlyList<SlideNodeAst> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == SlideNodeKind.Heading) return node;
            if (node.Children is { Count: > 0 } children && FindFirstHeading(children) is { } found)
                return found;
        }

        return null;
    }

    private static int ComputeMaxStep(IReadOnlyList<SlideNodeAst> nodes)
    {
        var max = 0;
        foreach (var node in nodes)
        {
            if (node.Motion?.Step is { } st && st > max) max = st;
            if (node.Kind == SlideNodeKind.Steps)
            {
                var itemCount = CountListItemsInMarkdown(node.MarkdownText);
                if (itemCount > max) max = itemCount;
            }
            if (node.Children is { Count: > 0 } children)
            {
                var childMax = ComputeMaxStep(children);
                if (childMax > max) max = childMax;
            }
        }

        return max;
    }

    private static int CountListItemsInMarkdown(string md)
    {
        var count = 0;
        foreach (var raw in md.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                count++;
            }
            else if (trimmed.Length >= 3 && char.IsDigit(trimmed[0]))
            {
                var dot = trimmed.IndexOf(". ", StringComparison.Ordinal);
                if (dot is > 0 and <= 3 && trimmed[..dot].All(char.IsDigit)) count++;
            }
        }
        return count;
    }

    private static void ValidateDuplicateMatchKeys(SlideSegmentAst seg, List<ArtifactProblem> diagnostics)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(IReadOnlyList<SlideNodeAst> list)
        {
            foreach (var n in list)
            {
                if (!string.IsNullOrWhiteSpace(n.Motion?.Match) && !seen.Add(n.Motion.Match))
                {
                    diagnostics.Add(new ArtifactProblem(
                        "slides.duplicateMatchKey",
                        $"Slide `{seg.SlideId}` defines duplicate Magic Move match key `{n.Motion.Match}`; duplicate pairs degrade to fade.",
                        seg.SourceFile));
                }
                if (n.Children is { Count: > 0 } children) Walk(children);
            }
        }
        Walk(seg.Nodes);
    }

    private static void ValidateDeckCssFlashRisk(string deckCss, List<ArtifactProblem> diagnostics)
    {
        // WCAG 2.3.1 Three Flashes: flag infinite animations faster than 333ms (> 3 Hz).
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
            deckCss,
            @"animation(?:-duration)?\s*:[^;]*\binfinite\b[^;]*;",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var decl = m.Value;
            var durMatch = System.Text.RegularExpressions.Regex.Match(
                decl,
                @"\b(\d+(?:\.\d+)?)(ms|s)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!durMatch.Success) continue;
            if (!double.TryParse(durMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)) continue;
            var ms = string.Equals(durMatch.Groups[2].Value, "s", StringComparison.OrdinalIgnoreCase) ? val * 1000.0 : val;
            if (ms > 0 && ms < 333.0)
            {
                diagnostics.Add(new ArtifactProblem(
                    "slides.wcagFlashRisk",
                    $"Infinite CSS animation in `deck.css` has duration {ms:0.##}ms (< 333ms, exceeding WCAG 3 flashes/sec threshold).",
                    "deck.css"));
            }
        }
    }

    private static Dictionary<string, (int X, int Y)> ReadStoryboardPositions(string fullFolder, List<ArtifactProblem> diagnostics)
    {
        if (!SlidesMarkdownParser.IsLinkFreeRelativePath(fullFolder, SlidesStoryboardYaml.FileName, out var sbPath) || !File.Exists(sbPath))
            return new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
        try
        {
            var text = File.ReadAllText(sbPath, Encoding.UTF8);
            if (SlidesStoryboardYaml.TryRead(text, out var map, out var err))
                return map;
            if (!string.IsNullOrWhiteSpace(err))
                diagnostics.Add(new ArtifactProblem("slides.invalidStoryboard", err, SlidesStoryboardYaml.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
    }

    private static string? ReadOptionalThemeFile(string artifactFolder, string relPath)
    {
        if (!SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, relPath, out var path) || !File.Exists(path))
            return null;
        return File.ReadAllText(path, Encoding.UTF8);
    }

    /// <summary>Returns true when diagnostics contain a fatal source error that must block overwriting outputs or exporting.</summary>
    public static bool HasFatalCompileError(IReadOnlyList<ArtifactProblem> diagnostics)
        => diagnostics.Any(static d => d.Code is
            "slides.missingDeck"
            or "slides.unclosedFrontmatter"
            or "slides.invalidFrontmatter"
            or "slides.duplicateSlideId"
            or "slides.missingInclude"
            or "slides.invalidInclude"
            or "slides.duplicateInclude"
            or "slides.nestedInclude");

    internal static string RewriteCssDeckAssetUrls(string css, string assetPrefix)
        => string.IsNullOrEmpty(assetPrefix)
            ? css
            : System.Text.RegularExpressions.Regex.Replace(
                css,
                @"url\(\s*(['""]?)(assets/[^)'""]+)\1\s*\)",
                m => $"url(\"{assetPrefix}{m.Groups[2].Value}\")",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static string RewriteCssThemeUrls(string css, string themeDirPrefix)
        => System.Text.RegularExpressions.Regex.Replace(
            css,
            @"url\(\s*(['""]?)(?!data:|https?:|/|#)([^)'""]+)\1\s*\)",
            m => $"url(\"{themeDirPrefix}{m.Groups[2].Value.TrimStart('.', '/')}\")",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string Enc(string value) => WebUtility.HtmlEncode(value);
}

internal sealed record SlideBoardPage(string Id, string Name);
internal sealed record SlideBoardSection(string Id, string Page, string Title, int X, int Y);
internal sealed record SlideBoardArtboard(
    string Id,
    string Page,
    string Title,
    string File,
    int X,
    int Y,
    int Width,
    int Height,
    string Sizing,
    int Radius,
    string Mode,
    int SlideIndex,
    string? Section,
    bool Skipped,
    bool HasNotes,
    int StepCount,
    string SourceFile,
    string Layout,
    string ThumbnailKey);

internal sealed record SlideBoardManifest(
    int SchemaVersion,
    string Kind,
    string RailMode,
    string DefaultView,
    string CoverArtboard,
    IReadOnlyList<SlideBoardPage> Pages,
    IReadOnlyList<SlideBoardSection> Sections,
    IReadOnlyList<SlideBoardArtboard> Artboards);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(SlidesScene))]
[JsonSerializable(typeof(SlidesBuildReceipt))]
[JsonSerializable(typeof(SlideBoardManifest))]
internal sealed partial class SlidesCompileJsonContext : JsonSerializerContext;
