// The comments being written in a review, kept apart from the views that show them: the view of a file goes when
// another file is shown, and what was typed in it comes back with it. Shaped for `useSyncExternalStore`.
import { useSyncExternalStore } from "react";
import type { ReviewSide, ReviewThread } from "./reviewThreads";

type Lines = Readonly<{ startLine: number; endLine: number }>;

/** Where a comment is written: lines of a side of a file (0 and 0: the whole file). */
export type ReviewDraftPlace = Readonly<{ path: string; side: ReviewSide; startLine: number; endLine: number }>;
/** What is written so far. */
export type ReviewDraftText = Readonly<{ body: string; suggestion: string | null }>;
/**
 * A comment being written: a new one at its place, or the edit of a thread or a reply to it (`thread` is its id, the
 * place the one the thread had). `written` says that it holds a text: an editor opened and left empty is not kept.
 * `saving` says that the host is being asked to save it: its editor, shown again meanwhile, waits for the answer.
 */
export type ReviewDraft = ReviewDraftPlace & Readonly<{ id: string; kind: "new" | "edit" | "reply"; thread: string | null; written: boolean; saving: boolean }>;

/**
 * The drafts of one review. `list` gives the same array until a draft is added, moved or removed, starts or stops
 * holding a text, or starts or stops being saved: typing in a draft draws nothing again but its own editor.
 */
export type ReviewDrafts = Readonly<{
  subscribe: (listener: () => void) => () => void;
  list: () => readonly ReviewDraft[];
  /** What a draft holds; empty for one that is gone. */
  text: (id: string) => ReviewDraftText;
  /** The new comment at a place, started when none is written there. */
  start: (place: ReviewDraftPlace) => ReviewDraft;
  /** Puts a new comment on other lines of its file and side. */
  move: (id: string, lines: Lines) => void;
  write: (id: string, text: ReviewDraftText) => void;
  remove: (id: string) => void;
  /**
   * Asks the host to save a new comment: it is `saving` meanwhile, gone once saved, and as it was when the host
   * refuses. Resolves to what `save` did.
   */
  save: (id: string, save: () => Promise<boolean>) => Promise<boolean>;
  /** The edit of a thread or the reply being written to it, with its text; null when there is none. */
  onThread: (thread: string) => (ReviewDraftText & Readonly<{ kind: "edit" | "reply"; saving: boolean }>) | null;
  /** Keeps the edit of a thread, or the reply to it: an edit even when it is emptied, a reply while it has a text. */
  writeOnThread: (thread: Pick<ReviewThread, "id" | "path" | "side" | "startLine" | "endLine">, kind: "edit" | "reply", text: ReviewDraftText) => void;
  /** The edit or the reply of a thread is over: saved, sent or cancelled. */
  endOnThread: (thread: string) => void;
  /** The same as `save`, for the edit of a thread or the reply to it. */
  saveOnThread: (thread: string, save: () => Promise<boolean>) => Promise<boolean>;
  /** Drops the drafts of a file that hold no text: what its view leaves behind when it goes. */
  prune: (path: string) => void;
}>;

const empty: ReviewDraftText = Object.freeze({ body: "", suggestion: null });
const holdsText = (text: ReviewDraftText) => text.body.trim() !== "" || text.suggestion !== null;

/**
 * The drafts of a review. A host that keeps several (one for each thing it reviews) names each with a `scope`: the ids of
 * two stores are then never the same, and a view given another store shows other editors rather than the ones it had.
 */
export function createReviewDrafts(scope = ""): ReviewDrafts {
  let drafts: readonly ReviewDraft[] = Object.freeze([]);
  const texts = new Map<string, ReviewDraftText>();
  const listeners = new Set<() => void>();
  let created = 0;
  const threadKey = (thread: string) => `${scope}t:${thread}`;
  const set = (next: readonly ReviewDraft[]) => { drafts = Object.freeze(next); for (const listener of [...listeners]) listener(); };
  const replace = (id: string, change: (draft: ReviewDraft) => ReviewDraft) => set(drafts.map(draft => draft.id === id ? change(draft) : draft));
  const remove = (id: string) => {
    texts.delete(id);
    if (drafts.some(draft => draft.id === id)) set(drafts.filter(draft => draft.id !== id));
  };
  const setSaving = (id: string, saving: boolean) => {
    if (drafts.some(draft => draft.id === id && draft.saving !== saving)) replace(id, value => Object.freeze({ ...value, saving }));
  };
  async function save(id: string, run: () => Promise<boolean>): Promise<boolean> {
    setSaving(id, true);
    let done = false;
    try { done = await run(); } finally { if (done) remove(id); else setSaving(id, false); }
    return done;
  }
  return {
    subscribe(listener) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    list: () => drafts,
    text: id => texts.get(id) ?? empty,
    start(place) {
      const known = drafts.find(draft => draft.kind === "new" && draft.path === place.path && draft.side === place.side
        && draft.startLine === place.startLine && draft.endLine === place.endLine);
      if (known) return known;
      const draft: ReviewDraft = Object.freeze({ id: `${scope}d${++created}`, kind: "new", thread: null, path: place.path, side: place.side,
        startLine: place.startLine, endLine: place.endLine, written: false, saving: false });
      texts.set(draft.id, empty);
      set([...drafts, draft]);
      return draft;
    },
    move(id, lines) {
      const draft = drafts.find(value => value.id === id);
      if (!draft || draft.kind !== "new" || draft.startLine === lines.startLine && draft.endLine === lines.endLine) return;
      replace(id, value => Object.freeze({ ...value, startLine: lines.startLine, endLine: lines.endLine }));
    },
    write(id, text) {
      const draft = drafts.find(value => value.id === id);
      if (!draft) return;
      texts.set(id, { body: text.body, suggestion: text.suggestion });
      // An edit is one whatever it holds: emptied, it is still the edit of its thread.
      const written = draft.kind === "edit" || holdsText(text);
      if (written !== draft.written) replace(id, value => Object.freeze({ ...value, written }));
    },
    remove,
    save,
    onThread(thread) {
      const draft = drafts.find(value => value.id === threadKey(thread));
      return draft && draft.kind !== "new" ? { kind: draft.kind, saving: draft.saving, ...(texts.get(draft.id) ?? empty) } : null;
    },
    writeOnThread(thread, kind, text) {
      const id = threadKey(thread.id);
      if (kind === "reply" && !holdsText(text)) { remove(id); return; }
      texts.set(id, { body: text.body, suggestion: text.suggestion });
      const known = drafts.find(value => value.id === id);
      if (known?.kind === kind) return;
      const draft: ReviewDraft = Object.freeze({ id, kind, thread: thread.id, path: thread.path, side: thread.side, startLine: thread.startLine, endLine: thread.endLine, written: true,
        saving: false });
      set(known ? drafts.map(value => value.id === id ? draft : value) : [...drafts, draft]);
    },
    endOnThread: thread => remove(threadKey(thread)),
    saveOnThread: (thread, run) => save(threadKey(thread), run),
    prune(path) {
      const kept = drafts.filter(draft => draft.written || draft.path !== path);
      if (kept.length === drafts.length) return;
      for (const draft of drafts) if (!kept.includes(draft)) texts.delete(draft.id);
      set(kept);
    },
  };
}

const none: readonly ReviewDraft[] = Object.freeze([]);
const subscribeToNone = () => () => { };
const listNone = () => none;

/** The drafts of a store as they are now; none without a store. */
export function useReviewDrafts(drafts: ReviewDrafts | null): readonly ReviewDraft[] {
  return useSyncExternalStore(drafts?.subscribe ?? subscribeToNone, drafts?.list ?? listNone);
}

/**
 * The files where a comment is being written, for the rows of a list: a new comment that holds a text, or the edit of
 * a thread of the review or a reply to it (a thread that is gone or resolved takes no more of either).
 */
export function draftedFiles(drafts: readonly ReviewDraft[], threads: readonly Pick<ReviewThread, "id" | "state">[]): ReadonlySet<string> {
  const open = new Set(threads.filter(thread => thread.state !== "resolved").map(thread => thread.id));
  return new Set(drafts.filter(draft => draft.written && (draft.thread === null || open.has(draft.thread))).map(draft => draft.path));
}

/**
 * The lines a new comment is drawn on and saved with in a text whose last line a comment can take is `last`: its own,
 * or the last ones the text still has when it got shorter.
 */
export function draftLines(draft: Lines, last: number): Lines {
  const clamp = (line: number) => Math.min(Math.max(line, 1), Math.max(last, 1));
  return { startLine: clamp(draft.startLine), endLine: clamp(draft.endLine) };
}
