using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Validates optional <c>design.deck-theme/v1</c> projections mounted under <c>inputs/theme/</c> per mode
/// (<c>light</c> and <c>dark</c>) and implements rights-checked <c>detach-theme-keeping-look</c> snapshotting.
/// </summary>
public static class SlidesThemeBinding
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Validates resolved paint/color tokens in <c>inputs/theme/tokens.json</c> per mode so invalid or wrong-type
    /// tokens from legacy pins emit clear diagnostics rather than silently triggering CSS IACVT.
    /// </summary>
    public static void ValidateBoundTheme(string artifactFolder, IList<ArtifactProblem> diagnostics)
    {
        if (!SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/tokens.json", out var tokensPath) || !File.Exists(tokensPath))
            return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(tokensPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new ArtifactProblem("slides.invalidThemeToken", "`inputs/theme/tokens.json` root must be a JSON object.", "inputs/theme/tokens.json"));
                return;
            }

            foreach (var modeProp in doc.RootElement.EnumerateObject())
            {
                if (modeProp.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var tokProp in modeProp.Value.EnumerateObject())
                {
                    if (!tokProp.Name.StartsWith("color.", StringComparison.OrdinalIgnoreCase)) continue;
                    var raw = tokProp.Value.ValueKind == JsonValueKind.String ? tokProp.Value.GetString() : null;
                    if (!IsSafeColorPaintValue(raw))
                    {
                        diagnostics.Add(new ArtifactProblem(
                            "slides.invalidThemeToken",
                            $"Bound theme token `{tokProp.Name}` in mode `{modeProp.Name}` has invalid paint value `{raw ?? "(null)"}`.",
                            "inputs/theme/tokens.json"));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            diagnostics.Add(new ArtifactProblem("slides.invalidThemeToken", $"Could not parse `inputs/theme/tokens.json`: {ex.Message}", "inputs/theme/tokens.json"));
        }
    }

    /// <summary>
    /// Copies redistributable styles and referenced assets from <c>inputs/theme/</c> into <c>deck.css</c> and
    /// <c>assets/theme/</c> BEFORE detaching the <c>theme</c> slot, skipping any <c>internal-only</c> assets with warnings.
    /// </summary>
    public static (IReadOnlyList<string> ChangedFiles, IReadOnlyList<string> CopiedAssets, IReadOnlyList<ArtifactProblem> Warnings)
        SnapshotBoundThemeToDeck(string artifactFolder)
    {
        var changed = new List<string>();
        var copiedAssets = new List<string>();
        var warnings = new List<ArtifactProblem>();

        var hasTokens = SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/tokens.css", out var tokensCssPath) && File.Exists(tokensCssPath);
        var hasSlides = SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/slides.css", out var slidesCssPath) && File.Exists(slidesCssPath);
        if (!hasTokens && !hasSlides)
            return (changed, copiedAssets, warnings);

        var rightsMap = ReadAssetRights(artifactFolder, "inputs/theme/assets/catalog.json");
        var combinedCss = new StringBuilder();
        if (hasTokens) combinedCss.Append(File.ReadAllText(tokensCssPath, Encoding.UTF8)).Append('\n');
        if (hasSlides) combinedCss.Append(File.ReadAllText(slidesCssPath, Encoding.UTF8)).Append('\n');

        var cssText = combinedCss.ToString();
        // Copy any referenced redistributable assets under inputs/theme/assets/ into assets/theme/ and rewrite URLs.
        var themeAssetsDir = ArtifactPath.Combine(artifactFolder, "inputs/theme/assets");
        if (Directory.Exists(themeAssetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(themeAssetsDir, "*", SearchOption.AllDirectories))
            {
                var relFromTheme = Path.GetRelativePath(ArtifactPath.Combine(artifactFolder, "inputs/theme"), file).Replace('\\', '/');
                if (relFromTheme.Equals("assets/catalog.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!cssText.Contains(relFromTheme, StringComparison.OrdinalIgnoreCase)) continue;

                var rights = rightsMap.TryGetValue(relFromTheme, out var r) ? r : "unknown";
                if (string.Equals(rights, "internal-only", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add(new ArtifactProblem(
                        "slides.nonRedistributableThemeAsset",
                        $"Skipped non-redistributable theme asset `{relFromTheme}` (rights: internal-only) while detaching theme.",
                        "inputs/theme/assets/catalog.json"));
                    continue;
                }

                if (!SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/" + relFromTheme, out var safeSrc))
                    continue;

                var destRel = "assets/theme/" + relFromTheme["assets/".Length..];
                if (!ArtifactPath.IsSafe(destRel)) continue;
                var destFull = ArtifactPath.Combine(artifactFolder, destRel);
                var dir = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(safeSrc, destFull, overwrite: true);
                cssText = cssText.Replace(relFromTheme, destRel, StringComparison.OrdinalIgnoreCase);
                copiedAssets.Add(destRel);
                changed.Add(destRel);
            }
        }

        // Write into deck.css inside bounded markers so repeated calls are idempotent and never clobber user overrides.
        const string startMarker = "/* alta-detached-theme-start */";
        const string endMarker = "/* alta-detached-theme-end */";
        var deckCssPath = ArtifactPath.Combine(artifactFolder, "deck.css");
        var existingDeckCss = SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "deck.css", out var safeDeckCss) && File.Exists(safeDeckCss)
            ? File.ReadAllText(safeDeckCss, Encoding.UTF8)
            : string.Empty;

        var block = $"{startMarker}\n{SlideHtmlSanitizer.SanitizeStyleTagContent(cssText).Trim()}\n{endMarker}\n";
        string updatedDeckCss;
        var sIdx = existingDeckCss.IndexOf(startMarker, StringComparison.Ordinal);
        var eIdx = sIdx >= 0 ? existingDeckCss.IndexOf(endMarker, sIdx, StringComparison.Ordinal) : -1;
        if (sIdx >= 0 && eIdx > sIdx)
        {
            var after = eIdx + endMarker.Length;
            while (after < existingDeckCss.Length && (existingDeckCss[after] == '\r' || existingDeckCss[after] == '\n')) after++;
            updatedDeckCss = existingDeckCss[..sIdx] + block + existingDeckCss[after..];
        }
        else
        {
            updatedDeckCss = block + (existingDeckCss.Length > 0 ? "\n" + existingDeckCss : string.Empty);
        }

        File.WriteAllText(deckCssPath, updatedDeckCss, Utf8);
        changed.Add("deck.css");
        return (changed, copiedAssets, warnings);
    }

    private static Dictionary<string, string> ReadAssetRights(string artifactFolder, string relCatalogPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, relCatalogPath, out var full) || !File.Exists(full))
            return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(full));
            if (doc.RootElement.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var path = item.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    var rights = item.TryGetProperty("rights", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(rights))
                        map[path] = rights;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return map;
    }

    internal static bool IsSafeColorPaintValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            return (hex.Length is 3 or 4 or 6 or 8) && hex.All(Uri.IsHexDigit);
        }

        var lower = s.ToLowerInvariant();
        if (lower is "transparent" or "currentcolor" or "black" or "white") return true;
        return (lower.StartsWith("rgb(", StringComparison.Ordinal)
                || lower.StartsWith("rgba(", StringComparison.Ordinal)
                || lower.StartsWith("hsl(", StringComparison.Ordinal)
                || lower.StartsWith("hsla(", StringComparison.Ordinal)
                || lower.StartsWith("oklch(", StringComparison.Ordinal)
                || lower.StartsWith("oklab(", StringComparison.Ordinal)
                || lower.StartsWith("color(", StringComparison.Ordinal)
                || lower.StartsWith("color-mix(", StringComparison.Ordinal))
               && s.EndsWith(')');
    }
}
