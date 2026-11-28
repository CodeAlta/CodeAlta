using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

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
public static partial class ArtifactSecretScanner
{
    /// <summary>The shortest secret of this computer that is looked for: a shorter one would be found in ordinary text.</summary>
    public const int MinimumKnownSecretLength = 8;

    /// <summary>The most findings of one file: beyond them, the file is a problem as a whole and the rest says nothing more.</summary>
    public const int MaximumFindingsPerFile = 200;

    // How long one pattern may run on one file before the file is reported as not scanned to its end.
    private const int PatternTimeoutMilliseconds = 5000;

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
        if (content.IsEmpty) return [];
        var findings = new List<ArtifactSecretFinding>();
        // As UTF-8, which every byte of ASCII is too; and as UTF-16 when the file says it is, or looks like it.
        ScanText(path, Encoding.UTF8.GetString(content), knownSecrets, findings);
        if (Utf16Of(content) is { } wide) ScanText(path, wide, knownSecrets, findings);
        return [.. findings.DistinctBy(static finding => (finding.Line, finding.Rule, finding.Preview)).OrderBy(static finding => finding.Line)];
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
            // (A folder of the zip holds nothing, and its name leaves with the zip as the name of a file does.)
            if (entry.FullName.EndsWith('/'))
            {
                findings.AddRange(ScanName(entry.FullName, knownSecrets));
                continue;
            }

            content.SetLength(0);
            using (var source = entry.Open())
            {
                int read;
                // Counted as they come out: what a zip says of the size of an entry is not believed.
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
        var findings = new List<ArtifactSecretFinding>();
        foreach (var secret in knownSecrets)
        {
            if (secret is null || secret.Length < MinimumKnownSecretLength) continue;
            if (WaysToWrite(secret).FirstOrDefault(written => name.Contains(written, StringComparison.Ordinal)) is { } found)
                findings.Add(new(NamePath, 1, "known-secret", Preview(found, "known-secret")));
        }

        return findings;
    }

    private static void ScanText(string path, string text, IReadOnlyCollection<string> knownSecrets, List<ArtifactSecretFinding> findings)
    {
        var matches = new List<(int Index, int Length, string Rule)>();
        foreach (var secret in knownSecrets)
        {
            if (secret is null || secret.Length < MinimumKnownSecretLength) continue;
            foreach (var written in WaysToWrite(secret))
            {
                for (var index = text.IndexOf(written, StringComparison.Ordinal); index >= 0 && matches.Count < MaximumFindingsPerFile * 4; index = text.IndexOf(written, index + written.Length, StringComparison.Ordinal))
                    matches.Add((index, written.Length, "known-secret"));
            }
        }

        var incomplete = false;
        foreach (var (regex, rule) in Patterns)
        {
            try
            {
                foreach (var match in regex.EnumerateMatches(text))
                {
                    matches.Add((match.Index, match.Length, rule));
                    if (matches.Count >= MaximumFindingsPerFile * 8) break;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                incomplete = true;
            }
        }

        // One finding per place: the first rule that saw it, the longest when two start together. The lines are counted
        // once, from the last finding on.
        var end = -1;
        var line = 1;
        var counted = 0;
        foreach (var (index, length, rule) in matches.OrderBy(static match => match.Index).ThenByDescending(static match => match.Length))
        {
            if (index < end) continue;
            if (findings.Count >= MaximumFindingsPerFile)
            {
                incomplete = true;
                break;
            }

            end = index + length;
            line += text.AsSpan(counted, index - counted).Count('\n');
            counted = index;
            findings.Add(new(path, line, rule, Preview(text.AsSpan(index, length), rule)));
        }

        if (incomplete) findings.Add(new(path, line, "scan-incomplete", "The file holds more than a scan reads: it may hold other secrets."));
    }

    // A secret as it is, as a JSON string holds it (escaped the strict way and the usual way), as a URL holds it
    // (in either case of its hexadecimal digits, a space as `+`), and as HTML holds it.
    private static IEnumerable<string> WaysToWrite(string secret)
    {
        var escaped = Uri.EscapeDataString(secret);
        return new[]
        {
            secret,
            JsonEncodedText.Encode(secret).ToString(),
            JsonEncodedText.Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
            escaped,
            LowerCasePercent().Replace(escaped, static match => match.Value.ToLowerInvariant()),
            escaped.Replace("%20", "+", StringComparison.Ordinal),
            WebUtility.HtmlEncode(secret),
        }.Distinct(StringComparer.Ordinal);
    }

    // The text of a file that is UTF-16: one that starts with its mark, or whose every other byte is zero.
    private static string? Utf16Of(ReadOnlySpan<byte> content)
    {
        if (content.Length < 4) return null;
        if (content[0] == 0xFF && content[1] == 0xFE) return Encoding.Unicode.GetString(content[2..]);
        if (content[0] == 0xFE && content[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(content[2..]);
        var probe = content[..Math.Min(content.Length & ~1, 512)];
        int evenZeros = 0, oddZeros = 0;
        for (var index = 0; index < probe.Length; index++)
        {
            if (probe[index] != 0) continue;
            if ((index & 1) == 0) evenZeros++;
            else oddZeros++;
        }

        var half = probe.Length / 2;
        if (oddZeros > half * 3 / 4 && evenZeros < half / 4) return Encoding.Unicode.GetString(content);
        return evenZeros > half * 3 / 4 && oddZeros < half / 4 ? Encoding.BigEndianUnicode.GetString(content) : null;
    }

    // Of what has the shape of a key, four characters at most and never more than a quarter of it; of a secret of this
    // computer, nothing: a part of a short password is a large part of it.
    private static string Preview(ReadOnlySpan<char> secret, string rule)
    {
        if (rule == "known-secret") return $"({secret.Length} characters)";
        var shown = Math.Min(4, secret.Length / 4);
        return $"{secret[..shown]}… ({secret.Length} characters)";
    }

    private static (Regex Regex, string Rule)[] Patterns =>
    [
        (PrivateKey(), "private-key"), (JsonWebToken(), "json-web-token"), (GitHubToken(), "github-token"), (GitLabToken(), "gitlab-token"),
        (ApiKey(), "api-key"), (SlackToken(), "slack-token"), (PackageToken(), "package-token"), (AwsAccessKey(), "aws-access-key"),
        (GoogleApiKey(), "google-api-key"), (StorageAccountKey(), "storage-account-key"), (UrlCredentials(), "url-credentials"),
    ];

    // Every repetition has an end, and none is inside another: the cost of a pattern grows with the file, not faster.
    // A prefix is recognized after any character that is not a letter or a digit, an underscore included.
    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9]{1,16} ){0,4}PRIVATE KEY(?: BLOCK)?-----", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9])eyJ[A-Za-z0-9_-]{10,4096}\.eyJ[A-Za-z0-9_-]{10,8192}\.[A-Za-z0-9_-]{10,1024}", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex JsonWebToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:gh[pousr]_[A-Za-z0-9]{36,255}|github_pat_[A-Za-z0-9_]{22,255})", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])glpat-[A-Za-z0-9_-]{20,255}", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex GitLabToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:sk-[A-Za-z0-9_-]{20,255}|[sr]k_(?:live|test)_[A-Za-z0-9]{16,255})", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex ApiKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9])xox[baprs]-[A-Za-z0-9-]{10,255}", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:npm_[A-Za-z0-9]{36,255}|pypi-[A-Za-z0-9_-]{32,1024})", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex PackageToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:AKIA|ASIA)[0-9A-Z]{16}(?![0-9A-Za-z])", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9])AIza[0-9A-Za-z_-]{35}", RegexOptions.None, PatternTimeoutMilliseconds)]
    private static partial Regex GoogleApiKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:AccountKey|SharedAccessKey)=[A-Za-z0-9+/]{20,255}={0,2}", RegexOptions.IgnoreCase, PatternTimeoutMilliseconds)]
    private static partial Regex StorageAccountKey();

    [GeneratedRegex(@"(?<![A-Za-z0-9+.-])[a-z][a-z0-9+.-]{0,31}://[^/\s:@""'<>]{1,255}:[^/\s@""'<>]{1,255}@", RegexOptions.IgnoreCase, PatternTimeoutMilliseconds)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex("%[0-9A-F]{2}")]
    private static partial Regex LowerCasePercent();
}
