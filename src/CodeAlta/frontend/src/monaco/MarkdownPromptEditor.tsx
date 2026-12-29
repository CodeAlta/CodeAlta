import { useImperativeHandle, useLayoutEffect, useRef, type ClipboardEventHandler, type KeyboardEventHandler, type Ref } from "react";
import "monaco-editor/languages/definitions/markdown/register.js";
import { followPageFont, followShellTheme, monaco, pageFontOptions } from "./monacoEnvironment";

/**
 * Chromium gives copy, cut and paste to the element that holds the selection of the page, not to the focused one, and
 * the EditContext of a Monaco editor does not keep that selection after a modal closes over it. Put the page selection
 * back in the focused EditContext element before the browser runs a clipboard command.
 */
export function keepEditContextSelection(page: Document, focused: EventTarget | null): void {
  const current = page.getSelection();
  if (!current || !(focused instanceof Element) || !(focused as Element & { editContext?: unknown }).editContext) return;
  if (current.anchorNode && focused.contains(current.anchorNode)) return;
  current.collapse(focused, 0);
}

export type MarkdownPromptEditorHandle = Pick<HTMLTextAreaElement, "value" | "disabled" | "selectionStart" | "selectionEnd"
  | "isConnected" | "focus" | "contains" | "closest" | "setSelectionRange" | "addEventListener" | "removeEventListener"> & {
  /** Starts an empty draft without carrying undo history across questions. */
  reset: () => void;
  /** Replaces the given offsets as one undoable edit, leaving the caret after the insertion. */
  replaceRange: (start: number, end: number, text: string) => void;
  /** Replaces the whole text, as one step of undo, with the caret at its end. */
  replaceText: (text: string) => void;
};

export type MarkdownPromptEditorProps = {
  ref?: Ref<MarkdownPromptEditorHandle>;
  value: string;
  onChange: (text: string) => void;
  disabled?: boolean;
  expanded?: boolean;
  /** Something is shown in its place: the editor is hidden, its text and its size kept. */
  covered?: boolean;
  id?: string;
  className?: string;
  label: string;
  placeholder?: string;
  /** Alternate placeholder for a narrow editor. */
  compactPlaceholder?: string;
  /** Minimum auto-sized height in pixels when not expanded. */
  minHeight?: number;
  /** Maximum auto-sized height in pixels when not expanded; content scrolls beyond this height. */
  maxHeight?: number;
  /** Top and bottom internal Monaco padding in pixels. */
  padding?: number;
  /** Maximum UTF-16 code units allowed in the editor; edits past this limit are undone. */
  maxLength?: number;
  /** Whether the placeholder is a prompt suggested to the user, which a key takes, and not the usual hint. */
  suggested?: boolean;
  /** The text is a command for a shell (a prompt started with `!`): the editor says so. */
  shell?: boolean;
  onPaste?: ClipboardEventHandler<HTMLElement>;
  onKeyDown?: KeyboardEventHandler<HTMLDivElement>;
  onCompositionStart?: () => void;
  onContentChange?: (next: string, previous: string, changes: readonly monaco.editor.IModelContentChange[]) => void;
  onSelectionChange?: () => void;
  /** Optional lifecycle hook invoked right after Monaco creation; return a disposer run before editor/model disposal. */
  onEditorReady?: (instance: monaco.editor.IStandaloneCodeEditor, model: monaco.editor.ITextModel, host: HTMLDivElement) => (() => void) | void;
};

/**
 * Shared auto-expanding Monaco Markdown prompt editor used by the main composer, Side Question panel, and Fork dialog.
 * Handles Markdown tokenization, shell theme & font syncing, dead-key/IME compatibility (via `monacoEnvironment`),
 * Chromium EditContext selection restoration, max-length guarding, and React StrictMode-safe disposal.
 */
export function MarkdownPromptEditor({
  ref,
  value,
  onChange,
  disabled = false,
  expanded = false,
  covered = false,
  id,
  className,
  label,
  placeholder,
  compactPlaceholder,
  minHeight = 40,
  maxHeight = 160,
  padding = 8,
  maxLength = 32768,
  suggested = false,
  shell = false,
  onPaste,
  onKeyDown,
  onCompositionStart,
  onContentChange,
  onSelectionChange,
  onEditorReady,
}: MarkdownPromptEditorProps) {
  const host = useRef<HTMLDivElement>(null);
  const editor = useRef<monaco.editor.IStandaloneCodeEditor>(null);
  const syncing = useRef(false);
  const latest = useRef({ value, onChange, disabled, minHeight, maxHeight, maxLength, onContentChange, onSelectionChange, onEditorReady });
  latest.current = { value, onChange, disabled, minHeight, maxHeight, maxLength, onContentChange, onSelectionChange, onEditorReady };

  useLayoutEffect(() => {
    const node = host.current!;
    const model = monaco.editor.createModel(latest.current.value, "markdown");
    const instance = monaco.editor.create(node.firstElementChild as HTMLElement, {
      model,
      automaticLayout: true,
      ariaLabel: label,
      readOnly: latest.current.disabled,
      ...pageFontOptions("prompt"),
      minimap: { enabled: false },
      lineNumbers: "off",
      glyphMargin: false,
      folding: false,
      lineDecorationsWidth: 0,
      lineNumbersMinChars: 0,
      scrollBeyondLastLine: false,
      wordWrap: "on",
      overviewRulerLanes: 0,
      renderLineHighlight: "none",
      stickyScroll: { enabled: false },
      padding: { top: padding, bottom: padding },
      scrollbar: { alwaysConsumeMouseWheel: false },
      quickSuggestions: false,
      suggestOnTriggerCharacters: false,
      tabFocusMode: true,
      links: false,
      occurrencesHighlight: "off",
      matchBrackets: "never",
      // Overflow widgets (such as formula previews) must not be clipped by the editor frame.
      fixedOverflowWidgets: true,
    });
    editor.current = instance;
    const unfollowTheme = followShellTheme();
    const unfollowFont = followPageFont(instance, "prompt");

    const size = () => {
      if (expanded) { node.style.height = ""; return; }
      const { minHeight: min, maxHeight: max } = latest.current;
      node.style.height = `${Math.max(min, Math.min(max, instance.getContentHeight()))}px`;
    };
    const resized = instance.onDidContentSizeChange(size);
    size();

    let reverting = false;
    let disposed = false;
    let pendingInput = false;
    let lastSelection = instance.getSelection();
    let previous = model.getValue();
    // Monaco fires onDidChangeContent before updating instance.getSelection(). Flush the synthetic `input` event right
    // after the synchronous cursor update (or on a microtask if the selection did not move, e.g. forward Delete) so
    // listeners like prompt pickers always observe matching value and caret offsets.
    const flushInput = () => {
      if (!pendingInput || disposed) return;
      pendingInput = false;
      node.dispatchEvent(new Event("input", { bubbles: true }));
    };
    const changed = model.onDidChangeContent(event => {
      if (reverting) return;
      const next = model.getValue();
      const limit = latest.current.maxLength;
      if (limit > 0 && next.length > limit) {
        // Undo targets this model even if another editor has focus. A single undo can
        // include earlier valid keystrokes: never let it roll back the accepted draft.
        reverting = true;
        try {
          if (!event.isUndoing) void model.undo();
          if (model.getValue() !== previous) model.setValue(previous);
          if (lastSelection) instance.setSelection(lastSelection);
        } finally { reverting = false; }
        return;
      }
      latest.current.onContentChange?.(next, previous, event.changes);
      previous = next;
      if (!syncing.current) latest.current.onChange(next);
      pendingInput = true;
      queueMicrotask(flushInput);
    });
    const selection = instance.onDidChangeCursorSelection(() => {
      if (reverting) return;
      lastSelection = instance.getSelection();
      flushInput();
      node.dispatchEvent(new Event("select"));
      latest.current.onSelectionChange?.();
    });

    const page = node.ownerDocument;
    const keepPageSelection = (event: Event) => keepEditContextSelection(page, event.target);
    node.addEventListener("keydown", keepPageSelection, true);
    const cleanupReady = latest.current.onEditorReady?.(instance, model, node);

    return () => {
      disposed = true;
      pendingInput = false;
      cleanupReady?.();
      node.removeEventListener("keydown", keepPageSelection, true);
      unfollowTheme();
      unfollowFont();
      changed.dispose();
      selection.dispose();
      resized.dispose();
      instance.dispose();
      model.dispose();
      editor.current = null;
    };
  }, [expanded]);

  useLayoutEffect(() => {
    const instance = editor.current;
    const node = host.current;
    if (!instance || !node) return;
    instance.updateOptions({ readOnly: disabled, ariaLabel: label, padding: { top: padding, bottom: padding } });
    const model = instance.getModel()!;
    // Monaco normalizes edits to the model's EOL. Do not rewrite an equivalent draft on
    // every label/disabled change, or echo a controlled write as a fresh user edit.
    const current = model.getValue();
    if (current !== value && current !== value.replace(/\r\n?|\n/g, model.getEOL())) {
      syncing.current = true;
      try {
        instance.pushUndoStop();
        instance.executeEdits("draft", [{ range: model.getFullModelRange(), text: value }], () =>
          [monaco.Selection.fromPositions(model.getFullModelRange().getEndPosition())]);
        instance.pushUndoStop();
      } finally { syncing.current = false; }
    }
    if (!expanded) node.style.height = `${Math.max(minHeight, Math.min(maxHeight, instance.getContentHeight()))}px`;
  }, [value, disabled, label, padding, minHeight, maxHeight, expanded]);

  useImperativeHandle(ref, () => ({
    get value() { return editor.current?.getValue() ?? latest.current.value; },
    get disabled() { return latest.current.disabled; },
    get isConnected() { return host.current?.isConnected ?? false; },
    get selectionStart() { const e = editor.current; return e?.getModel()?.getOffsetAt(e.getSelection()!.getStartPosition()) ?? 0; },
    get selectionEnd() { const e = editor.current; return e?.getModel()?.getOffsetAt(e.getSelection()!.getEndPosition()) ?? 0; },
    focus: () => editor.current?.focus(),
    contains: node => host.current?.contains(node) ?? false,
    closest: ((selector: string) => host.current?.closest(selector) ?? null) as MarkdownPromptEditorHandle["closest"],
    setSelectionRange: (start, end) => {
      const model = editor.current?.getModel();
      if (!model) return;
      const a = model.getPositionAt(start ?? 0), b = model.getPositionAt(end ?? 0);
      editor.current?.setSelection(new monaco.Selection(a.lineNumber, a.column, b.lineNumber, b.column));
    },
    addEventListener: (...args: Parameters<HTMLElement["addEventListener"]>) => host.current?.addEventListener(...args),
    removeEventListener: (...args: Parameters<HTMLElement["removeEventListener"]>) => host.current?.removeEventListener(...args),
    reset: () => editor.current?.getModel()?.setValue(""),
    replaceRange: (start, end, text) => {
      const instance = editor.current, model = instance?.getModel();
      if (!instance || !model || latest.current.disabled) return;
      const range = monaco.Range.fromPositions(model.getPositionAt(start), model.getPositionAt(end));
      instance.pushUndoStop();
      instance.executeEdits("attachment", [{ range, text, forceMoveMarkers: true }], inverse =>
        [monaco.Selection.fromPositions(inverse[0].range.getEndPosition())]);
      instance.pushUndoStop();
      const caret = instance.getPosition();
      if (caret) instance.revealPosition(caret);
    },
    replaceText: text => {
      const instance = editor.current, model = instance?.getModel();
      if (!instance || !model || latest.current.disabled || model.getValue() === text) return;
      instance.pushUndoStop();
      instance.executeEdits("replace", [{ range: model.getFullModelRange(), text, forceMoveMarkers: true }], () => {
        const end = model.getFullModelRange().getEndPosition();
        return [new monaco.Selection(end.lineNumber, end.column, end.lineNumber, end.column)];
      });
      instance.pushUndoStop();
    },
  }), []);

  const classes = `prompt-editor${expanded ? " expanded" : ""}${covered ? " covered" : ""}${className ? ` ${className}` : ""}`;
  return <div id={id} ref={host} className={classes}
    tabIndex={-1} onFocus={event => { if (event.target === event.currentTarget) editor.current?.focus(); }}
    onKeyDownCapture={onKeyDown}
    onPasteCapture={event => { onPaste?.(event); if (event.defaultPrevented) event.stopPropagation(); }}
    onCompositionStart={onCompositionStart}
    aria-label={label} aria-disabled={disabled || undefined}
    data-shell={shell ? "" : undefined}
    data-empty={!value ? "" : undefined}
    data-placeholder={!value ? placeholder : undefined}
    data-compact-placeholder={!value ? compactPlaceholder : undefined}
    data-suggested={!value && placeholder && suggested ? "" : undefined}
    // The placeholder is drawn by a style: a suggested prompt is also said to who does not see it.
    aria-description={!value && placeholder && suggested ? placeholder : undefined}>
    <div className="prompt-editor-surface" />
  </div>;
}
