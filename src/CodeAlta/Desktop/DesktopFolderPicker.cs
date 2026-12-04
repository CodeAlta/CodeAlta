using NeoAstra;
using NeoAstra.Desktop;
using NeoAstra.Desktop.Dialogs;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>How a folder pick ended.</summary>
internal enum DesktopFolderPickStatus
{
    /// <summary>The user chose a folder.</summary>
    Ok,

    /// <summary>The user closed the dialog without choosing.</summary>
    Canceled,

    /// <summary>This system has no folder dialog.</summary>
    Unavailable,

    /// <summary>The dialog could not be shown, or what it returned is not an existing folder.</summary>
    Failed,
}

/// <param name="Status">How the pick ended.</param>
/// <param name="Path">The full path of the chosen folder; null unless <see cref="DesktopFolderPickStatus.Ok"/>.</param>
internal readonly record struct DesktopFolderPick(DesktopFolderPickStatus Status, string? Path = null);

/// <summary>
/// Lets the user choose a folder with the dialog of the operating system: NeoAstra's folder dialog, which on Windows
/// is the Explorer file dialog in folder mode, with the address bar, the search box and a field a path can be pasted
/// into (the folder tree of <c>SHBrowseForFolder</c> only where that dialog cannot be created).
/// </summary>
internal static class DesktopFolderPicker
{
    /// <summary>Shows the dialog over a window and returns the chosen folder.</summary>
    /// <param name="window">The window the dialog belongs to.</param>
    /// <param name="dialogs">NeoAstra's dialogs; null where there are none.</param>
    /// <param name="title">The title of the dialog.</param>
    /// <param name="initialDirectory">The folder shown first; ignored unless it is an existing absolute folder.</param>
    /// <param name="cancellationToken">Cancels the wait where the platform dialog can be canceled.</param>
    /// <returns>The pick; this method does not throw for a dialog that fails.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="window"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="title"/> is empty.</exception>
    internal static async Task<DesktopFolderPick> PickAsync(NeoWindow window, INeoDialogs? dialogs, string title, string? initialDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var pick = dialogs is null
            ? new(DesktopFolderPickStatus.Unavailable)
            : await ShowNeoAstraDialogAsync(window, dialogs, title, ExistingDirectory(initialDirectory), cancellationToken).ConfigureAwait(false);
        // The page tells the user; the log keeps why for a report.
        if (pick.Status is DesktopFolderPickStatus.Unavailable or DesktopFolderPickStatus.Failed && LogManager.IsInitialized)
            LogManager.GetLogger("CodeAlta.Desktop").Warn(pick.Status == DesktopFolderPickStatus.Unavailable
                ? "No folder dialog is available on this desktop: the folder was not asked for."
                : "The folder dialog could not be shown, or did not return an existing folder.");
        return pick;
    }

    /// <summary>Keeps a path only when it names an existing folder by its full path.</summary>
    internal static string? ExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Contains('\0')) return null;
        try
        {
            var trimmed = path.Trim();
            return Path.IsPathFullyQualified(trimmed) && Directory.Exists(trimmed) ? Path.GetFullPath(trimmed) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Shows NeoAstra's folder dialog and reads its answer: one existing folder, or why there is none.</summary>
    internal static async Task<DesktopFolderPick> ShowNeoAstraDialogAsync(NeoWindow? window, INeoDialogs dialogs, string title, string? initial, CancellationToken cancellationToken)
    {
        try
        {
            var result = await dialogs.OpenFoldersAsync(new NeoFileDialogOptions
            {
                Owner = window, Title = title, InitialDirectory = initial, Scope = new NeoFileScope(Roots(initial)),
            }, cancellationToken).ConfigureAwait(false);
            return result.Status switch
            {
                NeoDesktopStatus.Success when result.Value is [var path, ..] && ExistingDirectory(path) is { } folder => new(DesktopFolderPickStatus.Ok, folder),
                NeoDesktopStatus.Canceled => new(DesktopFolderPickStatus.Canceled),
                NeoDesktopStatus.Unsupported => new(DesktopFolderPickStatus.Unavailable),
                _ => new(DesktopFolderPickStatus.Failed),
            };
        }
        catch (OperationCanceledException)
        {
            return new(DesktopFolderPickStatus.Canceled);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(DesktopFolderPickStatus.Failed);
        }
    }

    /// <summary>Shows NeoAstra's file dialog for one file of a kind and reads its answer: one existing file, or why there is none.</summary>
    /// <param name="window">The window the dialog belongs to; null for none.</param>
    /// <param name="dialogs">NeoAstra's dialogs; null where there are none.</param>
    /// <param name="title">The title of the dialog.</param>
    /// <param name="kind">The name of the kind of file, such as <c>Zip</c>.</param>
    /// <param name="extension">Its extension, without a dot.</param>
    /// <param name="initial">The folder shown first; null for the one the system chooses.</param>
    /// <param name="cancellationToken">Cancels the wait where the platform dialog can be canceled.</param>
    /// <returns>The pick, whose path is the file; this method does not throw for a dialog that fails.</returns>
    internal static Task<DesktopFolderPick> PickFileAsync(NeoWindow? window, INeoDialogs? dialogs, string title, string kind, string extension, string? initial,
        CancellationToken cancellationToken)
        => PickFileAsync(window, dialogs, title, kind, [extension], initial, cancellationToken);

    internal static async Task<DesktopFolderPick> PickFileAsync(NeoWindow? window, INeoDialogs? dialogs, string title, string kind, IReadOnlyList<string> extensions, string? initial,
        CancellationToken cancellationToken)
    {
        if (dialogs is null) return new(DesktopFolderPickStatus.Unavailable);
        if (extensions.Count == 0) return new(DesktopFolderPickStatus.Failed);
        try
        {
            var result = await dialogs.OpenFilesAsync(new NeoFileDialogOptions
            {
                Owner = window, Title = title, InitialDirectory = initial, AllowMultiple = false,
                Filters = [new NeoFileDialogFilter(kind, [.. extensions])], Scope = new NeoFileScope(Roots(initial)),
            }, cancellationToken).ConfigureAwait(false);
            return result.Status switch
            {
                NeoDesktopStatus.Success when result.Value is [var path, ..] && ExistingFile(path) is { } file => new(DesktopFolderPickStatus.Ok, file),
                NeoDesktopStatus.Canceled => new(DesktopFolderPickStatus.Canceled),
                NeoDesktopStatus.Unsupported => new(DesktopFolderPickStatus.Unavailable),
                _ => new(DesktopFolderPickStatus.Failed),
            };
        }
        catch (OperationCanceledException)
        {
            return new(DesktopFolderPickStatus.Canceled);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(DesktopFolderPickStatus.Failed);
        }
    }

    // Keeps a path only when it names an existing file by its full path.
    private static string? ExistingFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Contains('\0')) return null;
        try
        {
            return Path.IsPathFullyQualified(path) && File.Exists(path) ? Path.GetFullPath(path) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return null;
        }
    }

    // The dialog may return any folder of the machine: the scope is every root, and the share of a first folder on the network.
    internal static IReadOnlyList<string> Roots(string? initial)
    {
        List<string> roots = OperatingSystem.IsWindows()
            ? [.. DriveInfo.GetDrives().Where(static drive => drive.IsReady).Select(static drive => drive.RootDirectory.FullName)]
            : ["/"];
        if (initial is not null && Path.GetPathRoot(initial) is { Length: > 0 } root && Directory.Exists(root)
            && !roots.Any(known => string.Equals(Path.TrimEndingDirectorySeparator(known), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)))
            roots.Add(root);
        return roots;
    }
}
