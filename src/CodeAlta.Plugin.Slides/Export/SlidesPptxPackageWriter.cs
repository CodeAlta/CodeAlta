using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>
/// Maps a parsed <see cref="SlideDocumentAst"/> and optional per-slide browser measurements into a format-neutral
/// <see cref="CanvasDeckInput"/> and delegates OpenXML packaging to <see cref="OpenXmlPptxWriter"/>.
/// </summary>
public sealed class SlidesPptxPackageWriter
{
    /// <summary>Unified logical-pixel-to-EMU scale: 1920x1080 maps to 12,192,000 x 6,858,000 EMU (13.333" x 7.5").</summary>
    public const long EmuPerLogicalPixel = OpenXmlPptxWriter.EmuPerLogicalPixel;

    internal static byte[] MinimalTransparentPng => OpenXmlPptxWriter.MinimalTransparentPng;

    /// <summary>
    /// Converts a parsed <see cref="SlideDocumentAst"/> and optional per-slide browser measurements into a
    /// <see cref="CanvasDeckInput"/>. Null measurements trigger the deterministic AST structural fallback.
    /// </summary>
    public static CanvasDeckInput MapFromAstAndMeasurements(
        SlideDocumentAst ast,
        IReadOnlyList<MeasuredDocumentLayout?> measuredSlides,
        CanvasPptxOptions options,
        byte[]? fallbackPngPlaceholder = null,
        CanvasThemePalette? themePalette = null)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(measuredSlides);
        ArgumentNullException.ThrowIfNull(options);

        var losses = new List<ArtifactProblem>();
        var layouts = OpenXmlPptxWriter.BuildDefaultLayouts();
        var slides = new List<CanvasSlideInput>();
        var pngFallback = fallbackPngPlaceholder ?? OpenXmlPptxWriter.MinimalTransparentPng;

        for (var i = 0; i < ast.Segments.Count; i++)
        {
            var seg = ast.Segments[i];
            if (seg.Header.Skip && !options.IncludeSkipped)
                continue;

            var layoutId = OpenXmlPptxWriter.ResolveLayoutId(seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout, layouts);
            var measured = i < measuredSlides.Count ? measuredSlides[i] : null;
            var nodes = new List<CanvasNodeInput>();

            if (options.Profile == CanvasExportProfile.VisualCopy)
            {
                if (measured?.FullSlidePngBytes is not { Length: > 0 } fullPng)
                    throw new ArtifactOperationException("pptx.browserRequired", "Visual Copy export requires a Chromium full-slide PNG capture.");

                nodes.Add(new CanvasNodeInput(
                    Name: $"Slide {seg.SlideId} Visual Copy",
                    Kind: CanvasNodeKind.Picture,
                    X: 0,
                    Y: 0,
                    Width: ast.Frontmatter.Canvas.Width,
                    Height: ast.Frontmatter.Canvas.Height,
                    Image: new CanvasImageInput(fullPng, null, seg.SlideId)));
            }
            else if (measured is not null)
            {
                OpenXmlPptxWriter.MapMeasuredElements(seg.SlideId, seg.SourceFile, measured, nodes, losses, pngFallback);
            }
            else
            {
                losses.Add(new ArtifactProblem(
                    "pptx.structuralFallback",
                    $"Slide `{seg.SlideId}` exported using pure-C# AST structural layout because no browser measurement was supplied.",
                    seg.SourceFile));

                MapStructuralFallbackSlide(seg, ast.Frontmatter, nodes, losses, pngFallback);
            }

            var resolvedPalette = themePalette ?? new CanvasThemePalette();
            var slideDefaultDark = seg.Header.Mode is { Length: > 0 } segMode
                ? !string.Equals(segMode, "light", StringComparison.OrdinalIgnoreCase)
                : resolvedPalette.IsDark;

            // Map visible `::: chart` nodes (resolved layout slots + frames ONLY; never unmapped hidden slots!) to native OOXML charts.
            if (options.Profile != CanvasExportProfile.VisualCopy)
            {
                var measuredChartStyles = new Dictionary<string, MeasuredChartStyle>(StringComparer.Ordinal);
                if (measured is not null)
                {
                    foreach (var el in measured.Elements)
                    {
                        if (el.ChartStyle is not null)
                        {
                            var key = el.ElementId
                                ?? (el.DataAttributes.TryGetValue("data-alta-owner-id", out var oid) ? oid : null);
                            if (!string.IsNullOrWhiteSpace(key))
                                measuredChartStyles[key] = el.ChartStyle;
                        }
                    }
                }

                var (chartRecipe, _) = SlideLayoutRecipes.Resolve(seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout, ast.Frontmatter);
                var chartAssign = SlideLayoutRecipes.Assign(chartRecipe, seg.Nodes);
                var visibleChartRootNodes = new List<SlideNodeAst>();
                foreach (var slotName in chartRecipe.Slots)
                {
                    if (chartAssign.Slots.TryGetValue(slotName, out var bucket))
                        visibleChartRootNodes.AddRange(bucket);
                }
                visibleChartRootNodes.AddRange(chartAssign.Frames);

                void CollectCharts(IReadOnlyList<SlideNodeAst> list, FrameGeometry? parentFrame, int? inheritedStep)
                {
                    foreach (var n in list)
                    {
                        var effFrame = n.Frame ?? parentFrame;
                        var effStep = n.Motion?.Step ?? inheritedStep;
                        if (n.Kind == SlideNodeKind.Chart)
                        {
                            var chartDiags = new List<ArtifactProblem>();
                            var parsedChart = SlidesChartRenderer.TryParse(n, chartDiags);
                            losses.AddRange(chartDiags);
                            var existingIdx = nodes.FindIndex(x => string.Equals(x.Name, n.NodeId, StringComparison.Ordinal));
                            var bounds = existingIdx >= 0
                                ? (nodes[existingIdx].X, nodes[existingIdx].Y, nodes[existingIdx].Width, nodes[existingIdx].Height)
                                : effFrame is { } fg
                                    ? (fg.X, fg.Y, fg.Width, fg.Height)
                                    : (160.0, 240.0, 1600.0, 680.0);
                            nodes.RemoveAll(x => string.Equals(x.Name, n.NodeId, StringComparison.Ordinal));
                            if (parsedChart is not null)
                            {
                                var (axisMin, axisMax, axisTicks) = SlidesChartRenderer.ComputeSignedDomain(parsedChart);
                                double? majorUnit = axisTicks.Count >= 2 ? Math.Abs(axisTicks[1] - axisTicks[0]) : null;
                                CanvasChartStyle chartStyle;
                                if (measuredChartStyles.TryGetValue(n.NodeId, out var mcs))
                                {
                                    chartStyle = new CanvasChartStyle(
                                        TextColorHex: OpenXmlPptxWriter.CleanHex(mcs.TextColorHex, slideDefaultDark ? "F8FAFC" : "0F172A"),
                                        MutedColorHex: OpenXmlPptxWriter.CleanHex(mcs.MutedColorHex, slideDefaultDark ? "94A3B8" : "475569"),
                                        GridlineColorHex: OpenXmlPptxWriter.CleanHex(mcs.GridlineColorHex, slideDefaultDark ? "F8FAFC" : "0F172A"),
                                        GridlineAlpha: mcs.GridlineAlpha,
                                        FontFamily: string.IsNullOrWhiteSpace(mcs.FontFamily) ? resolvedPalette.BodyFont : mcs.FontFamily,
                                        SeriesColorsHex: mcs.SeriesColorsHex.Count > 0 ? mcs.SeriesColorsHex.Select(static c => OpenXmlPptxWriter.CleanHex(c, "38BDF8")).ToList() : null,
                                        TitleFontSizePx: mcs.TitleFontSizePx,
                                        AxisFontSizePx: mcs.AxisFontSizePx,
                                        LegendFontSizePx: mcs.LegendFontSizePx,
                                        AxisMin: axisMin,
                                        AxisMax: axisMax,
                                        MajorUnit: majorUnit);
                                }
                                else
                                {
                                    var isSlideDark = measured?.IsDark ?? slideDefaultDark;
                                    var textHex = isSlideDark ? resolvedPalette.Light1 : resolvedPalette.Dark1;
                                    var mutedHex = isSlideDark ? "94A3B8" : "475569";
                                    chartStyle = new CanvasChartStyle(
                                        TextColorHex: textHex,
                                        MutedColorHex: mutedHex,
                                        GridlineColorHex: textHex,
                                        GridlineAlpha: 0.16,
                                        FontFamily: resolvedPalette.BodyFont,
                                        SeriesColorsHex: [resolvedPalette.Accent1, resolvedPalette.Accent2, resolvedPalette.Accent3, resolvedPalette.Accent4, resolvedPalette.Accent5, resolvedPalette.Accent6],
                                        AxisMin: axisMin,
                                        AxisMax: axisMax,
                                        MajorUnit: majorUnit);
                                }

                                var chartInput = new CanvasChartInput(
                                    parsedChart.ChartType,
                                    parsedChart.Title,
                                    parsedChart.Categories,
                                    [.. parsedChart.Series.Select(static s => new CanvasChartSeriesInput(s.Name, s.Values))],
                                    chartStyle);
                                var chartNode = new CanvasNodeInput(
                                    Name: n.NodeId,
                                    Kind: CanvasNodeKind.Chart,
                                    X: bounds.Item1,
                                    Y: bounds.Item2,
                                    Width: bounds.Item3,
                                    Height: bounds.Item4,
                                    Step: effStep,
                                    MatchKey: null,
                                    Chart: chartInput);
                                if (existingIdx >= 0 && existingIdx <= nodes.Count) nodes.Insert(existingIdx, chartNode);
                                else nodes.Add(chartNode);
                            }
                            continue;
                        }
                        if (n.Children is { Count: > 0 } ch) CollectCharts(ch, effFrame, effStep);
                    }
                }
                CollectCharts(visibleChartRootNodes, null, null);
            }

            // Attach AST Step and MatchKey metadata onto emitted nodes.
            var motionById = new Dictionary<string, (int? Step, string? OwnMatch, string? InheritedMatch, string? MatchOwnerId)>(StringComparer.Ordinal);
            void IndexAst(IReadOnlyList<SlideNodeAst> list, int? inheritedStep, string? inheritedMatch, string? matchOwnerId)
            {
                foreach (var n in list)
                {
                    var effStep = n.Motion?.Step ?? inheritedStep;
                    var ownMatch = !string.IsNullOrWhiteSpace(n.Motion?.Match) ? n.Motion!.Match : null;
                    var effMatch = ownMatch ?? inheritedMatch;
                    var effOwner = ownMatch is not null ? n.NodeId : matchOwnerId;
                    motionById[n.NodeId] = (effStep, ownMatch, ownMatch is null ? inheritedMatch : null, effOwner);
                    if (n.Children is { Count: > 0 } ch) IndexAst(ch, effStep, effMatch, effOwner);
                }
            }
            IndexAst(seg.Nodes, null, null, null);

            var claimedMatchOwners = new HashSet<string>(StringComparer.Ordinal);
            for (var ni = 0; ni < nodes.Count; ni++)
            {
                var nd = nodes[ni];
                if (!motionById.TryGetValue(nd.Name, out var mot)) continue;
                var nextStep = mot.Step ?? nd.Step;
                if (mot.OwnMatch is not null)
                {
                    var keyToUse = claimedMatchOwners.Add(nd.Name) ? mot.OwnMatch : null;
                    nodes[ni] = nd with { Step = nextStep, MatchKey = keyToUse };
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(nd.MatchKey) && mot.MatchOwnerId is not null)
                    {
                        if (!claimedMatchOwners.Add(mot.MatchOwnerId))
                        {
                            nodes[ni] = nd with { Step = nextStep, MatchKey = null };
                            continue;
                        }
                    }
                    nodes[ni] = nd with { Step = nextStep };
                }
            }
            for (var ni = 0; ni < nodes.Count; ni++)
            {
                var nd = nodes[ni];
                if (!string.IsNullOrWhiteSpace(nd.MatchKey)) continue;
                if (!motionById.TryGetValue(nd.Name, out var mot)) continue;
                if (mot.OwnMatch is null && !string.IsNullOrWhiteSpace(mot.InheritedMatch) && mot.MatchOwnerId is not null)
                {
                    if (claimedMatchOwners.Add(mot.MatchOwnerId))
                    {
                        nodes[ni] = nd with { MatchKey = mot.InheritedMatch };
                    }
                }
            }

            // If this slide has a shader background without a captured background/shader island, emit its static poster/fallback behind content.
            if (options.Profile != CanvasExportProfile.VisualCopy && measured?.BackgroundImagePngBytes is null)
            {
                var shaderNode = seg.Nodes.FirstOrDefault(static n => n.Kind == SlideNodeKind.Shader);
                if (shaderNode is not null && !nodes.Any(n => string.Equals(n.Name, shaderNode.NodeId, StringComparison.Ordinal)))
                {
                    byte[]? shaderImg = null;
                    var captured = measured?.IslandCaptures.FirstOrDefault(c => string.Equals(c.CaptureId, shaderNode.NodeId, StringComparison.Ordinal));
                    if (captured is not null)
                    {
                        shaderImg = captured.PngBytes;
                    }
                    else if ((shaderNode.Shader?.Poster ?? shaderNode.Shader?.Image) is { Length: > 0 } relImg
                             && SlidesMarkdownParser.IsLinkFreeRelativePath(ast.ArtifactFolder, relImg, out var imgPath)
                             && File.Exists(imgPath)
                             && Path.GetExtension(imgPath).Equals(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        shaderImg = File.ReadAllBytes(imgPath);
                    }

                    nodes.Insert(0, new CanvasNodeInput(
                        Name: shaderNode.NodeId,
                        Kind: CanvasNodeKind.Picture,
                        X: 0,
                        Y: 0,
                        Width: ast.Frontmatter.Canvas.Width,
                        Height: ast.Frontmatter.Canvas.Height,
                        Image: new CanvasImageInput(shaderImg ?? pngFallback, null, $"Shader background ({shaderNode.Shader?.Preset ?? "aurora"})")));
                }
            }

            if (options.Profile != CanvasExportProfile.VisualCopy && measured?.BackgroundImagePngBytes is { Length: > 0 })
            {
                losses.Add(new ArtifactProblem(
                    "pptx.backgroundImageFallback",
                    $"Slide `{seg.SlideId}` composite CSS/shader background exported as a slide background PNG image.",
                    seg.SourceFile));
            }

            var notes = options.IncludeNotes && !string.IsNullOrWhiteSpace(seg.NotesMarkdown)
                ? seg.NotesMarkdown.Trim()
                : null;

            var fallbackBgHex = slideDefaultDark
                ? (resolvedPalette.IsDark ? resolvedPalette.Dark1 : "0F172A")
                : (resolvedPalette.IsDark ? "F8FAFC" : resolvedPalette.Light1);

            slides.Add(new CanvasSlideInput(
                SlideId: seg.SlideId,
                LayoutId: layoutId,
                Skipped: seg.Header.Skip,
                BackgroundHex: measured?.BackgroundHex ?? fallbackBgHex,
                Nodes: nodes,
                NotesText: notes,
                Transition: seg.Header.Transition ?? ast.Frontmatter.Defaults.Transition,
                BackgroundGradient: OpenXmlPptxWriter.ConvertGradient(measured?.BackgroundGradient),
                BackgroundImagePng: measured?.BackgroundImagePngBytes,
                IsDark: measured?.IsDark ?? slideDefaultDark));
        }

        if (options.Profile == CanvasExportProfile.StrictEditable && losses.Count > 0)
        {
            throw new ArtifactOperationException(
                "pptx.strictRefused",
                $"Strict Editable export refused: {losses.Count} object(s) required fallback ({losses[0].Message}).");
        }

        return new CanvasDeckInput(
            Title: ast.Frontmatter.Title ?? "Presentation",
            CanvasWidthPx: ast.Frontmatter.Canvas.Width,
            CanvasHeightPx: ast.Frontmatter.Canvas.Height,
            Theme: themePalette ?? new CanvasThemePalette(),
            MasterFooter: ast.Frontmatter.Chrome.Footer,
            ShowSlideNumbers: ast.Frontmatter.Chrome.Number,
            Layouts: layouts,
            Slides: slides,
            PreflightLosses: losses,
            Lang: OpenXmlPptxWriter.NormalizeLanguageTag(ast.Frontmatter.Lang));
    }

    /// <summary>Writes a complete, OOXML-compliant <c>.pptx</c> archive into <paramref name="output"/> via <see cref="OpenXmlPptxWriter"/>.</summary>
    public ValueTask<IReadOnlyList<ArtifactProblem>> WriteAsync(
        CanvasDeckInput deck,
        CanvasPptxOptions options,
        Stream output,
        CancellationToken cancellationToken)
        => new OpenXmlPptxWriter().WriteAsync(deck, options, output, cancellationToken);

    internal static byte[]? SanitizeStaticSvgBytes(string svgMarkup)
        => OpenXmlPptxWriter.SanitizeStaticSvgBytes(svgMarkup);

    private static void MapStructuralFallbackSlide(
        SlideSegmentAst seg,
        DeckFrontmatter frontmatter,
        List<CanvasNodeInput> nodes,
        List<ArtifactProblem> losses,
        byte[] fallbackPng)
    {
        var cursorY = 96.0;
        var hasTitle = false;

        var (recipe, _) = SlideLayoutRecipes.Resolve(seg.Header.Layout ?? frontmatter.Defaults.Layout, frontmatter);
        var assignment = SlideLayoutRecipes.Assign(recipe, seg.Nodes);
        foreach (var (unmappedSlot, _) in assignment.UnmappedSlots)
        {
            losses.Add(new ArtifactProblem(
                "pptx.unmappedSlotOmitted",
                $"Slide `{seg.SlideId}` unmapped slot `{unmappedSlot}` was omitted from PPTX to match audience view.",
                seg.SourceFile));
        }

        var visibleNodes = new List<SlideNodeAst>();
        foreach (var slotName in recipe.Slots)
        {
            if (assignment.Slots.TryGetValue(slotName, out var bucket))
                visibleNodes.AddRange(bucket);
        }
        visibleNodes.AddRange(assignment.Frames);

        void Visit(IReadOnlyList<SlideNodeAst> list, FrameGeometry? parentFrame)
        {
            foreach (var node in list)
            {
                var frame = node.Frame ?? parentFrame;
                if (node.Kind is SlideNodeKind.Slot or SlideNodeKind.Block or SlideNodeKind.Steps)
                {
                    if (node.Children is { Count: > 0 }) Visit(node.Children, frame);
                    continue;
                }

                if (node.Kind == SlideNodeKind.Frame)
                {
                    if (node.Children is { Count: > 0 })
                    {
                        Visit(node.Children, node.Frame);
                    }
                    else
                    {
                        var f = node.Frame ?? new FrameGeometry(96, cursorY, 480, 140);
                        nodes.Add(new CanvasNodeInput(
                            node.NodeId, CanvasNodeKind.ShapeText, f.X, f.Y, f.Width, f.Height,
                            FillHex: "1E293B", StrokeHex: "334155", StrokeWidthPx: 1));
                    }
                    continue;
                }

                if (node.Kind == SlideNodeKind.Heading)
                {
                    var x = frame?.X ?? 96;
                    var y = frame?.Y ?? cursorY;
                    var w = frame?.Width ?? 1728;
                    var h = frame?.Height ?? 110;
                    var isTitle = !hasTitle && frame is null;
                    hasTitle = hasTitle || isTitle;
                    nodes.Add(new CanvasNodeInput(
                        Name: node.NodeId,
                        Kind: CanvasNodeKind.ShapeText,
                        X: x, Y: y, Width: w, Height: h,
                        PlaceholderType: isTitle ? "title" : null,
                        Paragraphs: [new CanvasParagraph([new CanvasTextRun(OpenXmlPptxWriter.StripInlineMarkdown(node.MarkdownText), FontSizePx: isTitle ? 56 : 40, Bold: true)])]));
                    if (frame is null) cursorY += h + 28;
                    continue;
                }

                if (node.Kind == SlideNodeKind.Table && node.Cells is { Count: > 0 } cells)
                {
                    var x = frame?.X ?? 96;
                    var y = frame?.Y ?? cursorY;
                    var w = frame?.Width ?? 1728;
                    var rowCount = cells.Max(static c => c.Row) + 1;
                    var colCount = cells.Max(static c => c.Column) + 1;
                    var h = frame?.Height ?? Math.Max(160, rowCount * 64.0);
                    var colWidths = Enumerable.Repeat(w / Math.Max(1, colCount), colCount).ToList();
                    var rowHeights = Enumerable.Repeat(h / Math.Max(1, rowCount), rowCount).ToList();
                    var pptCells = cells.Select(c => new CanvasTableCell(
                        c.Row, c.Column, c.IsHeader,
                        [new CanvasParagraph([new CanvasTextRun(OpenXmlPptxWriter.StripInlineMarkdown(c.MarkdownText), FontSizePx: 24, Bold: c.IsHeader)])],
                        FillHex: c.IsHeader ? "1E293B" : "0F172A",
                        BorderHex: "334155")).ToList();

                    nodes.Add(new CanvasNodeInput(
                        Name: node.NodeId,
                        Kind: CanvasNodeKind.Table,
                        X: x, Y: y, Width: w, Height: h,
                        TableCells: pptCells,
                        ColumnWidthsPx: colWidths,
                        RowHeightsPx: rowHeights));
                    if (frame is null) cursorY += h + 28;
                    continue;
                }

                if (node.Kind == SlideNodeKind.SvgIsland)
                {
                    var x = frame?.X ?? 96;
                    var y = frame?.Y ?? cursorY;
                    var w = frame?.Width ?? 640;
                    var h = frame?.Height ?? 360;
                    var svgBytes = OpenXmlPptxWriter.SanitizeStaticSvgBytes(node.MarkdownText);
                    losses.Add(new ArtifactProblem(
                        "pptx.svgStillFallback",
                        $"Slide `{seg.SlideId}` SVG `{node.NodeId}` exported as sanitized static SVG + PNG fallback.",
                        seg.SourceFile));

                    nodes.Add(new CanvasNodeInput(
                        Name: node.NodeId,
                        Kind: CanvasNodeKind.Picture,
                        X: x, Y: y, Width: w, Height: h,
                        Image: new CanvasImageInput(fallbackPng, svgBytes, node.NodeId)));
                    if (frame is null) cursorY += h + 28;
                    continue;
                }

                var bx = frame?.X ?? 96;
                var by = frame?.Y ?? cursorY;
                var bw = frame?.Width ?? 1728;
                var bh = frame?.Height ?? 110;
                nodes.Add(new CanvasNodeInput(
                    Name: node.NodeId,
                    Kind: CanvasNodeKind.ShapeText,
                    X: bx, Y: by, Width: bw, Height: bh,
                    PlaceholderType: frame is null ? "body" : null,
                    PlaceholderIndex: frame is null ? 1u : null,
                    FillHex: frame is not null ? "1E293B" : null,
                    Paragraphs: [new CanvasParagraph([new CanvasTextRun(OpenXmlPptxWriter.StripInlineMarkdown(node.MarkdownText), FontSizePx: 28)])]));
                if (frame is null) cursorY += bh + 20;
            }
        }

        Visit(visibleNodes, null);
    }
}
