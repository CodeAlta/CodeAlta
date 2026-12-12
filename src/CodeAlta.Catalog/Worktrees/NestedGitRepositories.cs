using CodeAlta.Catalog.Storage;

namespace CodeAlta.Catalog.Worktrees;

/// <summary>
/// The independent checkouts of a project outside git. Stop at the first checkout on each path: a repository
/// owns its contents, including any submodules. Never follow links out of the project or into another checkout.
/// </summary>
public static class NestedGitRepositories
{
    private const int MaximumDepth = 3;
    private const int MaximumFolders = 4096;
    private const int MaximumRepositories = 64;

    /// <summary>Lists the roots under a project in project-relative path order, without starting git.</summary>
    /// <exception cref="ArgumentException"><paramref name="project"/> is blank.</exception>
    /// <exception cref="OperationCanceledException">The scan was cancelled.</exception>
    public static IReadOnlyList<string> Discover(string project, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        if (GitWorktreeService.FindCheckoutRoot(project) is not null) return [];

        var found = new List<string>();
        var pending = new Queue<(DirectoryInfo Directory, int Depth)>();
        pending.Enqueue((new DirectoryInfo(project), 0));
        var remaining = MaximumFolders;
        while (pending.TryDequeue(out var next) && remaining > 0 && found.Count < MaximumRepositories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var child in next.Directory.EnumerateDirectories().Take(remaining).OrderBy(static child => child.Name, StringComparer.Ordinal))
                {
                    if (found.Count == MaximumRepositories) break;
                    remaining--;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Visit(child)) continue;
                    if (Marker(child.FullName) is { } marker)
                    {
                        if (Usable(marker)) found.Add(child.FullName);
                    }
                    else if (next.Depth + 1 < MaximumDepth) pending.Enqueue((child, next.Depth + 1));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A folder the user cannot read contributes no checkouts.
            }
        }

        return found.OrderBy(path => RelativePath(project, path), StringComparer.Ordinal).ToArray();
    }

    /// <summary>Names a nested repository relative to the project, with forward slashes.</summary>
    public static string RelativePath(string project, string root) => Path.GetRelativePath(project, root).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Validates an explicit checkout by the same rules as discovery without scanning its siblings.</summary>
    public static bool IsRoot(string project, string root)
    {
        if (!Path.IsPathFullyQualified(root) || !GitWorktreeService.IsWithin(root, project) || GitWorktreeService.FindCheckoutRoot(project) is not null) return false;
        try
        {
            var relative = Path.TrimEndingDirectorySeparator(Path.GetRelativePath(project, root));
            if (Path.IsPathRooted(relative)) return false;
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length > MaximumDepth || parts[0] is "." or "..") return false;
            var current = new DirectoryInfo(project);
            for (var index = 0; index < parts.Length; index++)
            {
                current = new DirectoryInfo(Path.Combine(current.FullName, parts[index]));
                if (!Visit(current)) return false;
                if (Marker(current.FullName) is { } marker) return index == parts.Length - 1 && Usable(marker);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        return false;
    }

    private static bool Visit(DirectoryInfo folder)
        => !folder.Name.StartsWith('.') && !ProjectManifestScanner.Skipped.Contains(folder.Name) && !folder.Name.AsSpan().ContainsAny('\\', ':') && !folder.Name.Any(char.IsControl)
            && (folder.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.System)) == 0;

    private static string? Marker(string folder)
    {
        var marker = Path.Combine(folder, ".git");
        return Path.Exists(marker) ? marker : null;
    }

    private static bool Usable(string marker)
    {
        try
        {
            var attributes = File.GetAttributes(marker);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            var directory = marker;
            if ((attributes & FileAttributes.Directory) == 0)
            {
                // A linked worktree may point outside the project. Require git's back pointer, not an arbitrary gitdir.
                if (GitWorktreeService.ReadStart(marker) is not { } link || !link.StartsWith("gitdir:", StringComparison.Ordinal)) return false;
                directory = Path.GetFullPath(link[7..].Trim(), Path.GetDirectoryName(marker)!);
                if (GitWorktreeService.ReadStart(Path.Combine(directory, "gitdir")) is not { } back
                    || !CheckoutPaths.Same(Path.GetFullPath(back, directory), marker)) return false;
            }

            var head = new FileInfo(Path.Combine(directory, "HEAD"));
            return head.Exists && (head.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
