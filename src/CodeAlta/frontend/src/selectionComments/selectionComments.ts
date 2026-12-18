// Pending comments attached to text selections in a session's timeline.
// Pure, DOM-free state and prompt composition: the comments travel as clean Markdown
// with the user's next Send, Queue or Steer, and stay isolated per session.
import { createOwnerChangeSignal } from "../ownerChangeSignal";

/** Who wrote the message whose text was selected. */
export type SelectionRole = "assistant" | "user";

/** Plain-text UTF-16 offsets within a message's `.markdown-content` (skipping renderer chrome). */
export type SelectionAnchor = Readonly<{ start: number; end: number }>;

/** A pending comment attached to a passage selected in a timeline message. */
export type SelectionComment = Readonly<{
  id: string;
  sessionId: string;
  messageKey: string;
  messageRole: SelectionRole;
  messageTitle: string;
  /** The recovered Markdown equivalent of the selected text. */
  quote: string;
  /** Single-line plain-text preview shown in the composer strip. */
  snippet: string;
  /** Text offsets used to re-highlight and jump back to the selected passage. */
  anchor: SelectionAnchor | null;
  /** The user's comment/reply on the selected passage. */
  body: string;
  createdAt: number;
}>;

/** Input for creating a new pending selection comment. */
export type NewSelectionComment = Readonly<{
  messageKey: string;
  messageRole: SelectionRole;
  messageTitle: string;
  quote: string;
  snippet?: string;
  anchor: SelectionAnchor | null;
  body: string;
}>;

/** Maximum pending selection comments held per session. */
export const maximumSelectionComments = 32;
/** Maximum length of a single comment body, in UTF-16 code units. */
export const maximumSelectionCommentBody = 16384;
/** Maximum composed prompt length accepted by Send / Queue / Steer. */
export const maximumSelectionPromptLength = 32768;
/** Threshold (90% of prompt limit) from which the strip surfaces the character count. */
export const selectionPromptWarningThreshold = Math.floor(maximumSelectionPromptLength * 0.9);
/** Maximum length of the single-line preview snippet shown in the strip. */
export const maximumSelectionSnippet = 200;

const emptyComments: readonly SelectionComment[] = Object.freeze([]);

/** Collapses whitespace and trims a quote or plain text to a single-line preview without splitting surrogate pairs. */
export function selectionSnippet(text: string, maximum = maximumSelectionSnippet): string {
  const line = text.trim().replace(/\s+/gu, " ");
  if (line.length <= maximum) return line;
  const last = line.charCodeAt(maximum - 2);
  const end = last >= 0xd800 && last <= 0xdbff ? maximum - 2 : maximum - 1;
  return line.slice(0, end).trimEnd() + "…";
}

/**
 * Formats a Markdown passage as a Markdown blockquote (`> ` prefix per line, bare `>` for blank lines).
 * Nested blockquotes (`> ...`) become `> > ...`, and fenced code blocks keep their fences under `> `.
 */
export function quoteMarkdownLines(quote: string): string {
  const normalized = quote.replace(/\r\n?/gu, "\n").replace(/^\n+|\n+$/gu, "");
  if (!normalized) return "";
  return normalized
    .split("\n")
    .map(line => (line.length === 0 ? ">" : `> ${line}`))
    .join("\n");
}

/**
 * Assembles pending selection comments and optional composer text into the outgoing user prompt.
 * Returns `text` unchanged when there are no comments.
 */
export function composeSelectionCommentsPrompt(comments: readonly SelectionComment[], text: string): string {
  if (comments.length === 0) return text;
  const sections: string[] = [];
  for (const comment of comments) {
    const quoted = quoteMarkdownLines(comment.quote);
    const body = comment.body.replace(/\r\n?/gu, "\n").trim();
    const parts: string[] = [];
    if (comment.messageRole === "user") parts.push("From my earlier message:");
    if (quoted) parts.push(quoted);
    if (body) parts.push(body);
    if (parts.length > 0) sections.push(parts.join("\n\n"));
  }
  if (sections.length === 0) return text;
  const commentsBlock = sections.join("\n\n");
  const typed = text.replace(/\r\n?/gu, "\n").trim();
  if (!typed) return commentsBlock;
  return `${commentsBlock}\n\n---\n\n${typed}`;
}

/** Per-window in-memory store of pending selection comments, isolated by session id. */
export function createSelectionComments() {
  const change = createOwnerChangeSignal();
  const bySession = new Map<string, readonly SelectionComment[]>();

  function list(sessionId: string): readonly SelectionComment[] {
    return bySession.get(sessionId) ?? emptyComments;
  }

  function set(sessionId: string, next: readonly SelectionComment[]) {
    if (next.length === 0) {
      if (!bySession.delete(sessionId)) return;
    } else {
      bySession.set(sessionId, Object.freeze(next));
    }
    change.changed();
  }

  return {
    subscribe: change.subscribe,
    getSnapshot: change.getSnapshot,
    list,
    add(sessionId: string, draft: NewSelectionComment): SelectionComment | null {
      const quote = draft.quote.replace(/\r\n?/gu, "\n").trim();
      const body = draft.body.replace(/\r\n?/gu, "\n").trim();
      if (!quote || !body) return null;
      const current = list(sessionId);
      if (current.length >= maximumSelectionComments) return null;
      const clippedBody = body.length > maximumSelectionCommentBody ? body.slice(0, maximumSelectionCommentBody) : body;
      const anchor = draft.anchor && draft.anchor.end > draft.anchor.start && draft.anchor.start >= 0
        ? Object.freeze({ start: draft.anchor.start, end: draft.anchor.end })
        : null;
      const item: SelectionComment = Object.freeze({
        id: crypto.randomUUID(),
        sessionId,
        messageKey: draft.messageKey,
        messageRole: draft.messageRole,
        messageTitle: draft.messageTitle,
        quote,
        snippet: selectionSnippet(draft.snippet ?? quote),
        anchor,
        body: clippedBody,
        createdAt: Date.now(),
      });
      set(sessionId, [...current, item]);
      return item;
    },
    edit(sessionId: string, id: string, nextBody: string): boolean {
      const body = nextBody.replace(/\r\n?/gu, "\n").trim();
      if (!body) return false;
      const current = list(sessionId);
      const index = current.findIndex(item => item.id === id);
      if (index < 0) return false;
      const clippedBody = body.length > maximumSelectionCommentBody ? body.slice(0, maximumSelectionCommentBody) : body;
      if (current[index].body === clippedBody) return true;
      const updated = current.slice();
      updated[index] = Object.freeze({ ...current[index], body: clippedBody });
      set(sessionId, updated);
      return true;
    },
    remove(sessionId: string, id: string): boolean {
      const current = list(sessionId);
      const next = current.filter(item => item.id !== id);
      if (next.length === current.length) return false;
      set(sessionId, next);
      return true;
    },
    removeIds(sessionId: string, ids: readonly string[]): boolean {
      if (ids.length === 0) return false;
      const drop = new Set(ids);
      const current = list(sessionId);
      const next = current.filter(item => !drop.has(item.id));
      if (next.length === current.length) return false;
      set(sessionId, next);
      return true;
    },
    clear(sessionId: string): boolean {
      if (!bySession.has(sessionId)) return false;
      bySession.delete(sessionId);
      change.changed();
      return true;
    },
  };
}

export type SelectionCommentsStore = ReturnType<typeof createSelectionComments>;
