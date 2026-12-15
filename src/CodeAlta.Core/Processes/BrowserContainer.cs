namespace CodeAlta.Core.Processes;

/// <summary>The two capabilities of a contained browser. Only the session worker can open a project file.</summary>
/// <param name="TemporaryDirectory">Where the session worker saves unnamed files.</param>
/// <param name="Start">Starts a dedicated browser relay, never a session worker with project access.</param>
/// <param name="Transfer">Reads bytes from a file, or writes the supplied bytes, in the session worker.</param>
public sealed record BrowserContainer(string TemporaryDirectory,
    Func<BrowserContainerLaunch, CancellationToken, Task<BrowserRelayProcess>> Start,
    Func<string, string, byte[]?, CancellationToken, Task<byte[]>> Transfer)
{
    /// <summary>Maximum binary payload before the worker protocol encodes it in JSON.</summary>
    public const int MaximumFileBytes = 64 * 1024 * 1024;
}

/// <summary>What the browser plugin asks the container to start.</summary>
/// <param name="Executable">The installed browser.</param>
/// <param name="Arguments">Arguments, including the private profile and debugging transport.</param>
/// <param name="Firefox">Bridge the Firefox WebSocket instead of Chromium's pipe.</param>
/// <param name="Profile">A new temporary profile.</param>
/// <param name="Uploads">A folder of staged files, not their sources.</param>
/// <param name="Proxy">The session proxy, as host:port.</param>
public sealed record BrowserContainerLaunch(string Executable, IReadOnlyList<string> Arguments, bool Firefox, string Profile, string Uploads, string Proxy)
{
    /// <summary>
    /// Optional short private temporary directory for backends without a private <c>/tmp</c> (such as macOS Seatbelt),
    /// keeping Chromium's ProcessSingleton socket within POSIX <c>sun_path</c> limits.
    /// </summary>
    public string? TempDirectory { get; init; }
}

/// <summary>Bounded diagnostics captured from a contained browser relay and its container.</summary>
/// <param name="StandardError">Bounded tail of container and relay standard error, if any.</param>
/// <param name="ContainerExitCode">Exit code of the container process once exited, if known.</param>
public sealed record BrowserRelayDiagnostics(string? StandardError, int? ContainerExitCode)
{
    /// <summary>Formats a process exit code with POSIX signal names or Windows hex status when applicable.</summary>
    /// <param name="subject">What exited, e.g. <c>Browser</c> or <c>Container</c>.</param>
    /// <param name="exitCode">The exit code, or null if unavailable.</param>
    /// <returns>A human-readable status sentence.</returns>
    public static string FormatExitStatus(string subject, int? exitCode)
        => FormatExitStatus(subject, exitCode, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    internal static string FormatExitStatus(string subject, int? exitCode, bool isWindows, bool isMacOS)
    {
        if (exitCode is not { } code) return $"{subject} exited unexpectedly.";
        if (!isWindows && code > 128 && code <= 128 + (isMacOS ? 31 : 64))
        {
            var signal = code - 128;
            var name = signal switch
            {
                1 => "SIGHUP",
                2 => "SIGINT",
                3 => "SIGQUIT",
                4 => "SIGILL",
                5 => "SIGTRAP",
                6 => "SIGABRT",
                7 when !isMacOS => "SIGBUS",
                8 => "SIGFPE",
                9 => "SIGKILL",
                10 when isMacOS => "SIGBUS",
                11 => "SIGSEGV",
                12 when isMacOS => "SIGSYS",
                13 => "SIGPIPE",
                14 => "SIGALRM",
                15 => "SIGTERM",
                31 when !isMacOS => "SIGSYS",
                _ => null,
            };
            return name is not null
                ? $"{subject} exited with code {code} ({name})."
                : $"{subject} exited with code {code} (signal {signal}).";
        }

        if (isWindows && code < 0)
        {
            return $"{subject} exited with code {code} (0x{(uint)code:X8}).";
        }

        return $"{subject} exited with code {code}.";
    }
}

/// <summary>The standard streams of the relay and the container that owns them.</summary>
/// <param name="Input">What the host writes.</param>
/// <param name="Output">What the host reads.</param>
/// <param name="Kill">Ends the container, interrupting even synchronous pipe I/O.</param>
/// <param name="Owner">Releases the container.</param>
public sealed record BrowserRelayProcess(Stream Input, Stream Output, Action Kill, IAsyncDisposable Owner) : IAsyncDisposable
{
    /// <summary>
    /// Gets an optional callback that reads bounded diagnostic output captured from the container and relay standard error,
    /// waiting up to the given duration for an exiting relay to finish flushing.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task<BrowserRelayDiagnostics>>? ReadDiagnostics { get; init; }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Owner.DisposeAsync();
}
