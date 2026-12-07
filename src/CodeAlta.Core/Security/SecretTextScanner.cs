using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Core.Security;

/// <summary>A secret detected in text or bytes. Never holds the raw secret value.</summary>
/// <param name="Line">1-based line number where the finding starts.</param>
/// <param name="Rule">Rule identifier (for example <c>private-key</c>, <c>known-secret</c>, or <c>scan-incomplete</c>).</param>
/// <param name="Preview">Safe preview showing only a bounded prefix for key shapes, or only length for known secrets.</param>
/// <param name="Index">0-based character offset in the scanned text (-1 for incomplete/name-only findings).</param>
/// <param name="Length">Character length of the matched span (0 for incomplete/name-only findings).</param>
public sealed record SecretScanFinding(int Line, string Rule, string Preview, int Index, int Length);

/// <summary>
/// Scans text and raw bytes for known secrets of this computer (in plain, JSON, URL, and HTML encodings) and
/// well-known credential/key shapes. Scanning lowers the risk of accidental credential persistence or disclosure;
/// it does not guarantee detection of arbitrary passwords in prose or obfuscated secrets.
/// </summary>
public static partial class SecretTextScanner
{
    /// <summary>The shortest known secret value looked for; shorter strings would false-positive in ordinary text.</summary>
    public const int MinimumKnownSecretLength = 8;

    /// <summary>Maximum findings returned per scanned document before reporting <c>scan-incomplete</c>.</summary>
    public const int MaximumFindingsPerDocument = 200;

    /// <summary>Rule name emitted when a regex times out or finding limits are exceeded.</summary>
    public const string ScanIncompleteRule = "scan-incomplete";

    /// <summary>Rule name emitted when a known machine secret is found.</summary>
    public const string KnownSecretRule = "known-secret";

    private const int PatternTimeoutMilliseconds = 5000;

    /// <summary>Scans a UTF-8/UTF-16 byte payload for known secrets and key/token shapes.</summary>
    public static IReadOnlyList<SecretScanFinding> ScanBytes(ReadOnlySpan<byte> content, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(knownSecrets);
        if (content.IsEmpty) return [];
        var findings = new List<SecretScanFinding>();
        ScanTextCore(Encoding.UTF8.GetString(content), knownSecrets, findings);
        if (Utf16Of(content) is { } wide)
        {
            ScanTextCore(wide, knownSecrets, findings);
        }

        return [.. findings.DistinctBy(static finding => (finding.Line, finding.Rule, finding.Preview)).OrderBy(static finding => finding.Line)];
    }

    /// <summary>Scans text for known secrets and key/token shapes.</summary>
    public static IReadOnlyList<SecretScanFinding> ScanText(string text, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        if (text.Length == 0) return [];
        var findings = new List<SecretScanFinding>();
        ScanTextCore(text, knownSecrets, findings);
        return [.. findings.DistinctBy(static finding => (finding.Line, finding.Rule, finding.Preview)).OrderBy(static finding => finding.Line)];
    }

    /// <summary>Scans a file/entry name for known machine secrets (skipping key-shape regexes that match tool filenames).</summary>
    public static IReadOnlyList<SecretScanFinding> ScanName(string name, IReadOnlyCollection<string> knownSecrets)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(knownSecrets);
        var findings = new List<SecretScanFinding>();
        foreach (var secret in knownSecrets)
        {
            if (secret is null || secret.Length < MinimumKnownSecretLength) continue;
            if (WaysToWrite(secret).FirstOrDefault(written => name.Contains(written, StringComparison.Ordinal)) is { } found)
            {
                findings.Add(new(1, KnownSecretRule, Preview(found, KnownSecretRule), -1, found.Length));
            }
        }

        return findings;
    }

    private static void ScanTextCore(string text, IReadOnlyCollection<string> knownSecrets, List<SecretScanFinding> findings)
    {
        var matches = new List<(int Index, int Length, string Rule)>();
        foreach (var secret in knownSecrets)
        {
            if (secret is null || secret.Length < MinimumKnownSecretLength) continue;
            foreach (var written in WaysToWrite(secret))
            {
                for (var index = text.IndexOf(written, StringComparison.Ordinal);
                    index >= 0 && matches.Count < MaximumFindingsPerDocument * 4;
                    index = text.IndexOf(written, index + written.Length, StringComparison.Ordinal))
                {
                    matches.Add((index, written.Length, KnownSecretRule));
                }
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
                    if (matches.Count >= MaximumFindingsPerDocument * 8) break;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                incomplete = true;
            }
        }

        var end = -1;
        var line = 1;
        var counted = 0;
        foreach (var (index, length, rule) in matches.OrderBy(static match => match.Index).ThenByDescending(static match => match.Length))
        {
            if (index < end) continue;
            if (findings.Count >= MaximumFindingsPerDocument)
            {
                incomplete = true;
                break;
            }

            end = index + length;
            line += text.AsSpan(counted, index - counted).Count('\n');
            counted = index;
            findings.Add(new(line, rule, Preview(text.AsSpan(index, length), rule), index, length));
        }

        if (incomplete)
        {
            findings.Add(new(line, ScanIncompleteRule, "The file holds more than a scan reads: it may hold other secrets.", -1, 0));
        }
    }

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

    private static string Preview(ReadOnlySpan<char> secret, string rule)
    {
        if (rule == KnownSecretRule) return $"({secret.Length} characters)";
        var shown = Math.Min(4, secret.Length / 4);
        return $"{secret[..shown]}… ({secret.Length} characters)";
    }

    private static (Regex Regex, string Rule)[] Patterns =>
    [
        (PrivateKey(), "private-key"), (JsonWebToken(), "json-web-token"), (GitHubToken(), "github-token"), (GitLabToken(), "gitlab-token"),
        (ApiKey(), "api-key"), (SlackToken(), "slack-token"), (PackageToken(), "package-token"), (AwsAccessKey(), "aws-access-key"),
        (GoogleApiKey(), "google-api-key"), (StorageAccountKey(), "storage-account-key"), (UrlCredentials(), "url-credentials"),
    ];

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
