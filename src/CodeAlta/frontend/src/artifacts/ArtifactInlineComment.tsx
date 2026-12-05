import { useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactThreadClick } from "./artifactBridge";
import type { ArtifactCommentAnchor, ArtifactThread } from "./artifactHost";
import { commentAuthor, maximumArtifactComment, threadLook } from "./ArtifactComments";

/** Stage-relative bounding box of the element, area, or artboard being commented inline. */
export type InlineAnchorBox = Readonly<{ x: number; y: number; width: number; height: number }>;

/** Computed stage-relative coordinates for the floating pin badge and comment popover card. */
export type InlinePopoverPlacement = Readonly<{
  pin: Readonly<{ x: number; y: number }>;
  card: Readonly<{ left: number; top: number }>;
}>;

/**
 * Places a Claude-style teardrop pin badge beside the commented target and positions its floating card
 * adjacent to the pin while clamping strictly inside the stage viewport so it never clips off-screen.
 */
export function positionInlinePopover(
  anchor: InlineAnchorBox,
  container: Readonly<{ width: number; height: number }>,
  popover: Readonly<{ width: number; height: number }>,
): InlinePopoverPlacement {
  const pad = 12;
  const pinSize = 28;
  const gap = 8;
  const cw = Math.max(container.width, popover.width + pad * 2);
  const ch = Math.max(container.height, popover.height + pad * 2);

  // Anchor the pin near the top-left corner of the target (slightly above/left so it doesn't obscure the target text).
  const rawPinX = anchor.x - 10;
  const rawPinY = anchor.y - 16;
  const pinX = Math.max(pad, Math.min(cw - pinSize - pad, Math.round(rawPinX)));
  const pinY = Math.max(pad, Math.min(ch - pinSize - pad, Math.round(rawPinY)));

  // Prefer placing the card immediately to the right of the pin; flip left if it would overflow the right edge.
  let left = pinX + pinSize + gap;
  if (left + popover.width + pad > cw) {
    left = pinX - popover.width - gap;
  }
  left = Math.max(pad, Math.min(cw - popover.width - pad, Math.round(left)));

  // Align card top with the pin, shifting up if it would overflow the bottom edge.
  let top = pinY - 4;
  if (top + popover.height + pad > ch) {
    top = ch - popover.height - pad;
  }
  top = Math.max(pad, Math.min(ch - popover.height - pad, Math.round(top)));

  return { pin: { x: pinX, y: pinY }, card: { left, top } };
}

/** Finds threads on the same page matching a clicked inline pin (element selector, area rect, or artboard-level pin). */
export function matchingThreadsForPin(
  threads: readonly ArtifactThread[],
  hit: Pick<ArtifactThreadClick, "page" | "selector" | "rect">,
): ArtifactThread[] {
  const matches = threads.filter(thread => {
    if (thread.page !== hit.page) return false;
    if (hit.selector) return thread.selector === hit.selector;
    if (hit.rect) {
      return thread.kind === "area"
        && !!thread.rect
        && Math.abs(thread.rect.x - hit.rect.x) <= 2
        && Math.abs(thread.rect.y - hit.rect.y) <= 2
        && Math.abs(thread.rect.width - hit.rect.width) <= 2
        && Math.abs(thread.rect.height - hit.rect.height) <= 2;
    }
    return !thread.selector && thread.kind !== "area";
  });
  const open = matches.filter(thread => thread.status === "open");
  return open.length > 0 ? open : matches;
}

/** Human-friendly label for what an inline comment targets. */
export function inlineTargetLabel(
  anchor: Pick<ArtifactCommentAnchor, "page" | "selector" | "text" | "rect">,
  pageTitle?: (page: string) => string | null,
  areaFallback = "An area of the page",
): string {
  const quote = anchor.text?.trim();
  const boardName = anchor.page ? pageTitle?.(anchor.page) : null;
  if (quote) return boardName && quote !== boardName ? `${boardName} · ${quote}` : quote;
  if (anchor.selector) return boardName ? `${boardName} · ${anchor.selector}` : anchor.selector;
  if (anchor.rect) return boardName ? `${boardName} · ${areaFallback}` : areaFallback;
  return boardName || anchor.page;
}

function inlineEditorKey(event: ReactKeyboardEvent<HTMLTextAreaElement>, submit: () => void, cancel: () => void) {
  if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return;
  if (event.key === "Enter" && !event.shiftKey && !event.altKey) {
    event.preventDefault();
    event.stopPropagation();
    submit();
  } else if (event.key === "Escape" && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) {
    event.preventDefault();
    event.stopPropagation();
    cancel();
  }
}

export type ArtifactInlineComposerProps = Readonly<{
  anchor: ArtifactCommentAnchor;
  anchorBox: InlineAnchorBox;
  containerSize: Readonly<{ width: number; height: number }>;
  picture?: string | null;
  busy: boolean;
  pageTitle?: (page: string) => string | null;
  onSubmit: (body: string) => void;
  onCancel: () => void;
}>;

/** Claude-inspired floating inline comment composer pinned right beside the pointed element, area, or artboard. */
export function ArtifactInlineComposer({
  anchor,
  anchorBox,
  containerSize,
  picture,
  busy,
  pageTitle,
  onSubmit,
  onCancel,
}: ArtifactInlineComposerProps) {
  const { t } = useShellLanguage();
  const [body, setBody] = useState("");
  useEffect(() => { setBody(""); }, [anchor]);
  const placement = positionInlinePopover(anchorBox, containerSize, { width: 320, height: 150 });
  const label = inlineTargetLabel(anchor, pageTitle, t("An area of the page"));
  const canSend = Boolean(body.trim()) && !busy;
  const submit = () => { if (canSend) onSubmit(body.trim()); };

  return (
    <div
      className="artifact-inline-layer"
      onPointerDown={e => e.stopPropagation()}
      onKeyDown={e => e.stopPropagation()}
    >
      <div
        className="artifact-inline-pin artifact-inline-pin-draft"
        style={{ left: placement.pin.x, top: placement.pin.y }}
        aria-hidden="true"
      >
        <AppIcon name="chat" size={13} />
      </div>
      <form
        className="artifact-inline-card artifact-inline-composer"
        style={{ left: placement.card.left, top: placement.card.top }}
        onSubmit={e => { e.preventDefault(); submit(); }}
      >
        <div className="artifact-inline-card-head">
          <span className="artifact-inline-target" title={label}>{label}</span>
          <button
            type="button"
            className="artifact-inline-close"
            aria-label={t("Cancel")}
            title={t("Cancel")}
            onClick={onCancel}
          >
            <AppIcon name="close" size={13} />
          </button>
        </div>
        <textarea
          className="artifact-inline-input"
          autoFocus
          rows={2}
          maxLength={maximumArtifactComment}
          value={body}
          aria-label={t("Comment")}
          placeholder={t("What should change here?")}
          onChange={e => setBody(e.currentTarget.value)}
          onKeyDown={e => inlineEditorKey(e, submit, onCancel)}
        />
        <div className="artifact-inline-card-foot">
          {picture ? (
            <span className="artifact-inline-pic-badge" title={t("A picture of it is kept with the comment.")}>
              <AppIcon name="fileImage" size={12} />
              <span>{t("Picture")}</span>
            </span>
          ) : (
            <span className="artifact-inline-kbd-hint">Enter</span>
          )}
          <button
            type="submit"
            className="artifact-inline-send"
            disabled={!canSend}
            aria-label={t("Comment")}
            title={t("Comment")}
          >
            <AppIcon name="arrowUp" size={14} />
          </button>
        </div>
      </form>
    </div>
  );
}

export type ArtifactInlineThreadPopoverProps = Readonly<{
  threads: readonly ArtifactThread[];
  anchorBox: InlineAnchorBox;
  containerSize: Readonly<{ width: number; height: number }>;
  busy: boolean;
  pageTitle?: (page: string) => string | null;
  onReply: (threadId: string, body: string) => Promise<boolean>;
  onEdit?: (threadId: string, commentId: string, body: string) => Promise<boolean>;
  onDelete?: (threadId: string, commentId?: string | null) => Promise<boolean>;
  onResolve: (threadId: string) => void;
  onAddAnother?: () => void;
  onClose: () => void;
}>;

/** Floating inline popover shown when clicking an existing comment pin badge on the page or artboard. */
export function ArtifactInlineThreadPopover({
  threads,
  anchorBox,
  containerSize,
  busy,
  pageTitle,
  onReply,
  onEdit,
  onDelete,
  onResolve,
  onAddAnother,
  onClose,
}: ArtifactInlineThreadPopoverProps) {
  const { t } = useShellLanguage();
  const [reply, setReply] = useState("");
  const [editing, setEditing] = useState<Readonly<{ threadId: string; commentId: string; original: string }> | null>(null);
  const [editBody, setEditBody] = useState("");
  const [confirmDelete, setConfirmDelete] = useState<Readonly<{ threadId: string; commentId: string | null }> | null>(null);
  const editInputRef = useRef<HTMLTextAreaElement | null>(null);
  useEffect(() => {
    const el = editInputRef.current;
    if (!el) return;
    el.focus();
    const len = el.value.length;
    el.setSelectionRange(len, len);
  }, [editing?.threadId, editing?.commentId]);
  useEffect(() => {
    if (editing && !threads.some(thread => thread.id === editing.threadId && thread.comments.some(comment => comment.id === editing.commentId))) {
      setEditing(null); setEditBody("");
    }
    if (confirmDelete && !threads.some(thread => thread.id === confirmDelete.threadId
      && (confirmDelete.commentId === null || thread.comments.some(comment => comment.id === confirmDelete.commentId)))) {
      setConfirmDelete(null);
    }
  }, [threads, editing, confirmDelete]);
  const primary = threads[0];
  if (!primary) return null;

  const placement = positionInlinePopover(anchorBox, containerSize, { width: 340, height: 260 });
  const label = inlineTargetLabel(
    { page: primary.page ?? "index.html", selector: primary.selector ?? "", text: primary.text ?? "", rect: primary.rect ?? null },
    pageTitle,
    t("An area of the page"),
  );
  const replyTarget = threads.find(th => th.status === "open") ?? primary;
  const canReply = Boolean(reply.trim()) && !busy;
  const submitReply = () => {
    if (!canReply) return;
    const text = reply.trim();
    void onReply(replyTarget.id, text).then(kept => { if (kept) setReply(""); });
  };
  const startEdit = (threadId: string, comment: ArtifactThread["comments"][number]) => {
    if (!onEdit || busy || comment.authorKind !== "user") return;
    setConfirmDelete(null);
    setEditing({ threadId, commentId: comment.id, original: comment.body });
    setEditBody(comment.body);
  };
  const cancelEdit = () => { setEditing(null); setEditBody(""); };
  const saveEdit = () => {
    if (!editing || !onEdit || busy) return;
    const next = editBody.trim();
    if (!next) return;
    if (next === editing.original.trim()) { cancelEdit(); return; }
    const { threadId, commentId } = editing;
    void onEdit(threadId, commentId, next).then(kept => {
      if (kept) {
        setEditing(current => current?.threadId === threadId && current.commentId === commentId ? null : current);
        setEditBody(current => current.trim() === next ? "" : current);
      }
    });
  };
  const startDelete = (threadId: string, commentId: string | null = null) => {
    if (!onDelete || busy) return;
    setEditing(null);
    setEditBody("");
    setConfirmDelete({ threadId, commentId });
  };
  const cancelDelete = () => setConfirmDelete(null);
  const runDelete = () => {
    if (!confirmDelete || !onDelete || busy) return;
    const { threadId, commentId } = confirmDelete;
    void onDelete(threadId, commentId).then(kept => {
      if (kept) setConfirmDelete(current => current?.threadId === threadId && current.commentId === commentId ? null : current);
    });
  };

  return (
    <div
      className="artifact-inline-layer"
      onPointerDown={e => e.stopPropagation()}
      onKeyDown={e => e.stopPropagation()}
    >
      <div
        className="artifact-inline-pin"
        style={{ left: placement.pin.x, top: placement.pin.y }}
        aria-hidden="true"
      >
        {threads.length}
      </div>
      <div
        className="artifact-inline-card artifact-inline-thread-card"
        style={{ left: placement.card.left, top: placement.card.top }}
        role="dialog"
        aria-label={t("Comments")}
      >
        <div className="artifact-inline-card-head">
          <span className="artifact-inline-target" title={label}>{label}</span>
          {onAddAnother && (
            <Button size="small" variant="minimal" icon={<AppIcon name="plus" size={12} />} title={t("Comment")} onClick={onAddAnother} />
          )}
          <button
            type="button"
            className="artifact-inline-close"
            aria-label={t("Cancel")}
            title={t("Cancel")}
            onClick={onClose}
          >
            <AppIcon name="close" size={13} />
          </button>
        </div>
        <div className="artifact-inline-thread-list">
          {threads.map(thread => {
            const look = threadLook(thread.status);
            return (
              <div key={thread.id} className="artifact-inline-thread-item" data-status={thread.status}>
                <div className="artifact-inline-thread-meta">
                  <Tag minimal intent={look.intent}>{t(look.label)}</Tag>
                  <div className="artifact-inline-thread-actions">
                    {confirmDelete?.threadId === thread.id && confirmDelete.commentId === null ? (
                      <>
                        <Button size="small" variant="minimal" disabled={busy} onClick={cancelDelete}>{t("Keep")}</Button>
                        <Button size="small" intent="danger" disabled={busy} onClick={runDelete}>{t("Delete")}</Button>
                      </>
                    ) : (
                      <>
                        {thread.status !== "resolved" && (
                          <Button
                            size="small"
                            variant="minimal"
                            icon={<AppIcon name="check" size={12} />}
                            disabled={busy}
                            onClick={() => onResolve(thread.id)}
                          >
                            {t("Resolve")}
                          </Button>
                        )}
                        {onDelete && (
                          <Button
                            size="small"
                            variant="minimal"
                            icon={<AppIcon name="trash" size={12} />}
                            disabled={busy}
                            title={t("Delete comment")}
                            onClick={() => startDelete(thread.id)}
                          >
                            {t("Delete")}
                          </Button>
                        )}
                      </>
                    )}
                  </div>
                </div>
                {thread.comments.map((comment, index) => {
                  const author = commentAuthor(comment);
                  const canEdit = Boolean(onEdit && comment.authorKind === "user");
                  const canDeleteReply = Boolean(onDelete && comment.authorKind === "user" && thread.comments.length > 1 && index > 0);
                  const isEditing = editing?.threadId === thread.id && editing.commentId === comment.id;
                  const isConfirmingReplyDelete = confirmDelete?.threadId === thread.id && confirmDelete.commentId === comment.id;
                  return (
                    <div key={comment.id} className="artifact-thread-comment" data-author={comment.authorKind} data-editing={isEditing || undefined}>
                      <div className="artifact-thread-comment-head">
                        <strong>{author.label ? t(author.label) : author.text}</strong>
                        {comment.updatedAt && <span className="artifact-thread-comment-edited" title={comment.updatedAt}>{t("edited")}</span>}
                        {!isEditing && (canEdit || canDeleteReply) && (
                          <span className="artifact-thread-comment-actions">
                            {isConfirmingReplyDelete ? (
                              <>
                                <Button size="small" variant="minimal" disabled={busy} onClick={cancelDelete}>{t("Keep")}</Button>
                                <Button size="small" intent="danger" disabled={busy} onClick={runDelete}>{t("Delete")}</Button>
                              </>
                            ) : (
                              <>
                                {canEdit && (
                                  <button
                                    type="button"
                                    className="artifact-comment-edit-btn"
                                    disabled={busy}
                                    aria-label={t("Edit comment")}
                                    title={t("Edit comment")}
                                    onClick={() => startEdit(thread.id, comment)}
                                  >
                                    <AppIcon name="edit" size={12} />
                                  </button>
                                )}
                                {canDeleteReply && (
                                  <button
                                    type="button"
                                    className="artifact-comment-edit-btn artifact-comment-delete-btn"
                                    disabled={busy}
                                    aria-label={t("Delete comment")}
                                    title={t("Delete comment")}
                                    onClick={() => startDelete(thread.id, comment.id)}
                                  >
                                    <AppIcon name="trash" size={12} />
                                  </button>
                                )}
                              </>
                            )}
                          </span>
                        )}
                      </div>
                      {isEditing ? (
                        <form className="artifact-inline-edit-form" onSubmit={e => { e.preventDefault(); saveEdit(); }}>
                          <textarea
                            ref={editInputRef}
                            className="artifact-inline-input artifact-inline-edit-input"
                            rows={2}
                            maxLength={maximumArtifactComment}
                            value={editBody}
                            aria-label={t("Edit comment")}
                            onChange={e => setEditBody(e.currentTarget.value)}
                            onKeyDown={e => inlineEditorKey(e, saveEdit, cancelEdit)}
                          />
                          <div className="artifact-comment-actions">
                            <Button size="small" variant="minimal" disabled={busy} onClick={cancelEdit}>{t("Cancel")}</Button>
                            <Button size="small" intent="primary" type="submit" disabled={!editBody.trim() || busy}>{t("Save")}</Button>
                          </div>
                        </form>
                      ) : (
                        <p onDoubleClick={canEdit ? () => startEdit(thread.id, comment) : undefined}>{comment.body}</p>
                      )}
                    </div>
                  );
                })}
              </div>
            );
          })}
        </div>
        <form className="artifact-inline-reply-row" onSubmit={e => { e.preventDefault(); submitReply(); }}>
          <textarea
            className="artifact-inline-input artifact-inline-reply-input"
            rows={1}
            maxLength={maximumArtifactComment}
            value={reply}
            aria-label={t("Reply")}
            placeholder={t("Reply")}
            onChange={e => setReply(e.currentTarget.value)}
            onKeyDown={e => inlineEditorKey(e, submitReply, onClose)}
          />
          <button
            type="submit"
            className="artifact-inline-send"
            disabled={!canReply}
            aria-label={t("Reply")}
            title={t("Reply")}
          >
            <AppIcon name="arrowUp" size={14} />
          </button>
        </form>
      </div>
    </div>
  );
}
