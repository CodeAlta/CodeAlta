import { syntaxTree } from "@codemirror/language";
import { Facet, StateEffect, StateField, type Range } from "@codemirror/state";
import { Decoration, EditorView, ViewPlugin, WidgetType, type DecorationSet, type ViewUpdate } from "@codemirror/view";
import { markdownHrefKind, markdownLinkActivation } from "../markdownLinks";
import { loadedMath, loadMath } from "../math";
import {
  findCodeFenceRanges,
  findColonContainers,
  findDisplayMathBlocks,
  findFootnoteRefsInLine,
  findFrontMatter,
  findInlineMathInLine,
  findSlideDirectiveLines,
  isLineActive,
  isRangeActive,
  overlapsAny,
  parseInlineImage,
  parseInlineLink,
  trimTrailingColonFenceFromTable,
  type ColonContainerLine,
  type SlideDirectiveLine,
  type SourceRange,
} from "./markdownParser";

/** When true, hides all Markdown syntax markers across the whole document (Read Mode parity). */
export const markdownReadModeFacet = Facet.define<boolean, boolean>({
  combine: values => values.some(Boolean),
});

/** Callback invoked when the user clicks a rendered link (or Ctrl/Cmd+clicks an active link). */
export const markdownLinkHandlerFacet = Facet.define<((url: string, event: MouseEvent) => void) | null, ((url: string, event: MouseEvent) => void) | null>({
  combine: values => values.find(v => v !== null) ?? null,
});

/** Effect dispatched once KaTeX finishes lazy-loading so inline math widgets re-render immediately. */
export const mathLoadedEffect = StateEffect.define<void>();

/** Tracks mouse-button hold to freeze marker-reveal transitions until mouseup (prevents click drift). */
const setPointerSelectingEffect = StateEffect.define<boolean>();

export const pointerSelectingField = StateField.define<boolean>({
  create: () => false,
  update(value, tr) {
    for (const effect of tr.effects) {
      if (effect.is(setPointerSelectingEffect)) return effect.value;
    }
    return value;
  },
});

/** Interactive checkbox widget replacing `[ ]` / `[x]` in GFM task lists. */
class TaskCheckboxWidget extends WidgetType {
  constructor(
    readonly checked: boolean,
    readonly markerFrom: number,
    readonly markerTo: number,
    readonly readOnly: boolean,
  ) {
    super();
  }

  eq(other: TaskCheckboxWidget): boolean {
    return this.checked === other.checked
      && this.markerFrom === other.markerFrom
      && this.markerTo === other.markerTo
      && this.readOnly === other.readOnly;
  }

  toDOM(view: EditorView): HTMLElement {
    const wrap = document.createElement("span");
    wrap.className = "cm-md-task-box";
    const input = document.createElement("input");
    input.type = "checkbox";
    input.className = "cm-md-checkbox";
    input.checked = this.checked;
    input.disabled = this.readOnly;
    input.setAttribute("aria-label", this.checked ? "Completed task" : "Incomplete task");
    input.addEventListener("mousedown", e => {
      e.preventDefault();
      e.stopPropagation();
    });
    input.addEventListener("click", e => {
      e.stopPropagation();
      if (this.readOnly) {
        e.preventDefault();
        return;
      }
      const next = this.checked ? "[ ]" : "[x]";
      view.dispatch({
        changes: { from: this.markerFrom, to: this.markerTo, insert: next },
        userEvent: "input.checkbox",
      });
    });
    wrap.appendChild(input);
    return wrap;
  }

  ignoreEvent(): boolean {
    return true;
  }
}

/** Crisp visual bullet widget for unordered list markers (`-`, `*`, `+`) when inactive. */
class BulletWidget extends WidgetType {
  constructor(readonly depth: number) {
    super();
  }

  eq(other: BulletWidget): boolean {
    return this.depth === other.depth;
  }

  toDOM(): HTMLElement {
    const span = document.createElement("span");
    span.className = "cm-md-bullet";
    span.dataset.depth = String(this.depth % 3);
    span.setAttribute("aria-hidden", "true");
    span.textContent = this.depth % 3 === 0 ? "•" : this.depth % 3 === 1 ? "◦" : "▪";
    return span;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/** Clean horizontal rule widget replacing `---` / `***` / `___` when cursor is not on the line. */
class HorizontalRuleWidget extends WidgetType {
  eq(): boolean {
    return true;
  }

  toDOM(): HTMLElement {
    const hr = document.createElement("span");
    hr.className = "cm-md-hr";
    hr.setAttribute("role", "separator");
    return hr;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

const mathRefreshRequested = new WeakSet<EditorView>();

/** Inline KaTeX math widget replacing `$...$` when cursor does not overlap. */
class InlineMathWidget extends WidgetType {
  constructor(
    readonly formula: string,
    readonly ready: boolean,
  ) {
    super();
  }

  eq(other: InlineMathWidget): boolean {
    return this.formula === other.formula && this.ready === other.ready;
  }

  toDOM(view: EditorView): HTMLElement {
    const span = document.createElement("span");
    span.className = "cm-md-inline-math";
    const mathLib = loadedMath();
    if (mathLib) {
      span.innerHTML = mathLib.formulas().render(this.formula, false);
    } else {
      span.textContent = this.formula;
      if (!mathRefreshRequested.has(view)) {
        mathRefreshRequested.add(view);
        void loadMath().then(() => {
          if (view.dom.isConnected) {
            view.dispatch({ effects: mathLoadedEffect.of() });
          }
        }, () => { mathRefreshRequested.delete(view); });
      }
    }
    return span;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/** Superscript footnote badge widget replacing `[^id]` when cursor does not overlap. */
class FootnoteRefWidget extends WidgetType {
  constructor(readonly id: string) {
    super();
  }

  eq(other: FootnoteRefWidget): boolean {
    return this.id === other.id;
  }

  toDOM(): HTMLElement {
    const sup = document.createElement("sup");
    sup.className = "cm-md-footnote-ref";
    sup.textContent = `[${this.id}]`;
    return sup;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/** Sleek header pill widget replacing `::: kind {attrs}` opening lines when cursor is elsewhere. */
class ColonFenceOpenWidget extends WidgetType {
  constructor(
    readonly kind: string,
    readonly label: string,
    readonly depth: number,
  ) {
    super();
  }

  eq(other: ColonFenceOpenWidget): boolean {
    return this.kind === other.kind && this.label === other.label && this.depth === other.depth;
  }

  toDOM(): HTMLElement {
    const wrap = document.createElement("span");
    wrap.className = "cm-md-container-chip";
    wrap.dataset.kind = this.kind;
    wrap.dataset.depth = String(this.depth);
    const kindEl = document.createElement("span");
    kindEl.className = "cm-md-container-chip-kind";
    kindEl.textContent = this.kind === "notes" ? "Speaker notes" : this.kind;
    wrap.appendChild(kindEl);
    if (this.label) {
      const labelEl = document.createElement("span");
      labelEl.className = "cm-md-container-chip-label";
      labelEl.textContent = this.label;
      wrap.appendChild(labelEl);
    }
    return wrap;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/** Subtle closing cap widget replacing `:::` / `::::` closing lines when cursor is elsewhere. */
class ColonFenceCloseWidget extends WidgetType {
  constructor(readonly kind: string, readonly depth: number) {
    super();
  }

  eq(other: ColonFenceCloseWidget): boolean {
    return this.kind === other.kind && this.depth === other.depth;
  }

  toDOM(): HTMLElement {
    const cap = document.createElement("span");
    cap.className = "cm-md-container-close-cap";
    cap.dataset.kind = this.kind;
    cap.dataset.depth = String(this.depth);
    cap.setAttribute("aria-hidden", "true");
    return cap;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/** Sleek Slide Banner widget replacing `<!-- slide ... -->` / `<!-- include: ... -->` lines when cursor is elsewhere. */
class SlideDirectiveWidget extends WidgetType {
  constructor(readonly directive: SlideDirectiveLine) {
    super();
  }

  eq(other: SlideDirectiveWidget): boolean {
    const a = this.directive;
    const b = other.directive;
    return a.kind === b.kind
      && a.slideNumber === b.slideNumber
      && a.slideId === b.slideId
      && a.layout === b.layout
      && a.section === b.section
      && a.skip === b.skip
      && a.includePath === b.includePath;
  }

  toDOM(): HTMLElement {
    const d = this.directive;
    const bar = document.createElement("span");
    bar.className = "cm-md-slide-banner";
    if (d.skip) bar.dataset.skipped = "true";

    const num = document.createElement("span");
    num.className = "cm-md-slide-banner-num";
    num.textContent = d.kind === "include"
      ? `INCLUDE ${d.slideNumber ?? ""}`
      : `SLIDE ${String(d.slideNumber ?? 0).padStart(2, "0")}`;
    bar.appendChild(num);

    if (d.kind === "include" && d.includePath) {
      const inc = document.createElement("span");
      inc.className = "cm-md-slide-banner-id";
      inc.textContent = d.includePath;
      bar.appendChild(inc);
      return bar;
    }

    if (d.slideId) {
      const idEl = document.createElement("span");
      idEl.className = "cm-md-slide-banner-id";
      idEl.textContent = d.slideId;
      bar.appendChild(idEl);
    }
    if (d.section) {
      const secEl = document.createElement("span");
      secEl.className = "cm-md-slide-banner-pill cm-md-slide-banner-section";
      secEl.textContent = d.section;
      bar.appendChild(secEl);
    }
    if (d.layout) {
      const layEl = document.createElement("span");
      layEl.className = "cm-md-slide-banner-pill";
      layEl.textContent = d.layout;
      bar.appendChild(layEl);
    }
    if (d.mode) {
      const modeEl = document.createElement("span");
      modeEl.className = "cm-md-slide-banner-pill";
      modeEl.textContent = d.mode;
      bar.appendChild(modeEl);
    }
    if (d.skip) {
      const skipEl = document.createElement("span");
      skipEl.className = "cm-md-slide-banner-pill cm-md-slide-banner-skip";
      skipEl.textContent = "skipped";
      bar.appendChild(skipEl);
    }
    return bar;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

type DecoEntry = {
  from: number;
  to: number;
  isReplace: boolean;
  deco: Decoration;
};

function addMark(list: DecoEntry[], from: number, to: number, className: string, attrs?: Record<string, string>) {
  if (from >= to) return;
  list.push({
    from,
    to,
    isReplace: false,
    deco: Decoration.mark({ class: className, attributes: attrs }),
  });
}

function addReplace(list: DecoEntry[], doc: EditorView["state"]["doc"], from: number, to: number, widget?: WidgetType) {
  if (from > to) return;
  // ViewPlugin replace decorations must never span line breaks (CodeMirror invariant).
  if (doc.lineAt(from).number !== doc.lineAt(to).number) return;
  list.push({
    from,
    to,
    isReplace: true,
    deco: Decoration.replace(widget ? { widget } : {}),
  });
}

function addLine(list: DecoEntry[], lineFrom: number, className: string) {
  list.push({
    from: lineFrom,
    to: lineFrom,
    isReplace: false,
    deco: Decoration.line({ class: className }),
  });
}

function buildLivePreviewDecorations(view: EditorView): DecorationSet {
  const { state } = view;
  const doc = state.doc;
  const selection = state.selection;
  const readMode = state.facet(markdownReadModeFacet);
  const readOnly = readMode || state.readOnly;
  const focused = view.hasFocus && !readMode;
  const entries: DecoEntry[] = [];

  // Identify document-level blocks whose interior should NOT get inline preview decorations
  const frontMatter = findFrontMatter(doc);
  const excludedInline: SourceRange[] = [];
  if (frontMatter) excludedInline.push({ from: frontMatter.from, to: frontMatter.to });

  const tree = syntaxTree(state);
  const fencedRanges: SourceRange[] = [];
  const tableRanges: SourceRange[] = [];

  for (const { from, to } of view.visibleRanges) {
    tree.iterate({
      from,
      to,
      enter(node) {
        if (node.name === "FencedCode" || node.name === "CodeBlock") {
          fencedRanges.push({ from: node.from, to: node.to });
          excludedInline.push({ from: node.from, to: node.to });
          return false;
        }
        if (node.name === "Table") {
          const trimmed = trimTrailingColonFenceFromTable(doc, node.from, node.to);
          tableRanges.push({ from: trimmed.from, to: trimmed.to });
          excludedInline.push({ from: trimmed.from, to: trimmed.to });
          return false;
        }
        if (node.name === "InlineCode" || node.name === "Image" || node.name === "Autolink") {
          excludedInline.push({ from: node.from, to: node.to });
        }
        if (node.name === "Link") {
          // Do not exclude footnote shortcut refs (`[^1]`) so the footnote pass decorates them
          const raw = doc.sliceString(node.from, node.to);
          if (!/^\[\^[^\s\]]+\]$/.test(raw)) {
            excludedInline.push({ from: node.from, to: node.to });
          }
        }
      },
    });
  }

  const displayMathBlocks = findDisplayMathBlocks(doc, fencedRanges);
  const displayMathRanges: SourceRange[] = [];
  for (const mathBlock of displayMathBlocks) {
    const r = { from: mathBlock.from, to: mathBlock.to };
    displayMathRanges.push(r);
    excludedInline.push(r);
  }

  // Apply crisp monospace styling to raw/expanded source blocks (front matter, fenced code/Mermaid, display math, raw tables)
  const rawBlockLines = new Set<number>();
  const addRawBlockRange = (blockFrom: number, blockTo: number) => {
    const firstLn = doc.lineAt(blockFrom).number;
    const lastLn = doc.lineAt(Math.max(blockFrom, blockTo)).number;
    for (let ln = firstLn; ln <= lastLn; ln++) {
      if (rawBlockLines.has(ln)) continue;
      rawBlockLines.add(ln);
      const line = doc.line(ln);
      const cls = [
        "cm-md-raw-block-line",
        ln === firstLn ? "cm-md-raw-block-first" : "",
        ln === lastLn ? "cm-md-raw-block-last" : "",
      ].filter(Boolean).join(" ");
      addLine(entries, line.from, cls);
    }
  };
  if (frontMatter) addRawBlockRange(frontMatter.from, frontMatter.to);
  for (const fr of fencedRanges) addRawBlockRange(fr.from, fr.to);
  for (const tr of tableRanges) addRawBlockRange(tr.from, tr.to);
  for (const mr of displayMathRanges) addRawBlockRange(mr.from, mr.to);

  // Highlight active line(s) in edit mode (VS Code subtle rounded active-line/block surface)
  const highlightedLines = new Set<number>();
  if (focused) {
    for (const range of selection.ranges) {
      const startLine = doc.lineAt(range.from).number;
      const endLine = doc.lineAt(range.to).number;
      for (let ln = startLine; ln <= endLine; ln++) {
        if (highlightedLines.has(ln)) continue;
        highlightedLines.add(ln);
        const line = doc.line(ln);
        // Do not paint active-line highlight inside rendered tables or fenced blocks
        if (!overlapsAny(line.from, line.to, tableRanges)) {
          addLine(entries, line.from, "cm-md-active-line");
        }
      }
    }
  }

  // Track which lines are decorated so we don't duplicate line classes
  const headingLines = new Set<number>();
  const quoteLines = new Set<number>();
  const listLines = new Set<number>();

  for (const { from, to } of view.visibleRanges) {
    tree.iterate({
      from,
      to,
      enter(node) {
        const { name, from: nFrom, to: nTo } = node;

        // Skip leading YAML front matter (handled by richBlocks widget)
        if (frontMatter && nFrom >= frontMatter.from && nTo <= frontMatter.to) {
          return false;
        }

        // Skip tables & fenced code blocks (handled by richBlocks.ts)
        if (name === "Table" || name === "FencedCode") {
          return false;
        }

        // ATX Headings 1–6
        if (name.startsWith("ATXHeading")) {
          const level = Number.parseInt(name.slice("ATXHeading".length), 10);
          if (level >= 1 && level <= 6) {
            const line = doc.lineAt(nFrom);
            if (!headingLines.has(line.number)) {
              headingLines.add(line.number);
              addLine(entries, line.from, `cm-md-heading cm-md-h${level}`);
            }
            const active = !readMode && isLineActive(selection, line.from, line.to);
            const markNode = node.node.getChild("HeaderMark");
            if (markNode) {
              // Include the single trailing space after `#`
              const spaceEnd = markNode.to < line.to && doc.sliceString(markNode.to, markNode.to + 1) === " "
                ? markNode.to + 1
                : markNode.to;
              if (active) {
                addMark(entries, markNode.from, spaceEnd, "cm-md-heading-mark-active");
              } else {
                addReplace(entries, doc, markNode.from, spaceEnd);
              }
            }
            // Also hide optional closing `###` marks when inactive
            const children = node.node.getChildren("HeaderMark");
            if (children.length > 1) {
              const closing = children[children.length - 1]!;
              if (active) {
                addMark(entries, closing.from, closing.to, "cm-md-syntax-muted");
              } else {
                const startWithSpace = closing.from > line.from && doc.sliceString(closing.from - 1, closing.from) === " "
                  ? closing.from - 1
                  : closing.from;
                addReplace(entries, doc, startWithSpace, closing.to);
              }
            }
          }
          return;
        }

        // Setext Headings 1–2
        if (name === "SetextHeading1" || name === "SetextHeading2") {
          const level = name === "SetextHeading1" ? 1 : 2;
          const startLine = doc.lineAt(nFrom).number;
          const endLine = doc.lineAt(nTo).number;
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          for (let ln = startLine; ln < endLine; ln++) {
            const l = doc.line(ln);
            if (!headingLines.has(l.number)) {
              headingLines.add(l.number);
              addLine(entries, l.from, `cm-md-heading cm-md-h${level}`);
            }
          }
          const underlineLine = doc.line(endLine);
          if (active) {
            addMark(entries, underlineLine.from, underlineLine.to, "cm-md-syntax-muted");
          } else {
            addLine(entries, underlineLine.from, "cm-md-setext-hidden");
          }
          return;
        }

        // Inline Code (`hello`)
        if (name === "InlineCode") {
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const marks = node.node.getChildren("CodeMark");
          const openMark = marks[0];
          const closeMark = marks.length > 1 ? marks[marks.length - 1] : null;
          if (openMark && closeMark && closeMark.from >= openMark.to) {
            // Paint the pill styling across the whole InlineCode span so the pill stays stable
            // whether backticks are hidden (`hello`) or revealed inside (`\`hello\``)!
            addMark(entries, nFrom, nTo, "cm-md-inline-code");
            if (active) {
              addMark(entries, openMark.from, openMark.to, "cm-md-syntax-muted");
              addMark(entries, closeMark.from, closeMark.to, "cm-md-syntax-muted");
            } else {
              addReplace(entries, doc, openMark.from, openMark.to);
              addReplace(entries, doc, closeMark.from, closeMark.to);
            }
          }
          return false;
        }

        // Bold (**text** / __text__)
        if (name === "StrongEmphasis") {
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const marks = node.node.getChildren("EmphasisMark");
          if (marks.length >= 2) {
            const open = marks[0]!;
            const close = marks[marks.length - 1]!;
            addMark(entries, open.to, close.from, "cm-md-strong");
            if (active) {
              addMark(entries, open.from, open.to, "cm-md-syntax-muted");
              addMark(entries, close.from, close.to, "cm-md-syntax-muted");
            } else {
              addReplace(entries, doc, open.from, open.to);
              addReplace(entries, doc, close.from, close.to);
            }
          }
          return;
        }

        // Italic (*text* / _text_)
        if (name === "Emphasis") {
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const marks = node.node.getChildren("EmphasisMark");
          if (marks.length >= 2) {
            const open = marks[0]!;
            const close = marks[marks.length - 1]!;
            addMark(entries, open.to, close.from, "cm-md-em");
            if (active) {
              addMark(entries, open.from, open.to, "cm-md-syntax-muted");
              addMark(entries, close.from, close.to, "cm-md-syntax-muted");
            } else {
              addReplace(entries, doc, open.from, open.to);
              addReplace(entries, doc, close.from, close.to);
            }
          }
          return;
        }

        // Strikethrough (~~text~~)
        if (name === "Strikethrough") {
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const marks = node.node.getChildren("StrikethroughMark");
          if (marks.length >= 2) {
            const open = marks[0]!;
            const close = marks[marks.length - 1]!;
            addMark(entries, open.to, close.from, "cm-md-strike");
            if (active) {
              addMark(entries, open.from, open.to, "cm-md-syntax-muted");
              addMark(entries, close.from, close.to, "cm-md-syntax-muted");
            } else {
              addReplace(entries, doc, open.from, open.to);
              addReplace(entries, doc, close.from, close.to);
            }
          }
          return;
        }

        // Images (`![alt](url)`) while the cursor is editing the link syntax (when inactive, richBlocks renders the image inline)
        if (name === "Image") {
          const parsed = parseInlineImage(doc, nFrom, nTo);
          if (!parsed) return false;
          const active = !readMode && isRangeActive(selection, nFrom, parsed.fullTo);
          if (active) {
            addMark(entries, nFrom, parsed.altFrom, "cm-md-syntax-muted");
            if (parsed.altTo > parsed.altFrom) {
              addMark(entries, parsed.altFrom, parsed.altTo, "cm-md-link cm-md-link-active");
            }
            addMark(entries, parsed.altTo, parsed.fullTo, "cm-md-syntax-muted cm-md-link-url");
          }
          return false;
        }

        // Links ([label](url))
        if (name === "Link") {
          const parsed = parseInlineLink(doc, nFrom, nTo);
          if (!parsed) return;
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const linkAttrs: Record<string, string> = {
            "data-md-href": parsed.url,
            title: parsed.title ? `${parsed.title} (${parsed.url})` : parsed.url,
          };
          if (active) {
            addMark(entries, nFrom, parsed.labelFrom, "cm-md-syntax-muted");
            addMark(entries, parsed.labelFrom, parsed.labelTo, "cm-md-link cm-md-link-active", linkAttrs);
            addMark(entries, parsed.labelTo, nTo, "cm-md-syntax-muted cm-md-link-url");
          } else if (doc.lineAt(nFrom).number === doc.lineAt(nTo).number) {
            addReplace(entries, doc, nFrom, parsed.labelFrom);
            addMark(entries, parsed.labelFrom, parsed.labelTo, "cm-md-link", linkAttrs);
            addReplace(entries, doc, parsed.labelTo, nTo);
          } else {
            // Multiline link: keep line-safe styling without illegal cross-line ViewPlugin replace
            addMark(entries, nFrom, parsed.labelFrom, "cm-md-syntax-muted");
            addMark(entries, parsed.labelFrom, parsed.labelTo, "cm-md-link", linkAttrs);
            addMark(entries, parsed.labelTo, nTo, "cm-md-syntax-muted cm-md-link-url");
          }
          return;
        }

        // Bare Autolinks (<https://...> or GFM www.example.com)
        if (name === "Autolink" || name === "URL") {
          // Only style standalone URLs not already inside a Link or Image
          const parentName = node.node.parent?.name;
          if (parentName === "Link" || parentName === "Image") return;
          const raw = doc.sliceString(nFrom, nTo);
          const isAngle = raw.startsWith("<") && raw.endsWith(">");
          const href = isAngle ? raw.slice(1, -1) : raw;
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          const attrs = { "data-md-href": href, title: href };
          if (isAngle && !active) {
            addReplace(entries, doc, nFrom, nFrom + 1);
            addMark(entries, nFrom + 1, nTo - 1, "cm-md-link", attrs);
            addReplace(entries, doc, nTo - 1, nTo);
          } else {
            addMark(entries, nFrom, nTo, "cm-md-link", attrs);
          }
          return false;
        }

        // Task list item checkbox (`- [ ]` / `- [x]`)
        if (name === "TaskMarker") {
          const raw = doc.sliceString(nFrom, nTo);
          const checked = /^\[[xX]\]$/.test(raw);
          const activeOnBox = !readMode && isRangeActive(selection, nFrom, nTo);
          const line = doc.lineAt(nFrom);
          if (checked) {
            addMark(entries, Math.min(nTo + 1, line.to), line.to, "cm-md-task-done");
          }
          if (activeOnBox) {
            addMark(entries, nFrom, nTo, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, nFrom, nTo, new TaskCheckboxWidget(checked, nFrom, nTo, readOnly));
          }
          return false;
        }

        // List markers (`-`, `*`, `+`, `1.`)
        if (name === "ListMark") {
          const line = doc.lineAt(nFrom);
          if (!listLines.has(line.number)) {
            listLines.add(line.number);
            addLine(entries, line.from, "cm-md-list-line");
          }
          const raw = doc.sliceString(nFrom, nTo);
          const isBullet = raw === "-" || raw === "*" || raw === "+";
          const parentItem = node.node.parent;
          const hasTask = !!parentItem?.getChild("Task");
          const activeOnMark = !readMode && isRangeActive(selection, nFrom, Math.min(line.to, nTo + 1));

          if (hasTask) {
            // Hide the `- ` before a task checkbox when cursor isn't on the dash
            const afterDash = nTo < line.to && doc.sliceString(nTo, nTo + 1) === " " ? nTo + 1 : nTo;
            if (!activeOnMark) {
              addReplace(entries, doc, nFrom, afterDash);
            } else {
              addMark(entries, nFrom, nTo, "cm-md-syntax-muted");
            }
          } else if (isBullet) {
            if (activeOnMark) {
              addMark(entries, nFrom, nTo, "cm-md-list-mark-active");
            } else {
              const indent = nFrom - line.from;
              const depth = Math.floor(indent / 2);
              addReplace(entries, doc, nFrom, nTo, new BulletWidget(depth));
            }
          } else {
            addMark(entries, nFrom, nTo, "cm-md-ol-mark");
          }
          return false;
        }

        // Blockquotes (`>`)
        if (name === "Blockquote") {
          const startLine = doc.lineAt(nFrom).number;
          const endLine = doc.lineAt(nTo).number;
          for (let ln = startLine; ln <= endLine; ln++) {
            const l = doc.line(ln);
            if (!quoteLines.has(l.number)) {
              quoteLines.add(l.number);
              addLine(entries, l.from, "cm-md-blockquote-line");
            }
          }
          return;
        }

        if (name === "QuoteMark") {
          const line = doc.lineAt(nFrom);
          const active = !readMode && isLineActive(selection, line.from, line.to);
          const afterMark = nTo < line.to && doc.sliceString(nTo, nTo + 1) === " " ? nTo + 1 : nTo;
          if (active) {
            addMark(entries, nFrom, afterMark, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, nFrom, afterMark);
          }
          return false;
        }

        // Horizontal Rule (`---`, `***`, `___`)
        if (name === "HorizontalRule") {
          const line = doc.lineAt(nFrom);
          const active = !readMode && isLineActive(selection, line.from, line.to);
          if (active) {
            addMark(entries, nFrom, nTo, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, nFrom, nTo, new HorizontalRuleWidget());
          }
          return false;
        }

        // Backslash escape (`\*`) — never hide escapes inside display or inline math (`\,`, `\\`, `\{`, `\(`)
        if (name === "Escape" && nTo - nFrom === 2) {
          if (overlapsAny(nFrom, nTo, displayMathRanges)) return false;
          const escapeLine = doc.lineAt(nFrom);
          if (escapeLine.text.includes("$") || escapeLine.text.includes("\\(") || escapeLine.text.includes("\\ce{") || escapeLine.text.includes("\\pu{")) {
            const lineMaths = findInlineMathInLine(escapeLine.text, escapeLine.from, excludedInline);
            if (lineMaths.some(m => nFrom >= m.from && nTo <= m.to)) return false;
          }
          const active = !readMode && isRangeActive(selection, nFrom, nTo);
          if (active) {
            addMark(entries, nFrom, nFrom + 1, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, nFrom, nFrom + 1);
          }
          return false;
        }
      },
    });

    // Per-line scans for inline math `$...$` and footnote refs `[^id]`
    const startLineNo = doc.lineAt(from).number;
    const endLineNo = doc.lineAt(to).number;
    for (let ln = startLineNo; ln <= endLineNo; ln++) {
      const line = doc.line(ln);
      if (overlapsAny(line.from, line.to, fencedRanges) || overlapsAny(line.from, line.to, tableRanges)) continue;
      if (frontMatter && line.from >= frontMatter.from && line.to <= frontMatter.to) continue;

      if (line.text.includes("$") || line.text.includes("\\(") || line.text.includes("\\ce{") || line.text.includes("\\pu{")) {
        const inlineMaths = findInlineMathInLine(line.text, line.from, excludedInline);
        const mathReady = Boolean(loadedMath());
        for (const m of inlineMaths) {
          const active = !readMode && isRangeActive(selection, m.from, m.to);
          if (active) {
            const openLen = m.openLen ?? 1;
            const closeLen = m.closeLen ?? 1;
            if (openLen > 0) addMark(entries, m.from, m.from + openLen, "cm-md-syntax-muted");
            addMark(entries, m.from + openLen, m.to - closeLen, "cm-md-math-source");
            if (closeLen > 0) addMark(entries, m.to - closeLen, m.to, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, m.from, m.to, new InlineMathWidget(m.formula, mathReady));
          }
        }
      }

      if (line.text.includes("[^")) {
        const refs = findFootnoteRefsInLine(line.text, line.from, excludedInline);
        for (const ref of refs) {
          const active = !readMode && isRangeActive(selection, ref.from, ref.to);
          if (active) {
            addMark(entries, ref.from, ref.to, "cm-md-syntax-muted");
          } else {
            addReplace(entries, doc, ref.from, ref.to, new FootnoteRefWidget(ref.id));
          }
        }
      }
    }
  }

  // Decorate `:::` / `::::` fenced containers and `<!-- slide -->` banners using full-document code-fence exclusions
  // so offscreen fenced code examples never distort visible container nesting or slide numbering.
  const allCodeFences = findCodeFenceRanges(doc);
  const containerExcluded: SourceRange[] = frontMatter ? [{ from: frontMatter.from, to: frontMatter.to }, ...allCodeFences] : allCodeFences;
  const colonLines: ColonContainerLine[] = findColonContainers(doc, containerExcluded);
  for (const cl of colonLines) {
    const safeKind = /^[a-z0-9_-]+$/.test(cl.kind) ? cl.kind : "generic";
    const depthCls = cl.depth > 1 ? "cm-md-container-nested" : "";
    const active = !readMode && isLineActive(selection, cl.from, cl.to);
    if (cl.role === "open") {
      addLine(entries, cl.from, `cm-md-container-line cm-md-container-open cm-md-container-kind-${safeKind} ${depthCls}`.trim());
      if (!active) {
        addReplace(entries, doc, cl.from, cl.to, new ColonFenceOpenWidget(cl.kind, cl.label, cl.depth));
      } else {
        addMark(entries, cl.from, cl.to, "cm-md-container-syntax");
      }
      excludedInline.push({ from: cl.from, to: cl.to });
    } else if (cl.role === "close") {
      addLine(entries, cl.from, `cm-md-container-line cm-md-container-close cm-md-container-kind-${safeKind} ${depthCls}`.trim());
      if (!active) {
        addReplace(entries, doc, cl.from, cl.to, new ColonFenceCloseWidget(cl.kind, cl.depth));
      } else {
        addMark(entries, cl.from, cl.to, "cm-md-container-syntax");
      }
      excludedInline.push({ from: cl.from, to: cl.to });
    } else {
      addLine(entries, cl.from, `cm-md-container-line cm-md-container-body cm-md-container-kind-${safeKind} ${depthCls}`.trim());
    }
  }

  // Decorate `<!-- slide ... -->` and `<!-- include: ... -->` directive banners
  const slideDirectives = findSlideDirectiveLines(doc, containerExcluded);
  for (const sd of slideDirectives) {
    const active = !readMode && isLineActive(selection, sd.from, sd.to);
    addLine(entries, sd.from, "cm-md-slide-banner-line");
    if (!active) {
      addReplace(entries, doc, sd.from, sd.to, new SlideDirectiveWidget(sd));
    } else {
      addMark(entries, sd.from, sd.to, "cm-md-container-syntax");
    }
    excludedInline.push({ from: sd.from, to: sd.to });
  }

  // Resolve overlapping replace decorations explicitly, then delegate final startSide sorting to CodeMirror's `Decoration.set(..., true)`.
  const replaces = entries.filter(e => e.isReplace).sort((a, b) => a.from - b.from || a.to - b.to);
  const keptReplaces: DecoEntry[] = [];
  let lastReplaceEnd = -1;
  for (const r of replaces) {
    if (r.from < lastReplaceEnd) continue;
    lastReplaceEnd = r.to;
    keptReplaces.push(r);
  }

  const ranges: Range<Decoration>[] = [];
  for (const e of entries) {
    if (!e.isReplace) ranges.push(e.deco.range(e.from, e.to));
  }
  for (const r of keptReplaces) {
    ranges.push(r.deco.range(r.from, r.to));
  }
  return Decoration.set(ranges, true);
}

/**
 * CodeMirror 6 ViewPlugin providing Obsidian/VS Code-style Live Preview decorations
 * with a leak-free mouse-freeze guard and policy-checked link handling.
 */
export const livePreviewPlugin = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    cleanupPointer: (() => void) | null = null;

    constructor(view: EditorView) {
      this.decorations = buildLivePreviewDecorations(view);
    }

    startPointerFreeze(view: EditorView) {
      this.cleanupPointer?.();
      const win = view.dom.ownerDocument.defaultView;
      if (!win) return;
      view.dispatch({ effects: setPointerSelectingEffect.of(true) });
      const release = () => {
        this.cleanupPointer?.();
        if (view.dom.isConnected && view.state.field(pointerSelectingField, false)) {
          view.dispatch({ effects: setPointerSelectingEffect.of(false) });
        }
      };
      win.addEventListener("mouseup", release, { once: true });
      win.addEventListener("pointercancel", release, { once: true });
      win.addEventListener("blur", release, { once: true });
      this.cleanupPointer = () => {
        win.removeEventListener("mouseup", release);
        win.removeEventListener("pointercancel", release);
        win.removeEventListener("blur", release);
        this.cleanupPointer = null;
      };
    }

    update(update: ViewUpdate) {
      const pointerSelecting = update.state.field(pointerSelectingField, false) ?? false;
      const pointerChanged = (update.startState.field(pointerSelectingField, false) ?? false) !== pointerSelecting;
      const mathLoaded = update.transactions.some(tr => tr.effects.some(e => e.is(mathLoadedEffect)));
      const treeChanged = syntaxTree(update.startState) !== syntaxTree(update.state);

      if (pointerSelecting && !update.docChanged && !update.viewportChanged && !mathLoaded && !treeChanged) {
        return;
      }

      if (
        update.docChanged
        || update.selectionSet
        || update.viewportChanged
        || update.focusChanged
        || pointerChanged
        || mathLoaded
        || treeChanged
        || update.startState.facet(markdownReadModeFacet) !== update.state.facet(markdownReadModeFacet)
      ) {
        this.decorations = buildLivePreviewDecorations(update.view);
      }
    }

    destroy() {
      this.cleanupPointer?.();
    }
  },
  {
    decorations: v => v.decorations,
    eventHandlers: {
      mousedown(event, view) {
        if (event.button !== 0) return false;
        this.startPointerFreeze(view);
        return false;
      },
      click(event, view) {
        const target = event.target instanceof Element ? event.target.closest<HTMLElement>("[data-md-href]") : null;
        if (!target) return false;
        const href = target.getAttribute("data-md-href");
        if (!href || !markdownHrefKind(href) || !markdownLinkActivation(event)) return false;
        const handler = view.state.facet(markdownLinkHandlerFacet);
        const readMode = view.state.facet(markdownReadModeFacet);
        const isActiveLink = target.classList.contains("cm-md-link-active");
        // Plain click opens rendered (inactive/read) links; Ctrl/Cmd+click opens active links
        if (handler && (readMode || !isActiveLink || event.ctrlKey || event.metaKey)) {
          event.preventDefault();
          handler(href, event);
          return true;
        }
        return false;
      },
    },
  },
);

/** Convenience extension bundle for the live preview layer. */
export function livePreviewExtension() {
  return [pointerSelectingField, livePreviewPlugin];
}
