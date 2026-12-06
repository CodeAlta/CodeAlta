import { useContext, useImperativeHandle, useLayoutEffect, useMemo, useRef, type ClipboardEventHandler, type KeyboardEventHandler, type Ref } from "react";
import "monaco-editor/languages/definitions/markdown/register.js";
import type { AttachmentReferences } from "./promptImages";
import { promptEditorMinimum } from "./composerHeight";
import { equationKey, equationKeybinding, useEquationEditing } from "./equationEditing";
import { followPageFont, followShellTheme, monaco, pageFontOptions } from "./monaco/monacoEnvironment";
import { attachPromptMath } from "./promptMath";
import { promptTypeEvent } from "./promptTyping";
import { useShellLanguage } from "./shellLanguage";
import { SkillChoicesContext, skillMentionSpans, skillNames, type SkillChoices, type SkillMentionSpan } from "./skillMentions";
import { spokenInsertion } from "./speech/spokenText";

export { equationKey } from "./equationEditing";
export type PromptInput = Pick<HTMLTextAreaElement, "value" | "disabled" | "selectionStart" | "selectionEnd"
  | "isConnected" | "focus" | "contains" | "closest" | "setSelectionRange" | "addEventListener" | "removeEventListener"> & {
  /**
   * Writes a spoken piece at the caret, in place of the selection, as one step of undo; the caret ends after
   * it. It is separated by a space from the word it follows. False when the editor took nothing.
   */
  insertAtCaret: (text: string) => boolean;
  /** Shows a text greyed at the caret that is no part of the prompt, of its draft or of undo; an empty text removes it. */
  setInterimText: (text: string) => void;
  /** Opens the equation editor on the formula at the caret, or on the selection, to write it back as LaTeX. */
  editEquation: () => void;
  /** Replaces the given offsets as one undoable edit, leaving the caret after the insertion. */
  replaceRange: (start: number, end: number, text: string) => void;
  /** Replaces the whole text, as one step of undo, with the caret at its end. */
  replaceText: (text: string) => void;
};

export function PromptEditor({ ref, value, onChange, disabled = false, expanded = false, id, label, placeholder,
  suggested = false, attachmentReferences, onPaste, onKeyDown, onCompositionStart, onType, covered = false, shell = false }: {
  ref?: Ref<PromptInput>; value: string; onChange: (text: string) => void; disabled?: boolean; expanded?: boolean;
  id?: string; label: string; placeholder?: string; onPaste?: ClipboardEventHandler<HTMLElement>;
  /** Whether the placeholder is a prompt suggested to the user, which a key takes, and not the usual hint. */
  suggested?: boolean;
  attachmentReferences?: AttachmentReferences;
  onKeyDown?: KeyboardEventHandler<HTMLDivElement>; onCompositionStart?: () => void;
  /**
   * Text typed while the keyboard was elsewhere (`typeIntoPrompt`), before the editor types it: true when the owner took
   * it, as its keys do for a key pressed in the editor.
   */
  onType?: (text: string) => boolean;
  /** Something is shown in its place: the editor is hidden, its text and its size kept. */
  covered?: boolean;
  /** The text is a command for a shell (a prompt started with `!`): the editor says so. */
  shell?: boolean;
}) {
  const { t } = useShellLanguage();
  const host = useRef<HTMLDivElement>(null);
  const editor = useRef<monaco.editor.IStandaloneCodeEditor>(null);
  const latest = useRef({ value, onChange, disabled, onType, attachmentReferences }); latest.current = { value, onChange, disabled, onType, attachmentReferences };
  // The formula at the caret (or the one given), or the selection, in the equation editor.
  const equations = useEquationEditing(editor, () => !latest.current.disabled);
  // What a dictation is hearing: a decoration at the caret, which the text of the model never holds.
  const interim = useRef<{ text: string; shown: monaco.editor.IEditorDecorationsCollection | null }>({ text: "", shown: null });
  // The `/name` of the skills of the project in front are shown as skills: they are given to the model with the prompt.
  const skillChoices = useContext(SkillChoicesContext);
  // A command for a shell (`!`) names no skill.
  const knownSkills = useMemo(() => skillNames(shell ? null : skillChoices?.skills), [shell, skillChoices?.skills]);
  const skillMarks = useRef<{ known: ReadonlySet<string>; mentions: SkillChoices["mentions"] | null; asked: number; shown: monaco.editor.IEditorDecorationsCollection | null }>(
    { known: knownSkills, mentions: null, asked: 0, shown: null });
  skillMarks.current.known = knownSkills; skillMarks.current.mentions = skillChoices?.mentions ?? null;
  function markSkills() {
    const instance = editor.current, model = instance?.getModel(), marks = skillMarks.current;
    if (!instance || !model) return;
    const text = model.getValue(), known = marks.known, asked = ++marks.asked;
    const show = (spans: readonly SkillMentionSpan[]) => {
      // A mark does not grow with what is typed at its end: `/tdd` followed by a letter is no longer that skill.
      const decorations = spans.map(span => ({ range: monaco.Range.fromPositions(model.getPositionAt(span.start), model.getPositionAt(span.end)),
        options: { description: "skill-mention", inlineClassName: "prompt-skill-mention", stickiness: monaco.editor.TrackedRangeStickiness.NeverGrowsWhenTypingAtEdges } }));
      if (marks.shown) marks.shown.set(decorations);
      else if (decorations.length) marks.shown = instance.createDecorationsCollection(decorations);
    };
    // The host is asked only for a prompt that may name a skill: it says which `/name` are outside code, as it reads the
    // prompt when it is sent. Until it answers, the marks shown follow the text.
    if (!marks.mentions || skillMentionSpans(text, known).length === 0) { show([]); return; }
    void marks.mentions(text).then(spans => {
      if (asked === marks.asked && editor.current === instance && !model.isDisposed() && model.getValue() === text)
        show(spans.filter(span => known.has(span.name.toLowerCase())));
    }, () => { /* The prompt stays without marks; it is sent as written. */ });
  }
  // The character before the caret, a line break at the start of a line, nothing at the start of the prompt.
  function beforeCaret(model: monaco.editor.ITextModel, position: monaco.IPosition) {
    return position.column > 1 ? model.getValueInRange(new monaco.Range(position.lineNumber, position.column - 1, position.lineNumber, position.column))
      : position.lineNumber > 1 ? "\n" : "";
  }
  function showInterim() {
    const instance = editor.current, model = instance?.getModel(), node = host.current;
    if (!instance || !model || !node) return;
    const position = instance.getSelection()?.getStartPosition() ?? model.getFullModelRange().getEndPosition();
    const content = interim.current.text ? spokenInsertion(beforeCaret(model, position), interim.current.text) : "";
    // The placeholder of an empty prompt gives its place to what is being said.
    node.toggleAttribute("data-interim", !!content);
    const decorations = content ? [{ range: monaco.Range.fromPositions(position), options: { description: "speech-interim", showIfCollapsed: true,
      after: { content, inlineClassName: "speech-interim", cursorStops: monaco.editor.InjectedTextCursorStops.None } } }] : [];
    if (interim.current.shown) interim.current.shown.set(decorations);
    else if (decorations.length) interim.current.shown = instance.createDecorationsCollection(decorations);
  }
  useLayoutEffect(() => {
    const node = host.current!;
    const model = monaco.editor.createModel(latest.current.value, "markdown");
    const instance = monaco.editor.create(node.firstElementChild as HTMLElement, { model, automaticLayout: true, ariaLabel: label,
      readOnly: latest.current.disabled, ...pageFontOptions("prompt"),
      minimap: { enabled: false }, lineNumbers: "off", glyphMargin: false, folding: false,
      lineDecorationsWidth: 0, lineNumbersMinChars: 0, scrollBeyondLastLine: false, wordWrap: "on",
      overviewRulerLanes: 0, renderLineHighlight: "none", stickyScroll: { enabled: false },
      padding: { top: 12, bottom: 12 }, scrollbar: { alwaysConsumeMouseWheel: false },
      quickSuggestions: false, suggestOnTriggerCharacters: false, tabFocusMode: true, links: false, occurrencesHighlight: "off", matchBrackets: "never",
      // The preview of a formula is drawn above the editor, which its frame clips: it is fixed to the window instead.
      fixedOverflowWidgets: true });
    editor.current = instance;
    const unfollowTheme = followShellTheme(), unfollowFont = followPageFont(instance, "prompt");
    // Formulas are previewed as they are written; Alt+= (Word's key for an equation) opens the equation editor, here and
    // in the large editor, where the shortcuts of the window are off.
    const detachMath = attachPromptMath(instance, { editLabel: `${t("Edit equation")} (${equationKey})`, onEdit: equations.open });
    // An action, not a command: the command of a standalone editor is the page's, and would answer the key in another editor.
    const equationAction = instance.addAction({ id: "codealta.insertEquation", label: t("Insert equation"), keybindings: [equationKeybinding()], run: () => equations.open() });

    const size = () => { if (!expanded) node.style.height = `${Math.max(promptEditorMinimum, Math.min(248, instance.getContentHeight()))}px`; };
    const resized = instance.onDidContentSizeChange(size); size();
    let updating = false;
    let previous = model.getValue();
    const changed = model.onDidChangeContent(event => {
      if (updating) return;
      const next = model.getValue();
      if (next.length > 32768) {
        updating = true; instance.trigger("prompt", "undo", null); updating = false; return;
      }
      latest.current.attachmentReferences?.follow(previous, next, event.changes);
      previous = next;
      if (next !== latest.current.value) latest.current.onChange(next);
      markSkills();
      node.dispatchEvent(new Event("input", { bubbles: true }));
    });
    const selection = instance.onDidChangeCursorSelection(() => {
      node.dispatchEvent(new Event("select"));
      // What is being said follows the caret.
      if (interim.current.text) showInterim();
    });
    // Chromium gives copy, cut and paste to the element that holds the selection of the page, not to the focused one, and
    // the EditContext of the editor does not keep that selection: a modal window closed over the prompt (the `#` and `@`
    // pickers) gives the focus back to the editor but leaves the selection where the window was removed, without a
    // `selectionchange`, and Ctrl+C, Ctrl+X and Ctrl+V then did nothing. A key pressed in the editor puts the selection
    // back in what takes the keys, before the browser runs the command of the key.
    const page = node.ownerDocument;
    const selectionIn = (focused: EventTarget | null) => {
      const current = page.getSelection();
      if (!current || !(focused instanceof Element) || !(focused as Element & { editContext?: unknown }).editContext) return;
      if (current.anchorNode && focused.contains(current.anchorNode)) return;
      current.collapse(focused, 0);
    };
    const keepPageSelection = (event: Event) => selectionIn(event.target);
    node.addEventListener("keydown", keepPageSelection, true);
    // A key redirected from outside the editor types through Monaco, at its selection, and leaves Chromium's page
    // selection in its EditContext too: the original keydown never passed through keepPageSelection.
    const typed = (event: Event) => {
      const text = (event as CustomEvent<unknown>).detail;
      if (typeof text !== "string" || !text || latest.current.disabled) return;
      event.preventDefault();
      instance.focus();
      if (latest.current.onType?.(text)) return;
      selectionIn(page.activeElement);
      instance.trigger("keyboard", "type", { text });
      const caret = instance.getPosition();
      if (caret) instance.revealPosition(caret);
    };
    node.addEventListener(promptTypeEvent, typed);
    markSkills();
    return () => { node.removeEventListener("keydown", keepPageSelection, true); node.removeEventListener(promptTypeEvent, typed);
      detachMath(); equationAction.dispose(); unfollowTheme(); unfollowFont(); changed.dispose(); selection.dispose(); resized.dispose(); instance.dispose(); model.dispose(); editor.current = null;
      interim.current = { text: "", shown: null }; skillMarks.current.shown = null; skillMarks.current.asked++; node.removeAttribute("data-interim"); };
  }, [expanded]);
  useLayoutEffect(markSkills, [knownSkills, skillChoices?.mentions]);
  useImperativeHandle(ref, () => ({
    get value() { return editor.current?.getValue() ?? latest.current.value; },
    get disabled() { return latest.current.disabled; },
    get isConnected() { return host.current?.isConnected ?? false; },
    get selectionStart() { const e = editor.current; return e?.getModel()?.getOffsetAt(e.getSelection()!.getStartPosition()) ?? 0; },
    get selectionEnd() { const e = editor.current; return e?.getModel()?.getOffsetAt(e.getSelection()!.getEndPosition()) ?? 0; },
    focus: () => editor.current?.focus(), contains: node => host.current?.contains(node) ?? false,
    closest: ((selector: string) => host.current?.closest(selector) ?? null) as PromptInput["closest"],
    setSelectionRange: (start, end) => { const model = editor.current?.getModel(); if (!model) return;
      const a = model.getPositionAt(start ?? 0), b = model.getPositionAt(end ?? 0);
      editor.current?.setSelection(new monaco.Selection(a.lineNumber, a.column, b.lineNumber, b.column)); },
    addEventListener: (...args: Parameters<HTMLElement["addEventListener"]>) => host.current?.addEventListener(...args),
    removeEventListener: (...args: Parameters<HTMLElement["removeEventListener"]>) => host.current?.removeEventListener(...args),
    insertAtCaret: text => {
      const instance = editor.current, model = instance?.getModel();
      if (!instance || !model || latest.current.disabled) return false;
      const range = instance.getSelection() ?? monaco.Range.fromPositions(model.getFullModelRange().getEndPosition());
      const insertion = spokenInsertion(beforeCaret(model, range.getStartPosition()), text);
      if (!insertion) return false;
      // The same path as typing: the change of the model tells the owner of the draft, and a text that is too long is undone.
      instance.pushUndoStop();
      const done = instance.executeEdits("dictation", [{ range, text: insertion, forceMoveMarkers: true }], inverse => {
        const end = inverse[0].range.getEndPosition();
        return [new monaco.Selection(end.lineNumber, end.column, end.lineNumber, end.column)];
      });
      instance.pushUndoStop();
      const caret = instance.getPosition();
      if (caret) instance.revealPosition(caret);
      return done;
    },
    setInterimText: text => { interim.current.text = text; showInterim(); },
    editEquation: () => equations.open(),
    replaceRange: (start, end, text) => {
      const instance = editor.current, model = instance?.getModel();
      if (!instance || !model || latest.current.disabled) return;
      const range = monaco.Range.fromPositions(model.getPositionAt(start), model.getPositionAt(end));
      instance.pushUndoStop();
      instance.executeEdits("attachment", [{ range, text, forceMoveMarkers: true }], inverse =>
        [monaco.Selection.fromPositions(inverse[0].range.getEndPosition())]);
      instance.pushUndoStop();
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
  useLayoutEffect(() => {
    const instance = editor.current;
    if (!instance) return;
    instance.updateOptions({ readOnly: disabled, ariaLabel: label });
    if (instance.getValue() !== value) {
      const model = instance.getModel()!;
      instance.executeEdits("draft", [{ range: model.getFullModelRange(), text: value }]);
    }
  }, [value, disabled, label]);
  return <><div id={id} ref={host} className={`prompt-editor${expanded ? " expanded" : ""}${covered ? " covered" : ""}`}
    tabIndex={-1} onFocus={event => { if (event.target === event.currentTarget) editor.current?.focus(); }}
    onKeyDownCapture={onKeyDown} onPasteCapture={event => { onPaste?.(event); if (event.defaultPrevented) event.stopPropagation(); }} onCompositionStart={onCompositionStart}
    aria-label={label} aria-disabled={disabled || undefined} data-shell={shell ? "" : undefined} data-empty={!value ? "" : undefined} data-placeholder={!value ? placeholder : undefined} data-suggested={!value && placeholder && suggested ? "" : undefined}
    // The placeholder is drawn by a style: a suggested prompt is also said to who does not see it.
    aria-description={!value && placeholder && suggested ? placeholder : undefined}><div className="prompt-editor-surface" /></div>
    {equations.window}
  </>;
}
