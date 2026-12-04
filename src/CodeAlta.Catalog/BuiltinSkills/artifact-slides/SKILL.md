---
name: artifact-slides
description: Create, edit, organize, lint, and export Markdown-first presentation decks in CodeAlta — `deck.md` + optional `slides/*.md`, 8 built-in layout recipes, optional `design.deck-theme/v1` binding, audience-safe presenting, and editable `.pptx` / 16:9 `.pdf` / offline `.html` exports — with `alta artifact`.
---

# Author a Slides Artifact

A `slides` artifact is a Git-friendly presentation deck kept in a project folder (`artifacts/<name>/`). Its native source is plain Markdown (`deck.md` plus optional per-slide includes in `slides/*.md`), deterministically compiled in pure C# to `generated/` and `index.html`.

## Canonical files

- `deck.md` — sole owner of slide order: single YAML frontmatter (`slides: 1`, `title`, `theme`, `canvas`, `defaults`, `chrome`, `layouts`) followed by blank-line `---` separated slides or `<!-- include src="slides/<name>.md" -->` directives.
- `slides/*.md` — optional extracted single-slide Markdown files (no numeric prefixes).
- `deck.css` — optional scoped CSS overrides layered above standalone or bound Design System themes.
- `assets/` — local portable images, SVGs, fonts, and media referenced with artifact-root-relative paths (`assets/...`).
- `generated/` + `index.html` — deterministically compiled audience HTML, `deck.json`, `board.json`, offline player `index.html`, and 3-way SHA-256 `build.json` receipt. Never hand-edit `generated/*` or `index.html`.

## Slide authoring grammar

- Optional first non-blank line per slide: `<!-- slide id="intro" layout="two-column" section="Overview" skip="false" transition="fade" tone="surface" chrome="inherit" mode="dark" -->`.
- Built-in layout recipes: `title`, `section`, `content`, `two-column`, `content-chart`, `table`, `quote`, `blank`.
- Typed fenced containers:
  - `::: notes` — top-level speaker notes (private; never emitted into audience HTML or default exports). Never nest `::: notes` inside another container.
  - `::: slot {name=left}` — maps body blocks into a named recipe slot.
  - `::: frame {#callout x=1180 y=780 w=540 h=130 layer=2}` — pinned logical-pixel frame on the 1920×1080 canvas.
  - `::: block {#id step=1 enter=rise}` / `::: steps` — flow block annotations and click-build lists.

## Guarded operations (`alta artifact op`)

Prefer typed operations over raw file rewrites so slide IDs, byte spans, and compiled outputs stay in sync:
- Read: `get-deck`, `inspect`, `check-deck`
- Structure: `insert-slide`, `duplicate-slides`, `move-slides`, `set-slide`, `change-layout`, `delete-slides`
- Split/merge: `extract-slide`, `inline-slide`, `split-deck`, `merge-deck`
- Notes & master: `set-notes`, `update-master`, `sync`

## Craft and verification rules

- Design for a 1920×1080 canvas with 96 px safe margins; keep each slide focused (one clear takeaway, readable ≥ 24 px body typography, high contrast).
- Keep diagrams static-first; use safe inline `<svg>` without `<script>`, `on*`, or `<foreignObject>`.
- Run `alta artifact op <ref> check-deck` and `alta artifact check <ref>` before finishing.
- Report any export fallbacks or losses honestly when exporting to `.pptx`, `.pdf`, `.html`, `slides-web-zip`, or `.md` notes.
