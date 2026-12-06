import { syntaxTree } from "@codemirror/language";
import { EditorSelection, Facet, StateEffect, StateField, type EditorState, type Text } from "@codemirror/state";
import { EditorView, repositionTooltips, showTooltip, ViewPlugin, type Tooltip, type ViewUpdate } from "@codemirror/view";
import type { EquationDraft } from "../EquationEditor";
import { equationKey, equationText, mathSpanAt, type MathSpan } from "../markdownMath";
import { loadedMath, loadMath } from "../math";
import { markdownReadModeFacet, mathLoadedEffect } from "./livePreview";
import { findFrontMatter, parseFencedCodeInfo } from "./markdownParser";

/** CodeMirror keybinding string matching CodeAlta's platform equation shortcut (`Alt-=` or `Ctrl-Alt-=` on macOS). */
export const equationCmKey = equationKey === "Alt+=" ? "Alt-=" : "Ctrl-Alt-=";

/** An existing LaTeX formula located in a CodeMirror Markdown document. */
export type MarkdownMathTarget = Readonly<{
  from: number;
  to: number;
  tex: string;
  display: boolean;
  /** Underlying delimiter-based math span, or null for fenced ```` ```math ```` / ```` ```latex ```` / ```` ```tex ```` blocks. */
  span: MathSpan | null;
  /** Original opening/closing fence lines when editing a fenced math block (preserved while staying in display mode). */
  fence?: Readonly<{ openLine: string; closeLine: string }>;
}>;

/** Callback invoked to open the visual MathLive equation editor for an explicit target or the current cursor/selection. */
export const markdownEquationHandlerFacet = Facet.define<
  ((target?: MarkdownMathTarget) => void) | null,
  ((target?: MarkdownMathTarget) => void) | null
>({
  combine: values => values.find(v => v !== null) ?? null,
});

const FENCED_MATH_LANGUAGES: ReadonlySet<string> = new Set(["math", "latex", "tex"]);
const MAY_HOLD_MATH = /[$\\]/;
const docTextCache = new WeakMap<Text, string>();

function getDocText(doc: Text): string {
  let cached = docTextCache.get(doc);
  if (cached === undefined) {
    cached = doc.toString();
    docTextCache.set(doc, cached);
  }
  return cached;
}

function findEnclosingCodeNode(state: EditorState, pos: number): { name: string; from: number; to: number } | null {
  const tree = syntaxTree(state);
  for (const side of [-1, 1] as const) {
    let node = tree.resolveInner(pos, side);
    while (node) {
      if (node.name === "FencedCode" || node.name === "CodeBlock") {
        if (pos >= node.from && pos <= node.to) {
          return { name: node.name, from: node.from, to: node.to };
        }
      }
      if (node.name === "InlineCode" && pos > node.from && pos < node.to) {
        return { name: node.name, from: node.from, to: node.to };
      }
      if (!node.parent) break;
      node = node.parent;
    }
  }
  return null;
}

/**
 * Finds the LaTeX formula holding `pos` in a CodeMirror Markdown document:
 * supports `$...$`, `$$...$$`, `\(...\)`, `\[...\]`, `` $`...`$ ``, `\ce{...}` / `\pu{...}`,
 * display LaTeX environments (`\begin{align}...\end{align}`), and closed ```` ```math ```` / `latex` / `tex` fences.
 * Skips YAML front matter, non-math code blocks, and regular inline code spans.
 */
export function findMarkdownMathAt(state: EditorState, pos: number): MarkdownMathTarget | null {
  const doc = state.doc;
  const clampedPos = Math.max(0, Math.min(doc.length, pos));

  const fm = findFrontMatter(doc);
  if (fm && clampedPos >= fm.from && clampedPos <= fm.to) return null;

  const codeNode = findEnclosingCodeNode(state, clampedPos);
  if (codeNode) {
    if (codeNode.name === "CodeBlock") return null;
    if (codeNode.name === "FencedCode") {
      const info = parseFencedCodeInfo(doc, codeNode.from, codeNode.to);
      if (info.closed && FENCED_MATH_LANGUAGES.has(info.language)) {
        return {
          from: codeNode.from,
          to: codeNode.to,
          tex: info.code,
          display: true,
          span: null,
          fence: {
            openLine: doc.lineAt(codeNode.from).text,
            closeLine: doc.lineAt(codeNode.to).text,
          },
        };
      }
      return null;
    }
    if (codeNode.name === "InlineCode") {
      // Allow GitHub-style inline math ($`...`$) while skipping normal inline code.
      const beforeChar = codeNode.from > 0 ? doc.sliceString(codeNode.from - 1, codeNode.from) : "";
      const afterChar = codeNode.to < doc.length ? doc.sliceString(codeNode.to, codeNode.to + 1) : "";
      if (beforeChar !== "$" || afterChar !== "$") return null;
    }
  }

  const text = getDocText(doc);
  if (!MAY_HOLD_MATH.test(text)) return null;

  let span = mathSpanAt(text, clampedPos);
  if (!span) return null;

  // In multi-paragraph Markdown documents, clamp an unclosed display block (`$$` / `\[`) at the first blank line
  // so typing an unclosed `$$` never captures prose in later paragraphs.
  if (!span.closed && span.display) {
    const rest = text.slice(span.start);
    const blank = /\n[ \t]*\n/.exec(rest);
    if (blank) {
      const clampedEnd = span.start + blank.index;
      if (clampedPos > clampedEnd) return null;
      span = {
        ...span,
        end: clampedEnd,
        tex: text.slice(span.start + span.open.length, clampedEnd),
      };
    }
  }

  return {
    from: span.start,
    to: span.end,
    tex: span.tex,
    display: span.display,
    span,
  };
}

/**
 * Formats an {@link EquationDraft} back to Markdown source, preserving the original delimiter style
 * (`$$`, `\[`, `\begin{...}`, ```` ```math ````, `$`, `\(`) when the display mode stays the same.
 */
export function formatMarkdownEquation(
  draft: EquationDraft,
  target: MarkdownMathTarget | null,
  before: string,
  after: string,
): string {
  const tex = draft.tex.trim();
  if (target?.fence && draft.display) {
    const block = `${target.fence.openLine}\n${tex}\n${target.fence.closeLine}`;
    return `${before && before !== "\n" ? "\n" : ""}${block}${after && after !== "\n" ? "\n" : ""}`;
  }
  return equationText(draft, target?.span ?? null, before, after);
}

/**
 * Replaces `[from, to)` in CodeMirror with the formatted equation as one undoable transaction.
 * For display equations, moves the caret just outside the block so Live Preview renders the KaTeX widget right away;
 * for inline equations, places the caret immediately after the closing delimiter so typing continues naturally.
 */
export function applyMarkdownEquation(
  view: EditorView,
  draft: EquationDraft,
  from: number,
  to: number,
  target: MarkdownMathTarget | null,
): void {
  const doc = view.state.doc;
  const start = Math.max(0, Math.min(from, doc.length));
  const end = Math.max(start, Math.min(to, doc.length));
  const before = start > 0 ? doc.sliceString(start - 1, start) : "";
  const after = end < doc.length ? doc.sliceString(end, end + 1) : "";
  let replacement = formatMarkdownEquation(draft, target, before, after);

  // When inserting a brand-new display equation at the end of a document, add a trailing newline so the caret lands
  // on the next line and the new equation renders visually immediately.
  if (draft.display && target === null && after === "" && !replacement.endsWith("\n")) {
    replacement += "\n";
  }

  const nextEnd = start + replacement.length;
  let nextCursor = nextEnd;

  if (draft.display) {
    if (replacement.endsWith("\n")) {
      nextCursor = nextEnd;
    } else if (after === "\n") {
      nextCursor = nextEnd + 1;
    } else if (start > 0) {
      nextCursor = start - 1;
    }
  }

  view.dispatch({
    changes: { from: start, to: end, insert: replacement },
    selection: EditorSelection.cursor(nextCursor),
    scrollIntoView: true,
    userEvent: "input.equation",
  });
}

const setEditorFocusEffect = StateEffect.define<boolean>();

const editorFocusField = StateField.define<boolean>({
  create: () => false,
  update(value, tr) {
    for (const effect of tr.effects) {
      if (effect.is(setEditorFocusEffect)) return effect.value;
    }
    return value;
  },
});

function createMathPreviewTooltip(initialTarget: MarkdownMathTarget, editLabel: string): Tooltip {
  return {
    pos: initialTarget.from,
    end: initialTarget.to,
    above: true,
    create(view) {
      const dom = document.createElement("div");
      dom.className = "ca-md-math-tooltip";
      const panel = document.createElement("div");
      panel.className = "prompt-math-preview ca-md-math-preview";
      const formula = document.createElement("div");
      formula.className = "prompt-math-preview-formula";
      const edit = document.createElement("button");
      edit.type = "button";
      edit.className = "prompt-math-preview-edit";
      const label = `${editLabel} (${equationKey})`;
      edit.title = label;
      edit.setAttribute("aria-label", label);
      edit.textContent = "✎";
      let currentTarget = initialTarget;
      // Keep focus in CodeMirror until the modal opens so the preview stays mounted through the click.
      edit.addEventListener("pointerdown", event => event.preventDefault());
      edit.addEventListener("click", event => {
        event.preventDefault();
        event.stopPropagation();
        view.state.facet(markdownEquationHandlerFacet)?.(currentTarget);
      });
      panel.append(formula, edit);
      dom.appendChild(panel);

      let lastRenderedKey = "";
      const draw = (target: MarkdownMathTarget): boolean => {
        currentTarget = target;
        const lib = loadedMath();
        if (!lib) {
          formula.textContent = target.tex;
          void loadMath().then(() => {
            if (view.dom.isConnected) {
              view.dispatch({ effects: mathLoadedEffect.of() });
            }
          }, () => undefined);
          return false;
        }
        const key = `${target.display ? "D" : "I"}:${target.tex}`;
        if (key === lastRenderedKey) return false;
        lastRenderedKey = key;
        formula.innerHTML = lib.formulas().render(target.tex, target.display);
        return true;
      };

      draw(initialTarget);

      return {
        dom,
        offset: { x: 0, y: 6 },
        update(update) {
          const next = findMarkdownMathAt(update.state, update.state.selection.main.head);
          if (next && next.tex.trim() && draw(next)) {
            repositionTooltips(update.view);
          }
        },
      };
    },
  };
}

function buildMathPreviewTooltip(state: EditorState, prev: Tooltip | null, editLabel: string): Tooltip | null {
  if (state.readOnly || state.facet(markdownReadModeFacet)) return null;
  if (!state.field(editorFocusField, false)) return null;
  const sel = state.selection.main;
  if (!sel.empty) return null;
  const target = findMarkdownMathAt(state, sel.head);
  if (!target || !target.tex.trim()) return null;
  if (prev && prev.pos === target.from) return prev;
  return createMathPreviewTooltip(target, editLabel);
}

/**
 * CodeMirror 6 extension that previews the active LaTeX formula in a floating KaTeX popover above the caret
 * (with a button that opens the visual MathLive equation editor) and lets users double-click a rendered inline
 * equation to open it directly in the equation editor.
 */
export function markdownMathPreviewExtension(editLabel: string) {
  const mathTooltipField = StateField.define<Tooltip | null>({
    create: () => null,
    update(value, tr) {
      const focusChanged = tr.effects.some(e => e.is(setEditorFocusEffect));
      const mathLoaded = tr.effects.some(e => e.is(mathLoadedEffect));
      const readModeChanged = tr.startState.facet(markdownReadModeFacet) !== tr.state.facet(markdownReadModeFacet);
      const treeChanged = syntaxTree(tr.startState) !== syntaxTree(tr.state);
      if (tr.docChanged || tr.selection || focusChanged || mathLoaded || readModeChanged || treeChanged) {
        return buildMathPreviewTooltip(tr.state, value, editLabel);
      }
      return value;
    },
    provide: f => showTooltip.from(f),
  });

  // Track single clicks on rendered inline math so an immediate second click (double-click) opens the visual
  // equation editor even though the first click already revealed the raw LaTeX source, while preserving normal
  // double-click word selection when editing raw LaTeX directly.
  let lastInlineClick: { time: number; pos: number } | null = null;
  const inlineDblClickHandler = EditorView.domEventHandlers({
    mousedown(event, view) {
      if (event.button !== 0 || view.state.readOnly || view.state.facet(markdownReadModeFacet)) {
        lastInlineClick = null;
        return false;
      }
      const targetEl = event.target instanceof Element ? event.target : null;
      const inlineMathEl = targetEl?.closest(".cm-md-inline-math");
      if (inlineMathEl && event.detail === 1) {
        try {
          const domPos = view.posAtDOM(inlineMathEl);
          lastInlineClick = { time: Date.now(), pos: Math.min(view.state.doc.length, domPos + 1) };
        } catch {
          lastInlineClick = null;
        }
        return false;
      }
      if (event.detail === 2 && lastInlineClick && Date.now() - lastInlineClick.time < 500) {
        const clickedPos = lastInlineClick.pos;
        lastInlineClick = null;
        const math = findMarkdownMathAt(view.state, clickedPos);
        if (math && !math.display) {
          const handler = view.state.facet(markdownEquationHandlerFacet);
          if (handler) {
            event.preventDefault();
            handler(math);
            return true;
          }
        }
      } else if (!inlineMathEl) {
        lastInlineClick = null;
      }
      return false;
    },
  });

  const isContentFocused = (view: EditorView) =>
    view.hasFocus || view.dom.ownerDocument.activeElement === view.contentDOM;

  // Sync contentDOM focus via both DOM focus/blur events and post-update microtask checks
  // (like Monaco's hasTextFocus) so the preview responds reliably even in unfocused/headless windows.
  const syncFocus = (view: EditorView) => {
    const focused = isContentFocused(view);
    if (view.dom.isConnected && focused !== (view.state.field(editorFocusField, false) ?? false)) {
      view.dispatch({ effects: setEditorFocusEffect.of(focused) });
    }
  };

  const focusSyncPlugin = ViewPlugin.fromClass(
    class {
      constructor(view: EditorView) {
        queueMicrotask(() => syncFocus(view));
      }

      update(update: ViewUpdate) {
        if (update.focusChanged || update.selectionSet || update.docChanged) {
          const view = update.view;
          queueMicrotask(() => syncFocus(view));
        }
      }
    },
  );

  const focusTrackingHandler = EditorView.domEventHandlers({
    focus(_event, view) {
      syncFocus(view);
      return false;
    },
    blur(_event, view) {
      if (view.state.field(editorFocusField, false)) {
        view.dispatch({ effects: setEditorFocusEffect.of(false) });
      }
      return false;
    },
  });

  return [
    editorFocusField,
    focusSyncPlugin,
    focusTrackingHandler,
    mathTooltipField,
    inlineDblClickHandler,
  ];
}
