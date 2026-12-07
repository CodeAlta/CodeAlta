using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Plugin.DesignSystem;

public static partial class DesignSystemCompiler
{
    internal static bool IsAllowedRecipeTag(string? tag)
        => !string.IsNullOrWhiteSpace(tag) && AllowedRecipeTags.Contains(tag);

    internal static bool IsAllowedRecipeAttribute(string? attribute)
        => !string.IsNullOrWhiteSpace(attribute) && AllowedRecipeAttributes.Contains(attribute);

    private static readonly FrozenSet<string> AllowedRecipeTags = FrozenSet.ToFrozenSet(
    [
        "div", "span", "button", "input", "label", "p", "h1", "h2", "h3", "h4", "h5", "h6",
        "ul", "ol", "li", "small", "strong", "em", "code", "section", "article", "header", "footer",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedRecipeAttributes = FrozenSet.ToFrozenSet(
    [
        "type", "value", "placeholder", "disabled", "readonly", "checked", "name",
        "aria-label", "aria-invalid", "aria-describedby", "role", "data-state", "tabindex",
    ], StringComparer.OrdinalIgnoreCase);

    private const string SharedSpecimenStyles = """
        *, *::before, *::after { box-sizing: border-box; }
        :root {
          --ds-fallback-surface: #FAF8F4;
          --ds-fallback-surface-elevated: #FFFFFF;
          --ds-fallback-surface-subtle: #F1ECE2;
          --ds-fallback-ink: #151619;
          --ds-fallback-ink-muted: #555863;
          --ds-fallback-accent: #5B4EE6;
          --ds-fallback-on-accent: #FFFFFF;
          --ds-fallback-border: #DDD6C9;
          --ds-fallback-border-strong: #8A847A;
          --ds-fallback-success: #1F6B48;
          --ds-fallback-warning: #9A5B00;
          --ds-fallback-danger: #B3261E;
        }
        :root[data-codealta-theme="dark"]:not([data-ds-mode]) {
          --ds-fallback-surface: #14171C;
          --ds-fallback-surface-elevated: #1C2128;
          --ds-fallback-surface-subtle: #232A33;
          --ds-fallback-ink: #EEF2F6;
          --ds-fallback-ink-muted: #9AA5B4;
          --ds-fallback-accent: #8B7CF8;
          --ds-fallback-on-accent: #101218;
          --ds-fallback-border: #2E3642;
          --ds-fallback-border-strong: #677487;
          --ds-fallback-success: #4CC38A;
          --ds-fallback-warning: #F0B44C;
          --ds-fallback-danger: #F2746B;
        }
        html, body { margin: 0; padding: 0; background: var(--ds-color-surface, var(--ds-fallback-surface)); color: var(--ds-color-ink, var(--ds-fallback-ink)); font-family: var(--ds-font-body, "Inter", "Segoe UI", system-ui, -apple-system, sans-serif); font-size: 14px; line-height: 1.5; -webkit-font-smoothing: antialiased; }
        .ds-board { padding: 28px 32px; min-height: 100vh; }
        .ds-kicker { font: 600 11px/1 var(--ds-font-mono, ui-monospace, monospace); text-transform: uppercase; letter-spacing: 0.08em; color: var(--ds-color-accent, var(--ds-fallback-accent)); margin-bottom: 6px; }
        .ds-h1 { font: 700 28px/1.15 var(--ds-font-display, Georgia, serif); letter-spacing: -0.02em; margin: 0 0 8px 0; color: var(--ds-color-ink, var(--ds-fallback-ink)); }
        .ds-h2 { font: 600 17px/1.25 var(--ds-font-display, Georgia, serif); margin: 0 0 10px 0; color: var(--ds-color-ink, var(--ds-fallback-ink)); }
        .ds-muted { color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); font-size: 13px; margin: 0; }
        .ds-note { font-size: 11px; line-height: 1.38; color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); margin-top: 4px; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
        .ds-grid { display: grid; gap: 16px; }
        .ds-grid-2 { grid-template-columns: repeat(2, minmax(0, 1fr)); }
        .ds-grid-3 { grid-template-columns: repeat(3, minmax(0, 1fr)); }
        .ds-grid-4 { grid-template-columns: repeat(4, minmax(0, 1fr)); }
        .ds-comp-grid { grid-template-columns: repeat(auto-fit, minmax(400px, 1fr)); }
        .ds-swatch-strip { display: grid; grid-template-columns: repeat(auto-fill, minmax(116px, 1fr)); gap: 10px; margin-bottom: 20px; }
        .ds-card { background: var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated)); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); border-radius: var(--ds-radius-lg, 10px); padding: 16px 18px; box-shadow: var(--ds-shadow-sm, none); min-width: 0; }
        .ds-swatch-card { background: var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated)); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); border-radius: var(--ds-radius-md, 6px); overflow: hidden; cursor: pointer; transition: border-color 120ms ease, transform 120ms ease; min-width: 0; }
        .ds-swatch-card:hover { border-color: var(--ds-color-accent, var(--ds-fallback-accent)); }
        .ds-swatch-fill { height: 58px; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); box-shadow: inset 0 0 0 1px rgba(128,128,128,0.18); position: relative; }
        .ds-swatch-meta { padding: 8px 10px; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
        .ds-token-name { font: 600 11.5px/1.25 var(--ds-font-mono, ui-monospace, monospace); color: var(--ds-color-ink, var(--ds-fallback-ink)); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .ds-token-val { font: 400 11px/1.25 var(--ds-font-mono, ui-monospace, monospace); color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .ds-alias-pill { display: inline-block; padding: 1px 6px; border-radius: 999px; background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); font: 500 10px/1.4 var(--ds-font-mono, ui-monospace, monospace); color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); margin-top: 2px; width: fit-content; }
        .ds-badge { display: inline-flex; align-items: center; gap: 4px; padding: 2px 8px; border-radius: 999px; font: 600 10px/1.4 var(--ds-font-mono, ui-monospace, monospace); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); white-space: nowrap; }
        .ds-badge-pass { color: var(--ds-color-success, var(--ds-fallback-success)); border-color: var(--ds-color-success, var(--ds-fallback-success)); }
        .ds-badge-fail { color: var(--ds-color-danger, var(--ds-fallback-danger)); border-color: var(--ds-color-danger, var(--ds-fallback-danger)); }
        .ds-badge-review { color: var(--ds-color-warning, var(--ds-fallback-warning)); border-color: var(--ds-color-warning, var(--ds-fallback-warning)); }
        .ds-table { width: 100%; border-collapse: collapse; font-size: 12px; }
        .ds-table th { text-align: left; font: 600 11px/1.2 var(--ds-font-mono, ui-monospace, monospace); text-transform: uppercase; letter-spacing: 0.05em; color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); padding: 8px 10px; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); }
        .ds-table td { padding: 7px 10px; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); vertical-align: middle; font-variant-numeric: tabular-nums; }
        .ds-dot { display: inline-block; width: 14px; height: 14px; border-radius: 3px; border: 1px solid var(--ds-color-border-strong, var(--ds-fallback-border-strong)); box-shadow: inset 0 0 0 1px rgba(128,128,128,0.22); vertical-align: middle; margin-right: 6px; }
        .ds-mini-slide { aspect-ratio: 16 / 9; border-radius: var(--ds-radius-md, 6px); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); padding: 18px 20px; display: flex; flex-direction: column; justify-content: space-between; overflow: hidden; background: var(--ds-color-surface, var(--ds-fallback-surface)); color: var(--ds-color-ink, var(--ds-fallback-ink)); box-shadow: var(--ds-shadow-sm, none); position: relative; }
        .ds-mini-slide::after { content: ''; position: absolute; inset: 10px; border: 1px dashed color-mix(in srgb, currentColor 18%, transparent); border-radius: 3px; pointer-events: none; }
        .ds-mini-slide[data-tone="accent-invert"] { background: var(--ds-color-accent, var(--ds-fallback-accent)); color: var(--ds-color-on-accent, var(--ds-fallback-on-accent)); border-color: transparent; }
        .ds-mini-slide[data-tone="surface-elevated"] { background: var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated)); }
        .ds-bar-chart { display: flex; align-items: flex-end; gap: 6px; height: 52px; margin-top: 8px; }
        .ds-bar { flex: 1; border-radius: 3px 3px 0 0; }
        .ds-type-row { display: grid; grid-template-columns: 180px minmax(0, 1fr); gap: 16px; align-items: baseline; padding: 12px 0; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); cursor: pointer; }
        .ds-space-row { display: grid; grid-template-columns: 120px 72px minmax(0, 1fr); gap: 10px; align-items: center; padding: 7px 0; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); }
        .ds-space-bar { height: 12px; background: var(--ds-color-accent, var(--ds-fallback-accent)); border-radius: 3px; min-width: 4px; }
        .ds-recipe-slot { padding: 14px; border-radius: var(--ds-radius-md, 6px); background: var(--ds-color-surface, var(--ds-fallback-surface)); border: 1px dashed var(--ds-color-border, var(--ds-fallback-border)); }
        .ds-toolbar { position: sticky; top: 0; z-index: 20; display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 8px 16px; background: var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated)); border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); overflow-x: auto; }
        .ds-nav { display: flex; flex-wrap: nowrap; gap: 4px; flex: 0 0 auto; }
        .ds-nav button, .ds-pill-btn { appearance: none; border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); background: transparent; color: var(--ds-color-ink-muted, var(--ds-fallback-ink-muted)); padding: 4px 9px; border-radius: var(--ds-radius-sm, 4px); font: 500 11.5px/1.2 var(--ds-font-body, sans-serif); cursor: pointer; white-space: nowrap; flex: 0 0 auto; }
        .ds-nav button[aria-pressed="true"], .ds-pill-btn[aria-pressed="true"] { background: var(--ds-color-accent, var(--ds-fallback-accent)); color: var(--ds-color-on-accent, var(--ds-fallback-on-accent)); border-color: transparent; }
        .ds-section-view { display: none; }
        .ds-section-view.is-active { display: block; }
        .ds-prose h1 { font: 700 22px/1.2 var(--ds-font-display, Georgia, serif); margin: 0 0 10px 0; }
        .ds-prose h2 { font: 600 16px/1.3 var(--ds-font-display, Georgia, serif); margin: 18px 0 8px 0; padding-bottom: 4px; border-bottom: 1px solid var(--ds-color-border, var(--ds-fallback-border)); }
        .ds-prose h3 { font: 600 14px/1.35 var(--ds-font-body, sans-serif); margin: 14px 0 6px 0; }
        .ds-prose p { margin: 0 0 10px 0; line-height: 1.6; }
        .ds-prose ul, .ds-prose ol { margin: 0 0 12px 0; padding-left: 20px; }
        .ds-prose li { margin: 4px 0; line-height: 1.55; }
        .ds-prose blockquote { margin: 10px 0; padding: 8px 14px; border-left: 3px solid var(--ds-color-accent, var(--ds-fallback-accent)); background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); border-radius: 0 6px 6px 0; }
        .ds-prose code { font-family: var(--ds-font-mono, ui-monospace, monospace); font-size: 12px; padding: 1px 5px; border-radius: 4px; background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); }
        .ds-prose pre { padding: 12px 14px; border-radius: 6px; background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); overflow-x: auto; font-family: var(--ds-font-mono, ui-monospace, monospace); font-size: 12px; }
        .ds-prose pre code { padding: 0; background: transparent; }
        .ds-welcome-step-num { display: inline-flex; align-items: center; justify-content: center; width: 22px; height: 22px; border-radius: 999px; background: var(--ds-color-accent, var(--ds-fallback-accent)); color: var(--ds-color-on-accent, var(--ds-fallback-on-accent)); font: 700 11px/1 var(--ds-font-mono, ui-monospace, monospace); margin-bottom: 8px; }
        .ds-prompt-chip { display: block; margin-top: 8px; padding: 7px 10px; border-radius: 6px; background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); font: 500 11.5px/1.4 var(--ds-font-mono, ui-monospace, monospace); color: var(--ds-color-ink, var(--ds-fallback-ink)); }
        .ds-asset-tile { display: flex; flex-direction: column; align-items: center; gap: 8px; padding: 14px; border-radius: var(--ds-radius-md, 6px); background: var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated)); border: 1px solid var(--ds-color-border, var(--ds-fallback-border)); }
        .ds-asset-preview { width: 100%; height: 76px; display: flex; align-items: center; justify-content: center; border-radius: 6px; background: var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle)); padding: 10px; }
        .ds-asset-preview img { max-width: 100%; max-height: 100%; object-fit: contain; }
        [data-alta-id] { outline-offset: 2px; }
        body[data-ds-inspect="true"] [data-alta-id]:hover { outline: 1px dashed var(--ds-color-accent, var(--ds-fallback-accent)); }
        @media (max-width: 760px) {
          .ds-board { padding: 18px 16px; }
          .ds-grid-2, .ds-grid-3, .ds-grid-4, .ds-comp-grid { grid-template-columns: 1fr; }
          .ds-type-row { grid-template-columns: 1fr; gap: 4px; }
        }
        """;

    // Lightweight inline script that mounts Shadow DOM component recipes and mirrors live host preview CSS vars.
    private const string ShadowRecipeScript = """
        <script>
        (function() {
          function mountShadowRecipes() {
            var cssLink = document.querySelector('link[data-ds-tokens]');
            var tokensHref = cssLink ? cssLink.getAttribute('href') : 'generated/tokens.css';
            document.querySelectorAll('[data-ds-shadow-recipe]').forEach(function(host) {
              if (host.shadowRoot) return;
              var shadow = host.attachShadow({ mode: 'open' });
              var link = document.createElement('link');
              link.rel = 'stylesheet';
              link.href = tokensHref;
              shadow.appendChild(link);
              var style = document.createElement('style');
              style.textContent = host.getAttribute('data-ds-css') || '';
              shadow.appendChild(style);
              var tpl = host.querySelector('template');
              if (tpl) shadow.appendChild(tpl.content.cloneNode(true));
            });
          }
          function syncHostVarsToShadows() {
            var rootStyle = document.documentElement.style;
            var mode = document.documentElement.getAttribute('data-ds-mode');
            document.querySelectorAll('[data-ds-shadow-recipe]').forEach(function(host) {
              if (!host.shadowRoot) return;
              if (mode) host.setAttribute('data-ds-mode', mode);
              for (var i = 0; i < rootStyle.length; i++) {
                var prop = rootStyle[i];
                if (prop.startsWith('--ds-')) host.style.setProperty(prop, rootStyle.getPropertyValue(prop));
              }
            });
          }
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', function() { mountShadowRecipes(); syncHostVarsToShadows(); });
          else { mountShadowRecipes(); syncHostVarsToShadows(); }
          new MutationObserver(syncHostVarsToShadows).observe(document.documentElement, { attributes: true, attributeFilter: ['style', 'data-ds-mode', 'data-codealta-theme'] });
        })();
        </script>
        """;

    private static string EmitBoardShell(string pageTitle, string bodyHtml, string tokensHref, string? slidesHref = null, string? forcedMode = null)
    {
        var modeAttr = forcedMode is not null ? $" data-ds-mode=\"{Html(forcedMode)}\"" : string.Empty;
        var slidesTag = slidesHref is not null ? $"\n  <link rel=\"stylesheet\" href=\"{Html(slidesHref)}\">" : string.Empty;
        return $$"""
            <!doctype html>
            <html lang="en"{{modeAttr}}>
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{Html(pageTitle)}}</title>
              <link rel="stylesheet" href="{{Html(tokensHref)}}" data-ds-tokens="1">{{slidesTag}}
              <style>
            {{SharedSpecimenStyles}}
              </style>
            </head>
            <body data-ds-inspect="true">
            {{bodyHtml}}
            {{ShadowRecipeScript}}
            </body>
            </html>

            """;
    }

    private static string EmitWelcomeBoard(string title)
        => EmitBoardShell($"{title} — Getting Started", RenderWelcomeSection(title), "../tokens.css", forcedMode: null);

    private static string EmitOverviewBoard(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit, DesignSystemDeckPatterns deck, int docCount, int componentCount, int assetCount)
        => EmitBoardShell($"{title} — Overview", RenderOverviewSection(title, model, audit, deck, docCount, componentCount, assetCount), "../tokens.css", "../slides.css", forcedMode: model.DefaultMode);

    private static string EmitColorsBoard(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit)
        => EmitBoardShell($"{title} — Colors & Contrast", RenderColorsSection(model, audit), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitTypographyBoard(string title, DesignSystemResolvedModel model, DesignSystemAssetCatalog assets)
        => EmitBoardShell($"{title} — Typography", RenderTypographySection(model, assets), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitSpacingElevationBoard(string title, DesignSystemResolvedModel model)
        => EmitBoardShell($"{title} — Spacing, Radius & Scales", RenderSpacingElevationSection(model), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitComponentsBoard(string title, IReadOnlyList<DesignSystemComponentRecipe> components, string mode)
        => EmitBoardShell($"{title} — Components ({mode})", RenderComponentsSection(components, mode), "../tokens.css", forcedMode: mode);

    private static string EmitDeckMastersBoard(string title, DesignSystemResolvedModel model, DesignSystemDeckPatterns deck)
        => EmitBoardShell($"{title} — Deck Masters", RenderDeckMastersSection(title, model, deck), "../tokens.css", "../slides.css", forcedMode: model.DefaultMode);

    private static string EmitAssetsBoard(string title, DesignSystemAssetCatalog assets)
        => EmitBoardShell($"{title} — Assets", RenderAssetsSection(assets, "../../"), "../tokens.css", forcedMode: null);

    private static string EmitGuidelinesBoard(string title, string proseMd, DesignSystemReviewDecisionSet decisions, DesignSystemAuditReport audit)
        => EmitBoardShell($"{title} — Guidelines & Audit", RenderGuidelinesSection(proseMd, decisions, audit), "../tokens.css", forcedMode: "light");

    private static string EmitDocBoard(string title, DesignSystemDocEntry doc)
        => EmitBoardShell($"{title} — {doc.Title}", RenderDocSection(doc), "../tokens.css", forcedMode: "light");

    private static string EmitCustomArtboard(string title, DesignSystemCustomArtboard custom, DesignSystemResolvedModel model, IReadOnlyDictionary<string, DesignSystemDocEntry> docsById)
    {
        if (string.Equals(custom.Kind, "doc", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(custom.DocId) && docsById.TryGetValue(custom.DocId, out var linkedDoc))
            return EmitDocBoard(title, linkedDoc);

        if (string.Equals(custom.Kind, "tokens", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(custom.Group))
        {
            var def = model.ByMode.TryGetValue(custom.Mode ?? model.DefaultMode, out var m) ? m : model.ByMode[model.DefaultMode];
            var groupTokens = def.Values.Where(t => string.Equals(t.Group, custom.Group, StringComparison.OrdinalIgnoreCase)).OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
            var sb = new StringBuilder();
            sb.Append("<div class=\"ds-board\">");
            sb.Append("<div class=\"ds-kicker\">TOKEN GROUP · ").Append(Html(custom.Group)).Append("</div>");
            sb.Append("<h1 class=\"ds-h1\">").Append(Html(custom.Title)).Append("</h1>");
            sb.Append(RenderGenericTokenGroupCard(custom.Title, groupTokens));
            sb.Append("</div>");
            return EmitBoardShell($"{title} — {custom.Title}", sb.ToString(), "../tokens.css", forcedMode: custom.Mode ?? model.DefaultMode);
        }

        var md = string.IsNullOrWhiteSpace(custom.Markdown)
            ? $"# {custom.Title}\n\nEdit this board's Markdown in the **Docs** tab or ask CodeAlta in the session beside this tab."
            : custom.Markdown!;
        var notesDoc = new DesignSystemDocEntry(custom.Id, custom.Title, $"meta/pages.json#{custom.Id}", md, IsOverview: false);
        return EmitDocBoard(title, notesDoc);
    }

    private static string RenderWelcomeSection(string title)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\" data-alta-id=\"system.welcome\">");
        sb.Append("<div class=\"ds-kicker\">DESIGN SYSTEM · EMPTY CANVAS</div>");
        sb.Append("<h1 class=\"ds-h1\">").Append(Html(title)).Append("</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"max-width:66ch;margin-bottom:20px;\">This design system starts empty so you can shape its brand, tokens, documentation, components, and pages intentionally—together with CodeAlta or directly in the Editor.</p>");

        sb.Append("<div class=\"ds-grid ds-grid-3\" style=\"margin-bottom:20px;\">");

        sb.Append("""
            <div class="ds-card">
              <div class="ds-welcome-step-num">1</div>
              <h2 class="ds-h2">Ask CodeAlta in a Session</h2>
              <p class="ds-muted">Use the AI session beside this tab (or click <strong>Edit with AI</strong>) to design a tailored system from a brief. CodeAlta will ask clarifying questions when needed and generate tokens, docs, and components.</p>
              <code class="ds-prompt-chip">Create a complete design system for a calm SaaS workspace with light &amp; dark themes.</code>
            </div>
            <div class="ds-card">
              <div class="ds-welcome-step-num">2</div>
              <h2 class="ds-h2">Extract from Existing Files</h2>
              <p class="ds-muted">Point CodeAlta at a repo folder, CSS / Tailwind theme, Figma token JSON, brand PDF, or screenshots. Extracted tokens keep file:line provenance and contrast checks.</p>
              <code class="ds-prompt-chip">Extract our colors, type scale, and spacing from src/styles/ into this design system.</code>
            </div>
            <div class="ds-card">
              <div class="ds-welcome-step-num">3</div>
              <h2 class="ds-h2">Edit Manually or Load a Sample</h2>
              <p class="ds-muted">Open the <strong>Editor</strong> on the right to add colors, typography, custom token groups, usage notes, and Markdown docs—or load one of 6 WCAG-verified sample starters with one click.</p>
              <code class="ds-prompt-chip">Add pages &amp; artboards anytime from the left Pages rail (+).</code>
            </div>
            """);
        sb.Append("</div>");

        sb.Append("<div class=\"ds-card\">");
        sb.Append("<div class=\"ds-kicker\">WHAT YOU CAN BUILD IN A DESIGN SYSTEM</div>");
        sb.Append("<div class=\"ds-grid ds-grid-3\" style=\"margin-top:10px;\">");
        sb.Append("""
            <div><strong>Overview &amp; Docs</strong><p class="ds-muted" style="margin-top:3px;"><code>DESIGN.md</code> plus custom Markdown guides (writing, patterns, accessibility) under <code>docs/</code>.</p></div>
            <div><strong>Colors &amp; Modes</strong><p class="ds-muted" style="margin-top:3px;">Semantic palettes &amp; aliases across Light, Dark, High-Contrast, or custom themes with WCAG 2.2 AA audit.</p></div>
            <div><strong>Typography</strong><p class="ds-muted" style="margin-top:3px;">Font stacks and composite text styles (family, weight, size, line-height, tracking) with live previews.</p></div>
            <div><strong>Flexible Token Groups</strong><p class="ds-muted" style="margin-top:3px;">Spacing, corner radius, shadows, border width, size, opacity, z-index, motion—or any group you define, each with usage notes.</p></div>
            <div><strong>Components &amp; Decks</strong><p class="ds-muted" style="margin-top:3px;">Shadow-DOM interactive UI specimens and 16:9 presentation slide masters driven by <code>--ds-*</code> variables.</p></div>
            <div><strong>Assets &amp; Custom Pages</strong><p class="ds-muted" style="margin-top:3px;">Local fonts, SVG logos/icons, and custom pages &amp; artboards arranged freely on the spatial board.</p></div>
            """);
        sb.Append("</div></div>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string EmitStandaloneSpecimenHtml(
        string title,
        DesignSystemResolvedModel model,
        DesignSystemAuditReport audit,
        DesignSystemDeckPatterns deck,
        IReadOnlyList<DesignSystemComponentRecipe> components,
        DesignSystemAssetCatalog assets,
        DesignSystemReviewDecisionSet decisions,
        IReadOnlyList<DesignSystemDocEntry> docs,
        bool isEmpty)
    {
        if (isEmpty)
            return EmitBoardShell(title, RenderWelcomeSection(title), "generated/tokens.css", "generated/slides.css", forcedMode: null);

        var proseMd = docs.FirstOrDefault(static d => d.IsOverview)?.Markdown ?? string.Empty;
        var customDocs = docs.Where(static d => !d.IsOverview).ToArray();
        var sb = new StringBuilder();
        sb.Append("""
            <header class="ds-toolbar">
              <nav class="ds-nav" aria-label="Design System Views">
                <button type="button" data-ds-tab="overview" aria-pressed="true">Overview</button>
                <button type="button" data-ds-tab="colors" aria-pressed="false">Colors &amp; Contrast</button>
                <button type="button" data-ds-tab="typography" aria-pressed="false">Typography</button>
                <button type="button" data-ds-tab="spacing" aria-pressed="false">Scales &amp; Tokens</button>
                <button type="button" data-ds-tab="components" aria-pressed="false">Components &amp; Decks</button>
            """);
        if (assets.Assets.Count > 0)
            sb.Append("    <button type=\"button\" data-ds-tab=\"assets\" aria-pressed=\"false\">Assets</button>\n");
        sb.Append("""
                <button type="button" data-ds-tab="matrix" aria-pressed="false">Token Matrix</button>
                <button type="button" data-ds-tab="guidelines" aria-pressed="false">Docs &amp; Audit</button>
              </nav>
              <div style="display:flex;gap:6px;align-items:center;">
            """);
        var specimenModes = model.Modes.Count > 0 ? model.Modes : [model.DefaultMode];
        foreach (var mode in specimenModes)
        {
            var isDefault = string.Equals(mode, model.DefaultMode, StringComparison.Ordinal);
            sb.Append("    <button type=\"button\" class=\"ds-pill-btn\" data-ds-mode-btn=\"")
                .Append(Html(mode))
                .Append("\" aria-pressed=\"")
                .Append(isDefault ? "true" : "false")
                .Append("\">")
                .Append(Html(PrettifySlug(mode)))
                .Append("</button>\n");
        }

        sb.Append("""
                <button type="button" class="ds-pill-btn" data-ds-interact-toggle aria-pressed="false">Interact</button>
              </div>
            </header>
            """);

        sb.Append("<main>");
        sb.Append("<section class=\"ds-section-view is-active\" data-ds-view=\"overview\">").Append(RenderOverviewSection(title, model, audit, deck, docs.Count, components.Count, assets.Assets.Count)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"colors\">").Append(RenderColorsSection(model, audit)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"typography\">").Append(RenderTypographySection(model, assets)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"spacing\">").Append(RenderSpacingElevationSection(model)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"components\">").Append(RenderComponentsSection(components, null)).Append(RenderDeckMastersSection(title, model, deck)).Append("</section>");
        if (assets.Assets.Count > 0)
            sb.Append("<section class=\"ds-section-view\" data-ds-view=\"assets\">").Append(RenderAssetsSection(assets, "")).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"matrix\">").Append(RenderTokenMatrixSection(model)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"guidelines\">").Append(RenderGuidelinesSection(proseMd, decisions, audit));
        foreach (var doc in customDocs) sb.Append(RenderDocSection(doc));
        sb.Append("</section>");
        sb.Append("</main>");

        sb.Append("""
            <script>
            (function() {
              document.querySelectorAll('[data-ds-tab]').forEach(function(btn) {
                btn.addEventListener('click', function() {
                  var target = btn.getAttribute('data-ds-tab');
                  document.querySelectorAll('[data-ds-tab]').forEach(function(b) { b.setAttribute('aria-pressed', b === btn ? 'true' : 'false'); });
                  document.querySelectorAll('[data-ds-view]').forEach(function(v) { v.classList.toggle('is-active', v.getAttribute('data-ds-view') === target); });
                });
              });
              document.querySelectorAll('[data-ds-mode-btn]').forEach(function(btn) {
                btn.addEventListener('click', function() {
                  var m = btn.getAttribute('data-ds-mode-btn');
                  document.documentElement.setAttribute('data-ds-mode', m);
                  document.querySelectorAll('[data-ds-mode-btn]').forEach(function(b) { b.setAttribute('aria-pressed', b === btn ? 'true' : 'false'); });
                });
              });
              var interactBtn = document.querySelector('[data-ds-interact-toggle]');
              if (interactBtn) {
                interactBtn.addEventListener('click', function() {
                  var interacting = interactBtn.getAttribute('aria-pressed') !== 'true';
                  interactBtn.setAttribute('aria-pressed', interacting ? 'true' : 'false');
                  document.body.setAttribute('data-ds-inspect', interacting ? 'false' : 'true');
                });
              }
            })();
            </script>
            """);

        return EmitBoardShell(title, sb.ToString(), "generated/tokens.css", "generated/slides.css", forcedMode: model.DefaultMode);
    }

    private static string RenderOverviewSection(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit, DesignSystemDeckPatterns deck, int docCount, int componentCount, int assetCount)
    {
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var colorCount = def.Values.Count(static t => t.Type == "color");
        var totalCount = def.Count;
        var swatchRoles = new[] { "color.surface", "color.surface-elevated", "color.ink", "color.accent", "color.secondary", "color.success", "color.danger" }
            .Where(def.ContainsKey)
            .ToArray();
        if (swatchRoles.Length == 0)
            swatchRoles = def.Values.Where(static t => t.Type == "color").OrderBy(static t => t.Path, StringComparer.Ordinal).Take(7).Select(static t => t.Path).ToArray();

        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\" data-alta-id=\"system.overview\">");
        sb.Append("<div class=\"ds-kicker\">DESIGN SYSTEM · ").Append(Html(string.Join(" / ", model.Modes))).Append("</div>");
        sb.Append("<h1 class=\"ds-h1\">").Append(Html(title)).Append("</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">")
            .Append(totalCount).Append(" canonical DTCG token").Append(totalCount == 1 ? "" : "s")
            .Append(" (").Append(colorCount).Append(" color").Append(colorCount == 1 ? "" : "s").Append(") · ")
            .Append(docCount).Append(" doc").Append(docCount == 1 ? "" : "s");
        if (componentCount > 0) sb.Append(" · ").Append(componentCount).Append(" component").Append(componentCount == 1 ? "" : "s");
        if (assetCount > 0) sb.Append(" · ").Append(assetCount).Append(" asset").Append(assetCount == 1 ? "" : "s");
        sb.Append(" · ").Append(audit.WcagFailureCount == 0 ? "All WCAG 2.2 AA gates passing" : $"{audit.WcagFailureCount} WCAG 2.2 AA contrast issue(s)")
            .Append("</p>");

        if (swatchRoles.Length > 0)
        {
            sb.Append("<div class=\"ds-swatch-strip\">");
            foreach (var role in swatchRoles)
            {
                var tok = def[role];
                sb.Append("<div class=\"ds-swatch-card\" data-alta-id=\"").Append(Html(tok.Path)).Append("\">");
                sb.Append("<div class=\"ds-swatch-fill\" style=\"height:44px;background:var(").Append(Html(tok.CssVariable)).Append(");\"></div>");
                sb.Append("<div class=\"ds-swatch-meta\"><span class=\"ds-token-name\">").Append(Html(role.StartsWith("color.", StringComparison.Ordinal) ? role["color.".Length..] : role)).Append("</span><span class=\"ds-token-val\">").Append(Html(tok.CssValue)).Append("</span></div>");
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }

        // Side-by-side Mini App Card + Mini 16:9 Slide (updates live on every token edit!)
        sb.Append("<div class=\"ds-grid ds-comp-grid\">");
        sb.Append("""
            <div class="ds-card" data-alta-id="preview.mini-app">
              <div class="ds-kicker">LIVE APP SPECIMEN</div>
              <h2 class="ds-h2" style="margin-bottom:4px;">Workspace Overview</h2>
              <p class="ds-muted" style="margin-bottom:14px;">Semantic tokens drive cards, badges, and actions automatically.</p>
              <div style="display:flex;gap:8px;align-items:center;margin-bottom:14px;">
                <span style="padding:6px 12px;border-radius:var(--ds-radius-md, 6px);background:var(--ds-color-accent, var(--ds-fallback-accent));color:var(--ds-color-on-accent, var(--ds-fallback-on-accent));font:600 12px/1 var(--ds-font-body, sans-serif);" data-alta-id="color.accent">Primary Action</span>
                <span style="padding:6px 12px;border-radius:var(--ds-radius-md, 6px);border:1px solid var(--ds-color-border-strong, var(--ds-fallback-border-strong));color:var(--ds-color-ink, var(--ds-fallback-ink));font:500 12px/1 var(--ds-font-body, sans-serif);" data-alta-id="color.border-strong">Secondary</span>
              </div>
              <div style="padding:10px 12px;border-radius:var(--ds-radius-sm, 4px);background:var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle));display:flex;justify-content:space-between;font-family:var(--ds-font-mono, monospace);font-size:12px;">
                <span style="color:var(--ds-color-ink-muted, var(--ds-fallback-ink-muted));">WCAG 2.2 AA</span>
                <span style="color:var(--ds-color-success, var(--ds-fallback-success));font-weight:600;">VERIFIED</span>
              </div>
            </div>
            """);

        sb.Append("<div class=\"ds-mini-slide\" data-alta-id=\"preview.mini-slide\">");
        sb.Append("<div><div class=\"ds-kicker\">LIVE 16:9 SLIDE PREVIEW</div><div style=\"font:700 20px/1.15 var(--ds-font-display, Georgia, serif);margin-bottom:4px;\">").Append(Html(title)).Append("</div><p class=\"ds-muted\" style=\"font-size:12px;\">Deck geometry ").Append(deck.SlideWidth).Append('×').Append(deck.SlideHeight).Append(" · Chart palette</p></div>");
        sb.Append("<div class=\"ds-bar-chart\">");
        var heights = new[] { 42, 68, 54, 88, 76, 95 };
        for (var i = 0; i < heights.Length; i++)
        {
            var barVar = $"var(--ds-chart-{(i % Math.Max(1, deck.ChartSeries.Count)) + 1}, var(--ds-color-accent, var(--ds-fallback-accent)))";
            sb.Append("<div class=\"ds-bar\" style=\"height:").Append(heights[i]).Append("%;background:").Append(barVar).Append(";\"></div>");
        }

        sb.Append("</div></div>");
        sb.Append("</div></div>");
        return sb.ToString();
    }

    private static string RenderColorsSection(DesignSystemResolvedModel model, DesignSystemAuditReport audit)
    {
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var colors = def.Values.Where(static t => t.Type == "color").OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">COLORS &amp; ACCESSIBILITY</div><h1 class=\"ds-h1\">Semantic Palette &amp; Contrast Matrix</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">Click any swatch to inspect or edit in the Blueprint Inspector. Normative gate: WCAG 2.2 AA; advisory metric: APCA Lc.</p>");

        sb.Append("<div class=\"ds-grid ds-grid-4\" style=\"margin-bottom:24px;\">");
        foreach (var tok in colors)
        {
            sb.Append("<div class=\"ds-swatch-card\" data-alta-id=\"").Append(Html(tok.Path)).Append("\">");
            sb.Append("<div class=\"ds-swatch-fill\" style=\"background:var(").Append(Html(tok.CssVariable)).Append(");\"></div>");
            sb.Append("<div class=\"ds-swatch-meta\">");
            sb.Append("<span class=\"ds-token-name\">").Append(Html(tok.Path)).Append("</span>");
            sb.Append("<span class=\"ds-token-val\">").Append(Html(tok.CssValue)).Append("</span>");
            if (tok.IsAlias && tok.AliasTarget is not null)
                sb.Append("<span class=\"ds-alias-pill\">→ ").Append(Html(tok.AliasTarget)).Append("</span>");
            if (!string.IsNullOrWhiteSpace(tok.Description))
                sb.Append("<span class=\"ds-note\" title=\"").Append(Html(tok.Description)).Append("\">").Append(Html(tok.Description)).Append("</span>");
            sb.Append("</div></div>");
        }

        sb.Append("</div>");

        // Purpose-scoped contrast matrix
        sb.Append("<h2 class=\"ds-h2\">WCAG 2.2 AA (Normative) &amp; APCA (Advisory)</h2>");
        sb.Append("<table class=\"ds-table\"><thead><tr><th>Mode</th><th>Foreground</th><th>Background</th><th>Role</th><th>WCAG 2.2</th><th>APCA (Advisory)</th><th>Status</th></tr></thead><tbody>");
        foreach (var c in audit.Contrast)
        {
            var badgeClass = c.WcagStatus.StartsWith("pass", StringComparison.Ordinal) ? "ds-badge-pass" : c.WcagStatus == "fail" ? "ds-badge-fail" : "ds-badge-review";
            var ratioText = c.WcagRatio is { } r ? $"{r.ToString("0.00", CultureInfo.InvariantCulture)}:1" : "—";
            var apcaText = c.ApcaLc is { } lc ? $"Lc {lc.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)}" : "—";
            sb.Append("<tr data-alta-id=\"").Append(Html(c.ForegroundToken)).Append("\">");
            sb.Append("<td>").Append(Html(c.Mode)).Append("</td>");
            sb.Append("<td><span class=\"ds-dot\" style=\"background:").Append(Html(c.ForegroundColor)).Append(";\"></span><code>").Append(Html(c.ForegroundToken)).Append("</code></td>");
            sb.Append("<td><span class=\"ds-dot\" style=\"background:").Append(Html(c.BackgroundColor)).Append(";\"></span><code>").Append(Html(c.BackgroundToken)).Append("</code></td>");
            sb.Append("<td>").Append(Html(c.Role)).Append("</td>");
            sb.Append("<td><strong>").Append(ratioText).Append("</strong></td>");
            sb.Append("<td style=\"color:var(--ds-color-ink-muted);\">").Append(apcaText).Append("</td>");
            sb.Append("<td><span class=\"ds-badge ").Append(badgeClass).Append("\">").Append(Html(c.WcagStatus.ToUpperInvariant())).Append("</span></td>");
            sb.Append("</tr>");
        }

        sb.Append("</tbody></table></div>");
        return sb.ToString();
    }

    private static string RenderTypographySection(DesignSystemResolvedModel model, DesignSystemAssetCatalog assets)
    {
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var styles = def.Values.Where(static t => t.Type == "typography").OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var fonts = def.Values.Where(static t => t.Type == "fontFamily").OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">TYPOGRAPHY SCALE</div><h1 class=\"ds-h1\">Type Hierarchy &amp; Stacks</h1>");

        if (fonts.Length > 0)
        {
            sb.Append("<div class=\"ds-grid ds-grid-3\" style=\"margin-bottom:20px;\">");
            foreach (var f in fonts)
            {
                sb.Append("<div class=\"ds-card\" data-alta-id=\"").Append(Html(f.Path)).Append("\">");
                sb.Append("<div class=\"ds-token-name\" style=\"margin-bottom:6px;\">").Append(Html(f.Path)).Append("</div>");
                sb.Append("<div style=\"font-family:var(").Append(Html(f.CssVariable)).Append(");font-size:22px;margin-bottom:6px;\">Aa Bb 0123456789</div>");
                sb.Append("<div class=\"ds-token-val\">").Append(Html(f.CssValue)).Append("</div>");
                sb.Append("</div>");
            }

            sb.Append("</div>");
        }

        foreach (var t in styles)
        {
            var sample = t.Path.EndsWith("code", StringComparison.Ordinal)
                ? "const contrast = (l1 + 0.05) / (l2 + 0.05); // 12.4:1"
                : "Sphinx of black quartz, judge my vow — 2026 Q4 Architecture Review (€4.2M · +18.4%)";
            sb.Append("<div class=\"ds-type-row\" data-alta-id=\"").Append(Html(t.Path)).Append("\">");
            sb.Append("<div><div class=\"ds-token-name\">").Append(Html(t.Path)).Append("</div><div class=\"ds-token-val\">").Append(Html(t.CssValue)).Append("</div>");
            if (!string.IsNullOrWhiteSpace(t.Description))
                sb.Append("<div class=\"ds-note\">").Append(Html(t.Description)).Append("</div>");
            sb.Append("</div>");
            sb.Append("<div style=\"font-family:var(").Append(Html(t.CssVariable)).Append("-family);font-size:var(").Append(Html(t.CssVariable)).Append("-size);font-weight:var(").Append(Html(t.CssVariable)).Append("-weight);line-height:var(").Append(Html(t.CssVariable)).Append("-line-height);letter-spacing:var(").Append(Html(t.CssVariable)).Append("-tracking);\">")
                .Append(Html(sample)).Append("</div>");
            sb.Append("</div>");
        }

        if (assets.Assets.Any(static a => a.Kind == "font"))
        {
            sb.Append("<p class=\"ds-muted\" style=\"margin-top:14px;\">Bundled local fonts: ")
                .Append(Html(string.Join(", ", assets.Assets.Where(static a => a.Kind == "font").Select(static a => $"{a.Family ?? a.Path} ({a.Rights})"))))
                .Append("</p>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string RenderSpacingElevationSection(DesignSystemResolvedModel model)
    {
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var spaces = def.Values.Where(static t => t.Path.StartsWith("space.", StringComparison.Ordinal)).OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var radii = def.Values.Where(static t => t.Path.StartsWith("radius.", StringComparison.Ordinal)).OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var shadows = def.Values.Where(static t => t.Type == "shadow").OrderBy(static t => t.Path, StringComparer.Ordinal).ToArray();
        var otherGroups = def.Values
            .Where(static t => t.Type is not ("color" or "fontFamily" or "typography" or "shadow")
                && !t.Path.StartsWith("space.", StringComparison.Ordinal)
                && !t.Path.StartsWith("radius.", StringComparison.Ordinal))
            .GroupBy(static t => t.Group, StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">LAYOUT, ELEVATION &amp; CUSTOM SCALES</div><h1 class=\"ds-h1\">Spacing Rhythm, Radii &amp; Scales</h1>");

        if (spaces.Length > 0 || radii.Length > 0 || shadows.Length > 0)
        {
            sb.Append("<div class=\"ds-grid ds-grid-2\" style=\"margin-bottom:16px;\">");
            if (spaces.Length > 0)
            {
                sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Spacing Scale</h2>");
                foreach (var s in spaces)
                {
                    sb.Append("<div class=\"ds-space-row\" data-alta-id=\"").Append(Html(s.Path)).Append("\" title=\"").Append(Html(s.Description)).Append("\">");
                    sb.Append("<span class=\"ds-token-name\">").Append(Html(s.Path)).Append("</span>");
                    sb.Append("<span class=\"ds-token-val\">").Append(Html(s.CssValue)).Append("</span>");
                    sb.Append("<div class=\"ds-space-bar\" style=\"width:var(").Append(Html(s.CssVariable)).Append(");max-width:100%;\"></div>");
                    sb.Append("</div>");
                }
                sb.Append("</div>");
            }

            if (radii.Length > 0 || shadows.Length > 0)
            {
                sb.Append("<div class=\"ds-grid\" style=\"align-content:start;\">");
                if (radii.Length > 0)
                {
                    sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Corner Radii</h2><div style=\"display:flex;flex-wrap:wrap;gap:12px;\">");
                    foreach (var r in radii)
                    {
                        sb.Append("<div data-alta-id=\"").Append(Html(r.Path)).Append("\" title=\"").Append(Html(r.Description)).Append("\" style=\"display:flex;flex-direction:column;align-items:center;gap:6px;cursor:pointer;\">");
                        sb.Append("<div style=\"width:56px;height:56px;background:var(--ds-color-surface-subtle, var(--ds-fallback-surface-subtle));border:2px solid var(--ds-color-accent, var(--ds-fallback-accent));border-radius:var(").Append(Html(r.CssVariable)).Append(");\"></div>");
                        sb.Append("<span class=\"ds-token-name\">").Append(Html(r.Path["radius.".Length..])).Append("</span><span class=\"ds-token-val\">").Append(Html(r.CssValue)).Append("</span></div>");
                    }
                    sb.Append("</div></div>");
                }
                if (shadows.Length > 0)
                {
                    sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Elevation</h2><div class=\"ds-grid ds-grid-3\">");
                    foreach (var sh in shadows)
                    {
                        sb.Append("<div data-alta-id=\"").Append(Html(sh.Path)).Append("\" title=\"").Append(Html(sh.Description)).Append("\" style=\"padding:16px;border-radius:var(--ds-radius-md, 6px);background:var(--ds-color-surface-elevated, var(--ds-fallback-surface-elevated));border:1px solid var(--ds-color-border, var(--ds-fallback-border));box-shadow:var(").Append(Html(sh.CssVariable)).Append(");cursor:pointer;\">");
                        sb.Append("<div class=\"ds-token-name\">").Append(Html(sh.Path)).Append("</div>");
                        if (!string.IsNullOrWhiteSpace(sh.Description))
                            sb.Append("<div class=\"ds-note\">").Append(Html(sh.Description)).Append("</div>");
                        sb.Append("</div>");
                    }
                    sb.Append("</div></div>");
                }
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }

        if (otherGroups.Length > 0)
        {
            sb.Append("<div class=\"ds-grid ds-comp-grid\">");
            foreach (var grp in otherGroups)
                sb.Append(RenderGenericTokenGroupCard(PrettifySlug(grp.Key), [.. grp.OrderBy(static t => t.Path, StringComparer.Ordinal)]));
            sb.Append("</div>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string RenderGenericTokenGroupCard(string heading, IReadOnlyList<ResolvedDesignToken> tokens)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">").Append(Html(heading)).Append("</h2>");
        if (tokens.Count == 0)
        {
            sb.Append("<p class=\"ds-muted\">No tokens in this group yet.</p></div>");
            return sb.ToString();
        }
        sb.Append("<table class=\"ds-table\"><thead><tr><th>Name</th><th>Value</th><th>Usage notes</th></tr></thead><tbody>");
        foreach (var tok in tokens)
        {
            var shortName = tok.Path.Contains('.') ? tok.Path[(tok.Path.IndexOf('.') + 1)..] : tok.Path;
            sb.Append("<tr data-alta-id=\"").Append(Html(tok.Path)).Append("\" style=\"cursor:pointer;\">");
            sb.Append("<td><code>").Append(Html(shortName)).Append("</code></td>");
            sb.Append("<td>");
            if (tok.Type == "color")
                sb.Append("<span class=\"ds-dot\" style=\"background:").Append(Html(tok.CssValue)).Append(";\"></span>");
            sb.Append("<code>").Append(Html(tok.CssValue)).Append("</code></td>");
            sb.Append("<td style=\"color:var(--ds-color-ink-muted, var(--ds-fallback-ink-muted));\">").Append(Html(tok.Description ?? "—")).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table></div>");
        return sb.ToString();
    }

    private static string RenderAssetsSection(DesignSystemAssetCatalog assets, string assetUrlPrefix)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">ASSETS &amp; MEDIA</div><h1 class=\"ds-h1\">Brand Assets &amp; Local Fonts</h1>");
        if (assets.Assets.Count == 0)
        {
            sb.Append("<p class=\"ds-muted\">No local assets cataloged yet. Place SVGs, images, or font files under <code>assets/</code> and register them in <code>assets/catalog.json</code>.</p></div>");
            return sb.ToString();
        }

        foreach (var group in assets.Assets.GroupBy(static a => a.Kind, StringComparer.OrdinalIgnoreCase).OrderBy(static g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("<h2 class=\"ds-h2\" style=\"margin-top:16px;\">").Append(Html(PrettifySlug(group.Key))).Append("</h2>");
            sb.Append("<div class=\"ds-grid ds-grid-4\" style=\"margin-bottom:18px;\">");
            foreach (var asset in group.OrderBy(static a => a.Path, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(asset.Path);
                sb.Append("<div class=\"ds-asset-tile\">");
                sb.Append("<div class=\"ds-asset-preview\">");
                if (string.Equals(asset.Kind, "font", StringComparison.OrdinalIgnoreCase))
                    sb.Append("<span style=\"font-size:28px;font-family:'").Append(Html(asset.Family ?? name)).Append("', sans-serif;\">Aa</span>");
                else
                    sb.Append("<img src=\"").Append(Html(assetUrlPrefix + asset.Path)).Append("\" alt=\"").Append(Html(name)).Append("\" />");
                sb.Append("</div>");
                sb.Append("<span class=\"ds-token-name\" style=\"max-width:100%;\" title=\"").Append(Html(asset.Path)).Append("\">").Append(Html(name)).Append("</span>");
                sb.Append("<span class=\"ds-alias-pill\">").Append(Html(asset.Rights)).Append("</span>");
                sb.Append("</div>");
            }
            sb.Append("</div>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string RenderComponentsSection(IReadOnlyList<DesignSystemComponentRecipe> components, string? modeLabel)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">COMPONENT SPECIMENS").Append(modeLabel is not null ? $" · {Html(modeLabel.ToUpperInvariant())} MODE" : string.Empty).Append("</div>");
        sb.Append("<h1 class=\"ds-h1\">Shadow-DOM Component Recipes</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">Data-only declarative recipes rendered in isolated Shadow DOM using canonical --ds-* tokens.</p>");

        sb.Append("<div class=\"ds-grid ds-comp-grid\">");
        foreach (var comp in components)
        {
            sb.Append("<div class=\"ds-card\" data-alta-id=\"component.").Append(Html(comp.Id)).Append("\">");
            sb.Append("<div style=\"display:flex;justify-content:space-between;align-items:baseline;margin-bottom:6px;\"><h2 class=\"ds-h2\" style=\"margin:0;\">").Append(Html(comp.Name)).Append("</h2><span class=\"ds-token-val\">").Append(Html(comp.Category)).Append("</span></div>");
            if (!string.IsNullOrWhiteSpace(comp.Description))
                sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:12px;\">").Append(Html(comp.Description)).Append("</p>");
            sb.Append("<div class=\"ds-recipe-slot\" style=\"display:flex;flex-wrap:wrap;gap:12px;align-items:flex-start;\">");
            foreach (var variant in comp.Variants)
            {
                sb.Append("<div data-ds-shadow-recipe=\"1\" data-ds-css=\"").Append(Html(comp.Css)).Append("\"><template>")
                    .Append(RenderRecipeNode(variant.Root))
                    .Append("</template></div>");
            }

            sb.Append("</div></div>");
        }

        sb.Append("</div></div>");
        return sb.ToString();
    }

    private static string RenderDeckMastersSection(string title, DesignSystemResolvedModel model, DesignSystemDeckPatterns deck)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">DESIGN.DECK-THEME/V1</div><h1 class=\"ds-h1\">Presentation Deck Masters (16:9)</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">Canonical slide archetypes for ").Append(Html(title)).Append(" (").Append(deck.SlideWidth).Append('×').Append(deck.SlideHeight).Append("px, margins ").Append(deck.MarginX).Append('/').Append(deck.MarginY).Append("px).</p>");

        sb.Append("<div class=\"ds-grid ds-grid-3\">");
        foreach (var master in deck.Masters)
        {
            sb.Append("<div class=\"ds-mini-slide\" data-tone=\"").Append(Html(master.Tone)).Append("\" data-alta-id=\"deck.").Append(Html(master.Id)).Append("\">");
            sb.Append("<div style=\"font:600 10px/1 var(--ds-font-mono);text-transform:uppercase;letter-spacing:0.08em;opacity:0.75;\">").Append(Html(master.Name)).Append("</div>");
            sb.Append("<div><div style=\"font:700 17px/1.2 var(--ds-font-display);margin-bottom:6px;\">").Append(Html(master.SampleHeading)).Append("</div>");
            sb.Append("<div style=\"font:400 12px/1.4 var(--ds-font-body);opacity:0.85;\">").Append(Html(master.SampleBody)).Append("</div></div>");
            if (master.Layout == "content-chart")
            {
                sb.Append("<div class=\"ds-bar-chart\" style=\"height:36px;\">");
                for (var i = 0; i < 5; i++)
                {
                    var h = 35 + i * 14;
                    sb.Append("<div class=\"ds-bar\" style=\"height:").Append(h).Append("%;background:var(--ds-chart-").Append((i % Math.Max(1, deck.ChartSeries.Count)) + 1).Append(", var(--ds-color-accent));\"></div>");
                }

                sb.Append("</div>");
            }

            sb.Append("</div>");
        }

        sb.Append("</div></div>");
        return sb.ToString();
    }

    private static string RenderTokenMatrixSection(DesignSystemResolvedModel model)
    {
        var allPaths = model.ByMode.Values.SelectMany(static m => m.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\"><div class=\"ds-kicker\">MULTI-MODE MATRIX</div><h1 class=\"ds-h1\">Token Matrix</h1>");
        sb.Append("<table class=\"ds-table\"><thead><tr><th>Token</th><th>Type</th>");
        foreach (var m in model.Modes) sb.Append("<th>").Append(Html(m)).Append("</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var path in allPaths)
        {
            var sampleTok = model.ByMode.Values.Select(m => m.GetValueOrDefault(path)).FirstOrDefault(static t => t is not null);
            sb.Append("<tr data-alta-id=\"").Append(Html(path)).Append("\"><td><code>").Append(Html(path)).Append("</code></td><td>").Append(Html(sampleTok?.Type ?? "")).Append("</td>");
            foreach (var m in model.Modes)
            {
                var tok = model.ByMode.TryGetValue(m, out var dict) ? dict.GetValueOrDefault(path) : null;
                sb.Append("<td>");
                if (tok is not null)
                {
                    if (tok.Type == "color")
                        sb.Append("<span class=\"ds-dot\" style=\"background:").Append(Html(tok.CssValue)).Append(";\"></span>");
                    sb.Append("<code>").Append(Html(tok.CssValue)).Append("</code>");
                }

                sb.Append("</td>");
            }

            sb.Append("</tr>");
        }

        sb.Append("</tbody></table></div>");
        return sb.ToString();
    }

    private static string RenderGuidelinesSection(string proseMd, DesignSystemReviewDecisionSet decisions, DesignSystemAuditReport audit)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">DESIGN.MD &amp; AUDIT</div><h1 class=\"ds-h1\">Guidelines &amp; System Brief</h1>");
        sb.Append("<div class=\"ds-card ds-prose\" style=\"margin-bottom:20px;\" data-alta-id=\"guidelines.prose\">")
            .Append(RenderMarkdownHtml(proseMd))
            .Append("</div>");

        if (decisions.Decisions.Count > 0)
        {
            sb.Append("<h2 class=\"ds-h2\">Extraction Review Decisions</h2><div class=\"ds-grid ds-grid-2\" style=\"margin-bottom:20px;\">");
            foreach (var dec in decisions.Decisions)
            {
                sb.Append("<div class=\"ds-card\"><div class=\"ds-kicker\">").Append(Html(dec.Group)).Append(" · ").Append(Html(dec.Status.ToUpperInvariant())).Append("</div>");
                sb.Append("<strong>").Append(Html(dec.Title)).Append("</strong>");
                if (!string.IsNullOrWhiteSpace(dec.Summary)) sb.Append("<p class=\"ds-muted\" style=\"margin-top:4px;\">").Append(Html(dec.Summary)).Append("</p>");
                sb.Append("</div>");
            }

            sb.Append("</div>");
        }

        if (audit.Diagnostics.Count > 0)
        {
            sb.Append("<h2 class=\"ds-h2\">Diagnostics</h2><ul>");
            foreach (var d in audit.Diagnostics)
                sb.Append("<li><code>[").Append(Html(d.Severity)).Append("] ").Append(Html(d.Code)).Append("</code> — ").Append(Html(d.Message)).Append("</li>");
            sb.Append("</ul>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string RenderDocSection(DesignSystemDocEntry doc)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\" data-alta-id=\"doc:").Append(Html(doc.Id)).Append("\">");
        sb.Append("<div class=\"ds-kicker\">MARKDOWN DOCUMENT · ").Append(Html(doc.Path)).Append("</div>");
        sb.Append("<div class=\"ds-card ds-prose\">").Append(RenderMarkdownHtml(doc.Markdown)).Append("</div>");
        sb.Append("</div>");
        return sb.ToString();
    }

    // Minimal, strictly HTML-escaped Markdown renderer for DESIGN.md and docs/*.md (no raw HTML pass-through).
    internal static string RenderMarkdownHtml(string markdown)
    {
        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder();
        var inUl = false;
        var inOl = false;
        var inCode = false;
        var inTable = false;

        void CloseLists()
        {
            if (inUl) { sb.Append("</ul>"); inUl = false; }
            if (inOl) { sb.Append("</ol>"); inOl = false; }
            if (inTable) { sb.Append("</tbody></table>"); inTable = false; }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                CloseLists();
                if (!inCode) { sb.Append("<pre><code>"); inCode = true; }
                else { sb.Append("</code></pre>"); inCode = false; }
                continue;
            }
            if (inCode)
            {
                sb.Append(Html(raw)).Append('\n');
                continue;
            }
            if (trimmed.Length == 0)
            {
                CloseLists();
                continue;
            }
            if (trimmed.StartsWith("#### ", StringComparison.Ordinal)) { CloseLists(); sb.Append("<h4>").Append(RenderInlineMarkdown(trimmed[5..])).Append("</h4>"); continue; }
            if (trimmed.StartsWith("### ", StringComparison.Ordinal)) { CloseLists(); sb.Append("<h3>").Append(RenderInlineMarkdown(trimmed[4..])).Append("</h3>"); continue; }
            if (trimmed.StartsWith("## ", StringComparison.Ordinal)) { CloseLists(); sb.Append("<h2>").Append(RenderInlineMarkdown(trimmed[3..])).Append("</h2>"); continue; }
            if (trimmed.StartsWith("# ", StringComparison.Ordinal)) { CloseLists(); sb.Append("<h1>").Append(RenderInlineMarkdown(trimmed[2..])).Append("</h1>"); continue; }
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                CloseLists();
                sb.Append("<blockquote><p>").Append(RenderInlineMarkdown(trimmed[2..])).Append("</p></blockquote>");
                continue;
            }
            if (trimmed.StartsWith("|", StringComparison.Ordinal) && trimmed.EndsWith("|", StringComparison.Ordinal))
            {
                var cells = trimmed.Trim('|').Split('|').Select(static c => c.Trim()).ToArray();
                if (!inTable && i + 1 < lines.Length && lines[i + 1].Trim().StartsWith("|", StringComparison.Ordinal) && lines[i + 1].Contains("---", StringComparison.Ordinal))
                {
                    CloseLists();
                    sb.Append("<table class=\"ds-table\" style=\"margin:10px 0;\"><thead><tr>");
                    foreach (var cell in cells) sb.Append("<th>").Append(RenderInlineMarkdown(cell)).Append("</th>");
                    sb.Append("</tr></thead><tbody>");
                    inTable = true;
                    i++; // skip separator row
                    continue;
                }
                if (inTable)
                {
                    sb.Append("<tr>");
                    foreach (var cell in cells) sb.Append("<td>").Append(RenderInlineMarkdown(cell)).Append("</td>");
                    sb.Append("</tr>");
                    continue;
                }
            }
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (inOl) { sb.Append("</ol>"); inOl = false; }
                if (inTable) { sb.Append("</tbody></table>"); inTable = false; }
                if (!inUl) { sb.Append("<ul>"); inUl = true; }
                sb.Append("<li>").Append(RenderInlineMarkdown(trimmed[2..])).Append("</li>");
                continue;
            }
            var dotIdx = trimmed.IndexOf(". ", StringComparison.Ordinal);
            if (dotIdx is > 0 and <= 3 && trimmed[..dotIdx].All(char.IsAsciiDigit))
            {
                if (inUl) { sb.Append("</ul>"); inUl = false; }
                if (inTable) { sb.Append("</tbody></table>"); inTable = false; }
                if (!inOl) { sb.Append("<ol>"); inOl = true; }
                sb.Append("<li>").Append(RenderInlineMarkdown(trimmed[(dotIdx + 2)..])).Append("</li>");
                continue;
            }
            CloseLists();
            sb.Append("<p>").Append(RenderInlineMarkdown(trimmed)).Append("</p>");
        }

        if (inCode) sb.Append("</code></pre>");
        CloseLists();
        return sb.ToString();
    }

    private static string RenderInlineMarkdown(string text)
    {
        var encoded = Html(text);
        var sb = new StringBuilder(encoded.Length + 16);
        for (var i = 0; i < encoded.Length;)
        {
            if (encoded[i] == '`')
            {
                var end = encoded.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    sb.Append("<code>").Append(encoded, i + 1, end - i - 1).Append("</code>");
                    i = end + 1;
                    continue;
                }
            }
            if (i + 1 < encoded.Length && encoded[i] == '*' && encoded[i + 1] == '*')
            {
                var end = encoded.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    sb.Append("<strong>").Append(encoded, i + 2, end - i - 2).Append("</strong>");
                    i = end + 2;
                    continue;
                }
            }
            if (encoded[i] == '*')
            {
                var end = encoded.IndexOf('*', i + 1);
                if (end > i + 1)
                {
                    sb.Append("<em>").Append(encoded, i + 1, end - i - 1).Append("</em>");
                    i = end + 1;
                    continue;
                }
            }
            sb.Append(encoded[i]);
            i++;
        }
        return sb.ToString();
    }

    // Renders a strictly declarative component recipe node (allowlisted tags & attributes, HTML-escaped text, zero JS).
    internal static string RenderRecipeNode(DesignSystemRecipeNode node)
    {
        var tag = AllowedRecipeTags.Contains(node.Tag) ? node.Tag.ToLowerInvariant() : "div";
        var sb = new StringBuilder();
        sb.Append('<').Append(tag);
        if (!string.IsNullOrWhiteSpace(node.ClassName))
            sb.Append(" class=\"").Append(Html(node.ClassName)).Append('"');
        if (node.Attributes is not null)
        {
            foreach (var (k, v) in node.Attributes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (!AllowedRecipeAttributes.Contains(k)) continue;
                sb.Append(' ').Append(k.ToLowerInvariant()).Append("=\"").Append(Html(v)).Append('"');
            }
        }

        if (tag == "input")
        {
            sb.Append(" />");
            return sb.ToString();
        }

        sb.Append('>');
        if (!string.IsNullOrEmpty(node.Text)) sb.Append(Html(node.Text));
        if (node.Children is not null)
        {
            foreach (var child in node.Children) sb.Append(RenderRecipeNode(child));
        }

        sb.Append("</").Append(tag).Append('>');
        return sb.ToString();
    }

    private static string Html(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
