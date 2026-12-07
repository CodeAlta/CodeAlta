# Writing & Voice

Meridian speaks like a senior engineer who respects the reader's time: exact, calm, never cute. The interface is read during incidents and in board rooms. Both audiences need the fact first.

## Voice Principles

| Principle | Meaning | Example |
| --- | --- | --- |
| **Exact** | Name the thing, the number and the unit | "p95 latency is 182 ms" not "latency looks good" |
| **Calm** | State severity once; no exclamation marks | "3 runs failed in the last hour" |
| **Active** | The subject does something | "Meridian paused retries" not "Retries have been paused" |
| **Short** | One idea per sentence, under 20 words | "Rollback complete. p95 recovered to 182 ms." |
| **Honest** | Say what is unknown | "Cause not yet identified" |

## Tone by Surface

| Surface | Tone | Length | Type style |
| --- | --- | --- | --- |
| Button | Verb plus object | 1 to 3 words | `label` |
| Field label | Noun phrase, sentence case | 1 to 3 words | `label` |
| Hint | What the value is for | One sentence | `caption` |
| Error | What is wrong, then how to fix it | One sentence | `caption` in `color.danger` |
| Alert title | The fact | Up to 6 words | `label` |
| Alert body | Consequence, then next step | Up to 2 sentences | `body-sm` |
| Toast | The result, past tense | Up to 8 words | `label` plus `body-sm` |
| Empty state | What belongs here, then one action | Title plus one sentence | `heading` plus `body-sm` |
| Slide heading | The conclusion, not the topic | Up to 9 words | `title` or `display` |

## Mechanics

- **Sentence case everywhere.** "Create brief", "Error budget left". Title Case appears only in product names.
- **Overlines are the only uppercase text.** Set them in `overline` with its 0.08em tracking; never uppercase a `label` or a `heading`.
- **Numbers**: digits for everything that is measured ("3 runs", "7 days"). Thousands separators above 999 ("1,204,118"). A space between number and unit except for `%` ("182 ms", "63.8%").
- **Time**: 24-hour UTC in data ("12:04:11"), relative in feeds ("2 h ago"), ISO dates in filters ("2026-12-07").
- **Identifiers** (`#4821`, `INC-2291`, `ingest-batcher`, `b79f4dd`) are set in `code` or `numeric`, never translated, never capitalised.
- **Trends** carry a glyph and a sign so they work without colour: "▼ 12.4%", "▲ 5 runs", "— 0.2 pt".
- **Ellipsis** ("…") means a dialog follows or a process is running. "Export…" opens options; "Export" exports.

## Do & Don't

| Context | Do | Don't |
| --- | --- | --- |
| Primary button | "Delete runs" | "Yes", "OK", "Confirm" |
| Destructive dialog | "Delete 3 failed runs?" then what is lost and what is kept | "Are you sure?" |
| Error | "Enter a whole number between 50 and 5000." | "Invalid input" |
| Empty state | "No dashboards yet" | "Oops! Nothing here :(" |
| Success toast | "Dashboard saved" | "Your dashboard was successfully saved!" |
| Status badge | "Degraded" | "Warning" (says nothing about the service) |
| Slide heading | "p95 latency recovered within one release" | "Latency update" |

## Vocabulary

| Use | Not | Why |
| --- | --- | --- |
| run | job, execution, task | One word for one concept |
| dashboard | board, report, view | A *briefing* is the deck; a *dashboard* is live |
| briefing | presentation, deck (in UI copy) | The product noun; "deck" is fine in this guide |
| workspace | project, org, tenant | Matches the sidebar |
| error budget | SLO allowance | The term teams already use |
| pin (a version) | freeze, lock | Matches the command |

## Writing for Assistive Technology

- Every icon-only control has an accessible name that says the action and the object: "Remove env filter", not "Close".
- Do not repeat visible text in the accessible name; extend it only when the visible text is a glyph.
- Status changes announce the fact, not the colour: "Run 4818 failed", not "Row turned red".
- Link text makes sense out of context: "Open burn chart", not "Click here".
