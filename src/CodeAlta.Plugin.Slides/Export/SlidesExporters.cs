using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>Registry of built-in exporters contributed by <see cref="SlidesPlugin"/>.</summary>
public static class SlidesExporters
{
    /// <summary>
    /// Gets the exporters registered by <see cref="SlidesPlugin.GetArtifactExporters"/>.
    /// <c>docx</c>, <c>pptx</c>, and <c>pdf</c> are served by the shared <see cref="ArtifactDocumentExportEngine"/>
    /// bound to <see cref="SlidesArtifactType"/> via <see cref="IArtifactDocumentSource"/>.
    /// </summary>
    public static IReadOnlyList<ArtifactExporterContribution> PluginExporters { get; } =
    [
        SlidesHtmlExporter.Contribution,
        SlidesWebZipExporter.Contribution,
        SlidesNotesExporter.Contribution,
    ];

    /// <summary>Gets all Slides exporters including the direct <c>pptx</c>/<c>docx</c>/<c>pdf</c> compatibility façades.</summary>
    public static IReadOnlyList<ArtifactExporterContribution> All { get; } =
    [
        SlidesPptxExporter.Contribution,
        SlidesDocxExporter.Contribution,
        SlidesPdfExporter.Contribution,
        SlidesHtmlExporter.Contribution,
        SlidesWebZipExporter.Contribution,
        SlidesNotesExporter.Contribution,
    ];
}

/// <summary>Exports a <c>slides</c> artifact to an editable PowerPoint (<c>.pptx</c>) deck.</summary>
public sealed class SlidesPptxExporter : IArtifactExporter
{
    /// <summary>Format id (<c>pptx</c>).</summary>
    public const string FormatId = "pptx";

    /// <summary>JSON Schema describing PowerPoint export options for Slides.</summary>
    public const string OptionsSchema = """{"type":"object","properties":{"profile":{"type":"string","title":"Profile","description":"Editable: native text, tables and charts, pictures where PowerPoint has no equivalent. Visual copy: each slide as one exact picture. Strict: refuses the export when anything would become a picture.","enum":["editable","visual-copy","strict"],"default":"editable"},"includeNotes":{"type":"boolean","title":"Speaker notes","description":"Write the private notes of each slide into the notes pane of PowerPoint.","default":false},"includeSkipped":{"type":"boolean","title":"Skipped slides","description":"Keep the slides marked as skipped, as hidden slides.","default":false},"includeBuildSteps":{"type":"boolean","title":"Build steps","description":"Keep click-by-click builds as PowerPoint animations.","default":true},"oneSlidePerBuildStep":{"type":"boolean","title":"One slide per build step","description":"Write each build step as a slide of its own instead of an animation.","default":false}},"additionalProperties":false}""";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "PowerPoint deck",
        Description = "Browser-measured native editable slides (titles, text, tables, masters, and optional speaker notes) with pure-C# fallback when Chromium is absent.",
        FileExtension = ".pptx",
        MediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        Types = [SlidesArtifactType.TypeId],
        OptionsSchema = OptionsSchema,
        Handler = new SlidesPptxExporter(),
    };

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        var doc = await PrepareDocumentAsync(context, cancellationToken).ConfigureAwait(false);
        return await ArtifactDocumentExportEngine.ExportDocumentAsync(ArtifactDocumentFormat.Pptx, doc, context, output, flowBackend: null, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<ArtifactExportDocument> PrepareDocumentAsync(ArtifactExportContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var options = ParseOptions(context.Options);
        var (deckInput, preflightLosses) = await PrepareMeasuredDeckAsync(
            context,
            options,
            formatLabel: "PPTX",
            lossPrefix: "slides.pptx",
            cancellationToken).ConfigureAwait(false);
        return new ResolvedCanvasDocument(deckInput, PptxOptions: options) { Losses = preflightLosses };
    }

    internal static async ValueTask<(CanvasDeckInput Deck, List<ArtifactProblem> PreflightLosses)> PrepareMeasuredDeckAsync(
        ArtifactExportContext context,
        CanvasPptxOptions options,
        string formatLabel,
        string lossPrefix,
        CancellationToken cancellationToken)
    {
        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot export slides with fatal source errors: {compiled.Diagnostics[0].Message}");

        if (options.Profile == CanvasExportProfile.VisualCopy && !PageLayoutExtractor.IsAvailable)
            throw new InvalidDataException($"Visual Copy {formatLabel} profile requires a local Chromium browser.");

        if (options.Profile == CanvasExportProfile.StrictEditable && !PageLayoutExtractor.IsAvailable)
            throw new InvalidDataException($"Strict Editable {formatLabel} profile requires a local Chromium browser for verified layout measurement.");

        var measured = new MeasuredDocumentLayout?[compiled.Ast.Segments.Count];
        var preflightLosses = new List<ArtifactProblem>();
        var canMeasure = PageLayoutExtractor.IsAvailable;
        var visibleEntries = new List<(int SegmentIndex, ReadOnlyMemory<byte> Html)>();

        context.ReportProgress?.Invoke(new ArtifactExportProgress("Bundling slides…"));
        for (var i = 0; i < compiled.Ast.Segments.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seg = compiled.Ast.Segments[i];
            if (seg.Header.Skip && !options.IncludeSkipped) continue;
            var slideHtml = $"generated/slides/{seg.SlideId}.html";
            var (bundled, bundleLosses, exceededBudget) = SlidesHtmlBundler.BundleHtml(context.Folder, slideHtml);
            preflightLosses.AddRange(bundleLosses);
            if (exceededBudget)
            {
                preflightLosses.Add(new ArtifactProblem(
                    $"{lossPrefix}.assetBudgetExceeded",
                    $"Slide `{seg.SlideId}` exceeded the inline media asset budget during {formatLabel} bundling.",
                    seg.SourceFile));
            }
            CollectNodeLosses(seg, seg.Nodes, preflightLosses, formatLabel, lossPrefix);
            if (canMeasure)
                visibleEntries.Add((i, bundled));
        }

        var visibleCount = visibleEntries.Count;
        if (canMeasure && visibleCount > 0)
        {
            context.ReportProgress?.Invoke(new ArtifactExportProgress($"Measuring slide 0 of {visibleCount}…", 0, visibleCount));
            var extractOptions = new PageLayoutExtractOptions
            {
                ViewportWidth = compiled.Scene.CanvasWidth,
                ViewportHeight = compiled.Scene.CanvasHeight,
                CaptureIslands = options.Profile != CanvasExportProfile.VisualCopy,
                CaptureFullSlideImage = options.Profile == CanvasExportProfile.VisualCopy,
            };
            var batchDocs = visibleEntries.Select(static e => e.Html).ToArray();
            var batchResults = await PageLayoutExtractor.ExtractBatchAsync(
                batchDocs,
                extractOptions,
                (done, total) => context.ReportProgress?.Invoke(new ArtifactExportProgress($"Measuring slide {done} of {total}…", done, total)),
                cancellationToken).ConfigureAwait(false);
            for (var k = 0; k < visibleCount; k++)
            {
                measured[visibleEntries[k].SegmentIndex] = batchResults[k];
            }
            visibleEntries.Clear();
        }

        if (options.Profile == CanvasExportProfile.StrictEditable && preflightLosses.Count > 0)
        {
            throw new InvalidDataException($"Strict Editable {formatLabel} export refused due to {preflightLosses.Count} fidelity issue(s): {preflightLosses[0].Message}");
        }

        var standaloneTheme = SlideThemes.Resolve(compiled.Ast.Frontmatter.Theme);
        var themeMode = compiled.Ast.Frontmatter.Defaults.Mode ?? standaloneTheme.DefaultMode;
        var palette = SlidesThemeBinding.ResolvePptxThemePalette(context.Folder, standaloneTheme, themeMode, compiled.Ast.Frontmatter.Fonts);
        var deckInput = SlidesPptxPackageWriter.MapFromAstAndMeasurements(compiled.Ast, measured, options, themePalette: palette);
        return (deckInput, preflightLosses);
    }

    /// <summary>Computes preflight export fidelity loss diagnostics for included slides without writing output bytes.</summary>
    public static IReadOnlyList<ArtifactProblem> PreviewLosses(string folder, string format, JsonElement? rawOptions)
    {
        var compiled = SlidesCompiler.Compile(folder, writeOutputs: false);
        var losses = new List<ArtifactProblem>();
        var isPptx = string.Equals(format, FormatId, StringComparison.OrdinalIgnoreCase);
        var isDocx = string.Equals(format, SlidesDocxExporter.FormatId, StringComparison.OrdinalIgnoreCase);
        if (isPptx || isDocx)
        {
            var formatLabel = isDocx ? "Word" : "PPTX";
            var lossPrefix = isDocx ? "slides.docx" : "slides.pptx";
            var opts = ParseOptions(rawOptions);
            if (!PageLayoutExtractor.IsAvailable)
            {
                losses.Add(new ArtifactProblem(
                    $"{lossPrefix}.chromiumAbsent",
                    opts.Profile == CanvasExportProfile.VisualCopy
                        ? $"Local Chromium browser was not found; Visual Copy {formatLabel} requires Chromium."
                        : opts.Profile == CanvasExportProfile.StrictEditable
                            ? $"Local Chromium browser was not found; Strict Editable {formatLabel} requires Chromium."
                            : $"Local Chromium browser was not found; Editable {formatLabel} will use structural pure-C# layout fallback.",
                    "deck.md"));
            }

            foreach (var seg in compiled.Ast.Segments)
            {
                if (seg.Header.Skip && !opts.IncludeSkipped) continue;
                var slideHtml = $"generated/slides/{seg.SlideId}.html";
                if (File.Exists(ArtifactPath.Combine(folder, slideHtml)))
                {
                    var (_, bundleLosses, exceededBudget) = SlidesHtmlBundler.BundleHtml(folder, slideHtml);
                    losses.AddRange(bundleLosses);
                    if (exceededBudget)
                    {
                        losses.Add(new ArtifactProblem(
                            $"{lossPrefix}.assetBudgetExceeded",
                            $"Slide `{seg.SlideId}` exceeded the inline media asset budget during {formatLabel} bundling.",
                            seg.SourceFile));
                    }
                }

                if (opts.Profile != CanvasExportProfile.VisualCopy)
                {
                    CollectNodeLosses(seg, seg.Nodes, losses, formatLabel, lossPrefix);
                }
            }
        }

        return losses;
    }

    private static void CollectNodeLosses(SlideSegmentAst seg, IReadOnlyList<SlideNodeAst> nodes, List<ArtifactProblem> losses, string formatLabel, string lossPrefix)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == SlideNodeKind.Shader)
            {
                losses.Add(new ArtifactProblem(
                    $"{lossPrefix}.shaderStillFallback",
                    $"Slide `{seg.SlideId}` animated shader `{node.NodeId}` exports as a deterministic static still frame in {formatLabel}.",
                    seg.SourceFile));
            }
            else if (node.Kind == SlideNodeKind.SvgIsland)
            {
                losses.Add(new ArtifactProblem(
                    $"{lossPrefix}.svgIslandFallback",
                    $"Slide `{seg.SlideId}` SVG `{node.NodeId}` exports as vector SVG + PNG fallback image in {formatLabel}.",
                    seg.SourceFile));
            }
            else if (node.MarkdownText.Contains("$$", StringComparison.Ordinal))
            {
                losses.Add(new ArtifactProblem(
                    $"{lossPrefix}.mathFallback",
                    $"Slide `{seg.SlideId}` math expression in `{node.NodeId}` exports as text/fallback rather than native OMML in {formatLabel}.",
                    seg.SourceFile));
            }
            else if (node.MarkdownText.Contains("<video", StringComparison.OrdinalIgnoreCase))
            {
                losses.Add(new ArtifactProblem(
                    $"{lossPrefix}.videoFallback",
                    $"Slide `{seg.SlideId}` video `{node.NodeId}` exports as a static poster/placeholder in {formatLabel}.",
                    seg.SourceFile));
            }

            if (node.Children is { Count: > 0 } children)
            {
                CollectNodeLosses(seg, children, losses, formatLabel, lossPrefix);
            }
        }
    }

    internal static CanvasPptxOptions ParseOptions(JsonElement? options)
    {
        if (options is not { ValueKind: JsonValueKind.Object } obj) return new CanvasPptxOptions();
        var profile = obj.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() switch
            {
                "visual-copy" => CanvasExportProfile.VisualCopy,
                "strict" => CanvasExportProfile.StrictEditable,
                _ => CanvasExportProfile.EditableDeck,
            }
            : CanvasExportProfile.EditableDeck;
        var includeNotes = obj.TryGetProperty("includeNotes", out var n) && n.ValueKind == JsonValueKind.True;
        var includeSkipped = obj.TryGetProperty("includeSkipped", out var s) && s.ValueKind == JsonValueKind.True;
        var includeBuildSteps = !obj.TryGetProperty("includeBuildSteps", out var b) || b.ValueKind != JsonValueKind.False;
        var oneSlidePerBuildStep = obj.TryGetProperty("oneSlidePerBuildStep", out var os) && os.ValueKind == JsonValueKind.True;
        return new CanvasPptxOptions(profile, includeNotes, includeSkipped, includeBuildSteps, oneSlidePerBuildStep);
    }
}

/// <summary>Exports a <c>slides</c> artifact to a landscape 1-slide-per-page Word (<c>.docx</c>) document.</summary>
public sealed class SlidesDocxExporter : IArtifactExporter
{
    /// <summary>Format id (<c>docx</c>).</summary>
    public const string FormatId = "docx";

    /// <summary>JSON Schema describing Word export options for Slides.</summary>
    public const string OptionsSchema = """{"type":"object","properties":{"profile":{"type":"string","title":"Profile","description":"Editable: native text, tables, charts, and pictures matching the slides. Visual copy: each slide as one exact picture. Strict: refuses the export when anything would become a picture.","enum":["editable","visual-copy","strict"],"default":"editable"},"includeNotes":{"type":"boolean","title":"Speaker notes","description":"Append a speaker notes page after each slide that has private notes.","default":false},"includeSkipped":{"type":"boolean","title":"Skipped slides","description":"Include slides marked as skipped.","default":false}},"additionalProperties":false}""";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Word document",
        Description = "Browser-measured landscape Word slides (1 slide per page with native editable text, tables, charts, and pictures, or exact visual-copy pages) and optional speaker notes.",
        FileExtension = ".docx",
        MediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        Types = [SlidesArtifactType.TypeId],
        OptionsSchema = OptionsSchema,
        Handler = new SlidesDocxExporter(),
    };

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        var doc = await PrepareDocumentAsync(context, cancellationToken).ConfigureAwait(false);
        return await ArtifactDocumentExportEngine.ExportDocumentAsync(ArtifactDocumentFormat.Docx, doc, context, output, flowBackend: null, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<ArtifactExportDocument> PrepareDocumentAsync(ArtifactExportContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var pptxOptions = SlidesPptxExporter.ParseOptions(context.Options) with { IncludeBuildSteps = false, OneSlidePerBuildStep = false };
        var docxOptions = new CanvasDocxOptions(pptxOptions.Profile, pptxOptions.IncludeNotes, pptxOptions.IncludeSkipped);
        var (deckInput, preflightLosses) = await SlidesPptxExporter.PrepareMeasuredDeckAsync(
            context,
            pptxOptions,
            formatLabel: "Word",
            lossPrefix: "slides.docx",
            cancellationToken).ConfigureAwait(false);
        return new ResolvedCanvasDocument(deckInput, DocxOptions: docxOptions) { Losses = preflightLosses };
    }
}

/// <summary>Exports a <c>slides</c> artifact to an exact-aspect (16:9 / 4:3) zero-margin vector PDF.</summary>
public sealed class SlidesPdfExporter : IArtifactExporter
{
    /// <summary>Format id (<c>pdf</c>).</summary>
    public const string FormatId = "pdf";

    /// <summary>JSON Schema describing PDF export options for Slides.</summary>
    public const string OptionsSchema = """{"type":"object","properties":{"handoutWithNotes":{"type":"boolean","title":"Handout with speaker notes","description":"Print the private notes of each slide under it.","default":false},"oneSlidePerBuildStep":{"type":"boolean","title":"One page per build step","description":"Print each build step as a page of its own.","default":false}},"additionalProperties":false}""";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "PDF slides",
        Description = "Zero-margin vector PDF matching the deck canvas aspect ratio, stripping speaker notes and skipped slides by default.",
        FileExtension = ".pdf",
        MediaType = "application/pdf",
        Types = [SlidesArtifactType.TypeId],
        OptionsSchema = OptionsSchema,
        Handler = new SlidesPdfExporter(),
    };

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        var doc = PreparePrintHtml(context, cancellationToken);
        return await ArtifactDocumentExportEngine.ExportDocumentAsync(ArtifactDocumentFormat.Pdf, doc, context, output, flowBackend: null, cancellationToken).ConfigureAwait(false);
    }

    internal static ArtifactPrintHtml PreparePrintHtml(ArtifactExportContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot export PDF with fatal source errors: {compiled.Diagnostics[0].Message}");

        var handoutWithNotes = context.Options is { ValueKind: JsonValueKind.Object } optObj
            && optObj.TryGetProperty("handoutWithNotes", out var hwn)
            && hwn.ValueKind == JsonValueKind.True;
        var oneSlidePerBuildStep = context.Options is { ValueKind: JsonValueKind.Object } optObj2
            && optObj2.TryGetProperty("oneSlidePerBuildStep", out var osp)
            && osp.ValueKind == JsonValueKind.True;

        context.ReportProgress?.Invoke(new ArtifactExportProgress("Preparing slides for PDF…"));
        var (bundled, problems, _) = SlidesHtmlBundler.BundleHtml(context.Folder, SlidesCompiler.GeneratedIndexDocument);
        if (oneSlidePerBuildStep)
        {
            bundled = ExpandPdfBuildStepsHtml(bundled);
        }
        if (handoutWithNotes)
        {
            bundled = InjectHandoutNotesHtml(bundled, compiled.Scene);
        }
        bundled = InjectPdfPrintNormalizationHtml(bundled);

        return new ArtifactPrintHtml(
            new ArtifactCanvasSize(compiled.Scene.CanvasWidth, compiled.Scene.CanvasHeight),
            bundled)
        {
            Losses = problems,
        };
    }

    /// <summary>
    /// Normalizes CSS features that Chromium's Skia PDF backend drops or mis-clips during print-to-PDF:
    /// gradient-clipped text (<c>background-clip: text</c> with transparent text color) and dual-layer
    /// <c>padding-box, border-box</c> gradient borders, plus entry animations.
    /// </summary>
    internal static byte[] InjectPdfPrintNormalizationHtml(byte[] bundledHtml)
    {
        var html = Encoding.UTF8.GetString(bundledHtml);
        const string patch = """
            <style data-codealta-pdf-print="1">
            @media print {
              [data-enter] { animation: none !important; opacity: 1 !important; transform: none !important; }
            }
            </style>
            <script data-codealta-pdf-print="1">
            window.__codealtaPreparePrint = () => {
              document.documentElement.setAttribute('data-motion-paused', 'true');
              const isOpaque = (c) => {
                if (!c || c === 'transparent' || c === 'none') return false;
                const m = c.match(/rgba\(\s*[\d.]+\s*,\s*[\d.]+\s*,\s*[\d.]+\s*,\s*([\d.]+)\s*\)/i);
                return !m || parseFloat(m[1]) > 0.05;
              };
              const splitTopLevel = (s) => {
                const parts = [];
                let depth = 0, start = 0;
                for (let i = 0; i < s.length; i++) {
                  const ch = s[i];
                  if (ch === '(') depth++;
                  else if (ch === ')') depth = Math.max(0, depth - 1);
                  else if (ch === ',' && depth === 0) {
                    parts.push(s.slice(start, i).trim());
                    start = i + 1;
                  }
                }
                if (start < s.length) parts.push(s.slice(start).trim());
                return parts;
              };
              const firstColorIn = (expr) => {
                if (!expr || expr === 'none') return null;
                const matches = expr.match(/rgba?\([^)]+\)|#[0-9a-f]{3,8}\b/gi);
                if (!matches) return null;
                for (const token of matches) {
                  if (isOpaque(token)) return token;
                }
                return null;
              };
              const els = document.querySelectorAll('.deck-slide *');
              for (const el of els) {
                const cs = getComputedStyle(el);
                const clip = (cs.webkitBackgroundClip || cs.backgroundClip || '').toLowerCase();
                if (clip.includes('text')) {
                  const solid = firstColorIn(cs.backgroundImage) || cs.getPropertyValue('--slide-accent').trim() || '#38bdf8';
                  el.style.setProperty('color', solid, 'important');
                  el.style.setProperty('-webkit-text-fill-color', solid, 'important');
                  el.style.setProperty('background-image', 'none', 'important');
                  el.style.setProperty('-webkit-background-clip', 'border-box', 'important');
                  el.style.setProperty('background-clip', 'border-box', 'important');
                  continue;
                }
                if (clip.includes('padding-box') && clip.includes('border-box') && cs.backgroundImage && cs.backgroundImage.includes('gradient(')) {
                  const clips = splitTopLevel(clip);
                  const layers = splitTopLevel(cs.backgroundImage);
                  const padIdx = clips.findIndex(c => c.includes('padding-box'));
                  const borderIdx = clips.findIndex(c => c.includes('border-box'));
                  const innerFill = padIdx >= 0 && padIdx < layers.length ? firstColorIn(layers[padIdx]) : null;
                  const borderCol = borderIdx >= 0 && borderIdx < layers.length ? firstColorIn(layers[borderIdx]) : null;
                  if (innerFill) {
                    el.style.setProperty('background-image', 'none', 'important');
                    el.style.setProperty('background-color', innerFill, 'important');
                    el.style.setProperty('background-clip', 'padding-box', 'important');
                  }
                  if (borderCol) {
                    el.style.setProperty('border-color', borderCol, 'important');
                  }
                }
              }
            };
            </script>
            </body>
            """;
        var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        var updated = idx >= 0
            ? string.Concat(html.AsSpan(0, idx), patch, html.AsSpan(idx + "</body>".Length))
            : html + patch;
        return new UTF8Encoding(false).GetBytes(updated);
    }

    /// <summary>Expands each <c>.deck-slide</c> containing <c>[data-step]</c> elements into 1 printed page per build step (0..maxStep).</summary>
    internal static byte[] ExpandPdfBuildStepsHtml(byte[] bundledHtml)
    {
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        var doc = parser.ParseDocument(Encoding.UTF8.GetString(bundledHtml));
        var slides = doc.QuerySelectorAll(".deck-slide").ToList();
        foreach (var slide in slides)
        {
            var stepEls = slide.QuerySelectorAll("[data-step]");
            var maxStep = 0;
            foreach (var el in stepEls)
            {
                if (int.TryParse(el.GetAttribute("data-step"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var s) && s > maxStep)
                    maxStep = s;
            }
            if (maxStep <= 0) continue;

            var parent = slide.ParentElement;
            if (parent is null) continue;

            for (var k = 0; k <= maxStep; k++)
            {
                var clone = (AngleSharp.Dom.IElement)slide.Clone(deep: true);
                foreach (var el in clone.QuerySelectorAll("[data-step]"))
                {
                    if (int.TryParse(el.GetAttribute("data-step"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var s) && s > k)
                    {
                        el.SetAttribute("style", (el.GetAttribute("style") ?? string.Empty) + ";visibility:hidden !important;opacity:0 !important;");
                    }
                    else
                    {
                        el.SetAttribute("data-step-state", "current");
                    }
                }
                parent.InsertBefore(clone, slide);
            }
            slide.Remove();
        }
        return new UTF8Encoding(false).GetBytes("<!doctype html>\n" + doc.DocumentElement.OuterHtml);
    }

    private static byte[] InjectHandoutNotesHtml(byte[] bundledHtml, SlidesScene scene)
    {
        var html = Encoding.UTF8.GetString(bundledHtml);
        var notesAppendix = new StringBuilder();
        notesAppendix.Append("<section style=\"page-break-before:always;padding:64px 96px;background:#fff;color:#0f172a;font-family:system-ui,sans-serif;\">")
                     .Append("<h1 style=\"font-size:36px;margin:0 0 24px 0;\">").Append(System.Net.WebUtility.HtmlEncode(scene.Title)).Append(" — Speaker Notes</h1>");
        var n = 0;
        foreach (var s in scene.Slides)
        {
            if (s.Skipped) continue;
            n++;
            notesAppendix.Append("<article style=\"margin-bottom:24px;border-bottom:1px solid #e2e8f0;padding-bottom:16px;\">")
                         .Append("<h2 style=\"font-size:22px;margin:0 0 8px 0;\">").Append(n).Append(". ").Append(System.Net.WebUtility.HtmlEncode(s.Title)).Append("</h2>")
                         .Append("<p style=\"font-size:16px;white-space:pre-wrap;margin:0;\">")
                         .Append(System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(s.NotesMarkdown) ? "(No speaker notes)" : s.NotesMarkdown.Trim()))
                         .Append("</p></article>");
        }
        notesAppendix.Append("</section></body>");
        var updated = html.Replace("</body>", notesAppendix.ToString(), StringComparison.OrdinalIgnoreCase);
        return new UTF8Encoding(false).GetBytes(updated);
    }
}

/// <summary>Exports a <c>slides</c> artifact as one offline audience-only HTML file (zero notes, zero skipped slides, zero RPC).</summary>
public sealed class SlidesHtmlExporter : IArtifactExporter
{
    /// <summary>Format id (<c>html</c> — overrides generic HTML for <c>type: "slides"</c>).</summary>
    public const string FormatId = "html";

    /// <summary>Options of the offline players (<c>html</c> and <c>slides-web-zip</c>).</summary>
    public const string OptionsSchema = """{"type":"object","properties":{"navigation":{"type":"object","title":"Navigation","description":"How the deck moves between slides besides the keys, which always work.","properties":{"buttons":{"type":"boolean","title":"Buttons","description":"Buttons for the previous and the next slide under the slide, with the position, which shows all the slides.","default":false},"tap":{"type":"boolean","title":"Tap or click","description":"A tap or a click on the slide: the left third goes back, the rest goes on.","default":false},"swipe":{"type":"boolean","title":"Swipe","description":"On a phone or a tablet: a swipe to the left goes on, to the right goes back.","default":false},"address":{"type":"boolean","title":"Slide in the address","description":"The address shows the slide (#5), so that a link opens it.","default":false}},"additionalProperties":false}},"additionalProperties":false}""";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Offline HTML deck",
        Description = "Single standalone HTML slide player that works offline without CodeAlta; strips speaker notes, skipped slides, and review threads.",
        FileExtension = ".html",
        MediaType = "text/html",
        Types = [SlidesArtifactType.TypeId],
        OptionsSchema = OptionsSchema,
        Handler = new SlidesHtmlExporter(),
    };

    /// <summary>Reads the <c>navigation</c> options of <see cref="OptionsSchema"/>: each way is off unless set to <see langword="true"/>.</summary>
    internal static SlidesPlayerNavigation ParseNavigation(JsonElement? options)
    {
        if (options is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("navigation", out var navigation)
            || navigation.ValueKind != JsonValueKind.Object)
            return SlidesPlayerNavigation.KeysOnly;
        bool On(string name) => navigation.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        return new SlidesPlayerNavigation(On("buttons"), On("tap"), On("swipe"), On("address"));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot export offline HTML with fatal source errors: {compiled.Diagnostics[0].Message}");

        var (exportHtml, fontProblems) = SlidesCompiler.BuildAudienceExportIndexHtml(context.Folder, ParseNavigation(context.Options));
        var (bundled, bundleProblems, exceeded) = SlidesHtmlBundler.BundleHtmlText(
            context.Folder,
            ArtifactContent.IndexDocument,
            exportHtml,
            redistributableFontsOnly: true);
        if (exceeded)
            throw new InvalidDataException("Deck media exceeds the 16 MiB single-HTML inline budget. Export as Offline Web Bundle (`slides-web-zip`) instead.");

        await output.WriteAsync(bundled, cancellationToken).ConfigureAwait(false);
        var combined = new List<ArtifactProblem>(bundleProblems);
        foreach (var p in fontProblems)
        {
            if (p.Code == "slides.omittedPrivateFont" && !combined.Any(e => e.Code == p.Code && string.Equals(e.Path, p.Path, StringComparison.OrdinalIgnoreCase)))
                combined.Add(p);
        }
        return combined;
    }
}

/// <summary>
/// Exports a <c>slides</c> artifact as an audience-only offline Web bundle (<c>.zip</c>) containing ONLY
/// <c>index.html</c> and referenced allowlisted <c>assets/</c> and <c>inputs/theme/</c> files—never <c>deck.md</c>,
/// <c>slides/*.md</c>, speaker notes, skipped slides, or review threads.
/// </summary>
public sealed partial class SlidesWebZipExporter : IArtifactExporter
{
    /// <summary>Format id (<c>slides-web-zip</c>).</summary>
    public const string FormatId = "slides-web-zip";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Offline web bundle",
        Description = "Audience-only offline HTML + referenced media bundle (.zip) for large decks; excludes deck.md, speaker notes, skipped slides, and review threads.",
        FileExtension = ".zip",
        MediaType = "application/zip",
        Types = [SlidesArtifactType.TypeId],
        OptionsSchema = SlidesHtmlExporter.OptionsSchema,
        Handler = new SlidesWebZipExporter(),
    };

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: true);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot export Offline Web Bundle with fatal source errors: {compiled.Diagnostics[0].Message}");

        var (indexText, fontProblems) = SlidesCompiler.BuildAudienceExportIndexHtml(context.Folder, SlidesHtmlExporter.ParseNavigation(context.Options));
        // Walk ONLY real DOM media attributes and <style> blocks (never code/prose strings).
        var referencedAssets = SlidesHtmlBundler.CollectReferencedAssets(indexText, string.Empty);
        var nonRedistributableFonts = ArtifactFontCss.ReadCatalogFonts(context.Folder)
            .Where(static f => !string.Equals(f.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
            .Select(static f => f.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var problems = new List<ArtifactProblem>();
        foreach (var p in fontProblems)
        {
            if (p.Code == "slides.omittedPrivateFont")
                problems.Add(p);
        }

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var indexEntry = zip.CreateEntry("index.html", CompressionLevel.Optimal);
            using (var s = indexEntry.Open())
            {
                var indexBytes = new UTF8Encoding(false).GetBytes(indexText);
                s.Write(indexBytes, 0, indexBytes.Length);
            }

            var hostLibFiles = SlidesHtmlBundler.CollectReferencedHostLibraryFiles(indexText, string.Empty);
            foreach (var (libRel, libDiskPath) in hostLibFiles.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                var libEntry = zip.CreateEntry(libRel, CompressionLevel.Optimal);
                using var es = libEntry.Open();
                using var fs = File.OpenRead(libDiskPath);
                fs.CopyTo(es);
            }

            foreach (var rel in referencedAssets.OrderBy(static r => r, StringComparer.Ordinal))
            {
                if (nonRedistributableFonts.Contains(rel))
                {
                    if (!problems.Any(e => e.Code == "slides.omittedPrivateFont" && string.Equals(e.Path, rel, StringComparison.OrdinalIgnoreCase)))
                    {
                        problems.Add(new ArtifactProblem(
                            "slides.omittedPrivateFont",
                            $"Omitted non-redistributable font `{rel}` from Offline Web Bundle export.",
                            rel,
                            ArtifactProblemSeverity.Warning));
                    }
                    continue;
                }
                if (!SlidesMarkdownParser.IsLinkFreeRelativePath(context.Folder, rel, out var full))
                {
                    var candidate = ArtifactPath.Combine(context.Folder, rel);
                    if (!File.Exists(candidate))
                        problems.Add(new ArtifactProblem("slides.missingAsset", $"Referenced asset `{rel}` was not found.", rel));
                    else
                        problems.Add(new ArtifactProblem("slides.symlinkAsset", $"Symbolic link asset `{rel}` was skipped.", rel));
                    continue;
                }
                if (!File.Exists(full))
                {
                    problems.Add(new ArtifactProblem("slides.missingAsset", $"Referenced asset `{rel}` was not found.", rel));
                    continue;
                }

                var assetEntry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                using var es = assetEntry.Open();
                using var fs = File.OpenRead(full);
                fs.CopyTo(es);
            }
        }

        return new(problems);
    }
}

/// <summary>Exports a clean Markdown speaker script containing slide titles and <c>::: notes</c>.</summary>
public sealed class SlidesNotesExporter : IArtifactExporter
{
    /// <summary>Format id (<c>notes</c>).</summary>
    public const string FormatId = "notes";

    /// <summary>Gets the exporter contribution.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Speaker notes",
        Description = "Clean Markdown speaker script containing slide titles and speaker notes.",
        FileExtension = ".md",
        MediaType = "text/markdown",
        Types = [SlidesArtifactType.TypeId],
        Handler = new SlidesNotesExporter(),
    };

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);

        var compiled = SlidesCompiler.Compile(context.Folder, writeOutputs: false);
        var sb = new StringBuilder();
        sb.Append("# ").Append(compiled.Scene.Title).Append(" — Speaker Notes\n\n");
        var num = 0;
        foreach (var slide in compiled.Scene.Slides)
        {
            if (slide.Skipped) continue;
            num++;
            sb.Append("## ").Append(num).Append(". ").Append(slide.Title).Append(" (`").Append(slide.Id).Append("`)\n\n");
            sb.Append(string.IsNullOrWhiteSpace(slide.NotesMarkdown) ? "_(No speaker notes)_\n\n" : slide.NotesMarkdown.Trim() + "\n\n");
        }

        var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        return [];
    }
}
