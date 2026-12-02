using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>
/// A change of several files of an artifact folder that happens whole or not at all: an upgrade of its type, which
/// rewrites its files together, or a new revision read from a store. The change is prepared in a folder beside the
/// artifact and committed into the artifact folder in place once it ended; a change that fails, or a process that stops
/// in the middle, leaves the artifact as it was.
/// </summary>
/// <remarks>
/// <para>
/// Keeping the artifact folder itself in place preserves open directory handles to it (such as an agent session or shell
/// whose working directory is the artifact folder): on Windows renaming that folder fails with a sharing violation, and
/// on Unix replacing it would orphan the process's working directory.
/// </para>
/// <para>
/// A change holds a file beside the folder open for as long as it runs. A recovery, in this process or in another,
/// leaves alone what such a file says is still being written: two processes of CodeAlta never undo each other.
/// </para>
/// </remarks>
public static class ArtifactFolderChange
{
    // The folder a change is made in, the backup of the folder as it was, the commit marker, the staged file used for
    // atomic file replacement, and the file a change holds open while it runs.
    private const string ChangingMark = ".changing-";
    private const string ReplacedMark = ".replaced-";
    private const string CommittingMark = ".committing-";
    private const string StageFileMark = ".changing-stage-";
    private const string HeldMark = ".changing-held-";

    private static readonly TimeSpan RetryLimit = TimeSpan.FromSeconds(2);

    /// <summary>Changes an artifact folder in a copy of it, which is committed into the folder when the change ended.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">The change. It receives the copy and writes there; an exception it throws cancels everything. It is awaited to its end before the folder is updated.</param>
    /// <param name="cancellationToken">A token to cancel the change. It is honored until the change ended: once the folder starts to be updated, it finishes or rolls back.</param>
    /// <returns>A task that ends when the folder is updated.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is null.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">The folder holds a link, which is not copied, or the folder could not be updated.</exception>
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
    /// new folder is made beside the folder and committed into the folder in place once it is whole.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="create">What makes the new folder. It receives a path beside the folder, at which nothing exists, and creates the folder there; an exception it throws cancels everything. It is awaited to its end before the folder is updated.</param>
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
        var committing = target + CommittingMark + id;
        var stageFile = target + StageFileMark + id;
        // Held open while the change runs, and removed when it is closed: what tells a recovery to wait.
        await using var held = new FileStream(target + HeldMark + id, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        FolderTree stagedTree;
        try
        {
            await create(changing, cancellationToken).ConfigureAwait(false);
            if (!Directory.Exists(changing)) throw new InvalidOperationException("The new folder of the artifact was not created.");
            // The last moment to stop: from here on, the folder is updated or put back.
            cancellationToken.ThrowIfCancellationRequested();
            // Validate the staged tree (no links) and back up the existing folder before mutating target in place.
            stagedTree = CollectTree(changing);
            Copy(target, replaced);
            // Once the committing marker exists, Recover knows target may be half-changed and restores it from replaced.
            using (new FileStream(committing, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        }
        catch
        {
            TryDeleteFile(committing);
            Delete(changing);
            Delete(replaced);
            throw;
        }

        try
        {
            await SyncInPlaceAsync(stagedTree, target, stageFile).ConfigureAwait(false);
        }
        catch
        {
            // The folder goes back to its place: the change did not happen. Remove the committing marker only after the
            // rollback completes; if rollback itself hits an I/O error, leave committing and replaced for Recover.
            var rolledBack = false;
            try
            {
                await SyncInPlaceAsync(CollectTree(replaced), target, stageFile).ConfigureAwait(false);
                await DeleteFileAsync(committing).ConfigureAwait(false);
                rolledBack = true;
            }
            catch (Exception rollbackException) when (rollbackException is IOException or UnauthorizedAccessException)
            {
                // Keep committing and replaced on disk so the next Recover restores target once the fault clears.
            }

            Delete(changing);
            if (rolledBack) Delete(replaced);
            throw;
        }

        // Removing the committing marker atomically seals the commit: any crash after this point leaves target as v2.
        await DeleteFileAsync(committing).ConfigureAwait(false);
        Delete(changing);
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
        string IdOf(string entry, string mark) => Path.GetFileName(entry)[(name.Length + mark.Length)..];
        bool Running(string entry, string mark) => IsHeld(target + HeldMark + IdOf(entry, mark));

        // An interrupted in-place commit: restore target from the oldest backup of an interrupted commit before
        // deleting any leftover folders.
        var restoredFromCommit = false;
        foreach (var marker in Left(CommittingMark).Where(File.Exists).Reverse())
        {
            if (Running(marker, CommittingMark)) continue;
            if (!restoredFromCommit)
            {
                var id = IdOf(marker, CommittingMark);
                var backup = target + ReplacedMark + id;
                if (Directory.Exists(backup))
                {
                    Directory.CreateDirectory(target);
                    SyncInPlace(CollectTree(backup), target, target + StageFileMark + id);
                    restoredFromCommit = true;
                }
            }

            DeleteFile(marker);
        }

        // The folder as it was is the artifact when nothing is at its place (interrupted directory move from an older
        // version): the latest one, since an older one is what a change that ended could not remove.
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

        foreach (var stage in Left(StageFileMark).Where(File.Exists))
        {
            if (!Running(stage, StageFileMark)) TryDeleteFile(stage);
        }

        // The file of a change that stopped without closing it.
        foreach (var held in Left(HeldMark).Where(File.Exists))
        {
            if (!IsHeld(held)) TryDeleteFile(held);
        }
    }

    private readonly record struct FolderTree(HashSet<string> Directories, Dictionary<string, FileInfo> Files);

    private static FolderTree CollectTree(string root)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var files = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        CollectEntries(root, string.Empty, directories, files);
        return new(directories, files);
    }

    private static void CollectEntries(string folder, string prefix, HashSet<string> directories, Dictionary<string, FileInfo> files)
    {
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null) throw new IOException($"'{entry.FullName}' is a link: an artifact holds files, not links.");
            var relative = prefix.Length == 0 ? entry.Name : prefix + Path.DirectorySeparatorChar + entry.Name;
            if (entry is DirectoryInfo)
            {
                directories.Add(relative);
                CollectEntries(entry.FullName, relative, directories, files);
            }
            else if (entry is FileInfo file)
            {
                files[relative] = file;
            }
        }
    }

    private static async ValueTask SyncInPlaceAsync(FolderTree source, string destination, string stageFile)
    {
        var current = CollectTree(destination);
        try
        {
            // Delete removed files first (using exact Ordinal relative paths so case-only renames and file<->directory
            // swaps remove the old entry before creating the new one).
            foreach (var (relative, existingFile) in current.Files)
            {
                if (!source.Files.ContainsKey(relative))
                {
                    await DeleteFileAsync(existingFile.FullName).ConfigureAwait(false);
                }
            }

            // Delete removed directories deepest-first.
            var dirsToRemove = OrderDeepestFirst(current.Directories, source.Directories);
            foreach (var relative in dirsToRemove)
            {
                await DeleteDirectoryAsync(Path.Combine(destination, relative)).ConfigureAwait(false);
            }

            // Create missing directories shallowest-first.
            var dirsToCreate = OrderShallowestFirst(source.Directories, current.Directories);
            foreach (var relative in dirsToCreate)
            {
                Directory.CreateDirectory(Path.Combine(destination, relative));
            }

            // Replace new or modified files atomically through a sibling stage file; skip unchanged files so readers and
            // viewers are not disturbed.
            foreach (var (relative, sourceFile) in source.Files)
            {
                var destinationPath = Path.Combine(destination, relative);
                var sourceReadOnly = sourceFile.Attributes.HasFlag(FileAttributes.ReadOnly);
                if (current.Files.TryGetValue(relative, out var existingFile)
                    && existingFile.Attributes.HasFlag(FileAttributes.ReadOnly) == sourceReadOnly
                    && existingFile.Length == sourceFile.Length
                    && FilesHaveSameBytes(sourceFile.FullName, existingFile.FullName))
                {
                    continue;
                }

                ClearReadOnly(destinationPath);
                StageCopy(sourceFile.FullName, stageFile);
                await StagedFileReplacement.MoveOverAsync(stageFile, destinationPath).ConfigureAwait(false);
                if (sourceReadOnly)
                {
                    File.SetAttributes(destinationPath, File.GetAttributes(destinationPath) | FileAttributes.ReadOnly);
                }
            }
        }
        finally
        {
            TryDeleteFile(stageFile);
        }
    }

    private static void SyncInPlace(FolderTree source, string destination, string stageFile)
    {
        var current = CollectTree(destination);
        try
        {
            foreach (var (relative, existingFile) in current.Files)
            {
                if (!source.Files.ContainsKey(relative))
                {
                    DeleteFile(existingFile.FullName);
                }
            }

            foreach (var relative in OrderDeepestFirst(current.Directories, source.Directories))
            {
                DeleteDirectory(Path.Combine(destination, relative));
            }

            foreach (var relative in OrderShallowestFirst(source.Directories, current.Directories))
            {
                Directory.CreateDirectory(Path.Combine(destination, relative));
            }

            foreach (var (relative, sourceFile) in source.Files)
            {
                var destinationPath = Path.Combine(destination, relative);
                var sourceReadOnly = sourceFile.Attributes.HasFlag(FileAttributes.ReadOnly);
                if (current.Files.TryGetValue(relative, out var existingFile)
                    && existingFile.Attributes.HasFlag(FileAttributes.ReadOnly) == sourceReadOnly
                    && existingFile.Length == sourceFile.Length
                    && FilesHaveSameBytes(sourceFile.FullName, existingFile.FullName))
                {
                    continue;
                }

                ClearReadOnly(destinationPath);
                StageCopy(sourceFile.FullName, stageFile);
                StagedFileReplacement.MoveOver(stageFile, destinationPath);
                if (sourceReadOnly)
                {
                    File.SetAttributes(destinationPath, File.GetAttributes(destinationPath) | FileAttributes.ReadOnly);
                }
            }
        }
        finally
        {
            TryDeleteFile(stageFile);
        }
    }

    private static List<string> OrderDeepestFirst(HashSet<string> candidates, HashSet<string> keep)
    {
        var result = new List<string>();
        foreach (var dir in candidates)
        {
            if (!keep.Contains(dir)) result.Add(dir);
        }

        result.Sort(static (a, b) =>
        {
            var depth = CountSeparators(b).CompareTo(CountSeparators(a));
            return depth != 0 ? depth : b.Length.CompareTo(a.Length);
        });
        return result;
    }

    private static List<string> OrderShallowestFirst(HashSet<string> candidates, HashSet<string> existing)
    {
        var result = new List<string>();
        foreach (var dir in candidates)
        {
            if (!existing.Contains(dir)) result.Add(dir);
        }

        result.Sort(static (a, b) =>
        {
            var depth = CountSeparators(a).CompareTo(CountSeparators(b));
            return depth != 0 ? depth : a.Length.CompareTo(b.Length);
        });
        return result;
    }

    private static int CountSeparators(string path)
    {
        var count = 0;
        var sep = Path.DirectorySeparatorChar;
        foreach (var ch in path)
        {
            if (ch == sep) count++;
        }

        return count;
    }

    private static void StageCopy(string sourceFile, string stageFile)
    {
        TryDeleteFile(stageFile);
        File.Copy(sourceFile, stageFile, overwrite: true);
        ClearReadOnly(stageFile);
    }

    private static bool FilesHaveSameBytes(string first, string second)
    {
        try
        {
            using var a = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var b = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (a.Length != b.Length) return false;
            var bufferA = ArrayPool<byte>.Shared.Rent(8192);
            var bufferB = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (true)
                {
                    var readA = a.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
                    var readB = b.ReadAtLeast(bufferB, bufferB.Length, throwOnEndOfStream: false);
                    if (readA != readB) return false;
                    if (readA == 0) return true;
                    if (!bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB))) return false;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bufferA);
                ArrayPool<byte>.Shared.Return(bufferB);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async ValueTask DeleteFileAsync(string path)
    {
        ClearReadOnly(path);
        var started = Stopwatch.GetTimestamp();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (IsTransientWindowsLock(ex, started))
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
        }
    }

    private static void DeleteFile(string path)
    {
        ClearReadOnly(path);
        var started = Stopwatch.GetTimestamp();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (IsTransientWindowsLock(ex, started))
            {
                Thread.Sleep(delay);
            }
        }
    }

    private static async ValueTask DeleteDirectoryAsync(string path)
    {
        ClearReadOnly(path);
        var started = Stopwatch.GetTimestamp();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            catch (Exception ex) when (IsTransientWindowsLock(ex, started))
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
        }
    }

    private static void DeleteDirectory(string path)
    {
        ClearReadOnly(path);
        var started = Stopwatch.GetTimestamp();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try
            {
                Directory.Delete(path, recursive: false);
                return;
            }
            catch (Exception ex) when (IsTransientWindowsLock(ex, started))
            {
                Thread.Sleep(delay);
            }
        }
    }

    private static bool IsTransientWindowsLock(Exception ex, long started)
        => OperatingSystem.IsWindows()
            && (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) == 32))
            && Stopwatch.GetElapsedTime(started) < RetryLimit;

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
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
            if (!File.Exists(path)) return;
            ClearReadOnly(path);
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another process took it meanwhile: its change runs.
        }
    }
}
