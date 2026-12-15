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
    public async Task EmbeddedPage_CapturesOffscreenAndResizesViewport_AndNamesHeadlessFallbackOnCaptureFailure()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var pageId = (await browsers.OpenAsync(Session, "https://example.com")).PageId!;
        var fakeDriver = new FakeDriver();
        views.Of(pageId).AttachedDriver = fakeDriver;
        await using var page = new CodeAlta.Desktop.Browser.Embedded.EmbeddedPage(browsers, Session, pageId);

        // 1. Resize delegates to driver.ResizeViewportAsync and returns the resulting viewport dimensions.
        var resized = await page.ResizeAsync(1440, 900, CancellationToken.None);
        Assert.AreEqual((1440, 900), resized);
        Assert.AreEqual((1440, 900), fakeDriver.LastResize);

        // 2. Screenshot delegates to driver.CaptureOffscreenAsync (including fullPage) even when the tab is hidden.
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        fakeDriver.CaptureResult = pngBytes;
        var shot = await page.ScreenshotAsync(new CodeAlta.Browser.Drivers.ScreenshotRequest { Format = "png", FullPage = true }, CancellationToken.None);
        CollectionAssert.AreEqual(pngBytes, shot);
        Assert.IsTrue(fakeDriver.LastCaptureOptions?.FullPage);

        // 3. Unsupported fullPage falls back with an actionable headless external browser hint.
        fakeDriver.CaptureFailure = new NotSupportedException("no fullPage");
        var unsupported = await Assert.ThrowsExactlyAsync<CodeAlta.Browser.Tools.BrowserToolException>(() =>
            page.ScreenshotAsync(new CodeAlta.Browser.Drivers.ScreenshotRequest { Format = "png", FullPage = true }, CancellationToken.None));
        Assert.AreEqual("not-supported", unsupported.Code);
        StringAssert.Contains(unsupported.Message, "--browser edge --headless");

        // 4. Hidden capture failure also names the headless external browser fallback.
        fakeDriver.CaptureFailure = new InvalidOperationException("hidden");
        fakeDriver.HiddenOnFailure = true;
        var failed = await Assert.ThrowsExactlyAsync<CodeAlta.Browser.Tools.BrowserToolException>(() =>
            page.ScreenshotAsync(new CodeAlta.Browser.Drivers.ScreenshotRequest { Format = "png", FullPage = false }, CancellationToken.None));
        Assert.AreEqual("screenshot", failed.Code);
        StringAssert.Contains(failed.Message, "--browser edge --headless");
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
    [DataRow("http://[::]:2582/", true)]
    [DataRow("http://[::ffff:127.0.0.1]:2582/", true)]
    [DataRow("http://[::ffff:0.0.0.0]:2582/", true)]
    [DataRow("http://app.localhost:2582/", true)]
    [DataRow("http://localhost:5173/", false)]
    [DataRow("http://192.168.1.20:2582/", false)]
    [DataRow("https://example.com:2582/", false)]
    public void ThePortsOfCodeAltaOnThisComputer_AreReachedByNoPage(string address, bool reserved)
        => Assert.AreEqual(reserved, BrowserAddress.IsReserved(new Uri(address), [2582, 2583]));

    [TestMethod]
    [DataRow("https://example.com/embed", true)]
    [DataRow("http://localhost:5173/frame", true)]
    [DataRow("about:blank", true)]
    [DataRow("about:srcdoc", true)]
    [DataRow("blob:https://example.com/1234", true)]
    [DataRow("data:text/html,<h1>hi</h1>", true)]
    [DataRow("javascript:void(0)", true)]
    [DataRow("file:///C:/Windows/win.ini", false)]
    [DataRow("app://codealta/index.html", false)]
    [DataRow("artifact://abc/index.html", false)]
    [DataRow("ms-appx://app/index.html", false)]
    [DataRow("vscode://file/tmp/a", false)]
    public void ASubframe_LoadsOnlyWebAndInlineSchemes(string address, bool allowed)
        => Assert.AreEqual(allowed, BrowserAddress.IsAllowedFrame(new Uri(address)));

    [TestMethod]
    public async Task ReservedCodeAltaPorts_AreRefusedOnOpenNavigateAndRestore()
    {
        var views = new FakeViews { ReservedPorts = [2582] };
        var store = new MemoryStore();
        store.Save(Session, new BrowserSessionRecord([
            new BrowserPageRecord("p1", "http://127.0.0.1:2582/mcp", "MCP"),
            new BrowserPageRecord("p2", "https://example.com/", "Example"),
        ], "p1"));
        await using var browsers = new DesktopBrowsers(views, store);

        var restored = await browsers.GetAsync(Session);
        Assert.AreEqual("ok", restored.Status);
        Assert.HasCount(1, restored.Session!.Pages, "a saved tab pointing at a reserved port is dropped on restore");
        Assert.AreEqual("p2", restored.Session.ActivePageId);

        Assert.AreEqual("invalid", (await browsers.OpenAsync(Session, "http://127.0.0.1:2582/mcp")).Status);
        Assert.AreEqual("invalid", (await browsers.OpenAsync(Session, "http://[::ffff:127.0.0.1]:2582/mcp")).Status);
        Assert.AreEqual("invalid", (await browsers.NavigateAsync(Session, "p2", "http://localhost:2582/mcp")).Status);
        Assert.AreEqual(0, views.All.Count, "no view was created for reserved addresses");
    }

    [TestMethod]
    public async Task EnablingASandbox_HidesAndRevokesAnAlreadyPlacedView_AndAllowsExplicitHide()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        Assert.AreEqual("ok", (await browsers.PlaceAsync(Session, Main, Place(Main))).Status);
        Assert.AreEqual(Place(Main), views.Of(page).Placement);

        // Session becomes sandboxed while its native view is already placed and visible.
        browsers.Sandboxed = (sessionId, _) => ValueTask.FromResult(sessionId == Session);

        // Explicit hide must succeed (not be refused with "sandboxed") and hide/revoke the live view.
        var hidden = await browsers.PlaceAsync(Session, Main, null);
        Assert.AreEqual("ok", hidden.Status);
        Assert.IsNull(hidden.Session!.Window);
        Assert.IsNull(views.Of(page).Placement);
        Assert.IsTrue(views.Of(page).Disposed, "revoked when sandboxing took effect");
        CollectionAssert.Contains(views.Focused, Main, "keyboard focus returned to window");

        // Also test a placed view being revoked on a refused PlaceAsync(non-null) before any hide arrives.
        const string other = "01a1aaa3-0f76-722b-820e-491d20e5d5d9";
        var otherPage = (await browsers.OpenAsync(other, "example.org")).PageId!;
        Assert.AreEqual("ok", (await browsers.PlaceAsync(other, Main, Place(Main))).Status);
        browsers.Sandboxed = (sessionId, _) => ValueTask.FromResult(sessionId is Session or other);
        var refused = await browsers.PlaceAsync(other, Main, Place(Main, 10));
        Assert.AreEqual("sandboxed", refused.Status);
        Assert.IsNull(views.Of(otherPage).Placement);
        Assert.IsTrue(views.Of(otherPage).Disposed);
    }

    [TestMethod]
    public async Task AnsweringADialogWithAStaleDialogId_DoesNotAnswerANewerDialog()
    {
        var views = new FakeViews();
        await using var browsers = new DesktopBrowsers(views);
        var page = (await browsers.OpenAsync(Session, "example.com")).PageId!;
        var view = views.Of(page);

        view.Ask(new BrowserDialog("confirm", "First?", null, Id: 1, Origin: "https://a.example/"));
        // Agent answers dialog 1 and dialog 2 opens before the user's answer for dialog 1 arrives.
        view.AnswerDialog(true, null);
        view.Ask(new BrowserDialog("confirm", "Second?", null, Id: 2, Origin: "https://b.example/"));

        var stale = await browsers.AnswerDialogAsync(Session, page, accept: false, text: null, dialogId: 1);
        Assert.AreEqual("not_found", stale.Status);
        Assert.AreEqual(2, stale.Session!.Pages[0].Dialog?.Id, "dialog 2 stays open untouched");
        Assert.AreEqual("https://b.example/", stale.Session.Pages[0].Dialog?.Origin);
        Assert.HasCount(1, view.Answers, "only dialog 1 was answered");

        var matched = await browsers.AnswerDialogAsync(Session, page, accept: true, text: null, dialogId: 2);
        Assert.AreEqual("ok", matched.Status);
        Assert.IsNull(matched.Session!.Pages[0].Dialog);
        Assert.HasCount(2, view.Answers);
    }

    [TestMethod]
    public async Task SlowNativeViewCreation_PublishesTabBeforePageOpened_SoEmbeddedPageDoesNotSelfDispose()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var views = new FakeViews { CreateGate = gate.Task };
        await using var browsers = new DesktopBrowsers(views);
        CodeAlta.Desktop.Browser.Embedded.EmbeddedPage? createdPage = null;
        browsers.PageOpened += (sid, pid) =>
        {
            Assert.IsNotNull(browsers.Peek(sid), "session must already be published before PageOpened fires");
            Assert.IsTrue(browsers.Peek(sid)!.Pages.Any(p => p.Id == pid), "page must already be published before PageOpened fires");
            createdPage = new CodeAlta.Desktop.Browser.Embedded.EmbeddedPage(browsers, sid, pid);
        };

        var opening = browsers.OpenAsync(Session, "example.com");
        // Wait longer than EmbeddedPage.LogInterval (500 ms) while native view creation is still blocked.
        await Task.Delay(700);
        Assert.IsNotNull(createdPage);
        Assert.IsFalse(createdPage.IsClosed, "EmbeddedPage must stay alive while slow first view is creating");

        gate.SetResult();
        var result = await opening;
        Assert.AreEqual("ok", result.Status);
        Assert.IsFalse(createdPage.IsClosed);
        await createdPage.DisposeAsync();
    }

    [TestMethod]
    public async Task OverlappingBackgroundOpens_RespectTheLiveViewBudget()
    {
        var firstGate = new TaskCompletionSource();
        var secondGate = new TaskCompletionSource();
        var views = new FakeViews();
        views.CreateGates.Enqueue(firstGate.Task);
        views.CreateGates.Enqueue(secondGate.Task);
        await using var browsers = new DesktopBrowsers(views, liveViews: 1);

        // Both opens start before either native view finishes creating.
        var first = browsers.OpenAsync(Session, "a.example", background: true);
        var second = browsers.OpenAsync(Session, "b.example", background: true);
        Assert.AreEqual(0, views.All.Count, "both view creations are overlapping in-flight");

        // Complete on the caller thread in order, matching the single-threaded UI SynchronizationContext.
        firstGate.SetResult();
        await first;
        secondGate.SetResult();
        await second;

        var liveCount = views.All.Count(v => !v.Disposed);
        Assert.AreEqual(1, liveCount, "overlapping opens must not retain more views than LiveViews");
    }

    private static BrowserPlacement Place(string window, double x = 0) => new(window, x, 40, 600, 700);

    internal static DesktopBrowsers CreateWithFakeViews() => new(new FakeViews());

    private sealed class FakeViews : IBrowserViews
    {
        private readonly Lock _gate = new();
        private readonly List<FakeView> _all = [];

        public bool IsSupported { get; init; } = true;

        public IReadOnlyCollection<int> ReservedPorts { get; init; } = [];

        public Task? CreateGate { get; set; }

        public Queue<Task> CreateGates { get; } = new();

        public bool IsReserved(Uri address) => BrowserAddress.IsReserved(address, ReservedPorts);

        public IReadOnlyList<FakeView> All
        {
            get { lock (_gate) return [.. _all]; }
        }

        public FakeView Of(string pageId) => All.Last(view => view.PageId == pageId);

        public Task<T> RunAsync<T>(Func<Task<T>> body) => body();

        public List<string> Released { get; } = [];

        public List<string> Focused { get; } = [];

        public void FocusWindow(string window) => Focused.Add(window);

        public async ValueTask<IBrowserView> CreateAsync(string sessionId, string pageId, Action<Uri> openPage, CancellationToken cancellationToken)
        {
            Task? gate;
            lock (_gate) gate = CreateGates.Count > 0 ? CreateGates.Dequeue() : CreateGate;
            if (gate is not null) await gate;
            var view = new FakeView(pageId, openPage) { SessionId = sessionId };
            lock (_gate) _all.Add(view);
            return view;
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

        public IBrowserViewDriver? AttachedDriver { get; set; }

        public IBrowserViewDriver? Driver => AttachedDriver;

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

    private sealed class FakeDriver : IBrowserViewDriver
    {
        public global::NeoAstra.NeoAstra View => null!;

        public BrowserScriptWorld? AgentWorld => null;

        public BrowserScriptWorld? ToolbarWorld => null;

        public long Navigations => 0;

        public global::NeoAstra.NeoScriptDialogRequest? Dialog => null;

        public Func<global::NeoAstra.NeoScriptDialogRequest, (bool Accept, string? Text)?>? DialogPolicy { get; set; }

        public event Action? Loaded { add { } remove { } }

        public bool AnswerDialog(bool accept, string? text) => false;

        public bool Once(string key) => true;

        public void Forget(string key) { }

        public (int Width, int Height)? LastResize { get; private set; }

        public global::NeoAstra.NeoCaptureOptions? LastCaptureOptions { get; private set; }

        public byte[]? CaptureResult { get; set; }

        public Exception? CaptureFailure { get; set; }

        public bool HiddenOnFailure { get; set; }

        public bool IsVisible => !HiddenOnFailure;

        public Task<byte[]> CaptureOffscreenAsync(global::NeoAstra.NeoCaptureOptions options, CancellationToken cancellationToken)
        {
            LastCaptureOptions = options;
            if (CaptureFailure is not null) return Task.FromException<byte[]>(CaptureFailure);
            return Task.FromResult(CaptureResult!);
        }

        public Task<(int Width, int Height)?> ResizeViewportAsync(int width, int height, CancellationToken cancellationToken)
        {
            LastResize = (width, height);
            return Task.FromResult<(int Width, int Height)?>((width, height));
        }
    }
}
