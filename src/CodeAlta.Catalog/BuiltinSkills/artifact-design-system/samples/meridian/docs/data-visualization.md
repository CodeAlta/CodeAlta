# Data Visualization & Charts

Charts in Meridian answer one question each. The palette is built so six series stay distinct on paper, on slate and in high contrast, and so the first series always carries the brand.

## The Six-Series Palette

| Series | Token | Hue | Light | Dark | High contrast |
| --- | --- | --- | --- | --- | --- |
| 1 | `color.chart-1` | Teal | `#0F6B66` | `#66CBC2` | `#004D49` |
| 2 | `color.chart-2` | Terracotta | `#A3451F` | `#F0A98A` | `#7A2E10` |
| 3 | `color.chart-3` | Blue | `#245FA6` | `#8FBCF3` | `#0B3F8A` |
| 4 | `color.chart-4` | Gold | `#B07A00` | `#E8C25A` | `#6B4300` |
| 5 | `color.chart-5` | Plum | `#6B4FA3` | `#C6A6EF` | `#4B2A86` |
| 6 | `color.chart-6` | Olive | `#4C6B2F` | `#A9C96A` | `#2F5A14` |

Every series colour has at least 3:1 against `color.surface` and `color.surface-elevated` in its mode, so marks meet the WCAG non-text contrast rule without an outline.

## Order Rules

1. **Always assign in order.** One series uses `chart-1`. Two use `chart-1` and `chart-2`. Never start at `chart-3` because it "looks nicer".
2. **Warm follows cool.** The order alternates temperature (teal, terracotta, blue, gold, plum, olive) so neighbours differ in hue and in lightness.
3. **A series keeps its colour.** `ingest-batcher` is teal in every chart of a dashboard and in the briefing made from it.
4. **More than six series is a table.** Group the tail into "Other" in `color.ink-subtle`, or switch to small multiples.
5. **Status is not a series.** Use `color.success`, `warning` and `danger` only for thresholds and states, never as categorical colours.

## Anatomy

| Element | Token | Rule |
| --- | --- | --- |
| Plot background | `color.surface-elevated` | The chart sits in a card |
| Gridlines | `color.border`, `border-width.thin` | Horizontal only; at most five |
| Axis line | `color.border-strong` | Baseline only |
| Axis labels | `caption` in `color.ink-subtle` | Units in the title, not on every tick |
| Chart title | `label` in `color.ink` | States metric and unit: "p95 latency by service · ms" |
| Values and tooltips | `numeric` | Tabular, right-aligned |
| Legend | `caption` in `color.ink-muted` with a 10px swatch | Prefer direct labels for up to four series |
| Threshold line | `color.danger` or `color.warning`, dashed | Always labelled with its value |
| Selection | `color.accent-subtle` band | Never recolour the marks |

## Choosing a Form

| Question | Form | Notes |
| --- | --- | --- |
| How does it change over time? | Line | Up to four lines; 2px stroke; no markers above 30 points |
| How do categories compare? | Horizontal bar | Sorted by value; baseline at zero |
| What is the split of a total? | Stacked bar | Up to four segments; never a pie beyond three |
| How is it distributed? | Histogram or percentile bands | Mark p50, p95 and p99 |
| What is the single number? | Metric tile | `numeric` value, trend pill, optional sparkline |
| Where are the hot spots? | Heatmap | One hue ramp from `surface-inset` to `chart-1` |

## Numbers

- Set every value in `numeric`. Align decimals. Keep one precision per column.
- Abbreviate above four digits in tiles ("4.8k", "1.2M") and show the exact value in the tooltip.
- Latency in `ms` up to 9,999, then `s` with one decimal. Percentages with one decimal ("63.8%").
- A missing value is an em dash ("—"), never zero and never blank.

## Trend Semantics

| Situation | Pill | Tokens |
| --- | --- | --- |
| Change is good | "▼ 12.4%" on p95 latency | `color.success` on `color.success-subtle` |
| Change is bad | "▲ 5 runs" on failed runs | `color.danger` on `color.danger-subtle` |
| No meaningful change | "— 0.2 pt" | `color.ink-muted` on `color.surface-inset` |

Direction and goodness are separate: a falling latency is green, a falling availability is red. The arrow shows direction; the colour shows judgement.

## Do & Don't

| Do | Don't |
| --- | --- |
| Start bar charts at zero | Truncate the axis to exaggerate a change |
| Label the line at its end | Make the reader match six legend swatches |
| Use a dashed line for forecasts and targets | Use a lighter tint of the same colour for a different series |
| Add a pattern or a direct label when two series touch | Depend on teal versus olive alone |
| Show the time zone in the caption ("UTC") | Mix local time and UTC on one dashboard |

## In Decks

`patterns/deck.json` carries the same order in `chartSeries`, so a chart copied from a dashboard into a briefing keeps its colours. On slides, use at most three series, a stroke of 4px, and labels no smaller than 24px. See `docs/presentation-decks.md`.
