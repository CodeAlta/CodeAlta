using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using NeoAstra.Desktop;
using NeoAstra.Desktop.Clipboard;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The page's side of how the application lives beyond its window: what closing the window does and the
/// question the page asks about it, an explicit exit, the question the page asks before an exit that would stop
/// running sessions, the operating system's folder dialog, and the files dropped on a window where the host gets them.
/// </summary>
[NeoRpcService("desktopShell", Version = 1)]
internal sealed class DesktopShellService
{
    private readonly DesktopShell? _shell;

    /// <summary>Creates an unavailable service for a window without a shell.</summary>
    internal DesktopShellService()
    {
    }

    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is null.</exception>
    internal DesktopShellService(DesktopShell shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
    }

    /// <summary>What closing the window does, and whether the application can keep running without it.</summary>
    [NeoRpcMethod("preferences")]
    public DesktopShellPreferences Preferences(DesktopShellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Current();
    }

    /// <summary>
    /// Changes what closing the window does: <c>ask</c>, <c>keep</c> (the application keeps running) or
    /// <c>exit</c>. Anything else changes nothing.
    /// </summary>
    [NeoRpcMethod("setOnClose")]
    public DesktopShellPreferences SetOnClose(DesktopShellOnCloseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shell is not null && DesktopPreferences.TryParse(request.OnClose, out var behavior)) _shell.SetOnClose(behavior);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for the review of permissions: whether the commands and the file changes of a
    /// session are reviewed instead of being approved automatically. It is read at every send, so it applies to
    /// what the sessions do next, not to what is already running.
    /// </summary>
    [NeoRpcMethod("setReviewPermissions")]
    public DesktopShellPreferences SetReviewPermissions(DesktopShellReviewPermissionsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetReviewPermissions(request.Review);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for the sessions that agents create: whether such a session takes the
    /// permission mode of the session that creates it, instead of not asking. It is read when a session is
    /// created, so it applies to the next ones.
    /// </summary>
    [NeoRpcMethod("setInheritPermissions")]
    public DesktopShellPreferences SetInheritPermissions(DesktopShellInheritPermissionsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetInheritPermissions(request.Inherit);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for Remote Control: whether the sessions that had it on when CodeAlta exited have
    /// it turned on again when it starts.
    /// </summary>
    [NeoRpcMethod("setReconnectRemoteControl")]
    public DesktopShellPreferences SetReconnectRemoteControl(DesktopShellReconnectRemoteControlRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetReconnectRemoteControl(request.Reconnect);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for sleep: whether the computer is kept from going to idle sleep while CodeAlta
    /// runs. It applies at once.
    /// </summary>
    [NeoRpcMethod("setKeepAwake")]
    public DesktopShellPreferences SetKeepAwake(DesktopShellKeepAwakeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetKeepAwake(request.KeepAwake);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for external <c>codealta://</c> deep links: whether CodeAlta accepts and registers
    /// as the OS handler for <c>codealta://</c> links. Ignored while disabled by an organization policy.
    /// </summary>
    [NeoRpcMethod("setDeepLinks")]
    public DesktopShellPreferences SetDeepLinks(DesktopShellDeepLinksRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shell is not null && !_shell.DeepLinksBlockedByPolicy) _shell.SetDeepLinks(request.Enabled);
        return Current();
    }

    /// <summary>
    /// Answers a pending unknown-folder confirmation asked by a <c>deep-link-confirm-folder</c> notice.
    /// </summary>
    [NeoRpcMethod("resolveDeepLinkFolder")]
    public async Task<DesktopShellResolveDeepLinkFolderResponse> ResolveDeepLinkFolderAsync(DesktopShellResolveDeepLinkFolderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ResolveDeepLinkFolder is null) return new("unavailable", null);
        var (status, message) = await ResolveDeepLinkFolder(request.RequestId, request.Approve, cancellationToken).ConfigureAwait(false);
        return new(status, message);
    }

    /// <summary>Resolves a pending unknown-folder confirmation from a <c>codealta://</c> link.</summary>
    internal Func<string?, bool, CancellationToken, Task<(string Status, string? Message)>>? ResolveDeepLinkFolder { get; init; }

    /// <summary>
    /// Changes the user's setting for the alerts: what tells the user that a session is done or waits for them while
    /// CodeAlta is in the background (<c>all</c>, <c>mark</c> or <c>off</c>). It applies at once; a name that is not one
    /// changes nothing.
    /// </summary>
    [NeoRpcMethod("setTurnAlerts")]
    public DesktopShellPreferences SetTurnAlerts(DesktopShellTurnAlertsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (DesktopPreferences.TryParseTurnAlerts(request.TurnAlerts, out var mode)) _shell?.SetTurnAlerts(mode);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for the prompt popup trigger delay, in milliseconds (0–2000). A value out of range
    /// changes nothing. Every page is told with a <c>prompt-popup-delay</c> notice of <see cref="Watch"/>.
    /// </summary>
    [NeoRpcMethod("setPromptPopupDelay")]
    public DesktopShellPreferences SetPromptPopupDelay(DesktopShellPromptPopupDelayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetPromptPopupDelay(request.Milliseconds);
        return Current();
    }

    /// <summary>
    /// Changes the user's setting for the width of the conversations, in percent of the space of a session (40 to
    /// 100). A width out of range changes nothing. The session the user resized follows the setting again. Every
    /// page is told with <c>session-width</c> notices of <see cref="Watch"/>.
    /// </summary>
    [NeoRpcMethod("setSessionWidth")]
    public DesktopShellPreferences SetSessionWidth(DesktopShellSessionWidthRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.SetSessionWidth(request.Percent, request.SessionId);
        return Current();
    }

    /// <summary>
    /// Zooms the window's view one step in (<c>1</c>) or out (<c>-1</c>), or back to 100 percent (<c>0</c>), and
    /// keeps the zoom for the next starts. It runs on the window's thread, which the view requires.
    /// </summary>
    [NeoRpcMethod("zoom", Dispatch = NeoRpcDispatchMode.UiThread)]
    public DesktopShellPreferences Zoom(DesktopShellZoomRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _shell?.StepZoom(Math.Sign(request.Direction));
        return Current();
    }

    /// <summary>
    /// Hides the window and leaves the application running: the answer to the <c>confirm-close</c> notice of
    /// <see cref="Watch"/>.
    /// </summary>
    [NeoRpcMethod("hide")]
    public DesktopShellHideResponse Hide(DesktopShellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(_shell is not null && _shell.Hide() ? "ok" : "unavailable");
    }

    /// <summary>
    /// Exits the application. While sessions run and the request is not <c>confirmed</c>, the answer is
    /// <c>confirm</c> and a <c>confirm-exit</c> notice follows on <see cref="Watch"/>.
    /// </summary>
    [NeoRpcMethod("exit")]
    public DesktopShellExitResponse Exit(DesktopShellExitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shell is null) return new("unavailable");
        _shell.RequestExit(request.Confirmed);
        return new("ok");
    }

    /// <summary>
    /// Ends the process of a host whose close has lasted: what it still waits for is logged, and the operating system
    /// releases the lease and the native resources, as when the process is ended from outside. The answer is
    /// <c>refused</c> while the host is not closing or before the page may offer it, and <c>unavailable</c> without
    /// a host; an accepted request ends the process, so the page gets no answer.
    /// </summary>
    [NeoRpcMethod("forceExit")]
    public DesktopShellExitResponse ForceExit(DesktopShellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ForceExitHost is null) return new("unavailable");
        return new(ForceExitHost() ? "ok" : "refused");
    }

    /// <summary>Ends the process when the close of the host allows it; false when it does not. Null without a host.</summary>
    internal Func<bool>? ForceExitHost { get; init; }

    /// <summary>
    /// Lets the user choose a folder with the dialog of the operating system and returns its full path.
    /// The page decides what the folder is for: choosing it opens nothing and trusts nothing.
    /// </summary>
    /// <remarks>The dialog may stay open as long as an invocation may last: ten minutes.</remarks>
    [NeoRpcMethod("pickFolder", TimeoutMilliseconds = 600_000)]
    public async Task<DesktopShellPickFolderResponse> PickFolderAsync(DesktopShellPickFolderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shell is null) return new("unavailable", null);
        return Picked(await _shell.PickFolderAsync(Title(request.Title), request.InitialDirectory, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Lets the user choose one file of a kind with the dialog of the operating system and returns its full path.
    /// The page decides what the file is for: choosing it opens nothing and trusts nothing.
    /// </summary>
    /// <remarks>The dialog may stay open as long as an invocation may last: ten minutes.</remarks>
    [NeoRpcMethod("pickFile", TimeoutMilliseconds = 600_000)]
    public async Task<DesktopShellPickFolderResponse> PickFileAsync(DesktopShellPickFileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shell is null) return new("unavailable", null);
        // (Extensions are letters and digits: they name kinds of file to the dialog, and nothing else.)
        List<string> extensions = [];
        if (request.Extensions is { Length: > 0 and <= 16 } list)
        {
            foreach (var item in list)
            {
                if (item is not { Length: > 0 and <= 16 } clean || !clean.All(char.IsAsciiLetterOrDigit)) return new("failed", null);
                if (!extensions.Contains(clean, StringComparer.OrdinalIgnoreCase)) extensions.Add(clean);
            }
        }
        else if (request.Extension is { Length: > 0 and <= 16 } single && single.All(char.IsAsciiLetterOrDigit))
        {
            extensions.Add(single);
        }
        else
        {
            return new("failed", null);
        }
        var kind = string.IsNullOrWhiteSpace(request.Kind) ? extensions[0].ToUpperInvariant() : Title(request.Kind);
        var title = string.IsNullOrWhiteSpace(request.Title) ? "Select a file" : Title(request.Title);
        return Picked(await _shell.PickFileAsync(title, kind, extensions, request.InitialDirectory, cancellationToken).ConfigureAwait(false));
    }

    private static DesktopShellPickFolderResponse Picked(DesktopFolderPick? pick)
        => pick is not { } value
            ? new("busy", null)
            : value.Status switch
            {
                DesktopFolderPickStatus.Ok => new("ok", value.Path),
                DesktopFolderPickStatus.Canceled => new("canceled", null),
                DesktopFolderPickStatus.Unavailable => new("unavailable", null),
                _ => new("failed", null),
            };

    internal INeoClipboard? Clipboard { get; init; }

    /// <summary>
    /// WebKitGTK exposes a file-manager paste as an empty URI list. Read only the native file-list format,
    /// else a PNG image, never paths supplied by the page. Return the same single-use ids as a drop, without folder paths.
    /// </summary>
    [NeoRpcMethod("pasteFiles")]
    public async Task<DesktopShellPasteFilesResponse> PasteFilesAsync(DesktopShellRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Clipboard is null || Drops is null) return new([]);
        if (await ReadClipboardAsync(Clipboard, NeoClipboardFormat.FileList, cancellationToken).ConfigureAwait(false) is { } fileList)
        {
            var listed = PastedFileList(fileList, Drops);
            if (listed.Length > 0) return new(listed);
        }
        if (await ReadClipboardAsync(Clipboard, NeoClipboardFormat.Png, cancellationToken).ConfigureAwait(false) is { } image
            && AgentAttachedFiles.FindMediaType(image, PastedImageName) == "image/png")
            return new([Drops.TakeContent(PastedImageName, image)], IsImage: true);
        return new([]);
    }

    internal const string PastedImageName = "image.png";

    private static async Task<byte[]?> ReadClipboardAsync(INeoClipboard clipboard, NeoClipboardFormat format, CancellationToken cancellationToken)
    {
        try
        {
            var result = await clipboard.ReadAsync(format, cancellationToken).ConfigureAwait(false);
            return result.Status == NeoDesktopStatus.Success && result.Value is { Length: > 0 } bytes ? bytes : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static DesktopShellDroppedFile[] PastedFileList(byte[] bytes, DesktopFileDrops drops)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var list = document.RootElement;
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > DesktopFileDrops.MaximumPendingFiles) return [];
            // NeoAstra decodes remote file URIs as UNC paths. Accept only local absolute Linux paths.
            var paths = list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(path => path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal));
            return drops.Take(0, 0, paths)?.Files ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads, once, a file named by a drop notice or a paste: its
    /// name, its media type and its content, as a file input gives them to the page. <c>not_found</c> for an id that is
    /// not, or no longer, one of a drop; <c>too_large</c> for a file larger than an attachment; <c>failed</c> for a file
    /// that cannot be read; <c>unavailable</c> without a shell.
    /// </summary>
    [NeoRpcMethod("readDroppedFile")]
    public async Task<DesktopShellDroppedFileResponse> ReadDroppedFileAsync(DesktopShellReadDroppedFileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _shell is null || Drops is null ? new("unavailable", null, null, null) : await Drops.ReadAsync(request.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The files dropped on the windows; null where the host gets no drop.</summary>
    internal DesktopFileDrops? Drops { get; init; }

    // The title the page asks for, as one bounded line; the default when it gives none.
    internal static string Title(string? value)
    {
        var text = new string([.. (value ?? string.Empty).Where(static character => !char.IsControl(character) && !char.IsSurrogate(character)).Take(120)]).Trim();
        return text.Length == 0 ? "Select a folder" : text;
    }

    /// <summary>
    /// Shows the application's entry in the file manager: on macOS <c>CodeAlta.app</c> selected in the Finder,
    /// from where the user drags it to the Dock. <c>unavailable</c> where there is no entry to show.
    /// </summary>
    [NeoRpcMethod("revealEntry")]
    public DesktopShellRevealEntryResponse RevealEntry(DesktopShellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(_shell is not null && DesktopIntegration.RevealEntry() ? "ok" : "unavailable");
    }

    /// <summary>The shell's notices for this page, until the page goes away.</summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<DesktopShellEvent> Watch(DesktopShellRequest request, NeoRpcContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(context.ViewLabel, cancellationToken), DesktopJsonContext.Default.DesktopShellEvent);
    }

    internal IAsyncEnumerable<DesktopShellEvent> WatchAsync(CancellationToken cancellationToken) => WatchAsync(Windows.DesktopWindows.MainLabel, cancellationToken);

    // The page of each window watches under the label of its view: the questions of an exit go to the main one.
    internal async IAsyncEnumerable<DesktopShellEvent> WatchAsync(string label, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_shell is null) yield break;
        // A page that does not read loses the oldest notice, never the newest question.
        var notices = Channel.CreateBounded<DesktopShellEvent>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        using var registration = _shell.Watch(string.IsNullOrWhiteSpace(label) ? Windows.DesktopWindows.MainLabel : label, value => notices.Writer.TryWrite(value));
        await foreach (var notice in notices.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return notice;
    }

    private DesktopShellPreferences Current()
    {
        if (_shell is null)
            return new("unavailable", DesktopPreferences.Name(DesktopCloseBehavior.Ask), false, Platform, false);
        var policyServer = _shell.DeepLinksPolicyBlockedBy?.Invoke();
        return new("ok", DesktopPreferences.Name(_shell.OnClose), _shell.CanHide, Platform, _shell.EntryAdded, _shell.SessionWidth,
            [.. _shell.SessionWidths().Select(static pair => new DesktopShellSessionWidth(pair.Key, pair.Value))], _shell.TrayAvailable, _shell.Zoom,
            _shell.ReviewPermissions, _shell.InheritPermissions)
        {
            ReconnectRemoteControl = _shell.ReconnectRemoteControl ? true : null,
            KeepAwake = _shell.KeepAwake,
            TurnAlerts = DesktopPreferences.Name(_shell.TurnAlerts),
            DeepLinks = _shell.DeepLinks,
            DeepLinksBlockedByPolicy = policyServer is not null ? true : null,
            DeepLinksPolicyServer = policyServer,
            PromptPopupDelay = _shell.PromptPopupDelay,
        };
    }

    private static string Platform => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
}

internal sealed record DesktopShellRequest;


/// <param name="OnClose"><c>ask</c>, <c>keep</c> or <c>exit</c>.</param>
internal sealed record DesktopShellOnCloseRequest(string? OnClose);

/// <summary><c>ok</c>, or <c>unavailable</c> where the window cannot stay hidden.</summary>
internal sealed record DesktopShellHideResponse(string Status);

/// <param name="Title">The title of the dialog; a default when blank.</param>
/// <param name="InitialDirectory">The folder shown first; ignored unless it is an existing absolute folder.</param>
internal sealed record DesktopShellPickFolderRequest(string? Title, string? InitialDirectory);

/// <param name="Title">The title of the dialog; a default when blank.</param>
/// <param name="Kind">The name of the kind of file the dialog shows, such as <c>Zip</c>; the extension when blank.</param>
/// <param name="Extension">The extension of the files that can be chosen, without a dot.</param>
/// <param name="InitialDirectory">The folder shown first; ignored unless it is an existing absolute folder.</param>
internal sealed record DesktopShellPickFileRequest(string? Title, string? Kind, string? Extension, string? InitialDirectory, string[]? Extensions = null);

/// <param name="Status">
/// <c>ok</c>, <c>canceled</c> (the user chose nothing), <c>busy</c> (a dialog is already open),
/// <c>unavailable</c> (no such dialog on this system) or <c>failed</c>.
/// </param>
/// <param name="Path">The full path of the chosen folder or file; null unless <c>ok</c>.</param>
internal sealed record DesktopShellPickFolderResponse(string Status, string? Path);

/// <param name="Files">The files offered by the native clipboard, without their paths.</param>
/// <param name="IsImage">An unnamed clipboard image, rather than files copied in the file manager.</param>
internal sealed record DesktopShellPasteFilesResponse(DesktopShellDroppedFile[] Files, bool IsImage = false);

/// <param name="Id">The id of a dropped or pasted file.</param>
internal sealed record DesktopShellReadDroppedFileRequest(string? Id);

/// <param name="Status"><c>ok</c>, <c>not_found</c>, <c>too_large</c>, <c>failed</c> or <c>unavailable</c>.</param>
/// <param name="Name">The name of the file, without its folder; null when the id names no file.</param>
/// <param name="MediaType">Its media type, from its content; null unless <c>ok</c>.</param>
/// <param name="Base64">Its content; null unless <c>ok</c>.</param>
internal sealed record DesktopShellDroppedFileResponse(string Status, string? Name, string? MediaType, string? Base64);

/// <param name="Confirmed">The user already agreed to stop the running sessions.</param>
internal sealed record DesktopShellExitRequest(bool Confirmed);

/// <summary><c>ok</c> or <c>unavailable</c>.</summary>
internal sealed record DesktopShellExitResponse(string Status);

/// <summary><c>ok</c>, or <c>unavailable</c> when the application has no entry or the file manager did not open.</summary>
internal sealed record DesktopShellRevealEntryResponse(string Status);

/// <param name="Status"><c>ok</c> or <c>unavailable</c>.</param>
/// <param name="OnClose">
/// What closing the window does: <c>ask</c> (the page asks, on a <c>confirm-close</c> notice), <c>keep</c> (the
/// application keeps running) or <c>exit</c>.
/// </param>
/// <param name="CanKeepRunning">The platform has somewhere for the application to stay (a tray icon, the Dock).</param>
/// <param name="Platform"><c>windows</c>, <c>macos</c> or <c>linux</c>: what that place is called.</param>
/// <param name="EntryAdded">This start added the application to the desktop's applications.</param>
/// <param name="SessionWidth">The user's setting: the width of the conversations, in percent of the space of a session.</param>
/// <param name="SessionWidths">The sessions that are shown with a width of their own, set by an <c>alta appearance</c> command.</param>
/// <param name="TrayIcon">The application has an icon in the notification area; without one on macOS it stays in the Dock.</param>
/// <param name="Zoom">The zoom of the window's view, in percent.</param>
/// <param name="ReviewPermissions">
/// The user's setting: the commands and the file changes of a session are reviewed instead of being approved
/// automatically.
/// </param>
/// <param name="InheritPermissions">
/// The user's setting: a session that another session creates takes the permission mode of its creator, instead
/// of not asking.
/// </param>
internal sealed record DesktopShellPreferences(string Status, string OnClose, bool CanKeepRunning, string Platform, bool EntryAdded,
    int SessionWidth = DesktopPreferences.DefaultSessionWidth, DesktopShellSessionWidth[]? SessionWidths = null, bool TrayIcon = false,
    int Zoom = DesktopPreferences.DefaultZoom, bool ReviewPermissions = false, bool InheritPermissions = false)
{
    /// <summary>
    /// True when the user chose that the sessions that had Remote Control on when CodeAlta exited have it turned on
    /// again when it starts; absent otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReconnectRemoteControl { get; init; }

    /// <summary>
    /// The user's setting: the computer is kept from going to idle sleep while CodeAlta runs; absent without a shell.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? KeepAwake { get; init; }

    /// <summary>
    /// The user's setting: what tells the user that a session is done or waits for them while CodeAlta is in the
    /// background, <c>all</c>, <c>mark</c> or <c>off</c>; absent without a shell.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TurnAlerts { get; init; }

    /// <summary>The user's setting: whether external <c>codealta://</c> deep links are enabled; absent without a shell.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DeepLinks { get; init; }

    /// <summary>True when a Fleet organization policy disables <c>codealta://</c> deep links; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DeepLinksBlockedByPolicy { get; init; }

    /// <summary>The server whose verified policy disables <c>codealta://</c> deep links; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DeepLinksPolicyServer { get; init; }

    /// <summary>
    /// The user's setting: milliseconds to wait after typing a prompt trigger character before opening its popup
    /// (0–2000); absent without a shell.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? PromptPopupDelay { get; init; }
}

/// <summary>Asks to review the commands and the file changes of the sessions, or to approve them automatically.</summary>
/// <param name="Review">Whether they are reviewed.</param>
internal sealed record DesktopShellReviewPermissionsRequest(bool Review);

/// <summary>Asks to give the sessions that agents create the permission mode of their creator, or to let them not ask.</summary>
/// <param name="Inherit">Whether they take the mode of their creator.</param>
internal sealed record DesktopShellInheritPermissionsRequest(bool Inherit);

/// <summary>Asks to turn on again, when CodeAlta starts, the Remote Control of the sessions that had it on.</summary>
/// <param name="Reconnect">Whether it is turned on again.</param>
internal sealed record DesktopShellReconnectRemoteControlRequest(bool Reconnect);

/// <summary>Asks to keep the computer from going to idle sleep while CodeAlta runs, or to let it sleep.</summary>
/// <param name="KeepAwake">Whether the computer is kept awake.</param>
internal sealed record DesktopShellKeepAwakeRequest(bool KeepAwake);

/// <summary>Asks to change what tells the user that a session is done or waits for them while CodeAlta is in the background.</summary>
/// <param name="TurnAlerts"><c>all</c> (a notification and the mark of the application), <c>mark</c> (the mark alone) or <c>off</c>.</param>
internal sealed record DesktopShellTurnAlertsRequest(string? TurnAlerts);

/// <summary>Asks to change the prompt popup trigger delay, in milliseconds (0–2000).</summary>
/// <param name="Milliseconds">Delay in milliseconds from 0 to 2000.</param>
internal sealed record DesktopShellPromptPopupDelayRequest(int Milliseconds);

/// <summary>The width one session is shown with instead of the user's setting.</summary>
internal sealed record DesktopShellSessionWidth(string SessionId, int Percent);

/// <param name="Percent">The width of the conversations, from 40 to 100.</param>
/// <param name="SessionId">The session the user resized, when there is one: it follows the setting again.</param>
internal sealed record DesktopShellSessionWidthRequest(int Percent, string? SessionId = null);

/// <param name="Direction"><c>1</c> zooms in a step, <c>-1</c> out a step, and <c>0</c> back to 100 percent.</param>
internal sealed record DesktopShellZoomRequest(int Direction);

/// <summary>Enables or disables external <c>codealta://</c> deep links.</summary>
/// <param name="Enabled">Whether <c>codealta://</c> deep links are enabled.</param>
internal sealed record DesktopShellDeepLinksRequest(bool Enabled);

/// <summary>Answers a pending confirmation for adding an unknown folder from a <c>codealta://</c> link.</summary>
/// <param name="RequestId">The id from the <c>deep-link-confirm-folder</c> notice.</param>
/// <param name="Approve">True to add the folder as a project and open a new session; false to cancel.</param>
internal sealed record DesktopShellResolveDeepLinkFolderRequest(string? RequestId, bool Approve);

/// <summary>The result of resolving a pending unknown-folder confirmation.</summary>
/// <param name="Status"><c>ok</c>, <c>canceled</c>, <c>not_found</c>, <c>disabled</c>, <c>blocked_by_policy</c>, <c>invalid_folder</c>, <c>failed</c> or <c>unavailable</c>.</param>
/// <param name="Message">Optional detail on failure.</param>
internal sealed record DesktopShellResolveDeepLinkFolderResponse(string Status, string? Message);
