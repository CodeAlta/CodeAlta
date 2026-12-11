---
name: artifact-slides
description: Create, edit, organize, lint, and export Markdown-first presentation decks in CodeAlta — `deck.md` + optional `slides/*.md`, 8 built-in layout recipes, optional `design.deck-theme/v1` binding, audience-safe presenting, and editable `.pptx` / 16:9 `.pdf` / offline `.html` exports — with `alta artifact`.
---

# Author a Slides Artifact

A `slides` artifact is a Git-friendly presentation deck kept in a project folder (`artifacts/<name>/`). Its native source is plain Markdown (`deck.md` plus optional per-slide includes in `slides/*.md`), deterministically compiled in pure C# into `generated/`.

For a complete, production-grade reference deck covering custom GLSL shaders, Magic Move, native charts, inline SVG diagrams, dark/light visual rhythm, CSS class styling, and speaker notes, inspect the bundled flagship sample about CodeAlta itself: [samples/codealta-presentation/deck.md](samples/codealta-presentation/deck.md) (with its companion stylesheet [samples/codealta-presentation/deck.css](samples/codealta-presentation/deck.css)).

## Canonical files

- `deck.md` — sole owner of slide order: single YAML frontmatter (`slides: 1`, `title`, `theme`, `canvas`, `defaults`, `chrome`, `fonts`, `layouts`) followed by blank-line `---` separated slides or `<!-- include src="slides/<name>.md" -->` directives.
- `slides/*.md` — optional extracted single-slide Markdown files (no numeric prefixes).
- `deck.css` — optional scoped CSS overrides layered above standalone or bound Design System themes.
- `assets/` — local portable images, SVGs, fonts, and media referenced with artifact-root-relative paths (`assets/...`).
- `generated/` — deterministically compiled audience HTML (`generated/slides/*.html`), `generated/deck.json`, `generated/board.json`, offline player (`generated/index.html`), and 3-way SHA-256 `generated/build.json` receipt. Never hand-edit `generated/*` and never commit `generated/` to Git (CodeAlta rebuilds it on demand).
- **Git hygiene:** Whenever you create or update a project artifact (`scope: repo`) inside a Git repository, verify that its `generated/` folder is excluded from Git (`git check-ignore -q <artifact-path>/generated/`). If it is not ignored, add `artifacts/*/generated/` (when the artifact lives under `artifacts/`) or `<artifact-relative-path>/generated/` to the **repository root `.gitignore`** — never place a `.gitignore` file inside the artifact folder itself, because dotfiles are forbidden inside artifacts.

## Deck frontmatter

- `theme` — one of `editorial-dark`, `swiss-paper`, `midnight-tech`, `warm-canvas`, `high-contrast`. Each has a dark and a light palette.
- `defaults: { layout, transition, mode }` — `mode` is `dark` or `light`; a slide can override it.
- `chrome: { header, footer, logo, number }` — shown on every slide unless the slide sets `chrome="hide"`.
- `fonts: { display, body, mono }` — optional CSS font stack overrides for slide headings, body text, and code blocks (layered over the theme; update via `update-master` with `fontDisplay`, `fontBody`, `fontMono` or the Deck tab's FontPicker).
- `layouts:` — named variants of a recipe: `hero-kpi: { recipe: two-column, tone: accent, chrome: hide }`. Every slide emits both `data-layout="<layout>"` and `data-recipe="<recipe>"` on `.slide-root` so `deck.css` can style custom layout variants directly (and the `default` slot uses CSS `grid-area: body`).

## Slide authoring grammar

- Optional first non-blank line per slide: `<!-- slide id="intro" layout="two-column" section="Overview" skip="false" transition="fade" tone="surface" chrome="inherit" mode="dark" -->`.
  - `tone`: `surface`, `surface-alt`, `accent` (the accent color as background) or `inverted` (ink and surface swapped). Every tone keeps text, code and tables readable.
  - `mode`: `dark` or `light`. `transition`: `none`, `fade`, `push` or `magic`. `chrome`: `inherit`, `hide` or `show`.
- Built-in layout recipes and their exact slot names:
  - `title`: `kicker`, `title`, `subtitle`, `meta`
  - `section`: `kicker`, `title`, `subtitle`
  - `content`: `title`, `default`
  - `two-column`: `title`, `left`, `right`
  - `content-chart`: `title`, `default` (alias `body`), `media` (alias `chart`)
  - `table`: `title`, `default`, `caption`
  - `quote`: `quote`, `attribution`
  - `blank`: frames only
- The first heading of a slide is its title; blocks without a slot go to the main slot of the recipe (`subtitle` on `title` and `section`).
- Typed fenced containers:
  - `::: notes` — top-level speaker notes (private; never emitted into audience HTML or default exports). Never nest `::: notes` inside another container.
  - `::: slot {name=left}` — maps body blocks into a named recipe slot. **Important:** whenever a `slot` wraps another fenced container (`::: chart`, `::: steps`, `::: block`), use **four colons** (`:::: slot {name=media}` … `::::`) on the outer fence so CommonMark/Markdig parses the nesting cleanly.
  - `::: frame {#callout .glass x=1180 y=780 w=540 h=130 layer=2 step=1 enter=rise match=card}` — pinned logical-pixel frame on the 1920×1080 canvas.
  - `::: block {#id .kpi-grid step=1 enter=fade|rise|pop|slide-in|grow delay=120ms duration=450ms}` / `::: steps` — flow block arrival animations and click-build lists. Safe CSS classes (`{.my-class}` or `class="a b"`) are preserved on `::: slot`, `::: block`, `::: steps`, `::: frame`, headings, paragraphs, tables, and lists so `deck.css` can style them cleanly.
  - `::: chart {#chart-id type=bar|column|line|pie title="Quarterly Revenue"}` — data-driven chart parsed from CSV or Markdown pipe-table rows (first column: categories; each other column: a series; a pie plots the first series). It fills the width of its slot, its axis uses round ticks, its first series takes the accent of the theme (or `--ds-chart-1..6` of a bound design system), and it exports as a genuine editable PowerPoint chart with embedded Excel data in `.pptx`.
  - `::: shader {#bg preset=aurora|ripple|kenburns|mesh|waves|custom image="assets/hero.jpg" poster="assets/hero.jpg" speed=0.6 intensity=0.5 opacity=0.9 still=1500ms}` — full-bleed WebGL fragment shader background that animates a local background image (`u_image`, `u_hasImage`) or procedural theme backdrop (`u_colorA`, `u_colorB`, `u_accent`, `u_time`, `u_resolution`). Optionally place a custom GLSL fragment shader (`void main()`) inside the `::: shader` block when `preset=custom`. Automatically pauses under `prefers-reduced-motion: reduce`, falls back to the static `poster`/`image`, and renders a deterministic `still=<ms>` frame for PPTX/PDF export.
- Not rendered: math (`$$…$$` stays text — draw a formula as an inline SVG), scripts, `<iframe>`, remote images.

## Guarded operations (`alta artifact op`)

Prefer typed operations over raw file rewrites so slide IDs, byte spans, and compiled outputs stay in sync:
- Read & visual verification: `get-deck`, `inspect`, `check-deck`, `render-previews`, `preview-export`
- Structure: `insert-slide`, `duplicate-slides`, `duplicate-for-magic-move`, `move-slides`, `set-slide`, `change-layout`, `delete-slides`
- Direct editing: `replace-text`, `set-cell`, `insert-block`, `delete-nodes`, `set-frames`, `promote-to-frame`, `return-to-flow`, `set-node-style`, `set-motion`, `save-layout`, `apply-edits`
- Split/merge & theme: `extract-slide`, `inline-slide`, `split-deck`, `merge-deck`, `detach-theme-keeping-look`
- Spatial storyboard: `save-storyboard` (persists Board coordinates in `storyboard.yaml` without changing `deck.md` order), `apply-storyboard-order` (previews with `dryRun: true` or reorders `deck.md`)
- Notes & master: `set-notes`, `update-master` (accepts `theme`, `header`, `footer`, `number`, `fontDisplay`, `fontBody`, `fontMono`), `sync`
- **Web fonts (bundled offline):** browse 2,100+ open-source Fontsource / Google Fonts with `alta artifact font search [query] [--category sans-serif|serif|display|monospace|handwriting]` and bundle any family into the deck with `alta artifact font install <ref> <font-id> [--weights 400,600,700]` (writes `assets/fonts/*.woff2` + `assets/catalog.json`, recompiles `@font-face` into every slide and the offline `generated/index.html`, and inlines `.woff2` data URIs on HTML export). Pass the returned `stack` to `update-master` (`{"fontDisplay": "..."}`, `{"fontBody": "..."}`, `{"fontMono": "..."}`). Use `alta artifact font list <ref>` to inspect bundled fonts.

`set-slide`, `change-layout`, `insert-slide` and `update-master` refuse a layout, tone, mode, transition or theme that does not exist (`slides.invalidInput`, `slides.invalidLayout`) and list the valid ones.

## Batching with Code Mode (`exec`)

Every `alta artifact` command is available in `exec` under `alta.artifact.*` (`create`, `open`, `show`, `op`, `update`, `check`, `export`, `inputs.*`, `comment.*`), and `stdin` accepts a plain JS object directly (no `JSON.stringify` needed).

- **Chain mutating operations sequentially** inside one `exec` script, threading `rev = res.revision` into `expectedRevision` (or grouping edits in one `apply-edits` call) so you author or revise multiple slides in a single turn without `artifact.conflict`.
- **Run read-only checks and independent exports in parallel** with `Promise.all` once edits finish.

```js
const created = await alta.artifact.create({ name: "q4-deck", type: "slides", title: "Q4 Review", stdin: { theme: "editorial-dark" } });
await alta.artifact.open({ ref: created.id });
let rev = created.revision;
for (const s of [{ layout: "two-column", title: "Architecture" }, { layout: "content-chart", title: "Latency" }]) {
  const r = await alta.artifact.op({ ref: created.id, operation: "insert-slide", expectedRevision: rev, stdin: s });
  rev = r.revision;
}
const [deckCheck, previews] = await Promise.all([
  alta.artifact.op({ ref: created.id, operation: "check-deck" }),
  alta.artifact.op({ ref: created.id, operation: "render-previews", stdin: { contactSheet: true } }),
]);
const banner = await alta.artifact.banner({ ref: created.id });
const artCheck = await alta.artifact.check({ ref: created.id });
return { rev, deckCheck, banner, artCheck, sheets: previews.output.sheets };
```

## Craft and verification rules

- Design for a 1920×1080 canvas with 96 px safe margins. The built-in themes set body text at 36 px, slide titles at 76 px, tables at 30 px and code at 26 px: a `content` slide holds a title and about ten lines — six bullets, a table of seven rows, or twelve lines of code. Split what is longer; do not shrink type to fit. When a local Chromium browser is available, `check-deck` measures each rendered slide and reports `slides.contentOverflow` with the slide id and overflow pixels whenever content spills past a slot or canvas edge.
- One takeaway per slide, stated in its title. Put the picture, the chart or the table in a slot of its own (`content-chart`, `two-column`) rather than under a long list.
- Use `tone="accent"` or `tone="inverted"` for section dividers and closing slides, not for dense content.
- Keep diagrams static-first; use safe inline `<svg>` without `<script>`, `on*`, or `<foreignObject>`.
- Reference only files that exist under `assets/`: a missing picture or video shows as a labelled placeholder and `check-deck` reports `slides.missingAsset`.
- Run `alta artifact op <ref> check-deck` and `alta artifact check <ref>` before finishing, and resolve what they report (including any `slides.contentOverflow` or `slides.missingAsset` in `output.issues`).
- **Visually verify every deck with `render-previews`:** call `alta.artifact.op({ ref, operation: "render-previews", stdin: { contactSheet: true } })` (read-only; renders all slides in one sealed Chromium pass to PNGs + labeled 3×3 contact sheets in a temp folder without touching the artifact), then inspect every contact sheet PNG with `view_image` / `read_file` to check visual hierarchy, contrast, spacing, alignment, chart legibility, and image framing. To inspect a specific slide up close, pass `stdin: { slides: ["slide-id"], scale: 1.0, contactSheet: false }`. Never write custom headless-browser scripts when `render-previews` is available.
- **Capture the catalog card banner from the deck itself:** run `alta artifact banner <ref>` (or `alta.artifact.banner({ ref })` in `exec`) after creating or visually updating the deck. It renders Slide 1 (or a specific slide with `--target <slide-id>`) offline into `card/banner.jpg` and sets `card.banner`, working with any model without AI image generation. Do not generate a synthetic card banner with an image generator unless the user explicitly asks for custom artwork.
- Report any export fallbacks or losses honestly when exporting to `.pptx`, `.pdf`, `.html`, `slides-web-zip`, or `.md` notes.

## Rich technical content (LaTeX, Mermaid, syntax highlighting)

Slides natively compiles and bundles three rich formats (served offline via host vendor libraries in live view, Present mode, offline HTML, Web ZIP, PDF, PPTX, and DOCX):

- **LaTeX equations (KaTeX + mhchem):** write inline math `$O(n \log n)$`, chemistry `$\ce{CO2 + H2O}$` (currency prose like `$12M to $18M` stays literal text), display blocks `$$ ... $$`, or fenced ```math` / ```latex` blocks.
- **Mermaid diagrams (Pele):** write standard fenced ```mermaid` blocks (`flowchart`, `sequenceDiagram`, `stateDiagram`, `classDiagram`, `erDiagram`, `gantt`, `timeline`, etc.). Diagrams automatically inherit the active slide's dark/light palette and design-system series colors.
- **Language syntax highlighting (highlight.js):** add a language tag to any fenced code block (```csharp`, ```typescript`, ```python`, ```sql`, ```bash`, etc.). Token colors adapt to each slide's `dark` / `light` mode and export as native colored editable runs in PowerPoint and Word.

## Drive the open deck from an agent or Code Mode

When a deck is open in CodeAlta Desktop (or after opening it with `alta artifact open <ref> --wait`), inspect or drive the live view with `alta artifact view` (and in `exec` via `alta.artifact.view.*`):

- `alta artifact view list` / `alta artifact view show <ref>` — list open tabs and inspect live state (active slide, stage mode, panels, presentation status; speaker notes are never exposed).
- `alta artifact view do <ref> view.stage --input '{"mode":"focused|board|grid"}'` — switch between Focus, Board, and Sorter.
- `alta artifact view do <ref> slides.goto --input '{"slide":"intro|2|next|previous|first|last"}'` — navigate slides in Focus view.
- `alta artifact view do <ref> slides.notes --input '{"open":true}'` / `slides.inspector --input '{"tab":"slide|element|motion|deck"}'` — toggle the notes drawer or switch Inspector tabs.
- `alta artifact view do <ref> present.start --input '{"from":1,"speaker":false}'` — start Present mode, then drive with `present.next`, `present.previous`, `present.goto`, `present.blackout`, `present.pause`, `present.speaker`, `present.timer`, `present.state`, `present.restart`, and `present.stop`.
- `alta artifact view close <ref>` — close the open tab.

Reference decks shipped in `samples/`: `codealta-presentation` (dark developer keynote with shaders, Magic Move, LaTeX, Mermaid, and code) and `quarterly-review` (executive corporate review with KPIs, native charts, tables, sections, and speaker notes). For a complete `design.deck-theme/v1` reference design system that decks can bind via `--use theme=<ref>`, see `samples/meridian` in the `artifact-design-system` skill.
