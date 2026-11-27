using System.Security.Cryptography;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The store of the artifacts kept as folders on this computer: a folder of a project, where git is its history. It
/// keeps one revision, the folder as it is; the revision it tells is a hash of the content of the folder.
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
                if (!manifest.Exists) continue;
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
        if (revision is not null && revision != current) throw new FileNotFoundException($"The folder '{reference}' keeps the artifact as it is now, not its revision '{revision}'.", reference);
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
            // A new artifact never takes the place of what is there, an artifact or not.
            if (Directory.Exists(folder) || File.Exists(folder)) return ArtifactStoreWriteResult.Conflicted(Current(folder));
            Unpack(zip, folder);
        }
        else
        {
            var current = Current(folder) ?? throw new FileNotFoundException($"'{write.Reference}' is not the folder of an artifact.", write.Reference);
            if (write.ExpectedRevision != current) return ArtifactStoreWriteResult.Conflicted(current);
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
        => new(folder, ArtifactName.FromTitle(Path.GetFileName(folder))) { Revision = revision, ModifiedAt = File.GetLastWriteTimeUtc(Path.Combine(folder, ArtifactManifest.FileName)) };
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
                if (!ArtifactName.TryFromZipFileName(file.Name, out var name)) continue;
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
        var current = await CurrentAsync(path, cancellationToken).ConfigureAwait(false) ?? throw new FileNotFoundException($"There is no artifact at '{reference}'.", reference);
        if (revision is not null && revision != current) throw new FileNotFoundException($"The file '{reference}' keeps the artifact as it is now, not its revision '{revision}'.", reference);
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true))
            await file.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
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
        var current = await CurrentAsync(path, cancellationToken).ConfigureAwait(false);
        // A new artifact never takes the place of a file; a new revision is written over the one its caller read.
        if (write.Reference is null ? current is not null || Directory.Exists(path) : write.ExpectedRevision != current)
        {
            return current is null && write.Reference is not null
                ? throw new FileNotFoundException($"There is no artifact at '{write.Reference}'.", write.Reference)
                : ArtifactStoreWriteResult.Conflicted(current);
        }

        // Written beside the file and moved over it: a reader, or a program that syncs the folder, never sees half of a zip.
        var staged = StagedFileReplacement.StagedPathOf(path);
        try
        {
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await zip.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            await StagedFileReplacement.MoveOverAsync(staged, path).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(staged);
            throw;
        }

        return new(Item(path, (await CurrentAsync(path, cancellationToken).ConfigureAwait(false))!));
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
        return new(path, name) { Revision = revision, ModifiedAt = file.LastWriteTimeUtc, Size = file.Length };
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

    // What a reference names is in a folder the user connected: a store reaches nothing else of this computer.
    public static string Connected(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string reference)
    {
        var path = FullPath(reference);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return locations().Any(location => string.Equals(Path.GetDirectoryName(path), FullPath(location.Id), comparison))
            ? path
            : throw new ArgumentException($"'{reference}' is not in a folder the user connected.", nameof(reference));
    }

    public static string Name(string? name)
        => ArtifactName.IsValid(name) ? name! : throw new ArgumentException($"'{name}' is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(name));

    // The connected places that exist, or the one that is asked for.
    public static IEnumerable<ArtifactStoreLocation> Locations(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string? locationId)
        => locationId is null ? locations().Where(static location => Directory.Exists(location.Id)) : [Location(locations, locationId)];

    public static ArtifactStoreLocation Location(Func<IReadOnlyList<ArtifactStoreLocation>> locations, string? locationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        var id = FullPath(locationId);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var location = locations().FirstOrDefault(candidate => string.Equals(FullPath(candidate.Id), id, comparison))
            ?? throw new ArgumentException($"The folder '{locationId}' is not one the user connected.", nameof(locationId));
        return Directory.Exists(location.Id) ? location : throw new DirectoryNotFoundException($"The connected folder '{location.Id}' does not exist.");
    }

    // A folder its caller names becomes a place; without a name, the host asks the user for one and calls again.
    public static ArtifactStoreLocation? Connect(string? location)
    {
        if (location is null) return null;
        var folder = FullPath(location);
        return Directory.Exists(folder) ? new(folder, Path.GetFileName(folder)) : throw new DirectoryNotFoundException($"The folder '{location}' does not exist.");
    }

    public static string Reasons(string what, IReadOnlyList<ArtifactProblem> problems)
        => what + ": " + string.Join(" ", problems.Take(5).Select(static problem => problem.Path is null ? problem.Message : $"{problem.Path}: {problem.Message}"));
}
