using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>A secret found in a file of an artifact. It never holds the secret itself.</summary>
/// <param name="Path">The file, as a path relative to the artifact.</param>
/// <param name="Line">The line, from 1.</param>
/// <param name="Rule">What was recognized, such as <c>private-key</c> or <c>known-secret</c>.</param>
/// <param name="Preview">The first characters of the match and its length, enough for a person to find it.</param>
public sealed record ArtifactSecretFinding(string Path, int Line, string Rule, string Preview);

/// <summary>
/// Looks for secrets in the text of an artifact before it leaves the computer: the secrets this computer knows,
/// whatever the way they are written, and what has the shape of a key or of a token. It decides nothing: what it
/// finds blocks a save to a drive or an export until a person says the artifact may go.
/// </summary>
public static partial class ArtifactSecretScanner
{
    /// <summary>The shortest secret of this computer that is looked for: a shorter one would be found in ordinary text.</summary>
    public const int MinimumKnownSecretLength = 8;

    // How much of a file is read to say whether it is text.
    private const int TextProbeLength = 8192;

    /// <summary>Scans one file of an artifact.</summary>
    /// <param name="path">The file, as a path relative to the artifact.</param>
    /// <param name="content">Its content. A file that is not text is not scanned.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <returns>What was found, in the order of the file.</returns>
    public static IReadOnlyList<ArtifactSecretFinding> Scan(string path, ReadOnlySpan<byte> content, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        if (content.IsEmpty || content[..Math.Min(content.Length, TextProbeLength)].Contains((byte)0)) return [];
        var text = Encoding.UTF8.GetString(content);
        var matches = new List<(int Index, int Length, string Rule)>();
        foreach (var secret in knownSecrets)
        {
            if (secret is null || secret.Length < MinimumKnownSecretLength) continue;
            // As it is, as a JSON string holds it, and as a URL holds it.
            foreach (var written in new[] { secret, JsonEncodedText.Encode(secret).ToString(), Uri.EscapeDataString(secret) }.Distinct(StringComparer.Ordinal))
            {
                for (var index = text.IndexOf(written, StringComparison.Ordinal); index >= 0; index = text.IndexOf(written, index + written.Length, StringComparison.Ordinal))
                    matches.Add((index, written.Length, "known-secret"));
            }
        }

        Add(PrivateKey(), "private-key");
        Add(JsonWebToken(), "json-web-token");
        Add(GitHubToken(), "github-token");
        Add(ApiKey(), "api-key");
        Add(AwsAccessKey(), "aws-access-key");
        Add(GoogleApiKey(), "google-api-key");
        Add(StorageAccountKey(), "storage-account-key");
        Add(UrlCredentials(), "url-credentials");

        // One finding per place: the first rule that saw it, the longest when two start together.
        var findings = new List<ArtifactSecretFinding>();
        var end = -1;
        foreach (var (index, length, rule) in matches.OrderBy(static match => match.Index).ThenByDescending(static match => match.Length))
        {
            if (index < end) continue;
            end = index + length;
            findings.Add(new(path, LineOf(text, index), rule, Preview(text.AsSpan(index, length))));
        }

        return findings;

        void Add(Regex regex, string rule)
        {
            foreach (var match in regex.EnumerateMatches(text)) matches.Add((match.Index, match.Length, rule));
        }
    }

    /// <summary>
    /// Scans the zip of an artifact as it is about to leave: the bytes that are scanned are the bytes that go, so
    /// that nothing is packed again between the scan and the save.
    /// </summary>
    /// <param name="zipStream">The zip <see cref="ArtifactArchive.Pack"/> wrote, which can be read and sought. It is left open.</param>
    /// <param name="knownSecrets">The secrets this computer knows, as their plain values.</param>
    /// <returns>What was found, file by file in the order of the zip.</returns>
    /// <exception cref="InvalidDataException">The stream is not a zip.</exception>
    public static IReadOnlyList<ArtifactSecretFinding> ScanArchive(Stream zipStream, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        var findings = new List<ArtifactSecretFinding>();
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        using var content = new MemoryStream();
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            content.SetLength(0);
            using (var source = entry.Open()) source.CopyTo(content);
            findings.AddRange(Scan(entry.FullName, content.GetBuffer().AsSpan(0, (int)content.Length), knownSecrets));
        }

        return findings;
    }

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    // Four characters at most, never more than a quarter of the secret, and how long it is.
    private static string Preview(ReadOnlySpan<char> secret)
    {
        var shown = Math.Min(4, secret.Length / 4);
        return $"{secret[..shown]}… ({secret.Length} characters)";
    }

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}")]
    private static partial Regex JsonWebToken();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{20,}")]
    private static partial Regex ApiKey();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_-]{35}")]
    private static partial Regex GoogleApiKey();

    [GeneratedRegex(@"\bAccountKey=[A-Za-z0-9+/]{20,}={0,2}")]
    private static partial Regex StorageAccountKey();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]*://[^/\s:@""'<>]+:[^/\s:@""'<>]+@")]
    private static partial Regex UrlCredentials();
}
