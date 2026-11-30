namespace CodeAlta.Catalog;

/// <summary>The session kinds an agent prompt can be selected for.</summary>
public static class PromptTargets
{
    /// <summary>The kind of a session created without an explicit kind.</summary>
    public const string Session = "session";

    /// <summary>Normalizes a session kind for storage or comparison.</summary>
    public static string Normalize(string? kind) => string.IsNullOrWhiteSpace(kind) ? Session : kind.Trim().ToLowerInvariant();

    /// <summary>Whether the target is a wildcard or slash-separated identifiers.</summary>
    public static bool IsValid(string? target) => target == "*" || target is { Length: > 0 } &&
        target.Split('/').All(static segment => segment.Length > 0 && segment.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.'));

    /// <summary>Whether any target matches this kind or one of its ancestors.</summary>
    public static bool Match(IReadOnlyList<string> targets, string? kind)
    {
        var normalized = Normalize(kind);
        return targets.Any(target => target == "*" || string.Equals(normalized, target, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase));
    }
}
