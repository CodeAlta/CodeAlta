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

A picture or a video whose file is not yet in the deck shows as a labelled placeholder, and the deck check lists it: put the file under `assets/` and correct the path in the **Elements** tab.

## Charts, diagrams, and animated backgrounds

- **Data charts** (`::: chart`): write the data as CSV or a Markdown table, with `type=bar|column|line|pie`. The chart is drawn in the colors of the theme, and exported to PowerPoint as a real chart with its data.
- **Animated backgrounds** (`::: shader`): animate a picture of the deck (`image="assets/…"`) or a backdrop in the colors of the theme with a built-in preset (`aurora`, `ripple`, `kenburns`, `mesh`, `waves`) or your own shader. They pause when the system asks for reduced motion, and exports use a still frame (`still=<ms>`).
- **LaTeX equations**: write inline `$O(n \log n)$`, chemistry `$\ce{CO2 + H2O}$`, display `$$ ... $$`, or fenced ```math` blocks rendered offline with KaTeX.
- **Mermaid diagrams**: write standard fenced ```mermaid` blocks (`flowchart`, `sequenceDiagram`, `stateDiagram`, `classDiagram`, `erDiagram`, `gantt`, `timeline`, and more) rendered as theme-matched SVGs that follow each slide's light or dark palette.
- **Language syntax highlighting**: add a language tag (```csharp`, ```typescript`, ```python`, ```sql`, etc.) to any fenced code block for light/dark token highlighting that exports as native colored editable runs in PowerPoint and Word.
- **SVG diagrams**: inline SVG is drawn as written; scripts and other unsafe parts are removed.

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
| `G` | Go to a slide by its number |
| `B` or `.` | Blank the screen |
| `P` | Pause animations |
| `Esc` | End the show |

**Speaker view**, in the controls, opens the slides in a second window for the audience, on the display you choose, and keeps for you the current and the next slide, your notes and a timer. Share the audience window in a call: your notes are only in the main window. The show presents the deck as it was when it started; when the deck changes meanwhile, the bar offers to restart.

## Export

Select **Export** in the header of the artifact: a dialog asks for the format and its options. Before writing the file, it lists what the format will not keep as written.

| Format | Output |
| --- | --- |
| **PowerPoint deck** (`.pptx`) | Editable text, syntax-highlighted code, tables, shapes, native charts, click builds and Morph transitions. The **Visual copy** profile writes each slide as one exact picture instead; **Strict** refuses an export in which anything would become a picture |
| **Word document** (`.docx`) | Landscape 1-slide-per-page Word document with native editable text, tables, charts and pictures (or exact visual-copy pages) and optional speaker notes |
| **PDF slides** (`.pdf`) | One 16:9 page per slide |
| **Offline HTML deck** (`.html`) | One file that plays the deck in a browser, without CodeAlta |
| **Offline web bundle** (`.zip`) | The same player with its media as separate files, for large decks or hosting |
| **Speaker notes** (`.md`) | The titles of the slides with their notes |

Speaker notes, skipped slides and review comments stay out of an export unless you include them.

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
| `generated/` and `index.html` | Compiled slides and the offline player: never edited by hand |

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` have no slide view, but compile, check, change and export a deck with `alta artifact`: every operation (`alta artifact op <ref> <operation>`), the design system binding (`alta artifact inputs`), the check (`alta artifact check <ref>`) and the five exports, for example `alta artifact export <ref> --format pptx --out deck.pptx`.
