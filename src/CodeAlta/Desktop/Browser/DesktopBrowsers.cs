using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace CodeAlta.Desktop.Browser;

/// <summary>A page of the browser of a session, as the windows see it.</summary>
/// <param name="Id">The identifier of the page.</param>
/// <param name="Address">The address of its document.</param>
/// <param name="Title">The title of its document; empty when it has none.</param>
/// <param name="Loading">Whether a document is being loaded.</param>
/// <param name="CanGoBack">Whether its history has an earlier document.</param>
/// <param name="CanGoForward">Whether its history has a later document.</param>
/// <param name="Live">Whether the page has its view: a page without one loads its address again when it is shown.</param>
/// <param name="Dialog">The JavaScript dialog the page has open, which waits for an answer, or null.</param>
internal sealed record BrowserPageInfo(string Id, string Address, string Title, bool Loading, bool CanGoBack, bool CanGoForward, bool Live, BrowserDialog? Dialog = null);

/// <summary>The browser of a session.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="Pages">Its pages, in the order of their strip.</param>
/// <param name="ActivePageId">The page in front, or null when there is none.</param>
/// <param name="Window">The label of the view of the window that shows the browser, or null when none shows it.</param>
internal sealed record BrowserSessionInfo(string SessionId, IReadOnlyList<BrowserPageInfo> Pages, string? ActivePageId, string? Window = null);

/// <summary>The outcome of a request to the browser of a session.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>unsupported</c> on a system without browser views; <c>invalid</c> for an identifier, an address or a
/// place that cannot be taken; <c>not_found</c> when the session has no such page; <c>limit</c> when it has too many
/// pages; <c>failed</c> when the view of a page could not be created; <c>closed</c> while the application exits.
/// </param>
/// <param name="Session">The browser of the session after the request, when it was looked at.</param>
/// <param name="PageId">The page a request opened.</param>
internal sealed record BrowserResult(string Status, BrowserSessionInfo? Session = null, string? PageId = null);

/// <summary>What a page is asked to do besides loading an address.</summary>
internal enum BrowserCommand
{
    /// <summary>Go to the earlier document of the history.</summary>
    Back,

    /// <summary>Go to the later document of the history.</summary>
    Forward,

    /// <summary>Load the document again.</summary>
    Reload,

    /// <summary>Stop loading.</summary>
    Stop,

    /// <summary>Take the keyboard.</summary>
    Focus,
}

/// <summary>
/// The browsers of the sessions: each session has pages of its own, its browser tabs, one of them in front, shown
/// where a window puts the browser of the session. A page is a native view that lies above the page of the window
/// that shows it, so only the page in front of a session that a window shows has a visible view; every other one is
/// hidden.
/// </summary>
/// <remarks>
/// <para>
/// The browser belongs to the session, not to a window: when the tab of the browser moves to another window, that
/// window says where it shows it, and the view moves there without loading its page again. A window that stops
/// showing the browser of a session hides it only when it is the one that shows it, so the order in which the two
/// windows of a move speak does not matter.
/// </para>
/// <para>
/// The state belongs to the thread of the windows: every request runs there, one piece at a time. What other
/// threads read is the description of each session as it was last published.
/// </para>
/// <para>
/// A page keeps its view while its session is not shown, so that it is found as it was left. Views cost memory:
/// beyond <see cref="LiveViews"/> the view that was shown longest ago is let go, and its page loads its address
/// again when it is next shown.
/// </para>
/// </remarks>
internal sealed class DesktopBrowsers : IAsyncDisposable
{
    /// <summary>The most pages a session has.</summary>
    internal const int MaximumPages = 16;

    /// <summary>The most views that are kept by default.</summary>
    internal const int DefaultLiveViews = 12;

    /// <summary>The longest title that is kept, in UTF-16 units.</summary>
    internal const int MaximumTitleLength = 512;

    /// <summary>The longest identifier a request may carry, in UTF-16 units.</summary>
    internal const int MaximumIdLength = 128;

    private readonly IBrowserViews _views;
    private readonly IBrowserStore? _store;
    private readonly Dictionary<string, Task<Session>> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BrowserSessionInfo> _published = new(StringComparer.Ordinal);
    // The shortcuts of each window that its browser takes from its page, by the label of the view of the window.
    private readonly ConcurrentDictionary<string, FrozenSet<string>> _shortcuts = new(StringComparer.Ordinal);
    private readonly Lock _savingGate = new();
    private Task _saving = Task.CompletedTask;
    private long _clock;
    private bool _closed;

    /// <summary>Creates the browsers over what creates their views.</summary>
    /// <param name="views">Creates the views, and runs work on their thread.</param>
    /// <param name="store">Keeps the pages of each session, or null to keep nothing.</param>
    /// <param name="liveViews">The most views that are kept; at least one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="views"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="liveViews"/> is not positive.</exception>
    internal DesktopBrowsers(IBrowserViews views, IBrowserStore? store = null, int liveViews = DefaultLiveViews)
    {
        ArgumentNullException.ThrowIfNull(views);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(liveViews);
        (_views, _store, LiveViews) = (views, store, liveViews);
    }

    /// <summary>Gets whether this system can show a browser inside a window of the application.</summary>
    internal bool IsSupported => _views.IsSupported;

    /// <summary>
    /// Gets or sets whether a session is sandboxed. Such a session never gets a view: the views of the window reach
    /// the network of the computer, not the one of a sandbox. Null when no session is sandboxed.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<bool>>? Sandboxed { get; set; }

    /// <summary>Occurs on the thread of the windows when a browser tab opens in a session: by the user, an agent or a page.</summary>
    internal event Action<string, string>? PageOpened;

    /// <summary>Runs work on the thread of the windows, where the views and their drivers are used.</summary>
    /// <typeparam name="T">What the work returns.</typeparam>
    /// <param name="body">The work.</param>
    /// <exception cref="ObjectDisposedException">The application is ending.</exception>
    internal Task<T> OnViewThreadAsync<T>(Func<Task<T>> body) => _views.RunAsync(body);

    /// <summary>
    /// What drives a browser tab for the tools of an agent, on the thread of the windows: a tab whose view was let go
    /// gets a new one, which loads its address again. The tab counts as used now.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The browser tab.</param>
    /// <returns>The driver, or null when there is no such tab or it has no view.</returns>
    internal async Task<IBrowserViewDriver?> DriveAsync(string sessionId, string pageId)
    {
        IBrowserViewDriver? driver = null;
        var result = await RunAsync(sessionId, async session =>
        {
            if (Find(session, pageId) is not { } page) return "not_found";
            if (await LiveAsync(page) is not { } view) return "failed";
            page.Shown = ++_clock;
            driver = view.Driver;
            return "ok";
        }).ConfigureAwait(false);
        return result.Status == "ok" ? driver : null;
    }

    /// <summary>
    /// What drives a browser tab that has its view now, on the thread of the windows, without creating one or counting
    /// the tab as used: for what only looks, such as the log of a page.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The browser tab.</param>
    /// <returns>The driver, or null when the tab has no view.</returns>
    internal async Task<IBrowserViewDriver?> LiveDriverAsync(string sessionId, string pageId)
    {
        try
        {
            return await _views.RunAsync(async () =>
            {
                if (_closed || !_sessions.TryGetValue(sessionId, out var loading)) return null;
                return Find(await loading, pageId)?.View?.Driver;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Hears what the toolbar of a browser tab says, in the documents of its view and of every view it gets later,
    /// until the result is disposed.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The browser tab.</param>
    /// <param name="listener">Called on the thread of the windows with each message of the toolbar.</param>
    /// <returns>The status (<c>ok</c>, <c>not_found</c>, <c>failed</c>, <c>no_worlds</c> where the engine has no script worlds), and what stops listening.</returns>
    internal async Task<(string Status, IAsyncDisposable? Listening)> ListenToolbarAsync(string sessionId, string pageId, Action<string> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        Page? listened = null;
        var result = await RunAsync(sessionId, async session =>
        {
            if (Find(session, pageId) is not { } page) return "not_found";
            if (await LiveAsync(page) is not { } view) return "failed";
            if (view.Driver?.ToolbarWorld is not { } world) return "no_worlds";
            page.ToolbarListeners.Add(listener);
            world.Listen(listener);
            listened = page;
            return "ok";
        }).ConfigureAwait(false);
        return (result.Status, listened is null ? null : new ToolbarListening(this, listened, listener));
    }

    /// <summary>Gets the most views that are kept.</summary>
    internal int LiveViews { get; }

    /// <summary>The browser of a session as it was last published, without reading what is kept for it.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>Its browser, or null when nothing asked for it in this run.</returns>
    internal BrowserSessionInfo? Peek(string sessionId) => sessionId is not null && _published.TryGetValue(sessionId, out var info) ? info : null;

    /// <summary>The browser of a session, with the pages kept for it from an earlier run.</summary>
    /// <param name="sessionId">The session.</param>
    internal Task<BrowserResult> GetAsync(string sessionId) => RunAsync(sessionId, static _ => Task.FromResult("ok"), refuseSandboxed: false);

    /// <summary>Opens a page in the browser of a session and puts it in front.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="address">What was typed as its address; null or empty for the empty page.</param>
    internal Task<BrowserResult> OpenAsync(string sessionId, string? address) => OpenAsync(sessionId, address, background: false);

    /// <summary>Opens a page in the browser of a session, in front or behind the page in front.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="address">What was typed as its address; null or empty for the empty page.</param>
    /// <param name="background">Whether the page in front stays in front: the new page loads behind it.</param>
    internal async Task<BrowserResult> OpenAsync(string sessionId, string? address, bool background)
    {
        var target = string.IsNullOrWhiteSpace(address) ? new Uri(BrowserAddress.Blank) : BrowserAddress.Parse(address);
        if (target is null || _views.IsReserved(target)) return new("invalid");
        string? opened = null;
        var result = await RunAsync(sessionId, async session =>
        {
            if (session.Pages.Count >= MaximumPages) return "limit";
            var page = new Page(Guid.NewGuid().ToString("N"), session) { Address = target.AbsoluteUri };
            session.Pages.Add(page);
            if (!background || session.Active is null) session.Active = page;
            opened = page.Id;
            // Publish before raising PageOpened so subscribers that check Peek() (such as EmbeddedPage's log clock)
            // immediately see the new tab while a slow first native view is still being created.
            Publish(session);
            PageOpened?.Invoke(session.Id, page.Id);
            // The page loads at once, also in a session that is not shown.
            var view = await LiveAsync(page);
            await ApplyAsync(session);
            return view is null && !page.Closed ? "failed" : "ok";
        }).ConfigureAwait(false);
        return result with { PageId = opened };
    }

    /// <summary>Closes a page. The page beside it comes in front when it was the one in front.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    internal Task<BrowserResult> CloseAsync(string sessionId, string pageId) => RunAsync(sessionId, async session =>
    {
        if (Find(session, pageId) is not { } page) return "not_found";
        var index = session.Pages.IndexOf(page);
        session.Pages.RemoveAt(index);
        if (ReferenceEquals(session.Active, page)) session.Active = session.Pages.Count == 0 ? null : session.Pages[Math.Min(index, session.Pages.Count - 1)];
        Drop(page);
        await ApplyAsync(session);
        return "ok";
    }, refuseSandboxed: false);

    /// <summary>Puts a page in front.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    internal Task<BrowserResult> SelectAsync(string sessionId, string pageId) => RunAsync(sessionId, async session =>
    {
        if (Find(session, pageId) is not { } page) return "not_found";
        session.Active = page;
        await ApplyAsync(session);
        return "ok";
    });

    /// <summary>Moves a page to another place of the strip.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="index">Its new place, from 0; a place past the end is the last one.</param>
    internal Task<BrowserResult> MoveAsync(string sessionId, string pageId, int index) => RunAsync(sessionId, session =>
    {
        if (Find(session, pageId) is not { } page) return Task.FromResult("not_found");
        if (index < 0) return Task.FromResult("invalid");
        session.Pages.Remove(page);
        session.Pages.Insert(Math.Min(index, session.Pages.Count), page);
        return Task.FromResult("ok");
    }, refuseSandboxed: false);

    /// <summary>Loads an address in a page.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="address">What was typed as the address.</param>
    internal Task<BrowserResult> NavigateAsync(string sessionId, string pageId, string? address)
    {
        if (BrowserAddress.Parse(address) is not { } target || _views.IsReserved(target)) return Task.FromResult(new BrowserResult("invalid"));
        return RunAsync(sessionId, async session =>
        {
            if (Find(session, pageId) is not { } page) return "not_found";
            var created = page.View is null;
            (page.Address, page.Title) = (target.AbsoluteUri, string.Empty);
            if (await LiveAsync(page) is not { } view) return page.Closed ? "not_found" : "failed";
            // A view that was just created loads the address of its page by itself.
            if (!created) view.Navigate(target);
            return "ok";
        });
    }

    /// <summary>Asks a page to do something besides loading an address.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="command">What to do.</param>
    internal Task<BrowserResult> CommandAsync(string sessionId, string pageId, BrowserCommand command) => RunAsync(sessionId, async session =>
    {
        if (Find(session, pageId) is not { } page) return "not_found";
        // A page without its view has nothing to go back to: loading it again is all that it can be asked.
        if (page.View is not { } view) return command == BrowserCommand.Reload ? await LiveAsync(page) is null ? "failed" : "ok" : "ok";
        switch (command)
        {
            case BrowserCommand.Back: view.GoBack(); break;
            case BrowserCommand.Forward: view.GoForward(); break;
            case BrowserCommand.Reload: view.Reload(); break;
            case BrowserCommand.Stop: view.Stop(); break;
            case BrowserCommand.Focus: view.Focus(); break;
            default: return "invalid";
        }

        return "ok";
    });

    /// <summary>
    /// Answers the JavaScript dialog a page has open. Whoever answers first is the one who answered: a dialog that a
    /// tool of the session answered meanwhile is gone, and the request is taken all the same unless another dialog took
    /// its place (in which case a caller naming <paramref name="dialogId"/> gets <c>not_found</c> without answering the
    /// newer dialog).
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="accept">Whether the dialog is accepted, or dismissed.</param>
    /// <param name="text">The text of a prompt that is accepted; null for an empty one.</param>
    /// <param name="dialogId">The dialog identifier the caller saw, or null to answer whichever dialog is open.</param>
    internal Task<BrowserResult> AnswerDialogAsync(string sessionId, string pageId, bool accept, string? text, int? dialogId = null)
    {
        if (text is { Length: > BrowserDialog.MaximumTextLength }) return Task.FromResult(new BrowserResult("invalid"));
        return RunAsync(sessionId, session =>
        {
            if (Find(session, pageId) is not { } page) return Task.FromResult("not_found");
            var answered = page.View?.AnswerDialog(accept, text, dialogId) == true;
            // What was answered is not shown any longer, whoever answered it.
            page.Dialog = page.View?.State.Dialog;
            return Task.FromResult(dialogId is not null && !answered && page.Dialog is not null ? "not_found" : "ok");
        }, refuseSandboxed: false);
    }

    /// <summary>
    /// Says where a window shows the browser of a session, or that it no longer shows it. The page in front is shown
    /// there, in that window, and every other page of the session is hidden. A window that no longer shows the
    /// browser hides it only when it is the window that shows it.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="window">The label of the view of the window that speaks.</param>
    /// <param name="placement">The place in that window, or null when it no longer shows the browser of the session.</param>
    internal Task<BrowserResult> PlaceAsync(string sessionId, string window, BrowserPlacement? placement)
    {
        if (string.IsNullOrWhiteSpace(window) || window.Length > MaximumIdLength) return Task.FromResult(new BrowserResult("invalid"));
        if (placement is not null && (!placement.IsValid || placement.Window != window)) return Task.FromResult(new BrowserResult("invalid"));
        return RunAsync(sessionId, async session =>
        {
            if (placement is null && session.Placement?.Window != window) return "ok";
            var before = session.Placement;
            session.Placement = placement;
            await ApplyAsync(session);
            // A view that is covered or hidden may still hold the keyboard: it goes back to the page of the window, where
            // the user sees what they type.
            if (before is { Parked: false } && placement is null or { Parked: true } && session.Active is not null)
                _views.FocusWindow(before.Window);
            return "ok";
        }, refuseSandboxed: placement is not null);
    }

    /// <summary>
    /// Gets or sets what tells a window a shortcut its browser took from its page: the label of the view of the window
    /// and the key chord. Called on the thread of the windows, just before the window has the keyboard back.
    /// </summary>
    internal Action<string, string>? ShortcutTaken { get; set; }

    /// <summary>
    /// Says which key chords, as NeoAstra writes them, are shortcuts of a window: while the page of its browser holds the
    /// keyboard, the browser takes them from it, gives the keyboard back to the window and tells
    /// <see cref="ShortcutTaken"/>. No chord forgets the window.
    /// </summary>
    /// <param name="window">The label of the view of the window.</param>
    /// <param name="chords">The chords of the shortcuts of the window.</param>
    internal void SetShortcuts(string window, IEnumerable<string> chords)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(window);
        ArgumentNullException.ThrowIfNull(chords);
        var set = chords.ToFrozenSet(StringComparer.Ordinal);
        if (set.Count == 0) _shortcuts.TryRemove(window, out _);
        else _shortcuts[window] = set;
    }

    // On the thread of the windows, while the view of the page in front holds the keyboard. A parked view takes none.
    private bool TakeChord(Session session, string chord)
    {
        if (session.Placement is not { Parked: false } placement || !_shortcuts.TryGetValue(placement.Window, out var chords)
            || !chords.Contains(chord)) return false;
        // Told before the window has the keyboard back, so that the window hears a prefix (Ctrl+G) before the key after it.
        ShortcutTaken?.Invoke(placement.Window, chord);
        _views.FocusWindow(placement.Window);
        return true;
    }

    /// <summary>Takes a picture of what a page shows, also while it is hidden.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The picture, or null when there is no such page, it has no view, or it could not be captured.</returns>
    internal async Task<BrowserCapture?> CaptureAsync(string sessionId, string pageId, CancellationToken cancellationToken)
    {
        if (!_views.IsSupported || !IsIdentifier(sessionId) || !IsIdentifier(pageId)) return null;
        try
        {
            return await _views.RunAsync(async () =>
            {
                if (_closed || !_sessions.TryGetValue(sessionId, out var loading)) return null;
                var session = await loading;
                return Find(session, pageId) is { View: { } view } ? await view.CaptureAsync(cancellationToken) : null;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>Ends the browser of a session that is gone: its pages are closed and nothing is kept of them.</summary>
    /// <param name="sessionId">The session.</param>
    internal async Task ForgetAsync(string sessionId)
    {
        if (!IsIdentifier(sessionId)) return;
        try
        {
            await _views.RunAsync(async () =>
            {
                if (_sessions.Remove(sessionId, out var loading))
                {
                    var session = await loading;
                    foreach (var page in session.Pages) Drop(page);
                    session.Pages.Clear();
                    session.Active = null;
                    _published.TryRemove(sessionId, out _);
                }

                await _views.ReleaseSessionAsync(sessionId);

                Save(() => _store?.Delete(sessionId));
                return true;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The application is ending: what is kept for the session is removed with it at a later cleanup.
        }
    }

    /// <summary>
    /// Removes the browser data of the sessions that are gone: deleted while the application did not run, removed by the
    /// retention of sessions, or held by a browser process when they were deleted. A session whose browser is open now
    /// keeps its data whatever the list says.
    /// </summary>
    /// <param name="sessions">The identifiers of the sessions that are there.</param>
    internal async Task SweepAsync(IReadOnlyCollection<string> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        try
        {
            await _views.RunAsync(async () =>
            {
                var kept = sessions.Concat(_sessions.Keys).ToHashSet(StringComparer.Ordinal);
                _store?.Sweep(kept.Contains);
                await _views.SweepAsync(kept);
                return true;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The application is ending: the next start sweeps.
        }
    }

    /// <summary>Ends every view, and waits for what is still being kept.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _views.RunAsync(async () =>
            {
                if (_closed) return true;
                _closed = true;
                foreach (var loading in _sessions.Values.ToArray())
                {
                    Session session;
                    try { session = await loading; }
                    catch (Exception exception) when (exception is not OutOfMemoryException) { continue; }
                    foreach (var page in session.Pages) Drop(page);
                }

                return true;
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The thread of the windows is gone, and the views with it.
        }

        _closed = true;
        Task saving;
        lock (_savingGate) saving = _saving;
        await saving.ConfigureAwait(false);
    }

    // ---- On the thread of the windows -------------------------------------------------------------------------------

    private sealed class Session(string id)
    {
        public string Id { get; } = id;
        public List<Page> Pages { get; } = [];
        public Page? Active { get; set; }
        public BrowserPlacement? Placement { get; set; }
        public BrowserSessionRecord? Saved { get; set; }
        public int SandboxGeneration { get; set; }
    }

    private sealed class Page(string id, Session session)
    {
        public string Id { get; } = id;
        public Session Session { get; } = session;
        public string Address { get; set; } = BrowserAddress.Blank;
        public string Title { get; set; } = string.Empty;
        public bool Loading { get; set; }
        public bool CanGoBack { get; set; }
        public bool CanGoForward { get; set; }
        public BrowserDialog? Dialog { get; set; }
        public IBrowserView? View { get; set; }
        public Action? Handler { get; set; }
        public Task? Creating { get; set; }
        public long Shown { get; set; }
        public bool Closed { get; set; }
        public List<Action<string>> ToolbarListeners { get; } = [];
    }

    // Stops hearing the toolbar of a page.
    private sealed class ToolbarListening(DesktopBrowsers owner, Page page, Action<string> listener) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                await owner._views.RunAsync(() =>
                {
                    page.ToolbarListeners.Remove(listener);
                    page.View?.Driver?.ToolbarWorld?.Unlisten(listener);
                    return Task.FromResult(true);
                }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The application ends, and the views with it.
            }
        }
    }

    // A request that may create or show a view is refused to a sandboxed session (refuseSandboxed), and any already-live
    // or placed views of a session that became sandboxed are revoked immediately.
    private async Task<BrowserResult> RunAsync(string sessionId, Func<Session, Task<string>> body, bool refuseSandboxed = true)
    {
        if (!_views.IsSupported) return new("unsupported");
        if (!IsIdentifier(sessionId)) return new("invalid");
        var isSandboxed = Sandboxed is { } sandboxed && await sandboxed(sessionId, CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await _views.RunAsync(async () =>
            {
                if (_closed) return new BrowserResult("closed");
                if (isSandboxed)
                {
                    await RevokeSandboxedAsync(sessionId);
                    if (refuseSandboxed) return new BrowserResult("sandboxed", Peek(sessionId));
                }

                var session = await SessionAsync(sessionId);
                var status = await body(session);
                return new BrowserResult(status, Publish(session));
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new("closed");
        }
    }

    private async Task RevokeSandboxedAsync(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var loading)) return;
        var session = await loading;
        session.SandboxGeneration++;
        var before = session.Placement;
        var changed = before is not null;
        session.Placement = null;
        foreach (var page in session.Pages)
        {
            if (page.View is not null)
            {
                changed = true;
                page.View.Place(null);
                Discard(page);
            }
        }

        if (before is { Parked: false } && session.Active is not null) _views.FocusWindow(before.Window);
        if (changed) Publish(session);
    }

    private Task<Session> SessionAsync(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var loading)) _sessions[sessionId] = loading = LoadAsync(sessionId);
        return loading;
    }

    private async Task<Session> LoadAsync(string sessionId)
    {
        var session = new Session(sessionId);
        if (_store is not { } store) return session;
        BrowserSessionRecord? record;
        try { record = await Task.Run(() => store.Load(sessionId)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { record = null; }
        if (record?.Pages is null) return session;
        foreach (var kept in record.Pages.Take(MaximumPages))
        {
            if (kept is null || !IsIdentifier(kept.Id) || session.Pages.Any(page => page.Id == kept.Id)) continue;
            if (!Uri.TryCreate(kept.Address, UriKind.Absolute, out var address) || !BrowserAddress.IsAllowed(address) || _views.IsReserved(address)) continue;
            session.Pages.Add(new Page(kept.Id, session) { Address = address.AbsoluteUri, Title = Shorten(kept.Title) });
        }

        session.Active = session.Pages.FirstOrDefault(page => page.Id == record.Active) ?? session.Pages.FirstOrDefault();
        session.Saved = Record(session);
        return session;
    }

    private static Page? Find(Session session, string? pageId) => pageId is null ? null : session.Pages.FirstOrDefault(page => page.Id == pageId);

    // The view of a page, created when the page has none.
    private async Task<IBrowserView?> LiveAsync(Page page)
    {
        if (page.View is null && !page.Closed)
        {
            var creating = page.Creating ??= CreateAsync(page);
            await creating;
            if (ReferenceEquals(page.Creating, creating)) page.Creating = null;
        }

        return page.View;
    }

    private async Task CreateAsync(Page page)
    {
        var sandboxGeneration = page.Session.SandboxGeneration;
        MakeRoom(page, pendingSelf: true);
        IBrowserView view;
        try
        {
            view = await _views.CreateAsync(page.Session.Id, page.Id, address => _ = OpenAsync(page.Session.Id, address.AbsoluteUri), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return; // The page stays without a view, and says so.
        }

        // The page was closed, sandboxed, or the application ended while its view was created.
        if (page.Closed || _closed || page.Session.SandboxGeneration != sandboxGeneration)
        {
            await view.DisposeAsync();
            return;
        }

        page.View = view;
        MakeRoom(page, pendingSelf: false);
        view.ChordTaken = chord => TakeChord(page.Session, chord);
        page.Handler = () => Changed(page);
        view.Changed += page.Handler;
        // Whoever hears the toolbar of the page hears the one of its new view.
        if (view.Driver?.ToolbarWorld is { } toolbar) foreach (var listener in page.ToolbarListeners) toolbar.Listen(listener);
        if (page.Address != BrowserAddress.Blank && Uri.TryCreate(page.Address, UriKind.Absolute, out var address)) view.Navigate(address);
    }

    // Lets the view go that was shown longest ago, when live + in-flight views would exceed LiveViews. A view that is shown stays.
    private void MakeRoom(Page arriving, bool pendingSelf)
    {
        var live = new List<Page>();
        var pending = pendingSelf ? 1 : 0;
        foreach (var loading in _sessions.Values)
        {
            if (!loading.IsCompletedSuccessfully) continue;
            foreach (var page in loading.Result.Pages)
            {
                if (page.View is not null) live.Add(page);
                else if (page.Creating is not null && !ReferenceEquals(page, arriving)) pending++;
            }
        }

        while (live.Count + pending > LiveViews)
        {
            var oldest = live.Where(page => !ReferenceEquals(page, arriving) && !(page.Session.Placement is not null && ReferenceEquals(page.Session.Active, page))).MinBy(static page => page.Shown);
            if (oldest is null) return;
            live.Remove(oldest);
            Discard(oldest);
            Publish(oldest.Session);
        }
    }

    // The page in front of a session is shown where a window puts it; every other page of the session is hidden.
    private async Task ApplyAsync(Session session)
    {
        foreach (var page in session.Pages)
        {
            if (!ReferenceEquals(page, session.Active)) page.View?.Place(null);
        }

        if (session.Active is not { } active) return;
        if (session.Placement is null)
        {
            active.View?.Place(null);
            return;
        }

        var view = await LiveAsync(active);
        if (view is null) return;
        // The session may have another page in front, or no place any more, once the view exists.
        var shown = ReferenceEquals(session.Active, active) ? session.Placement : null;
        if (shown is not null) active.Shown = ++_clock;
        view.Place(shown);
    }

    // The view of a page reported a change.
    private void Changed(Page page)
    {
        if (page.View is not { } view || page.Closed) return;
        var state = view.State;
        // The empty page of a view that has not loaded its address yet is not what the page is about.
        if (Uri.TryCreate(state.Address, UriKind.Absolute, out var address) && BrowserAddress.IsAllowed(address)
            && !(address.AbsoluteUri == BrowserAddress.Blank && state.Loading)) page.Address = address.AbsoluteUri;
        (page.Title, page.Loading, page.CanGoBack, page.CanGoForward, page.Dialog) = (Shorten(state.Title), state.Loading, state.CanGoBack, state.CanGoForward, state.Dialog);
        Publish(page.Session);
    }

    // Lets the view of a page go, and keeps what it showed.
    private static void Discard(Page page)
    {
        if (page.View is not { } view) return;
        if (page.Handler is { } handler) view.Changed -= handler;
        (page.View, page.Handler, page.Loading, page.CanGoBack, page.CanGoForward, page.Dialog) = (null, null, false, false, false, null);
        _ = DisposeQuietlyAsync(view);
    }

    // Ends a page for good.
    private static void Drop(Page page)
    {
        page.Closed = true;
        Discard(page);
    }

    private static async Task DisposeQuietlyAsync(IBrowserView view)
    {
        try { await view.DisposeAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A view that is going away with its window has nothing left to release.
        }
    }

    private BrowserSessionInfo Publish(Session session)
    {
        var info = new BrowserSessionInfo(session.Id,
            [.. session.Pages.Select(static page => new BrowserPageInfo(page.Id, page.Address, page.Title, page.Loading, page.CanGoBack, page.CanGoForward, page.View is not null, page.Dialog))],
            session.Active?.Id, session.Placement?.Window);
        // A session that was forgotten meanwhile is not brought back by a late change of one of its pages.
        if (!_sessions.ContainsKey(session.Id)) return info;
        if (_published.TryGetValue(session.Id, out var before) && Same(before, info)) return before;
        _published[session.Id] = info;
        var record = Record(session);
        if (_store is { } store && !Same(session.Saved, record))
        {
            session.Saved = record;
            Save(() => store.Save(session.Id, record));
        }

        return info;
    }

    // What is kept is written off the thread of the windows, one write after the other.
    private void Save(Action write)
    {
        lock (_savingGate)
        {
            _saving = _saving.ContinueWith(_ =>
            {
                try { write(); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The store keeps what it can: the browser works without it.
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private static BrowserSessionRecord Record(Session session)
        => new([.. session.Pages.Select(static page => new BrowserPageRecord(page.Id, page.Address, page.Title))], session.Active?.Id);

    private static bool Same(BrowserSessionRecord? left, BrowserSessionRecord right)
        => left is not null && left.Active == right.Active && left.Pages.SequenceEqual(right.Pages);

    private static bool Same(BrowserSessionInfo left, BrowserSessionInfo right)
        => left.ActivePageId == right.ActivePageId && left.Window == right.Window && left.Pages.SequenceEqual(right.Pages);

    private static string Shorten(string? title) => title is null ? string.Empty : title.Length <= MaximumTitleLength ? title : title[..MaximumTitleLength];

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= MaximumIdLength } && !value.Any(char.IsControl);
}
