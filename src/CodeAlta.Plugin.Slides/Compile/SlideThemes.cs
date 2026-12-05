using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>The seven paint roles of a deck theme in one mode (<c>light</c> or <c>dark</c>).</summary>
public sealed record SlideThemePalette(
    string Surface,
    string SurfaceAlt,
    string Ink,
    string InkMuted,
    string Accent,
    string OnAccent,
    string Border);

/// <summary>Curated standalone deck theme (a palette per mode and typography) used when no external <c>design-system</c> is bound.</summary>
public sealed record SlideThemeDefinition(
    string Id,
    string DisplayName,
    string DefaultMode,
    SlideThemePalette Dark,
    SlideThemePalette Light,
    string FontDisplay,
    string FontBody,
    string FontMono)
{
    /// <summary>Gets the palette of a mode; any value other than <c>light</c> or <c>dark</c> gives the palette of <see cref="DefaultMode"/>.</summary>
    public SlideThemePalette PaletteFor(string? mode)
        => string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase) ? Light
            : string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase) ? Dark
            : string.Equals(DefaultMode, "light", StringComparison.OrdinalIgnoreCase) ? Light : Dark;
}

/// <summary>Built-in standalone themes and deterministic <c>@layer</c> CSS cascade emitter.</summary>
public static class SlideThemes
{
    private const string SansDisplay = "'Segoe UI', -apple-system, 'SF Pro Display', 'Helvetica Neue', system-ui, sans-serif";
    private const string SansBody = "'Segoe UI', -apple-system, 'SF Pro Text', 'Helvetica Neue', system-ui, sans-serif";
    private const string Mono = "'Cascadia Code', 'Cascadia Mono', ui-monospace, 'SF Mono', SFMono-Regular, Menlo, Consolas, monospace";

    private static readonly System.Collections.Frozen.FrozenDictionary<string, SlideThemeDefinition> Themes = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(
        new KeyValuePair<string, SlideThemeDefinition>[]
        {
            new("editorial-dark", new(
                Id: "editorial-dark", DisplayName: "Editorial Dark", DefaultMode: "dark",
                Dark: new("#0F172A", "#1E293B", "#F8FAFC", "#A3B1C6", "#38BDF8", "#082F49", "#334155"),
                Light: new("#F8FAFC", "#E9EEF5", "#0F172A", "#475569", "#0369A1", "#FFFFFF", "#CBD5E1"),
                FontDisplay: SansDisplay, FontBody: SansBody, FontMono: Mono)),
            new("swiss-paper", new(
                Id: "swiss-paper", DisplayName: "Swiss Paper", DefaultMode: "light",
                Dark: new("#141311", "#24221E", "#FAF9F6", "#B5AFA5", "#F87171", "#2B0B0B", "#3D3A34"),
                Light: new("#FAF9F6", "#EFECE6", "#111827", "#4B5563", "#DC2626", "#FFFFFF", "#D6D3CD"),
                FontDisplay: "'Segoe UI', 'Helvetica Neue', Helvetica, Arial, sans-serif",
                FontBody: "'Segoe UI', 'Helvetica Neue', Helvetica, Arial, sans-serif",
                FontMono: Mono)),
            new("midnight-tech", new(
                Id: "midnight-tech", DisplayName: "Midnight Tech", DefaultMode: "dark",
                Dark: new("#09090B", "#18181B", "#FAFAFA", "#A1A1AA", "#A78BFA", "#1E1B4B", "#2E2E33"),
                Light: new("#FAFAFA", "#EFEFF2", "#09090B", "#52525B", "#6D28D9", "#FFFFFF", "#D4D4D8"),
                FontDisplay: SansDisplay, FontBody: SansBody, FontMono: Mono)),
            new("warm-canvas", new(
                Id: "warm-canvas", DisplayName: "Warm Canvas", DefaultMode: "light",
                Dark: new("#1C1917", "#292524", "#FAF5E6", "#B5ADA5", "#FBBF24", "#1C1917", "#44403C"),
                Light: new("#FFFBEB", "#FEF3C7", "#1C1917", "#57534E", "#B45309", "#FFFFFF", "#E7DFC9"),
                FontDisplay: "Georgia, 'Iowan Old Style', 'Times New Roman', serif",
                FontBody: SansBody, FontMono: Mono)),
            new("high-contrast", new(
                Id: "high-contrast", DisplayName: "High Contrast", DefaultMode: "dark",
                Dark: new("#000000", "#1A1A1A", "#FFFFFF", "#D4D4D8", "#FACC15", "#000000", "#71717A"),
                Light: new("#FFFFFF", "#EDEDED", "#000000", "#3F3F46", "#1E3A8A", "#FFFFFF", "#52525B"),
                FontDisplay: SansDisplay, FontBody: SansBody, FontMono: Mono)),
        },
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets all curated standalone theme IDs.</summary>
    public static IReadOnlyList<string> AllIds { get; } = [.. Themes.Keys];

    /// <summary>Resolves a standalone theme by id, defaulting to <c>editorial-dark</c>.</summary>
    public static SlideThemeDefinition Resolve(string? themeId)
        => !string.IsNullOrWhiteSpace(themeId) && Themes.TryGetValue(themeId.Trim(), out var found)
            ? found
            : Themes["editorial-dark"];

    /// <summary>
    /// Emits the deterministic <c>@layer</c> base stylesheet for a compiled slide frame. Colors come in two steps:
    /// the palette of the mode (<c>--slide-p-*</c>, which a bound design system overrides through <c>--ds-slide-*</c>),
    /// then the roles a slide paints with (<c>--slide-*</c>), which its tone derives from that palette so every tone
    /// keeps readable text, code and table headers.
    /// </summary>
    public static string BuildBaseCss(SlideThemeDefinition theme, int width, int height, DeckFonts? fonts = null)
    {
        var fontDisplay = !string.IsNullOrWhiteSpace(fonts?.Display) ? fonts.Display : $"var(--ds-slide-font-display, {theme.FontDisplay})";
        var fontBody = !string.IsNullOrWhiteSpace(fonts?.Body) ? fonts.Body : $"var(--ds-slide-font-body, {theme.FontBody})";
        var fontMono = !string.IsNullOrWhiteSpace(fonts?.Mono) ? fonts.Mono : $"var(--ds-slide-font-mono, {theme.FontMono})";
        var css = $$"""
        @layer slide-base, ds-tokens, ds-slides, deck-theme, slide-overrides;

        @layer slide-base {
          :root {
            --slide-w: {{width}}px;
            --slide-h: {{height}}px;
            --slide-font-display: {{fontDisplay}};
            --slide-font-body: {{fontBody}};
            --slide-font-mono: {{fontMono}};
          }
          :root, [data-ds-mode="{{(string.Equals(theme.DefaultMode, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark")}}"] {
        {{PaletteDeclarations(theme.PaletteFor(theme.DefaultMode))}}
          }
          [data-ds-mode="{{(string.Equals(theme.DefaultMode, "light", StringComparison.OrdinalIgnoreCase) ? "dark" : "light")}}"] {
        {{PaletteDeclarations(theme.PaletteFor(string.Equals(theme.DefaultMode, "light", StringComparison.OrdinalIgnoreCase) ? "dark" : "light"))}}
          }

          *, *::before, *::after { box-sizing: border-box; }
          html, body {
            margin: 0;
            padding: 0;
            width: var(--slide-w);
            height: var(--slide-h);
            overflow: hidden;
            background: var(--slide-surface);
            color: var(--slide-ink);
            font-family: var(--slide-font-body);
            font-size: 36px;
            line-height: 1.42;
            -webkit-font-smoothing: antialiased;
            text-rendering: optimizeLegibility;
          }

          .slide-root {
            position: relative;
            width: var(--slide-w);
            height: var(--slide-h);
            padding: 100px 96px 104px 96px;
            background: var(--slide-surface);
            color: var(--slide-ink);
            display: grid;
            gap: 36px 56px;
          }

          /* Tones repaint the roles from the palette of the mode, so muted text, code and table headers stay readable. */
          .slide-root[data-tone="surface-alt"] {
            --slide-surface: var(--slide-p-surface-alt);
            --slide-surface-alt: var(--slide-p-surface);
          }
          .slide-root[data-tone="accent"] {
            --slide-surface: var(--slide-p-accent);
            --slide-surface-alt: color-mix(in srgb, var(--slide-p-on-accent) 14%, var(--slide-p-accent));
            --slide-ink: var(--slide-p-on-accent);
            --slide-ink-muted: color-mix(in srgb, var(--slide-p-on-accent) 86%, var(--slide-p-accent));
            --slide-accent: var(--slide-p-on-accent);
            --slide-on-accent: var(--slide-p-accent);
            --slide-border: color-mix(in srgb, var(--slide-p-on-accent) 32%, var(--slide-p-accent));
          }
          .slide-root[data-tone="inverted"] {
            --slide-surface: var(--slide-p-ink);
            --slide-surface-alt: color-mix(in srgb, var(--slide-p-surface) 12%, var(--slide-p-ink));
            --slide-ink: var(--slide-p-surface);
            --slide-ink-muted: color-mix(in srgb, var(--slide-p-surface) 70%, var(--slide-p-ink));
            --slide-accent: color-mix(in srgb, var(--slide-p-accent) 64%, var(--slide-p-surface));
            --slide-on-accent: var(--slide-p-ink);
            --slide-border: color-mix(in srgb, var(--slide-p-surface) 26%, var(--slide-p-ink));
          }

          .slide-root h1, .slide-root h2, .slide-root h3, .slide-root h4 {
            margin: 0;
            font-family: var(--slide-font-display);
            line-height: 1.1;
            letter-spacing: -0.022em;
            text-wrap: balance;
          }
          .slide-root h1 { font-size: 76px; font-weight: 700; }
          .slide-root h2 { font-size: 50px; font-weight: 650; }
          .slide-root h3 { font-size: 42px; font-weight: 650; letter-spacing: -0.012em; }
          .slide-root h4 { font-size: 36px; font-weight: 650; letter-spacing: 0; }
          .slide-root p { margin: 0; text-wrap: pretty; }
          .slide-root strong { font-weight: 700; }
          .slide-root a {
            color: var(--slide-accent);
            text-decoration: underline;
            text-decoration-thickness: 0.06em;
            text-underline-offset: 0.18em;
          }
          .slide-root ul, .slide-root ol { margin: 0; padding-left: 1.15em; }
          .slide-root li + li { margin-top: 0.46em; }
          .slide-root li::marker { color: var(--slide-accent); }
          .slide-root li > ul, .slide-root li > ol { margin-top: 0.3em; font-size: 0.86em; }
          .slide-root li > ul li::marker, .slide-root li > ol li::marker { color: var(--slide-ink-muted); }
          .slide-root hr { margin: 0; border: 0; border-top: 2px solid var(--slide-border); }
          .slide-root code {
            font-family: var(--slide-font-mono);
            font-size: 0.84em;
            background: color-mix(in srgb, var(--slide-ink) 11%, transparent);
            padding: 0.08em 0.3em;
            border-radius: 0.24em;
          }
          .slide-root pre {
            margin: 0;
            padding: 28px 34px;
            background: var(--slide-surface-alt);
            border: 1px solid var(--slide-border);
            border-radius: 16px;
            overflow: hidden;
            font-family: var(--slide-font-mono);
            font-size: 26px;
            line-height: 1.5;
            tab-size: 4;
          }
          .slide-root pre code { font-size: inherit; background: transparent; padding: 0; border-radius: 0; }
          .slide-root blockquote {
            margin: 0;
            padding: 0.2em 0 0.2em 0.9em;
            border-left: 6px solid var(--slide-accent);
            font-size: 1.12em;
            line-height: 1.34;
          }
          .slide-root table {
            width: 100%;
            border-collapse: collapse;
            font-size: 30px;
            font-variant-numeric: tabular-nums;
          }
          .slide-root th, .slide-root td {
            padding: 16px 22px;
            border-bottom: 1px solid var(--slide-border);
            text-align: left;
            vertical-align: top;
          }
          .slide-root th {
            background: var(--slide-surface-alt);
            border-bottom-color: transparent;
            font-weight: 650;
          }
          .slide-root tr:last-child > td { border-bottom-color: transparent; }
          .slide-root img { max-width: 100%; max-height: 100%; object-fit: contain; border-radius: 10px; }
          .slide-root svg { max-width: 100%; max-height: 100%; display: block; }
          .slide-root video { max-width: 100%; max-height: 100%; border-radius: 10px; }

          /* A picture or a video whose file is not in the artifact: the slide says so. */
          .slide-missing-asset {
            display: inline-flex;
            flex-direction: column;
            align-items: center;
            justify-content: center;
            gap: 12px;
            min-width: 440px;
            min-height: 248px;
            padding: 28px 40px;
            border: 3px dashed var(--slide-border);
            border-radius: 16px;
            color: var(--slide-ink-muted);
            font-size: 26px;
            text-align: center;
          }
          .slide-root .slide-missing-asset code { font-size: 22px; }

          /* Blocks of one slot keep an even vertical rhythm whatever they are (paragraph, list, table, code, chart). */
          .slide-root [data-slot] > * + *,
          .slide-root [data-slot] > [data-alta-id]:not(.slide-node) > * + * { margin-top: 0.72em; }

          /* A chart fills the width of its slot; its viewBox scales the labels with it. */
          .slide-root .slide-chart { width: 100%; }
          .slide-root .slide-chart > svg { width: 100%; height: auto; max-height: 720px; }

          /* Language syntax highlighting (highlight.js tokens matched to each slide's dark/light mode). */
          .slide-root pre[data-code-lang] { position: relative; padding-top: 38px; }
          .slide-root pre[data-code-lang]::before {
            content: attr(data-code-lang);
            position: absolute;
            top: 12px;
            right: 20px;
            font-family: var(--slide-font-body);
            font-size: 14px;
            font-weight: 700;
            letter-spacing: 0.08em;
            text-transform: uppercase;
            color: var(--slide-ink-muted);
            opacity: 0.78;
          }
          .slide-root pre code.hljs { display: block; background: transparent; padding: 0; color: var(--slide-ink); }
          .slide-root[data-ds-mode="dark"] .hljs-keyword,
          .slide-root[data-ds-mode="dark"] .hljs-selector-tag,
          .slide-root[data-ds-mode="dark"] .hljs-meta-keyword { color: #c084fc; font-weight: 600; }
          .slide-root[data-ds-mode="dark"] .hljs-title,
          .slide-root[data-ds-mode="dark"] .hljs-title\.class_,
          .slide-root[data-ds-mode="dark"] .hljs-title\.function_,
          .slide-root[data-ds-mode="dark"] .hljs-section { color: #60a5fa; }
          .slide-root[data-ds-mode="dark"] .hljs-string,
          .slide-root[data-ds-mode="dark"] .hljs-regexp,
          .slide-root[data-ds-mode="dark"] .hljs-addition { color: #4ade80; }
          .slide-root[data-ds-mode="dark"] .hljs-number,
          .slide-root[data-ds-mode="dark"] .hljs-literal,
          .slide-root[data-ds-mode="dark"] .hljs-symbol { color: #fbbf24; }
          .slide-root[data-ds-mode="dark"] .hljs-type,
          .slide-root[data-ds-mode="dark"] .hljs-built_in,
          .slide-root[data-ds-mode="dark"] .hljs-class { color: #38bdf8; }
          .slide-root[data-ds-mode="dark"] .hljs-attr,
          .slide-root[data-ds-mode="dark"] .hljs-attribute,
          .slide-root[data-ds-mode="dark"] .hljs-property { color: #93c5fd; }
          .slide-root[data-ds-mode="dark"] .hljs-comment,
          .slide-root[data-ds-mode="dark"] .hljs-quote { color: #94a3b8; font-style: italic; }
          .slide-root[data-ds-mode="dark"] .hljs-variable,
          .slide-root[data-ds-mode="dark"] .hljs-params,
          .slide-root[data-ds-mode="dark"] .hljs-meta { color: #f472b6; }
          .slide-root[data-ds-mode="dark"] .hljs-deletion { color: #f87171; }

          .slide-root[data-ds-mode="light"] .hljs-keyword,
          .slide-root[data-ds-mode="light"] .hljs-selector-tag,
          .slide-root[data-ds-mode="light"] .hljs-meta-keyword { color: #7c3aed; font-weight: 600; }
          .slide-root[data-ds-mode="light"] .hljs-title,
          .slide-root[data-ds-mode="light"] .hljs-title\.class_,
          .slide-root[data-ds-mode="light"] .hljs-title\.function_,
          .slide-root[data-ds-mode="light"] .hljs-section { color: #1d4ed8; }
          .slide-root[data-ds-mode="light"] .hljs-string,
          .slide-root[data-ds-mode="light"] .hljs-regexp,
          .slide-root[data-ds-mode="light"] .hljs-addition { color: #15803d; }
          .slide-root[data-ds-mode="light"] .hljs-number,
          .slide-root[data-ds-mode="light"] .hljs-literal,
          .slide-root[data-ds-mode="light"] .hljs-symbol { color: #b45309; }
          .slide-root[data-ds-mode="light"] .hljs-type,
          .slide-root[data-ds-mode="light"] .hljs-built_in,
          .slide-root[data-ds-mode="light"] .hljs-class { color: #0369a1; }
          .slide-root[data-ds-mode="light"] .hljs-attr,
          .slide-root[data-ds-mode="light"] .hljs-attribute,
          .slide-root[data-ds-mode="light"] .hljs-property { color: #0f766e; }
          .slide-root[data-ds-mode="light"] .hljs-comment,
          .slide-root[data-ds-mode="light"] .hljs-quote { color: #64748b; font-style: italic; }
          .slide-root[data-ds-mode="light"] .hljs-variable,
          .slide-root[data-ds-mode="light"] .hljs-params,
          .slide-root[data-ds-mode="light"] .hljs-meta { color: #be185d; }
          .slide-root[data-ds-mode="light"] .hljs-deletion { color: #dc2626; }

          /* LaTeX math equations rendered by KaTeX. */
          .slide-root .slide-math-display {
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 20px 28px;
            border-radius: 16px;
            background: color-mix(in srgb, var(--slide-surface-alt) 82%, transparent);
            border: 1px solid var(--slide-border);
            font-size: 1.18em;
            line-height: 1.3;
            color: var(--slide-ink);
          }
          .slide-root .slide-math-display .katex-display { margin: 0; }
          .slide-root .slide-math-inline { font-size: 1.04em; color: var(--slide-ink); }

          /* Mermaid diagrams rendered by Pele as themeable SVGs inheriting the slide palette. */
          .slide-root .slide-mermaid {
            width: 100%;
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 18px 22px;
            border-radius: 16px;
            background: color-mix(in srgb, var(--slide-surface-alt) 78%, transparent);
            border: 1px solid var(--slide-border);
            --pele-bg: transparent;
            --pele-fg: var(--slide-ink);
            --pele-muted: var(--slide-ink-muted);
            --pele-line: color-mix(in srgb, var(--slide-ink) 56%, var(--slide-surface));
            --pele-surface: var(--slide-surface);
            --pele-surface-alt: var(--slide-surface-alt);
            --pele-border: color-mix(in srgb, var(--slide-accent) 46%, var(--slide-border));
            --pele-accent: var(--slide-accent);
            --pele-critical: #ef4444;
            --pele-series-1: var(--slide-series-1, var(--slide-accent));
            --pele-series-2: var(--slide-series-2, #10b981);
            --pele-series-3: var(--slide-series-3, #f59e0b);
            --pele-series-4: var(--slide-series-4, #a855f7);
            --pele-series-5: var(--slide-series-5, #ec4899);
            --pele-series-6: var(--slide-series-6, #14b8a6);
            --pele-series-7: var(--slide-series-7, #6366f1);
            --pele-series-8: var(--slide-series-8, #f97316);
          }
          .slide-root .slide-mermaid > svg.slide-mermaid-svg {
            width: 100%;
            height: auto;
            max-height: 640px;
            display: block;
          }
          .slide-root .slide-mermaid-source { margin: 0; width: 100%; font-size: 20px; }

          .slide-frame {
            position: absolute;
            overflow: visible;
            z-index: 2;
          }
          .slide-frame > * + * { margin-top: 0.5em; }

          .slide-shader-bg {
            position: absolute;
            inset: 0;
            z-index: 0;
            overflow: hidden;
            pointer-events: none;
          }
          .slide-shader-poster, .slide-shader-canvas {
            position: absolute;
            inset: 0;
            width: 100%;
            height: 100%;
            max-width: none;
            max-height: none;
            border-radius: 0;
            object-fit: cover;
            display: block;
          }
          .slide-root > :not(.slide-shader-bg) {
            position: relative;
            z-index: 1;
          }
          .slide-root > .slide-frame {
            position: absolute;
            z-index: 2;
          }
          .slide-root > .slide-chrome-header, .slide-root > .slide-chrome-footer {
            position: absolute;
            z-index: 3;
          }

          /* 4-Tier Motion: Arrival presets (base CSS = resting final pose), Click Steps, Pause/Reduced-Motion */
          @keyframes alta-enter-fade { from { opacity: 0; } to { opacity: 1; } }
          @keyframes alta-enter-rise { from { opacity: 0; transform: translateY(28px); } to { opacity: 1; transform: none; } }
          @keyframes alta-enter-pop { from { opacity: 0; transform: scale(0.92); } to { opacity: 1; transform: none; } }
          @keyframes alta-enter-slide-in { from { opacity: 0; transform: translateX(-36px); } to { opacity: 1; transform: none; } }
          @keyframes alta-enter-grow { from { opacity: 0; transform: scale(0.84); } to { opacity: 1; transform: none; } }

          .deck-slide[data-active="true"] [data-enter="fade"] { animation: alta-enter-fade var(--enter-duration, 420ms) ease-out var(--enter-delay, 0ms) both; }
          .deck-slide[data-active="true"] [data-enter="rise"] { animation: alta-enter-rise var(--enter-duration, 480ms) cubic-bezier(0.22, 1, 0.36, 1) var(--enter-delay, 0ms) both; }
          .deck-slide[data-active="true"] [data-enter="pop"] { animation: alta-enter-pop var(--enter-duration, 380ms) cubic-bezier(0.16, 1, 0.3, 1) var(--enter-delay, 0ms) both; }
          .deck-slide[data-active="true"] [data-enter="slide-in"] { animation: alta-enter-slide-in var(--enter-duration, 460ms) cubic-bezier(0.22, 1, 0.36, 1) var(--enter-delay, 0ms) both; }
          .deck-slide[data-active="true"] [data-enter="grow"] { animation: alta-enter-grow var(--enter-duration, 440ms) ease-out var(--enter-delay, 0ms) both; }

          [data-step-state="hidden"] { opacity: 0 !important; pointer-events: none !important; transition: opacity 220ms ease; }
          [data-step-state="current"] { opacity: 1; transition: opacity 240ms ease; }
          [data-step-state="past"] { opacity: 0.72; transition: opacity 240ms ease; }

          html[data-motion-paused="true"] *,
          html[data-motion-paused="true"] *::before,
          html[data-motion-paused="true"] *::after {
            animation-play-state: paused !important;
            transition: none !important;
          }
          @media (prefers-reduced-motion: reduce) {
            *, *::before, *::after {
              animation-duration: 0.01ms !important;
              animation-iteration-count: 1 !important;
              transition-duration: 0.01ms !important;
            }
          }
          @media print {
            [data-step-state] { opacity: 1 !important; visibility: visible !important; }
            [data-enter] { animation: none !important; opacity: 1 !important; transform: none !important; }
          }

          .slide-chrome-header, .slide-chrome-footer {
            position: absolute;
            left: 96px;
            right: 96px;
            display: flex;
            align-items: center;
            justify-content: space-between;
            gap: 32px;
            font-size: 20px;
            line-height: 1.2;
            letter-spacing: 0.01em;
            color: var(--slide-ink-muted);
            font-variant-numeric: tabular-nums;
            pointer-events: none;
          }
          .slide-chrome-header { top: 38px; }
          .slide-chrome-footer { bottom: 38px; }
          .slide-root .slide-chrome-logo { height: 32px; width: auto; max-height: none; object-fit: contain; border-radius: 0; }

          /* 8 Built-in Layout Recipes */
          .slide-root[data-recipe="title"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto auto auto auto;
            align-content: center;
            gap: 28px;
            grid-template-areas: "kicker" "title" "subtitle" "meta";
          }
          .slide-root[data-recipe="title"] .slot-title h1 { font-size: 104px; line-height: 1.04; letter-spacing: -0.03em; }
          .slide-root[data-recipe="title"] .slot-title { max-width: 1560px; }
          .slide-root[data-recipe="title"] .slot-meta { margin-top: 28px; }
          .slide-root[data-recipe="section"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto auto auto;
            align-content: center;
            gap: 24px;
            grid-template-areas: "kicker" "title" "subtitle";
          }
          .slide-root[data-recipe="section"] .slot-title h1 { font-size: 96px; line-height: 1.06; letter-spacing: -0.028em; }
          .slide-root[data-recipe="content"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title" "body";
          }
          .slide-root[data-recipe="two-column"] {
            grid-template-columns: 1fr 1fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title title" "left right";
          }
          .slide-root[data-recipe="content-chart"] {
            grid-template-columns: 2fr 3fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title title" "body media";
          }
          .slide-root[data-recipe="table"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto 1fr auto;
            grid-template-areas: "title" "body" "caption";
          }
          .slide-root[data-recipe="quote"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto auto;
            align-content: center;
            gap: 44px;
            grid-template-areas: "quote" "attribution";
          }
          .slide-root[data-recipe="quote"] .slot-quote { max-width: 1500px; }
          .slide-root[data-recipe="quote"] .slot-quote blockquote,
          .slide-root[data-recipe="quote"] .slot-quote > .slide-node > p {
            padding: 0 0 0 40px;
            border-left: 8px solid var(--slide-accent);
            font-family: var(--slide-font-display);
            font-size: 64px;
            font-weight: 600;
            line-height: 1.2;
            letter-spacing: -0.018em;
            text-wrap: balance;
          }
          .slide-root[data-recipe="quote"] .slot-attribution { padding-left: 48px; }
          .slide-root[data-recipe="blank"] {
            display: block;
            padding: 0;
          }

          .slot-kicker { grid-area: kicker; color: var(--slide-accent); font-size: 26px; font-weight: 650; text-transform: uppercase; letter-spacing: 0.1em; }
          .slot-title { grid-area: title; }
          .slot-subtitle { grid-area: subtitle; color: var(--slide-ink-muted); font-size: 44px; line-height: 1.3; max-width: 1400px; }
          .slot-meta { grid-area: meta; color: var(--slide-ink-muted); font-size: 26px; }
          .slot-default { grid-area: body; min-width: 0; min-height: 0; }
          .slot-left { grid-area: left; min-width: 0; min-height: 0; }
          .slot-right { grid-area: right; min-width: 0; min-height: 0; }
          .slot-media { grid-area: media; min-width: 0; min-height: 0; }
          .slot-caption { grid-area: caption; color: var(--slide-ink-muted); font-size: 24px; }
          .slot-quote { grid-area: quote; }
          .slot-attribution { grid-area: attribution; color: var(--slide-ink-muted); font-size: 32px; }

          @media print {
            @page { size: {{width}}px {{height}}px; margin: 0; }
          }
        }
        """;
        // The literal carries the line endings of the checkout: one ending keeps the compiled bytes the same on every platform.
        return css.ReplaceLineEndings("\n");
    }

    private static string PaletteDeclarations(SlideThemePalette palette)
        => string.Join('\n',
        [
            $"    --slide-p-surface: var(--ds-slide-surface, {palette.Surface});",
            $"    --slide-p-surface-alt: var(--ds-slide-surface-alt, {palette.SurfaceAlt});",
            $"    --slide-p-ink: var(--ds-slide-ink, {palette.Ink});",
            $"    --slide-p-ink-muted: var(--ds-slide-ink-muted, {palette.InkMuted});",
            $"    --slide-p-accent: var(--ds-slide-accent, {palette.Accent});",
            $"    --slide-p-on-accent: var(--ds-slide-on-accent, {palette.OnAccent});",
            $"    --slide-p-border: var(--ds-slide-border, {palette.Border});",
            "    --slide-surface: var(--slide-p-surface);",
            "    --slide-surface-alt: var(--slide-p-surface-alt);",
            "    --slide-ink: var(--slide-p-ink);",
            "    --slide-ink-muted: var(--slide-p-ink-muted);",
            "    --slide-accent: var(--slide-p-accent);",
            "    --slide-on-accent: var(--slide-p-on-accent);",
            "    --slide-border: var(--slide-p-border);",
        ]);
}
