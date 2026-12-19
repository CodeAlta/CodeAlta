import { useCallback, useContext, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState, type ClipboardEventHandler, type KeyboardEventHandler, type Ref } from "react";
import type { AttachmentReferences } from "./promptImages";
import { showToast } from "./appToaster";
import { promptEditorMinimum } from "./composerHeight";
import { equationKey, equationKeybinding, useEquationEditing } from "./equationEditing";
import { keepEditContextSelection, MarkdownPromptEditor, type MarkdownPromptEditorHandle } from "./monaco/MarkdownPromptEditor";
import { monaco } from "./monaco/monacoEnvironment";
import { attachPromptMath } from "./promptMath";
import { isModelReferenceKey, promptKeysHint, wrappingPromptKeysHint } from "./promptKeys";
import { promptPickerOpenEvent } from "./promptPicker";
import { promptTypeEvent } from "./promptTyping";
import { useShellLanguage } from "./shellLanguage";
import { SkillChoicesContext, skillMentionSpans, skillNames, type SkillChoices, type SkillMentionSpan } from "./skillMentions";
import { maximumPromptLength, planPromptQuoteInsertion } from "./selectionComments/selectionComments";
import { QuickCreateBar, type QuickCreateDraft } from "./snippets/QuickCreateBar";
import { deriveSnippetTitle, findEffectiveSnippet, matchSnippetGesture, snippetInsertionText, type SnippetScope } from "./snippets/snippetModel";
import { useSnippetsContext } from "./snippets/snippetsContext";
import { spokenInsertion } from "./speech/spokenText";

export { equationKey } from "./equationEditing";
/** Event dispatched onto the active `.prompt-editor` element to insert a snippet at its caret. */
export const snippetInsertEvent = "codealta:insert-snippet";
export type PromptInput = Omit<MarkdownPromptEditorHandle, "reset"> & {
  /**
   * Writes a spoken piece at the caret, in place of the selection, as one step of undo; the caret ends after
   * it. It is separated by a space from the word it follows. False when the editor took nothing.
   */
  insertAtCaret: (text: string) => boolean;
  /** Append a timeline quote as one undoable edit and focus the reply line. */
  insertQuote: (quote: string) => boolean;
  /** Inserts a reusable snippet at the caret/selection as one undoable edit with a brief visual highlight. */
  insertSnippet: (text: string) => boolean;
  /** Consume Escape for a pending snippet, even when focus has moved to the dialog chrome. */
  cancelSnippetDraft: () => boolean;
  /** Shows a text greyed at the caret that is no part of the prompt, of its draft or of undo; an empty text removes it. */
  setInterimText: (text: string) => void;
  /** Opens the equation editor on the formula at the caret, or on the selection, to write it back as LaTeX. */
  editEquation: () => void;
  /** Opens the model and agent prompt picker at the caret or selection. */
  openModelPicker: () => void;
};

export function PromptEditor({ ref, value, onChange, disabled = false, expanded = false, id, label, placeholder, showKeys = false,
  suggested = false, attachmentReferences, onPaste, onKeyDown, onCompositionStart, onType, covered = false, shell = false, allowSnippetCreate = true }: {
  ref?: Ref<PromptInput>; value: string; onChange: (text: string) => void; disabled?: boolean; expanded?: boolean;
  id?: string; label: string; placeholder?: string; showKeys?: boolean; onPaste?: ClipboardEventHandler<HTMLElement>;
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
  /** Whether `Ctrl+Shift+1..9` / `Ctrl+Alt+1..9` may quick-create a snippet from the selection. */
  allowSnippetCreate?: boolean;
}) {
  const { t } = useShellLanguage();
  const snippets = useSnippetsContext();
  const base = useRef<MarkdownPromptEditorHandle>(null);
  const host = useRef<HTMLDivElement>(null);
  const editor = useRef<monaco.editor.IStandaloneCodeEditor>(null);
  const latest = useRef({ value, disabled, onType, attachmentReferences, snippets, allowSnippetCreate });
  latest.current = { value, disabled, onType, attachmentReferences, snippets, allowSnippetCreate };
  const [quickDraft, setQuickDraft] = useState<QuickCreateDraft | null>(null);
  const quickDraftRef = useRef<QuickCreateDraft | null>(null);
  quickDraftRef.current = quickDraft;
  const nextDraftId = useRef(0);
  const quickSaving = useRef(false);
  const quickRange = useRef<{ startOffset: number; endOffset: number } | null>(null);
  const snippetPulse = useRef<{ shown: monaco.editor.IEditorDecorationsCollection | null; timer: number | null }>({ shown: null, timer: null });
  const snippetMark = useRef<monaco.editor.IEditorDecorationsCollection | null>(null);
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
  useLayoutEffect(markSkills, [knownSkills, skillChoices?.mentions]);

  const clearSnippetMark = useCallback(() => {
    snippetMark.current?.set([]);
  }, []);

  const dismissQuickCreate = useCallback((restoreFocus = false) => {
    quickSaving.current = false;
    quickRange.current = null;
    setQuickDraft(null);
    clearSnippetMark();
    if (restoreFocus) base.current?.focus();
  }, [clearSnippetMark]);

  const cancelSnippetDraft = useCallback(() => {
    if (!quickDraftRef.current) return false;
    // Once confirmed, Escape cannot undo the write. Keep its progress or retry UI visible.
    if (!quickSaving.current) dismissQuickCreate(true);
    return true;
  }, [dismissQuickCreate]);

  useLayoutEffect(() => {
    dismissQuickCreate(false);
  }, [snippets?.available, snippets?.epoch, snippets?.projectId, snippets?.spaceId, allowSnippetCreate, disabled, covered, expanded, id, dismissQuickCreate]);

  // Dismiss quick-create draft when the prompt is cleared (e.g. after sending).
  useEffect(() => {
    if (!value) dismissQuickCreate(false);
  }, [value, dismissQuickCreate]);

  const insertSnippetText = useCallback((body: string): boolean => {
    const instance = editor.current, model = instance?.getModel();
    if (!instance || !model || latest.current.disabled || !body) return false;
    const selection = instance.getSelection() ?? monaco.Selection.fromPositions(model.getFullModelRange().getEndPosition());
    const startOffset = model.getOffsetAt(selection.getStartPosition());
    const endOffset = model.getOffsetAt(selection.getEndPosition());
    const insertion = snippetInsertionText(beforeCaret(model, selection.getStartPosition()), body, startOffset !== endOffset);
    if (!insertion) return false;
    const range = monaco.Range.fromPositions(selection.getStartPosition(), selection.getEndPosition());
    instance.pushUndoStop();
    const done = instance.executeEdits("snippet", [{ range, text: insertion, forceMoveMarkers: true }], inverse => {
      const end = inverse[0].range.getEndPosition();
      return [new monaco.Selection(end.lineNumber, end.column, end.lineNumber, end.column)];
    });
    instance.pushUndoStop();
    if (done) {
      const caret = instance.getPosition();
      if (caret) instance.revealPosition(caret);
      const highlightRange = monaco.Range.fromPositions(model.getPositionAt(startOffset), model.getPositionAt(startOffset + insertion.length));
      const decorations = [{
        range: highlightRange,
        options: {
          description: "snippet-inserted",
          inlineClassName: "snippet-inserted",
          stickiness: monaco.editor.TrackedRangeStickiness.NeverGrowsWhenTypingAtEdges,
        },
      }];
      if (snippetPulse.current.shown) snippetPulse.current.shown.set(decorations);
      else snippetPulse.current.shown = instance.createDecorationsCollection(decorations);
      if (snippetPulse.current.timer !== null) window.clearTimeout(snippetPulse.current.timer);
      snippetPulse.current.timer = window.setTimeout(() => {
        snippetPulse.current.shown?.set([]);
        snippetPulse.current.timer = null;
      }, 650); // not a limit
    }
    return done;
  }, []);

  const markSelectionAsSnippet = useCallback((startOffset: number, endOffset: number, slot: number) => {
    const instance = editor.current, model = instance?.getModel();
    if (!instance || !model) return;
    const range = monaco.Range.fromPositions(model.getPositionAt(startOffset), model.getPositionAt(endOffset));
    const decorations = [{
      range,
      options: {
        description: "snippet-marked",
        inlineClassName: "snippet-marked",
        after: { content: ` Ctrl+${slot} `, inlineClassName: "snippet-marked-badge", cursorStops: monaco.editor.InjectedTextCursorStops.None },
        stickiness: monaco.editor.TrackedRangeStickiness.NeverGrowsWhenTypingAtEdges,
      },
    }];
    if (snippetMark.current) snippetMark.current.set(decorations);
    else snippetMark.current = instance.createDecorationsCollection(decorations);
  }, []);

  const updateQuickDraftSlot = useCallback((slot: number) => {
    const current = quickDraftRef.current;
    if (!current || current.slot === slot) return;
    if (quickRange.current) markSelectionAsSnippet(quickRange.current.startOffset, quickRange.current.endOffset, slot);
    setQuickDraft(prev => prev && prev.id === current.id ? { ...prev, slot } : prev);
  }, [markSelectionAsSnippet]);

  const handlePromptKeyDown: KeyboardEventHandler<HTMLDivElement> = event => {
    const controller = latest.current.snippets;
    if (controller?.available && !latest.current.disabled && !covered) {
      if (!event.defaultPrevented && !event.repeat && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229
        && event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && event.key.toLowerCase() === "s") {
        event.preventDefault();
        event.stopPropagation();
        controller.openPopup();
        return;
      }
      const gesture = matchSnippetGesture({
        key: event.key,
        code: event.code,
        ctrlKey: event.ctrlKey,
        altKey: event.altKey,
        shiftKey: event.shiftKey,
        metaKey: event.metaKey,
        repeat: event.repeat,
        isComposing: event.nativeEvent.isComposing,
        keyCode: event.nativeEvent.keyCode,
        defaultPrevented: event.defaultPrevented,
        getModifierState: key => event.nativeEvent.getModifierState(key),
      });
      if (event.key === "Escape" && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229 && !event.defaultPrevented && cancelSnippetDraft()) {
        event.preventDefault();
        event.stopPropagation();
        return;
      }
      if (gesture && (gesture.kind === "recall" || latest.current.allowSnippetCreate)) {
        event.preventDefault();
        event.stopPropagation();
        if (gesture.kind === "recall") {
          const hit = findEffectiveSnippet(controller.items, gesture.slot);
          if (hit) {
            insertSnippetText(hit.body);
          } else {
            showToast({
              message: t("No snippet on Ctrl+{slot}", { slot: gesture.slot }),
              timeout: 4500,
              action: latest.current.allowSnippetCreate ? {
                text: t("Add snippet"),
                onClick: () => latest.current.snippets?.openPopup({ mode: "add", presetShortcut: gesture.slot }),
              } : undefined,
            }, `snippet-unbound-${gesture.slot}`);
          }
          return;
        }
        if (gesture.kind === "quickCreate") {
          if (quickSaving.current) return;
          const instance = editor.current, model = instance?.getModel();
          const selection = instance?.getSelection();
          const startOffset = selection && model ? model.getOffsetAt(selection.getStartPosition()) : 0;
          const endOffset = selection && model ? model.getOffsetAt(selection.getEndPosition()) : 0;
          const selectedText = selection && model && startOffset !== endOffset ? model.getValueInRange(selection) : "";
          if (selectedText.trim().length > 0) {
            const defaultScope: SnippetScope = controller.projectId ? "project" : "global";
            const defaultTitle = deriveSnippetTitle(selectedText);
            quickRange.current = { startOffset, endOffset };
            markSelectionAsSnippet(startOffset, endOffset, gesture.slot);
            setQuickDraft({
              id: ++nextDraftId.current,
              slot: gesture.slot,
              body: selectedText,
              defaultTitle,
              defaultScope,
            });
          } else {
            dismissQuickCreate(false);
            controller.openPopup({ mode: "add", presetShortcut: gesture.slot, presetBody: latest.current.value });
          }
          return;
        }
      }
    }
    onKeyDown?.(event);
  };

  useImperativeHandle(ref, () => ({
    get value() { return base.current?.value ?? latest.current.value; },
    get disabled() { return latest.current.disabled; },
    get isConnected() { return base.current?.isConnected ?? false; },
    get selectionStart() { return base.current?.selectionStart ?? 0; },
    get selectionEnd() { return base.current?.selectionEnd ?? 0; },
    focus: () => base.current?.focus(),
    contains: node => base.current?.contains(node) ?? false,
    closest: ((selector: string) => base.current?.closest(selector) ?? null) as PromptInput["closest"],
    setSelectionRange: (start, end) => base.current?.setSelectionRange(start, end),
    addEventListener: (...args: Parameters<HTMLElement["addEventListener"]>) => base.current?.addEventListener(...args),
    removeEventListener: (...args: Parameters<HTMLElement["removeEventListener"]>) => base.current?.removeEventListener(...args),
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
    insertQuote: quote => {
      const instance = editor.current, model = instance?.getModel(), input = base.current, node = host.current;
      if (!model || !instance || instance.inComposition || !input || input.disabled || !node?.isConnected) return false;
      // Even an empty or single-line draft has a model EOL. Count it before recording an undoable edit.
      const eol = model.getEOL() === "\r\n" ? "\r\n" : "\n";
      const plan = planPromptQuoteInsertion(model.getValue(), quote, maximumPromptLength, eol);
      if (!plan) return false;
      input.replaceRange(plan.start, plan.end, plan.insertion);
      if (model.getValue() !== plan.text) return false;
      const page = node.ownerDocument;
      const selection = page.getSelection();
      if (selection && !selection.isCollapsed && !node.contains(selection.anchorNode)) selection.removeAllRanges();
      instance.focus();
      keepEditContextSelection(page, page.activeElement);
      return true;
    },
    insertSnippet: insertSnippetText,
    cancelSnippetDraft,
    setInterimText: text => { interim.current.text = text; showInterim(); },
    editEquation: () => equations.open(),
    openModelPicker: () => { if (!latest.current.disabled) host.current?.dispatchEvent(new CustomEvent(promptPickerOpenEvent, { detail: "model" })); },
    replaceRange: (start, end, text) => base.current?.replaceRange(start, end, text),
    replaceText: text => base.current?.replaceText(text),
  }), [insertSnippetText, cancelSnippetDraft]);
  const hint = !value && placeholder === undefined && showKeys ? t(promptKeysHint) : undefined;
  return <>
    {quickDraft && snippets && (
      <QuickCreateBar
        key={quickDraft.id}
        draft={quickDraft}
        controller={snippets}
        onChangeSlot={updateQuickDraftSlot}
        savingRef={quickSaving}
        onDismiss={dismissQuickCreate}
      />
    )}
    <MarkdownPromptEditor
      ref={base}
      id={id}
      value={value}
      onChange={onChange}
      disabled={disabled}
      expanded={expanded}
      covered={covered}
      label={label}
      placeholder={hint ? `${t("Ask CodeAlta to work on this project…")}\n${hint}` : placeholder}
      compactPlaceholder={hint && wrappingPromptKeysHint(hint)}
      minHeight={promptEditorMinimum}
      maxHeight={248}
      padding={12}
      maxLength={maximumPromptLength}
      suggested={suggested}
      shell={shell}
      onPaste={onPaste}
      onKeyDown={event => {
        // Expanded and queued editors are modal: the window command leaves their keys to them.
        if (isModelReferenceKey(event.nativeEvent) && !event.repeat && !latest.current.disabled && !shell &&
            host.current?.dispatchEvent(new CustomEvent(promptPickerOpenEvent, { detail: "model", cancelable: true })) === false) {
          event.preventDefault();
          event.stopPropagation();
          return;
        }
        handlePromptKeyDown(event);
      }}
      onCompositionStart={onCompositionStart}
      onContentChange={(next, previous, changes) => {
        latest.current.attachmentReferences?.follow(previous, next, changes);
        if (quickDraftRef.current) dismissQuickCreate(false);
        markSkills();
      }}
      onSelectionChange={() => {
        // What is being said follows the caret.
        if (interim.current.text) showInterim();
      }}
      onEditorReady={(instance, _model, node) => {
        editor.current = instance;
        host.current = node;
        // Formulas are previewed as they are written; Alt+= (Word's key for an equation) opens the equation editor, here and
        // in the large editor, where the shortcuts of the window are off.
        const detachMath = attachPromptMath(instance, { editLabel: `${t("Edit equation")} (${equationKey})`, onEdit: equations.open });
        // An action, not a command: the command of a standalone editor is the page's, and would answer the key in another editor.
        const equationAction = instance.addAction({ id: "codealta.insertEquation", label: t("Insert equation"), keybindings: [equationKeybinding()], run: () => equations.open() });
        // A key redirected from outside the editor types through Monaco, at its selection, and leaves Chromium's page
        // selection in its EditContext too: the original keydown never passed through keepPageSelection.
        const page = node.ownerDocument;
        const typed = (event: Event) => {
          const text = (event as CustomEvent<unknown>).detail;
          if (typeof text !== "string" || !text || latest.current.disabled) return;
          event.preventDefault();
          instance.focus();
          if (latest.current.onType?.(text)) return;
          keepEditContextSelection(page, page.activeElement);
          instance.trigger("keyboard", "type", { text });
          const caret = instance.getPosition();
          if (caret) instance.revealPosition(caret);
        };
        const insertFromEvent = (event: Event) => {
          const text = (event as CustomEvent<unknown>).detail;
          if (typeof text !== "string" || !text || latest.current.disabled) return;
          event.preventDefault();
          instance.focus();
          insertSnippetText(text);
        };
        node.addEventListener(promptTypeEvent, typed);
        node.addEventListener(snippetInsertEvent, insertFromEvent);
        markSkills();
        return () => {
          node.removeEventListener(promptTypeEvent, typed);
          node.removeEventListener(snippetInsertEvent, insertFromEvent);
          if (snippetPulse.current.timer !== null) window.clearTimeout(snippetPulse.current.timer);
          snippetPulse.current = { shown: null, timer: null };
          quickRange.current = null;
          snippetMark.current = null;
          detachMath();
          equationAction.dispose();
          editor.current = null;
          host.current = null;
          interim.current = { text: "", shown: null };
          skillMarks.current.shown = null;
          skillMarks.current.asked++;
          node.removeAttribute("data-interim");
        };
      }}
    />
    {equations.window}
  </>;
}
