---
title: Slides
---

# Slides

A slides artifact is a presentation deck kept as a folder of your project, by default `artifacts/<name>/`. Its source is plain Markdown (`deck.md`, plus optional per-slide files under `slides/`), which CodeAlta compiles into 16:9 slides you edit, present and export to PowerPoint (`.pptx`), Word (`.docx`), PDF and offline HTML.

## Create a presentation deck

In CodeAlta Desktop:

- Open **Artifacts** in the rail (or run `/artifacts`) and choose the **Slides** card. Give the deck a title, pick a project, and select **Create & open**.
- Or ask a session, for example for a product review deck or an architecture briefing. The built-in `artifact-slides` skill and agent write the slides, check them, and open the deck beside your conversation.

## Navigate and organize slides

A deck opens in **Focus** view, between the **Slides** filmstrip and the **Inspector**:

- **Focus** shows the slide at full size. The icons of the bar at its bottom add a block (text, an image, a frame, a table, and **More blocks** for a heading, a callout, a data chart, an SVG diagram, a video or an animated background), then comment the slide or ask an agent to change it; each icon says what it does when the pointer rests on it.
- **Sorter** shows every slide as a card. Drag a card to reorder, select several with `Ctrl` or `Shift`, then duplicate, skip or delete them.
- **Board** is a free canvas: drag slides anywhere to lay out a story. Positions are saved in `storyboard.yaml` and do not change the order of the deck until you choose **Apply board order to deck…**.
- **Speaker notes**, under the focused slide, opens a Markdown editor for the private notes of the slide; drag its top edge to give it more room. Notes are saved when you leave the editor, go to another slide or press `Ctrl`+`S`. They are never part of what the audience sees, and leave with an export only when you ask.
- The **Slides** filmstrip shows each slide with its number; its title, section and layout are in its tooltip, and small marks say that it is skipped or has notes.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-focus.webp" alt="CodeAlta Desktop Slides in Focus view showing the left filmstrip, a full-bleed WebGL aurora shader slide, the floating insert bar, speaker notes drawer, and the Elements inspector." loading="lazy">
  <figcaption class="small text-secondary mt-2">Focus view on the dark CodeAlta keynote sample: the collapsible slide filmstrip on the left, live WebGL shader canvas in the center, floating insert toolbar below, and the Elements inspector on the right.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-sorter.webp" alt="CodeAlta Desktop Slides in Sorter view showing warm archival paper slide cards grouped by section, a dimmed skipped appendix slide, and the slide actions bar." loading="lazy">
  <figcaption class="small text-secondary mt-2">Sorter view on the warm archival paper corporate review sample: scan sections at a glance, reorder or duplicate cards, and skip appendix slides so they stay out of audience exports.</figcaption>
</figure>

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-board.webp" alt="CodeAlta Desktop Slides in Board view showing a freeform zoomed-out storyboard canvas across 38 slides with the Apply board order button and canvas navigation controls." loading="lazy">
  <figcaption class="small text-secondary mt-2">Board view lays out an entire presentation across a freeform pan-and-zoom canvas saved in <code>storyboard.yaml</code> without changing deck order until you apply it.</figcaption>
</figure>

| Key | Where | Does |
| --- | --- | --- |
| `↑` `↓`, `Page Up` `Page Down`, `Home` `End` | Filmstrip | Go to another slide |
| `Alt`+`↑` `↓` | Filmstrip | Move the slide |
| `Ctrl`+`D`, `Delete` | Filmstrip, Sorter | Duplicate or delete the selection |
| Arrows, `Enter` | Sorter | Walk the cards, open a slide |
| `Page Up` `Page Down` | Focus | Previous or next slide |
| `Ctrl`+`Z`, `Ctrl`+`Shift`+`Z` | Deck | Undo, redo |
| `F5` | Deck | Present |

## Edit directly or with an agent

Every edit is written back to the Markdown, and can be undone, also deleting or moving slides:

- Click a block of the focused slide to select it, then change its text, its place and size (for a frame) or its style in the **Elements** tab of the Inspector.
- The **Slide** tab sets the layout (`title`, `section`, `content`, `two-column`, `content-chart`, `table`, `quote`, `blank`, and the layouts you saved), the tone (surface, alternate surface, accent, inverted), the light or dark mode and the transition of the slide. **Motion** sets entrances, click steps and Magic Move. **Deck** sets the theme, the header, the footer and slide numbers.
- **Ask AI** opens a session beside the deck that knows which slide and block you look at.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-agent.webp" alt="A session on the left that turned the revenue chart of slide 3 into a line chart and replaced its last bullet, and the changed slide of the quarterly review in Focus on the right." loading="lazy">
  <figcaption class="small text-secondary mt-2">A session beside the deck: asked for a line chart and a new bullet on slide 3, it changed the Markdown, checked the deck and showed the slide.</figcaption>
</figure>

A picture or a video whose file is not yet in the deck shows as a labelled placeholder, and the deck check lists it: put the file under `assets/` and correct the path in the **Elements** tab.

## Charts, diagrams, and animated backgrounds

- **Data charts** (`::: chart`): write the data as CSV or a Markdown table, with `type=bar|column|line|pie`. The chart is drawn in the colors of the theme, and exported to PowerPoint as a real chart with its data.
- **Animated backgrounds** (`::: shader`): animate a picture of the deck (`image="assets/…"`) or a backdrop in the colors of the theme with a built-in preset (`aurora`, `ripple`, `kenburns`, `mesh`, `waves`) or your own shader. They pause when the system asks for reduced motion, and exports use a still frame (`still=<ms>`).
- **LaTeX equations**: write inline `$O(n \log n)$`, chemistry `$\ce{CO2 + H2O}$`, display `$$ ... $$`, or fenced ```math` blocks rendered offline with KaTeX.
- **Mermaid diagrams**: write standard fenced ```mermaid` blocks (`flowchart`, `sequenceDiagram`, `stateDiagram`, `classDiagram`, `erDiagram`, `gantt`, `timeline`, and more) rendered as theme-matched SVGs that follow each slide's light or dark palette.
- **Language syntax highlighting**: add a language tag (```csharp`, ```typescript`, ```python`, ```sql`, etc.) to any fenced code block for light/dark token highlighting that exports as native colored editable runs in PowerPoint and Word.
- **SVG diagrams**: inline SVG is drawn as written; scripts and other unsafe parts are removed.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-rich.webp" alt="A warm archival paper slide rendering a theme-matched Mermaid routing flowchart, KaTeX inline and display SLA equations, and light-mode C# syntax highlighting side by side." loading="lazy">
  <figcaption class="small text-secondary mt-2">First-class technical content rendered offline from plain Markdown: a theme-matched Mermaid diagram, KaTeX inline and display equations, and light/dark language syntax highlighting that exports as native colored runs in PowerPoint and Word.</figcaption>
</figure>

## Bind a design system theme

A deck can take its colors, type and chart colors from a **Design system** artifact: ask the agent, or run `alta artifact inputs bind`. The deck keeps the revision it was bound to.

- When the design system changes, the deck offers to update.
- **Detach and keep the look**, in the **Deck** tab, copies the look into the deck so it stands on its own.

## Present

Select **Present** or press `F5`. The slides fill the window. A small bar of controls at the bottom shows while the pointer moves, then leaves the slide alone: previous and next, the position in the deck, blank the screen, pause animations, speaker view and exit.

| Key | Does |
| --- | --- |
| `→` `↓` `Space` `Page Down` | Next step or slide |
| `←` `↑` `Page Up` `Backspace` | Previous step or slide |
| `Home`, `End` | First or last slide |
| `G` | Show all slides |
| `B` or `.` | Blank the screen |
| `P` | Pause animations |
| `Esc` | End the show |

To go to any slide, press `G` or select the position in the controls: all the slides of the deck show as pictures, with their number and title. Select one, or type its number or a part of its title and press `Enter`; the arrow keys move between the slides, and `Esc` goes back to the show without changing the slide.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-overview.webp" alt="CodeAlta Desktop presenting a deck with all its slides shown as a grid of pictures with numbers and titles, slide 12 highlighted, under a box to type a slide number or title." loading="lazy">
  <figcaption class="small text-secondary mt-2">All the slides of the deck during a show: type a number or a title, or select a picture.</figcaption>
</figure>

**Speaker view**, in the controls, opens the slides in a second window for the audience, on the display you choose, and keeps for you the current and the next slide, your notes, a timer and a row of pictures of the slides, where a click goes to a slide and **All slides** shows the whole deck. Share the audience window in a call: your notes are only in the main window. The show presents the deck as it was when it started; when the deck changes meanwhile, the bar offers to restart.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-speaker.webp" alt="CodeAlta Desktop dual-window Speaker View showing the current slide, next slide preview, elapsed timer, private speaker notes, a row of slide pictures with the All slides button, and presentation controls." loading="lazy">
  <figcaption class="small text-secondary mt-2">Dual-window Speaker View keeps the current and next slides, elapsed timer, private speaker notes, the slides of the deck, and navigation HUD in your window while the audience window shows only the clean slides.</figcaption>
</figure>

## Export

Select **Export** in the header of the artifact: a dialog asks for the format and its options. Before writing the file, it lists what the format will not keep as written.

| Format | Output |
| --- | --- |
| **PowerPoint deck** (`.pptx`) | Editable text, syntax-highlighted code, tables, shapes, native charts, click builds and Morph transitions. The **Visual copy** profile writes each slide as one exact picture instead; **Strict** refuses an export in which anything would become a picture |
| **Word document** (`.docx`) | Landscape 1-slide-per-page Word document with native editable text, tables, charts and pictures (or exact visual-copy pages) and optional speaker notes |
| **PDF slides** (`.pdf`) | One 16:9 page per slide |
| **Offline HTML deck** (`.html`) | One file that plays the deck in a browser, without CodeAlta. The keys move between slides, and `G` shows all the slides to pick one, as in a show; under **Navigation** you add **Buttons** under the slide (the position between them shows all the slides too), **Tap or click** (the left third goes back) and **Swipe**, for a phone too, and **Slide in the address**, so that `#5` links to the fifth |
| **Offline web bundle** (`.zip`) | The same player with its media as separate files, for large decks or hosting |
| **Speaker notes** (`.md`) | The titles of the slides with their notes |

Speaker notes, skipped slides and review comments stay out of an export unless you include them.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-slides-export.webp" alt="CodeAlta Desktop Export dialog over a warm archival paper revenue chart slide listing PowerPoint, Word, PDF, Offline HTML, PNG, Offline web bundle, and Speaker notes formats." loading="lazy">
  <figcaption class="small text-secondary mt-2">The unified Export dialog offers editable PowerPoint (<code>.pptx</code>), Word (<code>.docx</code>), 16:9 PDF, offline HTML, web bundles, and speaker notes from the same Markdown deck.</figcaption>
</figure>

## Drive the deck from an agent or Code Mode

Agents and Code Mode scripts can control an open Slides tab directly through `alta artifact view` (`alta.artifact.view.*` in `exec`):

- Open and wait for the tab: `alta artifact open <ref> --wait`
- Switch views and navigate: `alta artifact view do <ref> view.stage --input '{"mode":"board"}'`, `slides.goto`, `slides.notes`, `slides.inspector`
- Control Present mode: `present.start`, `present.next`, `present.previous`, `present.goto`, `present.blackout`, `present.pause`, `present.speaker`, `present.timer`, `present.state`, `present.restart`, `present.stop`

Speaker notes are never returned in live view state or action outputs.

## Folder layout

| Path | Role |
| --- | --- |
| `deck.md` | Settings of the deck (front matter) and the slides, in order |
| `slides/*.md` | Slides kept in their own file, included by `deck.md` |
| `deck.css` | Styles of the deck, over its theme |
| `storyboard.yaml` | Positions of the slides on the Board |
| `assets/` | Pictures, videos and fonts of the deck |
| `generated/` | Compiled slides, board manifest, and offline player (`generated/index.html`): never edited by hand |

Add `artifacts/*/generated/` (or the deck's `<path>/generated/`) to your repository's root `.gitignore` so only source files are committed to Git; CodeAlta rebuilds `generated/` on demand when opening, remixing, or exporting the deck. Never place a `.gitignore` file inside the artifact folder itself.

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` have no slide view, but compile, check, change and export a deck with `alta artifact`: every operation (`alta artifact op <ref> <operation>`), the design system binding (`alta artifact inputs`), the check (`alta artifact check <ref>`) and the five exports, for example `alta artifact export <ref> --format pptx --out deck.pptx`.
