namespace CodeAlta.Catalog;

/// <summary>
/// The folders a project reads its setup from (skills, prompts, MCP servers, configuration, issue views, plugins), the
/// nearest first: the folder of the project, then, for a sub-project, the declared sub-projects whose folder holds its
/// own, then the folder of its repository (<see cref="ProjectDescriptor.InheritedRoots"/>). They come from the
/// descriptor as the catalog computed it: nothing is looked for on the disk. Plans, tasks and automations are not
/// inherited: they stay those of the folder of the project.
/// </summary>
public static class ProjectResourceRoots
{
    /// <summary>Gets the folders of a project, the nearest first: its own, then those it inherits from.</summary>
    /// <param name="project">The project; null for none.</param>
    /// <returns>The folders; empty for no project.</returns>
    public static IReadOnlyList<string> Of(ProjectDescriptor? project)
        => project is null || string.IsNullOrWhiteSpace(project.ProjectPath) ? [] : [project.ProjectPath, .. Inherited(project)];

    /// <summary>Gets the folders a project inherits its setup from, the nearest first; empty for a project that is no sub-project.</summary>
    /// <param name="project">The project; null for none.</param>
    /// <returns>The folders.</returns>
    public static IReadOnlyList<string> Inherited(ProjectDescriptor? project)
        => project is { IsSubProject: true } ? [.. project.InheritedRoots.Where(static root => !string.IsNullOrWhiteSpace(root))] : [];

    /// <summary>
    /// Gets the folders a session of a project writes besides the folder of its project, when it works in that folder
    /// (not in a worktree): the folder of the repository of a sub-project, since a change in a monorepo often crosses
    /// folders, unless its map narrows it to its own folder (<see cref="ProjectWriteScope.Folder"/>). Its settings, and
    /// those of the other projects of the repository, stay protected.
    /// </summary>
    /// <param name="project">The project; null for none.</param>
    /// <returns>The folders; empty for a project that is no sub-project, or one that writes its own folder only.</returns>
    /// <remarks>
    /// The folder of the sub-project is looked at again here, as a session starts: what the catalog keeps of the folders
    /// of a map could be older than a link put in place of one, which must not widen what the session writes.
    /// </remarks>
    public static IReadOnlyList<string> WriteRoots(ProjectDescriptor? project)
        => project is { IsSubProject: true, WriteScope: ProjectWriteScope.Repository, RepositoryPath: { } repository, SubPath: { } subPath }
            && ProjectManifest.ResolveFolder(repository, subPath).State == ProjectManifestFolderState.Ok ? [repository] : [];

    /// <summary>The folder of the code of an artifact, in its folder.</summary>
    public const string ArtifactCodeFolder = "plugin";

    /// <summary>The note of where an installed artifact came from, in its folder.</summary>
    public const string ArtifactSourceFile = ".source.json";

    /// <summary>
    /// Gets what a session attached to an installed artifact never writes inside the folder it works in: the code of
    /// the artifact, which a person trusted as it was or did not, and the note of where it came from. The folder is
    /// under <c>.alta</c> of its project, whose protection does not reach it once it is the folder of the session.
    /// </summary>
    /// <param name="project">The project; null for none.</param>
    /// <returns>The paths; empty for a project that is no installed artifact.</returns>
    public static IReadOnlyList<string> Protected(ProjectDescriptor? project)
        => project is { ProjectPath: { Length: > 0 } folder } ? [.. ProtectedIn(folder).Concat(project.Installed ? ProtectedOf(folder) : []).Distinct(StringComparer.OrdinalIgnoreCase)] : [];

    /// <summary>
    /// Gets the same for a folder a session works in, by where the folder is and whatever the catalog says of it: a
    /// folder <c>.alta/artifacts/&lt;name&gt;</c> is one of an installed artifact, also once its manifest is gone or a
    /// project file names it. What is kept from a session does not depend on what the session can change.
    /// </summary>
    /// <param name="folder">The folder; null for none.</param>
    /// <returns>The paths; empty for a folder that is not the one of an installed artifact.</returns>
    public static IReadOnlyList<string> ProtectedIn(string? folder)
        => IsInstalledArtifactFolder(folder) ? ProtectedOf(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder!))) : [];

    /// <summary>Tells whether a folder is, by where it is, the one of an installed artifact: <c>.alta/artifacts/&lt;name&gt;</c> of some folder.</summary>
    /// <param name="folder">The folder; null for none.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsInstalledArtifactFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            var store = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
            return string.Equals(Path.GetFileName(store), InstalledFolderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(store)), ".alta", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>The folder of <c>.alta</c> of a project where the artifacts that came from outside are installed.</summary>
    public const string InstalledFolderName = "artifacts";

    private static string[] ProtectedOf(string folder) => [Path.Combine(folder, ArtifactCodeFolder), Path.Combine(folder, ArtifactSourceFile)];

    /// <summary>
    /// Gets the folders a session of a sub-project writes besides its own folder when it works in a git worktree: the
    /// folder of its repository in that checkout, as <see cref="WriteRoots"/> gives it in the folder of the project. A
    /// sub-project that is a git submodule has a worktree of its own repository: it writes the root of that checkout.
    /// </summary>
    /// <param name="project">The project; null for none.</param>
    /// <param name="worktreeFolder">The folder the session works in: the folder of the sub-project in its worktree.</param>
    /// <returns>The folders; empty for a project that is no sub-project, one that writes its own folder only, or a folder in no checkout.</returns>
    public static IReadOnlyList<string> WorktreeWriteRoots(ProjectDescriptor? project, string? worktreeFolder)
    {
        if (project is not { IsSubProject: true, WriteScope: ProjectWriteScope.Repository, RepositoryPath: { } repository } || string.IsNullOrWhiteSpace(worktreeFolder))
            return [];
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeFolder));
        if (Worktrees.GitWorktreeService.FindCheckoutRoot(folder) is not { } found) return [];
        var checkout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(found));
        // Where the repository is in this checkout: at the same place from the folder of the sub-project.
        var mapped = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(folder, Path.GetRelativePath(project.ProjectPath, repository))));
        var root = IsSameOrInside(mapped, checkout) ? mapped : checkout;
        return PathsEqual(root, folder) ? [] : [root];
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsSameOrInside(string path, string root)
        => PathsEqual(path, root) || path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
