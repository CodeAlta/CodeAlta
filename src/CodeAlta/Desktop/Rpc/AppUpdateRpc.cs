using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CodeAlta.Core.Processes;
using CodeAlta.Hosting;
using NeoAstra.Rpc;
using NuGet.Versioning;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Whether a newer CodeAlta package is published, checked at start and every ten minutes, even while the
/// window is hidden. For an installed global tool, downloads the release packages with progress, installs
/// them locally into the SDK staging folder while the application keeps running, and applies them on restart.
/// </summary>
[NeoRpcService("appUpdate", Version = 1)]
internal sealed class AppUpdateService : IAsyncDisposable
{
    /// <summary>The package the desktop is installed from.</summary>
    internal const string PackageId = "CodeAlta";

    private readonly string _version;
    private readonly Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>>? _check;
    private readonly Func<string, bool> _open;
    private readonly CancellationTokenSource _closing = new();
    private readonly Lock _gate = new();
    private readonly Lazy<Task> _disposal;
    private readonly List<Action<AppUpdateInstallState>> _subscribers = [];
    private Task<AppUpdateResponse>? _result;
    private AppUpdateResponse? _available;
    private AppUpdateInstallState _installState = AppUpdateInstallState.Idle;
    private StagedDesktopUpdate? _staged;
    private CancellationTokenSource? _installCancellation;
    private Task? _installTask;
    private ITimer? _timer;
    private long _checkedAt;
    private bool _failed;
    private bool _closed;

    /// <summary>How often the running desktop looks for a newer version.</summary>
    internal static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How old a check is before it is made again for a question that asks for it (the About page was
    /// opened), or after it failed: nuget.org is not asked more often than this.
    /// </summary>
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(5);

    /// <summary>The clock for the check's age and the application-owned timer.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Creates an unavailable service for a window without an installed application behind it.</summary>
    internal AppUpdateService()
    {
        _version = "development";
        _open = static _ => false;
        _disposal = new(DisposeCoreAsync);
    }

    /// <param name="version">The running version, as the assembly records it.</param>
    /// <param name="check">Looks the package up; nuget.org by default.</param>
    /// <param name="open">Opens an address in the user's browser; the system's opener by default.</param>
    /// <exception cref="ArgumentException"><paramref name="version"/> is blank.</exception>
    internal AppUpdateService(string version,
        Func<string, NuGetVersion, bool, CancellationToken, Task<CodeAltaNuGetUpdateCheckResult>>? check = null, Func<string, bool>? open = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        _check = check ?? ((package, current, prerelease, token) => CodeAltaNuGetUpdateChecker.CheckNuGetOrgAsync(package, current, prerelease, token));
        _open = open ?? ProcessLauncher.TryOpen;
        _disposal = new(DisposeCoreAsync);
    }

    /// <summary>
    /// Downloads and locally installs the target version into the tool staging folder while the application
    /// keeps running. Null where the application is not an installed global tool.
    /// </summary>
    internal Func<string, Action<UpdateStageProgress>, CancellationToken, Task<StagedDesktopUpdate>>? Prepare { get; init; }

    /// <summary>
    /// Starts the post-exit rewire-and-relaunch helper for an already-staged update and asks the application
    /// to exit. Null where the application is not an installed global tool.
    /// </summary>
    internal Func<StagedDesktopUpdate, bool>? ApplyStaged { get; init; }

    /// <summary>Calls off a started restart helper when the user cancels the exit confirmation dialog.</summary>
    internal Action? CancelApply { get; init; }

    /// <summary>How the update started by the previous run went (<c>ok</c> or <c>failed</c>); null when none ran.</summary>
    internal string? Installed { get; init; }

    /// <summary>Gets the current install state snapshot, for tests.</summary>
    internal AppUpdateInstallState CurrentInstallState
    {
        get { lock (_gate) return _installState; }
    }

    /// <summary>
    /// The oldest .NET runtime that runs the desktop safely on macOS.
    /// </summary>
    internal static readonly Version MacMinimumRuntime = new(11, 0, 0);

    /// <summary>Where the .NET runtime is downloaded.</summary>
    internal const string RuntimeDownload = "https://dotnet.microsoft.com/en-us/download/dotnet/11.0";

    /// <summary>The version of the .NET runtime the application runs on; its tests choose it.</summary>
    internal Version Runtime { get; init; } = Environment.Version;

    /// <summary>
    /// How that runtime names itself (<c>.NET 11.0.0-rc.1.25451.107</c>), which says a preview where
    /// <see cref="Runtime"/> does not; its tests choose it.
    /// </summary>
    internal string RuntimeDescription { get; init; } = RuntimeInformation.FrameworkDescription;

    /// <summary>The folder of the .NET runtime the application runs on, null when it is not known; its tests choose it.</summary>
    internal string? RuntimeDirectory { get; init; } = Path.GetDirectoryName(typeof(object).Assembly.Location) is { Length: > 0 } folder ? folder : null;

    /// <summary>The .NET installation that runtime belongs to, null when it is not known; its tests choose it.</summary>
    internal string? DotnetRoot { get; init; } = DesktopIntegration.DotnetRoot();

    /// <summary>The program that was started, null when it is not known; its tests choose it.</summary>
    internal string? Executable { get; init; } = Environment.ProcessPath;

    /// <summary>Whether the application runs on macOS; its tests choose it.</summary>
    internal bool MacOS { get; init; } = OperatingSystem.IsMacOS();

    /// <summary>Starts this run's checks once; they do not depend on a visible WebView or an open About page.</summary>
    /// <exception cref="ObjectDisposedException">The application is closing.</exception>
    internal void Start()
    {
        lock (_gate)
        {
            _ = Result(refresh: false);
            if (_check is not null && NuGetVersion.TryParse(_version, out _))
                _timer ??= Time.CreateTimer(static state => ((AppUpdateService)state!).Tick(), this, Period, Period);
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (_closed) return;
            _ = Result(refresh: false);
            // Timers and the elapsed-time clock can differ by a tick. An early callback must wait only
            // the remaining age, not skip the check until the following ten-minute interval.
            var remaining = Period - Time.GetElapsedTime(_checkedAt);
            if (remaining > TimeSpan.Zero) _timer?.Change(remaining, Period);
        }
    }

    /// <summary>
    /// The result of the check: <c>available</c> with the newer version, its release notes and the update
    /// command, <c>latest</c>, <c>not_found</c> (the package is not published), <c>failed</c> (nuget.org
    /// could not be read) or <c>unavailable</c> (a build that is not a published version). A check older than
    /// <see cref="Period"/> is made again first, and one older than <see cref="MinimumAge"/> when the request
    /// asks for it or when it failed. A transient failure retains a previously available update.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The application is closing.</exception>
    [NeoRpcMethod("check")]
    public async Task<AppUpdateResponse> CheckAsync(AppUpdateCheckRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await Result(request.Refresh).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result with { CanInstall = CanSelfUpdate && result.Status == "available", Installed = Installed };
    }

    /// <summary>
    /// Downloads and installs the newer version locally in the background while the application stays running.
    /// Live progress and readiness are streamed through <see cref="Watch"/>.
    /// Returns <c>started</c>, <c>ready</c> (already staged for this version), or <c>unavailable</c>.
    /// </summary>
    [NeoRpcMethod("install")]
    public async Task<AppUpdateOpenResponse> InstallAsync(AppUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await Known().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!CanSelfUpdate || result is not { Status: "available", LatestVersion: { } latest })
            return new("unavailable");

        AppUpdateInstallState? toPublish = null;
        CancellationTokenSource? startedCts = null;
        string? staleStageRoot = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_staged is { } existing && string.Equals(existing.Version, latest, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.ExistsOnDisk())
                {
                    if (_installState.State is not ("ready" or "restarting"))
                    {
                        _installState = new("ready", existing.Version, _installState.TotalBytes, _installState.TotalBytes, null);
                        toPublish = _installState;
                    }
                    else
                    {
                        return new("ready");
                    }
                }
                else
                {
                    _staged = null;
                }
            }

            if (toPublish is null)
            {
                if (_installTask is { IsCompleted: false }) return new("started");
                if (_staged is { } previous)
                {
                    staleStageRoot = previous.StageRoot;
                    _staged = null;
                }
                startedCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                _installCancellation = startedCts;
                _installState = new("downloading", latest, 0, 0, null);
                toPublish = _installState;
                _installTask = Task.Run(() => RunPrepareAsync(latest, startedCts));
            }
        }

        if (staleStageRoot is not null) DesktopUpdateStager.SafeDeleteDirectory(staleStageRoot);
        if (toPublish is not null) NotifySubscribers(toPublish);
        return new(startedCts is not null ? "started" : "ready");
    }

    /// <summary>
    /// Applies the locally staged update and asks the application to exit and immediately restart into the new version.
    /// Returns <c>started</c>, <c>failed</c>, or <c>unavailable</c>.
    /// </summary>
    [NeoRpcMethod("restart")]
    public AppUpdateOpenResponse Restart(AppUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        StagedDesktopUpdate? staged;
        AppUpdateInstallState? stateChange = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (ApplyStaged is null || _staged is null) return new("unavailable");
            staged = _staged;
            if (!staged.ExistsOnDisk())
            {
                _staged = null;
                _installState = new("failed", staged.Version, 0, 0, "The staged update files are no longer available.");
                stateChange = _installState;
            }
            else if (_installState.State == "restarting")
            {
                return new("started");
            }
            else
            {
                _installState = new("restarting", staged.Version, _installState.ReceivedBytes, _installState.TotalBytes, null);
                stateChange = _installState;
            }
        }

        if (stateChange is not null) NotifySubscribers(stateChange);
        if (stateChange?.State == "failed") return new("failed");

        if (ApplyStaged!(staged)) return new("started");

        AppUpdateInstallState? failureState = null;
        lock (_gate)
        {
            if (!_closed && _installState.State == "restarting")
            {
                _installState = new("failed", staged.Version, 0, 0, "The update could not be started.");
                failureState = _installState;
            }
        }
        if (failureState is not null) NotifySubscribers(failureState);
        return new("failed");
    }

    /// <summary>
    /// Cancels an active download/install, or calls off a started restart helper when the user cancels
    /// the exit prompt (keeping the staged update ready to apply later).
    /// </summary>
    [NeoRpcMethod("cancelInstall")]
    public AppUpdateOpenResponse CancelInstallation(AppUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CanSelfUpdate && CancelApply is null) return new("unavailable");

        CancellationTokenSource? toCancel = null;
        var cancelRestart = false;
        AppUpdateInstallState? restoredState = null;
        lock (_gate)
        {
            if (_installCancellation is { } active)
            {
                toCancel = active;
            }
            else if (_installState.State == "restarting")
            {
                cancelRestart = true;
                if (_staged is { } staged && staged.ExistsOnDisk())
                {
                    _installState = new("ready", staged.Version, _installState.ReceivedBytes, _installState.TotalBytes, null);
                    restoredState = _installState;
                }
                else
                {
                    _staged = null;
                    _installState = AppUpdateInstallState.Idle;
                    restoredState = _installState;
                }
            }
            else if (CancelApply is not null && !CanSelfUpdate)
            {
                cancelRestart = true;
            }
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); }
            catch (ObjectDisposedException) { /* Already finished. */ }
        }
        if (cancelRestart) CancelApply?.Invoke();
        if (restoredState is not null) NotifySubscribers(restoredState);
        return new("ok");
    }

    /// <summary>Replays and streams live update download, installation and restart state. Closing never cancels the update.</summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<AppUpdateInstallState> Watch(AppUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(cancellationToken), DesktopJsonContext.Default.AppUpdateInstallState);
    }

    internal async IAsyncEnumerable<AppUpdateInstallState> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var snapshots = Channel.CreateBounded<AppUpdateInstallState>(new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        using var subscription = Subscribe(snapshot => snapshots.Writer.TryWrite(snapshot));
        await foreach (var snapshot in snapshots.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return snapshot;
    }

    /// <summary>Opens the release notes of the newer version in the user's browser.</summary>
    [NeoRpcMethod("openReleaseNotes")]
    public async Task<AppUpdateOpenResponse> OpenReleaseNotesAsync(AppUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await Known().WaitAsync(cancellationToken).ConfigureAwait(false);
        // The address is the host's own: the page cannot make the host open anything else.
        return new(result is { Status: "available", ReleaseNotes: { } address } && _open(address) ? "ok" : "unavailable");
    }

    /// <summary>
    /// Whether the .NET runtime should be updated: <c>outdated</c> on macOS before <see cref="MacMinimumRuntime"/>,
    /// <c>current</c> otherwise, with the running version and the oldest one that is safe; and where that runtime, its
    /// .NET installation and the program are, for the About page.
    /// </summary>
    [NeoRpcMethod("runtimeStatus")]
    public AppRuntimeResponse RuntimeStatus(AppUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(MacOS && Runtime < MacMinimumRuntime ? "outdated" : "current", Runtime.ToString(3), MacMinimumRuntime.ToString(3))
        {
            FullVersion = FullVersionOf(RuntimeDescription), Directory = RuntimeDirectory, DotnetRoot = DotnetRoot, Executable = Executable,
        };
    }

    // ".NET 11.0.0-rc.1.25451.107" names the version "11.0.0-rc.1.25451.107"; a name written otherwise is given whole.
    private static string? FullVersionOf(string description)
    {
        var version = (description.StartsWith(".NET ", StringComparison.Ordinal) ? description[5..] : description).Trim();
        return version.Length > 0 ? version : null;
    }

    /// <summary>Opens the download page of the .NET runtime in the user's browser.</summary>
    [NeoRpcMethod("openRuntimeDownload")]
    public AppUpdateOpenResponse OpenRuntimeDownload(AppUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The address is the host's own: the page cannot make the host open anything else.
        return new(_open(RuntimeDownload) ? "ok" : "unavailable");
    }

    /// <summary>Stops admission, cancels active work, and joins it and the timer before releasing the token source.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) _closed = true;
        return new(_disposal.Value);
    }

    private bool CanSelfUpdate => Prepare is not null && ApplyStaged is not null;

    private async Task DisposeCoreAsync()
    {
        Task<AppUpdateResponse>? result;
        Task? installTask;
        ITimer? timer;
        lock (_gate) (result, installTask, timer) = (_result, _installTask, _timer);
        try
        {
            try { await _closing.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    try { if (result is not null) await result.ConfigureAwait(false); }
                    finally { if (installTask is not null) await installTask.ConfigureAwait(false); }
                }
            }
        }
        finally { _closing.Dispose(); }
    }

    private async Task RunPrepareAsync(string version, CancellationTokenSource cts)
    {
        long lastTotal = 0;
        try
        {
            var staged = await Prepare!(version, progress =>
            {
                if (progress.TotalBytes > 0) lastTotal = progress.TotalBytes;
                AppUpdateInstallState? next = null;
                lock (_gate)
                {
                    if (_closed || !ReferenceEquals(_installCancellation, cts)) return;
                    _installState = new(progress.Phase, version, progress.ReceivedBytes, progress.TotalBytes, null);
                    next = _installState;
                }
                NotifySubscribers(next);
            }, cts.Token).ConfigureAwait(false);

            AppUpdateInstallState? ready = null;
            var keep = false;
            lock (_gate)
            {
                if (!_closed && ReferenceEquals(_installCancellation, cts) && !cts.IsCancellationRequested)
                {
                    // A restart can be requested and canceled as soon as ready is visible. Cancellation
                    // must then reach the restart helper, not the preparation that just finished.
                    _installCancellation = null;
                    _staged = staged;
                    var finalBytes = Math.Max(lastTotal, _installState.ReceivedBytes);
                    _installState = new("ready", staged.Version, finalBytes, finalBytes, null);
                    ready = _installState;
                    keep = true;
                }
            }

            if (!keep) DesktopUpdateStager.SafeDeleteDirectory(staged.StageRoot);
            else if (ready is not null) NotifySubscribers(ready);
        }
        catch (OperationCanceledException)
        {
            AppUpdateInstallState? canceled = null;
            lock (_gate)
            {
                if (!_closed && ReferenceEquals(_installCancellation, cts))
                {
                    _installState = new("canceled", version, 0, 0, null);
                    canceled = _installState;
                }
            }
            if (canceled is not null) NotifySubscribers(canceled);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or TimeoutException
            or UnauthorizedAccessException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            if (LogManager.IsInitialized)
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"Update preparation failed for {version}: {exception.Message}");
            AppUpdateInstallState? failed = null;
            lock (_gate)
            {
                if (!_closed && ReferenceEquals(_installCancellation, cts))
                {
                    _installState = new("failed", version, 0, 0, exception.Message);
                    failed = _installState;
                }
            }
            if (failed is not null) NotifySubscribers(failed);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_installCancellation, cts)) _installCancellation = null;
            }
            cts.Dispose();
        }
    }

    internal IDisposable Subscribe(Action<AppUpdateInstallState> observer)
    {
        AppUpdateInstallState snapshot;
        lock (_gate)
        {
            _subscribers.Add(observer);
            snapshot = _installState;
        }
        observer(snapshot);
        return new Subscription(this, observer);
    }

    private void Unsubscribe(Action<AppUpdateInstallState> observer)
    {
        lock (_gate) _subscribers.Remove(observer);
    }

    private void NotifySubscribers(AppUpdateInstallState state)
    {
        Action<AppUpdateInstallState>[] snapshot;
        lock (_gate)
        {
            if (_subscribers.Count == 0) return;
            snapshot = [.. _subscribers];
        }
        foreach (var observer in snapshot) observer(state);
    }

    private sealed class Subscription(AppUpdateService owner, Action<AppUpdateInstallState> observer) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Unsubscribe(observer);
        }
    }

    // What the page was last told: installing a version or opening its notes asks nuget.org nothing more.
    private Task<AppUpdateResponse> Known()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return _result ?? Result(refresh: false);
        }
    }

    private Task<AppUpdateResponse> Result(bool refresh)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_result is not null && !Expired(_result, refresh)) return _result;
            _checkedAt = Time.GetTimestamp();
            // About can move the next check forward: never wait another full tick after it becomes due.
            _timer?.Change(Period, Period);
            var token = _closing.Token;
            return _result = Task.Run(() => CheckOnceAsync(token));
        }
    }

    // One check at a time; a build without a published version has nothing to ask again.
    private bool Expired(Task<AppUpdateResponse> last, bool refresh)
    {
        if (!last.IsCompleted) return false;
        if (!last.IsCompletedSuccessfully) return true;
        var status = last.Result.Status;
        if (status == "unavailable") return false;
        return Time.GetElapsedTime(_checkedAt) >= (refresh || _failed ? MinimumAge : Period);
    }

    private async Task<AppUpdateResponse> CheckOnceAsync(CancellationToken token)
    {
        // A build output has no published version to compare (its version carries the commit only as metadata).
        if (_check is null || !NuGetVersion.TryParse(_version, out var current)) return new("unavailable", PackageId, _version, null, null, null);
        _failed = false;
        try
        {
            var result = await _check(PackageId, current, current.IsPrerelease, token).ConfigureAwait(false);
            if (!result.PackageFound) return new("not_found", PackageId, result.CurrentVersionText, null, null, null);
            if (!result.HasNewerVersion || result.LatestVersion is not { } latest) return new("latest", PackageId, result.CurrentVersionText, result.LatestVersionText, null, null);
            return _available = new("available", PackageId, result.CurrentVersionText, result.LatestVersionText,
                CodeAltaNuGetUpdateChecker.UpdateCommand(PackageId, latest.IsPrerelease), CodeAltaNuGetUpdateChecker.ReleaseNotesUri(result.LatestVersionText));
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or IOException)
        {
            _failed = true;
            return _available ?? new("failed", PackageId, current.ToNormalizedString(), null, null, null);
        }
    }
}

internal sealed record AppUpdateRequest;

/// <param name="Refresh">The user is looking at the result (the About page): a check of a few minutes is made again.</param>
internal sealed record AppUpdateCheckRequest(bool Refresh = false);

/// <param name="Status"><c>available</c>, <c>latest</c>, <c>not_found</c>, <c>failed</c> or <c>unavailable</c>.</param>
/// <param name="PackageId">The package that was checked.</param>
/// <param name="CurrentVersion">The running version.</param>
/// <param name="LatestVersion">The newest published version, when known.</param>
/// <param name="Command">The command that updates the installed tool, when a newer version exists.</param>
/// <param name="ReleaseNotes">The address of the newer version's release notes.</param>
internal sealed record AppUpdateResponse(string Status, string PackageId, string CurrentVersion, string? LatestVersion, string? Command, string? ReleaseNotes)
{
    /// <summary>The application can install the newer version itself and start again.</summary>
    public bool CanInstall { get; init; }

    /// <summary>How the update started by the previous run went: <c>ok</c>, <c>failed</c>, or null when none ran.</summary>
    public string? Installed { get; init; }
}

/// <summary><c>ok</c>, <c>started</c>, <c>ready</c>, <c>failed</c> or <c>unavailable</c>.</summary>
internal sealed record AppUpdateOpenResponse(string Status);

/// <summary>Live state of an in-app update download, local installation and restart readiness.</summary>
internal sealed record AppUpdateInstallState(
    string State,
    string? Version,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long ReceivedBytes,
    [property: NeoRpcInt64(NeoRpcInt64Policy.String), JsonConverter(typeof(NeoRpcInt64JsonConverter))] long TotalBytes,
    string? Error)
{
    internal static readonly AppUpdateInstallState Idle = new("idle", null, 0, 0, null);
}

/// <param name="Status"><c>outdated</c> when the .NET runtime should be updated, <c>current</c> otherwise.</param>
/// <param name="Version">The version of the .NET runtime the application runs on.</param>
/// <param name="MinimumVersion">The oldest version that is safe.</param>
internal sealed record AppRuntimeResponse(string Status, string Version, string MinimumVersion)
{
    /// <summary>The version as the runtime names it, with what says a preview (<c>11.0.0-rc.1.25451.107</c>); null when it names none.</summary>
    public string? FullVersion { get; init; }

    /// <summary>The folder of the .NET runtime the application runs on; null when it is not known.</summary>
    public string? Directory { get; init; }

    /// <summary>The .NET installation that runtime belongs to, the folder of <c>dotnet</c>; null when it is not known.</summary>
    public string? DotnetRoot { get; init; }

    /// <summary>The program that was started; null when it is not known.</summary>
    public string? Executable { get; init; }
}
