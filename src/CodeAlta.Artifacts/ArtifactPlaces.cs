using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>Where a copy of an artifact is, for what depends on it: whether its code is trusted as a project is.</summary>
/// <param name="Folder">The folder of the copy.</param>
/// <param name="Scope">Where it is kept (<see cref="ArtifactCatalogScopes"/>); null for a folder that is in no project and in none of the places CodeAlta keeps artifacts.</param>
/// <param name="Repository">The project of the catalog that holds it, the deepest one; null when none does.</param>
/// <param name="OfProject">Whether it is a folder of a project, which the user trusts as a whole.</param>
public sealed record ArtifactPlace(string Folder, string? Scope, ProjectDescriptor? Repository, bool OfProject);

/// <summary>
/// Says where a folder that holds an artifact is: in a project, among the copies that came from outside, among what a
/// session keeps apart. It is the one place that decides what is "of a project", for the window as for the commands.
/// </summary>
/// <remarks>
/// A folder is of a project when a project of the catalog holds it, and it is neither under a folder of settings (a
/// name that starts with a dot: <c>.alta</c>, where what comes from outside is installed, <c>.git</c>, ...) nor
/// reached through a link, which leads where the path does not say. What a session keeps apart, and what is installed
/// for the user alone, is of no project.
/// </remarks>
public sealed class ArtifactPlaces
{
    private readonly ProjectCatalog _projects;
    private readonly CatalogOptions _options;

    /// <summary>Creates the places.</summary>
    /// <param name="projects">The projects of the catalog.</param>
    /// <param name="options">The folders of this instance.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ArtifactPlaces(ProjectCatalog projects, CatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(options);
        (_projects, _options) = (projects, options);
    }

    /// <summary>Finds where the folder of an artifact is.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="cancellationToken">A token to cancel the read of the catalog.</param>
    /// <returns>Where it is, and whether it is a folder of a project.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    public async ValueTask<ArtifactPlace> LocateAsync(string folder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var full = AsNamed(folder);
        if (IsInside(full, _options.SessionsRoot)) return new(full, ArtifactCatalogScopes.Scratch, null, false);
        if (IsInside(full, Path.Combine(_options.GlobalRoot, "artifacts"))) return new(full, ArtifactCatalogScopes.Global, null, false);
        var repository = (await _projects.LoadAsync(cancellationToken).ConfigureAwait(false))
            .Where(project => project.Kind == ProjectKind.Project && IsInside(full, project.ProjectPath))
            .MaxBy(static project => project.ProjectPath.Length);
        if (repository is null) return new(full, null, null, false);
        if (IsInside(full, InstalledRoot(repository.ProjectPath))) return new(full, ArtifactCatalogScopes.Installed, repository, false);
        return new(full, ArtifactCatalogScopes.Repository, repository, IsProjectFolder(repository.ProjectPath, full));
    }

    /// <summary>Gets the folder of a project where the artifacts that came from outside are installed.</summary>
    /// <param name="projectPath">The folder of the project.</param>
    /// <returns><c>.alta/artifacts</c> under it.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectPath"/> is empty.</exception>
    public static string InstalledRoot(string projectPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        return Path.Combine(projectPath, ".alta", "artifacts");
    }

    /// <summary>
    /// Tells whether a folder inside the folder of a project is the project's: no folder of settings and no link is on
    /// the way from one to the other.
    /// </summary>
    /// <param name="root">The folder of the project, or of the checkout of it that is read.</param>
    /// <param name="folder">A folder, as it is read.</param>
    /// <returns>Whether the folder is inside the root and is the project's.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static bool IsProjectFolder(string root, string folder)
        => IsInside(AsNamed(folder), root) && SettingsFolderBelow(root, folder) is null && LinkedFolderBelow(root, folder) is null;

    /// <summary>Gets the first folder of settings on the way from a root down to a folder inside it: one whose name starts with a dot.</summary>
    /// <param name="root">The root.</param>
    /// <param name="folder">A folder inside it.</param>
    /// <returns>The name of that folder; null when there is none.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static string? SettingsFolderBelow(string root, string folder)
        => Names(root, folder).FirstOrDefault(static name => name.Length > 1 && name.StartsWith('.') && name != "..");

    /// <summary>Gets the first folder that is a link on the way from a root down to a folder inside it, the folder included.</summary>
    /// <param name="root">The root.</param>
    /// <param name="folder">A folder inside it.</param>
    /// <returns>The path of the link; null when there is none.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static string? LinkedFolderBelow(string root, string folder)
    {
        var current = Path.TrimEndingDirectorySeparator(AsNamed(root));
        foreach (var name in Names(root, folder))
        {
            current = Path.Combine(current, name);
            if (new DirectoryInfo(current) is { Exists: true } directory && (directory.LinkTarget is not null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))) return current;
        }

        return null;
    }

    /// <summary>Tells whether a folder is another one, or inside it.</summary>
    /// <param name="folder">A folder.</param>
    /// <param name="root">The folder it may be inside.</param>
    /// <returns>Whether it is the root or below it.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static bool IsInside(string folder, string root)
    {
        var path = Path.TrimEndingDirectorySeparator(AsNamed(folder));
        var parent = Path.TrimEndingDirectorySeparator(AsNamed(root));
        return path.Equals(parent, Comparison) || path.StartsWith(parent + Path.DirectorySeparatorChar, Comparison);
    }

    // The names of the folders from a root down to a folder inside it.
    private static IEnumerable<string> Names(string root, string folder)
        => Path.GetRelativePath(Path.TrimEndingDirectorySeparator(AsNamed(root)), AsNamed(folder))
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(static name => name != ".");

    // A full path under the names its folders have: a short name of Windows (`ALTA~1` for `.alta`) is the folder it
    // stands for, so that what is decided on a name is decided on that one.
    private static string AsNamed(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() && full.Contains('~') ? PhysicalPath.AsStored(full) : full;
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
