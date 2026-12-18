import { useRef, useState, useSyncExternalStore } from "react";
import { Button, Classes } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import {
  maximumSelectionPromptLength,
  selectionPromptWarningThreshold,
  selectionSnippet,
  type SelectionComment,
  type SelectionCommentsStore,
} from "./selectionComments";
import { SelectionCommentEditor } from "./SelectionCommentEditor";

/**
 * Compact strip above the composer listing pending selection comments for this session.
 * Mirrors ComposerQueueStrip's visual language: jump back to the passage, edit inline, or remove.
 */
export function SelectionCommentStrip({
  store,
  sessionId,
  disabled = false,
  composedLength,
  onJump,
}: {
  store: SelectionCommentsStore;
  sessionId: string;
  disabled?: boolean;
  /** Length of the full composed prompt (comments + composer text), used to surface the 32,768-character limit. */
  composedLength: number;
  onJump: (comment: SelectionComment, origin: HTMLElement) => void;
}) {
  useSyncExternalStore(store.subscribe, store.getSnapshot);
  const { t } = useShellLanguage();
  const comments = store.list(sessionId);
  const [editingId, setEditingId] = useState<string | null>(null);

  const returnTo = useRef<string | null>(null);
  function closeEditor(id: string) {
    returnTo.current = id;
    setEditingId(null);
  }

  if (comments.length === 0) return null;

  const overLimit = composedLength > maximumSelectionPromptLength;
  const nearLimit = composedLength >= selectionPromptWarningThreshold;

  return (
    <section className="selection-comment-strip" aria-label={t("Pending comments")}>
      <header className="selection-comment-strip-header">
        <span className="selection-comment-strip-summary">
          <AppIcon name="comment" size={13} />
          <span>{comments.length === 1 ? t("1 comment") : t("{count} comments", { count: comments.length })}</span>
          {nearLimit && (
            <span
              className="selection-comment-strip-limit"
              data-over-limit={overLimit ? "true" : undefined}
              title={t("Comments and message are {length} characters; the limit is {limit}.", {
                length: composedLength,
                limit: maximumSelectionPromptLength,
              })}
            >
              {composedLength.toLocaleString()} / {maximumSelectionPromptLength.toLocaleString()}
            </span>
          )}
        </span>
        <Button
          size="small"
          variant="minimal"
          className="selection-comment-strip-clear"
          disabled={disabled}
          title={t("Remove all pending comments")}
          onClick={() => {
            setEditingId(null);
            store.clear(sessionId);
          }}
        >
          {t("Clear all")}
        </Button>
      </header>
      {overLimit && (
        <p className="selection-comment-strip-error" role="alert">
          {t("Comments and message are {length} characters; the limit is {limit}.", {
            length: composedLength,
            limit: maximumSelectionPromptLength,
          })}
        </p>
      )}
      <ol className="selection-comment-strip-list">
        {comments.map(comment => {
          const isEditing = editingId === comment.id && !disabled;
          return (
            <li key={comment.id} className="selection-comment-strip-row" data-editing={isEditing ? "true" : undefined}>
              {isEditing ? (
                <div className="selection-comment-strip-edit">
                  <div className="selection-comment-strip-edit-quote" title={comment.quote}>
                    <AppIcon name="quote" size={12} />
                    <span>{comment.snippet}</span>
                  </div>
                  <SelectionCommentEditor
                    initialBody={comment.body}
                    submitLabel={t("Save")}
                    onSave={nextBody => {
                      store.edit(sessionId, comment.id, nextBody);
                      closeEditor(comment.id);
                    }}
                    onCancel={() => closeEditor(comment.id)}
                  />
                </div>
              ) : (
                <>
                  <button
                    type="button"
                    className="selection-comment-strip-target"
                    title={t("Jump to the text")}
                    onClick={event => onJump(comment, event.currentTarget)}
                  >
                    <span className="selection-comment-strip-quote">
                      <AppIcon name="quote" size={12} />
                      <span>{comment.snippet}</span>
                    </span>
                    <span className="selection-comment-strip-body">{selectionSnippet(comment.body, 220)}</span>
                  </button>
                  <span className="selection-comment-strip-actions">
                    <Button
                      size="small"
                      variant="minimal"
                      icon={<AppIcon name="locate" size={13} />}
                      aria-label={t("Jump to the text")}
                      title={t("Jump to the text")}
                      onClick={event => onJump(comment, event.currentTarget)}
                    />
                    {/* A native button does not turn the editor's Enter keyup into a second click on focus return. */}
                    <button
                      type="button"
                      className={`${Classes.BUTTON} ${Classes.SMALL} ${Classes.MINIMAL}`}
                      ref={button => {
                        if (button && returnTo.current === comment.id) {
                          returnTo.current = null;
                          button.focus({ preventScroll: true });
                        }
                      }}
                      aria-label={t("Edit comment")}
                      title={t("Edit comment")}
                      disabled={disabled}
                      onClick={() => setEditingId(comment.id)}
                    ><AppIcon name="edit" size={13} /></button>
                    <Button
                      size="small"
                      variant="minimal"
                      className="selection-comment-strip-delete"
                      icon={<AppIcon name="trash" size={13} />}
                      aria-label={t("Delete comment")}
                      title={t("Delete comment")}
                      disabled={disabled}
                      onClick={() => store.remove(sessionId, comment.id)}
                    />
                  </span>
                </>
              )}
            </li>
          );
        })}
      </ol>
    </section>
  );
}
