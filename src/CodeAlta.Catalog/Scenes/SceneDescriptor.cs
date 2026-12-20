using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeAlta.Catalog.Scenes;

/// <summary>Allowed scene categories shown in the Scene Picker.</summary>
public static class SceneCategories
{
    /// <summary>Clean vector landscapes and atmospheric minimalist art.</summary>
    public const string Scenic = "scenic";

    /// <summary>Rich atmospheric illustrated artwork (often with masks &amp; animated overlays).</summary>
    public const string Illustrated = "illustrated";

    /// <summary>Pure procedural WebGL1 shaders.</summary>
    public const string Shader = "shader";

    /// <summary>Ultra-low-distraction architectural or monochrome backdrops.</summary>
    public const string Minimal = "minimal";

    /// <summary>User-authored custom scenes without a specific built-in category.</summary>
    public const string Custom = "custom";

    /// <summary>All valid category identifiers.</summary>
    public static FrozenSet<string> All { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        Scenic, Illustrated, Shader, Minimal, Custom);
}

/// <summary>Audited built-in WebGL1 shader presets plus the <c>custom</c> marker.</summary>
public static class SceneShaderPresets
{
    /// <summary>Custom GLSL fragment shader loaded from <see cref="SceneShaderLayer.Src"/>.</summary>
    public const string Custom = "custom";

    /// <summary>All audited built-in preset identifiers (safe by default).</summary>
    public static FrozenSet<string> BuiltIn { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        "aurora", "rain", "embers", "glow-mask", "caustics", "starfield",
        "waves", "petals", "mesh", "topographic", "vignette-glow");

    /// <summary>Gets whether <paramref name="preset"/> is an audited built-in preset.</summary>
    public static bool IsBuiltIn(string? preset) => preset is not null && BuiltIn.Contains(preset);

    /// <summary>Gets whether <paramref name="preset"/> is valid (either an audited built-in preset or <c>custom</c>).</summary>
    public static bool IsValid(string? preset)
        => preset is not null && (string.Equals(preset, Custom, StringComparison.Ordinal) || BuiltIn.Contains(preset));
}

/// <summary>Theme and tone hints declared by a scene.</summary>
/// <param name="PreferredTheme">Optional preferred theme (<c>"dark"</c> or <c>"light"</c>); <see langword="null"/> for theme-adaptive scenes.</param>
/// <param name="PreferredDarker">Optional darker-dark preference when dark theme is active.</param>
/// <param name="PreferredColorScheme">Optional preferred color scheme id (built-in or <c>custom:&lt;id&gt;</c>).</param>
/// <param name="Tone">Visual luminance of the scene (<c>"dark"</c>, <c>"light"</c>, or <c>"adaptive"</c>).</param>
public sealed record SceneAppearanceHint(
    string? PreferredTheme = null,
    bool? PreferredDarker = null,
    string? PreferredColorScheme = null,
    string Tone = "adaptive");

/// <summary>Recommended reading-surface translucency defaults for a scene.</summary>
/// <param name="TimelineOpacity">Proposed timeline card opacity (30–100); <see langword="null"/> for theme-aware default.</param>
/// <param name="PromptOpacity">Proposed prompt surface opacity (45–100); <see langword="null"/> for theme-aware default.</param>
/// <param name="PromptBlur">Optional prompt surface backdrop blur in pixels (0–16).</param>
public sealed record SceneSurfaceDefaults(
    int? TimelineOpacity = null,
    int? PromptOpacity = null,
    int PromptBlur = 8);

/// <summary>Static image layer configuration inside a scene folder.</summary>
/// <param name="Src">Relative path inside the scene folder (e.g. <c>backdrop.webp</c> or <c>backdrop.svg</c>).</param>
/// <param name="Fit"><c>"cover"</c>, <c>"contain"</c>, <c>"fill"</c>, or <c>"tile"</c>.</param>
/// <param name="Position">CSS object-position focal point (e.g. <c>"50% 42%"</c>).</param>
/// <param name="Opacity">Image opacity (0.0–1.0).</param>
/// <param name="Blur">Optional static CSS blur radius in pixels (0–24).</param>
public sealed record SceneImageLayer(
    string Src,
    string Fit = "cover",
    string Position = "50% 50%",
    double Opacity = 1.0,
    int Blur = 0);

/// <summary>A bounded custom shader uniform value (float, vec2, vec3, or #rrggbb color).</summary>
/// <param name="Kind"><c>"float"</c>, <c>"vec2"</c>, <c>"vec3"</c>, or <c>"color"</c>.</param>
/// <param name="Numbers">Numeric components (1, 2, or 3 elements) for numeric kinds.</param>
/// <param name="Color">Normalized <c>#rrggbb</c> hex color when <paramref name="Kind"/> is <c>"color"</c>.</param>
public sealed record SceneUniformValue(string Kind, double[]? Numbers = null, string? Color = null);

/// <summary>WebGL1 shader layer configuration for a scene.</summary>
/// <param name="Preset">Audited built-in preset name or <c>"custom"</c>.</param>
/// <param name="Mode"><c>"overlay"</c> (alpha canvas over image) or <c>"composite"</c> (WebGL renders full frame / samples <c>u_image</c>).</param>
/// <param name="Src">Relative path to the <c>.frag</c> / <c>.glsl</c> file (required when <paramref name="Preset"/> is <c>"custom"</c>).</param>
/// <param name="Mask">Optional relative path to an emission/effect mask texture (<c>u_mask</c>).</param>
/// <param name="BlendMode">CSS blend mode for overlay canvases (<c>"normal"</c>, <c>"screen"</c>, <c>"plus-lighter"</c>, <c>"soft-light"</c>).</param>
/// <param name="Speed">Animation speed multiplier (0.0–4.0).</param>
/// <param name="Intensity">Effect intensity multiplier (0.0–2.0).</param>
/// <param name="Opacity">Canvas opacity (0.05–1.0).</param>
/// <param name="Fps">Target frame cap: 15, 24, 30, or 60.</param>
/// <param name="StillTime">Deterministic <c>u_time</c> in seconds when paused or capturing thumbnails (0–600).</param>
/// <param name="Uniforms">Optional bounded custom uniforms (at most 8 entries).</param>
public sealed record SceneShaderLayer(
    string Preset,
    string Mode = "overlay",
    string? Src = null,
    string? Mask = null,
    string BlendMode = "normal",
    double Speed = 0.75,
    double Intensity = 0.8,
    double Opacity = 1.0,
    int Fps = 30,
    double StillTime = 2.0,
    IReadOnlyDictionary<string, SceneUniformValue>? Uniforms = null)
{
    /// <summary>Gets whether this layer uses an audited built-in preset rather than custom GLSL.</summary>
    public bool IsCustom => string.Equals(Preset, SceneShaderPresets.Custom, StringComparison.Ordinal);
}

/// <summary>
/// Declarative descriptor stored in <c>scene.json</c> inside a scene folder.
/// </summary>
public sealed record SceneDescriptor(
    int SchemaVersion,
    string Name,
    string? Description,
    string? Author,
    string Category,
    IReadOnlyList<string> Tags,
    string? Preview,
    string? Fill,
    SceneAppearanceHint Appearance,
    SceneSurfaceDefaults Surface,
    SceneImageLayer? Image,
    SceneShaderLayer? Shader)
{
    /// <summary>Current descriptor schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>File name of the descriptor inside a scene folder.</summary>
    public const string FileName = "scene.json";

    /// <summary>Maximum byte length of <c>scene.json</c>.</summary>
    public const int MaximumDescriptorBytes = 32 * 1024;

    /// <summary>Maximum character length of <see cref="Name"/>.</summary>
    public const int MaximumNameLength = 64;

    /// <summary>Maximum character length of <see cref="Description"/>.</summary>
    public const int MaximumDescriptionLength = 280;

    /// <summary>Maximum number of tags per scene.</summary>
    public const int MaximumTags = 12;

    /// <summary>Maximum number of custom shader uniforms per scene (respecting WebGL1's 16 fragment uniform vectors).</summary>
    public const int MaximumCustomUniforms = 8;

    private static readonly FrozenSet<string> ValidFits = FrozenSet.Create(StringComparer.Ordinal, "cover", "contain", "fill", "tile");
    private static readonly FrozenSet<string> ValidModes = FrozenSet.Create(StringComparer.Ordinal, "overlay", "composite");
    private static readonly FrozenSet<string> ValidBlendModes = FrozenSet.Create(StringComparer.Ordinal, "normal", "screen", "plus-lighter", "soft-light");
    private static readonly FrozenSet<string> ValidTones = FrozenSet.Create(StringComparer.Ordinal, "dark", "light", "adaptive");
    private static readonly FrozenSet<int> ValidFps = FrozenSet.Create(15, 24, 30, 60);

    /// <summary>Gets whether this scene includes a live shader animation layer.</summary>
    public bool IsAnimated => Shader is not null;

    /// <summary>
    /// Parses and validates a <c>scene.json</c> payload. Comments and trailing commas are accepted for hand-editing.
    /// </summary>
    /// <param name="utf8Bytes">Raw UTF-8 bytes of <c>scene.json</c>.</param>
    /// <param name="descriptor">The parsed descriptor when valid.</param>
    /// <param name="errors">Validation errors when parsing fails.</param>
    /// <returns><see langword="true"/> when valid.</returns>
    public static bool TryParse(ReadOnlySpan<byte> utf8Bytes, out SceneDescriptor? descriptor, out IReadOnlyList<string> errors)
    {
        descriptor = null;
        var problems = new List<string>();
        errors = problems;

        if (utf8Bytes.Length == 0)
        {
            problems.Add("scene.json is empty.");
            return false;
        }

        if (utf8Bytes.Length > MaximumDescriptorBytes)
        {
            problems.Add($"scene.json exceeds the {MaximumDescriptorBytes / 1024} KiB limit.");
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Bytes.ToArray(), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 10,
            });
        }
        catch (JsonException ex)
        {
            problems.Add(ex.LineNumber is { } line ? $"scene.json is not valid JSON (line {line + 1})." : "scene.json is not valid JSON.");
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problems.Add("scene.json root must be a JSON object.");
                return false;
            }

            var schemaVersion = CurrentSchemaVersion;
            if (root.TryGetProperty("schemaVersion", out var versionEl))
            {
                if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out schemaVersion) || schemaVersion != CurrentSchemaVersion)
                    problems.Add($"schemaVersion must be {CurrentSchemaVersion}.");
            }

            var name = ReadRequiredLine(root, "name", MaximumNameLength, problems);
            var description = ReadOptionalLine(root, "description", MaximumDescriptionLength, problems);
            var author = ReadOptionalLine(root, "author", 64, problems);

            var category = SceneCategories.Custom;
            if (root.TryGetProperty("category", out var catEl) && catEl.ValueKind != JsonValueKind.Null)
            {
                if (catEl.ValueKind != JsonValueKind.String || catEl.GetString()?.Trim().ToLowerInvariant() is not { } c || !SceneCategories.All.Contains(c))
                    problems.Add($"category must be one of: {string.Join(", ", SceneCategories.All.Order(StringComparer.Ordinal))}.");
                else
                    category = c;
            }

            var tags = ReadTags(root, problems);
            var preview = ReadOptionalRelativePath(root, "preview", problems);
            var fill = ReadOptionalFill(root, problems);
            var appearance = ReadAppearance(root, problems);
            var surface = ReadSurface(root, problems);
            var image = ReadImage(root, problems);
            var shader = ReadShader(root, problems);

            if (fill is null && image is null && shader is null)
                problems.Add("A scene must declare at least one visual layer: 'fill', 'image', or 'shader'.");

            if (problems.Count > 0) return false;

            descriptor = new SceneDescriptor(
                schemaVersion,
                name!,
                description,
                author,
                category,
                tags,
                preview,
                fill,
                appearance,
                surface,
                image,
                shader);
            return true;
        }
    }

    /// <summary>Serializes this descriptor as formatted UTF-8 JSON with a trailing newline.</summary>
    public byte[] ToUtf8Bytes()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("name", Name);
            if (Description is not null) writer.WriteString("description", Description);
            if (Author is not null) writer.WriteString("author", Author);
            writer.WriteString("category", Category);
            if (Tags.Count > 0)
            {
                writer.WriteStartArray("tags");
                foreach (var tag in Tags) writer.WriteStringValue(tag);
                writer.WriteEndArray();
            }

            if (Preview is not null) writer.WriteString("preview", Preview);
            if (Fill is not null) writer.WriteString("fill", Fill);

            if (Appearance.PreferredTheme is not null || Appearance.PreferredDarker.HasValue
                || Appearance.PreferredColorScheme is not null || !string.Equals(Appearance.Tone, "adaptive", StringComparison.Ordinal))
            {
                writer.WriteStartObject("appearance");
                if (Appearance.PreferredTheme is not null) writer.WriteString("preferredTheme", Appearance.PreferredTheme);
                if (Appearance.PreferredDarker is { } darker) writer.WriteBoolean("preferredDarker", darker);
                if (Appearance.PreferredColorScheme is not null) writer.WriteString("preferredColorScheme", Appearance.PreferredColorScheme);
                writer.WriteString("tone", Appearance.Tone);
                writer.WriteEndObject();
            }

            if (Surface.TimelineOpacity.HasValue || Surface.PromptOpacity.HasValue || Surface.PromptBlur != 8)
            {
                writer.WriteStartObject("surface");
                if (Surface.TimelineOpacity is { } tl) writer.WriteNumber("timelineOpacity", tl);
                if (Surface.PromptOpacity is { } pr) writer.WriteNumber("promptOpacity", pr);
                writer.WriteNumber("promptBlur", Surface.PromptBlur);
                writer.WriteEndObject();
            }

            if (Image is not null)
            {
                writer.WriteStartObject("image");
                writer.WriteString("src", Image.Src);
                if (!string.Equals(Image.Fit, "cover", StringComparison.Ordinal)) writer.WriteString("fit", Image.Fit);
                if (!string.Equals(Image.Position, "50% 50%", StringComparison.Ordinal)) writer.WriteString("position", Image.Position);
                if (Math.Abs(Image.Opacity - 1.0) > 1e-6) writer.WriteNumber("opacity", Image.Opacity);
                if (Image.Blur != 0) writer.WriteNumber("blur", Image.Blur);
                writer.WriteEndObject();
            }

            if (Shader is not null)
            {
                writer.WriteStartObject("shader");
                writer.WriteString("preset", Shader.Preset);
                writer.WriteString("mode", Shader.Mode);
                if (Shader.Src is not null) writer.WriteString("src", Shader.Src);
                if (Shader.Mask is not null) writer.WriteString("mask", Shader.Mask);
                if (!string.Equals(Shader.BlendMode, "normal", StringComparison.Ordinal)) writer.WriteString("blendMode", Shader.BlendMode);
                writer.WriteNumber("speed", Shader.Speed);
                writer.WriteNumber("intensity", Shader.Intensity);
                if (Math.Abs(Shader.Opacity - 1.0) > 1e-6) writer.WriteNumber("opacity", Shader.Opacity);
                writer.WriteNumber("fps", Shader.Fps);
                writer.WriteNumber("stillTime", Shader.StillTime);
                if (Shader.Uniforms is { Count: > 0 } uniforms)
                {
                    writer.WriteStartObject("uniforms");
                    foreach (var (key, val) in uniforms.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                    {
                        if (val.Kind == "color" && val.Color is not null)
                        {
                            writer.WriteString(key, val.Color);
                        }
                        else if (val.Kind == "float" && val.Numbers is { Length: 1 })
                        {
                            writer.WriteNumber(key, val.Numbers[0]);
                        }
                        else if (val.Numbers is { Length: 2 or 3 })
                        {
                            writer.WriteStartArray(key);
                            foreach (var n in val.Numbers) writer.WriteNumberValue(n);
                            writer.WriteEndArray();
                        }
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    /// <summary>Validates that a relative asset path stays strictly inside the scene folder.</summary>
    public static bool IsSafeRelativePath(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim().Replace('\\', '/');
        if (text.Length > 200 || text.StartsWith('/') || text.EndsWith('/') || text.Contains('\0')) return false;
        if (text.Contains(':') || text.Contains("//", StringComparison.Ordinal)) return false;
        var segments = text.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.StartsWith('.') || seg.Any(char.IsControl)) return false;
            foreach (var ch in seg)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')) return false;
            }
        }

        normalized = text;
        return true;
    }

    /// <summary>Validates a safe CSS fill value: a hex color, rgb/rgba(), or linear-gradient/radial-gradient without url().</summary>
    public static bool IsSafeFill(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(char.IsControl)) return false;
        var trimmed = value.Trim();
        if (TryNormalizeHexColor(trimmed, out _)) return true;
        var lowered = trimmed.ToLowerInvariant();
        if (lowered.Contains("url(", StringComparison.Ordinal) || lowered.Contains("expression(", StringComparison.Ordinal)
            || lowered.Contains(';') || lowered.Contains('{') || lowered.Contains('}') || lowered.Contains('<') || lowered.Contains('>'))
            return false;
        return lowered.StartsWith("linear-gradient(", StringComparison.Ordinal)
            || lowered.StartsWith("radial-gradient(", StringComparison.Ordinal)
            || lowered.StartsWith("rgb(", StringComparison.Ordinal)
            || lowered.StartsWith("rgba(", StringComparison.Ordinal);
    }

    /// <summary>Normalizes a <c>#rgb</c> or <c>#rrggbb</c> color to lowercase <c>#rrggbb</c>.</summary>
    public static bool TryNormalizeHexColor(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var span = value.AsSpan().Trim();
        if (span.Length is not (4 or 7) || span[0] != '#') return false;
        foreach (var ch in span[1..])
        {
            if (!char.IsAsciiHexDigit(ch)) return false;
        }

        normalized = span.Length == 7
            ? span.ToString().ToLowerInvariant()
            : string.Create(7, span.ToString(), static (dst, src) =>
            {
                dst[0] = '#';
                for (var i = 0; i < 3; i++)
                {
                    dst[1 + i * 2] = dst[2 + i * 2] = char.ToLowerInvariant(src[1 + i]);
                }
            });
        return true;
    }

    /// <summary>Validates a safe CSS object-position value (percentages, keywords, or px pairs).</summary>
    public static bool IsSafePosition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 48 || value.Any(char.IsControl)) return false;
        var parts = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 2) return false;
        foreach (var part in parts)
        {
            var lower = part.ToLowerInvariant();
            if (lower is "left" or "center" or "right" or "top" or "bottom") continue;
            if (lower.EndsWith('%') && double.TryParse(lower[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) && pct is >= -50 and <= 150) continue;
            return false;
        }

        return true;
    }

    private static string? ReadRequiredLine(JsonElement root, string key, int maxLen, List<string> problems)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.String)
        {
            problems.Add($"{key} is required and must be a string.");
            return null;
        }

        var text = el.GetString()!.Trim();
        if (text.Length is 0 || text.Length > maxLen || text.Any(char.IsControl))
        {
            problems.Add($"{key} must be 1 to {maxLen} characters on one line.");
            return null;
        }

        return text;
    }

    private static string? ReadOptionalLine(JsonElement root, string key, int maxLen, List<string> problems)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
        {
            problems.Add($"{key} must be a string.");
            return null;
        }

        var text = el.GetString()!.Trim();
        if (text.Length == 0) return null;
        if (text.Length > maxLen || text.Any(char.IsControl))
        {
            problems.Add($"{key} must be at most {maxLen} characters on one line.");
            return null;
        }

        return text;
    }

    private static IReadOnlyList<string> ReadTags(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("tags", out var el) || el.ValueKind == JsonValueKind.Null) return [];
        if (el.ValueKind != JsonValueKind.Array)
        {
            problems.Add("tags must be an array of strings.");
            return [];
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                problems.Add("Each tag must be a string.");
                continue;
            }

            var tag = item.GetString()!.Trim().ToLowerInvariant();
            if (tag.Length is 0 or > 32 || tag.Any(char.IsControl))
            {
                problems.Add("Each tag must be 1 to 32 characters on one line.");
                continue;
            }

            if (list.Count == MaximumTags)
            {
                problems.Add($"A scene may declare at most {MaximumTags} tags.");
                break;
            }

            if (!list.Contains(tag, StringComparer.Ordinal)) list.Add(tag);
        }

        return list;
    }

    private static string? ReadOptionalRelativePath(JsonElement root, string key, List<string> problems)
    {
        if (!root.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
        {
            problems.Add($"{key} must be a relative file path string.");
            return null;
        }

        var raw = el.GetString()!;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!IsSafeRelativePath(raw, out var norm))
        {
            problems.Add($"{key} ('{raw}') must be a safe relative path inside the scene folder.");
            return null;
        }

        return norm;
    }

    private static string? ReadOptionalFill(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("fill", out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
        {
            problems.Add("fill must be a CSS color or gradient string.");
            return null;
        }

        var raw = el.GetString()!.Trim();
        if (raw.Length == 0) return null;
        if (!IsSafeFill(raw))
        {
            problems.Add("fill must be a safe CSS hex/rgb color or linear/radial-gradient without url().");
            return null;
        }

        return raw;
    }

    private static SceneAppearanceHint ReadAppearance(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("appearance", out var el) || el.ValueKind == JsonValueKind.Null)
            return new SceneAppearanceHint();
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("appearance must be an object.");
            return new SceneAppearanceHint();
        }

        string? preferredTheme = null;
        if (el.TryGetProperty("preferredTheme", out var themeEl) && themeEl.ValueKind != JsonValueKind.Null)
        {
            if (themeEl.ValueKind != JsonValueKind.String || themeEl.GetString()?.Trim().ToLowerInvariant() is not ("dark" or "light"))
                problems.Add("appearance.preferredTheme must be 'dark' or 'light' (omit for adaptive).");
            else
                preferredTheme = themeEl.GetString()!.Trim().ToLowerInvariant();
        }

        bool? preferredDarker = null;
        if (el.TryGetProperty("preferredDarker", out var darkerEl) && darkerEl.ValueKind != JsonValueKind.Null)
        {
            if (darkerEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                problems.Add("appearance.preferredDarker must be a boolean.");
            else
                preferredDarker = darkerEl.GetBoolean();
        }

        string? preferredScheme = null;
        if (el.TryGetProperty("preferredColorScheme", out var schemeEl) && schemeEl.ValueKind != JsonValueKind.Null)
        {
            if (schemeEl.ValueKind != JsonValueKind.String || ScopedAppearance.NormalizeColorScheme(schemeEl.GetString()) is not { } norm)
                problems.Add("appearance.preferredColorScheme is not a valid color scheme id.");
            else
                preferredScheme = norm;
        }

        var tone = "adaptive";
        if (el.TryGetProperty("tone", out var toneEl) && toneEl.ValueKind != JsonValueKind.Null)
        {
            if (toneEl.ValueKind != JsonValueKind.String || toneEl.GetString()?.Trim().ToLowerInvariant() is not { } t || !ValidTones.Contains(t))
                problems.Add("appearance.tone must be 'dark', 'light', or 'adaptive'.");
            else
                tone = t;
        }
        else if (preferredTheme is not null)
        {
            tone = preferredTheme;
        }

        return new SceneAppearanceHint(preferredTheme, preferredDarker, preferredScheme, tone);
    }

    private static SceneSurfaceDefaults ReadSurface(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("surface", out var el) || el.ValueKind == JsonValueKind.Null)
            return new SceneSurfaceDefaults();
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("surface must be an object.");
            return new SceneSurfaceDefaults();
        }

        int? tl = ReadOptionalInt(el, "timelineOpacity", ScopedAppearance.MinimumTimelineOpacity, ScopedAppearance.MaximumOpacity, problems);
        int? pr = ReadOptionalInt(el, "promptOpacity", ScopedAppearance.MinimumPromptOpacity, ScopedAppearance.MaximumOpacity, problems);
        var blur = ReadOptionalInt(el, "promptBlur", 0, 16, problems) ?? 8;
        return new SceneSurfaceDefaults(tl, pr, blur);
    }

    private static SceneImageLayer? ReadImage(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("image", out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("image must be an object.");
            return null;
        }

        var src = ReadOptionalRelativePath(el, "src", problems);
        if (src is null)
        {
            problems.Add("image.src is required.");
            return null;
        }

        var fit = "cover";
        if (el.TryGetProperty("fit", out var fitEl) && fitEl.ValueKind != JsonValueKind.Null)
        {
            if (fitEl.ValueKind != JsonValueKind.String || fitEl.GetString()?.Trim().ToLowerInvariant() is not { } f || !ValidFits.Contains(f))
                problems.Add("image.fit must be 'cover', 'contain', 'fill', or 'tile'.");
            else
                fit = f;
        }

        var position = "50% 50%";
        if (el.TryGetProperty("position", out var posEl) && posEl.ValueKind != JsonValueKind.Null)
        {
            if (posEl.ValueKind != JsonValueKind.String || !IsSafePosition(posEl.GetString()))
                problems.Add("image.position must be a valid CSS position such as '50% 42%' or 'center top'.");
            else
                position = posEl.GetString()!.Trim();
        }

        var opacity = ReadOptionalDouble(el, "opacity", 0.0, 1.0, problems) ?? 1.0;
        var blur = ReadOptionalInt(el, "blur", 0, 24, problems) ?? 0;
        return new SceneImageLayer(src, fit, position, opacity, blur);
    }

    private static SceneShaderLayer? ReadShader(JsonElement root, List<string> problems)
    {
        if (!root.TryGetProperty("shader", out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("shader must be an object.");
            return null;
        }

        var preset = string.Empty;
        if (!el.TryGetProperty("preset", out var presetEl) || presetEl.ValueKind != JsonValueKind.String
            || presetEl.GetString()?.Trim().ToLowerInvariant() is not { } p || !SceneShaderPresets.IsValid(p))
        {
            problems.Add($"shader.preset must be 'custom' or one of: {string.Join(", ", SceneShaderPresets.BuiltIn.Order(StringComparer.Ordinal))}.");
            return null;
        }

        preset = p;
        var src = ReadOptionalRelativePath(el, "src", problems);
        if (string.Equals(preset, SceneShaderPresets.Custom, StringComparison.Ordinal) && src is null)
            problems.Add("shader.src is required when shader.preset is 'custom'.");
        if (!string.Equals(preset, SceneShaderPresets.Custom, StringComparison.Ordinal) && src is not null)
            problems.Add("shader.src is only allowed when shader.preset is 'custom'.");

        var mask = ReadOptionalRelativePath(el, "mask", problems);

        var mode = "overlay";
        if (el.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind != JsonValueKind.Null)
        {
            if (modeEl.ValueKind != JsonValueKind.String || modeEl.GetString()?.Trim().ToLowerInvariant() is not { } m || !ValidModes.Contains(m))
                problems.Add("shader.mode must be 'overlay' or 'composite'.");
            else
                mode = m;
        }

        var blendMode = "normal";
        if (el.TryGetProperty("blendMode", out var blendEl) && blendEl.ValueKind != JsonValueKind.Null)
        {
            if (blendEl.ValueKind != JsonValueKind.String || blendEl.GetString()?.Trim().ToLowerInvariant() is not { } b || !ValidBlendModes.Contains(b))
                problems.Add("shader.blendMode must be 'normal', 'screen', 'plus-lighter', or 'soft-light'.");
            else
                blendMode = b;
        }

        var speed = ReadOptionalDouble(el, "speed", 0.0, 4.0, problems) ?? 0.75;
        var intensity = ReadOptionalDouble(el, "intensity", 0.0, 2.0, problems) ?? 0.8;
        var opacity = ReadOptionalDouble(el, "opacity", 0.05, 1.0, problems) ?? 1.0;
        var fps = ReadOptionalInt(el, "fps", 15, 60, problems) ?? 30;
        if (!ValidFps.Contains(fps)) problems.Add("shader.fps must be 15, 24, 30, or 60.");
        var stillTime = ReadOptionalDouble(el, "stillTime", 0.0, 600.0, problems) ?? 2.0;
        var uniforms = ReadUniforms(el, problems);

        return new SceneShaderLayer(preset, mode, src, mask, blendMode, speed, intensity, opacity, fps, stillTime, uniforms);
    }

    private static IReadOnlyDictionary<string, SceneUniformValue>? ReadUniforms(JsonElement shaderEl, List<string> problems)
    {
        if (!shaderEl.TryGetProperty("uniforms", out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            problems.Add("shader.uniforms must be an object.");
            return null;
        }

        var result = new Dictionary<string, SceneUniformValue>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            if (result.Count == MaximumCustomUniforms)
            {
                problems.Add($"shader.uniforms may declare at most {MaximumCustomUniforms} entries.");
                break;
            }

            if (!SceneShaderPrecheck.IsValidCustomUniformName(prop.Name))
            {
                problems.Add($"shader.uniforms.{prop.Name} must match u_<name> and must not shadow a reserved host uniform.");
                continue;
            }

            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Number when prop.Value.TryGetDouble(out var n) && double.IsFinite(n):
                    result[prop.Name] = new SceneUniformValue("float", [n]);
                    break;
                case JsonValueKind.String when TryNormalizeHexColor(prop.Value.GetString(), out var hex):
                    result[prop.Name] = new SceneUniformValue("color", Color: hex);
                    break;
                case JsonValueKind.Array:
                {
                    var items = new List<double>(3);
                    var ok = true;
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var v) || !double.IsFinite(v))
                        {
                            ok = false;
                            break;
                        }

                        items.Add(v);
                    }

                    if (!ok || items.Count is not (2 or 3))
                    {
                        problems.Add($"shader.uniforms.{prop.Name} array must have 2 or 3 finite numbers.");
                    }
                    else
                    {
                        result[prop.Name] = new SceneUniformValue(items.Count == 2 ? "vec2" : "vec3", [.. items]);
                    }

                    break;
                }
                default:
                    problems.Add($"shader.uniforms.{prop.Name} must be a finite number, a [x,y]/[x,y,z] array, or a #rrggbb hex color.");
                    break;
            }
        }

        return result.Count == 0 ? null : result;
    }

    private static int? ReadOptionalInt(JsonElement obj, string key, int min, int max, List<string> problems)
    {
        if (!obj.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var val) || val < min || val > max)
        {
            problems.Add($"{key} must be a whole number between {min} and {max}.");
            return null;
        }

        return val;
    }

    private static double? ReadOptionalDouble(JsonElement obj, string key, double min, double max, List<string> problems)
    {
        if (!obj.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var val) || !double.IsFinite(val) || val < min || val > max)
        {
            problems.Add($"{key} must be a number between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.");
            return null;
        }

        return val;
    }
}
