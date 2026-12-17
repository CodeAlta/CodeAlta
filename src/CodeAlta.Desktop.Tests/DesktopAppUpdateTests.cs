using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;
using NuGet.Versioning;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopAppUpdateTests
{
    [TestMethod]
    public async Task NewerVersion_ComesWithTheCommandAndTheReleaseNotes()
    {
        var checks = 0;
        var opened = new List<string>();
        await using var service = new AppUpdateService("1.2.0+abc123", (package, current, prerelease, _) =>
        {
            checks++;
            Assert.AreEqual("CodeAlta", package);
            Assert.AreEqual("1.2.0", current.ToNormalizedString());
            Assert.IsFalse(prerelease, "a release looks for releases only");
            return Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse("1.3.0"), true, true, prerelease));
        }, address => { opened.Add(address); return true; });

        service.Start();
        var update = await service.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual("available", update.Status);
        Assert.AreEqual("1.2.0", update.CurrentVersion);
        Assert.AreEqual("1.3.0", update.LatestVersion);
        Assert.AreEqual("dotnet tool update -g CodeAlta", update.Command);
        Assert.AreEqual("https://github.com/CodeAlta/CodeAlta/releases/tag/1.3.0", update.ReleaseNotes);

        // The page opens the notes through the host, which opens its own address and no other.
        Assert.AreEqual("ok", (await service.OpenReleaseNotesAsync(new(), CancellationToken.None)).Status);
        CollectionAssert.AreEqual(new[] { "https://github.com/CodeAlta/CodeAlta/releases/tag/1.3.0" }, opened);
        // One look at nuget.org for a while, however often the page asks.
        _ = await service.CheckAsync(new(), CancellationToken.None);
        _ = await service.CheckAsync(new(Refresh: true), CancellationToken.None);
        Assert.AreEqual(1, checks);
    }

    [TestMethod]
    public async Task RuntimeBeforeMinimum_OnMacOS_IsToBeUpdated_FromItsDownloadPage()
    {
        var opened = new List<string>();
        AppUpdateService Service(string runtime, bool macOS) => new("1.2.0", (package, current, prerelease, _) =>
            Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, current, true, false, prerelease)), address => { opened.Add(address); return true; })
            { Runtime = Version.Parse(runtime), MacOS = macOS, RuntimeDescription = "", RuntimeDirectory = null, DotnetRoot = null, Executable = null };

        await using var outdated = Service("10.0.15", macOS: true);
        Assert.AreEqual(new AppRuntimeResponse("outdated", "10.0.15", "11.0.0"), outdated.RuntimeStatus(new()));
        Assert.AreEqual("ok", outdated.OpenRuntimeDownload(new()).Status);
        CollectionAssert.AreEqual(new[] { "https://dotnet.microsoft.com/en-us/download/dotnet/11.0" }, opened);

        foreach (var (runtime, macOS) in new[] { ("11.0.0", true), ("11.0.1", true), ("12.0.0", true), ("10.0.15", false) })
        {
            await using var service = Service(runtime, macOS);
            Assert.AreEqual("current", service.RuntimeStatus(new()).Status, $"{runtime} on macOS: {macOS}");
        }
        // The version as Environment.Version gives it, with a revision.
        await using var revised = Service("11.0.0.0", macOS: true);
        Assert.AreEqual(new AppRuntimeResponse("current", "11.0.0", "11.0.0"), revised.RuntimeStatus(new()));
    }

    [TestMethod]
    public async Task RuntimeStatus_SaysWhereTheRuntimeItsInstallationAndTheProgramAre()
    {
        // What the About page shows: the runtime this process runs on, the .NET installation it comes from, and the program.
        await using var running = new AppUpdateService("1.2.0");
        var status = running.RuntimeStatus(new());
        Assert.AreEqual(Environment.Version.ToString(3), status.Version);
        // The version as the runtime names itself: the one of a preview says so.
        Assert.AreEqual(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, ".NET " + status.FullVersion);
        Assert.IsNotNull(status.Directory);
        Assert.IsTrue(File.Exists(Path.Combine(status.Directory, Path.GetFileName(typeof(object).Assembly.Location))), status.Directory);
        Assert.AreEqual(Environment.ProcessPath, status.Executable);
        // The tests run on the shared runtime of a .NET installation: the folder that holds `shared/Microsoft.NETCore.App/<version>`.
        Assert.IsNotNull(status.DotnetRoot, status.Directory);
        Assert.AreEqual(Path.GetFullPath(status.Directory), Path.GetFullPath(Path.Combine(status.DotnetRoot, "shared", "Microsoft.NETCore.App", Path.GetFileName(status.Directory))));
        Assert.IsTrue(File.Exists(Path.Combine(status.DotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")), status.DotnetRoot);

        // A window without an installed application behind it runs on a runtime all the same.
        await using var unavailable = new AppUpdateService();
        Assert.AreEqual(status, unavailable.RuntimeStatus(new()));

        await using var chosen = new AppUpdateService("1.2.0")
        {
            Runtime = new(11, 0, 0), RuntimeDescription = ".NET 11.0.0-rc.1.25451.107", MacOS = false,
            RuntimeDirectory = "/opt/dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107", DotnetRoot = "/opt/dotnet", Executable = "/home/me/.dotnet/tools/alta",
        };
        Assert.AreEqual(new AppRuntimeResponse("current", "11.0.0", "11.0.0")
        {
            FullVersion = "11.0.0-rc.1.25451.107", Directory = "/opt/dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107", DotnetRoot = "/opt/dotnet",
            Executable = "/home/me/.dotnet/tools/alta",
        }, chosen.RuntimeStatus(new()));
    }

    [TestMethod]
    public void DotnetInstallation_IsTheOneTheRuntimeFolderIsTheSharedRuntimeOf()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-root");
        Assert.AreEqual(root, DesktopIntegration.DotnetRootOf(Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.2")));
        Assert.AreEqual(root, DesktopIntegration.DotnetRootOf(Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.2") + Path.DirectorySeparatorChar));
        // A program that carries its own runtime runs on no installation, also when it lies three folders deep in one.
        Assert.IsNull(DesktopIntegration.DotnetRootOf(Path.Combine(root, "apps", "codealta", "current")));
        Assert.IsNull(DesktopIntegration.DotnetRootOf(Path.Combine(root, "shared", "Microsoft.AspNetCore.App", "11.0.2")));
        Assert.IsNull(DesktopIntegration.DotnetRootOf(Path.Combine(root, "private", "Microsoft.NETCore.App", "11.0.2")));
        // A single file has no folder of its runtime.
        Assert.IsNull(DesktopIntegration.DotnetRootOf(null));
        Assert.IsNull(DesktopIntegration.DotnetRootOf(""));
    }

    [TestMethod]
    public async Task ApplicationThatKeepsRunning_ChecksAgainAsTimePasses()
    {
        // 1.2.0 is published while a 1.1.1 started the evening before is still running.
        var time = new ManualTime();
        var published = "1.1.1";
        var checks = 0;
        await using var service = new AppUpdateService("1.1.1", (package, current, prerelease, _) =>
        {
            checks++;
            var latest = NuGetVersion.Parse(published);
            return Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, latest, true, latest > current, prerelease));
        }, _ => true) { Time = time };

        Assert.AreEqual("latest", (await service.CheckAsync(new(), CancellationToken.None)).Status);
        published = "1.2.0";
        time.Advance(AppUpdateService.Period - TimeSpan.FromSeconds(1));
        Assert.AreEqual("latest", (await service.CheckAsync(new(), CancellationToken.None)).Status, "the page asks often: nuget.org is not asked each time");
        Assert.AreEqual(1, checks);
        time.Advance(TimeSpan.FromSeconds(1));
        var update = await service.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual(("available", "1.2.0", 2), (update.Status, update.LatestVersion, checks));

        // The About page asks for a check that is not hours old, and still not for one of a moment ago.
        published = "1.3.0";
        Assert.AreEqual("1.2.0", (await service.CheckAsync(new(Refresh: true), CancellationToken.None)).LatestVersion);
        time.Advance(AppUpdateService.MinimumAge);
        Assert.AreEqual("1.2.0", (await service.CheckAsync(new(), CancellationToken.None)).LatestVersion);
        Assert.AreEqual("1.3.0", (await service.CheckAsync(new(Refresh: true), CancellationToken.None)).LatestVersion);
        Assert.AreEqual(3, checks);

        // What the page was told is what is installed or opened: neither asks nuget.org again, however old the check.
        time.Advance(AppUpdateService.Period + AppUpdateService.Period);
        Assert.AreEqual("ok", (await service.OpenReleaseNotesAsync(new(), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await service.InstallAsync(new(), CancellationToken.None)).Status, "not an installed tool");
        Assert.AreEqual(3, checks);
    }

    [TestMethod]
    public void BackgroundChecks_AreTenMinutesApart()
        => Assert.AreEqual(TimeSpan.FromMinutes(10), AppUpdateService.Period);

    [TestMethod]
    public async Task HiddenWindow_ChecksWithoutThePage_AndAboutMovesTheNextCheck()
    {
        var time = new ManualTime();
        var checks = 0;
        var background = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new AppUpdateService("1.2.0", (package, current, prerelease, _) =>
        {
            if (Interlocked.Increment(ref checks) == 2) background.SetResult();
            return Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse("1.3.0"), true, true, prerelease));
        }, _ => false) { Time = time };
        service.Start();
        service.Start();
        await service.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual(1, time.ActiveTimers, "starting twice must not create two schedules");
        time.Advance(AppUpdateService.Period - TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, checks);
        time.FireEarly();
        Assert.AreEqual(AppUpdateService.Period.Ticks, time.NextCheckAt, "an early timer callback must not postpone the check by another ten minutes");
        time.Advance(TimeSpan.FromSeconds(1));
        // No request from the page: the timer alone starts the next check.
        await background.Task.WithinAsync(TestTime.Seconds(5));
        await service.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual(2, checks);
        time.Advance(AppUpdateService.MinimumAge);
        await service.CheckAsync(new(Refresh: true), CancellationToken.None);
        Assert.AreEqual(3, checks);
        Assert.AreEqual(time.GetTimestamp() + AppUpdateService.Period.Ticks, time.NextCheckAt);
        await service.DisposeAsync();
        Assert.AreEqual(0, time.ActiveTimers);
        time.Advance(AppUpdateService.Period);
        Assert.AreEqual(3, checks);
    }

    [TestMethod]
    public async Task StartupAboutAndTimer_ShareTheCheck_AndShutdownCancelsAndJoinsIt()
    {
        var time = new ManualTime();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var service = new AppUpdateService("1.2.0", async (package, current, prerelease, token) =>
        {
            Interlocked.Increment(ref checks);
            using var registration = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult(token);
            // Model a request that needs to finish cleanup even after cancellation.
            await release.Task;
            return new(package, current, NuGetVersion.Parse("1.3.0"), true, true, prerelease);
        }, _ => false) { Time = time };
        Task<AppUpdateResponse>? page = null;
        Task<AppUpdateResponse>? about = null;
        try
        {
            service.Start();
            var token = await entered.Task.WithinAsync(TestTime.Seconds(5));
            page = service.CheckAsync(new(), CancellationToken.None);
            time.Advance(AppUpdateService.Period);
            about = service.CheckAsync(new(Refresh: true), CancellationToken.None);
            time.Advance(AppUpdateService.Period);
            using var abandoned = new CancellationTokenSource();
            abandoned.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.CheckAsync(new(), abandoned.Token));
            Assert.IsFalse(token.IsCancellationRequested, "a page going away does not cancel the application's check");
            Assert.AreEqual(1, checks, "startup, About, periodic ticks and page reload share one network check");
            var disposing = service.DisposeAsync().AsTask();
            Assert.AreSame(disposing, service.DisposeAsync().AsTask());
            await canceled.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(disposing.IsCompleted, "shutdown waits for the actual request, not only its cancellation");
            Assert.Throws<ObjectDisposedException>(service.Start);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.CheckAsync(new(), CancellationToken.None));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(service.DisposeAsync().AsTask(), page ?? Task.CompletedTask, about ?? Task.CompletedTask).WithinAsync(TestTime.Seconds(5));
        }
        Assert.AreEqual(0, time.ActiveTimers);
        time.Advance(AppUpdateService.Period);
        Assert.AreEqual(1, checks);
    }

    [TestMethod]
    public async Task FailedRefresh_KeepsTheKnownUpdate_AndRetriesAfterFiveMinutes()
    {
        var time = new ManualTime();
        var checks = 0;
        await using var service = new AppUpdateService("1.2.0", (package, current, prerelease, _) =>
        {
            if (++checks == 2) throw new HttpRequestException("temporarily offline");
            return Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse(checks == 1 ? "1.3.0" : "1.4.0"), true, true, prerelease));
        }, _ => true) { Time = time };
        var known = await service.CheckAsync(new(), CancellationToken.None);
        time.Advance(AppUpdateService.Period);
        Assert.AreEqual(known, await service.CheckAsync(new(), CancellationToken.None), "a network failure must not remove the version or its actions");
        time.Advance(AppUpdateService.MinimumAge);
        Assert.AreEqual("1.4.0", (await service.CheckAsync(new(), CancellationToken.None)).LatestVersion);
        Assert.AreEqual(3, checks);
    }

    [TestMethod]
    public async Task FailedCheck_IsMadeAgainSoon_AndABuildWithoutVersionNever()
    {
        var time = new ManualTime();
        var online = false;
        var checks = 0;
        await using var service = new AppUpdateService("1.2.0", (package, current, prerelease, _) =>
        {
            checks++;
            return online ? Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse("1.3.0"), true, true, prerelease))
                : throw new HttpRequestException("no network");
        }, _ => true) { Time = time };
        Assert.AreEqual("failed", (await service.CheckAsync(new(), CancellationToken.None)).Status);
        online = true;
        Assert.AreEqual("failed", (await service.CheckAsync(new(), CancellationToken.None)).Status);
        time.Advance(AppUpdateService.MinimumAge);
        Assert.AreEqual(("available", 2), ((await service.CheckAsync(new(), CancellationToken.None)).Status, checks));

        // A build of the checkout, and an instance on explicit roots, ask nothing however long they run.
        await using var development = new AppUpdateService("development", (_, _, _, _) => throw new InvalidOperationException("not asked"), _ => true) { Time = time };
        await using var absent = new AppUpdateService { Time = time };
        foreach (var quiet in new[] { development, absent })
        {
            quiet.Start();
            Assert.AreEqual("unavailable", (await quiet.CheckAsync(new(), CancellationToken.None)).Status);
            time.Advance(AppUpdateService.Period + AppUpdateService.Period);
            Assert.AreEqual("unavailable", (await quiet.CheckAsync(new(Refresh: true), CancellationToken.None)).Status);
        }
        Assert.AreEqual(0, time.ActiveTimers, "unpublished builds and explicit roots need no background timer");
    }

    // A clock the test moves: the age of a check is elapsed time, not the time of day.
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        private readonly List<ManualTimer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public int ActiveTimers => _timers.Count(timer => !timer.Disposed);
        public long NextCheckAt => _timers.Single(timer => !timer.Disposed).DueAt;
        public void FireEarly() => _timers.Single(timer => !timer.Disposed).Tick(force: true);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }
        public void Advance(TimeSpan by)
        {
            Interlocked.Add(ref _ticks, by.Ticks);
            foreach (var timer in _timers) timer.Tick();
        }

        private sealed class ManualTimer(ManualTime clock, TimerCallback callback, object? state) : ITimer
        {
            private readonly Lock _gate = new();
            private long _dueAt;
            private long _period;
            private bool _disposed;
            public bool Disposed { get { lock (_gate) return _disposed; } }
            public long DueAt { get { lock (_gate) return _dueAt; } }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_gate)
                {
                    if (_disposed) return false;
                    _dueAt = clock.GetTimestamp() + dueTime.Ticks;
                    _period = period.Ticks;
                    return true;
                }
            }
            public void Tick(bool force = false)
            {
                lock (_gate)
                {
                    if (_disposed || (!force && clock.GetTimestamp() < _dueAt)) return;
                    _dueAt = clock.GetTimestamp() + _period;
                }
                callback(state);
            }
            public void Dispose() { lock (_gate) _disposed = true; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [TestMethod]
    public async Task Prerelease_LooksForPrereleases_AndUpdatesToOne()
    {
        await using var service = new AppUpdateService("1.3.0-alpha.2", (package, current, prerelease, _) =>
        {
            Assert.IsTrue(prerelease);
            return Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse("1.3.0-alpha.5"), true, true, prerelease));
        }, _ => true);
        var update = await service.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual("available", update.Status);
        Assert.AreEqual("dotnet tool update -g CodeAlta --prerelease", update.Command);
    }

    [TestMethod]
    public async Task NothingNewer_UnpublishedOrUnreachable_OffersNoCommand()
    {
        var opened = 0;
        static Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>> Returns(NuGetVersion? latest, bool found, bool newer)
            => (package, current, prerelease, _) => Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, latest, found, newer, prerelease));

        await using var latest = new AppUpdateService("1.3.0", Returns(NuGetVersion.Parse("1.3.0"), found: true, newer: false), _ => { opened++; return true; });
        var same = await latest.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual("latest", same.Status);
        Assert.IsNull(same.Command);
        Assert.AreEqual("unavailable", (await latest.OpenReleaseNotesAsync(new(), CancellationToken.None)).Status);

        await using var unpublished = new AppUpdateService("1.3.0", Returns(null, found: false, newer: false), _ => true);
        Assert.AreEqual("not_found", (await unpublished.CheckAsync(new(), CancellationToken.None)).Status);

        await using var offline = new AppUpdateService("1.3.0", (_, _, _, _) => throw new HttpRequestException("no network"), _ => true);
        var failed = await offline.CheckAsync(new(), CancellationToken.None);
        Assert.AreEqual("failed", failed.Status);
        Assert.AreEqual("1.3.0", failed.CurrentVersion);

        // A build that is not a published version has nothing to compare, and does not ask nuget.org.
        await using var development = new AppUpdateService("development", (_, _, _, _) => throw new InvalidOperationException("not asked"), _ => true);
        Assert.AreEqual("unavailable", (await development.CheckAsync(new(), CancellationToken.None)).Status);
        await using var absent = new AppUpdateService();
        Assert.AreEqual("unavailable", (await absent.CheckAsync(new(), CancellationToken.None)).Status);
        Assert.AreEqual(0, opened);
    }

    [TestMethod]
    public async Task InstalledTool_UpdatesItselfAndRestarts_OnlyWhenThereIsSomethingNewer()
    {
        static Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>> Latest(string version, bool newer)
            => (package, current, prerelease, _) => Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse(version), true, newer, prerelease));

        var installs = new List<bool>();
        var canceled = 0;
        await using var service = new AppUpdateService("1.2.0", Latest("1.3.0-beta.1", newer: true), _ => true)
        {
            Install = prerelease => { installs.Add(prerelease); return installs.Count == 1; }, CancelInstall = () => canceled++, Installed = "ok",
        };
        var update = await service.CheckAsync(new(), CancellationToken.None);
        Assert.IsTrue(update.CanInstall);
        Assert.AreEqual("ok", update.Installed, "how the previous run's update went");
        // The helper is started for the kind of version that is newer; a helper that does not start says so.
        Assert.AreEqual("started", (await service.InstallAsync(new(), CancellationToken.None)).Status);
        Assert.AreEqual("failed", (await service.InstallAsync(new(), CancellationToken.None)).Status);
        CollectionAssert.AreEqual(new[] { true, true }, installs);
        Assert.AreEqual("ok", service.CancelInstallation(new()).Status);
        Assert.AreEqual(1, canceled);

        // Nothing newer, or not an installed tool: there is nothing to install.
        await using var current = new AppUpdateService("1.3.0", Latest("1.3.0", newer: false), _ => true) { Install = _ => throw new InvalidOperationException("not asked") };
        Assert.IsFalse((await current.CheckAsync(new(), CancellationToken.None)).CanInstall);
        Assert.AreEqual("unavailable", (await current.InstallAsync(new(), CancellationToken.None)).Status);
        await using var build = new AppUpdateService("1.2.0", Latest("1.3.0", newer: true), _ => true);
        Assert.IsFalse((await build.CheckAsync(new(), CancellationToken.None)).CanInstall);
        Assert.AreEqual("unavailable", (await build.InstallAsync(new(), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", build.CancelInstallation(new()).Status);
    }

    [TestMethod]
    public void UpdateHelper_WaitsForTheApplication_Updates_AndStartsItAgain()
    {
        string[] arguments = ["tool", "update", "-g", "CodeAlta", "--prerelease"];
        var windows = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsScript(4242, @"C:\Program Files\dotnet\dotnet.exe", arguments,
            @"C:\Users\a 100%\update.log", @"C:\data\result.txt", @"C:\data\cancel", @"C:\Users\me\.dotnet\tools\alta.cmd");
        var lines = windows.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        // It waits while the process exists, stops when the update was called off, and gives up in the end.
        CollectionAssert.Contains(lines, "tasklist /FI \"PID eq 4242\" /NH 2>nul | find \" 4242 \" >nul");
        CollectionAssert.Contains(lines, "if exist \"C:\\data\\cancel\" exit /b 3");
        Assert.IsTrue(lines.Any(line => line.StartsWith("if %tries% geq ", StringComparison.Ordinal) && line.EndsWith(" exit /b 2", StringComparison.Ordinal)));
        // Then the SDK's own update, its outcome on record, and the application again. A percent sign in a path is kept.
        CollectionAssert.Contains(lines, "\"C:\\Program Files\\dotnet\\dotnet.exe\" tool update -g CodeAlta --prerelease > \"C:\\Users\\a 100%%\\update.log\" 2>&1");
        CollectionAssert.Contains(lines, "> \"C:\\data\\result.txt\" echo %errorlevel%");
        // The launcher is the SDK's script: the helper becomes it, in its own console that has no window.
        Assert.AreEqual("\"C:\\Users\\me\\.dotnet\\tools\\alta.cmd\"", lines[^1]);
        Assert.IsTrue(Array.IndexOf(lines, ":update") < Array.FindIndex(lines, line => line.Contains("tool update", StringComparison.Ordinal)));

        var unix = CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(4242, "/usr/local/share/dotnet/dotnet", arguments,
            "/Users/o'b/update.log", "/data/result.txt", "/data/cancel", "/Users/me/.dotnet/tools/alta", "/Users/me/Applications/CodeAlta.app",
            "/data/integration/app", macOS: true);
        Assert.IsTrue(unix.StartsWith("#!/bin/sh\n", StringComparison.Ordinal));
        Assert.IsFalse(unix.Contains('\r'));
        StringAssert.Contains(unix, "while kill -0 4242 2>/dev/null; do\n");
        StringAssert.Contains(unix, "[ -e '/data/cancel' ] && exit 3\n");
        StringAssert.Contains(unix, "'/usr/local/share/dotnet/dotnet' 'tool' 'update' '-g' 'CodeAlta' '--prerelease' > '/Users/o'\\''b/update.log' 2>&1\n");
        StringAssert.Contains(unix, "echo $? > '/data/result.txt'\n");
        // macOS starts the bundle, which keeps its icon in the Dock; elsewhere the launcher.
        // A bundle that does not open leaves the launcher: an update never ends with nothing started.
        // The bundle starts the version its link names: the link is pointed at the folder of the launcher's target,
        // and a link that names no application leaves the launcher.
        StringAssert.Contains(unix, "if [ -L '/data/integration/app' ] && target=$(/usr/bin/readlink '/Users/me/.dotnet/tools/alta'); then\n"
            + "  case \"$target\" in /*) ;; *) target='/Users/me/.dotnet/tools'/\"$target\" ;; esac\n"
            + "  next='/data/integration/app'.update.$$\n"
            + "  if /bin/ln -sh \"$(/usr/bin/dirname \"$target\")\" \"$next\"; then\n"
            + "    /bin/mv -fh \"$next\" '/data/integration/app' || /bin/rm -f \"$next\"\n  fi\nfi\n");
        StringAssert.Contains(unix, "if [ -d '/Users/me/Applications/CodeAlta.app' ] && { [ ! -L '/data/integration/app' ] || [ -e '/data/integration/app/alta.dll' ]; }"
            + " && /usr/bin/open '/Users/me/Applications/CodeAlta.app'; then exit 0; fi\n");
        Assert.IsTrue(unix.IndexOf("echo $? > ", StringComparison.Ordinal) < unix.IndexOf("/bin/ln -sh", StringComparison.Ordinal));
        // On macOS the script is an application of its own, which ends what it started when it exits: it becomes the launcher.
        Assert.IsTrue(unix.EndsWith("\nexec '/Users/me/.dotnet/tools/alta' >/dev/null 2>&1\n", StringComparison.Ordinal));
        Assert.IsFalse(unix.Contains("nohup", StringComparison.Ordinal));
        var linux = CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(1, "/d", arguments, "/l", "/r", "/c", "/alta", null, null, macOS: false);
        Assert.IsFalse(linux.Contains("/usr/bin/open", StringComparison.Ordinal));
        Assert.IsFalse(linux.Contains("readlink", StringComparison.Ordinal));
        Assert.IsTrue(linux.EndsWith("\nnohup '/alta' >/dev/null 2>&1 &\n", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UpdateHelper_StartsASeparateProfileAgainOnItsProfile_AsANewInstanceOfTheBundle()
    {
        string[] arguments = ["tool", "update", "-g", "CodeAlta"];
        string[] relaunch = ["--profile", "/Volumes/work/o'b profile"];
        var unix = CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(4242, "/d", arguments, "/l", "/r", "/c", "/Users/me/.dotnet/tools/alta",
            "/Users/me/Applications/CodeAlta.app", "/Users/me/Library/Application Support/CodeAlta/desktop/integration/app", macOS: true, relaunch);
        // The instance of the bundle on ~/.alta may run: open would only bring it to the front.
        StringAssert.Contains(unix, " && /usr/bin/open -n '/Users/me/Applications/CodeAlta.app' --args '--profile' '/Volumes/work/o'\\''b profile'; then exit 0; fi\n");
        Assert.IsTrue(unix.EndsWith("\nexec '/Users/me/.dotnet/tools/alta' '--profile' '/Volumes/work/o'\\''b profile' >/dev/null 2>&1\n", StringComparison.Ordinal));
        // The link of the bundle is the one of the computer, beside the data of the normal instance.
        StringAssert.Contains(unix, "/bin/mv -fh \"$next\" '/Users/me/Library/Application Support/CodeAlta/desktop/integration/app' || /bin/rm -f \"$next\"\n");
        var linux = CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(1, "/d", arguments, "/l", "/r", "/c", "/alta", null, null, macOS: false, relaunch);
        Assert.IsTrue(linux.EndsWith("\nnohup '/alta' '--profile' '/Volumes/work/o'\\''b profile' >/dev/null 2>&1 &\n", StringComparison.Ordinal));
        var windows = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsScript(4242, @"C:\dotnet.exe", arguments, @"C:\l", @"C:\r", @"C:\c",
            @"C:\Users\me\.dotnet\tools\alta.cmd", [@"--profile", @"D:\100% work"]);
        Assert.AreEqual("\"C:\\Users\\me\\.dotnet\\tools\\alta.cmd\" \"--profile\" \"D:\\100%% work\"", windows.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[^1]);
        // The root of a drive or of a share ends with a backslash, which would escape the closing quote for the application.
        foreach (var (root, quoted) in new[] { (@"D:\", @"""D:\\"""), (@"\\server\share\", @"""\\server\share\\"""), (@"\\server\share", @"""\\server\share""") })
        {
            var line = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsScript(1, @"C:\d.exe", arguments, @"C:\l", @"C:\r", @"C:\c", @"C:\alta.cmd", ["--profile", root])
                .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[^1];
            Assert.AreEqual(@"""C:\alta.cmd"" ""--profile"" " + quoted, line, root);
            Assert.AreEqual(root, CommandLineArguments(line[(line.IndexOf("\"--profile\" ", StringComparison.Ordinal) + 12)..]).Single(), "as the application reads it");
        }

        // ~/.alta is started as before: no argument, the bundle opened as it was.
        Assert.AreEqual(CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(1, "/d", arguments, "/l", "/r", "/c", "/alta", "/b.app", "/app", macOS: true),
            CodeAlta.Desktop.DesktopUpdateInstaller.UnixScript(1, "/d", arguments, "/l", "/r", "/c", "/alta", "/b.app", "/app", macOS: true, []));
        CollectionAssert.AreEqual(Array.Empty<string>(), CodeAlta.Desktop.DesktopCommandLine.RelaunchArguments(Parse(null)!).ToArray());
        var profile = Path.Combine(Path.GetTempPath(), "alta-update-profile");
        CollectionAssert.AreEqual(new[] { "--profile", profile }, CodeAlta.Desktop.DesktopCommandLine.RelaunchArguments(Parse(profile)!).ToArray(),
            "a profile of CODEALTA_HOME is named: the helper may not inherit it");
    }

    // How a Windows application splits its command line (CommandLineToArgvW): 2n backslashes before a quote are n and the
    // quote delimits, 2n+1 are n and a quote; others are themselves.
    private static List<string> CommandLineArguments(string line)
    {
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < line.Length; i++)
        {
            var backslashes = 0;
            while (i < line.Length && line[i] == '\\') { backslashes++; i++; }
            if (i < line.Length && line[i] == '"')
            {
                current.Append('\\', backslashes / 2);
                if (backslashes % 2 == 1) current.Append('"');
                else quoted = !quoted;
                any = true;
                continue;
            }

            current.Append('\\', backslashes);
            if (i >= line.Length) break;
            if (line[i] == ' ' && !quoted)
            {
                if (any || current.Length > 0) arguments.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else
            {
                current.Append(line[i]);
                any = true;
            }
        }

        if (any || current.Length > 0) arguments.Add(current.ToString());
        return arguments;
    }

    private static CodeAlta.Desktop.DesktopLaunchOptions? Parse(string? home, params string[] args)
        => CodeAlta.Desktop.DesktopCommandLine.TryParse(args, _ => true, _ => false, home, out var options, out _) ? options : null;

    [TestMethod]
    public void UpdateHelper_OnMacOS_IsABackgroundApplicationOfItsOwn()
    {
        // launchd ends what an application started once it exits: the script runs as a bundle that launchd starts.
        var plist = CodeAlta.Desktop.DesktopUpdateInstaller.MacHelperInfoPlist();
        Assert.IsFalse(plist.Contains('\r'));
        StringAssert.Contains(plist, "<key>CFBundleExecutable</key><string>update</string>");
        StringAssert.Contains(plist, "<key>CFBundleIdentifier</key><string>org.codealta.desktop.update</string>");
        StringAssert.Contains(plist, "<key>CFBundlePackageType</key><string>APPL</string>");
        StringAssert.Contains(plist, "<key>LSBackgroundOnly</key><true/>");
        System.Xml.Linq.XDocument.Parse(plist);
        // The bundle runs the script of each update, written beside it: the bundle itself never changes.
        Assert.AreEqual("#!/bin/sh\nexec /bin/sh '/Users/o'\\''b/update/update.sh'\n",
            CodeAlta.Desktop.DesktopUpdateInstaller.MacHelperScript("/Users/o'b/update/update.sh"));
    }

    [TestMethod]
    public void UpdateOutcome_IsReadOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.IsNull(CodeAlta.Desktop.DesktopUpdateInstaller.ConsumeResult(root));
            Directory.CreateDirectory(Path.Combine(root, "update"));
            File.WriteAllText(Path.Combine(root, "update", "result.txt"), "0 \r\n");
            Assert.AreEqual("ok", CodeAlta.Desktop.DesktopUpdateInstaller.ConsumeResult(root));
            Assert.IsNull(CodeAlta.Desktop.DesktopUpdateInstaller.ConsumeResult(root), "said once");
            File.WriteAllText(Path.Combine(root, "update", "result.txt"), "1");
            Assert.AreEqual("failed", CodeAlta.Desktop.DesktopUpdateInstaller.ConsumeResult(root));
            // Calling an update off leaves the mark its helper looks for.
            CodeAlta.Desktop.DesktopUpdateInstaller.Cancel(root);
            Assert.IsTrue(File.Exists(Path.Combine(root, "update", "cancel")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void UpdateCommandAndReleaseNotes_AreTheSameForBothApplications()
    {
        Assert.AreEqual("dotnet tool update -g CodeAlta.Tui", CodeAltaNuGetUpdateChecker.UpdateCommand("CodeAlta.Tui", prerelease: false));
        Assert.AreEqual("dotnet tool update -g CodeAlta --prerelease", CodeAltaNuGetUpdateChecker.UpdateCommand("CodeAlta", prerelease: true));
        CollectionAssert.AreEqual(new[] { "tool", "update", "-g", "CodeAlta" }, CodeAltaNuGetUpdateChecker.UpdateArguments("CodeAlta", prerelease: false).ToArray());
        Assert.AreEqual("https://github.com/CodeAlta/CodeAlta/releases/tag/1.3.0-alpha.5", CodeAltaNuGetUpdateChecker.ReleaseNotesUri(" 1.3.0-alpha.5 "));
        Assert.IsNull(CodeAltaNuGetUpdateChecker.ReleaseNotesUri(null));
        Assert.IsNull(CodeAltaNuGetUpdateChecker.ReleaseNotesUri(" "));
    }
}
