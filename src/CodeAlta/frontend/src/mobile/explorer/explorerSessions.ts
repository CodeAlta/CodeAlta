import type { Live, SessionPage } from "../contract";
import { createSessionList } from "../sessionList";
import { createSessionStore, pageSize, readSizes } from "../sessionStore";
import { topLevelCount, type FoldStore } from "../sessionTree";

/** What the view of the Explorer asks of the Mobile plugin: the pages of the sessions, and their live state. */
export type ExplorerSessionsApi = Readonly<{
  /** A page of the sessions, as the phone's `/api/sessions` gives it. */
  page(offset: number, limit: number): Promise<SessionPage>;
  /** Reads the live state of the sessions, as the phone's event stream gives it, until the stream ends or the signal aborts. */
  live(onUpdate: (update: Live) => void, signal: AbortSignal): Promise<void>;
}>;

/**
 * What the shadow root adds to the phone's style sheet. The window's colors have the names of the phone's (style.css and mobile.css
 * share them) and reach the root as inherited variables; the few the phone sets on its own root are set here, and the view has the
 * background of the phone, its cards a shade lighter.
 */
const hostCss = `:host { display: block; box-sizing: border-box; height: 100%; overflow-y: auto; padding: 6px 6px 10px; background: var(--bg); color: var(--text);
  line-height: 1.45; font-size: .875rem; --hover: color-mix(in srgb, var(--text) 8%, transparent); --thinking: color-mix(in srgb, var(--accent) 35%, var(--muted)); }
.note { margin: .5rem .25rem; color: var(--muted); font-size: .8125rem; }
.note:empty { display: none; }`;

// The phone animates the outline of a card that works with two typed properties; a style sheet of a shadow root cannot declare them, the page does.
function registerProperties(window: Window & typeof globalThis) {
  for (const definition of [{ name: "--angle", syntax: "<angle>", inherits: false, initialValue: "0deg" }, { name: "--tone", syntax: "<color>", inherits: true, initialValue: "transparent" }])
    try { window.CSS?.registerProperty?.(definition); } catch { /* Already registered by an earlier view. */ }
}

/**
 * The sessions as the phone page lists them, in a shadow root of `host`: the phone's own list (`createSessionList`), its store and its style
 * sheet, so that the cards are the phone's, and nothing of the phone's styles reaches the window. The first page is read, then more with the
 * button, as on the phone; a live update draws its card again, or reads the list again for a session it does not hold. A card opens its
 * session with `open` instead of the phone's page of the session. The stream is opened again when it ends, until `dispose`.
 */
export function createExplorerSessions(options: Readonly<{
  window: Window & typeof globalThis;
  host: HTMLElement;
  /** The phone's style sheet. */
  css: string;
  api: ExplorerSessionsApi;
  /** Opens a session in the window. */
  open: (sessionId: string) => void;
  /** Where the sub-agents shown or folded are kept. */
  store: FoldStore;
  /** How long the stream waits before it opens again after it ended. */
  retryMilliseconds?: number;
}>) {
  const { window, host, api } = options;
  const document = window.document;
  registerProperties(window);
  const root = host.shadowRoot ?? host.attachShadow({ mode: "open" });
  const style = document.createElement("style");
  style.textContent = `${options.css}\n${hostCss}`;
  const note = document.createElement("p");
  note.className = "note";
  note.setAttribute("role", "status");
  const list = document.createElement("ul");
  list.className = "list";
  list.setAttribute("aria-label", "Sessions");
  const more = document.createElement("button");
  more.className = "more";
  more.type = "button";
  more.textContent = "More";
  more.hidden = true;
  root.replaceChildren(style, note, list, more);

  const sessions = createSessionStore();
  const cards = createSessionList({ window, list, sessions, store: options.store, visible: () => host.isConnected, canArchive: () => false });
  const ended = new AbortController();
  const render = () => {
    cards.render();
    more.hidden = !sessions.hasMore;
    if (sessions.list().length) note.textContent = "";
  };

  // Sub-agents folded under their parents take no card: the list reads on, a page at a time and four at most, until it shows `wanted` cards.
  async function readOn(startedAt: number, wanted: number) {
    for (let read = 0; read < 4 && sessions.hasMore && topLevelCount(sessions.list()) < wanted; read++)
      sessions.applyPage(await api.page(sessions.next, pageSize), startedAt, true);
  }
  let reading: Promise<void> | null = null;
  function read(): Promise<void> {
    return reading ??= (async () => {
      const startedAt = sessions.beginRead();
      if (!sessions.count) note.textContent = "Loading…";
      try {
        let offset = 0, append = false;
        for (const size of readSizes(sessions.count)) {
          const page = await api.page(offset, size);
          sessions.applyPage(page, startedAt, append);
          append = true;
          offset = page.next;
          if (!page.hasMore) break;
        }
        await readOn(startedAt, pageSize);
        if (ended.signal.aborted) return;
        render();
        if (!sessions.list().length) note.textContent = "No sessions yet.";
      } catch {
        if (!ended.signal.aborted) note.textContent = "The Mobile plugin does not answer.";
      }
    })().finally(() => { reading = null; });
  }
  let readTimer = 0;
  const readSoon = (ms: number) => { window.clearTimeout(readTimer); readTimer = window.setTimeout(() => void read(), ms); };

  more.addEventListener("click", async () => {
    more.disabled = true;
    const startedAt = sessions.beginRead(), wanted = topLevelCount(sessions.list()) + pageSize;
    try {
      sessions.applyPage(await api.page(sessions.next, pageSize), startedAt, true);
      await readOn(startedAt, wanted);
      render();
    } catch { note.textContent = "The Mobile plugin does not answer."; }
    finally { more.disabled = false; }
  });
  // A card opens its session in the window; the phone's links to its own page of the session are not followed.
  list.addEventListener("click", event => {
    const link = (event.target as Element).closest("a.card-link");
    if (!link) return;
    event.preventDefault();
    const id = link.closest<HTMLElement>("li.row")?.dataset.id;
    if (id) options.open(id);
  });

  // The live state: a card that changed is drawn again, a session the list does not hold makes it be read again, as on the phone.
  async function follow() {
    while (!ended.signal.aborted) {
      try {
        await api.live(update => {
          const decision = sessions.applyLive(update);
          if (decision === "reload") readSoon(500);
          else if (decision === "listed") render();
        }, ended.signal);
      } catch { /* The stream ended: it is opened again below. */ }
      if (ended.signal.aborted) return;
      await new Promise(resolve => window.setTimeout(resolve, options.retryMilliseconds ?? 2000));
      if (!ended.signal.aborted) void read();
    }
  }
  // The times of the cards ("2 min ago") follow the clock.
  const clock = window.setInterval(() => { if (sessions.count) render(); }, 30_000);
  void read();
  void follow();

  return {
    /** Reads the list again: the plugin was reloaded, or the view is shown again. */
    refresh: () => read(),
    /** Ends the stream and the timers. */
    dispose() { ended.abort(); window.clearInterval(clock); window.clearTimeout(readTimer); },
  };
}
