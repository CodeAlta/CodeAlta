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
    IReadOnlyList<ArtifactProblem> Diagnostics);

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
    string AudienceHtml = "");

/// <summary>
/// Deterministic pure-C# compiler for <c>type: "slides"</c>. Emits audience-safe per-slide HTML
/// (<c>generated/slides/&lt;id&gt;.html</c>), <c>generated/deck.json</c>, shared Stage <c>generated/board.json</c>,
/// standalone offline <c>index.html</c> (zero notes, zero skipped slides, zero host RPC), and <c>generated/build.json</c>.
/// Writes ONLY changed files so a no-op compile touches zero bytes.
/// </summary>
public static class SlidesCompiler
{
    /// <summary>Current compiler version recorded in <c>generated/build.json</c>.</summary>
    public const string CompilerVersion = "1.0.0";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly MarkdownPipeline InlineRenderPipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseGenericAttributes()
        .Build();

    /// <summary>Compiles a slides artifact folder deterministically.</summary>
    /// <param name="artifactFolder">Full path to the artifact folder.</param>
    /// <param name="writeOutputs">When true, writes changed generated outputs to disk (preserving last-good outputs on fatal syntax errors).</param>
    public static SlidesCompileResult Compile(string artifactFolder, bool writeOutputs = true)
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
        var themeHash = SlidesMarkdownParser.ComputeSha256Hex(Utf8.GetBytes($"{theme.Id}|{deckCss ?? ""}|{dsTokensCss ?? ""}|{dsSlidesCss ?? ""}"));

        var compiledSlides = new List<CompiledSlideModel>(ast.Segments.Count);
        var pendingFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var visibleSlideHtmlFragments = new List<(CompiledSlideModel Model, string BodyInnerHtml)>();
        var totalVisible = ast.Segments.Count(static s => !s.Header.Skip);
        var visibleNumber = 0;

        for (var i = 0; i < ast.Segments.Count; i++)
        {
            var seg = ast.Segments[i];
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

            var bodyHtml = RenderSlideBodyHtml(model, recipe, assignment, ast.Frontmatter.Chrome, chromeMode, seg.Header.Skip ? i + 1 : visibleNumber, totalVisible, assetPrefix: "../../");
            var slideDocHtml = WrapSlideHtmlDocument(model, ast.Frontmatter, theme, bodyHtml, deckCss, dsTokensCss, dsSlidesCss, assetPrefix: "../../");
            pendingFiles[htmlFile] = Utf8.GetBytes(slideDocHtml);

            if (!seg.Header.Skip)
            {
                var rootBodyHtml = RenderSlideBodyHtml(model, recipe, assignment, ast.Frontmatter.Chrome, chromeMode, visibleNumber, totalVisible, assetPrefix: "");
                visibleSlideHtmlFragments.Add((model, rootBodyHtml));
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
            Diagnostics: diagnostics);

        // Emit generated/deck.json (author metadata for inspector/studio; NOT served on audience route).
        pendingFiles["generated/deck.json"] = JsonSerializer.SerializeToUtf8Bytes(scene, SlidesCompileJsonContext.Default.SlidesScene);

        // Emit generated/board.json (shared Stage v2 manifest).
        pendingFiles["generated/board.json"] = BuildBoardManifestBytes(scene);

        // Emit standalone offline audience index.html (strips notes, skipped slides, review, host RPC).
        var indexHtml = BuildOfflineIndexHtml(scene, theme, visibleSlideHtmlFragments, deckCss, dsTokensCss, dsSlidesCss);
        pendingFiles["index.html"] = Utf8.GetBytes(indexHtml);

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

        return new SlidesCompileResult(ast, scene, written, receipt, diagnostics, indexHtml);
    }

    private static string RenderSlideBodyHtml(
        CompiledSlideModel model,
        SlideLayoutRecipe recipe,
        SlideSlotAssignment assignment,
        DeckChrome chrome,
        string chromeMode,
        int slideNumber,
        int totalVisible,
        string assetPrefix)
    {
        var sb = new StringBuilder();
        sb.Append("<section class=\"slide-root\" data-slide-id=\"").Append(Enc(model.Id))
          .Append("\" data-recipe=\"").Append(Enc(recipe.Id))
          .Append("\" data-tone=\"").Append(Enc(model.Tone))
          .Append("\" data-ds-mode=\"").Append(Enc(model.Mode))
          .Append("\">\n");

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
            sb.Append("  <div class=\"slot-").Append(Enc(slotName)).Append("\" data-slot=\"").Append(Enc(slotName)).Append("\">\n");
            foreach (var node in slotNodes)
            {
                RenderNodeHtml(sb, node, assetPrefix);
            }
            sb.Append("  </div>\n");
        }

        foreach (var frame in assignment.Frames)
        {
            var g = frame.Frame ?? new FrameGeometry(96, 96, 480, 240);
            sb.Append("  <div class=\"slide-frame\" data-alta-id=\"").Append(Enc(frame.NodeId)).Append("\"");
            if (frame.Motion?.Step is { } st) sb.Append(" data-step=\"").Append(st.ToString(CultureInfo.InvariantCulture)).Append('"');
            if (!string.IsNullOrWhiteSpace(frame.Motion?.Match)) sb.Append(" data-match=\"").Append(Enc(frame.Motion.Match)).Append('"');
            if (frame.Motion?.StillMs is { } still) sb.Append(" data-still-ms=\"").Append(still.ToString("0.##", CultureInfo.InvariantCulture)).Append('"');
            sb.Append(" style=\"left:").Append(g.X.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;top:").Append(g.Y.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;width:").Append(g.Width.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;height:").Append(g.Height.ToString("0.##", CultureInfo.InvariantCulture))
              .Append("px;z-index:").Append(g.Layer.ToString(CultureInfo.InvariantCulture));
            if (Math.Abs(g.Rotation) > 0.01)
                sb.Append(";transform:rotate(").Append(g.Rotation.ToString("0.##", CultureInfo.InvariantCulture)).Append("deg)");
            sb.Append(";\">\n");
            if (frame.Children is { Count: > 0 } children)
            {
                foreach (var child in children)
                    RenderNodeHtml(sb, child, assetPrefix);
            }
            sb.Append("  </div>\n");
        }

        sb.Append("</section>");
        return sb.ToString();
    }

    private static void RenderNodeHtml(StringBuilder sb, SlideNodeAst node, string assetPrefix)
    {
        if (node.Kind is SlideNodeKind.Block or SlideNodeKind.Steps or SlideNodeKind.Chart)
        {
            sb.Append("<div data-alta-id=\"").Append(Enc(node.NodeId)).Append("\"");
            if (node.Motion?.Step is { } s) sb.Append(" data-step=\"").Append(s.ToString(CultureInfo.InvariantCulture)).Append('"');
            if (!string.IsNullOrWhiteSpace(node.Motion?.Enter)) sb.Append(" data-enter=\"").Append(Enc(node.Motion.Enter)).Append('"');
            if (node.Kind == SlideNodeKind.Steps) sb.Append(" data-steps=\"true\"");
            if (node.Kind == SlideNodeKind.Chart) sb.Append(" data-chart=\"true\"");
            sb.Append('>');
            if (node.Children is { Count: > 0 } children)
            {
                foreach (var child in children)
                    RenderNodeHtml(sb, child, assetPrefix);
            }
            sb.Append("</div>\n");
            return;
        }

        if (node.Kind == SlideNodeKind.SvgIsland)
        {
            var sanitized = SlideHtmlSanitizer.SanitizeFragment(node.MarkdownText, allowExternalLinks: false);
            sb.Append("<div class=\"slide-svg-island\" data-alta-id=\"").Append(Enc(node.NodeId))
              .Append("\" data-layout-capture=\"island\">").Append(sanitized).Append("</div>\n");
            return;
        }

        var mdInput = node.Kind == SlideNodeKind.Heading ? $"# {node.MarkdownText}" : node.MarkdownText;
        var rendered = Markdig.Markdown.ToHtml(mdInput, InlineRenderPipeline);
        // Sanitize FIRST while author asset URLs are clean artifact-root-relative (`assets/...`),
        // then rebase relative URLs to `assetPrefix` (`../../assets/...`) for generated/slides/*.html.
        var clean = SlideHtmlSanitizer.SanitizeFragment(rendered, allowExternalLinks: true);
        if (!string.IsNullOrEmpty(assetPrefix))
        {
            clean = RewriteRelativeAssetSrc(clean, assetPrefix);
        }

        sb.Append("<div class=\"slide-node\" data-alta-id=\"").Append(Enc(node.NodeId)).Append("\">")
          .Append(clean)
          .Append("</div>\n");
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
        string assetPrefix)
    {
        var baseCss = SlideThemes.BuildBaseCss(theme, fm.Canvas.Width, fm.Canvas.Height);
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"").Append(Enc(fm.Lang ?? "en"))
          .Append("\" data-ds-mode=\"").Append(Enc(model.Mode)).Append("\">\n<head>\n")
          .Append("  <meta charset=\"utf-8\" />\n")
          .Append("  <meta name=\"viewport\" content=\"width=").Append(fm.Canvas.Width.ToString(CultureInfo.InvariantCulture)).Append(", initial-scale=1\" />\n")
          .Append("  <title>").Append(Enc(model.Title)).Append("</title>\n")
          .Append("  <style>\n").Append(baseCss).Append("\n");
        if (!string.IsNullOrWhiteSpace(dsTokensCss))
            sb.Append("@layer ds-tokens {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsTokensCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(dsSlidesCss))
            sb.Append("@layer ds-slides {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsSlidesCss, assetPrefix + "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(deckCss))
            sb.Append("@layer deck-theme {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssDeckAssetUrls(deckCss, assetPrefix))).Append("\n}\n");
        sb.Append("  </style>\n</head>\n<body>\n").Append(bodyHtml).Append("\n</body>\n</html>\n");
        return sb.ToString();
    }

    private static string BuildOfflineIndexHtml(
        SlidesScene scene,
        SlideThemeDefinition theme,
        List<(CompiledSlideModel Model, string BodyInnerHtml)> visibleSlides,
        string? deckCss,
        string? dsTokensCss,
        string? dsSlidesCss)
    {
        var baseCss = SlideThemes.BuildBaseCss(theme, scene.CanvasWidth, scene.CanvasHeight);
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"").Append(Enc(scene.Lang))
          .Append("\" data-ds-mode=\"").Append(Enc(scene.Defaults.Mode)).Append("\">\n<head>\n")
          .Append("  <meta charset=\"utf-8\" />\n")
          .Append("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n")
          .Append("  <title>").Append(Enc(scene.Title)).Append("</title>\n")
          .Append("  <style>\n").Append(baseCss).Append("\n");
        if (!string.IsNullOrWhiteSpace(dsTokensCss))
            sb.Append("@layer ds-tokens {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsTokensCss, "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(dsSlidesCss))
            sb.Append("@layer ds-slides {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(RewriteCssThemeUrls(dsSlidesCss, "inputs/theme/"))).Append("\n}\n");
        if (!string.IsNullOrWhiteSpace(deckCss))
            sb.Append("@layer deck-theme {\n").Append(SlideHtmlSanitizer.SanitizeStyleTagContent(deckCss)).Append("\n}\n");

        sb.Append($$"""
            html, body { width: 100vw; height: 100vh; background: #000; display: flex; align-items: center; justify-content: center; overflow: hidden; }
            .deck-viewport { position: relative; width: {{scene.CanvasWidth}}px; height: {{scene.CanvasHeight}}px; transform-origin: center center; }
            .deck-slide { position: absolute; inset: 0; display: none; }
            .deck-slide[data-active="true"] { display: block; }
            .deck-blackout { position: fixed; inset: 0; background: #000; z-index: 9999; display: none; }
            .deck-blackout[data-on="true"] { display: block; }
            .deck-hud { position: fixed; bottom: 16px; right: 20px; z-index: 100; background: rgba(15,23,42,0.72); color: #f8fafc; padding: 6px 12px; border-radius: 999px; font: 13px/1.2 system-ui, sans-serif; opacity: 0.75; user-select: none; }
            .deck-jump { position: fixed; top: 20px; left: 50%; transform: translateX(-50%); z-index: 10000; display: none; align-items: center; gap: 8px; padding: 8px 14px; border-radius: 10px; background: rgba(15,23,42,0.92); color: #f8fafc; border: 1px solid rgba(255,255,255,0.18); font: 13px/1.2 system-ui, sans-serif; box-shadow: 0 10px 30px rgba(0,0,0,0.45); }
            .deck-jump[data-open="true"] { display: flex; }
            .deck-jump input { width: 64px; padding: 4px 6px; border-radius: 6px; border: 1px solid rgba(255,255,255,0.25); background: rgba(255,255,255,0.08); color: #f8fafc; font: inherit; }
            @media print {
              html, body { display: block; width: auto; height: auto; background: none; overflow: visible; }
              .deck-viewport { width: auto; height: auto; transform: none !important; }
              .deck-slide { position: static; display: block !important; page-break-after: always; break-after: page; }
              .deck-slide:last-child { page-break-after: auto; break-after: auto; }
              .deck-hud, .deck-blackout, .deck-jump { display: none !important; }
            }
          </style>
        </head>
        <body>
          <main class="deck-viewport" id="deck-viewport" data-w="{{scene.CanvasWidth}}" data-h="{{scene.CanvasHeight}}">
        """);

        for (var i = 0; i < visibleSlides.Count; i++)
        {
            var (m, body) = visibleSlides[i];
            sb.Append("    <div class=\"deck-slide\" data-idx=\"").Append(i.ToString(CultureInfo.InvariantCulture))
              .Append("\" data-slide-id=\"").Append(Enc(m.Id))
              .Append("\" data-active=\"").Append(i == 0 ? "true" : "false").Append("\">\n")
              .Append(body).Append("\n    </div>\n");
        }

        sb.Append("""
          </main>
          <div class="deck-blackout" id="deck-blackout" data-on="false"></div>
          <div class="deck-jump" id="deck-jump" data-open="false" role="dialog" aria-label="Jump to slide">
            <label for="deck-jump-input">Go to slide</label>
            <input id="deck-jump-input" type="number" min="1" step="1" />
          </div>
          <div class="deck-hud" id="deck-hud"></div>
          <script>
          (() => {
            const vp = document.getElementById('deck-viewport');
            const slides = Array.from(document.querySelectorAll('.deck-slide'));
            const hud = document.getElementById('deck-hud');
            const blackout = document.getElementById('deck-blackout');
            const jumpBox = document.getElementById('deck-jump');
            const jumpInput = document.getElementById('deck-jump-input');
            const w = Number(vp.dataset.w) || 1920, h = Number(vp.dataset.h) || 1080;
            let idx = 0;
            const fit = () => {
              const s = Math.min(window.innerWidth / w, window.innerHeight / h);
              vp.style.transform = `scale(${s})`;
            };
            const show = (next) => {
              if (!slides.length) { hud.textContent = '0 / 0'; return; }
              idx = Math.max(0, Math.min(slides.length - 1, next));
              slides.forEach((el, i) => el.setAttribute('data-active', i === idx ? 'true' : 'false'));
              hud.textContent = `${idx + 1} / ${slides.length}`;
            };
            const closeJump = () => {
              jumpBox.setAttribute('data-open', 'false');
              jumpInput.blur();
            };
            const openJump = () => {
              if (!slides.length) return;
              jumpInput.max = String(slides.length);
              jumpInput.value = String(idx + 1);
              jumpBox.setAttribute('data-open', 'true');
              jumpInput.focus();
              jumpInput.select();
            };
            jumpInput.addEventListener('keydown', (e) => {
              if (e.key === 'Enter') {
                e.preventDefault();
                const n = Number(jumpInput.value);
                if (Number.isInteger(n) && n >= 1 && n <= slides.length) show(n - 1);
                closeJump();
              } else if (e.key === 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                closeJump();
              }
            });
            jumpInput.addEventListener('blur', closeJump);
            window.addEventListener('resize', fit);
            window.addEventListener('keydown', (e) => {
              if (jumpBox.getAttribute('data-open') === 'true') return;
              if (e.key === 'Escape') {
                e.preventDefault();
                try { if (window.parent && window.parent !== window) window.parent.postMessage({ type: 'codealta.slides.present.exit' }, '*'); } catch {}
              } else if (e.key === 'ArrowRight' || e.key === ' ' || e.key === 'PageDown') { e.preventDefault(); show(idx + 1); }
              else if (e.key === 'ArrowLeft' || e.key === 'PageUp') { e.preventDefault(); show(idx - 1); }
              else if (e.key === 'Home') { e.preventDefault(); show(0); }
              else if (e.key === 'End') { e.preventDefault(); show(slides.length - 1); }
              else if (e.key === 'b' || e.key === 'B') { blackout.setAttribute('data-on', blackout.getAttribute('data-on') === 'true' ? 'false' : 'true'); }
              else if (e.key === 'g' || e.key === 'G') { e.preventDefault(); openJump(); }
            });
            fit();
            show(0);
          })();
          </script>
        </body>
        </html>
        """);

        return sb.ToString();
    }

    private static byte[] BuildBoardManifestBytes(SlidesScene scene)
    {
        var pages = new List<SlideBoardPage> { new("deck", scene.Title) };
        var sections = new List<SlideBoardSection>();
        var artboards = new List<SlideBoardArtboard>(scene.Slides.Count);

        const int cols = 4;
        const int gapX = 120;
        const int gapY = 180;
        var seenSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < scene.Slides.Count; i++)
        {
            var slide = scene.Slides[i];
            var col = i % cols;
            var row = i / cols;
            var x = col * (scene.CanvasWidth + gapX);
            var y = row * (scene.CanvasHeight + gapY);

            if (!string.IsNullOrWhiteSpace(slide.Section) && seenSections.Add(slide.Section))
            {
                sections.Add(new SlideBoardSection($"sec-{sections.Count + 1}", "deck", slide.Section, x, Math.Max(0, y - 64)));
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
        if (heading is not null)
        {
            var clean = heading.MarkdownText.Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal).Trim();
            if (clean.Length > 0) return clean.Length > 80 ? clean[..80] : clean;
        }

        return $"Slide {index + 1}";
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
            if (node.Children is { Count: > 0 } children)
            {
                var childMax = ComputeMaxStep(children);
                if (childMax > max) max = childMax;
            }
        }

        return max;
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
