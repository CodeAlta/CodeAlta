---
title: Slides
---

# Slides

A slides artifact is a Git-friendly presentation deck kept as a folder of your project, by default `artifacts/<name>/`. Its canonical source is plain Markdown (`deck.md` plus optional per-slide files under `slides/*.md`), compiled deterministically by CodeAlta into a 16:9 interactive studio, an audience-safe presenter, and editable PowerPoint (`.pptx`), PDF (`.pdf`), and offline HTML exports.

## Create a presentation deck

In CodeAlta Desktop:

- Open **Artifacts** in the rail (or run `/artifacts`) and choose the **Slides** card. Give the deck a title, pick a project, and select **Create & open**.
- Or ask a session directly — for example, ask the agent to build a product review deck or architecture briefing. The built-in `artifact-slides` skill and `artifact-slides` agent author structured slides with typed operations, verify slide geometry and contrast, and open the deck beside your conversation.

## Navigate and organize slides

A slides artifact opens in **Focus** view by default beside a collapsible **Slides** filmstrip rail and a resizable right **Inspector**:

- **Focus** — shows the active 16:9 slide at full quality with a floating quick-insert pill bar at the bottom (**Text**, **Image**, **Shape**, **Table**, **+ More** for Headings, Callouts, Data charts, Videos, Inline SVG diagrams, KaTeX Math, and Animated shader backgrounds, plus **Comment** and **Ask AI**).
- **Sorter** — a scannable multi-column slide grid with drag-and-drop reordering, multi-select (`Ctrl`/`Shift`+click), bulk duplicate, skip/unskip, and delete.
- **Board** — an infinite pan-and-zoom spatial storyboard. Drag slides anywhere on the canvas to arrange a visual narrative; positions save to `storyboard.yaml` without changing `deck.md` presentation order until you explicitly apply the storyboard order.
- **Notes drawer** — toggle **Notes** in the top bar (or expand the docked drawer beneath the focused slide) to write private speaker notes (`::: notes`). Speaker notes are strictly isolated from audience HTML and default exports.

## Edit directly or with an agent

Every direct edit compiles back to canonical Markdown with gesture-level **Undo** (`Ctrl+Z`) and **Redo** (`Ctrl+Shift+Z`):

- Click any text block or table cell on the focused slide to edit inline, or drag/resize pinned `::: frame` overlays on the 1920×1080 canvas.
- Use the four **Inspector** tabs (**Slide**, **Elements**, **Motion**, **Deck Master**) to switch built-in layout recipes (`title`, `section`, `content`, `two-column`, `content-chart`, `table`, `quote`, `blank`), style individual blocks, tune element entrance animations and Magic Move transitions, or edit deck-wide typography and header/footer chrome.
- Click **Ask AI** on the quick-insert bar to target the active slide or selected block in your session without leaving the deck.

## Charts, diagrams, and animated shader backgrounds

- **Data charts (`::: chart`)** — author CSV or Markdown pipe tables with `type=bar|column|line|pie`. CodeAlta renders responsive, theme-aware SVG charts in HTML and exports genuine editable PowerPoint charts with embedded Excel workbooks in `.pptx`.
- **Animated shader backgrounds (`::: shader`)** — animate a local background image (`image="assets/..."`) or procedural theme backdrop using built-in WebGL fragment shader presets (`aurora`, `ripple`, `kenburns`, `mesh`, `waves`) or custom GLSL. Shaders pause automatically under `prefers-reduced-motion: reduce`, fall back to a static poster when WebGL is unavailable, and capture deterministic `still=<ms>` frames for `.pptx` and `.pdf`.
- **Safe inline SVG and KaTeX math** — embed crisp diagrams and LaTeX equations directly in Markdown; CodeAlta strips unsafe script constructs automatically.

## Bind a Design System theme

Bind any CodeAlta **Design System** artifact (`design.deck-theme/v1`) from the **Deck Master** inspector or via `alta artifact inputs bind`:

- The deck inherits the design system's 16:9 typography, semantic palette, dark/light modes, and chart series colors while recording a pinned revision.
- Click **Update theme** when the upstream design system changes, or choose **Detach & keep current look** to snapshot the compiled CSS and redistributable assets into the deck so it stands completely on its own.

## Present with Speaker Console

Click **Present** (or press `F5`) to launch the isolated audience player:

- Navigate slides and click-build steps (`::: steps`, `step=1..N`, and `transition="magic"` Magic Move) with arrow keys, spacebar, or `G` to jump to a slide number.
- Open the synchronized **Speaker Console** in a second window to view the current slide, next slide preview, private speaker notes, elapsed timer, and keyboard/touch controls without ever exposing notes to the audience window.

## Export with preflight checks

Click **Export** in the artifact header to preview any format conversions before writing a file:

| Format | Output |
| --- | --- |
| **PowerPoint (`.pptx`)** | Native editable text, tables, shapes, embedded Excel charts, click-build timing, and PowerPoint Morph transitions; optional **Visual copy (exact look)** mode for pixel-exact slides |
| **PDF (`.pdf`)** | Crisp 16:9 slide PDF with deterministic shader still frames |
| **Single HTML (`.html`)** | Offline self-contained presentation player with embedded assets |
| **Web Archive (`.zip`)** | Multi-file static web bundle ready for hosting |
| **Speaker Notes (`.md`)** | Clean Markdown handout of slide titles and speaker notes |

Speaker notes, skipped slides, and review comments are excluded from exports by default unless you opt in explicitly.

## Folder layout

| Path | Role |
| --- | --- |
| `deck.md` | Canonical YAML frontmatter (`slides: 1`) and ordered slide stream |
| `slides/*.md` | Optional extracted single-slide Markdown files referenced via `<!-- include -->` |
| `deck.css` | Optional scoped CSS overrides |
| `storyboard.yaml` | Optional spatial Board coordinates (does not alter presentation order) |
| `assets/` | Portable local images, videos, fonts, and media |
| `generated/` and `index.html` | Deterministically compiled slides, `deck.json`, `board.json`, offline player, and `build.json` receipt |

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` share the complete `slides` compiler, all typed operations (`alta artifact op <ref> <op>`), Design System binding (`alta artifact inputs`), validation (`alta artifact check <ref>`), and all five exporters (`pptx`, `pdf`, `html`, `slides-web-zip`, and `notes`) — for example, `alta artifact export <ref> --format pptx --out deck.pptx`.
