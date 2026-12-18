using CodeAlta.Desktop;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Windows;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopWindowsTests
{
    [TestMethod]
    public void TheLabelOfAWindowNamesItsView()
    {
        Assert.AreEqual("main", DesktopWindows.LabelOf(DesktopWindows.MainId));
        Assert.AreEqual("window-a1b2c3d4", DesktopWindows.LabelOf("a1b2c3d4"));
        Assert.AreEqual(DesktopWindows.MainId, DesktopWindows.IdOf("main"));
        Assert.AreEqual("a1b2c3d4", DesktopWindows.IdOf("window-a1b2c3d4"));
        // A label that is no window's names none: the page of such a view is not a window of the application.
        Assert.IsNull(DesktopWindows.IdOf("window-"));
        Assert.IsNull(DesktopWindows.IdOf("window-../x"));
        Assert.IsNull(DesktopWindows.IdOf("canvas-1"));
        Assert.IsNull(DesktopWindows.IdOf(null));
    }

    [TestMethod]
    public void TheWindowsFile_KeepsTheWindowsForTheNextStart()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Nothing written yet: the windows come back at a start, and there are none.
            var empty = DesktopWindowsFile.Load(root);
            Assert.IsTrue(empty.RestoreAtStartup);
            Assert.AreEqual(0, empty.Windows.Count);

            var file = new DesktopWindowsFile
            {
                RestoreAtStartup = false,
                Main = new DesktopWindowRecord { Id = "main", Color = "#336699" },
                Windows =
                [
                    new DesktopWindowRecord { Id = "a1b2c3d4", Name = "Reviews", Icon = "star", Color = "#d97706", Saved = true, Open = true, SpaceId = "default",
                        PinnedDisplayId = @"\\?\DISPLAY#DEL41A8#1", PinnedDisplayName = "DELL U2720Q", Tabs = ["session:s1", "changes:p1"], PageState = "{\"version\":1}" },
                ],
            };
            Assert.IsTrue(file.Save(root));
            Assert.IsTrue(File.Exists(Path.Combine(root, DesktopWindowsFile.FileName)));

            var read = DesktopWindowsFile.Load(root);
            Assert.IsFalse(read.RestoreAtStartup);
            Assert.AreEqual("#336699", read.Main?.Color);
            var window = read.Windows.Single();
            Assert.AreEqual("Reviews", window.Name);
            Assert.AreEqual("star", window.Icon);
            Assert.IsTrue(window.Saved && window.Open);
            Assert.AreEqual(@"\\?\DISPLAY#DEL41A8#1", window.PinnedDisplayId);
            CollectionAssert.AreEqual(new[] { "session:s1", "changes:p1" }, window.Tabs);
            Assert.AreEqual("{\"version\":1}", window.PageState);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TheMainWindow_IsKeptWithANameAnIconAColorOrAPinnedMonitor()
    {
        Assert.IsFalse(DesktopWindows.KeepsMain(new DesktopWindowRecord { Id = "main" }));
        Assert.IsTrue(DesktopWindows.KeepsMain(new DesktopWindowRecord { Id = "main", Color = "#336699" }));
        // A monitor chosen for the main window alone is kept too: it places the window at the next start.
        Assert.IsTrue(DesktopWindows.KeepsMain(new DesktopWindowRecord { Id = "main", PinnedDisplayId = @"\\?\DISPLAY#DEL41A8#1" }));
    }

    [TestMethod]
    public void AtAStart_OnlyTheWindowsOpenAtTheExitWithTabsComeBack()
    {
        var file = new DesktopWindowsFile
        {
            Windows =
            [
                new DesktopWindowRecord { Id = "open1", Saved = true, Open = true, Tabs = ["session:s1"] },
                // Open at the exit but with no tab left: it stays closed, and so it is written at the next exit.
                new DesktopWindowRecord { Id = "empty1", Saved = true, Open = true },
                new DesktopWindowRecord { Id = "closed1", Saved = true, Open = false, Tabs = ["session:s2"] },
            ],
        };
        CollectionAssert.AreEqual(new[] { "open1" }, DesktopWindows.RestoredAtStart(file).Select(static record => record.Id).ToArray());
        file.RestoreAtStartup = false;
        Assert.AreEqual(0, DesktopWindows.RestoredAtStart(file).Count());
    }

    [TestMethod]
    public void TheWindowsFile_KeepsOnlyWhatItUnderstands()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, DesktopWindowsFile.FileName);
            // A file that is not one: as if there were none.
            File.WriteAllText(path, "{\"windows\":");
            Assert.AreEqual(0, DesktopWindowsFile.Load(root).Windows.Count);

            // A window without a valid id, a second one with the same id, an icon and a color that are none.
            File.WriteAllText(path, """
                {"version":1,"windows":[
                  {"id":"../etc","name":"Bad"},
                  {"id":"abc123","name":"  Kept  ","icon":"not an icon!","color":"red","tabs":["session:a","session:a",""]},
                  {"id":"abc123","name":"Twice"}
                ]}
                """);
            var window = DesktopWindowsFile.Load(root).Windows.Single();
            Assert.AreEqual("abc123", window.Id);
            Assert.AreEqual("Kept", window.Name);
            Assert.IsNull(window.Icon);
            Assert.IsNull(window.Color);
            CollectionAssert.AreEqual(new[] { "session:a" }, window.Tabs);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ARequest_GoesToThePagesOfOneWindow()
    {
        var watchers = new DesktopPageWatchers<string>();
        var main = new List<string>();
        var second = new List<string>();
        using var mainPage = watchers.Watch("main", main.Add);
        using var secondPage = watchers.Watch("window-a1", second.Add);

        Assert.IsTrue(watchers.Publish("to the second", "window-a1"));
        Assert.IsTrue(watchers.Publish("to the main", "main"));
        // A window whose page does not watch (it is loading): its request goes to the main window rather than nowhere.
        Assert.IsTrue(watchers.Publish("to one that does not watch", "window-b2"));
        // No window named: every page, as with one window.
        Assert.IsTrue(watchers.Publish("to every page", null));
        CollectionAssert.AreEqual(new[] { "to the main", "to one that does not watch", "to every page" }, main);
        CollectionAssert.AreEqual(new[] { "to the second", "to every page" }, second);
    }

    [TestMethod]
    public void AnEditorRequest_GoesToTheWindowTheRouterChooses()
    {
        var view = new DesktopEditorView();
        var main = new List<ProjectFileShowEvent>();
        var second = new List<ProjectFileShowEvent>();
        using var mainPage = view.Watch("main", main.Add);
        using var secondPage = view.Watch("window-a1", second.Add);
        var asked = new List<(string Tab, string? Session)>();
        var origins = new List<string?>();
        view.Router = (tab, origin, session) => { asked.Add((tab, session)); origins.Add(origin); return session == "s2" || origin == "window-a1" ? "window-a1" : "main"; };

        Assert.IsTrue(view.Open("p1", "src/A.cs", 3, null, callerSessionId: "s2"));
        Assert.IsTrue(view.Open("p2", null, null, null));
        Assert.AreEqual(("editor:p1", (string?)"s2"), asked[0]);
        Assert.AreEqual(("editor:p2", (string?)null), asked[1]);
        Assert.AreEqual("src/A.cs", second.Single().Path);
        Assert.AreEqual("p2", main.Single().ProjectId);
        // A link followed in a window, with no session: the window it was followed in is told to the router.
        Assert.IsTrue(view.Open("p3", "readme.md", null, null, callerSessionId: null, originLabel: "window-a1"));
        Assert.AreEqual("window-a1", origins[^1]);
        Assert.AreEqual("p3", second[^1].ProjectId);
        asked.RemoveAt(2);

        // The changes and the guide are routed the same way, by the tab they open.
        var changes = new DesktopChangesView { Router = (tab, _) => { asked.Add((tab, null)); return "main"; } };
        using var changesPage = changes.Watch("main", _ => { });
        Assert.IsTrue(changes.Show("p1", null, null, "s1"));
        var documentation = new DesktopDocumentationView { Router = (tab, _) => { asked.Add((tab, null)); return "main"; } };
        using var documentationPage = documentation.Watch("main", _ => { });
        Assert.IsTrue(documentation.Show("readme.md", null, "s1"));
        CollectionAssert.AreEqual(new[] { "editor:p1", "editor:p2", "changes:p1", "documentation" }, asked.Select(static value => value.Tab).ToArray());
    }

    [TestMethod]
    public void EachWindowShowsItsSpace_AndOnlyTheMainOneSwitches()
    {
        var view = new DesktopSpaceView();
        var focused = "main";
        view.FocusedLabel = () => focused;
        var shown = new List<(string, string)>();
        view.ShownChanged += (label, space) => shown.Add((label, space));
        view.SetShown("main", "default");
        view.SetShown("window-a1", "work");

        Assert.AreEqual("default", view.ShownSpaceId);
        focused = "window-a1";
        Assert.AreEqual("work", view.ShownSpaceId, "the space of a new session is the one of the window the user used last");
        focused = "window-b2";
        Assert.AreEqual("default", view.ShownSpaceId, "a window that has not said its space yet: the main one's");
        CollectionAssert.AreEqual(new[] { ("main", "default"), ("window-a1", "work") }, shown);

        var main = new List<SpacesEvent>();
        var second = new List<SpacesEvent>();
        using var mainPage = view.Watch("main", main.Add);
        using var secondPage = view.Watch("window-a1", second.Add);
        Assert.IsTrue(view.Show("work"));
        view.NotifyChanged();
        CollectionAssert.AreEqual(new[] { "show", "changed" }, main.Select(static value => value.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { "changed" }, second.Select(static value => value.Kind).ToArray(), "a secondary window keeps its space");
    }

    [TestMethod]
    public void AltaWindow_SeesAWindowAsTheRegistryDoes()
    {
        var window = DesktopAltaWindows.Window(new DesktopWindowInfo
        {
            Id = "a1b2c3d4", Main = false, Name = "Reviews", Icon = "star", Color = "#d97706", Saved = true, Open = true, SpaceId = "default",
            DisplayId = "dell", DisplayName = "DELL U2720Q", DisplayPrimary = true, PinnedDisplayId = "lg", PinnedDisplayName = "LG", PinnedConnected = false,
            State = "maximized", Focused = true, Visible = true, Bounds = new(10, 20, 1280, 800), Tabs = ["session:s1", "changes:p1", "documentation"], ActiveTab = "changes:p1",
        });
        Assert.AreEqual("Reviews", window.Name);
        Assert.AreEqual(new LiveTool.AltaMonitorReference("dell", "DELL U2720Q", true), window.Monitor);
        Assert.AreEqual("lg", window.PinnedMonitor?.Id);
        Assert.IsFalse(window.PinnedConnected);
        Assert.AreEqual(new LiveTool.AltaRect(10, 20, 1280, 800), window.Bounds);
        CollectionAssert.AreEqual(new[] { "session", "changes", "documentation" }, window.Tabs.Select(static tab => tab.Kind).ToArray());
        Assert.AreEqual("changes:p1", window.Tabs.Single(static tab => tab.Active).Tab);
    }

    [TestMethod]
    public async Task ASecondaryPage_ClaimsItsSessions_WithoutDecidingTheRestoration()
    {
        var protection = new SessionRetentionProtection();
        protection.SealParticipants(["window"]);
        var rpc = new SessionRetentionProtectionService("epoch", (ids, ready) => protection.Publish("window", ids, ready),
            reason => protection.MarkUnknown("window", reason));
        using var cancellation = new CancellationTokenSource();
        await using var main = rpc.WatchLifetime(new("epoch", "main-page"), "main-document", cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await main.MoveNextAsync());
        Assert.IsTrue(main.Current.Accepted);

        // The page of a secondary window has its own lifetime beside the main one's.
        using var secondaryCancellation = new CancellationTokenSource();
        await using (var secondary = rpc.WatchSecondaryLifetime(new("epoch", "second-page"), "second-document", secondaryCancellation.Token).GetAsyncEnumerator())
        {
            Assert.IsTrue(await secondary.MoveNextAsync());
            Assert.IsTrue(secondary.Current.Accepted);
            Assert.IsTrue((await rpc.PublishForDocumentAsync(new("epoch", "second-page", 1, ["moved-out"], true), "second-document", default)).Accepted);
            Assert.IsNull(protection.TryReserveRetirement("other"), "a secondary page does not finish the restoration");
            Assert.IsTrue((await rpc.PublishForDocumentAsync(new("epoch", "main-page", 1, ["open"], true), "main-document", default)).Accepted);
            Assert.IsNull(protection.TryReserveRetirement("moved-out"));
            Assert.IsNull(protection.TryReserveRetirement("open"));
            using (var other = protection.TryReserveRetirement("other")) Assert.IsNotNull(other, "the main page restored");
            secondaryCancellation.Cancel();
        }

        // Its end releases nothing, and leaves the restoration as the main page made it.
        Assert.IsNull(protection.TryReserveRetirement("moved-out"));
        using (var other = protection.TryReserveRetirement("other")) Assert.IsNotNull(other);
    }

    [TestMethod]
    public async Task TheSessionsOfTheSecondaryWindows_AreProtectedBeforeTheirPagesClaimThem()
    {
        var protection = new SessionRetentionProtection();
        protection.SealParticipants(["window"]);
        var rpc = new SessionRetentionProtectionService("epoch", (ids, ready) => protection.Publish("window", ids, ready),
            reason => protection.MarkUnknown("window", reason)) { HostHeld = () => ["restored-in-a-window", " not canonical "] };
        using var cancellation = new CancellationTokenSource();
        await using var main = rpc.WatchLifetime(new("epoch", "main-page"), "main-document", cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await main.MoveNextAsync());
        Assert.IsTrue((await rpc.PublishForDocumentAsync(new("epoch", "main-page", 1, [], true), "main-document", default)).Accepted);
        Assert.IsNull(protection.TryReserveRetirement("restored-in-a-window"));
        using (var other = protection.TryReserveRetirement("other")) Assert.IsNotNull(other);
    }

    [TestMethod]
    public async Task ListingWindows_DoesNotDeadlockWithUnreadObserve_WhenNativeQueryReentersFocusChanged()
    {
        // Reproduces the AB-BA deadlock between the UI thread and DesktopTurnAlerts.RefreshAsync:
        // Thread 1 (UI): DesktopWindows.List -> native window query (e.g. IsOnCurrentVirtualDesktop COM call on STA)
        //   pumps WM_SETFOCUS -> FocusChanged -> RaiseViewChanged -> DesktopUnreadSessions.Look (needs unread._gate).
        // Thread 2 (worker): DesktopUnreadSessions.Observe (holds unread._gate) -> DesktopWindows.SessionsInView (needs windows._gate).
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-deadlock-" + Guid.NewGuid().ToString("N"));
        DesktopWindows? windows = null;
        try
        {
            Directory.CreateDirectory(root);
            using var observeHoldingUnreadGate = new ManualResetEventSlim();
            using var listInNativeQuery = new ManualResetEventSlim();
            var gateWasHeldDuringEnrich = true;
            var gateWasHeldDuringDisplays = true;

            windows = new DesktopWindows(
                root,
                new DesktopWindowsFile(),
                readDisplays: () =>
                {
                    gateWasHeldDuringDisplays = windows!.IsGateHeldByCurrentThread;
                    return [];
                },
                enrichWindow: info =>
                {
                    gateWasHeldDuringEnrich = windows!.IsGateHeldByCurrentThread;
                    listInNativeQuery.Set();
                    // Do not deliberately deadlock both workers on regression: cleanup needs the same lock.
                    if (gateWasHeldDuringEnrich) return info;
                    Assert.IsTrue(observeHoldingUnreadGate.Wait(TestTime.Seconds(10)));
                    // Simulate Windows COM STA pumping WM_SETFOCUS reentrantly during IsOnCurrentVirtualDesktop.
                    windows.SimulateFocusChangedForTest(DesktopWindows.MainId, focused: true);
                    return info with { OnCurrentDesktop = true, VirtualDesktopId = "desktop-1" };
                });

            windows.AttachForTest(DesktopWindows.MainId, focused: false, shown: ["session:s1"]);

            var inViewCalled = 0;
            var unread = new DesktopUnreadSessions(() =>
            {
                if (Interlocked.Increment(ref inViewCalled) == 1)
                {
                    observeHoldingUnreadGate.Set();
                    Assert.IsTrue(listInNativeQuery.Wait(TestTime.Seconds(10)));
                }

                return windows.SessionsInView();
            });
            windows.ViewChanged += unread.Look;

            var observeTask = Task.Run(() => unread.Observe([new DesktopTurnAlert("s1", "Session 1", DesktopTurnAlertKind.Done, null)]));
            var listTask = Task.Run(() => windows.ListAsync());

            var listed = await listTask.WithinAsync(TestTime.Seconds(10));
            await observeTask.WithinAsync(TestTime.Seconds(10));

            Assert.IsFalse(gateWasHeldDuringDisplays, "Displays query must not run while holding DesktopWindows._gate.");
            Assert.IsFalse(gateWasHeldDuringEnrich, "Window geometry query must not run while holding DesktopWindows._gate.");
            Assert.AreEqual("desktop-1", listed.Single().VirtualDesktopId);
            Assert.AreEqual(2, inViewCalled, "Both Observe and the re-entrant Look must read the view.");
            Assert.IsEmpty(unread.Sessions, "Re-entrant focus change must clear the unread mark once s1 is in view.");
        }
        finally
        {
            if (windows is not null) await windows.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeferredFocus_NotifiesOutsideTheGateUnlessTheWindowLostFocusOrClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-focus-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pending = new Queue<Action>();
            await using var windows = new DesktopWindows(root, new DesktopWindowsFile(), enqueue: pending.Enqueue);
            windows.AttachForTest("main", focused: false, shown: []);
            windows.AttachForTest("sec", focused: false, shown: ["session:s1"]);
            var views = new List<string>();
            var gateHeld = false;
            windows.ViewChanged += () =>
            {
                gateHeld |= windows.IsGateHeldByCurrentThread;
                views.Add(windows.FocusedLabel);
            };

            windows.SimulateFocusChangedForTest("sec", focused: true, underGate: true);
            Assert.IsEmpty(views);
            pending.Dequeue()();
            CollectionAssert.AreEqual(new[] { "window-sec" }, views);

            windows.SimulateFocusChangedForTest("main", focused: true, underGate: true);
            windows.SimulateFocusChangedForTest("main", focused: false);
            pending.Dequeue()();
            Assert.AreEqual("window-sec", windows.FocusedLabel);

            windows.SimulateFocusChangedForTest("sec", focused: true, underGate: true);
            windows.SimulateCloseForTest("sec");
            pending.Dequeue()();
            Assert.AreEqual("main", windows.FocusedLabel);
            Assert.HasCount(1, views);
            Assert.IsFalse(gateHeld);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OpeningASavedWindow_DoesNotReturnAWindowClosedDuringTheNativeQuery()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-open-" + Guid.NewGuid().ToString("N"));
        DesktopWindows? windows = null;
        try
        {
            var close = false;
            windows = new DesktopWindows(root, new DesktopWindowsFile(), enrichWindow: info =>
            {
                Assert.IsFalse(windows!.IsGateHeldByCurrentThread);
                if (close) windows.SimulateCloseForTest(info.Id);
                return info;
            });
            windows.AttachForTest("sec", focused: true, shown: ["session:s1"], saved: true);
            var request = new DesktopWindowOpening { SavedId = "sec" };
            Assert.IsNotNull(await windows.OpenAsync(request).WithinAsync(TestTime.Seconds(10)));

            close = true;
            Assert.IsNull(await windows.OpenAsync(request).WithinAsync(TestTime.Seconds(10)));
            Assert.IsFalse(windows.Snapshot().Single().Open);
        }
        finally
        {
            if (windows is not null) await windows.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ClosingAWindow_ReadsItsDesktopOnceEvenIfTheQueryPumpsAnotherClose()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-close-" + Guid.NewGuid().ToString("N"));
        DesktopWindows? windows = null;
        try
        {
            var reads = 0;
            windows = new DesktopWindows(root, new DesktopWindowsFile(), readVirtualDesktopId: id =>
            {
                if (++reads != 1) return null;
                windows!.CloseFromPage(DesktopWindows.LabelOf(id));
                return "desktop-1";
            });
            windows.AttachForTest("sec", focused: true, shown: ["session:s1"], saved: true);

            Assert.IsTrue(windows.CloseFromPage("window-sec"));
            Assert.AreEqual(1, reads);
            var closed = windows.Snapshot().Single();
            Assert.IsFalse(closed.Open);
            Assert.AreEqual("desktop-1", closed.VirtualDesktopId);

            // A native Closed event without a preceding page close is too late to query the window.
            windows.AttachForTest("sec", focused: true, shown: ["session:s1"], saved: true);
            windows.SimulateCloseForTest("sec");
            Assert.AreEqual(1, reads);
            Assert.AreEqual("desktop-1", windows.Snapshot().Single().VirtualDesktopId);
        }
        finally
        {
            if (windows is not null) await windows.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CurrentSnapshotSetIdentityAndClose_ReleaseGateBeforeNativeWindowQueries()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-windows-locks-" + Guid.NewGuid().ToString("N"));
        DesktopWindows? windows = null;
        try
        {
            Directory.CreateDirectory(root);
            var displaysCalls = 0;
            var enrichCalls = 0;
            var virtualDesktopCalls = 0;
            var anyGateHeld = false;

            windows = new DesktopWindows(
                root,
                new DesktopWindowsFile(),
                readDisplays: () =>
                {
                    displaysCalls++;
                    if (windows!.IsGateHeldByCurrentThread) anyGateHeld = true;
                    return [];
                },
                enrichWindow: info =>
                {
                    enrichCalls++;
                    if (windows!.IsGateHeldByCurrentThread) anyGateHeld = true;
                    windows.SimulateFocusChangedForTest(info.Id, focused: true);
                    return info with { OnCurrentDesktop = true, VirtualDesktopId = "vd-1" };
                },
                readVirtualDesktopId: id =>
                {
                    virtualDesktopCalls++;
                    if (windows!.IsGateHeldByCurrentThread) anyGateHeld = true;
                    windows.SimulateFocusChangedForTest(DesktopWindows.MainId, focused: true);
                    return "vd-closed-" + id;
                });

            var unread = new DesktopUnreadSessions(windows.SessionsInView);
            windows.ViewChanged += unread.Look;
            windows.AttachForTest(DesktopWindows.MainId, focused: false, shown: ["session:s1"]);
            windows.AttachForTest("sec12345", focused: false, shown: ["session:s2"], saved: true);

            var current = windows.Current(DesktopWindows.MainLabel);
            Assert.IsNotNull(current);
            Assert.AreEqual("vd-1", current.Value.Window.VirtualDesktopId);

            var snapshot = windows.Snapshot();
            Assert.HasCount(2, snapshot);
            Assert.IsTrue(snapshot.All(static item => item.VirtualDesktopId == "vd-1"));

            var updated = await windows.SetIdentityAsync("sec12345", new DesktopWindowIdentityChange { Name = "Reviews", PinnedDisplayId = "disp-1" }).WithinAsync(TestTime.Seconds(10));
            Assert.IsNotNull(updated);
            Assert.AreEqual("Reviews", updated.Name);
            Assert.AreEqual("vd-1", updated.VirtualDesktopId);

            Assert.IsTrue(windows.CloseFromPage("window-sec12345"));

            var afterClose = await windows.ListAsync().WithinAsync(TestTime.Seconds(10));
            var closedWindow = afterClose.Single(static item => item.Id == "sec12345");
            Assert.IsFalse(closedWindow.Open);
            Assert.AreEqual("vd-closed-sec12345", closedWindow.VirtualDesktopId);

            Assert.IsFalse(anyGateHeld, "DesktopWindows._gate must never be held across native display, geometry, or virtual desktop queries.");
            Assert.IsGreaterThanOrEqualTo(1, displaysCalls);
            Assert.IsGreaterThanOrEqualTo(4, enrichCalls);
            Assert.AreEqual(1, virtualDesktopCalls);
        }
        finally
        {
            if (windows is not null) await windows.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
