using System.Globalization;
using System.Text.RegularExpressions;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Normative WCAG 2.2 AA contrast evaluator (alpha-composited sRGB relative luminance) and explicitly labeled
/// advisory APCA W3 0.0.98G-4g contrast calculator.
/// </summary>
public static partial class DesignSystemAuditor
{
    /// <summary>An sRGB color with components normalized to <c>[0, 1]</c>.</summary>
    public readonly record struct RgbaColor(double R, double G, double B, double A = 1.0);

    // Standard semantic role pairs checked automatically in every mode when both tokens exist.
    private static readonly (string Fg, string Bg, string Role)[] DefaultPairs =
    [
        ("color.ink", "color.surface", "normal-text"),
        ("color.ink-muted", "color.surface", "normal-text"),
        ("color.ink", "color.surface-elevated", "normal-text"),
        ("color.on-accent", "color.accent", "normal-text"),
        ("color.on-danger", "color.danger", "normal-text"),
        ("color.accent", "color.surface", "ui"),
        ("color.danger", "color.surface", "ui"),
        ("color.border-strong", "color.surface", "ui"),
    ];

    /// <summary>Parses a CSS color string (<c>#rgb</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>rgb()</c>, <c>rgba()</c>, <c>hsl()</c>, <c>oklch()</c>) into sRGB.</summary>
    public static bool TryParseColor(string? text, out RgbaColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();

        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            if (hex.Length == 3 && TryHexByte(hex[0], hex[0], out var r3) && TryHexByte(hex[1], hex[1], out var g3) && TryHexByte(hex[2], hex[2], out var b3))
            {
                color = new(r3 / 255.0, g3 / 255.0, b3 / 255.0, 1.0);
                return true;
            }

            if (hex.Length == 4 && TryHexByte(hex[0], hex[0], out var r4) && TryHexByte(hex[1], hex[1], out var g4) && TryHexByte(hex[2], hex[2], out var b4) && TryHexByte(hex[3], hex[3], out var a4))
            {
                color = new(r4 / 255.0, g4 / 255.0, b4 / 255.0, a4 / 255.0);
                return true;
            }

            if (hex.Length == 6 && TryHexByte(hex[0], hex[1], out var r6) && TryHexByte(hex[2], hex[3], out var g6) && TryHexByte(hex[4], hex[5], out var b6))
            {
                color = new(r6 / 255.0, g6 / 255.0, b6 / 255.0, 1.0);
                return true;
            }

            if (hex.Length == 8 && TryHexByte(hex[0], hex[1], out var r8) && TryHexByte(hex[2], hex[3], out var g8) && TryHexByte(hex[4], hex[5], out var b8) && TryHexByte(hex[6], hex[7], out var a8))
            {
                color = new(r8 / 255.0, g8 / 255.0, b8 / 255.0, a8 / 255.0);
                return true;
            }

            return false;
        }

        if (RgbRegex().Match(s) is { Success: true } rgb)
        {
            var r = Math.Clamp(double.Parse(rgb.Groups[1].Value, CultureInfo.InvariantCulture) / 255.0, 0, 1);
            var g = Math.Clamp(double.Parse(rgb.Groups[2].Value, CultureInfo.InvariantCulture) / 255.0, 0, 1);
            var b = Math.Clamp(double.Parse(rgb.Groups[3].Value, CultureInfo.InvariantCulture) / 255.0, 0, 1);
            var a = rgb.Groups[4].Success ? ParseAlpha(rgb.Groups[4].Value) : 1.0;
            color = new(r, g, b, a);
            return true;
        }

        if (OklchRegex().Match(s) is { Success: true } oklch)
        {
            var lRaw = oklch.Groups[1].Value;
            var l = lRaw.EndsWith('%')
                ? double.Parse(lRaw[..^1], CultureInfo.InvariantCulture) / 100.0
                : double.Parse(lRaw, CultureInfo.InvariantCulture);
            var c = double.Parse(oklch.Groups[2].Value, CultureInfo.InvariantCulture);
            var h = double.Parse(oklch.Groups[3].Value, CultureInfo.InvariantCulture);
            var a = oklch.Groups[4].Success ? ParseAlpha(oklch.Groups[4].Value) : 1.0;
            color = OklchToSrgb(l, c, h, a);
            return true;
        }

        if (HslRegex().Match(s) is { Success: true } hsl)
        {
            var h = double.Parse(hsl.Groups[1].Value, CultureInfo.InvariantCulture);
            var sat = double.Parse(hsl.Groups[2].Value, CultureInfo.InvariantCulture) / 100.0;
            var lit = double.Parse(hsl.Groups[3].Value, CultureInfo.InvariantCulture) / 100.0;
            var a = hsl.Groups[4].Success ? ParseAlpha(hsl.Groups[4].Value) : 1.0;
            color = HslToSrgb(h, sat, lit, a);
            return true;
        }

        return false;
    }

    /// <summary>Alpha-composites <paramref name="foreground"/> over an opaque <paramref name="background"/>.</summary>
    public static RgbaColor CompositeOver(RgbaColor foreground, RgbaColor background)
    {
        var a = Math.Clamp(foreground.A, 0, 1);
        return new(
            R: foreground.R * a + background.R * (1 - a),
            G: foreground.G * a + background.G * (1 - a),
            B: foreground.B * a + background.B * (1 - a),
            A: 1.0);
    }

    /// <summary>Computes IEC 61966-2-1 / WCAG 2.2 relative luminance (<c>0.0</c> black to <c>1.0</c> white).</summary>
    public static double RelativeLuminance(RgbaColor c)
    {
        static double Linearize(double channel)
            => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

        return 0.2126 * Linearize(Math.Clamp(c.R, 0, 1))
             + 0.7152 * Linearize(Math.Clamp(c.G, 0, 1))
             + 0.0722 * Linearize(Math.Clamp(c.B, 0, 1));
    }

    /// <summary>Computes normative WCAG 2.2 contrast ratio (<c>1.0</c> to <c>21.0</c>), alpha-compositing foreground over background.</summary>
    public static double ComputeWcagContrast(RgbaColor foreground, RgbaColor background, RgbaColor? backdrop = null)
    {
        var bg = background.A < 1.0 ? CompositeOver(background, backdrop ?? new(1, 1, 1, 1)) : background;
        var fg = foreground.A < 1.0 ? CompositeOver(foreground, bg) : foreground;
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// Computes the advisory APCA W3 0.0.98G-4g signed lightness contrast (<c>Lc</c>, roughly <c>-108</c> to <c>+106</c>).
    /// Positive values indicate dark text on light background; negative values indicate light text on dark background.
    /// Explicitly advisory — never used as the normative WCAG pass/fail gate.
    /// </summary>
    public static double ComputeApcaLc(RgbaColor foreground, RgbaColor background, RgbaColor? backdrop = null)
    {
        var bg = background.A < 1.0 ? CompositeOver(background, backdrop ?? new(1, 1, 1, 1)) : background;
        var fg = foreground.A < 1.0 ? CompositeOver(foreground, bg) : foreground;

        static double ApcaY(RgbaColor c)
        {
            var y = 0.2126729 * Math.Pow(Math.Clamp(c.R, 0, 1), 2.4)
                  + 0.7151522 * Math.Pow(Math.Clamp(c.G, 0, 1), 2.4)
                  + 0.0721750 * Math.Pow(Math.Clamp(c.B, 0, 1), 2.4);
            return y > 0.022 ? y : y + Math.Pow(0.022 - y, 1.414);
        }

        var yTxt = ApcaY(fg);
        var yBg = ApcaY(bg);
        if (Math.Abs(yBg - yTxt) < 0.0005) return 0.0;

        if (yBg > yTxt)
        {
            // Dark text on light background (positive Lc).
            var sapc = (Math.Pow(yBg, 0.56) - Math.Pow(yTxt, 0.57)) * 1.14;
            return sapc < 0.1 ? 0.0 : (sapc - 0.027) * 100.0;
        }
        else
        {
            // Light text on dark background (negative Lc).
            var sapc = (Math.Pow(yBg, 0.65) - Math.Pow(yTxt, 0.62)) * 1.14;
            return sapc > -0.1 ? 0.0 : (sapc + 0.027) * 100.0;
        }
    }

    /// <summary>Audits a resolved design system model and asset catalog across all modes.</summary>
    public static DesignSystemAuditReport Audit(DesignSystemResolvedModel model, DesignSystemAssetCatalog? assets = null, string? artifactFolder = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var entries = new List<DesignSystemContrastEntry>();
        var diagnostics = new List<DesignSystemDiagnostic>(model.Diagnostics);

        foreach (var mode in model.Modes)
        {
            if (!model.ByMode.TryGetValue(mode, out var tokens)) continue;
            var checkedPairs = new HashSet<(string, string)>(EqualityComparer<(string, string)>.Default);

            // 1. Check declared contrastAgainst pairs from token metadata first.
            foreach (var token in tokens.Values.Where(static t => t.Type == "color" && !string.IsNullOrWhiteSpace(t.ContrastAgainst)))
            {
                var bgPath = token.ContrastAgainst!;
                var role = string.IsNullOrWhiteSpace(token.ContrastRole) ? "normal-text" : token.ContrastRole!;
                if (checkedPairs.Add((token.Path, bgPath)))
                    entries.Add(EvaluatePair(mode, token.Path, bgPath, role, tokens));
            }

            // 2. Check standard semantic role pairs whenever both exist.
            foreach (var (fg, bg, role) in DefaultPairs)
            {
                if (!tokens.ContainsKey(fg) || !tokens.ContainsKey(bg)) continue;
                if (checkedPairs.Add((fg, bg)))
                    entries.Add(EvaluatePair(mode, fg, bg, role, tokens));
            }
        }

        // 3. Audit local asset rights & missing files.
        if (assets is not null)
        {
            foreach (var asset in assets.Assets)
            {
                if (artifactFolder is not null && !File.Exists(Path.Combine(artifactFolder, asset.Path.Replace('/', Path.DirectorySeparatorChar))))
                {
                    diagnostics.Add(new("ds.asset.missing", "warning", $"Cataloged asset `{asset.Path}` is missing on disk; fallback stack will be used.", asset.Path));
                }

                if (string.Equals(asset.Rights, "internal-only", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new("ds.asset.internalOnly", "info", $"Asset `{asset.Path}` is marked `internal-only` and will be omitted from consumer projections and public exports.", asset.Path));
                }
            }
        }

        return new DesignSystemAuditReport
        {
            Contrast = entries,
            Diagnostics = diagnostics,
        };
    }

    private static DesignSystemContrastEntry EvaluatePair(
        string mode, string fgPath, string bgPath, string role, IReadOnlyDictionary<string, ResolvedDesignToken> tokens)
    {
        var required = string.Equals(role, "normal-text", StringComparison.OrdinalIgnoreCase) ? 4.5 : 3.0;
        var fgCss = tokens.TryGetValue(fgPath, out var fgTok) ? fgTok.CssValue : string.Empty;
        var bgCss = tokens.TryGetValue(bgPath, out var bgTok) ? bgTok.CssValue : string.Empty;

        if (!TryParseColor(fgCss, out var fgColor) || !TryParseColor(bgCss, out var bgColor))
        {
            return new DesignSystemContrastEntry
            {
                Mode = mode,
                ForegroundToken = fgPath,
                ForegroundColor = string.IsNullOrEmpty(fgCss) ? "(missing)" : fgCss,
                BackgroundToken = bgPath,
                BackgroundColor = string.IsNullOrEmpty(bgCss) ? "(missing)" : bgCss,
                Role = role,
                WcagRatio = null,
                RequiredRatio = required,
                WcagStatus = "manual-review",
                ApcaLc = null,
                Note = "Color could not be evaluated statically (image, gradient, or missing token): manual review required.",
            };
        }

        // Translucent backgrounds require an explicit opaque surface backdrop (never assume #FFFFFF in dark mode).
        RgbaColor? backdrop = null;
        if (bgColor.A < 1.0)
        {
            if (!string.Equals(bgPath, "color.surface", StringComparison.Ordinal)
                && tokens.TryGetValue("color.surface", out var surfaceTok)
                && TryParseColor(surfaceTok.CssValue, out var surfaceColor)
                && surfaceColor.A >= 1.0)
            {
                backdrop = surfaceColor;
            }
            else
            {
                return new DesignSystemContrastEntry
                {
                    Mode = mode,
                    ForegroundToken = fgPath,
                    ForegroundColor = fgCss,
                    BackgroundToken = bgPath,
                    BackgroundColor = bgCss,
                    Role = role,
                    WcagRatio = null,
                    RequiredRatio = required,
                    WcagStatus = "manual-review",
                    ApcaLc = null,
                    Note = "Translucent background has no known opaque backdrop in this mode: manual review required.",
                };
            }
        }

        // Compare the unrounded WCAG contrast ratio against the normative threshold; round only for display.
        var rawRatio = ComputeWcagContrast(fgColor, bgColor, backdrop);
        var ratio = Math.Round(rawRatio, 2);
        var lc = Math.Round(ComputeApcaLc(fgColor, bgColor, backdrop), 1);
        var aaaThreshold = string.Equals(role, "normal-text", StringComparison.OrdinalIgnoreCase) ? 7.0 : 4.5;
        var status = rawRatio >= aaaThreshold ? "pass-aaa" : rawRatio >= required ? "pass-aa" : "fail";
        var note = status == "fail"
            ? $"WCAG 2.2 AA requires at least {required:0.0}:1 for {role} (got {rawRatio:0.00}:1)."
            : null;

        return new DesignSystemContrastEntry
        {
            Mode = mode,
            ForegroundToken = fgPath,
            ForegroundColor = fgCss,
            BackgroundToken = bgPath,
            BackgroundColor = bgCss,
            Role = role,
            WcagRatio = ratio,
            RequiredRatio = required,
            WcagStatus = status,
            ApcaLc = lc,
            Note = note,
        };
    }

    private static RgbaColor OklchToSrgb(double l, double c, double hDeg, double alpha)
    {
        var hRad = hDeg * Math.PI / 180.0;
        var a = c * Math.Cos(hRad);
        var b = c * Math.Sin(hRad);

        var l_ = l + 0.3963377774 * a + 0.2158037573 * b;
        var m_ = l - 0.1055613458 * a - 0.0638541728 * b;
        var s_ = l - 0.0894841775 * a - 1.2914855480 * b;

        var l3 = l_ * l_ * l_;
        var m3 = m_ * m_ * m_;
        var s3 = s_ * s_ * s_;

        var rLin = +4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3;
        var gLin = -1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3;
        var bLin = -0.0041960863 * l3 - 0.7034186147 * m3 + 1.7076147010 * s3;

        static double Encode(double x)
        {
            var clamped = Math.Clamp(x, 0, 1);
            return clamped <= 0.0031308 ? 12.92 * clamped : 1.055 * Math.Pow(clamped, 1.0 / 2.4) - 0.055;
        }

        return new(Encode(rLin), Encode(gLin), Encode(bLin), alpha);
    }

    private static RgbaColor HslToSrgb(double h, double s, double l, double alpha)
    {
        h = ((h % 360) + 360) % 360;
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = l - c / 2.0;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return new(Math.Clamp(r + m, 0, 1), Math.Clamp(g + m, 0, 1), Math.Clamp(b + m, 0, 1), alpha);
    }

    private static double ParseAlpha(string text)
    {
        var t = text.Trim();
        return t.EndsWith('%')
            ? Math.Clamp(double.Parse(t[..^1], CultureInfo.InvariantCulture) / 100.0, 0, 1)
            : Math.Clamp(double.Parse(t, CultureInfo.InvariantCulture), 0, 1);
    }

    private static bool TryHexByte(char hi, char lo, out byte value)
    {
        static int Val(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => 10 + (c - 'a'),
            >= 'A' and <= 'F' => 10 + (c - 'A'),
            _ => -1,
        };

        var h = Val(hi);
        var l = Val(lo);
        if (h < 0 || l < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)((h << 4) | l);
        return true;
    }

    [GeneratedRegex(@"^rgba?\(\s*([0-9.]+)\s*[,\s]\s*([0-9.]+)\s*[,\s]\s*([0-9.]+)\s*(?:[,/]\s*([0-9.%]+)\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex RgbRegex();

    [GeneratedRegex(@"^oklch\(\s*([0-9.]+%?)\s+([0-9.]+)\s+([0-9.]+)(?:deg)?\s*(?:/\s*([0-9.%]+)\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex OklchRegex();

    [GeneratedRegex(@"^hsla?\(\s*([0-9.]+)(?:deg)?\s*[,\s]\s*([0-9.]+)%\s*[,\s]\s*([0-9.]+)%\s*(?:[,/]\s*([0-9.%]+)\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex HslRegex();
}
