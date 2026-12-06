import { syntaxTree } from "@codemirror/language";
import { EditorSelection, Facet, RangeSetBuilder, StateEffect, StateField, type EditorState } from "@codemirror/state";
import { Decoration, EditorView, WidgetType, type DecorationSet } from "@codemirror/view";
import type { ReactNode } from "react";
import { isVegaLiteLanguage } from "../vegaLite/vegaLite";
import { markdownLinkHandlerFacet, markdownReadModeFacet, pointerSelectingField } from "./livePreview";
import { markdownEquationHandlerFacet } from "./markdownEquation";
import {
  findDisplayMathBlocks,
  findFrontMatter,
  isRangeActive,
  overlapsAny,
  parseFencedCodeInfo,
  parseGfmAlertBlockquote,
  parseInlineImage,
  trimTrailingColonFenceFromTable,
  type SourceRange,
} from "./markdownParser";
import type { WidgetPortalRegistry } from "./portalRegistry";
import {
  CodeBlockWidget,
  FrontMatterWidget,
  GfmAlertWidget,
  HtmlBlockWidget,
  ImageBlockWidget,
  MathBlockWidget,
  MermaidBlockWidget,
  VegaLiteBlockWidget,
} from "./RichBlockWidgets";
import { TableWidget } from "./TableWidget";

/** Supplies the React portal registry to CodeMirror rich block widgets. */
export const portalRegistryFacet = Facet.define<WidgetPortalRegistry | null, WidgetPortalRegistry | null>({
  combine: values => values.find(v => v !== null) ?? null,
});

/** Effect to temporarily show a GFM table in raw Markdown pipe syntax until the cursor leaves it. */
export const setRawTableRangeEffect = StateEffect.define<SourceRange | null>();

const rawTableRangeField = StateField.define<SourceRange | null>({
  create: () => null,
  update(value, tr) {
    let next = value;
    if (next && tr.docChanged) {
      const mappedFrom = tr.changes.mapPos(next.from, 1);
      const mappedTo = tr.changes.mapPos(next.to, -1);
      next = mappedTo >= mappedFrom ? { from: mappedFrom, to: mappedTo } : null;
    }
    for (const effect of tr.effects) {
      if (effect.is(setRawTableRangeEffect)) next = effect.value;
    }
    // Automatically return to interactive React table once the cursor leaves the raw table
    if (next && !isRangeActive(tr.state.selection, next.from, next.to)) {
      return null;
    }
    return next;
  },
});

let nextPortalId = 1;

/** Generic CM6 block widget that mounts a React element into the host editor's `WidgetPortalRegistry`. */
class ReactPortalBlockWidget extends WidgetType {
  constructor(
    readonly blockKey: string,
    readonly cacheKey: string,
    readonly renderFn: (view: EditorView) => ReactNode,
    readonly ignoreAllEvents = true,
    readonly inlineHost = false,
  ) {
    super();
  }

  eq(other: ReactPortalBlockWidget): boolean {
    return this.cacheKey === other.cacheKey && this.inlineHost === other.inlineHost;
  }

  toDOM(view: EditorView): HTMLElement {
    const container = document.createElement(this.inlineHost ? "span" : "div");
    container.className = this.inlineHost ? "ca-md-portal-inline-host" : "ca-md-portal-host";
    const registry = view.state.facet(portalRegistryFacet);
    if (registry) {
      const id = `md-portal-${nextPortalId++}`;
      container.dataset.portalId = id;
      container.dataset.blockKey = this.blockKey;
      registry.mount(id, container, () => this.renderFn(view));
    }
    return container;
  }

  updateDOM(dom: HTMLElement, view: EditorView): boolean {
    // Only reuse DOM & React component state when it represents the same logical block identity
    if (dom.dataset.blockKey !== this.blockKey) return false;
    const registry = view.state.facet(portalRegistryFacet);
    const id = dom.dataset.portalId;
    if (registry && id) {
      registry.mount(id, dom, () => this.renderFn(view));
      return true;
    }
    return false;
  }

  destroy(dom: HTMLElement): void {
    const id = dom.dataset.portalId;
    if (id && this.registryRef) {
      this.registryRef.unmount(id);
    }
  }

  private registryRef: WidgetPortalRegistry | null = null;

  attachRegistry(registry: WidgetPortalRegistry | null): this {
    this.registryRef = registry;
    return this;
  }

  ignoreEvent(): boolean {
    return this.ignoreAllEvents;
  }
}

function focusRange(view: EditorView, pos: number) {
  const clamped = Math.max(0, Math.min(view.state.doc.length, pos));
  view.dispatch({
    selection: EditorSelection.cursor(clamped),
    scrollIntoView: true,
  });
  view.focus();
}

/** Verifies the exact Table AST node at `[from, to)` (after trimming any trailing `:::` fence) still matches `expectedRaw` before mutating. */
function verifyExactTableRange(state: EditorState, from: number, to: number, expectedRaw: string): SourceRange | null {
  const doc = state.doc;
  if (from < 0 || to > doc.length || from > to) return null;
  if (doc.sliceString(from, to) !== expectedRaw) return null;
  let node = syntaxTree(state).resolveInner(from, 1);
  while (node && node.name !== "Table") {
    if (!node.parent) return null;
    node = node.parent;
  }
  if (!node || node.from !== from) return null;
  const trimmed = trimTrailingColonFenceFromTable(doc, node.from, node.to);
  if (trimmed.to !== to) return null;
  return { from: trimmed.from, to: trimmed.to };
}

function buildRichBlockDecorations(state: EditorState): DecorationSet {
  const doc = state.doc;
  const selection = state.selection;
  const readMode = state.facet(markdownReadModeFacet);
  const readOnly = readMode || state.readOnly;
  const registry = state.facet(portalRegistryFacet);
  const rawTableRange = state.field(rawTableRangeField, false) ?? null;

  if (!registry) return Decoration.none;

  type Entry = { from: number; to: number; deco: Decoration };
  const entries: Entry[] = [];
  const excludedRanges: SourceRange[] = [];

  // 1. Leading YAML front matter
  const fm = findFrontMatter(doc);
  if (fm) {
    excludedRanges.push({ from: fm.from, to: fm.to });
    const active = !readMode && isRangeActive(selection, fm.from, fm.to);
    if (!active) {
      const widget = new ReactPortalBlockWidget(
        `fm:${fm.from}`,
        `fm:${fm.from}:${fm.to}:${fm.body}:${readOnly}`,
        view => (
          <FrontMatterWidget
            body={fm.body}
            readOnly={readOnly}
            onEditSource={() => focusRange(view, Math.min(fm.to, fm.from + 4))}
          />
        ),
      ).attachRegistry(registry);
      entries.push({ from: fm.from, to: fm.to, deco: Decoration.replace({ widget, block: true }) });
    }
  }

  // 2. Walk Lezer AST for Tables, Fenced Code (Mermaid, Vega-Lite, Code), GFM Alerts, and standalone Images
  const tree = syntaxTree(state);
  const fencedRanges: SourceRange[] = [];

  tree.iterate({
    enter(node) {
      const { name, from, to } = node;
      if (fm && from >= fm.from && to <= fm.to) return false;

      // GFM Table -> Full Interactive React Table Editor (unless explicitly toggled to raw Markdown)
      if (name === "Table") {
        const trimmedTable = trimTrailingColonFenceFromTable(doc, from, to);
        const tFrom = trimmedTable.from;
        const tTo = trimmedTable.to;
        const raw = trimmedTable.raw;
        excludedRanges.push({ from: tFrom, to: tTo });
        const isRaw = !readMode && rawTableRange !== null && rawTableRange.from <= tTo && rawTableRange.to >= tFrom;
        if (!isRaw) {
          const tableIndex = doc.lineAt(tFrom).number;
          const widget = new ReactPortalBlockWidget(
            `table:${tableIndex}`,
            `table:${tFrom}:${tTo}:${raw}:${readOnly}`,
            view => (
              <TableWidget
                key={`tbl:${tableIndex}`}
                raw={raw}
                readOnly={readOnly}
                onCommit={nextMarkdown => {
                  if (view.state.readOnly || view.state.facet(markdownReadModeFacet)) return;
                  const liveRange = verifyExactTableRange(view.state, tFrom, tTo, raw);
                  if (!liveRange) return;
                  view.dispatch({
                    changes: { from: liveRange.from, to: liveRange.to, insert: nextMarkdown },
                    userEvent: "input.table",
                  });
                }}
                onDeleteTable={() => {
                  if (view.state.readOnly || view.state.facet(markdownReadModeFacet)) return;
                  const liveRange = verifyExactTableRange(view.state, tFrom, tTo, raw);
                  if (!liveRange) return;
                  const endWithNewline = liveRange.to < view.state.doc.length && view.state.doc.sliceString(liveRange.to, liveRange.to + 1) === "\n"
                    ? liveRange.to + 1
                    : liveRange.to;
                  view.dispatch({
                    changes: { from: liveRange.from, to: endWithNewline, insert: "" },
                    selection: EditorSelection.cursor(liveRange.from),
                    userEvent: "delete.table",
                  });
                  view.focus();
                }}
                onSwitchToRaw={() => {
                  if (view.state.readOnly || view.state.facet(markdownReadModeFacet)) return;
                  const liveRange = verifyExactTableRange(view.state, tFrom, tTo, raw);
                  if (!liveRange) return;
                  view.dispatch({
                    effects: setRawTableRangeEffect.of(liveRange),
                    selection: EditorSelection.cursor(liveRange.from),
                  });
                  view.focus();
                }}
                onExitAbove={() => {
                  const before = Math.max(0, tFrom - 1);
                  focusRange(view, before);
                }}
                onExitBelow={() => {
                  const after = Math.min(view.state.doc.length, tTo + 1);
                  focusRange(view, after);
                }}
                onOpenLink={(url, e) => {
                  const handler = view.state.facet(markdownLinkHandlerFacet);
                  handler?.(url, e.nativeEvent);
                }}
                registerFlusher={fn => registry.registerFlusher(fn)}
              />
            ),
          ).attachRegistry(registry);
          entries.push({ from: tFrom, to: tTo, deco: Decoration.replace({ widget, block: true }) });
        } else {
          // Raw Markdown table mode: show a clean banner button above the raw pipes so the user can return to Visual table mode in one click
          const bannerWidget = new ReactPortalBlockWidget(
            `raw-table-bar:${tFrom}`,
            `raw-table-bar:${tFrom}:${tTo}`,
            view => (
              <div className="ca-md-raw-table-bar" onMouseDown={e => e.stopPropagation()}>
                <span>Raw Markdown table</span>
                <button
                  type="button"
                  className="bp6-button bp6-small bp6-minimal"
                  onClick={() => {
                    view.dispatch({ effects: setRawTableRangeEffect.of(null) });
                  }}
                >
                  Visual table
                </button>
              </div>
            ),
          ).attachRegistry(registry);
          entries.push({ from: tFrom, to: tFrom, deco: Decoration.widget({ widget: bannerWidget, side: -1, block: true }) });
        }
        return false;
      }

      // Fenced Code Blocks (Mermaid, Vega-Lite, Math, or highlighted code)
      if (name === "FencedCode") {
        fencedRanges.push({ from, to });
        excludedRanges.push({ from, to });
        const active = !readMode && isRangeActive(selection, from, to);
        const info = parseFencedCodeInfo(doc, from, to);
        if (!active && info.closed) {
          const editPos = Math.min(to, info.openFenceEnd + 1);
          if (info.language === "mermaid") {
            const widget = new ReactPortalBlockWidget(
              `mermaid:${from}`,
              `mermaid:${from}:${to}:${info.code}:${readOnly}`,
              view => (
                <MermaidBlockWidget
                  code={info.code}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, editPos)}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
          } else if (isVegaLiteLanguage(info.language)) {
            const widget = new ReactPortalBlockWidget(
              `vega:${from}`,
              `vega:${from}:${to}:${info.code}:${readOnly}`,
              view => (
                <VegaLiteBlockWidget
                  code={info.code}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, editPos)}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
          } else if (info.language === "math" || info.language === "latex" || info.language === "tex") {
            const openLine = doc.lineAt(from).text;
            const closeLine = doc.lineAt(to).text;
            const widget = new ReactPortalBlockWidget(
              `fmath:${from}`,
              `fmath:${from}:${to}:${info.code}:${readOnly}`,
              view => (
                <MathBlockWidget
                  formula={info.code}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, editPos)}
                  onEditEquation={() => {
                    view.state.facet(markdownEquationHandlerFacet)?.({
                      from,
                      to,
                      tex: info.code,
                      display: true,
                      span: null,
                      fence: { openLine, closeLine },
                    });
                  }}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
          } else {
            const widget = new ReactPortalBlockWidget(
              `code:${from}`,
              `code:${from}:${to}:${info.language}:${info.code}:${readOnly}`,
              view => (
                <CodeBlockWidget
                  language={info.language}
                  code={info.code}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, editPos)}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
          }
        }
        return false;
      }

      // GFM Alert Blockquote (`> [!NOTE]\n> ...`)
      if (name === "Blockquote") {
        const raw = doc.sliceString(from, to);
        const alert = parseGfmAlertBlockquote(raw);
        if (alert) {
          excludedRanges.push({ from, to });
          const active = !readMode && isRangeActive(selection, from, to);
          if (!active) {
            const widget = new ReactPortalBlockWidget(
              `alert:${from}`,
              `alert:${from}:${to}:${alert.kind}:${alert.bodyMarkdown}:${readOnly}`,
              view => (
                <GfmAlertWidget
                  alert={alert}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, from)}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
          }
          return false;
        }
      }

      // Raw HTML / inline SVG blocks (excluding HTML comments such as `<!-- slide ... -->` handled as banners)
      if (name === "HTMLBlock") {
        const trimmedBlock = trimTrailingColonFenceFromTable(doc, from, to);
        const hFrom = trimmedBlock.from;
        const hTo = trimmedBlock.to;
        const raw = trimmedBlock.raw.trim();
        if (raw && !raw.startsWith("<!--")) {
          excludedRanges.push({ from: hFrom, to: hTo });
          const active = !readMode && isRangeActive(selection, hFrom, hTo);
          if (!active) {
            const widget = new ReactPortalBlockWidget(
              `html:${hFrom}`,
              `html:${hFrom}:${hTo}:${raw}:${readOnly}`,
              view => (
                <HtmlBlockWidget
                  html={raw}
                  readOnly={readOnly}
                  onEditSource={() => focusRange(view, hFrom)}
                />
              ),
            ).attachRegistry(registry);
            entries.push({ from: hFrom, to: hTo, deco: Decoration.replace({ widget, block: true }) });
          }
          return false;
        }
      }

      // Standalone image paragraph (`![alt](src)` or `![alt](src){.shot}`)
      if (name === "Paragraph") {
        const raw = doc.sliceString(from, to);
        const leadWs = raw.length - raw.trimStart().length;
        const trailWs = raw.length - raw.trimEnd().length;
        const trimmedFrom = from + leadWs;
        const trimmedTo = to - trailWs;
        if (trimmedTo > trimmedFrom && doc.sliceString(trimmedFrom, trimmedFrom + 1) === "!") {
          const firstChild = node.node.firstChild;
          if (firstChild && firstChild.name === "Image" && firstChild.from === trimmedFrom) {
            const parsed = parseInlineImage(doc, firstChild.from, firstChild.to);
            if (parsed && parsed.fullTo === trimmedTo) {
              excludedRanges.push({ from, to });
              const active = !readMode && isRangeActive(selection, from, to);
              if (!active) {
                const widget = new ReactPortalBlockWidget(
                  `img:${from}`,
                  `img:${from}:${to}:${parsed.alt}:${parsed.url}:${parsed.attrText ?? ""}:${readOnly}`,
                  view => (
                    <ImageBlockWidget
                      alt={parsed.alt}
                      src={parsed.url}
                      title={parsed.title}
                      attrBadge={parsed.attrText}
                      readOnly={readOnly}
                      onEditSource={() => focusRange(view, trimmedFrom)}
                    />
                  ),
                ).attachRegistry(registry);
                entries.push({ from, to, deco: Decoration.replace({ widget, block: true }) });
              }
              return false;
            }
          }
        }
      }

      // Inline or container-nested Markdown images (`![alt](src)` / `![alt](src){.shot}` inside paragraphs,
      // `:::` containers, list items, blockquotes, or links) — rendered inline whenever the cursor is not editing the link.
      if (name === "Image") {
        if (doc.lineAt(from).number !== doc.lineAt(to).number) return false;
        const parsed = parseInlineImage(doc, from, to);
        if (!parsed) return false;
        const replaceTo = parsed.fullTo;
        const active = !readMode && isRangeActive(selection, from, replaceTo);
        if (!active) {
          const line = doc.lineAt(from);
          const soloOnLine = line.text.slice(0, from - line.from).trim() === ""
            && line.text.slice(replaceTo - line.from).trim() === "";
          const widget = new ReactPortalBlockWidget(
            `inline-img:${from}`,
            `inline-img:${from}:${replaceTo}:${soloOnLine ? "b" : "i"}:${parsed.alt}:${parsed.url}:${parsed.attrText ?? ""}:${readOnly}`,
            view => (
              <ImageBlockWidget
                alt={parsed.alt}
                src={parsed.url}
                title={parsed.title}
                attrBadge={parsed.attrText}
                inline={!soloOnLine}
                asSpan
                readOnly={readOnly}
                onEditSource={() => focusRange(view, from)}
              />
            ),
            true,
            true,
          ).attachRegistry(registry);
          entries.push({ from, to: replaceTo, deco: Decoration.replace({ widget }) });
        }
        return false;
      }
    },
  });

  // 3. Display Math blocks (`$$ ... $$`, `\[ ... \]`, and display LaTeX environments)
  const mathBlocks = findDisplayMathBlocks(doc, [...fencedRanges, ...excludedRanges]);
  for (const mb of mathBlocks) {
    if (overlapsAny(mb.from, mb.to, excludedRanges)) continue;
    const active = !readMode && isRangeActive(selection, mb.from, mb.to);
    if (!active) {
      const open = mb.open ?? "$$";
      const close = mb.close ?? "$$";
      const widget = new ReactPortalBlockWidget(
        `math:${mb.from}`,
        `math:${mb.from}:${mb.to}:${mb.formula}:${readOnly}`,
        view => (
          <MathBlockWidget
            formula={mb.formula}
            readOnly={readOnly}
            onEditSource={() => focusRange(view, mb.from)}
            onEditEquation={() => {
              view.state.facet(markdownEquationHandlerFacet)?.({
                from: mb.from,
                to: mb.to,
                tex: mb.formula,
                display: true,
                span: { start: mb.from, end: mb.to, tex: mb.formula, display: true, open, close, closed: true },
              });
            }}
          />
        ),
      ).attachRegistry(registry);
      entries.push({ from: mb.from, to: mb.to, deco: Decoration.replace({ widget, block: true }) });
    }
  }

  entries.sort((a, b) => a.from - b.from || a.to - b.to);
  const builder = new RangeSetBuilder<Decoration>();
  let lastEnd = -1;
  for (const entry of entries) {
    if (entry.from < lastEnd) continue;
    lastEnd = entry.to;
    builder.add(entry.from, entry.to, entry.deco);
  }
  return builder.finish();
}

/**
 * CodeMirror 6 `StateField` providing multi-line rich block decorations (Tables, Mermaid,
 * Vega-Lite, KaTeX display math, highlighted code blocks, GFM alerts, Front matter, Images).
 */
export const richBlocksField = StateField.define<DecorationSet>({
  create(state) {
    return buildRichBlockDecorations(state);
  },
  update(decorations, tr) {
    const rawTableChanged = tr.effects.some(e => e.is(setRawTableRangeEffect));
    const readModeChanged = tr.startState.facet(markdownReadModeFacet) !== tr.state.facet(markdownReadModeFacet);
    const treeChanged = syntaxTree(tr.startState) !== syntaxTree(tr.state);
    const pointerSelecting = tr.state.field(pointerSelectingField, false) ?? false;
    const pointerChanged = (tr.startState.field(pointerSelectingField, false) ?? false) !== pointerSelecting;
    // Freeze multi-line block collapses while mouse button is held down so clicking below an expanded block never shifts coordinates before mouseup
    if (pointerSelecting && !tr.docChanged && !rawTableChanged && !readModeChanged && !treeChanged) {
      return decorations;
    }
    if (tr.docChanged || tr.selection || pointerChanged || rawTableChanged || readModeChanged || treeChanged) {
      return buildRichBlockDecorations(tr.state);
    }
    return decorations;
  },
  provide: f => EditorView.decorations.from(f),
});

/** Extension bundle for all rich block widgets and interactive React tables. */
export function richBlocksExtension(registry: WidgetPortalRegistry) {
  return [
    portalRegistryFacet.of(registry),
    rawTableRangeField,
    richBlocksField,
  ];
}
