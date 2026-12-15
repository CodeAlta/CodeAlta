using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Desktop;

/// <summary>Why a <c>codealta://</c> deep link could not be parsed or accepted.</summary>
internal enum DesktopDeepLinkError
{
    None,
    InvalidUrl,
    TooLong,
    UnsupportedScheme,
    UnsupportedAction,
    AmbiguousTarget,
    InvalidFolder,
    InvalidProject,
    InvalidRepo,
    InvalidSpace,
    InvalidPrompt,
}

/// <summary>A parsed and validated <c>codealta://session/new</c> deep link request.</summary>
/// <param name="Folder">Validated absolute local folder path, or null.</param>
/// <param name="Project">Existing project id, slug, or name, or null.</param>
/// <param name="Repo">Normalized repository spec (<c>owner/name</c> or <c>host/owner/name</c>), or null.</param>
/// <param name="Space">Existing space id, prefix, or name, or null.</param>
/// <param name="Prompt">Sanitized prompt text to prefill in the composer (never auto-sent), or null.</param>
/// <param name="PromptTruncated">True when the prompt exceeded <see cref="DesktopDeepLink.MaxPromptLength"/> and was truncated.</param>
/// <param name="OriginalPromptLength">Sanitized length of the prompt before truncation; 0 when not truncated.</param>
internal sealed record DesktopDeepLinkRequest(
    string? Folder,
    string? Project,
    string? Repo,
    string? Space,
    string? Prompt,
    bool PromptTruncated = false,
    int OriginalPromptLength = 0);

/// <summary>
/// Parses, validates, and sanitizes <c>codealta://</c> deep links.
/// Supported route: <c>codealta://session/new</c> with optional query parameters
/// <c>folder</c>, <c>project</c>, <c>repo</c>, <c>space</c>, and <c>q</c> (alias <c>prompt</c>).
/// </summary>
internal static class DesktopDeepLink
{
    /// <summary>The registered URL scheme.</summary>
    internal const string Scheme = "codealta";

    /// <summary>The URL scheme prefix with authority separator.</summary>
    internal const string SchemePrefix = Scheme + "://";

    /// <summary>Maximum accepted raw URL length in characters.</summary>
    internal const int MaxUrlLength = 16_384;

    /// <summary>Maximum number of query parameters accepted in a single URL.</summary>
    internal const int MaxQueryParameters = 32;

    /// <summary>Maximum sanitized prompt length prefilled in the composer.</summary>
    internal const int MaxPromptLength = 5_000;

    /// <summary>Maximum length of a folder path parameter.</summary>
    internal const int MaxFolderLength = 1_024;

    /// <summary>Maximum length of a project or repo parameter.</summary>
    internal const int MaxIdentifierLength = 256;

    /// <summary>Maximum length of a space parameter.</summary>
    internal const int MaxSpaceLength = 128;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Returns whether <paramref name="argument"/> starts with the <c>codealta://</c> scheme.</summary>
    internal static bool IsDeepLinkUrl(string? argument)
        => argument is not null && argument.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase)
            && !argument.Contains('"') && !ContainsAnyControl(argument);

    /// <summary>Parses and validates a <c>codealta://</c> URL for the current platform.</summary>
    internal static bool TryParse(string? rawUrl, out DesktopDeepLinkRequest? request, out DesktopDeepLinkError error, out string message)
        => TryParse(rawUrl, OperatingSystem.IsWindows(), out request, out error, out message);

    /// <summary>Parses and validates a <c>codealta://</c> URL with an explicit platform mode for folder checks.</summary>
    internal static bool TryParse(string? rawUrl, bool isWindows, out DesktopDeepLinkRequest? request, out DesktopDeepLinkError error, out string message)
    {
        request = null;
        error = DesktopDeepLinkError.InvalidUrl;
        message = "The link is not a valid codealta:// URL.";

        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (rawUrl.Length > MaxUrlLength)
        {
            error = DesktopDeepLinkError.TooLong;
            message = $"The codealta:// link exceeds the maximum length of {MaxUrlLength} characters.";
            return false;
        }

        if (ContainsAnyControl(rawUrl) || rawUrl.Contains('"') || char.IsWhiteSpace(rawUrl[^1]))
        {
            error = DesktopDeepLinkError.InvalidUrl;
            message = "The codealta:// link contains invalid control characters.";
            return false;
        }

        if (!rawUrl.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = DesktopDeepLinkError.UnsupportedScheme;
            message = "Only codealta:// links are supported.";
            return false;
        }

        // Split off fragment and query before URI parsing so raw path segments can be inspected without silent normalization.
        var hashIndex = rawUrl.IndexOf('#');
        var withoutFragment = hashIndex >= 0 ? rawUrl[..hashIndex] : rawUrl;
        var queryIndex = withoutFragment.IndexOf('?');
        var basePart = queryIndex >= 0 ? withoutFragment[..queryIndex] : withoutFragment;
        var rawQuery = queryIndex >= 0 ? withoutFragment[(queryIndex + 1)..] : string.Empty;

        // Inspect raw authority + path directly: must be codealta://session/new (optional trailing slash, no userinfo/port/traversal).
        var afterScheme = basePart[SchemePrefix.Length..];
        var slashIndex = afterScheme.IndexOf('/');
        if (slashIndex <= 0)
        {
            error = DesktopDeepLinkError.UnsupportedAction;
            message = "Unsupported codealta:// link. Expected codealta://session/new.";
            return false;
        }

        var authority = afterScheme[..slashIndex];
        var rawPath = afterScheme[slashIndex..];
        if (authority.Contains('@') || authority.Contains(':') || !string.Equals(authority, "session", StringComparison.OrdinalIgnoreCase))
        {
            error = DesktopDeepLinkError.UnsupportedAction;
            message = "Unsupported codealta:// link. Expected codealta://session/new.";
            return false;
        }

        if (!string.Equals(rawPath, "/new", StringComparison.OrdinalIgnoreCase) && !string.Equals(rawPath, "/new/", StringComparison.OrdinalIgnoreCase))
        {
            error = DesktopDeepLinkError.UnsupportedAction;
            message = "Unsupported codealta:// link. Expected codealta://session/new.";
            return false;
        }

        if (!TryParseQuery(rawQuery, out var parameters, out var queryError))
        {
            error = DesktopDeepLinkError.InvalidUrl;
            message = queryError;
            return false;
        }

        string? rawFolder = null;
        string? rawProject = null;
        string? rawRepo = null;
        string? rawSpace = null;
        string? rawPrompt = null;
        var seenFolder = false;
        var seenProject = false;
        var seenRepo = false;
        var seenSpace = false;
        var seenPrompt = false;

        foreach (var (key, value) in parameters)
        {
            if (string.Equals(key, "folder", StringComparison.OrdinalIgnoreCase))
            {
                if (seenFolder)
                {
                    error = DesktopDeepLinkError.AmbiguousTarget;
                    message = "The link specifies the folder parameter more than once.";
                    return false;
                }
                seenFolder = true;
                rawFolder = value;
            }
            else if (string.Equals(key, "project", StringComparison.OrdinalIgnoreCase))
            {
                if (seenProject)
                {
                    error = DesktopDeepLinkError.AmbiguousTarget;
                    message = "The link specifies the project parameter more than once.";
                    return false;
                }
                seenProject = true;
                rawProject = value;
            }
            else if (string.Equals(key, "repo", StringComparison.OrdinalIgnoreCase))
            {
                if (seenRepo)
                {
                    error = DesktopDeepLinkError.AmbiguousTarget;
                    message = "The link specifies the repo parameter more than once.";
                    return false;
                }
                seenRepo = true;
                rawRepo = value;
            }
            else if (string.Equals(key, "space", StringComparison.OrdinalIgnoreCase))
            {
                if (seenSpace)
                {
                    error = DesktopDeepLinkError.InvalidSpace;
                    message = "The link specifies the space parameter more than once.";
                    return false;
                }
                seenSpace = true;
                rawSpace = value;
            }
            else if (string.Equals(key, "q", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "prompt", StringComparison.OrdinalIgnoreCase))
            {
                if (seenPrompt)
                {
                    error = DesktopDeepLinkError.InvalidPrompt;
                    message = "The link specifies more than one prompt parameter (q or prompt).";
                    return false;
                }
                seenPrompt = true;
                rawPrompt = value;
            }
            // Unknown parameters are ignored for forward compatibility.
        }

        var targetCount = (seenFolder ? 1 : 0) + (seenProject ? 1 : 0) + (seenRepo ? 1 : 0);
        if (targetCount > 1)
        {
            error = DesktopDeepLinkError.AmbiguousTarget;
            message = "Specify at most one of folder, project, or repo in a codealta:// link.";
            return false;
        }

        string? normalizedFolder = null;
        if (seenFolder)
        {
            if (!TryValidateFolderPath(rawFolder, isWindows, out normalizedFolder, out var folderError))
            {
                error = DesktopDeepLinkError.InvalidFolder;
                message = folderError;
                return false;
            }
        }

        string? normalizedProject = null;
        if (seenProject)
        {
            if (!TryValidateIdentifier(rawProject, MaxIdentifierLength, "project", out normalizedProject, out var projectError))
            {
                error = DesktopDeepLinkError.InvalidProject;
                message = projectError;
                return false;
            }
        }

        string? normalizedRepo = null;
        if (seenRepo)
        {
            if (!TryNormalizeRepoSpec(rawRepo, out normalizedRepo, out var repoError))
            {
                error = DesktopDeepLinkError.InvalidRepo;
                message = repoError;
                return false;
            }
        }

        string? normalizedSpace = null;
        if (seenSpace)
        {
            if (!TryValidateIdentifier(rawSpace, MaxSpaceLength, "space", out normalizedSpace, out var spaceError))
            {
                error = DesktopDeepLinkError.InvalidSpace;
                message = spaceError;
                return false;
            }
        }

        string? prompt = null;
        var promptTruncated = false;
        var originalPromptLength = 0;
        if (seenPrompt && rawPrompt is { Length: > 0 })
        {
            var sanitized = SanitizePrompt(rawPrompt, out promptTruncated, out originalPromptLength);
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                prompt = sanitized;
            }
        }

        request = new DesktopDeepLinkRequest(normalizedFolder, normalizedProject, normalizedRepo, normalizedSpace, prompt, promptTruncated, originalPromptLength);
        error = DesktopDeepLinkError.None;
        message = string.Empty;
        return true;
    }

    /// <summary>
    /// Validates a folder path from an untrusted source: must be an absolute local path without UNC/network/device
    /// prefixes, without <c>.</c>/<c>..</c> traversal segments, and without control, bidi, or invisible format characters.
    /// </summary>
    internal static bool TryValidateFolderPath(string? raw, bool isWindows, out string? normalized, out string error)
    {
        normalized = null;
        error = "The folder path is invalid.";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "The folder parameter cannot be empty.";
            return false;
        }

        if (raw.Length > MaxFolderLength)
        {
            error = $"The folder path exceeds {MaxFolderLength} characters.";
            return false;
        }

        if (ContainsUnsafePathCharacters(raw))
        {
            error = "The folder path contains disallowed control or invisible characters.";
            return false;
        }

        if (IsUncOrDevicePath(raw))
        {
            error = "Network (UNC) and device paths are not allowed in codealta:// links.";
            return false;
        }

        // Check every path segment before normalization so '..' or '.' traversal segments are always rejected.
        var segments = raw.Split(['\\', '/']);
        if (isWindows)
        {
            // Must start with an ASCII drive letter and separator (e.g. C:\ or C:/).
            if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || raw[2] is not ('\\' or '/'))
            {
                error = "The folder path must be an absolute local drive path.";
                return false;
            }

            // Disallow NTFS alternate data streams or extra colons after the drive specifier.
            if (raw.AsSpan(2).Contains(':'))
            {
                error = "The folder path contains a disallowed colon.";
                return false;
            }

            for (var i = 1; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment is "." or "..")
                {
                    error = "Relative path segments ('.' or '..') are not allowed in codealta:// links.";
                    return false;
                }

                if (segment.AsSpan().ContainsAny("<>\"|?*") || IsDeviceName(segment))
                {
                    error = "Device names and reserved characters are not allowed in folder paths.";
                    return false;
                }
                // Windows silently trims trailing spaces and dots, which can obscure the target folder.
                if (segment.Length > 0 && (char.IsWhiteSpace(segment[^1]) || segment[^1] == '.'))
                {
                    error = "Folder path segments cannot end with a space or dot.";
                    return false;
                }
            }
        }
        else
        {
            if (!raw.StartsWith('/'))
            {
                error = "The folder path must be an absolute path.";
                return false;
            }

            if (raw.Contains('\\'))
            {
                error = "The folder path contains a disallowed backslash.";
                return false;
            }

            foreach (var segment in segments)
            {
                if (segment is "." or "..")
                {
                    error = "Relative path segments ('.' or '..') are not allowed in codealta:// links.";
                    return false;
                }
            }
        }

        string fullPath;
        if (!isWindows && !OperatingSystem.IsWindows())
        {
            if (!Path.IsPathFullyQualified(raw))
            {
                error = "The folder path must be fully qualified.";
                return false;
            }

            try
            {
                fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = "The folder path is not a valid local path.";
                return false;
            }
        }
        else
        {
            // GetFullPath on Windows can probe disk to expand short names before the parents are checked.
            fullPath = NormalizeSeparators(raw, isWindows);
        }

        // ProjectCatalog trims its input even on Unix. Do not confirm one folder and add another.
        if (char.IsWhiteSpace(fullPath[^1]))
        {
            error = "The folder path cannot end in whitespace.";
            return false;
        }

        if (IsUncOrDevicePath(fullPath))
        {
            error = "Network (UNC) and device paths are not allowed in codealta:// links.";
            return false;
        }

        normalized = fullPath;
        error = string.Empty;
        return true;
    }

    /// <summary>Returns true when <paramref name="path"/> is a UNC, network, NT object, or Win32 device path.</summary>
    internal static bool IsUncOrDevicePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.StartsWith(@"\??\", StringComparison.Ordinal)
            || path.StartsWith("/??/", StringComparison.Ordinal)
            || path.StartsWith(@"\?\", StringComparison.Ordinal)
            || path.StartsWith("/?/", StringComparison.Ordinal)
            || path.StartsWith(@"\.\", StringComparison.Ordinal)
            || path.StartsWith("/./", StringComparison.Ordinal)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal);
    }

    /// <summary>Validates and normalizes a <c>repo</c> parameter (<c>owner/name</c> or <c>host/owner/name</c>).</summary>
    internal static bool TryNormalizeRepoSpec(string? raw, out string? normalized, out string error)
    {
        normalized = null;
        error = "The repo parameter must be in owner/name format.";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "The repo parameter cannot be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (raw.Length > MaxIdentifierLength || ContainsUnsafePathCharacters(raw))
        {
            error = "The repo parameter contains invalid characters or is too long.";
            return false;
        }

        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
        var parts = trimmed.Split('/');
        if (parts.Length is < 2 or > 4)
        {
            error = "The repo parameter must be in owner/name (or host/owner/name) format.";
            return false;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 128 || part is "." or "..")
            {
                error = "The repo parameter contains an invalid path segment.";
                return false;
            }

            foreach (var ch in part)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
                {
                    error = "The repo parameter contains disallowed characters.";
                    return false;
                }
            }
        }

        normalized = parts.Length == 2 ? trimmed : CodeAlta.Catalog.SessionMoves.RepositoryKey.Normalize("https://" + trimmed);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Returns whether a normalized <c>repo</c> spec (<c>owner/name</c> or <c>host/owner/name</c>) matches a
    /// repository key produced by <see cref="CodeAlta.Catalog.SessionMoves.RepositoryKey"/>.
    /// </summary>
    internal static bool MatchesRepositoryKey(string normalizedRepoSpec, string? repositoryKey)
    {
        if (string.IsNullOrWhiteSpace(normalizedRepoSpec) || string.IsNullOrWhiteSpace(repositoryKey)) return false;
        var first = repositoryKey.IndexOf('/');
        if (first <= 0 || repositoryKey[0] == '.' || first == 2 && repositoryKey[1] == ':') return false;
        if (normalizedRepoSpec.Count(static ch => ch == '/') > 1)
            return string.Equals(normalizedRepoSpec, repositoryKey, StringComparison.Ordinal);
        // Let the catalog decide whether this host folds case. A local remote is not a host.
        var last = repositoryKey.LastIndexOf('/');
        if (last == first) return false;
        var owner = repositoryKey.LastIndexOf('/', last - 1);
        var key = CodeAlta.Catalog.SessionMoves.RepositoryKey.Normalize("https://" + repositoryKey[..(owner + 1)] + normalizedRepoSpec);
        return string.Equals(key, repositoryKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Sanitizes prompt text for safe display and prefill in the composer: normalizes newlines, removes dangerous
    /// control, bidi-override, zero-width spoofing, and Unicode Tag characters while preserving multiline UTF-8,
    /// slash commands, tabs, and emoji; caps length at <see cref="MaxPromptLength"/> characters without splitting
    /// surrogate pairs.
    /// </summary>
    internal static string SanitizePrompt(string? raw, out bool truncated, out int originalLength)
    {
        truncated = false;
        originalLength = 0;
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var builder = new StringBuilder(Math.Min(raw.Length, MaxPromptLength));
        var totalSanitizedLength = 0;
        for (var i = 0; i < raw.Length;)
        {
            var ch = raw[i];
            if (ch == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n') i += 2;
                else i++;
                AppendRune(builder, new Rune('\n'), ref totalSanitizedLength, ref truncated);
                continue;
            }

            if (Rune.DecodeFromUtf16(raw.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                // Drop lone surrogates cleanly.
                i += Math.Max(1, consumed);
                continue;
            }

            i += consumed;
            // Keep a joiner only inside an emoji sequence, not as an invisible separator in ordinary text.
            if (rune.Value == 0x200D && i >= 3 && Rune.TryGetRuneAt(raw, i - 3, out var before)
                && Rune.TryGetRuneAt(raw, i, out var after) && before.Value is >= 0x1F000 and <= 0x1FAFF && after.Value is >= 0x1F000 and <= 0x1FAFF)
            {
                AppendRune(builder, rune, ref totalSanitizedLength, ref truncated);
                continue;
            }
            if (IsDisallowedPromptRune(rune)) continue;
            AppendRune(builder, rune, ref totalSanitizedLength, ref truncated);
        }

        if (truncated) originalLength = totalSanitizedLength;
        return builder.ToString();
    }

    private static void AppendRune(StringBuilder builder, Rune rune, ref int totalLength, ref bool truncated)
    {
        var utf16Length = rune.Utf16SequenceLength;
        totalLength += utf16Length;
        if (!truncated && builder.Length + utf16Length <= MaxPromptLength)
        {
            Span<char> buffer = stackalloc char[2];
            var written = rune.EncodeToUtf16(buffer);
            builder.Append(buffer[..written]);
        }
        else
        {
            truncated = true;
        }
    }

    private static bool IsDisallowedPromptRune(Rune rune)
    {
        var value = rune.Value;
        // Preserve LF and TAB; drop all other C0/C1 controls (including NUL, ESC, DEL).
        if (value is '\n' or '\t') return false;
        if (value < 0x20 || value is >= 0x7F and <= 0x9F) return true;
        return IsInvisible(rune);
    }

    private static bool IsInvisible(Rune rune)
    {
        // Format includes bidi controls. Also exclude default-ignorable fillers, variation selectors
        // and the entire Tags block (including unassigned code points).
        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            || rune.Value is 0x034F or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2065
                or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0000 and <= 0xE0FFF);
    }

    /// <summary>Returns true if <paramref name="value"/> contains any control, bidi, format, or lone-surrogate character.</summary>
    internal static bool ContainsUnsafePathCharacters(string value)
    {
        for (var i = 0; i < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                return true;
            i += consumed;
            if (IsInvisible(rune)) return true;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse)
                return true;
        }

        return false;
    }

    private static bool TryValidateIdentifier(string? raw, int maxLength, string name, out string? normalized, out string error)
    {
        normalized = null;
        error = $"The {name} parameter is invalid.";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"The {name} parameter cannot be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (raw.Length > maxLength)
        {
            error = $"The {name} parameter exceeds {maxLength} characters.";
            return false;
        }

        if (ContainsUnsafePathCharacters(raw))
        {
            error = $"The {name} parameter contains disallowed characters.";
            return false;
        }

        normalized = trimmed;
        error = string.Empty;
        return true;
    }

    private static bool TryParseQuery(string rawQuery, out List<(string Key, string Value)> parameters, out string error)
    {
        parameters = [];
        error = string.Empty;
        if (string.IsNullOrEmpty(rawQuery)) return true;

        var start = 0;
        while (start <= rawQuery.Length)
        {
            var amp = rawQuery.IndexOf('&', start);
            var end = amp < 0 ? rawQuery.Length : amp;
            if (end > start)
            {
                if (parameters.Count >= MaxQueryParameters)
                {
                    error = $"The codealta:// link has more than {MaxQueryParameters} query parameters.";
                    return false;
                }

                var segment = rawQuery.AsSpan(start, end - start);
                var eq = segment.IndexOf('=');
                var rawKey = eq < 0 ? segment : segment[..eq];
                var rawVal = eq < 0 ? ReadOnlySpan<char>.Empty : segment[(eq + 1)..];
                if (!TryDecodeQueryComponent(rawKey, out var key) || !TryDecodeQueryComponent(rawVal, out var value))
                {
                    error = "The codealta:// link contains invalid percent-encoding.";
                    return false;
                }

                parameters.Add((key, value));
            }

            if (amp < 0) break;
            start = amp + 1;
        }

        return true;
    }

    private static bool TryDecodeQueryComponent(ReadOnlySpan<char> input, out string decoded)
    {
        decoded = string.Empty;
        if (input.IsEmpty) return true;

        // Allocate worst-case UTF-8 byte buffer (ASCII chars <= 1 byte, non-ASCII <= 4 bytes).
        var bytes = new List<byte>(input.Length);
        Span<byte> charBytes = stackalloc byte[4];
        for (var i = 0; i < input.Length;)
        {
            var ch = input[i];
            if (ch == '+')
            {
                bytes.Add((byte)' ');
                i++;
                continue;
            }

            if (ch == '%')
            {
                if (i + 2 >= input.Length) return false;
                var hi = HexDigit(input[i + 1]);
                var lo = HexDigit(input[i + 2]);
                if (hi < 0 || lo < 0) return false;
                bytes.Add((byte)((hi << 4) | lo));
                i += 3;
                continue;
            }

            if (Rune.DecodeFromUtf16(input[i..], out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                return false;
            var written = rune.EncodeToUtf8(charBytes);
            for (var j = 0; j < written; j++) bytes.Add(charBytes[j]);
            i += consumed;
        }

        try
        {
            decoded = StrictUtf8.GetString(bytes.ToArray());
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static int HexDigit(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1,
    };

    private static bool ContainsAnyControl(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch)) return true;
        }

        return false;
    }

    private static bool IsDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var name = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$"
            || name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                && name[3] is (>= '0' and <= '9') or '¹' or '²' or '³';
    }

    private static string NormalizeSeparators(string raw, bool isWindows)
    {
        if (isWindows)
        {
            var normalized = raw.Replace('/', '\\');
            while (normalized.Contains(@"\\", StringComparison.Ordinal))
                normalized = normalized.Replace(@"\\", @"\", StringComparison.Ordinal);
            return normalized.Length > 3 ? normalized.TrimEnd('\\') : normalized;
        }
        else
        {
            var normalized = raw;
            while (normalized.Contains("//", StringComparison.Ordinal))
                normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
            return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
        }
    }
}

/// <summary>
/// Serialized second-instance IPC payload for <c>codealta://</c> deep links and CLI <c>--prompt</c> starts.
/// Encoded as ASCII base64url chunks in <see cref="NeoAstra.NeoLaunchEvent.Arguments"/> so multiline prompts
/// and long URLs satisfy NeoAstra's per-argument 4096-character and no-control-character invariants.
/// </summary>
internal sealed record DesktopDeepLinkLaunchPayload(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null,
    [property: JsonPropertyName("folders"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Folders = null,
    [property: JsonPropertyName("spaces"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Spaces = null,
    [property: JsonPropertyName("prompt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Prompt = null)
{
    internal const string KindDeepLink = "deep-link";
    internal const string KindCliPrompt = "cli-prompt";
}

/// <summary>Encodes and decodes <see cref="DesktopDeepLinkLaunchPayload"/> over <see cref="NeoAstra.NeoSingleInstance"/> arguments.</summary>
internal static class DesktopDeepLinkIpc
{
    internal const string Marker = "--deep-link-v1";
    internal const int ChunkSize = 2_048;
    // JSON can escape each UTF-16 unit as six ASCII bytes. Leave room for the envelope too.
    internal const int MaxDecodedBytes = 108 * 1024;
    internal const int MaxChunks = MaxDecodedBytes * 4 / 3 / ChunkSize;

    /// <summary>Encodes <paramref name="payload"/> into safe ASCII launch arguments.</summary>
    internal static string[] FormatArguments(DesktopDeepLinkLaunchPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, DesktopDeepLinkJsonContext.Default.DesktopDeepLinkLaunchPayload);
        if (bytes.Length > MaxDecodedBytes) throw new ArgumentException("The deep-link IPC payload exceeds the maximum allowed size.", nameof(payload));
        var encoded = Base64Url.EncodeToString(bytes);
        var chunkCount = Math.Max(1, (encoded.Length + ChunkSize - 1) / ChunkSize);
        if (chunkCount > MaxChunks) throw new ArgumentException("The deep-link IPC payload exceeds the maximum chunk count.", nameof(payload));
        var args = new string[chunkCount + 1];
        args[0] = Marker;
        for (var i = 0; i < chunkCount; i++)
        {
            var offset = i * ChunkSize;
            args[i + 1] = encoded.Substring(offset, Math.Min(ChunkSize, encoded.Length - offset));
        }

        return args;
    }

    /// <summary>Reads a <see cref="DesktopDeepLinkLaunchPayload"/> encoded by <see cref="FormatArguments"/>; false for any other arguments.</summary>
    internal static bool TryRead(IReadOnlyList<string> arguments, out DesktopDeepLinkLaunchPayload? payload)
    {
        payload = null;
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count < 2 || arguments.Count > MaxChunks + 1 || arguments[0] != Marker) return false;

        var totalLength = 0;
        for (var i = 1; i < arguments.Count; i++)
        {
            var chunk = arguments[i];
            if (string.IsNullOrEmpty(chunk) || chunk.Length > ChunkSize || (i < arguments.Count - 1 && chunk.Length != ChunkSize)) return false;
            foreach (var ch in chunk)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
            }
            totalLength += chunk.Length;
        }

        var joined = string.Concat(arguments.Skip(1));
        if (joined.Length != totalLength) return false;

        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(joined);
        }
        catch (FormatException)
        {
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > MaxDecodedBytes) return false;

        DesktopDeepLinkLaunchPayload? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(bytes, DesktopDeepLinkJsonContext.Default.DesktopDeepLinkLaunchPayload);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is null) return false;
        if (parsed.Kind == DesktopDeepLinkLaunchPayload.KindDeepLink)
        {
            if (!DesktopDeepLink.IsDeepLinkUrl(parsed.Url) || parsed.Url!.Length > DesktopDeepLink.MaxUrlLength
                || parsed.Folders is not null || parsed.Spaces is not null || parsed.Prompt is not null) return false;
            payload = parsed;
            return true;
        }

        if (parsed.Kind == DesktopDeepLinkLaunchPayload.KindCliPrompt)
        {
            if (parsed.Url is not null || parsed.Prompt is null || parsed.Spaces is { Length: > 0 } && parsed.Folders is not { Length: > 0 }) return false;
            if (parsed.Folders is { Length: > DesktopCommandLine.MaximumProjects }) return false;
            if (parsed.Folders is { } folders && folders.Any(static folder => string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))) return false;
            if (parsed.Spaces is { Length: > DesktopCommandLine.MaximumProjects }) return false;
            if (parsed.Spaces is { } spaces && spaces.Any(string.IsNullOrWhiteSpace)) return false;
            payload = parsed;
            return true;
        }

        return false;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DesktopDeepLinkLaunchPayload))]
internal sealed partial class DesktopDeepLinkJsonContext : JsonSerializerContext;
