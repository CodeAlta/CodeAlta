using System.Globalization;

namespace CodeAlta.Artifacts;

/// <summary>
/// A change of several files of an artifact folder that happens whole or not at all: an upgrade of its type, which
/// rewrites its files together, or a new revision read from a store. The change is made in a folder beside the folder,
/// which takes the place of the folder once the change ended; a change that fails, or a process that stops in the
/// middle, leaves the artifact as it was.
/// </summary>
/// <remarks>
/// A change holds a file beside the folder open for as long as it runs. A recovery, in this process or in another,
/// leaves alone what such a file says is still being written: two processes of CodeAlta never undo each other.
/// </remarks>
public static class ArtifactFolderChange
{
    // The folder a change is made in, the folder as it was while the other takes its place, and the file a change holds.
    private const string ChangingMark = ".changing-";
    private const string ReplacedMark = ".replaced-";
    private const string HeldMark = ".changing-held-";

    /// <summary>Changes an artifact folder in a copy of it, which replaces the folder when the change ended.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">The change. It receives the copy and writes there; an exception it throws cancels everything. It is awaited to its end before the copy takes the place of the folder.</param>
    /// <param name="cancellationToken">A token to cancel the change. It is honored until the change ended: once the copy starts to take the place of the folder, it does.</param>
    /// <returns>A task that ends when the folder is replaced.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is null.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">The folder holds a link, which is not copied, or the folder could not be replaced.</exception>
    /// <exception cref="OperationCanceledException">The change was canceled: the folder is as it was.</exception>
    public static ValueTask ApplyAsync(string folder, Func<string, CancellationToken, ValueTask> change, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(change);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return ReplaceAsync(target, async (copy, token) =>
        {
            Copy(target, copy);
            await change(copy, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>
    /// Replaces an artifact folder by another one, whole: a new revision of the artifact that was read from a store. The
    /// new folder is made beside the folder and takes its place once it is whole.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="create">What makes the new folder. It receives a path beside the folder, at which nothing exists, and creates the folder there; an exception it throws cancels everything. It is awaited to its end before the new folder takes the place of the folder.</param>
    /// <param name="cancellationToken">A token to cancel the replacement, honored until the new folder is made.</param>
    /// <returns>A task that ends when the folder is replaced.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="create"/> is null.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="create"/> created no folder.</exception>
    /// <exception cref="IOException">The folder could not be replaced: it is as it was.</exception>
    /// <exception cref="OperationCanceledException">The replacement was canceled: the folder is as it was.</exception>
    public static async ValueTask ReplaceAsync(string folder, Func<string, CancellationToken, ValueTask> create, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(create);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Recover(target);
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        // The time first: of two folders left behind, the one of the later change is the artifact.
        var id = DateTime.UtcNow.Ticks.ToString("x16", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        var changing = target + ChangingMark + id;
        var replaced = target + ReplacedMark + id;
        // Held open while the change runs, and removed when it is closed: what tells a recovery to wait.
        await using var held = new FileStream(target + HeldMark + id, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            await create(changing, cancellationToken).ConfigureAwait(false);
            if (!Directory.Exists(changing)) throw new InvalidOperationException("The new folder of the artifact was not created.");
            // The last moment to stop: from here on, the folder is replaced or put back.
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(target, replaced);
        }
        catch
        {
            Delete(changing);
            throw;
        }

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
    /// It is called before a folder is read: it does nothing when no change was interrupted, and leaves alone a change
    /// that still runs, in this process or in another.
    /// </summary>
    /// <param name="folder">The folder of the artifact, which may be missing when the interruption came between the two renames.</param>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="IOException">The folder could not be put back.</exception>
    public static void Recover(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.GetDirectoryName(target);
        if (parent is null || !Directory.Exists(parent)) return;
        var name = Path.GetFileName(target);
        // Listed and compared by name: a folder may be named with the characters a search pattern gives a meaning to.
        // Only a name that ends with the id of a change is what a change left: a folder someone named `deck.changing-notes`
        // is theirs.
        string[] Left(string mark) => [.. Directory.EnumerateFileSystemEntries(parent)
            .Where(entry => Path.GetFileName(entry) is var entryName && entryName.StartsWith(name + mark, StringComparison.Ordinal) && IsId(entryName.AsSpan(name.Length + mark.Length)))
            .OrderByDescending(static entry => entry, StringComparer.Ordinal)];
        bool Running(string entry, string mark) => IsHeld(target + HeldMark + Path.GetFileName(entry)[(name.Length + mark.Length)..]);

        // The folder as it was is the artifact when nothing is at its place: the latest one, since an older one is what a
        // change that ended could not remove.
        foreach (var replaced in Left(ReplacedMark).Where(Directory.Exists))
        {
            if (Running(replaced, ReplacedMark)) continue;
            if (Directory.Exists(target)) Delete(replaced);
            else Directory.Move(replaced, target);
        }

        foreach (var changing in Left(ChangingMark).Where(Directory.Exists))
        {
            if (!Running(changing, ChangingMark)) Delete(changing);
        }

        // The file of a change that stopped without closing it.
        foreach (var held in Left(HeldMark).Where(File.Exists))
        {
            if (!IsHeld(held)) TryDeleteFile(held);
        }
    }

    // The id of a change: the time it started, in 16 hexadecimal digits, and 8 more that no other change has.
    private static bool IsId(ReadOnlySpan<char> text)
        => text.Length == 25 && text[16] == '-' && !text[..16].ContainsAnyExcept("0123456789abcdef") && !text[17..].ContainsAnyExcept("0123456789abcdef");

    // Whether a change still holds its file: it cannot be opened while it does.
    private static bool IsHeld(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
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
            if (!Directory.Exists(folder)) return;
            // A file marked read-only is not removed on Windows until the mark is.
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None }))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReadOnly)) file.Attributes &= ~FileAttributes.ReadOnly;
            }

            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // What a system still holds open is removed by the next call of Recover.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another process took it meanwhile: its change runs.
        }
    }
}
