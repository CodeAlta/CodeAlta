using System.Text;
using System.Text.Json;
using CodeAlta.Desktop;
using CodeAlta.Desktop.Rpc;
using NeoAstra;
using NeoAstra.Desktop;
using NeoAstra.Desktop.Dialogs;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopShellTests
{
    [TestMethod]
    // Closing the window keeps the application in the tray, when there is one and the user chose it.
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.KeepRunning, true, true, DesktopCloseAction.Hide)]
    [DataRow(NeoWindowCloseReason.Programmatic, true, DesktopCloseBehavior.KeepRunning, true, true, DesktopCloseAction.Hide)]
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.KeepRunning, true, false, DesktopCloseAction.Hide)]
    // Until the user has chosen, the page asks; without a page to ask, the window is hidden, as by default.
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.Ask, true, true, DesktopCloseAction.Ask)]
    [DataRow(NeoWindowCloseReason.Programmatic, true, DesktopCloseBehavior.Ask, true, true, DesktopCloseAction.Ask)]
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.Ask, true, false, DesktopCloseAction.Hide)]
    // Without a tray there is nothing to choose, and the user may have chosen to exit: the page handles the exit.
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.KeepRunning, false, true, DesktopCloseAction.RequestExit)]
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.Ask, false, true, DesktopCloseAction.RequestExit)]
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.Exit, true, true, DesktopCloseAction.RequestExit)]
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseBehavior.Exit, true, false, DesktopCloseAction.Exit)]
    // Quitting the application (the macOS menu) is never a hide, nor a question about the window.
    [DataRow(NeoWindowCloseReason.ApplicationQuit, true, DesktopCloseBehavior.KeepRunning, true, true, DesktopCloseAction.RequestExit)]
    [DataRow(NeoWindowCloseReason.ApplicationQuit, true, DesktopCloseBehavior.Ask, true, true, DesktopCloseAction.RequestExit)]
    // What cannot wait for an answer exits at once.
    [DataRow(NeoWindowCloseReason.SessionEnd, true, DesktopCloseBehavior.Ask, true, true, DesktopCloseAction.Exit)]
    [DataRow(NeoWindowCloseReason.System, true, DesktopCloseBehavior.KeepRunning, true, true, DesktopCloseAction.Exit)]
    [DataRow(NeoWindowCloseReason.User, false, DesktopCloseBehavior.Ask, true, true, DesktopCloseAction.Exit)]
    public void ClosingTheWindow_AsksHidesItOrExits(NeoWindowCloseReason reason, bool canCancel, object onClose, bool canHide, bool hasPage, object expected)
        => Assert.AreEqual((DesktopCloseAction)expected, DesktopShell.Decide(reason, canCancel, (DesktopCloseBehavior)onClose, canHide, hasPage));

    [TestMethod]
    public void Exit_AsksOnlyWhileSessionsRun()
    {
        Assert.AreEqual(DesktopCloseAction.ConfirmExit, DesktopShell.DecideExit(confirmed: false, runningSessions: 2, canAsk: true));
        Assert.AreEqual(DesktopCloseAction.Exit, DesktopShell.DecideExit(confirmed: true, runningSessions: 2, canAsk: true));
        Assert.AreEqual(DesktopCloseAction.Exit, DesktopShell.DecideExit(confirmed: false, runningSessions: 0, canAsk: true));
        // Nobody to ask: the request is not lost.
        Assert.AreEqual(DesktopCloseAction.Exit, DesktopShell.DecideExit(confirmed: false, runningSessions: 2, canAsk: false));
        Assert.AreEqual(DesktopCloseAction.RequestExit, DesktopShell.DecideUserExit(hasPage: true));
        Assert.AreEqual(DesktopCloseAction.Exit, DesktopShell.DecideUserExit(hasPage: false));
    }

    [TestMethod]
    // Started by another program: never a question nor a hidden window, whatever the user chose; an exit once idle.
    [DataRow(NeoWindowCloseReason.User, true, DesktopCloseAction.ExitWhenIdle)]
    [DataRow(NeoWindowCloseReason.Programmatic, true, DesktopCloseAction.ExitWhenIdle)]
    [DataRow(NeoWindowCloseReason.ApplicationQuit, true, DesktopCloseAction.ExitWhenIdle)]
    // NeoAstra sees --automated too, and reports the close of the user or of a quit as Automated.
    [DataRow(NeoWindowCloseReason.Automated, true, DesktopCloseAction.ExitWhenIdle)]
    // What cannot wait still exits at once.
    [DataRow(NeoWindowCloseReason.SessionEnd, true, DesktopCloseAction.Exit)]
    [DataRow(NeoWindowCloseReason.System, true, DesktopCloseAction.Exit)]
    [DataRow(NeoWindowCloseReason.User, false, DesktopCloseAction.Exit)]
    public void ClosingTheWindowOfAnAutomatedStart_ExitsOnceIdle(NeoWindowCloseReason reason, bool canCancel, object expected)
        => Assert.AreEqual((DesktopCloseAction)expected, DesktopShell.DecideAutomated(reason, canCancel));

    [TestMethod]
    public async Task WhenIdle_WaitsForTwoLooksInARowWithoutASessionAtWork()
    {
        // At work, idle for one look (between two prompts of a queue), at work again, then idle.
        var counts = new Queue<int>([2, 0, 1, 0, 0, 3]);
        var looks = 0;

        await DesktopShell.WhenIdleAsync(() => { looks++; return counts.Dequeue(); }, TimeSpan.FromMilliseconds(1));

        Assert.AreEqual(5, looks);
        Assert.AreEqual(3, counts.Single(), "Nothing is counted once idle.");
    }

    [TestMethod]
    public void Preferences_AskByDefault_AndRememberTheChoice()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-preferences-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "preferences.json");
        try
        {
            Assert.AreEqual(DesktopCloseBehavior.Ask, DesktopPreferences.Load(root).OnClose);
            foreach (var behavior in new[] { DesktopCloseBehavior.KeepRunning, DesktopCloseBehavior.Exit, DesktopCloseBehavior.Ask })
            {
                Assert.IsTrue(new DesktopPreferences(behavior).Save(root));
                Assert.AreEqual(behavior, DesktopPreferences.Load(root).OnClose);
            }
            Assert.AreEqual("{\"onClose\":\"ask\"}", File.ReadAllText(file));
            // The switch of the versions before the question was the user's choice: it is kept, and nothing is asked.
            File.WriteAllText(file, "{\"closeToTray\":false}");
            Assert.AreEqual(DesktopCloseBehavior.Exit, DesktopPreferences.Load(root).OnClose);
            File.WriteAllText(file, "{\"closeToTray\":true}");
            Assert.AreEqual(DesktopCloseBehavior.KeepRunning, DesktopPreferences.Load(root).OnClose);
            // A file that is not preferences gives the defaults; it is never an error at start-up.
            foreach (var other in new[] { "{\"closeToTray\":\"no\"}", "{\"onClose\":\"later\"}", "{\"onClose\":true}", "[\"exit\"]", "not json" })
            {
                File.WriteAllText(file, other);
                Assert.AreEqual(DesktopCloseBehavior.Ask, DesktopPreferences.Load(root).OnClose, other);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Preferences_KeepTheZoom_WhenItIsNot100Percent()
    {
        var root = Directory.CreateTempSubdirectory("codealta-zoom-").FullName;
        try
        {
            var file = Path.Combine(root, "preferences.json");
            Assert.AreEqual(100, DesktopPreferences.Load(root).Zoom);
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask, Zoom: 125).Save(root));
            Assert.AreEqual("""{"onClose":"ask","zoom":125}""", File.ReadAllText(file));
            Assert.AreEqual(125, DesktopPreferences.Load(root).Zoom);
            // A file without a choice about closing still has its zoom.
            File.WriteAllText(file, """{"zoom":150}""");
            Assert.AreEqual(150, DesktopPreferences.Load(root).Zoom);
            // 100 percent is the default: it is not written.
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask, Zoom: 100).Save(root));
            Assert.AreEqual("""{"onClose":"ask"}""", File.ReadAllText(file));
            // A zoom that is none gives 100 percent, whatever else the file says.
            foreach (var bad in new[] { "24", "501", "\"125\"", "125.5", "null" })
            {
                File.WriteAllText(file, "{\"onClose\":\"exit\",\"zoom\":" + bad + "}");
                Assert.AreEqual((DesktopCloseBehavior.Exit, 100), (DesktopPreferences.Load(root).OnClose, DesktopPreferences.Load(root).Zoom), bad);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Preferences_BypassPermissions_UnlessTheUserChoseToBeAsked()
    {
        var root = Directory.CreateTempSubdirectory("codealta-review-").FullName;
        try
        {
            var file = Path.Combine(root, "preferences.json");
            // A new profile bypasses permissions, as the application did before the setting existed.
            Assert.IsFalse(DesktopPreferences.Load(root).ReviewPermissions);
            Assert.IsFalse(DesktopPreferences.Default.ReviewPermissions);
            // A file written before the setting existed says nothing about it, and bypasses them too.
            File.WriteAllText(file, """{"onClose":"exit","zoom":125}""");
            Assert.IsFalse(DesktopPreferences.Load(root).ReviewPermissions);
            // Only the choice to be asked is written, and it is kept.
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask, ReviewPermissions: true).Save(root));
            Assert.AreEqual("""{"onClose":"ask","reviewPermissions":true}""", File.ReadAllText(file));
            Assert.IsTrue(DesktopPreferences.Load(root).ReviewPermissions);
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask).Save(root));
            Assert.AreEqual("""{"onClose":"ask"}""", File.ReadAllText(file));
            // Anything but true bypasses them.
            foreach (var other in new[] { "false", "1", "\"true\"", "null" })
            {
                File.WriteAllText(file, "{\"onClose\":\"ask\",\"reviewPermissions\":" + other + "}");
                Assert.IsFalse(DesktopPreferences.Load(root).ReviewPermissions, other);
            }

            // A session an agent creates does not ask, unless the user chose that it takes the mode of its creator:
            // only that choice is written, beside the other.
            Assert.IsFalse(DesktopPreferences.Default.InheritPermissions);
            Assert.IsFalse(DesktopPreferences.Load(root).InheritPermissions);
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask, InheritPermissions: true).Save(root));
            Assert.AreEqual("""{"onClose":"ask","inheritPermissions":true}""", File.ReadAllText(file));
            Assert.AreEqual((false, true), (DesktopPreferences.Load(root).ReviewPermissions, DesktopPreferences.Load(root).InheritPermissions));
            Assert.IsTrue(new DesktopPreferences(DesktopCloseBehavior.Ask, ReviewPermissions: true, InheritPermissions: true).Save(root));
            Assert.AreEqual("""{"onClose":"ask","reviewPermissions":true,"inheritPermissions":true}""", File.ReadAllText(file));
            File.WriteAllText(file, """{"onClose":"ask","inheritPermissions":"true"}""");
            Assert.IsFalse(DesktopPreferences.Load(root).InheritPermissions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Preferences_RemoteControl_IsNotReconnectedUnlessTheUserChose_AndItsSessionsAreKept()
    {
        var root = Directory.CreateTempSubdirectory("codealta-remote-").FullName;
        try
        {
            var file = Path.Combine(root, "preferences.json");
            Assert.IsFalse(DesktopPreferences.Load(root).ReconnectRemoteControl);
            Assert.AreEqual(0, DesktopPreferences.Load(root).RemoteControlSessions.Length);

            // Only what differs from a new profile is written.
            var chosen = new DesktopPreferences(DesktopCloseBehavior.Ask, ReconnectRemoteControl: true) { RemoteControlSessions = ["b", "a"] };
            Assert.IsTrue(chosen.Save(root));
            Assert.AreEqual("""{"onClose":"ask","reconnectRemoteControl":true,"remoteControlSessions":["b","a"]}""", File.ReadAllText(file));
            var read = DesktopPreferences.Load(root);
            Assert.IsTrue(read.ReconnectRemoteControl);
            CollectionAssert.AreEqual(new[] { "b", "a" }, read.RemoteControlSessions.ToArray(), "The last turned on comes first.");

            // What is not a session is left out, a session is listed once, and the list is bounded.
            var listed = string.Join(",", Enumerable.Range(0, 40).Select(static i => $"\"s{i}\""));
            File.WriteAllText(file, "{\"onClose\":\"ask\",\"reconnectRemoteControl\":\"true\",\"remoteControlSessions\":[\"s0\",1,\" s1\",\"\",\"s0\"," + listed + "]}");
            read = DesktopPreferences.Load(root);
            Assert.IsFalse(read.ReconnectRemoteControl, "Only true turns it on.");
            Assert.AreEqual(DesktopPreferences.MaximumRemoteControlSessions, read.RemoteControlSessions.Length);
            CollectionAssert.AreEqual(new[] { "s0", "s1", "s2" }, read.RemoteControlSessions.Take(3).ToArray());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Preferences_RemoteControlSessions_AreForgottenAtStart_WhenTheyAreNotReconnected()
    {
        // Started without the setting, the sessions that had Remote Control on are off now: turning the setting on
        // later turns on again only those that are on when CodeAlta exits next.
        var off = new DesktopPreferences(DesktopCloseBehavior.Ask) { RemoteControlSessions = ["a"] };
        Assert.AreEqual(0, off.AtStart().RemoteControlSessions.Length);
        var on = off with { ReconnectRemoteControl = true };
        Assert.AreSame(on, on.AtStart());
    }

    [TestMethod]
    public async Task Preferences_ChangedAtTheSameTime_LeaveTheFileWithTheLatest()
    {
        var root = Directory.CreateTempSubdirectory("codealta-writer-").FullName;
        try
        {
            var gate = new Lock();
            var current = new DesktopPreferences(DesktopCloseBehavior.Ask);
            var writer = new DesktopPreferencesWriter(root, () => { lock (gate) return current; });

            // The write of a change made first can come last: it writes the preferences as they are then.
            lock (gate) current = current with { ReconnectRemoteControl = true };
            lock (gate) current = current with { Zoom = 125 };
            Assert.IsTrue(writer.Write());
            Assert.IsTrue(writer.Write());
            Assert.AreEqual((true, 125), (DesktopPreferences.Load(root).ReconnectRemoteControl, DesktopPreferences.Load(root).Zoom));

            // Sessions that turn Remote Control on while the user changes a setting: none is lost.
            await Parallel.ForAsync(0, DesktopPreferences.MaximumRemoteControlSessions, async (index, _) =>
            {
                await Task.Yield();
                lock (gate) current = current with { RemoteControlSessions = [$"s{index}", .. current.RemoteControlSessions], McpServer = index % 2 == 0 };
                writer.Write();
            });

            var read = DesktopPreferences.Load(root);
            CollectionAssert.AreEquivalent(current.RemoteControlSessions.ToArray(), read.RemoteControlSessions.ToArray());
            Assert.AreEqual(DesktopPreferences.MaximumRemoteControlSessions, read.RemoteControlSessions.Length);
            Assert.AreEqual(current.McpServer, read.McpServer);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(100, 1, 110)]
    [DataRow(100, -1, 90)]
    [DataRow(300, 1, 400)]
    [DataRow(50, -1, 33)]
    // The bounds hold.
    [DataRow(500, 1, 500)]
    [DataRow(25, -1, 25)]
    // A zoom between two steps goes to the next one, as a file edited by hand may give.
    [DataRow(105, 1, 110)]
    [DataRow(105, -1, 100)]
    // 0 resets.
    [DataRow(175, 0, 100)]
    public void Zoom_StepsAsInABrowser(int zoom, int direction, int expected) => Assert.AreEqual(expected, DesktopPreferences.NextZoom(zoom, direction));

    [TestMethod]
    public void CloseBehavior_HasOneNameForTheFileAndThePage()
    {
        foreach (var (behavior, name) in new[] { (DesktopCloseBehavior.Ask, "ask"), (DesktopCloseBehavior.KeepRunning, "keep"), (DesktopCloseBehavior.Exit, "exit") })
        {
            Assert.AreEqual(name, DesktopPreferences.Name(behavior));
            Assert.IsTrue(DesktopPreferences.TryParse(name, out var parsed));
            Assert.AreEqual(behavior, parsed);
        }
        foreach (var other in new[] { null, "", "Ask", "tray", "keep " }) Assert.IsFalse(DesktopPreferences.TryParse(other, out _), other);
    }

    [TestMethod]
    public void ShellService_WithoutAShell_ChangesNothing()
    {
        var service = new DesktopShellService();
        Assert.AreEqual("unavailable", service.Preferences(new()).Status);
        Assert.AreEqual("ask", service.SetOnClose(new("exit")).OnClose);
        Assert.AreEqual((false, false), (service.SetReviewPermissions(new(true)).ReviewPermissions, service.SetInheritPermissions(new(true)).InheritPermissions));
        Assert.AreEqual("unavailable", service.Hide(new()).Status);
        Assert.AreEqual("unavailable", service.Exit(new(Confirmed: true)).Status);
        // What the page reads: the names of the generated client.
        // Without a shell the width of the conversations is the default, and asking for another keeps it.
        Assert.AreEqual(("unavailable", 75), (service.SetSessionWidth(new(70, "session-1")).Status, service.SetSessionWidth(new(70)).SessionWidth));
        Assert.AreEqual(("unavailable", 100), (service.Zoom(new(1)).Status, service.Zoom(new(-1)).Zoom));
        Assert.AreEqual("""{"status":"unavailable","onClose":"ask","canKeepRunning":false,"platform":"windows","entryAdded":false,"sessionWidth":75,"sessionWidths":null,"trayIcon":false,"zoom":100,"reviewPermissions":false,"inheritPermissions":false}""",
            JsonSerializer.Serialize(service.Preferences(new()) with { Platform = "windows" }, DesktopJsonContext.Default.DesktopShellPreferences));
        Assert.AreEqual("""{"kind":"session-width","runningSessions":0,"busyTerminals":0,"sessionWidth":60,"sessionId":"session-1"}""",
            JsonSerializer.Serialize(new DesktopShellEvent("session-width", 0, SessionWidth: 60, SessionId: "session-1"), DesktopJsonContext.Default.DesktopShellEvent));
    }

    [TestMethod]
    public async Task FolderPick_WithoutAShell_IsUnavailable_AndItsTitleIsOneBoundedLine()
    {
        Assert.AreEqual(new DesktopShellPickFolderResponse("unavailable", null), await new DesktopShellService().PickFileAsync(new("Choose a zip", "Zip", "zip", null), CancellationToken.None));
        Assert.AreEqual(new DesktopShellPickFolderResponse("unavailable", null), await new DesktopShellService().PickFileAsync(new("Choose an image", "Image", null, null, ["png", "jpg", "webp"]), CancellationToken.None));
        var pickReqWire = JsonSerializer.Serialize(new DesktopShellPickFileRequest("Select image", "Image", "png", null, ["png", "jpg"]), DesktopJsonContext.Default.DesktopShellPickFileRequest);
        StringAssert.Contains(pickReqWire, "\"extensions\":[\"png\",\"jpg\"]");
        var response = await new DesktopShellService().PickFolderAsync(new("Add a project folder", null), CancellationToken.None);
        Assert.AreEqual(new DesktopShellPickFolderResponse("unavailable", null), response);
        var wire = JsonSerializer.Serialize(response, DesktopJsonContext.Default.DesktopShellPickFolderResponse);
        Assert.AreEqual("""{"status":"unavailable","path":null}""", wire);

        Assert.AreEqual("Add a project folder", DesktopShellService.Title("  Add a project folder\r\n"));
        Assert.AreEqual("Select a folder", DesktopShellService.Title(null));
        Assert.AreEqual("Select a folder", DesktopShellService.Title(" \t "));
        Assert.AreEqual(120, DesktopShellService.Title(new string('x', 400)).Length);
    }

    [TestMethod]
    public async Task FolderPick_ReturnsOnlyAnExistingFolderByItsFullPath()
    {
        var folder = Directory.CreateTempSubdirectory("codealta-folder-pick-").FullName;
        try
        {
            var file = Path.Combine(folder, "file.txt");
            await File.WriteAllTextAsync(file, "x");
            Assert.AreEqual(folder, DesktopFolderPicker.ExistingDirectory($"  {folder}  "));
            Assert.IsNull(DesktopFolderPicker.ExistingDirectory(file), "A file is not a folder.");
            Assert.IsNull(DesktopFolderPicker.ExistingDirectory(Path.Combine(folder, "missing")));
            Assert.IsNull(DesktopFolderPicker.ExistingDirectory("relative"));
            Assert.IsNull(DesktopFolderPicker.ExistingDirectory(null));
            Assert.IsNull(DesktopFolderPicker.ExistingDirectory(folder + "\0"));
            // The dialog may answer any folder of the machine, the one it shows first included, and no root twice.
            var roots = DesktopFolderPicker.Roots(folder);
            Assert.IsTrue(roots.Any(root => folder.StartsWith(root, StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual(roots.Count, roots.Select(static root => Path.TrimEndingDirectorySeparator(root).ToUpperInvariant()).Distinct().Count());
            Assert.AreEqual(roots.Count, DesktopFolderPicker.Roots(null).Count);

            // The answer of the system dialog, where NeoAstra shows it: a folder, a cancellation, or no dialog at all.
            var dialogs = new NeoFakeDialogs();
            dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Success([folder]));
            dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Canceled));
            dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Unsupported));
            dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Success([file]));
            dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Denied, "path_scope"));
            Assert.AreEqual(new DesktopFolderPick(DesktopFolderPickStatus.Ok, folder),
                await DesktopFolderPicker.ShowNeoAstraDialogAsync(null, dialogs, "Add a project folder", folder, CancellationToken.None));
            foreach (var expected in new[] { DesktopFolderPickStatus.Canceled, DesktopFolderPickStatus.Unavailable, DesktopFolderPickStatus.Failed, DesktopFolderPickStatus.Failed })
            {
                Assert.AreEqual(new DesktopFolderPick(expected),
                    await DesktopFolderPicker.ShowNeoAstraDialogAsync(null, dialogs, "Add a project folder", null, CancellationToken.None));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void ExitOption_AsksTheRunningInstance_AndStandsAloneOrWithDev()
    {
        static DesktopLaunchOptions? Parse(params string[] args)
            => DesktopCommandLine.TryParse(args, _ => false, _ => false, out var options, out _) ? options : null;

        Assert.IsTrue(Parse("--exit")!.ExitRunning);
        Assert.IsFalse(Parse("--exit")!.Developer);
        Assert.IsTrue(Parse("--dev", "--exit")!.ExitRunning);
        Assert.IsTrue(Parse("--dev", "--exit")!.Developer);
        Assert.IsTrue(Parse("--exit", "--dev")!.Developer);
        Assert.IsFalse(Parse()!.ExitRunning);
        Assert.IsNull(Parse("--exit", "--exit"));
        Assert.IsNull(Parse("--exit", "--data-root", "C:\\data"));
    }

    [TestMethod]
    public void RunningInstances_AreFoundPerProfile()
    {
        var normal = DesktopCommandLine.CreateDefaultOptions(developer: false);
        var developer = DesktopCommandLine.CreateDefaultOptions(developer: true);
        Assert.AreEqual(DesktopApplication.InstanceId(normal), DesktopApplication.InstanceId(DesktopCommandLine.CreateDefaultOptions(developer: false)));
        Assert.AreNotEqual(DesktopApplication.InstanceId(normal), DesktopApplication.InstanceId(developer));
        Assert.IsTrue(DesktopApplication.InstanceId(normal).StartsWith("org.codealta.desktop.", StringComparison.Ordinal));
        Assert.IsTrue(DesktopApplication.InstanceId(normal).Length <= 192);
    }

    [TestMethod]
    public void OnlyAGloballyInstalledTool_HasALauncher()
    {
        // The SDK installs a tool packed per runtime as a script on Windows and as a link elsewhere.
        Assert.AreEqual(@"C:\Users\me\.dotnet\tools\alta.cmd",
            DesktopIntegration.InstalledLauncher(@"C:\Users\me\.dotnet\tools\.store\codealta\1.2.3\codealta.win-x64\1.2.3\tools\net10.0\win-x64\", windows: true));
        Assert.AreEqual("/Users/me/.dotnet/tools/alta",
            DesktopIntegration.InstalledLauncher("/Users/me/.dotnet/tools/.store/codealta/1.2.3/codealta.osx-arm64/1.2.3/tools/net10.0/osx-arm64/", windows: false));
        // A build output, a local tool manifest's cache: nothing to add to the desktop.
        Assert.IsNull(DesktopIntegration.InstalledLauncher(@"C:\code\CodeAlta\src\CodeAlta\bin\Debug\net10.0\", windows: true));
        Assert.IsNull(DesktopIntegration.InstalledLauncher("/home/me/code/CodeAlta/src/CodeAlta/bin/Release/net10.0/", windows: false));
    }

    [TestMethod]
    public void BundleIcon_IsSaidToChangeOnlyWhenItsContentDoes()
    {
        var folder = Path.Combine(Path.GetTempPath(), "codealta-icon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var (source, target) = (Path.Combine(folder, "source.icns"), Path.Combine(folder, "target.icns"));
            File.WriteAllBytes(source, [1, 2, 3]);
            Assert.IsTrue(DesktopIntegration.Differs(source, target), "a bundle without an icon gets one");
            File.WriteAllBytes(target, [1, 2, 3]);
            // The first start of most versions writes the same icon again: the Dock has the right picture.
            Assert.IsFalse(DesktopIntegration.Differs(source, target));
            File.WriteAllBytes(target, [1, 2, 4]);
            Assert.IsTrue(DesktopIntegration.Differs(source, target));
            Assert.AreEqual(default, new DesktopIntegration.DesktopEntryChange(Added: false, IconChanged: false));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestMethod]
    public void NewEntry_IsAnnouncedToAnApplicationStartedFromATerminalOnly()
    {
        // The first start of the tool, from a terminal: the user is told where the application is now.
        Assert.IsTrue(DesktopIntegration.AnnouncesEntry(added: true, macOS: true, bundleIdentifier: null));
        Assert.IsTrue(DesktopIntegration.AnnouncesEntry(added: true, macOS: false, bundleIdentifier: null));
        // Started from the Dock or the Finder, as a bundle: the user has found it.
        Assert.IsFalse(DesktopIntegration.AnnouncesEntry(added: true, macOS: true, DesktopIntegration.MacBundleIdentifier));
        Assert.IsFalse(DesktopIntegration.AnnouncesEntry(added: false, macOS: true, bundleIdentifier: null));
        Assert.IsFalse(DesktopIntegration.AnnouncesEntry(added: false, macOS: false, bundleIdentifier: null));
    }

    [TestMethod]
    public void TrayIcon_IsNotAskedForByTheMacBundle()
    {
        // The menu bar refuses the icon of CodeAlta.app, whose process is the bundle's script become the tool,
        // and AppKit asks again every second: one of these requests froze the window. The Dock keeps it.
        Assert.IsFalse(DesktopShell.HasTrayIcon(macOS: true, DesktopIntegration.MacBundleIdentifier));
        // `alta` started from a terminal is taken as it is, and the other platforms have no bundle.
        Assert.IsTrue(DesktopShell.HasTrayIcon(macOS: true, bundleIdentifier: null));
        Assert.IsTrue(DesktopShell.HasTrayIcon(macOS: false, bundleIdentifier: null));
        Assert.IsTrue(DesktopShell.HasTrayIcon(macOS: false, DesktopIntegration.MacBundleIdentifier));
    }

    [TestMethod]
    public void MacBundleIcon_IsOpaqueUpToItsEdgesWhereTheSystemShapesIt()
    {
        Assert.AreEqual("alta.icns", DesktopIntegration.MacBundleIconFile(shapedBySystem: false));
        Assert.AreEqual("alta-full.icns", DesktopIntegration.MacBundleIconFile(shapedBySystem: true));

        // macOS 26 shrinks an icon onto a grey tile as soon as a pixel of its edges is not opaque: the pictures of
        // this family have no alpha channel at all. Each entry is a type, a length and a PNG, whose header names
        // its color type in its 26th byte: 2 is color without alpha.
        var family = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "alta-full.icns"));
        CollectionAssert.AreEqual("icns"u8.ToArray(), family[..4]);
        Assert.AreEqual(family.Length, (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(family.AsSpan(4)));
        var entries = 0;
        for (var at = 8; at < family.Length; entries++)
        {
            var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(family.AsSpan(at + 4));
            var picture = family.AsSpan(at + 8, length - 8);
            CollectionAssert.AreEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, picture[..4].ToArray());
            Assert.AreEqual(2, picture[25], System.Text.Encoding.ASCII.GetString(family, at, 4));
            Assert.IsFalse(picture.IndexOf("tRNS"u8) >= 0, "A transparency chunk makes pixels transparent without an alpha channel.");
            at += length;
        }
        Assert.AreEqual(5, entries);
    }

    [TestMethod]
    public void MacBundle_IsAScriptThatBecomesTheInstalledTool()
    {
        var plist = DesktopIntegration.MacInfoPlist("/Users/me/.dotnet <&>");
        StringAssert.Contains(plist, "<key>CFBundleExecutable</key><string>CodeAlta</string>");
        StringAssert.Contains(plist, "<key>CFBundleIdentifier</key><string>org.codealta.desktop</string>");
        StringAssert.Contains(plist, "<key>CFBundleIconFile</key><string>alta</string>");
        // The host of the bundle is given the .NET installation the tool runs on.
        StringAssert.Contains(plist, "<key>LSEnvironment</key><dict><key>DOTNET_ROOT</key><string>/Users/me/.dotnet &lt;&amp;&gt;</string></dict>");
        Assert.IsFalse(DesktopIntegration.MacInfoPlist(null).Contains("LSEnvironment", StringComparison.Ordinal));
        // No version: the bundle starts whichever is installed, and stays the same, signature included, across updates.
        Assert.IsFalse(plist.Contains("CFBundleShortVersionString", StringComparison.Ordinal));
        Assert.IsFalse(plist.Contains("CFBundleVersion", StringComparison.Ordinal));
        Assert.IsTrue(plist.StartsWith("<?xml", StringComparison.Ordinal));
        Assert.IsFalse(plist.Contains('\r'));
        // The Local Network prompt Fleet meets (servers and nodes on the LAN) says why; CodeAlta browses no Bonjour service.
        StringAssert.Contains(plist, "<key>NSLocalNetworkUsageDescription</key><string>CodeAlta connects to your Fleet servers and machines on the local network");
        Assert.IsFalse(plist.Contains("NSBonjourServices", StringComparison.Ordinal));
        // A property list is XML: it must parse.
        _ = System.Xml.Linq.XDocument.Parse(plist);

        var script = DesktopIntegration.MacLauncherScript("/Users/o'brien/.dotnet/tools/alta", "/usr/local/share/dotnet");
        Assert.IsTrue(script.StartsWith("#!/bin/sh\n", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains('\r'));
        // The path is one shell word whatever it contains.
        StringAssert.Contains(script, "TOOL='/Users/o'\\''brien/.dotnet/tools/alta'\n");
        StringAssert.Contains(script, "export DOTNET_ROOT='/usr/local/share/dotnet'");
        // The tool replaces the script (exec), through the login shell for the user's PATH.
        StringAssert.Contains(script, "exec \"$SHELL\" -l -c 'exec \"$0\" \"$@\"' \"$TOOL\" \"$@\"");
        Assert.IsTrue(script.EndsWith("exec \"$TOOL\" \"$@\"\n", StringComparison.Ordinal));
        Assert.IsFalse(DesktopIntegration.MacLauncherScript("/Users/me/.dotnet/tools/alta", null).Contains("DOTNET_ROOT", StringComparison.Ordinal));
    }

    [TestMethod]
    public void LinuxEntry_StartsTheInstalledTool()
    {
        var entry = DesktopIntegration.LinuxDesktopEntry("/home/me/.dotnet/tools/alta", "/home/me/.local/share/CodeAlta/desktop/integration/alta.png", null);
        Assert.IsTrue(entry.StartsWith("[Desktop Entry]\nType=Application\nName=CodeAlta\n", StringComparison.Ordinal));
        StringAssert.Contains(entry, "Exec=\"/home/me/.dotnet/tools/alta\"\n");
        StringAssert.Contains(entry, "Icon=/home/me/.local/share/CodeAlta/desktop/integration/alta.png\n");
        StringAssert.Contains(entry, "Terminal=false\n");
        // The window's identifier is the entry's file name: the dock finds the icon by it.
        StringAssert.Contains(entry, "StartupWMClass=" + DesktopIntegration.LinuxApplicationId + "\n");
        Assert.IsFalse(DesktopIntegration.LinuxDesktopEntry("/home/me/.dotnet/tools/alta", null, null).Contains("Icon=", StringComparison.Ordinal));
        // A .NET of the user (~/.dotnet, where the install script puts it) is not found by the tool in a desktop session: the entry names it.
        StringAssert.Contains(DesktopIntegration.LinuxDesktopEntry("/home/me/.dotnet/tools/alta", null, "/home/me/.dotnet"),
            "Exec=env \"DOTNET_ROOT=/home/me/.dotnet\" \"/home/me/.dotnet/tools/alta\"\n");
        // Characters the entry's syntax reserves are escaped.
        Assert.AreEqual("\"/home/a b/50%%/\\\\$x/alta\"", DesktopIntegration.DesktopEntryArgument("/home/a b/50%/$x/alta"));
    }

    [TestMethod]
    public void LinuxEntryPath_IsNamedByTheIdentifierOfTheWindow()
    {
        // The dock finds the icon of a window by its identifier: it is the file name of the entry.
        var applications = Path.Combine("applications", DesktopIntegration.LinuxApplicationId + ".desktop");
        Assert.AreEqual(Path.Combine("/home/me", ".local", "share", applications), DesktopIntegration.LinuxEntryPath("/home/me", null));
        Assert.AreEqual(Path.Combine("/home/me", ".local", "share", applications), DesktopIntegration.LinuxEntryPath("/home/me", "relative/data"));
        var data = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "xdg-data"));
        Assert.AreEqual(Path.Combine(data, applications), DesktopIntegration.LinuxEntryPath("/home/me", data));
    }

    [TestMethod]
    public void InstallationTooDeepForWindows_IsSaidInPlainWords()
    {
        // A usual global tool installation is far from the limit.
        var usual = @"C:\Users\me\.dotnet\tools\.store\codealta\1.2.3\codealta\1.2.3\tools\net10.0\any\assets";
        var files = new[] { "index.html", "splash.js", "assets/index-hIHksSFA.js" };
        var longest = DesktopAssetPaths.Longest(usual, files);
        Assert.IsTrue(longest.EndsWith(Path.Combine("assets", "index-hIHksSFA.js"), StringComparison.Ordinal));
        Assert.IsNull(DesktopAssetPaths.Problem(usual, longest));

        // One character short of the limit still works; at the limit Windows refuses the path.
        var root = @"C:\" + new string('d', DesktopAssetPaths.WindowsLimit - 5 - "index.html".Length);
        Assert.AreEqual(DesktopAssetPaths.WindowsLimit - 1, DesktopAssetPaths.Longest(root, ["index.html"]).Length);
        Assert.IsNull(DesktopAssetPaths.Problem(root, DesktopAssetPaths.Longest(root, ["index.html"])));
        var tooLong = DesktopAssetPaths.Longest(root, ["splash.html"]);
        Assert.AreEqual(DesktopAssetPaths.WindowsLimit, tooLong.Length);
        var problem = DesktopAssetPaths.Problem(root, tooLong);
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, root);
        StringAssert.Contains(problem, "260 characters");
        StringAssert.Contains(problem, "shorter path");
        Assert.AreEqual(string.Empty, DesktopAssetPaths.Longest(root, []));
    }

    [TestMethod]
    public void WindowsEntry_StartsTheExecutableAndTheOthersTheLauncher()
    {
        // The launcher of Windows is a script: a shortcut to it would show a console window.
        Assert.AreEqual(@"C:\Users\me\.dotnet\tools\.store\codealta\1.2.3\codealta.win-x64\1.2.3\tools\net10.0\win-x64\alta.exe",
            DesktopIntegration.EntryStart(@"C:\Users\me\.dotnet\tools\alta.cmd",
                @"C:\Users\me\.dotnet\tools\.store\codealta\1.2.3\codealta.win-x64\1.2.3\tools\net10.0\win-x64\", windows: true));
        Assert.AreEqual("/Users/me/.dotnet/tools/alta",
            DesktopIntegration.EntryStart("/Users/me/.dotnet/tools/alta", "/Users/me/.dotnet/tools/.store/codealta/1.2.3/codealta.osx-arm64/1.2.3/tools/net10.0/osx-arm64/", windows: false));
        // A pin on the taskbar is a copy of the shortcut, which is refreshed with it.
        Assert.AreEqual(@"C:\Users\me\AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\CodeAlta.lnk",
            DesktopIntegration.WindowsTaskbarPin(@"C:\Users\me\AppData\Roaming"));
    }

    [TestMethod]
    public void WindowsShortcut_IsWrittenForTheLauncher()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Start Menu shortcut is a Windows file.");
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "codealta-shortcut-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var launcher = Path.Combine(root, "tools", "alta.exe");
            var shortcut = Path.Combine(root, "menu", "CodeAlta.lnk");
            DesktopIntegration.WriteWindowsShortcut(shortcut, launcher, icon: null);
            var bytes = File.ReadAllBytes(shortcut);
            Assert.IsTrue(bytes.Length > 100);
            // A shell link starts with its header size and class identifier, and names its target and identity.
            Assert.AreEqual(0x4C, bytes[0]);
            Assert.IsTrue(Holds(bytes, "alta.exe"), "the target");
            Assert.IsTrue(Holds(bytes, DesktopIntegration.WindowsAppId), "the application identity");
        }
        finally { DeleteFolder(root); }
    }

    // The shell (an indexer, a scanner) opens a shortcut just written for a moment: the folder of the test is deleted once it
    // lets it go, and a temporary folder is left behind rather than failing a test that passed.
    private static void DeleteFolder(string folder)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 40) return;
                Thread.Sleep(50);
            }
        }
    }

    // Text in a shell link is stored in either width, at any offset.
    private static bool Holds(byte[] bytes, string text)
        => bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0 || bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;
}
