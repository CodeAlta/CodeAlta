using System.Globalization;
using System.Text.Json;
using CodeAlta.Browser.Agent;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Tools;
using NeoAstra;

namespace CodeAlta.Desktop.Browser.Embedded;

/// <summary>
/// A browser tab of the browser built into the application, as the tools of an agent drive it: the same tab the user
/// sees beside the session. Coordinates are CSS pixels of the viewport.
/// </summary>
/// <remarks>
/// <para>
/// The agent of CodeAlta runs in a JavaScript world of its own (<see cref="BrowserScriptWorld"/>), which the page cannot
/// see, and so does its input, made of DOM events (<see cref="EmbeddedWorldScripts"/>). What the engine of the system
/// has no common way for is said so: the files of a file input, a capture of the whole document, the bodies of
/// requests, emulation, traces.
/// </para>
/// <para>
/// The console and the requests of the page are recorded by a script of the page itself and read every half second:
/// they are what the page says of itself.
/// </para>
/// </remarks>
internal sealed partial class EmbeddedPage : IBrowserPage, IAsyncDisposable
{
    /// <summary>How long a call of the agent, or a script, may take.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How often the console and the requests the page recorded are read.</summary>
    internal static readonly TimeSpan LogInterval = TimeSpan.FromMilliseconds(500);

    private const string LogKey = "codealta.log";

    private readonly DesktopBrowsers _browsers;
    private readonly string _sessionId;
    private readonly Timer _logClock;
    private long _navigations;
    private long _logged;
    // The navigations of the views the tab had before the one it has now, which counts from zero again.
    private long _earlierNavigations;
    private IBrowserViewDriver? _counted;
    private int _reading;
    private bool _disposed;

    /// <summary>Creates the page of a browser tab of a session.</summary>
    /// <param name="browsers">The browsers of the sessions.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The browser tab.</param>
    internal EmbeddedPage(DesktopBrowsers browsers, string sessionId, string pageId)
    {
        (_browsers, _sessionId, PageId) = (browsers, sessionId, pageId);
        _logClock = new Timer(static state => _ = ((EmbeddedPage)state!).ReadLogAsync(), this, LogInterval, LogInterval);
    }

    /// <summary>Gets the browser tab.</summary>
    internal string PageId { get; }

    private BrowserPageInfo? Info => _browsers.Peek(_sessionId)?.Pages.FirstOrDefault(page => page.Id == PageId);

    /// <inheritdoc />
    public string Url => Info?.Address ?? BrowserAddress.Blank;

    /// <inheritdoc />
    public string Title => Info?.Title ?? string.Empty;

    /// <inheritdoc />
    public bool IsClosed => _disposed || !Open;

    // Whether the session still has the tab: a session that is gone, deleted with its browser, has none.
    private bool Open => _browsers.Peek(_sessionId) is { } session && session.Pages.Any(page => page.Id == PageId);

    /// <inheritdoc />
    public BrowserFrame MainFrame { get; } = new("main");

    /// <inheritdoc />
    public PageLog Log { get; } = new();

    /// <inheritdoc />
    public PageDialog? Dialog => Info?.Dialog is { } dialog ? new(dialog.Kind, dialog.Message, dialog.DefaultText) : null;

    /// <inheritdoc />
    public long Navigations => Interlocked.Read(ref _navigations);

    // ---- Navigation ------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task NavigateAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var before = await ReadNavigationsAsync().ConfigureAwait(false);
        var result = await _browsers.NavigateAsync(_sessionId, PageId, url).ConfigureAwait(false);
        Check(result.Status, url);
        await WaitLoadedAsync(before, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task TraverseAsync(int delta, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var page = Info;
        if (delta < 0 && page?.CanGoBack != true) throw new BrowserToolException("no-history", "The page has no earlier entry in its history.");
        if (delta > 0 && page?.CanGoForward != true) throw new BrowserToolException("no-history", "The page has no later entry in its history.");
        var before = await ReadNavigationsAsync().ConfigureAwait(false);
        Check((await _browsers.CommandAsync(_sessionId, PageId, delta < 0 ? BrowserCommand.Back : BrowserCommand.Forward).ConfigureAwait(false)).Status, null);
        await WaitLoadedAsync(before, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReloadAsync(bool ignoreCache, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var before = await ReadNavigationsAsync().ConfigureAwait(false);
        Check((await _browsers.CommandAsync(_sessionId, PageId, BrowserCommand.Reload).ConfigureAwait(false)).Status, null);
        await WaitLoadedAsync(before, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForNavigationAsync(long navigationsBefore, TimeSpan startWindow, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        while (await ReadNavigationsAsync().ConfigureAwait(false) <= navigationsBefore)
        {
            if (DateTime.UtcNow - started > startWindow) return false;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        await WaitLoadedAsync(navigationsBefore, timeout, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // Waits for a document that started after `before` to finish loading.
    private async Task WaitLoadedAsync(long before, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var (navigations, loading) = await DriveAsync(driver => Task.FromResult((Count(driver), driver.View.IsLoading))).ConfigureAwait(false);
                Interlocked.Exchange(ref _navigations, navigations);
                if (navigations > before && !loading) return;
                await Task.Delay(50, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BrowserToolException("timeout", $"The page did not finish loading within {timeout.TotalSeconds:0} seconds.");
        }
    }

    private async Task<long> ReadNavigationsAsync()
    {
        var navigations = await DriveAsync(driver => Task.FromResult(Count(driver))).ConfigureAwait(false);
        Interlocked.Exchange(ref _navigations, navigations);
        return navigations;
    }

    // The navigations of the tab, through every view it had: a view created again counts from zero. On the view thread.
    private long Count(IBrowserViewDriver driver)
    {
        if (!ReferenceEquals(driver, _counted))
        {
            if (_counted is not null) _earlierNavigations = Interlocked.Read(ref _navigations);
            _counted = driver;
        }

        return _earlierNavigations + driver.Navigations;
    }

    // ---- Scripts -------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<JsonElement> CallAgentAsync(BrowserFrame frame, string operation, string optionsJson, CancellationToken cancellationToken)
    {
        if (frame != MainFrame) throw new BrowserToolException("frame", "The built-in browser reaches the main document of a page only, not its frames.");
        using (JsonDocument.Parse(optionsJson)) { }
        var arguments = $"{{\"operation\":{JsonSerializer.Serialize(operation)},\"options\":{optionsJson}}}";
        var answer = await CallWorldAsync("call", arguments, cancellationToken).ConfigureAwait(false);
        if (answer.Error is { } error) throw new BrowserToolException(error == "timeout" ? "timeout" : "script-error", error == "timeout" ? "The page did not answer in time." : error);
        var text = answer.Json is null ? null : JsonSerializer.Deserialize<string>(answer.Json);
        return BrowserAgent.ReadAnswer(text) ?? throw new BrowserToolException("no-agent", "The page did not take CodeAlta's agent.");
    }

    private Task<BrowserWorldAnswer> CallWorldAsync(string name, string arguments, CancellationToken cancellationToken)
        => DriveAsync(driver => (driver.AgentWorld ?? throw new BrowserToolException("not-supported", "The web view of this system has no isolated script worlds, which the tools of the built-in browser need. Use Chrome, Edge or Firefox."))
            .CallAsync(name, arguments, CallTimeout, cancellationToken));

    /// <inheritdoc />
    public Task<BrowserFrame?> ChildFrameAsync(BrowserFrame parent, string uid, CancellationToken cancellationToken)
        => Task.FromResult<BrowserFrame?>(null);

    /// <inheritdoc />
    public async Task<string?> EvaluateAsync(string source, bool isFunction, IReadOnlyList<(BrowserFrame Frame, string Uid)> arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(arguments);
        var token = Guid.NewGuid().ToString("N");
        // The elements are found by the agent in its world and marked, then taken in the page's world, which shares the document.
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].Frame != MainFrame) throw new BrowserToolException("frame", "The built-in browser reaches the main document of a page only, not its frames.");
            var marked = await CallWorldAsync("mark", JsonSerializer.Serialize(new Dictionary<string, string> { ["uid"] = arguments[index].Uid, ["token"] = token + index.ToString(CultureInfo.InvariantCulture) }), cancellationToken).ConfigureAwait(false);
            if (marked.Error is { } error) throw new BrowserToolException("stale", error);
        }

        var key = JsonSerializer.Serialize("codealta.evaluate." + token);
        // The source is part of the script that runs, never given to eval, which the security policy of a page may forbid.
        // A script is taken as one expression, whose promise is awaited; one of several statements runs as it is below.
        var call = isFunction ? $"({source})(...args)" : $"(\n{source}\n)";
        var start = $$"""
            (function () {
              const key = Symbol.for({{key}});
              // A marked element, in the document or in an open shadow root of it.
              const find = mark => {
                const roots = [document];
                while (roots.length) {
                  const root = roots.pop();
                  const found = root.querySelector('[data-codealta-argument~="' + mark + '"]');
                  if (found) return found;
                  for (const element of root.querySelectorAll('*')) if (element.shadowRoot) roots.push(element.shadowRoot);
                }
                return null;
              };
              const args = [];
              for (let index = 0; index < {{arguments.Count}}; index++) {
                const element = find('{{token}}' + index);
                if (element) {
                  const left = element.getAttribute('data-codealta-argument').split(' ').filter(value => value !== '{{token}}' + index);
                  if (left.length) element.setAttribute('data-codealta-argument', left.join(' ')); else element.removeAttribute('data-codealta-argument');
                }
                args.push(element);
              }
              Promise.resolve().then(() => {{call}}).then(value => {
                let json;
                try { json = value === undefined ? undefined : JSON.stringify(value); } catch (error) { json = JSON.stringify(String(value)); }
                window[key] = { done: true, json: json === undefined ? null : json, undefined: value === undefined };
              }, error => { const message = error && error.message !== undefined ? String(error.message) : String(error); window[key] = { done: true, error: error && error.stack ? message + '\n' + error.stack : message }; });
              return true;
            })()
            """;
        var read = $$"""(function () { const key = Symbol.for({{key}}); const result = window[key]; if (!result) return null; delete window[key]; return JSON.stringify(result); })()""";
        string? ran;
        try
        {
            ran = await DriveAsync(driver => Evaluate(driver, start, cancellationToken)).ConfigureAwait(false);
        }
        catch (BrowserToolException) when (!isFunction)
        {
            ran = null;
        }

        // A script that is no expression does not parse in the one above, which then runs nothing: it runs alone, and its
        // last value is the answer, a promise of it not awaited. A function that did not start (for example a syntax error
        // on WebView2, which returns "null" rather than throwing) fails at once instead of waiting out CallTimeout.
        if (!isFunction && ran != "true") return await DriveAsync(driver => Evaluate(driver, source, cancellationToken)).ConfigureAwait(false) ?? "null";
        if (isFunction && ran != "true") throw new BrowserToolException("script-error", "The function could not be evaluated.");
        var started = DateTime.UtcNow;
        while (true)
        {
            var text = await DriveAsync(driver => Evaluate(driver, read, cancellationToken)).ConfigureAwait(false);
            if (text is not null && JsonSerializer.Deserialize<string>(text) is { } json)
            {
                using var result = JsonDocument.Parse(json);
                var root = result.RootElement;
                if (root.TryGetProperty("error", out var error)) throw new BrowserToolException("script-error", error.GetString() ?? "The script failed.");
                return root.TryGetProperty("undefined", out var undefined) && undefined.ValueKind == JsonValueKind.True ? null
                    : root.TryGetProperty("json", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "null";
            }

            if (DateTime.UtcNow - started > CallTimeout) throw new BrowserToolException("timeout", "The script did not finish in time.");
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IAsyncDisposable> AddInitScriptAsync(string source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return await DriveAsync(async driver => (IAsyncDisposable)await driver.View.AddScriptAsync(source, new NeoScriptOptions(), cancellationToken).ConfigureAwait(true)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task SetFilesAsync(BrowserFrame frame, string uid, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        => throw new BrowserToolException("not-supported", "The built-in browser cannot set the files of a file input. Use Chrome, Edge or Firefox for an upload.");

    // ---- Input ---------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task MouseMoveAsync(BrowserPoint point, CancellationToken cancellationToken)
        => InputAsync("move", $"{{\"x\":{Number(point.X)},\"y\":{Number(point.Y)}}}", cancellationToken);

    /// <inheritdoc />
    public Task ClickAsync(BrowserPoint point, int clickCount, CancellationToken cancellationToken)
        => InputAsync("click", $"{{\"x\":{Number(point.X)},\"y\":{Number(point.Y)},\"count\":{Math.Max(clickCount, 1).ToString(CultureInfo.InvariantCulture)}}}", cancellationToken);

    /// <inheritdoc />
    public Task DragAsync(BrowserPoint from, BrowserPoint to, CancellationToken cancellationToken)
        => InputAsync("drag", $"{{\"fromX\":{Number(from.X)},\"fromY\":{Number(from.Y)},\"toX\":{Number(to.X)},\"toY\":{Number(to.Y)}}}", cancellationToken);

    /// <inheritdoc />
    public Task KeyAsync(BrowserKey key, bool down, int modifiers, CancellationToken cancellationToken)
    {
        // A modifier goes with the keys it holds, as their flags.
        if (key.IsModifier) return Task.CompletedTask;
        var described = JsonSerializer.Serialize(new Dictionary<string, string?> { ["key"] = key.Key, ["code"] = key.Code, ["text"] = key.Text });
        return InputAsync("key", $"{{\"key\":{described},\"down\":{(down ? "true" : "false")},\"modifiers\":{modifiers.ToString(CultureInfo.InvariantCulture)}}}", cancellationToken);
    }

    /// <inheritdoc />
    public Task InsertTextAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return InputAsync("text", $"{{\"text\":{JsonSerializer.Serialize(text)}}}", cancellationToken);
    }

    private async Task InputAsync(string name, string arguments, CancellationToken cancellationToken)
    {
        var answer = await CallWorldAsync(name, arguments, cancellationToken).ConfigureAwait(false);
        if (answer.Error is { } error) throw new BrowserToolException("input", $"The page did not take the input: {error}");
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    // ---- Pictures, dialogs, the rest ---------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<byte[]> ScreenshotAsync(ScreenshotRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = new NeoCaptureOptions
        {
            Format = request.Format == "jpeg" ? NeoCaptureFormat.Jpeg : NeoCaptureFormat.Png,
            Quality = request.Quality is { } quality ? Math.Clamp(quality, 1, 100) : null,
            FullPage = request.FullPage,
            Region = request.Clip is { } clip ? new NeoRect((int)Math.Floor(clip.X), (int)Math.Floor(clip.Y), (int)Math.Ceiling(clip.Width), (int)Math.Ceiling(clip.Height)) : null,
        };
        var (image, failure, hidden, unsupported) = await DriveAsync(async driver =>
        {
            try
            {
                return ((byte[]?)await driver.CaptureOffscreenAsync(options, cancellationToken).ConfigureAwait(true), (Exception?)null, false, false);
            }
            catch (NotSupportedException exception)
            {
                return (null, (Exception)exception, false, true);
            }
            catch (Exception exception) when (exception is NeoAstraException or InvalidOperationException or ArgumentException)
            {
                return (null, exception, !driver.IsVisible, false);
            }
        }).ConfigureAwait(false);
        if (image is not null) return image;
        if (unsupported)
        {
            throw new BrowserToolException("not-supported",
                request.FullPage
                    ? "The built-in browser on this system cannot capture the whole document: capture the viewport instead, or switch to a headless external browser with `alta browser activate --browser edge --headless` (or `--browser chrome --headless`)."
                    : $"The built-in browser does not support this capture: {failure!.Message}", failure);
        }

        throw hidden
            ? new BrowserToolException("screenshot",
                "The built-in browser could not capture this hidden tab (for example while the window is minimized): show its tab, or switch to a headless external browser with `alta browser activate --browser edge --headless` (or `--browser chrome --headless`).",
                failure)
            : new BrowserToolException("screenshot", $"The page could not be captured: {failure!.Message}", failure);
    }

    /// <inheritdoc />
    public async Task HandleDialogAsync(bool accept, string? promptText, CancellationToken cancellationToken)
    {
        var answered = await DriveAsync(driver => Task.FromResult(driver.AnswerDialog(accept, promptText))).ConfigureAwait(false);
        if (!answered) throw new BrowserToolException("no-dialog", "The page has no dialog open.");
    }

    /// <inheritdoc />
    public IDisposable AnswerDialogs(Func<PageDialog, (bool Accept, string? Text)?> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _ = SetDialogPolicyAsync(request => policy(Of(request)));
        return new Releaser(() => _ = SetDialogPolicyAsync(null));
    }

    private async Task SetDialogPolicyAsync(Func<NeoScriptDialogRequest, (bool Accept, string? Text)?>? policy)
    {
        try
        {
            await DriveAsync(driver =>
            {
                driver.DialogPolicy = policy;
                return Task.FromResult(true);
            }, quiet: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BrowserToolException or ObjectDisposedException)
        {
            // The tab or its browser ended before the policy could be changed.
        }
    }

    /// <inheritdoc />
    public Task<NetworkBodies> ReadBodiesAsync(NetworkEntry entry, CancellationToken cancellationToken)
        => Task.FromResult(new NetworkBodies(null, null));

    /// <inheritdoc />
    public Task<byte[]> PrintAsync(PrintRequest request, CancellationToken cancellationToken)
        => throw new BrowserToolException("not-supported", "The built-in browser prints no PDF. Use Chrome or Edge for it.");

    /// <inheritdoc />
    public async Task<(int Width, int Height)?> ResizeAsync(int width, int height, CancellationToken cancellationToken)
    {
        var resized = await DriveAsync(driver => driver.ResizeViewportAsync(width, height, cancellationToken)).ConfigureAwait(false);
        if (resized is { } actual) return actual;
        throw new BrowserToolException("not-supported",
            "The built-in browser could not resize this view: switch to a headless external browser with `alta browser activate --browser edge --headless` (or `--browser chrome --headless`).");
    }

    /// <inheritdoc />
    public Task EmulateAsync(EmulationSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.UserAgent is not null || settings.Viewport is not null || settings.Geolocation is not null || settings.NetworkConditions is not null || settings.CpuThrottlingRate != 1
            || settings.ForcedColors is not null || settings.PrefersContrast is not null || settings.PrefersReducedMotion is not null || settings.ColorScheme is not null
            || settings.ExtraHeaders is { Count: > 0 })
        {
            throw new BrowserToolException("not-supported", "The built-in browser has no emulation. Use Chrome or Edge for devices, networks and media features.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task BringToFrontAsync(CancellationToken cancellationToken)
        => Check((await _browsers.SelectAsync(_sessionId, PageId).ConfigureAwait(false)).Status, null);

    /// <inheritdoc />
    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        await _browsers.CloseAsync(_sessionId, PageId).ConfigureAwait(false);
        await DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Stops reading the log of the page.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _logClock.DisposeAsync().ConfigureAwait(false);
    }

    // ---- The log of the page -------------------------------------------------------------------------------------------

    // Records what the console says and which resources load, in the page's own world, where both happen.
    private const string LogScript = """
        (function () {
          if (window !== window.top) return;
          const key = Symbol.for('codealta.log');
          if (window[key]) return;
          const log = { console: [], network: [] };
          Object.defineProperty(window, key, { value: log, enumerable: false });
          const text = value => { try { return typeof value === 'string' ? value : value instanceof Error ? String(value.stack || value) : JSON.stringify(value); } catch (_) { return String(value); } };
          for (const type of ['log', 'info', 'warn', 'error', 'debug']) {
            const original = console[type];
            console[type] = function (...args) {
              if (log.console.length < 1000) log.console.push({ type: type === 'warn' ? 'warning' : type, args: args.map(text).map(value => String(value).slice(0, 4000)) });
              return original.apply(this, args);
            };
          }
          window.addEventListener('error', event => { if (log.console.length < 1000) log.console.push({ type: 'error', args: [String(event.message || event.error)], url: event.filename, line: event.lineno, column: event.colno }); });
          window.addEventListener('unhandledrejection', event => { if (log.console.length < 1000) log.console.push({ type: 'error', args: ['Unhandled rejection: ' + text(event.reason)] }); });
          try {
            new PerformanceObserver(list => {
              for (const entry of list.getEntries()) {
                if (log.network.length < 1000) log.network.push({ url: entry.name, type: entry.initiatorType || entry.entryType, status: entry.responseStatus || 0, failed: entry.responseStatus === 0 && entry.transferSize === 0 && entry.decodedBodySize === 0 });
              }
            }).observe({ entryTypes: ['navigation', 'resource'] });
          } catch (_) { }
        })();
        """;

    private const string LogRead = "(function () { const log = window[Symbol.for('codealta.log')]; if (!log) return null; const taken = { console: log.console.splice(0), network: log.network.splice(0) }; return JSON.stringify(taken); })()";

    /// <summary>How long a round of reading the log may wait for the page: a page that hangs, such as one with a dialog open, answers no script.</summary>
    internal static readonly TimeSpan LogReadTimeout = TimeSpan.FromSeconds(2);

    private async Task ReadLogAsync()
    {
        if (_disposed) return;
        // A tab that was closed, or whose session is gone, has nothing more to say.
        if (!Open)
        {
            await DisposeAsync().ConfigureAwait(false);
            return;
        }

        // A round that still waits for the page is not joined by another one.
        if (Interlocked.Exchange(ref _reading, 1) != 0) return;
        using var limit = new CancellationTokenSource(LogReadTimeout);
        try
        {
            // Only a tab that has its view now: reading its log neither brings a view back nor counts as a use.
            var (text, navigations) = await DriveLiveAsync(async driver =>
            {
                if (driver.Once(LogKey))
                {
                    try
                    {
                        // WebView2 takes a script of the page's world for every frame only: the script keeps to the top one.
                        await driver.View.AddScriptAsync(LogScript, new NeoScriptOptions { MainFrameOnly = false }).ConfigureAwait(true);
                        await Evaluate(driver, LogScript, limit.Token).ConfigureAwait(true);
                    }
                    catch
                    {
                        driver.Forget(LogKey);
                        throw;
                    }
                }

                // A page with a dialog open runs no script until the dialog is answered.
                var navigations = Count(driver);
                return (driver.Dialog is null ? await Evaluate(driver, LogRead, limit.Token).ConfigureAwait(true) : null, navigations);
            }).ConfigureAwait(false);
            if (text is null && navigations < 0) return;
            var before = Interlocked.Exchange(ref _logged, navigations);
            for (var started = before; started < navigations; started++) Log.StartNavigation();
            Interlocked.Exchange(ref _navigations, navigations);
            if (text is null || JsonSerializer.Deserialize<string>(text) is not { } json) return;
            using var document = JsonDocument.Parse(json);
            foreach (var message in document.RootElement.GetProperty("console").EnumerateArray())
            {
                var arguments = message.GetProperty("args").EnumerateArray().Select(static value => value.GetString() ?? string.Empty).ToList();
                Log.AddConsole(message.GetProperty("type").GetString() ?? "log", string.Join(' ', arguments), arguments,
                    message.TryGetProperty("url", out var url) ? url.GetString() : null,
                    message.TryGetProperty("line", out var line) && line.TryGetInt32(out var number) ? number : 0,
                    message.TryGetProperty("column", out var column) && column.TryGetInt32(out var at) ? at : 0, null);
            }

            foreach (var request in document.RootElement.GetProperty("network").EnumerateArray())
            {
                var entry = Log.AddRequest(Guid.NewGuid().ToString("N"), request.GetProperty("url").GetString() ?? string.Empty, "GET",
                    request.GetProperty("type").GetString() ?? "other", [], false, null);
                var status = request.GetProperty("status").GetInt32();
                var failed = request.GetProperty("failed").GetBoolean();
                Log.Update(entry.RequestId, value =>
                {
                    value.Status = status > 0 ? status : null;
                    value.Finished = true;
                    if (failed && status == 0) value.Failure = "failed";
                });
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A page that is going away, that did not answer in time, or a document without the log yet: the next round reads it.
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    // Runs work on the view the tab has now, if it has one; default when it has none.
    private async Task<(string? Text, long Navigations)> DriveLiveAsync(Func<IBrowserViewDriver, Task<(string?, long)>> body)
    {
        try
        {
            return await _browsers.OnViewThreadAsync(async () =>
                await _browsers.LiveDriverAsync(_sessionId, PageId).ConfigureAwait(true) is { } driver ? await body(driver).ConfigureAwait(true) : (null, -1)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return (null, -1);
        }
    }

    private async Task<T> DriveAsync<T>(Func<IBrowserViewDriver, Task<T>> body, bool quiet = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var driver = await _browsers.DriveAsync(_sessionId, PageId).ConfigureAwait(false)
            ?? throw new BrowserToolException(quiet ? "gone" : "closed", "The tab of the built-in browser is closed.");
        try
        {
            return await _browsers.OnViewThreadAsync(() => body(driver)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException exception)
        {
            throw new BrowserToolException("closed", "The built-in browser is closed.", exception);
        }
    }

    private static async Task<string?> Evaluate(IBrowserViewDriver driver, string script, CancellationToken cancellationToken)
    {
        try
        {
            return await driver.View.EvaluateScriptAsync(script, cancellationToken).ConfigureAwait(true);
        }
        catch (NeoAstraException exception)
        {
            throw new BrowserToolException("script-error", exception.Message, exception);
        }
    }

    private static PageDialog Of(NeoScriptDialogRequest request)
        => new(request.Kind switch { NeoScriptDialogKind.Confirm => "confirm", NeoScriptDialogKind.Prompt => "prompt", NeoScriptDialogKind.BeforeUnload => "beforeunload", _ => "alert" },
            request.Message, request.DefaultText);

    private static void Check(string status, string? url)
    {
        switch (status)
        {
            case "ok": return;
            case "invalid": throw new BrowserToolException("invalid-url", url is null ? "The request was refused." : $"The built-in browser opens http and https addresses only, not {url}.");
            case "not_found": throw new BrowserToolException("closed", "The tab of the built-in browser is closed.");
            default: throw new BrowserToolException("browser", $"The built-in browser could not do it ({status}).");
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) release();
        }
    }
}
