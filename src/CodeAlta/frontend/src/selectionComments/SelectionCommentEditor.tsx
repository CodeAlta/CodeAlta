import { useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type Ref } from "react";
import { Button, TextArea } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { maximumSelectionCommentBody } from "./selectionComments";

export type SelectionCommentEditorProps = Readonly<{
  /** Short plain-text preview of the selected passage (shown in the anchored timeline popover). */
  quotePreview?: string;
  /** Title of the commented message, e.g. "Assistant" or "You" (shown in the anchored header). */
  messageTitle?: string;
  initialBody?: string;
  submitLabel?: string;
  autoFocus?: boolean;
  /** Optional warning notice (e.g. when per-session comment cap is reached). */
  notice?: string | null;
  onSave: (body: string) => void;
  onCancel: () => void;
  onDraftChange?: (body: string) => void;
  editorRef?: Ref<HTMLTextAreaElement>;
}>;

/**
 * Compact comment editor shared between the anchored timeline popover and inline strip editing.
 * Enter (or Ctrl/Cmd+Enter) saves; Shift+Enter inserts a newline; Escape cancels without bubbling.
 */
export function SelectionCommentEditor({
  quotePreview,
  messageTitle,
  initialBody = "",
  submitLabel,
  autoFocus = true,
  notice = null,
  onSave,
  onCancel,
  onDraftChange,
  editorRef,
}: SelectionCommentEditorProps) {
  const { t } = useShellLanguage();
  const [body, setBody] = useState(initialBody);
  const localRef = useRef<HTMLTextAreaElement | null>(null);

  useEffect(() => {
    if (!autoFocus) return;
    const box = localRef.current;
    if (!box) return;
    box.focus({ preventScroll: true });
    const end = box.value.length;
    box.setSelectionRange(end, end);
  }, [autoFocus]);

  const trimmed = body.trim();

  function update(next: string) {
    setBody(next);
    onDraftChange?.(next);
  }

  function submit() {
    if (!body.trim()) return;
    onSave(body);
  }

  function handleKeyDown(event: ReactKeyboardEvent) {
    if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) {
      if (event.key === "Escape") event.stopPropagation();
      return;
    }
    if (event.key === "Escape" && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) {
      event.preventDefault();
      event.stopPropagation();
      onCancel();
      return;
    }
    if (event.target === localRef.current && event.key === "Enter" && !event.shiftKey && !event.altKey) {
      event.preventDefault();
      event.stopPropagation();
      submit();
    }
  }

  return (
    <div className="selection-comment-editor" role="group" aria-label={t("Comment on selected text")} onKeyDown={handleKeyDown}>
      {messageTitle && (
        <header className="selection-comment-editor-head">
          <AppIcon name="comment" size={13} />
          <strong>{t("Comment")}</strong>
          <span className="selection-comment-editor-source">{messageTitle}</span>
        </header>
      )}
      {quotePreview && (
        <blockquote className="selection-comment-editor-quote" title={quotePreview}>
          {quotePreview}
        </blockquote>
      )}
      <TextArea
        fill
        autoResize
        inputRef={node => {
          localRef.current = node;
          if (typeof editorRef === "function") editorRef(node);
          else if (editorRef && "current" in editorRef) (editorRef as { current: HTMLTextAreaElement | null }).current = node;
        }}
        maxLength={maximumSelectionCommentBody}
        value={body}
        aria-label={t("Comment on selected text")}
        placeholder={t("Write a comment… Enter saves · Esc cancels")}
        onChange={event => update(event.target.value)}
      />
      {notice && <p className="selection-comment-editor-notice" role="alert">{notice}</p>}
      <footer className="selection-comment-editor-footer">
        <span className="selection-comment-editor-spacer" />
        <Button size="small" variant="minimal" onClick={onCancel}>{t("Cancel")}</Button>
        <Button size="small" intent="primary" disabled={!trimmed} onClick={submit}>
          {submitLabel ?? t("Comment")}
        </Button>
      </footer>
    </div>
  );
}
