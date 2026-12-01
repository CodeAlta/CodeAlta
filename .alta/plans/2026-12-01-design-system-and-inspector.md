---
title: Design system artifact, core composition, artboard stage, and shared Blueprint inspector
status: in-progress
created: 2026-12-01
summary: Adds `design-system` as a separate built-in plugin (`CodeAlta.Plugin.DesignSystem`); evolves the Artifact Core with generic optional & required typed inputs (`uses` + `inputs/<slot>/`, replacing `ArtifactManifest.DesignSystem`), same-project multi-provider reuse with pinned digest snapshots and upstream preview/update, gesture-start revision checks, 60fps live preview patching, per-gesture undo/redo, host chrome slots, and a shared multi-page infinite pan/zoom Artboard stage (`Board | Focused | Grid`, Hand tool, cursor-anchored `Ctrl+wheel` zoom); and ships a shared Blueprint v6 Property Panel & Inspector kit. All owner decisions of 2026-12-01 are recorded in section 6.
---

# Design system artifact, core composition, artboard stage, and shared Blueprint inspector

Today CodeAlta 5.0 ships the artifact core framework ([2026-11-26-artifact-core.md](2026-11-26-artifact-core.md)) with the built-in `page` type, sandboxed `artifact://` viewer, `ArtifactOperation` engine, side `ArtifactEditor` mount, `data-alta-id` selection bridge, review threads, and exports. However, visual artifacts have no shared way to define, visually inspect, or reuse a brand or product design system; `ArtifactManifest.DesignSystem` is a narrow, unwired placeholder tied to one specific concept instead of a generic input mechanism; the viewer only supports fixed-step zoom over a single frame with no spatial artboard board, Hand panning, or cursor-anchored `Ctrl+wheel` zoom; the editor panel has no reusable property-panel UI kit; and direct visual gestures suffer from full-iframe reloads, commit-time revision races, and no interactive undo stack.

After this work, CodeAlta 5.0 has four tightly integrated layers that immediately serve `design-system` and `page` artifacts and directly unblock the upcoming `slides`, `design`, and third-party artifact types:

1. **Artifact Core generic composition & studio-editing evolution:** replaces the narrow `ArtifactManifest.DesignSystem` placeholder and reserved `design-system/` folder with a **domain-agnostic typed input system** (`OfferedProtocols`, optional & **required** `InputSlots`, `ArtifactManifest.Uses`, reserved `inputs/<slot>/` mount root) supporting effortless same-project multi-artifact discovery, compact data-only materialized snapshots pinned by content digest, gesture-start optimistic concurrency, 60fps `host/preview-patch` with hot-apply commits, per-tab `Ctrl+Z` undo/redo, host-owned chrome extension slots (optional left navigation rail, `header.trailing`, `stage.toolbar`, `host/agent-presence`), and host-mediated binary asset import.
2. **Shared Artboard model & spatial pan/zoom stage (`src/CodeAlta/frontend/src/stage/`):** a reusable infinite 2D board and camera engine supporting grouped visual **artboards** (with section headers, multi-page tabs, selection/resize handles, and Board ↔ Focused view switching), **Hand** tool (`H`, middle-drag, temporary `Space+drag`), smooth cursor-anchored **`Ctrl+wheel` / trackpad pinch zoom**, `Shift+1` (Fit All) / `Shift+2` (Fit Selection), iframe pointer-event shielding, and off-screen culling—shared by `design-system`, `design`, `slides`, and `page`.
3. **Shared Blueprint v6 Property Panel & Inspector kit (`src/CodeAlta/frontend/src/inspector/`):** composable and schema-driven inspector controls built on `@blueprintjs/core@6.23.2`, `@blueprintjs/select@6.4.4`, and `@blueprintjs/table@6.3.4`, exposing a versioned facade via `src/lent/codealta.ts` (zero import-map CSP changes), with a 4-state field contract (`inherit | token | literal | none`), horizontal pointer-capture scrubbing, mixed multi-selection, and live contrast feedback.
4. **Built-in `design-system` artifact type:** a dual-layer canonical format (W3C DTCG 2025.10 JSON + Resolver for typed tokens and modes; `DESIGN.md` for human/agent intent and Do's & Don'ts), deterministic C# compilation to `generated/tokens.css`, `generated/slides.css`, `generated/build.json` (3-way drift receipt), and both a spatial **Artboard Board View** and a standalone Shadow-DOM **Focused Specimen** (`index.html`), paired with typed `ArtifactOperation`s, four intake workflows, per-decision extraction review, WCAG 2.2 AA / advisory APCA auditing, typed exporters, and the `artifact-design-system` skill and prompt.

---

## 1. Goal and scope

| In scope (this plan) | Out of scope (later plans or separate features) |
| --- | --- |
| Built-in `design-system` artifact type (`IArtifactType`), deterministic DTCG 2025.10 compiler, `DESIGN.md` sync, WCAG 2.2 AA + advisory APCA auditor, Board & Focused Living Specimen | Full **Slides** artifact type (slide deck authoring, speaker notes, presenter mode, PPTX export via `OfficeIMO.PowerPoint`) — next plan, consumes this plan's stage, inspector & input slots |
| Artifact Core generic typed composition: replace `ArtifactManifest.DesignSystem` & `design-system/` with `OfferedProtocols`, optional & **required** `InputSlots`, `ArtifactManifest.Uses`, reserved `inputs/<slot>/`, `ArtifactReferenceService`, and `alta artifact inputs` CLI & Code Mode bindings | Full **Design** artifact type (screen/flow authoring, vector/layout drawing tools, variation grids) — next plan, consumes this plan's artboard stage, inspector & input slots |
| Same-project multi-provider UX: generic slot pickers in `NewArtifactDialog` (enforcing required slots) and Inspector header (same-project providers first), Catalog quick-start actions, named multi-slot binding (`theme`, `partner`, `dataset`), and `page` pilot binding | Executing upstream JavaScript/React component bundles (`bundle.js`) inside consumer artifacts (deferred to v2 alongside the `design` type; v1 uses data-only declarative component recipes) |
| Shared **Artboard & Spatial Pan/Zoom Stage** (`src/stage/`): portable `board.json` schema, infinite pan/zoom camera (`Hand`, `Space+drag`, cursor-anchored `Ctrl+wheel`/pinch, `Shift+1`/`Shift+2`), Board ↔ Focused view toggle, iframe pointer shielding, off-screen culling | Freeform vector drawing / pen / Boolean path geometry engine (partner via MCP or later dedicated canvas work) |
| Core studio-editing upgrades: gesture-start `expectedRevision`, `host/preview-patch` + hot-apply `stamp`, per-tab host Undo/Redo, optional left navigation rail, `header.trailing` / `stage.toolbar` action descriptors, `host/agent-presence`, host binary asset import | Real-time multi-user CRDT co-editing or hosted cloud design portals |
| Shared Blueprint v6 Property Panel kit (`src/inspector/` + `src/lent/codealta.ts` facade) + unifying `ArtifactTweaks.tsx` onto shared primitives | Writing back directly to proprietary external design SaaS APIs (v1 exports/imports standard files) |
| Typed exporters with explicit loss reports (W3C DTCG, CSS / Tailwind v4, standalone `DESIGN.md`, Figma Variables Mode JSON, Tokens Studio, shadcn/ui theme item) | Space-wide ACLs or reclassifying external unpacked copies under `~/.alta/artifacts` as trusted |
| Built-in `artifact-design-system` skill, dedicated `artifact-design-system` agent prompt, and `"Extract Design System from this artifact"` workflow | TUI embedded visual specimen/inspector (`altatui` and `altacli` get full `alta artifact` commands, operations, inputs, audits, and exports) |

---

## 2. Concepts and contracts

### 2.1 Design system artifact format, layout, and ownership

A design system answers three distinct questions: **which typed value** (for CSS, property panels, and contrast math), **when and why to use it** (for people and AI agents), and **what it looks like in context** (living specimens across modes and surfaces). Each fact has **one canonical owner** so visual edits and agent edits never require prompting a model to reconcile conflicting files.

#### On-disk folder layout (`type: "design-system"`)

Every path obeys `ArtifactPath` (relative forward-slash paths, no dotfiles, no agent instruction files, no build/script files). The core-reserved root `inputs/` belongs exclusively to **consumer artifacts' materialized input copies** (`inputs/<slot>/`), keeping the core completely domain-agnostic.

```text
artifacts/acme-brand/                  # Project artifact declared in .alta/projects.toml (multiple allowed per repo)
├── artifact.json                      # Core manifest (type: "design-system", typeVersion: 1, card, minimal typeData)
├── DESIGN.md                          # Brief & design intent (human/agent-owned prose + optional generated YAML front matter)
├── tokens/
│   ├── base.tokens.json               # Canonical W3C DTCG 2025.10 primitives, semantic roles, type, space, radius, elevation, chart
│   ├── dark.tokens.json               # Optional sparse mode overrides (same paths + stable internal IDs)
│   └── theme.resolver.json            # Optional DTCG 2025.10 Resolver (axes: appearance, density, etc.)
├── patterns/
│   └── deck.json                      # Optional paired dark/light slide surface roles, safe margins, chart ramp, layout presets
├── components/
│   └── <id>.json                      # Optional declarative component recipes: slots, props/variants, state bindings, code/story refs
├── guides/
│   └── <topic>.md                     # Optional extended guides (voice.md, data-viz.md, accessibility.md)
├── assets/
│   ├── catalog.json                   # Asset ledger: path, MIME, SHA-256, font family/weights/fallback, attribution, embed rights
│   ├── fonts/                         # Local .woff2/.ttf/.otf binaries (offline-first, served under font-src 'self')
│   └── brand/                         # Light, dark, and monochrome SVG/image marks
├── mapping.json                       # Optional public-safe extraction provenance (external path/story, verified|inferred|unresolved)
├── generated/                         # Deterministically compiled outputs (never hand-edited as source of truth; zero timestamps)
│   ├── tokens.css                     # Mode-scoped CSS custom properties + @font-face
│   ├── slides.css                     # Slide-role CSS variables & paired surface classes when deck patterns exist
│   ├── board.json                     # Spatial artboard layout for Board View (Foundations, Type, Light/Dark UI, Slide Masters)
│   ├── boards/                        # Individual artboard HTML documents mounted by the shared Artboard Canvas stage
│   │   ├── colors.html
│   │   ├── typography.html
│   │   ├── components-light.html
│   │   ├── components-dark.html
│   │   └── deck-masters.html
│   └── build.json                     # Input/output SHA-256 digests + compiler/profile version (3-way drift receipt)
├── index.html                         # Generated standalone Shadow-DOM Focused Specimen (works offline without host chrome)
├── card/                              # Core-reserved: catalog icon & auto-captured banner
└── review/                            # Core-reserved: anchored review comment threads
```

A minimal valid `design-system` artifact requires only `artifact.json`, `DESIGN.md`, `tokens/base.tokens.json`, `generated/tokens.css`, `generated/build.json`, and `index.html`. Modes, deck patterns, component recipes, and brand assets are purely additive—a pitch-deck brand kit never needs to define app widgets.

#### Canonical token & resolver profile (W3C DTCG 2025.10)

- **Stable internal IDs:** Every editable token carries `$extensions["io.codealta"].id` (short ASCII identifier ≤ 48 chars, e.g. `t-ink-role`), which survives path renames and maps cleanly to `data-alta-id` (max 64 chars per `DesktopArtifactContexts.IsSelectionId`).
- **Preserve unknown data:** The parser reads structurally, preserves foreign `$extensions` and unedited valid tokens, validates whole-token aliases (`{color.ink}`) and JSON Pointers, and rejects alias cycles, bad units, and missing mode targets with exact source-located diagnostics.

```json
{
  "color": {
    "$type": "color",
    "ink": { "$value": { "colorSpace": "srgb", "components": [0.08, 0.12, 0.20], "alpha": 1 } },
    "onSurface": {
      "$value": "{color.ink}",
      "$description": "Primary reading text on the main surface.",
      "$extensions": { "io.codealta": { "id": "t-ink-role" } }
    }
  },
  "typography": {
    "display": {
      "$type": "typography",
      "$value": {
        "fontFamily": ["Plus Jakarta Sans", "system-ui", "sans-serif"],
        "fontSize": { "value": 64, "unit": "px" },
        "fontWeight": 700,
        "lineHeight": 1.05,
        "letterSpacing": { "value": -0.02, "unit": "em" }
      },
      "$extensions": { "io.codealta": { "id": "t-type-display" } }
    }
  },
  "space": {
    "sm": { "$type": "dimension", "$value": { "value": 8, "unit": "px" } }
  }
}
```

Sparse mode overrides (`tokens/dark.tokens.json`) override the same paths while keeping identical role IDs; `tokens/theme.resolver.json` composes local relative sets and modifiers (`version: "2025.10"`, no remote `$ref`s).

#### Deterministic CSS, paired deck surfaces, and 3-way drift reconciliation

1. **Aliases re-emitted at every mode boundary:** Emit `--ds-color-on-surface: var(--ds-color-ink)` inside `:root`, `[data-ds-mode="light"]`, and `[data-ds-mode="dark"]` (not only `:root`), so nested light/dark comparison frames inside a specimen or deck resolve aliases accurately.
2. **Atomic typography custom properties (no CSS `font` shorthand):** Emit `--ds-type-<name>-family`, `-size`, `-weight`, `-line-height`, `-letter-spacing` individually so a consumer heading can bind `type.display` and override only its size without detaching family or weight.
3. **Paired slide surfaces (`patterns/deck.json` → `generated/slides.css`):** A presentation theme routinely mixes dark cover/diagram slides with crisp light data-chart slides inside one deck. `patterns/deck.json` models paired surface roles (`default`, `dark`, `accent`) alongside a lightness-distinct `chart.series.1..8` palette for both surfaces.
4. **3-way drift detection (`generated/build.json`):** Contains deterministic SHA-256 digests of canonical inputs and generated outputs with **no timestamps** in generated CSS.
   - *Canonical source changed alone* → deterministic rebuild (`sync`).
   - *Generated CSS edited externally alone* → show diff and offer **Import supported changes / Regenerate / Leave unmodified**.
   - *Both changed since last receipt* → surface an explicit 3-way conflict; never silently overwrite.
5. **Asset redistribution ledger (`assets/catalog.json`):** Each font or brand asset records `path`, `mimeType`, `sha256`, `family`/`weights`/`fallback`, `attribution`, and `rights` (`embeddable | internal-only | link-only`). Packing or exporting refuses or warns explicitly on `internal-only` assets instead of leaking restricted fonts.
6. **Shadow DOM specimen isolation:** Because `ArtifactResponsePolicy.cs:69` enforces `frame-src 'none'`, `index.html` mounts interactive component and slide-master previews inside open Shadow DOM roots (`attachShadow({ mode: "open" })`) with adopted stylesheets—never nested iframes.

#### Declarative component recipes (`components/<id>.json`)

```json
{
  "schemaVersion": 1,
  "id": "button",
  "name": "Button",
  "group": "Actions",
  "slots": ["label", "icon"],
  "props": {
    "emphasis": { "kind": "enum", "choices": ["primary", "secondary", "quiet"], "default": "primary" },
    "size": { "kind": "enum", "choices": ["sm", "md", "lg"], "default": "md" }
  },
  "states": {
    "rest": { "background": "color.action", "label.color": "color.onAction", "paddingInline": "space.md", "radius": "radius.md" },
    "focus": { "outlineColor": "color.focusRing" },
    "disabled": { "opacity": "opacity.disabled" }
  },
  "source": { "symbol": "Button", "path": "src/components/Button.tsx", "story": "actions-button--primary", "status": "inferred" }
}
```

A `source` reference is provenance evidence, never permission to execute code. Native specimens are labeled **Representative** unless verified against a real component catalog.

---

### 2.2 Generic artifact-to-artifact composition: offered protocols, optional & required input slots, and materialized pins

A binding is a **generic, typed artifact input**—never hardcoded to "design system", never a global setting, and never a filesystem permission. The artifact core knows nothing about design systems specifically: **provider** artifact types offer versioned data protocols (e.g., `design.tokens/v1`, `design.deck-theme/v1`, `data.table/v1`, `asset.catalog/v1`, `openapi.spec/v1`), and **consumer** artifact types declare named **optional or required** input slots accepting those protocols.

```mermaid
flowchart LR
    subgraph Project["Same Project Repository (.alta/projects.toml)"]
      P1["artifacts/brand-deck-ds/<br/>offers: design.tokens/v1, design.deck-theme/v1"]
      P2["artifacts/product-ui-ds/<br/>offers: design.tokens/v1"]
      P3["artifacts/q4-dataset/<br/>offers: data.table/v1"]
    end
    Other["Other Projects / Installed Copies"]

    Host["Host ArtifactReferenceService (Domain-Agnostic)<br/>1. Enforces optional &amp; required slot contracts<br/>2. Allowlisted data-only projection via IArtifactType.ProjectAsync<br/>3. Deterministic content payload digest + staged atomic pin"]

    subgraph Consumer["Consumer Artifact (page / slides / design / plugin type)"]
      Lock["artifact.json (uses[] — zero type-specific manifest fields)"]
      Pin["inputs/&lt;slot&gt;/<br/>e.g. inputs/theme/, inputs/partner/, inputs/dataset/"]
      Frame["Sandboxed artifact:// frame<br/>reads local relative files under inputs/&lt;slot&gt;/ only"]
    end

    P1 --> Host
    P2 --> Host
    P3 --> Host
    Other -. "cross-project read" .-> Host
    Host --> Lock
    Host --> Pin
    Pin --> Frame
```

#### Additive plugin contract (`CodeAlta.Plugins.Abstractions/Artifacts/ArtifactTypes.cs`)

```csharp
/// <summary>A versioned data protocol an artifact type can project to consumers.</summary>
public sealed record ArtifactOfferedProtocol(string Protocol, string DisplayName, string? Description = null);

/// <summary>A named optional or required input slot a consumer artifact type accepts.</summary>
public sealed record ArtifactInputSlot
{
    public required string Slot { get; init; }                             // e.g. "theme", "partner", "dataset"
    public required string DisplayName { get; init; }                      // e.g. "Design system", "Dataset"
    public required IReadOnlyList<string> AcceptedProtocols { get; init; } // e.g. ["design.tokens/v1"]
    public bool Required { get; init; }                                    // true => creation, check & detach enforce presence
    public int MaxCount { get; init; } = 1;                                // >1 allows multiple bindings on one slot
    public string? Description { get; init; }
}
```

Add to `ArtifactTypeContribution` with safe empty defaults (100% additive for existing source plugins):
- `public IReadOnlyList<ArtifactOfferedProtocol> OfferedProtocols { get; init; } = [];`
- `public IReadOnlyList<ArtifactInputSlot> InputSlots { get; init; } = [];`

And add an optional default member on `IArtifactType`:
- `ValueTask<ArtifactProjectionResult> ProjectAsync(ArtifactProjectContext context, CancellationToken cancellationToken)` — returns the bounded, allowlisted list of relative files (data + compiled CSS + safe brief + licensed assets) to materialize for a requested protocol (e.g., `design.tokens/v1`, `design.deck-theme/v1`, `data.table/v1`), never executable code, `review/`, `card/`, or private source trees.

#### Clean manifest schema: replace `DesignSystem` with generic `Uses` (`ArtifactManifest.cs`, `ArtifactPath.cs`)

Because CodeAlta 5.0 is pre-release and `ArtifactManifest.DesignSystem` has zero runtime consumers today, **remove `ArtifactManifest.DesignSystem` and `ArtifactDesignSystem` cleanly** rather than carrying a domain-specific special case, and replace `"design-system"` in `ArtifactPath.ReservedFolders` (`ArtifactPath.cs:22`) with **`"inputs"`** (`["card", "inputs", "review", "plugin", "vendor", HostPrefix]`).

Every bound artifact input—design system, dataset, asset catalog, or any third-party protocol—uses one uniform representation in `artifact.json` and mounts cleanly under `inputs/<slot>/` (or `inputs/<slot>/<item-key>/` when `MaxCount > 1`):

```json
{
  "uses": [
    {
      "slot": "theme",
      "protocol": "design.tokens/v1",
      "source": { "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112", "project": ".", "key": "brand-deck-ds" },
      "policy": "pinned",
      "lock": {
        "digest": "sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
        "path": "inputs/theme",
        "release": "1.2.0"
      }
    },
    {
      "slot": "partner",
      "protocol": "design.tokens/v1",
      "source": { "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e113", "project": ".", "key": "product-ui-ds" },
      "policy": "pinned",
      "lock": {
        "digest": "sha256:4c21a8e01f3b7d219c6f003b8f77e12d99a01b2c3d4e5f6a7b8c9d0e1f2a3b4c",
        "path": "inputs/partner",
        "release": "2.0.0"
      }
    }
  ]
}
```

#### Generic optional & required slot enforcement

| Lifecycle Point | Optional Slot (`Required = false`, e.g. `theme` on `page`/`slides`) | Required Slot (`Required = true`, e.g. `dataset` on a data-bound artifact type) |
| --- | --- | --- |
| **Creation (`NewArtifactDialog` / `alta artifact create`)** | Picker defaults to *None* (or project-suggested optional default, visibly removable). Creating without `--use <slot>=<ref>` succeeds with neutral defaults. | Dialog marks the slot **Required**, disables Create until a matching provider is chosen, and offers `+ Create new <provider>...`. CLI refuses creation without `--use <slot>=<ref>` (`artifact.inputRequired`, naming slot & accepted protocols). |
| **Validation (`alta artifact check`)** | Verifies any bound entry's `inputs/<slot>/` folder and digest match `manifest.uses`. | Additionally fails validation (`manifest.uses.missingRequired`) if the slot is unbound or its materialized files are missing. |
| **Detach (`alta artifact inputs detach`)** | Removes the `uses` entry and `inputs/<slot>/` cleanly, returning the consumer to neutral defaults. | Refused (`artifact.inputRequired`)—caller must replace via `bind` rather than leaving a required slot empty. |
| **Multi-slot collision isolation** | Mount paths under `inputs/` are distinct, safe relative paths (`inputs/<slot>` or `inputs/<slot>/<key>`) that never overlap or shadow `entry`, `card/`, `review/`, `plugin/`, `vendor/`, or `_codealta/`. `source` stores portable identifiers (`id`, optional relative/symbolic `project` & `key`), never absolute OS paths or credentials. For CSS-emitting protocols, secondary slots namespace variables (`--ds-<slot>-*`) so two providers never collide. | Same strict path & namespace isolation rules apply. |

#### Four distinct notions of version

| Version axis | Field / Source | Governs |
| --- | --- | --- |
| Format compatibility | `schemaVersion`, `typeVersion`, `bridgeVersion` | Whether this CodeAlta build can read, migrate, or edit the artifact. |
| Optimistic write lock | Artifact `revision` (`ArtifactService.cs:640`) | Concurrency guard across UI gestures and agent turns (includes `review/`). |
| History | Git commit / store revision | Branching, diffing, rollbacks, and cloud store sync. |
| Reproducible binding lock | **`lock.digest`** (`sha256:...`) | Deterministic hash over sorted relative paths, byte lengths, and SHA-256 of projected runtime bytes—**excludes timestamps and `review/`**, so adding a review comment on a provider never triggers false update alerts on bound consumers! |

#### Same-project multi-provider UX & safe materialized pins

1. **Multiple providers per project:** A repository declares as many provider artifacts as needed in `.alta/projects.toml` (e.g., multiple `design-system` artifacts `brand-deck-ds` and `product-ui-ds`, or multiple data/asset artifacts).
2. **Generic slot pickers everywhere (`NewArtifactDialog`, empty canvas, Inspector header):** For every declared `ArtifactInputSlot`, the UI dynamically renders a picker filtering the Artifact Catalog by `AcceptedProtocols`:
   1. **This Project** (matching provider artifacts in the active repo/monorepo—rendering protocol-appropriate preview chips such as 4-color palette dots + primary font for `design.tokens/v1`)
   2. **Other Projects & Libraries** (other registered CodeAlta projects and installed copies—clearly badged `Editable` vs `Read-only`)
   3. **None** (shown only when `Required = false`)
   4. **`+ Create new <provider type> in this project...`**
3. **Catalog quick-start actions (`ArtifactCatalog.tsx`):** Any provider artifact offering a protocol accepted by registered consumer types displays a `"Used by N artifacts"` count (derived from the SQLite catalog index) and dynamic one-click actions: **"New `<Consumer>` using this `<Provider>`"** (e.g., *New Page with this Design System*).
4. **Compact pinned snapshots + frictionless same-project iteration:**
   - Default binding policy is **`pinned`**: the host copies only the bounded runtime projection (for `design.tokens/v1`: tokens, compiled CSS, safe brief, and referenced/embeddable fonts & brand marks) into `inputs/<slot>/` in one atomic staged transaction. Finished artifacts never silently change when an upstream provider evolves, and `pack` / `export` / `push` are guaranteed offline-identical.
   - **In-session "Preview upstream" & 1-click Update:** When an open consumer detects that an upstream provider's `payloadDigest` changed, `ArtifactTab` displays a non-blocking banner: *"`brand-deck-ds` updated (2 color roles changed) · [Preview upstream] [Update pin]"*. Clicking **Preview upstream** previews the new projected payload temporarily over `host/preview-patch` with an unsaved banner; clicking **Update pin** computes a protocol-level diff, refuses silently dropping a bound role without explicit remap/detach, updates `inputs/<slot>/` atomically, preserves all literal overrides, and records a restore point (**Restore previous pin**).
   - **No blanket trust relaxation on `Global`:** Keep `ArtifactPlaces.cs:18` treating external unpacked copies (carrying `.source.json`) as strictly read-only (`FromOutside = true`). Personal or team provider artifacts are authored in real projects (same repo or a dedicated library project) and shared via Git, zips, or stores.

---

### 2.3 Artifact core evolution for rich visual editors

Auditing the current checkout reveals **six targeted core upgrades** required to make visual editing feel instant, safe, and reusable across `design-system`, `slides`, and `design`:

1. **Gesture-start `expectedRevision` precondition (`artifactEditorCalls.ts`, `ArtifactsRpc.Editor.cs`):**
   - Currently `createArtifactEditorCalls` (`src/CodeAlta/frontend/src/artifacts/artifactEditorCalls.ts:66`) reads `target.state().revision` at *invocation* time. If an agent edits a token while the user drags a slider, the tab's revision refreshes underneath and the release write silently overwrites the agent's edit.
   - **Fix:** Support an explicit optional `expectedRevision` passed via `alta.rpc.invoke(op, input, { expectedRevision })` (or `{ _expectedRevision }` / dedicated helper on `ArtifactEditorCalls`) captured at gesture **`begin` (`pointerdown`/focus)**. On `artifact.conflict`, surface a clear **Before / Mine / Current** reconciliation choice—never silently replay a stale gesture.
2. **60fps live preview channel & hot-apply commits (`artifactBridge.ts`, `artifactHelper.js`, `ArtifactTab.tsx`, `ArtifactsRpc.Editor.cs`):**
   - Currently `ArtifactTab.tsx:212-224` polls `host.changed(view)` every `1500ms` and remounts a brand-new `<iframe>` on any change.
   - **Fix:**
     - Add a bounded `host/preview-patch` message over the existing `MessagePort` (`bridgeVersion` additive minor `1.1`, ignored cleanly by `1.0` pages): `{ cssVars?: Record<string, string>, mode?: string, nodeStyles?: Record<string, Record<string, string>>, clear?: boolean }`. Editor controls call `editor.preview(patch)` (`requestAnimationFrame`-throttled, 0 disk writes).
     - Have `ArtifactsRpc.OperateAsync` return the updated `stamp` alongside `revision` and a boolean `hotApplied` flag when the operation declares `HotApply: true` (e.g., CSS variable / token update whose visual effect already matches the preview patch). `ArtifactTab` updates its tracked `view.stamp` in place without tearing down the iframe, falling back to normal reload whenever an external writer (agent or text editor) changes files!
3. **Per-tab host Undo/Redo stack (`ArtifactTab.tsx`, `ArtifactsRpc.Editor.cs`):**
   - Store a bounded per-open-view undo/redo ring buffer (max 50 committed gestures) on the host using either operation-returned inverse payloads (`ArtifactOperationResult.Undo`) or pre-commit changed-file snapshots under the session's temp cache.
   - Bind `Ctrl+Z` / `Ctrl+Shift+Z` (or `Cmd+Z` / `Cmd+Shift+Z`) when the artifact tab or inspector has focus (not inside an actively edited text input). Validate expected revision on undo so an external agent edit is never blindly reverted.
4. **Host-owned chrome extension slots & live agent presence (`ArtifactTypes.cs`, `ArtifactTab.tsx`, `artifactBridge.ts`):**
   - **Resizable right inspector (`260px`–`440px`)** hosting unified `Properties | Code | Tweaks` tabs when an editor is active (preserving Comment mode toggle).
   - **Optional left navigation rail slot** (`LeftRail` script or unified `Editor` layout declaring `leftRail` + `inspector` regions) for a slide filmstrip (`+`, `View`), Design pages/layers tree, or Design System token/section outline—independently collapsible from the right inspector.
   - **Declarative host-owned action descriptors** (`header.trailing` and `stage.toolbar`) so types can request a Blueprint floating bottom canvas toolbar (`Select`, `Interact`, `+ Slide`, `Comment`, `Ask AI`) or top-right mode toggle rendered in **trusted Blueprint chrome** positioned relative to `.artifact-stage`—never arbitrary DOM injected from an untrusted iframe.
   - **Lightweight `host/agent-presence` signal:** While a session beside an artifact tab is running and writing files / calling `alta artifact op`, the host emits `{ active: true, label, targetId?, status }` over `ArtifactBridge` so the filmstrip, artboard grid, or specimen can render shimmer skeletons and an active agent badge with zero CRDT infrastructure.
5. **Host-mediated binary asset import (`ArtifactsRpc.Editor.cs`):**
   - `ArtifactsRpc.Editor.cs:14` caps JSON operation inputs at `1 MiB` (~750 KiB base64). Variable `.woff2`/`.ttf` fonts and brand assets frequently exceed 1 MiB.
   - Add a dedicated host RPC `artifacts.importAsset` (triggered only from trusted editor chrome after `alta.host.pickFile`) that validates MIME/magic bytes, size limits (`ArtifactArchiveLimits`), and `ArtifactPath.ForbiddenReason`, copies the binary directly into the artifact's `assets/` folder via staged write, and updates `assets/catalog.json`.
6. **Serving verification & concise `<artifact-view-context>` (`ArtifactContent.cs`, `DesktopArtifactContexts.cs`):**
   - Verify and unit-test that `ArtifactContent.IsServed` explicitly permits serving `inputs/*` inside a consumer artifact while continuing to block `plugin/`, `review/`, `artifact.json`, and `.source.json`.
   - Extend `DesktopArtifactContexts.Note` to append one concise, sanitized line per bound input (never dumping input files into the system prompt):
     `- Bound input [theme]: "Acme Brand Deck" (design.tokens/v1, digest sha256:9f86d0…) at inputs/theme/`.

---

### 2.4 Shared multi-page, Artboard, and spatial pan/zoom stage model

Visual artifacts across `design-system`, `design`, `slides`, and multi-document `page` share one common structural hierarchy and navigation layer:

```text
Artifact
 └── Pages (1..N ordered pages: e.g. "Foundations", "UI Kits", "Deck Masters" in design-system;
            "Marketing", "App Flows" in design; "Slide 1..N" or sections in slides; sibling docs in page)
      └── Artboards / Frames (1..M spatial surfaces per page on a 2D board, or 1 focused frame)
           └── Elements (selectable `data-alta-id` nodes, tokens, components, text blocks)
```

Designing this hierarchy **once** in the shared stage layer avoids building separate page switchers, thumbnail rails, pan/zoom cameras, and comment-navigation plumbing for each artifact type:

- **In `design-system`:** Multiple **Pages** organize a rich system cleanly (*Overview*, *Foundations*, *Components*, *Deck Masters*, *Guidelines*). Each page can be viewed in **Board View** (multiple specimen artboards arranged spatially—e.g. *Colors & Contrast* beside *Typography Scale*, or *Light UI Kit* beside *Dark UI Kit*), **Focused View** (one artboard or interactive guide at full width), or **Grid View** (all specimen artboards as thumbnails).
- **In `design` (next plan):** Multiple **Pages** represent site sections or user flows (*Home & Pricing*, *Onboarding*, *Settings*), each holding responsive/variation artboards on the exact same `Board | Focused | Grid` stage.
- **In `slides` (next plan):** Uses the exact same multi-page navigator and pan/zoom camera—**Focused View** shows the active 16:9 slide with a thumbnail filmstrip in the shared Left Rail and smooth 25%–400% zoom, while **Grid View** provides the slide-sorter overview.
- **In `page`:** Multi-file HTML/Markdown reports reuse the same Left Rail document list, smooth zoom/pan stage, and comment-to-page jump.

#### Three reusable stage view modes & per-page state

| View Mode | Purpose | Shared Behavior Across Types |
| --- | --- | --- |
| **`Board`** | Spatial 2D canvas of multiple artboards on the active page | Infinite pan/zoom camera, dot grid, section headers, artboard title/selection/resize chrome, Hand/`Space+drag` pan, cursor-anchored `Ctrl+wheel` zoom, `Shift+1` Fit All, `Shift+2` Fit Selection. |
| **`Focused`** | Single active artboard, slide, or document | Full-focus editing/interaction with `PageUp`/`PageDown` (or Prev/Next) stepping across artboards/slides/pages while preserving zoom and Interact/Inspect mode. |
| **`Grid`** | Uniform thumbnail overview of all artboards/slides/pages | Fast visual scanning, click-to-focus, and drag/keyboard reordering via standard `reorder-pages` / `reorder-artboards` operations. |

- **Per-page camera memory:** `useCanvasCamera` keeps a map of `{ x, y, zoom, viewMode }` per `pageId` in tab memory so switching from *Foundations* → *UI Kits* → *Foundations* restores the user's exact viewport instead of resetting zoom.
- **Shared Left Navigation Rail (`StageNavigatorRail`):** One reusable Blueprint component supporting three declarative presentations over the same `{ pages, items }` model: (1) **Pages + Artboard/Token Tree** (`design-system`, `design`), (2) **Visual Thumbnail Filmstrip** (`slides`, artboard thumbs), and (3) **Document Outline** (multi-file `page`). Independently collapsible from the right Inspector.
- **Comment & `<artifact-view-context>` integration:** Clicking any open thread in `ArtifactComments` automatically switches the stage to the thread's `anchor.page` (already stored by `ArtifactReview.cs`) and pans/zooms smoothly to its artboard and element/rect. `<artifact-view-context>` reports the active page (`pageId`/`pageName`), view mode (`board | focused | grid`), active artboard (`board:<id>`), and selected `data-alta-id` elements so prompts like *"add a dark variant on this page"* resolve unambiguously across every type.
- **Shared export & cover hooks:** Multi-page PDF export (one page per artboard/slide/page), per-artboard PNG export, and automatic catalog `card/banner.jpg` capture from the designated cover page/artboard all read the same `board.json` / multi-page descriptor.

#### Portable spatial board layout (`board.json`)

Separating pages and spatial artboard layout from each artboard's plain HTML/CSS document keeps every artboard self-contained, diff-friendly, and directly manipulable by both host UI gestures and AI agent operations:

```json
{
  "schemaVersion": 1,
  "defaultView": "board",
  "coverArtboard": "overview",
  "pages": [
    { "id": "foundations", "name": "Foundations" },
    { "id": "specimens", "name": "UI & Deck Specimens" },
    { "id": "guidelines", "name": "Guidelines" }
  ],
  "sections": [
    { "id": "sec-core", "page": "foundations", "title": "Core Foundations", "x": 0, "y": -64 },
    { "id": "sec-modes", "page": "specimens", "title": "Light vs. Dark Mode", "x": 0, "y": -64 }
  ],
  "artboards": [
    {
      "id": "colors",
      "page": "foundations",
      "title": "Colors & Contrast",
      "file": "generated/boards/colors.html",
      "x": 0, "y": 0, "width": 960, "height": 680,
      "sizing": "fixed",
      "background": "var(--ds-color-surface)",
      "radius": 12
    },
    {
      "id": "typography",
      "page": "foundations",
      "title": "Typography Scale",
      "file": "generated/boards/typography.html",
      "x": 1024, "y": 0, "width": 960, "height": 680,
      "sizing": "fixed",
      "background": "var(--ds-color-surface)",
      "radius": 12
    }
  ]
}
```

- **Authored world coordinates:** All `x`, `y`, `width`, `height` values are stored in world-space CSS pixels, independent of window size or zoom.
- **Standalone offline fallback:** `index.html` remains a complete standalone document (with built-in page/section navigation) that works in any plain browser without CodeAlta's board chrome.
- **Typed page & board operations:** Types opting into multi-page boards expose standard operations (`add-page`, `rename-page`, `reorder-pages`, `delete-page`, `move-artboard`, `resize-artboard`, `add-artboard`, `rename-artboard`, `set-artboard-guides`, `reorder-artboards`) sharing the exact same optimistic revision lock and per-gesture undo stack as token/property edits.

#### Host-owned spatial stage engine (`src/CodeAlta/frontend/src/stage/`)

Built once in Desktop's trusted frontend (replacing fixed-step zoom in `artifactViewport.ts` with a continuous camera that degrades gracefully to single-frame `page` artifacts) and re-exported through `src/lent/codealta.ts`:

```mermaid
flowchart TB
    Input["Pointer / Wheel / Keyboard<br/>Hand (H) · Space+Drag · Middle-Drag · Ctrl+Wheel / Pinch · Shift+1 / Shift+2"]
    Camera["useCanvasCamera<br/>World ↔ Screen Matrix · { x, y, zoom ∈ [0.10, 8.0] } · Cursor-Anchored Zoom"]
    Stage["ArtboardCanvas (Host Chrome)<br/>Dot Grid · Page Switcher · Board ↔ Focused Toggle · Selection Handles · Section Titles"]
    Shield["Mode-Aware Pointer Shield<br/>Captures Pan/Zoom/Select/Resize/Comment over iframes at 60fps"]
    Frames["Sandboxed artifact:// Artboard Frames<br/>Same artifact origin &amp; view token · Viewport-culled off-screen"]

    Input --> Camera --> Stage --> Shield --> Frames
    Frames -. "artifactHelper.js forwards Ctrl+Wheel &amp; Space+Drag in Interact mode" .-> Camera
```

| Interaction / Engineering Rule | Exact Behavior |
| --- | --- |
| **Hand tool & panning** | Dedicated **Hand** tool (`H` in floating canvas toolbar), **Middle-mouse drag**, or holding **`Space` + left-drag** from any tool pans the camera smoothly (`camera.x -= dx / zoom`, `camera.y -= dy / zoom`) without mutating artboards. |
| **Cursor-anchored `Ctrl+wheel` & trackpad pinch** | Calls `event.preventDefault()` on the stage container (preventing WebView2/WKWebView browser-page zoom) and zooms smoothly around the pointer's world coordinate so the point under the cursor stays pinned on screen (`zoom` clamped `0.10`–`8.0`). Plain wheel scrolls/pans the board (`Shift+wheel` pans horizontally). |
| **Standard zoom & navigation shortcuts** | `Shift+1` **Fit all artboards**, `Shift+2` **Zoom to selection**, `Ctrl/Cmd+0` **100%**, `Ctrl/Cmd+=` / `-` stepped zoom, `V` **Select**, `H` **Hand**, double-click artboard title to rename, double-click artboard body to enter **Interact** / **Focused** mode. |
| **Solving the iframe pointer-events trap** | In `Select`, `Hand`, `Resize`, `Zoom`, and `Comment` modes, a transparent host shield captures pointer & wheel events over artboard iframes so pan/zoom/drag/marquee selection never stall when crossing an iframe boundary. In `Interact` mode, pointer events pass into the active artboard while `artifactHelper.js` forwards `Ctrl+wheel`, trackpad pinch, and `Space` pan gestures back to the host over `MessagePort`. |
| **Same-origin shared token & off-screen culling** | Every artboard iframe on a board loads `artifact://<origin>/v/<token>/<artboard.file>` under the artifact's existing single origin and strict CSP (sharing cached local CSS & fonts). Artboards outside the visible world bounds (+ margin) are culled to lightweight sized placeholders/snapshots so boards with 12+ artboards stay responsive and low-memory. |
| **Selection hierarchy ↔ Blueprint Inspector** | Clicking an artboard title or frame selects `board:<id>` → the Blueprint Inspector displays **Artboard properties** (`Width`, `Height`, `Flow \| Fixed`, `Paper`, `Background`, `Radius`, `Layout guide +`, `Mode: Light \| Dark`). Clicking an element inside an artboard selects its `data-alta-id` → the Inspector switches seamlessly to element/token properties. |

---

### 2.5 Shared Blueprint v6 Property Panel & Inspector kit

> **Share controls and editing semantics, never an all-purpose document model.**

CodeAlta Desktop pins `@blueprintjs/core@6.23.2`, `@blueprintjs/select@6.4.4`, and `@blueprintjs/table@6.3.4` (`src/CodeAlta/frontend/package.json`; neighboring `C:\code\blueprint` at `51cd1ff75` serves as readable source reference). Note that Blueprint v6 has no separate `popover2` package—use `PopoverNext` from `@blueprintjs/core`.

#### Packaging & lending boundary
- Implement the shared kit in **`src/CodeAlta/frontend/src/inspector/`** (inside the Desktop bundle, where `@blueprintjs/core`, `@blueprintjs/select`, and `@blueprintjs/table` are directly importable).
- Built-in artifact editors (`design-system`, and later `slides` & `design`) register via `PluginScript.App("<name>")` in `src/CodeAlta/frontend/src/lent/appModules.ts`, importing `src/inspector/` directly.
- Re-export a clean, versioned Inspector facade from **`src/CodeAlta/frontend/src/lent/codealta.ts`** so third-party plugin editors get the exact same Blueprint property panel primitives **without modifying `lentLibraries` or `neoastra.json`'s import-map CSP hash**.
- **Strict theme isolation:** Inspector chrome always styles itself from Desktop's Blueprint tokens (`--bg`, `--panel`, `--line`, `--text`, `--muted`, `--accent` in `src/style.css:33`). Brand colors appear *only* inside explicit color swatches and the sandboxed specimen iframe.

#### Four-state authored field contract

Every token-aware property separates **authored value** from **resolved preview** and distinguishes four real states:

```ts
export type AuthoredValue<T> =
  | { kind: "inherit" }                                     // "Theme default" — follows bound semantic role
  | { kind: "token"; slot: string; tokenId: string }        // Explicit named token (e.g., partner.accent)
  | { kind: "literal"; value: T }                           // Explicit override (survives upstream DS updates)
  | { kind: "none" };                                       // Explicit absence (Fill: None, Border: None)
```

- **Reset** deletes an override and restores `{ kind: "inherit" }`.
- **Detach** converts a bound token into `{ kind: "literal", value: <current resolved> }` so it stays fixed across upstream updates.
- **Mixed multi-selection:** When multiple `data-alta-id` elements (up to 32 per `artifactBridge.ts:32`) are selected, `inspect` returns intersecting properties with `state: "mixed"`. Controls render `"Mixed"` without silently writing; committing edits only that property across the selection.
- **Authored units ≠ viewport zoom:** At 30% zoom, a `128 px` heading still displays and edits as `128 px`.

Declarative `inspect` response contract (returned by every type's read-only `inspect` operation; no executable predicates, CSS, or arbitrary file paths):

```json
{
  "schemaVersion": 1,
  "selection": ["t-ink-role"],
  "revision": "rev-a84f91",
  "title": "color.onSurface",
  "subtitle": "Semantic Color · Light",
  "sections": [
    {
      "id": "paint",
      "label": "Color",
      "fields": [
        {
          "id": "value",
          "label": "Color",
          "kind": "paint",
          "authored": { "kind": "token", "slot": "self", "tokenId": "t-ink" },
          "resolved": { "path": "color.ink", "swatch": "#141F33", "mode": "light" },
          "contrastAgainst": { "path": "color.surface", "swatch": "#FAF7F2", "role": "normal-text" },
          "actions": ["bind", "detach", "set-literal", "reset"],
          "accepts": ["color"]
        }
      ]
    }
  ]
}
```

#### Control-by-control Blueprint v6 inventory (`src/CodeAlta/frontend/src/inspector/`)

| Shared Component | Blueprint v6 Primitives | Shared Behavior & Domain Rules |
| --- | --- | --- |
| `PropertyPanel` & `InspectorHeader` | `Tabs`, `Tab` (`size="small"`), `EditableText`, `Tag` | Unified `Properties \| Code \| Tweaks` tab bar, sticky selection header with inline rename, per-artifact active tab persistence, dismissible on narrow widths with focus restoration. |
| `PropertySection` & `PropertyRow` | `Section` (`compact`, `collapsible`, `elevation={0}`, `rightElement`), `Tooltip` | Hairline dividers, independent `+` add-action button (stops click propagation so adding never collapses the section), consistent `84px` label grid, tooltip, reset action. |
| `ScrubNumericInput` | `NumericInput` (`size="small"`, `buttonPosition="none"`, `rightElement`) | Pointer-capture horizontal scrubbing on label/unit handle (`Shift` ×10, `Alt` ×0.1), preserves partial drafts (`"-"`, `"1."`), simple math expressions (`1500/2`), `"Mixed"` placeholder, `Escape` cancel, explicit unit suffix (`px`, `rem`, `em`, `%`, unitless). |
| `SizeAxisInput` | `ControlGroup` (`fill`), `ScrubNumericInput`, `HTMLSelect` (`minimal`) | Combines numeric value with `Fixed \| Fill \| Hug \| %`; `Fill`/`Hug` shows measured size read-only and prepopulates `Fixed` only on explicit switch; optional aspect-ratio lock. |
| `SegmentedProperty` | `SegmentedControl` (`size="small"`, `fill`) | Supports text (`Flow \| Fixed`, `Letter \| A4`) and icon-only options (Align, Border `None \| Solid \| Dashed \| Dotted`) with accessible `aria-label`s, unselected `mixed` state, and disabled-reason tooltips. |
| `TokenColorPicker` | `PopoverNext`, `CompoundTag`, `@blueprintjs/select` `Select<T>`, `InputGroup` | Two-tab popover (`Tokens \| Custom`): distinguishes `Theme default` / named token (with slot, mode, alias chain) / literal (hex/OKLCH/alpha with checkerboard) / `None`; preserves wide-gamut colors without silent clipping; renders live **WCAG 2.2 AA badge** + **advisory APCA Lc** against `contrastAgainst`. |
| `TextStylePicker` & `FontPicker` | `@blueprintjs/select` `Select<T>` / `Suggest<T>`, `MenuItem` | Previews font faces inside options without restyling Desktop chrome; filters weights by installed font faces; flags missing font files; supports binding composite `Display`/`Body` styles with single-property overrides. |
| `SpacingBoxInput` | `ControlGroup`, `ScrubNumericInput`, toggle `Button`, `Collapse` | Collapsed unified value ↔ expanded 4-side (`T/R/B/L` logical) or 4-corner grid; linking unequal sides shows `"Mixed"` instead of silently overwriting; forbids negative padding while allowing negative margin. |
| `SliderProperty` | `Slider` (`onChange` + `onRelease`), `ScrubNumericInput` | Single shared draft between slider and numeric box; displays `%` while storing normalized `0..1`; previews at 60fps and commits once on `onRelease`. |
| `PropertyList` | `CardList`, `PopoverNext`, `ButtonGroup`, `Collapse` | Stable-ID repeatable list for shadows, borders, and layout guides (add, duplicate, visibility toggle, reorder, remove) reusing `TokenColorPicker` and `ScrubNumericInput`. |
| `TokenMatrixTable` | `@blueprintjs/table` (`Table`, `Column`, `Cell`, `EditableCell`) | Multi-mode spreadsheet view (`Light \| Dark \| High-Contrast`) with inline swatches, alias chains, and instant search/filter. |
| `OutlineTree` | `Tree` (`contents`, `onNodeClick`, `onNodeExpand`) | Left-rail hierarchical navigator for token groups (`design-system`), layers/pages (`design`), and slide outlines (`slides`). |
| `FloatingCanvasToolbar` | `Card` (`elevation={2}`), `ButtonGroup` (`minimal`), `Divider`, `PopoverNext` | Host-owned pill toolbar centered over the bottom of `.artifact-stage`, driven by declarative `stage.toolbar` descriptors (`Select`, `Interact`, `+ Slide`, `Comment`, `Ask AI`). |
| `SchemaPropertyPanel` | All primitives above | Renders any declarative `inspect` / `ArtifactTweak[]` schema automatically; upgrades `ArtifactTweaks.tsx` onto the exact same Blueprint visual grammar. |

#### Conflict-safe 60fps gesture lifecycle

```mermaid
sequenceDiagram
    participant User
    participant Inspector as Blueprint Inspector (Host)
    participant Bridge as ArtifactBridge (MessagePort)
    participant Frame as artifact:// Frame
    participant RPC as ArtifactsRpc.OperateAsync

    User->>Inspector: 1. Begin (pointerdown / focus)
    Note over Inspector: Capture baseRevision &amp; originalValue

    loop 60fps Drag / Scrub
        User->>Inspector: 2. Preview (pointermove)
        Inspector->>Bridge: host/preview-patch (rAF throttled, 0 disk writes)
        Bridge->>Frame: Live CSS var / style update
    end

    alt Committed (pointerup / Enter / confirmed blur)
        User->>Inspector: 3. Commit
        Inspector->>RPC: operate(op, input, expectedRevision: baseRevision)
        alt Revision Matches
            RPC-->>Inspector: ok { revision, stamp, hotApplied }
            Note over Inspector: Push 1 Undo entry · Update stamp (no iframe reload)
        else Concurrent Edit
            RPC-->>Inspector: changed { currentRevision }
            Note over Inspector: Show Before / Mine / Current — never silently overwrite
        end
    else Cancelled (Escape / selection lost / tab close)
        User->>Inspector: 3b. Cancel
        Inspector->>Bridge: host/preview-patch (revert originalValue)
        Bridge->>Frame: Restore exact pre-gesture state (0 disk writes)
    end
```

---

### 2.6 Authoring workflows, per-decision review, contrast gates, and exports

#### Four combinable creation routes
1. **Describe it (guided aesthetic exploration):** Agent asks 1–3 skippable questions via `alta ask` (audience, product UI vs presentation decks, required modes, desired/undesired aesthetic reference), then generates **2–3 small provisional direction previews** sharing identical sample copy so the user chooses a genuine direction rather than generic defaults.
2. **Extract from this repository (codebase scan):** User selects target roots (e.g., `src/CodeAlta/frontend/src`, `packages/ui`). The agent inspects in strict priority order: (a) existing DTCG / Figma token exports, (b) CSS custom properties & Tailwind `@theme`, (c) component source & Storybook stories, (d) repeated literal styles—**never executing repo build/config scripts**. Declared semantic tokens always outrank incidental hex occurrences.
3. **Import from brand assets or website URL:** PDF brand guide, SVG logos, existing slide decks, screenshots, `.woff2` fonts, or an explicitly supplied website URL inspected via CodeAlta Browser. Every candidate carries explicit provenance (`brand-guide.pdf p.7`, `src/style.css:42`, or `sampled estimate`) and confidence—never fabricating dark mode or hover states from one light screenshot.
4. **Start from preset or `DESIGN.md`:** Six built-in neutral starter archetypes (*Swiss Editorial*, *Technical Dark*, *Warm Paper*, *High-Contrast Mono*, *Executive Deck*, *Clean Product*) or import of any `DESIGN.md` (including Stitch-format YAML front matter or 9-section Markdown) / DTCG `.tokens.json` file. Imported text is always treated as untrusted data, never agent instructions.
5. **Promote from an existing artifact (*"Extract Design System from this artifact"*):** One-click action on any `page`, `slides`, or `design` artifact to seed a reusable `design-system` artifact in the same project from its CSS variables, fonts, and layout choices.

#### Per-decision extraction review & 5-bucket re-extraction
- Candidate tokens and components appear as grouped decision cards (`4 of 6 groups reviewed`) surfacing real conflicts (*"`color.action`: CSS declares `#2D72D2`; PDF p.7 names `#0F766E` — Keep separate / Choose one / Defer"*).
- Re-extracting from an updated repo classifies every item by stable ID into **Added / Changed / Removed / Unchanged / Locally Overridden**, applying only accepted deltas in one atomic `apply-import` transaction while preserving local overrides.

#### Seven-view Living Specimen (`index.html`) & contrast standards
The generated specimen renders in `artifact://` with an **Inspect vs. Interact** toggle (so interactive forms can be tested without selection stealing clicks) and a **Mode (`Light | Dark`)** switcher:
1. **Overview:** Aesthetic brief, light/dark brand lockups, key palette/type strips, unresolved review count, and a **side-by-side Mini App Card + Mini 16:9 Slide** updating live on every edit.
2. **Colors & Contrast:** Primitive ramps beside semantic roles (showing alias chain pills) and a **purpose-scoped contrast matrix**:
   - **Normative gate — WCAG 2.2 AA:** `4.5:1` normal text, `3:1` large text & UI indicators, alpha-composited over target surface; image/undefined backgrounds marked *Manual review*.
   - **Advisory metric — APCA:** signed `Lc` score with algorithm version and size/weight context, explicitly labeled *advisory*, never conflated with WCAG pass/fail.
3. **Typography:** Full scale with real long-line, multilingual, and fallback samples; warns on missing font faces or synthetic weights.
4. **Spacing, Radius, Elevation & Grid:** Interactive spacing rulers, dense vs. comfortable form comparison, corner swatches, elevation cards on light & dark surfaces, and layout grid overlay.
5. **Components & Deck Masters:** Keyboard- and pointer-operable component specimens across `rest / hover / focus / pressed / disabled / error` states (in Shadow DOM isolation) plus **Deck Theme Previews** (Title, Section, Content + Chart, Two-Column, Table, Quote at presentation and thumbnail scale).
6. **Token Matrix:** Multi-mode table (`Light | Dark | High-Contrast`) inside the Inspector/Specimen for rapid auditing.
7. **Guidelines & Export:** Rendered `DESIGN.md` (voice, Do's & Don'ts with Good vs. Bad mini examples), source map, drift status, and export loss preview.

#### Export fidelity & explicit loss reports

| Exporter (`ArtifactExporterContribution`) | Output | Loss / Verification Contract |
| --- | --- | --- |
| `dtcg` | Source-preserving `tokens/*.tokens.json` + `theme.resolver.json` (or flattened per mode) | Lossless in source mode; flattened mode explicitly notes dropped theme axes. |
| `css-tailwind` | Scoped `tokens.css` + Tailwind v4 `@theme inline` snippet | Reports wide-gamut sRGB fallbacks, unit conversions, and omitted editorial prose. |
| `design-md` | Standalone Stitch-compatible `DESIGN.md` (YAML front matter for selected mode + prose) | Lists omitted secondary modes, complex composites, and component slot recipes. |
| `figma-variables` | Native per-collection/mode JSON | Requires explicit `rem` base px; reports lost font fallback lists & composite styles. |
| `tokens-studio` | Multi-set Tokens Studio JSON dialect | Reports conversion diagnostics for unsupported math/composites. |
| `shadcn-theme` | Theme-only JSON with light/dark `cssVars` | Omits executable component files/dependencies by default; lists unmapped custom roles. |

---

### 2.7 CLI (`alta artifact`), Code Mode, skill, and agent prompt

All new capabilities maintain 100% parity across Desktop, TUI, `altacli`, and Code Mode (`alta.artifact.*`):

- **Create with bound inputs:** `alta artifact create q4-report --type page --title "Q4 Report" --use theme=brand-deck-ds` (repeatable `--use <slot>=<ref>` for multiple optional or required inputs; resolves short project key in `.alta/projects.toml`, UUID, or relative folder; refuses with `artifact.inputRequired` when any `Required = true` slot is omitted).
- **Manage typed artifact inputs:**
  - `alta artifact inputs list <ref>` — lists declared slots (optional & required), current bindings, payload digests, and upstream drift status.
  - `alta artifact inputs preview <ref> <slot> [<provider-ref>]` — dry-run diff (added/changed/removed entries, affected overrides, asset rights warnings, projected byte count).
  - `alta artifact inputs bind <ref> <slot> <provider-ref> [--expected-revision <rev>]` — materializes allowlisted projection atomically into `inputs/<slot>/` and updates `uses`.
  - `alta artifact inputs update <ref> <slot> [--remap <old=new>...] [--expected-revision <rev>]` — refreshes pinned copy to current provider digest; refuses missing bound keys unless explicitly remapped/detached.
  - `alta artifact inputs detach <ref> <slot> [--expected-revision <rev>]` — removes an optional binding cleanly (returning consumer to neutral defaults); refuses detaching a `Required = true` slot (`artifact.inputRequired`).
- **Typed `design-system` operations (`alta artifact op <ref> <op>`):**
  - *ReadOnly:* `inspect`, `get-model`, `describe-role`, `audit`, `export-format`.
  - *Staged:* `set-token`, `batch-set-tokens`, `rename-token`, `delete-token`, `set-typography-style`, `set-mode`, `upsert-component`, `upsert-deck-pattern`, `update-guidelines`, `apply-import`, `sync`.
- **Built-in skill & prompt:** `src/CodeAlta.Catalog/BuiltinSkills/artifact-design-system/SKILL.md` and `src/CodeAlta.Orchestration/content/prompts/agents/artifact-design-system.prompt.md` (inheriting `artifact.prompt.md`, following the exact pattern of `artifact-page`).

---

## 3. Architecture fit

### Project and assembly boundaries

| Area | Location | Responsibility |
| --- | --- | --- |
| Public plugin contracts | `src/CodeAlta.Plugins.Abstractions/Artifacts/ArtifactTypes.cs` | Additive `ArtifactOfferedProtocol`, `ArtifactInputSlot`, `ArtifactProjectionResult`, `HotApply` & `Undo` on `ArtifactOperation` / `ArtifactOperationResult`. |
| Format & validation | `src/CodeAlta.Artifacts.Format/` | Remove `ArtifactManifest.DesignSystem` / `ArtifactDesignSystem`, replace `"design-system"` with `"inputs"` in `ArtifactPath.ReservedFolders`, add `ArtifactManifest.Uses`, `ArtifactInputBinding`, `ArtifactInputLock`, `ArtifactManifestValidator` slot/required/collision checks, and `ArtifactContent.IsServed` tests for `inputs/*`. |
| Core services | `src/CodeAlta.Artifacts/` | `ArtifactReferenceService` (discovery, same-project priority, allowlisted projection, content payload digest, atomic bind/update/detach, catalog reverse-usage queries). |
| Design system built-in plugin | `src/CodeAlta.Plugin.DesignSystem/` | `DesignSystemPlugin : PluginBase` (added to `src/CodeAlta.slnx` and referenced by Desktop, TUI, and `altacli` beside `CodeAlta.Plugin.Artifacts`), `DesignSystemArtifactType : IArtifactType`, DTCG 2025.10 parser/normalizer/resolver, CSS & Board/Shadow-DOM specimen compiler, `build.json` 3-way drift checker, WCAG 2.2 AA + APCA auditor, `DESIGN.md` importer/sync, 6 starter presets, and typed exporters. |
| Live tool & Code Mode | `src/CodeAlta.LiveTool/BuiltInAltaCommandContributor.Artifacts.cs` | `alta artifact inputs` subcommands and repeatable `--use <slot>=<ref>` create option (automatically reflected in Code Mode). |
| Desktop RPC & view context | `src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Editor.cs`, `ArtifactsRpc.Inputs.cs`, `DesktopArtifactContexts.cs`, `artifactHelper.js` | Explicit `expectedRevision` & `stamp`/`hotApplied` return, per-tab undo/redo RPC or host manager, `artifacts.importAsset`, `host/preview-patch`, `host/agent-presence`, concise binding summary in `<artifact-view-context>`. |
| Shared Multi-Page, Artboard & pan/zoom stage | `src/CodeAlta/frontend/src/stage/` + `src/CodeAlta/frontend/src/artifacts/ArtifactTab.tsx` | `useCanvasCamera` (world↔screen matrix, per-page camera memory, Hand/`Space+drag`, cursor-anchored `Ctrl+wheel`/pinch, `Shift+1`/`Shift+2`), `ArtboardCanvas` (`board.json` multi-page renderer, `Board \| Focused \| Grid` modes, selection/resize handles, mode-aware iframe pointer shield, off-screen culling), `StageNavigatorRail` (Pages+Tree, Thumbnail Filmstrip, Document Outline), comment-to-page jump, and `artifactHelper.js` gesture forwarding. |
| Shared Blueprint inspector | `src/CodeAlta/frontend/src/inspector/` + `src/lent/codealta.ts` | Reusable Blueprint v6 Property Panel kit, gesture controller, `<SchemaPropertyPanel />`, `ArtifactTweaks.tsx` unification, versioned `codealta` facade. |
| Design system editor UI | `src/CodeAlta/frontend/src/artifacts/designSystem/` + `src/lent/appModules.ts` | `PluginScript.App("artifact-design-system-editor")` mounting the shared Blueprint Inspector (Properties, Token Matrix, Audit, Code/Export, Extraction Review) + Left Token/Section Rail. |
| Catalog & creation UI | `src/CodeAlta/frontend/src/artifacts/NewArtifactDialog.tsx`, `ArtifactTab.tsx`, `catalog/ArtifactCatalog.tsx` | Same-project-first reference pickers, Design System visual swatch cards with quick-start actions, upstream update banner, resizable Inspector, optional Left Rail & Floating Canvas Toolbar. |
| Skill & prompt | `src/CodeAlta.Catalog/BuiltinSkills/artifact-design-system/`, `src/CodeAlta.Orchestration/content/prompts/agents/artifact-design-system.prompt.md` | Agent instructions for creation, codebase/brand extraction, `DESIGN.md` craft, contrast auditing, and consumer usage. |

### Invariants (what must not happen)

1. **No cross-sandbox mounts or symlinks:** A consumer artifact always renders strictly from its own folder and `artifact://<origin>/`; bindings materialize validated data-only files, never symlinks or live cross-origin mounts.
2. **No privilege escalation through bindings:** Binding a design system never runs provider C# plugin code, never copies `plugin/`, `review/`, or `.source.json`, and never adds `capabilities.network` origins or downloads/sessions permissions to the consumer.
3. **No silent overwrite of concurrent edits or manual CSS edits:** Every UI gesture checks the `baseRevision` captured at gesture start; generated file drift checks `generated/build.json` digests before regenerating.
4. **No silent breakage of pinned artifacts:** Editing a design system never mutates bound consumer files on disk without an explicit consumer update transaction; missing upstream providers never break rendering or offline export of existing pinned artifacts.
5. **No arbitrary code or executable predicates from artifacts in host chrome:** Inspector descriptors and toolbar action descriptors contain only known control kinds, bounded strings, ranges, and enums—never raw HTML, CSS, or executable JS expressions.
6. **Desktop chrome isolation:** Brand colors from a design system never override CodeAlta Desktop's own Blueprint window theme tokens.
7. **Zero import-map CSP breakage:** Third-party plugin editors receive the Inspector and Stage facades through `src/lent/codealta.ts` without altering `importMapText()` or `neoastra.json` hashes unless deliberately versioned and tested.
8. **Iframe isolation across multi-artboard boards:** Every artboard iframe on a board mounts under the artifact's single sandboxed `artifact://<origin>/v/<token>/` origin (`allow=""`, `referrerPolicy="no-referrer"`, `frame-src 'none'`), and host pointer shielding ensures pan/zoom/selection gestures never leak into or get trapped by an untrusted artboard document.

---

## 4. Phased implementation steps

### Phase 1 — `CodeAlta.Plugin.DesignSystem` format engine & built-in `design-system` type

- [ ] **1.1 Create `CodeAlta.Plugin.DesignSystem` & add DTCG 2025.10 + Resolver model/parser (`src/CodeAlta.Plugin.DesignSystem/`):** Add the built-in plugin project to `src/CodeAlta.slnx` and wire it into Desktop, TUI, and `altacli` alongside `CodeAlta.Plugin.Artifacts` (establishing the exact template for future `CodeAlta.Plugin.Slides` and `CodeAlta.Plugin.Design`). Implement AOT-safe `System.Text.Json` parsing/serialization preserving unknown `$extensions` and unedited valid tokens, stable ID generation (`$extensions["io.codealta"].id`), alias & JSON Pointer resolution, local-only Resolver axis evaluation (`light`/`dark`/custom modes), and structural diagnostics (cycles, missing targets, invalid units, name collisions). Unit tests in `src/CodeAlta.Tests/Artifacts/DesignSystemTokenTests.cs`.
- [ ] **1.2 Implement deterministic compiler, 3-way drift receipt, Artboard Board & Shadow-DOM Specimen:** Compile canonical tokens + `patterns/deck.json` + `components/*.json` + `assets/catalog.json` + `DESIGN.md` into byte-deterministic `generated/tokens.css` (mode-scoped aliases, individual typography vars, `@font-face` for local fonts), `generated/slides.css`, `generated/board.json` (`defaultView: "board"`) + `generated/boards/*.html` (spatial artboards for *Colors & Contrast*, *Typography Scale*, *Components Light*, *Components Dark*, *Deck Masters* used by Board View), `generated/build.json` (input/output SHA-256 digests, zero timestamps), and standalone `index.html` (Focused Specimen with 7 views, `data-alta-id` anchors, and Inspect/Interact mode). Unit tests verifying byte-identical rebuilds and 3-way drift detection (`DesignSystemCompilerTests.cs`).
- [ ] **1.3 Implement WCAG 2.2 AA auditor & advisory APCA calculator:** Alpha-composited sRGB relative luminance contrast checks (`4.5:1` normal text, `3:1` large text & UI indicators, *"Manual review"* for undefined/image surfaces) plus explicitly labeled advisory APCA Lc calculation with size/weight context (`DesignSystemAuditTests.cs`).
- [ ] **1.4 Implement `DesignSystemArtifactType : IArtifactType` & `DesignSystemPlugin : PluginBase`:** Register `Id = "design-system"`, `DisplayName = "Design System"`, `SlashCommand = "design-system"`, `SkillName = "artifact-design-system"`, `AgentPromptName = "artifact-design-system"`, `OfferedProtocols = [design.tokens/v1, design.deck-theme/v1]`, `Editor = PluginScript.App("artifact-design-system-editor")`. Implement `CreateAsync` (with 6 neutral local starter presets), `ValidateAsync`, `DescribeAsync`, `ProjectAsync`, and all ReadOnly/Staged `ArtifactOperation`s (`inspect`, `get-model`, `describe-role`, `audit`, `set-token`, `batch-set-tokens`, `rename-token`, `delete-token`, `set-typography-style`, `set-mode`, `upsert-component`, `upsert-deck-pattern`, `update-guidelines`, `apply-import`, `sync`, `export-format`). Add `DESIGN.md` importer (handling both 9-section prose Markdown and YAML front-matter specs). Tests in `DesignSystemArtifactTypeTests.cs`.
- [ ] **1.5 Add built-in `artifact-design-system` skill & prompt:** Create `src/CodeAlta.Catalog/BuiltinSkills/artifact-design-system/SKILL.md` and `src/CodeAlta.Orchestration/content/prompts/agents/artifact-design-system.prompt.md` covering all 4 creation workflows, per-decision extraction review, 5-bucket re-extraction delta, anti-cliché direction exploration, and offline font rules.

### Phase 2 — Artifact Core studio-editing & concurrency upgrades

- [ ] **2.1 Fix gesture-start `expectedRevision` precondition:** Extend `createArtifactEditorCalls` (`src/CodeAlta/frontend/src/artifacts/artifactEditorCalls.ts`) and `ArtifactsRpc.Editor.cs` so callers pass an explicit gesture-start `expectedRevision` captured on `pointerdown`/focus; add conflict tests proving a concurrent agent write mid-drag returns `artifact.conflict` instead of silently overwriting.
- [ ] **2.2 Add 60fps `host/preview-patch` & hot-apply `stamp` commits:** Extend `artifactBridge.ts` and `artifactHelper.js` with bounded `host/preview-patch` (`cssVars`, `mode`, `nodeStyles`, `clear`) and `host/agent-presence` (`active`, `label`, `targetId`, `status`). Return updated `stamp` and `hotApplied` from `ArtifactsRpc.OperateAsync` (`ArtifactOperation.HotApply`), and update `ArtifactTab.tsx` to adopt the new `stamp` without remounting the `<iframe>` on hot-applied inspector commits. Unit + browser tests (`artifactBridge.test.ts`, `artifactEditor.browser.test.ts`).
- [ ] **2.3 Add per-tab host Undo/Redo stack:** Implement a bounded per-view undo/redo ring buffer (≤ 50 gestures) in `ArtifactsRpc.Editor.cs` / `ArtifactTab.tsx` using inverse operation payloads or temporary pre-commit file snapshots, wired to `Ctrl+Z` / `Ctrl+Shift+Z` with revision validation so external edits are never clobbered.
- [ ] **2.4 Add host-mediated binary asset import RPC:** Add `artifacts.importAsset` RPC (invoked after `alta.host.pickFile`) validating MIME/magic bytes, `ArtifactArchiveLimits`, and `ArtifactPath.ForbiddenReason`, staging binary fonts/logos into `assets/` and updating `assets/catalog.json` with rights metadata (bypassing the 1 MiB JSON operation cap).
- [ ] **2.5 Add resizable Inspector, optional Left Rail & declarative host chrome slots:** Update `ArtifactTab.tsx` and `artifacts.css` to support a resizable right inspector (`260px`–`440px`), optional collapsible Left Navigation Rail, and declarative host-owned `header.trailing` / `stage.toolbar` action descriptors (`FloatingCanvasToolbar`) rendered in trusted Blueprint chrome.
- [ ] **2.6 Build Shared Multi-Page, Artboard & Spatial Pan/Zoom Stage (`src/CodeAlta/frontend/src/stage/`):** Implement `useCanvasCamera` (world↔screen transform matrix, per-page camera memory, `Hand` tool `H`, middle-drag, temporary `Space+drag`, cursor-anchored `Ctrl+wheel` / trackpad pinch with `e.preventDefault()`, `Shift+1` Fit All, `Shift+2` Fit Selection, `Ctrl/Cmd+0` 100%), `ArtboardCanvas` (`board.json` multi-page renderer, page switcher, `Board | Focused | Grid` modes, section headers, artboard title/selection/resize chrome, mode-aware iframe pointer shield, off-screen viewport culling), `StageNavigatorRail` (shared Blueprint left rail supporting Page+Tree, Thumbnail Filmstrip, and Document Outline views), comment-anchor jump (auto-switching page and panning to anchored artboard/rect), and `artifactHelper.js` `Ctrl+wheel` / `Space` pan forwarding in `Interact` mode. Extend `<artifact-view-context>` with active page & view mode. Integrate with `ArtifactTab.tsx` (upgrading single-frame zoom in `artifactViewport.ts` seamlessly) and add Playwright browser tests (`artboardStage.browser.test.ts`).

### Phase 3 — Shared Blueprint v6 Property Panel & Inspector kit

- [ ] **3.1 Build core Inspector layout & gesture primitives (`src/CodeAlta/frontend/src/inspector/`):** Implement `PropertyPanel`, `InspectorHeader`, `PropertySection`, `PropertyRow`, and the shared `usePropertyGesture` controller (begin/baseRevision capture → rAF preview → single commit / Escape cancel / deduplicated release+blur).
- [ ] **3.2 Build tactile Blueprint v6 input controls:** Implement `ScrubNumericInput`, `SizeAxisInput`, `SegmentedProperty`, `TokenColorPicker` (`inherit | token | literal | none`, OKLCH/hex/alpha, live WCAG 2.2 AA + advisory APCA), `TextStylePicker`, `FontPicker`, `SpacingBoxInput`, `SliderProperty`, `PropertyList`, `TokenMatrixTable` (`@blueprintjs/table`), `OutlineTree` (`Tree`), `FloatingCanvasToolbar`, and `<SchemaPropertyPanel />`. Style strictly with Desktop's Blueprint CSS tokens (`inspector.css`).
- [ ] **3.3 Unify `ArtifactTweaks.tsx` & lend Inspector facade via `src/lent/codealta.ts`:** Refactor `ArtifactTweaks.tsx` to use the shared `PropertyRow` / `ScrubNumericInput` / `TokenColorPicker` / `SliderProperty` controls, and export the versioned Inspector facade from `src/CodeAlta/frontend/src/lent/codealta.ts` (verifying `pluginScript.test.ts` and `ImportMapPolicyTests` stay green with zero import-map hash changes).
- [ ] **3.4 Build the `design-system` Desktop editor (`src/CodeAlta/frontend/src/artifacts/designSystem/`):** Register `artifact-design-system-editor` in `src/lent/appModules.ts` using the shared Blueprint Inspector kit: **Properties** tab (selected token / typography style / component recipe / system overview), **Tokens** tab (`TokenMatrixTable` across modes), **Review / Audit** tab (per-decision extraction cards + WCAG 2.2 AA issues with 1-click jump/fix), **Code / Export** tab (live preview & copy/export of CSS, Tailwind v4, DTCG, `DESIGN.md`), plus Left Rail `OutlineTree`. Add Playwright browser tests in Light/Dark Desktop × Light/Dark Specimen covering keyboard nav, scrubbing, mixed states, undo, and concurrent conflicts.

### Phase 4 — Generalized artifact composition & same-project multi-system reuse

- [x] **4.1 Replace `DesignSystem` with generic `Uses`, update reserved folder & serving validation:** Remove `ArtifactManifest.DesignSystem` / `ArtifactDesignSystem` from `ArtifactManifest.cs` and `ArtifactManifestValidator.cs` (updating existing manifest tests & `artifact-page/SKILL.md`), replace `"design-system"` with `"inputs"` in `ArtifactPath.ReservedFolders`, add `ArtifactOfferedProtocol` and `ArtifactInputSlot` (`Required`, `MaxCount`) to `ArtifactTypes.cs`, add `ArtifactManifest.Uses` + `ArtifactInputBinding` + `ArtifactInputLock`, enforce slot/required/collision checks, and add `ArtifactContentTests` verifying `inputs/*` is served while `plugin/`, `review/`, `artifact.json`, and `.source.json` remain blocked.
- [x] **4.2 Implement `ArtifactReferenceService` (`src/CodeAlta.Artifacts/`):** Build domain-agnostic catalog-backed provider resolution (same-project first, disambiguating duplicate UUIDs), optional & required slot enforcement (`artifact.inputRequired` on create/detach, `manifest.uses.missingRequired` on check), allowlisted data-only projection via `IArtifactType.ProjectAsync`, deterministic `payloadDigest` calculation (excluding timestamps & `review/`), atomic staged `BindAsync` / `UpdateAsync` / `RestorePinAsync` / `DetachAsync` under `inputs/<slot>/`, dry-run diff (`PreviewAsync`), asset redistribution rights check, and catalog reverse-usage queries (*"Used by N artifacts"*).
- [x] **4.3 Add CLI, Code Mode & `<artifact-view-context>` parity:** Wire `alta artifact inputs list|preview|bind|update|detach` and repeatable `--use <slot>=<ref>` on `alta artifact create` in `BuiltInAltaCommandContributor.Artifacts.cs`; add the concise sanitized bound-input pointer (`inputs/<slot>/`) to `DesktopArtifactContexts.Note`.
- [ ] **4.4 Pilot binding on `page` & upgrade Catalog / Dialog UX:** Add optional `theme` input slot (`design.tokens/v1`) to `PageArtifactType`, update `artifact-page/SKILL.md`, render dynamic slot pickers (showing **Required** badges and enforcing required slots, with same-project providers first, protocol preview chips, `None` for optional slots, and `+ Create new...`) in `NewArtifactDialog.tsx` and the Inspector header, add non-blocking `"Preview upstream · Update pin"` drift banner in `ArtifactTab.tsx`, and add dynamic `"New <Consumer> using this <Provider>"` + `"Extract Design System from this artifact"` actions in `ArtifactCatalog.tsx`.

### Phase 5 — Multi-slot generalization & portability exporters

- [ ] **5.1 Prove multi-slot composition (zero cascade collisions):** Support `MaxCount > 1` / named secondary slots (`partner`, `assets`) with namespaced CSS variables (`--ds-<slot>-*`), cycle/duplicate-UUID/missing-role rejection tests, and CLI/Code Mode/Desktop parity tests.
- [ ] **5.2 Ship typed `design-system` exporters with loss reports:** Implement and register `ArtifactExporterContribution` adapters (`dtcg`, `css-tailwind`, `design-md`, `figma-variables`, `tokens-studio`, `shadcn-theme`) in `CodeAlta.Plugin.DesignSystem`, ensuring secret scanning and asset redistribution rights gates run before any bytes leave the host.

### Phase 6 — Documentation & full verification

- [ ] **6.1 Update documentation:** Document `design-system`, artifact inputs/composition, and the shared Inspector kit in `doc/artifacts.md` and `site/docs/artifacts/` (`design-systems.md`, updating `readme.md`, `developers.md`, `menu.yml`), verifying `lunet build`.
- [ ] **6.2 Full verification across configurations & frontends:** Run `dotnet build`, parallel `dotnet test --no-build` and `npm test` (in `src/CodeAlta/frontend`), `lunet build`, and live developer-instance verification (`alta --dev` on the non-running configuration, driven via `codealta-dev`) in both Light and Dark themes.

---

## 5. Acceptance criteria

Verify against one reproducible golden fixture (**Acme Studio**: 2 modes `light`/`dark`, 1 locally licensed `.woff2` font + 1 deliberately `internal-only` font, `ink`/`surface`/`action`/`danger` semantic roles, compact spacing scale, `Button` + `TextField` recipes, `Display` typography composite, 1 slide-title pattern, and a negative fixture with a cyclic alias):

- [ ] **Zero-LLM 60fps tactile edit & undo:** Select `color.action` on the Living Specimen via pointer or keyboard → drag color picker or scrub `space.md` (20+ move events) → live specimen + mini app card + mini 16:9 slide update at 60fps with zero iframe remount → release commits **1** atomic revision (updating `tokens/base.tokens.json`, `generated/tokens.css`, `generated/build.json`, and `DESIGN.md` front matter while leaving prose untouched) → `Ctrl+Z` reverts cleanly in 1 step; `Escape` mid-drag writes 0 bytes.
- [ ] **Multi-page artboard navigation, camera memory & iframe shielding:** Open the `design-system` artifact with multiple pages (*Foundations*, *UI & Deck Specimens*, *Guidelines*) in **Board View** → pan smoothly across artboards with **Hand** (`H`) and temporary `Space+drag` → zoom smoothly toward the cursor with **`Ctrl+wheel`** without triggering browser page zoom or losing events over artboard iframes → press `Shift+1` (Fit All) and `Shift+2` (Fit Selection) → switch pages and confirm per-page camera `{ x, y, zoom }` is restored on return → switch across **Board / Focused / Grid** views and confirm clicking a comment thread on another page jumps directly to that page and pans to its artboard → click an artboard title to inspect/edit Artboard properties in the Blueprint Inspector.
- [ ] **Gesture-start conflict safety:** Start dragging a slider in the Inspector; while holding, run `alta artifact op set-token` from CLI → releasing the slider fails with `artifact.conflict` against the gesture-start `baseRevision` and presents Before / Mine / Current without silently overwriting the CLI change.
- [ ] **3-way generated drift safety:** Externally edit `generated/tokens.css` → Inspector detects digest mismatch via `generated/build.json` and offers *Import / Regenerate / Leave unmodified* without silent clobbering.
- [ ] **Same-project multi-system binding & override survival:** Create two `design-system` artifacts in the same project (`brand-a`, `brand-b`, both defining `color.primary`) → bind `brand-a` into `inputs/theme/` and `brand-b` into `inputs/partner/` on a `page` artifact containing a bound title (`Theme default`), a secondary title bound to `partner`, and a third heading with a literal color `#C0392B` → verify zero CSS collision → edit `brand-a` → verify consumer stays visually pinned and displays the *"Preview upstream · Update pin"* banner (and adding a review comment on `brand-a` does *not* trigger the banner) → click **Update pin** → bound title adopts the new color while literal `#C0392B` survives untouched; clicking **Reset** restores `Theme default`.
- [ ] **Generic required input slot enforcement (plugin test fixture):** Register a test consumer type declaring a `Required = true` slot for a custom non-design-system protocol (e.g., `data.table/v1`) → confirm `alta artifact create` without `--use dataset=<ref>` and `NewArtifactDialog` both refuse creation (`artifact.inputRequired`), `alta artifact create --use dataset=<ref>` succeeds materializing into `inputs/dataset/`, `alta artifact check` fails if `inputs/dataset/` is removed, and `alta artifact inputs detach` refuses detaching the required slot while allowing `bind` replacement.
- [ ] **Offline portability & asset rights:** Pack the bound consumer to `.alta-artifact.zip`, move it to a clean directory with the provider deleted and network disabled → opens identically in browser with real `.woff2` font rendered, WCAG 2.2 AA contrast verified, zero external network requests, zero `review/` or private paths, and explicit export refusal/warning for the `internal-only` font.
- [ ] **CLI / Code Mode / Desktop parity:** Identical operations run via `alta artifact op` and `alta artifact inputs` produce byte-identical generated CSS, build receipts, and manifests as Desktop UI gestures (ignoring only core `updatedAt`).
- [ ] **Multi-frontend & plugin stability:** `dotnet test`, `npm test`, `lunet build`, `ImportMapPolicyTests`, and `ArtifactTypeFromSourceTests` all pass with zero regressions in Desktop, TUI, and `altacli`.

---

## 6. Decisions, assumptions, and handoffs

### Decided by the owner on this plan (2026-12-01)

| Topic | Decision |
| --- | --- |
| Generic artifact references | Replace `ArtifactManifest.DesignSystem` and reserved `design-system/` with generic `ArtifactManifest.Uses` and reserved `inputs/<slot>/`, supporting both optional and **required** input slots for any protocol (`design.tokens/v1`, `data.table/v1`, etc.). |
| Personal cross-project library scope | **Real CodeAlta projects only** (same repository with multiple provider artifacts, or a dedicated registered library repository). Zero trust-model change; external unpacked copies remain strictly read-only (`FromOutside = true`); no separate `~/.alta/artifacts/library/` editable scope. |
| Upstream update policy | **Pinned + Preview & Update banner.** Always materialize pinned snapshots under `inputs/<slot>/` hashed by content payload digest; surface a non-blocking *"Preview upstream · Update pin"* banner when upstream changes; no auto-follow mode. |
| Component specimens in v1 | **Data-only declarative recipes in Shadow DOM** (`components/<id>.json`); defer pre-compiled framework component bundles (`bundle.js`) to v2 alongside the `design` plan. |
| Default view mode for `design-system` | **Board View — spatial artboards** (`defaultView: "board"`), opening on the infinite pan/zoom artboard canvas showing Foundations, Light/Dark UI, and Deck Masters side by side, with 1-click switch to Focused and Grid views. |
| Plugin packaging | **Separate built-in plugin `CodeAlta.Plugin.DesignSystem`** (keeping `CodeAlta.Plugin.Artifacts` focused on `page` and the catalog, establishing the template for `CodeAlta.Plugin.Slides` and `CodeAlta.Plugin.Design`). |

### Assumptions adopted in this plan

| Topic | Choice made | Why |
| --- | --- | --- |
| Canonical token format | W3C DTCG 2025.10 + Resolver (`tokens/*.tokens.json`) | First stable cross-tool exchange specification (Oct 2025); clean mode/alias separation without tying CodeAlta to a proprietary format. |
| Agent brief | `DESIGN.md` (human/agent prose + optional generated front matter) | Compatible with open `DESIGN.md` conventions while keeping a single owner per fact so visual edits never parse prose. |
| Blueprint lending | Keep `@blueprintjs/select` in Desktop bundle; expose high-level Inspector & Stage facades via `src/lent/codealta.ts` | Gives third-party plugins the full Blueprint Property Panel and stage helpers without altering `neoastra.json`'s import-map CSP hash. |

### Handed off to subsequent plans

- **Slides plan:** `slides` `IArtifactType` consuming `design.tokens/v1` and `design.deck-theme/v1`, live-themed New Slide modal, left slide filmstrip rail, speaker notes & presenter mode, reusing the shared pan/zoom stage (`useCanvasCamera` for single-slide zoom + slide overview grid) and shared Blueprint Property Panel (`Text`, `Size Fill/Hug`, `Layout`, `Appearance`, `Effects`), and hybrid PPTX export via `OfficeIMO.PowerPoint`.
- **Design plan:** `design` `IArtifactType` consuming `design.tokens/v1` (multi-slot), reusing the shared `ArtboardCanvas` + `board.json` multi-page spatial stage (`Hand` tool, `Ctrl+wheel` zoom, `Board ↔ Focused` view, artboard handles/guides), left pages/layers rail, shared Blueprint `Properties | Code | Tweaks` inspector, variation grids, and optional v2 pre-compiled component library mounting.

---

## 7. Risks

| Risk | Mitigation |
| --- | --- |
| **Staged folder copy latency on large font/asset folders during frequent visual edits.** | Use `host/preview-patch` for 60fps drag feedback so only 1 commit runs per gesture; benchmark staged copy + SHA-256 hashing with 5–20 font files in Phase 2 and avoid copying unchanged large binaries where safe. |
| **Token rename breaking references in pinned consumers or prose.** | Store stable internal IDs in `$extensions["io.codealta"].id`; `rename-token` rewrites declared aliases deterministically, warns on prose mentions, and consumer `inputs update` refuses silently dropping a bound role until explicitly remapped or detached. |
| **Silent loss during external format import/export (Figma, Tokens Studio, `DESIGN.md`).** | Preserve foreign `$extensions` on import; emit structured conversion & loss reports on every export; pin golden round-trip fixtures per dialect. |
| **Nested light/dark mode CSS alias resolution bugs.** | Emit semantic `var(--ds-*)` declarations at every mode boundary (`[data-ds-mode="light"]`, `[data-ds-mode="dark"]`) and verify actual computed styles in headless browser tests. |
| **Prompt bloat when a consumer binds large input artifacts.** | Inject only a 1-line binding pointer per slot in `<artifact-view-context>` (slot, sanitized name, protocol, digest, `inputs/<slot>/`); agents read `inputs/<slot>/DESIGN.md` or run `describe-role` on demand. |
| **Licensed font redistribution leakage on `pack` / `export`.** | Track `rights` per file in `assets/catalog.json`; block or require explicit confirmation before packing `internal-only` fonts and report missing fonts with fallback stacks clearly. |
| **External CSS edits clobbered by auto-rebuild.** | Track input and output SHA-256 digests in `generated/build.json`; never auto-overwrite when generated bytes diverged from the last receipt without user choice. |
| **Multi-artboard iframe overhead or pointer/wheel hijacking during pan & zoom.** | Use a transparent host pointer shield in `Select`/`Hand`/`Resize`/`Comment` modes, forward `Ctrl+wheel` & `Space+drag` from `artifactHelper.js` in `Interact` mode, call `e.preventDefault()` on `Ctrl+wheel` to suppress native WebView zoom, and cull off-screen artboard iframes outside the visible world bounds (+ margin). |
