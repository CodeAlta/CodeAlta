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
    string? Href);

/// <summary>A measured paragraph of styled text runs.</summary>
public sealed record MeasuredParagraph(
    string Align,
    double LineHeightPx,
    double SpaceBeforePx,
    double SpaceAfterPx,
    string? ListKind,
    int ListLevel,
    IReadOnlyList<MeasuredTextRun> Runs);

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
    IReadOnlyList<MeasuredParagraph> Paragraphs);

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
    string? CaptureId);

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
    double OverflowBottomPx = 0);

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
                var clipX = Math.Max(0, element.Bounds.X);
                var clipY = Math.Max(0, element.Bounds.Y);
                var clipRight = Math.Min(viewportWidth, element.Bounds.X + element.Bounds.Width);
                var clipBottom = Math.Min(viewportHeight, element.Bounds.Y + element.Bounds.Height);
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

                captures.Add(new MeasuredIslandCapture(element.CaptureId!, new MeasuredRect(clipX, clipY, clipW, clipH), png, pxW, pxH));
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
                probe.OverflowBottomPx);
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
          const toHex = (raw) => {
            if (!raw || raw === 'transparent' || raw === 'none') return null;
            const m = raw.match(/rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)(?:\s*,\s*([\d.]+))?\s*\)/i);
            if (!m) return null;
            const a = m[4] === undefined ? 1 : parseFloat(m[4]);
            if (!Number.isFinite(a) || a <= 0.004) return null;
            const h = (n) => Math.max(0, Math.min(255, Math.round(parseFloat(n)))).toString(16).padStart(2, '0').toUpperCase();
            return '#' + h(m[1]) + h(m[2]) + h(m[3]);
          };

          const parseRotation = (transform) => {
            if (!transform || transform === 'none') return 0;
            const m = transform.match(/matrix\(([^)]+)\)/);
            if (!m) return 0;
            const parts = m[1].split(',').map(v => parseFloat(v.trim()));
            if (parts.length < 2 || !Number.isFinite(parts[0]) || !Number.isFinite(parts[1])) return 0;
            return Math.atan2(parts[1], parts[0]) * (180 / Math.PI);
          };

          const claimedMatchOwners = new Set();
          const collectDataAttrs = (el) => {
            const out = {};
            for (const attr of Array.from(el.attributes || [])) {
              if (attr.name.startsWith('data-')) out[attr.name] = attr.value;
            }
            // Carry closest owning AST ID, click-build step, and Magic Move match key so browser-measured leaf shapes
            // stay joined to their AST motion metadata even when their wrapper is unpainted.
            const ownerEl = el.closest('[data-alta-id]');
            if (ownerEl && !out['data-alta-owner-id']) out['data-alta-owner-id'] = ownerEl.getAttribute('data-alta-id') || '';
            const stepEl = el.closest('[data-step]');
            if (stepEl && !out['data-step']) out['data-step'] = stepEl.getAttribute('data-step') || '';
            const matchEl = el.closest('[data-match]');
            if (matchEl) {
              if (!claimedMatchOwners.has(matchEl)) {
                claimedMatchOwners.add(matchEl);
                if (!out['data-match']) out['data-match'] = matchEl.getAttribute('data-match') || '';
              } else {
                // Only the primary measured box of a [data-match] container receives the match key so multi-paragraph frames
                // do not create duplicate !!<match> names that break PowerPoint Morph.
                delete out['data-match'];
              }
            }
            return out;
          };

          const primaryFont = (family) => {
            if (!family) return 'sans-serif';
            const first = family.split(',')[0].trim().replace(/^["']|["']$/g, '');
            return first || 'sans-serif';
          };

          const firstGradientHex = (el) => {
            let cur = el;
            while (cur) {
              const s = getComputedStyle(cur);
              const clip = (s.webkitBackgroundClip || s.backgroundClip || '').toLowerCase();
              if (clip.includes('text') && s.backgroundImage && s.backgroundImage !== 'none') {
                const matches = s.backgroundImage.match(/rgba?\([^)]+\)/gi);
                if (matches) {
                  for (const m of matches) {
                    const hex = toHex(m);
                    if (hex) return hex;
                  }
                }
              }
              cur = cur.parentElement;
            }
            return null;
          };

          const extractRunLines = (container) => {
            const lines = [[]];
            const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT);
            let node;
            while ((node = walker.nextNode())) {
              if (node.nodeType === Node.ELEMENT_NODE) {
                if (node.tagName === 'BR') {
                  const brCs = getComputedStyle(node);
                  if (brCs.display !== 'none' && brCs.visibility !== 'hidden') {
                    lines.push([]);
                  }
                }
                continue;
              }
              const text = node.nodeValue;
              const current = lines[lines.length - 1];
              if (!text || text.replace(/\s+/g, '') === '' && current.length === 0) continue;
              const parent = node.parentElement || container;
              const cs = getComputedStyle(parent);
              if (cs.display === 'none' || cs.visibility === 'hidden') continue;
              const anchor = parent.closest('a[href]');
              const ls = parseFloat(cs.letterSpacing);
              const deco = (cs.textDecorationLine || cs.textDecoration || '').toLowerCase();
              const runColor = toHex(cs.color) || firstGradientHex(parent) || '#F8FAFC';
              current.push({
                text: text.replace(/\r?\n/g, ' '),
                fontFamily: primaryFont(cs.fontFamily),
                fontSizePx: parseFloat(cs.fontSize) || 16,
                fontWeight: parseInt(cs.fontWeight, 10) || 400,
                italic: cs.fontStyle === 'italic' || cs.fontStyle === 'oblique',
                underline: deco.includes('underline'),
                strikethrough: deco.includes('line-through'),
                colorHex: runColor,
                letterSpacingPx: Number.isFinite(ls) ? ls : null,
                href: anchor ? anchor.getAttribute('href') : null
              });
            }
            // Trim trailing empty line caused by a trailing <br>, but preserve internal blank lines from repeated <br><br>.
            while (lines.length > 0 && lines[lines.length - 1].length === 0) lines.pop();
            const fallbackCs = getComputedStyle(container);
            const fallbackFont = primaryFont(fallbackCs.fontFamily);
            const fallbackSize = parseFloat(fallbackCs.fontSize) || 16;
            const fallbackColor = toHex(fallbackCs.color) || firstGradientHex(container) || '#F8FAFC';
            return lines.map(line => line.length > 0 ? line : [{
              text: ' ',
              fontFamily: fallbackFont,
              fontSizePx: fallbackSize,
              fontWeight: parseInt(fallbackCs.fontWeight, 10) || 400,
              italic: false,
              underline: false,
              strikethrough: false,
              colorHex: fallbackColor,
              letterSpacingPx: null,
              href: null
            }]);
          };

          const extractParagraphs = (el) => {
            const tag = el.tagName.toLowerCase();
            if (tag === 'ul' || tag === 'ol') {
              const items = Array.from(el.querySelectorAll(':scope > li'));
              const out = [];
              for (const li of items) {
                const cs = getComputedStyle(li);
                const lh = parseFloat(cs.lineHeight);
                const fs = parseFloat(cs.fontSize) || 16;
                const runLines = extractRunLines(li);
                const spaceBefore = parseFloat(cs.marginTop) || 0;
                const spaceAfter = parseFloat(cs.marginBottom) || 0;
                for (let i = 0; i < runLines.length; i++) {
                  out.push({
                    align: cs.textAlign || 'left',
                    lineHeightPx: Number.isFinite(lh) ? lh : fs * 1.25,
                    spaceBeforePx: i === 0 ? spaceBefore : 0,
                    spaceAfterPx: i === runLines.length - 1 ? spaceAfter : 0,
                    listKind: i === 0 ? (tag === 'ol' ? 'ordered' : 'bullet') : null,
                    listLevel: 0,
                    runs: runLines[i]
                  });
                }
              }
              return out;
            }
            const cs = getComputedStyle(el);
            const lh = parseFloat(cs.lineHeight);
            const fs = parseFloat(cs.fontSize) || 16;
            const runLines = extractRunLines(el);
            if (runLines.length === 0) return [];
            const spaceBefore = parseFloat(cs.marginTop) || 0;
            const spaceAfter = parseFloat(cs.marginBottom) || 0;
            return runLines.map((runs, idx) => ({
              align: cs.textAlign || 'left',
              lineHeightPx: Number.isFinite(lh) ? lh : fs * 1.25,
              spaceBeforePx: idx === 0 ? spaceBefore : 0,
              spaceAfterPx: idx === runLines.length - 1 ? spaceAfter : 0,
              listKind: null,
              listLevel: 0,
              runs
            }));
          };

          const extractTable = (tableEl) => {
            const cells = [];
            const rows = Array.from(tableEl.rows || []);
            const colWidths = [];
            const rowHeights = [];
            for (let r = 0; r < rows.length; r++) {
              const row = rows[r];
              const rRect = row.getBoundingClientRect();
              rowHeights.push(rRect.height);
              const trCells = Array.from(row.cells || []);
              for (let c = 0; c < trCells.length; c++) {
                const cell = trCells[c];
                const cRect = cell.getBoundingClientRect();
                if (r === 0) colWidths.push(cRect.width);
                const cs = getComputedStyle(cell);
                cells.push({
                  row: r,
                  column: c,
                  rowSpan: cell.rowSpan || 1,
                  colSpan: cell.colSpan || 1,
                  isHeader: cell.tagName.toLowerCase() === 'th',
                  fillHex: toHex(cs.backgroundColor),
                  borderColorHex: toHex(cs.borderBottomColor) || toHex(cs.borderRightColor),
                  borderWidthPx: parseFloat(cs.borderBottomWidth) || 0,
                  paragraphs: extractParagraphs(cell)
                });
              }
            }
            return { cells, colWidths, rowHeights };
          };

          const rootBg = toHex(getComputedStyle(document.body).backgroundColor)
            || toHex(getComputedStyle(document.documentElement).backgroundColor);

          const missingFonts = [];
          if (document.fonts) {
            for (const f of document.fonts) {
              if (f.status === 'error' || f.status === 'unloaded') {
                const name = primaryFont(f.family);
                if (!missingFonts.includes(name)) missingFonts.push(name);
              }
            }
          }

          const elements = [];
          const claimed = new Set();
          let captureSeq = 0;
          let zSeq = 0;

          const selector = '[data-layout-capture="island"], [data-alta-id], [data-steps="true"] li, h1, h2, h3, h4, h5, h6, p, ul, ol, blockquote, pre, table, img, svg';
          const candidates = Array.from(document.querySelectorAll(selector));

          for (const el of candidates) {
            if (claimed.has(el)) continue;
            let ancestorClaimed = false;
            let p = el.parentElement;
            while (p) {
              if (claimed.has(p)) { ancestorClaimed = true; break; }
              p = p.parentElement;
            }
            if (ancestorClaimed) continue;

            const cs = getComputedStyle(el);
            if (cs.display === 'none' || cs.visibility === 'hidden' || parseFloat(cs.opacity) <= 0.001) continue;
            const rect = el.getBoundingClientRect();
            if (rect.width < 0.5 || rect.height < 0.5) continue;

            const tag = el.tagName.toLowerCase();
            const isStepsList = (tag === 'ul' || tag === 'ol') && el.closest('[data-steps="true"]') !== null;
            if (isStepsList) continue; // Measure each direct <li> step item individually so PPTX p:timing targets each step!
            // Markdig wraps standalone Markdown images `![alt](src)` in `<p><img></p>`. Never let `<p>` claim and hide child media!
            if (tag === 'p' && el.querySelector('img, svg') !== null) {
              if (extractRunLines(el).length === 0) continue;
            }
            const isStepLi = tag === 'li' && el.closest('[data-steps="true"]') !== null;
            const isIsland = el.getAttribute('data-layout-capture') === 'island' || el.getAttribute('data-pptx-fallback') === 'island';
            const hasDirectLeafContent = isStepLi || ['h1','h2','h3','h4','h5','h6','p','ul','ol','blockquote','pre','table','img','svg'].includes(tag);
            const hasBoxPaint = !!(toHex(cs.backgroundColor) || (parseFloat(cs.borderTopWidth) > 0 && toHex(cs.borderTopColor)));
            if (!isIsland && !hasDirectLeafContent && !hasBoxPaint) continue;

            // Container with explicit [data-alta-id] that holds semantic leaf children: emit only its background shape if painted,
            // and let its semantic children be measured individually unless marked as a capture island.
            const isPaintedContainer = !isIsland && !hasDirectLeafContent && hasBoxPaint && el.querySelector('h1,h2,h3,h4,h5,h6,p,ul,ol,blockquote,pre,table,img,svg') !== null;

            const holdsChildMedia = tag === 'p' && el.querySelector('img, svg') !== null;
            if ((isIsland || tag === 'table' || tag === 'svg' || tag === 'ul' || tag === 'ol' || hasDirectLeafContent) && !holdsChildMedia) {
              claimed.add(el);
            }

            const zParsed = parseInt(cs.zIndex, 10);
            const zIndex = Number.isFinite(zParsed) ? zParsed : (++zSeq);
            const captureId = isIsland ? ('island-' + (++captureSeq)) : null;

            let paragraphs = null;
            let tableCells = null;
            let columnWidthsPx = null;
            let rowHeightsPx = null;
            let imageSrc = null;
            let altText = null;
            let objectFit = null;
            let inlineSvgMarkup = null;

            if (isIsland) {
              if (tag === 'svg') inlineSvgMarkup = el.outerHTML;
            } else if (tag === 'table') {
              const t = extractTable(el);
              tableCells = t.cells;
              columnWidthsPx = t.colWidths;
              rowHeightsPx = t.rowHeights;
            } else if (tag === 'img') {
              let src = el.getAttribute('src') || '';
              // PowerPoint OpenXML reliably embeds PNG and SVG; transcode WebP/JPEG/GIF/AVIF via offscreen canvas to lossless PNG.
              if (src && !/^data:image\/(png|svg\+xml)\b/i.test(src) && el.naturalWidth > 0 && el.naturalHeight > 0) {
                try {
                  const maxDim = 2400;
                  const ratio = Math.min(1, maxDim / Math.max(el.naturalWidth, el.naturalHeight));
                  const cw = Math.max(1, Math.round(el.naturalWidth * ratio));
                  const ch = Math.max(1, Math.round(el.naturalHeight * ratio));
                  const canvas = document.createElement('canvas');
                  canvas.width = cw;
                  canvas.height = ch;
                  const ctx = canvas.getContext('2d');
                  if (ctx) {
                    ctx.drawImage(el, 0, 0, cw, ch);
                    src = canvas.toDataURL('image/png');
                  }
                } catch { }
              }
              imageSrc = src;
              altText = el.getAttribute('alt') || '';
              objectFit = cs.objectFit || 'fill';
            } else if (tag === 'svg') {
              inlineSvgMarkup = el.outerHTML;
              altText = el.getAttribute('aria-label') || '';
            } else if (!isPaintedContainer) {
              paragraphs = extractParagraphs(el);
            }

            elements.push({
              elementId: el.getAttribute('data-alta-id') || el.id || null,
              tagName: tag,
              dataAttributes: collectDataAttrs(el),
              zIndex,
              bounds: { x: rect.x, y: rect.y, width: rect.width, height: rect.height },
              rotationDeg: parseRotation(cs.transform),
              opacity: parseFloat(cs.opacity) || 1,
              fillHex: toHex(cs.backgroundColor),
              strokeHex: parseFloat(cs.borderTopWidth) > 0 ? toHex(cs.borderTopColor) : null,
              strokeWidthPx: parseFloat(cs.borderTopWidth) || 0,
              cornerRadiusPx: parseFloat(cs.borderTopLeftRadius) || 0,
              paragraphs,
              tableCells,
              columnWidthsPx,
              rowHeightsPx,
              imageSrc,
              altText,
              objectFit,
              inlineSvgMarkup,
              markedAsCaptureIsland: isIsland,
              captureId
            });
          }

          // Measure visual overflow past the slide canvas or clipped slots (ignoring full-bleed background/shader layers).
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
            backgroundHex: rootBg,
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
        [property: JsonPropertyName("overflowBottomPx")] double OverflowBottomPx = 0);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PageLayoutExtractor.ReadinessProbeResult))]
[JsonSerializable(typeof(PageLayoutExtractor.OverflowProbeResult))]
[JsonSerializable(typeof(PageLayoutExtractor.DomProbeResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class PageLayoutJsonContext : JsonSerializerContext;
