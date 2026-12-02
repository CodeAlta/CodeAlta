using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Six built-in, WCAG 2.2 AA verified neutral starter archetypes for new <c>design-system</c> artifacts.
/// Every preset ships balanced <c>light</c> and <c>dark</c> modes, semantic aliases, typography composites,
/// spacing/radius/elevation scales, deck masters, declarative Shadow-DOM component recipes, and editorial guidelines.
/// </summary>
public static class DesignSystemPresets
{
    /// <summary>Definition of one starter preset.</summary>
    public sealed record PresetDefinition(
        string Id,
        string DisplayName,
        string Summary,
        string Mood,
        string AccentHex,
        PresetPalette Light,
        PresetPalette Dark,
        string DisplayFont,
        string BodyFont,
        string MonoFont,
        string RadiusSm,
        string RadiusMd,
        string RadiusLg,
        string GuidelinesProse);

    /// <summary>Semantic palette for a single mode (light or dark).</summary>
    public sealed record PresetPalette(
        string Surface,
        string SurfaceElevated,
        string SurfaceSubtle,
        string Ink,
        string InkMuted,
        string Accent,
        string OnAccent,
        string Secondary,
        string Border,
        string BorderStrong,
        string Success,
        string Warning,
        string Danger,
        string OnDanger);

    /// <summary>Default preset id used when a caller does not specify one.</summary>
    public const string DefaultPresetId = "swiss-editorial";

    /// <summary>All built-in neutral starter presets.</summary>
    public static IReadOnlyList<PresetDefinition> All { get; } =
    [
        new(
            Id: "swiss-editorial",
            DisplayName: "Swiss Editorial",
            Summary: "Warm archival paper, deep ink, vermilion editorial accent, crisp hairline grid, and serif-display typography.",
            Mood: "Editorial · High-clarity · Archival",
            AccentHex: "#B8321F",
            Light: new(
                Surface: "#FAF8F4",
                SurfaceElevated: "#FFFFFF",
                SurfaceSubtle: "#F1ECE2",
                Ink: "#151619",
                InkMuted: "#555863",
                Accent: "#B8321F",
                OnAccent: "#FFFFFF",
                Secondary: "#1E4E79",
                Border: "#DDD6C9",
                BorderStrong: "#7A746A",
                Success: "#1F6B48",
                Warning: "#9A5B00",
                Danger: "#B3261E",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#141518",
                SurfaceElevated: "#1D1F24",
                SurfaceSubtle: "#252830",
                Ink: "#F4F1EA",
                InkMuted: "#B2AEA4",
                Accent: "#E8644E",
                OnAccent: "#141518",
                Secondary: "#79AEE0",
                Border: "#323640",
                BorderStrong: "#8B909E",
                Success: "#4CC38A",
                Warning: "#F0B44C",
                Danger: "#F2746B",
                OnDanger: "#141518"),
            DisplayFont: "Georgia, \"Iowan Old Style\", \"Times New Roman\", serif",
            BodyFont: "\"Inter\", \"Segoe UI\", system-ui, -apple-system, sans-serif",
            MonoFont: "\"JetBrains Mono\", \"Cascadia Mono\", ui-monospace, monospace",
            RadiusSm: "3px",
            RadiusMd: "6px",
            RadiusLg: "10px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                This system pairs warm archival surfaces with high-contrast charcoal ink and a disciplined vermilion accent. Hierarchy comes from decisive typographic scale and structural 1px hairlines rather than heavy drop shadows.

                ## 2. Color Usage Rules

                - Reserve `color.accent` for one primary action or editorial signal per view.
                - Use `color.surface-elevated` for cards and interactive containers; keep canvas backgrounds on `color.surface`.
                - Maintain WCAG 2.2 AA contrast (4.5:1 normal text, 3.0:1 UI components) across both `light` and `dark` modes.

                ## 3. Typography & Rhythm

                - Pair serif display headlines with crisp sans-serif body text and tabular monospace figures for metrics and tables.
                - Keep body copy between `60ch` and `72ch` with generous line height (`1.55`).

                ## 4. Do's & Don'ts

                - **Do** align sections to an explicit 8px spacing rhythm and hairline dividers.
                - **Don't** stack multiple saturated accents on the same card or slide.
                - **Don't** hardcode raw hex values in consumer pages—reference `--ds-*` tokens.
                """),
        new(
            Id: "technical-dark",
            DisplayName: "Technical Dark",
            Summary: "Precision engineering surfaces in deep slate obsidian, ice ink, luminous cobalt accent, and tabular monospace metrics.",
            Mood: "Engineering · Precision · Telemetry",
            AccentHex: "#2563EB",
            Light: new(
                Surface: "#F6F8FB",
                SurfaceElevated: "#FFFFFF",
                SurfaceSubtle: "#EBF0F6",
                Ink: "#0F172A",
                InkMuted: "#475569",
                Accent: "#1D4ED8",
                OnAccent: "#FFFFFF",
                Secondary: "#0F766E",
                Border: "#CBD5E1",
                BorderStrong: "#64748B",
                Success: "#15803D",
                Warning: "#A16207",
                Danger: "#B91C1C",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#0D1117",
                SurfaceElevated: "#161B22",
                SurfaceSubtle: "#1F2630",
                Ink: "#E6EDF3",
                InkMuted: "#9BA7B4",
                Accent: "#58A6FF",
                OnAccent: "#0D1117",
                Secondary: "#3FB9A8",
                Border: "#30363D",
                BorderStrong: "#8B949E",
                Success: "#3FB950",
                Warning: "#D29922",
                Danger: "#F85149",
                OnDanger: "#0D1117"),
            DisplayFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            BodyFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            MonoFont: "\"JetBrains Mono\", \"Cascadia Code\", ui-monospace, monospace",
            RadiusSm: "4px",
            RadiusMd: "8px",
            RadiusLg: "12px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                Built for developer tools, architecture briefs, and telemetry dashboards. Surfaces step cleanly by luminance with crisp borders, compact density, and legible tabular numerals.

                ## 2. Color Usage Rules

                - Keep data visualizations anchored to `color.accent` and `color.secondary`; reserve `color.danger` and `color.warning` strictly for operational states.
                - Never use pure `#000000` backgrounds in dark mode—anchor on `color.surface` (`#0D1117`) and elevate cards with `color.surface-elevated`.

                ## 3. Do's & Don'ts

                - **Do** use `font.mono` with `font-variant-numeric: tabular-nums` for latencies, counts, and diffs.
                - **Don't** mix decorative gradients behind dense technical tables.
                """),
        new(
            Id: "warm-paper",
            DisplayName: "Warm Paper",
            Summary: "Tactile alabaster paper, espresso ink, forest sage primary, terracotta highlight, and soft organic corners.",
            Mood: "Human · Calm · Tactile",
            AccentHex: "#2A6347",
            Light: new(
                Surface: "#F8F4EC",
                SurfaceElevated: "#FFFDF9",
                SurfaceSubtle: "#EFE8DC",
                Ink: "#1E1A16",
                InkMuted: "#5C5349",
                Accent: "#2A6347",
                OnAccent: "#FFFFFF",
                Secondary: "#A84A28",
                Border: "#DDD3C4",
                BorderStrong: "#7C7062",
                Success: "#236645",
                Warning: "#9C5B10",
                Danger: "#AD2B23",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#191613",
                SurfaceElevated: "#231F1B",
                SurfaceSubtle: "#2D2822",
                Ink: "#F4EDE2",
                InkMuted: "#B7AA9A",
                Accent: "#67C293",
                OnAccent: "#141A16",
                Secondary: "#E88B67",
                Border: "#3A332C",
                BorderStrong: "#948678",
                Success: "#67C293",
                Warning: "#E8B058",
                Danger: "#F0786F",
                OnDanger: "#191613"),
            DisplayFont: "\"Iowan Old Style\", Georgia, \"Times New Roman\", serif",
            BodyFont: "\"Plus Jakarta Sans\", \"Segoe UI\", system-ui, sans-serif",
            MonoFont: "\"JetBrains Mono\", ui-monospace, monospace",
            RadiusSm: "6px",
            RadiusMd: "10px",
            RadiusLg: "16px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                Warm Paper brings calm editorial readability to essays, strategy decks, and collaborative tools. Generous breathing room and organic radii soften structured layouts without losing precision.

                ## 2. Do's & Don'ts

                - **Do** leave at least 24px breathing room around primary content blocks.
                - **Don't** pair cold neon hues with warm alabaster surfaces.
                """),
        new(
            Id: "high-contrast-mono",
            DisplayName: "High-Contrast Mono",
            Summary: "Stark black-and-white contrast exceeding WCAG AAA, razor-sharp 2px geometry, and zero visual noise.",
            Mood: "Brutalist · Accessible · Typographic",
            AccentHex: "#111111",
            Light: new(
                Surface: "#FFFFFF",
                SurfaceElevated: "#F7F7F7",
                SurfaceSubtle: "#EDEDED",
                Ink: "#0A0A0A",
                InkMuted: "#4A4A4A",
                Accent: "#111111",
                OnAccent: "#FFFFFF",
                Secondary: "#333333",
                Border: "#C8C8C8",
                BorderStrong: "#595959",
                Success: "#115E34",
                Warning: "#854D0E",
                Danger: "#991B1B",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#0A0A0A",
                SurfaceElevated: "#141414",
                SurfaceSubtle: "#1F1F1F",
                Ink: "#FFFFFF",
                InkMuted: "#B8B8B8",
                Accent: "#FFFFFF",
                OnAccent: "#0A0A0A",
                Secondary: "#D4D4D4",
                Border: "#3A3A3A",
                BorderStrong: "#9E9E9E",
                Success: "#4ADE80",
                Warning: "#FACC15",
                Danger: "#F87171",
                OnDanger: "#0A0A0A"),
            DisplayFont: "\"Helvetica Neue\", \"Inter\", Arial, sans-serif",
            BodyFont: "\"Inter\", \"Helvetica Neue\", system-ui, sans-serif",
            MonoFont: "\"IBM Plex Mono\", \"Cascadia Mono\", ui-monospace, monospace",
            RadiusSm: "0px",
            RadiusMd: "2px",
            RadiusLg: "4px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                Stripped to pure signal: black, white, crisp 1px borders, and disciplined typographic weight. Every primary text pairing targets WCAG AAA (>= 7:1).

                ## 2. Do's & Don'ts

                - **Do** communicate hierarchy through size, weight, uppercase micro-labels, and inverted badges.
                - **Don't** introduce blurred shadows or pastel tints.
                """),
        new(
            Id: "executive-deck",
            DisplayName: "Executive Deck",
            Summary: "Boardroom navy ink, crisp white slides, warm amber gold highlight, and confident presentation typography.",
            Mood: "Executive · Authoritative · Presentation-first",
            AccentHex: "#1B3A6B",
            Light: new(
                Surface: "#FFFFFF",
                SurfaceElevated: "#F5F7FA",
                SurfaceSubtle: "#EAEFF5",
                Ink: "#10203A",
                InkMuted: "#4A5C78",
                Accent: "#1B3A6B",
                OnAccent: "#FFFFFF",
                Secondary: "#9E630B",
                Border: "#D1DAE6",
                BorderStrong: "#6D7E99",
                Success: "#176B4B",
                Warning: "#9A5B06",
                Danger: "#B42318",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#0E1729",
                SurfaceElevated: "#16233D",
                SurfaceSubtle: "#1E2F50",
                Ink: "#F3F6FB",
                InkMuted: "#A5B5CF",
                Accent: "#E5B454",
                OnAccent: "#0E1729",
                Secondary: "#6DA8F2",
                Border: "#2A3D61",
                BorderStrong: "#8298BF",
                Success: "#4CC997",
                Warning: "#F2C15A",
                Danger: "#F97066",
                OnDanger: "#0E1729"),
            DisplayFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            BodyFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            MonoFont: "\"JetBrains Mono\", ui-monospace, monospace",
            RadiusSm: "4px",
            RadiusMd: "8px",
            RadiusLg: "12px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                Tuned specifically for board decks, quarterly reviews, and executive reports. Large KPI numerals, clear chart palettes, and clean two-column slide grids stay crisp even at thumbnail scale.

                ## 2. Do's & Don'ts

                - **Do** limit each slide to one core claim and at most 3 data series.
                - **Don't** shrink slide body copy below 18px equivalent on 16:9 canvases.
                """),
        new(
            Id: "clean-product",
            DisplayName: "Clean Product",
            Summary: "Balanced SaaS product neutral surfaces, crisp slate typography, accessible cobalt accent, and comfortable interactive controls.",
            Mood: "Product · Structured · Dependable",
            AccentHex: "#2563C9",
            Light: new(
                Surface: "#F8FAFC",
                SurfaceElevated: "#FFFFFF",
                SurfaceSubtle: "#EFF3F8",
                Ink: "#0F172A",
                InkMuted: "#4B596E",
                Accent: "#2563C9",
                OnAccent: "#FFFFFF",
                Secondary: "#5B46C6",
                Border: "#D6DFEA",
                BorderStrong: "#6E7F96",
                Success: "#18794E",
                Warning: "#9A5D00",
                Danger: "#C62828",
                OnDanger: "#FFFFFF"),
            Dark: new(
                Surface: "#11161F",
                SurfaceElevated: "#19212E",
                SurfaceSubtle: "#222C3D",
                Ink: "#F1F5F9",
                InkMuted: "#9BA9BD",
                Accent: "#66A3FF",
                OnAccent: "#0D1520",
                Secondary: "#A594FF",
                Border: "#2D394C",
                BorderStrong: "#8293AB",
                Success: "#46C98B",
                Warning: "#F2B84B",
                Danger: "#F87171",
                OnDanger: "#11161F"),
            DisplayFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            BodyFont: "\"Inter\", \"Segoe UI\", system-ui, sans-serif",
            MonoFont: "\"JetBrains Mono\", ui-monospace, monospace",
            RadiusSm: "4px",
            RadiusMd: "6px",
            RadiusLg: "10px",
            GuidelinesProse: """
                ## 1. Design Thesis & Visual Direction

                A balanced, dependable foundation for web applications, admin dashboards, and interactive prototypes. Emphasizes scannable density, unmistakable focus rings, and consistent form alignment.

                ## 2. Do's & Don'ts

                - **Do** keep form inputs, buttons, and selects aligned on a 32px / 36px height grid.
                - **Don't** omit visible keyboard focus outlines on interactive controls.
                """),
    ];

    /// <summary>Preset id representing an empty starter design system (default when creating a new design system).</summary>
    public const string BlankPresetId = "blank";

    /// <summary>Finds a starter preset by id (case-insensitive), falling back to <see cref="DefaultPresetId"/> when null.</summary>
    public static PresetDefinition Find(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return All[0];
        return All.FirstOrDefault(p => string.Equals(p.Id, presetId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown design system preset `{presetId}`. Available presets: `{BlankPresetId}`, {string.Join(", ", All.Select(static p => $"`{p.Id}`"))}.", nameof(presetId));
    }

    /// <summary>Returns true when <paramref name="presetId"/> requests an empty (blank) design system.</summary>
    public static bool IsBlank(string? presetId)
        => string.IsNullOrWhiteSpace(presetId) || string.Equals(presetId.Trim(), BlankPresetId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes a clean, empty canonical design-system skeleton (or imports only the tokens/prose parsed from
    /// <paramref name="imported"/> without adding unwanted sample tokens or components).
    /// </summary>
    public static void ScaffoldEmpty(string folder, string title, DesignSystemMarkdown.ImportedDesignMarkdown? imported = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Directory.CreateDirectory(Path.Combine(folder, "tokens", "modes"));
        Directory.CreateDirectory(Path.Combine(folder, "patterns"));
        Directory.CreateDirectory(Path.Combine(folder, "components"));
        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        Directory.CreateDirectory(Path.Combine(folder, "docs"));

        // 1. tokens/base.tokens.json (empty object, or strictly imported tokens if DESIGN.md provided them)
        var root = new JsonObject();
        if (imported is not null)
        {
            if (imported.Colors.Count > 0)
            {
                var colorGroup = new JsonObject { ["$type"] = "color" };
                foreach (var (fullPath, hex) in imported.Colors.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    var key = fullPath.StartsWith("color.", StringComparison.Ordinal) ? fullPath["color.".Length..] : fullPath;
                    AddColor(colorGroup, key, hex, null, "import:DESIGN.md");
                }
                root["color"] = colorGroup;
            }
            if (imported.Fonts.Count > 0)
            {
                var fontGroup = new JsonObject { ["$type"] = "fontFamily" };
                foreach (var (fullPath, stack) in imported.Fonts.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    var key = fullPath.StartsWith("font.", StringComparison.Ordinal) ? fullPath["font.".Length..] : fullPath;
                    AddSimple(fontGroup, $"font.{key}", key, stack, null, "import:DESIGN.md");
                }
                root["font"] = fontGroup;
            }
            if (imported.Radii.Count > 0)
            {
                var radiusGroup = new JsonObject { ["$type"] = "dimension" };
                foreach (var (fullPath, val) in imported.Radii.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    var key = fullPath.StartsWith("radius.", StringComparison.Ordinal) ? fullPath["radius.".Length..] : fullPath;
                    AddSimple(radiusGroup, $"radius.{key}", key, val, null, "import:DESIGN.md");
                }
                root["radius"] = radiusGroup;
            }
        }

        File.WriteAllText(
            Path.Combine(folder, "tokens", "base.tokens.json"),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
            utf8);

        // 2. tokens/modes/dark.tokens.json (ready for dark-mode overrides)
        File.WriteAllText(Path.Combine(folder, "tokens", "modes", "dark.tokens.json"), "{}\n", utf8);

        // 3. tokens/theme.resolver.json
        var resolver = new DesignSystemResolverFile
        {
            SchemaVersion = 1,
            DefaultMode = "light",
            BaseSets = ["tokens/base.tokens.json"],
            Modes = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["light"] = [],
                ["dark"] = ["tokens/modes/dark.tokens.json"],
            },
        };
        DesignSystemTokens.WriteResolver(folder, resolver);

        // 4. patterns/deck.json (empty masters until authored)
        var deck = new DesignSystemDeckPatterns
        {
            SchemaVersion = 1,
            SlideWidth = 1920,
            SlideHeight = 1080,
            MarginX = 96,
            MarginY = 72,
            ChartSeries = [],
            Masters = [],
        };
        File.WriteAllText(Path.Combine(folder, "patterns", "deck.json"),
            JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns) + "\n", utf8);

        // 5. assets/catalog.json
        var assets = new DesignSystemAssetCatalog { SchemaVersion = 1, Assets = [] };
        File.WriteAllText(Path.Combine(folder, "assets", "catalog.json"),
            JsonSerializer.Serialize(assets, DesignSystemJsonContext.Default.DesignSystemAssetCatalog) + "\n", utf8);

        // 6. DESIGN.md
        var prose = imported is { ProseBody.Length: > 0 }
            ? imported.ProseBody
            : $"# {title}\n\nDescribe your visual direction, brand principles, color rules, and typography guidance here.\n";
        File.WriteAllText(Path.Combine(folder, DesignSystemMarkdown.FileName), prose, utf8);
    }

    /// <summary>Writes all canonical source files for a new design-system artifact from <paramref name="preset"/>.</summary>
    public static void Scaffold(string folder, string title, PresetDefinition preset, DesignSystemMarkdown.ImportedDesignMarkdown? imported = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Directory.CreateDirectory(Path.Combine(folder, "tokens", "modes"));
        Directory.CreateDirectory(Path.Combine(folder, "patterns"));
        Directory.CreateDirectory(Path.Combine(folder, "components"));
        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        Directory.CreateDirectory(Path.Combine(folder, "docs"));

        var provenance = imported is null ? $"preset:{preset.Id}" : "import:DESIGN.md";

        // 1. tokens/base.tokens.json (Light / default mode + typography + spacing + radius + shadow)
        var baseJson = BuildBaseTokensJson(preset, provenance, imported);
        File.WriteAllText(Path.Combine(folder, "tokens", "base.tokens.json"), baseJson, utf8);

        // 2. tokens/modes/dark.tokens.json
        var darkJson = BuildDarkModeTokensJson(preset, provenance);
        File.WriteAllText(Path.Combine(folder, "tokens", "modes", "dark.tokens.json"), darkJson, utf8);

        // 3. tokens/theme.resolver.json (W3C DTCG 2025.10 local Resolver format)
        var resolver = new DesignSystemResolverFile
        {
            SchemaVersion = 1,
            DefaultMode = "light",
            BaseSets = ["tokens/base.tokens.json"],
            Modes = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["light"] = [],
                ["dark"] = ["tokens/modes/dark.tokens.json"],
            },
        };
        DesignSystemTokens.WriteResolver(folder, resolver);

        // 4. patterns/deck.json
        var deck = DefaultDeckPatterns(title);
        File.WriteAllText(Path.Combine(folder, "patterns", "deck.json"),
            JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns) + "\n", utf8);

        // 5. Declarative Shadow-DOM component recipes
        foreach (var recipe in DefaultComponentRecipes())
        {
            File.WriteAllText(Path.Combine(folder, "components", $"{recipe.Id}.json"),
                JsonSerializer.Serialize(recipe, DesignSystemJsonContext.Default.DesignSystemComponentRecipe) + "\n", utf8);
        }

        // 6. assets/catalog.json
        var assets = new DesignSystemAssetCatalog { SchemaVersion = 1, Assets = [] };
        File.WriteAllText(Path.Combine(folder, "assets", "catalog.json"),
            JsonSerializer.Serialize(assets, DesignSystemJsonContext.Default.DesignSystemAssetCatalog) + "\n", utf8);

        // 7. DESIGN.md (initial prose; compiler immediately syncs YAML front matter)
        var prose = imported is { ProseBody.Length: > 0 } ? imported.ProseBody : $"# {title}\n\n{preset.Summary}\n\n{preset.GuidelinesProse}\n";
        File.WriteAllText(Path.Combine(folder, DesignSystemMarkdown.FileName), prose, utf8);
    }

    private static string BuildBaseTokensJson(PresetDefinition preset, string provenance, DesignSystemMarkdown.ImportedDesignMarkdown? imported)
    {
        string ColorVal(string key, string fallback) => imported?.Colors.TryGetValue($"color.{key}", out var v) == true ? v : fallback;
        string FontVal(string key, string fallback) => imported?.Fonts.TryGetValue($"font.{key}", out var v) == true ? v : fallback;

        var p = preset.Light;
        var colorGroup = new JsonObject { ["$type"] = "color" };
        AddColor(colorGroup, "surface", ColorVal("surface", p.Surface), "Primary page and canvas background.", provenance);
        AddColor(colorGroup, "surface-elevated", ColorVal("surface-elevated", p.SurfaceElevated), "Cards, panels, and elevated surfaces.", provenance);
        AddColor(colorGroup, "surface-subtle", ColorVal("surface-subtle", p.SurfaceSubtle), "Subtle secondary surface fill.", provenance);
        AddColor(colorGroup, "ink", ColorVal("ink", p.Ink), "Primary body and headline ink.", provenance, "color.surface", "normal-text");
        AddColor(colorGroup, "ink-muted", ColorVal("ink-muted", p.InkMuted), "Secondary captions and helper copy.", provenance, "color.surface", "normal-text");
        AddColor(colorGroup, "accent", ColorVal("accent", p.Accent), "Primary brand action and focal highlight.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "on-accent", ColorVal("on-accent", p.OnAccent), "Foreground text/icons on primary accent.", provenance, "color.accent", "normal-text");
        AddColor(colorGroup, "secondary", ColorVal("secondary", p.Secondary), "Secondary accent for charts and supporting highlights.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "border", ColorVal("border", p.Border), "Hairline structural dividers and card strokes.", provenance);
        AddColor(colorGroup, "border-strong", ColorVal("border-strong", p.BorderStrong), "Interactive input borders and focus baselines.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "success", ColorVal("success", p.Success), "Positive confirmation and healthy status.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "warning", ColorVal("warning", p.Warning), "Caution and advisory status.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "danger", ColorVal("danger", p.Danger), "Destructive actions and error states.", provenance, "color.surface", "ui");
        AddColor(colorGroup, "on-danger", ColorVal("on-danger", p.OnDanger), "Foreground text/icons on danger fill.", provenance, "color.danger", "normal-text");

        // Semantic alias roles showing DTCG alias chains cleanly
        AddColor(colorGroup, "on-surface", "{color.ink}", "Semantic alias for primary text on surface.", provenance, "color.surface", "normal-text");
        AddColor(colorGroup, "action", "{color.accent}", "Semantic alias for primary interactive action.", provenance, "color.surface", "ui");

        var fontGroup = new JsonObject { ["$type"] = "fontFamily" };
        AddSimple(fontGroup, "font.display", "display", FontVal("display", preset.DisplayFont), "Headline and editorial display stack.", provenance);
        AddSimple(fontGroup, "font.body", "body", FontVal("body", preset.BodyFont), "Primary reading and UI interface stack.", provenance);
        AddSimple(fontGroup, "font.mono", "mono", FontVal("mono", preset.MonoFont), "Code, telemetry, and tabular numeric stack.", provenance);

        var typeGroup = new JsonObject { ["$type"] = "typography" };
        AddTypography(typeGroup, "display", "{font.display}", "40px", 700, 1.12, "-0.025em", "Hero titles and deck covers.", provenance);
        AddTypography(typeGroup, "heading", "{font.display}", "24px", 650, 1.25, "-0.015em", "Section titles and card headings.", provenance);
        AddTypography(typeGroup, "subheading", "{font.body}", "18px", 600, 1.35, "-0.01em", "Subheadings and grouped panel titles.", provenance);
        AddTypography(typeGroup, "body", "{font.body}", "15px", 400, 1.55, "0em", "Primary reading paragraphs and descriptions.", provenance);
        AddTypography(typeGroup, "caption", "{font.body}", "12px", 500, 1.4, "0.02em", "Metadata, axis ticks, and helper captions.", provenance);
        AddTypography(typeGroup, "code", "{font.mono}", "13px", 400, 1.5, "0em", "Inline code, values, and tabular numbers.", provenance);

        var spaceGroup = new JsonObject { ["$type"] = "dimension" };
        AddSimple(spaceGroup, "space.xs", "xs", "4px", "Micro gap inside compact controls.", provenance);
        AddSimple(spaceGroup, "space.sm", "sm", "8px", "Tight sibling spacing.", provenance);
        AddSimple(spaceGroup, "space.md", "md", "16px", "Standard container padding and flow gap.", provenance);
        AddSimple(spaceGroup, "space.lg", "lg", "24px", "Card padding and group separation.", provenance);
        AddSimple(spaceGroup, "space.xl", "xl", "40px", "Section rhythm.", provenance);
        AddSimple(spaceGroup, "space.2xl", "2xl", "64px", "Hero and page margins.", provenance);

        var radiusGroup = new JsonObject { ["$type"] = "dimension" };
        AddSimple(radiusGroup, "radius.sm", "sm", preset.RadiusSm, "Compact tags and inputs.", provenance);
        AddSimple(radiusGroup, "radius.md", "md", preset.RadiusMd, "Buttons and cards.", provenance);
        AddSimple(radiusGroup, "radius.lg", "lg", preset.RadiusLg, "Modals, panels, and hero containers.", provenance);
        AddSimple(radiusGroup, "radius.pill", "pill", "999px", "Pill badges and segmented controls.", provenance);

        var shadowGroup = new JsonObject { ["$type"] = "shadow" };
        AddShadow(shadowGroup, "sm", "0px", "1px", "2px", "0px", "rgba(15, 23, 42, 0.08)", "Subtle surface lift.", provenance);
        AddShadow(shadowGroup, "md", "0px", "6px", "18px", "-4px", "rgba(15, 23, 42, 0.14)", "Floating popover and card emphasis.", provenance);
        AddShadow(shadowGroup, "lg", "0px", "16px", "36px", "-8px", "rgba(15, 23, 42, 0.22)", "Dialog and modal elevation.", provenance);

        var root = new JsonObject
        {
            ["color"] = colorGroup,
            ["font"] = fontGroup,
            ["typography"] = typeGroup,
            ["space"] = spaceGroup,
            ["radius"] = radiusGroup,
            ["shadow"] = shadowGroup,
        };

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static string BuildDarkModeTokensJson(PresetDefinition preset, string provenance)
    {
        var d = preset.Dark;
        var colorGroup = new JsonObject { ["$type"] = "color" };
        AddColor(colorGroup, "surface", d.Surface, null, provenance);
        AddColor(colorGroup, "surface-elevated", d.SurfaceElevated, null, provenance);
        AddColor(colorGroup, "surface-subtle", d.SurfaceSubtle, null, provenance);
        AddColor(colorGroup, "ink", d.Ink, null, provenance);
        AddColor(colorGroup, "ink-muted", d.InkMuted, null, provenance);
        AddColor(colorGroup, "accent", d.Accent, null, provenance);
        AddColor(colorGroup, "on-accent", d.OnAccent, null, provenance);
        AddColor(colorGroup, "secondary", d.Secondary, null, provenance);
        AddColor(colorGroup, "border", d.Border, null, provenance);
        AddColor(colorGroup, "border-strong", d.BorderStrong, null, provenance);
        AddColor(colorGroup, "success", d.Success, null, provenance);
        AddColor(colorGroup, "warning", d.Warning, null, provenance);
        AddColor(colorGroup, "danger", d.Danger, null, provenance);
        AddColor(colorGroup, "on-danger", d.OnDanger, null, provenance);

        var shadowGroup = new JsonObject { ["$type"] = "shadow" };
        AddShadow(shadowGroup, "sm", "0px", "1px", "3px", "0px", "rgba(0, 0, 0, 0.35)", null, provenance);
        AddShadow(shadowGroup, "md", "0px", "8px", "24px", "-4px", "rgba(0, 0, 0, 0.50)", null, provenance);
        AddShadow(shadowGroup, "lg", "0px", "18px", "42px", "-8px", "rgba(0, 0, 0, 0.65)", null, provenance);

        var root = new JsonObject
        {
            ["color"] = colorGroup,
            ["shadow"] = shadowGroup,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static void AddColor(JsonObject group, string name, string value, string? description, string provenance, string? contrastAgainst = null, string? contrastRole = null)
    {
        var path = $"color.{name}";
        var ext = new JsonObject
        {
            ["id"] = DesignSystemTokens.DeterministicIdForPath(path),
            ["provenance"] = provenance,
        };
        if (contrastAgainst is not null) ext["contrastAgainst"] = contrastAgainst;
        if (contrastRole is not null) ext["contrastRole"] = contrastRole;

        var obj = new JsonObject { ["$value"] = value };
        if (description is not null) obj["$description"] = description;
        obj["$extensions"] = new JsonObject { [DesignSystemTokens.ExtensionKey] = ext };
        group[name] = obj;
    }

    private static void AddSimple(JsonObject group, string fullPath, string name, string value, string? description, string provenance)
    {
        var obj = new JsonObject { ["$value"] = value };
        if (description is not null) obj["$description"] = description;
        obj["$extensions"] = new JsonObject
        {
            [DesignSystemTokens.ExtensionKey] = new JsonObject
            {
                ["id"] = DesignSystemTokens.DeterministicIdForPath(fullPath),
                ["provenance"] = provenance,
            },
        };
        group[name] = obj;
    }

    private static void AddTypography(JsonObject group, string name, string family, string size, int weight, double lineHeight, string tracking, string description, string provenance)
    {
        var path = $"typography.{name}";
        group[name] = new JsonObject
        {
            ["$value"] = new JsonObject
            {
                ["fontFamily"] = family,
                ["fontSize"] = size,
                ["fontWeight"] = weight,
                ["lineHeight"] = lineHeight,
                ["letterSpacing"] = tracking,
            },
            ["$description"] = description,
            ["$extensions"] = new JsonObject
            {
                [DesignSystemTokens.ExtensionKey] = new JsonObject
                {
                    ["id"] = DesignSystemTokens.DeterministicIdForPath(path),
                    ["provenance"] = provenance,
                },
            },
        };
    }

    private static void AddShadow(JsonObject group, string name, string ox, string oy, string blur, string spread, string color, string? description, string provenance)
    {
        var path = $"shadow.{name}";
        var obj = new JsonObject
        {
            ["$value"] = new JsonObject
            {
                ["offsetX"] = ox,
                ["offsetY"] = oy,
                ["blur"] = blur,
                ["spread"] = spread,
                ["color"] = color,
            },
        };
        if (description is not null) obj["$description"] = description;
        obj["$extensions"] = new JsonObject
        {
            [DesignSystemTokens.ExtensionKey] = new JsonObject
            {
                ["id"] = DesignSystemTokens.DeterministicIdForPath(path),
                ["provenance"] = provenance,
            },
        };
        group[name] = obj;
    }

    private static DesignSystemDeckPatterns DefaultDeckPatterns(string title) => new()
    {
        SchemaVersion = 1,
        SlideWidth = 1920,
        SlideHeight = 1080,
        MarginX = 96,
        MarginY = 72,
        ChartSeries = ["color.accent", "color.secondary", "color.success", "color.warning", "color.danger", "color.ink-muted"],
        Masters =
        [
            new() { Id = "title", Name = "Title Cover", Layout = "title", Tone = "surface", SampleHeading = title, SampleBody = "Quarterly Architecture & Product Review · 2026" },
            new() { Id = "section", Name = "Section Divider", Layout = "section", Tone = "accent-invert", SampleHeading = "02 · System Foundations", SampleBody = "Consistent tokens across apps, reports, and decks." },
            new() { Id = "content-chart", Name = "Metric + Chart", Layout = "content-chart", Tone = "surface", SampleHeading = "Retention lifted +18.4% after redesign", SampleBody = "Weekly active cohorts across 4 quarters." },
            new() { Id = "two-column", Name = "Two-Column Comparison", Layout = "two-column", Tone = "surface-elevated", SampleHeading = "Before vs. After Token Adoption", SampleBody = "Zero hardcoded colors · 100% WCAG AA verified." },
            new() { Id = "table", Name = "Structured Table", Layout = "table", Tone = "surface", SampleHeading = "Release Readiness Matrix", SampleBody = "Audit metrics across desktop, web, and print." },
            new() { Id = "quote", Name = "Editorial Quote", Layout = "quote", Tone = "surface-elevated", SampleHeading = "\"Good design is as little design as possible.\"", SampleBody = "— Design System Principle 01" },
        ],
    };

    private static IReadOnlyList<DesignSystemComponentRecipe> DefaultComponentRecipes() =>
    [
        new()
        {
            Id = "button",
            Name = "Button",
            Category = "Actions",
            Description = "Primary, secondary, ghost, and danger triggers across interactive states.",
            States = ["rest", "hover", "focus", "disabled"],
            Css = """
                :host { display: block; font-family: var(--ds-font-body); }
                .btn { display: inline-flex; align-items: center; justify-content: center; gap: 6px; padding: 8px 14px; border-radius: var(--ds-radius-md); font: 600 13px/1 var(--ds-font-body); border: 1px solid transparent; cursor: pointer; transition: filter 120ms ease, background 120ms ease, border-color 120ms ease; }
                .btn:focus-visible, .btn[data-state="focus"] { outline: 2px solid var(--ds-color-accent); outline-offset: 2px; }
                .btn:disabled, .btn[data-state="disabled"] { opacity: 0.45; cursor: not-allowed; }
                .btn-primary { background: var(--ds-color-accent); color: var(--ds-color-on-accent); }
                .btn-primary:hover, .btn-primary[data-state="hover"] { filter: brightness(0.92); }
                .btn-secondary { background: var(--ds-color-surface-elevated); color: var(--ds-color-ink); border-color: var(--ds-color-border-strong); }
                .btn-secondary:hover, .btn-secondary[data-state="hover"] { background: var(--ds-color-surface-subtle); }
                .btn-ghost { background: transparent; color: var(--ds-color-ink); }
                .btn-ghost:hover, .btn-ghost[data-state="hover"] { background: var(--ds-color-surface-subtle); }
                .btn-danger { background: var(--ds-color-danger); color: var(--ds-color-on-danger); }
                """,
            Variants =
            [
                new() { Id = "primary", Label = "Primary", Root = new() { Tag = "button", ClassName = "btn btn-primary", Text = "Publish System", Attributes = new() { ["type"] = "button" } } },
                new() { Id = "secondary", Label = "Secondary", Root = new() { Tag = "button", ClassName = "btn btn-secondary", Text = "Export Tokens", Attributes = new() { ["type"] = "button" } } },
                new() { Id = "ghost", Label = "Ghost", Root = new() { Tag = "button", ClassName = "btn btn-ghost", Text = "View Audit", Attributes = new() { ["type"] = "button" } } },
                new() { Id = "danger", Label = "Danger", Root = new() { Tag = "button", ClassName = "btn btn-danger", Text = "Delete Mode", Attributes = new() { ["type"] = "button" } } },
            ],
        },
        new()
        {
            Id = "text-field",
            Name = "Text Field",
            Category = "Inputs",
            Description = "Labeled single-line text input with clear border contrast, focus ring, and error state.",
            States = ["rest", "focus", "error", "disabled"],
            Css = """
                :host { display: block; font-family: var(--ds-font-body); }
                .field { display: flex; flex-direction: column; gap: 5px; max-width: 260px; }
                .label { font: 600 12px/1.2 var(--ds-font-body); color: var(--ds-color-ink); }
                .input { padding: 8px 10px; border-radius: var(--ds-radius-sm); border: 1px solid var(--ds-color-border-strong); background: var(--ds-color-surface-elevated); color: var(--ds-color-ink); font: 400 13px/1.4 var(--ds-font-body); }
                .input:focus, .input[data-state="focus"] { outline: 2px solid var(--ds-color-accent); outline-offset: 1px; border-color: var(--ds-color-accent); }
                .input[aria-invalid="true"] { border-color: var(--ds-color-danger); }
                .hint { font: 400 11px/1.3 var(--ds-font-body); color: var(--ds-color-ink-muted); }
                .hint-error { color: var(--ds-color-danger); }
                """,
            Variants =
            [
                new()
                {
                    Id = "default",
                    Label = "Default",
                    Root = new()
                    {
                        Tag = "div",
                        ClassName = "field",
                        Children =
                        [
                            new() { Tag = "label", ClassName = "label", Text = "Token name" },
                            new() { Tag = "input", ClassName = "input", Attributes = new() { ["type"] = "text", ["value"] = "color.accent", ["aria-label"] = "Token name" } },
                            new() { Tag = "small", ClassName = "hint", Text = "Dot-separated lowercase DTCG path." },
                        ],
                    },
                },
                new()
                {
                    Id = "error",
                    Label = "Validation Error",
                    Root = new()
                    {
                        Tag = "div",
                        ClassName = "field",
                        Children =
                        [
                            new() { Tag = "label", ClassName = "label", Text = "Contrast pair" },
                            new() { Tag = "input", ClassName = "input", Attributes = new() { ["type"] = "text", ["value"] = "#9CA3AF", ["aria-invalid"] = "true", ["aria-label"] = "Contrast pair" } },
                            new() { Tag = "small", ClassName = "hint hint-error", Text = "Below WCAG 2.2 AA 4.5:1 threshold." },
                        ],
                    },
                },
            ],
        },
        new()
        {
            Id = "card",
            Name = "Surface Card",
            Category = "Surfaces",
            Description = "Structured content container using surface elevation, hairline border, and token spacing.",
            States = ["rest"],
            Css = """
                :host { display: block; font-family: var(--ds-font-body); }
                .card { padding: var(--ds-space-md); border-radius: var(--ds-radius-lg); background: var(--ds-color-surface-elevated); border: 1px solid var(--ds-color-border); box-shadow: var(--ds-shadow-sm); color: var(--ds-color-ink); }
                .eyebrow { font: 600 11px/1 var(--ds-font-mono); letter-spacing: 0.06em; text-transform: uppercase; color: var(--ds-color-accent); margin-bottom: 6px; }
                .title { font: 600 16px/1.3 var(--ds-font-display); margin: 0 0 6px 0; }
                .body { font: 400 13px/1.5 var(--ds-font-body); color: var(--ds-color-ink-muted); margin: 0; }
                """,
            Variants =
            [
                new()
                {
                    Id = "default",
                    Label = "Metric Card",
                    Root = new()
                    {
                        Tag = "div",
                        ClassName = "card",
                        Children =
                        [
                            new() { Tag = "div", ClassName = "eyebrow", Text = "TOKEN COVERAGE" },
                            new() { Tag = "h4", ClassName = "title", Text = "98.4% semantic adoption" },
                            new() { Tag = "p", ClassName = "body", Text = "Every production surface resolves through canonical light and dark aliases." },
                        ],
                    },
                },
            ],
        },
        new()
        {
            Id = "badge",
            Name = "Status Badge",
            Category = "Feedback",
            Description = "Compact pill indicators for semantic status and audit grades.",
            States = ["rest"],
            Css = """
                :host { display: block; font-family: var(--ds-font-body); }
                .row { display: flex; flex-wrap: wrap; gap: 8px; }
                .badge { display: inline-flex; align-items: center; padding: 3px 10px; border-radius: var(--ds-radius-pill); font: 600 11px/1.4 var(--ds-font-mono); border: 1px solid var(--ds-color-border); background: var(--ds-color-surface-subtle); color: var(--ds-color-ink); }
                .badge-accent { background: var(--ds-color-accent); color: var(--ds-color-on-accent); border-color: transparent; }
                .badge-success { border-color: var(--ds-color-success); color: var(--ds-color-success); background: transparent; }
                .badge-danger { border-color: var(--ds-color-danger); color: var(--ds-color-danger); background: transparent; }
                """,
            Variants =
            [
                new()
                {
                    Id = "all",
                    Label = "Status Set",
                    Root = new()
                    {
                        Tag = "div",
                        ClassName = "row",
                        Children =
                        [
                            new() { Tag = "span", ClassName = "badge badge-accent", Text = "PRIMARY" },
                            new() { Tag = "span", ClassName = "badge badge-success", Text = "WCAG AA PASS" },
                            new() { Tag = "span", ClassName = "badge badge-danger", Text = "CONFLICT" },
                            new() { Tag = "span", ClassName = "badge", Text = "PINNED" },
                        ],
                    },
                },
            ],
        },
    ];
}
