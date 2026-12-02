// The page's link to the built-in browser of the sessions: the browser tabs each session has, and where this window
// shows the browser of a session.
import type { browser, BrowserReply, BrowserSessionItem } from "#neoastra";

export type BrowserApi = Pick<typeof browser, "state" | "open" | "close" | "select" | "move" | "navigate" | "command" | "answerDialog" | "place" | "capture">;
/** What a browser tab can be asked to do besides loading an address. */
export type BrowserCommand = "back" | "forward" | "reload" | "stop" | "focus";
/** Where this window shows the browser of a session: a rectangle of its page, in CSS pixels. */
export type BrowserBox = Readonly<{ x: number; y: number; width: number; height: number }>;
/** A picture of a browser tab: a `data:` address and its size in pixels. */
export type BrowserStill = Readonly<{ image: string; width: number; height: number }>;
type Timers = Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }>;

/**
 * How often the browser of a session this window shows is asked for: the host offers no channel for it, the page's
 * budget of channels being spent, and it is local.
 */
export const pollMilliseconds = 400;
/** How long a call may take: a view that has to be created is the slow one. */
const callMilliseconds = 20_000;

export type BrowserHub = ReturnType<typeof createBrowserHub>;

/** Whether two places are the same one, to the quarter of a CSS pixel: the host is told a place once. */
export function sameBox(a: BrowserBox | null, b: BrowserBox | null): boolean {
  const near = (x: number, y: number) => Math.abs(x - y) < 0.25;
  return a === b || (!!a && !!b && near(a.x, b.x) && near(a.y, b.y) && near(a.width, b.width) && near(a.height, b.height));
}

/** Where a window shows the browser of a session, and whether it covers that place with something of its own. */
export type BrowserPlace = Readonly<{ box: BrowserBox; parked: boolean }>;

/** Whether two places of a browser are the same: the same box, both parked or both not. */
export function samePlace(a: BrowserPlace | null, b: BrowserPlace | null): boolean {
  return a === b || (!!a && !!b && a.parked === b.parked && sameBox(a.box, b.box));
}

/** A rectangle that can be a place: finite, with an area. */
export function boxOf(rect: Readonly<{ left: number; top: number; width: number; height: number }>): BrowserBox | null {
  const box = { x: rect.left, y: rect.top, width: rect.width, height: rect.height };
  return [box.x, box.y, box.width, box.height].every(Number.isFinite) && box.width >= 1 && box.height >= 1 ? box : null;
}

function sameSession(a: BrowserSessionItem | undefined, b: BrowserSessionItem): boolean {
  return !!a && a.activePageId === b.activePageId && a.window === b.window && a.pages.length === b.pages.length && a.pages.every((page, index) => {
    const other = b.pages[index];
    return page.id === other.id && page.address === other.address && page.title === other.title && page.loading === other.loading
      && page.canGoBack === other.canGoBack && page.canGoForward === other.canGoForward && page.live === other.live
      && page.dialog?.id === other.dialog?.id && page.dialog?.kind === other.dialog?.kind && page.dialog?.message === other.dialog?.message && page.dialog?.defaultText === other.dialog?.defaultText && page.dialog?.origin === other.dialog?.origin;
  });
}

/**
 * The page's link to the browsers of the sessions. The browser of each session this window shows is asked for a few
 * times a second while it is shown. Placing the browser of a session is the frequent call: one call at a time for each
 * session, and of several places asked for in a row the last one counts.
 */
export function createBrowserHub(api: BrowserApi, timers: Timers = { set: (run, milliseconds) => setTimeout(run, milliseconds), clear: timer => clearTimeout(timer as number) }) {
  let epoch: string | null = null;
  let supported: boolean | null = null;
  const sessions = new Map<string, BrowserSessionItem>();
  const listeners = new Set<() => void>();
  // The sessions whose browser this window shows.
  const asked = new Set<string>();
  // Where this window wants the browser of a session (absent: nowhere), what the host last acknowledged, who is being told,
  // and which sessions had a transient placement failure to retry on the next poll.
  const wanted = new Map<string, BrowserPlace>();
  const told = new Map<string, BrowserPlace | null>();
  const placing = new Set<string>();
  const retryPlace = new Set<string>();

  const notify = () => { for (const listener of [...listeners]) listener(); };

  function apply(session: BrowserSessionItem | null | undefined) {
    if (!session) return;
    if (sameSession(sessions.get(session.sessionId), session)) return;
    sessions.set(session.sessionId, session);
    notify();
  }

  async function call(sessionId: string, send: (expectedEpoch: string) => Promise<BrowserReply>): Promise<BrowserReply> {
    const host = epoch;
    if (!host) return { status: "unavailable", session: null, pageId: null };
    try {
      const reply = await send(host);
      // What the host of another epoch said is about browsers that are gone.
      if (epoch === host) apply(reply.session);
      return reply;
    } catch { return { status: "failed", session: sessions.get(sessionId) ?? null, pageId: null }; }
  }

  async function ask(id: string) {
    const host = epoch;
    if (!host) return;
    try {
      const reply = await api.state({ expectedEpoch: host, sessionId: id }, { timeoutMilliseconds: callMilliseconds });
      if (epoch !== host) return;
      if (reply.status === "unsupported") { if (supported !== false) { supported = false; notify(); } }
      else if (reply.status === "ok") apply(reply.session);
    } catch { /* The host is busy or gone: the next round asks again. */ }
  }

  const hidden = (expectedEpoch: string, sessionId: string) => ({ expectedEpoch, sessionId, visible: false, x: 0, y: 0, width: 0, height: 0, parked: false });

  async function tell(id: string) {
    if (placing.has(id)) return;
    placing.add(id);
    try {
      for (let host = epoch; host; host = epoch) {
        retryPlace.delete(id);
        const place = wanted.get(id) ?? null;
        if (told.has(id) && samePlace(told.get(id) ?? null, place)) break;
        let status: string;
        try {
          status = (await api.place(place ? { expectedEpoch: host, sessionId: id, visible: true, ...place.box, parked: place.parked } : hidden(host, id), { timeoutMilliseconds: callMilliseconds })).status;
        } catch { status = "failed"; }
        // A host of another epoch started meanwhile: the place is told to it, as nothing told it yet.
        if (epoch !== host) continue;
        if (status === "ok") {
          told.set(id, place);
          continue;
        }
        // Only transient failures are retried on the next poll; permanent refusals (unsupported, sandboxed, invalid) wait
        // for the desired placement to change. Never mark an unacknowledged placement as told.
        const transient = status === "failed" || status === "stale_epoch";
        if (transient) retryPlace.add(id);
        if (place) {
          try {
            const hid = (await api.place(hidden(host, id), { timeoutMilliseconds: callMilliseconds })).status;
            if (epoch === host && hid === "ok") told.set(id, null);
          } catch { retryPlace.add(id); }
        }
        break;
      }
    } finally { placing.delete(id); }
  }

  function tellAll() {
    const ids = new Set([...told.keys(), ...wanted.keys(), ...retryPlace.keys()]);
    told.clear();
    retryPlace.clear();
    for (const id of ids) void tell(id);
  }

  return {
    /** Calls `listener` when the browser of a session changes, or what is known of the system. */
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    /** Whether this system has the built-in browser; null until the host said. */
    supported: () => supported,
    /** The browser of a session as the host last told it, or null before it did. The same object until it changes. */
    session: (sessionId: string): BrowserSessionItem | null => sessions.get(sessionId) ?? null,

    /** Asks the host of an epoch, until the returned function is called. */
    connect(hostEpoch: string) {
      let timer: unknown = null, stopped = false;
      epoch = hostEpoch;
      told.clear();
      // Whether this system has the built-in browser: a request without a session is refused for what it lacks.
      void api.state({ expectedEpoch: hostEpoch, sessionId: "" }, { timeoutMilliseconds: callMilliseconds }).then(reply => {
        if (epoch !== hostEpoch) return;
        const has = reply.status !== "unsupported" && reply.status !== "unavailable";
        if (supported !== has) { supported = has; notify(); }
      }, () => { /* Asked again at the next start. */ });
      async function poll() {
        for (const id of [...asked]) await ask(id);
        for (const id of [...retryPlace]) void tell(id);
        if (!stopped) timer = timers.set(() => void poll(), pollMilliseconds);
      }
      void poll();
      tellAll();
      return () => {
        stopped = true;
        timers.clear(timer);
        if (epoch !== hostEpoch) return;
        // The page stops asking while its host may still run: no view stays where nothing draws its frame.
        const hideIds = new Set([...told.keys(), ...wanted.keys(), ...retryPlace.keys()]);
        for (const id of hideIds) if (told.get(id) || wanted.has(id) || retryPlace.has(id)) void api.place(hidden(hostEpoch, id)).catch(() => { /* The host is gone. */ });
        told.clear();
        retryPlace.clear();
        epoch = null;
      };
    },

    /** Asks the host for the browser of a session now, and again while it is shown, until {@link release}. */
    ensure(sessionId: string) {
      asked.add(sessionId);
      void ask(sessionId);
    },

    /** Stops asking for the browser of a session that this window no longer shows. */
    release(sessionId: string) { asked.delete(sessionId); },

    /**
     * Says where this window shows the browser of a session, or that it no longer shows it. A parked place is one the
     * window covers with something of its own: the host keeps the browser drawing out of sight, for pictures of it.
     */
    place(sessionId: string, box: BrowserBox | null, parked = false) {
      if (box) wanted.set(sessionId, { box, parked }); else wanted.delete(sessionId);
      void tell(sessionId);
    },

    open: (sessionId: string, address: string | null) => call(sessionId, expectedEpoch => api.open({ expectedEpoch, sessionId, address }, { timeoutMilliseconds: callMilliseconds })),
    close: (sessionId: string, pageId: string) => call(sessionId, expectedEpoch => api.close({ expectedEpoch, sessionId, pageId }, { timeoutMilliseconds: callMilliseconds })),
    select: (sessionId: string, pageId: string) => call(sessionId, expectedEpoch => api.select({ expectedEpoch, sessionId, pageId }, { timeoutMilliseconds: callMilliseconds })),
    move: (sessionId: string, pageId: string, index: number) => call(sessionId, expectedEpoch => api.move({ expectedEpoch, sessionId, pageId, index }, { timeoutMilliseconds: callMilliseconds })),
    navigate: (sessionId: string, pageId: string, address: string) => call(sessionId, expectedEpoch => api.navigate({ expectedEpoch, sessionId, pageId, address }, { timeoutMilliseconds: callMilliseconds })),
    command: (sessionId: string, pageId: string, command: BrowserCommand) => call(sessionId, expectedEpoch => api.command({ expectedEpoch, sessionId, pageId, command }, { timeoutMilliseconds: callMilliseconds })),
    /** Answers the JavaScript dialog a browser tab has open; `text` is the answer to a prompt that is accepted. */
    answerDialog: (sessionId: string, pageId: string, accept: boolean, text: string | null = null, dialogId: number | null = null) =>
      call(sessionId, expectedEpoch => api.answerDialog({ expectedEpoch, sessionId, pageId, accept, text, dialogId }, { timeoutMilliseconds: callMilliseconds })),

    /** A picture of a browser tab, or null when there is none. */
    async capture(sessionId: string, pageId: string): Promise<BrowserStill | null> {
      const host = epoch;
      if (!host) return null;
      try {
        const reply = await api.capture({ expectedEpoch: host, sessionId, pageId }, { timeoutMilliseconds: callMilliseconds });
        return reply.status === "ok" && reply.image ? { image: reply.image, width: reply.width, height: reply.height } : null;
      } catch { return null; }
    },
  };
}
