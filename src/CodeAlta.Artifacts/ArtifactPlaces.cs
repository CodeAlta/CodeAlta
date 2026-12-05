using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>Where a copy of an artifact is, for what depends on it: whether its code is trusted as a project is.</summary>
/// <param name="Folder">The folder of the copy.</param>
/// <param name="Scope">Where it is kept (<see cref="ArtifactCatalogScopes"/>); null for a folder that is in no project and in none of the places CodeAlta keeps artifacts.</param>
/// <param name="Repository">The project of the catalog that holds it, the deepest one; null when none does.</param>
/// <param name="OfProject">Whether it is a folder of a project, which the user trusts as a whole.</param>
public sealed record ArtifactPlace(string Folder, string? Scope, ProjectDescriptor? Repository, bool OfProject)
{
    /// <summary>
    /// Gets a value indicating whether the copy came from outside: it is neither a folder of a project nor what a
    /// session keeps apart. Such a copy is read and shown in the window; it is not given to a web browser, and what
    /// it holds (its review) is not sent to a session.
    /// </summary>
    public bool FromOutside => !OfProject && Scope != ArtifactCatalogScopes.Scratch;
}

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
        // What a session keeps apart is that only where the path says: a link on the way leads elsewhere, to a copy
        // that is then of no place CodeAlta knows, read and not changed.
        if (IsInside(full, _options.SessionsRoot)) return new(full, LinkedFolderBelow(_options.SessionsRoot, full) is null ? ArtifactCatalogScopes.Scratch : null, null, false);
        var global = Path.Combine(_options.GlobalRoot, "artifacts");
        if (IsInside(full, global)) return new(full, LinkedFolderBelow(global, full) is null ? ArtifactCatalogScopes.Global : null, null, false);
        // The project that holds the folder, the closest one first.
        // A folder where an artifact is installed is never the project that holds it, whatever the catalog says of it:
        // a copy that came from outside is not trusted as a project because a file names its folder as one.
        var projects = (await _projects.LoadAsync(cancellationToken).ConfigureAwait(false))
            .Where(static project => project.Kind == ProjectKind.Project && !project.Installed && !ProjectResourceRoots.IsInstalledArtifactFolder(project.ProjectPath))
            .OrderByDescending(static project => project.ProjectPath.Length).ToArray();
        if (projects.FirstOrDefault(project => IsInside(full, project.ProjectPath)) is { } repository) return Place(full, repository, repository.ProjectPath);
        // Another checkout of the repository of a project (a worktree of git) holds the folders of that project too.
        foreach (var project in projects)
        {
            if (CheckoutOf(project.ProjectPath, full) is { } root) return Place(full, project, root);
        }

        return new(full, null, null, false);
    }

    // A folder in a project, by the folder of that project in the checkout that is read.
    private static ArtifactPlace Place(string folder, ProjectDescriptor project, string projectRoot)
        => IsInside(folder, InstalledRoot(projectRoot))
            ? new(folder, ArtifactCatalogScopes.Installed, project, false)
            : new(folder, ArtifactCatalogScopes.Repository, project, IsProjectFolder(projectRoot, folder));

    /// <summary>
    /// Finds the folder of a project in another checkout of its repository, a worktree of git, that holds a folder.
    /// The checkout and the repository must name each other: a folder that only says it is a worktree of a repository
    /// is not one. No process is started.
    /// </summary>
    /// <param name="projectPath">The folder of the project, in the checkout it is registered at.</param>
    /// <param name="folder">A folder.</param>
    /// <returns>The folder of the project in the worktree that holds <paramref name="folder"/>; null when no worktree of its repository does.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static string? CheckoutOf(string projectPath, string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        var project = Path.TrimEndingDirectorySeparator(AsNamed(projectPath));
        try
        {
            for (var checkout = Path.TrimEndingDirectorySeparator(AsNamed(folder)); !string.IsNullOrEmpty(checkout); checkout = Path.GetDirectoryName(checkout))
            {
                // A worktree has a file `.git` that names its folder in the repository: `<repository>/.git/worktrees/<name>`.
                var pointer = new FileInfo(Path.Combine(checkout, ".git"));
                if (!pointer.Exists || pointer.Length > 4096) continue;
                var named = File.ReadAllText(pointer.FullName).Trim();
                if (!named.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
                var admin = Path.GetFullPath(named["gitdir:".Length..].Trim(), checkout);
                // And the repository names the worktree back: its `gitdir` is the `.git` of this checkout.
                var back = new FileInfo(Path.Combine(admin, "gitdir"));
                var common = new FileInfo(Path.Combine(admin, "commondir"));
                if (!back.Exists || back.Length > 4096 || !common.Exists || common.Length > 4096) return null;
                if (!string.Equals(AsNamed(Path.GetFullPath(File.ReadAllText(back.FullName).Trim(), admin)), AsNamed(pointer.FullName), StringComparison.Ordinal)) return null;
                // The checkout the project is registered at is the one that holds `<repository>/.git`, and the folder
                // of the worktree is one git made in it: a folder elsewhere that names a repository is not its worktree.
                var repository = Path.TrimEndingDirectorySeparator(AsNamed(Path.GetFullPath(File.ReadAllText(common.FullName).Trim(), admin)));
                if (Path.GetFileName(repository) != ".git"
                    || !string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AsNamed(admin))), Path.Combine(repository, "worktrees"), StringComparison.Ordinal)) return null;
                var main = Path.GetDirectoryName(repository);
                if (main is null || !IsInside(project, main)) return null;
                var root = Path.GetFullPath(Path.Combine(checkout, Path.GetRelativePath(main, project)));
                return IsInside(folder, root) ? root : null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // What cannot be read says nothing.
        }

        return null;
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
            // A link by what it leads to: a folder a system marks for another reason (a placeholder of a cloud drive) is a folder.
            if (new DirectoryInfo(current) is { Exists: true, LinkTarget: not null }) return current;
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
        return path.Equals(parent, StringComparison.Ordinal) || path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // The names of the folders from a root down to a folder inside it.
    private static IEnumerable<string> Names(string root, string folder)
        => Path.GetRelativePath(Path.TrimEndingDirectorySeparator(AsNamed(root)), AsNamed(folder))
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(static name => name != ".");

    // A full path under the names its folders have on the disk: a short name of Windows (`ALTA~1` for `.alta`) is the
    // folder it stands for, and a name written in another case is the folder the disk has under that spelling, or
    // none. What is decided on the names of a path is decided on those, compared letter for letter: two folders that
    // a volume keeps apart by the case of a letter are never one.
    private static string AsNamed(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return PhysicalPath.AsStored(Path.GetFullPath(path));
    }
}
