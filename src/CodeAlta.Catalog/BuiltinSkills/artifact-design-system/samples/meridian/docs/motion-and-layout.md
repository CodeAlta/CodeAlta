# Motion, Spacing & Layout

Motion in Meridian explains a change of state and then gets out of the way. Layout is a 4px grid with a fixed prose measure. Both are expressed only through tokens.

## Duration

| Token | Value | Use |
| --- | --- | --- |
| `duration.instant` | 0ms | Pressed state, selection, anything under reduced motion |
| `duration.fast` | 120ms | Hover, focus, colour and border changes |
| `duration.base` | 200ms | Expand, collapse, fade, menu open |
| `duration.slow` | 320ms | Dialogs, drawers, page-level reveals, progress fills |
| `duration.deliberate` | 480ms | Chart series entrance, skeleton pulse, onboarding emphasis |

Rule of distance: the farther an element travels, the longer it takes. A tooltip (8px) uses `fast`; a drawer (320px) uses `slow`. Nothing in the interface exceeds `deliberate`.

## Easing

| Token | Curve | Use |
| --- | --- | --- |
| `easing.standard` | `cubic-bezier(0.2, 0, 0, 1)` | Default for anything that stays on screen |
| `easing.decelerate` | `cubic-bezier(0, 0, 0, 1)` | Elements entering: dialogs, toasts, menus |
| `easing.accelerate` | `cubic-bezier(0.3, 0, 1, 1)` | Elements leaving; exits run one duration step faster than entrances |
| `easing.spring` | `cubic-bezier(0.34, 1.56, 0.64, 1)` | Switch knobs and toast arrival only |

```css
.card {
  transition: box-shadow var(--ds-duration-base) var(--ds-easing-standard),
              transform var(--ds-duration-base) var(--ds-easing-standard);
}
@media (prefers-reduced-motion: reduce) {
  .card { transition-duration: var(--ds-duration-instant); }
}
```

## Motion Do & Don't

| Do | Don't |
| --- | --- |
| Animate `opacity` and `transform` | Animate `width`, `height` or `top` on large regions |
| Fade a scrim in with `duration.base` | Slide the whole page behind a dialog |
| Let a number change instantly | Count a KPI up from zero on every refresh |
| Use `easing.spring` on a 16px knob | Use `easing.spring` on a dialog or a chart |
| Stop the skeleton pulse under reduced motion | Loop any animation that carries no information |

## Spacing Scale

| Token | Value | Typical use |
| --- | --- | --- |
| `space.2xs` | 4px | Icon to label, badge padding |
| `space.xs` | 8px | Chip rows, button icon gap |
| `space.sm` | 12px | Control padding, list item gap |
| `space.md` | 16px | Card padding, gap between fields |
| `space.lg` | 24px | Section padding, card to card |
| `space.xl` | 32px | Panel padding, group separation |
| `space.2xl` | 48px | Page section rhythm |
| `space.3xl` | 64px | Hero and empty-state breathing room |
| `space.4xl` | 96px | Deck margins, landing bands |

**Proximity rule.** The gap inside a group is always at least one step smaller than the gap between groups. A card uses `sm` between title and body, `md` as padding and `lg` to the next card.

## Layout Grid and Breakpoints

| Token | Value | Layout below this width |
| --- | --- | --- |
| `breakpoint.sm` | 640px | One column; KPI tiles stack two by two |
| `breakpoint.md` | 900px | Sidebar collapses to an icon rail |
| `breakpoint.lg` | 1200px | Detail panel moves under the main column |
| `breakpoint.xl` | 1536px | Content stops growing; margins absorb the rest |

- The workspace is a fixed sidebar (`size.sidebar`, 264px) plus a fluid main column on a 12-column grid with `space.lg` gutters.
- Prose is capped at `size.measure` (680px), about 68 characters of `body`. Dashboards may use the full width; documents may not.
- Components are fluid: `max-width: 100%`, `box-sizing: border-box`, `flex-wrap: wrap`. A recipe never sets a fixed width wider than 320px.
- Data tables keep their columns and scroll horizontally inside their frame rather than squeezing numerals.

## Stacking Order

| Token | Value | Layer |
| --- | --- | --- |
| `z-index.base` | 0 | Page content |
| `z-index.sticky` | 100 | Sticky headers, table heads |
| `z-index.dropdown` | 200 | Menus, selects, popovers, tooltips |
| `z-index.overlay` | 300 | Scrim |
| `z-index.modal` | 400 | Dialog, drawer, command palette |
| `z-index.toast` | 500 | Toasts, always on top |

Never write a literal `z-index`. If a new layer is needed, add a token and document it here.

## Density

| Density | Control height | Row height | Where |
| --- | --- | --- | --- |
| Comfortable | `size.control-md` (40px) | 48px | Forms, settings, documents |
| Compact | `size.control-sm` (32px) | 40px | Telemetry tables, filter bars, toolbars |
| Prominent | `size.control-lg` (48px) | not applicable | One call to action per page, command palette input |
