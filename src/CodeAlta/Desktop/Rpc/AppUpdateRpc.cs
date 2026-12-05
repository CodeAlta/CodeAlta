using System.Diagnostics;
using System.Runtime.InteropServices;
using CodeAlta.Hosting;
using NeoAstra.Rpc;
using NuGet.Versioning;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Whether a newer CodeAlta package is published, checked at start and every ten minutes, even while the
/// window is hidden. The page shows the new version, its release notes and the command that updates the tool.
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
    private Task<AppUpdateResponse>? _result;
    private AppUpdateResponse? _available;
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
        _open = open ?? OpenInBrowser;
        _disposal = new(DisposeCoreAsync);
    }

    /// <summary>
    /// Updates the installed tool and starts the application again: it hands the update to a helper that
    /// outlives this process and asks the application to exit. Its argument says whether the newer version
    /// is a prerelease. Null where the application is not an installed tool.
    /// </summary>
    internal Func<bool, bool>? Install { get; init; }

    /// <summary>Calls a started update off, when the user decided not to exit after all.</summary>
    internal Action? CancelInstall { get; init; }

    /// <summary>How the update started by the previous run went (<c>ok</c> or <c>failed</c>); null when none ran.</summary>
    internal string? Installed { get; init; }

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
        return result with { CanInstall = Install is not null && result.Status == "available", Installed = Installed };
    }

    /// <summary>
    /// Updates to the newer version and starts the application again. <c>started</c>: the application now
    /// exits as it does for Exit, with its questions. <c>unavailable</c>: there is nothing to install, or
    /// the application is not an installed tool. <c>failed</c>: the helper could not be started.
    /// </summary>
    [NeoRpcMethod("install")]
    public async Task<AppUpdateOpenResponse> InstallAsync(AppUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await Known().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Install is null || result is not { Status: "available", LatestVersion: { } latest }) return new("unavailable");
        return new(Install(NuGetVersion.TryParse(latest, out var version) && version.IsPrerelease) ? "started" : "failed");
    }

    /// <summary>Calls off an update whose exit the user canceled.</summary>
    [NeoRpcMethod("cancelInstall")]
    public AppUpdateOpenResponse CancelInstallation(AppUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CancelInstall is null) return new("unavailable");
        CancelInstall();
        return new("ok");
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

    /// <summary>Stops admission, cancels the request, and joins it and the timer before releasing the token source.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) _closed = true;
        return new(_disposal.Value);
    }

    private async Task DisposeCoreAsync()
    {
        Task<AppUpdateResponse>? result;
        ITimer? timer;
        lock (_gate) (result, timer) = (_result, _timer);
        try
        {
            try { await _closing.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false); }
                finally { if (result is not null) await result.ConfigureAwait(false); }
            }
        }
        finally { _closing.Dispose(); }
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

    private static bool OpenInBrowser(string address)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = address, UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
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

/// <summary><c>ok</c>, <c>started</c>, <c>failed</c> or <c>unavailable</c>.</summary>
internal sealed record AppUpdateOpenResponse(string Status);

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
