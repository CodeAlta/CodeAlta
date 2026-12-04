---
title: Slides artifact type, Markdown round-trip compiler, studio editor, presenter mode, and editable PPTX export
status: in-progress
created: 2026-12-04
summary: Adds `slides` as a first-class built-in artifact plugin (`CodeAlta.Plugin.Slides`) with a Git-friendly single/split/hybrid Markdown stream (`deck.md` + `slides/*.md`), AST byte-span round-trip editing, 3-layer Masters/Layouts, 4-tier living motion, optional `design.deck-theme/v1` binding, Focus+Filmstrip / Sorter / opt-in Board / audience-safe Presenter UX, and a 2-stage sealed-Chromium-measured pure C# OpenXML `.pptx` exporter—alongside 9 narrow shared upgrades to the Artifact Core, Stage, Browser printer, and Desktop RPC layers across Slices 0–5.
---

# Slides artifact type, Markdown round-trip compiler, studio editor, presenter mode, and editable PPTX export

This plan specifies and sequences the `slides` artifact type for CodeAlta 5.0, building directly on the Artifact Core ([2026-11-26-artifact-core.md](2026-11-26-artifact-core.md)) and the Design System & Stage architecture ([2026-12-01-design-system-and-inspector.md](2026-12-01-design-system-and-inspector.md)).

**Core thesis:** *Build a presentation studio whose native on-disk document is plain, Git-diffable Markdown—compiled deterministically in pure C# into a real-browser editable slide canvas with byte-span write-back, optional `design-system` binding, living motion, audience-safe presenting, and honest browser-measured native `.pptx` export.*

---

## 1. Scope and explicit boundaries

| In scope (Slices 0–5) | Out of scope (explicitly deferred) |
| --- | --- |
| `CodeAlta.Plugin.Slides` built-in plugin wired via static factories into Desktop, TUI, CLI, Node, and tests (`type: "slides"`, `/slides`, `artifact-slides` skill & prompt) | Importing or round-tripping existing `.pptx` / `.potx` files back into Markdown |
| Unified `deck.md` stream supporting single-file, per-slide `slides/*.md`, and hybrid modes with byte-identical extract/inline | Arbitrary scripted `<x-embed>` execution on the primary artifact origin (keep `frame-src 'none'` in v1; safe inline SVG + CSS keyframes covers living diagrams) |
| Markdig + SharpYaml compiler producing typed Scene + UTF-8 byte-span source map + deterministic `generated/` outputs + 3-way drift receipt (`build.json`) | Freehand Bezier vector path drawing / boolean geometry editing |
| Guarded AST byte-span direct editing (`replace-text`, `set-cell`, `set-frames`, `set-node-style`) that never flattens or detaches slide source | Live multi-user CRDT co-editing or cloud presentation hosting |
| 3-layer Masters: Deck Theme & Chrome (`theme1.xml` + `slideMaster1.xml`), 8 built-in Layout Recipes + declarative `layouts:` variants (`slideLayout` + `<p:ph>`), Per-Slide Overrides + *Save slide as layout* | Turing-complete template languages (Scriban/Vue/JSX) or multi-level layout inheritance chains |
| Optional `theme` input slot (`design.deck-theme/v1`) + 5 standalone curated themes + `EmitSlidesCss` per-mode paint validation fix (`rrkw`) | Mandatory `design.deck-theme/v2` before Slides v1 ships |
| 4-tier motion state machine (Arrival, 3-state Click Builds, Transitions + Magic Move, Living SVG loops with deterministic `still=`/`poster=`) | Automated AI voiceover / narration video generation |
| 2-stage **Sealed Chromium Measurement (`PageLayoutExtractor`) → Pure C# OpenXML `.pptx`** (Editable / Visual Copy / Strict profiles + loss receipts), 16:9 Vector PDF, offline standalone HTML, offline audience Web ZIP, and Notes sheet | TUI graphical slide canvas (`altatui` / `altacli` get full `alta artifact` create, check, op, inputs, and export support) |
| Frozen audience-only Presenter snapshot route from Slice 1 (upgraded to Dual-Window Speaker Console in Slice 4) and 9 narrow shared Core / Stage / Desktop upgrades | Forking `ArtifactTab.tsx`, registering duplicate RPC endpoints, or making optional `ffmpeg` video encoding a release gate |

---

## 2. System architecture at a glance

### 2.1 End-to-end subsystem architecture

```mermaid
flowchart LR
    subgraph Source["Authoring Folder (Git-friendly Source)"]
        DeckMd["deck.md (order + frontmatter)"]
        ChildMd["slides/*.md (optional includes)"]
        DeckCss["deck.css + assets/*"]
        BoardYaml["storyboard.yaml (optional board XY)"]
        ThemePin["inputs/theme/* (optional design.deck-theme/v1)"]
    end

    subgraph Plugin["CodeAlta.Plugin.Slides (Pure C#)"]
        Parser["SlidesMarkdownParser (Markdig + SharpYaml)"]
        Patcher["SlidesSourcePatcher (UTF-8 byte-span splicer)"]
        Compiler["SlidesCompiler (Scene + 8 Recipes + Sanitizer)"]
        Ops["SlidesOperationHandler (guarded artifact.operate)"]
        Generated["generated/slides/*.html + deck.json + board.json + build.json + index.html"]
    end

    subgraph Desktop["CodeAlta Desktop & Shared Stage"]
        ArtifactSvc["ArtifactService (locks, staging, inputs, revision)"]
        Stage["ArtifactTab + StageHostAdapter (Focus+Filmstrip / Sorter / Board)"]
        Studio["SlidesFocusEditor + SlideNodeOverlay + SlideInsertBar + artifact-slides-editor"]
        Context["DesktopArtifactContexts (artifacts.context + StagePresence)"]
        Present["AudienceSnapshot + PresentationShowController (frozen revision, zero notes/RPC)"]
    end

    subgraph Export["Sealed Browser & Exporters"]
        Extractor["CodeAlta.Browser: PageLayoutExtractor + PagePrinter (OneDocument)"]
        PptxWriter["SlidesPptxPackageWriter (Pure C# Zip + XmlWriter)"]
        Outputs[".pptx / 16:9 .pdf / offline .html / audience .zip / .md notes"]
    end

    DeckMd --> Parser
    ChildMd --> Parser
    DeckCss --> Compiler
    ThemePin --> Compiler
    BoardYaml --> Compiler
    Parser --> Patcher
    Parser --> Compiler
    Ops --> Patcher
    Patcher --> DeckMd
    Patcher --> ChildMd
    Compiler --> Generated

    ArtifactSvc <--> Ops
    Generated --> Stage
    Stage --> Studio
    Studio -->|"artifact.operate + previewPatch"| ArtifactSvc
    Stage --> Context
    Generated --> Present

    Generated -->|"Single self-contained HTML per slide"| Extractor
    Compiler --> PptxWriter
    Extractor -->|"MeasuredSlideLayout IR + clipped 2x PNG islands"| PptxWriter
    PptxWriter --> Outputs
    Extractor --> Outputs
```

### 2.2 Direct editing, live preview, concurrency guard, and undo loop

Both human canvas gestures and side-by-side AI sessions mutate the exact same Markdown files through `ArtifactService.OperateAsync`. Visual drags stream 60 fps host-to-iframe `ArtifactPreviewPatch` updates (bound by verified frame port/source) without touching disk, then commit once with `HotApply = true` and a post-edit-guarded `ArtifactUndoOperation`.

Because `ArtifactService.OperateAsync` rejects a stale `expectedRevision` **before** calling the plugin handler, automatic disjoint rebase runs at the Desktop edit-dispatch layer (retry once against the new revision), while `SlidesSourcePatcher` validates both the target `beforeHash` and structural dependencies (slide identity, parent container, neighbors, layout) inside the staged transaction.

```mermaid
sequenceDiagram
    participant User as User (Focus Editor / Inspector)
    participant Stage as ArtifactTab + Verified Frame Port
    participant Host as ArtifactService (FilePathLocks + Staging)
    participant Plugin as CodeAlta.Plugin.Slides
    participant Disk as deck.md / slides/*.md + generated/*
    participant Agent as AI Session (alta artifact op)

    User->>Stage: Drag frame or edit inspector token (pointermove)
    Stage->>Stage: postMessage(previewPatch to verified frame port) at 60 fps
    User->>Stage: Release drag / commit inline text
    Stage->>Host: artifact.operate(set-frames / replace-text, expectedRevision=R, beforeHash=H0)

    alt Disjoint concurrent edit happened (Agent committed Slide B -> R+1)
        Agent->>Host: artifact.operate(replace-text on Slide B)
        Host->>Disk: Commit Slide B (revision R+1)
        Host-->>Stage: ArtifactConflictException(currentRevision=R+1)
        Stage->>Host: Retry once with expectedRevision=R+1, same beforeHash=H0
        Host->>Plugin: Run staged handler on R+1
        Plugin->>Plugin: Verify H0 + parent/neighbor/layout guards still hold -> auto-rebase
    else Same-field or structural collision (H0 or structural guard fails)
        Plugin-->>Stage: ArtifactOperationException("conflict.spanChanged", theirs/yours diff)
        Stage-->>User: Show Theirs / Your draft / Source diff dialog (preserve draft)
    end

    Plugin->>Plugin: Splice exact UTF-8 byte span (preserve BOM/mixed EOL/siblings)
    Plugin->>Plugin: Recompile affected slide HTML + deck.json + board.json + build.json
    Plugin-->>Host: ArtifactOperationResult(Changed, HotApply=true, Undo with post-edit hash H1)
    Host->>Disk: Staged backup + in-place sync + RefuseIfChangedSince
    Host-->>Stage: Adopt revision R+2 without reloading iframe + push revision-pinned Undo
```

### 2.3 Three-layer masters, CSS `@layer` cascade, and OpenXML parity

Every slide compiles from the same 3-layer hierarchy into two synchronized outputs: deterministic browser CSS inside an isolated frame (`data-ds-mode="light|dark"` independent of the CodeAlta shell theme, with provider CSS explicitly wrapped into `@layer ds-tokens` and `@layer ds-slides`) and native PowerPoint OpenXML inheritance so **Reset Slide** and master logo edits work in PowerPoint.

```mermaid
flowchart TD
    L1["Layer 1: Deck Theme & Chrome (frontmatter theme/chrome + optional inputs/theme/)"]
    L2["Layer 2: Layout Recipes (8 built-in recipes + frontmatter layouts: overrides)"]
    L3["Layer 3: Slide Instance & Overrides (slide header attrs + ::: slot + ::: frame + inline style)"]

    L1 --> L2 --> L3

    subgraph Browser["Browser Output (generated/slides/*.html)"]
        CSS["@layer slide-base -> ds-tokens -> ds-slides -> deck-theme -> slide-overrides"]
        Grid["CSS Grid named slot areas + absolute logical-px ::: frame layer"]
    end

    subgraph OpenXML["PowerPoint Output (.pptx)"]
        ThemeXml["ppt/theme/theme1.xml (color scheme + major/minor fonts)"]
        MasterXml["ppt/slideMasters/slideMaster1.xml (background + header/footer/logo/page-num)"]
        LayoutXml["ppt/slideLayouts/slideLayout1..N.xml (p:ph placeholder slots)"]
        SlideXml["ppt/slides/slide1..K.xml (inherited p:ph + p:sp/p:txBody + a:tbl + p:pic/asvg:svgBlip)"]
    end

    L1 --> ThemeXml
    L1 --> MasterXml
    L2 --> LayoutXml
    L3 --> SlideXml
    ThemeXml --> MasterXml --> LayoutXml --> SlideXml

    L1 --> CSS
    L2 --> Grid
    L3 --> Grid
```

### 2.4 Sealed-Chromium `.pptx` export and frozen audience-only presenter isolation

```mermaid
flowchart LR
    subgraph ExportPipe["2-Stage PPTX Pipeline"]
        Bundle["SlidesHtmlBundler (1 self-contained HTML per slide: allowlisted CSS/images/fonts)"]
        SealedChrome["Sealed Loopback Chromium (PageLayoutExtractor: OneDocument + GateDocuments + GatesLoopback)"]
        LayoutIR["Generic MeasuredDocumentLayout IR + clipped 2x PNG islands (still=ms, bounded readiness)"]
        XmlPkg["SlidesPptxPackageWriter (1 px = 6350 EMU, ZipArchive + XmlWriter)"]
        Receipt["Output .pptx + structured ArtifactProblem[] loss receipt"]
        Bundle --> SealedChrome --> LayoutIR --> XmlPkg --> Receipt
    end

    subgraph PresenterPipe["Audience-Safe Presenter Isolation (Slice 1 Snapshot -> Slice 4 Dual Window)"]
        FrozenRev["Frozen Allowlisted Audience Snapshot (showId + revision)"]
        Console["Speaker Console Window (Slice 4: notes, timer, next step, blackout, draft-changed banner)"]
        Audience["Audience Route (Slice 1+: NO deck.md, NO notes, NO skipped slides, NO review, NO helper, NO host RPC)"]
        FrozenRev --> Console
        FrozenRev --> Audience
        Console -->|"Step/Slide/Blackout commands via host RPC"| Audience
    end
```

---

## 3. Authoring and file format specification

### 3.1 On-disk folder layout (`type: "slides"`)

```text
artifacts/q4-review/
├── artifact.json                  # Core ArtifactManifest (type: "slides", typeVersion: 1, entry: "index.html", optional uses[])
├── deck.md                        # Sole owner of slide order: single YAML frontmatter + blank-line `---` separated slides/includes
├── slides/                        # Optional extracted single-slide Markdown files (no numeric filename prefixes)
│   ├── evidence.md
│   └── orbit.md
├── deck.css                       # Optional scoped deck CSS overrides & @keyframes (layered above optional Design System)
├── assets/                        # Local portable media + catalog.json rights ledger (.png/.jpg/.webp/.gif/.svg/.mp4/.webm/.woff2)
│   ├── catalog.json
│   ├── mark.svg
│   └── orbit-poster.png
├── storyboard.yaml                # Optional (created ONLY by explicit Save board arrangement; never mutates show order)
├── inputs/                        # Core-managed materialized input pins (only present when bound to a design-system)
│   └── theme/
│       ├── tokens.css
│       ├── tokens.json
│       ├── slides.css
│       ├── deck.json
│       ├── DESIGN.md
│       └── assets/...
├── generated/                     # Deterministically compiled outputs (3-way drift receipt in build.json; zero timestamps)
│   ├── deck.json                  # Compiled runtime & inspector metadata (slides, sections, steps, layout map, diagnostics)
│   ├── board.json                 # Shared Stage manifest (kind: "slides", defaultView: "focused", railMode: "filmstrip")
│   ├── slides/
│   │   ├── decision.html          # Audience-safe compiled 1920x1080 slide HTML (NO speaker notes, NO review comments)
│   │   └── orbit.html
│   └── build.json                 # SHA-256 input/output drift receipt
├── index.html                     # Standalone offline HTML player (strips notes, skipped slides, review & host RPC)
├── card/                          # Core-reserved catalog card & banner
└── review/                        # Core-reserved anchored comment threads
```

### 3.2 Markdown stream grammar (`deck.md` & `slides/*.md`)

```markdown
---
slides: 1
title: Q4 Architecture Review
lang: en
canvas: { width: 1920, height: 1080 }
theme: editorial-dark
defaults: { layout: content, transition: fade, mode: dark }
chrome: { header: "Q4 Review", footer: "Internal", logo: "assets/mark.svg", number: true }
layouts:
  hero-kpi: { recipe: two-column, tone: accent, chrome: hide }
---

<!-- slide id="decision" layout="two-column" section="Executive Summary" transition="fade" tone="surface" -->
# Ship incremental staging {#headline}

::: slot {name=left}
- Deterministic pure C# compiler
- Exact UTF-8 byte-span write-back
:::

::: slot {name=right}
| Metric | Before | After |
| --- | ---: | ---: |
| Export fidelity | Raster | Native XML |
:::

::: frame {#callout x=1180 y=780 w=540 h=130 layer=2 step=1 enter=rise match=summary}
**Zero source flattening:** edits touch only the targeted span.
:::

::: notes
Emphasize that moving the callout updates only `x`/`y` attributes in Markdown.
:::

---

<!-- include src="slides/orbit.md" -->
```

Grammar and identity invariants enforced by `SlidesMarkdownParser`:
1. **Frontmatter:** Recognized **only at byte 0 of `deck.md`** (optional UTF-8 BOM skipped and preserved). Reject duplicate YAML keys, YAML aliases/anchors, and nesting depth > 16; retain unknown top-level keys verbatim; no template evaluation; preserve BOM, mixed or uniform `LF`/`CRLF` line endings, and trailing newline on every patch.
2. **Slide boundaries & delimiter ownership:** Parsed via a dedicated **Markdig top-level block parser** (never `string.Split("---")`). Only an exact unindented `---` surrounded by blank lines at top level splits slides—never inside fenced/indented code, multiline HTML comments, block quotes, lists, nested containers, `::: notes`, or Setext headings. Each separator delimiter is owned deterministically by the boundary preceding the following segment so insert/delete/reorder produce clean one-hunk Git diffs.
3. **Per-slide header:** Optional first non-blank line `<!-- slide key="value" ... -->` (`id`, `layout`, `section`, `skip`, `transition`, `tone`, `chrome`, `mode`). Ordinary HTML comments elsewhere stay untouched.
4. **Byte-identical split/hybrid includes (root `deck.md` only):** `<!-- include src="slides/orbit.md" -->` as the sole content of a segment. Target must resolve strictly inside `slides/` (no `..`, symlinks, URLs, nested includes, duplicate includes, occupied paths, OS reserved device names per `ArtifactPath`, case-insensitive collisions per `ArtifactArchive`, or globs). Extracting or inlining moves the exact slide bytes unchanged.
5. **Asset URL resolution:** Author-root `assets/...` links resolve identically in `deck.md` and `slides/*.md`, while stylesheet-relative URLs under `inputs/theme/` (such as font faces in `tokens.css` / `slides.css`) resolve strictly relative to their declaring stylesheet—across `generated/slides/*.html`, offline HTML/Web ZIP, and sealed Chromium bundling, without relaxing `frame-src 'none'`.
6. **Typed fenced containers (`Markdig` `CustomContainer`):** `::: notes` (private, at most one top-level block per slide), `::: slot {name=...}`, `::: block {#id step=N enter=... delay=...}`, `::: frame {#id x= y= w= h= layer= step= enter= match= still= poster=}`, `::: steps` (sequential list builds), and in Slice 5 `::: chart` (structured data chart).
7. **IDs, Unicode ranges, and markup-preserving inline edits:** Pattern `^[A-Za-z][A-Za-z0-9_-]{0,63}$`, checked case-insensitively before emitting `generated/slides/<id>.html`. Pure viewing never writes files; UI/agent slide creation mints slide IDs immediately; `duplicate-slides` mints fresh slide and node IDs while `move`/`extract`/`inline` preserve existing IDs; node IDs (`{#headline}`) are minted lazily only when an operation needs a durable anchor. Map UTF-16 browser editor ranges carefully to UTF-8 byte spans (including astral/emoji characters and escaped table pipes/links/emphasis). If an inline edit spans incompatible Markdown structure that cannot preserve markup cleanly, open the Markdown source drawer focused on that span rather than flattening markup.

### 3.3 Built-in layout recipes & OpenXML placeholder mapping

| Recipe ID | Named Slots | Default Canvas Grid (1920×1080, 96px safe margin) | Design System `deck.json` Master Match | OpenXML `slideLayout` Placeholders (`<p:ph>`) |
| --- | --- | --- | --- | --- |
| `title` | `kicker`, `title`, `subtitle`, `meta` | Centered or left-weighted hero stack | `title` | `ctrTitle`, `subTitle` |
| `section` | `kicker`, `title`, `subtitle` | Full-bleed accent/dark section divider | `section` | `title`, `body` |
| `content` | `title`, `default` | Top title band + single body region | `content` (fallback) | `title`, `body` |
| `two-column` | `title`, `left`, `right` | Top title band + 50/50 split columns (48px gap) | `two-column` | `title`, `body` (`idx=1`), `body` (`idx=2`) |
| `content-chart` | `title`, `default`, `media` | Top title band + 40% narrative / 60% visual split | `content-chart` | `title`, `body` (`idx=1`), `obj` (`idx=2`) |
| `table` | `title`, `default`, `caption` | Top title band + full-width table region + footnote | `table` | `title`, `tbl` (`idx=1`) |
| `quote` | `quote`, `attribution` | Large editorial pull-quote + attribution bar | `quote` | `body` (`idx=1`), `subTitle` (`idx=2`) |
| `blank` | *(free frames only)* | Empty canvas with optional chrome | `blank` | *(chrome placeholders only)* |

Layout-switching & `save-layout` invariants:
- **Unmapped slot lifecycle (`change-layout`):** First heading fills `title`; unassigned blocks flow into `default` in reading order; matching slot names remap automatically. Blocks in slots absent from the target recipe stay persisted in their `::: slot {name=...}` Markdown blocks (never deleted), appear in a visible **Unslotted Content** tray in the editor for one-click reassignment, are excluded from the rendered audience slide HTML, emit an explicit warning in `check-deck` and export receipts, and restore verbatim on `Undo` or switching back to a compatible layout.
- **`save-layout` hygiene:** Captures ONLY recipe base, slot geometry, tone, and chrome settings into frontmatter `layouts:`—never sample slide text, speaker notes, or review comments.

### 3.4 Guarded `artifact.operate` vocabulary (`CodeAlta.Plugin.Slides`)

| Group | Operation Name | ReadOnly | Staged | HotApply | Undo | Slice | Purpose |
| --- | --- | :-: | :-: | :-: | :-: | :-: | --- |
| Read | `get-deck`, `inspect`, `check-deck`, `preview-export` | Yes | No | No | No | 1 / 3 | Read scene/spans, lint contrast/overflow/a11y, preview export losses |
| Structure | `insert-slide`, `duplicate-slides`, `move-slides`, `set-slide`, `delete-slides`, `change-layout` | No | Yes | No | Yes | 1 | Mutate slide order, headers, metadata (`magicPair`), or layout recipe |
| Split/Merge | `extract-slide`, `inline-slide`, `split-deck`, `merge-deck` | No | Yes | No | Yes | 1 | Byte-identical conversion between single-file, hybrid, and `slides/*.md` |
| Master & Sync | `update-master`, `set-notes`, `sync` | No | Yes | No | Yes | 1 | Update deck frontmatter chrome/defaults/custom layouts, notes, recompile |
| Content | `replace-text`, `set-cell`, `insert-block`, `delete-nodes` | No | Yes | Text/cell | Yes | 2 | `beforeHash`-guarded UTF-8 byte-span splicing of inline text, cells, blocks |
| Geometry & Style | `set-frames`, `promote-to-frame`, `return-to-flow`, `set-node-style`, `save-layout` | No | Yes | Frames/style | Yes | 2 | Update `::: frame` geometry/layer, CSS token/literal styles, save custom layout |
| Theme Detach | `detach-theme-keeping-look` | No | Yes | No | Yes | 3 | Pre-removal rights-checked copy of used `inputs/theme/` roles/assets into `deck.css`/`assets/` before detaching `theme` |
| Motion | `set-builds`, `set-transition` | No | Yes | No | Yes | 4 | Configure click-build step groups, entrance presets, and transitions/Magic Move |
| Board & Batch | `save-storyboard`, `apply-storyboard-order`, `apply-edits` | No | Yes | Board XY | Yes | 2 / 5 | Atomic batch (`apply-edits` in Slice 2); `storyboard.yaml` & board order in Slice 5 |

---

## 4. Core interfaces, classes, and contracts to introduce

This section defines the primary C# and TypeScript types introduced or extended across the repository so implementers can see exact shapes and boundaries before reading the slice checklists.

### 4.1 Shared Core & Desktop host upgrades (C#)

#### 4.1.1 Input binding lifecycle hook & type-specific exporter precedence (`CodeAlta.Plugins.Abstractions`, `CodeAlta.Artifacts`)

```csharp
// src/CodeAlta.Plugins.Abstractions/Artifacts/ArtifactTypes.cs
public interface IArtifactType
{
    // ... existing Operations, CreateAsync, ValidateAsync, MigrateAsync, DescribeAsync, ProjectAsync ...

    /// <summary>
    /// Invoked once atomically inside ArtifactFolderChange.ApplyAsync during BindInputAsync (which
    /// ArtifactReferenceService.UpdateInputAsync delegates to) and DetachInputAsync, after manifest/inputs
    /// updates and before RefuseIfChangedSince. Must NOT re-enter ArtifactService (locks are non-reentrant).
    /// CreateAsync already materializes inputs/ before invoking IArtifactType.CreateAsync.
    /// </summary>
    ValueTask OnInputsChangedAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}
```

In `src/CodeAlta.Artifacts/ArtifactService.cs`:
- Update `GetExporters(string? projectPath, string? typeId = null)` so that when `typeId` is supplied, exporters explicitly declaring `Types.Contains(typeId)` take precedence over generic exporters (`Types.Count == 0`) with the same `Id`.
- Update `ExportAsync` to resolve exporters with `GetExporters(projectPath, manifest.Type)` instead of `GetExporters(projectPath)`.

#### 4.1.2 Sealed Chromium print options & generic DOM layout extractor (`CodeAlta.Browser.Tools`, `CdpPage`)

```csharp
// src/CodeAlta.Browser/Tools/PagePrinter.cs (+ threaded through CdpPage.PrintToPdfAsync)
public sealed record PagePrintOptions
{
    public static PagePrintOptions Default { get; } = new();
    public double PaperWidthInches { get; init; } = 8.5;
    public double PaperHeightInches { get; init; } = 11.0;
    public double MarginTopInches { get; init; } = 0.4;
    public double MarginBottomInches { get; init; } = 0.4;
    public double MarginLeftInches { get; init; } = 0.4;
    public double MarginRightInches { get; init; } = 0.4;
    public bool PrintBackground { get; init; } = true;
    public int? ViewportWidth { get; init; }
    public int? ViewportHeight { get; init; }
}

// Overload added to PagePrinter (preserving existing PrintAsync signature):
public static Task<byte[]> PrintAsync(
    ReadOnlyMemory<byte> html, PagePrintKind kind, PagePrintOptions options,
    TimeSpan timeout, CancellationToken cancellationToken);
```

```csharp
// src/CodeAlta.Browser/Tools/PageLayoutExtractor.cs
// Generic browser geometry/typography/capture primitive; contains ZERO Slides-specific semantics.
// Reuses PagePrinter's OneDocument single-URL sealed loopback proxy (never serves arbitrary folders).
public sealed record PageLayoutExtractOptions(
    int ViewportWidth = 1920,
    int ViewportHeight = 1080,
    double IslandDeviceScaleFactor = 2.0,
    long MaximumIslandPixels = 16_000_000,
    double? StillTimeMilliseconds = null,
    TimeSpan? ReadinessTimeout = null,
    TimeSpan? Timeout = null);

public sealed record MeasuredRect(double X, double Y, double Width, double Height);

public sealed record MeasuredTextRun(
    string Text, string FontFamily, double FontSizePx, int FontWeight, bool Italic,
    bool Underline, bool Strikethrough, string ColorHex, double? LetterSpacingPx, string? Href);

public sealed record MeasuredParagraph(
    string Align, double LineHeightPx, double SpaceBeforePx, double SpaceAfterPx,
    string? ListKind, int ListLevel, IReadOnlyList<MeasuredTextRun> Runs);

public sealed record MeasuredTableCell(
    int Row, int Column, int RowSpan, int ColSpan, bool IsHeader,
    string? FillHex, string? BorderColorHex, double BorderWidthPx,
    IReadOnlyList<MeasuredParagraph> Paragraphs);

public sealed record MeasuredElementBox(
    string? ElementId, string TagName, IReadOnlyDictionary<string, string> DataAttributes,
    int ZIndex, MeasuredRect Bounds, double RotationDeg, double Opacity,
    string? FillHex, string? StrokeHex, double StrokeWidthPx, double CornerRadiusPx,
    IReadOnlyList<MeasuredParagraph>? Paragraphs,
    IReadOnlyList<MeasuredTableCell>? TableCells,
    IReadOnlyList<double>? ColumnWidthsPx,
    IReadOnlyList<double>? RowHeightsPx,
    string? ImageSrc, string? AltText, string? ObjectFit,
    string? InlineSvgMarkup, bool MarkedAsCaptureIsland);

public sealed record MeasuredIslandCapture(
    string CaptureId, MeasuredRect Bounds, byte[] PngBytes, int PixelWidth, int PixelHeight);

public sealed record MeasuredDocumentLayout(
    int ViewportWidth, int ViewportHeight, string? BackgroundHex,
    IReadOnlyList<MeasuredElementBox> Elements,
    IReadOnlyList<MeasuredIslandCapture> IslandCaptures,
    IReadOnlyList<string> MissingFontFamilies);

public static class PageLayoutExtractor
{
    /// <summary>
    /// Mounts a single self-contained HTML document in a sealed Chromium browser, awaits bounded
    /// document.fonts.ready + image decode (failing closed on timeout), seeks animations to
    /// StillTimeMilliseconds (or finished state), and returns measured layout + clipped 2x PNG islands.
    /// </summary>
    public static Task<MeasuredDocumentLayout> ExtractAsync(
        ReadOnlyMemory<byte> selfContainedHtml, PageLayoutExtractOptions options, CancellationToken cancellationToken);
}
```

#### 4.1.3 Desktop Export Options, Preflight Losses, Upgraded Asset Import, Context & Comments (`CodeAlta.Desktop`)

```csharp
// src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Export.cs (extended DTOs; IArtifactExporter continues returning ArtifactProblem)
internal sealed record ArtifactExportFormat(
    string Id, string Name, string Extension, string? Description = null, string? OptionsSchema = null);

internal sealed record ArtifactExportRequest(
    string ExpectedEpoch, string Token, string Format, bool IncludeReview,
    JsonElement? Options = null, string? ExpectedRevision = null);

// Maps cleanly from ArtifactProblem (Code, Message, Path) without a conflicting plugin return type:
internal sealed record ArtifactExportLoss(string Code, string Message, string? Path = null);

internal sealed record ArtifactExportPreviewRequest(
    string ExpectedEpoch, string Token, string Format, bool IncludeReview, JsonElement? Options = null);

internal sealed record ArtifactExportPreviewResponse(
    string Status, string? Revision, IReadOnlyList<ArtifactExportLoss> Losses, int TotalLossCount);
// ExportAsync binds preflight to (Revision, Format, IncludeReview, Options), preserves ArtifactSecretScanner
// consent, and returns bounded paged Losses + TotalLossCount (replacing silent .Take(20) string drop).
```

```csharp
// src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Inputs.cs (UPGRADE existing [NeoRpcMethod("importAsset")], do NOT duplicate!)
// Existing ImportAssetAsync currently takes SourcePath, caps at 16 MiB, reads whole file, and overwrites by filename.
// Upgrade in place:
// - Support trusted picker / dropped file path handle with bounded streaming copy & magic-byte validation
// - Align per-file cap with ArtifactArchiveLimits (32 MiB) and allow .gif, .mp4, .webm alongside images/fonts/SVG
// - Enforce immutable collision handling: identical SHA-256 deduplicates; same filename with different bytes writes
//   `assets/<subfolder>/<slug>-<shortHash>.<ext>` so referenced assets and catalog.json rights are NEVER silently overwritten/upgraded.
```

```csharp
// src/CodeAlta/Desktop/Artifacts/DesktopArtifactContexts.cs & ArtifactsRpc.Comments.cs
// Shown ALREADY has Dirty and Selection; add optional bounded StagePresence (never includes notes or draft text!):
internal sealed record StagePresence(
    string Mode,                          // "focused" | "grid" | "board" | "present"
    string? ItemId,                       // active slideId or artboardId
    int? ItemIndex,                       // 1-based slide index
    int? ItemCount,                       // total visible slides
    string? ItemTitle,                    // bounded, quoted as untrusted data
    IReadOnlyList<string> SelectedItems,  // multi-selected slideIds (<= 32)
    IReadOnlyList<string> SelectionLabels,// bounded readable labels for selected nodes
    int RecentEditCount);
// Wired through existing `[NeoRpcMethod("context")]` in ArtifactsRpc.Comments.cs and scanned via LooksSecret.
// Also thread persisted `TypeAnchor` (already in ArtifactReview.cs) through ArtifactCommentRequest / thread DTOs
// in ArtifactsRpc.Comments.cs, artifactHost.ts, DesktopJsonContext (BootRpc.cs), and the generated NeoAstra client.
```

#### 4.1.4 Frozen Audience-Only Snapshot & Dual-Window Presenter (`CodeAlta.Desktop.Artifacts`)

```csharp
// src/CodeAlta/Desktop/Artifacts/PresentationShowController.cs
// Core audience-only frozen snapshot boundary introduced in Slice 1 (single-window Present)
// and extended in Slice 4 with multi-monitor listing + Dual-Window Speaker Console.
public sealed record PresentationMonitorInfo(
    string MonitorId, string Name, int Width, int Height, bool IsPrimary, bool IsCurrentWindow);

public sealed record PresentationShowSnapshot(
    string ShowId, string ArtifactToken, string FrozenRevision,
    int SlideIndex, int SlideCount, int StepIndex, int StepCount,
    bool Blackout, bool MotionPaused, bool DraftChangedSinceStart,
    string AudienceUrl, string? AudienceMonitorId);

internal sealed class PresentationShowController
{
    public IReadOnlyList<PresentationMonitorInfo> ListMonitors();
    public Task<PresentationShowSnapshot> StartAsync(string artifactToken, string? audienceMonitorId, CancellationToken ct);
    public PresentationShowSnapshot? Navigate(string showId, string action, int? targetSlideIndex = null, int? targetStep = null);
    public PresentationShowSnapshot? SetFlags(string showId, bool? blackout = null, bool? motionPaused = null);
    public Task StopAsync(string showId);
    // Audience route isolation (enforced in ArtifactBrowserServer + DesktopArtifactViews + DesktopWindows):
    // 1. Serves ONLY an allowlisted frozen snapshot of compiled audience files (index.html, generated/slides/<visible>.html,
    //    referenced assets/, inputs/theme/ allowlisted CSS/fonts).
    // 2. Physically refuses deck.md, slides/*.md, skipped slides, review/, unreferenced assets, and any post-start disk edits.
    // 3. Injects ZERO Desktop helper bridge script and binds ZERO application RPC host into the audience WebView/window.
    // 4. Tears down route token immediately on Stop or external display disconnect (auto-blanking audience output).
}
```

---

### 4.2 `CodeAlta.Plugin.Slides` domain, compiler, patcher, and exporter contracts (C#)

```csharp
namespace CodeAlta.Plugin.Slides;

[Plugin(Id, DisplayName = "Slides", Description = "Markdown-first presentation decks with live stage editing, presenter mode, and editable PPTX export.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class SlidesPlugin : PluginBase
{
    public const string Id = "slides";
    public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [SlidesArtifactType.Contribution];
    public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters() =>
        [SlidesPptxExporter.Contribution, SlidesPdfExporter.Contribution, SlidesHtmlExporter.Contribution, SlidesWebZipExporter.Contribution, SlidesNotesExporter.Contribution];
}

// ArtifactTypeContribution fields (registered with minimal Editor from Slice 1 so Desktop RPC EditedBy admits operations):
// Id = "slides", DisplayName = "Slides", SlashCommand = "slides", SkillName = "artifact-slides",
// AgentPromptName = "artifact-slides", Editor = PluginScript.AppModule("artifact-slides-editor"),
// InputSlots = [new ArtifactInputSlot { Slot = "theme", DisplayName = "Deck Theme", AcceptedProtocols = ["design.deck-theme/v1"], Required = false, MaxCount = 1 }]
public sealed class SlidesArtifactType : IArtifactType
{
    public IReadOnlyList<ArtifactOperation> Operations { get; }
    public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken ct);
    public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken ct);
    public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken ct);
    public ValueTask OnInputsChangedAsync(ArtifactTypeContext context, CancellationToken ct);
}
```

#### AST, UTF-8 byte spans, and round-trip source patcher

```csharp
namespace CodeAlta.Plugin.Slides.Markdown;

/// <summary>Exact UTF-8 byte slice inside a specific artifact-relative file (`deck.md` or `slides/orbit.md`).</summary>
public readonly record struct SourceSpan(string File, int ByteOffset, int ByteLength, int StartLine, int EndLine);

public sealed record SlideDocumentAst(
    string RootFile,
    bool HasUtf8Bom,
    string DefaultLineEnding,
    SourceSpan? FrontmatterSpan,
    DeckFrontmatter Frontmatter,
    IReadOnlyList<SlideSegmentAst> Segments,
    IReadOnlyList<ArtifactProblem> Diagnostics);

public sealed record SlideSegmentAst(
    int Index,
    string SourceFile,                      // "deck.md" or "slides/<name>.md"
    bool IsIncluded,
    SourceSpan RootDirectiveSpan,           // span inside deck.md (inline slide or <!-- include ... -->)
    SourceSpan ContentSpan,                 // span inside SourceFile
    SourceSpan? LeadingDelimiterSpan,       // owned `---` boundary preceding this segment
    SourceSpan? HeaderCommentSpan,
    SlideHeaderAttrs Header,
    IReadOnlyList<SlideNodeAst> Nodes,
    SourceSpan? NotesSpan,
    string? NotesMarkdown,
    string ContentSha256);

public sealed record SlideNodeAst(
    string NodeId,                          // explicit {#id} or deterministic anonymous id until lazy mint
    bool HasExplicitId,
    SlideNodeKind Kind,                     // Heading, Paragraph, List, Table, Image, Shape, SvgIsland, Video, Code, Chart, Frame, Slot, Block, Steps
    string? SlotName,
    FrameGeometry? Frame,                   // non-null when inside ::: frame
    MotionMetadata? Motion,                 // step, enter, delay, duration, match, still, poster
    SourceSpan OuterSpan,
    SourceSpan? InnerTextSpan,              // exact editable Markdown text span for inline editing
    string SpanSha256,
    string StructuralGuardSha256,           // parent/neighbor/layout digest verified on disjoint auto-rebase
    IReadOnlyList<SlideTableCellAst>? Cells);

public sealed record FrameGeometry(double X, double Y, double Width, double Height, int Layer = 0, double Rotation = 0);

public static class SlidesMarkdownParser
{
    public static SlideDocumentAst Parse(string artifactFolder);
}

public sealed record SourcePatchResult(
    IReadOnlyDictionary<string, byte[]> UpdatedFiles,
    ArtifactUndoOperation InverseUndo);     // carries post-edit beforeHash so stale inverses are refused

public static class SlidesSourcePatcher
{
    public static SourcePatchResult ReplaceTextSpan(SlideDocumentAst ast, string slideId, string nodeId, string expectedBeforeHash, string? expectedStructuralGuard, string newMarkdown);
    public static SourcePatchResult SetTableCell(SlideDocumentAst ast, string slideId, string tableId, int row, int col, string expectedBeforeHash, string newMarkdown);
    public static SourcePatchResult PatchFrameAttributes(SlideDocumentAst ast, string slideId, IReadOnlyList<FramePatchItem> items);
    public static SourcePatchResult ExtractSlide(SlideDocumentAst ast, string slideId, string targetRelativePath);
    public static SourcePatchResult InlineSlide(SlideDocumentAst ast, string slideId);
}
```

#### Compiler, Scene, Theme Binding, and OpenXML Writer

```csharp
namespace CodeAlta.Plugin.Slides.Compile;

public sealed record SlidesCompileResult(
    SlidesScene Scene,
    IReadOnlyList<string> WrittenFiles,
    SlidesBuildReceipt Receipt,
    IReadOnlyList<ArtifactProblem> Diagnostics);

public sealed record SlidesBuildReceipt(
    int SchemaVersion,
    string CompilerVersion,
    IReadOnlyDictionary<string, string> InputHashes,     // deck.md, slides/*.md, deck.css, inputs/theme/*, storyboard.yaml
    IReadOnlyDictionary<string, string> OutputHashes);   // generated/*, index.html (3-way drift detection; zero timestamps)

public static class SlidesCompiler
{
    /// <summary>Compiles deterministically in-memory and writes only changed generated outputs.</summary>
    public static SlidesCompileResult Compile(string artifactFolder, bool writeOutputs = true);
}

namespace CodeAlta.Plugin.Slides.Export;

public enum SlidesExportProfile { EditableDeck, VisualCopy, StrictEditable }

public sealed record SlidesPptxOptions(
    SlidesExportProfile Profile = SlidesExportProfile.EditableDeck,
    bool IncludeNotes = false,
    bool IncludeSkipped = false,
    bool IncludeBuildSteps = true,
    bool OneSlidePerBuildStep = false);

public sealed class SlidesPptxPackageWriter
{
    public const long EmuPerLogicalPixel = 6350; // 1920x1080 -> 12,192,000 x 6,858,000 EMU (13.333" x 7.5")
    public ValueTask<IReadOnlyList<ArtifactProblem>> WriteAsync(
        SlidesScene scene,
        IReadOnlyList<MeasuredDocumentLayout?> measuredSlides, // null entries trigger labeled pure-C# AST structural fallback
        SlidesPptxOptions options,
        Stream output,
        CancellationToken cancellationToken);
}
```

---

### 4.3 Desktop Studio, Shared Stage & Motion contracts (TypeScript)

#### 4.3.1 Generalized Stage Adapter & Raised Scale Caps (`src/CodeAlta/frontend/src/stage/`)

```ts
// src/CodeAlta/frontend/src/stage/boardModel.ts (additive v2 extensions; lift 128-artboard cap -> 512,
// paired with raising MaximumBoardJsonBytes in ArtifactsRpc.Inputs.cs from 256 KiB -> 1 MiB)
export type StageKind = "artboards" | "slides";
export type StageRailMode = "tree" | "filmstrip";

export type BoardArtboard = Readonly<{
  // ... existing id, page, title, file, x, y, width, height, sizing, background, radius, mode, docId, docPath, docKind ...
  slideIndex?: number;
  section?: string | null;
  skipped?: boolean;
  hasNotes?: boolean;
  stepCount?: number;
  sourceFile?: string | null;
  layout?: string | null;
  thumbnailKey?: string | null;  // digest of (slideContent, theme, fontAssets, viewport, motionPhase)
}>;

export type BoardManifest = Readonly<{
  schemaVersion: number;
  kind?: StageKind;              // defaults to "artboards"
  railMode?: StageRailMode;      // defaults to "tree"
  defaultView: StageViewMode;
  coverArtboard: string;
  pages: readonly BoardPage[];
  sections: readonly BoardSection[];
  artboards: readonly BoardArtboard[];
}>;
```

```ts
// src/CodeAlta/frontend/src/stage/stageAdapter.ts
export interface StageHostAdapter {
  readonly typeId: string;
  readonly railMode: StageRailMode;
  readonly supportedViews: readonly StageViewMode[];
  readonly supportsPresent: boolean;
  readonly supportsBoard: boolean;
  readonly defaultTool: StageTool;
  buildStagePresence(state: StageShellState): StagePresencePayload;
  resolveFocusOverlay?(props: FocusOverlayProps): ReactNode;
  resolveFooterDrawer?(props: FooterDrawerProps): ReactNode; // NotesDrawer / Markdown split
  onReorderItems?(itemIds: readonly string[], beforeId: string | null): Promise<void>;
  onInsertItem?(afterId: string | null, preset?: string): Promise<void>;
  onItemAction?(action: string, itemIds: readonly string[]): Promise<void>;
}
// Registered in ArtifactTab.tsx:
//   stageAdapters = { "design-system": designSystemStageAdapter, "slides": slidesStageAdapter }
// Eliminating all hardcoded `view.typeId === "design-system"` branches.
```

#### 4.3.2 Authenticated Bridge Scoping & Slide Canvas Interaction (`src/CodeAlta/frontend/src/artifacts/artifactBridge.ts`)

```ts
export type ArtifactPreviewPatch = Readonly<{
  targetBoardId?: string;        // routes live preview to a single slide/artboard frame ("__focused__" in Focus mode)
  cssVars?: Readonly<Record<string, string | null>>;
  mode?: string;
  nodeStyles?: Readonly<Record<string, Readonly<Record<string, string>>>>;
  frameRects?: Readonly<Record<string, Readonly<{ x: number; y: number; w: number; h: number }>>>;
  clear?: boolean;
}>;

// Inbound interaction messages are authenticated by verified MessageEvent.source / frame port + expected revision,
// NEVER by trusting a page-asserted boardId.
export type SlideNodeRect = Readonly<{
  nodeId: string;
  kind: string;
  slot?: string | null;
  isFrame: boolean;
  editableText: boolean;
  rect: Readonly<{ x: number; y: number; width: number; height: number }>; // logical 1920x1080 coords
}>;
```

#### 4.3.3 Unified Deterministic Motion State Machine (`src/CodeAlta/frontend/src/artifacts/slides/motionReducer.ts`)

```ts
export type MotionPlaybackMode = "edit" | "preview" | "present" | "exportStill";

export type MotionState = Readonly<{
  deckRevision: string;
  visibleSlideIds: readonly string[];
  slideId: string;
  step: number;                  // 0..maxStep on current slide
  maxStep: number;
  mode: MotionPlaybackMode;
  blackout: boolean;
  motionPaused: boolean;
  stillTimeMs: number | null;    // deterministic phase for exportStill captures
}>;

export type MotionAction =
  | { type: "next" }
  | { type: "prev" }
  | { type: "jump"; slideId: string; step?: number }
  | { type: "toggleBlackout" }
  | { type: "toggleMotionPaused" }
  | { type: "setMode"; mode: MotionPlaybackMode; stillTimeMs?: number | null };

export function reduceMotionState(state: MotionState, action: MotionAction): MotionState;
```

---

## 5. Module and file ownership map

| Area / Project | New or Modified Files | Primary Responsibility | Introduced In |
| --- | --- | --- | :-: |
| `src/CodeAlta.Plugin.Slides/` *(new)* | `CodeAlta.Plugin.Slides.csproj`, `SlidesPlugin.cs`, `SlidesArtifactType.cs`, `SlidesJsonContext.cs` | Built-in plugin registration (under `/libs/` in `CodeAlta.slnx`), `IArtifactType`, `theme` input slot, source-generated JSON | Slice 0–1 |
| `src/CodeAlta.Plugin.Slides/Markdown/` *(new)* | `SlidesMarkdownParser.cs`, `SlideBlockParser.cs`, `SlidesSourcePatcher.cs`, `SlidesAstModels.cs` | Markdig + SharpYaml stream parser, include resolver, UTF-8 byte-span splicer, structural guards, post-edit-hashed undo | Slice 0–2 |
| `src/CodeAlta.Plugin.Slides/Compile/` *(new)* | `SlidesCompiler.cs`, `SlideLayoutRecipes.cs`, `SlideThemes.cs`, `SlideHtmlSanitizer.cs`, `SlidesHtmlBundler.cs`, `SlidesThemeBinding.cs`, `SlidesDiagnostics.cs` | 8 layout recipes, 5 standalone themes, SVG/HTML sanitizer, self-contained slide HTML bundler, `design.deck-theme/v1` binding, `generated/*` + `index.html` emitter | Slice 1–3 |
| `src/CodeAlta.Plugin.Slides/Operations/` *(new)* | `SlidesOperations.cs`, `SlidesStructureOps.cs`, `SlidesEditOps.cs`, `SlidesThemeOps.cs`, `SlidesMotionOps.cs`, `SlidesBoardOps.cs` | All guarded `artifact.operate` handlers (`change-layout` in Slice 1, `detach-theme-keeping-look` in Slice 3, `apply-edits` atomic batch) | Slice 1–5 |
| `src/CodeAlta.Plugin.Slides/Export/` *(new)* | `SlidesPptxPackageWriter.cs`, `SlidesPptxExporter.cs`, `SlidesPptxTimingWriter.cs`, `SlidesPptxChartWriter.cs`, `SlidesPdfExporter.cs`, `SlidesHtmlExporter.cs`, `SlidesWebZipExporter.cs`, `SlidesNotesExporter.cs`, `SlidesVideoExporter.cs` | Pure C# OpenXML `.pptx` (`p:sp/p:txBody`, `a:tbl`, `asvg:svgBlip`, masters, placeholders, `p:timing`, `p159:morph`, native charts), 16:9 PDF, offline HTML, audience Web ZIP, notes, optional `.mp4` | Slice 0–5 |
| `src/CodeAlta.Browser/` *(modified + new)* | `Tools/PagePrinter.cs`, `Tools/PageLayoutExtractor.cs`, `Drivers/Cdp/CdpPage.cs` | Exact 16:9/4:3 PDF print options threaded through CDP + generic sealed Chromium DOM measurement & 2× PNG island capture | Slice 0–1 |
| `src/CodeAlta.Plugins.Abstractions/` + `src/CodeAlta.Artifacts/` *(modified)* | `ArtifactTypes.cs`, `ArtifactService.Inputs.cs`, `ArtifactService.cs`, `ArtifactBrowserServer.cs` | Atomic `OnInputsChangedAsync` hook, type-specific exporter `Id` precedence, frozen allowlisted audience snapshot route | Slice 1, 3 |
| `src/CodeAlta.Plugin.DesignSystem/` *(modified)* | `DesignSystemCompiler.cs` | Fix unresolved/wrong-type chart token IACVT bug (`rrkw`) + additive `--ds-slide-*` defaults | Slice 3 |
| `src/CodeAlta/Desktop/` *(modified + new)* | `DesktopPlugins.cs`, `Artifacts/DesktopArtifactViews.cs`, `Artifacts/DesktopArtifactContexts.cs`, `Artifacts/PresentationShowController.cs`, `Rpc/ArtifactsRpc.Comments.cs`, `Rpc/ArtifactsRpc.Inputs.cs`, `Rpc/ArtifactsRpc.Export.cs`, `Rpc/ArtifactsRpc.Present.cs`, `Rpc/BootRpc.cs`, `Windows/DesktopWindows.cs` | Plugin host wiring, audience route & zero-helper/zero-RPC enforcement, `StagePresence`, `TypeAnchor` comment threading, upgraded `artifacts.importAsset`, export options + preflight losses, dual-window Presenter Mode | Slice 1–4 |
| Host wiring & tests (`slnx`, `Tui`, `Cli`, `Node`, `Catalog`, `Orchestration`, `Tests`) *(modified + new)* | `CodeAlta.slnx` (`/libs/`), `CodeAltaBuiltInPlugins.cs`, `CliHost.cs`, `NodeBuiltInPlugins.cs`, `DesktopArchitectureTests.cs`, `DesktopPluginsTests.cs`, `DesktopUiToolsTests.cs`, `TerminalPluginHostTests.cs`, `SkillCatalogTests.cs`, `BuiltinSkills/artifact-slides/SKILL.md`, `prompts/agents/artifact-slides.prompt.md`, test-only AOT smoke harness | All 4 hosts via static factories, exact-list test updates, built-in skill & agent prompt, verified NativeAOT compatibility harness | Slice 0–1 |
| `src/CodeAlta/frontend/src/stage/` *(modified + new)* | `boardModel.ts`, `stageAdapter.ts`, `designSystemStageAdapter.ts`, `slidesStageAdapter.ts`, `StageNavigatorRail.tsx`, `SlideThumbnailCache.ts`, `ArtboardCanvas.tsx` | Generalized `StageHostAdapter`, lifted 512-item cap, virtualized still-thumbnail cache, filmstrip rail mode, frame-port-authenticated scoped patches, opt-in Slide Board | Slice 1–2, 5 |
| `src/CodeAlta/frontend/src/artifacts/slides/` *(new)* | `editor.tsx` (`artifact-slides-editor`), `SlidesFocusEditor.tsx`, `SlideNodeOverlay.tsx`, `SlideInsertBar.tsx`, `SlideSorter.tsx`, `NotesDrawer.tsx`, `PresenterView.tsx`, `motionReducer.ts` | Minimal editor from Slice 1 (upgraded to Blueprint v6 inspector in Slice 2, Motion tab in Slice 4), Focus canvas editor, inline text/table editing, bottom insert bar, sorter grid, notes/Markdown drawers, Speaker Console | Slice 1–4 |
| `src/CodeAlta/frontend/src/artifacts/` *(modified)* | `ArtifactTab.tsx`, `artifactBridge.ts`, `ArtifactExport.tsx`, `artifactHost.ts`, `lent/appModules.ts`, artifact helper script | Adapter-driven `ArtifactTab`, slide bridge protocol, `TypeAnchor` + `StagePresence` + `importAsset` host bindings, schema-driven export options & loss preflight UI | Slice 1–3 |

---

## 6. Detailed execution checklist (Slices 0–5)

### Slice 0 — Architecture Spike & Risk Elimination
*Goal: Prove the two highest-risk technical bets (byte-exact Markdown span patching + browser-measured pure C# OpenXML `.pptx`) on a realistic 6-slide fixture before building full UI chrome.*

- [x] **0.1 Scaffold `CodeAlta.Plugin.Slides` project & solution wiring**
  - Create `src/CodeAlta.Plugin.Slides/CodeAlta.Plugin.Slides.csproj` (`net11.0`, `Nullable`, `GenerateDocumentationFile`, `<InternalsVisibleTo Include="CodeAlta.Tests" />`, referencing `CodeAlta.Plugins.Abstractions`, `CodeAlta.Browser`, `Markdig`, `SharpYaml`, `AngleSharp`), add under `<Folder Name="/libs/">` in `src/CodeAlta.slnx`, and add `<ProjectReference>` to `src/CodeAlta.Tests/CodeAlta.Tests.csproj`.
  - Add `SlidesJsonContext` (source-generated `System.Text.Json`, zero reflection).
- [x] **0.2 Prototype Markdig slide stream parser & UTF-8 byte-span source patcher**
  - Implement `SlidesMarkdownParser` + `SlideBlockParser` (single top-level YAML frontmatter with duplicate-key/alias/depth guards, Markdig top-level `---` slide boundaries with delimiter ownership, `<!-- slide ... -->` attributes, `<!-- include src="slides/..." -->`, `::: notes|slot|block|frame|steps` containers, exact `SourceSpan` + SHA-256 content/structural hashes).
  - Implement `SlidesSourcePatcher.ReplaceTextSpan` & `PatchFrameAttributes` preserving BOM, uniform or mixed CRLF/LF endings, trailing newline, astral Unicode byte boundaries, and untouched sibling bytes.
- [x] **0.3 Add generic `PageLayoutExtractor` spike in `CodeAlta.Browser`**
  - Add `src/CodeAlta.Browser/Tools/PageLayoutExtractor.cs` reusing `PagePrinter`'s single-URL `OneDocument` sealed loopback proxy (`GateDocuments = true`, `GatesLoopback = true`—never serving arbitrary folders) to mount a single self-contained 1920×1080 HTML document produced by `SlidesHtmlBundler`.
  - Await bounded `document.fonts.ready` + image decode readiness (failing closed on timeout rather than silently proceeding), seek animations to finished state or `still=<ms>`, run a generic DOM/style probe returning `MeasuredDocumentLayout`, and capture clipped 2× PNGs for marked islands within an explicit pixel budget (`MaximumIslandPixels`).
- [x] **0.4 Prototype pure C# OpenXML `.pptx` writer**
  - Implement `SlidesPptxPackageWriter` using `System.IO.Compression.ZipArchive` + `System.Xml.XmlWriter` (zero reflection, keeping `DocumentFormat.OpenXml` test-only): emits `[Content_Types].xml`, `_rels/.rels`, `ppt/presentation.xml`, `ppt/theme/theme1.xml`, `ppt/slideMasters/slideMaster1.xml`, `ppt/slideLayouts/slideLayout1.xml` (with `<p:ph>` placeholders), `ppt/slides/slideN.xml` (**`p:sp/p:txBody`** for shapes, `p:graphicFrame/a:tbl` with `a:tc/a:txBody` for tables, `p:pic` with **`a:blip` PNG fallback + `asvg:svgBlip` extension**), and opt-in `ppt/notesSlides/notesSlideN.xml`.
  - Use unified single-scale EMU mapping: 1920×1080 → `12,192,000 × 6,858,000 EMU` (`1 px = 6,350 EMU`, `72 px = 36 pt`).
- [x] **0.5 Slice 0 stop/go proof gate (`src/CodeAlta.Tests/Artifacts/SlidesSpikeTests.cs`)** *(automated gates verified; manual desktop PowerPoint client check and PublishAot smoke harness tracked alongside Slice 3 cross-client rubric)*
  - Build a 6-slide mixed-source fixture (emphasized title, pipe table, shape, safe SVG orbit loop with `still=1500ms`, 2 matched frames, notes, bound theme).
  - Verify:
    1. Patching one emphasized word (`**smaller**` → `**shorter**`) leaves every unrelated SVG, CSS, and table byte identical.
    2. Exported `.pptx` passes `DocumentFormat.OpenXml.Validation.OpenXmlValidator` (test project only) AND namespace-qualified assertions on the exact intended objects: title shape has `p:sp/p:txBody`, table cells have `a:tc/a:txBody`, relationship chain `slide → slideLayout → slideMaster → theme1` + `<p:ph type="..." idx="..."/>` inheritance hold, looping SVG emits `a:blip` PNG fallback + `asvg:svgBlip` while its caption stays native `p:sp/p:txBody`, and `notesSlide` relationships appear **only** on the opted-in fixture.
    3. Test both installed Chromium and absent Chromium (`PagePrinter.IsAvailable == false` structural fallback path).
    4. Run a small test-only `PublishAot=true` smoke harness exercising `SlidesMarkdownParser`, `SlideHtmlSanitizer`, `SlidesJsonContext`, and `SlidesPptxPackageWriter` to prove NativeAOT/trimmer compatibility directly.
    5. Open the generated `.pptx` manually in desktop PowerPoint: confirm **zero repair prompt**, edit title & table cell, run **Reset Slide**, save, reopen, and verify typography wrap tolerances.

---

### Slice 1 — Author, Compile, View, Navigate, Audience-Safe Present & Basic Exports
*Goal: Ship a complete end-to-end usable `slides` artifact type across all CodeAlta hosts (Desktop, TUI, CLI, Node) with Focus + Filmstrip UI, minimal editor module so Desktop operations work cleanly, single/split/hybrid Markdown support, frozen audience-only Present mode, 16:9 PDF, offline HTML/Web ZIP, notes export, and starter AI skill.*

- [x] **1.1 Complete `SlidesCompiler` & deterministic outputs**
  - Implement `SlidesScene` models, 8 built-in `SlideLayoutRecipes`, 5 standalone `SlideThemes` (`editorial-dark`, `swiss-paper`, `midnight-tech`, `warm-canvas`, `high-contrast`), strict `SlideHtmlSanitizer` (allowlist tags/attrs, strip `<script>`, `on*=`, `<foreignObject>`, external `<use>`, remote URLs), `SlidesHtmlBundler` (resolving author-root `assets/...` separately from stylesheet-relative `inputs/theme/...` URLs without relaxing `frame-src 'none'`), and `@layer` CSS emitter.
  - Emit `generated/slides/<id>.html` (audience-safe, no notes, unmapped slots omitted), `generated/deck.json`, `generated/board.json`, standalone offline `index.html` (~8 KB keyboard/touch player, zero host RPC or notes), and 3-way drift receipt `generated/build.json`.
  - Keep last-good preview + exact file/line diagnostics when an external edit introduces invalid YAML/Markdown.
- [x] **1.2 Implement `SlidesArtifactType`, Slice 1 operations, minimal editor contribution & host registration**
  - Implement `CreateAsync` (`blank`, `starter`, `single-file` vs `multi-file`), `ValidateAsync`, `DescribeAsync`, `MigrateAsync`, and all Slice 1 staged operations: `get-deck`, `inspect`, `check-deck`, `insert-slide`, `duplicate-slides` (minting fresh IDs), `move-slides` (preserving IDs), `set-slide`, `delete-slides`, `change-layout` (preserving unmapped slots cleanly), `extract-slide`, `inline-slide`, `split-deck`, `merge-deck`, `set-notes`, `update-master`, `sync`.
  - Register minimal `{ name: "artifact-slides-editor", entry: "src/artifacts/slides/editor.tsx" }` in `src/CodeAlta/frontend/src/lent/appModules.ts` and wire `Editor = PluginScript.AppModule("artifact-slides-editor")` on `SlidesArtifactType.Contribution` in Slice 1 (showing Slide Layout, Tone, Skip, Chrome, and Deck settings) so `ArtifactsRpc.Editor.cs` (`EditedBy`) admits Desktop operations cleanly without weakening outside-copy or `TypeVersion` guards.
  - Register `SlidesPlugin` via static factories in all 4 hosts and update all exact-list test assertions:
    - `src/CodeAlta/CodeAlta.csproj` + `src/CodeAlta/Desktop/DesktopPlugins.cs`
    - `src/CodeAlta.Tui/CodeAlta.Tui.csproj` + `src/CodeAlta.Tui/App/CodeAltaBuiltInPlugins.cs`
    - `src/CodeAlta.Cli/CodeAlta.Cli.csproj` + `src/CodeAlta.Cli/CliHost.cs`
    - `src/CodeAlta.Node/CodeAlta.Node.csproj` + `src/CodeAlta.Node/NodeBuiltInPlugins.cs`
    - `src/CodeAlta.Desktop.Tests/DesktopArchitectureTests.cs`, `DesktopPluginsTests.cs`, `DesktopUiToolsTests.cs`, and `src/CodeAlta.Tests/TerminalPluginHostTests.cs`
- [x] **1.3 Core upgrade #1 (`PagePrintOptions` + CDP threading + type-specific exporter precedence) & Slice 1 exporters**
  - Extend `src/CodeAlta.Browser/Tools/PagePrinter.cs` and `src/CodeAlta.Browser/Drivers/Cdp/CdpPage.cs` (`PrintToPdfAsync`) with `PagePrintOptions` (`PaperWidthInches`, `PaperHeightInches`, `Margin*Inches`, `PrintBackground`, `ViewportWidth`, `ViewportHeight`).
  - Update `src/CodeAlta.Artifacts/ArtifactService.cs` (`GetExporters` and `ExportAsync`) so type-specific exporters (`Types.Contains(typeId)`) take precedence over generic (`Types = []`) exporters with the same `Id`.
  - Implement Slice 1 exporters (all `Types = ["slides"]`):
    - `SlidesPdfExporter` (`Id = "pdf"`, exact 16:9 / 4:3 zero-margin vector PDF + optional `handoutWithNotes`),
    - `SlidesHtmlExporter` (`Id = "html"`, single self-contained offline HTML stripping notes/skipped/review; refuses with guidance toward `slides-web-zip` if media exceeds inline budget),
    - `SlidesWebZipExporter` (`Id = "slides-web-zip"`, `FileExtension = ".zip"`, separate audience-only offline Web bundle—never writing ZIP bytes to `.html` and never leaking source `deck.md`/notes like whole-artifact `.alta-artifact.zip`),
    - `SlidesNotesExporter` (`Id = "notes"`, clean `.md` speaker script).
- [ ] **1.4 Core upgrade #2 (`StageHostAdapter`, lifted scale caps, filmstrip still cache) & Slice 1 Frozen Audience-Only Present** *(landed in `f11e3faec` + `08324a396`: `boardModel` 512 cap + v2 fields, `MaximumBoardJsonBytes` 1 MiB, `StageHostAdapter` + `ArtifactTab` refactor, `StageNavigatorRail` filmstrip mode, collapsible `NotesDrawer`, and frozen `/p/<showToken>/` audience snapshot + fullscreen `sandbox="allow-scripts"` Present overlay; remaining: apply 9 Slice 1B review findings below, `SlideThumbnailCache.ts` still previews, Markdown split drawer, and `ArtifactBrowserServer` audience route)*
  - **Slice 1B review hardening queue (from read-only review of `f11e3faec`):**
    1. *(P1)* Reject symlinks/reparse points in every component of `SlidesCompiler` / `SlidesMarkdownParser` input paths (`deck.css`, `inputs/theme/*.css`, Markdown) before reading + add isolation test.
    2. *(P1)* Ensure frozen `/p/<showToken>/` assets load inside opaque-origin `sandbox="allow-scripts"` iframe (relax CORP/CORS strictly on frozen route or inline captured assets) + verify image/font loading inside actual iframe.
    3. *(P1)* Publish audience snapshot only while owner view token is live under `DesktopArtifactViews`'s lock, and revoke dependent snapshots inside the shared view-removal/eviction path.
    4. *(P1)* Enforce per-show and total retained-byte budgets for frozen audience snapshots and transfer array ownership without copying.
    5. *(P2)* Validate artifact revision before publishing the frozen snapshot (discard/retry if modified mid-capture).
    6. *(P2)* Guard `ArtifactTab.tsx` `startPresent` against stale async replies after folder/host/tab change or unmount (generation + owner token).
    7. *(P2)* Move focus into Present iframe on entry, restore on exit, allow narrowly validated `Escape` exit signal from focused player, and replace `window.prompt` (`G` jump) with an in-page input.
    8. *(P2)* Fix `slidesStageAdapter.ts` to read `output.slideId` (`insert-slide`) and `output.createdIds` (`duplicate-slides`) and assert resulting selection in `stage.test.ts`.
    9. *(P2)* Prune `_audienceOrder` and `_shows` entries symmetrically on stop and capacity eviction.
  - Lift `boardModel.ts` cap (`128 → 512`) and `ArtifactsRpc.Inputs.cs` `MaximumBoardJsonBytes` (`256 KiB → 1 MiB`), and add `kind`, `railMode`, `slideIndex`, `skipped`, `section`, `hasNotes`, `stepCount`, `sourceFile`, `thumbnailKey`.
  - Create `src/CodeAlta/frontend/src/stage/stageAdapter.ts` (`StageHostAdapter`), `designSystemStageAdapter.ts`, and `slidesStageAdapter.ts`; refactor `src/CodeAlta/frontend/src/artifacts/ArtifactTab.tsx` to eliminate all hardcoded `view.typeId === "design-system"` branches.
  - Add `SlideFilmstrip` mode to `StageNavigatorRail.tsx` backed by `SlideThumbnailCache.ts` (virtualized still thumbnails keyed by `(slideContent, theme, fontAssets, viewport, motionPhase)` with offscreen/stale cancellation—NOT one live iframe per card), slide numbers, section headers, skip slash badge, hover `+` insert, drag-reorder, multi-select, and `⋯` menu (Duplicate / Skip / Change Layout / Extract-Inline / Open Markdown / Delete).
  - Add collapsible `NotesDrawer` below the focused 16:9 canvas and one-click `</>` Markdown source split drawer (reusing `MarkdownEditor`).
  - Build the **frozen allowlisted audience snapshot boundary** in `ArtifactBrowserServer.cs`, `DesktopArtifactViews.cs`, and `PresentationShowController.cs` (single-window fullscreen Present in Slice 1: `Space`/`→`/`←`/`B` blackout/`G` jump/`Esc`), physically refusing `deck.md`, `slides/*.md`, `::: notes`, skipped slides, `review/`, unreferenced assets, Desktop helper script, and host RPC—including after background edits or stopping the show. Keep skipped-slide previews strictly inside the author view.
- [x] **1.5 Built-in `artifact-slides` skill & agent prompt**
  - Create `src/CodeAlta.Catalog/BuiltinSkills/artifact-slides/SKILL.md` (presentation craft, 1920×1080 safe area, `deck.md` grammar, static-first motion, guarded ops, honest export reporting) and `src/CodeAlta.Orchestration/content/prompts/agents/artifact-slides.prompt.md`.
  - Update `src/CodeAlta.Catalog.Tests/SkillCatalogTests.cs` built-in skill assertions.
- [ ] **1.6 Slice 1 verification & stop/go gate** *(automated parser/compiler/ops/exporter/isolation/129+300-slide tests green; remaining: live Debug `--dev` visual validation once `NotesDrawer` & `SlideThumbnailCache` land)*
  - Automated tests (`SlidesParserTests`, `SlidesCompilerTests`, `SlidesOperationTests`, `SlidesAudienceIsolationTests`, `stage.test.ts`):
    - Single/split/hybrid decks produce identical semantic snapshots; no-op compile writes 0 source bytes.
    - Grammar torture suite: `---` inside fenced code, multiline HTML comments, nested containers, fenced notes, Setext headings; duplicate YAML keys/aliases/depth limits; mixed LF/CRLF; BOM; astral Unicode; reserved OS device names & case-insensitive ID/file collisions; occupied include targets.
    - Type-specific exporter precedence (`pdf`/`html` on `slides` vs `page`) and separate `slides-web-zip` isolation.
    - **Audience boundary sentinel test:** verify `deck.md`, `slides/*.md`, notes sentinel, skipped-slide sentinel, review sentinel, unreferenced asset, Desktop helper, and RPC endpoints are all unreachable on the Slice 1 Present route (including after a live edit or show stop), in `generated/slides/*.html`, offline HTML, `slides-web-zip`, and default PDF.
    - Cold/warm filmstrip responsiveness test on 50–100 slides plus completeness test at 129 slides.
  - Validate visually in Debug `--dev` (`codealta-dev`) across Filmstrip, Focus, minimal right editor, Notes drawer, Markdown split, and Present.

---

### Slice 2 — Direct Canvas Editing, Quick-Insert Bar, Sorter, Blueprint Inspector & AI Co-Editing
*Goal: Deliver fast, writing-desk direct visual editing (Keynote / Pitch ergonomics) while keeping Markdown clean, diffable, and concurrency-safe with side-by-side AI sessions.*

- [ ] **2.1 Core upgrades #3, #4, #5 (Authenticated Bridge Scoping, `artifacts.context` + `TypeAnchor`, Upgraded `artifacts.importAsset`)**
  - Add `targetBoardId?: string` (respecting `"__focused__"` in Focus mode) and `frameRects` to `ArtifactPreviewPatch` (`artifactBridge.ts`, `ArtboardCanvas.tsx`), and authenticate inbound slide interaction messages (`nodeRects`, `hitTest`, `inlineCommit`) by verified `MessageEvent.source` / frame port + expected revision—never trusting a page-asserted `boardId`.
  - Extend `DesktopArtifactContexts.Shown` (which already carries `Dirty` and `Selection`) with bounded `StagePresence` via `[NeoRpcMethod("context")]` in `src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Comments.cs` (secret-scanned via `LooksSecret`, labeled untrusted data, never including speaker notes or uncommitted draft text).
  - Thread persisted `TypeAnchor` (`ArtifactReview.cs`) end-to-end through `ArtifactsRpc.Comments.cs` (`ArtifactCommentRequest` & thread responses), `artifactHost.ts`, `BootRpc.cs` (`DesktopJsonContext`), generated NeoAstra client (`CodeAlta.csproj`), and the shipped artifact helper script.
  - Upgrade existing `[NeoRpcMethod("importAsset")]` in `src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Inputs.cs` (do NOT create a duplicate endpoint): support trusted drop/picker handles, bounded streaming reads, media extension/size support aligned with `ArtifactArchiveLimits` (32 MiB/file; `.gif`, `.mp4`, `.webm`), and immutable SHA-256 deduplication / collision-safe naming (`<slug>-<shortHash>.<ext>`) so identically named imports never overwrite referenced bytes or silently upgrade `assets/catalog.json` redistribution rights.
- [ ] **2.2 Direct editing, `beforeHash` / disjoint rebase, post-edit undo & batch operations**
  - Implement `replace-text`, `set-cell`, `insert-block`, `delete-nodes`, `set-frames` (`HotApply = true`), `promote-to-frame`, `return-to-flow`, `set-node-style` (`HotApply = true`), `save-layout` (stripping all sample content/notes/comments), and atomic `apply-edits(actions[], dryRun?)`.
  - Wire caller-side **disjoint rebase once** on `ArtifactConflictException(currentRevision)` in the Desktop edit-dispatch layer (`ArtifactTab` / `ArtifactsRpc.Editor`): re-read `currentRevision`, retry once with original `beforeHash` + `StructuralGuardSha256`; inside `SlidesSourcePatcher`, verify both before applying, else return `conflict.spanChanged` with a *Theirs / Your draft / Source diff* UI while preserving the user's draft.
  - Guard every `ArtifactUndoOperation` with its **post-edit** `beforeHash` and revision pin so failed batches or stale inverses touch zero bytes; open the Markdown source drawer instead of flattening if an inline edit crosses incompatible Markdown structure.
- [ ] **2.3 `SlidesFocusEditor`, `SlideNodeOverlay`, `SlideInsertBar` & `SlideSorter`**
  - Build `src/CodeAlta/frontend/src/artifacts/slides/SlidesFocusEditor.tsx` & `SlideNodeOverlay.tsx`: click selects node (`data-alta-id`), double-click / `Enter` opens aligned trusted inline text/table-cell editor (preserving IME composition, UTF-16 ↔ UTF-8 astral offsets, escaped table pipes, and plain-text default paste), drag border/8-handles moves/resizes `::: frame` in logical CSS pixels with safe-margin & peer snap guides (`boardLayout.ts`), Arrow/Shift+Arrow nudges, drag-and-drop image/video upload via upgraded `artifacts.importAsset`.
  - Build `SlideInsertBar.tsx` (floating bottom Blueprint pill bar, `z-index < 20`): **Text**, **Image**, **Shape** (rect/rounded/ellipse/diamond/arrow/line/connector), **Table** (grid picker), **`+ More`** (Video, Icon, Mermaid/SVG, KaTeX Math; hide Data Chart until Slice 5), divider, **Comment** (passing `TypeAnchor: { slideId, nodeId?, step? }`), and context-aware **`✦ Ask AI`** (*This slide / Selected N slides / Selected element*).
  - Build `SlideSorter.tsx`: sectioned virtualized grid backed by `SlideThumbnailCache.ts` (zero iframe-per-card flood) with multi-slide `Shift`/`Ctrl` selection, drag-and-drop sequence reordering across sections, inline section headers, and batch Skip / Duplicate / Delete.
- [ ] **2.4 Upgrade `artifact-slides-editor` to full Blueprint v6 Property Inspector**
  - Reuse `src/CodeAlta/frontend/src/inspector/` (`InspectorPrimitives`, `usePropertyGesture`, 4-state `inherit | token | literal | none`, mixed multi-selection, 60 fps `preview → single commit` + `Ctrl+Z` undo):
    - *No selection:* Slide tab (layout gallery + visible Unslotted Content tray, tone/background, transition, skip, chrome toggles) + Deck Master tab (header/footer/logo/number, aspect 16:9/4:3, theme/Design System binding).
    - *Text / Table cell:* Role, font family, size/weight/line-height/spacing, color-token picker + live WCAG contrast badge, alignment, reset override.
    - *Frame / Shape / Image / Video:* X/Y/W/H, aspect lock, fill/stroke/radius/opacity/shadow, cover/contain/crop, alt text / decorative, video poster/loop, explicit *Picture in PPTX* indicator where applicable.
    - *SVG / Mermaid island:* Frame controls + *Edit diagram source* button + `still=<ms>` / `poster=` preview (no fake SVG path controls).
- [ ] **2.5 Slice 2 verification & stop/go gate**
  - Automated `.NET` + frontend tests + live Debug `--dev` validation:
    - Concurrent AI edit on slide B + human edit on slide A both commit cleanly via single-retry disjoint rebase; same-field collision displays diff without losing IME input; external-process write race and stale-inverse undo touch zero bytes.
    - Asset collision test: importing a second file with an existing filename cannot overwrite referenced bytes or upgrade `assets/catalog.json` rights; 20–30 MiB clip import & edit latency measured early.
    - Extract → move → undo restores exact bytes; unmapped slots survive save/undo/switch-back; inline `TypeAnchor` comments & keyboard focus survive slide reordering; `save-layout` contains zero sample text/notes/comments.

---

### Slice 3 — Optional Design System Binding & Production Editable `.pptx` Export
*Goal: Connect `slides` seamlessly to CodeAlta's `design-system` ecosystem and deliver production-grade, client-tested editable PowerPoint export with honest, revision-bound preflight loss receipts.*

- [ ] **3.1 Core upgrade #6 (`IArtifactType.OnInputsChangedAsync`)**
  - Add default `ValueTask OnInputsChangedAsync(ArtifactTypeContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;` to `src/CodeAlta.Plugins.Abstractions/Artifacts/ArtifactTypes.cs`.
  - Invoke **once** inside `ArtifactFolderChange.ApplyAsync` in `BindInputAsync` (automatically covering `ArtifactReferenceService.UpdateInputAsync`—no double compile!) and `DetachInputAsync` (`src/CodeAlta.Artifacts/ArtifactService.Inputs.cs`), right before `RefuseIfChangedSince`, with non-reentrancy enforced (no calling back into `ArtifactService` under `FilePathLocks`). `CreateAsync` already materializes `inputs/` before calling `IArtifactType.CreateAsync`.
- [ ] **3.2 Core upgrade #7 (Fix `EmitSlidesCss` per-mode paint validation bug `rrkw` & enrich `design.deck-theme/v1`)**
  - Fix `src/CodeAlta.Plugin.DesignSystem/DesignSystemCompiler.cs` (`EmitSlidesCss`) so unresolved dotted token paths AND existing tokens of the wrong type in `chartSeries` are validated per mode (`light` and `dark`) and omitted with a diagnostic rather than emitted as invalid CSS colors.
  - Emit additive `--ds-slide-surface`, `--ds-slide-surface-alt`, `--ds-slide-ink`, `--ds-slide-ink-muted`, `--ds-slide-accent`, `--ds-slide-on-accent`, `--ds-slide-border`, and `--ds-slide-font-*` role defaults in `EmitSlidesCss` + unit tests in `DesignSystemTests.cs`.
- [ ] **3.3 Wire optional `theme` slot (`design.deck-theme/v1`) & safe detach flows in `CodeAlta.Plugin.Slides`**
  - Declare `InputSlots = [theme -> design.deck-theme/v1, Required = false, MaxCount = 1]`.
  - Implement `SlidesThemeBinding` + `OnInputsChangedAsync` to validate every resolved paint/font **per mode** (`light` and `dark`) in `inputs/theme/tokens.json` & `slides.css` (rejecting wrong-type tokens and legacy invalid pins—never relying on CSS `var(..., fallback)` to rescue invalid values), wrap provider CSS explicitly in `@layer ds-tokens` and `@layer ds-slides`, resolve provider-relative font/asset URLs safely, map provider `deck.json` master layouts/tones to Slides recipes, and recompile deterministically without silently resizing fixed canvas dimensions.
  - Implement **Detach & return to standalone** (standard `DetachInputAsync` → `OnInputsChangedAsync`) AND **Detach & keep current look** (`detach-theme-keeping-look` pre-removal staged operation that reads `inputs/theme/` BEFORE deletion, checks redistribution rights, copies only used redistributable roles/assets into `deck.css` + `assets/`, and then detaches the `theme` slot), plus upstream refresh diff preview in the Deck Master inspector.
  - Add contextual slide contrast, reading-order, and post-font-change overflow checks in `check-deck` (flagging non-uniform photo backdrops as *"needs visual check"* rather than fabricated ratios).
- [ ] **3.4 Core upgrade #8 (Desktop Export Options & Revision-Bound Preflight Loss UI)**
  - Extend `ArtifactExportFormat` in `src/CodeAlta/Desktop/Rpc/ArtifactsRpc.Export.cs` to expose `Description` and `OptionsSchema`, accept validated `JsonElement? Options` + `ExpectedRevision` in `ExportAsync` → `WriteAsync`, preserve structured `ArtifactProblem` targets as bounded/paged `ArtifactExportLoss[]` + `TotalLossCount` (removing silent 20-item drop), preserve existing `ArtifactSecretScanner` consent flow, and add `previewExport` RPC bound to `(Revision, Format, IncludeReview, Options)`.
  - Update `src/CodeAlta/frontend/src/artifacts/ArtifactExport.tsx` to render schema-driven Blueprint export options (`Profile: Editable Deck | Visual Copy | Strict Editable`, `Include speaker notes`, `Include skipped slides`; hide `Include build steps` until Slice 4) and display the per-slide preflight loss receipt before confirming export (refusing Strict Editable before writing bytes).
- [ ] **3.5 Production `SlidesPptxExporter` (`Editable` / `Visual Copy` / `Strict` + Offline Fallback)**
  - Wire `SlidesHtmlBundler` + `PageLayoutExtractor` + `SlidesPptxPackageWriter` into `SlidesPptxExporter` (`ArtifactExporterContribution`, `Id = "pptx"`, `Types = ["slides"]`, `OptionsSchema`).
  - Support native `theme1.xml` palette/fonts, `slideMaster1.xml` (header/footer/logo/slide-number placeholders), `slideLayout*.xml` (`<p:ph>` placeholder bindings so *Reset Slide* works), native `p:sp/p:txBody`, `a:tbl`, `p:pic` (crops/radius/alt + `asvg:svgBlip` with PNG fallback), `p:cxnSp` connectors, `show="0"` for opted-in skipped slides, opt-in `notesSlide*.xml`, `Visual Copy` full-slide 2× picture + notes profile (requires Chromium), `Strict Editable` preflight gate (refuses cleanly if any node falls back or Chromium is unavailable), and explicitly labeled pure-C# AST structural fallback when Chromium is absent.
- [ ] **3.6 Slice 3 verification & stop/go gate**
  - Automated tests (`ArtifactInputsTests`, `DesignSystemTests`, `SlidesPptxExportTests`, `ArtifactsRpcTests`):
    - Pin → mutate provider → verify deck unchanged → preview & update pin while local overrides survive; disconnect provider & open offline; verify both **Detach & return** and **Detach & keep current look** (respecting non-redistributable assets); test legacy invalid-paint pin handling per mode.
    - Privacy sentinel check across **every** part of default `.pptx` (all XML parts, `docProps/core.xml`, images, relationships—zero notes/skipped/review leaks).
    - Test both installed and absent Chromium behavior for Editable, Visual Copy, and Strict profiles.
  - Cross-client PPTX rubric (manually record verified client versions, native object counts, per-node loss reasons, and numeric wrap/clipping tolerances ≤ 1 line delta / 0 unintended clipping): open exported fixtures in PowerPoint (Windows & macOS), PowerPoint Web, and LibreOffice Impress; confirm **zero repair prompt**, edit native titles/tables, edit master logo + run **Reset Slide**, test missing-font substitution wrap, save, and reopen.

---

### Slice 4 — 4-Tier Motion, Living Diagrams & Dual-Window Speaker View
*Goal: Deliver smooth, accessible animations (including living SVG diagrams and Magic Move) and upgrade the Slice 1 audience snapshot boundary into a zero-leak dual-window Speaker View for live talks.*

- [ ] **4.1 Unified Motion State Machine & Player Runtime**
  - Implement pure deterministic `reduceMotionState` (`motionReducer.ts`) shared by Focus `▶ Preview Motion`, Presenter, and Export still captures.
  - Support all 4 motion tiers:
    1. **Arrival:** `enter=fade|rise|pop|slide-in|grow` + `delay`/`duration` + scoped `deck.css` `@keyframes` (base CSS = final resting pose).
    2. **Click Builds:** `step=1..N` + `::: steps` + `.fragment` alias with 3 explicit states (`hidden` excluded from live a11y tree, `current`, `past` dimmed and normalized in static prints).
    3. **Transitions & Magic Move:** `transition="none|fade|push|magic"` + explicit `match="<key>"` FLIP interpolation (duplicate/broken pairs warn and degrade to `fade`); `Duplicate for Magic Move` rail command.
    4. **Living Diagrams:** Safe inline `<svg>` (`<animate>`, `<animateMotion>`, `<animateTransform>`) + scoped CSS loops, paused in thumbnails/background, deterministic `still=<ms>` / `poster=` phase capture (seeking SVG/Web Animations timeline before stripping SMIL), `prefers-reduced-motion` static fallback, global **Pause motion** toggle, and WCAG ≤ 3 flashes/sec validator in `check-deck`.
  - Add Motion tab in `artifact-slides-editor` (entrance preset, delay/duration, reorderable click-step groups, Magic Move pair inspector, in-place `▶ Preview Motion`) and expose `Include build steps` / `One slide per build step` in `SlidesPptxExporter` & `SlidesPdfExporter` options.
- [ ] **4.2 Native PPTX `p:timing` & Verified `p159:morph` Emission**
  - Implement `SlidesPptxTimingWriter` to emit native `<p:timing>` `mainSeq` on-click groups targeting exact emitted shape IDs for build steps (plus optional *1 slide per build step* mode for PDF & PPTX handouts).
  - Emit `<p:transition>` on the **incoming** slide (`p:fade`, `p:push`), and emit `<mc:AlternateContent><mc:Choice Requires="p159"><p:transition><p159:morph option="byObject"/></p:transition></mc:Choice><mc:Fallback><p:transition><p:fade/></p:transition></mc:Fallback></mc:AlternateContent>` with PowerPoint `!!<match>` object names when adjacent matched objects share compatible native types (falling back cleanly to `fade` with a receipt note otherwise).
- [ ] **4.3 Dual-Window Speaker View (`PresentationShowController` + `DesktopWindows`)**
  - Extend `src/CodeAlta/Desktop/Artifacts/PresentationShowController.cs` + `ArtifactsRpc.Present.cs` + `DesktopWindows.cs` on top of Slice 1's frozen audience snapshot route:
    - Single-monitor safe default: audience-only fullscreen.
    - Multi-monitor: host display picker with *"Share audience window only"* badge, secondary audience window explicitly created **without** application RPC binding (`DesktopWindows`) pointing strictly at the frozen audience route, and `PresenterView.tsx` Speaker Console (current slide/step, next step/slide preview, notes, elapsed timer, `B` blackout, `G` jump, pause motion, *"New draft saved — restart show"* banner when background edits occur).
    - External monitor disconnect immediately blanks/stops the show and invalidates the audience route token.
- [ ] **4.4 Slice 4 verification & stop/go gate**
  - Automated state-machine tests (`motionReducer.test.ts`), deterministic `still=1500ms` capture repeatability test, dual-window audience-route isolation tests (including post-edit, stop, and display-disconnect revocation), PPTX `p:timing` (asserting target shape IDs exist) + incoming-slide `p159:morph` + older-reader fade fallback verification in PowerPoint & LibreOffice Impress, and two-monitor connect/disconnect manual test in Debug `--dev`.

---

### Slice 5 — Opt-In Spatial Storyboard, Native Editable Charts & Scale Hardening
*Goal: Unlock CodeAlta's spatial IDE capabilities (`Board` storyboard, native Excel-backed PowerPoint charts) and harden performance for 300-slide / large-media decks.*

- [ ] **5.1 Opt-in `Board` Spatial Storyboard (`storyboard.yaml`)**
  - Wire CodeAlta's existing `ArtboardCanvas` (`Board` mode) for Slides: slides render as fixed-aspect cards (backed by `SlideThumbnailCache.ts`) with visible sequence badges (`1`, `2`, `SKIP`) and section lanes; marquee select, snap guides, align, distribute, and auto-arrange persist x/y coordinates strictly to `storyboard.yaml` **without mutating `deck.md` presentation order**.
  - Add explicit **"Apply board selection as deck order…"** dialog showing an exact before/after sequence preview before running `apply-storyboard-order`.
- [ ] **5.2 Data-Backed Native Charts (`::: chart`) & PowerPoint *Edit Data* Export**
  - Add a structured `::: chart` Markdown block (inline YAML/CSV table primary; optional `data.table/v1` input binding when a provider plugin is present, not a shipping dependency) rendered cleanly via Vega-Lite / SVG in the browser using Design System `--ds-chart-1..6` tokens, and enable the Data Chart entry in `SlideInsertBar`.
  - Implement `SlidesPptxChartWriter` to emit genuine OpenXML chart parts (`ppt/charts/chartN.xml` + embedded `.xlsx` workbook in `ppt/embeddings/`) with matching cached series values so PowerPoint's native **Edit Data → change value → save → reopen** works cleanly (with explicit vector fallback receipt for unsupported chart kinds), and extend privacy sentinel tests to scan embedded `.xlsx` workbooks.
- [ ] **5.3 Scale & Large-Media Benchmarking (`ArtifactFolderChange` & Completeness Gates)**
  - Run automated performance & **completeness** benchmarks on synthetic 10 / 129 / 300-slide decks (verifying all 129 and 300 slides load cleanly with zero silent truncation) and a 30 MiB `.mp4` video deck: measure p50/p95 drag-to-paint latency, commit latency, bytes staged, mounted iframe count (must stay bounded to 1 active + preload budget), and memory high-water mark.
  - Only if measured commit latency exceeds target thresholds on 30 MiB clips, implement touched-file staging for immutable content-addressed `assets/` inside `ArtifactFolderChange` (preserving atomicity, locks, crash recovery, and path checks—never hard-linking mutable files into the recovery backup).
- [ ] **5.4 Optional Non-Blocking Video Export (`.mp4`) & Documentation**
  - Keep optional local-`ffmpeg` frame-stepped `SlidesVideoExporter` strictly deferred/opt-in (never a release gate; driven by explicit per-step durations or recorded rehearsal timestamps, never real-time screen scraping).
  - Add user guide documentation under `site/` (following `doc/development-guide.md#documentation` and `doc/site-screenshots.md`).

---

## 7. Cross-cutting verification & quality gates

Every slice adheres to `AGENTS.md` and `doc/development-guide.md`:
- **Build & Test:** Run `dotnet build -c <Config>`, then `dotnet test -c <Config> --no-build` and `cd src/CodeAlta/frontend && npm test` in parallel as background jobs after each slice (remembering to build `-c Debug` while Release `alta.exe` is running, and never running `dotnet test` build while `npm test` runs).
- **NativeAOT / Trimming Compatibility:** Per `AGENTS.md`, `CodeAlta.Plugin.Slides` and any core changes must stay NativeAOT/trimmer-compatible (`JsonSerializerContext`, reflection-free parsing, explicit `XmlWriter` OpenXML emission) even though CodeAlta loads external plugins dynamically at runtime. Built-in plugins register via static factories, `DocumentFormat.OpenXml` stays test-only, and a small test-only `PublishAot=true` smoke harness proves compatibility for Markdig/SharpYaml/AngleSharp/OpenXML directly.
- **Desktop Live Verification:** Verify every UI slice visually and interactively in a `--dev` instance via `codealta-dev` (checking layout, hover menus, light/dark themes, keyboard shortcuts, and console errors).
- **Commit Discipline:** Commit after each self-contained logical slice on a feature branch using dotnet-releaser prefixes (`Add`, `Enhance`, `Fix`, `Refactor`, `Add test`) and `Co-authored-by: CodeAlta <noreply@codealta.io>`.
