using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>Where an artifact of this computer is kept in a store: the store, the artifact as the store names it, and the revision last written or read there.</summary>
/// <param name="Store">The id of the store.</param>
/// <param name="Reference">The artifact, as the store names it.</param>
/// <param name="Revision">The revision of it this computer last wrote or read; null for a store that tells none.</param>
public sealed record ArtifactStoreBinding(string Store, string Reference, string? Revision)
{
    /// <summary>Gets the place of the store the artifact is in, as the store names it; null when the store did not say.</summary>
    public string? LocationId { get; init; }
}

/// <summary>
/// What the user of this computer connected artifacts to (<c>artifacts/connections.json</c> of the folder of the user):
/// the folders the two stores of this computer keep artifacts in, and, for each artifact of a project that was pushed,
/// the place a store keeps it at. None of it is in an artifact: a manifest names no path and no account of its author,
/// and nothing a folder holds says where a push of it writes. The note beside the files of a copy that came from outside
/// (<see cref="ArtifactSourceNote"/>) says where the copy came from, for a person to read, and decides nothing.
/// </summary>
public sealed class ArtifactStoreConnections
{
    /// <summary>The version of the file this CodeAlta writes.</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly string _path;
    private readonly TimeProvider _time;

    /// <summary>Creates the record.</summary>
    /// <param name="path">The file (<see cref="PathOf"/>).</param>
    /// <param name="time">The clock; the one of the system by default.</param>
    public ArtifactStoreConnections(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gives the file of the record under the folder of the user.</summary>
    /// <param name="globalRoot">The folder of the user (<c>~/.alta</c>).</param>
    /// <returns>The path.</returns>
    public static string PathOf(string globalRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(globalRoot);
        return Path.Combine(globalRoot, "artifacts", "connections.json");
    }

    /// <summary>Gets the folders a store of this computer keeps artifacts in.</summary>
    /// <param name="store">The id of the store.</param>
    /// <returns>The folders, as places of the store.</returns>
    public IReadOnlyList<ArtifactStoreLocation> LocationsOf(string store)
        => [.. Read(out _, forChange: false).Locations.Where(location => location.Store == store).Select(static location => new ArtifactStoreLocation(location.Id!, location.DisplayName ?? location.Id!))];

    /// <summary>Records a folder as a place of a store. A folder that is one already keeps its place.</summary>
    /// <param name="store">The id of the store.</param>
    /// <param name="location">The place.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that ends when the place is recorded.</returns>
    public ValueTask AddLocationAsync(string store, ArtifactStoreLocation location, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(store);
        ArgumentNullException.ThrowIfNull(location);
        return ChangeAsync(file =>
        {
            if (file.Locations.Any(existing => existing.Store == store && string.Equals(existing.Id, location.Id, StringComparison.Ordinal))) return false;
            file.Locations = [.. file.Locations, new() { Store = store, Id = location.Id, DisplayName = location.DisplayName, ConnectedAt = _time.GetUtcNow() }];
            return true;
        }, cancellationToken);
    }

    /// <summary>Forgets a place of a store. Nothing in the folder changes.</summary>
    /// <param name="store">The id of the store.</param>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    public ValueTask RemoveLocationAsync(string store, string locationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(store);
        ArgumentException.ThrowIfNullOrEmpty(locationId);
        return ChangeAsync(file =>
        {
            var kept = file.Locations.Where(existing => !(existing.Store == store && string.Equals(existing.Id, locationId, StringComparison.Ordinal))).ToArray();
            if (kept.Length == file.Locations.Count) return false;
            file.Locations = kept;
            return true;
        }, cancellationToken);
    }

    /// <summary>Gets where a store keeps the artifact of a folder.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="artifactId">The identity of the artifact that is in the folder now: a record made for another artifact that was there is not its record.</param>
    /// <returns>The place, or <see langword="null"/> for an artifact that was never pushed from this computer.</returns>
    public ArtifactStoreBinding? BindingOf(string folder, string? artifactId)
    {
        var key = Key(folder);
        return Read(out _, forChange: false).Artifacts.FirstOrDefault(record => string.Equals(record.Folder, key, StringComparison.Ordinal) && string.Equals(record.ArtifactId, artifactId, StringComparison.Ordinal)) is { } found
            ? new(found.Store!, found.Reference!, found.Revision) { LocationId = found.Location }
            : null;
    }

    /// <summary>Records where a store keeps the artifact of a folder, in the place of what was recorded for that folder.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="artifactId">The identity of the artifact.</param>
    /// <param name="binding">The place.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that ends when the place is recorded.</returns>
    public ValueTask BindAsync(string folder, string? artifactId, ArtifactStoreBinding binding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var key = Key(folder);
        return ChangeAsync(file =>
        {
            file.Artifacts =
            [
                .. file.Artifacts.Where(record => !string.Equals(record.Folder, key, StringComparison.Ordinal)),
                new()
                {
                    Folder = key, ArtifactId = artifactId, Store = binding.Store, Reference = binding.Reference, Revision = binding.Revision, Location = binding.LocationId, WrittenAt = _time.GetUtcNow(),
                },
            ];
            return true;
        }, cancellationToken);
    }

    /// <summary>Forgets where a store keeps the artifact of a folder: the folder is gone, or holds another artifact. Nothing in the store changes.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="cancellationToken">A token to cancel the write.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    public ValueTask UnbindAsync(string folder, CancellationToken cancellationToken)
    {
        var key = Key(folder);
        return ChangeAsync(file =>
        {
            var kept = file.Artifacts.Where(record => !string.Equals(record.Folder, key, StringComparison.Ordinal)).ToArray();
            if (kept.Length == file.Artifacts.Count) return false;
            file.Artifacts = kept;
            return true;
        }, cancellationToken);
    }

    /// <summary>Checks that the record can be changed, before something that cannot be undone is done on the promise of recording it.</summary>
    /// <exception cref="InvalidOperationException">A newer CodeAlta wrote the record.</exception>
    /// <exception cref="IOException">The record cannot be opened.</exception>
    public void EnsureWritable()
    {
        if (Read(out _, forChange: true).SchemaVersion > CurrentSchemaVersion) throw new InvalidOperationException(NewerMessage);
    }

    private const string NewerMessage = "The record of the stores of artifacts was written by a newer CodeAlta: update CodeAlta to change it.";

    // Reads the file, changes it and writes it back, under the lock file: whoever else changes it waits.
    private async ValueTask ChangeAsync(Func<ArtifactStoreConnectionsFile, bool> change, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var held = await LockFile.AcquireAsync(_path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        // A file that is there and cannot be opened is not written over: the failure goes to the caller.
        var file = Read(out var damaged, forChange: true);
        // A newer CodeAlta may record what this one would drop by writing the file again.
        if (file.SchemaVersion > CurrentSchemaVersion) throw new InvalidOperationException(NewerMessage);
        if (!change(file)) return;
        // What is not a record is kept beside the new one: a person can still read what it held.
        if (damaged) File.Move(_path, _path + ".damaged-" + _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), overwrite: true);
        file.SchemaVersion = CurrentSchemaVersion;
        await SafeFile.WriteAllBytesAsync(_path, JsonSerializer.SerializeToUtf8Bytes(file, ArtifactStoreConnectionsJsonContext.Default.ArtifactStoreConnectionsFile), cancellationToken).ConfigureAwait(false);
    }

    // A file that is not there, or that a newer CodeAlta wrote, connects nothing here. A file that is not a record is
    // told apart (damaged); one that cannot be opened is a failure for whoever is about to write, and connects nothing
    // for whoever reads.
    private ArtifactStoreConnectionsFile Read(out bool damaged, bool forChange)
    {
        damaged = false;
        try
        {
            if (SafeFile.ReadAllBytes(_path) is not { } content) return new();
            if (JsonSerializer.Deserialize(content, ArtifactStoreConnectionsJsonContext.Default.ArtifactStoreConnectionsFile) is not { } file)
            {
                damaged = true;
                return new();
            }

            if (file.SchemaVersion > CurrentSchemaVersion) return new() { SchemaVersion = file.SchemaVersion };
            file.Locations = [.. (file.Locations ?? []).Where(static location => location is { Store.Length: > 0, Id.Length: > 0 })];
            file.Artifacts = [.. (file.Artifacts ?? []).Where(static record => record is { Folder.Length: > 0, Store.Length: > 0, Reference.Length: > 0 })];
            return file;
        }
        catch (JsonException)
        {
            damaged = true;
            return new();
        }
        catch (Exception exception) when (!forChange && exception is IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    // The folder as the disk spells it, through its links: one folder has one key, by whichever path it is named, and
    // two folders of a volume that tells the case of letters apart have two.
    private static string Key(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return PhysicalPath.Canonical(folder);
    }
}

/// <summary>
/// The note beside the files of a copy of an artifact that came from outside (<see cref="ArtifactPath.SourceFileName"/>):
/// where it came from. It is no file of the artifact: it is not packed, not served and not written by a session.
/// </summary>
public sealed record ArtifactSourceNote
{
    /// <summary>The most bytes a note holds.</summary>
    public const int MaximumBytes = 64 * 1024;

    /// <summary>Gets the version of the note.</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets what the copy came from: <c>zip</c> for a file, <c>store</c> for a store.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets the name of the zip it was unpacked from; null for a copy that came from a store.</summary>
    public string? File { get; set; }

    /// <summary>Gets the id of the store it came from; null for a copy that came from a file.</summary>
    public string? Store { get; set; }

    /// <summary>Gets the artifact as that store names it.</summary>
    public string? Reference { get; set; }

    /// <summary>Gets the revision of it the copy was read at; null for a store that tells none.</summary>
    public string? Revision { get; set; }

    /// <summary>Gets the SHA-256 of the zip the copy was unpacked from.</summary>
    public string? Sha256 { get; set; }

    /// <summary>Gets when the copy was installed.</summary>
    public DateTimeOffset InstalledAt { get; set; }

    /// <summary>Gets what a newer CodeAlta wrote in the note, kept when it is written again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>Reads the note of a folder.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <returns>The note, or <see langword="null"/> for a folder that has none, or none that reads.</returns>
    public static ArtifactSourceNote? Read(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        try
        {
            // A note is a few lines: a file that is a link, or larger than any note, is none.
            var file = new FileInfo(Path.Combine(folder, ArtifactPath.SourceFileName));
            if (!file.Exists || file.LinkTarget is not null || file.Length > MaximumBytes) return null;
            return SafeFile.ReadAllBytes(file.FullName) is { } content ? JsonSerializer.Deserialize(content, ArtifactStoreConnectionsJsonContext.Default.ArtifactSourceNote) : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the note of a folder.</summary>
    /// <param name="folder">The folder of the copy.</param>
    public void Write(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        SafeFile.WriteAllBytes(Path.Combine(folder, ArtifactPath.SourceFileName), JsonSerializer.SerializeToUtf8Bytes(this, ArtifactStoreConnectionsJsonContext.Default.ArtifactSourceNote));
    }
}

internal sealed record ArtifactStoreConnectionsFile
{
    public int SchemaVersion { get; set; } = ArtifactStoreConnections.CurrentSchemaVersion;

    public IReadOnlyList<ArtifactStoreLocationRecord> Locations { get; set; } = [];

    public IReadOnlyList<ArtifactStoreBindingRecord> Artifacts { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed record ArtifactStoreLocationRecord
{
    public string? Store { get; set; }

    public string? Id { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset ConnectedAt { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed record ArtifactStoreBindingRecord
{
    public string? Folder { get; set; }

    public string? ArtifactId { get; set; }

    public string? Store { get; set; }

    public string? Reference { get; set; }

    public string? Revision { get; set; }

    public string? Location { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactStoreConnectionsFile))]
[JsonSerializable(typeof(ArtifactSourceNote))]
internal sealed partial class ArtifactStoreConnectionsJsonContext : JsonSerializerContext;
