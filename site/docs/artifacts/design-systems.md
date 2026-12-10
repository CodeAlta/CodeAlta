---
title: Design systems
---

# Design systems

A design system artifact is a reusable visual language kept as a folder of your project, by default `artifacts/<name>/`. It holds canonical W3C DTCG 2025.10 design tokens, light and dark modes, typography scales, Shadow-DOM component recipes, 16:9 presentation deck masters, local brand assets, and a human- and agent-readable `DESIGN.md` brief.

CodeAlta compiles the canonical files into a multi-page spatial studio (`Board`, `Focus`, and `Grid` views), checks every foreground/background pair against WCAG 2.2 AA contrast thresholds, and projects pinned snapshots into pages or other consumer artifacts on demand.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-design-system-board.webp" alt="CodeAlta Desktop showing a Design System artifact in Board View with four light foundation artboards on a pan and zoom canvas, the Pages rail on the left, and the Blueprint Inspector on the right" loading="lazy">
  <figcaption class="small text-secondary mt-2">Board View shows the Foundations artboards on a pan-and-zoom canvas beside the Pages rail and the Blueprint Inspector.</figcaption>
</figure>

## Create a design system

In CodeAlta Desktop:

- Open **Artifacts** in the rail (or run `/artifacts`) and choose the **Design System** card. Give it a title, pick a project, and choose **Create & open**.
- Or ask a session directly, for example `/design-system create an editorial warm-paper design system for our analytics console` or ask it to extract tokens from an existing repository, CSS file, or `DESIGN.md`. The built-in skill `artifact-design-system` creates the artifact, authors canonical tokens through typed operations, verifies contrast in both light and dark modes, and opens the studio beside the session.

Six neutral starting presets are available via CLI or agent prompt: `swiss-editorial`, `technical-dark`, `warm-paper`, `high-contrast-mono`, `executive-deck`, and `clean-product`.

## Navigate the spatial stage

A design system opens in **Board View** by default, organized into logical pages in the collapsible **Pages** rail (`Foundations`, `UI & Deck Specimens`, and `Guidelines & Audit`). Use the single view switch in the header bar to move between:

- **Board** — an infinite pan-and-zoom canvas showing related artboards side by side (such as Light and Dark component recipes above 16:9 presentation deck masters). Hold `Space` or switch to the Hand tool (`H`) to pan, `Ctrl`+wheel or trackpad pinch to zoom around the cursor, `Shift+1` to fit all artboards, `Shift+2` to fit the selection, and `Ctrl+0` for 100%.
- **Focus** — a full-bleed view of the standalone living specimen (or the selected artboard) with interactive mode switches and tabbed sections.
- **Grid** — a scannable card gallery across every page; click any card to jump directly to that artboard.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-design-system-specimens.webp" alt="CodeAlta Desktop showing Light and Dark Shadow-DOM component specimen artboards above 16:9 Presentation Deck Masters alongside the multi-mode Tokens matrix in the Blueprint Inspector" loading="lazy">
  <figcaption class="small text-secondary mt-2">UI &amp; Deck Specimens compare Light and Dark component recipes side by side above 16:9 deck masters, with the multi-mode Token Matrix open in the inspector.</figcaption>
</figure>

## Edit tokens in the Blueprint Inspector

The resizable right inspector edits the design system without hand-editing generated CSS:

- **Properties** — switch the active theme mode (`Light` / `Dark`), pick semantic palette tokens or custom colors with live contrast readouts, scrub spacing and border-radius values with 60 fps live canvas preview, and resize selected artboard frames. Edits commit atomically with gesture-level **Undo** (`Ctrl+Z`) and **Redo** (`Ctrl+Shift+Z`).
- **Tokens** — browse and search every token grouped by category (`Color`, `Typography`, `Spacing`, `Border Radius`, `Shadow`) across all modes side by side. Aliases show their resolved swatch and target (`→ accent`, `→ ink`). Double-click any cell to edit inline, or click `+` to add a token.
- **Audit** — verify contrast pairs across all modes (or filter by `Light` or `Dark`). Failing or borderline pairs sort to the top with a direct **Fix** jump to the foreground token.
- **Code** — preview and copy compiled CSS Custom Properties (`tokens.css`), Tailwind CSS v4 (`@theme inline`), `DESIGN.md`, W3C DTCG JSON, or flat resolved tokens.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-design-system-focus.webp" alt="CodeAlta Desktop showing Focus View of the living design system specimen beside the Audit tab listing WCAG 2.2 AA and advisory APCA Lc contrast checks" loading="lazy">
  <figcaption class="small text-secondary mt-2">Focus View renders the standalone specimen while the Audit tab reports normative WCAG 2.2 AA ratios and advisory APCA Lc scores.</figcaption>
</figure>

## Contrast audit and accessibility

Every design system runs an automated accessibility check on every edit:

- **Normative WCAG 2.2 AA** — normal text pairs must meet `≥ 4.5:1` and non-text UI indicators must meet `≥ 3.0:1`, evaluated on exact unrounded contrast ratios. Semi-transparent backgrounds without an opaque backdrop are flagged for manual review rather than assumed white.
- **Advisory APCA `Lc`** — reported alongside WCAG ratios as a perceptual lightness reading aid (W3 0.0.98G-4g) to spot low-readability dark-mode text.

## Use a design system in other artifacts

Consumer artifact types declare typed input slots (for example, `page` declares an optional `theme` slot and an optional `partner` co-brand slot). Design systems are strictly optional for pages—leave the slot at **None (use neutral defaults)** when you do not need one.

<figure class="alta-figure my-4" style="max-width: 32rem;">
  <img src="{{site.basepath}}/img/alta-desktop-design-system-new-page.webp" alt="The New Page dialog showing the optional Design system slot with a live five-swatch preview and Meridian Labs Design System selected" loading="lazy">
  <figcaption class="small text-secondary mt-2">Binding a design system when creating a Page is optional and shows a live swatch preview of the selected system.</figcaption>
</figure>

When you bind a design system to a consumer artifact:

- CodeAlta copies a validated, data-only projection (`tokens.css`, `tokens.json`, `DESIGN.md`, and redistributable fonts) into `inputs/<slot>/` inside the consumer folder and records its SHA-256 content digest in `artifact.json` (`uses`).
- The consumer works completely offline and packs cleanly into `.alta-artifact.zip` without depending on the provider folder being present.
- Editing the upstream design system never silently breaks existing consumers. Instead, opening a consumer whose upstream design system changed displays a non-blocking **Update theme pin** banner so you choose when to pull updates.

From the command line or an agent session:

```text
alta artifact create q4-review --type page --title "Q4 Architecture Review" --use theme=meridian-ds
alta artifact inputs list q4-review
alta artifact inputs preview q4-review theme
alta artifact inputs update q4-review theme
alta artifact inputs detach q4-review theme
```

## Export formats and portability

Open **Export the artifact** in the tab bar (or run `alta artifact export <ref> --format <id> --out <file>`) to share a design system with external tools. Every exporter passes through CodeAlta's secret scanner and reports any format-specific conversions or asset-rights exclusions explicitly:

| Format id | Output | Notes |
| --- | --- | --- |
| `dtcg` | W3C DTCG 2025.10 package (`.zip`) | Canonical `tokens/`, `theme.resolver.json`, and `redistributable` assets only |
| `css-tailwind` | CSS custom properties & Tailwind CSS v4 `@theme inline` | Multi-mode `[data-ds-mode]` scopes and flat `@theme` variables |
| `design-md` | Standalone `DESIGN.md` | Auto-synced front matter and hand-authored design guidelines |
| `figma-variables` | Figma Variables JSON | Collections, modes, and alias references; composite typography/shadow loss noted |
| `tokens-studio` | Tokens Studio JSON | Token sets and `$themes` metadata |
| `shadcn-theme` | shadcn CSS theme | Mapped `--background`, `--foreground`, `--primary`, `--radius` variables for light and dark |

Locally imported fonts and logos in `assets/catalog.json` carry an explicit `rights` flag (`redistributable`, `internal-only`, or `unknown`). Typed design-system exporters (`dtcg`, `css-tailwind`, `design-md`, `figma-variables`, `tokens-studio`, `shadcn-theme`) and consumer input projections include only `redistributable` assets and report every omitted file explicitly. Whole-artifact `.alta-artifact.zip` packs preserve the entire folder byte for byte, so remove or replace `internal-only` assets before sharing a whole-artifact archive outside your organization.

## Folder layout and drift protection

A design system artifact keeps canonical sources separate from deterministically compiled outputs:

| Path | Role |
| --- | --- |
| `tokens/base.tokens.json`, `tokens/modes/*.tokens.json` | Canonical W3C DTCG 2025.10 token trees with stable IDs |
| `tokens/theme.resolver.json` | W3C DTCG 2025.10 multi-mode resolver (`sets`, `modifiers`, `resolutionOrder`) |
| `patterns/deck.json` | 16:9 slide geometry, margins, chart series palette, and deck master definitions |
| `components/*.json` | Declarative Shadow-DOM component recipes (allowlisted HTML tags, `--ds-*` tokens) |
| `assets/` | Local fonts/images and `assets/catalog.json` redistribution rights manifest |
| `DESIGN.md` | Synced token summary front matter plus prose guidelines below `---` |
| `generated/` | Compiled `tokens.css`, `slides.css`, `board.json`, artboards, standalone specimen (`generated/index.html`), and `build.json` receipt |

Add `artifacts/*/generated/` (or the design system's `<path>/generated/`) to your repository's root `.gitignore` so only canonical sources are committed to Git; CodeAlta rebuilds `generated/` on demand when opening, remixing, or exporting. Never place a `.gitignore` file inside the artifact folder itself.

`generated/build.json` records SHA-256 hashes of every compiled output. If you edit a generated file by hand, CodeAlta refuses to silently overwrite your edit during `sync` and shows a warning in the inspector until you explicitly choose **Regenerate outputs** (`sync` with `force: true`).

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` share the full `design-system` engine, operations (`set-token`, `batch-set-tokens`, `set-typography-style`, `rename-token`, `set-mode`, `upsert-component`, `upsert-deck-pattern`, `update-guidelines`, `apply-import`, `audit`, `sync`), `alta artifact inputs`, and all six exporters. `alta artifact open <ref>` opens the compiled standalone specimen (`generated/index.html`) in your web browser.
