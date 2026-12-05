using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Windows;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop.Artifacts;

/// <summary>
/// The requests to show an artifact in a tab, from the commands to the pages of the windows: <c>alta artifact open</c>
/// asks here, and the page of the window that should show the tab reads it on its <c>artifacts.watch</c> channel.
/// </summary>
internal sealed partial class DesktopArtifactTabs : IAltaArtifactView
{
    private readonly DesktopPageWatchers<ArtifactShowEvent> _watchers = new();

    /// <summary>Gets or sets what says which window shows a tab for a session: the tab reference and the session, to the label of the window.</summary>
    internal Func<string, string?, string>? Router { get; set; }

    /// <inheritdoc />
    public bool Show(string folder, string? title, string? projectId, string? callerSessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return _watchers.Publish(new(folder, string.IsNullOrWhiteSpace(title) ? null : title, string.IsNullOrWhiteSpace(projectId) ? null : projectId),
            Router?.Invoke("artifact:" + folder, callerSessionId));
    }

    internal IDisposable Watch(string? label, Action<ArtifactShowEvent> watcher) => _watchers.Watch(label, watcher);
}
