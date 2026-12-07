# Accessibility & Contrast

Meridian targets WCAG 2.2 level AA as a floor and calibrates every text pair to APCA `|Lc| >= 60` as well. Both are checked in all three modes. `alta artifact check` and `alta artifact op meridian-design-system audit` must stay clean before any release.

## Thresholds

| Content | WCAG 2.2 ratio | APCA target | Meridian rule |
| --- | --- | --- | --- |
| Body text (`body`, `body-sm`, `caption`) | >= 4.5:1 | `|Lc| >= 60`, ideally 75 | Primary ink reaches at least 7:1 |
| Large text (`title` and above) | >= 3:1 | `|Lc| >= 45` | Still uses `color.ink` |
| UI indicators, borders of controls, chart marks | >= 3:1 | not applicable | `color.border-strong`, `chart-1` to `chart-6` |
| Decorative dividers (`color.border`) | none | none | Never the only cue for a boundary of a control |
| Disabled controls | exempt | exempt | `opacity.disabled` (0.45) plus `cursor: not-allowed` |

## Measured Text Pairs

WCAG ratio, then APCA Lc. Text ink on each of the four surface tiers:

| Pair | Light | Dark | High contrast |
| --- | --- | --- | --- |
| `ink` on `surface` | 15.61 · Lc 99 | 16.00 · Lc -97 | 21.00 · Lc 106 |
| `ink` on `surface-elevated` | 16.56 · Lc 104 | 14.66 · Lc -96 | 19.24 · Lc 100 |
| `ink-muted` on `surface` | 7.96 · Lc 85 | 12.08 · Lc -78 | 15.80 · Lc 103 |
| `ink-muted` on `surface-inset` | 6.61 · Lc 73 | 12.64 · Lc -79 | 11.46 · Lc 82 |
| `ink-subtle` on `surface` | 5.66 · Lc 76 | 9.48 · Lc -64 | 11.54 · Lc 97 |
| `ink-subtle` on `surface-subtle` | 5.23 · Lc 71 | 7.72 · Lc -62 | 9.40 · Lc 83 |
| `ink-subtle` on `surface-inset` | 4.69 · Lc 64 | 9.92 · Lc -65 | 8.37 · Lc 76 |
| `on-accent` on `accent` | 6.33 · Lc -86 | 8.82 · Lc 65 | 9.73 · Lc -96 |
| `on-danger` on `danger` | 6.54 · Lc -86 | 9.92 · Lc 66 | 8.26 · Lc -92 |
| `on-secondary` on `secondary` | 6.13 · Lc -85 | 9.56 · Lc 66 | 9.43 · Lc -95 |

Status and accent ink on their own tints:

| Pair | Light | Dark | High contrast |
| --- | --- | --- | --- |
| `accent` on `accent-subtle` | 5.32 · Lc 69 | 7.33 · Lc -62 | 8.04 · Lc 79 |
| `secondary` on `secondary-subtle` | 5.17 · Lc 68 | 8.14 · Lc -62 | 7.73 · Lc 78 |
| `success` on `success-subtle` | 5.61 · Lc 72 | 8.41 · Lc -65 | 7.06 · Lc 77 |
| `warning` on `warning-subtle` | 5.19 · Lc 70 | 8.53 · Lc -67 | 7.57 · Lc 80 |
| `danger` on `danger-subtle` | 5.34 · Lc 67 | 8.47 · Lc -63 | 6.62 · Lc 72 |
| `info` on `info-subtle` | 5.31 · Lc 69 | 7.85 · Lc -62 | 8.10 · Lc 78 |

A negative Lc means light text on a dark background. Only the absolute value matters for the threshold.

## Allowed and Forbidden Pairings

| Foreground | Allowed backgrounds | Never on |
| --- | --- | --- |
| `ink`, `ink-muted`, `ink-subtle` | Any of the four surfaces, any `-subtle` tint, `highlight` | `accent`, `danger`, `secondary` fills |
| `accent`, `link` | `surface`, `surface-elevated`, `surface-subtle`, `accent-subtle` | Any status tint |
| `success`, `warning`, `danger`, `info` | The four surfaces and their own `-subtle` tint | Another status tint |
| `on-accent`, `on-danger`, `on-secondary` | Only their own fill | Anything else |
| `surface` (as text) | `ink` (inverse toasts, tooltips, active page) | Status fills |

## Focus

- Every interactive element shows a visible focus indicator on `:focus-visible`: a `border-width.focus` (3px) outline in `color.focus-ring` with a 2px offset. Buttons add `shadow.focus` as a halo.
- The ring has at least 3:1 against every surface tier in every mode. In `high-contrast` it is a vivid blue (`#1A1AE6`) so it cannot be mistaken for a black border.
- Never remove an outline without replacing it. Never rely on a colour change of the fill alone.
- Focus order follows reading order. Dialogs and the command palette trap focus and return it to the trigger on close.

## Targets, Motion and Text

- **Target size**: interactive targets are at least 24×24 CSS px (WCAG 2.5.8). Default controls are `size.control-md` (40px); `control-sm` (32px) is for dense tables only.
- **Reduced motion**: when `prefers-reduced-motion: reduce` is set, use `duration.instant` for movement and keep only opacity fades of `duration.fast`. The skeleton pulse stops.
- **Zoom and reflow**: layouts reflow at 320 CSS px without horizontal scrolling, except data tables, which scroll inside their own frame.
- **Text spacing**: no text container has a fixed height. Line heights are unitless so user overrides do not clip.
- **Colour independence**: every status has a word ("Degraded"), every trend has a glyph ("▼"), every chart series has a direct label or a legend with a shape.

## High-Contrast Mode

`high-contrast` is not a recoloured light mode. It changes three structural things:

1. **Borders become ink.** `color.border-strong` is `#000000` and `color.border` is `#4A5058`, so every control boundary is unmistakable.
2. **Shadows become outlines.** `shadow.sm`, `md` and `lg` are 1, 2 and 3px solid black spreads; `shadow.focus` is a 4px blue spread.
3. **Accents deepen.** Accent, secondary and status inks all exceed 6.6:1 on their tints and 8:1 on the canvas.

## Review Checklist

- [ ] `alta artifact check meridian-design-system` reports 0 errors, 0 warnings and no `ds.contrast.apcaLow` item
- [ ] `alta artifact op meridian-design-system audit` reports `wcagFailureCount: 0` for `light`, `dark` and `high-contrast`
- [ ] Any new text pair is added to the tables above with its measured ratio and Lc
- [ ] The component boards were inspected in all three modes
- [ ] Every new icon-only control has an accessible name
