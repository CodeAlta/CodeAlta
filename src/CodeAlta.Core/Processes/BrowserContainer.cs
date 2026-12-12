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
public sealed record BrowserContainerLaunch(string Executable, IReadOnlyList<string> Arguments, bool Firefox, string Profile, string Uploads, string Proxy);

/// <summary>The standard streams of the relay and the container that owns them.</summary>
/// <param name="Input">What the host writes.</param>
/// <param name="Output">What the host reads.</param>
/// <param name="Kill">Ends the container, interrupting even synchronous pipe I/O.</param>
/// <param name="Owner">Releases the container.</param>
public sealed record BrowserRelayProcess(Stream Input, Stream Output, Action Kill, IAsyncDisposable Owner) : IAsyncDisposable
{
    /// <inheritdoc />
    public ValueTask DisposeAsync() => Owner.DisposeAsync();
}
