using CodeAlta.Desktop.Browser;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopBrowsersTests
{
    private const string Session = "01a1aaa3-0f76-722b-820e-491d20e5d5d8";
    private const string Main = "main";
    private const string Second = "window:2";

    [TestMethod]
    [DataRow("localhost:5173", "http://localhost:5173/")]
    [DataRow("localhost", "http://localhost/")]
    [DataRow("127.0.0.1:8080/app", "http://127.0.0.1:8080/app")]
    [DataRow("192.168.1.20", "http://192.168.1.20/")]
    [DataRow("devbox:3000", "http://devbox:3000/")]
    [DataRow("example.com", "https://example.com/")]
    [DataRow("  example.com/docs?q=1  ", "https://example.com/docs?q=1")]
    [DataRow("http://example.com", "http://example.com/")]
    [DataRow("https://example.com/a#b", "https://example.com/a#b")]
    [DataRow("about:blank", "about:blank")]
    public void WhatIsTypedAsAnAddress_IsAPageOfTheWeb_WithoutTlsOnlyForThisComputerAndItsNetwork(string typed, string expected)
        => Assert.AreEqual(expected, BrowserAddress.Parse(typed)?.AbsoluteUri);

    [TestMethod]
    [DataRow((string?)null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("two words")]
    [DataRow("file:///etc/hosts")]
    [DataRow("app://codealta/index.html")]
    [DataRow("javascript://example.com/%0aalert(1)")]
    [DataRow("data://text/html,x")]
    [DataRow("about://settings")]
    [DataRow("http://")]
    [DataRow("line\nbreak.example")]
    public void WhatIsNoPageOfTheWeb_IsNotLoaded(string? typed)
        => Assert.IsNull(BrowserAddress.Parse(typed));

    [TestMethod]
    public async Task OnlyTheBrowserTabInFront_IsShown_WhereTheWindowPutsIt()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var first = (await browsers.OpenAsync(Session, "localhost:5173")).PageId!;
        var second = (await browsers.OpenAsync(Session, "example.com")).PageId!;

        var placed = await browsers.PlaceAsync(Session, Main, Place(Main));

        Assert.AreEqual("ok", placed.Status);
        Assert.AreEqual(second, placed.Session!.ActivePageId);
        Assert.AreEqual(Main, placed.Session.Window);
        Assert.AreEqual(Place(Main), views.Of(second).Placement);
        Assert.IsNull(views.Of(first).Placement);
        Assert.AreEqual("http://localhost:5173/", views.Of(first).Address);

        await browsers.SelectAsync(Session, first);
        Assert.AreEqual(Place(Main), views.Of(first).Placement);
        Assert.IsNull(views.Of(second).Placement);
    }

    [TestMethod]
    public async Task TheBrowserOfASession_MovesToTheWindowThatShowsItNow_WhateverOrderTheTwoWindowsSpeakIn()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        await browsers.PlaceAsync(Session, Main, Place(Main));

        // The tab goes to the second window: that window speaks first, then the main one says it no longer shows it.
        await browsers.PlaceAsync(Session, Second, Place(Second, 10));
        var after = await browsers.PlaceAsync(Session, Main, null);

        Assert.AreEqual(Place(Second, 10), views.Of(page).Placement);
        Assert.AreEqual(Second, after.Session!.Window);
        Assert.AreEqual(1, views.All.Count, "The same view moves: the page is not loaded again.");

        // And back, the other way round: the second window lets go first.
        await browsers.PlaceAsync(Session, Second, null);
        Assert.IsNull(views.Of(page).Placement);
        await browsers.PlaceAsync(Session, Main, Place(Main));
        Assert.AreEqual(Place(Main), views.Of(page).Placement);
        Assert.AreEqual(1, views.All.Count);
    }

    [TestMethod]
    public async Task TheViewsOfASession_HaveItsBrowserData_WhichEndsWithTheSession()
    {
        const string other = "01a1aaa3-0f76-722b-820e-491d20e5d5d9";
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var mine = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        var theirs = (await browsers.OpenAsync(other, "example.com")).PageId!;

        Assert.AreEqual(Session, views.Of(mine).SessionId, "a session does not share the cookies of another one");
        Assert.AreEqual(other, views.Of(theirs).SessionId);

        await browsers.ForgetAsync(Session);
        CollectionAssert.AreEqual(new[] { Session }, views.Released);
    }

    [TestMethod]
    public async Task ASandboxedSession_GetsNoView_ButItsTabsCanBeSeenAndClosed()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        browsers.Sandboxed = (sessionId, _) => ValueTask.FromResult(sessionId == Session);

        Assert.AreEqual("sandboxed", (await browsers.OpenAsync(Session, "example.org")).Status);
        Assert.AreEqual("sandboxed", (await browsers.NavigateAsync(Session, page, "example.org")).Status);
        Assert.AreEqual("sandboxed", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.IsNull(await browsers.DriveAsync(Session, page));
        Assert.AreEqual(1, views.All.Count, "no view is created for the sandboxed session");
        Assert.AreEqual("ok", (await browsers.GetAsync(Session)).Status);
        Assert.AreEqual("ok", (await browsers.CloseAsync(Session, page)).Status);
    }

    [TestMethod]
    public async Task APageOpenedInTheBackground_LeavesThePageInFront()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var front = (await browsers.OpenAsync(Session, "a.example")).PageId!;

        var opened = await browsers.OpenAsync(Session, "b.example", background: true);

        Assert.AreEqual(front, opened.Session!.ActivePageId);
        Assert.AreEqual(2, opened.Session.Pages.Count);
        Assert.AreEqual("https://b.example/", views.Of(opened.PageId!).Address, "it loads behind the page in front");
    }

    [TestMethod]
    public async Task ThePageOfALog_IsReadOnlyFromItsLiveView_AndNeverBroughtBack()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views, liveViews: 1);
        var first = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        var second = (await browsers.OpenAsync(Session, "b.example")).PageId!;
        Assert.IsTrue(views.Of(first).Disposed, "the first view was let go for the second one");

        Assert.IsNull(await browsers.LiveDriverAsync(Session, first));
        Assert.IsNull(await browsers.LiveDriverAsync(Session, "missing"));
        Assert.AreEqual(2, views.All.Count, "looking at a page creates no view");
        Assert.IsFalse(views.Of(second).Disposed);
    }

    [TestMethod]
    public async Task APlacement_NamesTheWindowThatSpeaks_AndHasAnArea()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);

        Assert.AreEqual("invalid", (await browsers.PlaceAsync(Session, Main, Place(Second))).Status);
        Assert.AreEqual("invalid", (await browsers.PlaceAsync(Session, Main, new BrowserPlacement(Main, 0, 0, 0, 10))).Status);
        Assert.AreEqual("invalid", (await browsers.PlaceAsync(Session, Main, new BrowserPlacement(Main, double.NaN, 0, 10, 10))).Status);
        Assert.AreEqual("invalid", (await browsers.PlaceAsync(Session, "", null)).Status);
        Assert.AreEqual("invalid", (await browsers.OpenAsync("", "example.com")).Status);
        Assert.AreEqual("invalid", (await browsers.OpenAsync(Session, "file:///etc/hosts")).Status);
    }

    [TestMethod]
    public async Task ACoveredPlace_ReachesTheViewInFront_Parked()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "a.example")).PageId!;

        // Something of the window covers the place: the view keeps drawing out of sight, for the pictures shown there.
        var parked = Place(Main) with { Parked = true };
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, parked)).Status);
        Assert.AreEqual(parked, views.Of(page).Placement);
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.AreEqual(Place(Main), views.Of(page).Placement);
    }

    [TestMethod]
    public async Task AShortcutOfTheWindow_IsTakenFromThePage_AndGivesTheKeyboardBack()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        var taken = new List<string>();
        browsers.ShortcutTaken = (window, chord) => taken.Add($"{window} {chord}");
        browsers.SetShortcuts(Main, ["Ctrl+P", "Ctrl+G"]);
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        var view = views.Of(page);

        Assert.IsTrue(view.ChordTaken!("Ctrl+P"), "a shortcut of the window");
        Assert.IsFalse(view.ChordTaken!("Meta+C"), "the page copies");
        CollectionAssert.AreEqual(new[] { $"{Main} Ctrl+P" }, taken);
        CollectionAssert.AreEqual(new[] { Main }, views.Focused, "the keyboard goes back to the page of the window");

        // Covered by something of the window, the view is parked and holds no keyboard: it takes nothing.
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main) with { Parked = true })).Status);
        Assert.IsFalse(view.ChordTaken!("Ctrl+G"));
        // Shown in another window, it takes the shortcuts of that window, none here.
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Second, Place(Second))).Status);
        Assert.IsFalse(view.ChordTaken!("Ctrl+P"));
        browsers.SetShortcuts(Main, []);
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.IsFalse(view.ChordTaken!("Ctrl+P"), "no shortcuts, none taken");
    }

    [TestMethod]
    public async Task AViewCoveredOrHidden_GivesTheKeyboardBackToTheWindow()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        await browsers.OpenAsync(Session, "a.example");
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.AreEqual(0, views.Focused.Count, "a view shown keeps where the keyboard is");

        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main) with { Parked = true })).Status);
        CollectionAssert.AreEqual(new[] { Main }, views.Focused, "covered, it gives the keyboard back");
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main) with { Parked = true })).Status);
        Assert.AreEqual(1, views.Focused.Count, "still covered: nothing to give back");

        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, null)).Status);
        CollectionAssert.AreEqual(new[] { Main, Main }, views.Focused, "hidden, it gives the keyboard back");
    }

    [TestMethod]
    public async Task ThePageAnAgentDrives_SeesTheDialogOfItsTab_AndIsClosedOnceItsSessionIsGone()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var pageId = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        await using var page = new CodeAlta.Desktop.Browser.Embedded.EmbeddedPage(browsers, Session, pageId);
        Assert.IsFalse(page.IsClosed);
        Assert.IsNull(page.Dialog);

        // A page that waits in a dialog runs no script: the agent learns of it from the state of the tab.
        views.Of(pageId).Ask(new BrowserDialog("confirm", "Leave?", null));
        Assert.AreEqual(new CodeAlta.Browser.Drivers.PageDialog("confirm", "Leave?", null), page.Dialog);
        views.Of(pageId).AnswerDialog(true, null);
        Assert.IsNull(page.Dialog);

        await browsers.ForgetAsync(Session);
        Assert.IsTrue(page.IsClosed, "a session deleted with its browser has no tab");
    }

    [TestMethod]
    public async Task TheSweep_RemovesWhatSessionsThatAreGoneKept_ButNotOfABrowserOpenNow()
    {
        var views = new FakeViews();
        var store = new MemoryStore();
        store.Save("gone", new BrowserSessionRecord([new BrowserPageRecord("p1", "https://a.example/", "A")], "p1"));
        store.Save("kept", new BrowserSessionRecord([new BrowserPageRecord("p2", "https://b.example/", "B")], "p2"));
        await using var browsers = new DesktopBrowsers(views, store);
        await browsers.OpenAsync(Session, "c.example");

        await browsers.SweepAsync(["kept"]);

        CollectionAssert.AreEqual(new[] { "gone" }, store.Deleted.ToArray());
        CollectionAssert.AreEquivalent(new[] { "kept", Session }, views.Swept, "the data of a browser open now is kept");
    }

    [TestMethod]
    public void TheFileStoreSweep_RemovesTheFoldersOfSessionsThatAreGone_OnceADayOld()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-browser-sweep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new BrowserFileStore(root);
            var record = new BrowserSessionRecord([new BrowserPageRecord("p1", "https://a.example/", "A")], "p1");
            foreach (var sessionId in new[] { "gone", "kept", "new" }) store.Save(sessionId, record);
            var old = DateTime.UtcNow - TimeSpan.FromDays(2);
            Directory.SetLastWriteTimeUtc(store.Folder("gone")!, old);
            Directory.SetLastWriteTimeUtc(store.Folder("kept")!, old);

            store.Sweep(sessionId => sessionId == "kept");

            Assert.IsFalse(Directory.Exists(store.Folder("gone")), "a session that is gone");
            Assert.IsTrue(Directory.Exists(store.Folder("kept")), "a session that is there");
            Assert.IsTrue(Directory.Exists(store.Folder("new")), "a folder of today may be of a session being created");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ClosingTheBrowserTabInFront_PutsTheOneBesideItInFront()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var first = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        var second = (await browsers.OpenAsync(Session, "b.example")).PageId!;
        var third = (await browsers.OpenAsync(Session, "c.example")).PageId!;
        await browsers.SelectAsync(Session, second);

        var closed = await browsers.CloseAsync(Session, second);

        Assert.AreEqual(third, closed.Session!.ActivePageId);
        CollectionAssert.AreEqual(new[] { first, third }, closed.Session.Pages.Select(static page => page.Id).ToArray());
        Assert.IsTrue(views.Of(second).Disposed);
    }

    [TestMethod]
    public async Task TheBrowserTabsOfASession_AreKept_AndComeBackInTheNextRun()
    {
        var store = new MemoryStore();
        string active;
        await using (var browsers = new DesktopBrowsers(new FakeViews(), store))
        {
            await browsers.OpenAsync(Session, "localhost:5173");
            active = (await browsers.OpenAsync(Session, "example.com")).PageId!;
            await browsers.DisposeAsync();
        }

        var views = new FakeViews();
        await using var again = new DesktopBrowsers(views, store);
        var state = await again.GetAsync(Session);

        Assert.AreEqual(active, state.Session!.ActivePageId);
        CollectionAssert.AreEqual(new[] { "http://localhost:5173/", "https://example.com/" }, state.Session.Pages.Select(static page => page.Address).ToArray());
        Assert.AreEqual(0, views.All.Count, "A kept browser tab loads when it is shown, not before.");
        await again.PlaceAsync(Session, Main, Place(Main));
        Assert.AreEqual("https://example.com/", views.Of(active).Address);
    }

    [TestMethod]
    public async Task BeyondTheLiveViews_TheViewShownLongestAgoIsLetGo_NeverTheOneShown()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views, liveViews: 2);
        const string other = "other-session";
        var a = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        await browsers.PlaceAsync(Session, Main, Place(Main));
        var b = (await browsers.OpenAsync(other, "b.example")).PageId!;
        var c = (await browsers.OpenAsync(other, "c.example")).PageId!;

        Assert.IsFalse(views.Of(a).Disposed, "The browser tab shown stays.");
        Assert.IsTrue(views.Of(b).Disposed);
        Assert.IsFalse(views.Of(c).Disposed);
        Assert.IsFalse((await browsers.GetAsync(other)).Session!.Pages.First(page => page.Id == b).Live);
    }

    [TestMethod]
    public async Task ADeletedSession_TakesItsBrowserWithIt()
    {
        var store = new MemoryStore();
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views, store);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;

        await browsers.ForgetAsync(Session);

        Assert.IsTrue(views.Of(page).Disposed);
        Assert.IsNull(browsers.Peek(Session));
        // What is kept goes away in the background: the end of the browsers waits for it.
        await browsers.DisposeAsync();
        Assert.IsTrue(store.Deleted.Contains(Session));
    }

    [TestMethod]
    public async Task WithoutBrowserViews_EveryRequestSaysUnsupported()
    {
        await using var browsers = new DesktopBrowsers(new FakeViews { IsSupported = false });

        Assert.AreEqual("unsupported", (await browsers.OpenAsync(Session, "example.com")).Status);
        Assert.AreEqual("unsupported", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
    }

    [TestMethod]
    public async Task ADocumentThatAsksForANewWindow_OpensABrowserTabOfTheSameSession()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;

        views.Of(page).OpenPage(new Uri("https://example.org/popup"));
        var state = await browsers.GetAsync(Session);

        Assert.AreEqual(2, state.Session!.Pages.Count);
        Assert.AreEqual("https://example.org/popup", state.Session.Pages[^1].Address);
    }

    [TestMethod]
    public async Task AJavaScriptDialogOfAPage_IsShownWithIt_UntilItIsAnswered()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        var view = views.Of(page);

        view.Ask(new BrowserDialog("prompt", "Your name?", "Ada"));
        var asking = browsers.Peek(Session)!.Pages.Single();
        Assert.AreEqual(new BrowserDialog("prompt", "Your name?", "Ada"), asking.Dialog);
        Assert.AreEqual("https://example.com/", asking.Address);

        var answered = await browsers.AnswerDialogAsync(Session, page, true, "Grace");

        Assert.AreEqual("ok", answered.Status);
        Assert.AreEqual((true, "Grace"), view.Answers.Single());
        Assert.IsNull(answered.Session!.Pages.Single().Dialog);
        // A dialog that was answered meanwhile, by a tool of the session, is no error.
        Assert.AreEqual("ok", (await browsers.AnswerDialogAsync(Session, page, false, null)).Status);
        Assert.AreEqual("not_found", (await browsers.AnswerDialogAsync(Session, "no-such-page", true, null)).Status);
        Assert.AreEqual("invalid", (await browsers.AnswerDialogAsync(Session, page, true, new string('x', BrowserDialog.MaximumTextLength + 1))).Status);
    }

    [TestMethod]
    public async Task ABrowserTabWhoseViewIsLetGo_HasNoDialogLeft()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views, liveViews: 1);
        var first = (await browsers.OpenAsync(Session, "a.example")).PageId!;
        views.Of(first).Ask(new BrowserDialog("alert", "Hello", null));

        await browsers.OpenAsync(Session, "b.example");

        Assert.IsTrue(views.Of(first).Disposed);
        Assert.IsNull(browsers.Peek(Session)!.Pages.Single(page => page.Id == first).Dialog);
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:2582/mcp", true)]
    [DataRow("http://localhost:2583/", true)]
    [DataRow("http://[::1]:2582/", true)]
    [DataRow("http://0.0.0.0:2582/", true)]
    [DataRow("http://app.localhost:2582/", true)]
    [DataRow("http://localhost:5173/", false)]
    [DataRow("http://192.168.1.20:2582/", false)]
    [DataRow("https://example.com:2582/", false)]
    public void ThePortsOfCodeAltaOnThisComputer_AreReachedByNoPage(string address, bool reserved)
        => Assert.AreEqual(reserved, BrowserAddress.IsReserved(new Uri(address), [2582, 2583]));

    private static BrowserPlacement Place(string window, double x = 0) => new(window, x, 40, 600, 700);

    private sealed class FakeViews : IBrowserViews
    {
        private readonly Lock _gate = new();
        private readonly List<FakeView> _all = [];

        public bool IsSupported { get; init; } = true;

        public IReadOnlyList<FakeView> All
        {
            get { lock (_gate) return [.. _all]; }
        }

        public FakeView Of(string pageId) => All.Last(view => view.PageId == pageId);

        public Task<T> RunAsync<T>(Func<Task<T>> body) => body();

        public List<string> Released { get; } = [];

        public List<string> Focused { get; } = [];

        public void FocusWindow(string window) => Focused.Add(window);

        public ValueTask<IBrowserView> CreateAsync(string sessionId, string pageId, Action<Uri> openPage, CancellationToken cancellationToken)
        {
            var view = new FakeView(pageId, openPage) { SessionId = sessionId };
            lock (_gate) _all.Add(view);
            return ValueTask.FromResult<IBrowserView>(view);
        }

        public ValueTask ReleaseSessionAsync(string sessionId)
        {
            lock (_gate) Released.Add(sessionId);
            return ValueTask.CompletedTask;
        }

        public List<string> Swept { get; } = [];

        public ValueTask SweepAsync(IEnumerable<string> sessions)
        {
            Swept.AddRange(sessions);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeView(string pageId, Action<Uri> openPage) : IBrowserView
    {
        public string PageId { get; } = pageId;

        public string SessionId { get; init; } = string.Empty;

        public Action<Uri> OpenPage { get; } = openPage;

        public List<Uri> Navigations { get; } = [];

        public BrowserPlacement? Placement { get; private set; }

        public bool Disposed { get; private set; }

        public string Address => Navigations.Count == 0 ? BrowserAddress.Blank : Navigations[^1].AbsoluteUri;

        public BrowserViewState State => new(Address, string.Empty, false, false, false, Dialog);

        public BrowserDialog? Dialog { get; private set; }

        public List<(bool Accept, string? Text)> Answers { get; } = [];

        public IBrowserViewDriver? Driver => null;

        public event Action? Changed;

        /// <summary>The page opens a JavaScript dialog.</summary>
        public void Ask(BrowserDialog dialog)
        {
            Dialog = dialog;
            Changed?.Invoke();
        }

        public bool AnswerDialog(bool accept, string? text)
        {
            if (Dialog is null) return false;
            Dialog = null;
            Answers.Add((accept, text));
            Changed?.Invoke();
            return true;
        }

        public void Navigate(Uri address) => Navigations.Add(address);

        public void GoBack() { }

        public void GoForward() { }

        public void Reload() { }

        public void Stop() { }

        public void Place(BrowserPlacement? placement) => Placement = placement;

        public void Focus() { }

        public Func<string, bool>? ChordTaken { get; set; }

        public ValueTask<BrowserCapture?> CaptureAsync(CancellationToken cancellationToken) => ValueTask.FromResult<BrowserCapture?>(null);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemoryStore : IBrowserStore
    {
        private readonly Dictionary<string, BrowserSessionRecord> _records = new(StringComparer.Ordinal);

        public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);

        public BrowserSessionRecord? Load(string sessionId)
        {
            lock (_records) return _records.GetValueOrDefault(sessionId);
        }

        public void Save(string sessionId, BrowserSessionRecord record)
        {
            lock (_records) _records[sessionId] = record;
        }

        public void Delete(string sessionId)
        {
            lock (_records)
            {
                _records.Remove(sessionId);
                Deleted.Add(sessionId);
            }
        }

        public void Sweep(Func<string, bool> kept)
        {
            string[] gone;
            lock (_records) gone = [.. _records.Keys.Where(sessionId => !kept(sessionId))];
            foreach (var sessionId in gone) Delete(sessionId);
        }
    }
}
