---
schema: codealta-design-system/v1
title: "Meridian Design System"
defaultMode: light
modes: [light, dark, high-contrast]
colors:
  accent: "#0F6B66"
  accent-hover: "#0B5651"
  accent-subtle: "#DDEFEC"
  border: "#D9D3C7"
  border-strong: "#867F74"
  canvas: "#FAF8F4"
  card-bg: "#FFFFFF"
  chart-1: "#0F6B66"
  chart-2: "#A3451F"
  chart-3: "#245FA6"
  chart-4: "#B07A00"
  chart-5: "#6B4FA3"
  chart-6: "#4C6B2F"
  danger: "#B3261E"
  danger-subtle: "#FBE3E0"
  focus-ring: "#0F6B66"
---

# Meridian Design System

> **Warm Editorial Precision.** Meridian is a precision engineering workspace that joins collaborative documentation, product telemetry dashboards and executive briefings. Its interface reads like a well-set technical journal: warm paper, confident serif headlines, exact numerals, one deep teal that means *act here*.

This file is the brief that people and agents read first. The numbers in it are the canonical token values; the focused guides under `docs/` go deeper on each subject.

## Design Thesis

1. **Paper, not plastic.** Light mode sits on warm archival paper (`color.surface` `#FAF8F4`), never on blue-white. Dark mode is obsidian-slate (`#101518`), never pure black. Warmth makes long reading sessions comfortable and separates Meridian from generic SaaS chrome.
2. **One signal colour.** Deep Atlantic Teal (`color.accent`) marks the primary action, the active location and links. If two teal things compete on one screen, one of them is wrong.
3. **Terracotta is seasoning.** Burnt Terracotta (`color.secondary`) annotates: review anchors, the second chart series, a secondary call to action. It never carries status.
4. **Editorial hierarchy.** Fraunces sets display, headline and title. Plus Jakarta Sans does every piece of interface and prose. JetBrains Mono carries every number that someone might compare with another number.
5. **Accessible by construction.** Every text pair is calibrated to WCAG 2.2 AA and to APCA `|Lc| >= 60` in all three modes, on all four surface tiers. A third `high-contrast` mode ships with the system rather than as an afterthought.

## Visual Identity & Surface Architecture

Depth comes from a four-tier surface ladder plus hairline borders. Shadows only confirm what the ladder already says.

| Tier | Token | Light | Dark | High contrast | Use |
| --- | --- | --- | --- | --- | --- |
| Canvas | `color.surface` | `#FAF8F4` | `#101518` | `#FFFFFF` | Page background, the quietest tone |
| Raised | `color.surface-elevated` | `#FFFFFF` | `#171E23` | `#F4F5F6` | Cards, popovers, dialogs |
| Grouped | `color.surface-subtle` | `#F2EFE9` | `#1F282F` | `#E6E8EB` | Sidebars, table headers, footers |
| Recessed | `color.surface-inset` | `#E8E3DA` | `#0B0F12` | `#D8DCE0` | Wells, code blocks, skeletons |

Corner geometry is deliberate: `radius.md` (8px) is the default, `radius.sm` (4px) for inputs and menu items, `radius.lg` (12px) for dialogs and the composer, `radius.pill` for chips, switches and avatars. Never mix more than three radii in one component.

## Color Roles

| Role | Token | Light | Dark | High contrast |
| --- | --- | --- | --- | --- |
| Primary text | `color.ink` | `#1C1F22` | `#F1EFEA` | `#000000` |
| Secondary text | `color.ink-muted` | `#474E54` | `#CDD2D7` | `#1F2328` |
| Tertiary text | `color.ink-subtle` | `#5D646B` | `#B4BBC2` | `#333A40` |
| Divider | `color.border` | `#D9D3C7` | `#2B353D` | `#4A5058` |
| Control outline | `color.border-strong` | `#867F74` | `#74808A` | `#000000` |
| Focus ring | `color.focus-ring` | `#0F6B66` | `#8ADBD4` | `#1A1AE6` |
| Highlight | `color.highlight` | `#FBE9C2` | `#3B3418` | `#FFE28A` |
| Accent | `color.accent` | `#0F6B66` | `#66CBC2` | `#004D49` |
| Accent hover | `color.accent-hover` | `#0B5651` | `#86D7CF` | `#00302E` |
| Accent tint | `color.accent-subtle` | `#DDEFEC` | `#11302E` | `#D4EFEC` |
| On accent | `color.on-accent` | `#FFFFFF` | `#07201E` | `#FFFFFF` |
| Secondary | `color.secondary` | `#A3451F` | `#F0A98A` | `#7A2E10` |
| Success | `color.success` / `-subtle` | `#176B3C` / `#DFF2E5` | `#6FD397` / `#12291C` | `#0B5A2C` / `#D9F2E1` |
| Warning | `color.warning` / `-subtle` | `#8A5A00` / `#FBEFD2` | `#F2B84A` / `#2E2410` | `#6B4300` / `#FBEFD2` |
| Danger | `color.danger` / `-subtle` | `#B3261E` / `#FBE3E0` | `#F7A59E` / `#33171A` | `#9A1B14` / `#FBE0DD` |
| Info | `color.info` / `-subtle` | `#245FA6` / `#E1EAF7` | `#8FBCF3` / `#15253A` | `#0B3F8A` / `#DCE8F8` |

Five semantic aliases let component libraries speak in roles: `color.canvas` → `{color.surface}`, `color.card-bg` → `{color.surface-elevated}`, `color.link` → `{color.accent}`, `color.text-primary` → `{color.ink}`, `color.text-secondary` → `{color.ink-muted}`. They resolve per mode, so an alias never needs a mode override.

## Typography Scale

| Style | Family | Size | Weight | Line height | Tracking | Use |
| --- | --- | --- | --- | --- | --- | --- |
| `display` | Fraunces | 56px | 700 | 1.05 | -0.03em | Hero statements, deck title slides; once per screen |
| `headline` | Fraunces | 40px | 700 | 1.1 | -0.025em | Page titles, section openers |
| `title` | Fraunces | 28px | 600 | 1.2 | -0.015em | Card, dialog and slide titles |
| `heading` | Plus Jakarta Sans | 22px | 600 | 1.3 | -0.01em | Section headings inside the workspace |
| `subheading` | Plus Jakarta Sans | 18px | 600 | 1.4 | 0 | Group headings, table captions |
| `body-lg` | Plus Jakarta Sans | 18px | 400 | 1.6 | 0 | Long-form documentation, ledes |
| `body` | Plus Jakarta Sans | 16px | 400 | 1.6 | 0 | Default reading size |
| `body-sm` | Plus Jakarta Sans | 14px | 400 | 1.55 | 0 | Table cells, helper text |
| `label` | Plus Jakarta Sans | 14px | 500 | 1.2 | 0.005em | Buttons, form labels, tabs |
| `caption` | Plus Jakarta Sans | 12px | 400 | 1.45 | 0.01em | Timestamps, axis labels |
| `overline` | Plus Jakarta Sans | 11px | 600 | 1.2 | 0.08em | Eyebrows and kickers, uppercase |
| `code` | JetBrains Mono | 14px | 400 | 1.55 | 0 | Inline code, token paths |
| `numeric` | JetBrains Mono | 16px | 600 | 1.2 | -0.01em | KPIs, IDs, aligned table numbers |

Display is 3.5 times body. The CSS shorthand `var(--ds-typography-<style>)` carries weight, size, line height and family; add `letter-spacing: var(--ds-typography-<style>-tracking)` where tracking matters (display, headline, title, overline).

## Spacing, Size & Elevation

- **Spacing** is a strict 4px grid: `space.2xs` 4, `xs` 8, `sm` 12, `md` 16, `lg` 24, `xl` 32, `2xl` 48, `3xl` 64, `4xl` 96. Inside a component use `2xs` to `md`; between components `md` to `xl`; between page sections `2xl` and up.
- **Control heights** are `size.control-sm` 32px, `control-md` 40px (default) and `control-lg` 48px. Avatars are 24, 32 and 48px. Prose never exceeds `size.measure` (680px).
- **Borders**: `border-width.thin` (1px) everywhere, `hairline` (0.5px) between dense rows, `medium` (2px) for selection, `focus` (3px) for the focus outline.
- **Elevation** has four steps. `shadow.sm` rests under cards, `shadow.md` lifts menus and hovered cards, `shadow.lg` belongs to dialogs and the command palette, `shadow.focus` is the focus halo. In `high-contrast` the same tokens become solid outlines, so elevation is never lost.

## Modes

| Mode | Selector | Character | When to use |
| --- | --- | --- | --- |
| `light` (default) | `[data-ds-mode="light"]` | Warm archival paper, ink at 15.6:1 | Documentation, daytime dashboards, print |
| `dark` | `[data-ds-mode="dark"]` | Obsidian-slate, ink at 16.0:1 | Wall displays, on-call at night, dense telemetry |
| `high-contrast` | `[data-ds-mode="high-contrast"]` | White and black, ink at 21:1, solid outlines | Low vision, bright rooms, projectors |

Never hard-code a hex value in a component. Reference a token, and all three modes follow. See `docs/accessibility.md` for the full contrast matrix.

## Do & Don't

| Do | Don't |
| --- | --- |
| Use one `color.accent` primary button per view | Put two teal buttons side by side |
| Set every comparable number in `numeric` | Mix proportional and tabular digits in one column |
| Pair a status colour with a word or glyph | Signal status by colour alone |
| Put status ink on its own `-subtle` tint | Put `color.warning` text on `color.accent-subtle` |
| Keep prose within `size.measure` | Let paragraphs run the full width of a wide screen |
| Reserve Fraunces for `display`, `headline`, `title` | Set buttons, labels or table cells in the serif |
| Use `shadow.lg` only above a `color.scrim` | Stack shadows to fake hierarchy on the canvas |

## Components & Deck Masters

The library ships 32 Shadow-DOM recipes in six categories: Actions, Inputs, Data & Display, Navigation, Feedback & Overlays and Domain Composition. Each recipe is data only, uses allow-listed tags and `--ds-*` variables, and shows its `rest`, `hover`, `focus` and `disabled` states as explicit variants. `patterns/deck.json` defines a 1920×1080 canvas with 96px and 72px margins, nine masters and the six-colour chart series. See `docs/patterns-and-composition.md` and `docs/presentation-decks.md`.

## Consumer Binding

A design system is an optional, pinned input of a page or a deck. Bind it when you create the consumer, or later:

```text
alta artifact create q4-reliability --type slides --title "Q4 Reliability Review" --use theme=meridian-design-system
alta artifact inputs bind ingest-report theme meridian-design-system
alta artifact inputs preview ingest-report theme
alta artifact inputs update ingest-report theme
```

The consumer reads its pinned copy from `inputs/theme/tokens.css` and `inputs/theme/DESIGN.md`. Editing Meridian never changes a consumer until that consumer runs `update`.

## Export Formats

| Format | Command | Keeps | Leaves out |
| --- | --- | --- | --- |
| `dtcg` | `alta artifact export meridian-design-system --format dtcg` | Source tokens, resolver, descriptions, stable ids | Nothing of the tokens |
| `css-tailwind` | `--format css-tailwind` | CSS custom properties, Tailwind v4 `@theme` | Prose, component recipes |
| `figma-variables` | `--format figma-variables` | Collections and modes | Composite type styles, font fallbacks, prose |
| `tokens-studio` | `--format tokens-studio` | Multi-set JSON with `$themes` | Prose, assets |
| `shadcn-theme` | `--format shadcn-theme` | Light and dark `cssVars` | Custom roles, `high-contrast`, recipes |
| `design-md` | `--format design-md` | This brief for one mode | Secondary modes, recipes |

Each export reports its `losses`. Read them before you hand a file to another tool. `docs/tokens-and-governance.md` has the full matrix and the release checklist.

## Guides

- `docs/writing-and-voice.md` — how Meridian sounds
- `docs/accessibility.md` — contrast matrix, focus, motion, targets
- `docs/motion-and-layout.md` — durations, easing, grid, breakpoints
- `docs/data-visualization.md` — the six-series palette and chart rules
- `docs/presentation-decks.md` — the nine masters and slide rules
- `docs/patterns-and-composition.md` — how recipes combine into screens
- `docs/tokens-and-governance.md` — naming, change control, exports, releases
