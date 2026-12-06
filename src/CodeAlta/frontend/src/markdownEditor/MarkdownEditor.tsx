import { lazy, Suspense, useContext, useEffect, useImperativeHandle, useMemo, useRef, useState, useSyncExternalStore, type ReactNode, type Ref } from "react";
import { createPortal } from "react-dom";
import { defaultKeymap, history, historyKeymap } from "@codemirror/commands";
import { openSearchPanel, search, searchKeymap } from "@codemirror/search";
import { Compartment, EditorSelection, EditorState, Prec, Text, Transaction } from "@codemirror/state";
import { drawSelection, dropCursor, EditorView, keymap, placeholder as cmPlaceholder } from "@codemirror/view";
import type { EquationDraft } from "../EquationEditor";
import { MarkdownLinksContext, MarkdownLinkScopeContext } from "../MarkdownContent";
import type { MarkdownLinkScope } from "../markdownLinks";
import { useShellLanguage } from "../shellLanguage";
import { livePreviewExtension, markdownLinkHandlerFacet, markdownReadModeFacet } from "./livePreview";
import {
  getActiveFormattingState,
  insertLink,
  smartEnterCommand,
  smartShiftTabCommand,
  smartTabCommand,
  toggleInlineWrap,
  tryAutoCloseFence,
  tryPasteUrlAsLink,
  type ActiveFormattingState,
} from "./markdownCommands";
import {
  applyMarkdownEquation,
  equationCmKey,
  findMarkdownMathAt,
  markdownEquationHandlerFacet,
  markdownMathPreviewExtension,
  type MarkdownMathTarget,
} from "./markdownEquation";
import { createMarkdownLanguage, findFrontMatter } from "./markdownParser";
import { WidgetPortalRegistry } from "./portalRegistry";
import { richBlocksExtension } from "./richBlocks";
import { MarkdownToc } from "./MarkdownToc";
import { MarkdownToolbar } from "./MarkdownToolbar";

// MathLive and the visual equation editor are loaded on first use.
const EquationEditor = lazy(() => import("../EquationEditor"));

type ActiveEquation = Readonly<{
  draft: EquationDraft;
  from: number;
  to: number;
  target: MarkdownMathTarget | null;
}>;

/** Imperative handle exposed by `<MarkdownEditor>` for host panels (ProjectEditor, Artboards). */
export type MarkdownEditorHandle = Readonly<{
  focus: () => void;
  getValue: () => string;
  openSearch: () => void;
  /** Flushes any in-progress nested widget draft (such as an active table cell input) into the document. */
  flush: () => void;
  getScrollTop: () => number;
  setScrollTop: (top: number) => void;
  /** Scrolls the editor smoothly to a 1-based line number and places the cursor there. */
  revealLine: (line: number) => void;
  /** Opens the visual MathLive equation editor on the formula at the caret, or to insert a new equation. */
  editEquation: () => void;
}>;

export type MarkdownEditorProps = Readonly<{
  /** Canonical Markdown string. External updates are minimally diff-patched to preserve cursor & undo. */
  value: string;
  /** Called whenever the user edits the document. */
  onChange?: (nextValue: string) => void;
  /** Called on Ctrl/Cmd+S. */
  onSave?: (currentValue: string) => void;
  /** Disables all editing (renders purely as clean Markdown). */
  readOnly?: boolean;
  /** Visual mode: `"edit"` shows live preview reveal on cursor, `"read"` hides all syntax chrome. */
  mode?: "edit" | "read";
  /** Optional callback when the built-in Read/Edit toggle is clicked. */
  onModeChange?: (nextMode: "edit" | "read") => void;
  /** Controls toolbar visibility. `"visible"` shows formatting toolbar; `"hidden"` hides it. */
  toolbar?: "visible" | "hidden";
  /** Controls the floating Table of Contents overlay. `"auto"` shows it when headings or slides exist; `"hidden"` hides it. */
  toc?: "auto" | "hidden";
  /** Optional extra controls rendered at the far right of the toolbar (e.g. Save / Done). */
  trailingToolbar?: ReactNode;
  /** Optional relative link/image resolution scope for workspace files. */
  linkScope?: MarkdownLinkScope | null;
  /** Custom link click handler (defaults to `MarkdownLinksContext`). */
  onOpenLink?: (url: string, event: MouseEvent) => void;
  /** Placeholder text when the document is empty. */
  placeholder?: string;
  /** Accessible label for the editor surface. */
  ariaLabel?: string;
  /** Extra CSS class name on the outer container. */
  className?: string;
  /** Focus the editor on mount. */
  autoFocus?: boolean;
  /** Imperative ref handle. */
  handleRef?: Ref<MarkdownEditorHandle>;
  /** Optional cursor line/column callback for status bars. */
  onCursorChange?: (cursor: Readonly<{ line: number; column: number; selected: number }>) => void;
  /** Optional external CSS zoom scale (e.g. Board canvas zoom) so CodeMirror re-measures coordinates on zoom changes. */
  scale?: number;
}>;

const EMPTY_FORMATTING: ActiveFormattingState = {
  headingLevel: 0,
  bold: false,
  italic: false,
  strike: false,
  inlineCode: false,
  link: false,
  bulletList: false,
  orderedList: false,
  taskList: false,
  blockquote: false,
  codeBlock: false,
  inTable: false,
  inMath: false,
};

/** Normalizes CRLF/CR to LF for CodeMirror's internal document buffer. */
function normalizeLf(text: string): string {
  return text.includes("\r") ? text.replace(/\r\n?/g, "\n") : text;
}

/** Restores CRLF when the host document originally used CRLF line endings. */
function applyEol(text: string, eol: "\r\n" | "\n"): string {
  return eol === "\r\n" ? text.replace(/\n/g, "\r\n") : text;
}

/** Computes a minimal single-span diff between two LF-normalized strings so external updates keep cursor intact. */
function computeMinimalChange(prev: string, next: string): { from: number; to: number; insert: string } | null {
  if (prev === next) return null;
  let start = 0;
  const minLen = Math.min(prev.length, next.length);
  while (start < minLen && prev.charCodeAt(start) === next.charCodeAt(start)) start++;
  let prevEnd = prev.length;
  let nextEnd = next.length;
  while (prevEnd > start && nextEnd > start && prev.charCodeAt(prevEnd - 1) === next.charCodeAt(nextEnd - 1)) {
    prevEnd--;
    nextEnd--;
  }
  return { from: start, to: prevEnd, insert: next.slice(start, nextEnd) };
}

/**
 * CodeMirror 6 WYSIWYG ("Live Preview") Markdown Editor for CodeAlta Desktop.
 * - CommonMark + GFM (tables, task lists, strikethrough, autolinks)
 * - Live CodeAlta blocks: Mermaid (Pele), Vega-Lite, KaTeX, highlight.js, GFM alerts, front matter, images
 * - Full interactive React table authoring & editing
 * - Lossless raw Markdown source of truth (zero unintended `git diff` noise)
 */
export function MarkdownEditor({
  value,
  onChange,
  onSave,
  readOnly = false,
  mode = "edit",
  onModeChange,
  toolbar = "visible",
  toc = "auto",
  trailingToolbar,
  linkScope = null,
  onOpenLink,
  placeholder = "Start writing Markdown…",
  ariaLabel = "Markdown editor",
  className,
  autoFocus = false,
  handleRef,
  onCursorChange,
  scale,
}: MarkdownEditorProps) {
  const { t } = useShellLanguage();
  const hostLinks = useContext(MarkdownLinksContext);
  const hostScope = useContext(MarkdownLinkScopeContext);
  const effectiveScope = linkScope ?? hostScope;

  const containerRef = useRef<HTMLDivElement>(null);
  const surfaceHostRef = useRef<HTMLDivElement>(null);
  const viewRef = useRef<EditorView | null>(null);
  const [editorView, setEditorView] = useState<EditorView | null>(null);
  const [formatting, setFormatting] = useState<ActiveFormattingState>(EMPTY_FORMATTING);
  const [tocText, setTocText] = useState<string>(() => normalizeLf(value));
  const [activeLine, setActiveLine] = useState<number>(1);
  const [equation, setEquation] = useState<ActiveEquation | null>(null);

  const registry = useMemo(() => new WidgetPortalRegistry(), []);
  const portals = useSyncExternalStore(registry.subscribe, registry.snapshot, registry.snapshot);

  const readOnlyComp = useRef(new Compartment());
  const readModeComp = useRef(new Compartment());
  const linkHandlerComp = useRef(new Compartment());
  const placeholderComp = useRef(new Compartment());

  const callbacksRef = useRef({ onChange, onSave, onCursorChange, onOpenLink, hostLinks, effectiveScope });
  callbacksRef.current = { onChange, onSave, onCursorChange, onOpenLink, hostLinks, effectiveScope };

  const syncingExternalRef = useRef(false);
  const eolRef = useRef<"\r\n" | "\n">(value.includes("\r\n") ? "\r\n" : "\n");
  if (value.includes("\r\n")) eolRef.current = "\r\n";
  else if (value.includes("\n")) eolRef.current = "\n";
  const effectiveReadMode = readOnly || mode === "read";

  const openEquation = (explicitTarget?: MarkdownMathTarget) => {
    const view = viewRef.current;
    if (!view || view.state.readOnly || effectiveReadMode) return;
    registry.flushAll();
    if (explicitTarget) {
      setEquation({
        draft: { tex: explicitTarget.tex.trim(), display: explicitTarget.display },
        from: explicitTarget.from,
        to: explicitTarget.to,
        target: explicitTarget,
      });
      return;
    }
    const sel = view.state.selection.main;
    if (sel.empty) {
      const found = findMarkdownMathAt(view.state, sel.head);
      if (found) {
        setEquation({
          draft: { tex: found.tex.trim(), display: found.display },
          from: found.from,
          to: found.to,
          target: found,
        });
      } else {
        const line = view.state.doc.lineAt(sel.head);
        setEquation({
          draft: { tex: "", display: line.text.trim().length === 0 },
          from: sel.from,
          to: sel.to,
          target: null,
        });
      }
      return;
    }
    const found = findMarkdownMathAt(view.state, sel.from);
    if (found && found.from === sel.from && found.to === sel.to) {
      setEquation({
        draft: { tex: found.tex.trim(), display: found.display },
        from: found.from,
        to: found.to,
        target: found,
      });
      return;
    }
    const selected = view.state.doc.sliceString(sel.from, sel.to);
    setEquation({
      draft: { tex: selected, display: selected.includes("\n") },
      from: sel.from,
      to: sel.to,
      target: null,
    });
  };
  const openEquationRef = useRef(openEquation);
  openEquationRef.current = openEquation;

  const closeEquation = () => {
    setEquation(null);
    requestAnimationFrame(() => viewRef.current?.focus());
  };

  const insertEquation = (draft: EquationDraft) => {
    const view = viewRef.current;
    if (!view || !equation) {
      closeEquation();
      return;
    }
    applyMarkdownEquation(view, draft, equation.from, equation.to, equation.target);
    closeEquation();
  };

  const resolvedLinkHandler = useMemo(
    () => (url: string, event: MouseEvent) => {
      if (callbacksRef.current.onOpenLink) {
        callbacksRef.current.onOpenLink(url, event);
        return;
      }
      if (callbacksRef.current.hostLinks) {
        callbacksRef.current.hostLinks(url, callbacksRef.current.effectiveScope ?? null);
      }
    },
    [],
  );

  // Mount CodeMirror 6 instance once
  useEffect(() => {
    const parent = containerRef.current;
    if (!parent) return;

    const reportCursor = (state: EditorState) => {
      const sel = state.selection.main;
      const line = state.doc.lineAt(sel.head);
      setActiveLine(line.number);
      const cb = callbacksRef.current.onCursorChange;
      if (!cb) return;
      cb({
        line: line.number,
        column: sel.head - line.from + 1,
        selected: Math.abs(sel.to - sel.from),
      });
    };

    const customKeymap = Prec.high(
      keymap.of([
        {
          key: "Mod-s",
          run: view => {
            registry.flushAll();
            callbacksRef.current.onSave?.(applyEol(view.state.doc.toString(), eolRef.current));
            return true;
          },
        },
        { key: "Mod-b", run: toggleInlineWrap("**") },
        { key: "Mod-i", run: toggleInlineWrap("*") },
        { key: "Mod-Shift-x", run: toggleInlineWrap("~~") },
        { key: "Mod-Shift-c", run: toggleInlineWrap("`") },
        { key: "Mod-k", run: insertLink() },
        {
          key: equationCmKey,
          run: () => {
            openEquationRef.current();
            return true;
          },
        },
        { key: "Enter", run: smartEnterCommand },
        { key: "Tab", run: smartTabCommand },
        { key: "Shift-Tab", run: smartShiftTabCommand },
      ]),
    );

    const initialText = normalizeLf(value);
    const initialDoc = Text.of(initialText.split("\n"));
    const leadingFrontMatter = findFrontMatter(initialDoc);
    // Start caret right after leading YAML front matter so switching Preview -> Edit keeps front matter rendered cleanly until clicked.
    const initialCursor = leadingFrontMatter
      ? Math.min(initialDoc.length, leadingFrontMatter.to + 1)
      : 0;

    const state = EditorState.create({
      doc: initialDoc,
      selection: EditorSelection.cursor(initialCursor),
      extensions: [
        createMarkdownLanguage(),
        history(),
        drawSelection(),
        dropCursor(),
        EditorView.lineWrapping,
        search({ top: true }),
        customKeymap,
        keymap.of([...searchKeymap, ...defaultKeymap, ...historyKeymap]),
        readOnlyComp.current.of([
          EditorState.readOnly.of(effectiveReadMode),
          EditorView.editable.of(!effectiveReadMode),
        ]),
        readModeComp.current.of(markdownReadModeFacet.of(effectiveReadMode)),
        linkHandlerComp.current.of(markdownLinkHandlerFacet.of(resolvedLinkHandler)),
        markdownEquationHandlerFacet.of(target => openEquationRef.current(target)),
        placeholderComp.current.of(cmPlaceholder(placeholder)),
        EditorView.contentAttributes.of({
          "aria-label": ariaLabel,
          spellcheck: "true",
        }),
        EditorView.inputHandler.of((view, from, to, text) => {
          if (view.state.readOnly) return false;
          return tryAutoCloseFence(view, from, to, text);
        }),
        EditorView.domEventHandlers({
          paste(event, view) {
            if (view.state.readOnly) return false;
            const pasted = event.clipboardData?.getData("text/plain");
            if (pasted && tryPasteUrlAsLink(view, pasted)) {
              event.preventDefault();
              return true;
            }
            return false;
          },
        }),
        livePreviewExtension(),
        richBlocksExtension(registry),
        markdownMathPreviewExtension(t("Edit equation")),
        EditorView.updateListener.of(update => {
          if (update.docChanged) {
            const text = update.state.doc.toString();
            setTocText(text);
            if (!syncingExternalRef.current) {
              callbacksRef.current.onChange?.(applyEol(text, eolRef.current));
            }
          }
          if (update.docChanged || update.selectionSet) {
            setFormatting(getActiveFormattingState(update.state));
            reportCursor(update.state);
          }
        }),
      ],
    });

    const view = new EditorView({ state, parent });
    viewRef.current = view;
    setEditorView(view);
    setFormatting(getActiveFormattingState(view.state));
    reportCursor(view.state);

    if (autoFocus && !effectiveReadMode) {
      requestAnimationFrame(() => {
        if (view.dom.isConnected) view.focus();
      });
    }

    return () => {
      viewRef.current = null;
      setEditorView(null);
      view.destroy();
      registry.clear();
    };
  }, [registry]);

  // Synchronize external `value` changes minimally without polluting undo history or corrupting CRLF
  useEffect(() => {
    const view = viewRef.current;
    if (!view) return;
    const current = view.state.doc.toString();
    const normalized = normalizeLf(value);
    const diff = computeMinimalChange(current, normalized);
    if (!diff) return;
    syncingExternalRef.current = true;
    try {
      view.dispatch({ changes: diff, annotations: Transaction.addToHistory.of(false) });
    } finally {
      syncingExternalRef.current = false;
    }
  }, [value]);

  // Synchronize readOnly / Read-mode toggle dynamically
  useEffect(() => {
    const view = viewRef.current;
    if (!view) return;
    view.dispatch({
      effects: [
        readOnlyComp.current.reconfigure([
          EditorState.readOnly.of(effectiveReadMode),
          EditorView.editable.of(!effectiveReadMode),
        ]),
        readModeComp.current.reconfigure(markdownReadModeFacet.of(effectiveReadMode)),
      ],
    });
  }, [effectiveReadMode]);

  useEffect(() => {
    const view = viewRef.current;
    if (!view) return;
    view.dispatch({
      effects: placeholderComp.current.reconfigure(cmPlaceholder(placeholder)),
    });
  }, [placeholder]);

  useEffect(() => {
    if (scale === undefined) return;
    viewRef.current?.requestMeasure();
  }, [scale]);

  useImperativeHandle(handleRef, () => ({
    focus() {
      viewRef.current?.focus();
    },
    getValue() {
      const raw = viewRef.current?.state.doc.toString();
      return raw !== undefined ? applyEol(raw, eolRef.current) : value;
    },
    openSearch() {
      const view = viewRef.current;
      if (view) {
        openSearchPanel(view);
      }
    },
    flush() {
      registry.flushAll();
    },
    getScrollTop() {
      return viewRef.current?.scrollDOM.scrollTop ?? 0;
    },
    setScrollTop(top: number) {
      if (viewRef.current) viewRef.current.scrollDOM.scrollTop = Math.max(0, top);
    },
    revealLine(lineNumber: number) {
      const view = viewRef.current;
      if (!view) return;
      const clamped = Math.max(1, Math.min(view.state.doc.lines, Math.floor(lineNumber)));
      const line = view.state.doc.line(clamped);
      view.dispatch({
        selection: EditorSelection.cursor(line.from),
        effects: EditorView.scrollIntoView(line.from, { y: "start", yMargin: 48 }),
      });
      view.focus();
    },
    editEquation() {
      openEquationRef.current();
    },
  }), [value, registry]);

  const content = (
    <div
      className={`ca-md-editor${className ? ` ${className}` : ""}`}
      data-editor-keys
      data-mode={effectiveReadMode ? "read" : "edit"}
      onKeyDown={e => {
        if (!e.defaultPrevented && (e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === "s") {
          e.preventDefault();
          e.stopPropagation();
          registry.flushAll();
          const current = viewRef.current?.state.doc.toString();
          callbacksRef.current.onSave?.(current !== undefined ? applyEol(current, eolRef.current) : value);
        }
      }}
    >
      {toolbar === "visible" && (
        <MarkdownToolbar
          view={editorView}
          formatting={formatting}
          readMode={effectiveReadMode}
          readOnly={readOnly}
          showModeToggle={!readOnly && !!onModeChange}
          onToggleMode={onModeChange ? () => onModeChange(mode === "read" ? "edit" : "read") : undefined}
          onOpenSearch={() => {
            if (viewRef.current) openSearchPanel(viewRef.current);
          }}
          onOpenEquation={() => openEquationRef.current()}
          trailing={trailingToolbar}
        />
      )}
      <div ref={surfaceHostRef} className="ca-md-surface-wrap">
        <div ref={containerRef} className="ca-md-surface" />
        {toc !== "hidden" && (
          <MarkdownToc
            text={tocText}
            activeLine={activeLine}
            boundsRef={surfaceHostRef}
            onNavigateLine={lineNumber => {
              const view = viewRef.current;
              if (!view) return;
              const clamped = Math.max(1, Math.min(view.state.doc.lines, Math.floor(lineNumber)));
              const line = view.state.doc.line(clamped);
              view.dispatch({
                selection: EditorSelection.cursor(line.from),
                effects: EditorView.scrollIntoView(line.from, { y: "start", yMargin: 48 }),
              });
              view.focus();
            }}
          />
        )}
      </div>
      {portals.map(entry => createPortal(entry.render(), entry.container, entry.id))}
      {equation && (
        <Suspense fallback={null}>
          <EquationEditor
            draft={equation.draft}
            editing={equation.target !== null}
            onInsert={insertEquation}
            onClose={closeEquation}
          />
        </Suspense>
      )}
    </div>
  );

  return effectiveScope !== hostScope ? (
    <MarkdownLinkScopeContext.Provider value={effectiveScope}>
      {content}
    </MarkdownLinkScopeContext.Provider>
  ) : content;
}
