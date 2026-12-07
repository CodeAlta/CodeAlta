# 16:9 Presentation Decks

A Meridian briefing turns a dashboard into a decision. The deck pattern in `patterns/deck.json` gives every bound `slides` artifact the same canvas, margins, masters and chart colours.

## Canvas

| Property | Value | CSS variable |
| --- | --- | --- |
| Slide size | 1920 × 1080 px (16:9) | `--ds-slide-width`, `--ds-slide-height` |
| Horizontal margin | 96px (`space.4xl`) | `--ds-slide-margin-x` |
| Vertical margin | 72px | `--ds-slide-margin-y` |
| Safe area | 1728 × 936 px | derived |
| Display font | `typography.display` | `--ds-slide-font-display` |
| Body font | `typography.body` | `--ds-slide-font-body` |
| Chart series | `color.chart-1` to `color.chart-6` | in order |

Nothing that must be read sits outside the safe area. Full-bleed colour and imagery may run to the edge.

## The Nine Masters

| Master | Layout | Tone | Use it for | Sample heading |
| --- | --- | --- | --- | --- |
| `title` | title | `accent-invert` | Opening slide | "Q4 Reliability Review" |
| `agenda` | agenda | `surface` | Up to five numbered topics | "What we will cover" |
| `section` | section | `surface-elevated` | Divider between parts | "02 · Ingest latency" |
| `content-chart` | content-chart | `surface` | One claim with one chart | "p95 latency recovered within one release" |
| `big-number` | big-number | `surface` | One KPI that carries the slide | "99.97%" |
| `two-column` | two-column | `surface-elevated` | Compare, before and after | "What worked, what did not" |
| `table` | table | `surface` | Up to six rows of exact values | "Service health by region" |
| `quote` | quote | `surface-elevated` | A voice from the team or a customer | "We found out from the dashboard, not from a customer." |
| `closing` | closing | `accent-invert` | Decisions and next steps | "Three decisions for H1" |

## Tones

| Tone | Background | Text | When |
| --- | --- | --- | --- |
| `surface` | `color.surface` | `color.ink` | Default for content |
| `surface-elevated` | `color.surface-elevated` | `color.ink` | Dividers, quotes, comparisons |
| `accent-invert` | `color.accent` | `color.on-accent` | Title and closing only |

Use `accent-invert` at most twice in a deck. A third teal slide dilutes the first two.

## Type on Slides

| Element | Style | Minimum on a 1920px canvas |
| --- | --- | --- |
| Slide heading | `display` on title slides, `title` elsewhere | 56px |
| Big number | `display`, digits in `numeric` when compared | 160px |
| Body and bullets | `body-lg` | 32px |
| Chart labels, table cells | `body-sm`, numbers in `numeric` | 24px |
| Footer, source | `caption` | 20px |

Token sizes are tuned for screens at arm's length. On a slide, scale them by two and never go below 20px.

## Slide Rules

1. **The heading is the conclusion.** "p95 latency recovered within one release", not "Latency".
2. **One idea per slide.** If a slide needs two headings, it is two slides.
3. **At most three series per chart** and at most six rows per table. The rest goes to the appendix.
4. **Numbers keep their unit and their period.** "99.97% availability, Q4".
5. **Sources go in the footer** in `caption`: dashboard name and time range.
6. **No more than five bullets**, each under twelve words.

## Do & Don't

| Do | Don't |
| --- | --- |
| Open with `title`, close with `closing` | Close on a "Thank you" slide with no decision |
| Put the single KPI on `big-number` | Shrink a KPI into a corner of a chart slide |
| Keep chart colours from the dashboard | Recolour series to match a slide tone |
| Present in `light` on projectors, `dark` on LED walls | Switch modes inside one deck |
| Use `high-contrast` in bright rooms | Lower contrast for elegance |

## Binding a Deck

```text
alta artifact create q4-reliability --type slides --title "Q4 Reliability Review" --use theme=meridian-design-system
alta artifact inputs preview q4-reliability theme
alta artifact inputs update q4-reliability theme
```

The deck receives `inputs/theme/tokens.css`, the slide variables and the bundled fonts, because all three families are redistributable. A deck stays on its pinned revision until `update` is run, so a briefing rehearsed on Monday looks the same on Thursday.
