import { ApiError, failureText, SignedOutError, type Api } from "./api";
import { askAnswer, askCarry, askDraftKey, askElsewhere, askHasFile, askMarkKey, askMode, askSettled, newAskDraft, newAskLocal, type AskDraft, type AskLocal } from "./ask";
import { createAskView, type AskViewFile } from "./askView";
import { isBusy, type Ask, type AskResult, type Live } from "./contract";
import { createSheet } from "./sheet";
import { isPlanPath } from "../review/reviewThreads";

/**
 * The ask a session waits on, in place of the composer, as the desktop shows it: read when the session opens and when the
 * live stream says its ask changed, answered or cancelled from its card. The review of a file shows that file above the
 * card, or gives way to the conversation and its composer. What is answered is kept per ask while the page lives, until
 * the ask is gone: an answer the session did not take is answered again from the same draft. An answer carries an action
 * id, sent again with it when it did not come back, so that it is never taken twice.
 */
export function createAskPanel(options: Readonly<{
  document: Document;
  window: Window & typeof globalThis;
  /** The bar of the ask, `#ask`, and the sheet that confirms a cancel, `#ask-cancel-sheet`. */
  root: HTMLElement;
  cancelSheet: HTMLElement;
  api: Pick<Api, "ask" | "askFile" | "answerAsk" | "cancelAsk">;
  /** The name of the computer, which a failure names. */
  host: string;
  /** The session on screen, or null. */
  current: () => string | null;
  /** What the live stream says of a session now. */
  live: (id: string) => Live | null | undefined;
  /** Whether the phone currently has an in-flight prompt submission for the session. */
  sending?: (id: string) => boolean;
  /** Whether the machine of a session hands its review requests to the phone; absent: it does. One it does not is told as "Review it on a computer". */
  reviews?: (id: string) => boolean;
  /** Whether a session is of another machine: its ask must say what it is (an older CodeAlta there does not) to be answered here. */
  remote?: (id: string) => boolean;
  /** The folder of the plans of the project of a session, once known: the switch of a review names a file there a plan. */
  plansFolder?: (id: string) => string | undefined;
  /** Fills an element with Markdown, as the timeline does. */
  markdown: (element: HTMLElement, text: string) => void;
  /** The ask of a session changed: the page shows its bottom bar again. */
  onChange: (id: string) => void;
  /** An answer or a cancel ended: the timeline of the session is read again. */
  onSent: (id: string) => void;
  /** The card changed its height. */
  onResize: () => void;
}>) {
  const { document, root } = options;
  const asks = new Map<string, Ask | null>(), drafts = new Map<string, AskDraft>(), locals = new Map<string, AskLocal>();
  // The ask of each session that waits for its turn to end. A question of a script goes before it, and it comes back after.
  const waiting = new Map<string, Ask>();
  const reads = new Map<string, number>(), marks = new Map<string, string>();
  // The files under review as last read, by draft key, while their ask is the one shown.
  const files = new Map<string, AskViewFile>();
  // The active read of the file currently on screen: its monotonic token drops older slower responses, and `loading`
  // keeps submission disabled until the read settles.
  let fileReadSeq = 0;
  let fileRead: { key: string; seq: number; loading: boolean } | null = null;
  // The exact ask being confirmed in the cancel sheet: any change invalidates and closes the sheet.
  type CancelTarget = Readonly<{ sessionId: string; askId: string; revision: string }>;
  let cancelling: CancelTarget | null = null;
  const sameCancel = (target: CancelTarget | null, id: string | null, ask: Ask | null | undefined) =>
    !!target && target.sessionId === id && !!ask && target.askId === ask.id && target.revision === ask.revision;
  const cancelSheet = createSheet(document, options.cancelSheet, () => { cancelling = null; });
  const closeCancel = () => { cancelling = null; cancelSheet.close(); };
  const view = createAskView({
    document, root,
    markdown: options.markdown,
    onSubmit: () => void answer(),
    onCancel: () => {
      const id = options.current(), ask = id ? asks.get(id) : null;
      if (!id || !ask || localOf(id).sending) return;
      cancelling = { sessionId: id, askId: ask.id, revision: ask.revision };
      cancelSheet.open(document.getElementById("ask-cancel-keep"));
    },
    onViewChange: () => { const id = options.current(); if (id) options.onChange(id); },
    onResize: options.onResize,
  });
  document.getElementById("ask-cancel-keep")?.addEventListener("click", closeCancel);
  document.getElementById("ask-cancel-exit")?.addEventListener("click", () => {
    const target = cancelling;
    closeCancel();
    if (target) void cancel(target);
  });

  const localOf = (id: string) => locals.get(id) ?? (locals.set(id, newAskLocal()), locals.get(id)!);
  const isSessionBusy = (id: string, ask: Ask) => !ask.immediate && (isBusy(options.live(id)?.live) || options.sending?.(id) === true);
  const isRefreshing = (id: string, ask: Ask, draft: AskDraft) =>
    askHasFile(ask) && !draft.conversation && fileRead?.key === askDraftKey(id, ask) && fileRead.loading;
  function draftOf(id: string, ask: Ask): AskDraft {
    const key = askDraftKey(id, ask);
    const draft = drafts.get(key) ?? newAskDraft();
    if (draft.index >= ask.questions.length) { draft.index = 0; draft.seen.add(0); }
    drafts.set(key, draft);
    return draft;
  }
  const changed = (id: string) => { if (options.current() === id) options.onChange(id); };

  /** Reads the ask of a session; an answer this phone sent ends with it, or goes again from its draft. */
  async function read(id: string) {
    const count = (reads.get(id) ?? 0) + 1;
    reads.set(id, count);
    let ask: Ask | null;
    try {
      ask = (await options.api.ask(id)).ask ?? null;
    } catch (error) {
      if (reads.get(id) !== count || error instanceof SignedOutError) return;
      // An older CodeAlta has no asks: the composer stays.
      if (error instanceof ApiError && error.status === 404) ask = null; else return;
    }
    if (reads.get(id) !== count) return;
    // A review the machine does not hand over, or a kind of ask this page does not know, is read on a computer: it has nothing to answer here.
    if (ask && (askElsewhere(ask) || (ask.review && options.reviews?.(id) === false) || (ask.kind == null && options.remote?.(id) === true))) ask = { ...ask, kind: "elsewhere", questions: [], review: null };
    const last = asks.get(id);
    if (last && last.id !== ask?.id) files.delete(askDraftKey(id, last));
    if (!ask?.immediate) {
      const previous = waiting.get(id);
      if (previous && previous.id !== ask?.id) {
        const key = askDraftKey(id, previous), old = drafts.get(key);
        const carried = old && ask ? askCarry(previous, old, ask) : null;
        if (ask && carried) drafts.set(askDraftKey(id, ask), carried);
        drafts.delete(key);
      }
      if (ask) waiting.set(id, ask); else waiting.delete(id);
    }
    asks.set(id, ask);
    if (cancelling?.sessionId === id && !sameCancel(cancelling, id, ask)) closeCancel();
    const local = localOf(id);
    if (local.submitted && !local.sending) {
      const settled = askSettled(ask, local.submitted);
      if (settled === "done") { drafts.delete(askDraftKey(id, { id: local.submitted.askId })); local.submitted = null; local.note = ""; }
      else if (settled === "again") {
        // The session did not take the answer: the ask waits in a new revision, which a new action answers.
        if (ask) { const draft = drafts.get(askDraftKey(id, ask)); if (draft) draft.actionId = null; }
        local.submitted = null;
        local.note = "The session did not take the answer. Try again.";
      } else if (settled === "open") local.submitted = null;
    }
    changed(id);
  }

  /** Reads the file of a review each time it comes on screen: it may have changed, and what was read shows meanwhile. */
  function readFile(id: string, ask: Ask) {
    const key = askDraftKey(id, ask);
    if (fileRead?.key === key) return;
    const seq = ++fileReadSeq;
    fileRead = { key, seq, loading: true };
    const keep = (file: AskViewFile) => {
      if (fileRead?.key !== key || fileRead.seq !== seq || asks.get(id)?.id !== ask.id) return;
      fileRead = { key, seq, loading: false };
      files.set(key, file);
      changed(id);
    };
    options.api.askFile(id, ask.id).then(
      result => keep({ text: result.text ?? files.get(key)?.text ?? null, truncated: !!result.truncated, error: result.error }),
      error => {
        if (error instanceof SignedOutError) {
          if (fileRead?.key === key && fileRead.seq === seq) fileRead = { key, seq, loading: false };
          return;
        }
        keep({ text: files.get(key)?.text ?? null, truncated: false, error: failureText(error, options.host) });
      });
  }

  async function answer() {
    const id = options.current(), ask = id ? asks.get(id) : null;
    if (!id || !ask) return;
    const draft = draftOf(id, ask), local = localOf(id);
    if (local.sending || isSessionBusy(id, ask) || isRefreshing(id, ask, draft)) return;
    draft.actionId ??= options.window.crypto.randomUUID();
    await send(id, ask, local, () => options.api.answerAsk(id, askAnswer(ask, draft, draft.actionId!)), () => { draft.actionId = null; }, "The answer was not sent");
  }

  async function cancel(target: CancelTarget) {
    const id = options.current(), ask = id ? asks.get(id) : null;
    if (!id || !ask || !sameCancel(target, id, ask)) return;
    const local = localOf(id);
    if (local.sending) return;
    const actionId = options.window.crypto.randomUUID();
    await send(id, ask, local, () => options.api.cancelAsk(id, { actionId, askId: target.askId, revision: target.revision }), () => {}, "The ask was not canceled");
  }

  // An answer that reached the session ends the ask and its draft. One the computer still sends keeps both, read-only, until
  // the ask is gone or waits again. One refused keeps the draft, says why, and goes again with a new id.
  async function send(id: string, ask: Ask, local: AskLocal, request: () => Promise<AskResult>, refused: () => void, failed: string) {
    local.sending = true;
    local.note = "";
    changed(id);
    try {
      const result = await request();
      if (result.ok && result.pending) local.submitted = { askId: ask.id, revision: ask.revision };
      else if (result.ok) {
        drafts.delete(askDraftKey(id, ask));
        files.delete(askDraftKey(id, ask));
        local.submitted = null;
        if (asks.get(id)?.id === ask.id) asks.set(id, null);
      } else {
        refused();
        local.note = result.error ?? `${failed}.`;
      }
    } catch (error) {
      if (error instanceof SignedOutError) return;
      // The answer may have gone: its id is kept, and the same answer sent again is not taken twice.
      local.note = `${failed}: ${failureText(error, options.host)}`;
    } finally {
      local.sending = false;
    }
    changed(id);
    if (options.current() === id) options.onSent(id);
    void read(id);
  }

  return {
    read,
    /** A live update: the ask of the session is read again when it came, went, or changed its revision or its state. */
    onLive(update: Live) {
      if (update.asking === undefined) return;
      const key = askMarkKey(update.asking);
      if (marks.get(update.id) === key) return;
      marks.set(update.id, key);
      if (options.current() === update.id) void read(update.id);
    },
    /**
     * Shows the ask of the session on screen, or nothing: true when the card shows. It takes the place of the composer,
     * unless the root says `data-view="conversation"`, where it goes above it.
     */
    show(): boolean {
      const id = options.current();
      const ask = id ? asks.get(id) : null;
      const local = id ? locals.get(id) : undefined;
      const live = id ? options.live(id) : null;
      const mode = id ? askMode(ask, live, local, !!ask && !!drafts.get(askDraftKey(id, ask))?.shown) : null;
      const shown = !!mode && !!ask && !!id;
      if (cancelling && (!shown || mode !== "form" || !sameCancel(cancelling, id, ask))) closeCancel();
      root.hidden = !shown;
      const draft = shown ? draftOf(id, ask) : null;
      if (draft) draft.shown = true;
      // A run started while the ask waits (or a prompt is being sent): an answer is another prompt, after it.
      const busy = shown && isSessionBusy(id, ask);
      const onScreen = shown && mode === "form" && askHasFile(ask) && !draft!.conversation;
      // Once the run ended, the file it may have changed is read again.
      if (!onScreen || busy) fileRead = null;
      if (onScreen && !busy) readFile(id, ask);
      const refreshing = onScreen && !busy && isRefreshing(id, ask, draft!);
      view.show(shown ? ask : null, draft, { ...(local ?? newAskLocal()), busy, refreshing, file: onScreen ? files.get(askDraftKey(id, ask)) ?? null : null,
        plan: shown && isPlanPath(ask.review?.path, options.plansFolder?.(id)) }, mode ?? "form");
      return shown;
    },
  };
}
