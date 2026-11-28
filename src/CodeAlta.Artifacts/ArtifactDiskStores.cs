using System.Security.Cryptography;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The store of the artifacts kept as folders on this computer: a folder of a project, where git is its history. The
/// folder is the artifact as it is, and the revision it tells is a hash of the content of the folder; where the folder
/// is in a git repository, the commits that changed it are its older revisions (<see cref="ArtifactGitHistory"/>).
/// </summary>
/// <remarks>
/// A reference is the full path of the folder of an artifact, which its caller chose: the store does not decide which
/// folders a caller may name. A place is a folder whose direct sub-folders are artifacts.
/// </remarks>
public sealed class FolderArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "folder";

    private readonly Func<IReadOnlyList<ArtifactStoreLocation>> _locations;
    private readonly FilePathLocks _locks;

    /// <summary>Creates the store.</summary>
    /// <param name="locations">Gives the places the user connected: each is the full path of a folder.</param>
    /// <param name="locks">The locks that order the writers of one folder in this process.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public FolderArtifactStore(Func<IReadOnlyList<ArtifactStoreLocation>> locations, FilePathLocks locks)
    {
        ArgumentNullException.ThrowIfNull(locations);
        ArgumentNullException.ThrowIfNull(locks);
        (_locations, _locks) = (locations, locks);
    }

    /// <inheritdoc />
    public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken) => new(new ArtifactStoreStatus(true) { Locations = _locations() });

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        var items = new List<ArtifactStoreItem>();
        foreach (var location in ArtifactDiskStore.Locations(_locations, locationId))
        {
            foreach (var folder in Directory.EnumerateDirectories(location.Id).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifest = new FileInfo(Path.Combine(folder, ArtifactManifest.FileName));
                // What a link leads to is not in the place.
                if (!manifest.Exists || ArtifactDiskStore.IsLink(folder)) continue;
                items.Add(new ArtifactStoreItem(folder, ArtifactName.FromTitle(Path.GetFileName(folder))) { LocationId = location.Id, ModifiedAt = manifest.LastWriteTimeUtc });
            }
        }

        return new(items);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var folder = ArtifactDiskStore.Connected(_locations, reference);
        using var held = await _locks.AcquireAsync(folder, cancellationToken).ConfigureAwait(false);
        var current = Current(folder) ?? throw new FileNotFoundException($"'{reference}' is not the folder of an artifact.", reference);
        if (revision is not null && revision != current)
        {
            // An older revision is a commit of git, as `ListRevisionsAsync` names them.
            if (!ArtifactGitHistory.IsCommit(revision)) throw new FileNotFoundException($"The folder '{reference}' keeps the artifact as it is now, not its revision '{revision}'.", reference);
            await ArtifactGitHistory.ReadAsync(folder, revision, output, cancellationToken).ConfigureAwait(false);
            return Item(folder, revision);
        }

        var packed = ArtifactArchive.Pack(folder, output, includeReview: true);
        if (!packed.Succeeded) throw new InvalidDataException(ArtifactDiskStore.Reasons($"The folder '{reference}' is not an artifact that can be read", packed.Problems));
        return Item(folder, current);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        var folder = write.Reference is { } reference
            ? ArtifactDiskStore.Connected(_locations, reference)
            : Path.Combine(ArtifactDiskStore.Location(_locations, write.LocationId).Id, ArtifactDiskStore.Name(write.Name));
        using var held = await _locks.AcquireAsync(folder, cancellationToken).ConfigureAwait(false);
        ArtifactFolderChange.Recover(folder);
        if (write.Reference is null)
        {
            // A new artifact never takes the place of what is there, an artifact or not, a link that leads nowhere included.
            if (Directory.Exists(folder) || File.Exists(folder) || ArtifactDiskStore.IsLink(folder)) return ArtifactStoreWriteResult.Conflicted(Directory.Exists(folder) && !ArtifactDiskStore.IsLink(folder) ? Current(folder) : null);
            Unpack(zip, folder);
        }
        else
        {
            var current = Current(folder) ?? throw new FileNotFoundException($"'{write.Reference}' is not the folder of an artifact.", write.Reference);
            if (write.ExpectedRevision != current) return ArtifactStoreWriteResult.Conflicted(current);
            // The folder is replaced whole. Its revision covers the files of the artifact: what else somebody put in the
            // folder would go with them, unseen.
            var beside = new List<ArtifactProblem>();
            ArtifactArchive.ListContent(folder, includeReview: true, beside);
            if (beside.Count > 0) throw new InvalidDataException(ArtifactDiskStore.Reasons($"The folder '{write.Reference}' holds what an artifact does not: it is not replaced", beside));
            await ArtifactFolderChange.ReplaceAsync(folder, (copy, _) =>
            {
                Unpack(zip, copy);
                return ValueTask.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
        }

        return new(Item(folder, ArtifactArchive.ContentHash(folder, includeReview: true)));
    }

    /// <inheritdoc />
    public ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken) => new(ArtifactDiskStore.Connect(location));

    /// <inheritdoc />
    /// <remarks>The commits of git that changed the folder; none for a folder that is in no repository.</remarks>
    public ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
        => ArtifactGitHistory.ListAsync(ArtifactDiskStore.Connected(_locations, reference), limit, cancellationToken);

    // The revision of the folder as it is; null when it is not the folder of an artifact.
    private static string? Current(string folder)
    {
        ArtifactFolderChange.Recover(folder);
        return File.Exists(Path.Combine(folder, ArtifactManifest.FileName)) ? ArtifactArchive.ContentHash(folder, includeReview: true) : null;
    }

    private static void Unpack(Stream zip, string folder)
    {
        var unpacked = ArtifactArchive.Unpack(zip, folder);
        if (!unpacked.Succeeded) throw new InvalidDataException(ArtifactDiskStore.Reasons("The zip is not an artifact that can be kept", unpacked.Problems));
    }

    private static ArtifactStoreItem Item(string folder, string revision)
        => new(folder, ArtifactName.FromTitle(Path.GetFileName(folder)))
        {
            Revision = revision, LocationId = Path.GetDirectoryName(folder), ModifiedAt = File.GetLastWriteTimeUtc(Path.Combine(folder, ArtifactManifest.FileName)),
        };
}

/// <summary>
/// The store of the artifacts kept as zip files on this computer, also in a folder another program keeps in sync with
/// a drive. It keeps one revision, the file as it is; the revision it tells is the SHA-256 of the file.
/// </summary>
/// <remarks>
/// A reference is the full path of a zip named <c>name.alta-artifact.zip</c>, which its caller chose. A place is a
/// folder that holds such zips. The writers of this process are ordered; another program that writes the same file
/// at the same moment is not, which no lock would hold either.
/// </remarks>
public sealed class ZipArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "zip";

    private readonly Func<IReadOnlyList<ArtifactStoreLocation>> _locations;
    private readonly FilePathLocks _locks;

    /// <summary>Creates the store.</summary>
    /// <param name="locations">Gives the places the user connected: each is the full path of a folder.</param>
    /// <param name="locks">The locks that order the writers of one file in this process.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ZipArtifactStore(Func<IReadOnlyList<ArtifactStoreLocation>> locations, FilePathLocks locks)
    {
        ArgumentNullException.ThrowIfNull(locations);
        ArgumentNullException.ThrowIfNull(locks);
        (_locations, _locks) = (locations, locks);
    }

    /// <inheritdoc />
    public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken) => new(new ArtifactStoreStatus(true) { Locations = _locations() });

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        var items = new List<ArtifactStoreItem>();
        foreach (var location in ArtifactDiskStore.Locations(_locations, locationId))
        {
            foreach (var file in new DirectoryInfo(location.Id).EnumerateFiles("*.zip").OrderBy(static file => file.Name, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ArtifactName.TryFromZipFileName(file.Name, out var name) || file.LinkTarget is not null) continue;
                items.Add(new ArtifactStoreItem(file.FullName, name) { LocationId = location.Id, ModifiedAt = file.LastWriteTimeUtc, Size = file.Length });
            }
        }

        return new(items);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var path = ZipPath(reference);
        using var held = await _locks.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(path)) throw new FileNotFoundException($"There is no artifact at '{reference}'.", reference);
        // The revision is the hash of the bytes that are given: a program that replaces the file meanwhile changes neither.
        string current;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true))
            current = await CopyHashedAsync(file, output, cancellationToken).ConfigureAwait(false);
        if (revision is not null && revision != current) throw new FileNotFoundException($"The file '{reference}' keeps the artifact as it is now, not its revision '{revision}'.", reference);
        return Item(path, current);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        var path = write.Reference is { } reference
            ? ZipPath(reference)
            : Path.Combine(ArtifactDiskStore.Location(_locations, write.LocationId).Id, ArtifactName.ToZipFileName(ArtifactDiskStore.Name(write.Name)));
        using var held = await _locks.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        // (What a link leads to is not read, not even for its hash.)
        var current = ArtifactDiskStore.IsLink(path) ? null : await CurrentAsync(path, cancellationToken).ConfigureAwait(false);
        // A new artifact never takes the place of a file; a new revision is written over the one its caller read.
        if (write.Reference is null ? current is not null || Directory.Exists(path) || ArtifactDiskStore.IsLink(path) : write.ExpectedRevision != current)
        {
            return current is null && write.Reference is not null
                ? throw new FileNotFoundException($"There is no artifact at '{write.Reference}'.", write.Reference)
                : ArtifactStoreWriteResult.Conflicted(current);
        }

        // Written beside the file and moved over it: a reader, or a program that syncs the folder, never sees half of a zip.
        var staged = StagedFileReplacement.StagedPathOf(path);
        string written;
        try
        {
            // The revision is the hash of the bytes that were written: nothing is read again once the file is in its place.
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                written = await CopyHashedAsync(zip, file, cancellationToken).ConfigureAwait(false);
            await StagedFileReplacement.MoveOverAsync(staged, path).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(staged); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The failure that is told is the first one. */ }
            throw;
        }

        return new(Item(path, written));
    }

    // Copies a stream and gives the SHA-256 of what was copied.
    private static async ValueTask<string> CopyHashedAsync(Stream source, Stream target, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        while (await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is var read and > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <inheritdoc />
    public ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken) => new(ArtifactDiskStore.Connect(location));

    private string ZipPath(string reference)
    {
        var path = ArtifactDiskStore.Connected(_locations, reference);
        return ArtifactName.TryFromZipFileName(path, out _) ? path : throw new ArgumentException($"'{reference}' is not named as the zip of an artifact: name{ArtifactArchive.FileSuffix}.", nameof(reference));
    }

    // The SHA-256 of the file; null when there is none.
    private static async ValueTask<string?> CurrentAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
    }

    private static ArtifactStoreItem Item(string path, string revision)
    {
        ArtifactName.TryFromZipFileName(path, out var name);
        var file = new FileInfo(path);
        return new(path, name) { Revision = revision, LocationId = file.DirectoryName, ModifiedAt = file.LastWriteTimeUtc, Size = file.Length };
    }
}

// What the two stores of this computer share: their places are folders, and their references are full paths.
internal static class ArtifactDiskStore
{
    public static string FullPath(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return Path.IsPathFullyQualified(reference)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(reference))
            : throw new ArgumentException($"'{reference}' is not a full path.", nameof(reference));
    }

    // What a reference names is directly in a folder the user connected, and is that thing itself: a store reaches
    // nothing else of this computer. Folders are compared by their one spelling, through their links, so that a volume
    // that tells the case of letters apart keeps two folders two; and what a link in the folder leads to is not in it.
    public static string Connected(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string reference)
    {
        var path = FullPath(reference);
        var parent = PhysicalPath.Canonical(Path.GetDirectoryName(path) ?? path);
        if (!locations().Any(location => !IsLink(location.Id) && string.Equals(PhysicalPath.Canonical(location.Id), parent, StringComparison.Ordinal)))
            throw new ArgumentException($"'{reference}' is not in a folder the user connected.", nameof(reference));
        return IsLink(path) ? throw new ArgumentException($"'{reference}' is a link: a store keeps what is in its folder, not what a link there leads to.", nameof(reference)) : path;
    }

    // Whether a path is a link (a symbolic link, a junction), also one that leads nowhere.
    public static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string Name(string? name)
        => ArtifactName.IsValid(name) ? name! : throw new ArgumentException($"'{name}' is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(name));

    // The connected places that exist, or the one that is asked for. A place that became a link is no longer the
    // folder the user connected.
    public static IEnumerable<ArtifactStoreLocation> Locations(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string? locationId)
        => locationId is null ? locations().Where(static location => Directory.Exists(location.Id) && !IsLink(location.Id)) : [Location(locations, locationId)];

    public static ArtifactStoreLocation Location(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string? locationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        var id = PhysicalPath.Canonical(FullPath(locationId));
        var location = locations().FirstOrDefault(candidate => !IsLink(candidate.Id) && string.Equals(PhysicalPath.Canonical(candidate.Id), id, StringComparison.Ordinal))
            ?? throw new ArgumentException($"The folder '{locationId}' is not one the user connected.", nameof(locationId));
        return Directory.Exists(location.Id) ? location : throw new DirectoryNotFoundException($"The connected folder '{location.Id}' does not exist.");
    }

    // A folder its caller names becomes a place, under its one spelling; without a name, the host asks the user for one
    // and calls again.
    public static ArtifactStoreLocation? Connect(string? location)
    {
        if (location is null) return null;
        var folder = PhysicalPath.Canonical(FullPath(location));
        return Directory.Exists(folder)
            ? new(folder, Path.GetFileName(folder) is { Length: > 0 } name ? name : folder)
            : throw new DirectoryNotFoundException($"The folder '{location}' does not exist.");
    }

    public static string Reasons(string what, IReadOnlyList<ArtifactProblem> problems)
        => what + ": " + string.Join(" ", problems.Take(5).Select(static problem => problem.Path is null ? problem.Message : $"{problem.Path}: {problem.Message}"));
}
