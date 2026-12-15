using CodeAlta.Browser.Annotations;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.BiDi;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Launch;
using CodeAlta.Browser.Tools;
using CodeAlta.Core.Processes;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Browser;

/// <summary>What a session browses with: the browser, the profile, and whether it has a window.</summary>
/// <param name="Browser">The browser.</param>
/// <param name="Profile">The profile.</param>
/// <param name="Headless">Whether the browser runs without a window; the user's own browser always has its windows.</param>
internal sealed record BrowserTarget(InstalledBrowser Browser, BrowserProfileSpec Profile, bool Headless)
{
    public bool Sandboxed { get; init; }

    /// <summary>The key of the browser process the sessions of this target share.</summary>
    public string Key => $"{Browser.Id}|{Browser.ExecutablePath}|{Profile}|{Sandboxed}|{(Profile.Kind == BrowserProfileKind.User ? false : Headless)}";
}

/// <summary>
/// The browsers CodeAlta drives: one process per browser, profile and window mode, which the sessions share with a
/// context or a window each. A browser CodeAlta started ends when its last session leaves it; the user's own Chrome or
/// Edge stays connected while CodeAlta runs, since Chrome asks the user at each new connection.
/// </summary>
internal sealed class BrowserPool : IAsyncDisposable
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Plugin.Browser");

    private readonly BrowserPluginHost _host;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public BrowserPool(BrowserPluginHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    private sealed class Entry(BrowserTarget target)
    {
        public BrowserTarget Target { get; } = target;

        public Task<IBrowserConnection>? Connecting { get; set; }

        // The user's Firefox CodeAlta started on their profile: let go of, never ended.
        public BrowserProcess? Released { get; set; }

        public int Leases { get; set; }

        public bool KeepOpen => Target.Profile.Kind == BrowserProfileKind.User && Target.Browser.Engine == BrowserEngine.Chromium;
    }

    /// <summary>Gets the browsers that run now, with the number of sessions in each.</summary>
    public IReadOnlyList<(BrowserTarget Target, int Sessions)> Running
    {
        get
        {
            lock (_gate) return [.. _entries.Values.Where(static entry => entry.Connecting is { IsCompletedSuccessfully: true }).Select(static entry => (entry.Target, entry.Leases))];
        }
    }

    /// <summary>Opens the tabs of a session in the browser of a target, starting or connecting to it first.</summary>
    /// <exception cref="BrowserToolException">The browser cannot be started or reached, with what to do.</exception>
    public async Task<IBrowserContext> OpenContextAsync(BrowserTarget target, BrowserContextOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        if (target.Sandboxed != options.Sandboxed)
            throw new BrowserToolException("not-allowed", "A browser context cannot change the sandbox of its process.");
        Entry entry;
        Task<IBrowserConnection> connecting;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(target.Key, out entry!)) _entries[target.Key] = entry = new Entry(target);
            if (entry.Connecting is { IsCompleted: true } done && (!done.IsCompletedSuccessfully || done.Result.IsClosed)) entry.Connecting = null;
            entry.Connecting ??= ConnectAsync(entry);
            connecting = entry.Connecting;
            entry.Leases++;
        }

        try
        {
            var connection = await connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
            var context = await connection.CreateContextAsync(options, cancellationToken).ConfigureAwait(false);
            return context is ISharedTabsContext shared
                ? new SharedTabsLeasedContext(context, shared, () => ReleaseAsync(entry))
                : new LeasedContext(context, () => ReleaseAsync(entry));
        }
        catch
        {
            await ReleaseAsync(entry).ConfigureAwait(false);
            throw;
        }
    }

    // A contained browser is never pooled: not across sessions, not across profile changes,
    // and not even across two contexts of the same session.
    internal async Task<IBrowserContext> OpenContainedAsync(BrowserTarget target, BrowserContextOptions options,
        CodeAlta.Core.Processes.BrowserContainer container, string uploads, CancellationToken cancellationToken)
    {
        if (!target.Sandboxed || !options.Sandboxed || !options.Isolated || options.Proxy is null ||
            target.Profile.Kind != BrowserProfileKind.Isolated || target.Browser.Engine is not (BrowserEngine.Chromium or BrowserEngine.Firefox))
            throw new BrowserToolException("not-allowed", "A contained browser requires an isolated Chrome, Edge or Firefox and the sandbox proxy.");

        var root = Path.GetDirectoryName(uploads)!;
        var launch = LaunchOptions(target) with { ProfileDirectory = Path.Combine(root, "profile"), Headless = true, Proxy = options.Proxy, Sealed = true };
        var firefox = target.Browser.Engine == BrowserEngine.Firefox;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(launch.StartTimeout);
        var token = timeout.Token;
        IBrowserConnection? connection = null;
        CodeAlta.Core.Processes.BrowserRelayProcess? process = null;

        async Task CloseAsync()
        {
            try
            {
                if (process is not null) await process.DisposeAsync().ConfigureAwait(false);
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
            }
            finally { await BrowserProcess.DeleteDirectoryAsync(root).ConfigureAwait(false); }
        }

        try
        {
            Directory.CreateDirectory(uploads);
            Directory.CreateDirectory(launch.ProfileDirectory);
            if (firefox)
            {
                Directory.CreateDirectory(Path.Combine(launch.ProfileDirectory, "downloads"));
                await File.WriteAllTextAsync(Path.Combine(launch.ProfileDirectory, "user.js"), FirefoxLauncher.UserJs(launch), token).ConfigureAwait(false);
            }
            else
            {
                ChromiumPasswordCheck.Seed(launch.ProfileDirectory);
                ChromiumLauncher.SeedPreferences(launch);
            }

            var arguments = firefox ? FirefoxLauncher.Arguments(launch, 0) : ChromiumLauncher.ContainedArguments(launch);
            process = await container.Start(new(launch.Executable, arguments, firefox, launch.ProfileDirectory, uploads, options.Proxy), token).ConfigureAwait(false);
            using var cancel = token.Register(process.Kill);
            var pipe = new BrowserPipe(process, firefox);
            connection = firefox
                ? await BiDiBrowserConnection.ConnectPipeAsync(target.Browser, pipe, token).ConfigureAwait(false)
                : await CdpBrowserConnection.ConnectPipeAsync(target.Browser, pipe, token).ConfigureAwait(false);
            var context = await connection.CreateContextAsync(options, token).ConfigureAwait(false);
            return new LeasedContext(context, CloseAsync, pipe.Abort);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var timedOut = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            BrowserRelayDiagnostics? diagnostics = null;
            if (!cancellationToken.IsCancellationRequested && process?.ReadDiagnostics is { } readDiagnostics)
            {
                try
                {
                    // Cancellation and broken pipes already abort the relay. A live connection may instead
                    // have refused CreateContext: snapshot before disposal, not the exit caused by our kill.
                    var wait = timedOut ? TimeSpan.FromMilliseconds(250) :
                        connection is { IsClosed: false } ? TimeSpan.Zero : TimeSpan.FromSeconds(1);
                    diagnostics = await readDiagnostics(wait, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception diagException) when (diagException is not OutOfMemoryException)
                {
                    // Diagnostics are best-effort.
                }
            }

            await CloseAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var message = FormatContainedLaunchFailure(target.Browser.Name, firefox, process is not null, timedOut, launch.StartTimeout,
                exception.Message, diagnostics, connected: connection is not null);
            if (LogManager.IsInitialized) Logger.Warn($"Browser: {message}");
            throw new BrowserToolException("launch-failed", message, exception);
        }
    }

    internal static string FormatContainedLaunchFailure(string browserName, bool firefox, bool containerStarted, bool timedOut,
        TimeSpan startTimeout, string errorMessage, BrowserRelayDiagnostics? diagnostics, bool connected = false)
    {
        // Neither the protocol error nor the relay's stderr is trusted. Keep credentials and URL
        // parameters out of both the tool result and the warning log.
        static string Clean(string text) => string.Join('\n', text.Split('\n').Select(AnnotationRedaction.Text)).Trim();
        var detail = string.IsNullOrWhiteSpace(diagnostics?.StandardError) ? null : Clean(diagnostics.StandardError);
        if (!timedOut && diagnostics?.ContainerExitCode is { } containerExit && containerExit is not 0 and not -1)
        {
            var status = BrowserRelayDiagnostics.FormatExitStatus("Container", containerExit);
            detail = detail is null ? status : $"{detail}\n{status}";
        }

        if (OperatingSystem.IsLinux() && detail is not null && ChromiumLauncher.MissingLibrary(detail) is { } library)
        {
            return $"Cannot start contained {browserName}. It needs the Linux shared library {library}. Ask your system administrator to install it.\n{detail}";
        }

        var failure = timedOut ? $"Timed out after {startTimeout.TotalSeconds:0} s." : Clean(errorMessage);
        var hint = string.Empty;
        if (OperatingSystem.IsWindows() && !firefox && containerStarted && !connected && !timedOut &&
            (detail is null || detail == BrowserRelayDiagnostics.FormatExitStatus("Browser", 0) ||
             detail.Contains("remote debugging requires a non-default data directory", StringComparison.OrdinalIgnoreCase)))
            hint = " Some Windows browsers refuse debugging when mxc hides the default profile. Try Chrome for Testing or Firefox.";
        else if (!containerStarted && !timedOut && detail is null)
            hint = " Check mxc and proxy support, or choose another installed browser.";
        return $"Cannot start contained {browserName}. {failure}{hint}" + (detail is null ? string.Empty : $"\n{detail}");
    }

    private async Task<IBrowserConnection> ConnectAsync(Entry entry)
    {
        // The start is the browser's, not the first caller's: a session that stops waiting leaves it to the next one.
        var target = entry.Target;
        var browser = target.Browser;
        try
        {
            switch (target.Profile.Kind, browser.Engine)
            {
                case (_, BrowserEngine.Embedded):
                    return _host.Embedded is { } embedded
                        ? await embedded(CancellationToken.None).ConfigureAwait(false)
                        : throw new BrowserToolException("not-supported", $"{browser.Name} is only in CodeAlta Desktop.");
                case (BrowserProfileKind.User, BrowserEngine.Chromium):
                    return await AttachChromiumAsync(browser).ConfigureAwait(false);
                case (BrowserProfileKind.User, BrowserEngine.Firefox):
                {
                    var (connection, process) = await StartUserFirefoxAsync(browser).ConfigureAwait(false);
                    lock (_gate) entry.Released = process;
                    return connection;
                }
                case (_, BrowserEngine.Chromium):
                {
                    var launch = await ChromiumLauncher.LaunchAsync(LaunchOptions(target), CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        return await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        await launch.Process.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
                case (_, BrowserEngine.Firefox):
                    return await BiDiBrowserConnection.LaunchAsync(browser, LaunchOptions(target), CancellationToken.None).ConfigureAwait(false);
                default:
                    throw new BrowserToolException("not-supported", $"{browser.Name} is driven through its own MCP server: run `alta mcp activate safari`.");
            }
        }
        catch (BrowserLaunchException exception)
        {
            throw new BrowserToolException("launch-failed", exception.Message, exception);
        }
    }

    private BrowserLaunchOptions LaunchOptions(BrowserTarget target)
    {
        var temporary = target.Profile.Kind == BrowserProfileKind.Isolated;
        var folder = temporary
            ? Path.Combine(TemporaryRoot, Guid.NewGuid().ToString("N")[..12])
            : PersistentFolder(target.Profile.Name ?? BrowserProfileSpec.DefaultName, target.Browser);
        return new BrowserLaunchOptions { Executable = target.Browser.ExecutablePath, ProfileDirectory = folder, Temporary = temporary, Headless = target.Headless, StartTimeout = _host.StartTimeout, ReservePort = _host.ReservePort };
    }

    /// <summary>Gets the folder of the temporary profiles, which the browsers delete when they end.</summary>
    public string TemporaryRoot => Path.Combine(_host.Root, "temp");

    /// <summary>Gets the folder of the persistent profiles: one folder per name, with a folder per browser in it.</summary>
    public string PersistentRoot => Path.Combine(_host.Root, "profiles");

    /// <summary>The folder of a persistent profile for a browser: each browser has its own format.</summary>
    public string PersistentFolder(string name, InstalledBrowser browser) => Path.Combine(PersistentRoot, name, browser.Id);

    // Chrome and Edge 144+ write DevToolsActivePort in their user data folder once the user allowed remote debugging in
    // chrome://inspect/#remote-debugging; Chrome then asks the user to allow each new connection.
    private async Task<IBrowserConnection> AttachChromiumAsync(InstalledBrowser browser)
    {
        var scheme = browser.Id.StartsWith("edge", StringComparison.Ordinal) ? "edge" : "chrome";
        var how = $"In {browser.Name}, open {scheme}://inspect/#remote-debugging and turn on remote debugging, then call the tool again.";
        if (browser.DataDirectory is not { } userData || ChromiumLauncher.ReadPortFile(Path.Combine(userData, "DevToolsActivePort")) is not { } endpoint)
        {
            throw new BrowserToolException("remote-debugging-off", $"{browser.Name} does not let CodeAlta connect to it. Start {browser.Name} if it is not running. {how}");
        }

        try
        {
            var connection = await CdpBrowserConnection.ConnectAsync(browser, endpoint, process: null, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            _host.ReservePort(endpoint.Port, connection.Connection.Closed);
            return connection;
        }
        catch (Exception exception) when (exception is CodeAlta.Browser.Cdp.CdpException or System.Net.WebSockets.WebSocketException or IOException or TimeoutException)
        {
            throw new BrowserToolException("remote-debugging-refused",
                $"{browser.Name} refused the connection, or the user did not allow it in the dialog {browser.Name} shows ({exception.Message}). {how}", exception);
        }
    }

    // Firefox opens its remote port only when it starts with it: CodeAlta starts it on the user's profile, after the user
    // closed it, and never writes the preferences of automation there.
    private async Task<(IBrowserConnection Connection, BrowserProcess Process)> StartUserFirefoxAsync(InstalledBrowser browser)
    {
        if (BrowserChoice.FirefoxUserProfile(browser) is not { } profile)
        {
            throw new BrowserToolException("no-profile", $"{browser.Name} lists no profile of the user in profiles.ini.");
        }

        if (FirefoxLauncher.ProfileInUse(profile.Directory, () => _host.Environment.IsRunning("firefox")))
        {
            throw new BrowserToolException("profile-in-use",
                $"{browser.Name} runs on the profile \"{profile.Name}\": Firefox lets CodeAlta drive it only when CodeAlta starts it. Ask the user to close {browser.Name}, then call the tool again: CodeAlta starts it on the same profile.");
        }

        var launch = await FirefoxLauncher.LaunchAsync(new BrowserLaunchOptions
        {
            Executable = browser.ExecutablePath, ProfileDirectory = profile.Directory, Temporary = false, StartTimeout = _host.StartTimeout, ReservePort = _host.ReservePort,
        }, writePreferences: false, CancellationToken.None).ConfigureAwait(false);
        try
        {
            return (await BiDiBrowserConnection.ConnectAsync(browser, launch.Endpoint, process: null, CancellationToken.None).ConfigureAwait(false), launch.Process);
        }
        catch
        {
            launch.Process.Release();
            throw;
        }
    }

    private async Task ReleaseAsync(Entry entry)
    {
        Task<IBrowserConnection>? close = null;
        BrowserProcess? released = null;
        lock (_gate)
        {
            entry.Leases--;
            if (entry.Leases > 0 || entry.KeepOpen) return;
            close = entry.Connecting;
            released = entry.Released;
            entry.Connecting = null;
            entry.Released = null;
            _entries.Remove(entry.Target.Key);
        }

        await CloseAsync(close, released).ConfigureAwait(false);
    }

    private static async Task CloseAsync(Task<IBrowserConnection>? connecting, BrowserProcess? released)
    {
        if (connecting is not null)
        {
            try
            {
                var connection = await connecting.ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // A browser that did not start, or is gone: nothing is left to close.
            }
        }

        released?.Release();
    }

    /// <summary>Deletes the temporary profiles a CodeAlta that ended too early left behind; a profile in use is left.</summary>
    public void DeleteLeftovers()
    {
        try
        {
            if (!Directory.Exists(TemporaryRoot)) return;
            foreach (var folder in Directory.EnumerateDirectories(TemporaryRoot))
            {
                // An hour old at least: another CodeAlta of this state root may be starting a browser there.
                if (Directory.GetLastWriteTimeUtc(folder) > DateTime.UtcNow.AddHours(-1)) continue;
                try { Directory.Delete(folder, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* a browser still runs there */ }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing to clean, or nothing that can be.
        }
    }

    /// <summary>Ends the browsers CodeAlta started, and lets go of the user's own.</summary>
    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _entries.Values];
            _entries.Clear();
        }

        await Task.WhenAll(entries.Select(entry => CloseAsync(entry.Connecting, entry.Released))).ConfigureAwait(false);
    }

    /// <summary>A context that gives its browser back to the pool once it is closed.</summary>
    private class LeasedContext(IBrowserContext inner, Func<Task> release, Action? abort = null) : IBrowserContext
    {
        private int _disposed;

        public InstalledBrowser Browser => inner.Browser;

        public BrowserCapabilities Capabilities => inner.Capabilities;

        public IReadOnlyList<IBrowserPage> Pages => inner.Pages;

        public bool IsClosed => inner.IsClosed;

        public event Action<IBrowserPage>? PageOpened
        {
            add => inner.PageOpened += value;
            remove => inner.PageOpened -= value;
        }

        public Task<IBrowserPage> NewPageAsync(bool background, CancellationToken cancellationToken) => inner.NewPageAsync(background, cancellationToken);

        public Task<IReadOnlyList<IBrowserPage>> FrontPagesAsync(CancellationToken cancellationToken) => inner.FrontPagesAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                // A contained peer could ignore every close command. Kill it before driver teardown.
                abort?.Invoke();
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await release().ConfigureAwait(false);
            }
        }
    }

    /// <summary>A leased context whose tabs stay beyond disposal and close only when explicitly asked (<see cref="ISharedTabsContext"/>).</summary>
    private sealed class SharedTabsLeasedContext(IBrowserContext inner, ISharedTabsContext shared, Func<Task> release) : LeasedContext(inner, release), ISharedTabsContext
    {
        public Task CloseTabsAsync(CancellationToken cancellationToken) => shared.CloseTabsAsync(cancellationToken);
    }
}
