using System.Diagnostics;
using System.Text;
using CodeAlta.Core.Processes;

namespace CodeAlta.Browser.Launch;

/// <summary>A failure to start a browser, with what the browser wrote, for the agent and the log.</summary>
internal sealed class BrowserLaunchException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A browser CodeAlta started: its process, the folder of a temporary profile to delete when it ends, and the last
/// lines it wrote, which say why a start failed.
/// </summary>
internal sealed class BrowserProcess : IAsyncDisposable
{
    private const int KeptLines = 40;

    private readonly ChildProcess _child;
    private readonly Queue<string> _lines = new();
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _reading = new();
    private int _disposed;

    private BrowserProcess(ChildProcess child, string? temporaryProfile)
    {
        _child = child;
        TemporaryProfile = temporaryProfile;
    }

    /// <summary>Gets the folder of the temporary profile, deleted with the process; or null for a profile that stays.</summary>
    public string? TemporaryProfile { get; }

    /// <summary>Gets the id of the process.</summary>
    public int Id => _child.Id;

    /// <summary>Gets a task that completes when the process exits.</summary>
    public Task Exited => _exited.Task;

    /// <summary>Gets whether the process exited.</summary>
    public bool HasExited => _exited.Task.IsCompleted;

    /// <summary>Raised for each line the browser writes, on a thread of the process reader.</summary>
    public event Action<string>? Line;

    /// <summary>Starts a program with its arguments as a list, never through a shell, with its output read here.</summary>
    /// <exception cref="BrowserLaunchException">The program could not be started.</exception>
    public static BrowserProcess Start(string program, IReadOnlyList<string> arguments, string? temporaryProfile, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var info = new ProcessStartInfo(program)
        {
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                if (value is null) info.Environment.Remove(name);
                else info.Environment[name] = value;
            }
        }

        ChildProcess child;
        try
        {
            child = ChildProcess.Start(info, ChildProcessStreams.Output | ChildProcessStreams.Error);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new BrowserLaunchException($"{program} could not be started: {exception.Message}", exception);
        }

        var browser = new BrowserProcess(child, temporaryProfile);
        _ = browser.ReadLinesAsync();
        _ = browser.WatchExitAsync();
        return browser;
    }

    // The lines of both outputs, until the browser ends or is let go.
    private async Task ReadLinesAsync()
    {
        try
        {
            await foreach (var line in _child.ReadAllLinesAsync(_reading.Token).ConfigureAwait(false)) Record(line.Content);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // It was let go, or its outputs closed with it.
        }
    }

    private async Task WatchExitAsync()
    {
        try
        {
            await _child.WaitForExitAsync(_reading.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // It was let go, and runs on.
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // It can no longer be asked: it is gone.
        }

        _exited.TrySetResult();
    }

    /// <summary>Gets the last lines the browser wrote.</summary>
    public string Output()
    {
        lock (_gate) return string.Join('\n', _lines);
    }

    private void Record(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line.Length > 500 ? line[..500] : line);
            while (_lines.Count > KeptLines) _lines.Dequeue();
        }

        Line?.Invoke(line);
    }

    /// <summary>Waits for the process to exit by itself for a while, then ends it and what it started.</summary>
    public async Task StopAsync(TimeSpan grace)
    {
        await _child.StopAsync(grace, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (TemporaryProfile is not null) await DeleteDirectoryAsync(TemporaryProfile).ConfigureAwait(false);
    }

    /// <summary>Deletes a folder, retrying while the browser's last helpers release its files.</summary>
    internal static async Task DeleteDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Lets the browser run on without CodeAlta: the user's own browser, which CodeAlta started on their profile, is never ended.</summary>
    public void Release()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _reading.Cancel();
        _reading.Dispose();
        _child.Dispose();
    }

    /// <summary>Ends the browser at once, and deletes its temporary profile.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        if (_child.HasExited) _exited.TrySetResult();
        _reading.Cancel();
        _reading.Dispose();
        _child.Dispose();
    }
}
