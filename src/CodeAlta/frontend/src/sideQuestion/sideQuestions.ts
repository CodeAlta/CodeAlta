/** One event of the answer the host streams: a part of its text, the whole of it, or why there is none. */
export type SideQuestionEvent = Readonly<{ kind: string; value?: string | null; status?: string | null }>;
/** An earlier turn of a thread, as the host gets it with a follow-up. */
export type SideQuestionPrior = Readonly<{ question: string; answer: string }>;
/**
 * Asks the host a side question about a session, with the earlier answered turns of its thread (none for a new thread);
 * aborting the signal stops it.
 */
export type SideQuestionAsk = (sessionId: string, question: string, thread: readonly SideQuestionPrior[], signal: AbortSignal) => Promise<AsyncIterable<SideQuestionEvent>>;

export type SideQuestionState = "running" | "done" | "stopped" | "failed";
/** A question of a thread and its answer, as it was shown when it was asked. */
export type SideQuestionTurn = Readonly<{ id: number; question: string; answer: string; state: SideQuestionState;
  /** When it was asked, as an ISO date: the list of the threads says how long ago. */
  askedAt: string;
  /** Why it failed: the status of the host (`unsupported`, `missing_session`…), with what the host said, if anything. */
  failure: Readonly<{ status: string; message: string | null }> | null }>;
/** A side conversation: its first question and the follow-ups, the oldest first. */
export type SideQuestionThread = Readonly<{ id: number; turns: readonly SideQuestionTurn[] }>;
/**
 * What the panel of a session shows: one thread, the list of the threads, an empty thread about to be asked
 * (`composing`), or nothing. The threads go from the least to the most recently asked.
 */
export type SideQuestionView = Readonly<{ threads: readonly SideQuestionThread[]; shown: number | null; listing: boolean; composing: boolean }>;

/** How many threads a session keeps; the one asked least recently goes first. */
export const sideQuestionLimit = 50;
/** How many questions a thread holds, as many as the host takes. */
export const sideQuestionTurnLimit = 20;
/** How much of an earlier answer goes with a follow-up, as much as the host takes: of a longer answer, its end goes. */
export const sideQuestionAnswerLimit = 131_072;
const empty: SideQuestionView = Object.freeze({ threads: Object.freeze([]), shown: null, listing: false, composing: false });

/**
 * The side questions of the sessions (`/ask`), for the lifetime of a window: asked of the host, which answers from the
 * conversation of the session and records nothing, and kept here only, by session, as threads, so that a follow-up is
 * answered with the earlier turns of its thread in view and `/ask` without a question shows them again as they were
 * answered. The question that runs in a thread is stopped when its panel is closed or shows another thread.
 */
export function createSideQuestions(ask: SideQuestionAsk, limit = sideQuestionLimit, turnLimit = sideQuestionTurnLimit) {
  const views = new Map<string, SideQuestionView>();
  const running = new Map<number, AbortController>();
  const listeners = new Set<() => void>();
  let next = 1;

  const set = (sessionId: string, view: SideQuestionView) => {
    views.set(sessionId, view);
    for (const listener of [...listeners]) listener();
  };
  const current = (sessionId: string) => views.get(sessionId) ?? empty;
  const update = (sessionId: string, id: number, change: (turn: SideQuestionTurn) => SideQuestionTurn) => {
    const view = views.get(sessionId);
    if (!view?.threads.some(thread => thread.turns.some(turn => turn.id === id))) return;
    set(sessionId, { ...view, threads: view.threads.map(thread => thread.turns.some(turn => turn.id === id)
      ? { ...thread, turns: thread.turns.map(turn => turn.id === id ? change(turn) : turn) } : thread) });
  };
  // Stops the question that runs in a thread, if any: what it answered so far stays.
  const stop = (sessionId: string, threadId: number | null) => {
    const latest = current(sessionId).threads.find(thread => thread.id === threadId)?.turns.at(-1);
    const controller = latest && running.get(latest.id);
    if (!latest || !controller) return;
    running.delete(latest.id);
    controller.abort();
    update(sessionId, latest.id, turn => turn.state === "running" ? { ...turn, state: "stopped" } : turn);
  };
  const isFull = (sessionId: string, threadId: number) =>
    (current(sessionId).threads.find(item => item.id === threadId)?.turns.length ?? 0) >= turnLimit;
  const canFollowUp = (sessionId: string, threadId: number) => {
    const thread = current(sessionId).threads.find(item => item.id === threadId);
    return !!thread && !isFull(sessionId, threadId) && thread.turns.at(-1)?.state !== "running";
  };
  const isOpen = (sessionId: string) => {
    const view = views.get(sessionId);
    return !!view && (view.shown !== null || view.listing || view.composing);
  };
  const turn = (question: string): SideQuestionTurn =>
    ({ id: next++, question, answer: "", state: "running", failure: null, askedAt: new Date().toISOString() });
  // Shows a thread, as the most recent, with its new turn running: the request starts unless a listener closed it.
  const start = (sessionId: string, thread: SideQuestionThread, prior: readonly SideQuestionPrior[]) => {
    const latest = thread.turns.at(-1)!;
    const controller = new AbortController();
    running.set(latest.id, controller);
    const others = current(sessionId).threads.filter(item => item.id !== thread.id);
    set(sessionId, { threads: [...others, thread].slice(-limit), shown: thread.id, listing: false, composing: false });
    if (!controller.signal.aborted) void run(sessionId, latest.id, latest.question, prior, controller);
  };

  async function run(sessionId: string, id: number, question: string, prior: readonly SideQuestionPrior[], controller: AbortController) {
    try {
      const events = await ask(sessionId, question, prior, controller.signal);
      for await (const event of events) {
        if (controller.signal.aborted) return;
        if (event.kind === "text" && event.value) update(sessionId, id, turn => ({ ...turn, answer: turn.answer + event.value }));
        else if (event.kind === "done") update(sessionId, id, turn => ({ ...turn, answer: event.value?.trim() ? event.value : turn.answer, state: "done" }));
        else if (event.kind === "error") update(sessionId, id, turn => ({ ...turn, state: "failed", failure: { status: event.status || "failed", message: event.value || null } }));
      }
      // A stream that ended without saying how is an answer that did not come.
      if (!controller.signal.aborted)
        update(sessionId, id, turn => turn.state === "running" ? { ...turn, state: "failed", failure: { status: "failed", message: null } } : turn);
    } catch (error) {
      if (!controller.signal.aborted)
        update(sessionId, id, turn => ({ ...turn, state: "failed", failure: { status: "failed", message: error instanceof Error ? error.message : null } }));
    } finally {
      if (running.get(id) === controller) running.delete(id);
    }
  }

  return {
    /** What the panel of a session shows: the same object until it changes. */
    view(sessionId: string): SideQuestionView { return current(sessionId); },
    subscribe(listener: () => void): () => void {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    /** Starts a thread with a question about a session and shows its answer as it comes; the thread shown before is stopped if it runs. */
    ask(sessionId: string, question: string): number | null {
      const text = question.trim();
      if (!text) return null;
      stop(sessionId, current(sessionId).shown);
      const thread: SideQuestionThread = { id: next++, turns: [turn(text)] };
      start(sessionId, thread, []);
      return thread.id;
    },
    /** Whether a thread takes a follow-up: its latest question no longer runs, and it holds fewer than the most it may. */
    canFollowUp(sessionId: string, threadId: number): boolean { return canFollowUp(sessionId, threadId); },
    /** Whether a thread holds as many questions as it may: the next question starts another thread. */
    isFull(sessionId: string, threadId: number): boolean { return isFull(sessionId, threadId); },
    /**
     * Asks a follow-up in a thread, with its earlier answered questions in view (those stopped or failed are left out),
     * and shows its answer as it comes; the question of another thread shown is stopped if it runs. Null when the thread takes none.
     */
    followUp(sessionId: string, threadId: number, question: string): number | null {
      const text = question.trim();
      if (!text || !canFollowUp(sessionId, threadId)) return null;
      // One question runs at a time in a panel: the one of another thread shown is stopped, as when a thread is shown.
      if (current(sessionId).shown !== threadId) stop(sessionId, current(sessionId).shown);
      const thread = current(sessionId).threads.find(item => item.id === threadId)!;
      const prior = thread.turns.filter(item => item.state === "done").map(item => ({ question: item.question, answer: priorAnswer(item.answer) }));
      const added = turn(text);
      start(sessionId, { ...thread, turns: [...thread.turns, added] }, prior);
      return added.id;
    },
    /** Shows an empty thread, for a question to be asked in the field of the panel; the thread shown before is stopped if it runs. */
    compose(sessionId: string) {
      stop(sessionId, current(sessionId).shown);
      set(sessionId, { ...current(sessionId), shown: null, listing: false, composing: true });
    },
    /** Shows the threads of a session, for one to be shown again. */
    list(sessionId: string) {
      stop(sessionId, current(sessionId).shown);
      set(sessionId, { ...current(sessionId), shown: null, listing: true, composing: false });
    },
    /** Shows a thread asked before, as it was shown. */
    show(sessionId: string, id: number) {
      const view = current(sessionId);
      if (!view.threads.some(thread => thread.id === id)) return;
      if (view.shown !== id) stop(sessionId, view.shown);
      set(sessionId, { ...current(sessionId), shown: id, listing: false, composing: false });
    },
    /** Whether the panel of a session shows something: a thread, an empty one or the list. */
    isOpen(sessionId: string): boolean { return isOpen(sessionId); },
    /** Closes the panel of a session, and stops the question of the thread it shows if that still runs. */
    close(sessionId: string) {
      if (!isOpen(sessionId)) return;
      stop(sessionId, current(sessionId).shown);
      set(sessionId, { ...current(sessionId), shown: null, listing: false, composing: false });
    },
    /** Stops every answer that still comes: the window goes away. */
    dispose() {
      for (const controller of running.values()) controller.abort();
      running.clear();
      listeners.clear();
    },
  };
}

export type SideQuestions = ReturnType<typeof createSideQuestions>;

/** An earlier answer as a follow-up sends it: the end of one longer than the host takes, as the host keeps the end of what exceeds its prompt, and never half of a character. */
function priorAnswer(answer: string): string {
  if (answer.length <= sideQuestionAnswerLimit) return answer;
  let start = answer.length - (sideQuestionAnswerLimit - 1);
  const code = answer.charCodeAt(start);
  if (code >= 0xdc00 && code <= 0xdfff) start++;
  return "…" + answer.slice(start);
}

/** The first words of an answer, as one line of plain text, for the list of the threads: no code block, no mark of Markdown. */
export function answerPreview(answer: string): string {
  return answer.replace(/```[\s\S]*?```/gu, " ")
    // A table reads as its cells: no row of dashes, and its cells apart by a dot.
    .replace(/^[ \t]*\|?(?:[ \t]*:?-{3,}:?[ \t]*\|)+[ \t]*:?-*:?[ \t]*\|?[ \t]*$/gmu, "")
    .replace(/^[ \t]*\|(.*)\|[ \t]*$/gmu, (_, cells: string) => cells.split("|").map(cell => cell.trim()).join(" · "))
    .replace(/`([^`\n]*)`/gu, "$1")
    .replace(/\*\*|__/gu, "")
    .replace(/^\s*(?:#{1,6}|[-*+>]|\d+\.)\s+/gmu, "")
    .replace(/\s+/gu, " ").trim();
}

/** A composer command: its question, or an empty string to list the threads; null for an ordinary prompt. */
export function parseSideQuestion(text: string): string | null {
  const match = /^\s*\/ask(?:\s+([\s\S]*))?$/iu.exec(text);
  return match ? (match[1]?.trim() ?? "") : null;
}
