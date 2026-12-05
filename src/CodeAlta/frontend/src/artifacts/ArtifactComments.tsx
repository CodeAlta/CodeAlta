import { useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { Button, HTMLSelect, Tag, TextArea } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import { isElementSelector, type ArtifactThreadMark } from "./artifactBridge";
import type { ArtifactCommentAnchor, ArtifactThread } from "./artifactHost";

/** The longest comment the panel takes: the host refuses a longer one. */
export const maximumArtifactComment = 8000;

/** A session the open threads can be sent to. */
export type ArtifactReviewSession = Readonly<{ id: string; title: string }>;

/** What the person comments next: an element they pointed at, an area they drew, or the artifact as a whole. */
export type ArtifactCommentDraft = Readonly<{
  anchor: ArtifactCommentAnchor | null;
  /** The picture that was taken of what the person points at, which the comment keeps: what names it, or null for none. */
  picture?: string | null;
  /** Stage-relative bounding box for rendering the inline floating composer beside the pointed target. */
  box?: Readonly<{ x: number; y: number; width: number; height: number }> | null;
}>;

/** How a thread is told apart at a glance. */
export function threadLook(status: string): Readonly<{ label: MessageKey; intent: "primary" | "success" | "none" }> {
  return status === "resolved" ? { label: "resolved", intent: "none" } : status === "addressed" ? { label: "addressed", intent: "success" } : { label: "open", intent: "primary" };
}

/** What a thread is about, in a line: the element as the page described it, the document, or the artifact. */
export function threadAbout(thread: Pick<ArtifactThread, "kind" | "page" | "selector" | "text">): Readonly<{ label: MessageKey | null; text: string }> {
  const quote = thread.text?.trim() || thread.selector?.trim() || "";
  if (quote) return { label: null, text: thread.page && thread.page !== "index.html" ? `${thread.page} · ${quote}` : quote };
  if (thread.kind === "area") return { label: "An area of the page", text: thread.page && thread.page !== "index.html" ? thread.page : "" };
  return thread.page ? { label: null, text: thread.page } : { label: "The artifact as a whole", text: "" };
}

/** What a thread is about, as its line reads: the words of the window, and what the thread names beside them (the page of an area). */
export function threadAboutLine(about: ReturnType<typeof threadAbout>, t: (key: MessageKey) => string): string {
  return about.label ? about.text ? `${t(about.label)} · ${about.text}` : t(about.label) : about.text;
}

/** The threads a round sends: the open ones. */
export function openThreads(threads: readonly ArtifactThread[]): number {
  return threads.filter(thread => thread.status === "open").length;
}

/** The most elements of a page that are marked as commented. */
export const maximumThreadMarks = 64;

/**
 * The elements and the areas of a document that open threads are about, each element once with how many: what is
 * marked on the page while the person comments. An element is named as the helper of the host names one, or is not
 * marked.
 */
export function threadMarks(threads: readonly ArtifactThread[], page: string | null): ArtifactThreadMark[] {
  const marks: ArtifactThreadMark[] = [];
  for (const thread of threads) {
    if (thread.status !== "open" || !page || thread.page !== page) continue;
    if (thread.selector) {
      if (!isElementSelector(thread.selector)) continue;
      const known = marks.find(mark => mark.selector === thread.selector);
      if (known) known.count++;
      else if (marks.length < maximumThreadMarks) marks.push({ selector: thread.selector, count: 1 });
    } else if (thread.kind === "area" && thread.rect && marks.length < maximumThreadMarks) {
      marks.push({ rect: { x: thread.rect.x, y: thread.rect.y, width: thread.rect.width, height: thread.rect.height }, count: 1 });
    }
  }
  return marks;
}

/** Why the threads were not sent, in words; null when they were. */
export function sendProblem(error: string | undefined): MessageKey | null {
  return error === undefined ? null
    : error === "nothing" ? "No comment is open: there is nothing to send."
    : error === "changed" ? "The comments changed since they were shown. Read them again, then send them."
    : error === "secrets" ? "The comments hold what looks like a secret: nothing was sent."
    : error === "from_outside" ? "This copy came from outside your projects: its comments are read here, and not sent to a session."
    : error === "send_failed" ? "The session did not take the comments."
    : "The comments could not be sent.";
}

/** Why a comment was not kept, or why the comments are not shown, in words. */
export function commentProblem(error: string): MessageKey {
  return error === "read_only" ? "This artifact is shown, not changed: its comments are read only."
    : error === "invalid_review" ? "The comments of this artifact cannot be read."
    : "The comment could not be saved.";
}

/** Who wrote a comment, as the review of the artifact records it: a file somebody else may have written. */
export function commentAuthor(comment: Pick<ArtifactThread["comments"][number], "author" | "authorKind">): Readonly<{ label: MessageKey | null; text: string }> {
  return comment.authorKind === "user" ? { label: "A person", text: "" } : { label: null, text: comment.author || "agent" };
}

// Ctrl+Enter (Cmd+Enter on macOS) saves; Esc cancels. Typing that composes a character is left alone.
function editorKey(event: ReactKeyboardEvent, save: () => void, cancel: () => void) {
  if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return;
  if (event.key === "Enter" && (event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey) { event.preventDefault(); event.stopPropagation(); save(); }
  else if (event.key === "Escape" && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) { event.preventDefault(); event.stopPropagation(); cancel(); }
}

/** The picture of what a thread is about: read when the person asks to see it, since a review may keep many. */
function ThreadPicture({ read }: { read: () => Promise<string | null> }) {
  const { t } = useShellLanguage();
  const [picture, setPicture] = useState<string | null | "reading" | "none">(null);
  const show = () => {
    if (picture === "reading") return;
    if (picture) { setPicture(null); return; }
    setPicture("reading");
    void read().then(address => setPicture(address ?? "none"), () => setPicture("none"));
  };
  return <div className="artifact-thread-picture">
    <Button size="small" variant="minimal" active={!!picture && picture !== "none"} onClick={show}>{t("Picture")}</Button>
    {picture === "none" ? <span className="artifact-comments-hint" role="status">{t("The picture could not be read.")}</span>
      : picture && picture !== "reading" ? <img src={picture} alt={t("What the comment is about, as it was seen")} /> : null}
  </div>;
}

/**
 * The review of an artifact, beside its page: the person points at an element or comments the artifact as a whole,
 * answers and resolves the threads, and sends what is open to a session. An agent answers with `alta artifact comment`.
 */
export function ArtifactComments({ threads, problem, note, pointing, draft, sessions, busy, width, pageTitle, activeThreadId, activeArtboardTitle, onPoint, onWhole, onThisArtboard, onCancelDraft, onAdd, onReply, onEdit, onDelete, onResolve, onSend, onPicture, onSelectThread }: {
  /** The threads; null while they are read. */
  threads: readonly ArtifactThread[] | null;
  /** Why the last request failed. */
  problem: MessageKey | null;
  /** How many threads were just sent to a session; null when none was. */
  note?: number | null;
  /** The page waits for the person to point at an element. */
  pointing: boolean;
  /** What the person comments now; null when nothing. */
  draft: ArtifactCommentDraft | null;
  sessions: readonly ArtifactReviewSession[];
  busy: boolean;
  /** Optional width in pixels when resized by the user (`260`–`520`). */
  width?: number;
  /** Optional human-readable label for a thread's `page` path (e.g. artboard title). */
  pageTitle?: (page: string) => string | null;
  /** Thread id currently highlighted from an inline pin or sidebar selection. */
  activeThreadId?: string | null;
  /** Title of the currently focused/selected artboard for 1-click artboard commenting. */
  activeArtboardTitle?: string | null;
  onPoint: (on: boolean) => void;
  onWhole: () => void;
  onThisArtboard?: () => void;
  onCancelDraft: () => void;
  onAdd: (body: string) => void;
  /** Adds a comment to a thread; resolves to whether it was kept. */
  onReply: (thread: string, body: string) => Promise<boolean>;
  /** Changes the text of a comment of a person in a thread; resolves to whether it was kept. */
  onEdit?: (thread: string, comment: string, body: string) => Promise<boolean>;
  /** Removes a comment of a person from a thread, or the whole thread when `comment` is omitted; resolves to whether it was kept. */
  onDelete?: (thread: string, comment?: string | null) => Promise<boolean>;
  onResolve: (thread: string) => void;
  onSend: (sessionId: string) => void;
  /** Reads the picture of what a thread is about, as the address of an image; null when it has none that can be read. */
  onPicture?: (thread: string) => Promise<string | null>;
  /** Called when the user clicks a thread card to jump to its page/artboard. */
  onSelectThread?: (thread: ArtifactThread) => void;
}) {
  const { t } = useShellLanguage();
  const [body, setBody] = useState("");
  const [replying, setReplying] = useState<string | null>(null);
  const [reply, setReply] = useState("");
  const [editing, setEditing] = useState<Readonly<{ threadId: string; commentId: string; original: string }> | null>(null);
  const [editBody, setEditBody] = useState("");
  const [confirmDelete, setConfirmDelete] = useState<Readonly<{ threadId: string; commentId: string | null }> | null>(null);
  const editInputRef = useRef<HTMLTextAreaElement | null>(null);
  const [to, setTo] = useState("");
  // A new draft starts empty; the session that is chosen stays one that is offered.
  const anchor = draft?.anchor ?? null;
  useEffect(() => { setBody(""); }, [draft === null, anchor?.selector, anchor?.page]);
  useEffect(() => {
    const el = editInputRef.current;
    if (!el) return;
    el.focus();
    const len = el.value.length;
    el.setSelectionRange(len, len);
  }, [editing?.threadId, editing?.commentId]);
  useEffect(() => {
    if (!threads) return;
    if (editing && !threads.some(thread => thread.id === editing.threadId && thread.comments.some(comment => comment.id === editing.commentId))) {
      setEditing(null); setEditBody("");
    }
    if (confirmDelete && !threads.some(thread => thread.id === confirmDelete.threadId
      && (confirmDelete.commentId === null || thread.comments.some(comment => comment.id === confirmDelete.commentId)))) {
      setConfirmDelete(null);
    }
  }, [threads, editing, confirmDelete]);
  const target = sessions.some(session => session.id === to) ? to : sessions[0]?.id ?? "";
  const open = threads ? openThreads(threads) : 0;
  const add = () => { if (body.trim() && !busy) onAdd(body.trim()); };
  // What the person wrote stays until it is kept: a reply that could not be saved is not lost.
  const answer = (thread: string) => {
    if (!reply.trim() || busy) return;
    void onReply(thread, reply.trim()).then(kept => { if (kept) { setReplying(current => current === thread ? null : current); setReply(""); } });
  };
  const startEdit = (threadId: string, comment: ArtifactThread["comments"][number]) => {
    if (!onEdit || busy || comment.authorKind !== "user") return;
    setReplying(null);
    setReply("");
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
    setReplying(null);
    setReply("");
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

  const showSidebarDraft = Boolean(draft && (!draft.anchor || !draft.box));

  return <aside className="artifact-comments" aria-label={t("Comments")} style={width ? { width, maxWidth: "55%" } : undefined}>
    <header>
      <h3>{t("Comments")}</h3>
      <Button size="small" active={pointing} intent={pointing ? "primary" : "none"} icon={<AppIcon name="locate" size={14} />} disabled={busy} onClick={() => onPoint(!pointing)}
        title={t("Click an element of the page to comment it, or drag over a part of the page to comment that area")}>{t("Point at an element")}</Button>
      {onThisArtboard && activeArtboardTitle && (
        <Button size="small" variant="minimal" disabled={busy} onClick={onThisArtboard} title={activeArtboardTitle}>
          {activeArtboardTitle}
        </Button>
      )}
      <Button size="small" variant="minimal" disabled={busy} onClick={onWhole} title={t("Comment the artifact as a whole")}>{t("Whole artifact")}</Button>
    </header>
    {pointing && !draft && <p className="artifact-comments-hint">{t("Click an element of the page, or drag over a part of it to comment that area. Esc leaves this mode.")}</p>}
    {problem && <p className="artifact-comments-problem" role="alert">{t(problem)}</p>}
    {note ? <p className="artifact-comments-hint" role="status">{t(note === 1 ? "{count} comment was sent to the session." : "{count} comments were sent to the session.", { count: note })}</p> : null}
    {showSidebarDraft && draft && <form className="artifact-comment-form" onSubmit={event => { event.preventDefault(); add(); }}>
      {/* What the comment will name, all of it: the page said it, and the person sees it before they write. */}
      <p className="artifact-comment-about">{anchor ? anchor.text || anchor.selector || (anchor.rect ? `${t("An area of the page")}${anchor.page !== "index.html" ? ` · ${pageTitle?.(anchor.page) ?? anchor.page}` : ""}` : (pageTitle?.(anchor.page) ?? anchor.page)) : t("The artifact as a whole")}</p>
      {anchor?.selector && <code className="artifact-comment-selector">{anchor.page !== "index.html" ? `${pageTitle?.(anchor.page) ?? anchor.page} · ` : ""}{anchor.selector}</code>}
      {draft.picture && <p className="artifact-comments-hint">{t("A picture of it is kept with the comment.")}</p>}
      <TextArea fill autoFocus autoResize value={body} maxLength={maximumArtifactComment} aria-label={t("Comment")} placeholder={t("What should change here?")}
        onChange={event => setBody(event.currentTarget.value)} onKeyDown={event => editorKey(event, add, onCancelDraft)} />
      <div className="artifact-comment-actions">
        <Button size="small" variant="minimal" onClick={onCancelDraft}>{t("Cancel")}</Button>
        <Button size="small" intent="primary" type="submit" disabled={!body.trim() || busy}>{t("Comment")}</Button>
      </div>
    </form>}
    <div className="artifact-threads">
      {threads === null ? <p className="artifact-comments-empty">{t("Reading the comments…")}</p>
        : threads.length === 0 && !draft ? <p className="artifact-comments-empty">{t("No comment yet. Point at an element of the page, or comment the artifact as a whole.")}</p>
        : threads.map(thread => {
          const look = threadLook(thread.status);
          const friendlyPage = thread.page ? pageTitle?.(thread.page) : null;
          const sameAsPage = Boolean(friendlyPage && thread.text?.trim() === friendlyPage);
          const about = threadAbout(friendlyPage ? { ...thread, page: friendlyPage, ...(sameAsPage ? { text: "" } : {}) } : thread);
          const isActive = activeThreadId === thread.id;
          return <article key={thread.id} className="artifact-thread" data-status={thread.status} data-active={isActive || undefined}
            data-clickable={onSelectThread ? true : undefined} onClick={() => onSelectThread?.(thread)}>
            <header>
              <Tag minimal intent={look.intent}>{t(look.label)}</Tag>
              <span className="artifact-thread-about">{threadAboutLine(about, t)}</span>
            </header>
            {thread.selector && <code className="artifact-comment-selector">{thread.selector}</code>}
            {thread.hasPicture && onPicture && <ThreadPicture key={thread.id} read={() => onPicture(thread.id)} />}
            {thread.comments.map((comment, index) => {
              const author = commentAuthor(comment);
              const canEdit = Boolean(onEdit && comment.authorKind === "user");
              const canDeleteReply = Boolean(onDelete && comment.authorKind === "user" && thread.comments.length > 1 && index > 0);
              const isEditing = editing?.threadId === thread.id && editing.commentId === comment.id;
              const isConfirmingReplyDelete = confirmDelete?.threadId === thread.id && confirmDelete.commentId === comment.id;
              return <div key={comment.id} className="artifact-thread-comment" data-author={comment.authorKind} data-editing={isEditing || undefined}>
                <div className="artifact-thread-comment-head">
                  <strong>{author.label ? t(author.label) : author.text}</strong>
                  {comment.updatedAt && <span className="artifact-thread-comment-edited" title={comment.updatedAt}>{t("edited")}</span>}
                  {!isEditing && (canEdit || canDeleteReply) && (
                    <span className="artifact-thread-comment-actions" onClick={event => event.stopPropagation()}>
                      {isConfirmingReplyDelete ? <>
                        <Button size="small" variant="minimal" disabled={busy} onClick={cancelDelete}>{t("Keep")}</Button>
                        <Button size="small" intent="danger" disabled={busy} onClick={runDelete}>{t("Delete")}</Button>
                      </> : <>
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
                      </>}
                    </span>
                  )}
                </div>
                {isEditing
                  ? <div className="artifact-comment-form artifact-comment-edit-form" onClick={event => event.stopPropagation()}>
                    <TextArea fill autoResize inputRef={editInputRef} value={editBody} maxLength={maximumArtifactComment} aria-label={t("Edit comment")}
                      onChange={event => setEditBody(event.currentTarget.value)}
                      onKeyDown={event => editorKey(event, saveEdit, cancelEdit)} />
                    <div className="artifact-comment-actions">
                      <Button size="small" variant="minimal" disabled={busy} onClick={cancelEdit}>{t("Cancel")}</Button>
                      <Button size="small" intent="primary" disabled={!editBody.trim() || busy} title="Ctrl+Enter" onClick={saveEdit}>{t("Save")}</Button>
                    </div>
                  </div>
                  : <p onDoubleClick={canEdit ? event => { event.stopPropagation(); startEdit(thread.id, comment); } : undefined}>{comment.body}</p>}
              </div>;
            })}
            {replying === thread.id
              ? <div className="artifact-comment-form" onClick={e => e.stopPropagation()}>
                <TextArea fill autoFocus autoResize value={reply} maxLength={maximumArtifactComment} aria-label={t("Reply")} onChange={event => setReply(event.currentTarget.value)}
                  onKeyDown={event => editorKey(event, () => answer(thread.id), () => { setReplying(null); setReply(""); })} />
                <div className="artifact-comment-actions">
                  <Button size="small" variant="minimal" onClick={() => { setReplying(null); setReply(""); }}>{t("Cancel")}</Button>
                  <Button size="small" intent="primary" disabled={!reply.trim() || busy} onClick={() => answer(thread.id)}>{t("Reply")}</Button>
                </div>
              </div>
              : confirmDelete?.threadId === thread.id && confirmDelete.commentId === null
              ? <div className="artifact-comment-actions" onClick={e => e.stopPropagation()}>
                <Button size="small" variant="minimal" disabled={busy} onClick={cancelDelete}>{t("Keep")}</Button>
                <Button size="small" intent="danger" disabled={busy} onClick={runDelete}>{t("Delete")}</Button>
              </div>
              : <div className="artifact-comment-actions" onClick={e => e.stopPropagation()}>
                <Button size="small" variant="minimal" disabled={busy} onClick={() => { cancelEdit(); cancelDelete(); setReplying(thread.id); setReply(""); }}>{t("Reply")}</Button>
                {thread.status !== "resolved" && <Button size="small" variant="minimal" icon={<AppIcon name="check" size={14} />} disabled={busy} onClick={() => onResolve(thread.id)}>{t("Resolve")}</Button>}
                {onDelete && <Button size="small" variant="minimal" icon={<AppIcon name="trash" size={14} />} disabled={busy} title={t("Delete comment")} onClick={() => startDelete(thread.id)}>{t("Delete")}</Button>}
              </div>}
          </article>;
        })}
    </div>
    {open > 0 && <footer>
      {sessions.length === 0 ? <p>{t("Open a session of this project to send it the comments.")}</p>
        : sessions.length === 1 ? <>
          <span className="artifact-comments-target">{t("Send to {session}", { session: sessions[0].title })}</span>
          <Button intent="primary" icon={<AppIcon name="send" size={14} />} disabled={busy || !target} onClick={() => onSend(target)}
            title={t("Send the open comments to this session")}>{t(open === 1 ? "Send {count} comment" : "Send {count} comments", { count: open })}</Button>
        </>
        : <>
          <label className="artifact-comments-target">{t("Send comments to")}</label>
          <HTMLSelect fill aria-label={t("The session that gets the comments")} value={target} onChange={event => setTo(event.currentTarget.value)}>
            {sessions.map(session => <option key={session.id} value={session.id}>{session.title}</option>)}
          </HTMLSelect>
          <Button intent="primary" icon={<AppIcon name="send" size={14} />} disabled={busy || !target} onClick={() => onSend(target)}
            title={t("Send the open comments to this session")}>{t(open === 1 ? "Send {count} comment" : "Send {count} comments", { count: open })}</Button>
        </>}
    </footer>}
  </aside>;
}
