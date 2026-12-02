using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Plugin.DesignSystem;

public static partial class DesignSystemCompiler
{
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
        html, body { margin: 0; padding: 0; background: var(--ds-color-surface, #FAF8F4); color: var(--ds-color-ink, #151619); font-family: var(--ds-font-body, system-ui, sans-serif); font-size: 14px; line-height: 1.5; -webkit-font-smoothing: antialiased; }
        .ds-board { padding: 28px 32px; min-height: 100vh; }
        .ds-kicker { font: 600 11px/1 var(--ds-font-mono, monospace); text-transform: uppercase; letter-spacing: 0.08em; color: var(--ds-color-accent); margin-bottom: 6px; }
        .ds-h1 { font: 700 28px/1.15 var(--ds-font-display, serif); letter-spacing: -0.02em; margin: 0 0 8px 0; color: var(--ds-color-ink); }
        .ds-h2 { font: 600 17px/1.25 var(--ds-font-display, serif); margin: 0 0 10px 0; color: var(--ds-color-ink); }
        .ds-muted { color: var(--ds-color-ink-muted); font-size: 13px; margin: 0; }
        .ds-grid { display: grid; gap: 16px; }
        .ds-grid-2 { grid-template-columns: repeat(2, minmax(0, 1fr)); }
        .ds-grid-3 { grid-template-columns: repeat(3, minmax(0, 1fr)); }
        .ds-grid-4 { grid-template-columns: repeat(4, minmax(0, 1fr)); }
        .ds-swatch-strip { display: grid; grid-template-columns: repeat(auto-fill, minmax(116px, 1fr)); gap: 10px; margin-bottom: 20px; }
        .ds-card { background: var(--ds-color-surface-elevated); border: 1px solid var(--ds-color-border); border-radius: var(--ds-radius-lg, 10px); padding: 16px 18px; box-shadow: var(--ds-shadow-sm); min-width: 0; }
        .ds-swatch-card { background: var(--ds-color-surface-elevated); border: 1px solid var(--ds-color-border); border-radius: var(--ds-radius-md, 6px); overflow: hidden; cursor: pointer; transition: border-color 120ms ease, transform 120ms ease; min-width: 0; }
        .ds-swatch-card:hover { border-color: var(--ds-color-accent); }
        .ds-swatch-fill { height: 58px; border-bottom: 1px solid var(--ds-color-border); box-shadow: inset 0 0 0 1px rgba(128,128,128,0.18); position: relative; }
        .ds-swatch-meta { padding: 8px 10px; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
        .ds-token-name { font: 600 11.5px/1.25 var(--ds-font-mono, monospace); color: var(--ds-color-ink); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .ds-token-val { font: 400 11px/1.25 var(--ds-font-mono, monospace); color: var(--ds-color-ink-muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .ds-alias-pill { display: inline-block; padding: 1px 6px; border-radius: 999px; background: var(--ds-color-surface-subtle); border: 1px solid var(--ds-color-border); font: 500 10px/1.4 var(--ds-font-mono, monospace); color: var(--ds-color-ink-muted); margin-top: 2px; width: fit-content; }
        .ds-badge { display: inline-flex; align-items: center; gap: 4px; padding: 2px 8px; border-radius: 999px; font: 600 10px/1.4 var(--ds-font-mono, monospace); border: 1px solid var(--ds-color-border); white-space: nowrap; }
        .ds-badge-pass { color: var(--ds-color-success); border-color: var(--ds-color-success); }
        .ds-badge-fail { color: var(--ds-color-danger); border-color: var(--ds-color-danger); }
        .ds-badge-review { color: var(--ds-color-warning); border-color: var(--ds-color-warning); }
        .ds-table { width: 100%; border-collapse: collapse; font-size: 12px; }
        .ds-table th { text-align: left; font: 600 11px/1.2 var(--ds-font-mono, monospace); text-transform: uppercase; letter-spacing: 0.05em; color: var(--ds-color-ink-muted); padding: 8px 10px; border-bottom: 1px solid var(--ds-color-border); }
        .ds-table td { padding: 7px 10px; border-bottom: 1px solid var(--ds-color-border); vertical-align: middle; font-variant-numeric: tabular-nums; }
        .ds-dot { display: inline-block; width: 14px; height: 14px; border-radius: 3px; border: 1px solid var(--ds-color-border-strong); box-shadow: inset 0 0 0 1px rgba(128,128,128,0.22); vertical-align: middle; margin-right: 6px; }
        .ds-mini-slide { aspect-ratio: 16 / 9; border-radius: var(--ds-radius-md, 6px); border: 1px solid var(--ds-color-border); padding: 18px 20px; display: flex; flex-direction: column; justify-content: space-between; overflow: hidden; background: var(--ds-color-surface); color: var(--ds-color-ink); box-shadow: var(--ds-shadow-sm); position: relative; }
        .ds-mini-slide::after { content: ''; position: absolute; inset: 10px; border: 1px dashed color-mix(in srgb, currentColor 18%, transparent); border-radius: 3px; pointer-events: none; }
        .ds-mini-slide[data-tone="accent-invert"] { background: var(--ds-color-accent); color: var(--ds-color-on-accent); border-color: transparent; }
        .ds-mini-slide[data-tone="surface-elevated"] { background: var(--ds-color-surface-elevated); }
        .ds-bar-chart { display: flex; align-items: flex-end; gap: 6px; height: 52px; margin-top: 8px; }
        .ds-bar { flex: 1; border-radius: 3px 3px 0 0; }
        .ds-type-row { display: grid; grid-template-columns: 160px minmax(0, 1fr); gap: 14px; align-items: baseline; padding: 10px 0; border-bottom: 1px solid var(--ds-color-border); cursor: pointer; }
        .ds-space-row { display: grid; grid-template-columns: 112px 68px minmax(0, 1fr); gap: 10px; align-items: center; padding: 7px 0; border-bottom: 1px solid var(--ds-color-border); }
        .ds-space-bar { height: 12px; background: var(--ds-color-accent); border-radius: 3px; min-width: 4px; }
        .ds-recipe-slot { padding: 14px; border-radius: var(--ds-radius-md, 6px); background: var(--ds-color-surface); border: 1px dashed var(--ds-color-border); }
        .ds-toolbar { position: sticky; top: 0; z-index: 20; display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 8px 16px; background: var(--ds-color-surface-elevated); border-bottom: 1px solid var(--ds-color-border); overflow-x: auto; }
        .ds-nav { display: flex; flex-wrap: nowrap; gap: 4px; flex: 0 0 auto; }
        .ds-nav button, .ds-pill-btn { appearance: none; border: 1px solid var(--ds-color-border); background: transparent; color: var(--ds-color-ink-muted); padding: 4px 9px; border-radius: var(--ds-radius-sm, 4px); font: 500 11.5px/1.2 var(--ds-font-body, sans-serif); cursor: pointer; white-space: nowrap; flex: 0 0 auto; }
        .ds-nav button[aria-pressed="true"], .ds-pill-btn[aria-pressed="true"] { background: var(--ds-color-accent); color: var(--ds-color-on-accent); border-color: transparent; }
        .ds-section-view { display: none; }
        .ds-section-view.is-active { display: block; }
        [data-alta-id] { outline-offset: 2px; }
        body[data-ds-inspect="true"] [data-alta-id]:hover { outline: 1px dashed var(--ds-color-accent); }
        @media (max-width: 760px) {
          .ds-board { padding: 18px 16px; }
          .ds-grid-2, .ds-grid-3, .ds-grid-4 { grid-template-columns: 1fr; }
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

    private static string EmitOverviewBoard(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit, DesignSystemDeckPatterns deck)
        => EmitBoardShell($"{title} — Overview", RenderOverviewSection(title, model, audit, deck), "../tokens.css", "../slides.css", forcedMode: model.DefaultMode);

    private static string EmitColorsBoard(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit)
        => EmitBoardShell($"{title} — Colors & Contrast", RenderColorsSection(model, audit), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitTypographyBoard(string title, DesignSystemResolvedModel model, DesignSystemAssetCatalog assets)
        => EmitBoardShell($"{title} — Typography", RenderTypographySection(model, assets), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitSpacingElevationBoard(string title, DesignSystemResolvedModel model)
        => EmitBoardShell($"{title} — Spacing, Radius & Elevation", RenderSpacingElevationSection(model), "../tokens.css", forcedMode: model.DefaultMode);

    private static string EmitComponentsBoard(string title, IReadOnlyList<DesignSystemComponentRecipe> components, string mode)
        => EmitBoardShell($"{title} — Components ({mode})", RenderComponentsSection(components, mode), "../tokens.css", forcedMode: mode);

    private static string EmitDeckMastersBoard(string title, DesignSystemResolvedModel model, DesignSystemDeckPatterns deck)
        => EmitBoardShell($"{title} — Deck Masters", RenderDeckMastersSection(title, model, deck), "../tokens.css", "../slides.css", forcedMode: model.DefaultMode);

    private static string EmitGuidelinesBoard(string title, string proseMd, DesignSystemReviewDecisionSet decisions, DesignSystemAuditReport audit)
        => EmitBoardShell($"{title} — Guidelines & Audit", RenderGuidelinesSection(proseMd, decisions, audit), "../tokens.css", forcedMode: "light");

    private static string EmitStandaloneSpecimenHtml(
        string title,
        DesignSystemResolvedModel model,
        DesignSystemAuditReport audit,
        DesignSystemDeckPatterns deck,
        IReadOnlyList<DesignSystemComponentRecipe> components,
        DesignSystemAssetCatalog assets,
        DesignSystemReviewDecisionSet decisions,
        string proseMd)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <header class="ds-toolbar">
              <nav class="ds-nav" aria-label="Design System Views">
                <button type="button" data-ds-tab="overview" aria-pressed="true">Overview</button>
                <button type="button" data-ds-tab="colors" aria-pressed="false">Colors &amp; Contrast</button>
                <button type="button" data-ds-tab="typography" aria-pressed="false">Typography</button>
                <button type="button" data-ds-tab="spacing" aria-pressed="false">Spacing &amp; Elevation</button>
                <button type="button" data-ds-tab="components" aria-pressed="false">Components &amp; Decks</button>
                <button type="button" data-ds-tab="matrix" aria-pressed="false">Token Matrix</button>
                <button type="button" data-ds-tab="guidelines" aria-pressed="false">Guidelines &amp; Export</button>
              </nav>
              <div style="display:flex;gap:6px;align-items:center;">
                <button type="button" class="ds-pill-btn" data-ds-mode-btn="light" aria-pressed="true">Light</button>
                <button type="button" class="ds-pill-btn" data-ds-mode-btn="dark" aria-pressed="false">Dark</button>
                <button type="button" class="ds-pill-btn" data-ds-interact-toggle aria-pressed="false">Interact</button>
              </div>
            </header>
            """);

        sb.Append("<main>");
        sb.Append("<section class=\"ds-section-view is-active\" data-ds-view=\"overview\">").Append(RenderOverviewSection(title, model, audit, deck)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"colors\">").Append(RenderColorsSection(model, audit)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"typography\">").Append(RenderTypographySection(model, assets)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"spacing\">").Append(RenderSpacingElevationSection(model)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"components\">").Append(RenderComponentsSection(components, null)).Append(RenderDeckMastersSection(title, model, deck)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"matrix\">").Append(RenderTokenMatrixSection(model)).Append("</section>");
        sb.Append("<section class=\"ds-section-view\" data-ds-view=\"guidelines\">").Append(RenderGuidelinesSection(proseMd, decisions, audit)).Append("</section>");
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

    private static string RenderOverviewSection(string title, DesignSystemResolvedModel model, DesignSystemAuditReport audit, DesignSystemDeckPatterns deck)
    {
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var colorCount = def.Values.Count(static t => t.Type == "color");
        var totalCount = def.Count;
        var swatchRoles = new[] { "color.surface", "color.surface-elevated", "color.ink", "color.accent", "color.secondary", "color.success", "color.danger" }
            .Where(def.ContainsKey)
            .ToArray();

        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\" data-alta-id=\"system.overview\">");
        sb.Append("<div class=\"ds-kicker\">DESIGN SYSTEM · ").Append(Html(string.Join(" / ", model.Modes))).Append("</div>");
        sb.Append("<h1 class=\"ds-h1\">").Append(Html(title)).Append("</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">")
            .Append(totalCount).Append(" canonical DTCG tokens (").Append(colorCount).Append(" color roles) · ")
            .Append(audit.WcagFailureCount == 0 ? "All WCAG 2.2 AA gates passing" : $"{audit.WcagFailureCount} WCAG 2.2 AA contrast issue(s)")
            .Append("</p>");

        // Key palette strip (responsive auto-fill so swatches never clip on narrow panes)
        sb.Append("<div class=\"ds-swatch-strip\">");
        foreach (var role in swatchRoles)
        {
            var tok = def[role];
            sb.Append("<div class=\"ds-swatch-card\" data-alta-id=\"").Append(Html(tok.Path)).Append("\">");
            sb.Append("<div class=\"ds-swatch-fill\" style=\"height:44px;background:var(").Append(Html(tok.CssVariable)).Append(");\"></div>");
            sb.Append("<div class=\"ds-swatch-meta\"><span class=\"ds-token-name\">").Append(Html(role["color.".Length..])).Append("</span><span class=\"ds-token-val\">").Append(Html(tok.CssValue)).Append("</span></div>");
            sb.Append("</div>");
        }

        sb.Append("</div>");

        // Side-by-side Mini App Card + Mini 16:9 Slide (updates live on every token edit!)
        sb.Append("<div class=\"ds-grid ds-grid-2\">");
        sb.Append("""
            <div class="ds-card" data-alta-id="preview.mini-app">
              <div class="ds-kicker">LIVE APP SPECIMEN</div>
              <h2 class="ds-h2" style="margin-bottom:4px;">Workspace Overview</h2>
              <p class="ds-muted" style="margin-bottom:14px;">Semantic tokens drive cards, badges, and actions automatically.</p>
              <div style="display:flex;gap:8px;align-items:center;margin-bottom:14px;">
                <span style="padding:6px 12px;border-radius:var(--ds-radius-md);background:var(--ds-color-accent);color:var(--ds-color-on-accent);font:600 12px/1 var(--ds-font-body);" data-alta-id="color.accent">Primary Action</span>
                <span style="padding:6px 12px;border-radius:var(--ds-radius-md);border:1px solid var(--ds-color-border-strong);color:var(--ds-color-ink);font:500 12px/1 var(--ds-font-body);" data-alta-id="color.border-strong">Secondary</span>
              </div>
              <div style="padding:10px 12px;border-radius:var(--ds-radius-sm);background:var(--ds-color-surface-subtle);display:flex;justify-content:space-between;font-family:var(--ds-font-mono);font-size:12px;">
                <span style="color:var(--ds-color-ink-muted);">WCAG 2.2 AA</span>
                <span style="color:var(--ds-color-success);font-weight:600;">VERIFIED</span>
              </div>
            </div>
            """);

        sb.Append("<div class=\"ds-mini-slide\" data-alta-id=\"preview.mini-slide\">");
        sb.Append("<div><div class=\"ds-kicker\">LIVE 16:9 SLIDE PREVIEW</div><div style=\"font:700 20px/1.15 var(--ds-font-display);margin-bottom:4px;\">").Append(Html(title)).Append("</div><p class=\"ds-muted\" style=\"font-size:12px;\">Deck geometry ").Append(deck.SlideWidth).Append('×').Append(deck.SlideHeight).Append(" · Chart palette</p></div>");
        sb.Append("<div class=\"ds-bar-chart\">");
        var heights = new[] { 42, 68, 54, 88, 76, 95 };
        for (var i = 0; i < heights.Length; i++)
        {
            var barVar = $"var(--ds-chart-{(i % Math.Max(1, deck.ChartSeries.Count)) + 1}, var(--ds-color-accent))";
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
            sb.Append("<div><div class=\"ds-token-name\">").Append(Html(t.Path)).Append("</div><div class=\"ds-token-val\">").Append(Html(t.CssValue)).Append("</div></div>");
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

        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">LAYOUT &amp; ELEVATION</div><h1 class=\"ds-h1\">Spacing Rhythm, Radii &amp; Shadows</h1>");

        sb.Append("<div class=\"ds-grid ds-grid-2\">");
        sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Spacing Scale</h2>");
        foreach (var s in spaces)
        {
            sb.Append("<div class=\"ds-space-row\" data-alta-id=\"").Append(Html(s.Path)).Append("\">");
            sb.Append("<span class=\"ds-token-name\">").Append(Html(s.Path)).Append("</span>");
            sb.Append("<span class=\"ds-token-val\">").Append(Html(s.CssValue)).Append("</span>");
            sb.Append("<div class=\"ds-space-bar\" style=\"width:var(").Append(Html(s.CssVariable)).Append(");max-width:100%;\"></div>");
            sb.Append("</div>");
        }

        sb.Append("</div>");

        sb.Append("<div class=\"ds-grid\" style=\"align-content:start;\">");
        sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Corner Radii</h2><div style=\"display:flex;flex-wrap:wrap;gap:12px;\">");
        foreach (var r in radii)
        {
            sb.Append("<div data-alta-id=\"").Append(Html(r.Path)).Append("\" style=\"display:flex;flex-direction:column;align-items:center;gap:6px;cursor:pointer;\">");
            sb.Append("<div style=\"width:56px;height:56px;background:var(--ds-color-surface-subtle);border:2px solid var(--ds-color-accent);border-radius:var(").Append(Html(r.CssVariable)).Append(");\"></div>");
            sb.Append("<span class=\"ds-token-name\">").Append(Html(r.Path["radius.".Length..])).Append("</span><span class=\"ds-token-val\">").Append(Html(r.CssValue)).Append("</span></div>");
        }

        sb.Append("</div></div>");

        sb.Append("<div class=\"ds-card\"><h2 class=\"ds-h2\">Elevation</h2><div class=\"ds-grid ds-grid-3\">");
        foreach (var sh in shadows)
        {
            sb.Append("<div data-alta-id=\"").Append(Html(sh.Path)).Append("\" style=\"padding:16px;border-radius:var(--ds-radius-md);background:var(--ds-color-surface-elevated);border:1px solid var(--ds-color-border);box-shadow:var(").Append(Html(sh.CssVariable)).Append(");cursor:pointer;\">");
            sb.Append("<div class=\"ds-token-name\">").Append(Html(sh.Path)).Append("</div></div>");
        }

        sb.Append("</div></div></div></div></div>");
        return sb.ToString();
    }

    private static string RenderComponentsSection(IReadOnlyList<DesignSystemComponentRecipe> components, string? modeLabel)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"ds-board\">");
        sb.Append("<div class=\"ds-kicker\">COMPONENT SPECIMENS").Append(modeLabel is not null ? $" · {Html(modeLabel.ToUpperInvariant())} MODE" : string.Empty).Append("</div>");
        sb.Append("<h1 class=\"ds-h1\">Shadow-DOM Component Recipes</h1>");
        sb.Append("<p class=\"ds-muted\" style=\"margin-bottom:18px;\">Data-only declarative recipes rendered in isolated Shadow DOM using canonical --ds-* tokens.</p>");

        sb.Append("<div class=\"ds-grid ds-grid-2\">");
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
        sb.Append("<div class=\"ds-card\" style=\"margin-bottom:20px;white-space:pre-wrap;font-family:var(--ds-font-body);line-height:1.65;\" data-alta-id=\"guidelines.prose\">")
            .Append(Html(proseMd.Trim()))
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
