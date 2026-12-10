# Tokens & Governance

Tokens are the contract between Meridian and everything that consumes it. This guide covers how they are named, how they change, what each export keeps, and what a release requires.

## Source of Truth

| File | Holds |
| --- | --- |
| `tokens/base.tokens.json` | The `light` values and every mode-independent token, in W3C DTCG 2025.10 |
| `tokens/modes/dark.tokens.json` | Overrides for `dark` |
| `tokens/modes/high-contrast.tokens.json` | Overrides for `high-contrast` |
| `tokens/theme.resolver.json` | The list of modes and how they resolve |
| `components/*.json` | Component recipes |
| `patterns/deck.json` | Slide canvas, masters, chart series |
| `assets/catalog.json` | Fonts and their redistribution rights |
| `DESIGN.md`, `docs/*.md` | The brief and the guides |
| `generated/` | Compiled output (`tokens.css`, `slides.css`, `board.json`, `boards/*.html`, `index.html`, `build.json`). **Never edit by hand or commit to Git** |

Change the sources only through `alta artifact op meridian-design-system <operation>`. The compiler rewrites `generated/` and records a drift receipt in `generated/build.json`.

## Token Groups

| Group | Count | Type | CSS variable | Modes |
| --- | --- | --- | --- | --- |
| `color` | 39 | color (5 are aliases) | `--ds-color-<name>` | Per mode |
| `shadow` | 4 | shadow | `--ds-shadow-<name>` | Per mode |
| `space` | 9 | dimension | `--ds-space-<name>` | Shared |
| `radius` | 7 | dimension | `--ds-radius-<name>` | Shared |
| `size` | 9 | dimension | `--ds-size-<name>` | Shared |
| `border-width` | 4 | dimension | `--ds-border-width-<name>` | Shared |
| `breakpoint` | 4 | dimension | `--ds-breakpoint-<name>` | Shared |
| `font-weight` | 4 | fontWeight | `--ds-font-weight-<name>` | Shared |
| `opacity` | 4 | number | `--ds-opacity-<name>` | Shared |
| `z-index` | 6 | number | `--ds-z-index-<name>` | Shared |
| `duration` | 5 | duration | `--ds-duration-<name>` | Shared |
| `easing` | 4 | cubicBezier | `--ds-easing-<name>` | Shared |
| `typography` | 13 | typography | `--ds-typography-<name>` and `-family`, `-size`, `-weight`, `-line-height`, `-tracking` | Shared |

## Naming

1. **Role, not appearance.** `color.accent`, never `color.teal`. `color.danger`, never `color.red`.
2. **Group, then role, then modifier.** `color.accent-hover`, `color.success-subtle`, `size.control-md`.
3. **`on-` names a foreground** for one specific fill: `color.on-accent` belongs on `color.accent` and nowhere else.
4. **`-subtle` names a tint** meant to sit behind its own ink.
5. **T-shirt sizes** (`2xs` to `4xl`) for scales with an order. Named steps (`hairline`, `thin`, `medium`, `focus`) when the step has a job.
6. **Lower-case, hyphenated.** No camelCase, no numbers except in scales (`chart-1`).
7. **Aliases use curly references**: `color.link` is `{color.accent}`. An alias has no per-mode override.

Every token carries a `$description` that says when to use it and a provenance note that says where its value came from.

## Changing Tokens

| Change | Operation | Effect on consumers | Version bump |
| --- | --- | --- | --- |
| Adjust a value | `set-token`, `batch-set-tokens` | Visible after `inputs update` | Patch |
| Add a token | `set-token` | None until used | Minor |
| Rename a token | `rename-token` | Aliases are rewritten; the stable id is kept; consumer CSS that used the old variable breaks | Major |
| Delete a token | `delete-token` | Consumer CSS that used it breaks | Major |
| Add a mode | `set-mode`, then populate every `color` and `shadow` token | None | Minor |
| Change a type style | `set-typography-style` | Visible after `inputs update` | Patch, or minor if size changes |

```text
alta artifact op meridian-design-system set-token --stdin
{"path":"color.accent","value":"#0F6B66","mode":"light","description":"Signature Deep Atlantic Teal. Primary actions, active nav markers, links.","provenance":"brand review 2026-12"}

alta artifact op meridian-design-system rename-token --stdin
{"oldPath":"color.brand","newPath":"color.accent"}
```

A colour change is not finished until all three modes are updated and the audit passes.

## Consumer Binding

| Step | Command |
| --- | --- |
| Bind at creation | `alta artifact create ingest-report --type page --title "Ingest Report" --use theme=meridian-design-system` |
| Bind later | `alta artifact inputs bind ingest-report theme meridian-design-system` |
| See what would change | `alta artifact inputs preview ingest-report theme` |
| Take the new revision | `alta artifact inputs update ingest-report theme` |
| List pins and drift | `alta artifact inputs list ingest-report` |
| Remove the binding | `alta artifact inputs detach ingest-report theme` |

A binding copies a validated, data-only projection into `inputs/theme/` and pins its SHA-256 digest in the consumer's `artifact.json`. Consumers are offline-portable and never change silently.

## Export Fidelity Matrix

| Format | Tokens | Modes | Aliases | Type styles | Recipes | Prose | Fonts |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dtcg` | Full, source-preserving | All, with resolver | Kept | Kept | No | No | With `includeAssets` |
| `css-tailwind` | As CSS variables and `@theme` | All in `tokens.css`; `@theme` shows one | Resolved | As variables | No | No | `@font-face` only |
| `figma-variables` | Per collection | All | Kept as variable aliases | Omitted (composite) | No | No | Family name only |
| `tokens-studio` | Multi-set JSON | All, as `$themes` | Converted references | Kept | No | No | No |
| `shadcn-theme` | Mapped roles only | `light` and `dark` | Resolved | No | No | No | No |
| `design-md` | Front matter summary | One selected mode | Resolved | Summary | No | Full | No |
| `zip` | Everything | All | Kept | Kept | Yes | Yes | Yes |

```text
alta artifact export meridian-design-system --format dtcg --out out/meridian.dtcg.zip
alta artifact export meridian-design-system --format css-tailwind --out out/meridian.css
alta artifact op meridian-design-system export-format --stdin
{"format":"shadcn"}
```

Every export answers with `losses`. `shadcn-theme` drops `high-contrast` and every custom role (`secondary`, the status tints, the chart series); treat it as a starting theme, not as a mirror.

## Release Checklist

- [ ] `alta artifact check meridian-design-system` is `valid: true` with 0 errors and 0 warnings
- [ ] `alta artifact op meridian-design-system audit` reports `wcagFailureCount: 0` in every mode
- [ ] No `ds.contrast.apcaLow`, `ds.component.undefinedVar`, `board.overlap` or `ds.drift.*` item
- [ ] Component boards inspected in `light`, `dark` and `high-contrast`
- [ ] `DESIGN.md` tables match the token values
- [ ] Renamed or removed tokens are listed in the release note with their replacement
- [ ] Fonts in `assets/catalog.json` are all `redistributable`
- [ ] Version bumped: patch for values, minor for additions, major for renames and removals
- [ ] Consumers that should follow were updated with `alta artifact inputs update <consumer> theme`
