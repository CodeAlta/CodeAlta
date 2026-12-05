using System.Collections.Frozen;

namespace CodeAlta.Plugin.Mcp;

internal static class McpRedactor
{
    private const string Redacted = "[redacted]";

    private static readonly FrozenSet<string> SecretWords = new[]
    {
        "authorization",
        "auth",
        "bearer",
        "cookie",
        "key",
        "password",
        "passwd",
        "secret",
        "token",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> RedactDictionary(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var result = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            result[key] = RedactValue(key, value);
        }

        return result;
    }

    public static IReadOnlyList<string> RedactArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            return [];
        }

        // A secret is hidden: after a flag that names one (--api-key, --token), as the value of such a key
        // (--token=...), with a credential prefix, or as a long value of letters and digits. A folder or a file is
        // shown, however long: the user reads and edits it, and it neither is a secret nor names one.
        var result = new string[arguments.Count];
        var redactNext = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (redactNext)
            {
                result[index] = Redacted;
                redactNext = false;
                continue;
            }

            if (LooksLikePath(argument))
            {
                result[index] = argument;
                continue;
            }

            var separatorIndex = argument.IndexOf('=', StringComparison.Ordinal);
            // A base64 token ends with '=': it is not a key and its value.
            if (separatorIndex > 0 && LooksSecretLike(argument[..separatorIndex]))
            {
                result[index] = Redacted;
                continue;
            }

            if (separatorIndex > 0)
            {
                var key = argument[..separatorIndex];
                var value = argument[(separatorIndex + 1)..];
                result[index] = ShouldRedactKey(key) || !LooksLikePath(value) && LooksSecretLike(value)
                    ? key + "=" + Redacted
                    : argument;
                continue;
            }

            result[index] = LooksSecretLike(argument) ? Redacted : argument;
            redactNext = ShouldRedactKey(argument);
        }

        return result;
    }

    public static string? RedactUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var questionIndex = value.IndexOf('?', StringComparison.Ordinal);
        if (questionIndex < 0)
        {
            return value;
        }

        var prefix = value[..(questionIndex + 1)];
        var suffix = value[(questionIndex + 1)..];
        var fragmentIndex = suffix.IndexOf('#', StringComparison.Ordinal);
        var query = fragmentIndex >= 0 ? suffix[..fragmentIndex] : suffix;
        var fragment = fragmentIndex >= 0 ? suffix[fragmentIndex..] : string.Empty;
        var parts = query.Split('&');
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            var separatorIndex = part.IndexOf('=', StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                parts[index] = ShouldRedactKey(part) ? Redacted : part;
                continue;
            }

            var key = part[..separatorIndex];
            var parameterValue = part[(separatorIndex + 1)..];
            if (ShouldRedactKey(key) || HasCredentialPrefix(parameterValue))
            {
                parts[index] = key + "=" + Redacted;
            }
        }

        return prefix + string.Join('&', parts) + fragment;
    }

    /// <summary>
    /// Puts the reference back in the place of each value a server was given, in what a failure says: an address, an argument or
    /// a header that a secret or a variable is part of is then quoted as its file writes it (<c>${secret:NAME}</c>), never with
    /// the value, wherever the value is in it: the path or the query of an address, as it is or percent-encoded, whole or in
    /// part (an address writes the space of a path as <c>%20</c> and leaves its <c>/</c>).
    /// </summary>
    /// <param name="text">What the failure says.</param>
    /// <param name="given">The references that were read, by their key (<c>NAME</c>, <c>secret:NAME</c>, <c>var:NAME</c>), with the value each gave.</param>
    /// <returns>The text without the values. A value shorter than the masking of the host hides stays: replacing it would rewrite ordinary words.</returns>
    public static string RestoreReferences(string text, IEnumerable<KeyValuePair<string, string?>> given)
    {
        ArgumentNullException.ThrowIfNull(given);
        if (string.IsNullOrEmpty(text)) return text;
        // The longest first: a value that holds another one is replaced whole.
        foreach (var (key, value) in given.Where(static pair => pair.Value is { Length: >= CodeAlta.Agent.Runtime.AgentSecretMasker.MinimumLength })
                     .OrderByDescending(static pair => pair.Value!.Length))
        {
            text = ReplaceEncoded(text, value!, "${" + key + "}");
        }

        return text;
    }

    // Replaces a value wherever it is written with each of its characters as it is or percent-encoded (a space also as '+').
    private static string ReplaceEncoded(string text, string value, string reference)
    {
        var encoded = new string[value.Length];
        for (var index = 0; index < value.Length; index++)
        {
            // A surrogate pair is encoded as one character: its second half has nothing of its own.
            encoded[index] = char.IsHighSurrogate(value[index]) && index + 1 < value.Length ? Uri.EscapeDataString(value.Substring(index, 2))
                : char.IsSurrogate(value[index]) ? string.Empty
                : Uri.EscapeDataString(value[index].ToString());
        }

        System.Text.StringBuilder? result = null;
        var copied = 0;
        for (var start = 0; start < text.Length;)
        {
            var end = MatchEnd(text, start);
            if (end < 0)
            {
                start++;
                continue;
            }

            (result ??= new System.Text.StringBuilder(text.Length)).Append(text, copied, start - copied).Append(reference);
            start = copied = end;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();

        int MatchEnd(string candidate, int position)
        {
            for (var index = 0; index < value.Length; index++)
            {
                if (char.IsHighSurrogate(value[index]) && index + 1 < value.Length)
                {
                    if (position + 1 < candidate.Length && candidate[position] == value[index] && candidate[position + 1] == value[index + 1]) position += 2;
                    else if (StartsWith(candidate, position, encoded[index])) position += encoded[index].Length;
                    else return -1;
                    index++;
                }
                else if (position < candidate.Length && (candidate[position] == value[index] || value[index] == ' ' && candidate[position] == '+')) position++;
                else if (encoded[index].Length > 1 && StartsWith(candidate, position, encoded[index])) position += encoded[index].Length;
                else return -1;
            }

            return position;
        }

        static bool StartsWith(string candidate, int position, string part)
            => part.Length > 0 && candidate.AsSpan(position).StartsWith(part, StringComparison.OrdinalIgnoreCase);
    }

    public static string RedactValue(string? key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return ShouldRedactKey(key) || HasCredentialPrefix(value) ? Redacted : value;
    }

    private static bool ShouldRedactKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (var word in SecretWords)
        {
            if (key.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksSecretLike(string value)
    {
        var trimmed = value.Trim();
        return HasCredentialPrefix(trimmed) ||
               trimmed.Length >= 32 && trimmed.Any(char.IsDigit) && trimmed.Any(char.IsLetter);
    }

    // A path from a root (/, a drive, a UNC share), the home (~) or the current folder (./, ../), whose
    // segments read as names: a token that starts with a slash has a segment of letters and digits only.
    private static bool LooksLikePath(string value)
    {
        var trimmed = value.Trim();
        int start;
        if (trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] is '\\' or '/') start = 3;
        else if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) start = 2;
        else if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith(@"~\", StringComparison.Ordinal)
            || trimmed.StartsWith("./", StringComparison.Ordinal) || trimmed.StartsWith(@".\", StringComparison.Ordinal)) start = 2;
        else if (trimmed.StartsWith("../", StringComparison.Ordinal) || trimmed.StartsWith(@"..\", StringComparison.Ordinal)) start = 3;
        else if (trimmed.StartsWith('/')) start = 1;
        else return false;

        var segments = trimmed[start..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && !segments.Any(LooksLikeToken);
    }

    private static bool LooksLikeToken(string segment)
        => segment.Length >= 24 && segment.All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '=')
           && segment.Any(char.IsAsciiDigit) && segment.Any(char.IsAsciiLetter);

    private static bool HasCredentialPrefix(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase);
    }
}
