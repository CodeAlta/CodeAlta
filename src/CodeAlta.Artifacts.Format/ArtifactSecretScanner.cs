using System.IO.Compression;
using CodeAlta.Core.Security;

namespace CodeAlta.Artifacts;

/// <summary>A secret found in a file of an artifact. It never holds the secret itself.</summary>
/// <param name="Path">The file, as a path relative to the artifact.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Rule">What was recognized, such as <c>private-key</c> or <c>known-secret</c>.</param>
/// <param name="Preview">Enough for a person to find it: the first characters of what has the shape of a key and its length; of a secret of this computer, its length only.</param>
public sealed record ArtifactSecretFinding(string Path, int Line, string Rule, string Preview);

/// <summary>
/// Looks for secrets in the files of an artifact before it leaves the computer: the secrets this computer knows,
/// whatever the way they are written, and what has the shape of a key or of a token. It decides nothing: what it
/// finds blocks a save to a drive or an export until a person says the artifact may go.
/// </summary>
/// <remarks>
/// Every file is read as text, an image or a font included: a secret pasted into one is found like any other. What it
/// cannot see is a secret that was changed first (compressed, encrypted, cut in pieces): a scan lowers a risk, it does
/// not end it.
/// </remarks>
public static class ArtifactSecretScanner
{
    /// <summary>The shortest secret of this computer that is looked for: a shorter one would be found in ordinary text.</summary>
    public const int MinimumKnownSecretLength = SecretTextScanner.MinimumKnownSecretLength;

    /// <summary>The most findings of one file: beyond them, the file is a problem as a whole and the rest says nothing more.</summary>
    public const int MaximumFindingsPerFile = SecretTextScanner.MaximumFindingsPerDocument;

    /// <summary>Scans one file of an artifact.</summary>
    /// <param name="path">The file, as a path relative to the artifact.</param>
    /// <param name="content">Its content.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <returns>What was found, in the order of the file; a finding of the rule <c>scan-incomplete</c> says the file could not be read to its end.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> or <paramref name="knownSecrets"/> is null.</exception>
    public static IReadOnlyList<ArtifactSecretFinding> Scan(string path, ReadOnlySpan<byte> content, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        return [.. SecretTextScanner.ScanBytes(content, knownSecrets)
            .Select(finding => new ArtifactSecretFinding(path, finding.Line, finding.Rule, finding.Preview))];
    }

    /// <summary>
    /// Scans the zip of an artifact as it is about to leave: the bytes that are scanned are the bytes that go, so
    /// that nothing is packed again between the scan and the save.
    /// </summary>
    /// <param name="zipStream">The zip <see cref="ArtifactArchive.Pack"/> wrote, which can be read and sought. It is left open.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <param name="limits">The limits of an artifact; those of CodeAlta when null. A zip beyond them is not one <see cref="ArtifactArchive.Pack"/> wrote.</param>
    /// <returns>What was found, file by file in the order of the zip.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="zipStream"/> or <paramref name="knownSecrets"/> is null.</exception>
    /// <exception cref="InvalidDataException">The stream is not a zip, or holds more than an artifact may.</exception>
    public static IReadOnlyList<ArtifactSecretFinding> ScanArchive(Stream zipStream, IReadOnlyCollection<string> knownSecrets, ArtifactArchiveLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        limits ??= ArtifactArchiveLimits.Default;
        var findings = new List<ArtifactSecretFinding>();
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > limits.MaximumEntries) throw new InvalidDataException($"The zip has more than the {limits.MaximumEntries} files of an artifact.");
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            content.SetLength(0);
            using (var source = entry.Open())
            {
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (content.Length + read > limits.MaximumFileBytes || total > limits.MaximumTotalBytes)
                        throw new InvalidDataException($"The zip holds more than an artifact may: `{entry.FullName}` is beyond the limits.");
                    content.Write(buffer, 0, read);
                }
            }

            findings.AddRange(ScanFile(entry.FullName, content.GetBuffer().AsSpan(0, (int)content.Length), knownSecrets));
        }

        return findings;
    }

    /// <summary>The path of a finding in a name: the name itself holds the secret, and is not shown.</summary>
    public const string NamePath = "(a name)";

    /// <summary>
    /// Scans one file that leaves with its name: the name, then the content. A file whose name holds a secret is not
    /// named by what is found in it either (<see cref="NamePath"/>): a finding never shows what it is about.
    /// </summary>
    /// <param name="path">The file, as a path relative to the artifact.</param>
    /// <param name="content">Its content.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <returns>What was found in the name, then in the content.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> or <paramref name="knownSecrets"/> is null.</exception>
    public static IReadOnlyList<ArtifactSecretFinding> ScanFile(string path, ReadOnlySpan<byte> content, IReadOnlyCollection<string> knownSecrets)
    {
        var inName = ScanName(path, knownSecrets);
        return [.. inName, .. Scan(inName.Count > 0 ? NamePath : path, content, knownSecrets)];
    }

    /// <summary>
    /// Scans a name that leaves with an artifact, the path of one of its files or the name a store is given for it, for
    /// the secrets this computer knows. What only has the shape of a key is not looked for in a name: the names of files
    /// that tools make have such shapes.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <returns>What was found, under the path <see cref="NamePath"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="knownSecrets"/> is null.</exception>
    public static IReadOnlyList<ArtifactSecretFinding> ScanName(string name, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        return [.. SecretTextScanner.ScanName(name, knownSecrets)
            .Select(static finding => new ArtifactSecretFinding(NamePath, finding.Line, finding.Rule, finding.Preview))];
    }
}
