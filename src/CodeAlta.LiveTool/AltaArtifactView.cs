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
