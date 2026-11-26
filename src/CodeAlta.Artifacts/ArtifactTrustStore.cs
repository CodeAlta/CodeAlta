using System.Globalization;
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

/// <summary>What a safety analysis said of one copy of an artifact, kept for the person who decides whether to trust it.</summary>
public sealed record ArtifactAnalysisRecord
{
    /// <summary>Gets or sets the full path of the folder of the copy.</summary>
    public string? Folder { get; set; }

    /// <summary>Gets or sets the hash of the content that was read: the analysis says nothing of a content with another hash.</summary>
    public string? Digest { get; set; }

    /// <summary>Gets or sets the provider whose model read the artifact.</summary>
    public string? Provider { get; set; }

    /// <summary>Gets or sets the model that read the artifact; null for the default one of the provider.</summary>
    public string? Model { get; set; }

    /// <summary>Gets or sets when the analysis was made.</summary>
    public DateTimeOffset AnalyzedAt { get; set; }

    /// <summary>Gets or sets how sure the model was that the artifact does only what it says, from 0 to 100.</summary>
    public int Confidence { get; set; }

    /// <summary>Gets or sets <c>low</c>, <c>medium</c> or <c>high</c>.</summary>
    public string? RiskLevel { get; set; }

    /// <summary>Gets or sets what the artifact does, in a few sentences.</summary>
    public string? Summary { get; set; }

    /// <summary>Gets or sets what the analysis found.</summary>
    public IReadOnlyList<ArtifactAnalysisFinding> Findings { get; set; } = [];

    /// <summary>Gets or sets how many files the model read.</summary>
    public int FilesRead { get; set; }

    /// <summary>Gets or sets how many files it did not read, whole or in part: those that are not text, and those that did not fit.</summary>
    public int FilesLeftOut { get; set; }

    /// <summary>Gets or sets how many lines were left out because a secret was found in them.</summary>
    public int LinesLeftOut { get; set; }

    /// <summary>Gets or sets what a later version wrote and this one does not know, kept as it is.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// The record of the artifacts a person trusted: <c>artifacts/trust.json</c> under the folder of the user. A trust is
/// given to one copy (its folder) and to one hash of what it covers (<see cref="ArtifactTrust.Describe"/>): the code of
/// the artifact and what it asks for beyond its page. A copy elsewhere, or a change of one byte of the code, is not
/// trusted. The folder is the one the disk names: where the system finds a folder whatever the case of its letters, a
/// path is first written as the disk spells it, and two folders that differ by the case of a letter are never one.
/// </summary>
/// <remarks>
/// <para>
/// This store records a decision; it does not take it. Whoever calls <see cref="TrustAsync"/> has first had a person
/// confirm, in a way no agent answers. No command of <c>alta</c> calls it.
/// </para>
/// <para>
/// Beside the trusts, the file keeps what a safety analysis said of a copy (<see cref="RecordAnalysisAsync"/>), for the
/// content it read: it informs the person who decides, and no state of trust is ever read from it.
/// </para>
/// <para>
/// The file is not derived from anything: it is replaced whole under a lock file, so that two CodeAlta that change it
/// never lose each other's record. A file that cannot be read trusts nothing; when it is not a record at all, the
/// next trust keeps it beside the new file, as <c>trust.json.damaged-&lt;time&gt;</c>, instead of writing over it.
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
        return Read(out _, forChange: false).Trusted.Any(record => record.Hash == subject.Hash && string.Equals(record.Folder, key, StringComparison.Ordinal))
            ? ArtifactTrustState.Trusted
            : ArtifactTrustState.Untrusted;
    }

    /// <summary>Lists the trusts that were given.</summary>
    /// <returns>The records; none when the file is not there or cannot be read.</returns>
    public IReadOnlyList<ArtifactTrustRecord> List() => Read(out _, forChange: false).Trusted;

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
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public async ValueTask<ArtifactTrustRecord> TrustAsync(string folder, ArtifactTrustSubject subject, string? artifactId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (!subject.NeedsTrust) throw new InvalidOperationException("Nothing of this artifact needs trust.");
        if (!subject.CanBeTrusted) throw new InvalidOperationException("This artifact cannot be trusted: " + string.Join(" ", subject.Problems.Take(3).Select(static problem => problem.Message)));
        var record = new ArtifactTrustRecord { Folder = Key(folder), Hash = subject.Hash, ArtifactId = artifactId, TrustedAt = _time.GetUtcNow() };
        await ChangeAsync((records, _) =>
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
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public ValueTask<bool> RevokeAsync(string folder, CancellationToken cancellationToken = default)
    {
        var key = Key(folder);
        return ChangeAsync((records, _) => records.RemoveAll(existing => existing.Folder is { } trusted && SameFolder(trusted, key)) > 0, cancellationToken);
    }

    /// <summary>Gets what a safety analysis said of a copy of an artifact, when it is about the content the copy has now.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="digest">The hash of the content the copy has now (<see cref="ArtifactAnalysisInput.Digest"/>).</param>
    /// <returns>The analysis; null when there is none, or when it read another content.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> or <paramref name="digest"/> is empty.</exception>
    public ArtifactAnalysisRecord? AnalysisOf(string folder, string digest)
    {
        ArgumentException.ThrowIfNullOrEmpty(digest);
        var key = Key(folder);
        return Read(out _, forChange: false).Analyses.FirstOrDefault(record => record.Digest == digest && string.Equals(record.Folder, key, StringComparison.Ordinal));
    }

    /// <summary>Keeps what a safety analysis said of a copy of an artifact. An analysis kept before for that copy is replaced.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="result">What the analysis said.</param>
    /// <param name="input">What it read.</param>
    /// <param name="provider">The provider whose model read it.</param>
    /// <param name="model">The model; null for the default one of the provider.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the file.</param>
    /// <returns>The record that was written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> or <paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="provider"/> is empty, or the analysis is not about what was read.</exception>
    /// <exception cref="InvalidOperationException">The file was written by a newer CodeAlta.</exception>
    /// <exception cref="TimeoutException">Another CodeAlta held the file for too long.</exception>
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public async ValueTask<ArtifactAnalysisRecord> RecordAnalysisAsync(string folder, ArtifactAnalysisResult result, ArtifactAnalysisInput input, string provider, string? model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrEmpty(provider);
        if (result.Digest != input.Digest) throw new ArgumentException("The analysis is not about the content that was read.", nameof(result));
        var record = new ArtifactAnalysisRecord
        {
            Folder = Key(folder),
            Digest = result.Digest,
            Provider = provider,
            Model = model,
            AnalyzedAt = _time.GetUtcNow(),
            Confidence = result.Confidence,
            RiskLevel = result.RiskLevel,
            Summary = result.Summary,
            Findings = result.Findings,
            FilesRead = input.Files,
            FilesLeftOut = input.LeftOut.Count,
            LinesLeftOut = input.Redacted,
        };
        await ChangeAsync((_, analyses) =>
        {
            analyses.RemoveAll(existing => existing.Folder is { } analyzed && SameFolder(analyzed, record.Folder));
            analyses.Add(record);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>Forgets a copy of an artifact that is gone: the trust it was given, and what an analysis said of it.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the file.</param>
    /// <returns>Whether anything was recorded for it.</returns>
    /// <exception cref="InvalidOperationException">The file was written by a newer CodeAlta.</exception>
    /// <exception cref="TimeoutException">Another CodeAlta held the file for too long.</exception>
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public ValueTask<bool> ForgetAsync(string folder, CancellationToken cancellationToken = default)
    {
        var key = Key(folder);
        return ChangeAsync(
            (records, analyses) => records.RemoveAll(existing => existing.Folder is { } trusted && SameFolder(trusted, key))
                + analyses.RemoveAll(existing => existing.Folder is { } analyzed && SameFolder(analyzed, key)) > 0,
            cancellationToken);
    }

    // Reads the records, changes them and writes them back, under the lock file: whoever else changes the file waits.
    private async ValueTask<bool> ChangeAsync(Func<List<ArtifactTrustRecord>, List<ArtifactAnalysisRecord>, bool> change, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var held = await LockFile.AcquireAsync(_path + ".lock", LockTimeout, cancellationToken).ConfigureAwait(false);
        // A file that is there and cannot be opened is not written over: the failure goes to the caller.
        var file = Read(out var damaged, forChange: true);
        // A newer CodeAlta may record what this one would drop by writing the file again.
        if (file.SchemaVersion > CurrentSchemaVersion) throw new InvalidOperationException("The record of trusted artifacts was written by a newer CodeAlta: update CodeAlta to change it.");
        var records = file.Trusted.ToList();
        var analyses = file.Analyses.ToList();
        if (!change(records, analyses)) return false;
        // What is not a record is kept beside the new one: a person can still read what it held.
        if (damaged) File.Move(_path, _path + ".damaged-" + _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), overwrite: true);
        var content = JsonSerializer.SerializeToUtf8Bytes(file with { SchemaVersion = CurrentSchemaVersion, Trusted = records, Analyses = analyses }, ArtifactTrustJsonContext.Default.ArtifactTrustFile);
        await SafeFile.WriteAllBytesAsync(_path, content, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // A file that is not there, that cannot be read, or that a newer CodeAlta wrote, trusts nothing here. A file that
    // is not a record is told apart (damaged); one that cannot be opened is a failure for whoever is about to write.
    private ArtifactTrustFile Read(out bool damaged, bool forChange)
    {
        damaged = false;
        try
        {
            if (SafeFile.ReadAllBytes(_path) is not { } content) return new();
            if (JsonSerializer.Deserialize(content, ArtifactTrustJsonContext.Default.ArtifactTrustFile) is not { } file)
            {
                damaged = true;
                return new();
            }

            return file.SchemaVersion > CurrentSchemaVersion
                ? new() { SchemaVersion = file.SchemaVersion }
                : file with
                {
                    Trusted = [.. (file.Trusted ?? []).Where(static record => record is { Folder.Length: > 0, Hash.Length: > 0 })],
                    Analyses = [.. (file.Analyses ?? []).Where(static record => record is { Folder.Length: > 0, Digest.Length: > 0 })],
                };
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

    private static string Key(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return IgnoresCase ? AsOnDisk(full) : full;
    }

    private static bool IgnoresCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    // The path as the disk spells it, on the systems that find a folder whatever the case of its letters: two
    // spellings of one folder give one key, and two folders of a volume that tells the case apart give two. What is
    // not on the disk, or cannot be listed, stays as it was written.
    private static string AsOnDisk(string full)
    {
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var spelled = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        foreach (var segment in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            spelled = Path.Combine(spelled, NameOnDisk(spelled, segment));
        }

        return spelled;
    }

    private static string NameOnDisk(string parent, string name)
    {
        string? other = null;
        var others = 0;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                var found = Path.GetFileName(entry);
                if (string.Equals(found, name, StringComparison.Ordinal)) return name;
                if (!string.Equals(found, name, StringComparison.OrdinalIgnoreCase)) continue;
                other = found;
                others++;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return name;
        }

        // Several names that differ by their case only: the volume tells them apart, and none of them is this one.
        return others == 1 ? other! : name;
    }

    // To take a record away, a folder is the same one whatever the case of its letters where most volumes do not tell
    // them apart: on a volume that does, this takes back the trust of both, and the one that is left is asked again.
    private static bool SameFolder(string left, string right)
        => string.Equals(left, right, IgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>The file of the record of trusted artifacts.</summary>
internal sealed record ArtifactTrustFile
{
    public int SchemaVersion { get; set; } = ArtifactTrustStore.CurrentSchemaVersion;

    public IReadOnlyList<ArtifactTrustRecord> Trusted { get; set; } = [];

    public IReadOnlyList<ArtifactAnalysisRecord> Analyses { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactTrustFile))]
internal sealed partial class ArtifactTrustJsonContext : JsonSerializerContext;
