using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop;

/// <summary>
/// Applies the archive policies of sessions while the desktop runs: once the window restored what it shows, then every
/// hour, so that the runs of an automation are archived without a restart. A pass that archived, kept or skipped something
/// writes one line of the log. It is joined before the host releases its dependencies.
/// </summary>
internal sealed class DesktopSessionArchivePolicies : IAsyncDisposable
{
    /// <summary>How often the policies are applied once the window is restored.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly CancellationTokenSource _shutdown = new();
    private readonly Action<string>? _log;
    private readonly Task _work;
    private int _disposed;

    internal DesktopSessionArchivePolicies(CodeAltaHost host, Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? automationNames, Action<string>? log)
        : this(new SessionArchivePolicyService(host.RuntimeService, new CodeAltaConfigStore(host.CatalogOptions), host.SpaceCatalog, host.RetentionProtection,
            automationNames, host.Commands), host.RetentionProtection, TimeSpan.FromSeconds(30), Interval, log)
    {
    }

    /// <param name="log">Writes a line to the log of the application; null to log nothing.</param>
    internal DesktopSessionArchivePolicies(SessionArchivePolicyService service, SessionRetentionProtection protection, TimeSpan restorationTimeout, TimeSpan interval,
        Action<string>? log = null)
    {
        Service = service;
        _log = log;
        _work = RunAsync(protection, restorationTimeout, interval);
    }

    /// <summary>Gets the service that applies the policies.</summary>
    internal SessionArchivePolicyService Service { get; }

    private async Task RunAsync(SessionRetentionProtection protection, TimeSpan restorationTimeout, TimeSpan interval)
    {
        try
        {
            // Nothing is archived before the window said what it shows and the bookmarks were read: until then the pass keeps every session.
            try { await protection.WaitForReadyAsync(_shutdown.Token).WaitAsync(restorationTimeout, _shutdown.Token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            using var timer = new PeriodicTimer(interval);
            do
            {
                var pass = await Service.RunOnceAsync(DateTimeOffset.UtcNow, _shutdown.Token).ConfigureAwait(false);
                if (pass.ToLogLine() is { } line) _log?.Invoke(line);
            }
            while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            await _work.ConfigureAwait(false);
            _shutdown.Dispose();
        }
        else await _work.ConfigureAwait(false);
    }
}
