import type { SessionReceiptPage, SessionReceiptView, SessionSendRequest, SessionSteerRequest } from "#neoastra";
import { isImageAttachment, withLinkAttachments } from "./promptImages";
import { pluginPromptOutcome } from "./sessionOperations";
import { createOwnerChangeSignal } from "./ownerChangeSignal";
import type { SteeringWithdrawal } from "./sessionSteering";

type QueueImages = NonNullable<SessionSendRequest["images"]>;

/**
 * A prompt waiting above the composer. A queued prompt is sent, as a normal Send, when the session is idle;
 * a steering prompt goes to the running turn and stays listed until the agent takes it up.
 */
export type ComposerQueueItem = Readonly<{
  id: string; kind: "Queue" | "Steer"; epoch: string; sessionId: string; text: string;
  /** Attachments of a queued prompt or a steer. */
  images: QueueImages | null;
  /** An explicitly requested next-send selection travels with an admitted programmatic prompt. */
  selection?: SessionSendRequest["selection"];
  /** How many times a queued prompt is still to be sent. */
  count: number;
  /**
   * waiting: not sent, still editable. sending: its request is on its way. delivering: a steering prompt the
   * host accepted and the agent has not taken up yet. uncertain: the host did not confirm the request, which
   * is only ever retried with its own key. failed: refused for a reason that waiting does not solve.
   */
  state: "waiting" | "sending" | "delivering" | "uncertain" | "failed";
  /** Once deletion is requested the prompt must never become a fresh Send, even if the withdrawal needs a retry. */
  withdrawal?: "asking" | "taken" | "failed";
  /** The request of the current attempt, fixed once claimed: a retry cannot become a second prompt. */
  request?: Readonly<SessionSendRequest | SessionSteerRequest>;
  /** Admission alone does not mean the steer reached the run: saving its files can outlast that run. */
  steerSettled?: boolean;
  code?: string;
}>;

const maximumItems = 256;
const maximumText = 32768;
const maximumCount = 999;
const maximumImagePrompts = 8;

function validText(text: string, images: QueueImages | null): boolean {
  return withLinkAttachments(text, images).text.length <= maximumText && (!!text.trim() || !!images?.length);
}

/** Links become prompt text. A file or picture on its own still needs text to steer with. */
export function canSteerPrompt(text: string, attachments: QueueImages | null, files: boolean, pictures: boolean): boolean {
  const prompt = withLinkAttachments(text, attachments);
  return !!prompt.text.trim() && prompt.text.length <= maximumText
    && (!prompt.images?.length || files && (pictures || !prompt.images.some(isImageAttachment)));
}

/** The count a repeat field may hold: whole, at least one. */
export function clampQueueCount(value: number): number {
  return Number.isFinite(value) ? Math.min(maximumCount, Math.max(1, Math.trunc(value))) : 1;
}

/** One line for a row: the prompt with its line breaks and runs of blanks folded, as the terminal UI shows it. */
export function queuePreview(text: string): string {
  return text.trim().replace(/\s+/gu, " ");
}

// App-owned and in memory only: the rows outlive a closed tab, not a reload.
export function createComposerQueue() {
  const change = createOwnerChangeSignal();
  let items: ComposerQueueItem[] = [];
  // Rows open in the editor are not sent under the user's hands.
  const held = new Set<string>();
  const admissions = new Map<string, { resolve: (accepted: boolean) => void; signal: AbortSignal; cancel: () => void }>();
  function finishAdmission(id: string, accepted: boolean) {
    const admission = admissions.get(id);
    if (!admission) return;
    admissions.delete(id);
    admission.signal.removeEventListener("abort", admission.cancel);
    admission.resolve(accepted);
  }
  const current = (item: ComposerQueueItem) => items.includes(item);
  function replace(item: ComposerQueueItem, next: ComposerQueueItem | null) {
    items = next ? items.map(value => value === item ? Object.freeze(next) : value) : items.filter(value => value !== item);
    if (!next) held.delete(item.id);
    change.changed();
  }
  // After its last send a queued prompt leaves the list; before that it waits for the next idle moment.
  function sent(item: ComposerQueueItem, receipt?: SessionReceiptView | null) {
    const canceled = admissions.get(item.id)?.signal.aborted;
    finishAdmission(item.id, true);
    if (item.kind === "Steer") {
      // A plugin's answer is displayed and dismissed by the panel, never sent again as a fresh prompt.
      if (receipt?.state === "terminal" && !pluginPromptOutcome(receipt)) {
        if (receipt.outcome === "Failed" && receipt.message)
          replace(item, { ...item, state: "failed", request: undefined, code: receipt.message });
        else if (receipt.outcome !== "Completed") requeue(item);
        else replace(item, { ...item, state: "delivering", steerSettled: true, code: undefined });
      } else if (item.state !== "delivering") replace(item, { ...item, state: "delivering", code: undefined });
    }
    else if (item.count > 1 && !canceled) replace(item, { ...item, count: item.count - 1, state: "waiting", request: undefined, code: undefined });
    else replace(item, null);
  }
  // Steering that cannot reach a turn is not lost: it becomes the next prompt of the queue.
  function requeue(item: ComposerQueueItem) {
    const next = Object.freeze({ ...item, kind: "Queue" as const, state: "waiting" as const, count: 1, request: undefined, code: undefined, withdrawal: undefined });
    items = [next, ...items.filter(value => value !== item)];
    change.changed();
  }
  function hasRoom(images: QueueImages | null) {
    return items.length < maximumItems && (!images || items.filter(item => item.images).length < maximumImagePrompts);
  }
  function canSteerNow(item: ComposerQueueItem, files = false, pictures = false): boolean {
    return current(item) && !held.has(item.id) && !admissions.has(item.id) && item.kind === "Queue" && item.state === "waiting"
      && (item.count === 1 || hasRoom(item.images)) && canSteerPrompt(item.text, item.images, files, pictures);
  }
  function add(kind: ComposerQueueItem["kind"], epoch: string, sessionId: string, text: string, images: QueueImages | null = null,
    selection?: SessionSendRequest["selection"], notify = true): ComposerQueueItem | null {
    const attached = images?.length ? images : null;
    if (!hasRoom(attached) || !validText(text, attached)) return null;
    const item: ComposerQueueItem = Object.freeze({ id: crypto.randomUUID(), kind, epoch, sessionId, text, images: attached,
      ...(selection ? { selection: Object.freeze({ ...selection }) } : {}), count: 1, state: "waiting" });
    items = [...items, item];
    if (notify) change.changed();
    return item;
  }
  return {
    subscribe: change.subscribe, getSnapshot: change.getSnapshot,
    /** Never aborted: a request of the queue is not tied to a mounted composer, so its outcome always reaches the list. */
    signal: new AbortController().signal,
    /** The rows of a session, steering first: it reaches the agent before any queued prompt. */
    list(epoch: string, sessionId: string): readonly ComposerQueueItem[] {
      const own = items.filter(item => item.epoch === epoch && item.sessionId === sessionId);
      return [...own.filter(item => item.kind === "Steer"), ...own.filter(item => item.kind === "Queue")];
    },
    /** The sessions that have rows: a row leaves through the composer of its session, which is kept for it. */
    sessions(epoch: string): readonly string[] {
      return [...new Set(items.filter(item => item.epoch === epoch).map(item => item.sessionId))];
    },
    add: (kind: ComposerQueueItem["kind"], epoch: string, sessionId: string, text: string, images: QueueImages | null = null) => add(kind, epoch, sessionId, text, images),
    /** A local insertion is not acceptance: resolve only at a receipt or conclusive no-late-work cancellation. */
    admit(epoch: string, sessionId: string, text: string, signal: AbortSignal, selection?: SessionSendRequest["selection"]): Promise<boolean> {
      if (signal.aborted) return Promise.resolve(false);
      const item = add("Queue", epoch, sessionId, text, null, selection, false);
      if (!item) return Promise.resolve(false);
      return new Promise(resolve => {
        const cancel = () => {
          const current = items.find(value => value.id === item.id);
          if (current && (current.state === "waiting" || current.state === "failed")) {
            finishAdmission(item.id, false);
            replace(current, null);
          }
          // A sending/uncertain original may already run. Retain it and await its own receipt.
        };
        admissions.set(item.id, { resolve, signal, cancel });
        signal.addEventListener("abort", cancel, { once: true });
        if (signal.aborted) cancel();
        else change.changed();
      });
    },
    edit(item: ComposerQueueItem, text: string, count = item.count): boolean {
      if (!current(item) || item.kind !== "Queue" || !["waiting", "failed"].includes(item.state) || !validText(text, item.images)
        || !Number.isSafeInteger(count) || count < 1 || count > maximumCount) return false;
      replace(item, { ...item, text, count });
      return true;
    },
    /** A sent steering prompt is taken back from the run first; a confirmed non-pending row can be dismissed. */
    remove(item: ComposerQueueItem): boolean {
      if (!current(item) || item.state === "sending" || item.state === "uncertain"
        || item.kind === "Steer" && item.state === "delivering" && item.withdrawal !== "taken") return false;
      finishAdmission(item.id, false);
      replace(item, null);
      return true;
    },
    /** Starts taking back a sent steering prompt: the request of its steer names it to the host. */
    withdraw(item: ComposerQueueItem): SessionSteerRequest | null {
      if (!current(item) || item.kind !== "Steer" || item.state !== "delivering" || item.withdrawal === "asking" || item.withdrawal === "taken" || !item.request) return null;
      replace(item, { ...item, withdrawal: "asking" });
      return item.request as SessionSteerRequest;
    },
    withdrawn(id: string, outcome: SteeringWithdrawal): void {
      const item = items.find(value => value.id === id);
      if (item?.withdrawal !== "asking") return;
      if (outcome === "withdrawn") replace(item, null);
      else replace(item, { ...item, withdrawal: outcome });
    },
    /** Removes every queued prompt that has not left yet; steering stays. */
    clear(epoch: string, sessionId: string): void {
      const before = items.length;
      for (const item of items) if (item.epoch === epoch && item.sessionId === sessionId && item.kind === "Queue" && ["waiting", "failed"].includes(item.state)) finishAdmission(item.id, false);
      items = items.filter(item => !(item.epoch === epoch && item.sessionId === sessionId && item.kind === "Queue" && ["waiting", "failed"].includes(item.state)));
      if (items.length !== before) change.changed();
    },
    hold(item: ComposerQueueItem, editing: boolean): void {
      if (editing ? held.has(item.id) : !held.has(item.id)) return;
      if (editing) held.add(item.id); else held.delete(item.id);
      change.changed();
    },
    isHeld: (item: ComposerQueueItem) => held.has(item.id),
    claim(item: ComposerQueueItem, request: NonNullable<ComposerQueueItem["request"]>): ComposerQueueItem | null {
      // Keep reconciliation from requeuing a steer under a retry whose reply is still on its way.
      const retry = item.kind === "Steer" && item.state === "uncertain" && request === item.request;
      if (!current(item) || held.has(item.id) || item.state !== "waiting" && !retry) return null;
      const next = Object.freeze({ ...item, state: "sending" as const, request, code: undefined });
      replace(item, next);
      return items.find(value => value.id === item.id) ?? null;
    },
    /** The host was busy: the row waits for the next idle moment with a fresh request. */
    release(id: string): void {
      const item = items.find(value => value.id === id);
      if (item && admissions.get(id)?.signal.aborted) { finishAdmission(id, false); replace(item, null); return; }
      if (item && (item.state === "sending" || item.state === "failed")) replace(item, { ...item, state: "waiting", request: undefined, code: undefined });
    },
    sent(id: string, receipt?: SessionReceiptView | null): void {
      const item = items.find(value => value.id === id);
      if (item && (!receipt || item.request?.clientRequestId === receipt.clientRequestId)) sent(item, receipt);
    },
    delivered(id: string): void { const item = items.find(value => value.id === id); if (item?.kind === "Steer") replace(item, null); },
    uncertain(id: string, code: string): void {
      const item = items.find(value => value.id === id);
      if (item) replace(item, { ...item, state: "uncertain", code });
    },
    fail(id: string, code: string): void {
      const item = items.find(value => value.id === id);
      if (item && admissions.has(id)) { finishAdmission(id, false); replace(item, null); return; }
      if (item) replace(item, { ...item, state: "failed", request: undefined, code });
    },
    requeue(id: string): void { const item = items.find(value => value.id === id); if (item?.kind === "Steer") requeue(item); },
    canSteerNow,
    /** Sends a queued prompt to the running turn instead: one send of it leaves the queue. */
    steerNow(item: ComposerQueueItem, files = false, pictures = false): boolean {
      if (!canSteerNow(item, files, pictures)) return false;
      const steer: ComposerQueueItem = Object.freeze({ id: crypto.randomUUID(), kind: "Steer", epoch: item.epoch, sessionId: item.sessionId,
        text: item.text, images: item.images, count: 1, state: "waiting" });
      items = item.count > 1 ? items.map(value => value === item ? Object.freeze({ ...item, count: item.count - 1 }) : value) : items.filter(value => value !== item);
      items = [...items, steer];
      change.changed();
      return true;
    },
    /** A steer leaves with its turn or its own user message, not another prompt with the same text. */
    observeRun(epoch: string, sessionId: string, runId: string | null, texts: readonly { kind: string; clientRequestId?: string | null }[]): void {
      for (const item of items) {
        if (item.epoch !== epoch || item.sessionId !== sessionId || item.kind !== "Steer" || item.state !== "delivering") continue;
        const request = item.request;
        if (!request || !("expectedRunId" in request)) continue;
        if ((item.steerSettled && request.expectedRunId !== runId) || texts.some(row => row.kind.toLowerCase() === "user" && row.clientRequestId === request.clientRequestId))
          replace(item, null);
      }
    },
    /** Receipts settle what an admission left open: an unconfirmed request, or steering the runtime refused. */
    reconcile(page: SessionReceiptPage): void {
      if (page.status !== "ok") return;
      for (const item of [...items]) {
        const request = item.request;
        if (!request || item.withdrawal || item.steerSettled || item.epoch !== page.epoch || item.state !== "uncertain" && item.state !== "delivering") continue;
        const row = page.rows.find(row => row.clientRequestId === request.clientRequestId && row.sessionId === item.sessionId
          && row.kind === (item.kind === "Queue" ? "Send" : "Steer"));
        if (!row) continue;
        sent(item, row);
      }
    },
  };
}
