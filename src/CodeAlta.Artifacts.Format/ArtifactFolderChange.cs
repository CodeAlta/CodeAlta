namespace CodeAlta.Artifacts;

/// <summary>
/// A change of several files of an artifact folder that happens whole or not at all: an upgrade of its type, which
/// rewrites its files together. The change is made in a copy beside the folder, which takes the place of the folder
/// once the change ended; a change that fails, or a process that stops in the middle, leaves the artifact as it was.
/// </summary>
public static class ArtifactFolderChange
{
    // The copy a change is made in, and the folder as it was while the copy takes its place.
    private const string ChangingMark = ".changing-";
    private const string ReplacedMark = ".replaced-";

    /// <summary>Changes an artifact folder in a copy of it, which replaces the folder when the change ended.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">The change. It receives the copy and writes there; an exception it throws cancels everything.</param>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">The folder holds a link, which is not copied.</exception>
    public static void Apply(string folder, Action<string> change)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(change);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Replace(target, copy =>
        {
            Copy(target, copy);
            change(copy);
        });
    }

    /// <summary>
    /// Replaces an artifact folder by another one, whole: a new revision of the artifact that was read from a store. The
    /// new folder is made beside the folder and takes its place once it is whole.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="create">What makes the new folder. It receives a path beside the folder, at which nothing exists, and creates the folder there; an exception it throws cancels everything.</param>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="create"/> created no folder.</exception>
    public static void Replace(string folder, Action<string> create)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(create);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Recover(target);
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        var id = Guid.NewGuid().ToString("N")[..8];
        var changing = target + ChangingMark + id;
        var replaced = target + ReplacedMark + id;
        try
        {
            create(changing);
            if (!Directory.Exists(changing)) throw new InvalidOperationException("The new folder of the artifact was not created.");
        }
        catch
        {
            Delete(changing);
            throw;
        }

        Directory.Move(target, replaced);
        try
        {
            Directory.Move(changing, target);
        }
        catch
        {
            // The folder goes back to its place: the change did not happen.
            Directory.Move(replaced, target);
            Delete(changing);
            throw;
        }

        Delete(replaced);
    }

    /// <summary>
    /// Puts an artifact folder back as it was when a change of it was interrupted, and removes what the change left.
    /// It is called before a folder is read: it does nothing when no change was interrupted.
    /// </summary>
    /// <param name="folder">The folder of the artifact, which may be missing when the interruption came between the two renames.</param>
    public static void Recover(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.GetDirectoryName(target);
        if (parent is null || !Directory.Exists(parent)) return;
        var name = Path.GetFileName(target);
        // The folder as it was is the artifact when nothing is at its place: the copy never took it.
        foreach (var replaced in Directory.GetDirectories(parent, name + ReplacedMark + "*"))
        {
            if (Directory.Exists(target)) Delete(replaced);
            else Directory.Move(replaced, target);
        }

        foreach (var changing in Directory.GetDirectories(parent, name + ChangingMark + "*")) Delete(changing);
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null) throw new IOException($"'{entry.FullName}' is a link: an artifact holds files, not links.");
            var path = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo) Copy(entry.FullName, path);
            else File.Copy(entry.FullName, path);
        }
    }

    private static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // What a system still holds open is removed by the next call of Recover.
        }
    }
}
