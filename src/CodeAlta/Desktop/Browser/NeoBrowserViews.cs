using System.Security.Cryptography;
using System.Text;
using CodeAlta.Desktop.Browser.Embedded;
using NeoAstra;
using View = NeoAstra.NeoAstra;

namespace CodeAlta.Desktop.Browser;

/// <summary>
/// The browser views of the application: web views of the engine CodeAlta itself runs on (WebView2, WKWebView or
/// WebKitGTK), on a browser environment of their own, placed over the page of the window that shows the browser of
/// their session. Everything goes through NeoAstra: this class knows no system.
/// </summary>
/// <remarks>
/// Each session has an environment of its own, with a data folder of its own: other cookies and storage than the other
/// sessions and the application, and no scheme of the application. It is private, keeping nothing when the application
/// ends, unless the user chose to keep the sign-ins of the sessions where the system can keep them apart. The views have no bridge to the host. A page of the web can
/// therefore neither load the application nor ask anything of it.
/// </remarks>
internal sealed class NeoBrowserViews : IBrowserViews, IAsyncDisposable
{
    /// <summary>The start of the label of a browser view: the automation of the windows leaves such views alone.</summary>
    internal const string LabelPrefix = "browser:";

    /// <summary>How often the views are asked what they show: a view reports the end of a navigation, not a new title.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>How long a page waits for a decision of the host.</summary>
    internal static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(10);

    // The size of a page whose session was never shown: what a session that drives it lays out and captures.
    private const int HiddenWidth = 1280, HiddenHeight = 800;
    // How far left of the window a parked view lies, beyond its own width, in CSS pixels.
    private const double ParkedGap = 64;

    // How long a view that is about to be hidden may take to give its picture: an overlay of the window waits for it.
    private static readonly TimeSpan HidePictureLimit = TimeSpan.FromMilliseconds(250);

    private readonly NeoApplication _application;
    private readonly NeoWindow _window;
    private readonly string _userDataRoot;
    private readonly Func<IReadOnlyList<int>> _reservedPorts;
    private readonly Func<bool> _keepSignIns;
    private readonly UiContext _context;
    private readonly List<NeoBrowserView> _live = [];
    private readonly Dictionary<string, Task<NeoEnvironment>> _environments = new(StringComparer.Ordinal);
    private Timer? _poll;
    private bool _disposed;

    /// <summary>Creates the views of the windows of an application.</summary>
    /// <param name="application">The application.</param>
    /// <param name="window">The main window, on which the views are created.</param>
    /// <param name="userDataRoot">The folder of the browser data of the views, one folder for each session, which no other browser environment uses.</param>
    /// <param name="reservedPorts">Gives the ports of CodeAlta on this computer now, to which no view navigates a document or a frame: they change while it runs.</param>
    /// <param name="keepSignIns">Whether the data of a session stays in its folder when the application ends, read when its environment is created; else the environment is private.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="userDataRoot"/> is blank.</exception>
    internal NeoBrowserViews(NeoApplication application, NeoWindow window, string userDataRoot, Func<IReadOnlyList<int>> reservedPorts, Func<bool> keepSignIns)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataRoot);
        ArgumentNullException.ThrowIfNull(reservedPorts);
        ArgumentNullException.ThrowIfNull(keepSignIns);
        (_application, _window, _userDataRoot, _reservedPorts, _keepSignIns) = (application, window, Path.GetFullPath(userDataRoot), reservedPorts, keepSignIns);
        _context = new UiContext(application.Dispatcher);
    }

    /// <summary>Whether a view belongs to the browser of a session, and not to the application.</summary>
    /// <param name="view">The view.</param>
    internal static bool IsBrowserView(View view) => view.ViewLabel?.StartsWith(LabelPrefix, StringComparison.Ordinal) == true;

    /// <inheritdoc />
    public bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    /// <inheritdoc />
    public bool IsReserved(Uri address) => BrowserAddress.IsReserved(address, _reservedPorts());

    /// <inheritdoc />
    public Task<T> RunAsync<T>(Func<Task<T>> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var dispatcher = _application.Dispatcher;
        if (dispatcher.CheckAccess()) return _context.Run(body);
        return Hop();

        async Task<T> Hop()
        {
            var started = await dispatcher.InvokeAsync(() => _context.Run(body)).ConfigureAwait(false);
            return await started.ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IBrowserView> CreateAsync(string sessionId, string pageId, Action<Uri> openPage, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        ArgumentNullException.ThrowIfNull(openPage);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_environments.TryGetValue(sessionId, out var creating)) _environments[sessionId] = creating = CreateEnvironmentAsync(sessionId);
        NeoEnvironment environment;
        try
        {
            environment = await creating;
        }
        catch
        {
            // An environment that could not be created is created again by the next view, not failed for good.
            if (_environments.TryGetValue(sessionId, out var cached) && ReferenceEquals(cached, creating)) _environments.Remove(sessionId);
            throw;
        }

        ObjectDisposedException.ThrowIf(_disposed || _window.IsClosed, this);
        var view = await environment.CreateWebViewAsync(NeoAstraHost.BoundedInWindow(_window), new NeoAstraOptions
        {
            ViewLabel = LabelPrefix + pageId,
            Bounds = new NeoRect(0, 0, HiddenWidth, HiddenHeight),
            BridgePolicy = NeoBridgePolicy.Disabled,
            DecisionTimeout = DecisionTimeout,
        }, cancellationToken);
        try
        {
            view.IsVisible = false;
            // The worlds are there before the first document: a binding reaches a script from the next document on.
            var withWorlds = environment.GetCapability(NeoCapability.ScriptWorldChannel).SupportLevel != NeoSupportLevel.None;
            var agent = withWorlds ? await BrowserScriptWorld.OpenAsync(view, CodeAlta.Browser.Agent.BrowserAgent.WorldName, EmbeddedWorldScripts.Agent, cancellationToken) : null;
            var toolbar = withWorlds ? await BrowserScriptWorld.OpenAsync(view, CodeAlta.Browser.Toolbar.ToolbarScript.WorldName, EmbeddedWorldScripts.Toolbar, cancellationToken) : null;
            var page = new NeoBrowserView(this, sessionId, view, agent, toolbar, openPage);
            _live.Add(page);
            _poll ??= new Timer(static state => ((NeoBrowserViews)state!).PostPoll(), this, PollInterval, PollInterval);
            return page;
        }
        catch
        {
            await view.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseSessionAsync(string sessionId)
    {
        foreach (var view in _live.Where(view => view.SessionId == sessionId).ToArray()) await view.DisposeAsync();
        if (_environments.Remove(sessionId, out var creating)) await EndAsync(creating);
        // What a session that is gone kept: its cookies and sign-ins.
        await DeleteDataAsync(FolderOf(sessionId));
    }

    // Deletes the website data of a folder of a session: on macOS WebKit keeps it apart from the folder, and NeoAstra
    // knows where. Data still held (a browser process on Windows) stays until the sweep at the next start.
    private async ValueTask DeleteDataAsync(string folder)
    {
        try
        {
            await _application.DeleteUserDataRootAsync(folder);
            return;
        }
        catch (NotSupportedException)
        {
            // A system whose roots have no store of their own (macOS before 14): the folder holds what there is.
        }
        catch (Exception exception) when (exception is InvalidOperationException or NeoAstraException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next start sweeps again.
        }
    }

    /// <inheritdoc />
    public async ValueTask SweepAsync(IEnumerable<string> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var kept = sessions.Concat(_environments.Keys).Select(FolderOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] gone;
        try
        {
            if (!Directory.Exists(_userDataRoot)) return;
            gone = [.. Directory.EnumerateDirectories(_userDataRoot).Where(folder => !kept.Contains(folder) && Directory.GetLastWriteTimeUtc(folder) <= DateTime.UtcNow - BrowserSweep.Grace)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var folder in gone) await DeleteDataAsync(folder);
    }

    /// <summary>Ends the environments of the views. The views themselves are ended by who created them.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        if (_poll is { } poll) await poll.DisposeAsync().ConfigureAwait(false);
        try
        {
            await RunAsync(async () =>
            {
                foreach (var view in _live.ToArray()) await view.DisposeAsync();
                foreach (var creating in _environments.Values.ToArray()) await EndAsync(creating);
                _environments.Clear();
                return true;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The thread of the windows is gone, and the environment with it.
        }

        _disposed = true;
    }

    // An environment of its own for the session: a profile of one environment would share its store on macOS and Linux.
    private async Task<NeoEnvironment> CreateEnvironmentAsync(string sessionId)
        => await _application.CreateEnvironmentAsync(new NeoEnvironmentOptions { UserDataRoot = FolderOf(sessionId), IsPrivate = !_keepSignIns() });

    // The data folder of a session, inside the folder of the views whatever its identifier holds.
    private string FolderOf(string sessionId) => Path.Combine(_userDataRoot, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..24]);

    private static async Task EndAsync(Task<NeoEnvironment> creating)
    {
        NeoEnvironment environment;
        try { environment = await creating; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return; }
        try { await environment.DisposeAsync(); }
        catch (Exception exception) when (exception is InvalidOperationException or NeoAstraException or ObjectDisposedException)
        {
            // The environment is going away with the application.
        }
    }

    // The page view of the main window, where a view is parked when the window that showed it closes.
    private View? MainPage() => PageOf(Windows.DesktopWindows.MainLabel);

    /// <inheritdoc />
    public void FocusWindow(string window) => PageOf(window)?.Focus();

    // The page view of a window of the application, by the label of that view.
    private View? PageOf(string label) => _application.TryGetView(label, out var view) && view is { Window.IsClosed: false } ? view : null;

    private void Remove(NeoBrowserView view) => _live.Remove(view);

    private void PostPoll()
    {
        if (_disposed) return;
        try { _application.Dispatcher.Post(() => _context.Run(Poll)); }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // The application is ending.
        }
    }

    private void Poll()
    {
        if (_disposed) return;
        foreach (var view in _live.ToArray()) view.Refresh();
    }

    /// <summary>One page: a web view laid above the page of the window that shows it.</summary>
    private sealed class NeoBrowserView : IBrowserView, IBrowserViewDriver
    {
        private readonly NeoBrowserViews _owner;
        private readonly View _view;
        private readonly HashSet<string> _done = new(StringComparer.Ordinal);
        private BrowserPlacement? _placement;
        private BrowserCapture? _lastPicture;
        private (double Width, double Height) _lastHostSize = (HiddenWidth, HiddenHeight);
        private (double Width, double Height)? _overrideHostSize;
        private int _offscreenCaptures;
        private long _placing;
        private NeoWindow? _followed;
        private TaskCompletionSource<NeoScriptDialogDecision>? _dialogAnswer;
        private int _dialogId;
        // The address of the document the last navigation that completed left the view with.
        private string? _documentAddress;
        private bool _disposed;

        internal NeoBrowserView(NeoBrowserViews owner, string sessionId, View view, BrowserScriptWorld? agentWorld, BrowserScriptWorld? toolbarWorld, Action<Uri> openPage)
        {
            (_owner, SessionId, _view, AgentWorld, ToolbarWorld) = (owner, sessionId, view, agentWorld, toolbarWorld);
            State = Read();
            // A document may go where the browser may be sent; a frame of it loads web and inline documents only. Neither
            // is loaded from a port of CodeAlta. The other requests of a page (pictures, fetch) do not come here: the
            // server of those ports refuses them (DesktopMcpGuard.FromPage).
            view.NavigationRequested = request =>
            {
                var allowed = (request.IsMainFrame ? BrowserAddress.IsAllowed(request.Uri) : BrowserAddress.IsAllowedFrame(request.Uri))
                    && !BrowserAddress.IsReserved(request.Uri, owner._reservedPorts());
                // Counted from its start, so that a wait after a click knows one began; a download that leaves the
                // document as it was counts too, and loads nothing.
                if (allowed && request.IsMainFrame) Navigations++;
                return ValueTask.FromResult(allowed ? NeoNavigationDecision.Allow : NeoNavigationDecision.Cancel);
            };
            // A new window is a new page of the same session.
            view.NewWindowRequested = request =>
            {
                if (request.TargetUri is { } target && BrowserAddress.IsAllowed(target) && !BrowserAddress.IsReserved(target, owner._reservedPorts())
                    && target.AbsoluteUri != BrowserAddress.Blank) openPage(target);
                return ValueTask.FromResult(NeoNewWindowDecision.Cancel);
            };
            view.PermissionRequested = static _ => ValueTask.FromResult(NeoPermissionDecision.DenyOnce);
            view.DownloadRequested = static _ => ValueTask.FromResult(NeoDownloadDecision.Cancel);
            view.FileChooserRequested = static _ => ValueTask.FromResult(NeoFileChooserDecision.Cancel);
            // The shortcuts of CodeAlta reach CodeAlta while the page holds the keyboard; every other key is the page's.
            try
            {
                view.KeyChordPressed += (_, chord) =>
                {
                    if (ChordTaken?.Invoke(chord.Chord) == true) chord.Handled = true;
                };
            }
            catch (NotSupportedException)
            {
                // A native library without key chords: the page gets every key.
            }

            view.NavigationCompleted += (_, completed) =>
            {
                // The calls of the scripts of the document that was left get no answer; a navigation that left it as it
                // was (a download, a refused one) keeps them, such as the click that started it.
                Refresh();
                var left = _documentAddress;
                _documentAddress = State.Address;
                if (completed.IsSuccess || State.Address != left)
                {
                    AgentWorld?.AbandonCalls();
                    ToolbarWorld?.AbandonCalls();
                }

                Loaded?.Invoke();
            };
            view.ScriptDialogRequested = OnDialogAsync;
        }

        public string SessionId { get; }

        public Func<string, bool>? ChordTaken { get; set; }

        public BrowserViewState State { get; private set; }

        public IBrowserViewDriver? Driver => _disposed ? null : this;

        public View View => _view;

        public BrowserScriptWorld? AgentWorld { get; }

        public BrowserScriptWorld? ToolbarWorld { get; }

        public long Navigations { get; private set; }

        public NeoScriptDialogRequest? Dialog { get; private set; }

        public Func<NeoScriptDialogRequest, (bool Accept, string? Text)?>? DialogPolicy { get; set; }

        public event Action? Loaded;

        public bool AnswerDialog(bool accept, string? text) => AnswerDialog(accept, text, expectedDialogId: null);

        public bool AnswerDialog(bool accept, string? text, int? expectedDialogId)
        {
            if (_dialogAnswer is not { } answer) return false;
            if (expectedDialogId is { } id && id != _dialogId) return false;
            var kind = Dialog?.Kind;
            _dialogAnswer = null;
            Dialog = null;
            answer.TrySetResult(!accept ? NeoScriptDialogDecision.Cancel
                : kind == NeoScriptDialogKind.Prompt ? NeoScriptDialogDecision.AcceptPrompt(text ?? string.Empty) : NeoScriptDialogDecision.Accept);
            Refresh();
            return true;
        }

        public bool Once(string key) => _done.Add(key);

        public void Forget(string key) => _done.Remove(key);

        // A dialog of the page: answered at once by who drives the page, or kept open until someone answers it or the deadline expires.
        private async ValueTask<NeoScriptDialogDecision> OnDialogAsync(NeoScriptDialogRequest request)
        {
            NeoScriptDialogDecision decision;
            if (DialogPolicy?.Invoke(request) is { } decided)
            {
                decision = !decided.Accept ? NeoScriptDialogDecision.Cancel
                    : request.Kind == NeoScriptDialogKind.Prompt ? NeoScriptDialogDecision.AcceptPrompt(decided.Text ?? request.DefaultText ?? string.Empty) : NeoScriptDialogDecision.Accept;
            }
            else
            {
                _dialogAnswer?.TrySetResult(NeoScriptDialogDecision.Cancel);
                var answer = new TaskCompletionSource<NeoScriptDialogDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                _dialogId = unchecked(_dialogId + 1);
                (_dialogAnswer, Dialog) = (answer, request);
                Refresh();
                using var limit = new CancellationTokenSource(DecisionTimeout);
                using var expired = limit.Token.Register(static state => ((TaskCompletionSource<NeoScriptDialogDecision>)state!).TrySetResult(NeoScriptDialogDecision.Cancel), answer);
                decision = await answer.Task.ConfigureAwait(true);
                if (ReferenceEquals(_dialogAnswer, answer))
                {
                    _dialogAnswer = null;
                    Dialog = null;
                    Refresh();
                }
            }

            // Staying on the page ends the navigation it asked about: the document was not replaced.
            if (request.Kind == NeoScriptDialogKind.BeforeUnload && decision.Action == NeoDecisionAction.Cancel && Navigations > 0) Navigations--;
            return decision;
        }

        public event Action? Changed;

        public void Navigate(Uri address)
        {
            ArgumentNullException.ThrowIfNull(address);
            if (_disposed) return;
            _ = Quietly(_view.NavigateAsync(address));
            Refresh();
        }

        public void GoBack() => Do(_view.GoBack);

        public void GoForward() => Do(_view.GoForward);

        public void Reload() => Do(_view.Reload);

        public void Stop() => Do(_view.Stop);

        public void Place(BrowserPlacement? placement)
        {
            if (_disposed) return;
            var page = placement is null ? null : _owner.PageOf(placement.Window);
            var placing = ++_placing;
            if (placement is null || page is null)
            {
                _placement = null;
                if (_view.IsVisible && _offscreenCaptures == 0) _ = HideAfterPictureAsync(placing);
                return;
            }

            _lastPicture = null;
            if (!placement.Parked) _overrideHostSize = null;
            var width = placement.Parked && _overrideHostSize is { } parkedOverride ? parkedOverride.Width : placement.Width;
            var height = placement.Parked && _overrideHostSize is { } parkedOverrideH ? parkedOverrideH.Height : placement.Height;
            _lastHostSize = (width, height);
            // A covered place keeps the view visible at its size, left of the window: a hidden view draws nothing on
            // Windows (WebView2 refuses to capture it), and the window shows pictures of it that stay current.
            var x = placement.Parked ? -(width + ParkedGap) : placement.X;
            Do(() =>
            {
                _view.PlaceOver(page, x, placement.Y, width, height);
                _view.IsVisible = true;
            });
            _placement = placement;
            Follow(page.Window);
        }

        // A window that closes takes its child views with it: the view goes back to the main window first, hidden.
        private void Follow(NeoWindow? window)
        {
            if (ReferenceEquals(window, _followed)) return;
            if (_followed is { } before) before.Closing -= OnHostClosing;
            _followed = window is null || ReferenceEquals(window, _owner._window) ? null : window;
            if (_followed is { } next) next.Closing += OnHostClosing;
        }

        private void OnHostClosing(object? sender, NeoWindowClosingEventArgs e)
        {
            Follow(null);
            _placement = null;
            ++_placing;
            if (_disposed || _owner.MainPage() is not { } main) return;
            Do(() =>
            {
                _view.IsVisible = false;
                _view.PlaceOver(main, 0, 0, HiddenWidth, HiddenHeight);
                _view.IsVisible = false;
            });
        }

        public void Focus()
        {
            if (_disposed || _placement is null or { Parked: true }) return;
            Do(_view.Focus);
        }

        public async ValueTask<BrowserCapture?> CaptureAsync(CancellationToken cancellationToken)
        {
            if (_disposed) return null;
            // WebView2 draws no frame of a hidden view: what it showed is the picture taken as it was hidden.
            if (!_view.IsVisible && _lastPicture is { } last) return last;
            return await TakePictureAsync(cancellationToken);
        }

        private async ValueTask<BrowserCapture?> TakePictureAsync(CancellationToken cancellationToken)
        {
            try
            {
                var image = await _view.CaptureAsync(new NeoCaptureOptions { Format = NeoCaptureFormat.Jpeg, Quality = 80 }, cancellationToken);
                return new BrowserCapture(image.Data, image.ContentType, image.Width, image.Height);
            }
            catch (Exception exception) when (exception is InvalidOperationException or NeoAstraException or ObjectDisposedException or ArgumentException)
            {
                return null;
            }
        }

        // The picture comes first, for every engine: the window shows it in the place of the view while the view is hidden.
        private async Task HideAfterPictureAsync(long placing)
        {
            BrowserCapture? picture = null;
            try
            {
                using var limit = new CancellationTokenSource(HidePictureLimit);
                picture = await TakePictureAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                // A view that does not draw in time is hidden without a picture.
            }

            if (_disposed || placing != _placing || _offscreenCaptures > 0) return;
            _lastPicture = picture;
            Do(() => _view.IsVisible = false);
        }

        public async Task<byte[]> CaptureOffscreenAsync(NeoCaptureOptions options, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_placement is not null && _view.IsVisible)
            {
                return (await _view.CaptureAsync(options, cancellationToken).ConfigureAwait(true)).Data.ToArray();
            }

            var anchor = _owner.MainPage() ?? throw new InvalidOperationException("No open application window is available to draw the hidden browser view.");
            var (w, h) = _overrideHostSize ?? _lastHostSize;
            ++_placing;
            var wasVisible = _view.IsVisible;
            _offscreenCaptures++;
            try
            {
                if (!wasVisible || _placement is null)
                {
                    _view.PlaceOver(anchor, -(w + ParkedGap), 0, w, h);
                    _view.IsVisible = true;
                    // Give the compositor a brief beat to present a frame after transitioning from hidden to offscreen.
                    await Task.Delay(60, cancellationToken).ConfigureAwait(true);
                }

                try
                {
                    return (await _view.CaptureAsync(options, cancellationToken).ConfigureAwait(true)).Data.ToArray();
                }
                catch (Exception exception) when (!wasVisible && (exception is InvalidOperationException or NeoAstraException))
                {
                    // WebView2 can reject the first capture while its offscreen surface finishes initializing; retry once.
                    await Task.Delay(120, cancellationToken).ConfigureAwait(true);
                    return (await _view.CaptureAsync(options, cancellationToken).ConfigureAwait(true)).Data.ToArray();
                }
            }
            finally
            {
                _offscreenCaptures--;
                // Reconcile visibility with current placement when the last offscreen capture finishes so a hide
                // deferred while a capture was active never leaves the native view visible over another tab.
                if (_offscreenCaptures == 0 && !_disposed && _placement is null)
                {
                    Do(() => _view.IsVisible = false);
                }
            }
        }

        public async Task<(int Width, int Height)?> ResizeViewportAsync(int width, int height, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var targetW = Math.Clamp(width, 160, 4096);
            var targetH = Math.Clamp(height, 120, 4096);

            var anchor = _placement is null ? _owner.MainPage() : _owner.PageOf(_placement.Window);
            if (anchor is null) return null;

            var anchorZoom = SafeZoom(anchor.ZoomFactor);
            var viewZoom = SafeZoom(_view.ZoomFactor);
            var ratio = viewZoom / anchorZoom;
            var desiredHostW = targetW * ratio;
            var desiredHostH = targetH * ratio;

            double hostW, hostH, x, y;
            bool show;
            if (_placement is null)
            {
                hostW = Math.Clamp(desiredHostW, 1, BrowserPlacement.Maximum);
                hostH = Math.Clamp(desiredHostH, 1, BrowserPlacement.Maximum);
                x = -(hostW + ParkedGap);
                y = 0;
                show = false;
            }
            else if (_placement.Parked)
            {
                hostW = Math.Clamp(desiredHostW, 1, BrowserPlacement.Maximum);
                hostH = Math.Clamp(desiredHostH, 1, BrowserPlacement.Maximum);
                x = -(hostW + ParkedGap);
                y = _placement.Y;
                show = true;
            }
            else
            {
                // A visibly shown browser tab cannot exceed its pane slot without covering the rest of the window.
                hostW = Math.Clamp(Math.Min(desiredHostW, _placement.Width), 1, BrowserPlacement.Maximum);
                hostH = Math.Clamp(Math.Min(desiredHostH, _placement.Height), 1, BrowserPlacement.Maximum);
                x = _placement.X;
                y = _placement.Y;
                show = true;
            }

            try
            {
                _view.PlaceOver(anchor, x, y, hostW, hostH);
                if (show) _view.IsVisible = true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or NeoAstraException or ObjectDisposedException or ArgumentOutOfRangeException)
            {
                return null;
            }

            _overrideHostSize = (hostW, hostH);
            _lastHostSize = (hostW, hostH);
            Refresh();

            var actualW = Math.Max(1, (int)Math.Round(hostW / ratio));
            var actualH = Math.Max(1, (int)Math.Round(hostH / ratio));
            if (Dialog is null)
            {
                try
                {
                    using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readLimit.CancelAfter(TimeSpan.FromMilliseconds(400));
                    var json = await _view.EvaluateScriptAsync("JSON.stringify([window.innerWidth, window.innerHeight])", readLimit.Token).ConfigureAwait(true);
                    if (json is not null
                        && System.Text.Json.JsonSerializer.Deserialize<string>(json) is { } inner
                        && System.Text.Json.JsonSerializer.Deserialize<double[]>(inner) is { Length: 2 } dims
                        && double.IsFinite(dims[0]) && dims[0] >= 1
                        && double.IsFinite(dims[1]) && dims[1] >= 1)
                    {
                        return ((int)Math.Round(dims[0]), (int)Math.Round(dims[1]));
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Fall back to the zoom-adjusted calculation when the page cannot run a script right now.
                }
            }

            return (actualW, actualH);

            static double SafeZoom(double zoom) => double.IsFinite(zoom) && zoom > 0 ? zoom : 1.0;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            Follow(null);
            _disposed = true;
            AnswerDialog(false, null);
            if (AgentWorld is { } agent) await agent.DisposeAsync();
            if (ToolbarWorld is { } toolbar) await toolbar.DisposeAsync();
            _owner.Remove(this);
            await _view.DisposeAsync();
        }

        internal void Refresh()
        {
            if (_disposed) return;
            var state = Read();
            if (state == State) return;
            State = state;
            Changed?.Invoke();
        }

        private BrowserViewState Read()
            => new(_view.Source?.AbsoluteUri ?? BrowserAddress.Blank, _view.Title ?? string.Empty, _view.IsLoading, _view.CanGoBack, _view.CanGoForward,
                Dialog is { } dialog ? new BrowserDialog(dialog.Kind switch
                {
                    NeoScriptDialogKind.Confirm => "confirm",
                    NeoScriptDialogKind.Prompt => "prompt",
                    NeoScriptDialogKind.BeforeUnload => "beforeunload",
                    _ => "alert",
                }, BrowserDialog.Shorten(dialog.Message), dialog.DefaultText is null ? null : BrowserDialog.Shorten(dialog.DefaultText), _dialogId,
                dialog.Origin?.AbsoluteUri is { } origin ? BrowserDialog.Shorten(origin) : null) : null);

        private void Do(Action action)
        {
            if (_disposed) return;
            try { action(); }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or NeoAstraException or ObjectDisposedException)
            {
                // The view has nothing to go to, or is going away.
            }

            Refresh();
        }

        private static async Task Quietly(ValueTask navigation)
        {
            try { await navigation; }
            catch (Exception exception) when (exception is InvalidOperationException or NeoAstraException or ObjectDisposedException or OperationCanceledException)
            {
                // An address that cannot be loaded shows the error page of the browser.
            }
        }
    }

    private sealed class UiContext(NeoDispatcher dispatcher) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            try { dispatcher.Post(() => Run(() => callback(state))); }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // The application is ending: what waited for the thread of the windows does not go on.
            }
        }

        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (dispatcher.CheckAccess()) Run(() => callback(state));
            else dispatcher.InvokeAsync(() => Run(() => callback(state))).AsTask().GetAwaiter().GetResult();
        }

        public override SynchronizationContext CreateCopy() => this;

        internal void Run(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { action(); }
            finally { SetSynchronizationContext(previous); }
        }

        internal T Run<T>(Func<T> body)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { return body(); }
            finally { SetSynchronizationContext(previous); }
        }
    }
}
