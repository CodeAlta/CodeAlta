using System.Diagnostics;
using System.Runtime.InteropServices;
using CodeAlta.Agent.Runtime.Tools;
using Microsoft.Mxc.Sdk.V1;

namespace CodeAlta.Sandbox.Mxc;

/// <summary>
/// The sandbox of Microsoft's mxc: a ProcessContainer on Windows, Seatbelt on macOS, Bubblewrap on Linux.
/// </summary>
/// <remarks>
/// A request runs only where the native container serves it: on Windows, the probe of every request must answer
/// the BaseContainer tier without changing the permissions of folders. No request enables the telemetry of mxc. On
/// Windows, mxc writes four events of its own to the Windows event tracing (the start and the end of a run, a failure,
/// the exit of a process), whatever the request says.
/// </remarks>
public sealed class MxcSandboxBackend : ISandboxBackend
{
    private readonly Lazy<SandboxAvailability> _availability = new(Discover);
    private readonly Lazy<bool> _listsVolumeRoots = new(static () => OperatingSystem.IsWindows() && MxcPlatform.GetAvailableBackends()
        .Any(static item => item.Backend == ContainmentBackend.ProcessContainer && item.Capabilities.Contains(BackendCapability.FilesystemEnumeratePaths)));
    private readonly ProcessLifetimeThread _linuxSpawner = new("CodeAlta sandbox start");

    /// <inheritdoc />
    public SandboxAvailability GetAvailability() => _availability.Value;

    /// <inheritdoc />
    public Task<ISandboxProcess> StartAsync(SandboxPolicy policy, string commandLine, string? proxyEndpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        if (GetAvailability().Refusal(policy.Network) is { } refusal) throw new SandboxUnavailableException(refusal);
        if (policy.ThroughProxy && string.IsNullOrWhiteSpace(proxyEndpoint))
            throw new ArgumentException("The network of the policy goes through a proxy, and none is given.", nameof(proxyEndpoint));
        return StartCoreAsync(policy, commandLine, proxyEndpoint, cancellationToken);
    }

    private async Task<ISandboxProcess> StartCoreAsync(SandboxPolicy policy, string commandLine, string? proxyEndpoint, CancellationToken cancellationToken)
    {
        policy.PrepareFolders();
        // Held before the container starts, until it ends: the sandbox never finds them free.
        var holds = ProtectedEntryHolds.Take(policy);
        try
        {
            return await SpawnAsync(policy, commandLine, proxyEndpoint, holds, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            holds.Dispose();
            throw;
        }
    }

    private async Task<ISandboxProcess> SpawnAsync(SandboxPolicy policy, string commandLine, string? proxyEndpoint, ProtectedEntryHolds holds,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS() && MxcRequests.CreateSeatbeltCustomJson(policy, commandLine, proxyEndpoint) is { } seatbeltJson)
        {
            try
            {
                var process = await Microsoft.Mxc.Sdk.V1.Dev.MxcContainer.SpawnJsonAsync(seatbeltJson, cancellationToken: cancellationToken).ConfigureAwait(false);
                return new MxcSandboxProcess(process, holds, crashJob: null);
            }
            catch (MxcException exception)
            {
                throw new SandboxUnavailableException($"The sandbox did not start: {exception.Message}", exception);
            }
        }

        var request = MxcRequests.Create(policy, commandLine, proxyEndpoint, _listsVolumeRoots.Value);
        if (OperatingSystem.IsWindows())
        {
            ProbeOutput probe;
            try
            {
                probe = MxcContainer.Probe(request);
            }
            catch (Exception exception) when (exception is MxcException or DllNotFoundException or EntryPointNotFoundException)
            {
                throw new SandboxUnavailableException($"The Windows process container refused the sandbox: {exception.Message}", exception);
            }

            if (probe.Tier != IsolationTier.BaseContainer || probe.NeedsDaclAugmentation != false)
                throw new SandboxUnavailableException("The Windows process container cannot run this sandbox without changing the permissions of folders, which CodeAlta does not do. " +
                                                      "Windows 11 24H2 or 25H2 with the August 2026 update, or later, is needed.");
        }

        try
        {
            // On Linux, the sandbox dies with the thread that starts it: never a thread of the pool (see ProcessLifetimeThread).
            var process = OperatingSystem.IsLinux()
                ? await _linuxSpawner.RunAsync(() => MxcContainer.Spawn(request), static late => late.Dispose(), cancellationToken).ConfigureAwait(false)
                : await MxcContainer.SpawnAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new MxcSandboxProcess(process, holds, TryJoinCrashJob(process));
        }
        catch (MxcException exception)
        {
            throw new SandboxUnavailableException($"The sandbox did not start: {exception.Message}", exception);
        }
    }

    // On Windows, a program of the container that crashes would wait in a crash dialog on the desktop of the user, which
    // the container does not keep it from: mxc starts it with the error mode of this application, and the shells of the
    // sandbox reset the one their programs inherit. The program joins a job whose limit ends a process at an unhandled
    // exception, with its code, and so does everything it starts (see ShellProcessJob). It starts its own programs only
    // once CodeAlta wrote to it, after this. Null elsewhere, and where the program cannot join: it then runs as before.
    private static IDisposable? TryJoinCrashJob(MxcProcess process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!Process.TryGetProcessById((int)process.Id, out Process? started)) return null;
            using (started) return ShellProcessJob.TryJoin(started);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or its handle is refused.
            return null;
        }
    }

    private static SandboxAvailability Discover()
    {
        var backend = OperatingSystem.IsWindows() ? "Windows process container" : OperatingSystem.IsMacOS() ? "macOS Seatbelt" : "Linux Bubblewrap";
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture != Architecture.Arm64)
            return SandboxAvailability.Unavailable(backend, "the sandbox needs a Mac with Apple silicon.", null);
        try
        {
            var support = MxcPlatform.GetPlatformSupport();
            if (!support.IsSupported) return SandboxAvailability.Unavailable(backend, support.Reason ?? "this system has no supported container.", SetupHint());
            var backends = MxcPlatform.GetAvailableBackends();
            if (OperatingSystem.IsWindows())
            {
                var container = backends.FirstOrDefault(static item => item.Backend == ContainmentBackend.ProcessContainer);
                if (container is not { Tier: IsolationTier.BaseContainer } || !container.Capabilities.Contains(BackendCapability.FilesystemDeniedPaths))
                    return SandboxAvailability.Unavailable(backend, "this version of Windows has no native process container.", SetupHint());
                var proxy = container.Capabilities.Contains(BackendCapability.IdentitylessLoopbackProxy);
                return new(true, backend, proxy ? null : "This version of Windows cannot filter the hosts of a sandbox.", proxy ? null : SetupHint(),
                    proxy ? new HashSet<SandboxNetwork> { SandboxNetwork.Off, SandboxNetwork.Hosts, SandboxNetwork.On } : new HashSet<SandboxNetwork> { SandboxNetwork.Off, SandboxNetwork.On });
            }

            if (OperatingSystem.IsLinux())
            {
                if (!backends.Any(static item => item.Backend == ContainmentBackend.Bubblewrap))
                    return SandboxAvailability.Unavailable(backend, "bubblewrap (`bwrap` 0.5 or later) is not installed or cannot create user namespaces.", SetupHint());
                // Any network but none goes through slirp4netns, which mxc looks for on PATH.
                if (!OnPath("slirp4netns"))
                    return new(true, backend, "Without `slirp4netns`, a sandbox has no network at all.", "Install the `slirp4netns` package for the network of the profiles.", new HashSet<SandboxNetwork> { SandboxNetwork.Off });
                return LinuxNetworkNamespaces.Check(FindOnPath) is { } refused
                    ? new(true, backend, refused.Reason, refused.Setup, new HashSet<SandboxNetwork> { SandboxNetwork.Off })
                    : new(true, backend, null, null, new HashSet<SandboxNetwork> { SandboxNetwork.Off, SandboxNetwork.Hosts, SandboxNetwork.On });
            }

            return backends.Any(static item => item.Backend == ContainmentBackend.Seatbelt)
                ? new(true, backend, null, null, new HashSet<SandboxNetwork> { SandboxNetwork.Off, SandboxNetwork.Hosts, SandboxNetwork.On })
                : SandboxAvailability.Unavailable(backend, "Seatbelt is not available (macOS 15 or later is needed).", null);
        }
        catch (Exception exception) when (exception is MxcException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return SandboxAvailability.Unavailable(backend, $"the container library did not load ({exception.Message}).", null);
        }
    }

    private static string? SetupHint()
        => OperatingSystem.IsWindows() ? "Install the Windows updates: Windows 11 24H2 or 25H2 with the August 2026 update (build 26100.9278 or 26200.9278) or later is needed."
            : OperatingSystem.IsLinux() ? "Install `bubblewrap` (0.5 or later) and `slirp4netns`, and allow unprivileged user namespaces (on Ubuntu 24.04 and later, an AppArmor profile for `bwrap` and one for `unshare`: see A sandboxed session runs nothing in Troubleshooting)."
            : null;

    private static bool OnPath(string program) => FindOnPath(program) is not null;

    private static string? FindOnPath(string program)
        => (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists);
}
