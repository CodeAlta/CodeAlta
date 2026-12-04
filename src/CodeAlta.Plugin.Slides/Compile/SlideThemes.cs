namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>Curated standalone deck theme palette and typography tokens used when no external <c>design-system</c> is bound.</summary>
public sealed record SlideThemeDefinition(
    string Id,
    string DisplayName,
    string DefaultMode,
    string Surface,
    string SurfaceAlt,
    string Ink,
    string InkMuted,
    string Accent,
    string OnAccent,
    string Border,
    string FontDisplay,
    string FontBody,
    string FontMono);

/// <summary>Built-in standalone themes and deterministic <c>@layer</c> CSS cascade emitter.</summary>
public static class SlideThemes
{
    private static readonly Dictionary<string, SlideThemeDefinition> Themes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["editorial-dark"] = new(
            Id: "editorial-dark", DisplayName: "Editorial Dark", DefaultMode: "dark",
            Surface: "#0F172A", SurfaceAlt: "#1E293B", Ink: "#F8FAFC", InkMuted: "#94A3B8",
            Accent: "#38BDF8", OnAccent: "#082F49", Border: "#334155",
            FontDisplay: "'Segoe UI', system-ui, -apple-system, sans-serif",
            FontBody: "'Segoe UI', system-ui, -apple-system, sans-serif",
            FontMono: "'Cascadia Code', ui-monospace, SFMono-Regular, Consolas, monospace"),
        ["swiss-paper"] = new(
            Id: "swiss-paper", DisplayName: "Swiss Paper", DefaultMode: "light",
            Surface: "#FAF9F6", SurfaceAlt: "#EFECE6", Ink: "#111827", InkMuted: "#4B5563",
            Accent: "#DC2626", OnAccent: "#FFFFFF", Border: "#D6D3CD",
            FontDisplay: "'Segoe UI', 'Helvetica Neue', Arial, sans-serif",
            FontBody: "'Segoe UI', 'Helvetica Neue', Arial, sans-serif",
            FontMono: "'Cascadia Code', ui-monospace, Consolas, monospace"),
        ["midnight-tech"] = new(
            Id: "midnight-tech", DisplayName: "Midnight Tech", DefaultMode: "dark",
            Surface: "#09090B", SurfaceAlt: "#18181B", Ink: "#FAFAFA", InkMuted: "#A1A1AA",
            Accent: "#8B5CF6", OnAccent: "#FFFFFF", Border: "#27272A",
            FontDisplay: "'Segoe UI', system-ui, sans-serif",
            FontBody: "'Segoe UI', system-ui, sans-serif",
            FontMono: "'Cascadia Code', ui-monospace, Consolas, monospace"),
        ["warm-canvas"] = new(
            Id: "warm-canvas", DisplayName: "Warm Canvas", DefaultMode: "light",
            Surface: "#FFFBEB", SurfaceAlt: "#FEF3C7", Ink: "#1C1917", InkMuted: "#57534E",
            Accent: "#B45309", OnAccent: "#FFFFFF", Border: "#E7E5E4",
            FontDisplay: "Georgia, 'Times New Roman', serif",
            FontBody: "'Segoe UI', system-ui, sans-serif",
            FontMono: "'Cascadia Code', ui-monospace, Consolas, monospace"),
        ["high-contrast"] = new(
            Id: "high-contrast", DisplayName: "High Contrast", DefaultMode: "dark",
            Surface: "#000000", SurfaceAlt: "#141414", Ink: "#FFFFFF", InkMuted: "#D4D4D8",
            Accent: "#FACC15", OnAccent: "#000000", Border: "#52525B",
            FontDisplay: "'Segoe UI', system-ui, sans-serif",
            FontBody: "'Segoe UI', system-ui, sans-serif",
            FontMono: "'Cascadia Code', ui-monospace, Consolas, monospace"),
    };

    /// <summary>Gets all curated standalone theme IDs.</summary>
    public static IReadOnlyList<string> AllIds { get; } = [.. Themes.Keys];

    /// <summary>Resolves a standalone theme by id, defaulting to <c>editorial-dark</c>.</summary>
    public static SlideThemeDefinition Resolve(string? themeId)
        => !string.IsNullOrWhiteSpace(themeId) && Themes.TryGetValue(themeId.Trim(), out var found)
            ? found
            : Themes["editorial-dark"];

    /// <summary>Emits the deterministic <c>@layer</c> base stylesheet for a compiled slide frame.</summary>
    public static string BuildBaseCss(SlideThemeDefinition theme, int width, int height)
        => $$"""
        @layer slide-base, ds-tokens, ds-slides, deck-theme, slide-overrides;

        @layer slide-base {
          :root {
            --slide-w: {{width}}px;
            --slide-h: {{height}}px;
            --slide-surface: var(--ds-slide-surface, {{theme.Surface}});
            --slide-surface-alt: var(--ds-slide-surface-alt, {{theme.SurfaceAlt}});
            --slide-ink: var(--ds-slide-ink, {{theme.Ink}});
            --slide-ink-muted: var(--ds-slide-ink-muted, {{theme.InkMuted}});
            --slide-accent: var(--ds-slide-accent, {{theme.Accent}});
            --slide-on-accent: var(--ds-slide-on-accent, {{theme.OnAccent}});
            --slide-border: var(--ds-slide-border, {{theme.Border}});
            --slide-font-display: var(--ds-slide-font-display, {{theme.FontDisplay}});
            --slide-font-body: var(--ds-slide-font-body, {{theme.FontBody}});
            --slide-font-mono: var(--ds-slide-font-mono, {{theme.FontMono}});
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
            font-size: 28px;
            line-height: 1.4;
            -webkit-font-smoothing: antialiased;
          }

          .slide-root {
            position: relative;
            width: var(--slide-w);
            height: var(--slide-h);
            padding: 84px 96px 88px 96px;
            background: var(--slide-surface);
            color: var(--slide-ink);
            display: grid;
            gap: 28px 48px;
          }

          .slide-root[data-tone="surface-alt"] { background: var(--slide-surface-alt); }
          .slide-root[data-tone="accent"] { background: var(--slide-accent); color: var(--slide-on-accent); }

          .slide-root h1, .slide-root h2, .slide-root h3 {
            margin: 0;
            font-family: var(--slide-font-display);
            line-height: 1.12;
            letter-spacing: -0.02em;
          }
          .slide-root h1 { font-size: 64px; font-weight: 700; }
          .slide-root h2 { font-size: 44px; font-weight: 600; }
          .slide-root h3 { font-size: 32px; font-weight: 600; }
          .slide-root p { margin: 0 0 18px 0; }
          .slide-root ul, .slide-root ol { margin: 0 0 18px 0; padding-left: 1.3em; }
          .slide-root li { margin-bottom: 10px; }
          .slide-root code {
            font-family: var(--slide-font-mono);
            font-size: 0.85em;
            background: var(--slide-surface-alt);
            padding: 2px 8px;
            border-radius: 6px;
          }
          .slide-root pre {
            margin: 0;
            padding: 22px 26px;
            background: var(--slide-surface-alt);
            border: 1px solid var(--slide-border);
            border-radius: 12px;
            overflow: hidden;
            font-size: 22px;
            line-height: 1.45;
          }
          .slide-root pre code { background: transparent; padding: 0; }
          .slide-root blockquote {
            margin: 0;
            padding: 20px 32px;
            border-left: 6px solid var(--slide-accent);
            font-size: 40px;
            line-height: 1.3;
          }
          .slide-root table {
            width: 100%;
            border-collapse: collapse;
            font-size: 24px;
          }
          .slide-root th, .slide-root td {
            padding: 14px 18px;
            border-bottom: 1px solid var(--slide-border);
            text-align: left;
          }
          .slide-root th {
            background: var(--slide-surface-alt);
            font-weight: 600;
          }
          .slide-root img { max-width: 100%; max-height: 100%; object-fit: contain; border-radius: 8px; }
          .slide-root svg { max-width: 100%; max-height: 100%; display: block; }

          .slide-frame {
            position: absolute;
            overflow: visible;
            z-index: 2;
          }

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
          }

          .slide-chrome-header {
            position: absolute;
            top: 28px;
            left: 96px;
            right: 96px;
            display: flex;
            align-items: center;
            justify-content: space-between;
            font-size: 16px;
            color: var(--slide-ink-muted);
            pointer-events: none;
          }
          .slide-chrome-footer {
            position: absolute;
            bottom: 28px;
            left: 96px;
            right: 96px;
            display: flex;
            align-items: center;
            justify-content: space-between;
            font-size: 16px;
            color: var(--slide-ink-muted);
            pointer-events: none;
          }
          .slide-chrome-logo { height: 28px; width: auto; object-fit: contain; }

          /* 8 Built-in Layout Recipes */
          .slide-root[data-recipe="title"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto auto auto auto;
            align-content: center;
            grid-template-areas: "kicker" "title" "subtitle" "meta";
          }
          .slide-root[data-recipe="title"] .slot-title h1 { font-size: 84px; }
          .slide-root[data-recipe="section"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto auto auto;
            align-content: center;
            grid-template-areas: "kicker" "title" "subtitle";
          }
          .slide-root[data-recipe="content"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title" "default";
          }
          .slide-root[data-recipe="two-column"] {
            grid-template-columns: 1fr 1fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title title" "left right";
          }
          .slide-root[data-recipe="content-chart"] {
            grid-template-columns: 2fr 3fr;
            grid-template-rows: auto 1fr;
            grid-template-areas: "title title" "default media";
          }
          .slide-root[data-recipe="table"] {
            grid-template-columns: 1fr;
            grid-template-rows: auto 1fr auto;
            grid-template-areas: "title" "default" "caption";
          }
          .slide-root[data-recipe="quote"] {
            grid-template-columns: 1fr;
            grid-template-rows: 1fr auto;
            align-content: center;
            grid-template-areas: "quote" "attribution";
          }
          .slide-root[data-recipe="blank"] {
            display: block;
            padding: 0;
          }

          .slot-kicker { grid-area: kicker; color: var(--slide-accent); font-size: 20px; font-weight: 600; text-transform: uppercase; letter-spacing: 0.08em; }
          .slot-title { grid-area: title; }
          .slot-subtitle { grid-area: subtitle; color: var(--slide-ink-muted); font-size: 34px; }
          .slot-meta { grid-area: meta; color: var(--slide-ink-muted); font-size: 20px; }
          .slot-default { grid-area: default; min-width: 0; }
          .slot-left { grid-area: left; min-width: 0; }
          .slot-right { grid-area: right; min-width: 0; }
          .slot-media { grid-area: media; min-width: 0; }
          .slot-caption { grid-area: caption; color: var(--slide-ink-muted); font-size: 20px; }
          .slot-quote { grid-area: quote; align-self: center; }
          .slot-attribution { grid-area: attribution; color: var(--slide-ink-muted); font-size: 24px; }

          @media print {
            @page { size: {{width}}px {{height}}px; margin: 0; }
          }
        }
        """;
}
