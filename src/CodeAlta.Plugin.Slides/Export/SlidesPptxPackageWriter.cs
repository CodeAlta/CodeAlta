using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Slides.Markdown;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>
/// Pure C# OpenXML (<c>.pptx</c>) package writer built directly on <see cref="ZipArchive"/> and <see cref="XmlWriter"/>
/// (zero reflection, NativeAOT-compatible). Emits PresentationML shapes (<c>p:sp/p:txBody</c>), DrawingML tables
/// (<c>a:tbl</c> with <c>a:tc/a:txBody</c>), pictures with PNG fallback and <c>asvg:svgBlip</c> vector extensions,
/// slide masters, placeholder layouts, and opt-in notes slides.
/// </summary>
public sealed class SlidesPptxPackageWriter
{
    /// <summary>Unified logical-pixel-to-EMU scale: 1920x1080 maps to 12,192,000 x 6,858,000 EMU (13.333" x 7.5").</summary>
    public const long EmuPerLogicalPixel = 6350;

    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string NsCt = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string NsAsvg = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
    private const string NsCp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private const string NsDc = "http://purl.org/dc/elements/1.1/";
    private const string NsEp = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    private const string SvgBlipExtUri = "{96DAC541-7B7A-43D3-8B79-37D633B846F1}";

    private const string RelTypeOfficeDoc = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string RelTypeCoreProps = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const string RelTypeExtProps = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties";
    private const string RelTypeSlideMaster = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster";
    private const string RelTypeNotesMaster = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesMaster";
    private const string RelTypeSlideLayout = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout";
    private const string RelTypeSlide = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide";
    private const string RelTypeNotesSlide = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide";
    private const string RelTypeTheme = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme";
    private const string RelTypePresProps = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/presProps";
    private const string RelTypeViewProps = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/viewProps";
    private const string RelTypeTableStyles = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/tableStyles";
    private const string RelTypeImage = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image";
    private const string RelTypeHyperlink = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";
    private const string TableStyleNoGridGuid = "{2D5ABB26-0587-4C30-8999-92F81FD0307C}";

    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
    };

    /// <summary>
    /// Converts a parsed <see cref="SlideDocumentAst"/> and optional per-slide browser measurements into a
    /// <see cref="SlidesPptxDeckInput"/>. Null measurements trigger the deterministic AST structural fallback.
    /// </summary>
    public static SlidesPptxDeckInput MapFromAstAndMeasurements(
        SlideDocumentAst ast,
        IReadOnlyList<MeasuredDocumentLayout?> measuredSlides,
        SlidesPptxOptions options,
        byte[]? fallbackPngPlaceholder = null,
        SlidesPptxThemePalette? themePalette = null)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(measuredSlides);
        ArgumentNullException.ThrowIfNull(options);

        var losses = new List<ArtifactProblem>();
        var layouts = BuildDefaultLayouts();
        var slides = new List<SlidesPptxSlideInput>();
        var pngFallback = fallbackPngPlaceholder ?? MinimalTransparentPng;

        for (var i = 0; i < ast.Segments.Count; i++)
        {
            var seg = ast.Segments[i];
            if (seg.Header.Skip && !options.IncludeSkipped)
                continue;

            var layoutId = ResolveLayoutId(seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout, layouts);
            var measured = i < measuredSlides.Count ? measuredSlides[i] : null;
            var nodes = new List<SlidesPptxNodeInput>();

            if (options.Profile == SlidesExportProfile.VisualCopy)
            {
                if (measured?.FullSlidePngBytes is not { Length: > 0 } fullPng)
                    throw new ArtifactOperationException("pptx.browserRequired", "Visual Copy export requires a Chromium full-slide PNG capture.");

                nodes.Add(new SlidesPptxNodeInput(
                    Name: $"Slide {seg.SlideId} Visual Copy",
                    Kind: SlidesPptxNodeKind.Picture,
                    X: 0,
                    Y: 0,
                    Width: ast.Frontmatter.Canvas.Width,
                    Height: ast.Frontmatter.Canvas.Height,
                    Image: new SlidesPptxImageInput(fullPng, null, seg.SlideId)));
            }
            else if (measured is not null)
            {
                MapMeasuredSlide(seg, measured, nodes, losses, pngFallback);
            }
            else
            {
                losses.Add(new ArtifactProblem(
                    "pptx.structuralFallback",
                    $"Slide `{seg.SlideId}` exported using pure-C# AST structural layout because no browser measurement was supplied.",
                    seg.SourceFile));

                MapStructuralFallbackSlide(seg, ast.Frontmatter, nodes, losses, pngFallback);
            }

            var resolvedPalette = themePalette ?? new SlidesPptxThemePalette();
            var slideDefaultDark = seg.Header.Mode is { Length: > 0 } segMode
                ? !string.Equals(segMode, "light", StringComparison.OrdinalIgnoreCase)
                : resolvedPalette.IsDark;

            // Map visible `::: chart` nodes (resolved layout slots + frames ONLY; never unmapped hidden slots!) to native OOXML charts!
            if (options.Profile != SlidesExportProfile.VisualCopy)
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

                var (chartRecipe, _) = CodeAlta.Plugin.Slides.Compile.SlideLayoutRecipes.Resolve(seg.Header.Layout ?? ast.Frontmatter.Defaults.Layout, ast.Frontmatter);
                var chartAssign = CodeAlta.Plugin.Slides.Compile.SlideLayoutRecipes.Assign(chartRecipe, seg.Nodes);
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
                            var parsedChart = CodeAlta.Plugin.Slides.Compile.SlidesChartRenderer.TryParse(n, chartDiags);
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
                                var (axisMin, axisMax, axisTicks) = CodeAlta.Plugin.Slides.Compile.SlidesChartRenderer.ComputeSignedDomain(parsedChart);
                                double? majorUnit = axisTicks.Count >= 2 ? Math.Abs(axisTicks[1] - axisTicks[0]) : null;
                                SlidesPptxChartStyle chartStyle;
                                if (measuredChartStyles.TryGetValue(n.NodeId, out var mcs))
                                {
                                    chartStyle = new SlidesPptxChartStyle(
                                        TextColorHex: CleanHex(mcs.TextColorHex, slideDefaultDark ? "F8FAFC" : "0F172A"),
                                        MutedColorHex: CleanHex(mcs.MutedColorHex, slideDefaultDark ? "94A3B8" : "475569"),
                                        GridlineColorHex: CleanHex(mcs.GridlineColorHex, slideDefaultDark ? "F8FAFC" : "0F172A"),
                                        GridlineAlpha: mcs.GridlineAlpha,
                                        FontFamily: string.IsNullOrWhiteSpace(mcs.FontFamily) ? resolvedPalette.BodyFont : mcs.FontFamily,
                                        SeriesColorsHex: mcs.SeriesColorsHex.Count > 0 ? mcs.SeriesColorsHex.Select(static c => CleanHex(c, "38BDF8")).ToList() : null,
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
                                    chartStyle = new SlidesPptxChartStyle(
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

                                var chartInput = new SlidesPptxChartInput(
                                    parsedChart.ChartType,
                                    parsedChart.Title,
                                    parsedChart.Categories,
                                    [.. parsedChart.Series.Select(static s => new SlidesPptxChartSeriesInput(s.Name, s.Values))],
                                    chartStyle);
                                var chartNode = new SlidesPptxNodeInput(
                                    Name: n.NodeId,
                                    Kind: SlidesPptxNodeKind.Chart,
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

            // Attach AST Step and MatchKey metadata onto emitted PPTX nodes.
            // Own MatchKeys are preserved verbatim (so explicit duplicate match keys on sibling AST nodes are still rejected);
            // inherited container MatchKeys (e.g. a multi-paragraph ::: frame {match=...}) are claimed at most once per owner
            // so child paragraphs do not create duplicate !!<match> names that downgrade PowerPoint Morph to fade.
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

            // If this slide has a shader background and we are in Editable mode without a captured background/shader island, emit its static poster/fallback behind content.
            if (options.Profile != SlidesExportProfile.VisualCopy && measured?.BackgroundImagePngBytes is null)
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

                    nodes.Insert(0, new SlidesPptxNodeInput(
                        Name: shaderNode.NodeId,
                        Kind: SlidesPptxNodeKind.Picture,
                        X: 0,
                        Y: 0,
                        Width: ast.Frontmatter.Canvas.Width,
                        Height: ast.Frontmatter.Canvas.Height,
                        Image: new SlidesPptxImageInput(shaderImg ?? pngFallback, null, $"Shader background ({shaderNode.Shader?.Preset ?? "aurora"})")));
                }
            }

            if (options.Profile != SlidesExportProfile.VisualCopy && measured?.BackgroundImagePngBytes is { Length: > 0 })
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

            slides.Add(new SlidesPptxSlideInput(
                SlideId: seg.SlideId,
                LayoutId: layoutId,
                Skipped: seg.Header.Skip,
                BackgroundHex: measured?.BackgroundHex ?? fallbackBgHex,
                Nodes: nodes,
                NotesText: notes,
                Transition: seg.Header.Transition ?? ast.Frontmatter.Defaults.Transition,
                BackgroundGradient: ConvertGradient(measured?.BackgroundGradient),
                BackgroundImagePng: measured?.BackgroundImagePngBytes,
                IsDark: measured?.IsDark ?? slideDefaultDark));
        }

        if (options.Profile == SlidesExportProfile.StrictEditable && losses.Count > 0)
        {
            throw new ArtifactOperationException(
                "pptx.strictRefused",
                $"Strict Editable export refused: {losses.Count} object(s) required fallback ({losses[0].Message}).");
        }

        return new SlidesPptxDeckInput(
            Title: ast.Frontmatter.Title ?? "Presentation",
            CanvasWidthPx: ast.Frontmatter.Canvas.Width,
            CanvasHeightPx: ast.Frontmatter.Canvas.Height,
            Theme: themePalette ?? new SlidesPptxThemePalette(),
            MasterFooter: ast.Frontmatter.Chrome.Footer,
            ShowSlideNumbers: ast.Frontmatter.Chrome.Number,
            Layouts: layouts,
            Slides: slides,
            PreflightLosses: losses,
            Lang: NormalizeLanguageTag(ast.Frontmatter.Lang));
    }

    /// <summary>Writes a complete, OOXML-compliant <c>.pptx</c> archive into <paramref name="output"/>.</summary>
    public ValueTask<IReadOnlyList<ArtifactProblem>> WriteAsync(
        SlidesPptxDeckInput deck,
        SlidesPptxOptions options,
        Stream output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deck);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        if (options.Profile == SlidesExportProfile.StrictEditable && deck.PreflightLosses.Count > 0)
        {
            throw new ArtifactOperationException(
                "pptx.strictRefused",
                $"Strict Editable export refused before writing output: {deck.PreflightLosses[0].Message}");
        }

        var rawVisibleSlides = deck.Slides.Where(s => options.IncludeSkipped || !s.Skipped).ToList();
        var runtimeLosses = new List<ArtifactProblem>(deck.PreflightLosses);

        // Optional handout mode: expand each slide with click-build steps into 1 static slide per build step (0..maxStep).
        var visibleSlides = new List<SlidesPptxSlideInput>(rawVisibleSlides.Count);
        if (options.OneSlidePerBuildStep)
        {
            foreach (var s in rawVisibleSlides)
            {
                var maxStep = s.Nodes.Count > 0 ? s.Nodes.Max(static n => n.Step ?? 0) : 0;
                if (maxStep <= 0)
                {
                    visibleSlides.Add(s);
                    continue;
                }
                for (var k = 0; k <= maxStep; k++)
                {
                    var stepNodes = s.Nodes
                        .Where(n => (n.Step ?? 0) <= k)
                        .Select(static n => n with { Step = null })
                        .ToList();
                    visibleSlides.Add(s with
                    {
                        SlideId = k == 0 ? s.SlideId : $"{s.SlideId}-step-{k}",
                        Nodes = stepNodes,
                        Transition = k == 0 ? s.Transition : "none",
                    });
                }
            }
        }
        else
        {
            visibleSlides.AddRange(rawVisibleSlides);
        }

        // Validate Magic Move pairs across adjacent exported slides: only emit !!<match> on unique, type-compatible pairs;
        // downgrade invalid, ambiguous, or incompatible Magic Move transitions cleanly to fade with an explicit loss receipt.
        var approvedMorphPairsBySlide = new HashSet<string>[visibleSlides.Count];
        for (var i = 0; i < visibleSlides.Count; i++) approvedMorphPairsBySlide[i] = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < visibleSlides.Count; i++)
        {
            var curr = visibleSlides[i];
            if (!string.Equals(curr.Transition, "magic", StringComparison.OrdinalIgnoreCase)) continue;
            if (i == 0)
            {
                visibleSlides[i] = curr with { Transition = "fade" };
                runtimeLosses.Add(new ArtifactProblem(
                    "slides.pptx.magicMoveFallback",
                    $"Slide `{curr.SlideId}` is the first exported slide and cannot Morph; downgraded to fade.",
                    "deck.md"));
                continue;
            }

            var prev = visibleSlides[i - 1];
            var prevByKey = prev.Nodes
                .Where(static n => !string.IsNullOrWhiteSpace(n.MatchKey))
                .GroupBy(static n => n.MatchKey!, StringComparer.Ordinal)
                .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);
            var currByKey = curr.Nodes
                .Where(static n => !string.IsNullOrWhiteSpace(n.MatchKey))
                .GroupBy(static n => n.MatchKey!, StringComparer.Ordinal)
                .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);

            var validKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, currNodes) in currByKey)
            {
                if (currNodes.Count != 1) continue;
                if (!prevByKey.TryGetValue(key, out var prevNodes) || prevNodes.Count != 1) continue;
                if (prevNodes[0].Kind != currNodes[0].Kind) continue;
                validKeys.Add(key);
            }

            if (validKeys.Count == 0)
            {
                visibleSlides[i] = curr with { Transition = "fade" };
                runtimeLosses.Add(new ArtifactProblem(
                    "slides.pptx.magicMoveFallback",
                    $"Slide `{curr.SlideId}` Magic Move had no unique type-compatible matched objects on preceding slide `{prev.SlideId}`; downgraded to fade.",
                    "deck.md"));
            }
            else
            {
                foreach (var k in validKeys)
                {
                    approvedMorphPairsBySlide[i - 1].Add(k);
                    approvedMorphPairsBySlide[i].Add(k);
                }
            }
        }

        // Strip MatchKey from any node not participating in an approved unique Morph pair so duplicate/invalid !! names are never emitted.
        for (var i = 0; i < visibleSlides.Count; i++)
        {
            var approved = approvedMorphPairsBySlide[i];
            var s = visibleSlides[i];
            var sanitizedNodes = s.Nodes.Select(n => !string.IsNullOrWhiteSpace(n.MatchKey) && !approved.Contains(n.MatchKey!) ? n with { MatchKey = null } : n).ToList();
            visibleSlides[i] = s with { Nodes = sanitizedNodes };
        }
        var layouts = deck.Layouts.Count > 0 ? deck.Layouts : BuildDefaultLayouts();
        var layoutIndexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < layouts.Count; i++) layoutIndexById[layouts[i].Id] = i + 1;

        var hasAnyNotes = options.IncludeNotes && visibleSlides.Any(static s => !string.IsNullOrWhiteSpace(s.NotesText));
        var mediaFiles = new List<(string Path, byte[] Bytes)>();
        var mediaByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        var chartParts = new List<(int ChartNum, SlidesPptxChartInput Chart)>();
        var slideMediaRels = new Dictionary<int, List<(string RelId, string RelType, string Target, bool External)>>();
        var slideBgRelMap = new Dictionary<int, string>();
        var slideHyperlinkMap = new Dictionary<(int SlideIdx, string Url), string>();
        var slideNotesIndices = new HashSet<int>();

        // Pre-allocate deduplicated media, chart, background, and external hyperlink relationships deterministically.
        var mediaSeq = 0;
        var chartSeq = 0;
        var nodeMediaMap = new Dictionary<(int SlideIdx, int NodeIdx), (string PngRelId, string? SvgRelId)>();
        var nodeChartMap = new Dictionary<(int SlideIdx, int NodeIdx), string>();

        string RegisterMedia(byte[] bytes, string ext)
        {
            var hashKey = ext + ":" + Convert.ToHexString(SHA256.HashData(bytes));
            if (mediaByHash.TryGetValue(hashKey, out var existing))
                return existing;
            var fileName = $"image{++mediaSeq}.{ext}";
            mediaFiles.Add(($"ppt/media/{fileName}", bytes));
            mediaByHash[hashKey] = fileName;
            return fileName;
        }

        for (var sIdx = 0; sIdx < visibleSlides.Count; sIdx++)
        {
            var slide = visibleSlides[sIdx];
            var rels = new List<(string RelId, string RelType, string Target, bool External)>();
            var nextRelNum = 2; // rId1 is always slideLayout; notesSlide takes next if present
            if (options.IncludeNotes && !string.IsNullOrWhiteSpace(slide.NotesText))
            {
                slideNotesIndices.Add(sIdx);
                nextRelNum++;
            }

            if (slide.BackgroundImagePng is { Length: > 0 } bgPng)
            {
                var bgName = RegisterMedia(bgPng, "png");
                var bgRelId = $"rId{nextRelNum++}";
                rels.Add((bgRelId, RelTypeImage, $"../media/{bgName}", false));
                slideBgRelMap[sIdx] = bgRelId;
            }

            void CollectLinks(IReadOnlyList<SlidesPptxParagraph>? paragraphs)
            {
                if (paragraphs is null) return;
                foreach (var p in paragraphs)
                {
                    foreach (var run in p.Runs)
                    {
                        if (!IsExternalHyperlink(run.Href)) continue;
                        var url = run.Href!.Trim();
                        if (!slideHyperlinkMap.ContainsKey((sIdx, url)))
                        {
                            var hRelId = $"rId{nextRelNum++}";
                            slideHyperlinkMap[(sIdx, url)] = hRelId;
                            rels.Add((hRelId, RelTypeHyperlink, url, true));
                        }
                    }
                }
            }

            for (var nIdx = 0; nIdx < slide.Nodes.Count; nIdx++)
            {
                var node = slide.Nodes[nIdx];
                CollectLinks(node.Paragraphs);
                if (node.TableCells is { Count: > 0 } tCells)
                {
                    foreach (var cell in tCells) CollectLinks(cell.Paragraphs);
                }

                if (node.Kind == SlidesPptxNodeKind.Chart && node.Chart is not null)
                {
                    var chartNum = ++chartSeq;
                    var chartRelId = $"rId{nextRelNum++}";
                    chartParts.Add((chartNum, node.Chart));
                    rels.Add((chartRelId, SlidesPptxChartWriter.RelTypeChart, $"../charts/chart{chartNum}.xml", false));
                    nodeChartMap[(sIdx, nIdx)] = chartRelId;
                    continue;
                }

                if (node.Kind != SlidesPptxNodeKind.Picture || node.Image is null) continue;

                var pngName = RegisterMedia(node.Image.PngFallbackBytes, "png");
                var pngRelId = $"rId{nextRelNum++}";
                rels.Add((pngRelId, RelTypeImage, $"../media/{pngName}", false));

                string? svgRelId = null;
                if (node.Image.SvgBytes is { Length: > 0 } svgBytes)
                {
                    var svgName = RegisterMedia(svgBytes, "svg");
                    svgRelId = $"rId{nextRelNum++}";
                    rels.Add((svgRelId, RelTypeImage, $"../media/{svgName}", false));
                }

                nodeMediaMap[(sIdx, nIdx)] = (pngRelId, svgRelId);
            }

            slideMediaRels[sIdx] = rels;
        }

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteXmlEntry(zip, "[Content_Types].xml", w => WriteContentTypes(w, layouts.Count, visibleSlides.Count, hasAnyNotes, slideNotesIndices, chartParts.Count));
            WriteXmlEntry(zip, "_rels/.rels", WriteRootRels);
            WriteXmlEntry(zip, "docProps/core.xml", w => WriteCoreProps(w, deck.Title));
            WriteXmlEntry(zip, "docProps/app.xml", w => WriteAppProps(w, visibleSlides.Count));
            WriteXmlEntry(zip, "ppt/presentation.xml", w => WritePresentation(w, deck, visibleSlides.Count, hasAnyNotes));
            WriteXmlEntry(zip, "ppt/_rels/presentation.xml.rels", w => WritePresentationRels(w, visibleSlides.Count, hasAnyNotes));
            WriteXmlEntry(zip, "ppt/presProps.xml", WritePresProps);
            WriteXmlEntry(zip, "ppt/viewProps.xml", WriteViewProps);
            WriteXmlEntry(zip, "ppt/tableStyles.xml", WriteTableStyles);
            WriteXmlEntry(zip, "ppt/theme/theme1.xml", w => WriteTheme(w, deck.Theme));
            WriteXmlEntry(zip, "ppt/slideMasters/slideMaster1.xml", w => WriteSlideMaster(w, deck, layouts.Count));
            WriteXmlEntry(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", w => WriteSlideMasterRels(w, layouts.Count));

            for (var l = 0; l < layouts.Count; l++)
            {
                var layout = layouts[l];
                var layoutNum = l + 1;
                WriteXmlEntry(zip, $"ppt/slideLayouts/slideLayout{layoutNum}.xml", w => WriteSlideLayout(w, layout));
                WriteXmlEntry(zip, $"ppt/slideLayouts/_rels/slideLayout{layoutNum}.xml.rels", WriteSlideLayoutRels);
            }

            if (hasAnyNotes)
            {
                // PowerPoint requires notesMaster1.xml to reference its own distinct theme part (theme2.xml),
                // never the same theme1.xml part referenced by slideMaster1.xml.
                WriteXmlEntry(zip, "ppt/theme/theme2.xml", w => WriteTheme(w, deck.Theme));
                WriteXmlEntry(zip, "ppt/notesMasters/notesMaster1.xml", WriteNotesMaster);
                WriteXmlEntry(zip, "ppt/notesMasters/_rels/notesMaster1.xml.rels", WriteNotesMasterRels);
            }

            for (var sIdx = 0; sIdx < visibleSlides.Count; sIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slide = visibleSlides[sIdx];
                var slideNum = sIdx + 1;
                var layoutNum = layoutIndexById.TryGetValue(slide.LayoutId, out var li) ? li : 1;
                var hasNotes = slideNotesIndices.Contains(sIdx);

                WriteXmlEntry(zip, $"ppt/slides/slide{slideNum}.xml", w => WriteSlide(w, deck, slide, sIdx, slideBgRelMap.GetValueOrDefault(sIdx), nodeMediaMap, nodeChartMap, slideHyperlinkMap, options));
                WriteXmlEntry(zip, $"ppt/slides/_rels/slide{slideNum}.xml.rels", w => WriteSlideRels(w, layoutNum, hasNotes ? slideNum : null, slideMediaRels[sIdx]));

                if (hasNotes)
                {
                    WriteXmlEntry(zip, $"ppt/notesSlides/notesSlide{slideNum}.xml", w => WriteNotesSlide(w, slide.NotesText!));
                    WriteXmlEntry(zip, $"ppt/notesSlides/_rels/notesSlide{slideNum}.xml.rels", w => WriteNotesSlideRels(w, slideNum));
                }
            }

            foreach (var (chartNum, chartInput) in chartParts)
            {
                WriteXmlEntry(zip, $"ppt/charts/chart{chartNum}.xml", w => SlidesPptxChartWriter.WriteChartXml(w, chartInput));
                WriteXmlEntry(zip, $"ppt/charts/_rels/chart{chartNum}.xml.rels", w => SlidesPptxChartWriter.WriteChartRels(w, chartNum));
                var xlsxBytes = SlidesPptxChartWriter.BuildEmbeddedWorkbookBytes(chartInput);
                var xlsxEntry = zip.CreateEntry($"ppt/embeddings/Microsoft_Excel_Worksheet{chartNum}.xlsx", CompressionLevel.Optimal);
                using var xs = xlsxEntry.Open();
                xs.Write(xlsxBytes, 0, xlsxBytes.Length);
            }

            foreach (var (path, bytes) in mediaFiles)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                using var s = entry.Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }

        return new(runtimeLosses);
    }

    private static void MapMeasuredSlide(
        SlideSegmentAst seg,
        MeasuredDocumentLayout measured,
        List<SlidesPptxNodeInput> nodes,
        List<ArtifactProblem> losses,
        byte[] fallbackPng)
    {
        var capturesById = measured.IslandCaptures.ToDictionary(c => c.CaptureId, StringComparer.Ordinal);
        var shapeSeq = 0;
        var hasTitlePlaceholder = false;

        foreach (var el in measured.Elements)
        {
            var fallbackName = el.ElementId ?? $"{el.TagName}-{++shapeSeq}";
            var name = !string.IsNullOrWhiteSpace(el.ElementId)
                ? el.ElementId!
                : el.DataAttributes.TryGetValue("data-alta-owner-id", out var ownerId) && !string.IsNullOrWhiteSpace(ownerId)
                    ? ownerId
                    : fallbackName;
            int? measuredStep = el.DataAttributes.TryGetValue("data-step", out var dsRaw)
                && int.TryParse(dsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dsVal) && dsVal > 0
                ? dsVal : null;
            string? measuredMatch = el.DataAttributes.TryGetValue("data-match", out var dmRaw) && !string.IsNullOrWhiteSpace(dmRaw)
                ? dmRaw.Trim() : null;

            if (string.Equals(el.TagName, "chart", StringComparison.OrdinalIgnoreCase))
            {
                // Placeholder bounds carrier replaced by native OOXML chart in MapFromAstAndMeasurements.
                nodes.Add(new SlidesPptxNodeInput(
                    Name: name,
                    Kind: SlidesPptxNodeKind.ShapeText,
                    X: el.Bounds.X,
                    Y: el.Bounds.Y,
                    Width: el.Bounds.Width,
                    Height: el.Bounds.Height,
                    Step: measuredStep,
                    MatchKey: measuredMatch));
                continue;
            }

            if (el.MarkedAsCaptureIsland)
            {
                if (el.CaptureId is null || !capturesById.TryGetValue(el.CaptureId, out var cap))
                {
                    losses.Add(new ArtifactProblem(
                        "pptx.missingIslandCapture",
                        $"Slide `{seg.SlideId}` island `{name}` could not be captured cleanly by the browser.",
                        seg.SourceFile));
                    continue;
                }

                // For animated SVGs, emit ONLY the exact browser-captured 2x PNG still at the target phase so
                // SVG-capable viewers never contradict the PNG by resetting SMIL/CSS animations to t=0.
                // For static SVGs, emit BOTH the sanitized static SVG (asvg:svgBlip) and the captured 2x PNG fallback.
                byte[]? svgBytes = null;
                var isAnimatedSvg = !string.IsNullOrWhiteSpace(el.InlineSvgMarkup) && HasSvgAnimation(el.InlineSvgMarkup);
                if (!string.IsNullOrWhiteSpace(el.InlineSvgMarkup) && !isAnimatedSvg)
                {
                    svgBytes = SanitizeStaticSvgBytes(el.InlineSvgMarkup);
                }

                losses.Add(new ArtifactProblem(
                    isAnimatedSvg ? "pptx.animatedSvgStill" : "pptx.islandFallback",
                    $"Slide `{seg.SlideId}` object `{name}` exported as {(svgBytes is not null ? "sanitized static SVG + 2x PNG still" : "2x PNG still")} (browser-measured island).",
                    seg.SourceFile));

                nodes.Add(new SlidesPptxNodeInput(
                    Name: name,
                    Kind: SlidesPptxNodeKind.Picture,
                    X: cap.Bounds.X,
                    Y: cap.Bounds.Y,
                    Width: cap.Bounds.Width,
                    Height: cap.Bounds.Height,
                    Image: new SlidesPptxImageInput(cap.PngBytes, svgBytes, el.AltText ?? name),
                    Step: measuredStep,
                    MatchKey: measuredMatch,
                    Opacity: el.Opacity));
                continue;
            }

            if (el.TableCells is { Count: > 0 } cells)
            {
                var pptCells = cells.Select(c => new SlidesPptxTableCell(
                    c.Row,
                    c.Column,
                    c.IsHeader,
                    ConvertParagraphs(c.Paragraphs),
                    c.FillHex,
                    c.BorderColorHex,
                    RowSpan: Math.Max(1, c.RowSpan),
                    ColSpan: Math.Max(1, c.ColSpan),
                    FillAlpha: c.FillAlpha,
                    Padding: ConvertInsets(c.Padding),
                    VerticalAlign: c.VerticalAlign,
                    BorderTop: ConvertBorderSide(c.BorderTop),
                    BorderRight: ConvertBorderSide(c.BorderRight),
                    BorderBottom: ConvertBorderSide(c.BorderBottom),
                    BorderLeft: ConvertBorderSide(c.BorderLeft))).ToList();

                nodes.Add(new SlidesPptxNodeInput(
                    Name: name,
                    Kind: SlidesPptxNodeKind.Table,
                    X: el.Bounds.X,
                    Y: el.Bounds.Y,
                    Width: el.Bounds.Width,
                    Height: el.Bounds.Height,
                    TableCells: pptCells,
                    ColumnWidthsPx: el.ColumnWidthsPx,
                    RowHeightsPx: el.RowHeightsPx,
                    Step: measuredStep,
                    MatchKey: measuredMatch,
                    Opacity: el.Opacity));
                continue;
            }

            if (string.Equals(el.TagName, "img", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(el.ImageSrc))
            {
                if (TryDecodeImageDataUri(el.ImageSrc, fallbackPng, out var imgInput))
                {
                    byte[]? pairedSvg = imgInput.SvgBytes;
                    if (pairedSvg is null && !string.IsNullOrWhiteSpace(el.InlineSvgMarkup) && !HasSvgAnimation(el.InlineSvgMarkup))
                    {
                        pairedSvg = SanitizeStaticSvgBytes(el.InlineSvgMarkup);
                    }

                    nodes.Add(new SlidesPptxNodeInput(
                        Name: name,
                        Kind: SlidesPptxNodeKind.Picture,
                        X: el.Bounds.X,
                        Y: el.Bounds.Y,
                        Width: el.Bounds.Width,
                        Height: el.Bounds.Height,
                        FillHex: el.FillHex,
                        StrokeHex: el.StrokeHex,
                        StrokeWidthPx: el.StrokeWidthPx,
                        CornerRadiusPx: el.CornerRadiusPx,
                        RotationDeg: el.RotationDeg,
                        Image: imgInput with
                        {
                            SvgBytes = pairedSvg,
                            AltText = el.AltText ?? name,
                            NaturalWidth = el.NaturalWidth,
                            NaturalHeight = el.NaturalHeight,
                            ObjectFit = el.ObjectFit,
                            ObjectPositionX = el.ObjectPositionX,
                            ObjectPositionY = el.ObjectPositionY,
                        },
                        Step: measuredStep,
                        MatchKey: measuredMatch,
                        FillAlpha: el.FillAlpha,
                        StrokeAlpha: el.StrokeAlpha,
                        Opacity: el.Opacity,
                        Shadow: ConvertShadow(el.Shadow),
                        IsEllipse: el.IsEllipse));
                }
                else
                {
                    losses.Add(new ArtifactProblem(
                        "pptx.unresolvedImage",
                        $"Slide `{seg.SlideId}` image `{name}` could not be embedded (unsupported or non-inlined source).",
                        seg.SourceFile));
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(el.InlineSvgMarkup))
            {
                var svgBytes = SanitizeStaticSvgBytes(el.InlineSvgMarkup);
                if (svgBytes is null)
                {
                    losses.Add(new ArtifactProblem(
                        "pptx.invalidSvg",
                        $"Slide `{seg.SlideId}` inline SVG `{name}` could not be sanitized.",
                        seg.SourceFile));
                    continue;
                }

                nodes.Add(new SlidesPptxNodeInput(
                    Name: name,
                    Kind: SlidesPptxNodeKind.Picture,
                    X: el.Bounds.X,
                    Y: el.Bounds.Y,
                    Width: el.Bounds.Width,
                    Height: el.Bounds.Height,
                    Image: new SlidesPptxImageInput(fallbackPng, svgBytes, el.AltText ?? name),
                    Step: measuredStep,
                    MatchKey: measuredMatch,
                    Opacity: el.Opacity));
                continue;
            }

            var hasBoxPaint = !string.IsNullOrWhiteSpace(el.FillHex) || el.FillGradient is not null || (!string.IsNullOrWhiteSpace(el.StrokeHex) && el.StrokeWidthPx > 0);
            var isTitle = !hasTitlePlaceholder && !hasBoxPaint && string.Equals(el.TagName, "h1", StringComparison.OrdinalIgnoreCase);
            if (isTitle) hasTitlePlaceholder = true;

            var convertedParas = el.Paragraphs is { Count: > 0 } ? ConvertParagraphs(el.Paragraphs) : null;
            var boxX = el.Bounds.X;
            var boxW = el.Bounds.Width;

            // Add modest width slack on the non-anchored side for unfilled wrapped paragraphs so minor font-metric drift
            // between Chromium DirectWrite and PowerPoint never forces a stray extra line break.
            if (!hasBoxPaint && !el.NoWrap && convertedParas is { Count: > 0 })
            {
                var slack = Math.Clamp(boxW * 0.035, 8.0, 28.0);
                var align = convertedParas[0].Align.ToLowerInvariant();
                if (align is "center")
                {
                    boxX -= slack * 0.5;
                    boxW += slack;
                }
                else if (align is "right" or "end")
                {
                    boxX -= slack;
                    boxW += slack;
                }
                else
                {
                    boxW += slack;
                }
            }

            nodes.Add(new SlidesPptxNodeInput(
                Name: name,
                Kind: SlidesPptxNodeKind.ShapeText,
                X: boxX,
                Y: el.Bounds.Y,
                Width: boxW,
                Height: el.Bounds.Height,
                PlaceholderType: isTitle ? "title" : null,
                FillHex: el.FillHex,
                StrokeHex: el.StrokeHex,
                StrokeWidthPx: el.StrokeWidthPx,
                CornerRadiusPx: el.CornerRadiusPx,
                RotationDeg: el.RotationDeg,
                Paragraphs: convertedParas,
                Step: measuredStep,
                MatchKey: measuredMatch,
                FillAlpha: el.FillAlpha,
                FillGradient: ConvertGradient(el.FillGradient),
                StrokeAlpha: el.StrokeAlpha,
                Opacity: el.Opacity,
                Shadow: ConvertShadow(el.Shadow),
                TextInsets: ConvertInsets(el.TextInsets),
                VerticalAnchor: el.VerticalAnchor,
                NoWrap: el.NoWrap,
                AutoFitText: el.AutoFitText,
                IsEllipse: el.IsEllipse));
        }
    }

    private static void MapStructuralFallbackSlide(
        SlideSegmentAst seg,
        DeckFrontmatter frontmatter,
        List<SlidesPptxNodeInput> nodes,
        List<ArtifactProblem> losses,
        byte[] fallbackPng)
    {
        var cursorY = 96.0;
        var hasTitle = false;

        // Honor layout-recipe slot mapping so unmapped slots hidden in audience HTML never leak into browserless PPTX.
        var (recipe, _) = CodeAlta.Plugin.Slides.Compile.SlideLayoutRecipes.Resolve(seg.Header.Layout ?? frontmatter.Defaults.Layout, frontmatter);
        var assignment = CodeAlta.Plugin.Slides.Compile.SlideLayoutRecipes.Assign(recipe, seg.Nodes);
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
                        nodes.Add(new SlidesPptxNodeInput(
                            node.NodeId, SlidesPptxNodeKind.ShapeText, f.X, f.Y, f.Width, f.Height,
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
                    nodes.Add(new SlidesPptxNodeInput(
                        Name: node.NodeId,
                        Kind: SlidesPptxNodeKind.ShapeText,
                        X: x, Y: y, Width: w, Height: h,
                        PlaceholderType: isTitle ? "title" : null,
                        Paragraphs: [new SlidesPptxParagraph([new SlidesPptxTextRun(StripInlineMarkdown(node.MarkdownText), FontSizePx: isTitle ? 56 : 40, Bold: true)])]));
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
                    var pptCells = cells.Select(c => new SlidesPptxTableCell(
                        c.Row, c.Column, c.IsHeader,
                        [new SlidesPptxParagraph([new SlidesPptxTextRun(StripInlineMarkdown(c.MarkdownText), FontSizePx: 24, Bold: c.IsHeader)])],
                        FillHex: c.IsHeader ? "1E293B" : "0F172A",
                        BorderHex: "334155")).ToList();

                    nodes.Add(new SlidesPptxNodeInput(
                        Name: node.NodeId,
                        Kind: SlidesPptxNodeKind.Table,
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
                    var svgBytes = SanitizeStaticSvgBytes(node.MarkdownText);
                    losses.Add(new ArtifactProblem(
                        "pptx.svgStillFallback",
                        $"Slide `{seg.SlideId}` SVG `{node.NodeId}` exported as sanitized static SVG + PNG fallback.",
                        seg.SourceFile));

                    nodes.Add(new SlidesPptxNodeInput(
                        Name: node.NodeId,
                        Kind: SlidesPptxNodeKind.Picture,
                        X: x, Y: y, Width: w, Height: h,
                        Image: new SlidesPptxImageInput(fallbackPng, svgBytes, node.NodeId)));
                    if (frame is null) cursorY += h + 28;
                    continue;
                }

                var bx = frame?.X ?? 96;
                var by = frame?.Y ?? cursorY;
                var bw = frame?.Width ?? 1728;
                var bh = frame?.Height ?? 110;
                nodes.Add(new SlidesPptxNodeInput(
                    Name: node.NodeId,
                    Kind: SlidesPptxNodeKind.ShapeText,
                    X: bx, Y: by, Width: bw, Height: bh,
                    PlaceholderType: frame is null ? "body" : null,
                    PlaceholderIndex: frame is null ? 1u : null,
                    FillHex: frame is not null ? "1E293B" : null,
                    Paragraphs: [new SlidesPptxParagraph([new SlidesPptxTextRun(StripInlineMarkdown(node.MarkdownText), FontSizePx: 28)])]));
                if (frame is null) cursorY += bh + 20;
            }
        }

        Visit(visibleNodes, null);
    }

    private static List<SlidesPptxParagraph> ConvertParagraphs(IReadOnlyList<MeasuredParagraph> source)
        => source.Select(p => new SlidesPptxParagraph(
            Runs: p.Runs.Select(r => new SlidesPptxTextRun(
                Text: r.Text,
                FontFamily: r.FontFamily,
                FontSizePx: r.FontSizePx,
                Bold: r.FontWeight >= 650,
                Italic: r.Italic,
                Underline: r.Underline,
                Strikethrough: r.Strikethrough,
                ColorHex: CleanHex(r.ColorHex, "F8FAFC"),
                Href: r.Href,
                ColorAlpha: r.ColorAlpha,
                LetterSpacingPx: r.LetterSpacingPx,
                AllCaps: r.AllCaps,
                TextGradient: ConvertGradient(r.TextGradient),
                HighlightHex: r.HighlightHex,
                HighlightAlpha: r.HighlightAlpha,
                LineBreakAfter: r.LineBreakAfter,
                BaselinePercent: r.BaselinePercent)).ToList(),
            Align: p.Align,
            ListKind: p.ListKind,
            ListLevel: p.ListLevel,
            LineHeightPx: p.LineHeightPx > 0 ? p.LineHeightPx : null,
            SpaceBeforePx: p.SpaceBeforePx,
            SpaceAfterPx: p.SpaceAfterPx,
            MarginLeftPx: p.MarginLeftPx,
            IndentPx: p.IndentPx,
            BulletColorHex: p.BulletColorHex,
            OrderedStartAt: p.OrderedStartAt)).ToList();

    private static SlidesPptxLinearGradient? ConvertGradient(MeasuredLinearGradient? g)
        => g is not null && g.Stops.Count >= 2
            ? new SlidesPptxLinearGradient(g.AngleDeg, [.. g.Stops.Select(static s => new SlidesPptxGradientStop(s.Position, CleanHex(s.ColorHex, "000000"), s.Alpha))])
            : null;

    private static SlidesPptxShadow? ConvertShadow(MeasuredShadow? s)
        => s is not null ? new SlidesPptxShadow(s.OffsetXPx, s.OffsetYPx, s.BlurPx, CleanHex(s.ColorHex, "000000"), s.Alpha) : null;

    private static SlidesPptxInsets? ConvertInsets(MeasuredInsets? i)
        => i is not null ? new SlidesPptxInsets(i.LeftPx, i.TopPx, i.RightPx, i.BottomPx) : null;

    private static SlidesPptxBorderSide? ConvertBorderSide(MeasuredBorderSide? b)
        => b is not null && b.WidthPx > 0.05 ? new SlidesPptxBorderSide(b.WidthPx, CleanHex(b.ColorHex, "334155"), b.Alpha) : null;

    private static List<SlidesPptxLayoutInput> BuildDefaultLayouts() =>
    [
        new("content", "Title and Content", [
            new("Title 1", "title", null, 96, 72, 1728, 120),
            new("Content Placeholder 2", "body", 1, 96, 224, 1728, 760),
        ]),
        new("title", "Title Slide", [
            new("Title 1", "ctrTitle", null, 144, 340, 1632, 180),
            new("Subtitle 2", "subTitle", 1, 144, 540, 1632, 120),
        ]),
        new("two-column", "Two Content", [
            new("Title 1", "title", null, 96, 72, 1728, 120),
            new("Content Placeholder 2", "body", 1, 96, 224, 840, 760),
            new("Content Placeholder 3", "body", 2, 984, 224, 840, 760),
        ]),
        new("blank", "Blank", []),
    ];

    private static string ResolveLayoutId(string? requested, IReadOnlyList<SlidesPptxLayoutInput> layouts)
    {
        if (!string.IsNullOrWhiteSpace(requested) && layouts.Any(l => string.Equals(l.Id, requested, StringComparison.OrdinalIgnoreCase)))
            return requested;
        return layouts[0].Id;
    }

    private static void WriteXmlEntry(ZipArchive zip, string path, Action<XmlWriter> write)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);
        writer.WriteStartDocument(standalone: true);
        write(writer);
        writer.WriteEndDocument();
    }

    private static void WriteContentTypes(XmlWriter w, int layoutCount, int slideCount, bool hasAnyNotes, HashSet<int> slideNotesIndices, int chartCount)
    {
        w.WriteStartElement("Types", NsCt);
        WriteDefaultType(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultType(w, "xml", "application/xml");
        WriteDefaultType(w, "png", "image/png");
        WriteDefaultType(w, "jpeg", "image/jpeg");
        WriteDefaultType(w, "svg", "image/svg+xml");
        if (chartCount > 0)
            WriteDefaultType(w, "xlsx", SlidesPptxChartWriter.ContentTypeXlsx);

        WriteOverrideType(w, "/ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml");
        WriteOverrideType(w, "/ppt/slideMasters/slideMaster1.xml", "application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml");
        for (var i = 1; i <= layoutCount; i++)
            WriteOverrideType(w, $"/ppt/slideLayouts/slideLayout{i}.xml", "application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml");
        for (var i = 1; i <= slideCount; i++)
            WriteOverrideType(w, $"/ppt/slides/slide{i}.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml");
        for (var i = 1; i <= chartCount; i++)
            WriteOverrideType(w, $"/ppt/charts/chart{i}.xml", SlidesPptxChartWriter.ContentTypeChart);
        if (hasAnyNotes)
        {
            WriteOverrideType(w, "/ppt/theme/theme2.xml", "application/vnd.openxmlformats-officedocument.theme+xml");
            WriteOverrideType(w, "/ppt/notesMasters/notesMaster1.xml", "application/vnd.openxmlformats-officedocument.presentationml.notesMaster+xml");
            foreach (var idx in slideNotesIndices.OrderBy(static x => x))
                WriteOverrideType(w, $"/ppt/notesSlides/notesSlide{idx + 1}.xml", "application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml");
        }

        WriteOverrideType(w, "/ppt/theme/theme1.xml", "application/vnd.openxmlformats-officedocument.theme+xml");
        WriteOverrideType(w, "/ppt/presProps.xml", "application/vnd.openxmlformats-officedocument.presentationml.presProps+xml");
        WriteOverrideType(w, "/ppt/viewProps.xml", "application/vnd.openxmlformats-officedocument.presentationml.viewProps+xml");
        WriteOverrideType(w, "/ppt/tableStyles.xml", "application/vnd.openxmlformats-officedocument.presentationml.tableStyles+xml");
        WriteOverrideType(w, "/docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml");
        WriteOverrideType(w, "/docProps/app.xml", "application/vnd.openxmlformats-officedocument.extended-properties+xml");
        w.WriteEndElement();
    }

    private static void WriteDefaultType(XmlWriter w, string ext, string contentType)
    {
        w.WriteStartElement("Default", NsCt);
        w.WriteAttributeString("Extension", ext);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void WriteOverrideType(XmlWriter w, string partName, string contentType)
    {
        w.WriteStartElement("Override", NsCt);
        w.WriteAttributeString("PartName", partName);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void WriteRootRels(XmlWriter w)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeOfficeDoc, "ppt/presentation.xml");
        WriteRel(w, "rId2", RelTypeCoreProps, "docProps/core.xml");
        WriteRel(w, "rId3", RelTypeExtProps, "docProps/app.xml");
        w.WriteEndElement();
    }

    private static void WriteCoreProps(XmlWriter w, string title)
    {
        w.WriteStartElement("cp", "coreProperties", NsCp);
        w.WriteAttributeString("xmlns", "dc", null, NsDc);
        w.WriteElementString("dc", "title", NsDc, title);
        w.WriteElementString("dc", "creator", NsDc, "CodeAlta");
        w.WriteEndElement();
    }

    private static void WriteAppProps(XmlWriter w, int slideCount)
    {
        w.WriteStartElement("Properties", NsEp);
        w.WriteElementString("Application", NsEp, "CodeAlta Slides");
        w.WriteElementString("Slides", NsEp, slideCount.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
    }

    private static void WritePresentation(XmlWriter w, SlidesPptxDeckInput deck, int slideCount, bool hasAnyNotes)
    {
        w.WriteStartElement("p", "presentation", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);

        w.WriteStartElement("p", "sldMasterIdLst", NsP);
        w.WriteStartElement("p", "sldMasterId", NsP);
        w.WriteAttributeString("id", "2147483648");
        w.WriteAttributeString("r", "id", NsR, "rId1");
        w.WriteEndElement();
        w.WriteEndElement();

        var nextRelId = 2;
        if (hasAnyNotes)
        {
            w.WriteStartElement("p", "notesMasterIdLst", NsP);
            w.WriteStartElement("p", "notesMasterId", NsP);
            w.WriteAttributeString("r", "id", NsR, $"rId{nextRelId++}");
            w.WriteEndElement();
            w.WriteEndElement();
        }

        // presProps, viewProps, tableStyles occupy the next 3 rIds before slides.
        var firstSlideRelId = nextRelId + 3;
        w.WriteStartElement("p", "sldIdLst", NsP);
        for (var i = 0; i < slideCount; i++)
        {
            w.WriteStartElement("p", "sldId", NsP);
            w.WriteAttributeString("id", (256 + i).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("r", "id", NsR, $"rId{firstSlideRelId + i}");
            w.WriteEndElement();
        }
        w.WriteEndElement();

        w.WriteStartElement("p", "sldSz", NsP);
        w.WriteAttributeString("cx", (deck.CanvasWidthPx * EmuPerLogicalPixel).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("cy", (deck.CanvasHeightPx * EmuPerLogicalPixel).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("type", "custom");
        w.WriteEndElement();

        w.WriteStartElement("p", "notesSz", NsP);
        w.WriteAttributeString("cx", "6858000");
        w.WriteAttributeString("cy", "9144000");
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WritePresentationRels(XmlWriter w, int slideCount, bool hasAnyNotes)
    {
        w.WriteStartElement("Relationships", NsRel);
        var rel = 1;
        WriteRel(w, $"rId{rel++}", RelTypeSlideMaster, "slideMasters/slideMaster1.xml");
        if (hasAnyNotes)
            WriteRel(w, $"rId{rel++}", RelTypeNotesMaster, "notesMasters/notesMaster1.xml");
        WriteRel(w, $"rId{rel++}", RelTypePresProps, "presProps.xml");
        WriteRel(w, $"rId{rel++}", RelTypeViewProps, "viewProps.xml");
        WriteRel(w, $"rId{rel++}", RelTypeTableStyles, "tableStyles.xml");
        for (var i = 1; i <= slideCount; i++)
            WriteRel(w, $"rId{rel++}", RelTypeSlide, $"slides/slide{i}.xml");
        w.WriteEndElement();
    }

    private static void WritePresProps(XmlWriter w)
    {
        w.WriteStartElement("p", "presentationPr", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        w.WriteEndElement();
    }

    private static void WriteViewProps(XmlWriter w)
    {
        w.WriteStartElement("p", "viewPr", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        w.WriteEndElement();
    }

    private static void WriteTableStyles(XmlWriter w)
    {
        w.WriteStartElement("a", "tblStyleLst", NsA);
        w.WriteAttributeString("def", "{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}");
        w.WriteEndElement();
    }

    private static void WriteTheme(XmlWriter w, SlidesPptxThemePalette theme)
    {
        w.WriteStartElement("a", "theme", NsA);
        w.WriteAttributeString("name", theme.Name);
        w.WriteStartElement("a", "themeElements", NsA);

        w.WriteStartElement("a", "clrScheme", NsA);
        w.WriteAttributeString("name", theme.Name);
        WriteSchemeColor(w, "dk1", theme.Dark1);
        WriteSchemeColor(w, "lt1", theme.Light1);
        WriteSchemeColor(w, "dk2", theme.Dark2);
        WriteSchemeColor(w, "lt2", theme.Light2);
        WriteSchemeColor(w, "accent1", theme.Accent1);
        WriteSchemeColor(w, "accent2", theme.Accent2);
        WriteSchemeColor(w, "accent3", theme.Accent3);
        WriteSchemeColor(w, "accent4", theme.Accent4);
        WriteSchemeColor(w, "accent5", theme.Accent5);
        WriteSchemeColor(w, "accent6", theme.Accent6);
        WriteSchemeColor(w, "hlink", theme.Hyperlink);
        WriteSchemeColor(w, "folHlink", theme.FollowedHyperlink);
        w.WriteEndElement();

        w.WriteStartElement("a", "fontScheme", NsA);
        w.WriteAttributeString("name", theme.Name);
        WriteFontSet(w, "majorFont", theme.HeadingFont);
        WriteFontSet(w, "minorFont", theme.BodyFont);
        w.WriteEndElement();

        w.WriteStartElement("a", "fmtScheme", NsA);
        w.WriteAttributeString("name", theme.Name);
        w.WriteStartElement("a", "fillStyleLst", NsA);
        WriteSolidSchemeFill(w, "phClr");
        WriteSolidSchemeFill(w, "phClr");
        WriteSolidSchemeFill(w, "phClr");
        w.WriteEndElement();
        w.WriteStartElement("a", "lnStyleLst", NsA);
        WriteBasicLineStyle(w, 9525);
        WriteBasicLineStyle(w, 19050);
        WriteBasicLineStyle(w, 25400);
        w.WriteEndElement();
        w.WriteStartElement("a", "effectStyleLst", NsA);
        for (var i = 0; i < 3; i++)
        {
            w.WriteStartElement("a", "effectStyle", NsA);
            w.WriteStartElement("a", "effectLst", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "bgFillStyleLst", NsA);
        WriteSolidSchemeFill(w, "phClr");
        WriteSolidSchemeFill(w, "phClr");
        WriteSolidSchemeFill(w, "phClr");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteSchemeColor(XmlWriter w, string name, string hex)
    {
        w.WriteStartElement("a", name, NsA);
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(hex, "000000"));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteFontSet(XmlWriter w, string element, string typeface)
    {
        w.WriteStartElement("a", element, NsA);
        w.WriteStartElement("a", "latin", NsA);
        w.WriteAttributeString("typeface", typeface);
        w.WriteEndElement();
        w.WriteStartElement("a", "ea", NsA);
        w.WriteAttributeString("typeface", string.Empty);
        w.WriteEndElement();
        w.WriteStartElement("a", "cs", NsA);
        w.WriteAttributeString("typeface", string.Empty);
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteSolidSchemeFill(XmlWriter w, string val)
    {
        w.WriteStartElement("a", "solidFill", NsA);
        w.WriteStartElement("a", "schemeClr", NsA);
        w.WriteAttributeString("val", val);
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteBasicLineStyle(XmlWriter w, int widthEmu)
    {
        w.WriteStartElement("a", "ln", NsA);
        w.WriteAttributeString("w", widthEmu.ToString(CultureInfo.InvariantCulture));
        WriteSolidSchemeFill(w, "phClr");
        w.WriteEndElement();
    }

    private static void WriteSlideMaster(XmlWriter w, SlidesPptxDeckInput deck, int layoutCount)
    {
        w.WriteStartElement("p", "sldMaster", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);

        w.WriteStartElement("p", "cSld", NsP);
        w.WriteStartElement("p", "bg", NsP);
        w.WriteStartElement("p", "bgPr", NsP);
        WriteSolidRgbFill(w, deck.Theme.IsDark ? deck.Theme.Dark1 : deck.Theme.Light1);
        w.WriteStartElement("a", "effectLst", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "spTree", NsP);
        WriteGroupShapeHeader(w);
        w.WriteEndElement();
        w.WriteEndElement();

        WriteClrMap(w, deck.Theme.IsDark);

        w.WriteStartElement("p", "sldLayoutIdLst", NsP);
        for (var i = 0; i < layoutCount; i++)
        {
            w.WriteStartElement("p", "sldLayoutId", NsP);
            w.WriteAttributeString("id", (2147483649L + i).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("r", "id", NsR, $"rId{i + 1}");
            w.WriteEndElement();
        }
        w.WriteEndElement();

        w.WriteStartElement("p", "txStyles", NsP);
        w.WriteStartElement("p", "titleStyle", NsP);
        w.WriteEndElement();
        w.WriteStartElement("p", "bodyStyle", NsP);
        w.WriteEndElement();
        w.WriteStartElement("p", "otherStyle", NsP);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteSlideMasterRels(XmlWriter w, int layoutCount)
    {
        w.WriteStartElement("Relationships", NsRel);
        for (var i = 1; i <= layoutCount; i++)
            WriteRel(w, $"rId{i}", RelTypeSlideLayout, $"../slideLayouts/slideLayout{i}.xml");
        WriteRel(w, $"rId{layoutCount + 1}", RelTypeTheme, "../theme/theme1.xml");
        w.WriteEndElement();
    }

    private static void WriteSlideLayout(XmlWriter w, SlidesPptxLayoutInput layout)
    {
        w.WriteStartElement("p", "sldLayout", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        w.WriteAttributeString("type", layout.Id == "blank" ? "blank" : "obj");
        w.WriteAttributeString("preserve", "1");

        w.WriteStartElement("p", "cSld", NsP);
        w.WriteAttributeString("name", layout.Name);
        w.WriteStartElement("p", "spTree", NsP);
        WriteGroupShapeHeader(w);
        uint shapeId = 2;
        foreach (var ph in layout.Placeholders)
        {
            WritePlaceholderShape(w, shapeId++, ph.Name, ph.PlaceholderType, ph.PlaceholderIndex, ph.X, ph.Y, ph.Width, ph.Height, null);
        }
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "clrMapOvr", NsP);
        w.WriteStartElement("a", "masterClrMapping", NsA);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteSlideLayoutRels(XmlWriter w)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeSlideMaster, "../slideMasters/slideMaster1.xml");
        w.WriteEndElement();
    }

    private static void WriteSlide(
        XmlWriter w,
        SlidesPptxDeckInput deck,
        SlidesPptxSlideInput slide,
        int slideIndex,
        string? bgRelId,
        Dictionary<(int SlideIdx, int NodeIdx), (string PngRelId, string? SvgRelId)> nodeMediaMap,
        Dictionary<(int SlideIdx, int NodeIdx), string> nodeChartMap,
        Dictionary<(int SlideIdx, string Url), string> slideHyperlinkMap,
        SlidesPptxOptions options)
    {
        w.WriteStartElement("p", "sld", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        if (slide.Skipped) w.WriteAttributeString("show", "0");

        w.WriteStartElement("p", "cSld", NsP);
        if (!string.IsNullOrWhiteSpace(bgRelId) || slide.BackgroundGradient is not null || !string.IsNullOrWhiteSpace(slide.BackgroundHex))
        {
            w.WriteStartElement("p", "bg", NsP);
            w.WriteStartElement("p", "bgPr", NsP);
            if (!string.IsNullOrWhiteSpace(bgRelId))
            {
                w.WriteStartElement("a", "blipFill", NsA);
                w.WriteAttributeString("rotWithShape", "1");
                w.WriteStartElement("a", "blip", NsA);
                w.WriteAttributeString("r", "embed", NsR, bgRelId);
                w.WriteEndElement();
                w.WriteStartElement("a", "stretch", NsA);
                w.WriteStartElement("a", "fillRect", NsA);
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndElement();
            }
            else if (slide.BackgroundGradient is not null)
            {
                WriteLinearGradientFill(w, slide.BackgroundGradient);
            }
            else
            {
                WriteSolidRgbFill(w, slide.BackgroundHex!);
            }
            w.WriteStartElement("a", "effectLst", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }

        w.WriteStartElement("p", "spTree", NsP);
        WriteGroupShapeHeader(w);

        uint nextShapeId = 2;
        var stepShapes = new List<(int Step, uint ShapeId)>();
        var lang = NormalizeLanguageTag(deck.Lang);
        for (var nIdx = 0; nIdx < slide.Nodes.Count; nIdx++)
        {
            var node = slide.Nodes[nIdx];
            uint? emittedId = null;
            switch (node.Kind)
            {
                case SlidesPptxNodeKind.ShapeText:
                    emittedId = nextShapeId++;
                    WriteShapeTextNode(w, emittedId.Value, node, slideIndex, slideHyperlinkMap, lang);
                    break;
                case SlidesPptxNodeKind.Table:
                    emittedId = nextShapeId++;
                    WriteTableNode(w, emittedId.Value, node, slideIndex, slideHyperlinkMap, lang);
                    break;
                case SlidesPptxNodeKind.Picture:
                    if (nodeMediaMap.TryGetValue((slideIndex, nIdx), out var media))
                    {
                        emittedId = nextShapeId++;
                        WritePictureNode(w, emittedId.Value, node, media.PngRelId, media.SvgRelId);
                    }
                    break;
                case SlidesPptxNodeKind.Chart:
                    if (nodeChartMap.TryGetValue((slideIndex, nIdx), out var chartRelId))
                    {
                        emittedId = nextShapeId++;
                        SlidesPptxChartWriter.WriteChartGraphicFrame(w, emittedId.Value, node, chartRelId);
                    }
                    break;
            }

            if (emittedId is { } id && node.Step is > 0)
            {
                stepShapes.Add((node.Step.Value, id));
            }
        }

        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "clrMapOvr", NsP);
        if (slide.IsDark is { } slideDark && slideDark != deck.Theme.IsDark)
        {
            WriteClrMapOverride(w, slideDark);
        }
        else
        {
            w.WriteStartElement("a", "masterClrMapping", NsA);
            w.WriteEndElement();
        }
        w.WriteEndElement();

        SlidesPptxTimingWriter.WriteTransition(w, slide.Transition);
        if (options.IncludeBuildSteps && stepShapes.Count > 0)
        {
            SlidesPptxTimingWriter.WriteTiming(w, stepShapes);
        }

        w.WriteEndElement();
    }

    private static void WriteSlideRels(XmlWriter w, int layoutNum, int? notesSlideNum, List<(string RelId, string RelType, string Target, bool External)> extraRels)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeSlideLayout, $"../slideLayouts/slideLayout{layoutNum}.xml");
        if (notesSlideNum is { } notesNum)
            WriteRel(w, "rId2", RelTypeNotesSlide, $"../notesSlides/notesSlide{notesNum}.xml");
        foreach (var (relId, relType, target, external) in extraRels)
            WriteRel(w, relId, relType, target, external);
        w.WriteEndElement();
    }

    private static void WriteShapeTextNode(
        XmlWriter w,
        uint shapeId,
        SlidesPptxNodeInput node,
        int slideIndex,
        Dictionary<(int SlideIdx, string Url), string> slideHyperlinkMap,
        string lang)
    {
        w.WriteStartElement("p", "sp", NsP);

        w.WriteStartElement("p", "nvSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", shapeId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", string.IsNullOrWhiteSpace(node.MatchKey) ? node.Name : $"!!{node.MatchKey}");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvSpPr", NsP);
        if (node.PlaceholderType is null)
            w.WriteAttributeString("txBox", "1");
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        if (!string.IsNullOrWhiteSpace(node.PlaceholderType))
        {
            w.WriteStartElement("p", "ph", NsP);
            w.WriteAttributeString("type", node.PlaceholderType);
            if (node.PlaceholderIndex is { } idx)
                w.WriteAttributeString("idx", idx.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();

        var hasStroke = !string.IsNullOrWhiteSpace(node.StrokeHex) && node.StrokeWidthPx > 0.05;
        var strokeInset = hasStroke ? node.StrokeWidthPx * 0.5 : 0.0;
        var geomX = node.X + strokeInset;
        var geomY = node.Y + strokeInset;
        var geomW = Math.Max(1.0, node.Width - strokeInset * 2.0);
        var geomH = Math.Max(1.0, node.Height - strokeInset * 2.0);
        var geomRadius = Math.Max(0.0, node.CornerRadiusPx - strokeInset);

        w.WriteStartElement("p", "spPr", NsP);
        WriteXfrm(w, NsA, geomX, geomY, geomW, geomH, node.RotationDeg);
        WritePresetGeometry(w, node.IsEllipse, geomRadius, geomW, geomH);

        if (node.FillGradient is not null)
        {
            WriteLinearGradientFill(w, node.FillGradient);
        }
        else if (!string.IsNullOrWhiteSpace(node.FillHex))
        {
            WriteSolidRgbFill(w, node.FillHex, node.FillAlpha);
        }
        else
        {
            w.WriteStartElement("a", "noFill", NsA);
            w.WriteEndElement();
        }

        if (hasStroke)
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteAttributeString("w", Math.Max(6350, ToEmu(node.StrokeWidthPx)).ToString(CultureInfo.InvariantCulture));
            WriteSolidRgbFill(w, node.StrokeHex!, node.StrokeAlpha);
            w.WriteEndElement();
        }
        else
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteStartElement("a", "noFill", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
        }

        if (node.Shadow is not null)
        {
            WriteOuterShadow(w, node.Shadow);
        }
        w.WriteEndElement();

        // PresentationML shapes ALWAYS use p:txBody (never a:txBody).
        var insets = node.TextInsets ?? new SlidesPptxInsets();
        var lIns = Math.Max(0, ToEmu(Math.Max(0, insets.LeftPx - strokeInset)));
        var tIns = Math.Max(0, ToEmu(Math.Max(0, insets.TopPx - strokeInset)));
        var rIns = Math.Max(0, ToEmu(Math.Max(0, insets.RightPx - strokeInset)));
        var bIns = Math.Max(0, ToEmu(Math.Max(0, insets.BottomPx - strokeInset)));
        var anchor = node.VerticalAnchor.ToLowerInvariant() switch
        {
            "middle" or "center" or "ctr" => "ctr",
            "bottom" or "b" => "b",
            _ => "t",
        };

        w.WriteStartElement("p", "txBody", NsP);
        w.WriteStartElement("a", "bodyPr", NsA);
        w.WriteAttributeString("wrap", node.NoWrap ? "none" : "square");
        w.WriteAttributeString("lIns", lIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("tIns", tIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("rIns", rIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("bIns", bIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("rtlCol", "0");
        w.WriteAttributeString("anchor", anchor);
        if (node.AutoFitText)
        {
            w.WriteStartElement("a", "spAutoFit", NsA);
            w.WriteEndElement();
        }
        else
        {
            w.WriteStartElement("a", "noAutofit", NsA);
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "lstStyle", NsA);
        w.WriteEndElement();
        WriteParagraphs(w, node.Paragraphs, slideIndex, slideHyperlinkMap, lang);
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteTableNode(
        XmlWriter w,
        uint shapeId,
        SlidesPptxNodeInput node,
        int slideIndex,
        Dictionary<(int SlideIdx, string Url), string> slideHyperlinkMap,
        string lang)
    {
        var cells = node.TableCells ?? [];
        if (cells.Count == 0) return;

        var rawRowCount = cells.Max(static c => c.Row + Math.Clamp(c.RowSpan, 1, 500));
        var rawColCount = cells.Max(static c => c.Column + Math.Clamp(c.ColSpan, 1, 200));
        const int maxTableCells = 20_000;
        if (rawRowCount <= 0 || rawColCount <= 0 || (long)rawRowCount * rawColCount > maxTableCells)
            return;

        var rowCount = rawRowCount;
        var colCount = rawColCount;
        var lookup = new Dictionary<(int Row, int Col), SlidesPptxTableCell>();
        var hMerged = new HashSet<(int Row, int Col)>();
        var vMerged = new HashSet<(int Row, int Col)>();
        foreach (var cell in cells)
        {
            if (cell.Row < 0 || cell.Column < 0 || cell.Row >= rowCount || cell.Column >= colCount) continue;
            lookup[(cell.Row, cell.Column)] = cell;
            var rs = Math.Clamp(cell.RowSpan, 1, rowCount - cell.Row);
            var cs = Math.Clamp(cell.ColSpan, 1, colCount - cell.Column);
            for (var dr = 0; dr < rs; dr++)
            {
                for (var dc = 0; dc < cs; dc++)
                {
                    if (dr == 0 && dc == 0) continue;
                    if (dc > 0) hMerged.Add((cell.Row + dr, cell.Column + dc));
                    if (dr > 0) vMerged.Add((cell.Row + dr, cell.Column + dc));
                }
            }
        }

        w.WriteStartElement("p", "graphicFrame", NsP);

        w.WriteStartElement("p", "nvGraphicFramePr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", shapeId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", string.IsNullOrWhiteSpace(node.MatchKey) ? node.Name : $"!!{node.MatchKey}");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvGraphicFramePr", NsP);
        w.WriteStartElement("a", "graphicFrameLocks", NsA);
        w.WriteAttributeString("noGrp", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteEndElement();
        w.WriteEndElement();

        WriteXfrm(w, NsP, node.X, node.Y, node.Width, node.Height, 0);

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", "http://schemas.openxmlformats.org/drawingml/2006/table");

        w.WriteStartElement("a", "tbl", NsA);
        w.WriteStartElement("a", "tblPr", NsA);
        w.WriteAttributeString("firstRow", "1");
        w.WriteElementString("a", "tableStyleId", NsA, TableStyleNoGridGuid);
        w.WriteEndElement();

        w.WriteStartElement("a", "tblGrid", NsA);
        for (var c = 0; c < colCount; c++)
        {
            var colW = node.ColumnWidthsPx is { Count: > 0 } cw && c < cw.Count ? cw[c] : node.Width / colCount;
            w.WriteStartElement("a", "gridCol", NsA);
            w.WriteAttributeString("w", Math.Max(63500, ToEmu(colW)).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();

        for (var r = 0; r < rowCount; r++)
        {
            var rowH = node.RowHeightsPx is { Count: > 0 } rh && r < rh.Count ? rh[r] : node.Height / rowCount;
            w.WriteStartElement("a", "tr", NsA);
            w.WriteAttributeString("h", Math.Max(63500, ToEmu(rowH)).ToString(CultureInfo.InvariantCulture));
            for (var c = 0; c < colCount; c++)
            {
                lookup.TryGetValue((r, c), out var cell);
                w.WriteStartElement("a", "tc", NsA);
                if (cell is not null)
                {
                    if (cell.RowSpan > 1) w.WriteAttributeString("rowSpan", cell.RowSpan.ToString(CultureInfo.InvariantCulture));
                    if (cell.ColSpan > 1) w.WriteAttributeString("gridSpan", cell.ColSpan.ToString(CultureInfo.InvariantCulture));
                }
                if (hMerged.Contains((r, c))) w.WriteAttributeString("hMerge", "1");
                if (vMerged.Contains((r, c))) w.WriteAttributeString("vMerge", "1");

                // DrawingML table cells use a:txBody.
                w.WriteStartElement("a", "txBody", NsA);
                w.WriteStartElement("a", "bodyPr", NsA);
                w.WriteEndElement();
                w.WriteStartElement("a", "lstStyle", NsA);
                w.WriteEndElement();
                WriteParagraphs(w, cell?.Paragraphs, slideIndex, slideHyperlinkMap, lang);
                w.WriteEndElement();

                var pad = cell?.Padding;
                var tcAnchor = (cell?.VerticalAlign ?? "top").ToLowerInvariant() switch
                {
                    "middle" or "center" or "ctr" => "ctr",
                    "bottom" or "b" => "b",
                    _ => "t",
                };

                w.WriteStartElement("a", "tcPr", NsA);
                if (pad is not null)
                {
                    w.WriteAttributeString("marL", Math.Max(0, ToEmu(pad.LeftPx)).ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("marR", Math.Max(0, ToEmu(pad.RightPx)).ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("marT", Math.Max(0, ToEmu(pad.TopPx)).ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("marB", Math.Max(0, ToEmu(pad.BottomPx)).ToString(CultureInfo.InvariantCulture));
                }
                w.WriteAttributeString("anchor", tcAnchor);

                // Strict ECMA-376 CT_TableCellProperties child order: lnL, lnR, lnT, lnB, THEN fill!
                var fallbackBorder = cell?.BorderBottom is null && !string.IsNullOrWhiteSpace(cell?.BorderHex)
                    ? new SlidesPptxBorderSide(1.0, cell.BorderHex!, 1.0)
                    : null;
                WriteTableCellBorder(w, "lnL", cell?.BorderLeft);
                WriteTableCellBorder(w, "lnR", cell?.BorderRight);
                WriteTableCellBorder(w, "lnT", cell?.BorderTop);
                WriteTableCellBorder(w, "lnB", cell?.BorderBottom ?? fallbackBorder);

                if (!string.IsNullOrWhiteSpace(cell?.FillHex))
                {
                    WriteSolidRgbFill(w, cell.FillHex!, cell.FillAlpha);
                }
                else
                {
                    w.WriteStartElement("a", "noFill", NsA);
                    w.WriteEndElement();
                }
                w.WriteEndElement(); // a:tcPr

                w.WriteEndElement(); // a:tc
            }
            w.WriteEndElement(); // a:tr
        }

        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WritePictureNode(XmlWriter w, uint shapeId, SlidesPptxNodeInput node, string pngRelId, string? svgRelId)
    {
        w.WriteStartElement("p", "pic", NsP);

        w.WriteStartElement("p", "nvPicPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", shapeId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", string.IsNullOrWhiteSpace(node.MatchKey) ? node.Name : $"!!{node.MatchKey}");
        if (!string.IsNullOrWhiteSpace(node.Image?.AltText))
            w.WriteAttributeString("descr", SanitizeXmlText(node.Image.AltText));
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvPicPr", NsP);
        w.WriteStartElement("a", "picLocks", NsA);
        w.WriteAttributeString("noChangeAspect", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "blipFill", NsP);
        w.WriteStartElement("a", "blip", NsA);
        w.WriteAttributeString("r", "embed", NsR, pngRelId);
        if (node.Opacity < 0.996)
        {
            w.WriteStartElement("a", "alphaModFix", NsA);
            w.WriteAttributeString("amt", Math.Clamp((int)Math.Round(node.Opacity * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        if (!string.IsNullOrWhiteSpace(svgRelId))
        {
            w.WriteStartElement("a", "extLst", NsA);
            w.WriteStartElement("a", "ext", NsA);
            w.WriteAttributeString("uri", SvgBlipExtUri);
            w.WriteStartElement("asvg", "svgBlip", NsAsvg);
            w.WriteAttributeString("r", "embed", NsR, svgRelId);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();

        // Honor CSS object-fit: cover / contain with exact OOXML <a:srcRect> math (before <a:stretch>).
        if (node.Image is { NaturalWidth: > 0, NaturalHeight: > 0 } img
            && !string.IsNullOrWhiteSpace(img.ObjectFit))
        {
            var fit = img.ObjectFit.Trim().ToLowerInvariant();
            if (fit is "cover" or "contain")
            {
                var boxW = Math.Max(1.0, node.Width);
                var boxH = Math.Max(1.0, node.Height);
                var s = fit == "cover"
                    ? Math.Max(boxW / img.NaturalWidth, boxH / img.NaturalHeight)
                    : Math.Min(boxW / img.NaturalWidth, boxH / img.NaturalHeight);
                var fw = boxW / (img.NaturalWidth * s);
                var fh = boxH / (img.NaturalHeight * s);
                var px = Math.Clamp(img.ObjectPositionX, 0.0, 1.0);
                var py = Math.Clamp(img.ObjectPositionY, 0.0, 1.0);
                var l = (int)Math.Round((1.0 - fw) * px * 100000.0);
                var r = (int)Math.Round((1.0 - fw) * (1.0 - px) * 100000.0);
                var t = (int)Math.Round((1.0 - fh) * py * 100000.0);
                var b = (int)Math.Round((1.0 - fh) * (1.0 - py) * 100000.0);
                if (Math.Abs(l) > 250 || Math.Abs(r) > 250 || Math.Abs(t) > 250 || Math.Abs(b) > 250)
                {
                    w.WriteStartElement("a", "srcRect", NsA);
                    if (l != 0) w.WriteAttributeString("l", l.ToString(CultureInfo.InvariantCulture));
                    if (t != 0) w.WriteAttributeString("t", t.ToString(CultureInfo.InvariantCulture));
                    if (r != 0) w.WriteAttributeString("r", r.ToString(CultureInfo.InvariantCulture));
                    if (b != 0) w.WriteAttributeString("b", b.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                }
            }
        }

        w.WriteStartElement("a", "stretch", NsA);
        w.WriteStartElement("a", "fillRect", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        var hasStroke = !string.IsNullOrWhiteSpace(node.StrokeHex) && node.StrokeWidthPx > 0.05;
        var strokeInset = hasStroke ? node.StrokeWidthPx * 0.5 : 0.0;
        var geomX = node.X + strokeInset;
        var geomY = node.Y + strokeInset;
        var geomW = Math.Max(1.0, node.Width - strokeInset * 2.0);
        var geomH = Math.Max(1.0, node.Height - strokeInset * 2.0);
        var geomRadius = Math.Max(0.0, node.CornerRadiusPx - strokeInset);

        w.WriteStartElement("p", "spPr", NsP);
        WriteXfrm(w, NsA, geomX, geomY, geomW, geomH, node.RotationDeg);
        WritePresetGeometry(w, node.IsEllipse, geomRadius, geomW, geomH);
        if (!string.IsNullOrWhiteSpace(node.FillHex))
        {
            WriteSolidRgbFill(w, node.FillHex!, node.FillAlpha);
        }
        if (hasStroke)
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteAttributeString("w", Math.Max(6350, ToEmu(node.StrokeWidthPx)).ToString(CultureInfo.InvariantCulture));
            WriteSolidRgbFill(w, node.StrokeHex!, node.StrokeAlpha);
            w.WriteEndElement();
        }
        if (node.Shadow is not null)
        {
            WriteOuterShadow(w, node.Shadow);
        }
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WritePlaceholderShape(
        XmlWriter w,
        uint shapeId,
        string name,
        string phType,
        uint? phIdx,
        double x,
        double y,
        double width,
        double height,
        string? defaultText)
    {
        w.WriteStartElement("p", "sp", NsP);
        w.WriteStartElement("p", "nvSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", shapeId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", name);
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvSpPr", NsP);
        w.WriteStartElement("a", "spLocks", NsA);
        w.WriteAttributeString("noGrp", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteStartElement("p", "ph", NsP);
        w.WriteAttributeString("type", phType);
        if (phIdx is { } idx) w.WriteAttributeString("idx", idx.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "spPr", NsP);
        WriteXfrm(w, NsA, x, y, width, height, 0);
        w.WriteEndElement();

        w.WriteStartElement("p", "txBody", NsP);
        w.WriteStartElement("a", "bodyPr", NsA);
        w.WriteEndElement();
        w.WriteStartElement("a", "lstStyle", NsA);
        w.WriteEndElement();
        if (!string.IsNullOrEmpty(defaultText))
            WriteParagraphs(w, [new SlidesPptxParagraph([new SlidesPptxTextRun(defaultText, FontSizePx: 14, ColorHex: "94A3B8")])]);
        else
            WriteEmptyParagraph(w);
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteNotesMaster(XmlWriter w)
    {
        w.WriteStartElement("p", "notesMaster", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);

        w.WriteStartElement("p", "cSld", NsP);
        w.WriteStartElement("p", "spTree", NsP);
        WriteGroupShapeHeader(w);

        // Standard notes-page slide preview placeholder.
        w.WriteStartElement("p", "sp", NsP);
        w.WriteStartElement("p", "nvSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", "2");
        w.WriteAttributeString("name", "Slide Image Placeholder 1");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvSpPr", NsP);
        w.WriteStartElement("a", "spLocks", NsA);
        w.WriteAttributeString("noGrp", "1");
        w.WriteAttributeString("noRot", "1");
        w.WriteAttributeString("noChangeAspect", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteStartElement("p", "ph", NsP);
        w.WriteAttributeString("type", "sldImg");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "spPr", NsP);
        WriteXfrm(w, NsA, 108, 180, 864, 648, 0);
        w.WriteStartElement("a", "prstGeom", NsA);
        w.WriteAttributeString("prst", "rect");
        w.WriteStartElement("a", "avLst", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        // Standard notes-page speaker notes body placeholder.
        WritePlaceholderShape(w, 3, "Notes Placeholder 2", "body", 1, 108, 864, 864, 504, null);

        w.WriteEndElement();
        w.WriteEndElement();

        WriteClrMap(w, isDark: false);

        w.WriteStartElement("p", "notesStyle", NsP);
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteNotesMasterRels(XmlWriter w)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeTheme, "../theme/theme2.xml");
        w.WriteEndElement();
    }

    private static void WriteNotesSlide(XmlWriter w, string notesText)
    {
        w.WriteStartElement("p", "notes", NsP);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);

        w.WriteStartElement("p", "cSld", NsP);
        w.WriteStartElement("p", "spTree", NsP);
        WriteGroupShapeHeader(w);

        // Slide image placeholder
        w.WriteStartElement("p", "sp", NsP);
        w.WriteStartElement("p", "nvSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", "2");
        w.WriteAttributeString("name", "Slide Image Placeholder 1");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvSpPr", NsP);
        w.WriteStartElement("a", "spLocks", NsA);
        w.WriteAttributeString("noGrp", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteStartElement("p", "ph", NsP);
        w.WriteAttributeString("type", "sldImg");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "spPr", NsP);
        w.WriteEndElement();
        w.WriteEndElement();

        // Speaker notes body placeholder
        var paragraphs = notesText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(line => new SlidesPptxParagraph([new SlidesPptxTextRun(line, FontSizePx: 24, ColorHex: "0F172A")]))
            .ToList();

        w.WriteStartElement("p", "sp", NsP);
        w.WriteStartElement("p", "nvSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", "3");
        w.WriteAttributeString("name", "Notes Placeholder 2");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvSpPr", NsP);
        w.WriteStartElement("a", "spLocks", NsA);
        w.WriteAttributeString("noGrp", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteStartElement("p", "ph", NsP);
        w.WriteAttributeString("type", "body");
        w.WriteAttributeString("idx", "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("p", "spPr", NsP);
        w.WriteEndElement();
        w.WriteStartElement("p", "txBody", NsP);
        w.WriteStartElement("a", "bodyPr", NsA);
        w.WriteEndElement();
        w.WriteStartElement("a", "lstStyle", NsA);
        w.WriteEndElement();
        WriteParagraphs(w, paragraphs);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "clrMapOvr", NsP);
        w.WriteStartElement("a", "masterClrMapping", NsA);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteNotesSlideRels(XmlWriter w, int slideNum)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeNotesMaster, "../notesMasters/notesMaster1.xml");
        WriteRel(w, "rId2", RelTypeSlide, $"../slides/slide{slideNum}.xml");
        w.WriteEndElement();
    }

    private static void WriteParagraphs(
        XmlWriter w,
        IReadOnlyList<SlidesPptxParagraph>? paragraphs,
        int slideIndex = -1,
        Dictionary<(int SlideIdx, string Url), string>? slideHyperlinkMap = null,
        string lang = "en-US")
    {
        if (paragraphs is null || paragraphs.Count == 0)
        {
            WriteEmptyParagraph(w);
            return;
        }

        foreach (var para in paragraphs)
        {
            w.WriteStartElement("a", "p", NsA);
            var algn = para.Align.ToLowerInvariant() switch
            {
                "center" or "-webkit-center" => "ctr",
                "right" or "end" or "-webkit-right" => "r",
                "justify" => "just",
                _ => "l",
            };
            w.WriteStartElement("a", "pPr", NsA);
            if (para.MarginLeftPx > 0.5)
                w.WriteAttributeString("marL", ToEmu(para.MarginLeftPx).ToString(CultureInfo.InvariantCulture));
            if (Math.Abs(para.IndentPx) > 0.5)
                w.WriteAttributeString("indent", ToEmu(para.IndentPx).ToString(CultureInfo.InvariantCulture));
            if (para.ListLevel > 0)
                w.WriteAttributeString("lvl", Math.Clamp(para.ListLevel, 0, 8).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("algn", algn);

            // Strict ECMA-376 CT_TextParagraphProperties child order: lnSpc, spcBef, spcAft, buClr, buFont, buNone/buAutoNum/buChar.
            if (para.LineHeightPx is > 0.5 and double lhPx)
            {
                var spcPts = Math.Clamp((int)Math.Round(lhPx * 50.0), 200, 158400);
                w.WriteStartElement("a", "lnSpc", NsA);
                w.WriteStartElement("a", "spcPts", NsA);
                w.WriteAttributeString("val", spcPts.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }
            if (para.SpaceBeforePx > 0.5)
            {
                var spcBef = Math.Clamp((int)Math.Round(para.SpaceBeforePx * 50.0), 0, 158400);
                w.WriteStartElement("a", "spcBef", NsA);
                w.WriteStartElement("a", "spcPts", NsA);
                w.WriteAttributeString("val", spcBef.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }
            if (para.SpaceAfterPx > 0.5)
            {
                var spcAft = Math.Clamp((int)Math.Round(para.SpaceAfterPx * 50.0), 0, 158400);
                w.WriteStartElement("a", "spcAft", NsA);
                w.WriteStartElement("a", "spcPts", NsA);
                w.WriteAttributeString("val", spcAft.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }

            if (para.ListKind == "bullet")
            {
                if (!string.IsNullOrWhiteSpace(para.BulletColorHex))
                {
                    w.WriteStartElement("a", "buClr", NsA);
                    w.WriteStartElement("a", "srgbClr", NsA);
                    w.WriteAttributeString("val", CleanHex(para.BulletColorHex, "38BDF8"));
                    w.WriteEndElement();
                    w.WriteEndElement();
                }
                w.WriteStartElement("a", "buFont", NsA);
                w.WriteAttributeString("typeface", "Arial");
                w.WriteEndElement();
                w.WriteStartElement("a", "buChar", NsA);
                w.WriteAttributeString("char", "•");
                w.WriteEndElement();
            }
            else if (para.ListKind == "ordered")
            {
                if (!string.IsNullOrWhiteSpace(para.BulletColorHex))
                {
                    w.WriteStartElement("a", "buClr", NsA);
                    w.WriteStartElement("a", "srgbClr", NsA);
                    w.WriteAttributeString("val", CleanHex(para.BulletColorHex, "38BDF8"));
                    w.WriteEndElement();
                    w.WriteEndElement();
                }
                w.WriteStartElement("a", "buFont", NsA);
                w.WriteAttributeString("typeface", "Segoe UI");
                w.WriteEndElement();
                if (para.OrderedStartAt is > 32767)
                {
                    // DrawingML a:buAutoNum/@startAt is bounded to 1..32767; emit a literal marker so XML stays schema-valid.
                    w.WriteStartElement("a", "buChar", NsA);
                    w.WriteAttributeString("char", "•");
                    w.WriteEndElement();
                }
                else
                {
                    w.WriteStartElement("a", "buAutoNum", NsA);
                    w.WriteAttributeString("type", "arabicPeriod");
                    if (para.OrderedStartAt is > 1)
                        w.WriteAttributeString("startAt", para.OrderedStartAt.Value.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                }
            }
            else
            {
                w.WriteStartElement("a", "buNone", NsA);
                w.WriteEndElement();
            }
            w.WriteEndElement(); // a:pPr

            if (para.Runs.Count == 0)
            {
                w.WriteStartElement("a", "endParaRPr", NsA);
                w.WriteAttributeString("lang", lang);
                w.WriteEndElement();
            }
            else
            {
                foreach (var run in para.Runs)
                {
                    if (!string.IsNullOrEmpty(run.Text))
                    {
                        w.WriteStartElement("a", "r", NsA);
                        WriteRunProperties(w, run, slideIndex, slideHyperlinkMap, lang);
                        w.WriteElementString("a", "t", NsA, SanitizeXmlText(run.Text));
                        w.WriteEndElement();
                    }

                    if (run.LineBreakAfter)
                    {
                        w.WriteStartElement("a", "br", NsA);
                        WriteRunProperties(w, run, slideIndex, null, lang);
                        w.WriteEndElement();
                    }
                }

                w.WriteStartElement("a", "endParaRPr", NsA);
                w.WriteAttributeString("lang", lang);
                w.WriteEndElement();
            }

            w.WriteEndElement();
        }
    }

    private static void WriteRunProperties(
        XmlWriter w,
        SlidesPptxTextRun run,
        int slideIndex,
        Dictionary<(int SlideIdx, string Url), string>? slideHyperlinkMap,
        string lang)
    {
        w.WriteStartElement("a", "rPr", NsA);
        w.WriteAttributeString("lang", lang);
        // Unified scale: 72 px = 36 pt = 3600 hundredths of a point (50 hundredths/px).
        var sz = Math.Clamp((int)Math.Round(run.FontSizePx * 50.0), 200, 40000);
        w.WriteAttributeString("sz", sz.ToString(CultureInfo.InvariantCulture));
        if (run.Bold) w.WriteAttributeString("b", "1");
        if (run.Italic) w.WriteAttributeString("i", "1");
        if (run.Underline) w.WriteAttributeString("u", "sng");
        if (run.Strikethrough) w.WriteAttributeString("strike", "sngStrike");
        if (run.AllCaps) w.WriteAttributeString("cap", "all");
        if (run.BaselinePercent != 0)
            w.WriteAttributeString("baseline", Math.Clamp(run.BaselinePercent * 1000, -100000, 100000).ToString(CultureInfo.InvariantCulture));
        if (run.LetterSpacingPx is { } lsPx && Math.Abs(lsPx) > 0.05)
        {
            var spc = Math.Clamp((int)Math.Round(lsPx * 50.0), -40000, 40000);
            w.WriteAttributeString("spc", spc.ToString(CultureInfo.InvariantCulture));
        }
        w.WriteAttributeString("dirty", "0");

        // Strict ECMA-376 CT_TextCharacterProperties child order: fill, highlight, latin, ea, cs, hlinkClick.
        if (run.TextGradient is not null)
        {
            WriteLinearGradientFill(w, run.TextGradient);
        }
        else
        {
            WriteSolidRgbFill(w, run.ColorHex, run.ColorAlpha);
        }

        if (!string.IsNullOrWhiteSpace(run.HighlightHex))
        {
            w.WriteStartElement("a", "highlight", NsA);
            w.WriteStartElement("a", "srgbClr", NsA);
            w.WriteAttributeString("val", CleanHex(run.HighlightHex, "1E293B"));
            if (run.HighlightAlpha < 0.996)
            {
                w.WriteStartElement("a", "alpha", NsA);
                w.WriteAttributeString("val", Math.Clamp((int)Math.Round(run.HighlightAlpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }

        var typeface = string.IsNullOrWhiteSpace(run.FontFamily) ? "Segoe UI" : run.FontFamily;
        w.WriteStartElement("a", "latin", NsA);
        w.WriteAttributeString("typeface", typeface);
        w.WriteEndElement();
        w.WriteStartElement("a", "ea", NsA);
        w.WriteAttributeString("typeface", typeface);
        w.WriteEndElement();
        w.WriteStartElement("a", "cs", NsA);
        w.WriteAttributeString("typeface", typeface);
        w.WriteEndElement();

        if (slideHyperlinkMap is not null
            && IsExternalHyperlink(run.Href)
            && slideHyperlinkMap.TryGetValue((slideIndex, run.Href!.Trim()), out var hRelId))
        {
            w.WriteStartElement("a", "hlinkClick", NsA);
            w.WriteAttributeString("r", "id", NsR, hRelId);
            w.WriteEndElement();
        }

        w.WriteEndElement();
    }

    private static void WriteEmptyParagraph(XmlWriter w)
    {
        w.WriteStartElement("a", "p", NsA);
        w.WriteStartElement("a", "endParaRPr", NsA);
        w.WriteAttributeString("lang", "en-US");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteGroupShapeHeader(XmlWriter w)
    {
        w.WriteStartElement("p", "nvGrpSpPr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", "1");
        w.WriteAttributeString("name", string.Empty);
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvGrpSpPr", NsP);
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("p", "grpSpPr", NsP);
        w.WriteStartElement("a", "xfrm", NsA);
        w.WriteStartElement("a", "off", NsA);
        w.WriteAttributeString("x", "0");
        w.WriteAttributeString("y", "0");
        w.WriteEndElement();
        w.WriteStartElement("a", "ext", NsA);
        w.WriteAttributeString("cx", "0");
        w.WriteAttributeString("cy", "0");
        w.WriteEndElement();
        w.WriteStartElement("a", "chOff", NsA);
        w.WriteAttributeString("x", "0");
        w.WriteAttributeString("y", "0");
        w.WriteEndElement();
        w.WriteStartElement("a", "chExt", NsA);
        w.WriteAttributeString("cx", "0");
        w.WriteAttributeString("cy", "0");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteClrMap(XmlWriter w, bool isDark)
    {
        w.WriteStartElement("p", "clrMap", NsP);
        WriteClrMapAttributes(w, isDark);
        w.WriteEndElement();
    }

    private static void WriteClrMapOverride(XmlWriter w, bool isDark)
    {
        w.WriteStartElement("a", "overrideClrMapping", NsA);
        WriteClrMapAttributes(w, isDark);
        w.WriteEndElement();
    }

    private static void WriteClrMapAttributes(XmlWriter w, bool isDark)
    {
        w.WriteAttributeString("bg1", isDark ? "dk1" : "lt1");
        w.WriteAttributeString("tx1", isDark ? "lt1" : "dk1");
        w.WriteAttributeString("bg2", isDark ? "dk2" : "lt2");
        w.WriteAttributeString("tx2", isDark ? "lt2" : "dk2");
        w.WriteAttributeString("accent1", "accent1");
        w.WriteAttributeString("accent2", "accent2");
        w.WriteAttributeString("accent3", "accent3");
        w.WriteAttributeString("accent4", "accent4");
        w.WriteAttributeString("accent5", "accent5");
        w.WriteAttributeString("accent6", "accent6");
        w.WriteAttributeString("hlink", "hlink");
        w.WriteAttributeString("folHlink", "folHlink");
    }

    private static void WritePresetGeometry(XmlWriter w, bool isEllipse, double cornerRadiusPx, double widthPx, double heightPx)
    {
        w.WriteStartElement("a", "prstGeom", NsA);
        if (isEllipse)
        {
            w.WriteAttributeString("prst", "ellipse");
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteEndElement();
        }
        else if (cornerRadiusPx > 0.5)
        {
            w.WriteAttributeString("prst", "roundRect");
            var shortSide = Math.Max(1.0, Math.Min(widthPx, heightPx));
            var clampedR = Math.Min(cornerRadiusPx, shortSide * 0.5);
            var adj = Math.Clamp((int)Math.Round((clampedR / shortSide) * 100000.0), 0, 50000);
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteStartElement("a", "gd", NsA);
            w.WriteAttributeString("name", "adj");
            w.WriteAttributeString("fmla", $"val {adj.ToString(CultureInfo.InvariantCulture)}");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        else
        {
            w.WriteAttributeString("prst", "rect");
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteTableCellBorder(XmlWriter w, string elementName, SlidesPptxBorderSide? side)
    {
        w.WriteStartElement("a", elementName, NsA);
        if (side is null || side.WidthPx <= 0.05)
        {
            w.WriteAttributeString("w", "0");
            w.WriteStartElement("a", "noFill", NsA);
            w.WriteEndElement();
        }
        else
        {
            w.WriteAttributeString("w", Math.Max(6350, ToEmu(side.WidthPx)).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("cap", "flat");
            w.WriteAttributeString("cmpd", "sng");
            w.WriteAttributeString("algn", "ctr");
            WriteSolidRgbFill(w, side.ColorHex, side.Alpha);
        }
        w.WriteEndElement();
    }

    private static void WriteOuterShadow(XmlWriter w, SlidesPptxShadow shadow)
    {
        var distPx = Math.Sqrt(shadow.OffsetXPx * shadow.OffsetXPx + shadow.OffsetYPx * shadow.OffsetYPx);
        var dirDeg = (Math.Atan2(shadow.OffsetYPx, shadow.OffsetXPx) * (180.0 / Math.PI) + 360.0) % 360.0;
        var blurEmu = Math.Max(0, ToEmu(Math.Min(shadow.BlurPx, 120.0)));
        var distEmu = Math.Max(0, ToEmu(Math.Min(distPx, 120.0)));
        var dirVal = Math.Clamp((int)Math.Round(dirDeg * 60000.0), 0, 21599999);
        var alpha = Math.Clamp((int)Math.Round(shadow.Alpha * 100000.0), 1000, 100000);

        w.WriteStartElement("a", "effectLst", NsA);
        w.WriteStartElement("a", "outerShdw", NsA);
        w.WriteAttributeString("blurRad", blurEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dist", distEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dir", dirVal.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("algn", "tl");
        w.WriteAttributeString("rotWithShape", "0");
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(shadow.ColorHex, "000000"));
        w.WriteStartElement("a", "alpha", NsA);
        w.WriteAttributeString("val", alpha.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteLinearGradientFill(XmlWriter w, SlidesPptxLinearGradient grad)
    {
        var stops = grad.Stops.OrderBy(static s => s.Position).ToList();
        if (stops.Count < 2)
        {
            if (stops.Count == 1) WriteSolidRgbFill(w, stops[0].ColorHex, stops[0].Alpha);
            return;
        }

        // CSS angle: 0deg = bottom->top, 90deg = left->right, 180deg = top->bottom.
        // DrawingML a:lin/@ang: 0 = left->right, 90deg (5400000) = top->bottom, 270deg = bottom->top.
        var ooxmlDeg = ((grad.AngleDeg - 90.0) % 360.0 + 360.0) % 360.0;
        var angVal = Math.Clamp((int)Math.Round(ooxmlDeg * 60000.0), 0, 21599999);

        w.WriteStartElement("a", "gradFill", NsA);
        w.WriteStartElement("a", "gsLst", NsA);
        foreach (var stop in stops)
        {
            var pos = Math.Clamp((int)Math.Round(stop.Position * 100000.0), 0, 100000);
            w.WriteStartElement("a", "gs", NsA);
            w.WriteAttributeString("pos", pos.ToString(CultureInfo.InvariantCulture));
            w.WriteStartElement("a", "srgbClr", NsA);
            w.WriteAttributeString("val", CleanHex(stop.ColorHex, "000000"));
            if (stop.Alpha < 0.996)
            {
                w.WriteStartElement("a", "alpha", NsA);
                w.WriteAttributeString("val", Math.Clamp((int)Math.Round(stop.Alpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "lin", NsA);
        w.WriteAttributeString("ang", angVal.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("scaled", "1");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteXfrm(XmlWriter w, string xfrmNs, double x, double y, double width, double height, double rotationDeg)
    {
        var prefix = xfrmNs == NsP ? "p" : "a";
        w.WriteStartElement(prefix, "xfrm", xfrmNs);
        if (Math.Abs(rotationDeg) > 0.01)
            w.WriteAttributeString("rot", ((int)Math.Round(((rotationDeg % 360.0) + 360.0) % 360.0 * 60000.0)).ToString(CultureInfo.InvariantCulture));
        w.WriteStartElement("a", "off", NsA);
        w.WriteAttributeString("x", ToEmu(x).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("y", ToEmu(y).ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteStartElement("a", "ext", NsA);
        w.WriteAttributeString("cx", Math.Max(6350, ToEmu(width)).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("cy", Math.Max(6350, ToEmu(height)).ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteSolidRgbFill(XmlWriter w, string hex, double alpha = 1.0)
    {
        w.WriteStartElement("a", "solidFill", NsA);
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(hex, "000000"));
        if (alpha < 0.996)
        {
            w.WriteStartElement("a", "alpha", NsA);
            w.WriteAttributeString("val", Math.Clamp((int)Math.Round(alpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteRel(XmlWriter w, string id, string type, string target, bool external = false)
    {
        w.WriteStartElement("Relationship", NsRel);
        w.WriteAttributeString("Id", id);
        w.WriteAttributeString("Type", type);
        w.WriteAttributeString("Target", target);
        if (external) w.WriteAttributeString("TargetMode", "External");
        w.WriteEndElement();
    }

    private static bool IsExternalHyperlink(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return false;
        var s = href.Trim();
        return s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLanguageTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "en-US";
        var s = raw.Trim();
        if (s.Contains('-')) return s;
        return s.ToLowerInvariant() switch
        {
            "en" => "en-US",
            "fr" => "fr-FR",
            "de" => "de-DE",
            "es" => "es-ES",
            "ja" => "ja-JP",
            "zh" => "zh-CN",
            _ => s,
        };
    }

    private static string SanitizeXmlText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb?.Append(ch);
                sb?.Append(text[i + 1]);
                i++;
                continue;
            }
            var valid = ch == 0x09 || ch == 0x0A || ch == 0x0D || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD);
            if (!valid)
            {
                sb ??= new StringBuilder(text, 0, i, text.Length);
                continue;
            }
            sb?.Append(ch);
        }
        return sb is null ? text : sb.ToString();
    }

    private static long ToEmu(double logicalPx)
        => (long)Math.Round(Math.Clamp(logicalPx, -10000, 10000) * EmuPerLogicalPixel);

    private static string CleanHex(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var s = raw.Trim().TrimStart('#');
        if (s.Length == 3 && s.All(Uri.IsHexDigit))
            return string.Create(6, s, static (span, src) =>
            {
                span[0] = span[1] = char.ToUpperInvariant(src[0]);
                span[2] = span[3] = char.ToUpperInvariant(src[1]);
                span[4] = span[5] = char.ToUpperInvariant(src[2]);
            });
        return s.Length == 6 && s.All(Uri.IsHexDigit) ? s.ToUpperInvariant() : fallback;
    }

    private static string StripInlineMarkdown(string md)
        => md.Replace("**", string.Empty, StringComparison.Ordinal)
             .Replace("__", string.Empty, StringComparison.Ordinal)
             .Replace("`", string.Empty, StringComparison.Ordinal)
             .Trim();

    private static bool HasSvgAnimation(string svgMarkup)
        => svgMarkup.Contains("<animate", StringComparison.OrdinalIgnoreCase)
           || svgMarkup.Contains("<set", StringComparison.OrdinalIgnoreCase)
           || svgMarkup.Contains("@keyframes", StringComparison.OrdinalIgnoreCase);

    internal static byte[]? SanitizeStaticSvgBytes(string svgMarkup)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var reader = XmlReader.Create(new StringReader(svgMarkup), settings);
            var doc = System.Xml.Linq.XDocument.Load(reader);
            if (doc.Root is null || !string.Equals(doc.Root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
                return null;

            SanitizeSvgElement(doc.Root);
            using var ms = new MemoryStream();
            using (var writer = XmlWriter.Create(ms, XmlSettings))
            {
                doc.Save(writer);
            }

            return ms.ToArray();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static void SanitizeSvgElement(System.Xml.Linq.XElement element)
    {
        // Remove forbidden active/animation/external elements.
        var toRemove = element.Elements().Where(static child =>
        {
            var local = child.Name.LocalName.ToLowerInvariant();
            return local is "script" or "foreignobject" or "iframe" or "object" or "embed"
                or "animate" or "animatemotion" or "animatetransform" or "set";
        }).ToList();

        foreach (var bad in toRemove) bad.Remove();

        // Remove on* event handlers and external/javascript hrefs/srcs.
        var badAttrs = element.Attributes().Where(static attr =>
        {
            var local = attr.Name.LocalName.ToLowerInvariant();
            if (local.StartsWith("on", StringComparison.Ordinal)) return true;
            if (local is "href" or "src" or "action" or "formaction")
            {
                var v = attr.Value.Trim();
                // Allow only local fragment refs (#id); refuse external URLs, file://, javascript:, data:.
                return !v.StartsWith('#');
            }

            return false;
        }).ToList();

        foreach (var badAttr in badAttrs) badAttr.Remove();

        foreach (var child in element.Elements().ToList())
        {
            SanitizeSvgElement(child);
        }
    }

    private static bool TryDecodeImageDataUri(string src, byte[] fallbackPng, out SlidesPptxImageInput image)
    {
        image = null!;
        if (!src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        var comma = src.IndexOf(',');
        if (comma < 0) return false;
        var header = src[5..comma].ToLowerInvariant();
        var payload = src[(comma + 1)..];
        try
        {
            if (header.StartsWith("image/png;base64", StringComparison.Ordinal))
            {
                image = new SlidesPptxImageInput(Convert.FromBase64String(payload));
                return true;
            }

            if (header.StartsWith("image/svg+xml;base64", StringComparison.Ordinal))
            {
                var svgText = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                var cleanSvg = SanitizeStaticSvgBytes(svgText);
                if (cleanSvg is null) return false;
                image = new SlidesPptxImageInput(fallbackPng, cleanSvg);
                return true;
            }

            if (header.StartsWith("image/svg+xml", StringComparison.Ordinal))
            {
                var svgText = Uri.UnescapeDataString(payload);
                var cleanSvg = SanitizeStaticSvgBytes(svgText);
                if (cleanSvg is null) return false;
                image = new SlidesPptxImageInput(fallbackPng, cleanSvg);
                return true;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        return false;
    }

    // Valid 1x1 transparent PNG used only for structural fallback when no browser PNG was captured.
    internal static readonly byte[] MinimalTransparentPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
}
