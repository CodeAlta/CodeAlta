using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Reads and synchronizes <c>DESIGN.md</c>: keeps a generated YAML front-matter summary in sync with canonical DTCG
/// tokens while preserving human/agent prose below <c>---</c> verbatim, and parses imported <c>DESIGN.md</c> documents
/// (both YAML front-matter and 9-section prose Markdown) as untrusted data with explicit provenance.
/// </summary>
public static partial class DesignSystemMarkdown
{
    /// <summary>Filename of the human- and agent-readable design brief at the root of a design-system artifact.</summary>
    public const string FileName = "DESIGN.md";

    /// <summary>Parsed token candidates extracted from an imported <c>DESIGN.md</c> file.</summary>
    /// <param name="Title">Optional extracted system title.</param>
    /// <param name="Colors">Extracted semantic color roles (dot path -> hex string).</param>
    /// <param name="Fonts">Extracted font families (dot path -> font family string).</param>
    /// <param name="Radii">Extracted radius tokens (dot path -> CSS dimension).</param>
    /// <param name="ProseBody">The Markdown body text without YAML front matter.</param>
    public sealed record ImportedDesignMarkdown(
        string? Title,
        IReadOnlyDictionary<string, string> Colors,
        IReadOnlyDictionary<string, string> Fonts,
        IReadOnlyDictionary<string, string> Radii,
        string ProseBody);

    /// <summary>
    /// Builds a deterministic YAML front-matter block summarizing the canonical resolved tokens of
    /// <paramref name="model"/> and splices it onto <paramref name="existingContent"/> while leaving every character
    /// of the prose body below <c>---</c> untouched.
    /// </summary>
    public static string SyncFrontMatter(string title, DesignSystemResolvedModel model, string? existingContent)
    {
        var body = StripFrontMatter(existingContent ?? string.Empty);
        var defaultTokens = model.ByMode.TryGetValue(model.DefaultMode, out var def) ? def : new Dictionary<string, ResolvedDesignToken>();
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("schema: codealta-design-system/v1\n");
        sb.Append("title: ").Append(YamlScalar(title)).Append('\n');
        sb.Append("defaultMode: ").Append(model.DefaultMode).Append('\n');
        sb.Append("modes: [").Append(string.Join(", ", model.Modes)).Append("]\n");

        var keyColors = defaultTokens.Values
            .Where(static t => t.Type == "color" && t.Path.StartsWith("color.", StringComparison.Ordinal))
            .OrderBy(static t => t.Path, StringComparer.Ordinal)
            .Take(16)
            .ToArray();
        if (keyColors.Length > 0)
        {
            sb.Append("colors:\n");
            foreach (var c in keyColors)
            {
                sb.Append("  ").Append(c.Path["color.".Length..]).Append(": ").Append(YamlScalar(c.CssValue)).Append('\n');
            }
        }

        var keyFonts = defaultTokens.Values
            .Where(static t => t.Type == "fontFamily")
            .OrderBy(static t => t.Path, StringComparer.Ordinal)
            .Take(6)
            .ToArray();
        if (keyFonts.Length > 0)
        {
            sb.Append("fonts:\n");
            foreach (var f in keyFonts)
            {
                var shortName = f.Path.Contains('.') ? f.Path[(f.Path.LastIndexOf('.') + 1)..] : f.Path;
                sb.Append("  ").Append(shortName).Append(": ").Append(YamlScalar(f.CssValue)).Append('\n');
            }
        }

        sb.Append("---\n");
        if (!string.IsNullOrEmpty(body))
        {
            if (!body.StartsWith('\n')) sb.Append('\n');
            sb.Append(body);
            if (!body.EndsWith('\n')) sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Returns the Markdown body with any leading YAML front-matter block removed, normalizing CRLF to LF.</summary>
    public static string StripFrontMatter(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal)) return normalized;
        var close = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (close >= 0) return normalized[(close + 5)..].TrimStart('\n');
        if (normalized.EndsWith("\n---", StringComparison.Ordinal)) return string.Empty;
        return normalized;
    }

    /// <summary>
    /// Parses an imported <c>DESIGN.md</c> file (YAML front matter and/or prose sections with inline hex codes and
    /// font names) as pure untrusted data.
    /// </summary>
    public static ImportedDesignMarkdown ParseImport(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        var fonts = new Dictionary<string, string>(StringComparer.Ordinal);
        var radii = new Dictionary<string, string>(StringComparer.Ordinal);
        string? title = null;

        // 1. Parse optional YAML front matter.
        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var close = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (close > 4)
            {
                var yaml = normalized[4..close];
                string? currentSection = null;
                foreach (var rawLine in yaml.Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#')) continue;
                    var indent = rawLine.Length - rawLine.TrimStart().Length;
                    var trimmed = rawLine.Trim();
                    var colon = trimmed.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = trimmed[..colon].Trim();
                    var val = UnquoteYaml(trimmed[(colon + 1)..].Trim());
                    if (indent == 0)
                    {
                        if (string.IsNullOrEmpty(val))
                        {
                            currentSection = key.ToLowerInvariant();
                        }
                        else
                        {
                            currentSection = null;
                            if (key.Equals("title", StringComparison.OrdinalIgnoreCase) || key.Equals("name", StringComparison.OrdinalIgnoreCase))
                                title = val;
                        }
                    }
                    else if (currentSection is not null && !string.IsNullOrEmpty(val))
                    {
                        var slug = ToSlug(key);
                        if (string.IsNullOrEmpty(slug)) continue;
                        if (currentSection is "colors" or "palette" && DesignSystemAuditor.TryParseColor(val, out _))
                            colors[$"color.{slug}"] = val;
                        else if (currentSection is "fonts" or "typography")
                            fonts[$"font.{slug}"] = val;
                        else if (currentSection is "radius" or "radii")
                            radii[$"radius.{slug}"] = val;
                    }
                }
            }
        }

        var body = StripFrontMatter(normalized);

        // 2. Extract title from first H1 if not in front matter.
        if (string.IsNullOrWhiteSpace(title))
        {
            var h1 = H1Regex().Match(body);
            if (h1.Success) title = h1.Groups[1].Value.Trim();
        }

        // 3. Extract prose palette mentions (e.g. "- **Accent**: `#C93822`" or "Surface (#FAF8F4)").
        foreach (Match match in ProseColorRegex().Matches(body))
        {
            var label = match.Groups[1].Value.Trim().ToLowerInvariant();
            var hex = match.Groups[2].Value.Trim();
            var mapped = MapSemanticColorRole(label);
            if (mapped is not null && !colors.ContainsKey(mapped))
                colors[mapped] = hex;
        }

        // 4. Extract font mentions (e.g. "Display font: Newsreader", "Body: Inter").
        foreach (Match match in ProseFontRegex().Matches(body))
        {
            var role = match.Groups[1].Value.Trim().ToLowerInvariant();
            var family = match.Groups[2].Value.Trim().Trim('`', '"', '\'');
            if (string.IsNullOrWhiteSpace(family) || family.Length > 80) continue;
            var key = role switch
            {
                "display" or "heading" or "headings" => "font.display",
                "mono" or "monospace" or "code" => "font.mono",
                _ => "font.body",
            };
            fonts.TryAdd(key, family);
        }

        return new ImportedDesignMarkdown(title, colors, fonts, radii, body);
    }

    private static string? MapSemanticColorRole(string label)
    {
        if (label.Contains("elevated") || label.Contains("card")) return "color.surface-elevated";
        if (label.Contains("surface") || label.Contains("background") || label.Contains("canvas") || label.Contains("paper")) return "color.surface";
        if (label.Contains("muted") || label.Contains("secondary text") || label.Contains("subtle")) return "color.ink-muted";
        if (label.Contains("ink") || label.Contains("foreground") || label.Contains("primary text") || label.Contains("text")) return "color.ink";
        if (label.Contains("on-accent") || label.Contains("on accent") || label.Contains("on primary")) return "color.on-accent";
        if (label.Contains("accent") || label.Contains("primary") || label.Contains("brand")) return "color.accent";
        if (label.Contains("secondary")) return "color.secondary";
        if (label.Contains("danger") || label.Contains("error") || label.Contains("destructive")) return "color.danger";
        if (label.Contains("success") || label.Contains("positive")) return "color.success";
        if (label.Contains("warning") || label.Contains("caution")) return "color.warning";
        if (label.Contains("border") || label.Contains("hairline") || label.Contains("divider")) return "color.border";
        return null;
    }

    private static string YamlScalar(string value)
    {
        var single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return "\"" + single.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static string UnquoteYaml(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        return value;
    }

    private static string ToSlug(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is '-' or '_' or ' ') sb.Append('-');
        }

        return sb.ToString().Trim('-');
    }

    [GeneratedRegex(@"^#\s+(.+)$", RegexOptions.Multiline)]
    private static partial Regex H1Regex();

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9 _-]{1,32})[^#\n]{0,24}(#[0-9a-fA-F]{6}\b|#[0-9a-fA-F]{3}\b)")]
    private static partial Regex ProseColorRegex();

    [GeneratedRegex(@"(?i)\b(display|heading|headings|body|sans|mono|monospace|code)\s*(?:font|typeface|family)?\s*[:\-]\s*`?([A-Za-z0-9 ,'\""\-]{2,64})`?")]
    private static partial Regex ProseFontRegex();
}
