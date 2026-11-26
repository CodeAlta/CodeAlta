using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>How far the code of a copy of an artifact, and what it asks for beyond its page, is trusted.</summary>
public enum ArtifactTrustState
{
    /// <summary>Nothing of it needs trust: it is a page and its files.</summary>
    NotNeeded,

    /// <summary>It is a folder of a project: it is trusted as the project is, as the plugins of the project are.</summary>
    Project,

    /// <summary>A person trusted exactly this code and exactly what it asks for.</summary>
    Trusted,

    /// <summary>Nobody trusted it, or it changed since somebody did: it is shown without its code and without the network.</summary>
    Untrusted,

    /// <summary>It cannot be trusted at all, wherever it is: what would be built is not what a trust would cover.</summary>
    Refused,
}

/// <summary>The trust a person gave to one copy of an artifact.</summary>
public sealed record ArtifactTrustRecord
{
    /// <summary>Gets or sets the full path of the folder of the copy.</summary>
    public string? Folder { get; set; }

    /// <summary>Gets or sets the hash the trust was given to (<see cref="ArtifactTrustSubject.Hash"/>).</summary>
    public string? Hash { get; set; }

    /// <summary>Gets or sets the id of the manifest of the artifact, for a list a person reads; it plays no part in the trust.</summary>
    public string? ArtifactId { get; set; }

    /// <summary>Gets or sets when the trust was given.</summary>
    public DateTimeOffset TrustedAt { get; set; }

    /// <summary>Gets or sets what a later version wrote and this one does not know, kept as it is.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// The record of the artifacts a person trusted: <c>artifacts/trust.json</c> under the folder of the user. A trust is
/// given to one copy (its folder) and to one hash of what it covers (<see cref="ArtifactTrust.Describe"/>): the code of
/// the artifact and what it asks for beyond its page. A copy elsewhere, or a change of one byte of the code, is not
/// trusted.
/// </summary>
/// <remarks>
/// <para>
/// This store records a decision; it does not take it. Whoever calls <see cref="TrustAsync"/> has first had a person
/// confirm, in a way no agent answers. No command of <c>alta</c> calls it.
/// </para>
/// <para>
/// The file is not derived from anything: it is replaced whole under a lock file, so that two CodeAlta that change it
/// never lose each other's record. A file that cannot be read trusts nothing.
/// </para>
/// </remarks>
public sealed class ArtifactTrustStore
{
    /// <summary>The version of the file this build writes.</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly string _path;
    private readonly TimeProvider _time;

    /// <summary>Creates the store.</summary>
    /// <param name="path">The file of the record (<see cref="PathOf"/>).</param>
    /// <param name="time">The clock; the one of the system when null.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    public ArtifactTrustStore(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the file of the record under the folder of the user.</summary>
    /// <param name="globalRoot">The folder of the user (<c>~/.alta</c>).</param>
    /// <returns>The path of the file.</returns>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is empty.</exception>
    public static string PathOf(string globalRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(globalRoot);
        return Path.Combine(globalRoot, "artifacts", "trust.json");
    }

    /// <summary>Says how far a copy of an artifact is trusted.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="subject">What of it needs trust, as it is on the disk now.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project, which the user trusts as a whole.</param>
    /// <returns>The state.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
    public ArtifactTrustState StateOf(string folder, ArtifactTrustSubject subject, bool ofProject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (!subject.NeedsTrust) return ArtifactTrustState.NotNeeded;
        // Also in a project: what is built is a copy of what the hash covers, and such code would build something else.
        if (!subject.CanBeTrusted) return ArtifactTrustState.Refused;
        if (ofProject) return ArtifactTrustState.Project;
        var key = Key(folder);
        return Read().Trusted.Any(record => record.Hash == subject.Hash && record.Folder is { } trusted && SameFolder(trusted, key))
            ? ArtifactTrustState.Trusted
            : ArtifactTrustState.Untrusted;
    }

    /// <summary>Lists the trusts that were given.</summary>
    /// <returns>The records; none when the file is not there or cannot be read.</returns>
    public IReadOnlyList<ArtifactTrustRecord> List() => Read().Trusted;

    /// <summary>
    /// Records that a person trusts a copy of an artifact as it is now. A trust given before to that copy is replaced.
    /// </summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="subject">What the person was shown and trusted.</param>
    /// <param name="artifactId">The id of the manifest of the artifact; null when unknown.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the file.</param>
    /// <returns>The record that was written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Nothing of the copy needs trust, it cannot be trusted, or the file was written by a newer CodeAlta.</exception>
    /// <exception cref="TimeoutException">Another CodeAlta held the file for too long.</exception>
    /// <exception cref="IOException">The file cannot be written.</exception>
    public async ValueTask<ArtifactTrustRecord> TrustAsync(string folder, ArtifactTrustSubject subject, string? artifactId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (!subject.NeedsTrust) throw new InvalidOperationException("Nothing of this artifact needs trust.");
        if (!subject.CanBeTrusted) throw new InvalidOperationException("This artifact cannot be trusted: " + string.Join(" ", subject.Problems.Take(3).Select(static problem => problem.Message)));
        var record = new ArtifactTrustRecord { Folder = Key(folder), Hash = subject.Hash, ArtifactId = artifactId, TrustedAt = _time.GetUtcNow() };
        await ChangeAsync(records =>
        {
            records.RemoveAll(existing => existing.Folder is { } trusted && SameFolder(trusted, record.Folder));
            records.Add(record);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>Takes back the trust given to a copy of an artifact.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the file.</param>
    /// <returns>Whether a trust was recorded for it.</returns>
    /// <exception cref="InvalidOperationException">The file was written by a newer CodeAlta.</exception>
    /// <exception cref="TimeoutException">Another CodeAlta held the file for too long.</exception>
    /// <exception cref="IOException">The file cannot be written.</exception>
    public ValueTask<bool> RevokeAsync(string folder, CancellationToken cancellationToken = default)
    {
        var key = Key(folder);
        return ChangeAsync(records => records.RemoveAll(existing => existing.Folder is { } trusted && SameFolder(trusted, key)) > 0, cancellationToken);
    }

    // Reads the records, changes them and writes them back, under the lock file: whoever else changes the file waits.
    private async ValueTask<bool> ChangeAsync(Func<List<ArtifactTrustRecord>, bool> change, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var held = await LockFile.AcquireAsync(_path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        var file = Read();
        // A newer CodeAlta may record what this one would drop by writing the file again.
        if (file.SchemaVersion > CurrentSchemaVersion) throw new InvalidOperationException("The record of trusted artifacts was written by a newer CodeAlta: update CodeAlta to change it.");
        var records = file.Trusted.ToList();
        if (!change(records)) return false;
        var content = JsonSerializer.SerializeToUtf8Bytes(file with { SchemaVersion = CurrentSchemaVersion, Trusted = records }, ArtifactTrustJsonContext.Default.ArtifactTrustFile);
        await SafeFile.WriteAllBytesAsync(_path, content, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // A file that is not there, that cannot be read, or that a newer CodeAlta wrote, trusts nothing here.
    private ArtifactTrustFile Read()
    {
        try
        {
            if (SafeFile.ReadAllBytes(_path) is not { } content) return new();
            var file = JsonSerializer.Deserialize(content, ArtifactTrustJsonContext.Default.ArtifactTrustFile) ?? new();
            return file.SchemaVersion > CurrentSchemaVersion
                ? new() { SchemaVersion = file.SchemaVersion }
                : file with { Trusted = [.. (file.Trusted ?? []).Where(static record => record is { Folder.Length: > 0, Hash.Length: > 0 })] };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    private static string Key(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    // A folder is the same one whatever the case of its letters where the system does not tell them apart.
    private static bool SameFolder(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>The file of the record of trusted artifacts.</summary>
internal sealed record ArtifactTrustFile
{
    public int SchemaVersion { get; set; } = ArtifactTrustStore.CurrentSchemaVersion;

    public IReadOnlyList<ArtifactTrustRecord> Trusted { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactTrustFile))]
internal sealed partial class ArtifactTrustJsonContext : JsonSerializerContext;
