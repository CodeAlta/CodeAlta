using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Validates optional <c>design.deck-theme/v1</c> projections mounted under <c>inputs/theme/</c> per mode
/// (<c>light</c> and <c>dark</c>), resolves bound theme palettes for PPTX, sanitizes legacy <c>slides.css</c>
/// declarations, and implements affirmative-rights <c>detach-theme-keeping-look</c> snapshotting.
/// </summary>
public static partial class SlidesThemeBinding
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Validates resolved paint/color and font tokens in <c>inputs/theme/tokens.json</c> per mode so invalid or
    /// wrong-type tokens from legacy pins emit clear diagnostics rather than silently triggering CSS IACVT.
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
                    if (tokProp.Name.StartsWith("color.", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = tokProp.Value.ValueKind == JsonValueKind.String ? tokProp.Value.GetString() : null;
                        if (!IsSafeColorPaintValue(raw))
                        {
                            diagnostics.Add(new ArtifactProblem(
                                "slides.invalidThemeToken",
                                $"Bound theme token `{tokProp.Name}` in mode `{modeProp.Name}` has invalid paint value `{raw ?? "(null)"}`.",
                                "inputs/theme/tokens.json"));
                        }
                    }
                    else if (tokProp.Name.StartsWith("font.", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = tokProp.Value.ValueKind == JsonValueKind.String ? tokProp.Value.GetString() : null;
                        if (string.IsNullOrWhiteSpace(raw) || raw.Contains(';') || raw.Contains('{') || raw.Contains('}'))
                        {
                            diagnostics.Add(new ArtifactProblem(
                                "slides.invalidThemeToken",
                                $"Bound theme font token `{tokProp.Name}` in mode `{modeProp.Name}` has invalid value `{raw ?? "(null)"}`.",
                                "inputs/theme/tokens.json"));
                        }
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
    /// Filters out invalid <c>--ds-chart-*</c> and <c>--ds-slide-*</c> color declarations from a bound or legacy
    /// <c>inputs/theme/slides.css</c> so unresolved dotted token paths or malformed color literals never cause IACVT.
    /// </summary>
    public static string SanitizeBoundSlidesCss(string rawCss, IList<ArtifactProblem> diagnostics)
    {
        if (string.IsNullOrEmpty(rawCss)) return rawCss;
        var lines = rawCss.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(rawCss.Length);
        foreach (var line in lines)
        {
            var m = SlideOrChartColorDeclRegex().Match(line);
            if (m.Success)
            {
                var prop = m.Groups[1].Value;
                var val = m.Groups[2].Value.Trim();
                var isVar = CssVarDeclRegex().IsMatch(val);
                if (!isVar && !IsSafeColorPaintValue(val))
                {
                    diagnostics.Add(new ArtifactProblem(
                        "slides.invalidThemeCssDeclaration",
                        $"Omitted invalid bound theme declaration `{prop}: {val}` from `inputs/theme/slides.css`.",
                        "inputs/theme/slides.css"));
                    continue;
                }
            }

            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Resolves the effective CSS font stacks (Display, Body, Mono) matching render precedence:
    /// deck frontmatter <c>fonts:</c> override → bound design system (<c>inputs/theme/tokens.json</c>) → standalone theme.
    /// </summary>
    public static (string Display, string Body, string Mono) ResolveEffectiveFonts(
        string artifactFolder,
        SlideThemeDefinition fallback,
        string mode,
        DeckFonts? deckFonts = null)
    {
        var display = fallback.FontDisplay;
        var body = fallback.FontBody;
        var mono = fallback.FontMono;

        if (SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/tokens.json", out var tokensPath) && File.Exists(tokensPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(tokensPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    JsonElement modeObj = default;
                    if (doc.RootElement.TryGetProperty(mode, out var direct) && direct.ValueKind == JsonValueKind.Object)
                        modeObj = direct;
                    else if (doc.RootElement.TryGetProperty("light", out var lightObj) && lightObj.ValueKind == JsonValueKind.Object)
                        modeObj = lightObj;
                    else
                    {
                        foreach (var p in doc.RootElement.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.Object) { modeObj = p.Value; break; }
                        }
                    }

                    if (modeObj.ValueKind == JsonValueKind.Object)
                    {
                        display = TryReadFontStack(modeObj, ["font.display", "font.heading", "typography.display"]) ?? display;
                        body = TryReadFontStack(modeObj, ["font.body", "font.sans", "typography.body"]) ?? body;
                        mono = TryReadFontStack(modeObj, ["font.mono", "font.code", "typography.code"]) ?? mono;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(deckFonts?.Display)) display = deckFonts.Display;
        if (!string.IsNullOrWhiteSpace(deckFonts?.Body)) body = deckFonts.Body;
        if (!string.IsNullOrWhiteSpace(deckFonts?.Mono)) mono = deckFonts.Mono;
        return (display, body, mono);
    }

    private static string? TryReadFontStack(JsonElement modeObj, ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (modeObj.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var raw = val.GetString()?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;
                // Handle composite CSS font shorthand (e.g. "700 44px/1.1 \"Newsreader\", serif") by extracting the family list.
                var slash = raw.IndexOf('/', StringComparison.Ordinal);
                if (slash > 0)
                {
                    var spaceAfterSlash = raw.IndexOf(' ', slash);
                    if (spaceAfterSlash > slash && spaceAfterSlash + 1 < raw.Length)
                        return raw[(spaceAfterSlash + 1)..].Trim();
                }

                return raw;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a PowerPoint <see cref="SlidesPptxThemePalette"/> from a bound <c>inputs/theme/tokens.json</c>
    /// (falling back to the standalone <see cref="SlideThemeDefinition"/>) so PPTX masters/themes match the bound look.
    /// </summary>
    public static SlidesPptxThemePalette ResolvePptxThemePalette(string artifactFolder, SlideThemeDefinition fallback, string mode, DeckFonts? deckFonts = null)
    {
        var dark = string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase);
        var palette = fallback.PaletteFor(mode);
        var bg = NormalizeHex6(palette.Surface) ?? (dark ? "0F172A" : "FFFFFF");
        var surfaceAlt = NormalizeHex6(palette.SurfaceAlt) ?? (dark ? "1E293B" : "F1F5F9");
        var ink = NormalizeHex6(palette.Ink) ?? (dark ? "F8FAFC" : "0F172A");
        var inkMuted = NormalizeHex6(palette.InkMuted) ?? (dark ? "94A3B8" : "475569");
        var accent = NormalizeHex6(palette.Accent) ?? "38BDF8";
        var border = NormalizeHex6(palette.Border) ?? (dark ? "334155" : "CBD5E1");
        var majorFont = FirstFontFamily(fallback.FontDisplay) ?? "Segoe UI";
        var minorFont = FirstFontFamily(fallback.FontBody) ?? "Segoe UI";

        if (SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/tokens.json", out var tokensPath) && File.Exists(tokensPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(tokensPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    JsonElement modeObj = default;
                    if (doc.RootElement.TryGetProperty(mode, out var direct) && direct.ValueKind == JsonValueKind.Object)
                        modeObj = direct;
                    else if (doc.RootElement.TryGetProperty("light", out var lightObj) && lightObj.ValueKind == JsonValueKind.Object)
                        modeObj = lightObj;
                    else
                    {
                        foreach (var p in doc.RootElement.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.Object) { modeObj = p.Value; break; }
                        }
                    }

                    if (modeObj.ValueKind == JsonValueKind.Object)
                    {
                        bg = TryReadHex(modeObj, ["color.surface", "color.bg", "color.background"]) ?? bg;
                        surfaceAlt = TryReadHex(modeObj, ["color.surface-alt", "color.surfaceAlt", "color.panel"]) ?? surfaceAlt;
                        ink = TryReadHex(modeObj, ["color.ink", "color.text", "color.foreground"]) ?? ink;
                        inkMuted = TryReadHex(modeObj, ["color.ink-muted", "color.muted", "color.text-muted"]) ?? inkMuted;
                        accent = TryReadHex(modeObj, ["color.accent", "color.primary", "color.brand"]) ?? accent;
                        border = TryReadHex(modeObj, ["color.border", "color.line"]) ?? border;
                        majorFont = TryReadFont(modeObj, ["font.display", "typography.display", "font.heading"]) ?? majorFont;
                        minorFont = TryReadFont(modeObj, ["font.body", "font.sans", "typography.body"]) ?? minorFont;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(deckFonts?.Display) && FirstFontFamily(deckFonts.Display) is { } df)
            majorFont = df;
        if (!string.IsNullOrWhiteSpace(deckFonts?.Body) && FirstFontFamily(deckFonts.Body) is { } bf)
            minorFont = bf;

        return new SlidesPptxThemePalette(
            Name: fallback.DisplayName,
            Dark1: dark ? bg : ink,
            Light1: dark ? ink : bg,
            Dark2: dark ? surfaceAlt : inkMuted,
            Light2: dark ? inkMuted : surfaceAlt,
            Accent1: accent,
            Accent2: "34D399",
            Accent3: "FBBF24",
            Accent4: "A78BFA",
            Accent5: "FB7185",
            Accent6: "94A3B8",
            Hyperlink: accent,
            FollowedHyperlink: "A78BFA",
            HeadingFont: majorFont,
            BodyFont: minorFont,
            IsDark: dark);
    }

    /// <summary>
    /// Copies redistributable styles and referenced CSS <c>url(...)</c> assets from <c>inputs/theme/</c> into
    /// <c>deck.css</c> and <c>assets/theme/</c> BEFORE detaching the <c>theme</c> slot. Only assets with an
    /// affirmative <c>rights: "redistributable"</c> grant in <c>inputs/theme/assets/catalog.json</c> are copied;
    /// any non-redistributable, missing-rights, or unknown-rights asset reference is omitted with a warning.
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
        if (hasSlides) combinedCss.Append(SanitizeBoundSlidesCss(File.ReadAllText(slidesCssPath, Encoding.UTF8), warnings)).Append('\n');

        var cssText = combinedCss.ToString();
        var copiedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Rewrite exact CSS `url(...)` references to `assets/...`: require affirmative `redistributable` rights!
        cssText = CssUrlReferenceRegex().Replace(cssText, match =>
        {
            var rawUrl = match.Groups[1].Value.Trim().Trim('\'', '"');
            var norm = rawUrl.Replace('\\', '/');
            while (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm[2..];
            while (norm.StartsWith("../", StringComparison.Ordinal)) norm = norm[3..];
            if (!norm.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                return match.Value;

            if (!rightsMap.TryGetValue(norm, out var rights)
                || !string.Equals(rights, "redistributable", StringComparison.OrdinalIgnoreCase))
            {
                var reason = string.IsNullOrWhiteSpace(rights) ? "missing/unrecognized rights" : $"rights: {rights}";
                warnings.Add(new ArtifactProblem(
                    "slides.nonRedistributableThemeAsset",
                    $"Omitted theme asset `{norm}` ({reason}; requires affirmative `redistributable` grant) while detaching theme.",
                    "inputs/theme/assets/catalog.json"));
                return "none";
            }

            if (!ArtifactPath.IsSafe(norm)
                || !SlidesMarkdownParser.IsLinkFreeRelativePath(artifactFolder, "inputs/theme/" + norm, out var safeSrc)
                || !File.Exists(safeSrc))
            {
                warnings.Add(new ArtifactProblem(
                    "slides.missingThemeAsset",
                    $"Omitted missing or unsafe theme asset `{norm}` while detaching theme.",
                    "inputs/theme/tokens.css"));
                return "none";
            }

            var destRel = "assets/theme/" + norm["assets/".Length..];
            if (!ArtifactPath.IsSafe(destRel))
                return "none";

            if (copiedSet.Add(destRel))
            {
                var destFull = ArtifactPath.Combine(artifactFolder, destRel);
                var dir = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(safeSrc, destFull, overwrite: true);
                copiedAssets.Add(destRel);
                changed.Add(destRel);
            }

            return $"url(\"{destRel}\")";
        });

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
                        map[path.Replace('\\', '/')] = rights;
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
        if (s.Contains(';') || s.Contains('{') || s.Contains('}') || s.Contains("/*", StringComparison.Ordinal))
            return false;
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            return (hex.Length is 3 or 4 or 6 or 8) && hex.All(Uri.IsHexDigit);
        }

        var lower = s.ToLowerInvariant();
        if (lower is "transparent" or "currentcolor" or "black" or "white") return true;
        return CssRgbColorRegex().IsMatch(s) || CssHslOrOklchColorRegex().IsMatch(s);
    }

    private static string? TryReadHex(JsonElement modeObj, string[] paths)
    {
        foreach (var path in paths)
        {
            if (modeObj.TryGetProperty(path, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var hex = NormalizeHex6(el.GetString());
                if (hex is not null) return hex;
            }
        }
        return null;
    }

    private static string? TryReadFont(JsonElement modeObj, string[] paths)
    {
        foreach (var path in paths)
        {
            if (modeObj.TryGetProperty(path, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var f = FirstFontFamily(el.GetString());
                if (f is not null) return f;
            }
        }
        return null;
    }

    private static string? NormalizeHex6(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (!s.StartsWith('#')) return null;
        var hex = s[1..];
        if (hex.Length == 3 && hex.All(Uri.IsHexDigit))
            return $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}".ToUpperInvariant();
        if (hex.Length >= 6 && hex[..6].All(Uri.IsHexDigit))
            return hex[..6].ToUpperInvariant();
        return null;
    }

    private static string? FirstFontFamily(string? stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return null;
        var first = stack.Split(',')[0].Trim().Trim('\'', '"');
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }

    [GeneratedRegex(@"^\s*(--ds-(?:chart-\d+|slide-(?:surface|surface-alt|ink|ink-muted|accent|on-accent|border)))\s*:\s*([^;]+);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlideOrChartColorDeclRegex();

    [GeneratedRegex(@"^var\(\s*--[a-zA-Z0-9_-]+(?:\s*,\s*[^()]+)?\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex CssVarDeclRegex();

    [GeneratedRegex(@"url\(\s*([^)]+?)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrlReferenceRegex();

    [GeneratedRegex(@"^rgba?\(\s*(?:\d+(?:\.\d+)?%?)(?:\s*,\s*|\s+)(?:\d+(?:\.\d+)?%?)(?:\s*,\s*|\s+)(?:\d+(?:\.\d+)?%?)(?:\s*(?:,|/)\s*(?:\d*(?:\.\d+)?%?))?\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssRgbColorRegex();

    [GeneratedRegex(@"^(?:hsla?|oklch|oklab|lch|lab)\(\s*[0-9.%\sdegturnrad,/\-+]+\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssHslOrOklchColorRegex();
}
