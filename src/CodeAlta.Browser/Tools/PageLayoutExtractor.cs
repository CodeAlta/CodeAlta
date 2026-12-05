using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;

namespace CodeAlta.Browser.Tools;

/// <summary>Options controlling sealed-browser DOM geometry measurement and clipped island capture.</summary>
public sealed record PageLayoutExtractOptions
{
    /// <summary>Gets the default extraction options (1920x1080 logical viewport, 2x island captures).</summary>
    public static PageLayoutExtractOptions Default { get; } = new();

    /// <summary>Gets the viewport width in CSS pixels.</summary>
    public int ViewportWidth { get; init; } = 1920;

    /// <summary>Gets the viewport height in CSS pixels.</summary>
    public int ViewportHeight { get; init; } = 1080;

    /// <summary>Gets the device scale factor used for clipped island PNG captures (1.0 to 4.0).</summary>
    public double IslandDeviceScaleFactor { get; init; } = 2.0;

    /// <summary>Gets the maximum pixel budget per captured island PNG.</summary>
    public long MaximumIslandPixels { get; init; } = 16_000_000;

    /// <summary>Gets the maximum number of clipped island captures allowed per document.</summary>
    public int MaximumIslandCount { get; init; } = 32;

    /// <summary>Gets whether to capture PNG screenshots of marked island elements (disable for fast geometry/overflow checks).</summary>
    public bool CaptureIslands { get; init; } = true;

    /// <summary>Gets whether to capture a single full-viewport 2x PNG screenshot of the entire slide (used by Visual Copy PPTX).</summary>
    public bool CaptureFullSlideImage { get; init; }

    /// <summary>Gets the optional animation seek position in milliseconds; null seeks animations to their finished resting state.</summary>
    public double? StillTimeMilliseconds { get; init; }

    /// <summary>Gets how long fonts and images have to finish loading before failing closed.</summary>
    public TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the total wall-clock budget for the extraction, including browser startup.</summary>
    public TimeSpan Timeout { get; init; } = PagePrinter.DefaultTimeout;
}

/// <summary>Axis-aligned bounding box in CSS pixels relative to the document viewport.</summary>
public sealed record MeasuredRect(double X, double Y, double Width, double Height);

/// <summary>One color stop inside a measured CSS linear gradient (<see cref="Position"/> in <c>0..1</c>).</summary>
public sealed record MeasuredGradientStop(double Position, string ColorHex, double Alpha = 1.0);

/// <summary>A measured CSS linear gradient in CSS degrees.</summary>
public sealed record MeasuredLinearGradient(double AngleDeg, IReadOnlyList<MeasuredGradientStop> Stops);

/// <summary>An outer drop shadow measured from CSS <c>box-shadow</c>.</summary>
public sealed record MeasuredShadow(double OffsetXPx, double OffsetYPx, double BlurPx, string ColorHex, double Alpha = 0.3);

/// <summary>Padding insets measured in CSS pixels.</summary>
public sealed record MeasuredInsets(double LeftPx = 0, double TopPx = 0, double RightPx = 0, double BottomPx = 0);

/// <summary>One edge of a measured CSS border.</summary>
public sealed record MeasuredBorderSide(double WidthPx, string ColorHex, double Alpha = 1.0);

/// <summary>Resolved CSS visual styling measured on a chart container.</summary>
public sealed record MeasuredChartStyle(
    string TextColorHex,
    string MutedColorHex,
    string GridlineColorHex,
    double GridlineAlpha,
    string FontFamily,
    IReadOnlyList<string> SeriesColorsHex,
    double TitleFontSizePx = 24,
    double AxisFontSizePx = 16,
    double LegendFontSizePx = 17);

/// <summary>A single styled text run measured inside a paragraph.</summary>
public sealed record MeasuredTextRun(
    string Text,
    string FontFamily,
    double FontSizePx,
    int FontWeight,
    bool Italic,
    bool Underline,
    bool Strikethrough,
    string ColorHex,
    double? LetterSpacingPx,
    string? Href,
    double ColorAlpha = 1.0,
    bool AllCaps = false,
    MeasuredLinearGradient? TextGradient = null,
    string? HighlightHex = null,
    double HighlightAlpha = 1.0,
    bool LineBreakAfter = false,
    int BaselinePercent = 0);

/// <summary>A measured paragraph of styled text runs.</summary>
public sealed record MeasuredParagraph(
    string Align,
    double LineHeightPx,
    double SpaceBeforePx,
    double SpaceAfterPx,
    string? ListKind,
    int ListLevel,
    IReadOnlyList<MeasuredTextRun> Runs,
    double MarginLeftPx = 0,
    double IndentPx = 0,
    string? BulletColorHex = null,
    int? OrderedStartAt = null);

/// <summary>A measured HTML table cell.</summary>
public sealed record MeasuredTableCell(
    int Row,
    int Column,
    int RowSpan,
    int ColSpan,
    bool IsHeader,
    string? FillHex,
    string? BorderColorHex,
    double BorderWidthPx,
    IReadOnlyList<MeasuredParagraph> Paragraphs,
    double FillAlpha = 1.0,
    MeasuredInsets? Padding = null,
    string VerticalAlign = "top",
    MeasuredBorderSide? BorderTop = null,
    MeasuredBorderSide? BorderRight = null,
    MeasuredBorderSide? BorderBottom = null,
    MeasuredBorderSide? BorderLeft = null);

/// <summary>A measured DOM element with bounding geometry, computed paint, and structured content.</summary>
public sealed record MeasuredElementBox(
    string? ElementId,
    string TagName,
    IReadOnlyDictionary<string, string> DataAttributes,
    int ZIndex,
    MeasuredRect Bounds,
    double RotationDeg,
    double Opacity,
    string? FillHex,
    string? StrokeHex,
    double StrokeWidthPx,
    double CornerRadiusPx,
    IReadOnlyList<MeasuredParagraph>? Paragraphs,
    IReadOnlyList<MeasuredTableCell>? TableCells,
    IReadOnlyList<double>? ColumnWidthsPx,
    IReadOnlyList<double>? RowHeightsPx,
    string? ImageSrc,
    string? AltText,
    string? ObjectFit,
    string? InlineSvgMarkup,
    bool MarkedAsCaptureIsland,
    string? CaptureId,
    double FillAlpha = 1.0,
    MeasuredLinearGradient? FillGradient = null,
    double StrokeAlpha = 1.0,
    MeasuredShadow? Shadow = null,
    MeasuredInsets? TextInsets = null,
    string VerticalAnchor = "top",
    bool NoWrap = false,
    bool AutoFitText = false,
    bool IsEllipse = false,
    double NaturalWidth = 0,
    double NaturalHeight = 0,
    double ObjectPositionX = 0.5,
    double ObjectPositionY = 0.5,
    MeasuredChartStyle? ChartStyle = null);

/// <summary>A clipped PNG screenshot captured from a marked island element.</summary>
public sealed record MeasuredIslandCapture(
    string CaptureId,
    MeasuredRect Bounds,
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight);

/// <summary>Generic browser-measured layout snapshot of a single self-contained HTML document.</summary>
public sealed record MeasuredDocumentLayout(
    int ViewportWidth,
    int ViewportHeight,
    string? BackgroundHex,
    IReadOnlyList<MeasuredElementBox> Elements,
    IReadOnlyList<MeasuredIslandCapture> IslandCaptures,
    IReadOnlyList<string> MissingFontFamilies,
    byte[]? FullSlidePngBytes = null,
    double OverflowRightPx = 0,
    double OverflowBottomPx = 0,
    MeasuredLinearGradient? BackgroundGradient = null,
    byte[]? BackgroundImagePngBytes = null,
    bool? IsDark = null);

/// <summary>Measured canvas overflow result for one document in a batch overflow check.</summary>
public sealed record BatchOverflowMeasurement(
    double OverflowRightPx,
    double OverflowBottomPx,
    string? Error = null);

/// <summary>Input slide document for <see cref="PageLayoutExtractor.RenderSlidePreviewsBatchAsync"/>.</summary>
public sealed record SlidePreviewDocument(
    string Id,
    int Index,
    string Title,
    ReadOnlyMemory<byte> BundledHtml);

/// <summary>Options controlling batch slide preview PNG and contact-sheet rendering.</summary>
public sealed record SlidePreviewRenderOptions
{
    /// <summary>Gets the logical canvas width in CSS pixels (default 1920).</summary>
    public int ViewportWidth { get; init; } = 1920;

    /// <summary>Gets the logical canvas height in CSS pixels (default 1080).</summary>
    public int ViewportHeight { get; init; } = 1080;

    /// <summary>Gets the PNG capture scale relative to canvas size (0.25 to 1.0; default 0.5).</summary>
    public double Scale { get; init; } = 0.5;

    /// <summary>Gets the optional animation/shader seek time in milliseconds; null seeks animations to resting state.</summary>
    public double? StillTimeMilliseconds { get; init; }

    /// <summary>Gets whether to compose labeled grid contact-sheet PNGs (default true).</summary>
    public bool BuildContactSheets { get; init; } = true;

    /// <summary>Gets the number of columns per contact sheet (1 to 4; default 3).</summary>
    public int Columns { get; init; } = 3;

    /// <summary>Gets the maximum number of slides per contact sheet (1 to 16; default 9).</summary>
    public int PerSheet { get; init; } = 9;

    /// <summary>Gets the maximum parallel browser worker tabs inside the single sealed browser (default 4).</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>Gets the per-slide font/image readiness timeout.</summary>
    public TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>One rendered contact-sheet PNG covering a slice of slides.</summary>
public sealed record SlideContactSheetImage(
    int Index,
    IReadOnlyList<string> SlideIds,
    byte[] PngBytes);

/// <summary>Result of <see cref="PageLayoutExtractor.RenderSlidePreviewsBatchAsync"/>.</summary>
public sealed record SlidePreviewBatchResult(
    IReadOnlyList<byte[]?> SlidePngs,
    IReadOnlyList<SlideContactSheetImage> ContactSheets);

/// <summary>
/// Measures DOM geometry, computed typography, table structure, and clipped PNG island captures for a single
/// self-contained HTML document inside a sealed loopback Chromium browser (sharing <see cref="PagePrinter"/>'s
/// single-URL network isolation).
/// </summary>
public static class PageLayoutExtractor
{
    /// <summary>Gets whether a Chromium browser is available on this computer for layout measurement.</summary>
    public static bool IsAvailable => PagePrinter.IsAvailable;

    /// <summary>Mounts a single self-contained HTML document in a sealed browser and extracts its measured layout.</summary>
    /// <param name="selfContainedHtml">UTF-8 bytes of one self-contained HTML document (with all approved CSS/images/fonts inlined).</param>
    /// <param name="options">Viewport, animation phase, readiness timeout, and capture budget options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The measured layout and clipped island captures.</returns>
    /// <exception cref="PagePrintException">No browser is available, readiness timed out, or extraction failed.</exception>
    public static Task<MeasuredDocumentLayout> ExtractAsync(
        ReadOnlyMemory<byte> selfContainedHtml,
        PageLayoutExtractOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return PagePrinter.FindBrowser() is { } browser
            ? ExtractAsync(browser, selfContainedHtml, options, cancellationToken)
            : Task.FromException<MeasuredDocumentLayout>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));
    }

    internal static Task<MeasuredDocumentLayout> ExtractAsync(
        InstalledBrowser browser,
        ReadOnlyMemory<byte> selfContainedHtml,
        PageLayoutExtractOptions options,
        CancellationToken cancellationToken)
    {
        var viewportWidth = Math.Clamp(options.ViewportWidth, 160, 8192);
        var viewportHeight = Math.Clamp(options.ViewportHeight, 120, 8192);
        var scale = Math.Clamp(options.IslandDeviceScaleFactor, 1.0, 4.0);
        var readinessMs = Math.Clamp((int)options.ReadinessTimeout.TotalMilliseconds, 500, 30_000);
        var stillArg = options.StillTimeMilliseconds is { } still
            ? still.ToString("R", CultureInfo.InvariantCulture)
            : "null";
        var readinessScript = BuildReadinessScript(readinessMs, stillArg);

        return PagePrinter.RunSealedAsync(browser, selfContainedHtml, options.Timeout, async (page, token) =>
        {
            await page.EmulateAsync(new EmulationSettings
            {
                Viewport = (viewportWidth, viewportHeight, 1.0, false, false, viewportWidth > viewportHeight),
            }, token).ConfigureAwait(false);
            return await MeasureLoadedPageAsync(page, options, viewportWidth, viewportHeight, scale, readinessScript, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>
    /// Extracts measured DOM layouts across a batch of self-contained HTML documents using a single sealed loopback
    /// Chromium browser, reporting per-document progress and honoring cancellation between documents.
    /// </summary>
    public static Task<IReadOnlyList<MeasuredDocumentLayout>> ExtractBatchAsync(
        IReadOnlyList<ReadOnlyMemory<byte>> documents,
        PageLayoutExtractOptions options,
        Action<int, int>? onProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(options);
        if (documents.Count == 0)
            return Task.FromResult<IReadOnlyList<MeasuredDocumentLayout>>([]);
        if (PagePrinter.FindBrowser() is not { } browser)
            return Task.FromException<IReadOnlyList<MeasuredDocumentLayout>>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));

        var viewportWidth = Math.Clamp(options.ViewportWidth, 160, 8192);
        var viewportHeight = Math.Clamp(options.ViewportHeight, 120, 8192);
        var scale = Math.Clamp(options.IslandDeviceScaleFactor, 1.0, 4.0);
        var readinessMs = Math.Clamp((int)options.ReadinessTimeout.TotalMilliseconds, 500, 30_000);
        var stillArg = options.StillTimeMilliseconds is { } still
            ? still.ToString("R", CultureInfo.InvariantCulture)
            : "null";
        var readinessScript = BuildReadinessScript(readinessMs, stillArg);
        var totalTimeout = TimeSpan.FromSeconds(Math.Clamp(60 + documents.Count * 5, 90, 480));

        return PagePrinter.RunSealedBatchAsync<IReadOnlyList<MeasuredDocumentLayout>>(browser, totalTimeout, async (context, host, token) =>
        {
            var results = new MeasuredDocumentLayout[documents.Count];
            var page = await context.NewPageAsync(background: false, token).ConfigureAwait(false);
            try
            {
                await page.EmulateAsync(new EmulationSettings
                {
                    Viewport = (viewportWidth, viewportHeight, 1.0, false, false, viewportWidth > viewportHeight),
                }, token).ConfigureAwait(false);
                using var dialogs = page.AnswerDialogs(static _ => (false, null));

                for (var idx = 0; idx < documents.Count; idx++)
                {
                    token.ThrowIfCancellationRequested();
                    var uri = host.RegisterHtml(documents[idx]);
                    try
                    {
                        await page.NavigateAsync(uri.AbsoluteUri, TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
                        results[idx] = await MeasureLoadedPageAsync(page, options, viewportWidth, viewportHeight, scale, readinessScript, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        host.Unregister(uri);
                    }

                    onProgress?.Invoke(idx + 1, documents.Count);
                }

                return results;
            }
            finally
            {
                try { await page.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }, cancellationToken);
    }

    private static async Task<MeasuredDocumentLayout> MeasureLoadedPageAsync(
        IBrowserPage page,
        PageLayoutExtractOptions options,
        int viewportWidth,
        int viewportHeight,
        double scale,
        string readinessScript,
        CancellationToken token)
    {
            // Fail closed if fonts or images fail to reach readiness within ReadinessTimeout.
            string? readyRaw;
            using (var readyCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                readyCts.CancelAfter(options.ReadinessTimeout + TimeSpan.FromSeconds(2));
                readyRaw = await page.EvaluateAsync(readinessScript, isFunction: false, [], readyCts.Token).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(readyRaw))
                throw new PagePrintException("The document failed to report font and image readiness.");

            var ready = JsonSerializer.Deserialize(readyRaw, PageLayoutJsonContext.Default.ReadinessProbeResult);
            if (ready is null || !ready.Ok)
                throw new PagePrintException(ready?.Error ?? "The document did not reach font and image readiness in time.");

            var probeRaw = await page.EvaluateAsync(MeasureDomScript, isFunction: false, [], token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(probeRaw))
                throw new PagePrintException("The browser layout probe returned no data.");

            var probe = JsonSerializer.Deserialize(probeRaw, PageLayoutJsonContext.Default.DomProbeResult)
                ?? throw new PagePrintException("The browser layout probe returned invalid JSON.");

            var captures = new List<MeasuredIslandCapture>();
            var maxIslands = Math.Clamp(options.MaximumIslandCount, 0, 128);
            var markedIslands = options.CaptureIslands
                ? probe.Elements.Where(static e => e.MarkedAsCaptureIsland && !string.IsNullOrEmpty(e.CaptureId)).ToList()
                : [];
            if (markedIslands.Count > maxIslands)
                throw new PagePrintException($"Document contains {markedIslands.Count} marked capture islands, exceeding the limit ({maxIslands}).");

            foreach (var element in markedIslands)
            {
                token.ThrowIfCancellationRequested();
                var pageX = element.Bounds.X + probe.RootOffsetX;
                var pageY = element.Bounds.Y + probe.RootOffsetY;
                var clipX = Math.Max(0, pageX);
                var clipY = Math.Max(0, pageY);
                var clipRight = Math.Min(probe.RootOffsetX + viewportWidth, pageX + element.Bounds.Width);
                var clipBottom = Math.Min(probe.RootOffsetY + viewportHeight, pageY + element.Bounds.Height);
                var clipW = clipRight - clipX;
                var clipH = clipBottom - clipY;
                if (clipW < 1 || clipH < 1) continue;

                var pxW = (int)Math.Ceiling(clipW * scale);
                var pxH = (int)Math.Ceiling(clipH * scale);
                if ((long)pxW * pxH > options.MaximumIslandPixels)
                    throw new PagePrintException($"Captured island '{element.CaptureId}' ({pxW}x{pxH} px) exceeds the pixel budget ({options.MaximumIslandPixels:N0}).");

                var isolateLayer = element.DataAttributes.TryGetValue("data-layout-capture-isolated", out var isoFlag)
                    && string.Equals(isoFlag, "true", StringComparison.OrdinalIgnoreCase);

                byte[] png;
                if (isolateLayer && !string.IsNullOrWhiteSpace(element.ElementId))
                {
                    // Hide all non-background foreground layers while capturing the shader/backdrop island so editable PPTX
                    // never bakes foreground text or frames into the background picture.
                    var targetIdJson = JsonSerializer.Serialize(element.ElementId, PageLayoutJsonContext.Default.String);
                    await page.EvaluateAsync(
                        $$"""
                        (() => {
                          const target = document.querySelector('[data-alta-id=' + {{targetIdJson}} + ']');
                          const root = target ? (target.closest('.slide-root') || document.body) : document.body;
                          window.__codealtaHiddenForCapture = [];
                          for (const child of Array.from(root.children)) {
                            if (child === target || (target && child.contains(target))) continue;
                            window.__codealtaHiddenForCapture.push([child, child.style.visibility]);
                            child.style.visibility = 'hidden';
                          }
                        })()
                        """,
                        isFunction: false,
                        [],
                        token).ConfigureAwait(false);
                    try
                    {
                        png = await page.ScreenshotAsync(new ScreenshotRequest
                        {
                            Format = "png",
                            Clip = (clipX, clipY, clipW, clipH),
                            Scale = scale,
                            MaximumPixels = options.MaximumIslandPixels,
                        }, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        await page.EvaluateAsync(
                            """
                            (() => {
                              const list = window.__codealtaHiddenForCapture || [];
                              for (const [el, prev] of list) el.style.visibility = prev;
                              window.__codealtaHiddenForCapture = [];
                            })()
                            """,
                            isFunction: false,
                            [],
                            token).ConfigureAwait(false);
                    }
                }
                else
                {
                    png = await page.ScreenshotAsync(new ScreenshotRequest
                    {
                        Format = "png",
                        Clip = (clipX, clipY, clipW, clipH),
                        Scale = scale,
                        MaximumPixels = options.MaximumIslandPixels,
                    }, token).ConfigureAwait(false);
                }

                captures.Add(new MeasuredIslandCapture(
                    element.CaptureId!,
                    new MeasuredRect(clipX - probe.RootOffsetX, clipY - probe.RootOffsetY, clipW, clipH),
                    png,
                    pxW,
                    pxH));
            }

            byte[]? backgroundImagePng = null;
            if (probe.NeedsBackgroundCapture && !options.CaptureFullSlideImage && options.CaptureIslands)
            {
                token.ThrowIfCancellationRequested();
                await page.EvaluateAsync(
                    """
                    (() => {
                      const root = document.querySelector('.slide-root') || document.body;
                      window.__codealtaHiddenForBg = [];
                      for (const child of Array.from(root.children)) {
                        if (child.classList && child.classList.contains('slide-shader-bg')) continue;
                        window.__codealtaHiddenForBg.push([child, child.style.visibility]);
                        child.style.visibility = 'hidden';
                      }
                    })()
                    """,
                    isFunction: false,
                    [],
                    token).ConfigureAwait(false);
                try
                {
                    var bgX = Math.Max(0, probe.RootOffsetX);
                    var bgY = Math.Max(0, probe.RootOffsetY);
                    var bgBudget = Math.Max(options.MaximumIslandPixels, (long)viewportWidth * viewportHeight * 2L);
                    backgroundImagePng = await page.ScreenshotAsync(new ScreenshotRequest
                    {
                        Format = "png",
                        Clip = (bgX, bgY, viewportWidth, viewportHeight),
                        Scale = 1.0,
                        MaximumPixels = bgBudget,
                    }, token).ConfigureAwait(false);
                }
                finally
                {
                    await page.EvaluateAsync(
                        """
                        (() => {
                          const list = window.__codealtaHiddenForBg || [];
                          for (const [el, prev] of list) el.style.visibility = prev;
                          window.__codealtaHiddenForBg = [];
                        })()
                        """,
                        isFunction: false,
                        [],
                        token).ConfigureAwait(false);
                }
            }

            byte[]? fullSlidePng = null;
            if (options.CaptureFullSlideImage)
            {
                var fullBudget = Math.Max(options.MaximumIslandPixels, (long)viewportWidth * viewportHeight * 4L);
                fullSlidePng = await page.ScreenshotAsync(new ScreenshotRequest
                {
                    Format = "png",
                    Clip = (0, 0, viewportWidth, viewportHeight),
                    Scale = scale,
                    MaximumPixels = fullBudget,
                }, token).ConfigureAwait(false);
            }

            return new MeasuredDocumentLayout(
                viewportWidth,
                viewportHeight,
                probe.BackgroundHex,
                probe.Elements,
                captures,
                probe.MissingFontFamilies,
                fullSlidePng,
                probe.OverflowRightPx,
                probe.OverflowBottomPx,
                probe.BackgroundGradient,
                backgroundImagePng,
                probe.IsDark);
    }

    /// <summary>
    /// Measures canvas overflow across a batch of self-contained HTML documents using a single sealed loopback
    /// Chromium browser with bounded parallel worker tabs.
    /// </summary>
    public static Task<IReadOnlyList<BatchOverflowMeasurement>> MeasureOverflowBatchAsync(
        IReadOnlyList<ReadOnlyMemory<byte>> documents,
        int viewportWidth,
        int viewportHeight,
        CancellationToken cancellationToken,
        int maxConcurrency = 4)
    {
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count == 0)
            return Task.FromResult<IReadOnlyList<BatchOverflowMeasurement>>([]);
        if (PagePrinter.FindBrowser() is not { } browser)
            return Task.FromException<IReadOnlyList<BatchOverflowMeasurement>>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));

        var vw = Math.Clamp(viewportWidth, 160, 8192);
        var vh = Math.Clamp(viewportHeight, 120, 8192);
        var totalTimeout = TimeSpan.FromSeconds(Math.Clamp(30 + documents.Count * 2, 60, 240));
        var readinessScript = BuildReadinessScript(10_000, "null");

        return PagePrinter.RunSealedBatchAsync<IReadOnlyList<BatchOverflowMeasurement>>(browser, totalTimeout, async (context, host, token) =>
        {
            var results = new BatchOverflowMeasurement[documents.Count];
            var page = await context.NewPageAsync(background: false, token).ConfigureAwait(false);
            try
            {
                await page.EmulateAsync(new EmulationSettings
                {
                    Viewport = (vw, vh, 1.0, false, false, vw > vh),
                }, token).ConfigureAwait(false);
                using var dialogs = page.AnswerDialogs(static _ => (false, null));

                for (var idx = 0; idx < documents.Count; idx++)
                {
                    var uri = host.RegisterHtml(documents[idx]);
                    try
                    {
                        await page.NavigateAsync(uri.AbsoluteUri, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                        var readyRaw = await page.EvaluateAsync(readinessScript, isFunction: false, [], token).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(readyRaw))
                        {
                            results[idx] = new BatchOverflowMeasurement(0, 0, "Document readiness probe returned no data.");
                            continue;
                        }

                        var probeRaw = await page.EvaluateAsync(MeasureOverflowOnlyScript, isFunction: false, [], token).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(probeRaw))
                        {
                            results[idx] = new BatchOverflowMeasurement(0, 0, "Overflow probe returned no data.");
                            continue;
                        }

                        var probe = JsonSerializer.Deserialize(probeRaw, PageLayoutJsonContext.Default.OverflowProbeResult);
                        results[idx] = probe is not null
                            ? new BatchOverflowMeasurement(probe.OverflowRightPx, probe.OverflowBottomPx)
                            : new BatchOverflowMeasurement(0, 0, "Overflow probe returned invalid JSON.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        results[idx] = new BatchOverflowMeasurement(0, 0, ex.Message);
                    }
                    finally
                    {
                        host.Unregister(uri);
                    }
                }

                return results;
            }
            finally
            {
                try { await page.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Renders a batch of self-contained slide HTML documents to PNG images and optional labeled grid contact sheets
    /// inside a single sealed loopback Chromium browser.
    /// </summary>
    public static Task<SlidePreviewBatchResult> RenderSlidePreviewsBatchAsync(
        IReadOnlyList<SlidePreviewDocument> slides,
        SlidePreviewRenderOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slides);
        ArgumentNullException.ThrowIfNull(options);
        if (slides.Count == 0)
            return Task.FromResult(new SlidePreviewBatchResult([], []));
        if (PagePrinter.FindBrowser() is not { } browser)
            return Task.FromException<SlidePreviewBatchResult>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));

        var vw = Math.Clamp(options.ViewportWidth, 160, 8192);
        var vh = Math.Clamp(options.ViewportHeight, 120, 8192);
        var scale = Math.Clamp(options.Scale, 0.25, 1.0);
        var cols = Math.Clamp(options.Columns, 1, 4);
        var perSheet = Math.Clamp(options.PerSheet, 1, 16);
        var readinessMs = Math.Clamp((int)options.ReadinessTimeout.TotalMilliseconds, 500, 30_000);
        var stillArg = options.StillTimeMilliseconds is { } still
            ? still.ToString("R", CultureInfo.InvariantCulture)
            : "null";
        var readinessScript = BuildReadinessScript(readinessMs, stillArg);
        var totalTimeout = TimeSpan.FromSeconds(Math.Clamp(45 + slides.Count * 3, 90, 300));

        return PagePrinter.RunSealedBatchAsync(browser, totalTimeout, async (context, host, token) =>
        {
            var slidePngs = new byte[]?[slides.Count];
            // Use one foreground tab inside the single sealed browser so Chromium never stalls Page.captureScreenshot
            // or requestAnimationFrame on background-throttled tabs.
            var page = await context.NewPageAsync(background: false, token).ConfigureAwait(false);
            try
            {
                await page.EmulateAsync(new EmulationSettings
                {
                    Viewport = (vw, vh, 1.0, false, false, vw > vh),
                }, token).ConfigureAwait(false);
                using var dialogs = page.AnswerDialogs(static _ => (false, null));

                for (var idx = 0; idx < slides.Count; idx++)
                {
                    var uri = host.RegisterHtml(slides[idx].BundledHtml);
                    try
                    {
                        await page.NavigateAsync(uri.AbsoluteUri, TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
                        _ = await page.EvaluateAsync(readinessScript, isFunction: false, [], token).ConfigureAwait(false);
                        slidePngs[idx] = await page.ScreenshotAsync(new ScreenshotRequest
                        {
                            Format = "png",
                            Clip = (0, 0, vw, vh),
                            Scale = scale,
                            MaximumPixels = 16_000_000,
                        }, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        slidePngs[idx] = null;
                    }
                    finally
                    {
                        host.Unregister(uri);
                    }
                }

                var contactSheets = new List<SlideContactSheetImage>();
                if (options.BuildContactSheets)
                {
                    var totalSheets = (slides.Count + perSheet - 1) / perSheet;
                    var tileW = cols <= 2 ? 840 : cols == 3 ? 620 : 480;
                    var sheetW = cols * tileW + (cols + 1) * 20;
                    await page.EmulateAsync(new EmulationSettings
                    {
                        Viewport = (sheetW, 1200, 1.0, false, false, true),
                    }, token).ConfigureAwait(false);

                    var sheetReadyScript = BuildReadinessScript(10_000, "null");
                    for (var s = 0; s < totalSheets; s++)
                    {
                        var start = s * perSheet;
                        var count = Math.Min(perSheet, slides.Count - start);
                        var chunkIds = new List<string>(count);
                        var sheetHtml = BuildContactSheetHtml(slides, slidePngs, start, count, s + 1, totalSheets, cols, tileW, vw, vh, chunkIds);
                        var sheetUri = host.RegisterHtml(Encoding.UTF8.GetBytes(sheetHtml));
                        try
                        {
                            await page.NavigateAsync(sheetUri.AbsoluteUri, TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
                            _ = await page.EvaluateAsync(sheetReadyScript, isFunction: false, [], token).ConfigureAwait(false);
                            var png = await page.ScreenshotAsync(new ScreenshotRequest
                            {
                                Format = "png",
                                FullPage = true,
                                MaximumPixels = PagePrinter.MaximumPixels,
                            }, token).ConfigureAwait(false);
                            contactSheets.Add(new SlideContactSheetImage(s + 1, chunkIds, png));
                        }
                        finally
                        {
                            host.Unregister(sheetUri);
                        }
                    }
                }

                return new SlidePreviewBatchResult(slidePngs, contactSheets);
            }
            finally
            {
                try { await page.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }, cancellationToken);
    }

    private static string BuildContactSheetHtml(
        IReadOnlyList<SlidePreviewDocument> slides,
        byte[]?[] slidePngs,
        int start,
        int count,
        int sheetNumber,
        int totalSheets,
        int cols,
        int tileW,
        int canvasW,
        int canvasH,
        List<string> chunkIds)
    {
        var tileH = Math.Max(120, (int)Math.Round(tileW * (double)canvasH / Math.Max(1, canvasW)));
        var sb = new StringBuilder(count * 32_768 + 2048);
        sb.Append($$"""
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8" />
        <style>
          * { box-sizing: border-box; }
          html, body { margin: 0; padding: 0; background: #0b0f19; color: #e2e8f0; font-family: 'Segoe UI', -apple-system, system-ui, sans-serif; }
          .sheet { padding: 18px 20px 24px 20px; }
          .hdr { display: flex; justify-content: space-between; align-items: baseline; margin: 0 0 14px 0; padding-bottom: 10px; border-bottom: 1px solid rgba(148,163,184,0.2); }
          .hdr h1 { margin: 0; font-size: 18px; font-weight: 600; color: #f8fafc; letter-spacing: 0.01em; }
          .hdr span { font-size: 14px; color: #94a3b8; font-variant-numeric: tabular-nums; }
          .grid { display: grid; grid-template-columns: repeat({{cols}}, {{tileW}}px); gap: 20px; }
          .card { background: #111827; border: 1px solid rgba(148,163,184,0.22); border-radius: 10px; overflow: hidden; display: flex; flex-direction: column; }
          .thumb { width: {{tileW}}px; height: {{tileH}}px; background: #020617; display: flex; align-items: center; justify-content: center; overflow: hidden; }
          .thumb img { width: 100%; height: 100%; object-fit: contain; display: block; }
          .thumb .err { color: #f87171; font-size: 15px; padding: 16px; text-align: center; }
          .cap { display: flex; align-items: center; gap: 8px; padding: 8px 12px; font-size: 13px; line-height: 1.25; border-top: 1px solid rgba(148,163,184,0.14); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
          .num { display: inline-block; padding: 2px 7px; border-radius: 5px; background: rgba(56,189,248,0.18); color: #38bdf8; font-weight: 700; font-variant-numeric: tabular-nums; flex: 0 0 auto; }
          .sid { color: #cbd5e1; font-family: ui-monospace, Consolas, monospace; font-size: 12px; flex: 0 0 auto; }
          .ttl { color: #94a3b8; overflow: hidden; text-overflow: ellipsis; }
        </style>
        </head>
        <body>
          <div class="sheet">
            <div class="hdr">
              <h1>Slide Preview Sheet {{sheetNumber}} / {{totalSheets}}</h1>
              <span>Slides {{start + 1}}–{{start + count}} of {{slides.Count}} · {{canvasW}}×{{canvasH}}</span>
            </div>
            <div class="grid">
        """);

        for (var i = start; i < start + count; i++)
        {
            var slide = slides[i];
            chunkIds.Add(slide.Id);
            var png = slidePngs[i];
            sb.Append("      <div class=\"card\"><div class=\"thumb\">");
            if (png is { Length: > 0 })
            {
                sb.Append("<img src=\"data:image/png;base64,").Append(Convert.ToBase64String(png)).Append("\" alt=\"\" />");
            }
            else
            {
                sb.Append("<div class=\"err\">Render failed</div>");
            }

            sb.Append("</div><div class=\"cap\"><span class=\"num\">")
              .Append((slide.Index + 1).ToString("D2", CultureInfo.InvariantCulture))
              .Append("</span><span class=\"sid\">")
              .Append(WebUtility.HtmlEncode(slide.Id))
              .Append("</span><span class=\"ttl\">")
              .Append(WebUtility.HtmlEncode(slide.Title))
              .Append("</span></div></div>\n");
        }

        sb.Append("""
            </div>
          </div>
        </body>
        </html>
        """);
        return sb.ToString();
    }

    private static string BuildReadinessScript(int timeoutMs, string stillTimeExpr)
        => $$"""
        (async () => {
          const deadline = Date.now() + {{timeoutMs}};
          const remaining = () => Math.max(1, deadline - Date.now());
          const withTimeout = (p, label) => Promise.race([
            p,
            new Promise((_, reject) => setTimeout(() => reject(new Error(label + ' timed out after {{timeoutMs}}ms')), remaining()))
          ]);
          try {
            if (document.fonts && document.fonts.ready) {
              await withTimeout(document.fonts.ready, 'document.fonts.ready');
            }
            const imgs = Array.from(document.images || []);
            for (const img of imgs) {
              if (!img.complete) {
                await withTimeout(new Promise((res, rej) => {
                  img.addEventListener('load', res, { once: true });
                  img.addEventListener('error', () => rej(new Error('Image failed to load: ' + (img.getAttribute('src') || 'inline'))), { once: true });
                }), 'image.load');
              }
              if (img.naturalWidth === 0) {
                throw new Error('Image failed to load or is corrupt: ' + (img.getAttribute('src') || 'inline'));
              }
              if (typeof img.decode === 'function') {
                await withTimeout(img.decode(), 'image.decode');
              }
            }
            const stillMs = {{stillTimeExpr}};
            const anims = typeof document.getAnimations === 'function' ? document.getAnimations() : [];
            for (const anim of anims) {
              try {
                anim.pause();
                if (stillMs !== null) {
                  anim.currentTime = stillMs;
                } else {
                  const timing = anim.effect && anim.effect.getComputedTiming ? anim.effect.getComputedTiming() : null;
                  const endTime = timing && Number.isFinite(timing.endTime) ? timing.endTime : 0;
                  anim.currentTime = endTime;
                }
              } catch { }
            }
            const svgs = Array.from(document.querySelectorAll('svg'));
            for (const svg of svgs) {
              try {
                if (typeof svg.pauseAnimations === 'function') svg.pauseAnimations();
                const targetMs = stillMs !== null ? stillMs : Number(svg.getAttribute('data-still-ms') || '0');
                if (typeof svg.setCurrentTime === 'function' && Number.isFinite(targetMs)) {
                  svg.setCurrentTime(targetMs / 1000);
                }
              } catch { }
            }
            if (typeof window.__codealtaFreezeShadersAsync === 'function') {
              await withTimeout(window.__codealtaFreezeShadersAsync(stillMs), 'shaders.freeze');
            } else if (typeof window.__codealtaSeekShaders === 'function') {
              try { window.__codealtaSeekShaders(stillMs); } catch { }
            }
            await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
            return { ok: true, error: null };
          } catch (err) {
            return { ok: false, error: err && err.message ? String(err.message) : String(err) };
          }
        })()
        """;

    private const string MeasureDomScript = """
        (() => {
          // 1x1 offscreen sRGB canvas for universal CSS Color 4 resolution (rgb, rgba, hsl, oklch, lab, color(srgb ...), color-mix).
          const colorCanvas = document.createElement('canvas');
          colorCanvas.width = 1;
          colorCanvas.height = 1;
          const colorCtx = colorCanvas.getContext('2d', { willReadFrequently: true });
          const hexByte = (n) => Math.max(0, Math.min(255, Math.round(n))).toString(16).padStart(2, '0').toUpperCase();

          const parseColor = (raw) => {
            if (!raw) return null;
            const s = String(raw).trim();
            if (!s || s === 'transparent' || s === 'none' || s === 'initial' || s === 'inherit') return null;
            if (!colorCtx) return null;
            colorCtx.clearRect(0, 0, 1, 1);
            colorCtx.fillStyle = 'rgba(0, 0, 0, 0)';
            colorCtx.fillStyle = s;
            colorCtx.fillRect(0, 0, 1, 1);
            const d = colorCtx.getImageData(0, 0, 1, 1).data;
            const a = d[3] / 255;
            if (!Number.isFinite(a) || a <= 0.004) return null;
            return { hex: '#' + hexByte(d[0]) + hexByte(d[1]) + hexByte(d[2]), alpha: Math.round(a * 1000) / 1000, r: d[0], g: d[1], b: d[2] };
          };

          const resolveCssVarColor = (el, expr) => {
            if (!expr) return null;
            const direct = parseColor(expr);
            if (direct) return direct;
            const probe = document.createElement('span');
            probe.style.display = 'none';
            probe.style.color = expr;
            el.appendChild(probe);
            const resolved = getComputedStyle(probe).color;
            probe.remove();
            return parseColor(resolved);
          };

          const splitTopLevel = (str, sep = ',') => {
            const out = [];
            let depth = 0, start = 0, inStr = null;
            for (let i = 0; i < str.length; i++) {
              const ch = str[i];
              if (inStr) {
                if (ch === inStr && str[i - 1] !== '\\') inStr = null;
                continue;
              }
              if (ch === '"' || ch === "'") { inStr = ch; continue; }
              if (ch === '(') depth++;
              else if (ch === ')') depth = Math.max(0, depth - 1);
              else if (ch === sep && depth === 0) {
                out.push(str.slice(start, i).trim());
                start = i + 1;
              }
            }
            if (start < str.length) out.push(str.slice(start).trim());
            return out.filter(Boolean);
          };

          const parseSingleLinearGradient = (layer) => {
            if (!layer) return null;
            const m = layer.trim().match(/^linear-gradient\(([\s\S]+)\)$/i);
            if (!m) return null;
            const parts = splitTopLevel(m[1], ',');
            if (parts.length < 2) return null;
            let angleDeg = 180;
            let startIdx = 0;
            const first = parts[0].trim().toLowerCase();
            if (/^-?[\d.]+(?:deg|rad|grad|turn)$/.test(first)) {
              const val = parseFloat(first);
              if (first.endsWith('rad')) angleDeg = val * (180 / Math.PI);
              else if (first.endsWith('grad')) angleDeg = val * 0.9;
              else if (first.endsWith('turn')) angleDeg = val * 360;
              else angleDeg = val;
              startIdx = 1;
            } else if (first.startsWith('to ')) {
              const dir = first.slice(3).trim().replace(/\s+/g, ' ');
              const map = {
                'top': 0, 'right': 90, 'bottom': 180, 'left': 270,
                'top right': 45, 'right top': 45, 'bottom right': 135, 'right bottom': 135,
                'bottom left': 225, 'left bottom': 225, 'top left': 315, 'left top': 315
              };
              angleDeg = map[dir] !== undefined ? map[dir] : 180;
              startIdx = 1;
            }
            const rawStops = parts.slice(startIdx);
            if (rawStops.length < 2) return null;
            const stops = [];
            for (const rs of rawStops) {
              // Extract trailing percentage if present (outside parentheses).
              let lastSpace = -1, depth = 0;
              for (let i = 0; i < rs.length; i++) {
                if (rs[i] === '(') depth++;
                else if (rs[i] === ')') depth = Math.max(0, depth - 1);
                else if (/\s/.test(rs[i]) && depth === 0) lastSpace = i;
              }
              let colorPart = rs.trim();
              let pos = null;
              if (lastSpace > 0) {
                const tail = rs.slice(lastSpace + 1).trim();
                if (/^-?[\d.]+%$/.test(tail)) {
                  pos = Math.max(0, Math.min(1, parseFloat(tail) / 100));
                  colorPart = rs.slice(0, lastSpace).trim();
                }
              }
              const col = parseColor(colorPart);
              if (!col) {
                if (colorPart.toLowerCase() === 'transparent') {
                  stops.push({ position: pos, colorHex: '#000000', alpha: 0 });
                }
                continue;
              }
              stops.push({ position: pos, colorHex: col.hex, alpha: col.alpha });
            }
            if (stops.length < 2) return null;
            if (stops[0].position === null) stops[0].position = 0;
            if (stops[stops.length - 1].position === null) stops[stops.length - 1].position = 1;
            let lastDefined = 0;
            for (let i = 1; i < stops.length; i++) {
              if (stops[i].position !== null) {
                const count = i - lastDefined;
                if (count > 1) {
                  const p0 = stops[lastDefined].position;
                  const p1 = stops[i].position;
                  for (let k = 1; k < count; k++) {
                    stops[lastDefined + k].position = p0 + ((p1 - p0) * k) / count;
                  }
                }
                lastDefined = i;
              }
            }
            return { angleDeg, stops };
          };

          const parseBoxShadow = (raw) => {
            if (!raw || raw === 'none') return null;
            const layers = splitTopLevel(raw, ',');
            for (const layer of layers) {
              if (/\binset\b/i.test(layer)) continue;
              // Extract color token (rgb/rgba/color/hex) and numeric lengths.
              let colorStr = null;
              const cleaned = layer.replace(/(?:rgba?|hsla?|oklch|oklab|lab|lch|color)\([^)]+\)|#[0-9a-f]{3,8}\b/gi, (m) => {
                if (!colorStr) colorStr = m;
                return '';
              });
              const col = parseColor(colorStr);
              if (!col || col.alpha <= 0.02) continue;
              const nums = cleaned.match(/-?[\d.]+px/gi);
              if (!nums || nums.length < 2) continue;
              const ox = parseFloat(nums[0]) || 0;
              const oy = parseFloat(nums[1]) || 0;
              const blur = nums.length >= 3 ? (parseFloat(nums[2]) || 0) : 0;
              if (Math.abs(ox) < 0.5 && Math.abs(oy) < 0.5 && blur < 1) continue;
              return { offsetXPx: ox, offsetYPx: oy, blurPx: blur, colorHex: col.hex, alpha: col.alpha };
            }
            return null;
          };

          const parseRotation = (transform) => {
            if (!transform || transform === 'none') return 0;
            const m = transform.match(/matrix\(([^)]+)\)/);
            if (!m) return 0;
            const parts = m[1].split(',').map(v => parseFloat(v.trim()));
            if (parts.length < 2 || !Number.isFinite(parts[0]) || !Number.isFinite(parts[1])) return 0;
            return Math.atan2(parts[1], parts[0]) * (180 / Math.PI);
          };

          const resolveFont = (family) => {
            if (!family) return 'Segoe UI';
            const parts = family.split(',').map(f => f.trim().replace(/^["']|["']$/g, '')).filter(Boolean);
            let genericFallback = null;
            for (const f of parts) {
              const lower = f.toLowerCase();
              if (lower === 'sans-serif' || lower === 'system-ui' || lower === '-apple-system' || lower === 'blinkmacsystemfont' || lower === 'ui-sans-serif') {
                if (!genericFallback) genericFallback = 'Segoe UI';
                continue;
              }
              if (lower === 'serif' || lower === 'ui-serif') {
                if (!genericFallback) genericFallback = 'Georgia';
                continue;
              }
              if (lower === 'monospace' || lower === 'ui-monospace') {
                if (!genericFallback) genericFallback = 'Cascadia Mono';
                continue;
              }
              if (lower === 'cursive' || lower === 'fantasy') continue;
              // Normalize Windows 11 variable display face to Segoe UI if unavailable on older PowerPoint builds.
              if (lower === 'segoe ui variable display' || lower === 'segoe ui variable text') return 'Segoe UI';
              if (lower === 'sf pro display' || lower === 'sf pro text' || lower === 'sf mono' || lower === 'sfmono-regular') continue;
              return f;
            }
            return genericFallback || 'Segoe UI';
          };

          const decodeSvgDataUri = (rawUri) => {
            if (!rawUri) return null;
            try {
              const comma = rawUri.indexOf(',');
              if (comma <= 0) return null;
              const header = rawUri.slice(0, comma).toLowerCase();
              const payload = rawUri.slice(comma + 1);
              if (header.includes('base64')) {
                const bin = atob(payload.replace(/\s+/g, ''));
                const bytes = new Uint8Array(bin.length);
                for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
                return new TextDecoder('utf-8').decode(bytes);
              }
              return decodeURIComponent(payload);
            } catch {
              return null;
            }
          };

          const parseRadiusPx = (raw, w, h) => {
            if (!raw || raw === '0px') return 0;
            const first = String(raw).trim().split(/\s+/)[0];
            if (first.endsWith('%')) {
              const pct = parseFloat(first) || 0;
              return (pct / 100) * Math.min(w, h);
            }
            return parseFloat(first) || 0;
          };

          const parseObjectPosition = (raw) => {
            if (!raw) return [0.5, 0.5];
            const parts = String(raw).trim().split(/\s+/);
            const parseOne = (tok, def) => {
              if (!tok) return def;
              const l = tok.toLowerCase();
              if (l === 'left' || l === 'top') return 0;
              if (l === 'center') return 0.5;
              if (l === 'right' || l === 'bottom') return 1;
              if (l.endsWith('%')) return Math.max(0, Math.min(1, parseFloat(l) / 100));
              const num = parseFloat(l);
              return Number.isFinite(num) && num === 0 ? 0 : def;
            };
            return [parseOne(parts[0], 0.5), parseOne(parts[1], 0.5)];
          };

          const applyTextTransform = (text, transform) => {
            if (!text || !transform || transform === 'none') return text;
            const t = transform.toLowerCase();
            if (t === 'uppercase') return text.toUpperCase();
            if (t === 'lowercase') return text.toLowerCase();
            if (t === 'capitalize') return text.replace(/(^|\s)\S/g, (m) => m.toUpperCase());
            return text;
          };

          const findTextClipGradient = (el) => {
            let cur = el;
            while (cur && cur !== document.documentElement) {
              const s = getComputedStyle(cur);
              const clip = (s.webkitBackgroundClip || s.backgroundClip || '').toLowerCase();
              if (clip.includes('text') && s.backgroundImage && s.backgroundImage !== 'none') {
                const layers = splitTopLevel(s.backgroundImage, ',');
                for (const layer of layers) {
                  const grad = parseSingleLinearGradient(layer);
                  if (grad) return grad;
                }
              }
              cur = cur.parentElement;
            }
            return null;
          };

          const resolveTextColorAndGrad = (el) => {
            const cs = getComputedStyle(el);
            const clipGrad = findTextClipGradient(el);
            if (clipGrad) {
              const mid = clipGrad.stops[Math.floor(clipGrad.stops.length / 2)] || clipGrad.stops[0];
              return { hex: mid.colorHex, alpha: mid.alpha, gradient: clipGrad };
            }
            const tfc = cs.webkitTextFillColor && cs.webkitTextFillColor !== 'currentcolor' ? parseColor(cs.webkitTextFillColor) : null;
            if (tfc) return { hex: tfc.hex, alpha: tfc.alpha, gradient: null };
            const col = parseColor(cs.color);
            if (col) return { hex: col.hex, alpha: col.alpha, gradient: null };
            return { hex: '#F8FAFC', alpha: 1.0, gradient: null };
          };

          const slideRoot = document.querySelector('.slide-root') || document.body;
          const rootRect = slideRoot.getBoundingClientRect();
          const originX = Number.isFinite(rootRect.left) ? rootRect.left : 0;
          const originY = Number.isFinite(rootRect.top) ? rootRect.top : 0;
          const unrotatedBounds = (el, rect, rotDeg) => {
            if (Math.abs(rotDeg) > 0.05 && el.offsetWidth > 0 && el.offsetHeight > 0) {
              const cx = rect.left + rect.width / 2;
              const cy = rect.top + rect.height / 2;
              const w = el.offsetWidth;
              const h = el.offsetHeight;
              return relBounds({ left: cx - w / 2, top: cy - h / 2, width: w, height: h });
            }
            return relBounds(rect);
          };

          const relBounds = (r) => ({
            x: r.left - originX,
            y: r.top - originY,
            width: r.width,
            height: r.height
          });

          // Resolve actual slide background from .slide-root (NOT the #090d16 preview surround on body!).
          const rootCs = getComputedStyle(slideRoot);
          const rootBgColor = parseColor(rootCs.backgroundColor)
            || parseColor(getComputedStyle(document.body).backgroundColor)
            || parseColor(getComputedStyle(document.documentElement).backgroundColor);
          const rootBgHex = rootBgColor ? rootBgColor.hex : '#0F172A';
          const rootLuminance = rootBgColor
            ? (0.2126 * rootBgColor.r + 0.7152 * rootBgColor.g + 0.0722 * rootBgColor.b) / 255
            : 0.08;
          const isDark = rootLuminance < 0.48;

          const hasPseudoPaint = (target, pseudo) => {
            const ps = getComputedStyle(target, pseudo);
            if (!ps || ps.content === 'none' || ps.content === 'normal') return false;
            if (ps.display === 'none' || ps.visibility === 'hidden' || parseFloat(ps.opacity) <= 0.004) return false;
            const w = parseFloat(ps.width) || 0;
            const h = parseFloat(ps.height) || 0;
            if (w < 0.5 && h < 0.5 && (ps.content === '""' || ps.content === "''")) return false;
            return !!(parseColor(ps.backgroundColor) || (ps.backgroundImage && ps.backgroundImage !== 'none') || (ps.maskImage && ps.maskImage !== 'none') || (ps.webkitMaskImage && ps.webkitMaskImage !== 'none') || (ps.content !== '""' && ps.content !== "''"));
          };

          const rootBgImage = rootCs.backgroundImage && rootCs.backgroundImage !== 'none' ? rootCs.backgroundImage : null;
          const rootBgLayers = rootBgImage ? splitTopLevel(rootBgImage, ',') : [];
          const hasShaderBg = !!slideRoot.querySelector('.slide-shader-bg');
          const hasRootPseudo = hasPseudoPaint(slideRoot, '::before') || hasPseudoPaint(slideRoot, '::after');

          let backgroundGradient = null;
          let needsBackgroundCapture = false;
          if (hasShaderBg || hasRootPseudo) {
            needsBackgroundCapture = true;
          } else if (rootBgLayers.length === 1) {
            backgroundGradient = parseSingleLinearGradient(rootBgLayers[0]);
            if (!backgroundGradient) needsBackgroundCapture = true;
          } else if (rootBgLayers.length > 1) {
            needsBackgroundCapture = true;
          }

          const missingFonts = [];
          if (document.fonts) {
            for (const f of document.fonts) {
              if (f.status === 'error' || f.status === 'unloaded') {
                const name = resolveFont(f.family);
                if (!missingFonts.includes(name)) missingFonts.push(name);
              }
            }
          }

          const claimedMatchOwners = new Set();
          const collectDataAttrs = (el, allowMatch = true) => {
            const out = {};
            for (const attr of Array.from(el.attributes || [])) {
              if (attr.name.startsWith('data-')) out[attr.name] = attr.value;
            }
            const ownerEl = el.closest('[data-alta-id]');
            if (ownerEl && !out['data-alta-owner-id']) out['data-alta-owner-id'] = ownerEl.getAttribute('data-alta-id') || '';
            const stepEl = el.closest('[data-step]');
            if (stepEl && !out['data-step']) out['data-step'] = stepEl.getAttribute('data-step') || '';
            const matchEl = allowMatch ? el.closest('[data-match]') : null;
            if (matchEl) {
              if (!claimedMatchOwners.has(matchEl)) {
                claimedMatchOwners.add(matchEl);
                if (!out['data-match']) out['data-match'] = matchEl.getAttribute('data-match') || '';
              } else {
                delete out['data-match'];
              }
            } else {
              delete out['data-match'];
            }
            return out;
          };

          const isBlockLikeDisplay = (d) => d === 'block' || d === 'flex' || d === 'grid' || d === 'table' || d === 'list-item' || d === 'flow-root' || d === 'inline-flex' || d === 'inline-grid' || d === 'inline-block';

          const getElementPaint = (el, cs, rect, effOpacity) => {
            const clip = (cs.webkitBackgroundClip || cs.backgroundClip || '').toLowerCase();
            const isTextClip = clip.includes('text');
            let fill = isTextClip ? null : parseColor(cs.backgroundColor);
            let fillGradient = null;
            let borderGradColor = null;

            if (!isTextClip && cs.backgroundImage && cs.backgroundImage !== 'none') {
              const layers = splitTopLevel(cs.backgroundImage, ',');
              if (clip.includes('padding-box') && clip.includes('border-box') && layers.length >= 2) {
                const clips = splitTopLevel(clip, ',');
                const padIdx = clips.findIndex(c => c.includes('padding-box'));
                const borderIdx = clips.findIndex(c => c.includes('border-box'));
                const innerGrad = padIdx >= 0 && padIdx < layers.length ? parseSingleLinearGradient(layers[padIdx]) : null;
                if (innerGrad && innerGrad.stops.length > 0) {
                  fill = { hex: innerGrad.stops[0].colorHex, alpha: innerGrad.stops[0].alpha };
                }
                const borderGrad = borderIdx >= 0 && borderIdx < layers.length ? parseSingleLinearGradient(layers[borderIdx]) : null;
                if (borderGrad && borderGrad.stops.length > 0) {
                  const mid = borderGrad.stops[Math.floor(borderGrad.stops.length / 2)] || borderGrad.stops[0];
                  borderGradColor = { hex: mid.colorHex, alpha: mid.alpha };
                }
              } else {
                for (const layer of layers) {
                  const g = parseSingleLinearGradient(layer);
                  if (g) { fillGradient = g; break; }
                }
              }
            }

            const readBorderSide = (wRaw, styleRaw, colRaw) => {
              const w = parseFloat(wRaw) || 0;
              if (w <= 0.05 || !styleRaw || styleRaw === 'none' || styleRaw === 'hidden') return null;
              const c = parseColor(colRaw) || borderGradColor;
              if (!c) return null;
              return { widthPx: w, colorHex: c.hex, alpha: Math.round(c.alpha * effOpacity * 1000) / 1000 };
            };
            const bt = readBorderSide(cs.borderTopWidth, cs.borderTopStyle, cs.borderTopColor);
            const br = readBorderSide(cs.borderRightWidth, cs.borderRightStyle, cs.borderRightColor);
            const bb = readBorderSide(cs.borderBottomWidth, cs.borderBottomStyle, cs.borderBottomColor);
            const bl = readBorderSide(cs.borderLeftWidth, cs.borderLeftStyle, cs.borderLeftColor);
            const sides = [bt, br, bb, bl].filter(Boolean);
            const uniformBorder = sides.length === 4
              && Math.abs(bt.widthPx - br.widthPx) < 0.25 && Math.abs(bt.widthPx - bb.widthPx) < 0.25 && Math.abs(bt.widthPx - bl.widthPx) < 0.25
              && bt.colorHex === br.colorHex && bt.colorHex === bb.colorHex && bt.colorHex === bl.colorHex
              ? bt : null;
            const singleSideBorders = uniformBorder ? [] : [
              bt ? { side: 'top', ...bt } : null,
              br ? { side: 'right', ...br } : null,
              bb ? { side: 'bottom', ...bb } : null,
              bl ? { side: 'left', ...bl } : null,
            ].filter(Boolean);

            const shadow = parseBoxShadow(cs.boxShadow);
            if (shadow && effOpacity < 0.999) shadow.alpha = Math.round(shadow.alpha * effOpacity * 1000) / 1000;
            const radiusPx = parseRadiusPx(cs.borderTopLeftRadius, rect.width, rect.height);
            const isEllipse = Math.abs(rect.width - rect.height) < 2 && radiusPx >= Math.min(rect.width, rect.height) / 2 - 1;

            if (fill && effOpacity < 0.999) fill = { ...fill, alpha: Math.round(fill.alpha * effOpacity * 1000) / 1000 };
            if (fillGradient && effOpacity < 0.999) {
              fillGradient = {
                angleDeg: fillGradient.angleDeg,
                stops: fillGradient.stops.map(s => ({ ...s, alpha: Math.round(s.alpha * effOpacity * 1000) / 1000 }))
              };
            }

            const hasPaint = !!(fill || fillGradient || uniformBorder || singleSideBorders.length > 0 || shadow);
            return { fill, fillGradient, uniformBorder, singleSideBorders, shadow, radiusPx, isEllipse, hasPaint };
          };

          const normalizeAlign = (raw) => {
            const a = (raw || 'left').toLowerCase();
            if (a === 'center' || a === '-webkit-center') return 'center';
            if (a === 'right' || a === 'end' || a === '-webkit-right') return 'right';
            if (a === 'justify') return 'justify';
            return 'left';
          };

          const collectVisualLineBreakOffsets = (textNodes) => {
            // Find exact character offsets inside textNodes where Chromium wrapped to a new visual line.
            // Compare bottom baselines (within 45% of line height) so BOTH tight leading (line-height: 1.04)
            // AND mixed-size baseline-aligned runs (`50<small>/51</small>`, `H<sub>2</sub>O`) are classified accurately.
            const breakPoints = new Map(); // textNode -> Set<charOffset>
            let curLineBottom = null;
            let curLineHeight = 0;
            const range = document.createRange();

            for (const tn of textNodes) {
              const val = tn.nodeValue || '';
              if (!val) continue;
              const re = /\S+/g;
              let m;
              while ((m = re.exec(val)) !== null) {
                const start = m.index;
                const end = Math.min(val.length, start + 1);
                range.setStart(tn, start);
                range.setEnd(tn, end);
                const rects = range.getClientRects();
                if (!rects || rects.length === 0) continue;
                const r = rects[0];
                const threshold = Math.max(r.height, curLineHeight) * 0.45;
                if (curLineBottom !== null && (r.bottom - curLineBottom) > threshold) {
                  if (!breakPoints.has(tn)) breakPoints.set(tn, new Set());
                  breakPoints.get(tn).add(start);
                  curLineBottom = r.bottom;
                  curLineHeight = r.height;
                } else {
                  curLineBottom = curLineBottom === null ? r.bottom : Math.max(curLineBottom, r.bottom);
                  curLineHeight = Math.max(curLineHeight, r.height);
                }
              }
            }
            return breakPoints;
          };

          const measureLineCount = (textNodes) => {
            const range = document.createRange();
            const lines = []; // { bottom, height }
            for (const tn of textNodes) {
              const val = tn.nodeValue || '';
              if (!val.trim()) continue;
              range.selectNodeContents(tn);
              for (const r of Array.from(range.getClientRects())) {
                if (r.width < 0.5 || r.height < 0.5) continue;
                const match = lines.find(l => Math.abs(r.bottom - l.bottom) <= Math.max(r.height, l.height) * 0.45);
                if (match) {
                  match.bottom = Math.max(match.bottom, r.bottom);
                  match.height = Math.max(match.height, r.height);
                } else {
                  lines.push({ bottom: r.bottom, height: r.height });
                }
              }
            }
            return lines.length;
          };

          const extractRunLinesFromNodes = (rootEl, nodesList, effOpacity, pinLineBreaks) => {
            const lines = [[]];
            const lineTextNodes = [[]];
            const rootCs = getComputedStyle(rootEl);
            const preserveNewlines = /^(pre|pre-wrap|pre-line|break-spaces)$/i.test(rootCs.whiteSpace || '');

            const visitInline = (node) => {
              if (node.nodeType === Node.ELEMENT_NODE) {
                if (node.classList && node.classList.contains('katex-mathml')) return;
                const cs = getComputedStyle(node);
                if (cs.display === 'none' || cs.visibility === 'hidden' || parseFloat(cs.opacity) <= 0.004) return;
                if (node.tagName === 'BR') {
                  lines.push([]);
                  lineTextNodes.push([]);
                  return;
                }
                for (const ch of Array.from(node.childNodes)) visitInline(ch);
                return;
              }
              if (node.nodeType !== Node.TEXT_NODE) return;
              const raw = node.nodeValue || '';
              if (!raw) return;
              const parent = node.parentElement || rootEl;
              const cs = getComputedStyle(parent);
              if (cs.display === 'none' || cs.visibility === 'hidden' || parseFloat(cs.opacity) <= 0.004) return;

              const anchor = parent.closest('a[href]');
              const ls = parseFloat(cs.letterSpacing);
              const deco = (cs.textDecorationLine || cs.textDecoration || '').toLowerCase();
              const colorInfo = resolveTextColorAndGrad(parent);
              const runOpacity = effOpacity * (parent !== rootEl ? (parseFloat(cs.opacity) || 1) : 1);
              const alpha = Math.round(colorInfo.alpha * runOpacity * 1000) / 1000;
              const textGrad = colorInfo.gradient
                ? {
                    angleDeg: colorInfo.gradient.angleDeg,
                    stops: colorInfo.gradient.stops.map(s => ({ ...s, alpha: Math.round(s.alpha * runOpacity * 1000) / 1000 }))
                  }
                : null;
              const isInlineCode = parent.tagName === 'CODE' && parent !== rootEl && rootEl.tagName !== 'PRE';
              const hlRaw = isInlineCode ? parseColor(cs.backgroundColor) : null;
              let hlHex = null;
              if (hlRaw) {
                // PowerPoint ignores <a:alpha> on <a:highlight>; composite translucent inline code tints against the nearest painted backdrop.
                let bg = rootBgColor || { r: 15, g: 23, b: 42 };
                let anc = parent.parentElement;
                while (anc && anc !== slideRoot) {
                  const ac = parseColor(getComputedStyle(anc).backgroundColor);
                  if (ac && ac.alpha >= 0.5) { bg = ac; break; }
                  anc = anc.parentElement;
                }
                const ha = Math.max(0, Math.min(1, hlRaw.alpha * runOpacity));
                const cr = Math.round(hlRaw.r * ha + bg.r * (1 - ha));
                const cg = Math.round(hlRaw.g * ha + bg.g * (1 - ha));
                const cb = Math.round(hlRaw.b * ha + bg.b * (1 - ha));
                hlHex = '#' + hexByte(cr) + hexByte(cg) + hexByte(cb);
              }
              const tt = (cs.textTransform || 'none').toLowerCase();
              const va = (cs.verticalAlign || 'baseline').toLowerCase();
              const baselinePercent = (parent.tagName === 'SUP' || va === 'super') ? 30 : ((parent.tagName === 'SUB' || va === 'sub') ? -25 : 0);

              const makeRun = (txt, lineBreakAfter = false) => ({
                text: applyTextTransform(txt, tt),
                fontFamily: resolveFont(cs.fontFamily),
                fontSizePx: parseFloat(cs.fontSize) || 16,
                fontWeight: parseInt(cs.fontWeight, 10) || 400,
                italic: cs.fontStyle === 'italic' || cs.fontStyle === 'oblique',
                underline: deco.includes('underline'),
                strikethrough: deco.includes('line-through'),
                colorHex: colorInfo.hex,
                letterSpacingPx: Number.isFinite(ls) ? ls : null,
                href: anchor ? anchor.getAttribute('href') : null,
                colorAlpha: alpha,
                allCaps: tt === 'uppercase',
                textGradient: textGrad,
                highlightHex: hlHex,
                highlightAlpha: 1.0,
                lineBreakAfter,
                baselinePercent
              });

              if (preserveNewlines) {
                const segs = raw.replace(/\r\n/g, '\n').split('\n');
                for (let i = 0; i < segs.length; i++) {
                  if (i > 0) {
                    lines.push([]);
                    lineTextNodes.push([]);
                  }
                  if (segs[i].length > 0) {
                    lines[lines.length - 1].push(makeRun(segs[i]));
                  }
                }
                return;
              }

              const collapsed = raw.replace(/[\r\n\t]+/g, ' ').replace(/ {2,}/g, ' ');
              const current = lines[lines.length - 1];
              if (collapsed.trim() === '' && current.length === 0) return;
              lineTextNodes[lineTextNodes.length - 1].push({ node, makeRun });
              current.push({ __rawNode: node, text: collapsed, makeRun });
            };

            for (const n of nodesList) visitInline(n);

            // Trim trailing empty lines and normalize whitespace at line edges.
            while (lines.length > 0 && lines[lines.length - 1].length === 0) {
              lines.pop();
              lineTextNodes.pop();
            }

            const resultLines = [];
            let totalVisualLines = 0;
            for (let li = 0; li < lines.length; li++) {
              const rawEntries = lines[li];
              if (rawEntries.length === 0) {
                const fallbackCol = resolveTextColorAndGrad(rootEl);
                resultLines.push([{
                  text: ' ',
                  fontFamily: resolveFont(rootCs.fontFamily),
                  fontSizePx: parseFloat(rootCs.fontSize) || 16,
                  fontWeight: parseInt(rootCs.fontWeight, 10) || 400,
                  italic: false, underline: false, strikethrough: false,
                  colorHex: fallbackCol.hex, letterSpacingPx: null, href: null,
                  colorAlpha: Math.round(fallbackCol.alpha * effOpacity * 1000) / 1000,
                  allCaps: false, textGradient: null, highlightHex: null, highlightAlpha: 1.0, lineBreakAfter: false
                }]);
                totalVisualLines++;
                continue;
              }

              const tns = lineTextNodes[li].map(x => x.node);
              const visCount = tns.length > 0 ? Math.max(1, measureLineCount(tns)) : 1;
              totalVisualLines += visCount;

              if (preserveNewlines) {
                resultLines.push(rawEntries);
                continue;
              }

              const maxFs = rawEntries.reduce((acc, e) => Math.max(acc, e.makeRun ? e.makeRun('x').fontSizePx : (e.fontSizePx || 16)), 16);
              const shouldPin = pinLineBreaks && visCount >= 2 && (maxFs >= 42 || (rootCs.textWrap || '').toLowerCase() === 'balance');
              const breakMap = shouldPin ? collectVisualLineBreakOffsets(tns) : null;

              const finalRuns = [];
              for (const entry of rawEntries) {
                if (!entry.__rawNode) {
                  finalRuns.push(entry);
                  continue;
                }
                const tn = entry.__rawNode;
                const breaks = breakMap && breakMap.has(tn) ? Array.from(breakMap.get(tn)).sort((a, b) => a - b) : null;
                if (!breaks || breaks.length === 0) {
                  finalRuns.push(entry.makeRun(entry.text, false));
                } else {
                  const orig = tn.nodeValue || '';
                  let prev = 0;
                  for (const bp of breaks) {
                    const before = orig.slice(prev, bp).replace(/[\r\n\t]+/g, ' ').replace(/ {2,}/g, ' ').replace(/ +$/, '');
                    if (before.length > 0) {
                      finalRuns.push(entry.makeRun(before, true));
                    } else if (finalRuns.length > 0) {
                      finalRuns[finalRuns.length - 1].text = finalRuns[finalRuns.length - 1].text.replace(/ +$/, '');
                      finalRuns[finalRuns.length - 1].lineBreakAfter = true;
                    }
                    prev = bp;
                  }
                  const rest = orig.slice(prev).replace(/[\r\n\t]+/g, ' ').replace(/ {2,}/g, ' ').replace(/^ +/, '');
                  if (rest.length > 0) finalRuns.push(entry.makeRun(rest, false));
                }
              }

              // Trim leading/trailing edge spaces on the paragraph line.
              if (finalRuns.length > 0) {
                finalRuns[0].text = finalRuns[0].text.replace(/^ +/, '');
                finalRuns[finalRuns.length - 1].text = finalRuns[finalRuns.length - 1].text.replace(/ +$/, '');
              }
              const cleaned = finalRuns.filter(r => r.text.length > 0 || r.lineBreakAfter);
              if (cleaned.length > 0) resultLines.push(cleaned);
            }

            return { lines: resultLines, visualLineCount: totalVisualLines };
          };

          const buildParagraphsFromNodes = (containerEl, nodesList, effOpacity, pinLineBreaks) => {
            const cs = getComputedStyle(containerEl);
            const fs = parseFloat(cs.fontSize) || 16;
            const lhRaw = parseFloat(cs.lineHeight);
            const lineHeightPx = Number.isFinite(lhRaw) ? lhRaw : fs * 1.25;
            const align = normalizeAlign(cs.textAlign);
            const { lines, visualLineCount } = extractRunLinesFromNodes(containerEl, nodesList, effOpacity, pinLineBreaks);
            const paragraphs = lines.map((runs) => ({
              align,
              lineHeightPx,
              spaceBeforePx: 0,
              spaceAfterPx: 0,
              listKind: null,
              listLevel: 0,
              runs,
              marginLeftPx: 0,
              indentPx: 0,
              bulletColorHex: null,
              orderedStartAt: null
            }));
            const maxFs = paragraphs.reduce((m, p) => Math.max(m, ...p.runs.map(r => r.fontSizePx)), fs);
            const pinned = pinLineBreaks && visualLineCount >= 2 && (maxFs >= 42 || (cs.textWrap || '').toLowerCase() === 'balance');
            const noWrap = visualLineCount <= 1 || pinned;
            return { paragraphs, noWrap, visualLineCount };
          };

          const extractNestedListParagraphs = (listEl, level, effOpacity) => {
            const tag = listEl.tagName.toLowerCase();
            const listCs = getComputedStyle(listEl);
            const padLeft = parseFloat(listCs.paddingLeft) || 28;
            const startAttr = tag === 'ol' ? parseInt(listEl.getAttribute('start') || '1', 10) : null;
            const items = Array.from(listEl.children).filter(c => c.tagName === 'LI');
            const out = [];
            for (let idx = 0; idx < items.length; idx++) {
              const li = items[idx];
              const liCs = getComputedStyle(li);
              if (liCs.display === 'none' || liCs.visibility === 'hidden') continue;
              const fs = parseFloat(liCs.fontSize) || 16;
              const lhRaw = parseFloat(liCs.lineHeight);
              const lineHeightPx = Number.isFinite(lhRaw) ? lhRaw : fs * 1.35;
              const markerCs = getComputedStyle(li, '::marker');
              const markerCol = parseColor(markerCs.color) || parseColor(liCs.color);
              const spaceBefore = idx > 0 ? (parseFloat(liCs.marginTop) || 0) : 0;
              const spaceAfter = parseFloat(liCs.marginBottom) || 0;
              const marginLeftPx = padLeft * (level + 1);
              const indentPx = -Math.min(padLeft * 0.72, fs * 0.95);

              // Separate direct inline/block text from nested UL/OL children.
              const nestedLists = [];
              const inlineBuckets = [[]];
              for (const ch of Array.from(li.childNodes)) {
                if (ch.nodeType === Node.ELEMENT_NODE) {
                  const ct = ch.tagName.toLowerCase();
                  if (ct === 'ul' || ct === 'ol') {
                    nestedLists.push(ch);
                    continue;
                  }
                  const chCs = getComputedStyle(ch);
                  if (isBlockLikeDisplay(chCs.display)) {
                    if (inlineBuckets[inlineBuckets.length - 1].length > 0) inlineBuckets.push([]);
                    inlineBuckets[inlineBuckets.length - 1].push(ch);
                    inlineBuckets.push([]);
                    continue;
                  }
                }
                inlineBuckets[inlineBuckets.length - 1].push(ch);
              }

              let isFirstParaOfLi = true;
              for (const bucket of inlineBuckets) {
                if (bucket.length === 0) continue;
                const { lines } = extractRunLinesFromNodes(li, bucket, effOpacity, false);
                for (const runs of lines) {
                  if (runs.length === 0) continue;
                  out.push({
                    align: normalizeAlign(liCs.textAlign),
                    lineHeightPx,
                    spaceBeforePx: isFirstParaOfLi ? spaceBefore : 2,
                    spaceAfterPx: spaceAfter,
                    listKind: isFirstParaOfLi ? (tag === 'ol' ? 'ordered' : 'bullet') : null,
                    listLevel: level,
                    runs,
                    marginLeftPx,
                    indentPx: isFirstParaOfLi ? indentPx : 0,
                    bulletColorHex: markerCol ? markerCol.hex : null,
                    orderedStartAt: isFirstParaOfLi && idx === 0 && startAttr && startAttr > 1 ? startAttr : null
                  });
                  isFirstParaOfLi = false;
                }
              }

              for (const nl of nestedLists) {
                out.push(...extractNestedListParagraphs(nl, level + 1, effOpacity));
              }
            }
            return out;
          };

          const extractTable = (tableEl, effOpacity) => {
            const cells = [];
            const rows = Array.from(tableEl.rows || []);
            if (rows.length === 0 || rows.length > 500) return { cells: [], colWidths: [], rowHeights: [] };
            const rowHeights = [];
            const occupied = new Set();
            const colWidthSamples = new Map();
            let maxCols = 0;
            const maxGridCells = 20000;
            let expandedCount = 0;

            for (let r = 0; r < rows.length; r++) {
              const row = rows[r];
              const rRect = row.getBoundingClientRect();
              rowHeights.push(rRect.height);
              // HTML rowspan="0" spans all remaining rows in the same row group (thead/tbody/tfoot).
              const sectionRows = row.parentElement && row.parentElement.rows ? Array.from(row.parentElement.rows) : rows;
              const idxInSection = sectionRows.indexOf(row);
              const remainingInSection = idxInSection >= 0 ? Math.max(1, sectionRows.length - idxInSection) : Math.max(1, rows.length - r);

              let colCursor = 0;
              for (const cell of Array.from(row.cells || [])) {
                while (occupied.has(r + ':' + colCursor)) colCursor++;
                const rawRowSpan = cell.hasAttribute('rowspan') ? parseInt(cell.getAttribute('rowspan'), 10) : 1;
                const rowSpan = rawRowSpan === 0
                  ? remainingInSection
                  : Math.max(1, Math.min(remainingInSection, Number.isFinite(rawRowSpan) ? rawRowSpan : 1));
                const rawColSpan = cell.colSpan || 1;
                const colSpan = Math.max(1, Math.min(200, rawColSpan));
                if (expandedCount + (rowSpan * colSpan) > maxGridCells) break;
                expandedCount += rowSpan * colSpan;
                for (let dr = 0; dr < rowSpan; dr++) {
                  for (let dc = 0; dc < colSpan; dc++) {
                    occupied.add((r + dr) + ':' + (colCursor + dc));
                  }
                }
                const cRect = cell.getBoundingClientRect();
                if (colSpan === 1 && !colWidthSamples.has(colCursor)) {
                  colWidthSamples.set(colCursor, cRect.width);
                }
                const cs = getComputedStyle(cell);
                const bg = parseColor(cs.backgroundColor);
                const readEdge = (wRaw, sRaw, cRaw) => {
                  const w = parseFloat(wRaw) || 0;
                  if (w <= 0.05 || !sRaw || sRaw === 'none' || sRaw === 'hidden') return null;
                  const c = parseColor(cRaw);
                  if (!c) return null;
                  return { widthPx: w, colorHex: c.hex, alpha: Math.round(c.alpha * effOpacity * 1000) / 1000 };
                };
                const bt = readEdge(cs.borderTopWidth, cs.borderTopStyle, cs.borderTopColor);
                const br = readEdge(cs.borderRightWidth, cs.borderRightStyle, cs.borderRightColor);
                const bb = readEdge(cs.borderBottomWidth, cs.borderBottomStyle, cs.borderBottomColor);
                const bl = readEdge(cs.borderLeftWidth, cs.borderLeftStyle, cs.borderLeftColor);
                const { paragraphs } = buildParagraphsFromNodes(cell, Array.from(cell.childNodes), effOpacity, false);
                const vaRaw = (cs.verticalAlign || 'top').toLowerCase();
                const verticalAlign = vaRaw === 'middle' ? 'middle' : vaRaw === 'bottom' ? 'bottom' : 'top';
                cells.push({
                  row: r,
                  column: colCursor,
                  rowSpan,
                  colSpan,
                  isHeader: cell.tagName.toLowerCase() === 'th',
                  fillHex: bg ? bg.hex : null,
                  borderColorHex: bb ? bb.colorHex : (br ? br.colorHex : null),
                  borderWidthPx: bb ? bb.widthPx : 0,
                  paragraphs,
                  fillAlpha: bg ? Math.round(bg.alpha * effOpacity * 1000) / 1000 : 1.0,
                  padding: {
                    leftPx: parseFloat(cs.paddingLeft) || 0,
                    topPx: parseFloat(cs.paddingTop) || 0,
                    rightPx: parseFloat(cs.paddingRight) || 0,
                    bottomPx: parseFloat(cs.paddingBottom) || 0
                  },
                  verticalAlign,
                  borderTop: bt,
                  borderRight: br,
                  borderBottom: bb,
                  borderLeft: bl
                });
                colCursor += colSpan;
                if (colCursor > maxCols) maxCols = colCursor;
              }
            }
            const tRect = tableEl.getBoundingClientRect();
            const colWidths = [];
            for (let c = 0; c < maxCols; c++) {
              colWidths.push(colWidthSamples.has(c) ? colWidthSamples.get(c) : (tRect.width / Math.max(1, maxCols)));
            }
            return { cells, colWidths, rowHeights };
          };

          const inlineSvgComputedStyles = (svgEl) => {
            try {
              const clone = svgEl.cloneNode(true);
              const origAll = [svgEl, ...Array.from(svgEl.querySelectorAll('*'))];
              const cloneAll = [clone, ...Array.from(clone.querySelectorAll('*'))];
              for (let i = 0; i < origAll.length && i < cloneAll.length; i++) {
                const o = origAll[i];
                const c = cloneAll[i];
                const cs = getComputedStyle(o);
                for (const attr of ['fill', 'stroke']) {
                  const val = c.getAttribute(attr);
                  if (val && (val.includes('var(') || val.toLowerCase() === 'currentcolor')) {
                    const resolved = parseColor(cs[attr]);
                    if (resolved) c.setAttribute(attr, resolved.hex);
                  }
                }
                if (o.tagName.toLowerCase() === 'text') {
                  if (!c.getAttribute('font-family')) c.setAttribute('font-family', resolveFont(cs.fontFamily));
                }
              }
              return clone.outerHTML;
            } catch {
              return svgEl.outerHTML;
            }
          };

          const rasterizeImgToPng = (imgEl, rect) => {
            try {
              const natW = imgEl.naturalWidth || Math.ceil(rect.width * 2) || 256;
              const natH = imgEl.naturalHeight || Math.ceil(rect.height * 2) || 256;
              const maxDim = 2400;
              const targetW = imgEl.naturalWidth > 0 ? natW : Math.ceil(rect.width * 2);
              const targetH = imgEl.naturalHeight > 0 ? natH : Math.ceil(rect.height * 2);
              const ratio = Math.min(1, maxDim / Math.max(targetW, targetH, 1));
              const cw = Math.max(1, Math.round(targetW * ratio));
              const ch = Math.max(1, Math.round(targetH * ratio));
              const canvas = document.createElement('canvas');
              canvas.width = cw;
              canvas.height = ch;
              const ctx = canvas.getContext('2d');
              if (!ctx) return null;
              ctx.drawImage(imgEl, 0, 0, cw, ch);
              return canvas.toDataURL('image/png');
            } catch {
              return null;
            }
          };

          const extractChartStyle = (chartHostEl, rect) => {
            const cs = getComputedStyle(chartHostEl);
            const ink = parseColor(cs.color) || (isDark ? { hex: '#F8FAFC' } : { hex: '#0F172A' });
            const muted = resolveCssVarColor(chartHostEl, 'var(--slide-ink-muted)') || ink;
            const defaults = ['var(--ds-chart-1, var(--slide-accent, #38BDF8))', 'var(--ds-chart-2, #34D399)', 'var(--ds-chart-3, #FBBF24)', 'var(--ds-chart-4, #A78BFA)', 'var(--ds-chart-5, #FB7185)', 'var(--ds-chart-6, #94A3B8)'];
            const seriesColorsHex = defaults.map((expr) => {
              const c = resolveCssVarColor(chartHostEl, expr);
              return c ? c.hex : '#38BDF8';
            });
            const scale = Math.max(0.75, Math.min(1.6, (rect.width || 820) / 820));
            return {
              textColorHex: ink.hex,
              mutedColorHex: muted.hex,
              gridlineColorHex: ink.hex,
              gridlineAlpha: 0.16,
              fontFamily: resolveFont(cs.fontFamily),
              seriesColorsHex,
              titleFontSizePx: Math.round(24 * scale * 10) / 10,
              axisFontSizePx: Math.round(16 * scale * 10) / 10,
              legendFontSizePx: Math.round(17 * scale * 10) / 10
            };
          };

          const elements = [];
          let captureSeq = 0;
          let zSeq = 0;

          const pushElement = (obj) => {
            obj.zIndex = ++zSeq;
            elements.push(obj);
          };

          const emitSingleSideBorders = (el, rect, borders, effOpacity) => {
            for (const b of borders) {
              let bx = rect.left, by = rect.top, bw = rect.width, bh = rect.height;
              if (b.side === 'top') { bh = b.widthPx; }
              else if (b.side === 'bottom') { by = rect.bottom - b.widthPx; bh = b.widthPx; }
              else if (b.side === 'left') { bw = b.widthPx; }
              else if (b.side === 'right') { bx = rect.right - b.widthPx; bw = b.widthPx; }
              if (bw < 0.25 || bh < 0.25) continue;
              pushElement({
                elementId: null,
                tagName: 'border-' + b.side,
                dataAttributes: collectDataAttrs(el, false),
                zIndex: 0,
                bounds: relBounds({ left: bx, top: by, width: bw, height: bh }),
                rotationDeg: 0,
                opacity: effOpacity,
                fillHex: b.colorHex,
                strokeHex: null,
                strokeWidthPx: 0,
                cornerRadiusPx: 0,
                paragraphs: null,
                tableCells: null,
                columnWidthsPx: null,
                rowHeightsPx: null,
                imageSrc: null,
                altText: null,
                objectFit: null,
                inlineSvgMarkup: null,
                markedAsCaptureIsland: false,
                captureId: null,
                fillAlpha: b.alpha,
                fillGradient: null,
                strokeAlpha: 1.0,
                shadow: null,
                textInsets: null,
                verticalAnchor: 'top',
                noWrap: false,
                autoFitText: false,
                isEllipse: false,
                naturalWidth: 0,
                naturalHeight: 0,
                objectPositionX: 0.5,
                objectPositionY: 0.5,
                chartStyle: null
              });
            }
          };

          const emitPseudoElement = (el, elCs, elRect, pseudo, effOpacity) => {
            const ps = getComputedStyle(el, pseudo);
            if (!ps || ps.content === 'none' || ps.content === 'normal') return;
            if (ps.display === 'none' || ps.visibility === 'hidden' || parseFloat(ps.opacity) <= 0.004) return;
            const pOp = effOpacity * (parseFloat(ps.opacity) || 1);

            // Case 1: CSS mask icon (e.g. .ico::before with mask: url("data:image/svg+xml,..."))
            const maskImg = ps.maskImage && ps.maskImage !== 'none' ? ps.maskImage : (ps.webkitMaskImage && ps.webkitMaskImage !== 'none' ? ps.webkitMaskImage : null);
            if (maskImg) {
              const m = maskImg.match(/url\("([^"]+)"\)|url\('([^']+)'\)|url\(([^)]+)\)/i);
              const maskUrl = m ? (m[1] || m[2] || m[3] || '').trim() : '';
              if (/^data:image\/svg\+xml/i.test(maskUrl)) {
                let svgStr = decodeSvgDataUri(maskUrl);
                if (svgStr) {
                  const tint = parseColor(ps.backgroundColor) || { hex: '#FFFFFF', alpha: 1 };
                  svgStr = svgStr.replace(/stroke=(['"])(?:black|currentColor|#000(?:000)?)\1/gi, 'stroke="' + tint.hex + '"')
                                 .replace(/fill=(['"])(?:black|currentColor|#000(?:000)?)\1/gi, 'fill="' + tint.hex + '"');
                  const iw = parseFloat(ps.width) || elRect.width * 0.55;
                  const ih = parseFloat(ps.height) || elRect.height * 0.55;
                  const ix = elRect.left + (elRect.width - iw) / 2;
                  const iy = elRect.top + (elRect.height - ih) / 2;
                  pushElement({
                    elementId: null,
                    tagName: 'svg',
                    dataAttributes: collectDataAttrs(el, false),
                    zIndex: 0,
                    bounds: relBounds({ left: ix, top: iy, width: iw, height: ih }),
                    rotationDeg: 0,
                    opacity: pOp,
                    fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
                    paragraphs: null, tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                    imageSrc: null, altText: 'icon', objectFit: 'contain',
                    inlineSvgMarkup: svgStr,
                    markedAsCaptureIsland: false, captureId: null,
                    fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
                    textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false, isEllipse: false,
                    naturalWidth: iw, naturalHeight: ih, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
                  });
                }
                return;
              }
            }

            // Case 2: Painted counter / literal text badge (e.g. [data-steps] ol > li::before { content: counter(step); })
            const contentRaw = ps.content.trim();
            let text = '';
            if (/^counter\(/i.test(contentRaw)) {
              const parent = el.parentElement;
              if (parent) {
                const siblings = Array.from(parent.children).filter(c => c.tagName === el.tagName);
                const idx = siblings.indexOf(el);
                if (idx >= 0) text = String(idx + 1);
              }
            } else if ((contentRaw.startsWith('"') && contentRaw.endsWith('"')) || (contentRaw.startsWith("'") && contentRaw.endsWith("'"))) {
              text = contentRaw.slice(1, -1);
            }

            const pw = parseFloat(ps.width) || 0;
            const ph = parseFloat(ps.height) || 0;
            if (pw < 1 || ph < 1) return;
            const padL = parseFloat(elCs.paddingLeft) || 0;
            const padT = parseFloat(elCs.paddingTop) || 0;
            const bL = parseFloat(elCs.borderLeftWidth) || 0;
            const bT = parseFloat(elCs.borderTopWidth) || 0;
            const bx = ps.position === 'absolute' ? (elRect.left + (parseFloat(ps.left) || 0)) : (elRect.left + bL + padL);
            const by = ps.position === 'absolute' ? (elRect.top + (parseFloat(ps.top) || 0)) : (elRect.top + bT + padT);
            const pseudoRect = { left: bx, top: by, width: pw, height: ph, right: bx + pw, bottom: by + ph };
            const paint = getElementPaint(el, ps, pseudoRect, pOp);
            if (!paint.hasPaint && !text) return;

            let paragraphs = null;
            if (text) {
              const tc = parseColor(ps.color) || { hex: '#FFFFFF', alpha: 1 };
              const fs = parseFloat(ps.fontSize) || 24;
              paragraphs = [{
                align: 'center',
                lineHeightPx: fs * 1.1,
                spaceBeforePx: 0,
                spaceAfterPx: 0,
                listKind: null,
                listLevel: 0,
                runs: [{
                  text: applyTextTransform(text, ps.textTransform),
                  fontFamily: resolveFont(ps.fontFamily),
                  fontSizePx: fs,
                  fontWeight: parseInt(ps.fontWeight, 10) || 700,
                  italic: ps.fontStyle === 'italic',
                  underline: false,
                  strikethrough: false,
                  colorHex: tc.hex,
                  letterSpacingPx: null,
                  href: null,
                  colorAlpha: Math.round(tc.alpha * pOp * 1000) / 1000,
                  allCaps: false,
                  textGradient: null,
                  highlightHex: null,
                  highlightAlpha: 1.0,
                  lineBreakAfter: false
                }],
                marginLeftPx: 0, indentPx: 0, bulletColorHex: null, orderedStartAt: null
              }];
            }

            pushElement({
              elementId: null,
              tagName: 'pseudo-' + pseudo.replace(/:/g, ''),
              dataAttributes: collectDataAttrs(el, false),
              zIndex: 0,
              bounds: relBounds(pseudoRect),
              rotationDeg: 0,
              opacity: pOp,
              fillHex: paint.fill ? paint.fill.hex : null,
              strokeHex: paint.uniformBorder ? paint.uniformBorder.colorHex : null,
              strokeWidthPx: paint.uniformBorder ? paint.uniformBorder.widthPx : 0,
              cornerRadiusPx: paint.radiusPx,
              paragraphs,
              tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
              imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
              markedAsCaptureIsland: false, captureId: null,
              fillAlpha: paint.fill ? paint.fill.alpha : 1.0,
              fillGradient: paint.fillGradient,
              strokeAlpha: paint.uniformBorder ? paint.uniformBorder.alpha : 1.0,
              shadow: paint.shadow,
              textInsets: { leftPx: 0, topPx: 0, rightPx: 0, bottomPx: 0 },
              verticalAnchor: 'middle',
              noWrap: true,
              autoFitText: false,
              isEllipse: paint.isEllipse,
              naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
            });
          };

          const hasComplexChildForText = (el) => {
            for (const ch of Array.from(el.children)) {
              const chCs = getComputedStyle(ch);
              if (chCs.display === 'none' || chCs.visibility === 'hidden') continue;
              const ct = ch.tagName.toLowerCase();
              if (ct === 'img' || ct === 'svg' || ct === 'table' || ct === 'canvas' || ct === 'video' || ct === 'hr' || ct === 'ul' || ct === 'ol') return true;
              if (isBlockLikeDisplay(chCs.display)) return true;
              if (ch.getAttribute('data-layout-capture') === 'island' || ch.getAttribute('data-pptx-fallback') === 'island' || ch.getAttribute('data-chart') === 'true') return true;
              // Inline child with its own border or non-code background (e.g., .cmd small with border-left, or inline pill)
              const hasSideBorder = (parseFloat(chCs.borderLeftWidth) > 0.1 && parseColor(chCs.borderLeftColor))
                || (parseFloat(chCs.borderRightWidth) > 0.1 && parseColor(chCs.borderRightColor))
                || (parseFloat(chCs.borderTopWidth) > 0.1 && parseColor(chCs.borderTopColor))
                || (parseFloat(chCs.borderBottomWidth) > 0.1 && parseColor(chCs.borderBottomColor));
              if (hasSideBorder) return true;
              if (hasComplexChildForText(ch)) return true;
            }
            return false;
          };

          const sortChildrenByPaintOrder = (parentEl) => {
            const kids = Array.from(parentEl.children).map((el, idx) => {
              const cs = getComputedStyle(el);
              const pos = cs.position;
              const zRaw = parseInt(cs.zIndex, 10);
              const hasZ = Number.isFinite(zRaw) && (pos !== 'static' || getComputedStyle(parentEl).display.includes('flex') || getComputedStyle(parentEl).display.includes('grid'));
              const bucket = hasZ && zRaw < 0 ? 0 : (hasZ && zRaw > 0 ? 2 : 1);
              const flexOrder = parseInt(cs.order, 10) || 0;
              return { el, idx, bucket, zVal: hasZ ? zRaw : 0, flexOrder };
            });
            kids.sort((a, b) => (a.bucket - b.bucket) || (a.bucket !== 1 ? (a.zVal - b.zVal) : (a.flexOrder - b.flexOrder)) || (a.idx - b.idx));
            return kids.map(k => k.el);
          };

          const emitTextRangeChunk = (parentEl, parentCs, chunkNodes, effOpacity) => {
            const textNodes = [];
            for (const n of chunkNodes) {
              if (n.nodeType === Node.TEXT_NODE && (n.nodeValue || '').trim()) textNodes.push(n);
              else if (n.nodeType === Node.ELEMENT_NODE) {
                const w = document.createTreeWalker(n, NodeFilter.SHOW_TEXT);
                let tn;
                while ((tn = w.nextNode())) {
                  if (tn.parentElement && tn.parentElement.closest('.katex-mathml')) continue;
                  if ((tn.nodeValue || '').trim()) textNodes.push(tn);
                }
              }
            }
            if (textNodes.length === 0) return;

            const range = document.createRange();
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            for (const tn of textNodes) {
              range.selectNodeContents(tn);
              for (const r of Array.from(range.getClientRects())) {
                if (r.width < 0.5 || r.height < 0.5) continue;
                if (r.left < minX) minX = r.left;
                if (r.top < minY) minY = r.top;
                if (r.right > maxX) maxX = r.right;
                if (r.bottom > maxY) maxY = r.bottom;
              }
            }
            if (!Number.isFinite(minX) || maxX - minX < 0.5 || maxY - minY < 0.5) return;

            const { paragraphs, noWrap } = buildParagraphsFromNodes(parentEl, chunkNodes, effOpacity, true);
            if (paragraphs.length === 0) return;
            const parentRect = parentEl.getBoundingClientRect();
            const padL = parseFloat(parentCs.paddingLeft) || 0;
            const padR = parseFloat(parentCs.paddingRight) || 0;
            const bL = parseFloat(parentCs.borderLeftWidth) || 0;
            const bR = parseFloat(parentCs.borderRightWidth) || 0;
            const contentLeft = parentRect.left + bL + padL;
            const contentWidth = Math.max(maxX - minX, parentRect.width - bL - bR - padL - padR);
            const useParentWidth = !noWrap && contentWidth > (maxX - minX);
            const boxRect = {
              left: useParentWidth ? contentLeft : minX,
              top: minY,
              width: useParentWidth ? contentWidth : (maxX - minX),
              height: maxY - minY
            };
            pushElement({
              elementId: null,
              tagName: 'text',
              dataAttributes: collectDataAttrs(parentEl, false),
              zIndex: 0,
              bounds: relBounds(boxRect),
              rotationDeg: 0,
              opacity: effOpacity,
              fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
              paragraphs,
              tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
              imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
              markedAsCaptureIsland: false, captureId: null,
              fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
              textInsets: { leftPx: 0, topPx: 0, rightPx: 0, bottomPx: 0 },
              verticalAnchor: 'top',
              noWrap,
              autoFitText: true,
              isEllipse: false,
              naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
            });
          };

          const walkElement = (el, ancestorOpacity) => {
            const tag = el.tagName.toLowerCase();
            if (tag === 'script' || tag === 'style' || tag === 'noscript' || tag === 'template' || tag === 'link' || tag === 'meta') return;
            if (el.classList && el.classList.contains('slide-shader-bg')) return;

            const cs = getComputedStyle(el);
            if (cs.display === 'none' || cs.visibility === 'hidden') return;
            const localOp = parseFloat(cs.opacity);
            const effOpacity = ancestorOpacity * (Number.isFinite(localOp) ? localOp : 1);
            if (effOpacity <= 0.004) return;

            // Transparent layout wrappers (`display: contents`) have 0x0 rect but visible children (including direct text nodes).
            if (cs.display === 'contents') {
              const hasTextChild = Array.from(el.childNodes).some(n => n.nodeType === Node.TEXT_NODE && (n.nodeValue || '').trim().length > 0);
              if (!hasTextChild) {
                for (const child of sortChildrenByPaintOrder(el)) walkElement(child, effOpacity);
              } else {
                const hostEl = el.parentElement || slideRoot;
                const hostCs = getComputedStyle(hostEl);
                let chunk = [];
                const flush = () => {
                  if (chunk.length > 0) {
                    emitTextRangeChunk(hostEl, hostCs, chunk, effOpacity);
                    chunk = [];
                  }
                };
                for (const ch of Array.from(el.childNodes)) {
                  if (ch.nodeType === Node.TEXT_NODE) {
                    if ((ch.nodeValue || '').trim().length > 0 || chunk.length > 0) chunk.push(ch);
                  } else if (ch.nodeType === Node.ELEMENT_NODE) {
                    flush();
                    walkElement(ch, effOpacity);
                  }
                }
                flush();
              }
              return;
            }

            const rect = el.getBoundingClientRect();
            if (rect.width < 0.5 || rect.height < 0.5) return;

            // 1. Native Data Chart container
            if (el.getAttribute('data-chart') === 'true' || (tag === 'svg' && el.hasAttribute('data-chart-id'))) {
              const innerSvg = tag === 'svg' ? el : (el.querySelector('svg[data-chart-id]') || el.querySelector('svg'));
              const cRect = innerSvg ? innerSvg.getBoundingClientRect() : rect;
              const chartId = (innerSvg && innerSvg.getAttribute('data-alta-id')) || el.getAttribute('data-alta-id') || el.id || null;
              pushElement({
                elementId: chartId,
                tagName: 'chart',
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: relBounds(cRect.width > 1 && cRect.height > 1 ? cRect : rect),
                rotationDeg: parseRotation(cs.transform),
                opacity: effOpacity,
                fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
                paragraphs: null, tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
                markedAsCaptureIsland: false, captureId: null,
                fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false, isEllipse: false,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5,
                chartStyle: extractChartStyle(el, cRect.width > 1 ? cRect : rect)
              });
              return;
            }

            // 2. Explicit capture island (SVG diagrams, isolated layers)
            const isIsland = el.getAttribute('data-layout-capture') === 'island' || el.getAttribute('data-pptx-fallback') === 'island';
            if (isIsland) {
              const svgChild = tag === 'svg' ? el : el.querySelector(':scope > svg');
              const captureId = 'island-' + (++captureSeq);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: svgChild ? 'svg' : tag,
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: relBounds(svgChild ? svgChild.getBoundingClientRect() : rect),
                rotationDeg: parseRotation(cs.transform),
                opacity: effOpacity,
                fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
                paragraphs: null, tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: null,
                altText: (svgChild && svgChild.getAttribute('aria-label')) || el.getAttribute('aria-label') || '',
                objectFit: null,
                inlineSvgMarkup: svgChild ? inlineSvgComputedStyles(svgChild) : null,
                markedAsCaptureIsland: true,
                captureId,
                fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false, isEllipse: false,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
              });
              return;
            }

            // 3. Table
            if (tag === 'table') {
              const t = extractTable(el, effOpacity);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: 'table',
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: relBounds(rect),
                rotationDeg: parseRotation(cs.transform),
                opacity: effOpacity,
                fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
                paragraphs: null,
                tableCells: t.cells,
                columnWidthsPx: t.colWidths,
                rowHeightsPx: t.rowHeights,
                imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
                markedAsCaptureIsland: false, captureId: null,
                fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false, isEllipse: false,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
              });
              return;
            }

            // 4. Image
            if (tag === 'img') {
              let rawSrc = el.currentSrc || el.getAttribute('src') || '';
              let inlineSvg = null;
              let imgSrc = rawSrc;
              if (rawSrc && /^data:image\/svg\+xml/i.test(rawSrc)) {
                inlineSvg = decodeSvgDataUri(rawSrc);
                const raster = rasterizeImgToPng(el, rect);
                if (raster) imgSrc = raster;
              } else if (rawSrc && !/^data:image\/png\b/i.test(rawSrc) && el.naturalWidth > 0 && el.naturalHeight > 0) {
                const raster = rasterizeImgToPng(el, rect);
                if (raster) imgSrc = raster;
              }
              const paint = getElementPaint(el, cs, rect, effOpacity);
              const [opx, opy] = parseObjectPosition(cs.objectPosition);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: 'img',
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: relBounds(rect),
                rotationDeg: parseRotation(cs.transform),
                opacity: effOpacity,
                fillHex: paint.fill ? paint.fill.hex : null,
                strokeHex: paint.uniformBorder ? paint.uniformBorder.colorHex : null,
                strokeWidthPx: paint.uniformBorder ? paint.uniformBorder.widthPx : 0,
                cornerRadiusPx: paint.radiusPx,
                paragraphs: null, tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: imgSrc,
                altText: el.getAttribute('alt') || '',
                objectFit: cs.objectFit || 'fill',
                inlineSvgMarkup: inlineSvg,
                markedAsCaptureIsland: false, captureId: null,
                fillAlpha: paint.fill ? paint.fill.alpha : 1.0,
                fillGradient: null,
                strokeAlpha: paint.uniformBorder ? paint.uniformBorder.alpha : 1.0,
                shadow: paint.shadow,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false,
                isEllipse: paint.isEllipse,
                naturalWidth: el.naturalWidth || rect.width,
                naturalHeight: el.naturalHeight || rect.height,
                objectPositionX: opx,
                objectPositionY: opy,
                chartStyle: null
              });
              return;
            }

            // 5. Standalone inline SVG (non-chart, non-island): capture real 2x PNG + sanitized SVG!
            if (tag === 'svg') {
              const captureId = 'island-' + (++captureSeq);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: 'svg',
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: relBounds(rect),
                rotationDeg: parseRotation(cs.transform),
                opacity: effOpacity,
                fillHex: null, strokeHex: null, strokeWidthPx: 0, cornerRadiusPx: 0,
                paragraphs: null, tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: null,
                altText: el.getAttribute('aria-label') || '',
                objectFit: null,
                inlineSvgMarkup: inlineSvgComputedStyles(el),
                markedAsCaptureIsland: true,
                captureId,
                fillAlpha: 1.0, fillGradient: null, strokeAlpha: 1.0, shadow: null,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false, isEllipse: false,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
              });
              return;
            }

            // 6. Standard bulleted / numbered list (NOT CSS card grids with list-style: none, and NOT [data-steps] where each <li> animates separately)
            if ((tag === 'ul' || tag === 'ol')
              && cs.listStyleType !== 'none'
              && cs.display !== 'grid' && cs.display !== 'flex'
              && el.closest('[data-steps="true"]') === null) {
              const paint = getElementPaint(el, cs, rect, effOpacity);
              const paras = extractNestedListParagraphs(el, 0, effOpacity);
              if (paras.length > 0) {
                pushElement({
                  elementId: el.getAttribute('data-alta-id') || el.id || null,
                  tagName: tag,
                  dataAttributes: collectDataAttrs(el, true),
                  zIndex: 0,
                  bounds: relBounds(rect),
                  rotationDeg: parseRotation(cs.transform),
                  opacity: effOpacity,
                  fillHex: paint.fill ? paint.fill.hex : null,
                  strokeHex: paint.uniformBorder ? paint.uniformBorder.colorHex : null,
                  strokeWidthPx: paint.uniformBorder ? paint.uniformBorder.widthPx : 0,
                  cornerRadiusPx: paint.radiusPx,
                  paragraphs: paras,
                  tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                  imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
                  markedAsCaptureIsland: false, captureId: null,
                  fillAlpha: paint.fill ? paint.fill.alpha : 1.0,
                  fillGradient: paint.fillGradient,
                  strokeAlpha: paint.uniformBorder ? paint.uniformBorder.alpha : 1.0,
                  shadow: paint.shadow,
                  textInsets: { leftPx: 0, topPx: 0, rightPx: 0, bottomPx: 0 },
                  verticalAnchor: 'top',
                  noWrap: false,
                  autoFitText: !paint.hasPaint,
                  isEllipse: false,
                  naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
                });
                return;
              }
            }

            // 7. Generic painted box and/or text leaf vs container
            const paint = getElementPaint(el, cs, rect, effOpacity);
            const hasBeforePseudo = hasPseudoPaint(el, '::before');
            const hasAfterPseudo = hasPseudoPaint(el, '::after');
            const isTextLeaf = !hasBeforePseudo && !hasAfterPseudo && !hasComplexChildForText(el) && (el.textContent || '').trim().length > 0;

            if (isTextLeaf) {
              // Single editable ShapeText (merged with box paint when painted, e.g., chip/pill/code/pre/heading/paragraph!).
              const { paragraphs, noWrap } = buildParagraphsFromNodes(el, Array.from(el.childNodes), effOpacity, true);
              if (paint.singleSideBorders.length > 0) {
                emitSingleSideBorders(el, rect, paint.singleSideBorders, effOpacity);
              }
              const padL = parseFloat(cs.paddingLeft) || 0;
              const padT = parseFloat(cs.paddingTop) || 0;
              const padR = parseFloat(cs.paddingRight) || 0;
              const padB = parseFloat(cs.paddingBottom) || 0;
              const bL = parseFloat(cs.borderLeftWidth) || 0;
              const bT = parseFloat(cs.borderTopWidth) || 0;
              const bR = parseFloat(cs.borderRightWidth) || 0;
              const bB = parseFloat(cs.borderBottomWidth) || 0;
              const isCenteredVert = (cs.display === 'flex' || cs.display === 'inline-flex' || cs.display === 'grid' || cs.display === 'inline-grid')
                && (cs.alignItems === 'center' || cs.placeItems === 'center');
              // Only center-align a painted single-line box when CSS actually centers it OR when its rendered box width
              // tightly shrink-fits its text + symmetric padding (true pill/badge), never an explicit-width left-aligned box.
              let isSymmetricPill = false;
              if (noWrap && (paint.fill || paint.fillGradient || paint.uniformBorder) && Math.abs(padL - padR) <= 2 && paragraphs.length === 1) {
                if (cs.justifyContent === 'center' || cs.placeContent === 'center') {
                  isSymmetricPill = true;
                } else if (cs.display === 'flex' || cs.display === 'inline-flex' || cs.display === 'inline-grid' || cs.display === 'inline-block') {
                  const tr = document.createRange();
                  tr.selectNodeContents(el);
                  const textRect = tr.getBoundingClientRect();
                  const expectedW = textRect.width + padL + padR + bL + bR;
                  if (textRect.width > 1 && Math.abs(rect.width - expectedW) <= 6) {
                    isSymmetricPill = true;
                  }
                }
              }
              if (isSymmetricPill) {
                paragraphs[0].align = 'center';
              }

              // For step <li> inside [data-steps] with a real list marker (not list-style: none), emit bullet/number!
              const isStepLi = tag === 'li' && el.closest('[data-steps="true"]') !== null && cs.listStyleType !== 'none';
              if (isStepLi && paragraphs.length > 0) {
                const parentList = el.parentElement;
                const markerCs = getComputedStyle(el, '::marker');
                const markerCol = parseColor(markerCs.color) || parseColor(cs.color);
                const fs = parseFloat(cs.fontSize) || 26;
                paragraphs[0].listKind = parentList && parentList.tagName === 'OL' ? 'ordered' : 'bullet';
                paragraphs[0].bulletColorHex = markerCol ? markerCol.hex : null;
                paragraphs[0].marginLeftPx = fs * 1.05;
                paragraphs[0].indentPx = -fs * 0.78;
                if (paragraphs[0].listKind === 'ordered' && parentList) {
                  const idx = Array.from(parentList.children).filter(c => c.tagName === 'LI').indexOf(el);
                  if (idx > 0) paragraphs[0].orderedStartAt = idx + 1;
                }
              }

              const hasBoxSurface = !!(paint.fill || paint.fillGradient || paint.uniformBorder || paint.shadow);
              // When the element has no painted box, place the text shape at its content box (excluding padding) so text starts at exact browser coordinates.
              const boxRect = hasBoxSurface
                ? rect
                : {
                    left: rect.left + bL + padL,
                    top: rect.top + bT + padT,
                    width: Math.max(4, rect.width - bL - bR - padL - padR),
                    height: Math.max(4, rect.height - bT - bB - padT - padB)
                  };

              // When a real step <li> sits inside a padded <ul>, extend left slightly so bullet sits in the list gutter.
              if (isStepLi && !hasBoxSurface) {
                const shift = (parseFloat(cs.fontSize) || 26) * 1.05;
                boxRect.left = Math.max(originX, boxRect.left - shift);
                boxRect.width += shift;
              }

              const ownRot = parseRotation(cs.transform);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: tag,
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: hasBoxSurface ? unrotatedBounds(el, boxRect, ownRot) : relBounds(boxRect),
                rotationDeg: ownRot,
                opacity: effOpacity,
                fillHex: paint.fill ? paint.fill.hex : null,
                strokeHex: paint.uniformBorder ? paint.uniformBorder.colorHex : null,
                strokeWidthPx: paint.uniformBorder ? paint.uniformBorder.widthPx : 0,
                cornerRadiusPx: paint.radiusPx,
                paragraphs,
                tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
                markedAsCaptureIsland: false, captureId: null,
                fillAlpha: paint.fill ? paint.fill.alpha : 1.0,
                fillGradient: paint.fillGradient,
                strokeAlpha: paint.uniformBorder ? paint.uniformBorder.alpha : 1.0,
                shadow: paint.shadow,
                textInsets: hasBoxSurface
                  ? (isSymmetricPill
                      ? { leftPx: Math.min(padL, 6) + bL, topPx: Math.min(padT, 4) + bT, rightPx: Math.min(padR, 6) + bR, bottomPx: Math.min(padB, 4) + bB }
                      : { leftPx: padL + bL, topPx: padT + bT, rightPx: padR + bR, bottomPx: padB + bB })
                  : { leftPx: 0, topPx: 0, rightPx: 0, bottomPx: 0 },
                verticalAnchor: isCenteredVert ? 'middle' : 'top',
                noWrap,
                autoFitText: !hasBoxSurface,
                isEllipse: paint.isEllipse,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
              });
              return;
            }

            // Container (possibly painted card/callout/hr/quote/cmd) with complex/multiple children:
            // Emit its background shape first, then pseudo-elements, then recurse into children in CSS paint order!
            if (paint.fill || paint.fillGradient || paint.uniformBorder || paint.shadow) {
              const ownRot = parseRotation(cs.transform);
              pushElement({
                elementId: el.getAttribute('data-alta-id') || el.id || null,
                tagName: tag,
                dataAttributes: collectDataAttrs(el, true),
                zIndex: 0,
                bounds: unrotatedBounds(el, rect, ownRot),
                rotationDeg: ownRot,
                opacity: effOpacity,
                fillHex: paint.fill ? paint.fill.hex : null,
                strokeHex: paint.uniformBorder ? paint.uniformBorder.colorHex : null,
                strokeWidthPx: paint.uniformBorder ? paint.uniformBorder.widthPx : 0,
                cornerRadiusPx: paint.radiusPx,
                paragraphs: null,
                tableCells: null, columnWidthsPx: null, rowHeightsPx: null,
                imageSrc: null, altText: null, objectFit: null, inlineSvgMarkup: null,
                markedAsCaptureIsland: false, captureId: null,
                fillAlpha: paint.fill ? paint.fill.alpha : 1.0,
                fillGradient: paint.fillGradient,
                strokeAlpha: paint.uniformBorder ? paint.uniformBorder.alpha : 1.0,
                shadow: paint.shadow,
                textInsets: null, verticalAnchor: 'top', noWrap: false, autoFitText: false,
                isEllipse: paint.isEllipse,
                naturalWidth: 0, naturalHeight: 0, objectPositionX: 0.5, objectPositionY: 0.5, chartStyle: null
              });
            }
            if (paint.singleSideBorders.length > 0) {
              emitSingleSideBorders(el, rect, paint.singleSideBorders, effOpacity);
            }
            if (hasBeforePseudo) emitPseudoElement(el, cs, rect, '::before', effOpacity);

            // Check whether el has direct non-whitespace text nodes mixed with element children (e.g. figcaption, .cmd, li with <strong>).
            const hasDirectText = Array.from(el.childNodes).some(n => n.nodeType === Node.TEXT_NODE && (n.nodeValue || '').trim().length > 0);
            if (!hasDirectText) {
              for (const child of sortChildrenByPaintOrder(el)) walkElement(child, effOpacity);
            } else {
              let inlineChunk = [];
              const flushChunk = () => {
                if (inlineChunk.length > 0) {
                  emitTextRangeChunk(el, cs, inlineChunk, effOpacity);
                  inlineChunk = [];
                }
              };
              for (const ch of Array.from(el.childNodes)) {
                if (ch.nodeType === Node.TEXT_NODE) {
                  if ((ch.nodeValue || '').trim().length > 0 || inlineChunk.length > 0) inlineChunk.push(ch);
                } else if (ch.nodeType === Node.ELEMENT_NODE) {
                  const chCs = getComputedStyle(ch);
                  const ct = ch.tagName.toLowerCase();
                  const chHasSideBorder = (parseFloat(chCs.borderLeftWidth) > 0.1 && parseColor(chCs.borderLeftColor))
                    || (parseFloat(chCs.borderRightWidth) > 0.1 && parseColor(chCs.borderRightColor))
                    || (parseFloat(chCs.borderTopWidth) > 0.1 && parseColor(chCs.borderTopColor))
                    || (parseFloat(chCs.borderBottomWidth) > 0.1 && parseColor(chCs.borderBottomColor));
                  const isPureInline = !isBlockLikeDisplay(chCs.display) && ct !== 'img' && ct !== 'svg' && ct !== 'table' && ct !== 'hr' && !chHasSideBorder && !hasComplexChildForText(ch);
                  if (isPureInline) {
                    inlineChunk.push(ch);
                  } else {
                    flushChunk();
                    walkElement(ch, effOpacity);
                  }
                }
              }
              flushChunk();
            }

            if (hasAfterPseudo) emitPseudoElement(el, cs, rect, '::after', effOpacity);
          };

          for (const child of sortChildrenByPaintOrder(slideRoot)) {
            walkElement(child, 1.0);
          }

          // Measure visual overflow past the slide canvas or clipped slots.
          const vw = window.innerWidth || document.documentElement.clientWidth || 1920;
          const vh = window.innerHeight || document.documentElement.clientHeight || 1080;
          let overflowRightPx = 0;
          let overflowBottomPx = 0;
          for (const container of Array.from(document.querySelectorAll('.slide-root, .slide-slot'))) {
            const cs = getComputedStyle(container);
            if (cs.display === 'none' || cs.visibility === 'hidden') continue;
            const dx = container.scrollWidth - container.clientWidth;
            const dy = container.scrollHeight - container.clientHeight;
            if (dx > overflowRightPx) overflowRightPx = dx;
            if (dy > overflowBottomPx) overflowBottomPx = dy;
          }
          for (const item of elements) {
            if (item.dataAttributes && item.dataAttributes['data-layout-capture-isolated'] === 'true') continue;
            const r = item.bounds.x + item.bounds.width;
            const b = item.bounds.y + item.bounds.height;
            if (r - vw > overflowRightPx) overflowRightPx = r - vw;
            if (b - vh > overflowBottomPx) overflowBottomPx = b - vh;
          }
          if (overflowRightPx <= 2) overflowRightPx = 0;
          if (overflowBottomPx <= 2) overflowBottomPx = 0;

          return {
            backgroundHex: rootBgHex,
            backgroundGradient,
            needsBackgroundCapture,
            isDark,
            rootOffsetX: originX,
            rootOffsetY: originY,
            elements,
            missingFontFamilies: missingFonts,
            overflowRightPx: Math.round(overflowRightPx),
            overflowBottomPx: Math.round(overflowBottomPx)
          };
        })()
        """;

    private const string MeasureOverflowOnlyScript = """
        (() => {
          const vw = window.innerWidth || document.documentElement.clientWidth || 1920;
          const vh = window.innerHeight || document.documentElement.clientHeight || 1080;
          let overflowRightPx = 0;
          let overflowBottomPx = 0;
          for (const container of Array.from(document.querySelectorAll('.slide-root, .slide-slot'))) {
            const cs = getComputedStyle(container);
            if (cs.display === 'none' || cs.visibility === 'hidden') continue;
            const dx = container.scrollWidth - container.clientWidth;
            const dy = container.scrollHeight - container.clientHeight;
            if (dx > overflowRightPx) overflowRightPx = dx;
            if (dy > overflowBottomPx) overflowBottomPx = dy;
          }
          const selector = '[data-layout-capture="island"], [data-alta-id], [data-steps="true"] li, h1, h2, h3, h4, h5, h6, p, ul, ol, blockquote, pre, table, img, svg';
          for (const el of Array.from(document.querySelectorAll(selector))) {
            if (el.getAttribute('data-layout-capture-isolated') === 'true') continue;
            if (el.closest('[data-layout-capture-isolated="true"]')) continue;
            const cs = getComputedStyle(el);
            if (cs.display === 'none' || cs.visibility === 'hidden' || parseFloat(cs.opacity) <= 0.001) continue;
            const rect = el.getBoundingClientRect();
            if (rect.width < 0.5 || rect.height < 0.5) continue;
            const r = rect.x + rect.width;
            const b = rect.y + rect.height;
            if (r - vw > overflowRightPx) overflowRightPx = r - vw;
            if (b - vh > overflowBottomPx) overflowBottomPx = b - vh;
          }
          if (overflowRightPx <= 2) overflowRightPx = 0;
          if (overflowBottomPx <= 2) overflowBottomPx = 0;
          return {
            overflowRightPx: Math.round(overflowRightPx),
            overflowBottomPx: Math.round(overflowBottomPx)
          };
        })()
        """;

    internal sealed record ReadinessProbeResult(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string? Error);

    internal sealed record OverflowProbeResult(
        [property: JsonPropertyName("overflowRightPx")] double OverflowRightPx = 0,
        [property: JsonPropertyName("overflowBottomPx")] double OverflowBottomPx = 0);

    internal sealed record DomProbeResult(
        [property: JsonPropertyName("backgroundHex")] string? BackgroundHex,
        [property: JsonPropertyName("elements")] IReadOnlyList<MeasuredElementBox> Elements,
        [property: JsonPropertyName("missingFontFamilies")] IReadOnlyList<string> MissingFontFamilies,
        [property: JsonPropertyName("overflowRightPx")] double OverflowRightPx = 0,
        [property: JsonPropertyName("overflowBottomPx")] double OverflowBottomPx = 0,
        [property: JsonPropertyName("backgroundGradient")] MeasuredLinearGradient? BackgroundGradient = null,
        [property: JsonPropertyName("needsBackgroundCapture")] bool NeedsBackgroundCapture = false,
        [property: JsonPropertyName("isDark")] bool? IsDark = null,
        [property: JsonPropertyName("rootOffsetX")] double RootOffsetX = 0,
        [property: JsonPropertyName("rootOffsetY")] double RootOffsetY = 0);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PageLayoutExtractor.ReadinessProbeResult))]
[JsonSerializable(typeof(PageLayoutExtractor.OverflowProbeResult))]
[JsonSerializable(typeof(PageLayoutExtractor.DomProbeResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class PageLayoutJsonContext : JsonSerializerContext;
