using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using CodeAlta.Browser.Cdp;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Launch;

namespace CodeAlta.Browser.Tools;

/// <summary>What a document is printed as.</summary>
public enum PagePrintKind
{
    /// <summary>A PDF document, as the browser prints the page.</summary>
    Pdf,

    /// <summary>A PNG image of the whole page.</summary>
    Png,
}

/// <summary>Options controlling viewport sizing and PDF paper/margin layout when printing a document.</summary>
public sealed record PagePrintOptions
{
    /// <summary>Gets the default print options.</summary>
    public static PagePrintOptions Default { get; } = new();

    /// <summary>Gets whether the page prints in landscape orientation.</summary>
    public bool Landscape { get; init; }

    /// <summary>Gets whether CSS <c>@page</c> size rules take precedence over explicit paper dimensions.</summary>
    public bool PreferCssPageSize { get; init; } = true;

    /// <summary>Gets the optional paper width in inches; null uses the browser or CSS <c>@page</c> default.</summary>
    public double? PaperWidthInches { get; init; }

    /// <summary>Gets the optional paper height in inches; null uses the browser or CSS <c>@page</c> default.</summary>
    public double? PaperHeightInches { get; init; }

    /// <summary>Gets the optional top margin in inches; null uses the browser default.</summary>
    public double? MarginTopInches { get; init; }

    /// <summary>Gets the optional bottom margin in inches; null uses the browser default.</summary>
    public double? MarginBottomInches { get; init; }

    /// <summary>Gets the optional left margin in inches; null uses the browser default.</summary>
    public double? MarginLeftInches { get; init; }

    /// <summary>Gets the optional right margin in inches; null uses the browser default.</summary>
    public double? MarginRightInches { get; init; }

    /// <summary>Gets whether CSS background colors and images are printed.</summary>
    public bool PrintBackground { get; init; } = true;

    /// <summary>Gets the optional emulated <c>prefers-color-scheme</c> (<c>light</c> or <c>dark</c>); null uses the browser default.</summary>
    public string? ColorScheme { get; init; }

    /// <summary>Gets the optional viewport width in CSS pixels before settling and printing.</summary>
    public int? ViewportWidth { get; init; }

    /// <summary>Gets the optional viewport height in CSS pixels before settling and printing.</summary>
    public int? ViewportHeight { get; init; }
}

/// <summary>Response returned by a sealed local site handler for <see cref="PagePrinter.CaptureSealedSiteAsync"/>.</summary>
/// <param name="Status">HTTP status code (for example 200 or 404).</param>
/// <param name="ContentType">Optional MIME content type when <paramref name="Status"/> is 200.</param>
/// <param name="Body">Optional response body bytes.</param>
public sealed record SealedSiteResponse(int Status, string? ContentType, byte[]? Body);

/// <summary>
/// A print that failed: this computer has no browser to print with, the browser did not start, or the document did
/// not finish in time or is more than a print holds. The message says which, for a person.
/// </summary>
public sealed class PagePrintException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Prints one HTML document with a Chromium browser of this computer, started for it alone and without a window. The
/// document is one text that holds everything it shows: it is served to the browser from the loopback, at an address
/// only this print knows, and the browser is let reach nothing else, neither the web, nor a port of this computer, nor
/// a file of its disks, whatever a script of the document asks for. Every connection of that browser goes through a
/// proxy that is the server of the document and answers for it alone: a connection the browser opens ahead of a
/// request, which no gate of requests sees, ends there too. The browser resolves no name and loads no extension. A
/// print has one time for all of it, the start of the browser included: a document that never finishes, or that asks
/// its reader a question, does not keep it longer.
/// </summary>
public static class PagePrinter
{
    /// <summary>How long a print has, by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The most pixels of a picture of a page: 50 million, a page of 1,600 by 31,250.</summary>
    internal const long MaximumPixels = 50_000_000;

    /// <summary>The most bytes of a PDF document.</summary>
    internal const long MaximumPdfBytes = 256L * 1024 * 1024;

    // How long a page that loaded has to draw what it draws after that: its fonts, the first frames of its scripts.
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(5);

    // Waits for the fonts, images, shaders, and first painted frames of the page.
    private const string Settled = """
        (async () => {
          const frame = () => new Promise(done => { requestAnimationFrame(() => done()); setTimeout(done, 250); });
          const deadline = Date.now() + 3500;
          const collectImages = (root, out, seen, state) => {
            if (!root || seen.has(root)) return;
            seen.add(root);
            let nodes;
            try { nodes = root.querySelectorAll('*'); } catch { return; }
            for (const el of nodes) {
              if (el.tagName === 'IMG') {
                out.push(el);
              } else if (el.tagName === 'IFRAME') {
                if (el.loading === 'lazy') {
                  el.loading = 'eager';
                  state.eagerized = true;
                }
                try {
                  if (el.contentDocument) collectImages(el.contentDocument, out, seen, state);
                } catch { }
              }
              if (el.shadowRoot) collectImages(el.shadowRoot, out, seen, state);
            }
          };
          const allImages = (state) => {
            const out = [];
            collectImages(document, out, new Set(), state);
            return out;
          };
          try { await document.fonts.ready; } catch { }
          try {
            for (let pass = 0; pass < 6 && Date.now() < deadline; pass++) {
              const state = { eagerized: false };
              const imgs = allImages(state);
              for (const img of imgs) {
                if (img.loading === 'lazy') {
                  img.loading = 'eager';
                  state.eagerized = true;
                }
              }
              const pendingImgs = imgs.filter(img => !img.complete);
              if (pendingImgs.length > 0) {
                const remaining = deadline - Date.now();
                if (remaining <= 0) break;
                await Promise.race([
                  Promise.all(pendingImgs.map(img => new Promise(res => {
                    if (img.complete) { res(); return; }
                    img.addEventListener('load', res, { once: true });
                    img.addEventListener('error', res, { once: true });
                  }))),
                  new Promise(res => setTimeout(res, remaining)),
                ]);
                await frame();
                continue;
              }
              if (state.eagerized || pass === 0) {
                await frame();
                continue;
              }
              break;
            }
            const decoded = allImages({ eagerized: false })
              .filter(img => img.complete && img.naturalWidth > 0 && typeof img.decode === 'function')
              .map(img => img.decode().catch(() => { }));
            if (decoded.length > 0 && Date.now() < deadline) {
              await Promise.race([
                Promise.all(decoded),
                new Promise(res => setTimeout(res, Math.min(500, Math.max(0, deadline - Date.now())))),
              ]);
            }
          } catch { }
          if (typeof window.__codealtaFreezeShadersAsync === 'function') {
            try { await window.__codealtaFreezeShadersAsync(null); } catch { }
          }
          if (typeof window.__codealtaPreparePrint === 'function') {
            try { window.__codealtaPreparePrint(); } catch { }
          }
          await frame();
          await frame();
        })()
        """;

    // The Chromium browsers, in the order one is chosen.
    private static readonly string[] Preferred = ["edge", "chrome", "chromium", "brave", "chrome-beta", "edge-beta"];

    /// <summary>Gets whether this computer has a browser to print with.</summary>
    public static bool IsAvailable => FindBrowser() is not null;

    /// <summary>Prints a document with a browser of this computer.</summary>
    /// <param name="html">The document, as UTF-8.</param>
    /// <param name="kind">What it is printed as.</param>
    /// <param name="timeout">How long the print has, the start of the browser included.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <returns>The bytes of the PDF or of the PNG.</returns>
    /// <exception cref="PagePrintException">The print failed; see <see cref="PagePrintException"/>.</exception>
    public static Task<byte[]> PrintAsync(ReadOnlyMemory<byte> html, PagePrintKind kind, TimeSpan timeout, CancellationToken cancellationToken)
        => PrintAsync(html, kind, PagePrintOptions.Default, timeout, cancellationToken);

    /// <summary>Prints a document with a browser of this computer using explicit paper, margin, and viewport options.</summary>
    /// <param name="html">The document, as UTF-8.</param>
    /// <param name="kind">What it is printed as.</param>
    /// <param name="options">Paper size, margin, background, and viewport options.</param>
    /// <param name="timeout">How long the print has, the start of the browser included.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <returns>The bytes of the PDF or of the PNG.</returns>
    /// <exception cref="PagePrintException">The print failed; see <see cref="PagePrintException"/>.</exception>
    public static Task<byte[]> PrintAsync(ReadOnlyMemory<byte> html, PagePrintKind kind, PagePrintOptions options, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return FindBrowser() is { } browser
            ? PrintAsync(browser, html, kind, options, timeout, cancellationToken)
            : Task.FromException<byte[]>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));
    }

    /// <summary>
    /// Renders a local multi-file site (such as an artifact folder served offline) in a sealed loopback Chromium browser
    /// that can reach only files served by <paramref name="resolve"/>, and captures a PNG screenshot of the viewport.
    /// </summary>
    /// <param name="resolve">
    /// Callback given the secret view path prefix (for example <c>/&lt;secret&gt;/</c>), the encoded path below
    /// <c>page/</c>, and the request <c>Accept</c> header; returns the response to serve.
    /// </param>
    /// <param name="initialRelativePath">Encoded relative path below <c>page/</c> to navigate to.</param>
    /// <param name="viewportWidth">Viewport width in CSS pixels (clamped to 160..3840).</param>
    /// <param name="viewportHeight">Viewport height in CSS pixels (clamped to 120..2160).</param>
    /// <param name="timeout">Total time limit, including browser startup.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>PNG bytes of the captured viewport.</returns>
    /// <exception cref="PagePrintException">No Chromium browser is available, or rendering failed.</exception>
    public static Task<byte[]> CaptureSealedSiteAsync(
        Func<string, string, string?, SealedSiteResponse> resolve,
        string initialRelativePath,
        int viewportWidth,
        int viewportHeight,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentException.ThrowIfNullOrEmpty(initialRelativePath);
        return FindBrowser() is { } browser
            ? CaptureSealedSiteWithBrowserAsync(browser, resolve, initialRelativePath, viewportWidth, viewportHeight, timeout, cancellationToken)
            : Task.FromException<byte[]>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));
    }

    /// <summary>
    /// Prints a local multi-file site (such as an artifact folder served offline) to PDF or full-page PNG in a sealed
    /// loopback Chromium browser that can reach only files served by <paramref name="resolve"/>.
    /// </summary>
    /// <param name="resolve">
    /// Callback given the secret view path prefix, the encoded path below <c>page/</c>, and the request <c>Accept</c>
    /// header; returns the response to serve.
    /// </param>
    /// <param name="initialRelativePath">Encoded relative path below <c>page/</c> to navigate to.</param>
    /// <param name="kind">What it is printed as.</param>
    /// <param name="options">Paper size, margin, background, color scheme, and viewport options.</param>
    /// <param name="timeout">Total time limit, including browser startup.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The bytes of the PDF or of the PNG.</returns>
    /// <exception cref="PagePrintException">No Chromium browser is available, or printing failed.</exception>
    public static Task<byte[]> PrintSealedSiteAsync(
        Func<string, string, string?, SealedSiteResponse> resolve,
        string initialRelativePath,
        PagePrintKind kind,
        PagePrintOptions options,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentException.ThrowIfNullOrEmpty(initialRelativePath);
        ArgumentNullException.ThrowIfNull(options);
        return FindBrowser() is { } browser
            ? PrintSealedSiteWithBrowserAsync(browser, resolve, initialRelativePath, kind, options, timeout, cancellationToken)
            : Task.FromException<byte[]>(new PagePrintException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer."));
    }

    internal static Task<byte[]> CaptureSealedSiteWithBrowserAsync(
        InstalledBrowser browser,
        Func<string, string, string?, SealedSiteResponse> resolve,
        string initialRelativePath,
        int viewportWidth,
        int viewportHeight,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var vw = Math.Clamp(viewportWidth, 160, 3840);
        var vh = Math.Clamp(viewportHeight, 120, 2160);
        return RunSealedSiteWithBrowserAsync(
            browser,
            resolve,
            initialRelativePath,
            timeout,
            beforeNavigate: (page, token) => page.EmulateAsync(new EmulationSettings
            {
                Viewport = (vw, vh, 1.0, false, false, vw > vh),
            }, token),
            action: async (page, token) =>
            {
                await SettleAsync(page, token).ConfigureAwait(false);
                return await page.ScreenshotAsync(new ScreenshotRequest
                {
                    Format = "png",
                    Clip = (0, 0, vw, vh),
                    Scale = 1.0,
                    MaximumPixels = MaximumPixels,
                }, token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    internal static Task<byte[]> PrintSealedSiteWithBrowserAsync(
        InstalledBrowser browser,
        Func<string, string, string?, SealedSiteResponse> resolve,
        string initialRelativePath,
        PagePrintKind kind,
        PagePrintOptions options,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RunSealedSiteWithBrowserAsync(
            browser,
            resolve,
            initialRelativePath,
            timeout,
            beforeNavigate: (page, token) => ApplyOptionsAsync(page, options, token),
            action: async (page, token) =>
            {
                await SettleAsync(page, token).ConfigureAwait(false);
                return await PrintOrScreenshotAsync(page, kind, options, token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private static async Task<byte[]> RunSealedSiteWithBrowserAsync(
        InstalledBrowser browser,
        Func<string, string, string?, SealedSiteResponse> resolve,
        string initialRelativePath,
        TimeSpan timeout,
        Func<IBrowserPage, CancellationToken, Task>? beforeNavigate,
        Func<IBrowserPage, CancellationToken, Task<byte[]>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentException.ThrowIfNullOrEmpty(initialRelativePath);
        ArgumentNullException.ThrowIfNull(action);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var folder = Directory.CreateTempSubdirectory("codealta-site-capture-").FullName;
        try
        {
            await using var site = new SealedSiteHost(resolve);
            var proxy = $"127.0.0.1:{site.Port}";
            var launch = await ChromiumLauncher.LaunchAsync(new BrowserLaunchOptions { Executable = browser.ExecutablePath, ProfileDirectory = folder, Headless = true, Proxy = proxy, Sealed = true },
                deadline.Token).ConfigureAwait(false);
            CdpBrowserConnection connected;
            try
            {
                connected = await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                await launch.Process.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            await using var connection = connected;
            await using var context = await connection.CreateContextAsync(new BrowserContextOptions
            {
                Proxy = proxy,
                GateDocuments = true,
                GatesLoopback = true,
                Gate = (url, _, _) => new(site.IsAllowed(url) ? null : "A sealed artifact capture loads only files of its artifact."),
            }, deadline.Token).ConfigureAwait(false);
            var page = await context.NewPageAsync(background: false, deadline.Token).ConfigureAwait(false);
            if (beforeNavigate is not null)
                await beforeNavigate(page, deadline.Token).ConfigureAwait(false);
            using var dialogs = page.AnswerDialogs(static _ => (false, null));
            var startUrl = site.PageUri(initialRelativePath);
            await page.NavigateAsync(startUrl.AbsoluteUri, timeout, deadline.Token).ConfigureAwait(false);
            return await action(page, deadline.Token).ConfigureAwait(false);
        }
        catch (PagePrintException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PagePrintException($"{browser.Name} did not finish within {timeout.TotalSeconds:0} s: the page never settles, or is too large.");
        }
        catch (Exception exception) when (exception is BrowserLaunchException or BrowserToolException or CdpException or WebSocketException or IOException or InvalidDataException or TimeoutException or ObjectDisposedException)
        {
            throw new PagePrintException($"{browser.Name} could not capture the page: {exception.Message}", exception);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* A browser that is still closing. */ }
        }
    }

    /// <summary>Finds a Chromium browser of this computer to print with; null when it has none.</summary>
    internal static InstalledBrowser? FindBrowser()
    {
        var browsers = BrowserCatalog.Find(BrowserEnvironment.Current()).Where(static browser => browser.Engine == BrowserEngine.Chromium).ToArray();
        return Preferred.Select(id => browsers.FirstOrDefault(browser => browser.Id == id)).FirstOrDefault(static browser => browser is not null) ?? browsers.FirstOrDefault();
    }

    /// <summary>Prints a document with a given browser.</summary>
    /// <exception cref="PagePrintException">The print failed; see <see cref="PagePrintException"/>.</exception>
    internal static Task<byte[]> PrintAsync(InstalledBrowser browser, ReadOnlyMemory<byte> html, PagePrintKind kind, TimeSpan timeout, CancellationToken cancellationToken)
        => PrintAsync(browser, html, kind, PagePrintOptions.Default, timeout, cancellationToken);

    /// <summary>Prints a document with a given browser and options.</summary>
    /// <exception cref="PagePrintException">The print failed; see <see cref="PagePrintException"/>.</exception>
    internal static Task<byte[]> PrintAsync(InstalledBrowser browser, ReadOnlyMemory<byte> html, PagePrintKind kind, PagePrintOptions options, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RunSealedAsync(
            browser,
            html,
            timeout,
            beforeNavigate: (page, token) => ApplyOptionsAsync(page, options, token),
            action: async (page, token) =>
            {
                await SettleAsync(page, token).ConfigureAwait(false);
                return await PrintOrScreenshotAsync(page, kind, options, token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private static async Task ApplyOptionsAsync(IBrowserPage page, PagePrintOptions options, CancellationToken token)
    {
        var hasViewport = options.ViewportWidth is > 0 and <= 8192 && options.ViewportHeight is > 0 and <= 8192;
        if (!hasViewport && options.ColorScheme is null) return;
        await page.EmulateAsync(new EmulationSettings
        {
            Viewport = hasViewport
                ? (options.ViewportWidth!.Value, options.ViewportHeight!.Value, 1.0, false, false, options.Landscape)
                : null,
            ColorScheme = options.ColorScheme,
        }, token).ConfigureAwait(false);
    }

    private static Task<byte[]> PrintOrScreenshotAsync(IBrowserPage page, PagePrintKind kind, PagePrintOptions options, CancellationToken token)
        => kind == PagePrintKind.Pdf
            ? page.PrintAsync(new PrintRequest
            {
                Landscape = options.Landscape,
                Backgrounds = options.PrintBackground,
                PreferCssPageSize = options.PreferCssPageSize,
                PaperWidth = options.PaperWidthInches,
                PaperHeight = options.PaperHeightInches,
                MarginTop = options.MarginTopInches,
                MarginBottom = options.MarginBottomInches,
                MarginLeft = options.MarginLeftInches,
                MarginRight = options.MarginRightInches,
                MaximumBytes = MaximumPdfBytes,
            }, token)
            : page.ScreenshotAsync(new ScreenshotRequest { Format = "png", FullPage = true, MaximumPixels = MaximumPixels }, token);

    /// <summary>
    /// Runs a callback against a single self-contained HTML document mounted in a sealed loopback Chromium browser
    /// that can reach only that one document URL.
    /// </summary>
    internal static Task<T> RunSealedAsync<T>(
        InstalledBrowser browser,
        ReadOnlyMemory<byte> html,
        TimeSpan timeout,
        Func<IBrowserPage, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
        => RunSealedAsync(browser, html, timeout, beforeNavigate: null, action, cancellationToken);

    private static async Task<T> RunSealedAsync<T>(
        InstalledBrowser browser,
        ReadOnlyMemory<byte> html,
        TimeSpan timeout,
        Func<IBrowserPage, CancellationToken, Task>? beforeNavigate,
        Func<IBrowserPage, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(action);
        // One time for the whole run: the start of the browser, the document, what it draws, and the callback.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        // A folder of this run alone, which nobody else of this computer reads: the profile of the browser.
        var folder = Directory.CreateTempSubdirectory("codealta-print-").FullName;
        try
        {
            return await RunSealedInAsync(browser, folder, html, timeout, beforeNavigate, action, deadline.Token).ConfigureAwait(false);
        }
        catch (PagePrintException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PagePrintException($"{browser.Name} did not finish within {timeout.TotalSeconds:0} s: the page never settles, or is too large.");
        }
        catch (Exception exception) when (exception is BrowserLaunchException or BrowserToolException or CdpException or WebSocketException or IOException or InvalidDataException or TimeoutException or ObjectDisposedException)
        {
            throw new PagePrintException($"{browser.Name} could not process the page: {exception.Message}", exception);
        }
        finally
        {
            // The browser deletes its profile when it ends; this is for a browser that never started.
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* A browser that is still closing. */ }
        }
    }

    private static async Task<T> RunSealedInAsync<T>(
        InstalledBrowser browser,
        string folder,
        ReadOnlyMemory<byte> html,
        TimeSpan timeout,
        Func<IBrowserPage, CancellationToken, Task>? beforeNavigate,
        Func<IBrowserPage, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await using var site = new OneDocument(html);
        var proxy = $"127.0.0.1:{site.Address.Port}";
        var launch = await ChromiumLauncher.LaunchAsync(new BrowserLaunchOptions { Executable = browser.ExecutablePath, ProfileDirectory = folder, Headless = true, Proxy = proxy, Sealed = true },
            cancellationToken).ConfigureAwait(false);
        CdpBrowserConnection connected;
        try
        {
            connected = await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The connection owns the browser once it is made: until then, this run does.
            await launch.Process.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await using var connection = connected;
        // The one address the browser may ask for is the document: every other request, to the web or to this computer, is refused.
        var address = site.Address;
        await using var context = await connection.CreateContextAsync(new BrowserContextOptions
        {
            Proxy = proxy, GateDocuments = true, GatesLoopback = true,
            Gate = (url, _, _) => new(string.Equals(url.AbsoluteUri, address.AbsoluteUri, StringComparison.Ordinal) ? null : "A print loads its document and nothing else."),
        }, cancellationToken).ConfigureAwait(false);
        var page = await context.NewPageAsync(background: false, cancellationToken).ConfigureAwait(false);
        if (beforeNavigate is not null)
            await beforeNavigate(page, cancellationToken).ConfigureAwait(false);
        // A question the document asks (an alert, a confirmation) has nobody to answer it: it is dismissed, and the scripts go on.
        using var dialogs = page.AnswerDialogs(static _ => (false, null));
        await page.NavigateAsync(address.AbsoluteUri, timeout, cancellationToken).ConfigureAwait(false);
        return await action(page, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a callback against a sealed loopback Chromium browser whose proxy serves only HTML documents registered
    /// on <see cref="SealedDocumentHost"/> and refuses every other request. Ideal for fast multi-slide layout checks
    /// and preview renders without launching a browser per slide.
    /// </summary>
    internal static async Task<T> RunSealedBatchAsync<T>(
        InstalledBrowser browser,
        TimeSpan timeout,
        Func<IBrowserContext, SealedDocumentHost, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(action);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var folder = Directory.CreateTempSubdirectory("codealta-print-batch-").FullName;
        try
        {
            await using var host = new SealedDocumentHost();
            var proxy = $"127.0.0.1:{host.Port}";
            var launch = await ChromiumLauncher.LaunchAsync(new BrowserLaunchOptions { Executable = browser.ExecutablePath, ProfileDirectory = folder, Headless = true, Proxy = proxy, Sealed = true },
                deadline.Token).ConfigureAwait(false);
            CdpBrowserConnection connected;
            try
            {
                connected = await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                await launch.Process.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            await using var connection = connected;
            await using var context = await connection.CreateContextAsync(new BrowserContextOptions
            {
                Proxy = proxy,
                GateDocuments = true,
                GatesLoopback = true,
                Gate = (url, _, _) => new(host.IsAllowed(url) ? null : "A sealed batch loads only its registered documents."),
            }, deadline.Token).ConfigureAwait(false);
            return await action(context, host, deadline.Token).ConfigureAwait(false);
        }
        catch (PagePrintException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PagePrintException($"{browser.Name} did not finish batch rendering within {timeout.TotalSeconds:0} s.");
        }
        catch (Exception exception) when (exception is BrowserLaunchException or BrowserToolException or CdpException or WebSocketException or IOException or InvalidDataException or TimeoutException or ObjectDisposedException)
        {
            throw new PagePrintException($"{browser.Name} could not process the batch: {exception.Message}", exception);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    // Loopback document proxy for sealed multi-document runs: serves registered secret paths and refuses everything else.
    internal sealed class SealedDocumentHost : IAsyncDisposable
    {
        private const int MaximumClients = 32;
        private static readonly TimeSpan ClientTime = TimeSpan.FromSeconds(15);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private readonly HashSet<Task> _answering = [];
        private readonly ConcurrentDictionary<string, ReadOnlyMemory<byte>> _byPath = new(StringComparer.Ordinal);
        private readonly string _secretPrefix;
        private readonly Task _serving;
        private int _nextId;

        public SealedDocumentHost()
        {
            _secretPrefix = "/" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)) + "/";
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serving = ServeAsync();
        }

        public int Port { get; }

        public Uri RegisterHtml(ReadOnlyMemory<byte> html)
        {
            var seq = Interlocked.Increment(ref _nextId);
            var path = $"{_secretPrefix}{seq}.html";
            _byPath[path] = html;
            return new Uri($"http://127.0.0.1:{Port}{path}");
        }

        public void Unregister(Uri uri)
        {
            _byPath.TryRemove(uri.AbsolutePath, out _);
        }

        public bool IsAllowed(Uri url)
            => string.Equals(url.Scheme, "http", StringComparison.OrdinalIgnoreCase)
               && string.Equals(url.Host, "127.0.0.1", StringComparison.Ordinal)
               && url.Port == Port
               && _byPath.ContainsKey(url.AbsolutePath);

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_answering.Count >= MaximumClients)
                        {
                            client.Dispose();
                            continue;
                        }

                        var answer = Task.Run(() => AnswerAsync(client), CancellationToken.None);
                        _answering.Add(answer);
                        _ = answer.ContinueWith(Answered, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private void Answered(Task answer)
        {
            lock (_gate) _answering.Remove(answer);
        }

        private async Task AnswerAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (var time = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    time.CancelAfter(ClientTime);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var read = 0;
                    while (read < buffer.Length && buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(read), time.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }

                    var end = buffer.AsSpan(0, read).IndexOf("\r\n"u8);
                    var line = Encoding.ASCII.GetString(buffer, 0, end < 0 ? read : end).Split(' ');
                    ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
                    var found = false;
                    if (line.Length == 3 && line[0] == "GET")
                    {
                        var reqTarget = line[1];
                        var path = reqTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            && Uri.TryCreate(reqTarget, UriKind.Absolute, out var parsed)
                            ? parsed.AbsolutePath
                            : reqTarget;
                        found = _byPath.TryGetValue(path, out body);
                    }

                    var head = $"HTTP/1.1 {(found ? "200 OK" : "403 Forbidden")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n"
                        + "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), time.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, time.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            await _serving.ConfigureAwait(false);
            Task[] answering;
            lock (_gate) answering = [.. _answering];
            await Task.WhenAll(answering).ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    // Lets a page that loaded draw what it draws after that. A page that never settles, or whose scripts fail, is printed as it is.
    private static async Task SettleAsync(IBrowserPage page, CancellationToken cancellationToken)
    {
        using var settling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        settling.CancelAfter(Settling);
        try
        {
            await page.EvaluateAsync(Settled, isFunction: false, [], settling.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The time of the page to settle is over.
        }
        catch (BrowserToolException)
        {
            // The page has no document a script runs in, or changed what the wait uses.
        }
    }

    // One document on the loopback, at an address nobody can guess, for as long as its print lasts. It is also the
    // proxy of the browser that prints it: asked for its document, by its address or by its path, it gives it; asked
    // for anything else, a page of the web or a tunnel to a host, it refuses.
    private sealed class OneDocument : IAsyncDisposable
    {
        // More connections at once than a browser opens for one document are not answered.
        private const int MaximumClients = 16;

        // How long a connection has to send its request and take its answer.
        private static readonly TimeSpan ClientTime = TimeSpan.FromSeconds(15);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private readonly HashSet<Task> _answering = [];
        private readonly ReadOnlyMemory<byte> _html;
        private readonly string _path;
        private readonly Task _serving;

        public OneDocument(ReadOnlyMemory<byte> html)
        {
            _html = html;
            _path = $"/{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))}/index.html";
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}");
            _serving = ServeAsync();
        }

        public Uri Address { get; }

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_answering.Count >= MaximumClients)
                        {
                            client.Dispose();
                            continue;
                        }

                        // The answer starts under the gate, so that it is among the answers before it can end.
                        var answer = Task.Run(() => AnswerAsync(client), CancellationToken.None);
                        _answering.Add(answer);
                        _ = answer.ContinueWith(Answered, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The print ended.
            }
        }

        private void Answered(Task answer)
        {
            lock (_gate) _answering.Remove(answer);
        }

        private async Task AnswerAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (var time = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    time.CancelAfter(ClientTime);
                    var stream = client.GetStream();
                    // The request line and its headers: no more than a browser sends for one address.
                    var buffer = new byte[8192];
                    var read = 0;
                    while (read < buffer.Length && buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(read), time.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }

                    var end = buffer.AsSpan(0, read).IndexOf("\r\n"u8);
                    var line = Encoding.ASCII.GetString(buffer, 0, end < 0 ? read : end).Split(' ');
                    var found = line.Length == 3 && line[0] == "GET" && (string.Equals(line[1], _path, StringComparison.Ordinal) || string.Equals(line[1], Address.AbsoluteUri, StringComparison.Ordinal));
                    var body = found ? _html : ReadOnlyMemory<byte>.Empty;
                    var head = $"HTTP/1.1 {(found ? "200 OK" : "403 Forbidden")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n"
                        + "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), time.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, time.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // A browser that went away, or that took too long, asks for nothing more.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            await _serving.ConfigureAwait(false);
            Task[] answering;
            lock (_gate) answering = [.. _answering];
            // An answer ends with the print: it is waited for, so that nothing of it runs after.
            await Task.WhenAll(answering).ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    // Loopback proxy that serves a local artifact's files under a secret prefix (/<secret>/page/...) and refuses every other request.
    private sealed class SealedSiteHost : IAsyncDisposable
    {
        private const int MaximumClients = 64;
        private static readonly TimeSpan ClientTime = TimeSpan.FromSeconds(15);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private readonly HashSet<Task> _answering = [];
        private readonly Func<string, string, string?, SealedSiteResponse> _resolve;
        private readonly string _viewPrefix;
        private readonly string _pagePrefix;
        private readonly Task _serving;

        public SealedSiteHost(Func<string, string, string?, SealedSiteResponse> resolve)
        {
            _resolve = resolve;
            _viewPrefix = "/" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)) + "/";
            _pagePrefix = _viewPrefix + "page/";
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serving = ServeAsync();
        }

        public int Port { get; }

        public Uri PageUri(string relativePath)
            => new($"http://127.0.0.1:{Port}{_pagePrefix}{relativePath.TrimStart('/')}");

        public bool IsAllowed(Uri url)
            => string.Equals(url.Scheme, "http", StringComparison.OrdinalIgnoreCase)
               && string.Equals(url.Host, "127.0.0.1", StringComparison.Ordinal)
               && url.Port == Port
               && url.AbsolutePath.StartsWith(_pagePrefix, StringComparison.Ordinal);

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_answering.Count >= MaximumClients)
                        {
                            client.Dispose();
                            continue;
                        }

                        var answer = Task.Run(() => AnswerAsync(client), CancellationToken.None);
                        _answering.Add(answer);
                        _ = answer.ContinueWith(Answered, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private void Answered(Task answer)
        {
            lock (_gate) _answering.Remove(answer);
        }

        private async Task AnswerAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (var time = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    time.CancelAfter(ClientTime);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var read = 0;
                    while (read < buffer.Length && buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(read), time.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        read += count;
                    }

                    var raw = Encoding.ASCII.GetString(buffer, 0, read);
                    var headerLines = raw.Split("\r\n");
                    var requestLine = headerLines.Length > 0 ? headerLines[0].Split(' ') : [];
                    string? accept = null;
                    string? hostHeader = null;
                    for (var i = 1; i < headerLines.Length; i++)
                    {
                        if (headerLines[i].Length == 0) break;
                        if (headerLines[i].StartsWith("Accept:", StringComparison.OrdinalIgnoreCase))
                            accept = headerLines[i]["Accept:".Length..].Trim();
                        else if (headerLines[i].StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                            hostHeader = headerLines[i]["Host:".Length..].Trim();
                    }

                    var status = 403;
                    var contentType = "text/plain; charset=utf-8";
                    byte[] body = [];
                    var contentLength = 0;
                    var isHead = requestLine.Length == 3 && requestLine[0] == "HEAD";
                    if (requestLine.Length == 3 && (requestLine[0] == "GET" || isHead))
                    {
                        string? path = null;
                        var reqTarget = requestLine[1];
                        if (reqTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Uri.TryCreate(reqTarget, UriKind.Absolute, out var parsed)
                                && string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(parsed.Host, "127.0.0.1", StringComparison.Ordinal)
                                && parsed.Port == Port)
                            {
                                path = parsed.AbsolutePath;
                            }
                        }
                        else if (reqTarget.StartsWith('/')
                            && (hostHeader is null || string.Equals(hostHeader, $"127.0.0.1:{Port}", StringComparison.Ordinal)))
                        {
                            path = reqTarget;
                            var queryIndex = path.IndexOfAny(['?', '#']);
                            if (queryIndex >= 0) path = path[..queryIndex];
                        }

                        if (path is not null && path.StartsWith(_pagePrefix, StringComparison.Ordinal))
                        {
                            var relative = path[_pagePrefix.Length..];
                            var resolved = _resolve(_viewPrefix, relative, accept);
                            status = resolved.Status;
                            if (!string.IsNullOrWhiteSpace(resolved.ContentType) && !resolved.ContentType.AsSpan().ContainsAny('\r', '\n'))
                                contentType = resolved.ContentType;
                            if (resolved.Body is { } bytes)
                            {
                                contentLength = bytes.Length;
                                if (!isHead) body = bytes;
                            }
                        }
                    }

                    var statusText = status switch
                    {
                        200 => "200 OK",
                        404 => "404 Not Found",
                        500 => "500 Internal Server Error",
                        _ => "403 Forbidden",
                    };
                    var head = $"HTTP/1.1 {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {contentLength}\r\nCache-Control: no-store\r\n"
                        + "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), time.Token).ConfigureAwait(false);
                    if (!isHead && body.Length > 0) await stream.WriteAsync(body, time.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            await _serving.ConfigureAwait(false);
            Task[] answering;
            lock (_gate) answering = [.. _answering];
            await Task.WhenAll(answering).ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
