using System.Globalization;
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

        return PagePrinter.RunSealedAsync(browser, selfContainedHtml, options.Timeout, async (page, token) =>
        {
            await page.EmulateAsync(new EmulationSettings
            {
                Viewport = (viewportWidth, viewportHeight, 1.0, false, false, viewportWidth > viewportHeight),
            }, token).ConfigureAwait(false);

            // Fail closed if fonts or images fail to reach readiness within ReadinessTimeout.
            var readinessScript = BuildReadinessScript(readinessMs, stillArg);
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
        }, cancellationToken);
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

          const extractRuns = (container) => {
            const runs = [];
            const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT);
            let node;
            while ((node = walker.nextNode())) {
              const text = node.nodeValue;
              if (!text || text.replace(/\s+/g, '') === '' && runs.length === 0) continue;
              const parent = node.parentElement || container;
              const cs = getComputedStyle(parent);
              if (cs.display === 'none' || cs.visibility === 'hidden') continue;
              const anchor = parent.closest('a[href]');
              const ls = parseFloat(cs.letterSpacing);
              const deco = (cs.textDecorationLine || cs.textDecoration || '').toLowerCase();
              runs.push({
                text: text.replace(/\r?\n/g, ' '),
                fontFamily: primaryFont(cs.fontFamily),
                fontSizePx: parseFloat(cs.fontSize) || 16,
                fontWeight: parseInt(cs.fontWeight, 10) || 400,
                italic: cs.fontStyle === 'italic' || cs.fontStyle === 'oblique',
                underline: deco.includes('underline'),
                strikethrough: deco.includes('line-through'),
                colorHex: toHex(cs.color) || '#000000',
                letterSpacingPx: Number.isFinite(ls) ? ls : null,
                href: anchor ? anchor.getAttribute('href') : null
              });
            }
            return runs;
          };

          const extractParagraphs = (el) => {
            const tag = el.tagName.toLowerCase();
            if (tag === 'ul' || tag === 'ol') {
              const items = Array.from(el.querySelectorAll(':scope > li'));
              return items.map(li => {
                const cs = getComputedStyle(li);
                const lh = parseFloat(cs.lineHeight);
                const fs = parseFloat(cs.fontSize) || 16;
                return {
                  align: cs.textAlign || 'left',
                  lineHeightPx: Number.isFinite(lh) ? lh : fs * 1.25,
                  spaceBeforePx: parseFloat(cs.marginTop) || 0,
                  spaceAfterPx: parseFloat(cs.marginBottom) || 0,
                  listKind: tag === 'ol' ? 'ordered' : 'bullet',
                  listLevel: 0,
                  runs: extractRuns(li)
                };
              }).filter(p => p.runs.length > 0);
            }
            const cs = getComputedStyle(el);
            const lh = parseFloat(cs.lineHeight);
            const fs = parseFloat(cs.fontSize) || 16;
            const runs = extractRuns(el);
            if (runs.length === 0) return [];
            return [{
              align: cs.textAlign || 'left',
              lineHeightPx: Number.isFinite(lh) ? lh : fs * 1.25,
              spaceBeforePx: parseFloat(cs.marginTop) || 0,
              spaceAfterPx: parseFloat(cs.marginBottom) || 0,
              listKind: null,
              listLevel: 0,
              runs
            }];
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
            const isStepLi = tag === 'li' && el.closest('[data-steps="true"]') !== null;
            const isIsland = el.getAttribute('data-layout-capture') === 'island' || el.getAttribute('data-pptx-fallback') === 'island';
            const hasDirectLeafContent = isStepLi || ['h1','h2','h3','h4','h5','h6','p','ul','ol','blockquote','pre','table','img','svg'].includes(tag);
            const hasBoxPaint = !!(toHex(cs.backgroundColor) || (parseFloat(cs.borderTopWidth) > 0 && toHex(cs.borderTopColor)));
            if (!isIsland && !hasDirectLeafContent && !hasBoxPaint) continue;

            // Container with explicit [data-alta-id] that holds semantic leaf children: emit only its background shape if painted,
            // and let its semantic children be measured individually unless marked as a capture island.
            const isPaintedContainer = !isIsland && !hasDirectLeafContent && hasBoxPaint && el.querySelector('h1,h2,h3,h4,h5,h6,p,ul,ol,blockquote,pre,table,img,svg') !== null;

            if (isIsland || tag === 'table' || tag === 'svg' || tag === 'ul' || tag === 'ol' || hasDirectLeafContent) {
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
              imageSrc = el.getAttribute('src');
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

    internal sealed record ReadinessProbeResult(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("error")] string? Error);

    internal sealed record DomProbeResult(
        [property: JsonPropertyName("backgroundHex")] string? BackgroundHex,
        [property: JsonPropertyName("elements")] IReadOnlyList<MeasuredElementBox> Elements,
        [property: JsonPropertyName("missingFontFamilies")] IReadOnlyList<string> MissingFontFamilies,
        [property: JsonPropertyName("overflowRightPx")] double OverflowRightPx = 0,
        [property: JsonPropertyName("overflowBottomPx")] double OverflowBottomPx = 0);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PageLayoutExtractor.ReadinessProbeResult))]
[JsonSerializable(typeof(PageLayoutExtractor.DomProbeResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class PageLayoutJsonContext : JsonSerializerContext;
