using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.Processes;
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
    public async Task InstalledTool_DownloadsStagesAndRestarts_WithProgressAndCancel()
    {
        static Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>> Latest(string version, bool newer)
            => (package, current, prerelease, _) => Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse(version), true, newer, prerelease));

        var root = Path.Combine(Path.GetTempPath(), "codealta-rpc-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var stageRoot = Path.Combine(root, ".store", ".stage", "codealta-1.3.0-beta.1");
            var stagedVersion = Path.Combine(stageRoot, ".store", "codealta", "1.3.0-beta.1");
            var stagedLauncher = Path.Combine(stageRoot, "alta.cmd");
            Directory.CreateDirectory(stagedVersion);
            File.WriteAllText(Path.Combine(stagedVersion, "project.assets.json"), "{}");
            File.WriteAllText(stagedLauncher, "@echo off\r\n");
            var fakeStaged = new StagedDesktopUpdate("1.3.0-beta.1", stageRoot, stagedVersion, stagedLauncher,
                Path.Combine(root, ".store", "codealta", "1.3.0-beta.1"), Path.Combine(root, ".store", "codealta", "1.2.0"), Path.Combine(root, "alta.cmd"));

            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applied = new List<StagedDesktopUpdate>();
            var canceledApply = 0;
            var canceledRestart = new TaskCompletionSource<(string Restart, string State, string Cancel)>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var service = new AppUpdateService("1.2.0", Latest("1.3.0-beta.1", newer: true), _ => true)
            {
                Installed = "ok",
                Prepare = async (version, onProgress, token) =>
                {
                    Assert.AreEqual("1.3.0-beta.1", version);
                    onProgress(new("downloading", 500, 1000));
                    await proceed.Task.WaitAsync(token);
                    onProgress(new("installing", 1000, 1000));
                    return fakeStaged;
                },
                ApplyStaged = staged => { applied.Add(staged); return true; },
                CancelApply = () => canceledApply++,
            };

            var update = await service.CheckAsync(new(), CancellationToken.None);
            Assert.IsTrue(update.CanInstall);
            Assert.AreEqual("ok", update.Installed, "how the previous run's update went");

            // Stream state transitions via WatchAsync.
            using var watchCts = new CancellationTokenSource();
            var sawDownloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sawReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watching = Task.Run(async () =>
            {
                try
                {
                    await foreach (var state in service.WatchAsync(watchCts.Token))
                    {
                        if (state.State == "downloading" && state.ReceivedBytes == 500) sawDownloading.TrySetResult();
                        if (state.State == "ready") sawReady.TrySetResult();
                    }
                }
                catch (OperationCanceledException) { }
            });

            // Restart before ready is unavailable.
            Assert.AreEqual("unavailable", service.Restart(new()).Status);

            Assert.AreEqual("started", (await service.InstallAsync(new(), CancellationToken.None)).Status);
            await sawDownloading.Task.WithinAsync(TestTime.Seconds(5));

            // Restart and cancel while the worker is still publishing ready, before it returns from preparation.
            using var subscription = service.Subscribe(state =>
            {
                if (state.State != "ready" || applied.Count != 0) return;
                var restart = service.Restart(new()).Status;
                var restarting = service.CurrentInstallState.State;
                var cancel = service.CancelInstallation(new()).Status;
                canceledRestart.SetResult((restart, restarting, cancel));
            });
            proceed.TrySetResult();
            Assert.AreEqual(("started", "restarting", "ok"), await canceledRestart.Task.WithinAsync(TestTime.Seconds(5)));
            Assert.AreEqual(1, applied.Count);
            Assert.AreEqual(1, canceledApply);
            await sawReady.Task.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("ready", service.CurrentInstallState.State);
            Assert.AreEqual("1.3.0-beta.1", service.CurrentInstallState.Version);
            Assert.AreEqual("ready", (await service.InstallAsync(new(), CancellationToken.None)).Status, "already staged");

            // Canceling the exit prompt keeps the staged update available for another restart.
            Assert.AreEqual("started", service.Restart(new()).Status);
            Assert.AreEqual(2, applied.Count);

            watchCts.Cancel();
            await watching.WithinAsync(TestTime.Seconds(5));

            // Nothing newer, or not an installed tool: there is nothing to install.
            await using var current = new AppUpdateService("1.3.0", Latest("1.3.0", newer: false), _ => true)
            {
                Prepare = (_, _, _) => throw new InvalidOperationException("not asked"),
                ApplyStaged = _ => throw new InvalidOperationException("not asked"),
            };
            Assert.IsFalse((await current.CheckAsync(new(), CancellationToken.None)).CanInstall);
            Assert.AreEqual("unavailable", (await current.InstallAsync(new(), CancellationToken.None)).Status);
            await using var build = new AppUpdateService("1.2.0", Latest("1.3.0", newer: true), _ => true);
            Assert.IsFalse((await build.CheckAsync(new(), CancellationToken.None)).CanInstall);
            Assert.AreEqual("unavailable", (await build.InstallAsync(new(), CancellationToken.None)).Status);
            Assert.AreEqual("unavailable", build.CancelInstallation(new()).Status);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task InstalledTool_CancelsActiveDownload_AndReportsFailureAndRetries()
    {
        static Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>> Latest(string version)
            => (package, current, prerelease, _) => Task.FromResult(new CodeAltaNuGetUpdateCheckResult(package, current, NuGetVersion.Parse(version), true, true, prerelease));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        var failedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var service = new AppUpdateService("1.2.0", Latest("1.3.0"), _ => true)
        {
            Prepare = async (version, onProgress, token) =>
            {
                var currentAttempt = Interlocked.Increment(ref attempt);
                onProgress(new("downloading", 10, 100));
                if (currentAttempt == 1)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                throw new HttpRequestException("nuget unavailable");
            },
            ApplyStaged = _ => true,
        };

        using var watchCts = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            try
            {
                await foreach (var state in service.WatchAsync(watchCts.Token))
                {
                    if (state.State == "canceled") canceledSignal.TrySetResult();
                    if (state.State == "failed") failedSignal.TrySetResult();
                }
            }
            catch (OperationCanceledException) { }
        });

        Assert.AreEqual("started", (await service.InstallAsync(new(), CancellationToken.None)).Status);
        await entered.Task.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("ok", service.CancelInstallation(new()).Status);
        await canceledSignal.Task.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("canceled", service.CurrentInstallState.State);

        // Retry after cancel -> fails cleanly with error message.
        Assert.AreEqual("started", (await service.InstallAsync(new(), CancellationToken.None)).Status);
        await failedSignal.Task.WithinAsync(TestTime.Seconds(5));
        Assert.AreEqual("failed", service.CurrentInstallState.State);
        StringAssert.Contains(service.CurrentInstallState.Error, "nuget unavailable");

        watchCts.Cancel();
        await watcher.WithinAsync(TestTime.Seconds(5));
    }

    [TestMethod]
    public void UpdateHelper_WaitsForTheApplication_SwapsStagedFolder_AndStartsItAgain()
    {
        var winStaged = new StagedDesktopUpdate(
            "1.3.0-beta.1",
            @"C:\Users\me\.dotnet\tools\.store\.stage\codealta-1.3.0-beta.1",
            @"C:\Users\me\.dotnet\tools\.store\.stage\codealta-1.3.0-beta.1\.store\codealta\1.3.0-beta.1",
            @"C:\Users\me\.dotnet\tools\.store\.stage\codealta-1.3.0-beta.1\alta.cmd",
            @"C:\Users\me\.dotnet\tools\.store\codealta\1.3.0-beta.1",
            @"C:\Users\me\.dotnet\tools\.store\codealta\1.2.0",
            @"C:\Users\me\.dotnet\tools\alta.cmd");
        var windows = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsApplyScript(4242, winStaged,
            @"C:\Users\a 100%\update.log", @"C:\data\result.txt", @"C:\data\cancel");
        var lines = windows.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        // It waits while the process exists, stops when the update was called off, and gives up in the end.
        CollectionAssert.Contains(lines, "tasklist /FI \"PID eq 4242\" /NH 2>nul | find \" 4242 \" >nul");
        CollectionAssert.Contains(lines, "if exist \"C:\\data\\cancel\" exit /b 3");
        Assert.IsTrue(lines.Any(line => line.StartsWith("if %tries% geq ", StringComparison.Ordinal) && line.EndsWith(" exit /b 2", StringComparison.Ordinal)));
        // Swaps the staged version into .store, replaces the launcher, records 0, cleans up old version, and relaunches.
        CollectionAssert.Contains(lines, "move \"C:\\Users\\me\\.dotnet\\tools\\.store\\.stage\\codealta-1.3.0-beta.1\\.store\\codealta\\1.3.0-beta.1\" \"C:\\Users\\me\\.dotnet\\tools\\.store\\codealta\\1.3.0-beta.1\" >> \"C:\\Users\\a 100%%\\update.log\" 2>&1");
        CollectionAssert.Contains(lines, "copy /y \"C:\\Users\\me\\.dotnet\\tools\\.store\\.stage\\codealta-1.3.0-beta.1\\alta.cmd\" \"C:\\Users\\me\\.dotnet\\tools\\alta.cmd\" >> \"C:\\Users\\a 100%%\\update.log\" 2>&1");
        CollectionAssert.Contains(lines, "> \"C:\\data\\result.txt\" echo 0");
        CollectionAssert.Contains(lines, "if exist \"C:\\Users\\me\\.dotnet\\tools\\.store\\codealta\\1.2.0\" rmdir /s /q \"C:\\Users\\me\\.dotnet\\tools\\.store\\codealta\\1.2.0\" >> \"C:\\Users\\a 100%%\\update.log\" 2>&1");
        Assert.IsFalse(windows.Contains("tool update", StringComparison.Ordinal), "no dotnet/NuGet work happens after exit");
        Assert.AreEqual("\"C:\\Users\\me\\.dotnet\\tools\\alta.cmd\"", lines[^1]);
        Assert.IsTrue(Array.IndexOf(lines, ":apply") < Array.FindIndex(lines, line => line.StartsWith("move ", StringComparison.Ordinal)));

        var unixStaged = new StagedDesktopUpdate(
            "1.3.0-beta.1",
            "/Users/me/.dotnet/tools/.store/.stage/codealta-1.3.0-beta.1",
            "/Users/me/.dotnet/tools/.store/.stage/codealta-1.3.0-beta.1/.store/codealta/1.3.0-beta.1",
            "/Users/me/.dotnet/tools/.store/.stage/codealta-1.3.0-beta.1/alta",
            "/Users/me/.dotnet/tools/.store/codealta/1.3.0-beta.1",
            "/Users/me/.dotnet/tools/.store/codealta/1.2.0",
            "/Users/me/.dotnet/tools/alta");
        var unix = CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(4242, unixStaged,
            "/Users/o'b/update.log", "/data/result.txt", "/data/cancel", "/Users/me/Applications/CodeAlta.app",
            "/data/integration/app", macOS: true);
        Assert.IsTrue(unix.StartsWith("#!/bin/sh\n", StringComparison.Ordinal));
        Assert.IsFalse(unix.Contains('\r'));
        StringAssert.Contains(unix, "while kill -0 4242 2>/dev/null; do\n");
        StringAssert.Contains(unix, "[ -e '/data/cancel' ] && exit 3\n");
        StringAssert.Contains(unix, "mv '/Users/me/.dotnet/tools/.store/.stage/codealta-1.3.0-beta.1/.store/codealta/1.3.0-beta.1' '/Users/me/.dotnet/tools/.store/codealta/1.3.0-beta.1' || rc=$?\n");
        StringAssert.Contains(unix, "/bin/mv -fh '/Users/me/.dotnet/tools/.store/.stage/codealta-1.3.0-beta.1/alta' '/Users/me/.dotnet/tools/alta' || rc=$?\n");
        StringAssert.Contains(unix, "echo \"$rc\" > '/data/result.txt'\n");
        StringAssert.Contains(unix, "rm -rf '/Users/me/.dotnet/tools/.store/codealta/1.2.0' >> '/Users/o'\\''b/update.log' 2>&1 || true\n");
        // macOS starts the bundle, which keeps its icon in the Dock; elsewhere the launcher.
        StringAssert.Contains(unix, "if [ -L '/data/integration/app' ] && target=$(/usr/bin/readlink '/Users/me/.dotnet/tools/alta'); then\n"
            + "  case \"$target\" in /*) ;; *) target='/Users/me/.dotnet/tools'/\"$target\" ;; esac\n"
            + "  next='/data/integration/app'.update.$$\n"
            + "  if /bin/ln -sh \"$(/usr/bin/dirname \"$target\")\" \"$next\"; then\n"
            + "    /bin/mv -fh \"$next\" '/data/integration/app' || /bin/rm -f \"$next\"\n  fi\nfi\n");
        StringAssert.Contains(unix, "if [ -d '/Users/me/Applications/CodeAlta.app' ] && { [ ! -L '/data/integration/app' ] || [ -e '/data/integration/app/alta.dll' ]; }"
            + " && /usr/bin/open '/Users/me/Applications/CodeAlta.app'; then exit 0; fi\n");
        Assert.IsTrue(unix.IndexOf("echo \"$rc\" > ", StringComparison.Ordinal) < unix.IndexOf("/bin/ln -sh", StringComparison.Ordinal));
        Assert.IsTrue(unix.EndsWith("\nexec '/Users/me/.dotnet/tools/alta' >/dev/null 2>&1\n", StringComparison.Ordinal));
        Assert.IsFalse(unix.Contains("nohup", StringComparison.Ordinal));

        var linuxStaged = new StagedDesktopUpdate("1.3.0", "/s", "/s/v", "/s/alta", "/t/v", null, "/alta");
        var linux = CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(1, linuxStaged, "/l", "/r", "/c", null, null, macOS: false);
        Assert.IsFalse(linux.Contains("/usr/bin/open", StringComparison.Ordinal));
        Assert.IsFalse(linux.Contains("readlink", StringComparison.Ordinal));
        StringAssert.Contains(linux, "mv -f '/s/alta' '/alta' || rc=$?\n");
        Assert.IsTrue(linux.EndsWith("\nnohup '/alta' >/dev/null 2>&1 &\n", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UpdateHelper_StartsASeparateProfileAgainOnItsProfile_AsANewInstanceOfTheBundle()
    {
        var unixStaged = new StagedDesktopUpdate("1.3.0", "/s", "/s/v", "/s/alta", "/t/v", "/t/old", "/Users/me/.dotnet/tools/alta");
        string[] relaunch = ["--profile", "/Volumes/work/o'b profile"];
        var unix = CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(4242, unixStaged, "/l", "/r", "/c",
            "/Users/me/Applications/CodeAlta.app", "/Users/me/Library/Application Support/CodeAlta/desktop/integration/app", macOS: true, relaunch);
        // The instance of the bundle on ~/.alta may run: open would only bring it to the front.
        StringAssert.Contains(unix, " && /usr/bin/open -n '/Users/me/Applications/CodeAlta.app' --args '--profile' '/Volumes/work/o'\\''b profile'; then exit 0; fi\n");
        Assert.IsTrue(unix.EndsWith("\nexec '/Users/me/.dotnet/tools/alta' '--profile' '/Volumes/work/o'\\''b profile' >/dev/null 2>&1\n", StringComparison.Ordinal));
        // The link of the bundle is the one of the computer, beside the data of the normal instance.
        StringAssert.Contains(unix, "/bin/mv -fh \"$next\" '/Users/me/Library/Application Support/CodeAlta/desktop/integration/app' || /bin/rm -f \"$next\"\n");

        var linuxStaged = new StagedDesktopUpdate("1.3.0", "/s", "/s/v", "/s/alta", "/t/v", null, "/alta");
        var linux = CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(1, linuxStaged, "/l", "/r", "/c", null, null, macOS: false, relaunch);
        Assert.IsTrue(linux.EndsWith("\nnohup '/alta' '--profile' '/Volumes/work/o'\\''b profile' >/dev/null 2>&1 &\n", StringComparison.Ordinal));

        var winStaged = new StagedDesktopUpdate("1.3.0", @"C:\s", @"C:\s\v", @"C:\s\alta.cmd", @"C:\t\v", null, @"C:\Users\me\.dotnet\tools\alta.cmd");
        var windows = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsApplyScript(4242, winStaged, @"C:\l", @"C:\r", @"C:\c",
            [@"--profile", @"D:\100% work"]);
        Assert.AreEqual("\"C:\\Users\\me\\.dotnet\\tools\\alta.cmd\" \"--profile\" \"D:\\100%% work\"", windows.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[^1]);
        // The root of a drive or of a share ends with a backslash, which would escape the closing quote for the application.
        var shortWinStaged = new StagedDesktopUpdate("1.3.0", @"C:\s", @"C:\s\v", @"C:\s\alta.cmd", @"C:\t\v", null, @"C:\alta.cmd");
        foreach (var (root, quoted) in new[] { (@"D:\", @"""D:\\"""), (@"\\server\share\", @"""\\server\share\\"""), (@"\\server\share", @"""\\server\share""") })
        {
            var line = CodeAlta.Desktop.DesktopUpdateInstaller.WindowsApplyScript(1, shortWinStaged, @"C:\l", @"C:\r", @"C:\c", ["--profile", root])
                .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[^1];
            Assert.AreEqual(@"""C:\alta.cmd"" ""--profile"" " + quoted, line, root);
            Assert.AreEqual(root, CommandLineArguments(line[(line.IndexOf("\"--profile\" ", StringComparison.Ordinal) + 12)..]).Single(), "as the application reads it");
        }

        // ~/.alta is started as before: no argument, the bundle opened as it was.
        var basicUnix = new StagedDesktopUpdate("1.3.0", "/s", "/s/v", "/s/alta", "/t/v", null, "/alta");
        Assert.AreEqual(CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(1, basicUnix, "/l", "/r", "/c", "/b.app", "/app", macOS: true),
            CodeAlta.Desktop.DesktopUpdateInstaller.UnixApplyScript(1, basicUnix, "/l", "/r", "/c", "/b.app", "/app", macOS: true, []));
        CollectionAssert.AreEqual(Array.Empty<string>(), CodeAlta.Desktop.DesktopCommandLine.RelaunchArguments(Parse(null)!).ToArray());
        var profile = Path.Combine(Path.GetTempPath(), "alta-update-profile");
        CollectionAssert.AreEqual(new[] { "--profile", profile }, CodeAlta.Desktop.DesktopCommandLine.RelaunchArguments(Parse(profile)!).ToArray(),
            "a profile of CODEALTA_HOME is named: the helper may not inherit it");
    }

    [TestMethod]
    public void DesktopUpdateStager_ParsesStorePaths_DotnetToolSettings_AndCleansUpStaleVersionsSafely()
    {
        Assert.AreEqual(@"C:\Users\me\.dotnet\tools\.store\codealta\5.3.0",
            DesktopUpdateStager.InstalledVersionDirectory(@"C:\Users\me\.dotnet\tools\.store\codealta\5.3.0\codealta.win-x64\5.3.0\tools\net11.0\win-x64\", "CodeAlta", windows: true));
        Assert.AreEqual("/Users/me/.dotnet/tools/.store/codealta/5.2.0",
            DesktopUpdateStager.InstalledVersionDirectory("/Users/me/.dotnet/tools/.store/codealta/5.2.0/codealta.osx-arm64/5.2.0/tools/net11.0/osx-arm64/", "CodeAlta", windows: false));
        Assert.IsNull(DesktopUpdateStager.InstalledVersionDirectory(@"C:\code\CodeAlta\src\CodeAlta\bin\Debug\net11.0\", "CodeAlta", windows: true));

        var root = Path.Combine(Path.GetTempPath(), "codealta-stager-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            // DotnetToolSettings.xml with RID packages.
            var ridPkg = Path.Combine(root, "CodeAlta.5.3.0.nupkg");
            using (var zip = ZipFile.Open(ridPkg, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("tools/any/any/DotnetToolSettings.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("""
                    <DotNetCliTool Version="2">
                      <Commands><Command Name="alta" /></Commands>
                      <RuntimeIdentifierPackages>
                        <RuntimeIdentifierPackage RuntimeIdentifier="win-x64" Id="CodeAlta.win-x64" />
                        <RuntimeIdentifierPackage RuntimeIdentifier="osx-arm64" Id="CodeAlta.osx-arm64" />
                      </RuntimeIdentifierPackages>
                    </DotNetCliTool>
                    """);
            }
            Assert.AreEqual((true, "CodeAlta.win-x64"), DesktopUpdateStager.ReadRuntimePackageId(ridPkg, "win-x64"));
            Assert.AreEqual((true, "CodeAlta.osx-arm64"), DesktopUpdateStager.ReadRuntimePackageId(ridPkg, "osx-arm64"));
            Assert.AreEqual((true, null), DesktopUpdateStager.ReadRuntimePackageId(ridPkg, "linux-arm64"));

            // Portable tool package without RuntimeIdentifierPackages.
            var portablePkg = Path.Combine(root, "Portable.1.0.0.nupkg");
            using (var zip = ZipFile.Open(portablePkg, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("tools/net11.0/any/DotnetToolSettings.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("""<DotNetCliTool Version="1"><Commands><Command Name="p" /></Commands></DotNetCliTool>""");
            }
            Assert.AreEqual((false, null), DesktopUpdateStager.ReadRuntimePackageId(portablePkg, "win-x64"));

            // Isolated nuget.config clears sources and packageSourceMapping.
            var configPath = Path.Combine(root, "nuget.config");
            DesktopUpdateStager.WriteIsolatedNuGetConfig(configPath, Path.Combine(root, "a & b"));
            var xml = System.Xml.Linq.XDocument.Load(configPath);
            Assert.AreEqual(Path.Combine(root, "a & b"), xml.Root!.Element("packageSources")!.Element("add")!.Attribute("value")!.Value);
            Assert.IsNotNull(xml.Root.Element("packageSourceMapping")!.Element("clear"));

            // Startup cleanup prunes abandoned downloads, .store/.stage/codealta-*, and old versions while preserving active & launcher targets.
            var dataRoot = Path.Combine(root, "data");
            var toolsDir = Path.Combine(root, "tools");
            var abandonedDownload = Path.Combine(dataRoot, "update", "staged", "5.4.0");
            var abandonedStage = Path.Combine(toolsDir, ".store", ".stage", "codealta-5.4.0");
            var unrelatedStage = Path.Combine(toolsDir, ".store", ".stage", "other-tool");
            var oldVer = Path.Combine(toolsDir, ".store", "codealta", "5.1.0");
            var runningVer = Path.Combine(toolsDir, ".store", "codealta", "5.2.0");
            var launcherVer = Path.Combine(toolsDir, ".store", "codealta", "5.3.0");
            foreach (var dir in new[] { abandonedDownload, abandonedStage, unrelatedStage, oldVer, runningVer, launcherVer })
                Directory.CreateDirectory(dir);

            var launcherPath = Path.Combine(toolsDir, OperatingSystem.IsWindows() ? "alta.cmd" : "alta");
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(launcherPath, "@echo off\r\n\"%~dp0.store\\codealta\\5.3.0\\codealta.win-x64\\5.3.0\\tools\\net11.0\\win-x64\\alta.exe\" %*\r\n");
            }
            else
            {
                File.CreateSymbolicLink(launcherPath, ".store/codealta/5.3.0/codealta.osx-arm64/5.3.0/tools/net11.0/osx-arm64/alta");
            }

            DesktopUpdateInstaller.CleanupStaleArtifacts(dataRoot, launcherPath, runningVer, "CodeAlta");
            Assert.IsFalse(Directory.Exists(abandonedDownload), "abandoned download folder removed");
            Assert.IsFalse(Directory.Exists(abandonedStage), "abandoned CodeAlta stage folder removed");
            Assert.IsTrue(Directory.Exists(unrelatedStage), "unrelated .stage folder untouched");
            Assert.IsFalse(Directory.Exists(oldVer), "stale old version removed");
            Assert.IsTrue(Directory.Exists(runningVer), "running version preserved");
            Assert.IsTrue(Directory.Exists(launcherVer), "launcher target version preserved");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DesktopUpdateStager_EndToEnd_DownloadsVerifiesStagesWithDotnetToolInstall_AndRewireScriptSwapsTool()
    {
        var dotnet = DesktopUpdateInstaller.DotnetPath();
        var rid = DesktopUpdateStager.CurrentRuntime();
        Assert.IsNotNull(dotnet, "dotnet SDK must be available for end-to-end tool staging test");
        Assert.IsNotNull(rid, "current runtime must be a supported RID");

        var root = Path.Combine(Path.GetTempPath(), "codealta-e2e-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projDir = Path.Combine(root, "proj");
            var packedDir = Path.Combine(root, "packed");
            var toolsDir = Path.Combine(root, "tools");
            var dataRoot = Path.Combine(root, "data");
            Directory.CreateDirectory(projDir);
            Directory.CreateDirectory(packedDir);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(dataRoot);

            File.WriteAllText(Path.Combine(projDir, "Program.cs"), "System.Console.WriteLine(\"OK\");\n");
            File.WriteAllText(Path.Combine(projDir, "DummySelfUpdate.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <PackAsTool>true</PackAsTool>
                    <PackageId>DummySelfUpdate</PackageId>
                    <ToolCommandName>dummysu</ToolCommandName>
                    <RuntimeIdentifiers>{rid}</RuntimeIdentifiers>
                    <SelfContained>false</SelfContained>
                    <PublishSelfContained>false</PublishSelfContained>
                  </PropertyGroup>
                </Project>
                """);

            async Task RunDotnetAsync(params string[] args)
            {
                var psi = new ProcessStartInfo { FileName = dotnet, WorkingDirectory = root, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                var r = await ProcessRunner.RunAsync(psi, TestTime.Seconds(60), CancellationToken.None);
                Assert.IsTrue(r.Succeeded, $"dotnet {string.Join(' ', args)} failed: {r.StandardOutput}\n{r.StandardError}");
            }

            await RunDotnetAsync("pack", projDir, "-c", "Release", "-p:Version=1.0.0", "-o", packedDir, "--nologo", "-v", "q");
            await RunDotnetAsync("pack", projDir, "-c", "Release", "-p:Version=2.0.0", "-o", packedDir, "--nologo", "-v", "q");

            var initialConfig = Path.Combine(root, "init.nuget.config");
            DesktopUpdateStager.WriteIsolatedNuGetConfig(initialConfig, packedDir);
            await RunDotnetAsync("tool", "install", "--tool-path", toolsDir, "DummySelfUpdate", "--version", "1.0.0", "--configfile", initialConfig);

            var launcherPath = Path.Combine(toolsDir, OperatingSystem.IsWindows() ? "dummysu.cmd" : "dummysu");
            var oldVersionDir = Path.Combine(toolsDir, ".store", "dummyselfupdate", "1.0.0");
            Assert.IsTrue(Directory.Exists(oldVersionDir));

            // Serve v2.0.0 packages from an in-memory NuGet v3 HTTP handler with real SHA-512 catalog hashes.
            var toolNupkg = await File.ReadAllBytesAsync(Path.Combine(packedDir, "DummySelfUpdate.2.0.0.nupkg"));
            var ridPkgId = $"DummySelfUpdate.{rid}";
            var ridNupkg = await File.ReadAllBytesAsync(Path.Combine(packedDir, $"{ridPkgId}.2.0.0.nupkg"));
            var toolHash = Convert.ToBase64String(SHA512.HashData(toolNupkg));
            var ridHash = Convert.ToBase64String(SHA512.HashData(ridNupkg));

            var corruptHash = false;
            using var handler = new FakeNuGetHandler(requestUri =>
            {
                var path = requestUri.AbsolutePath;
                if (path == "/v3/index.json")
                    return JsonOk("""{"version":"3.0.0","resources":[{"@id":"https://nuget.test/flat/","@type":"PackageBaseAddress/3.0.0"},{"@id":"https://nuget.test/reg/","@type":"RegistrationsBaseUrl/3.6.0"}]}""");
                if (path == "/flat/dummyselfupdate/2.0.0/dummyselfupdate.2.0.0.nupkg")
                    return BytesOk(toolNupkg);
                if (path == $"/flat/{ridPkgId.ToLowerInvariant()}/2.0.0/{ridPkgId.ToLowerInvariant()}.2.0.0.nupkg")
                    return BytesOk(ridNupkg);
                if (path == "/reg/dummyselfupdate/2.0.0.json")
                    return JsonOk($$$"""{"catalogEntry":{"packageHash":"{{{toolHash}}}","packageHashAlgorithm":"SHA512"}}""");
                if (path == $"/reg/{ridPkgId.ToLowerInvariant()}/2.0.0.json")
                    return JsonOk($$$"""{"catalogEntry":{"packageHash":"{{{(corruptHash ? Convert.ToBase64String(new byte[64]) : ridHash)}}}","packageHashAlgorithm":"SHA512"}}""");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var http = new HttpClient(handler);

            // 1. Corrupt hash must be rejected and leave staging clean.
            corruptHash = true;
            var stager = new DesktopUpdateStager("DummySelfUpdate", dataRoot, launcherPath, dotnet, oldVersionDir, rid,
                httpClient: http, serviceIndexUri: new Uri("https://nuget.test/v3/index.json"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stager.StageAsync("2.0.0", _ => { }, CancellationToken.None));
            Assert.IsFalse(Directory.Exists(Path.Combine(toolsDir, ".store", ".stage", "dummyselfupdate-2.0.0")), "failed hash check cleans up stage");

            // 2. Valid packages stream progress, pass SHA-512, run real `dotnet tool install`, and clean up .nupkg cache.
            corruptHash = false;
            var progressEvents = new List<UpdateStageProgress>();
            var staged = await stager.StageAsync("2.0.0", p => progressEvents.Add(p), CancellationToken.None);
            Assert.AreEqual("2.0.0", staged.Version);
            Assert.IsTrue(staged.ExistsOnDisk());
            Assert.IsTrue(progressEvents.Any(p => p.Phase == "downloading" && p.TotalBytes == toolNupkg.Length + ridNupkg.Length && p.ReceivedBytes == p.TotalBytes));
            Assert.IsTrue(progressEvents.Any(p => p.Phase == "installing"));
            Assert.IsFalse(Directory.Exists(Path.Combine(dataRoot, "update", "staged", "2.0.0")), "downloaded .nupkg folder cleaned after local install");

            // 3. Run the actual generated rewire script against an already-exited PID and verify the swap!
            var updateDir = Path.Combine(dataRoot, "update");
            Directory.CreateDirectory(updateDir);
            var logPath = Path.Combine(updateDir, "update.log");
            var resultPath = Path.Combine(updateDir, "result.txt");
            var cancelPath = Path.Combine(updateDir, "cancel");
            // Use an unused/exited PID so the script skips straight to :apply / apply.
            const int exitedPid = 999_999;
            ProcessStartInfo scriptRun;
            if (OperatingSystem.IsWindows())
            {
                var scriptPath = Path.Combine(updateDir, "apply.cmd");
                File.WriteAllText(scriptPath, DesktopUpdateInstaller.WindowsApplyScript(exitedPid, staged, logPath, resultPath, cancelPath), new UTF8Encoding(false));
                scriptRun = new ProcessStartInfo { FileName = "cmd.exe", WorkingDirectory = updateDir, CreateNoWindow = true };
                scriptRun.ArgumentList.Add("/d");
                scriptRun.ArgumentList.Add("/c");
                scriptRun.ArgumentList.Add(scriptPath);
            }
            else
            {
                var scriptPath = Path.Combine(updateDir, "apply.sh");
                File.WriteAllText(scriptPath, DesktopUpdateInstaller.UnixApplyScript(exitedPid, staged, logPath, resultPath, cancelPath, bundle: null, appLink: null, macOS: OperatingSystem.IsMacOS()), new UTF8Encoding(false));
                scriptRun = new ProcessStartInfo { FileName = "/bin/sh", WorkingDirectory = updateDir, CreateNoWindow = true };
                scriptRun.ArgumentList.Add(scriptPath);
            }

            var applyRun = await ProcessRunner.RunAsync(scriptRun, TestTime.Seconds(30), CancellationToken.None);
            Assert.IsTrue(applyRun.Succeeded, $"apply script failed: {applyRun.StandardOutput}\n{applyRun.StandardError}\nLog: {(File.Exists(logPath) ? File.ReadAllText(logPath) : "<none>")}");
            Assert.AreEqual("ok", DesktopUpdateInstaller.ConsumeResult(dataRoot));
            Assert.IsTrue(Directory.Exists(Path.Combine(toolsDir, ".store", "dummyselfupdate", "2.0.0")), "new version moved into .store");
            Assert.IsFalse(Directory.Exists(oldVersionDir), "old version removed after swap");
            Assert.IsFalse(Directory.Exists(staged.StageRoot), "stage root removed after swap");

            // Confirm `dotnet tool list` sees 2.0.0 cleanly.
            var listPsi = new ProcessStartInfo { FileName = dotnet, WorkingDirectory = root, CreateNoWindow = true };
            foreach (var a in new[] { "tool", "list", "--tool-path", toolsDir }) listPsi.ArgumentList.Add(a);
            var listRun = await ProcessRunner.RunAsync(listPsi, TestTime.Seconds(30), CancellationToken.None);
            Assert.IsTrue(listRun.Succeeded, listRun.StandardError);
            StringAssert.Contains(listRun.StandardOutput, "2.0.0");
            Assert.IsFalse(listRun.StandardOutput.Contains("1.0.0", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage BytesOk(byte[] data)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentLength = data.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FakeNuGetHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request.RequestUri!));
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
