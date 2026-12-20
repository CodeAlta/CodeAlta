using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Catalog.Scenes;

/// <summary>
/// Optional visual appearance overrides that can be attached to a space, a project (repository default or user
/// override), or a session preview. Every property is optional: <see langword="null"/> inherits from the enclosing
/// scope, whereas <see cref="SceneNone"/> (<c>"none"</c>) explicitly disables a scene inherited from a parent scope.
/// </summary>
/// <param name="Scene">Qualified scene reference, <c>"none"</c> to disable, or <see langword="null"/> to inherit.</param>
/// <param name="MatchSceneTheme">Whether to apply the selected scene's preferred theme and color scheme; <see langword="null"/> to inherit.</param>
/// <param name="Theme">Explicit theme override (<c>"dark"</c>, <c>"light"</c>, or <c>"system"</c>); <see langword="null"/> to inherit.</param>
/// <param name="Darker">Whether the dark theme uses the darker variant; <see langword="null"/> to inherit.</param>
/// <param name="ColorScheme">Explicit color scheme id (built-in id or <c>custom:&lt;id&gt;</c>); <see langword="null"/> to inherit.</param>
/// <param name="TimelineOpacity">Timeline surface opacity percentage (30–100); <see langword="null"/> to inherit or use the scene default.</param>
/// <param name="PromptOpacity">Prompt composer surface opacity percentage (45–100); <see langword="null"/> to inherit or use the scene default.</param>
public sealed record ScopedAppearance(
    string? Scene = null,
    bool? MatchSceneTheme = null,
    string? Theme = null,
    bool? Darker = null,
    string? ColorScheme = null,
    int? TimelineOpacity = null,
    int? PromptOpacity = null)
{
    /// <summary>Sentinel value that explicitly disables any scene inherited from a parent scope.</summary>
    public const string SceneNone = "none";

    /// <summary>Minimum allowed timeline surface opacity percentage.</summary>
    public const int MinimumTimelineOpacity = 30;

    /// <summary>Minimum allowed prompt composer surface opacity percentage.</summary>
    public const int MinimumPromptOpacity = 45;

    /// <summary>Maximum allowed surface opacity percentage.</summary>
    public const int MaximumOpacity = 100;

    /// <summary>Default dark-theme timeline surface opacity percentage.</summary>
    public const int DefaultDarkTimelineOpacity = 84;

    /// <summary>Default dark-theme prompt surface opacity percentage.</summary>
    public const int DefaultDarkPromptOpacity = 88;

    /// <summary>Default light-theme timeline surface opacity percentage (preserves WCAG AA muted-text contrast).</summary>
    public const int DefaultLightTimelineOpacity = 90;

    /// <summary>Default light-theme prompt surface opacity percentage.</summary>
    public const int DefaultLightPromptOpacity = 92;

    /// <summary>An empty appearance override that inherits every property.</summary>
    public static ScopedAppearance Empty { get; } = new();

    /// <summary>Gets whether no override property is set.</summary>
    public bool IsEmpty => Scene is null && MatchSceneTheme is null && Theme is null && Darker is null
        && ColorScheme is null && TimelineOpacity is null && PromptOpacity is null;

    /// <summary>Returns the first validation problem found, or <see langword="null"/> when valid.</summary>
    public string? Problem()
    {
        if (Scene is not null && !IsValidSceneValue(Scene))
            return $"'{Scene}' is not a valid scene reference or '{SceneNone}'.";
        if (Theme is not null && !IsValidTheme(Theme))
            return $"'{Theme}' is not a valid theme: use 'dark', 'light', or 'system'.";
        if (ColorScheme is not null && !IsValidColorScheme(ColorScheme))
            return $"'{ColorScheme}' is not a valid color scheme identifier.";
        if (TimelineOpacity is { } tl && tl is < MinimumTimelineOpacity or > MaximumOpacity)
            return $"Timeline opacity must be between {MinimumTimelineOpacity} and {MaximumOpacity}.";
        if (PromptOpacity is { } pr && pr is < MinimumPromptOpacity or > MaximumOpacity)
            return $"Prompt opacity must be between {MinimumPromptOpacity} and {MaximumOpacity}.";
        return null;
    }

    /// <summary>
    /// Drops any invalid values while preserving valid ones, returning <see langword="null"/> when nothing remains.
    /// </summary>
    public ScopedAppearance? Sanitized()
    {
        var scene = NormalizeSceneValue(Scene);
        var theme = NormalizeTheme(Theme);
        var scheme = NormalizeColorScheme(ColorScheme);
        int? tl = TimelineOpacity is >= MinimumTimelineOpacity and <= MaximumOpacity ? TimelineOpacity : null;
        int? pr = PromptOpacity is >= MinimumPromptOpacity and <= MaximumOpacity ? PromptOpacity : null;
        var kept = new ScopedAppearance(scene, MatchSceneTheme, theme, Darker, scheme, tl, pr);
        return kept.IsEmpty ? null : kept;
    }

    /// <summary>
    /// Combines this appearance (lower precedence) with <paramref name="overrideLayer"/> (higher precedence):
    /// each non-null property in <paramref name="overrideLayer"/> replaces the value from this instance.
    /// </summary>
    public ScopedAppearance WithOverride(ScopedAppearance? overrideLayer)
    {
        if (overrideLayer is null || overrideLayer.IsEmpty) return this;
        return new ScopedAppearance(
            overrideLayer.Scene ?? Scene,
            overrideLayer.MatchSceneTheme ?? MatchSceneTheme,
            overrideLayer.Theme ?? Theme,
            overrideLayer.Darker ?? Darker,
            overrideLayer.ColorScheme ?? ColorScheme,
            overrideLayer.TimelineOpacity ?? TimelineOpacity,
            overrideLayer.PromptOpacity ?? PromptOpacity);
    }

    /// <summary>
    /// Computes a deterministic lowercase SHA-256 hex digest of this appearance declaration for content-pinned trust
    /// approvals (for example, repository <c>.alta/config.toml</c> <c>[appearance]</c> entries).
    /// </summary>
    public string ComputeContentDigest()
    {
        var canonical = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"v1|scene={Scene ?? ""}|match={(MatchSceneTheme.HasValue ? (MatchSceneTheme.Value ? "1" : "0") : "")}|theme={Theme ?? ""}|darker={(Darker.HasValue ? (Darker.Value ? "1" : "0") : "")}|scheme={ColorScheme ?? ""}|tl={TimelineOpacity?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""}|pr={PromptOpacity?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>Gets whether <paramref name="value"/> is <c>"none"</c> or a syntactically valid scene reference.</summary>
    public static bool IsValidSceneValue(string? value) => NormalizeSceneValue(value) is not null;

    /// <summary>Normalizes a scene selection value, or returns <see langword="null"/> when invalid.</summary>
    public static string? NormalizeSceneValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (string.Equals(trimmed, SceneNone, StringComparison.OrdinalIgnoreCase)) return SceneNone;
        return SceneRef.TryParse(trimmed, out var parsed) ? parsed.Canonical : null;
    }

    /// <summary>Gets whether <paramref name="value"/> is <c>"dark"</c>, <c>"light"</c>, or <c>"system"</c>.</summary>
    public static bool IsValidTheme(string? value) => NormalizeTheme(value) is not null;

    /// <summary>Normalizes a theme choice, or returns <see langword="null"/> when invalid.</summary>
    public static string? NormalizeTheme(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "dark" => "dark",
            "light" => "light",
            "system" => "system",
            _ => null,
        };

    /// <summary>Gets whether <paramref name="value"/> is a valid built-in or <c>custom:&lt;id&gt;</c> color scheme identifier.</summary>
    public static bool IsValidColorScheme(string? value) => NormalizeColorScheme(value) is not null;

    /// <summary>Normalizes a color scheme identifier, or returns <see langword="null"/> when invalid.</summary>
    public static string? NormalizeColorScheme(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.StartsWith("custom:", StringComparison.Ordinal))
        {
            var custom = trimmed["custom:".Length..];
            return IsCustomSchemeId(custom) ? trimmed : null;
        }

        if (trimmed.Length is 0 or > 64 || !char.IsAsciiLetterLower(trimmed[0])) return null;
        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-') return null;
        }

        return trimmed;
    }

    private static bool IsCustomSchemeId(string value)
    {
        if (value.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(value[0])) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '_')) return false;
        }

        return true;
    }
}
