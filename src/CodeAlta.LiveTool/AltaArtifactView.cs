using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.LiveTool;

/// <summary>
/// Shows an artifact to the user, in a host that has a view for it. A host without one registers no such service, and
/// <c>alta artifact open</c> is then not part of its commands.
/// </summary>
public interface IAltaArtifactView
{
    /// <summary>The longest path of a folder a tab can name: the reference of a tab, which a window keeps, holds it whole.</summary>
    public const int MaximumFolderLength = 1000;

    /// <summary>Asks the host to show an artifact in a tab of its own.</summary>
    /// <param name="folder">The full path of the folder of the artifact.</param>
    /// <param name="title">The title of the artifact, for the tab until its view has read it; null for none.</param>
    /// <param name="projectId">The id of the project that holds the artifact; null when none does.</param>
    /// <param name="callerSessionId">The session that asks: a host with several windows shows the tab in the window of that session; null for none.</param>
    /// <returns>True when a window received the request; false when none is there to show it.</returns>
    bool Show(string folder, string? title, string? projectId, string? callerSessionId);
}

/// <summary>Summary of an open artifact tab in a host window.</summary>
public sealed record ArtifactLiveViewInfo(
    string Folder,
    string? Id,
    string? Title,
    string? TypeId,
    string? WindowLabel,
    bool Active,
    bool Presenting,
    bool FromOutside,
    string? SpaceId);

/// <summary>Live UI state snapshot of an open artifact tab.</summary>
public sealed record ArtifactLiveViewState(
    string Folder,
    string? TypeId,
    string? WindowLabel,
    bool Active,
    bool Presenting,
    bool FromOutside,
    string? StateJson,
    IReadOnlyList<string> RegisteredActions);

/// <summary>Result of invoking a live view action on an open artifact tab.</summary>
public sealed record ArtifactLiveViewActionResult(
    string Status,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? OutputJson = null,
    string? StateJson = null);

/// <summary>
/// Controls open artifact tabs in a host window: lists open views, inspects live state, runs built-in or type-declared
/// view actions, waits for a newly opened tab, and closes tabs. Hosts without interactive views omit this service.
/// </summary>
public interface IAltaArtifactLiveViews
{
    /// <summary>Maximum UTF-8 byte length allowed for action inputs and outputs (64 KiB).</summary>
    public const int MaximumPayloadBytes = 64 * 1024;

    /// <summary>Default timeout when invoking a live view action or waiting for a view to load.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Lists currently open artifact views visible to the calling session.</summary>
    ValueTask<IReadOnlyList<ArtifactLiveViewInfo>> ListAsync(string? callerSessionId, CancellationToken cancellationToken);

    /// <summary>Reads the latest live state of an open artifact view (or queries the tab directly if open).</summary>
    ValueTask<ArtifactLiveViewState?> GetStateAsync(string folder, string? callerSessionId, CancellationToken cancellationToken);

    /// <summary>Waits until a tab for <paramref name="folder"/> has opened and reported initial live state, or times out.</summary>
    ValueTask<ArtifactLiveViewState?> WaitUntilOpenAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken);

    /// <summary>Runs a built-in (<c>view.*</c>) or type-declared view action on the open tab for <paramref name="folder"/>.</summary>
    ValueTask<ArtifactLiveViewActionResult> InvokeAsync(
        string folder,
        string action,
        string? inputJson,
        TimeSpan timeout,
        string? callerSessionId,
        CancellationToken cancellationToken);

    /// <summary>Closes the open tab for <paramref name="folder"/>, returning <see langword="true"/> if an open view was closed.</summary>
    ValueTask<ArtifactLiveViewActionResult> CloseAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken);
}

/// <summary>Canonical built-in <c>view.*</c> actions supported by every open artifact tab in CodeAlta Desktop.</summary>
public static class BuiltInArtifactViewActions
{
    /// <summary>All built-in host view actions available on every open artifact tab.</summary>
    public static IReadOnlyList<ArtifactViewAction> All { get; } =
    [
        new() { Name = "view.state", Description = "Read the current live state of the open artifact tab (panels, stage mode, selection, zoom, presentation status).", ReadOnly = true },
        new() { Name = "view.reload", Description = "Reload the open artifact tab from disk." },
        new() { Name = "view.panel", Description = "Open or close a side panel or dialog ('editor', 'comments', 'tweaks', 'export', or 'none').", InputSchema = """{"type":"object","properties":{"panel":{"type":"string","enum":["editor","comments","tweaks","export","none"]},"format":{"type":"string","description":"Optional export format id when panel is 'export'."}},"required":["panel"],"additionalProperties":false}""" },
        new() { Name = "view.select", Description = "Set the active selection in the open artifact tab by element or artboard ids (for example ['board:intro']).", InputSchema = """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"}}},"required":["ids"],"additionalProperties":false}""" },
        new() { Name = "view.stage", Description = "Switch the multi-page stage mode ('focused', 'board', 'grid') and/or active board page.", InputSchema = """{"type":"object","properties":{"mode":{"type":"string","enum":["focused","board","grid"]},"page":{"type":"string"}},"additionalProperties":false}""" },
        new() { Name = "view.viewport", Description = "Set the preview viewport preset ('fit', 'desktop', 'tablet', 'phone') and/or zoom factor.", InputSchema = """{"type":"object","properties":{"size":{"type":"string","enum":["fit","desktop","tablet","phone"]},"zoom":{"type":"number","minimum":0.25,"maximum":4}},"additionalProperties":false}""" },
        new() { Name = "view.undo", Description = "Trigger host per-tab Undo for the last artifact editor operation." },
        new() { Name = "view.redo", Description = "Trigger host per-tab Redo for the last undone artifact editor operation." },
    ];

    /// <summary>Finds a built-in <c>view.*</c> action by exact name, or <see langword="null"/>.</summary>
    public static ArtifactViewAction? Find(string name)
    {
        for (var i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Name, name, StringComparison.Ordinal))
                return All[i];
        }
        return null;
    }
}
