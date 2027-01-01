using NeoAstra;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Loads the page of a window again when its web process ended. The system ends that process on its own: WebKit does
/// it to a page that takes more than its memory limit while nobody sees the window, such as behind the lock screen.
/// The view stays, but shows an empty white rectangle until a document is loaded into it.
/// </summary>
internal sealed class DesktopPageRecovery
{
    /// <summary>How many times a page is loaded again within <see cref="Period"/>: one that ends each time it loads is left alone.</summary>
    internal const int MaximumReloads = 3;

    /// <summary>The time over which the reloads are counted.</summary>
    internal static readonly TimeSpan Period = TimeSpan.FromMinutes(1);

    private readonly Action _load;
    private readonly TimeProvider _time;
    private readonly Queue<long> _reloads = new();
    private readonly Dictionary<NeoProcessFailureKind, long> _told = [];

    /// <summary>Creates the recovery of a page over what a test gives.</summary>
    /// <param name="load">Loads the page again.</param>
    /// <param name="time">The clock the reloads are counted with.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    internal DesktopPageRecovery(Action load, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(time);
        (_load, _time) = (load, time);
    }

    /// <summary>Loads the page of a view again each time its web process ends.</summary>
    /// <param name="view">The view that fills a window of the application.</param>
    /// <param name="dispatcher">The dispatcher of the thread of the window.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    internal static void Follow(global::NeoAstra.NeoAstra view, NeoDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(dispatcher);
        // Not a reload: after the end of the process, WebKit does it as a navigation of the history, which the views of
        // the application refuse (see DesktopWindowChrome.ViewOptions), and the window stays white.
        var recovery = new DesktopPageRecovery(() => _ = view.NavigateAsync(DocumentOf(view.Source)).AsTask(), TimeProvider.System);
        view.ProcessFailed += (_, failure) =>
        {
            // Once the browser is done telling the failure, and every other handler of it has run.
            try { dispatcher.Post(() => recovery.Recover(failure)); }
            catch (ObjectDisposedException) { /* The application is ending. */ }
        };
    }

    /// <summary>Gives the document to load into a view that lost its page.</summary>
    /// <param name="shown">The address the view showed last; null when it showed none.</param>
    /// <returns>That document when it is one of the application, the start-up screen included; the application otherwise.</returns>
    internal static Uri DocumentOf(Uri? shown)
        => shown is not null && DesktopApplication.IsApplicationDocument(shown) ? shown : DesktopApplication.ApplicationDocument;

    /// <summary>Whether a kind of failure was not told within <see cref="Period"/>: a page that stays slow to answer fails again and again.</summary>
    /// <param name="kind">What failed.</param>
    /// <returns>Whether the log gets it.</returns>
    internal bool IsNews(NeoProcessFailureKind kind)
    {
        if (_told.TryGetValue(kind, out var told) && _time.GetElapsedTime(told) < Period) return false;
        _told[kind] = _time.GetTimestamp();
        return true;
    }

    /// <summary>Loads the page again when a failure took its document away.</summary>
    /// <param name="failure">What failed.</param>
    /// <returns>
    /// True when the page is loading again. False when its document still runs, when the view cannot load one any more,
    /// or when the page already ended <see cref="MaximumReloads"/> times within <see cref="Period"/>.
    /// </returns>
    internal bool Recover(NeoProcessFailedEventArgs failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var logger = LogManager.IsInitialized ? LogManager.GetLogger(Rpc.BootService.PageLoggerName) : null;
        // A process that only drew subframes, or that is slow to answer, leaves the document running. The log has it: a
        // window that draws badly or stands still may come from it.
        if (failure is not { Kind: NeoProcessFailureKind.WebProcessExited, RecoveryAction: NeoProcessRecoveryAction.RecreateView })
        {
            if (IsNews(failure.Kind)) logger?.Warn($"A process of the web view failed: {failure.Kind}{(failure.IsCrash ? ", crashed" : "")} (code {failure.NativeCode}{(failure.ProcessDescription is { Length: > 0 } process ? $", {process}" : "")})");
            return false;
        }

        while (_reloads.TryPeek(out var oldest) && _time.GetElapsedTime(oldest) >= Period) _reloads.Dequeue();
        if (_reloads.Count >= MaximumReloads)
        {
            logger?.Error($"The web process of a window ended again (code {failure.NativeCode}); its page is not loaded any more");
            return false;
        }

        _reloads.Enqueue(_time.GetTimestamp());
        logger?.Warn($"The web process of a window ended (code {failure.NativeCode}); its page is loaded again");
        try
        {
            _load();
            return true;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or NeoAstraException or InvalidOperationException)
        {
            logger?.Warn(exception, "The page of a window could not be loaded again");
            return false;
        }
    }
}
