using NeoAstra;
using NeoAstra.Desktop;
using NeoAstra.Desktop.Dialogs;
using NeoAstra.Desktop.Menus;
using NeoAstra.Desktop.Tray;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>What a request to close the window, or to exit, leads to.</summary>
internal enum DesktopCloseAction
{
    /// <summary>The window is hidden; the application keeps running behind its tray icon.</summary>
    Hide,

    /// <summary>The page asks whether the application keeps running behind its tray icon or exits.</summary>
    Ask,

    /// <summary>The page is asked to exit: it has its own questions first (unsaved files), then asks to exit.</summary>
    RequestExit,

    /// <summary>The page asks first: sessions are running, or terminals run a command, and exiting stops them.</summary>
    ConfirmExit,

    /// <summary>
    /// The application exits without a question once no session is at work: it was started by another program, which
    /// exits it (see <see cref="DesktopLaunchOptions.Automated"/>).
    /// </summary>
    ExitWhenIdle,

    /// <summary>The application exits.</summary>
    Exit,
}

/// <summary>
/// A notice for the page: <c>exit-requested</c> (the tray's Exit, or a closed window that cannot stay hidden),
/// <c>confirm-exit</c>, which carries the number of running sessions and of terminals that run a command,
/// <c>exit-pending</c> (an automated start exits once the sessions at work it carries end),
/// <c>confirm-close</c> (the window was closed, and the user has not said yet what that does),
/// <c>close-tab</c> (the native menu asks the page to close its focused tab, not the window),
/// <c>entry-added</c> (the application was just added to the desktop's applications),
/// <c>sessions-changed</c> (something outside the window may have created or changed sessions),
/// <c>external-editor</c> (the user chose another external editor), <c>show-project</c> (a start of <c>alta</c> added
/// the project <c>ProjectId</c>, with <c>SpaceId</c> a space it joined: the page selects it), <c>show-session</c> (the
/// user opened the notification of the session <c>SessionId</c>: the page opens it), <c>files-dropped</c> (files or
/// folders were dropped on the window, <c>Drop</c>: the page attaches them to the prompt under the point) and
/// <c>dialog-problem</c> (the <c>Dialog</c> the page asked for, <c>files</c>, could not be shown: <c>Problem</c> is
/// <c>unavailable</c> where the desktop has none, or <c>failed</c>).
/// </summary>
internal sealed record DesktopShellEvent(string Kind, int RunningSessions, int BusyTerminals = 0, int SessionWidth = 0, string? SessionId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ProjectId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SpaceId = null)
{
    /// <summary>The files and folders of a <c>files-dropped</c> notice.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesktopShellDrop? Drop { get; init; }

    /// <summary>The dialog of a <c>dialog-problem</c> notice: <c>files</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Dialog { get; init; }

    /// <summary>What went wrong with the dialog of a <c>dialog-problem</c> notice: <c>unavailable</c> or <c>failed</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Problem { get; init; }

    /// <summary>The key chord of a <c>browser-shortcut</c> notice, as NeoAstra writes it (<c>Ctrl+Shift+P</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Chord { get; init; }

    /// <summary>The new session and optional prefilled prompt of an <c>open-new-session</c> notice.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesktopShellNewSession? NewSession { get; init; }

    /// <summary>The unknown folder confirmation of a <c>deep-link-confirm-folder</c> notice.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesktopShellDeepLinkConfirm? DeepLinkConfirm { get; init; }

    /// <summary>The rejection details of a <c>deep-link-rejected</c> notice.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DesktopShellDeepLinkRejected? DeepLinkRejected { get; init; }

    /// <summary>The prompt popup delay, in milliseconds, of a <c>prompt-popup-delay</c> notice.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? PromptPopupDelay { get; init; }
}

/// <summary>Opens a new session (never auto-sent) in a project or global chat with an optional prefilled prompt.</summary>
internal sealed record DesktopShellNewSession(
    string? ProjectId,
    string? SpaceId,
    string? Prompt,
    bool ExternalLink,
    bool PromptTruncated = false,
    int OriginalPromptLength = 0);

/// <summary>Asks the user to confirm adding an unknown folder requested by an external <c>codealta://</c> link.</summary>
internal sealed record DesktopShellDeepLinkConfirm(
    string RequestId,
    string Folder,
    string? SpaceName,
    string? Prompt,
    bool PromptTruncated = false,
    int OriginalPromptLength = 0);

/// <summary>Reports why an external <c>codealta://</c> link was refused or could not be opened.</summary>
internal sealed record DesktopShellDeepLinkRejected(string Reason, string Message);

/// <summary>What was dropped on a window from the file manager, for the page of that window.</summary>
/// <param name="X">Where, in CSS pixels from the left of the page.</param>
/// <param name="Y">Where, in CSS pixels from the top of the page.</param>
/// <param name="Folders">The full paths of the dropped folders.</param>
/// <param name="Files">The dropped files, which the page reads with <c>readDroppedFile</c>.</param>
internal sealed record DesktopShellDrop(int X, int Y, string[] Folders, DesktopShellDroppedFile[] Files);

/// <summary>A dropped file, by an id: the page never has its path.</summary>
/// <param name="Id">What the page reads it with, once.</param>
/// <param name="Name">Its name, without its folder.</param>
/// <param name="Size">Its size in bytes when it was dropped; <see cref="int.MaxValue"/> for a larger file.</param>
internal sealed record DesktopShellDroppedFile(string Id, string Name, int Size);

/// <summary>
/// How the application lives beyond its window: an icon in the notification area (the menu bar on macOS, the
/// status area on Linux) with <c>Open</c> and <c>Exit</c>, the application's menu bar on macOS, a window that
/// can be closed without exiting (the user is asked until an answer is remembered), and a question before an
/// exit that would stop running sessions.
/// </summary>
internal sealed class DesktopShell
{
    internal const string OpenCommand = "codealta.shell.open";
    internal const string ExitCommand = "codealta.shell.exit";

    private readonly NeoWindow _window;
    private readonly DesktopWindowUnminimize _unminimize;
    private readonly NeoDispatcher _dispatcher;
    private readonly DesktopPreferencesWriter _writer;
    private readonly Action _exit;
    private readonly Lock _gate = new();
    private readonly Lock _keepAwakeApply = new();
    private readonly Lock _deepLinksApply = new();
    private (bool Enabled, string? Server)? _appliedLinks;
    private readonly Lock _widthNotices = new();
    // The pages that watch, each with the label of the view of its window: the questions of an exit go to the main one.
    private readonly List<(string Label, Action<DesktopShellEvent> Watcher)> _watchers = [];
    // The width some sessions are shown with instead of the user's setting: what `alta appearance set` changes.
    private readonly Dictionary<string, int> _sessionWidths = new(StringComparer.OrdinalIgnoreCase);
    private DesktopPreferences _preferences;
    private bool _tray;
    private bool _commands;
    private bool _exiting;
    private bool _exitPending;
    private bool _entryAdded;
    // Notices for the main page that arrived before any page watched (cold start: show-project, show-session, deep links).
    private readonly Queue<DesktopShellEvent> _pendingShows = new();
    private const int MaxPendingShows = 8;
    private int _pickingFolder;

    /// <param name="window">The main window.</param>
    /// <param name="dispatcher">The dispatcher of the window's thread.</param>
    /// <param name="dataRoot">Where the preferences are kept.</param>
    /// <param name="exit">Starts the application's shutdown; called once.</param>
    internal DesktopShell(NeoWindow window, NeoDispatcher dispatcher, string dataRoot, Action exit)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentNullException.ThrowIfNull(exit);
        _window = window;
        _unminimize = DesktopWindowUnminimize.Follow(window);
        _dispatcher = dispatcher;
        _exit = exit;
        _preferences = DesktopPreferences.Load(dataRoot).AtStart();
        _writer = new(dataRoot, () => { lock (_gate) return _preferences; });
    }

    /// <summary>Creates a headless shell backed only by <paramref name="dataRoot"/> preferences (for unit tests).</summary>
    internal DesktopShell(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _window = null!;
        _unminimize = null!;
        _dispatcher = null!;
        _exit = static () => { };
        _preferences = DesktopPreferences.Load(dataRoot).AtStart();
        _writer = new(dataRoot, () => { lock (_gate) return _preferences; });
    }

    /// <summary>The number of sessions with a run in flight; zero until there is a host to ask.</summary>
    internal Func<int>? RunningSessions { get; set; }

    /// <summary>The number of terminals whose shell runs a command; zero until there are terminals to ask.</summary>
    internal Func<int>? BusyTerminals { get; set; }

    /// <summary>
    /// Whether another program started the application and exits it: a close or an exit asks nothing, never hides the
    /// window, and waits until no session is at work.
    /// </summary>
    internal bool Automated { get; init; }

    /// <summary>How often an exit that waits for the sessions looks at them again.</summary>
    internal TimeSpan IdlePoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The desktop's dialogs; null until the desktop services have started.</summary>
    internal NeoAstra.Desktop.Dialogs.INeoDialogs? Dialogs { get; set; }

    /// <summary>
    /// Lets the user choose a folder with the dialog of the operating system, over the main window. One
    /// dialog is shown at a time.
    /// </summary>
    /// <param name="title">The title of the dialog.</param>
    /// <param name="initialDirectory">The folder shown first, when it exists.</param>
    /// <param name="cancellationToken">Cancels the wait where the platform dialog can be canceled.</param>
    /// <returns>The pick, or null while another folder dialog is open.</returns>
    internal async Task<DesktopFolderPick?> PickFolderAsync(string title, string? initialDirectory, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _pickingFolder, 1, 0) != 0) return null;
        try
        {
            return await DesktopFolderPicker.PickAsync(DialogOwner?.Invoke() ?? _window, Dialogs, title, initialDirectory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _pickingFolder, 0);
        }
    }

    /// <summary>
    /// Lets the user choose one file of a kind with the dialog of the operating system. Choosing opens nothing: the
    /// page decides what the file is for. One dialog is shown at a time.
    /// </summary>
    /// <param name="title">The title of the dialog.</param>
    /// <param name="kind">The name of the kind of file, such as <c>Zip</c>.</param>
    /// <param name="extension">Its extension, without a dot.</param>
    /// <param name="initialDirectory">The folder shown first, when it exists.</param>
    /// <param name="cancellationToken">Cancels the wait where the platform dialog can be canceled.</param>
    /// <returns>The pick, whose path is the file; null while another dialog is open.</returns>
    internal Task<DesktopFolderPick?> PickFileAsync(string title, string kind, string extension, string? initialDirectory, CancellationToken cancellationToken)
        => PickFileAsync(title, kind, [extension], initialDirectory, cancellationToken);

    internal async Task<DesktopFolderPick?> PickFileAsync(string title, string kind, IReadOnlyList<string> extensions, string? initialDirectory, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _pickingFolder, 1, 0) != 0) return null;
        try
        {
            return await DesktopFolderPicker.PickFileAsync(DialogOwner?.Invoke() ?? _window, Dialogs, title, kind, extensions, DesktopFolderPicker.ExistingDirectory(initialDirectory),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _pickingFolder, 0);
        }
    }

    /// <summary>
    /// Lets the user choose where to save a file with the dialog of the operating system: its full path, or null when they
    /// cancel, when another dialog is open or when this system has none. Choosing writes nothing.
    /// </summary>
    /// <param name="title">The title of the dialog.</param>
    /// <param name="suggestedName">The name of the file the dialog proposes.</param>
    /// <param name="kind">The name of the kind of file, such as <c>CSV</c>.</param>
    /// <param name="extension">Its extension, without a dot.</param>
    /// <param name="cancellationToken">Cancels the wait where the platform dialog can be canceled.</param>
    /// <returns>The chosen path, or null.</returns>
    internal async Task<string?> ChooseSavePathAsync(string title, string suggestedName, string kind, string extension, CancellationToken cancellationToken)
    {
        if (Dialogs is not { } dialogs || Interlocked.CompareExchange(ref _pickingFolder, 1, 0) != 0) return null;
        try
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            var initial = DesktopFolderPicker.ExistingDirectory(downloads);
            var result = await dialogs.SaveFileAsync(new NeoFileDialogOptions
            {
                Owner = DialogOwner?.Invoke() ?? _window, Title = title, SuggestedFileName = suggestedName, InitialDirectory = initial,
                Filters = [new NeoFileDialogFilter(kind, [extension])], Scope = new NeoFileScope(DesktopFolderPicker.Roots(initial)),
            }, cancellationToken).ConfigureAwait(false);
            return result.Status == NeoDesktopStatus.Success && result.Value is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : null;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            Volatile.Write(ref _pickingFolder, 0);
        }
    }

    /// <summary>The window a dialog opens over: the one the user used last; null for the main one.</summary>
    internal Func<NeoWindow?>? DialogOwner { get; set; }

    /// <summary>The label of the view of the window the user used last, which a menu command of its tab goes to; null for the main one.</summary>
    internal Func<string>? FocusedLabel { get; set; }

    /// <summary>Shows the secondary windows again (true), or hides them with the main one (false); null without any.</summary>
    internal Action<bool>? SecondaryWindowsVisible { get; set; }

    /// <summary>What closing the window does: a question, until the user's answer is remembered.</summary>
    internal DesktopCloseBehavior OnClose { get { lock (_gate) return _preferences.OnClose; } }

    /// <summary>
    /// True when this start added the application to the desktop (the Start Menu, the Applications folder,
    /// the applications menu): the page says so once.
    /// </summary>
    internal bool EntryAdded { get { lock (_gate) return _entryAdded; } }

    /// <summary>Records that the application was just added to the desktop, and tells the page.</summary>
    internal void NotifyEntryAdded()
    {
        lock (_gate) _entryAdded = true;
        Publish(new("entry-added", 0));
    }

    /// <summary>
    /// Tells the page that something outside it may have created or changed sessions (a command of a client of
    /// the MCP server): it reads its list again.
    /// </summary>
    internal void NotifySessionsChanged() => Publish(new("sessions-changed", 0));

    /// <summary>
    /// Tells the page that the plugins of a package were started, replaced or stopped: it reads again their
    /// commands, their shortcuts, their pickers and what they show.
    /// </summary>
    internal void NotifyPluginsChanged() => Publish(new("plugins-changed", 0));

    /// <summary>
    /// Tells the page that the uses of secrets that ask before use that wait for the user changed: its prompt reads them again
    /// (<c>secrets.pending</c>).
    /// </summary>
    internal void NotifySecretsPending() => Publish(new("secrets-pending", 0));

    /// <summary>
    /// Shows the window and tells the page to select a project that a start of <c>alta</c> added (<c>show-project</c>),
    /// with a space it joined. While no page watches (the application starts), the notice waits for the first one.
    /// </summary>
    internal void ShowProject(string projectId, string? spaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ShowInMainPage(new DesktopShellEvent("show-project", 0, ProjectId: projectId, SpaceId: spaceId));
    }

    /// <summary>
    /// Shows the window and tells the page to open a session (<c>show-session</c>): the user opened its notification. While
    /// no page watches (the application starts), the notice waits for the first one.
    /// </summary>
    internal void ShowSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ShowInMainPage(new DesktopShellEvent("show-session", 0, SessionId: sessionId));
    }

    /// <summary>
    /// Shows the window and tells the page to open a new session with an optional prefilled prompt (<c>open-new-session</c>).
    /// Never sends automatically.
    /// </summary>
    internal void OpenNewSession(DesktopShellNewSession request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ShowInMainPage(new DesktopShellEvent("open-new-session", 0, ProjectId: request.ProjectId, SpaceId: request.SpaceId) { NewSession = request });
    }

    /// <summary>
    /// Shows the window and asks the user to confirm adding an unknown folder from an external <c>codealta://</c> link.
    /// </summary>
    internal void ConfirmDeepLinkFolder(DesktopShellDeepLinkConfirm confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        ShowInMainPage(new DesktopShellEvent("deep-link-confirm-folder", 0) { DeepLinkConfirm = confirm });
    }

    /// <summary>
    /// Shows the window and informs the user that an external <c>codealta://</c> link was refused or invalid.
    /// </summary>
    internal void RejectDeepLink(DesktopShellDeepLinkRejected rejected)
    {
        ArgumentNullException.ThrowIfNull(rejected);
        ShowInMainPage(new DesktopShellEvent("deep-link-rejected", 0) { DeepLinkRejected = rejected });
    }

    internal Action? DeepLinksDisabled { get; set; }

    /// <summary>
    /// Tells the session's window to show the built-in browser beside the session (<c>show-browser</c>):
    /// the user opened it, or an agent began to browse in it. The window is not brought to the front: the user may be
    /// elsewhere while an agent works.
    /// </summary>
    internal void ShowBrowser(string label, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        PublishTo(label, new DesktopShellEvent("show-browser", 0, SessionId: sessionId));
    }

    /// <summary>
    /// Tells the window holding the browser to close the built-in browser tab of a session (<c>hide-browser</c>) after its tabs were closed.
    /// </summary>
    internal void HideBrowser(string label, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        PublishTo(label, new DesktopShellEvent("hide-browser", 0, SessionId: sessionId));
    }

    /// <summary>
    /// Tells the pages of a window that its built-in browser took a key chord of their shortcuts from its page
    /// (<c>browser-shortcut</c>): they press it again as a key of their own. The window has the keyboard back.
    /// </summary>
    /// <param name="label">The label of the view of the window.</param>
    /// <param name="chord">The key chord, as NeoAstra writes it.</param>
    internal void PressShortcut(string label, string chord)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(chord);
        PublishTo(label, new DesktopShellEvent("browser-shortcut", 0) { Chord = chord });
    }

    private void ShowInMainPage(DesktopShellEvent notice)
    {
        Action<DesktopShellEvent>[] watchers;
        lock (_gate)
        {
            watchers = [.. _watchers.Where(static entry => entry.Label == Windows.DesktopWindows.MainLabel).Select(static entry => entry.Watcher)];
            if (watchers.Length == 0)
            {
                while (_pendingShows.Count >= MaxPendingShows) _pendingShows.Dequeue();
                _pendingShows.Enqueue(notice);
            }
        }

        foreach (var watcher in watchers) watcher(notice);
        Show();
    }

    /// <summary>Whether the tray icon exists: without it a hidden window could not be brought back.</summary>
    internal bool TrayAvailable { get { lock (_gate) return _tray; } }

    /// <summary>
    /// True once the workspace runs behind the window. Before that (start-up, the repair of a configuration
    /// file) there is nothing to keep running: closing the window exits.
    /// </summary>
    internal bool HasWorkspace { get; set; }

    /// <summary>
    /// Whether a closed window can stay hidden: there is a workspace to keep, and a tray icon to bring the
    /// window back or, on macOS, the Dock icon, which every running application keeps.
    /// </summary>
    internal bool CanHide => HasWorkspace && (TrayAvailable || OperatingSystem.IsMacOS());

    /// <summary>
    /// What a close request leads to. Only what the user asks for can hide the window or wait for an answer;
    /// the end of the session and anything that cannot be canceled exit at once. Where the window can stay
    /// hidden, the user chooses: asked by the page until the answer is remembered, and hidden, as by default,
    /// when no page can ask.
    /// </summary>
    internal static DesktopCloseAction Decide(NeoWindowCloseReason reason, bool canCancel, DesktopCloseBehavior onClose, bool canHide, bool hasPage)
    {
        if (!canCancel || reason is NeoWindowCloseReason.SessionEnd or NeoWindowCloseReason.System or NeoWindowCloseReason.Owner) return DesktopCloseAction.Exit;
        if (reason is NeoWindowCloseReason.User or NeoWindowCloseReason.Programmatic && canHide && onClose != DesktopCloseBehavior.Exit)
            return onClose == DesktopCloseBehavior.Ask && hasPage ? DesktopCloseAction.Ask : DesktopCloseAction.Hide;
        return DecideUserExit(hasPage);
    }

    /// <summary>
    /// What a close request leads to when another program started the application: no question and no hidden window,
    /// an exit once no session is at work; the end of the session and anything that cannot be canceled exit at once.
    /// </summary>
    internal static DesktopCloseAction DecideAutomated(NeoWindowCloseReason reason, bool canCancel)
        => !canCancel || reason is NeoWindowCloseReason.SessionEnd or NeoWindowCloseReason.System or NeoWindowCloseReason.Owner
            ? DesktopCloseAction.Exit
            : DesktopCloseAction.ExitWhenIdle;

    /// <summary>What Exit in the tray leads to: the page's own exit, or an exit at once when no page listens.</summary>
    internal static DesktopCloseAction DecideUserExit(bool hasPage) => hasPage ? DesktopCloseAction.RequestExit : DesktopCloseAction.Exit;

    /// <summary>What the page's exit leads to: a question while sessions run, unless it was already answered.</summary>
    internal static DesktopCloseAction DecideExit(bool confirmed, int runningSessions, bool canAsk)
        => !confirmed && runningSessions > 0 && canAsk ? DesktopCloseAction.ConfirmExit : DesktopCloseAction.Exit;

    /// <summary>
    /// Whether the application puts an icon in the notification area. Not <c>CodeAlta.app</c> on macOS, which
    /// stays in the Dock: its process is the script of the bundle that became the tool, which the menu bar no
    /// longer takes for the application the system started. It refuses the icon, AppKit asks again every
    /// second, and one of these requests can block the window's thread for good (seen on macOS 26).
    /// </summary>
    /// <param name="macOS">Whether the platform is macOS.</param>
    /// <param name="bundleIdentifier">The identifier of the bundle the process was started as; null for none.</param>
    internal static bool HasTrayIcon(bool macOS, string? bundleIdentifier) => !macOS || bundleIdentifier is null;

    /// <summary>
    /// Puts the icon in the notification area. Where the platform has none, closing the window exits, except on
    /// macOS, where the Dock keeps the application.
    /// </summary>
    internal async ValueTask StartTrayAsync(NeoDesktopServices services, bool developer)
    {
        ArgumentNullException.ThrowIfNull(services);
        try
        {
            if (services.Tray.Support.SupportLevel is NeoSupportLevel.None or NeoSupportLevel.Emulated) return;
            if (OperatingSystem.IsMacOS() && !HasTrayIcon(macOS: true, DesktopIntegration.MacRunningBundleIdentifier())) return;
            RegisterCommands(services);
            services.Tray.Activated += (_, activation) => { if (!activation.Secondary) Show(); };
            var name = DisplayName(developer);
            // Windows takes an .ico; macOS an image at the menu bar's size; Linux the application's icon.
            var icon = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "alta.ico" : OperatingSystem.IsMacOS() ? "alta-tray.png" : "alta.png");
            await services.Tray.SetAsync(new NeoTrayItemOptions
            {
                Id = developer ? "codealta-dev" : "codealta", ToolTip = name, IconPath = File.Exists(icon) ? icon : null,
                Menu =
                [
                    NeoMenuItem.Command("open", "Open " + name, OpenCommand),
                    NeoMenuItem.Separator("separator"),
                    NeoMenuItem.Command("exit", "Exit", ExitCommand),
                ],
            }).ConfigureAwait(true);
            lock (_gate) _tray = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // No status area on this desktop (a Linux session without one, say): the window is the application.
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The notification area icon is unavailable: {exception.Message}");
        }
    }

    /// <summary>
    /// Gives the application its menu bar on macOS, with the standard shortcuts; elsewhere the window has no
    /// menu. Quit is the tray's Exit, so the page's questions come first.
    /// </summary>
    internal async ValueTask StartApplicationMenuAsync(NeoDesktopServices services, bool developer)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            RegisterCommands(services);
            // A command can be activated off the window's thread, and AppKit is called only on it.
            DesktopApplicationMenu.Register(services.Menus.Commands, selector => OnWindowThread(() => { if (OperatingSystem.IsMacOS()) DesktopApplicationMenu.SendAction(selector); }),
                () => PublishTo(FocusedLabel?.Invoke() ?? Windows.DesktopWindows.MainLabel, new("close-tab", 0)));
            await services.Menus.SetMenuAsync(DesktopApplicationMenu.Target, DesktopApplicationMenu.Build(DisplayName(developer), ExitCommand)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The application menu is unavailable: {exception.Message}");
        }
    }

    // The tray's menu and the application's menu share Open and Exit; a command is registered once.
    private void RegisterCommands(NeoDesktopServices services)
    {
        lock (_gate)
        {
            if (_commands) return;
            _commands = true;
        }

        services.Menus.Commands.Register(OpenCommand, _ => { Show(); return ValueTask.CompletedTask; });
        services.Menus.Commands.Register(ExitCommand, _ => { RequestUserExit(); return ValueTask.CompletedTask; });
    }

    private static string DisplayName(bool developer) => developer ? "CodeAlta (dev)" : "CodeAlta";

    /// <summary>Answers a request to close the window; anything but an exit has canceled it.</summary>
    internal void Close(NeoWindowCloseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Cancel();
        var action = Automated ? DecideAutomated(request.Reason, request.CanCancel) : Decide(request.Reason, request.CanCancel, OnClose, CanHide, HasWatchers());
        if (action != DesktopCloseAction.Hide) Log($"Closing the window ({request.Reason}): {action}.");
        Apply(action, 0);
    }

    /// <summary>
    /// Optional native force-exit fallback evaluated before the one-shot exit guard when an earlier ordinary close
    /// left shutdown unconfirmed and no workspace page is available to offer Force exit.
    /// </summary>
    internal Func<bool>? NativeForceExitFallback { get; set; }

    /// <summary>
    /// Exit as the user asks for it outside the page (the tray's menu, <c>alta --exit</c>, a signal): the page exits in
    /// its own way, with its questions; without a page the application exits at once. An automated start asks nothing.
    /// </summary>
    internal void RequestUserExit()
    {
        if (NativeForceExitFallback?.Invoke() == true) return;
        var action = Automated ? DesktopCloseAction.ExitWhenIdle : DecideUserExit(HasWatchers());
        Log($"Exit asked outside the page (the tray, the menu, alta --exit or a signal): {action}.");
        Apply(action, 0);
    }

    /// <summary>
    /// The page's exit: the application exits, after the page's question while sessions run or terminals run a command.
    /// An automated start asks nothing and waits for the sessions instead, unless the exit is confirmed (Exit now).
    /// </summary>
    internal void RequestExit(bool confirmed)
    {
        var running = Count(RunningSessions);
        var terminals = Count(BusyTerminals);
        var action = Automated && !confirmed ? DesktopCloseAction.ExitWhenIdle : DecideExit(confirmed, running + terminals, HasWatchers());
        Log($"Exit asked by the page (confirmed: {confirmed}, sessions at work: {running}, busy terminals: {terminals}): {action}.");
        Apply(action, running, terminals);
    }

    // Why the application exits is written down: a host that closes while its window stays is otherwise unexplained.
    private static void Log(string message)
    {
        try { LogManager.GetLogger("CodeAlta.Desktop").Info(message); }
        catch { /* Logging never stops an exit. */ }
    }

    /// <summary>Shows the window again and brings it to the front.</summary>
    internal void Show() => OnWindowThread(() =>
    {
        if (_window.IsClosed) return;
        // The secondary windows come back with the main one, which is in front.
        SecondaryWindowsVisible?.Invoke(true);
        // A window minimized while maximized or fullscreen comes back so, not in its normal state.
        _unminimize.Show(_window);
        _window.Activate();
    });

    /// <summary>Changes what closing the window does, and keeps the choice.</summary>
    internal void SetOnClose(DesktopCloseBehavior value)
    {
        lock (_gate) _preferences = _preferences with { OnClose = value };
        _writer.Write();
    }

    /// <summary>
    /// The user's setting: whether the commands and the file changes of a session are reviewed instead of being
    /// approved automatically. Read at every send, so a change applies to the next one.
    /// </summary>
    internal bool ReviewPermissions { get { lock (_gate) return _preferences.ReviewPermissions; } }

    /// <summary>Changes that setting and keeps it.</summary>
    /// <param name="value">Whether commands and file changes are reviewed.</param>
    internal void SetReviewPermissions(bool value)
    {
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.ReviewPermissions != value) preferences = _preferences = _preferences with { ReviewPermissions = value };
        }

        if (preferences is not null) _writer.Write();
    }

    /// <summary>
    /// The user's setting: whether a session that another session creates takes the permission mode of its
    /// creator, instead of not asking. Read when a session is created.
    /// </summary>
    internal bool InheritPermissions { get { lock (_gate) return _preferences.InheritPermissions; } }

    /// <summary>Changes that setting and keeps it.</summary>
    /// <param name="value">Whether a created session takes the mode of its creator.</param>
    internal void SetInheritPermissions(bool value)
    {
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.InheritPermissions != value) preferences = _preferences = _preferences with { InheritPermissions = value };
        }

        if (preferences is not null) _writer.Write();
    }

    /// <summary>
    /// The user's setting: whether the sessions that had Remote Control on when CodeAlta exited have it turned on
    /// again when it starts.
    /// </summary>
    internal bool ReconnectRemoteControl { get { lock (_gate) return _preferences.ReconnectRemoteControl; } }

    /// <summary>Changes that setting and keeps it.</summary>
    /// <param name="value">Whether Remote Control is turned on again at start.</param>
    internal void SetReconnectRemoteControl(bool value)
    {
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.ReconnectRemoteControl != value) preferences = _preferences = _preferences with { ReconnectRemoteControl = value };
        }

        if (preferences is not null) _writer.Write();
    }

    /// <summary>
    /// The user's setting: whether the computer is kept from going to idle sleep while CodeAlta runs. On unless the
    /// user turned it off.
    /// </summary>
    internal bool KeepAwake { get { lock (_gate) return _preferences.KeepAwake; } }

    /// <summary>Keeps the computer awake or lets it sleep, as the setting says; null until the application applies it.</summary>
    internal Action<bool>? ApplyKeepAwake { get; set; }

    /// <summary>Changes that setting, keeps it, and applies it at once.</summary>
    /// <param name="value">Whether the computer is kept awake.</param>
    internal void SetKeepAwake(bool value)
    {
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.KeepAwake != value) preferences = _preferences = _preferences with { KeepAwake = value };
        }

        if (preferences is null) return;
        // One change applied at a time, with the setting as it is then: two quick changes cannot apply in the wrong order.
        lock (_keepAwakeApply) ApplyKeepAwake?.Invoke(KeepAwake);
        _writer.Write();
    }

    /// <summary>The user's setting: whether external <c>codealta://</c> deep links are enabled.</summary>
    internal bool DeepLinks { get { lock (_gate) return _preferences.DeepLinks; } }

    /// <summary>Returns the server whose verified organization policy disables deep links, or null.</summary>
    internal Func<string?>? DeepLinksPolicyBlockedBy { get; set; }

    /// <summary>Whether external <c>codealta://</c> deep links are disabled by an organization policy.</summary>
    internal bool DeepLinksBlockedByPolicy => DeepLinksPolicyBlockedBy?.Invoke() is not null;

    /// <summary>Whether external <c>codealta://</c> deep links are effectively enabled (user setting on and not blocked by policy).</summary>
    internal bool DeepLinksEffective => DeepLinks && !DeepLinksBlockedByPolicy;

    /// <summary>Applies the effective deep-link registration state to the OS; null when registration is not managed.</summary>
    internal Action<bool>? ApplyDeepLinks { get; set; }

    /// <summary>Changes the user's deep-link setting, persists it, and syncs OS registration.</summary>
    internal void SetDeepLinks(bool value)
    {
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.DeepLinks != value) preferences = _preferences = _preferences with { DeepLinks = value };
        }

        if (preferences is null) return;
        _writer.Write();
        SyncDeepLinksRegistration();
    }

    /// <summary>Synchronizes the OS URL handler registration with the current effective state (setting and policy).</summary>
    internal void SyncDeepLinksRegistration()
    {
        lock (_deepLinksApply)
        {
            var server = DeepLinksPolicyBlockedBy?.Invoke();
            var enabled = DeepLinks;
            if (_appliedLinks == (enabled, server)) return;
            _appliedLinks = (enabled, server);
            var effective = enabled && server is null;
            if (!effective)
            {
                DeepLinksDisabled?.Invoke();
                lock (_gate)
                {
                    for (var left = _pendingShows.Count; left > 0; left--)
                    {
                        var item = _pendingShows.Dequeue();
                        if (item.NewSession?.ExternalLink != true && item.DeepLinkConfirm is null) _pendingShows.Enqueue(item);
                    }
                }
            }
            Publish(new("deep-links-policy", 0));
            ApplyDeepLinks?.Invoke(effective);
        }
    }

    /// <summary>
    /// The user's setting: what tells the user that a session is done or waits for them while CodeAlta is in the
    /// background. A notification and the mark of the application unless the user chose otherwise; it applies at once.
    /// </summary>
    internal DesktopTurnAlertMode TurnAlerts { get { lock (_gate) return _preferences.TurnAlerts; } }

    /// <summary>Changes that setting and keeps it.</summary>
    /// <param name="value">What tells the user.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a mode.</exception>
    internal void SetTurnAlerts(DesktopTurnAlertMode value)
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.TurnAlerts != value) preferences = _preferences = _preferences with { TurnAlerts = value };
        }

        if (preferences is not null) _writer.Write();
    }

    /// <summary>The user's setting: milliseconds to wait after typing a prompt trigger character before opening its popup.</summary>
    internal int PromptPopupDelay { get { lock (_gate) return _preferences.PromptPopupDelay; } }

    /// <summary>Changes that setting, keeps it, and tells the pages (a <c>prompt-popup-delay</c> notice).</summary>
    /// <param name="value">The delay in milliseconds (0–2000).</param>
    /// <returns>True when <paramref name="value"/> is within range.</returns>
    internal bool SetPromptPopupDelay(int value)
    {
        if (!DesktopPreferences.IsPromptPopupDelay(value)) return false;
        var changed = false;
        lock (_gate)
        {
            if (_preferences.PromptPopupDelay != value)
            {
                _preferences = _preferences with { PromptPopupDelay = value };
                changed = true;
            }
        }

        if (changed)
        {
            _writer.Write();
            Publish(new("prompt-popup-delay", 0) { PromptPopupDelay = value });
        }

        return true;
    }

    /// <summary>The user's setting: whether the GPU draws the windows on Linux (<c>auto</c>, <c>on</c> or <c>off</c>).</summary>
    internal string GpuRendering { get { lock (_gate) return _preferences.GpuRendering; } }

    /// <summary>Changes that setting and keeps it for the next start.</summary>
    /// <param name="value"><c>auto</c>, <c>on</c> or <c>off</c>.</param>
    /// <returns>True when <paramref name="value"/> is one of them.</returns>
    internal bool SetGpuRendering(string? value)
    {
        if (!DesktopGpuRendering.IsMode(value)) return false;
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.GpuRendering != value) preferences = _preferences = _preferences with { GpuRendering = value! };
        }

        if (preferences is not null) _writer.Write();
        return true;
    }

    /// <summary>The user's setting: the editor folders and files are opened in beside the code editor of CodeAlta.</summary>
    internal ExternalEditorChoice ExternalEditor { get { lock (_gate) return _preferences.ExternalEditor; } }

    /// <summary>Changes that setting, keeps it, and tells the pages (an <c>external-editor</c> notice).</summary>
    /// <param name="value">The editor chosen.</param>
    internal void SetExternalEditor(ExternalEditorChoice value)
    {
        ArgumentNullException.ThrowIfNull(value);
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            if (_preferences.ExternalEditor != value) preferences = _preferences = _preferences with { ExternalEditor = value };
        }

        if (preferences is null) return;
        _writer.Write();
        Publish(new("external-editor", 0));
    }

    /// <summary>The sessions that have Remote Control on, the last turned on first.</summary>
    internal IReadOnlyList<string> RemoteControlSessions { get { lock (_gate) return _preferences.RemoteControlSessions; } }

    /// <summary>Remembers that a session has Remote Control on, or no longer has it, and keeps it.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="on">Whether its Remote Control is on.</param>
    internal void NoteRemoteControl(string sessionId, bool on)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        DesktopPreferences? preferences = null;
        lock (_gate)
        {
            var sessions = _preferences.RemoteControlSessions.Where(id => !string.Equals(id, sessionId, StringComparison.Ordinal));
            System.Collections.Immutable.ImmutableArray<string> next = on
                ? [.. new[] { sessionId }.Concat(sessions).Take(DesktopPreferences.MaximumRemoteControlSessions)]
                : [.. sessions];
            if (!next.SequenceEqual(_preferences.RemoteControlSessions)) preferences = _preferences = _preferences with { RemoteControlSessions = next };
        }

        if (preferences is not null) _writer.Write();
    }

    /// <summary>The most sessions that are shown with a width of their own at a time.</summary>
    internal const int MaximumSessionWidths = 256;

    /// <summary>The user's setting: the width of the conversations, in percent of the space of a session.</summary>
    internal int SessionWidth { get { lock (_gate) return _preferences.SessionWidth; } }

    /// <summary>Snapshot of the host-owned desktop preferences.</summary>
    internal DesktopPreferences Preferences { get { lock (_gate) return _preferences; } }

    /// <summary>Raised whenever a global scene preference changes (so <c>scenes.watch</c> notifies open windows).</summary>
    internal event Action? ScenePreferencesChanged;

    /// <summary>
    /// Atomically checks <paramref name="expectedRevision"/> and applies <paramref name="update"/> under the shell lock.
    /// Returns <see langword="false"/> on revision conflict without mutating preferences.
    /// </summary>
    internal bool TryUpdateScenePreferences(
        string? expectedRevision,
        Func<DesktopPreferences, string> computeRevision,
        Func<DesktopPreferences, DesktopPreferences> update)
    {
        ArgumentNullException.ThrowIfNull(computeRevision);
        ArgumentNullException.ThrowIfNull(update);
        var changed = false;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(expectedRevision)
                && !string.Equals(computeRevision(_preferences), expectedRevision, StringComparison.Ordinal))
            {
                return false;
            }

            var next = update(_preferences);
            if (!Equals(_preferences, next))
            {
                _preferences = next;
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
        return true;
    }

    internal void SetScenesDisabled(bool value)
    {
        var changed = false;
        lock (_gate)
        {
            if (_preferences.ScenesDisabled != value)
            {
                _preferences = _preferences with { ScenesDisabled = value };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
    }

    internal bool SetScene(string value)
    {
        if (CodeAlta.Catalog.Scenes.ScopedAppearance.NormalizeSceneValue(value) is not { } norm) return false;
        var changed = false;
        lock (_gate)
        {
            if (!string.Equals(_preferences.Scene, norm, StringComparison.Ordinal))
            {
                _preferences = _preferences with { Scene = norm };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
        return true;
    }

    internal void SetMatchSceneTheme(bool value)
    {
        var changed = false;
        lock (_gate)
        {
            if (_preferences.MatchSceneTheme != value)
            {
                _preferences = _preferences with { MatchSceneTheme = value };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
    }

    internal bool SetSceneMotion(string? value)
    {
        var norm = value?.Trim().ToLowerInvariant();
        if (!DesktopPreferences.IsSceneMotion(norm)) return false;
        var changed = false;
        lock (_gate)
        {
            if (!string.Equals(_preferences.SceneMotion, norm, StringComparison.Ordinal))
            {
                _preferences = _preferences with { SceneMotion = norm! };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
        return true;
    }

    internal void SetSceneCustomOpacity(bool value)
    {
        var changed = false;
        lock (_gate)
        {
            if (_preferences.SceneCustomOpacity != value)
            {
                _preferences = _preferences with { SceneCustomOpacity = value };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
    }

    internal bool SetSceneTimelineOpacity(int value)
    {
        if (value is < CodeAlta.Catalog.Scenes.ScopedAppearance.MinimumTimelineOpacity or > CodeAlta.Catalog.Scenes.ScopedAppearance.MaximumOpacity) return false;
        var changed = false;
        lock (_gate)
        {
            if (_preferences.SceneTimelineOpacity != value)
            {
                _preferences = _preferences with { SceneTimelineOpacity = value };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
        return true;
    }

    internal bool SetScenePromptOpacity(int value)
    {
        if (value is < CodeAlta.Catalog.Scenes.ScopedAppearance.MinimumPromptOpacity or > CodeAlta.Catalog.Scenes.ScopedAppearance.MaximumOpacity) return false;
        var changed = false;
        lock (_gate)
        {
            if (_preferences.ScenePromptOpacity != value)
            {
                _preferences = _preferences with { ScenePromptOpacity = value };
                changed = true;
            }
        }

        if (changed) { _writer.Write(); ScenePreferencesChanged?.Invoke(); }
        return true;
    }

    /// <summary>
    /// Changes the user's setting, keeps it, and tells the pages (a <c>session-width</c> notice without a session).
    /// </summary>
    /// <param name="value">The width, in percent.</param>
    /// <param name="resized">The session the user resized, if any: it follows the setting again.</param>
    /// <returns>False when the width is out of range: nothing changes.</returns>
    internal bool SetSessionWidth(int value, string? resized = null)
    {
        if (!DesktopPreferences.IsSessionWidth(value)) return false;
        DesktopPreferences? preferences = null;
        var released = false;
        lock (_gate)
        {
            if (_preferences.SessionWidth != value) preferences = _preferences = _preferences with { SessionWidth = value };
            released = !string.IsNullOrWhiteSpace(resized) && _sessionWidths.Remove(resized.Trim());
        }

        if (preferences is not null)
        {
            _writer.Write();
            PublishSessionWidth(null);
        }

        if (released) PublishSessionWidth(resized!.Trim());
        return true;
    }

    /// <summary>The width one session is shown with instead of the user's setting; null when it follows the setting.</summary>
    internal int? SessionWidthOf(string sessionId)
    {
        lock (_gate) return !string.IsNullOrWhiteSpace(sessionId) && _sessionWidths.TryGetValue(sessionId.Trim(), out var value) ? value : null;
    }

    /// <summary>The sessions that are shown with a width of their own.</summary>
    internal IReadOnlyList<KeyValuePair<string, int>> SessionWidths()
    {
        lock (_gate) return [.. _sessionWidths];
    }

    /// <summary>
    /// Changes the width one session is shown with, until the application exits or the user resizes that session,
    /// and tells the pages (a <c>session-width</c> notice that names the session; a width of 0 says it follows the
    /// user's setting again). The user's setting is not touched: two sessions never compete for it.
    /// </summary>
    /// <returns>False when the session is not named, the width is out of range, or too many sessions have one.</returns>
    internal bool SetSessionWidthOf(string sessionId, int? value)
    {
        var id = sessionId?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > 128 || id.Any(char.IsControl) || value is { } width && !DesktopPreferences.IsSessionWidth(width)) return false;
        lock (_gate)
        {
            if (value is null)
            {
                if (!_sessionWidths.Remove(id)) return true;
            }
            else
            {
                if (_sessionWidths.TryGetValue(id, out var current) && current == value) return true;
                if (!_sessionWidths.ContainsKey(id) && _sessionWidths.Count >= MaximumSessionWidths) return false;
                _sessionWidths[id] = value.Value;
            }
        }

        PublishSessionWidth(id);
        return true;
    }

    // Changes come from calls that run side by side: a notice says the width as it is when it is sent, and the notices
    // are sent one at a time, so the last one the pages get is the current width, whichever change finished first.
    private void PublishSessionWidth(string? sessionId)
    {
        lock (_widthNotices)
        {
            int width;
            lock (_gate) width = sessionId is null ? _preferences.SessionWidth : _sessionWidths.GetValueOrDefault(sessionId);
            Publish(new("session-width", 0, SessionWidth: width, SessionId: sessionId));
        }
    }

    /// <summary>The zoom of the window's view, in percent.</summary>
    internal int Zoom { get { lock (_gate) return _preferences.Zoom; } }

    /// <summary>Applies a zoom factor (1 is 100 percent) to the window's view; null until the view exists.</summary>
    internal Action<double>? ApplyZoom { get; set; }

    /// <summary>
    /// Zooms the view one step in (<paramref name="direction"/> 1) or out (-1), or back to 100 percent (0), and keeps
    /// the zoom for the next starts. Called on the window's thread.
    /// </summary>
    internal void StepZoom(int direction)
    {
        DesktopPreferences? preferences = null;
        int zoom;
        lock (_gate)
        {
            zoom = DesktopPreferences.NextZoom(_preferences.Zoom, direction);
            if (_preferences.Zoom != zoom) preferences = _preferences = _preferences with { Zoom = zoom };
        }

        if (preferences is not null)
        {
            ApplyZoom?.Invoke(zoom / 100d);
            // The file is written off the window's thread, through which every call of the page goes.
            _ = Task.Run(_writer.Write);
        }
    }

    /// <summary>Whether the MCP server of the application is turned on.</summary>
    internal bool McpServer { get { lock (_gate) return _preferences.McpServer; } }

    /// <summary>Turns the MCP server on or off for the next starts; the server itself is started and stopped by its owner.</summary>
    internal void SetMcpServer(bool value)
    {
        lock (_gate) _preferences = _preferences with { McpServer = value };
        _writer.Write();
    }

    /// <summary>Whether the MCP server of the application listens on the Tailscale network when the computer is on one.</summary>
    internal bool McpTailnet { get { lock (_gate) return _preferences.McpTailnet; } }

    /// <summary>Makes the MCP server listen on the Tailscale network or not for the next starts; the server itself moves by its owner.</summary>
    internal void SetMcpTailnet(bool value)
    {
        lock (_gate) _preferences = _preferences with { McpTailnet = value };
        _writer.Write();
    }

    /// <summary>
    /// Hides the window and leaves the application running: the user's answer to the question asked when the
    /// window was closed.
    /// </summary>
    /// <returns>False when a hidden window could not be brought back: it stays as it is.</returns>
    internal bool Hide()
    {
        if (!CanHide) return false;
        Apply(DesktopCloseAction.Hide, 0);
        return true;
    }

    /// <summary>Lets a page of the main window receive the shell's notices until the returned registration is disposed.</summary>
    internal IDisposable Watch(Action<DesktopShellEvent> watcher) => Watch(Windows.DesktopWindows.MainLabel, watcher);

    /// <summary>
    /// Lets a page receive the shell's notices until the returned registration is disposed. The questions of an exit and
    /// of a closed window go to the page of the main window only.
    /// </summary>
    /// <param name="label">The label of the view of the window of the page.</param>
    /// <param name="watcher">What receives the notices.</param>
    internal IDisposable Watch(string label, Action<DesktopShellEvent> watcher)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(watcher);
        var entry = (label, watcher);
        lock (_gate)
        {
            _watchers.Add(entry);
            // Watchers only enqueue to their nonblocking channel. A warm launch must not
            // overtake a cold one between registration and replay.
            if (label == Windows.DesktopWindows.MainLabel)
                while (_pendingShows.TryDequeue(out var pending)) watcher(pending);
        }

        return new Registration(this, entry);
    }

    private void Apply(DesktopCloseAction action, int running, int terminals = 0)
    {
        switch (action)
        {
            case DesktopCloseAction.Hide:
                OnWindowThread(() =>
                {
                    SecondaryWindowsVisible?.Invoke(false);
                    if (!_window.IsClosed) _window.Hide();
                });
                break;
            case DesktopCloseAction.RequestExit:
                // The page exits in its own way (it asks about unsaved files): the window comes back for it.
                Show();
                PublishTo(Windows.DesktopWindows.MainLabel, new("exit-requested", 0));
                break;
            case DesktopCloseAction.ConfirmExit:
                Show();
                PublishTo(Windows.DesktopWindows.MainLabel, new("confirm-exit", running, terminals));
                break;
            case DesktopCloseAction.Ask:
                // The window may have been closed from the taskbar while minimized: the question has to be seen.
                Show();
                PublishTo(Windows.DesktopWindows.MainLabel, new("confirm-close", 0));
                break;
            case DesktopCloseAction.ExitWhenIdle:
                lock (_gate)
                {
                    // Another program may ask again while the sessions end: one wait.
                    if (_exiting || _exitPending) return;
                    _exitPending = true;
                }
                _ = ExitWhenIdleAsync();
                break;
            default:
                if (TryDispatchExit(_gate, ref _exiting, NativeForceExitFallback, () =>
                {
                    Log("The application exits: its host closes.");
                    _exit();
                }))
                {
                    return;
                }
                break;
        }
    }

    // The page says why the application has not exited yet. Terminals do not hold the exit: a command that never ends
    // (a server) would hold it for good.
    internal static bool TryDispatchExit(Lock gate, ref bool exiting, Func<bool>? nativeForceExitFallback, Action onExit)
    {
        if (nativeForceExitFallback?.Invoke() == true) return true;
        lock (gate)
        {
            if (exiting) return false;
            exiting = true;
        }

        onExit();
        return true;
    }

    private async Task ExitWhenIdleAsync()
    {
        var running = Count(RunningSessions);
        if (running > 0)
        {
            Log($"Exit asked of an automated start: it exits once the sessions at work end ({running} now).");
            PublishTo(Windows.DesktopWindows.MainLabel, new("exit-pending", running));
            await WhenIdleAsync(() => Count(RunningSessions), IdlePoll).ConfigureAwait(false);
        }

        Apply(DesktopCloseAction.Exit, 0);
    }

    /// <summary>
    /// Completes once two looks in a row, <paramref name="poll"/> apart, find no session at work: a session between two
    /// prompts of its queue, or a parent about to be told that its child ended, is not taken for idle.
    /// </summary>
    /// <param name="sessionsAtWork">Counts the sessions at work.</param>
    /// <param name="poll">The time between two looks.</param>
    internal static async Task WhenIdleAsync(Func<int> sessionsAtWork, TimeSpan poll)
    {
        ArgumentNullException.ThrowIfNull(sessionsAtWork);
        for (var idle = 0; idle < 2;)
        {
            await Task.Delay(poll).ConfigureAwait(false);
            idle = sessionsAtWork() == 0 ? idle + 1 : 0;
        }
    }

    private static int Count(Func<int>? count)
    {
        try { return Math.Max(0, count?.Invoke() ?? 0); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { return 0; }
    }

    // Only the page of the main window asks the questions of an exit: a secondary window has no way out of them.
    private bool HasWatchers() { lock (_gate) return _watchers.Any(static entry => entry.Label == Windows.DesktopWindows.MainLabel); }

    private void Publish(DesktopShellEvent value)
    {
        Action<DesktopShellEvent>[] watchers;
        lock (_gate) watchers = [.. _watchers.Select(static entry => entry.Watcher)];
        foreach (var watcher in watchers) watcher(value);
    }

    /// <summary>Tells the page of a window that files or folders were dropped on it; a window without a page loses them.</summary>
    /// <param name="label">The label of the view they were dropped on.</param>
    /// <param name="drop">What was dropped.</param>
    internal void NotifyDrop(string label, DesktopShellDrop drop)
    {
        ArgumentNullException.ThrowIfNull(drop);
        Action<DesktopShellEvent>[] watchers;
        // The point is of that window: never another one.
        lock (_gate) watchers = [.. _watchers.Where(entry => entry.Label == label).Select(static entry => entry.Watcher)];
        var notice = new DesktopShellEvent("files-dropped", 0) { Drop = drop };
        foreach (var watcher in watchers) watcher(notice);
    }

    /// <summary>Tells the page of a window that the dialog it asked for could not be shown.</summary>
    /// <param name="label">The label of the view of the window.</param>
    /// <param name="dialog">The dialog: <c>files</c>.</param>
    /// <param name="problem"><c>unavailable</c> where the desktop has none, or <c>failed</c>.</param>
    internal void NotifyDialogProblem(string label, string dialog, string problem)
        => PublishTo(label, new DesktopShellEvent("dialog-problem", 0) { Dialog = dialog, Problem = problem });

    // To the pages of one window, or to those of the main one when that window has none.
    private void PublishTo(string label, DesktopShellEvent value)
    {
        Action<DesktopShellEvent>[] watchers;
        lock (_gate)
        {
            watchers = [.. _watchers.Where(entry => entry.Label == label).Select(static entry => entry.Watcher)];
            if (watchers.Length == 0) watchers = [.. _watchers.Where(static entry => entry.Label == Windows.DesktopWindows.MainLabel).Select(static entry => entry.Watcher)];
        }

        foreach (var watcher in watchers) watcher(value);
    }

    private void OnWindowThread(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.Post(action);
    }

    private sealed class Registration(DesktopShell shell, (string Label, Action<DesktopShellEvent> Watcher) entry) : IDisposable
    {
        public void Dispose() { lock (shell._gate) shell._watchers.Remove(entry); }
    }
}
