# Patterns & Composition

Recipes are the vocabulary; patterns are the sentences. This guide explains how the 32 component recipes combine into Meridian screens, and how to write a new recipe that passes the compiler.

## Component Inventory

| Category | Recipes |
| --- | --- |
| Actions | `button`, `icon-button`, `segmented-control`, `split-action` |
| Inputs | `text-field`, `select-field`, `toggle-controls`, `date-range-filter`, `composer`, `search-bar` |
| Data & Display | `badge`, `tag-group`, `avatar`, `card`, `metric-tile`, `data-table`, `timeline-feed`, `key-value-list` |
| Navigation | `tabs`, `sidebar-nav`, `breadcrumbs`, `pagination`, `command-palette` |
| Feedback & Overlays | `alert`, `toast`, `dialog`, `tooltip-popover`, `progress-steps`, `empty-state`, `skeleton` |
| Domain Composition | `workspace-preview`, `review-thread` |

## Page Archetypes

| Archetype | Structure | Recipes |
| --- | --- | --- |
| **Dashboard** | Header, KPI band, chart cards, filter bar, table | `breadcrumbs`, `segmented-control`, `metric-tile`, `card`, `date-range-filter`, `data-table`, `pagination` |
| **Run detail** | Header with status, properties panel, activity | `badge`, `key-value-list`, `timeline-feed`, `tabs`, `alert` |
| **Document** | Prose at `size.measure`, margin threads | `review-thread`, `composer`, `avatar`, `tag-group` |
| **Settings** | Boxed tabs, form sections, danger zone | `tabs`, `text-field`, `select-field`, `toggle-controls`, `dialog` |
| **Search and launch** | Overlay on a scrim | `search-bar`, `command-palette` |
| **First run** | Centred guidance | `empty-state`, `progress-steps` |

`workspace-preview` is the reference dashboard: copy its order (header, KPIs, chart, filters, rows) before inventing a new one.

## Action Hierarchy

| Level | Recipe and variant | Per view |
| --- | --- | --- |
| Primary | `button` primary, or `split-action` | Exactly one |
| Secondary | `button` secondary | Up to two |
| Tertiary | `button` ghost, `icon-button` | As needed |
| Destructive | `button` danger, always behind a `dialog` | One per dialog |

Buttons align to the right edge of dialogs and forms, primary last. In toolbars, the primary sits at the far right.

## States Every Interactive Recipe Shows

| State | Visual change | Tokens |
| --- | --- | --- |
| `rest` | Baseline | Fill and border of the variant |
| `hover` | One tier of surface or `accent-hover`; optional `shadow.sm` | `duration.fast`, `easing.standard` |
| `focus` | 3px outline, 2px offset | `color.focus-ring`, `border-width.focus`, `shadow.focus` |
| `active` or `selected` | `accent-subtle` fill with accent ink, or an inset 2px accent bar | `border-width.medium` |
| `disabled` | Whole control at `opacity.disabled` | `cursor: not-allowed` |
| `error` | 2px `color.danger` border and a message in `caption` | `border-width.medium` |
| `loading` | The matching `skeleton` shape | `duration.deliberate` |

Recipes render states as modifier classes (`is-hover`, `is-focus`, `is-disabled`) next to the real pseudo-classes, so a static specimen shows all of them at once.

## Feedback: Which One?

| Need | Recipe | Persists | Blocks |
| --- | --- | --- | --- |
| A fact about this page that stays true | `alert` | Until dismissed or resolved | No |
| The result of an action just taken | `toast` | 5 seconds, or until undone | No |
| A decision that cannot be undone | `dialog` | Until answered | Yes |
| A definition or a hint | `tooltip-popover` | While hovered or focused | No |
| Progress through known steps | `progress-steps` | For the whole flow | No |
| Content that is still loading | `skeleton` | Until data arrives | No |
| Nothing to show yet | `empty-state` | Until content exists | No |

Never stack two dialogs. Never use a toast for an error that needs a decision.

## Writing a Recipe

A recipe is one JSON file under `components/`, written with `upsert-component`:

```json
{
  "recipe": {
    "id": "status-chip",
    "name": "Status Chip",
    "category": "Data & Display",
    "description": "Compact service status with a dot and a word.",
    "states": ["rest"],
    "variants": [{
      "id": "healthy", "label": "Healthy",
      "root": { "tag": "span", "className": "chip", "children": [
        { "tag": "span", "className": "dot" },
        { "tag": "span", "text": "Healthy" }
      ] }
    }],
    "css": ":host{display:block;max-width:100%;} .chip{display:inline-flex;align-items:center;gap:var(--ds-space-2xs);font:var(--ds-typography-caption);color:var(--ds-color-success);background:var(--ds-color-success-subtle);border-radius:var(--ds-radius-pill);padding:2px var(--ds-space-xs);} .dot{width:8px;height:8px;border-radius:var(--ds-radius-pill);background:var(--ds-color-success);}"
  }
}
```

| Rule | Detail |
| --- | --- |
| Tags | Only `div`, `span`, `button`, `input`, `label`, `p`, `h1` to `h6`, `ul`, `li`, `small` |
| Attributes | `type`, `value`, `placeholder`, `disabled`, `role`, `aria-label`, `aria-invalid` are kept; `style`, `aria-pressed`, `aria-expanded`, `aria-haspopup` are stripped and reported |
| Styling | `--ds-*` variables only; an undefined one is reported as `ds.component.undefinedVar` |
| Script | None. Recipes are data |
| Sizing | `:host{display:block;max-width:100%;min-width:0}` and fluid children; wide recipes set `flex:1 1 100%` on the host |
| Variable geometry | Use classes (`.h40{height:40%}`), because inline `style` is not allowed |
| Icons | Unicode glyphs in a `span`; no images, no SVG |

## Composition Do & Don't

| Do | Don't |
| --- | --- |
| Put cards on `surface`, and wells inside cards | Put a card inside a card |
| Use `tabs` for views of one object | Use `tabs` for navigation between objects |
| Keep filters directly above what they filter | Put filters in a dialog |
| Show `skeleton` in the shape of the content | Show a spinner in the middle of a page |
| Use `badge` for state, `tag-group` for user labels | Use coloured tags to mean status |
