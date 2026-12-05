using System.Text;
using System.Text.Json;

namespace CodeAlta.Artifacts;

/// <summary>A cataloged local font file in an artifact's <c>assets/catalog.json</c>.</summary>
/// <param name="Path">Artifact-relative path (e.g. <c>assets/fonts/inter-latin-400-normal.woff2</c>).</param>
/// <param name="Family">CSS <c>font-family</c> name (e.g. <c>Inter</c>).</param>
/// <param name="Weight">CSS <c>font-weight</c> descriptor (e.g. <c>400</c> or <c>100 900</c>).</param>
/// <param name="Style">CSS <c>font-style</c> descriptor (<c>normal</c> or <c>italic</c>).</param>
/// <param name="Rights">Redistribution rights (<c>redistributable</c>, <c>internal-only</c>, or <c>unknown</c>).</param>
/// <param name="License">Optional SPDX or human-readable license identifier (e.g. <c>OFL-1.1</c>).</param>
/// <param name="Source">Optional provenance identifier (e.g. <c>fontsource:inter</c>).</param>
public sealed record ArtifactFontAssetEntry(
    string Path,
    string Family,
    string Weight,
    string Style,
    string Rights,
    string? License = null,
    string? Source = null);

/// <summary>
/// Shared, AOT-safe helpers for reading local font entries from any artifact's <c>assets/catalog.json</c>,
/// validating font file signatures, formatting CSS font stacks, and emitting local <c>@font-face</c> rules.
/// </summary>
public static class ArtifactFontCss
{
    private const long MaximumCatalogBytes = 4L * 1024 * 1024;

    /// <summary>Returns true when <paramref name="extension"/> is a supported local web font extension.</summary>
    public static bool IsSupportedFontExtension(string? extension)
        => extension is not null && extension.ToLowerInvariant() is ".woff2" or ".woff" or ".ttf" or ".otf";

    /// <summary>Validates that <paramref name="bytes"/> start with the expected magic header for <paramref name="extension"/>.</summary>
    public static bool IsValidFontFileBytes(string extension, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4) return false;
        return extension.ToLowerInvariant() switch
        {
            ".woff2" => bytes[0] == (byte)'w' && bytes[1] == (byte)'O' && bytes[2] == (byte)'F' && bytes[3] == (byte)'2',
            ".woff" => bytes[0] == (byte)'w' && bytes[1] == (byte)'O' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F',
            ".ttf" => (bytes[0] == 0x00 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                || (bytes[0] == (byte)'t' && bytes[1] == (byte)'r' && bytes[2] == (byte)'u' && bytes[3] == (byte)'e'),
            ".otf" => bytes[0] == (byte)'O' && bytes[1] == (byte)'T' && bytes[2] == (byte)'T' && bytes[3] == (byte)'O',
            _ => false,
        };
    }

    /// <summary>Returns the CSS <c>format(...)</c> token for a font file path.</summary>
    public static string CssFormatForPath(string path)
        => path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ? "woff2"
            : path.EndsWith(".woff", StringComparison.OrdinalIgnoreCase) ? "woff"
            : path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ? "opentype"
            : "truetype";

    /// <summary>Builds a clean, portable CSS <c>font-family</c> stack for <paramref name="family"/> and its category.</summary>
    public static string BuildFontStack(string family, string? category = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        var clean = SanitizeCssFamily(family);
        if (string.IsNullOrEmpty(clean)) clean = "sans-serif";
        var quoted = NeedsQuotes(clean) ? $"'{clean}'" : clean;
        return (category ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "serif" => $"{quoted}, Georgia, 'Times New Roman', serif",
            "monospace" or "mono" => $"{quoted}, 'Cascadia Code', ui-monospace, monospace",
            "handwriting" => $"{quoted}, cursive, sans-serif",
            "display" => $"{quoted}, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif",
            _ => $"{quoted}, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif",
        };
    }

    /// <summary>Reads all valid font entries from an artifact's <c>assets/catalog.json</c> (returns empty when absent or unreadable).</summary>
    public static IReadOnlyList<ArtifactFontAssetEntry> ReadCatalogFonts(string artifactFolder)
    {
        if (string.IsNullOrWhiteSpace(artifactFolder)) return [];
        try
        {
            var fullFolder = Path.GetFullPath(artifactFolder);
            var catalogPath = ArtifactPath.Combine(fullFolder, "assets/catalog.json");
            if (!IsLinkFreeExistingFile(fullFolder, catalogPath, out var info) || info.Length is 0 or > MaximumCatalogBytes)
                return [];

            using var doc = JsonDocument.Parse(File.ReadAllBytes(catalogPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("assets", out var assets)
                || assets.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<ArtifactFontAssetEntry>();
            foreach (var item in assets.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var kind = TryGetString(item, "kind");
                if (!string.Equals(kind, "font", StringComparison.OrdinalIgnoreCase)) continue;
                var path = TryGetString(item, "path");
                if (string.IsNullOrWhiteSpace(path)
                    || !ArtifactPath.IsSafe(path)
                    || ArtifactPath.ForbiddenReason(path) is not null
                    || !IsSupportedFontExtension(Path.GetExtension(path)))
                {
                    continue;
                }

                var family = TryGetString(item, "family");
                if (string.IsNullOrWhiteSpace(family))
                    family = Path.GetFileNameWithoutExtension(path);
                var weight = SanitizeCssWeight(TryGetString(item, "weight"));
                var style = string.Equals(TryGetString(item, "style"), "italic", StringComparison.OrdinalIgnoreCase) ? "italic" : "normal";
                var rights = TryGetString(item, "rights") ?? "unknown";
                var license = TryGetString(item, "license");
                var source = TryGetString(item, "source");

                result.Add(new ArtifactFontAssetEntry(path, family.Trim(), weight, style, rights, license, source));
            }

            result.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Returns distinct sorted font family names cataloged in <c>assets/catalog.json</c>.</summary>
    public static IReadOnlyList<string> ListFontFamilies(string artifactFolder)
    {
        var fonts = ReadCatalogFonts(artifactFolder);
        if (fonts.Count == 0) return [];
        return fonts
            .Select(static f => f.Family)
            .Where(static f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Emits local <c>@font-face</c> CSS declarations for every cataloged font in <c>assets/catalog.json</c>
    /// whose file exists safely inside <paramref name="artifactFolder"/>.
    /// </summary>
    public static string EmitFontFaces(string artifactFolder, string assetUrlPrefix = "", bool redistributableOnly = false)
    {
        var fonts = ReadCatalogFonts(artifactFolder);
        if (fonts.Count == 0) return string.Empty;

        var fullFolder = Path.GetFullPath(artifactFolder);
        var sb = new StringBuilder();
        foreach (var font in fonts)
        {
            if (redistributableOnly && !string.Equals(font.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
                continue;

            var fullPath = ArtifactPath.Combine(fullFolder, font.Path);
            if (!IsLinkFreeExistingFile(fullFolder, fullPath, out _))
                continue;

            var format = CssFormatForPath(font.Path);
            sb.Append("@font-face {\n");
            sb.Append("  font-family: \"").Append(EscapeCssString(font.Family)).Append("\";\n");
            sb.Append("  src: url(\"").Append(EscapeCssString(assetUrlPrefix + font.Path)).Append("\") format(\"").Append(format).Append("\");\n");
            sb.Append("  font-weight: ").Append(font.Weight).Append(";\n");
            sb.Append("  font-style: ").Append(font.Style).Append(";\n");
            sb.Append("  font-display: swap;\n");
            sb.Append("}\n\n");
        }

        return sb.ToString();
    }

    private static bool IsLinkFreeExistingFile(string rootFolder, string candidatePath, out FileInfo info)
    {
        info = new FileInfo(candidatePath);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootFolder));
        var dir = info.Directory;
        while (dir is not null)
        {
            var dirFull = Path.TrimEndingDirectorySeparator(dir.FullName);
            if (string.Equals(dirFull, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            if (dir.LinkTarget is not null || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            dir = dir.Parent;
        }

        return false;
    }

    private static string? TryGetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static string SanitizeCssFamily(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (char.IsControl(ch) || ch is ';' or '{' or '}' or '"' or '\'' or '\\' or '<' or '>')
                continue;
            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    private static bool NeedsQuotes(string family)
    {
        foreach (var ch in family)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-'))
                return true;
        }

        return family.Length == 0 || char.IsAsciiDigit(family[0]);
    }

    private static string SanitizeCssWeight(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "400";
        var parts = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && int.TryParse(parts[0], out var single) && single is >= 1 and <= 1000)
            return single.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (parts.Length == 2 && int.TryParse(parts[0], out var min) && int.TryParse(parts[1], out var max)
            && min is >= 1 and <= 1000 && max is >= 1 and <= 1000 && min <= max)
            return $"{min} {max}";
        return "400";
    }

    private static string EscapeCssString(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("<", "\\3c ", StringComparison.Ordinal)
                .Replace(">", "\\3e ", StringComparison.Ordinal)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal);
}
