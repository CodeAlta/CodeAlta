import type { HostReport } from "./hostReport";

/** A frame that comes later than this after it was asked for is late: the user sees it. */
export const lateFrame = 100;

/** A page that runs and gets no frame for this long is one the web view does not draw any more: as long as a stall of the host (`DesktopUiWatchdog`). */
export const drawingStall = 2_000;

/** Late frames are reported together, at most this often. */
export const lateFramesReport = 60_000;

/** A gap this long between two looks is no busy page: the computer slept, or the system held the page back. */
const pause = 30_000;

/** How often the page looks whether it runs while it waits for a frame. A look that comes twice as late found it busy. */
const tick = 50;

/** How often it looks after it told a stall: only how long it lasts is still to be counted. */
const stalledTick = 1_000;

/** What of the window is watched. */
export type DrawingTarget = Readonly<{
  document: Pick<Document, "addEventListener" | "removeEventListener" | "hidden" | "hasFocus">;
  requestAnimationFrame(callback: () => void): unknown;
  setTimeout(callback: () => void, milliseconds: number): unknown;
  /** A clock that only goes forward, in milliseconds. */
  now(): number;
}>;

const ownWindow: DrawingTarget = {
  get document() { return document; }, requestAnimationFrame: callback => requestAnimationFrame(callback),
  setTimeout: (callback, milliseconds) => setTimeout(callback, milliseconds), now: () => performance.now(),
};

/**
 * What the user did last, for a log that leaves this computer: the kind of control, never its text nor the key. The
 * control is named, not the icon in it, by a class of CodeAlta before one of Blueprint, which every button has.
 */
export function describeAction(event: Pick<Event, "type" | "target">): string {
  const target = event.target as Partial<Pick<Element, "closest">> | null;
  const element = (target?.closest?.("button, a, input, textarea, select, [role]") ?? target?.closest?.("[class]")) as Element | null | undefined;
  if (!element) return event.type;
  const classes = Array.from(element.classList);
  const name = classes.find(value => !value.startsWith("bp6-")) ?? classes[0];
  return `${event.type} on ${element.tagName.toLowerCase()}${name ? `.${name}` : ""}`;
}

/**
 * Watches whether the window draws. Each thing the user does asks for one frame and waits for it: an idle page asks for
 * none, and does not stand still because nothing moves. Late frames are counted and reported together once a minute, with
 * whether the page itself was busy. A page that runs on time and gets no frame is a web view that stopped drawing
 * (#738): nothing else tells it, since the page goes on working. A window that is hidden or that another has the focus
 * of is not waited for: the system may not draw it. Returns what ends the watch.
 */
export function watchDrawing(report: HostReport, target: DrawingTarget = ownWindow): () => void {
  let waiting: { started: number; action: string; looked: number; undrawn: number; busy: boolean; stalled: boolean } | null = null;
  let late = { count: 0, busy: 0, worst: 0, action: "" };
  const safely = (work: () => void) => { try { work(); } catch { /* The watch never breaks what it watches. */ } };

  const reportLate = () => {
    const { count, busy, worst, action } = late;
    late = { count: 0, busy: 0, worst: 0, action: "" };
    safely(() => report("warning", `The window was drawn late ${count} time${count === 1 ? "" : "s"} in a minute, by up to ${Math.round(worst)} ms (after: ${action}); the page was busy for ${busy} of them.`));
  };

  // Counts the time since the last look, and tells whether the window was in front of the user. Only the time the page
  // itself ran counts: a page that is busy, or a computer that slept, gets no frame either, and that is no fault of the web view.
  const inFront = (wait: NonNullable<typeof waiting>, now: number) => {
    const gap = now - wait.looked, longest = 2 * (wait.stalled ? stalledTick : tick);
    wait.looked = now;
    if (gap > longest) wait.busy = true;
    if (target.document.hidden || !target.document.hasFocus() || gap > pause) return false;
    // A late look tells of a busy page, not of the web view: its time does not count, and what was counted before stays.
    if (gap <= longest) wait.undrawn += gap;
    return true;
  };

  const drawn = (wait: NonNullable<typeof waiting>) => {
    if (waiting !== wait) return;
    waiting = null;
    const now = target.now();
    const waited = now - wait.started, seen = inFront(wait, now);
    if (wait.stalled) {
      // The time in another window, or while the page was held up, is no part of the stall, but is between the two entries of the log.
      const [total, inUse] = [waited, wait.undrawn].map(time => (time / 1000).toFixed(1));
      safely(() => report("information", `The window draws again after ${total} s${inUse === total ? "" : ` (${inUse} s of them in use)`}.`));
      return;
    }
    if (!seen || waited <= lateFrame) return;
    if (late.count === 0) target.setTimeout(reportLate, lateFramesReport);
    late.count++;
    if (wait.busy) late.busy++;
    if (waited > late.worst) { late.worst = waited; late.action = wait.action; }
  };

  const look = (wait: NonNullable<typeof waiting>) => {
    if (waiting !== wait) return;
    // A wait that the user left says nothing of how the window draws, and ends: a hidden window may get no frame for hours.
    if (!inFront(wait, target.now()) && !wait.stalled) { waiting = null; return; }
    if (!wait.stalled && wait.undrawn >= drawingStall) {
      wait.stalled = true;
      safely(() => report("error", `The window stopped drawing: the page runs, and the web view has drawn nothing for ${(wait.undrawn / 1000).toFixed(1)} s (after: ${wait.action}).`));
    }
    target.setTimeout(() => look(wait), wait.stalled ? stalledTick : tick);
  };

  const acted = (event: Event) => safely(() => {
    if (waiting || target.document.hidden || !target.document.hasFocus()) return;
    const started = target.now();
    const wait = waiting = { started, action: describeAction(event), looked: started, undrawn: 0, busy: false, stalled: false };
    target.requestAnimationFrame(() => drawn(wait));
    target.setTimeout(() => look(wait), tick);
  });
  const actions = ["pointerdown", "click", "keydown", "wheel", "pointerover"];
  for (const type of actions) target.document.addEventListener(type, acted, { capture: true, passive: true });
  return () => {
    for (const type of actions) target.document.removeEventListener(type, acted, { capture: true });
    waiting = null;
  };
}
